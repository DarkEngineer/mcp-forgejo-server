namespace Forgejo.Tests;

using System.Net.Http;
using System.Net;
using System.Text;
using Forgejo.Mcp;
using Forgejo.Client;
using Xunit;
using StatusCode = System.Net.HttpStatusCode;

/// <summary>
/// MCP tool-surface tests for <c>list_org_repos</c> (issue #43).
///
/// Wire contract (verified via the instance's swagger + live probes,
/// 2026-12-05, git.home.internal 17.0.2+gitea-1.22.0):
/// - <c>GET /orgs/{org}/repos?page=&amp;limit=</c> answers the bare
///   Repository[] array (same shape as the other list endpoints — NOT
///   the {ok, data[]} search envelope).
/// - The endpoint sends no <c>x-total-count</c> header and no Link
///   header on this build → total is typically null.
/// - An unknown or invisible org answers 404
///   (<c>{"message":"GetOrgByName",...}</c>) → typed <c>org_not_found</c>,
///   not the generic <c>not_found</c>.
/// - <c>include_private</c> is NOT a parameter of this endpoint on the
///   current build (swagger carries only org/page/limit); the flag is
///   forwarded verbatim for forward compatibility and ignored by the
///   instance (verified live: identical response with or without it).
///
/// Acceptance criteria covered: basic hit, empty result (no error),
/// limit clamp at both ends, unknown org → org_not_found, include_private
/// pass-through (present AND absent-when-omitted), fail-fast validation
/// with zero HTTP, total-from-header passthrough.
/// </summary>
public class ForgejoMcpOrgReposToolSurfaceTests
{
    private static (ForgejoMcpToolSurface surface, TestHttpHandler handler) Build(
        IEnumerable<HttpResponseMessage>? responses = null)
    {
        var handler = new TestHttpHandler(responses);
        var client = new ForgejoClient(
            new Uri("https://git.example.com"),
            ForgejoCredentials.Anonymous(),
            retryBaseDelay: TimeSpan.Zero,
            httpClient: new HttpClient(handler));
        return (new ForgejoMcpToolSurface(client), handler);
    }

