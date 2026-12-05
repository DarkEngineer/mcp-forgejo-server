namespace Forgejo.Tests;

using System.Net.Http;
using System.Text;
using System.Text.Json;
using Forgejo.Client;
using Forgejo.Mcp;
using Xunit;
using StatusCode = System.Net.HttpStatusCode;

/// <summary>
/// Capability-probe + <c>forgejo://capabilities</c> resource tests
/// (issue #61).
///
/// Contract under test:
/// - The probe hits the SAME route the <c>search_code</c> tool uses
///   (<c>GET /repos/search/code</c>), once, cheap (limit=1).
/// - 2xx → <see cref="CapabilityState.Available"/>; 403/404/405 →
///   <see cref="CapabilityState.Disabled"/>; 5xx / transport failure →
///   <see cref="CapabilityState.Unknown"/> (fail-open: infra flakiness
///   is never reported as a missing feature).
/// - The probe never throws on failure — startup cannot be blocked.
/// - The resource document is snake_case:
///   <c>{probed_at, capabilities:{code_search:{state, probe:{route,status}, hint}}}</c>
///   with null values omitted (WhenWritingNull).
/// </summary>
public class ForgejoCapabilitiesTests
{
    private const string Route = "/repos/search/code";
    private const string SearchEnvelope = """{"ok":true,"data":[]}""";

    private static ForgejoClient BuildClient(HttpMessageHandler handler, int maxRetries = 0)
        => new(
            new Uri("https://git.example.com"),
            ForgejoCredentials.Anonymous(),
            maxRetries,
            retryBaseDelay: TimeSpan.Zero,
            httpClient: new HttpClient(handler));

    private static HttpResponseMessage Ok(string body)
        => new(StatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(StatusCode code, string body = "{}")
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static ForgejoCapabilitiesResource NewResource(params CapabilityProbeResult[] probes)
        => new(new CapabilitiesReport(DateTimeOffset.UtcNow, probes));

    /// <summary>A handler that fails every request at the transport level.</summary>
    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _ex;
        public ThrowingHandler(Exception ex) => _ex = ex;
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => throw _ex;
    }

    // ------------------------------------------------------------------
    // Probe → state mapping
    // ------------------------------------------------------------------

    [Fact]
    public async Task Probe_404_maps_to_disabled_with_evidence()
    {
        var handler = new TestHttpHandler(
            new[] { Status(StatusCode.NotFound, """{"message":"404 page not found"}""") });

        var report = await BuildClient(handler).ProbeCapabilitiesAsync();

        var probe = Assert.Single(report.Probes);
        Assert.Equal("code_search", probe.Capability);
        Assert.Equal(CapabilityState.Disabled, probe.State);
        Assert.Equal(Route, probe.Route);
        Assert.Equal(404, probe.Status);
        Assert.False(string.IsNullOrWhiteSpace(probe.Detail));
    }

    [Theory]
    [InlineData(StatusCode.Forbidden, 403)]
    [InlineData(StatusCode.NotFound, 404)]
    [InlineData(StatusCode.MethodNotAllowed, 405)]
    public async Task Probe_not_served_statuses_map_to_disabled(StatusCode code, int expected)
    {
        var handler = new TestHttpHandler(new[] { Status(code, """{"message":"nope"}""") });

        var report = await BuildClient(handler).ProbeCapabilitiesAsync();

        var probe = Assert.Single(report.Probes);
        Assert.Equal(CapabilityState.Disabled, probe.State);
        Assert.Equal(expected, probe.Status);
    }

    [Fact]
    public async Task Probe_200_maps_to_available_on_the_tools_route()
    {
        var handler = new TestHttpHandler(new[] { Ok(SearchEnvelope) });

        var report = await BuildClient(handler).ProbeCapabilitiesAsync();

        var probe = Assert.Single(report.Probes);
        Assert.Equal(CapabilityState.Available, probe.State);
        Assert.Null(probe.Status); // success carries no error status

        // The probe must not diverge from the tool: same absolute route,
        // same method, cheap limit.
        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/v1/repos/search/code", req.RequestUri!.AbsolutePath);
        Assert.Contains("limit=1", req.RequestUri!.Query);
    }

    [Fact]
    public async Task Probe_500_maps_to_unknown_fail_open()
    {
        var handler = new TestHttpHandler(
            new[] { Status(StatusCode.InternalServerError, """{"message":"boom"}""") });

        // maxRetries: 0 → the single 500 is what the probe concludes from.
        var report = await BuildClient(handler, maxRetries: 0).ProbeCapabilitiesAsync();

        var probe = Assert.Single(report.Probes);
        Assert.Equal(CapabilityState.Unknown, probe.State);
        Assert.Equal(500, probe.Status);
        Assert.False(string.IsNullOrWhiteSpace(probe.Detail));
    }

    [Fact]
    public async Task Probe_transport_failure_maps_to_unknown_and_never_throws()
    {
        var handler = new ThrowingHandler(new HttpRequestException("connection refused"));

        // Fail-open: the exception is absorbed into an Unknown probe —
        // ProbeCapabilitiesAsync must not throw (startup stays up).
        var report = await BuildClient(handler).ProbeCapabilitiesAsync();

        var probe = Assert.Single(report.Probes);
        Assert.Equal(CapabilityState.Unknown, probe.State);
        Assert.Equal(Route, probe.Route);
        Assert.False(string.IsNullOrWhiteSpace(probe.Detail));
    }

    [Fact]
    public async Task Probe_snapshots_probed_at()
    {
        var handler = new TestHttpHandler(new[] { Ok(SearchEnvelope) });
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);

        var report = await BuildClient(handler).ProbeCapabilitiesAsync();

        Assert.InRange(report.ProbedAt, before, DateTimeOffset.UtcNow.AddSeconds(5));
    }

    // ------------------------------------------------------------------
    // Resource URI matching + template
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("capabilities", true)]
    [InlineData("forgejo://capabilities", true)]
    [InlineData("CAPABILITIES", true)]
    [InlineData("instance", false)]
    [InlineData("repo/dark-eternity/mcp-forgejo-server", false)]
    [InlineData("capabilities/extra", false)]
    [InlineData("", false)]
    public void Resource_matches_only_its_own_uri(string uri, bool expected)
    {
        var resource = NewResource();
        Assert.Equal(expected, resource.IsMatch(uri));
    }

    [Fact]
    public void Resource_advertises_json_template()
    {
        var resource = NewResource();
        Assert.Equal("capabilities", resource.ProtocolResourceTemplate.Name);
        Assert.Equal("capabilities", resource.ProtocolResourceTemplate.UriTemplate);
        Assert.Equal("application/json", resource.ProtocolResourceTemplate.MimeType);
    }

    [Fact]
    public void Resource_rejects_null_report()
        => Assert.Throws<ArgumentNullException>(() => new ForgejoCapabilitiesResource(null!));

    // ------------------------------------------------------------------
    // Payload shape (what resources/read serves)
    // ------------------------------------------------------------------

    [Fact]
    public void Payload_disabled_probe_full_shape()
    {
        var report = new CapabilitiesReport(
            new DateTimeOffset(2026, 12, 5, 13, 20, 0, TimeSpan.Zero),
            [new CapabilityProbeResult("code_search", CapabilityState.Disabled, Route, 404, "not served (HTTP 404)")]);

        using var doc = JsonDocument.Parse(ForgejoCapabilitiesResource.BuildPayload(report));
        var root = doc.RootElement;

        var probedAt = root.GetProperty("probed_at").GetString();
        Assert.NotNull(probedAt);
        Assert.Equal(
            new DateTimeOffset(2026, 12, 5, 13, 20, 0, TimeSpan.Zero),
            DateTimeOffset.Parse(probedAt).ToUniversalTime());

        var cs = root.GetProperty("capabilities").GetProperty("code_search");
        Assert.Equal("disabled", cs.GetProperty("state").GetString());
        Assert.Equal(Route, cs.GetProperty("probe").GetProperty("route").GetString());
        Assert.Equal(404, cs.GetProperty("probe").GetProperty("status").GetInt32());
        Assert.Equal("not served (HTTP 404)", cs.GetProperty("hint").GetString());
    }

    [Fact]
    public void Payload_available_probe_omits_null_status()
    {
        var report = new CapabilitiesReport(
            DateTimeOffset.UtcNow,
            [new CapabilityProbeResult("code_search", CapabilityState.Available, Route, null, "route served (HTTP 2xx)")]);

        using var doc = JsonDocument.Parse(ForgejoCapabilitiesResource.BuildPayload(report));
        var cs = doc.RootElement.GetProperty("capabilities").GetProperty("code_search");

        Assert.Equal("available", cs.GetProperty("state").GetString());
        Assert.Equal(Route, cs.GetProperty("probe").GetProperty("route").GetString());
        // WhenWritingNull: a null status is omitted, not serialized as null.
        Assert.False(cs.GetProperty("probe").TryGetProperty("status", out _));
    }

    [Fact]
    public void Payload_unknown_probe_carries_state_and_status()
    {
        var report = new CapabilitiesReport(
            DateTimeOffset.UtcNow,
            [new CapabilityProbeResult("code_search", CapabilityState.Unknown, Route, 503, "upstream unavailable")]);

        using var doc = JsonDocument.Parse(ForgejoCapabilitiesResource.BuildPayload(report));
        var cs = doc.RootElement.GetProperty("capabilities").GetProperty("code_search");

        Assert.Equal("unknown", cs.GetProperty("state").GetString());
        Assert.Equal(503, cs.GetProperty("probe").GetProperty("status").GetInt32());
        Assert.Equal("upstream unavailable", cs.GetProperty("hint").GetString());
    }

    [Fact]
    public void Payload_rejects_null_report()
        => Assert.Throws<ArgumentNullException>(
            () => ForgejoCapabilitiesResource.BuildPayload(null!));
}