    private static HttpResponseMessage Ok(string body)
        => new(StatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(System.Net.HttpStatusCode code, string body = "{}")
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>Wire body matching the live bare-array Repository[] shape.</summary>
    private const string OrgReposJson = """
        [
          {
            "id": 20,
            "name": "mcp-forgejo-server",
            "full_name": "dark-eternity/mcp-forgejo-server",
            "description": "MCP server template for Forgejo (C#, ModelContextProtocol SDK)",
            "private": false,
            "empty": false,
            "fork": false,
            "template": false,
            "owner": { "id": 2, "login": "dark-eternity" },
            "default_branch": "main",
            "language": "C#",
            "stars_count": 0,
            "forks_count": 0,
            "watchers_count": 4,
            "open_issues_count": 7,
            "created_at": "2026-08-17T19:32:39Z",
            "updated_at": "2026-09-23T22:25:38Z",
            "html_url": "https://git.example.com/dark-eternity/mcp-forgejo-server"
          },
          {
            "id": 14,
            "name": "emberfall",
            "full_name": "dark-eternity/emberfall",
            "description": "Blazor .NET 10 RPG",
            "private": false,
            "empty": false,
            "fork": false,
            "template": false,
            "owner": { "id": 2, "login": "dark-eternity" },
            "default_branch": "main",
            "language": "C#",
            "created_at": "2026-08-20T10:00:00Z",
            "updated_at": "2026-09-20T08:00:00Z",
            "html_url": "https://git.example.com/dark-eternity/emberfall"
          }
        ]
        """;

    // ------------------------------------------------------------------
    // happy path
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListOrgRepos_hit_hits_org_route_and_returns_list_envelope()
    {
        var (surface, handler) = Build(new[] { Ok(OrgReposJson) });

        var json = await surface.ListOrgRepos("dark-eternity");

        var req = handler.Requests.Single();
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/v1/orgs/dark-eternity/repos", req.RequestUri!.AbsolutePath);
        // Default page (1) + default clamped limit (20) on the wire.
        Assert.Matches(@"[?&]page=1(&|$)", req.RequestUri.Query);
        Assert.Matches(@"[?&]limit=20(&|$)", req.RequestUri.Query);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.Equal(2, root.GetProperty("count").GetInt32());
        Assert.Equal(2, root.GetProperty("items").GetArrayLength());
        Assert.Equal("dark-eternity/mcp-forgejo-server",
            root.GetProperty("items")[0].GetProperty("full_name").GetString());
        // Short page (2 < 20) → next_page is null (always present).
        Assert.True(root.GetProperty("next_page").ValueKind == System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task ListOrgRepos_empty_result_returns_empty_items_without_error()
    {
        var (surface, _) = Build(new[] { Ok("[]") });

        var json = await surface.ListOrgRepos("empty-org-xyz");

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.Equal(0, root.GetProperty("count").GetInt32());
        Assert.Equal(0, root.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task ListOrgRepos_total_from_x_total_count_header_is_surfaced()
    {
        // The current build sends no x-total-count on this endpoint, but
        // the client pipeline must surface it when a future build does.
        var handler = new TestHttpHandler();
        handler.EnqueueWithHeaders(
            StatusCode.OK,
            OrgReposJson,
            "application/json",
            ("x-total-count", "18"));
        var client = new ForgejoClient(
            new Uri("https://git.example.com"),
            ForgejoCredentials.Anonymous(),
            retryBaseDelay: TimeSpan.Zero,
            httpClient: new HttpClient(handler));
        var surface = new ForgejoMcpToolSurface(client);

        var json = await surface.ListOrgRepos("dark-eternity");

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(18, doc.RootElement.GetProperty("total").GetInt64());
    }

    // ------------------------------------------------------------------
    // param pass-through + limit clamp
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListOrgRepos_include_private_true_is_forwarded_on_the_wire()
    {
        var (surface, handler) = Build(new[] { Ok(OrgReposJson) });

        await surface.ListOrgRepos("dark-eternity", include_private: true);

        var query = handler.Requests.Single().RequestUri!.Query;
        Assert.Contains("include_private=true", query);
    }

    [Fact]
    public async Task ListOrgRepos_include_private_omitted_and_false_absent_from_the_wire()
    {
        var (surface, handler) = Build(new[] { Ok(OrgReposJson), Ok(OrgReposJson) });

        await surface.ListOrgRepos("dark-eternity");
        await surface.ListOrgRepos("dark-eternity", include_private: false);

        foreach (var req in handler.Requests)
            Assert.DoesNotContain("include_private", req.RequestUri!.Query);
    }

    [Fact]
    public async Task ListOrgRepos_page_passes_through_on_the_wire()
    {
        var (surface, handler) = Build(new[] { Ok(OrgReposJson) });

        await surface.ListOrgRepos("dark-eternity", page: 3);

        Assert.Matches(@"[?&]page=3(&|$)", handler.Requests.Single().RequestUri!.Query);
    }

    [Theory]
    [InlineData(1000)]   // above the cap → 100
    [InlineData(5000)]   // far above the cap → 100
    [InlineData(100)]    // exactly at the cap → unchanged
    public async Task ListOrgRepos_limit_capped_at_100_on_the_wire(int limit)
    {
        var (surface, handler) = Build(new[] { Ok(OrgReposJson) });

        await surface.ListOrgRepos("dark-eternity", limit: limit);

        var query = handler.Requests.Single().RequestUri!.Query;
        Assert.Matches(@"[?&]limit=100(&|$)", query);
    }

    [Theory]
    [InlineData(0)]      // below the floor → 1
    [InlineData(-5)]     // far below the floor → 1
    [InlineData(1)]      // exactly at the floor → unchanged
    public async Task ListOrgRepos_limit_floored_at_1_on_the_wire(int limit)
    {
        var (surface, handler) = Build(new[] { Ok(OrgReposJson) });

        await surface.ListOrgRepos("dark-eternity", limit: limit);

        // limit=1 must not accidentally match limit=10/100 — anchor the
        // pair boundary.
        var query = handler.Requests.Single().RequestUri!.Query;
        Assert.Matches(@"[?&]limit=1(&|$)", query);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public async Task ListOrgRepos_page_below_1_fails_fast_with_invalid_request_and_no_http(int page)
    {
        var (surface, handler) = Build();

        var json = await surface.ListOrgRepos("dark-eternity", page: page);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("invalid_request",
            doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ListOrgRepos_blank_org_fails_fast_with_invalid_request_and_no_http(string org)
    {
        var (surface, handler) = Build();

        var json = await surface.ListOrgRepos(org);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("invalid_request",
            doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(handler.Requests);
    }

    // ------------------------------------------------------------------
    // unknown org → typed org_not_found (NOT the generic not_found)
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListOrgRepos_unknown_org_maps_to_org_not_found_not_not_found()
    {
        var (surface, handler) = Build(new[]
        {
            Status(StatusCode.NotFound,
                """{"message":"GetOrgByName","url":"https://git.example.com/api/swagger","errors":["user redirect does not exist [name: definitely-not-an-org-xyz]"]}""")
        });

        var json = await surface.ListOrgRepos("definitely-not-an-org-xyz");

        // The client still attempted the org route.
        var req = handler.Requests.Single();
        Assert.Equal("/api/v1/orgs/definitely-not-an-org-xyz/repos", req.RequestUri!.AbsolutePath);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("org_not_found", error.GetProperty("code").GetString());
        // The message names the org and explains the visibility angle.
        var message = error.GetProperty("message").GetString()!;
        Assert.Contains("definitely-not-an-org-xyz", message);
        Assert.Contains("not found or not visible", message);
    }
}
