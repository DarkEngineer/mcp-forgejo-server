namespace Forgejo.Tests;

using System.Net.Http;
using System.Text;
using System.Text.Json;
using Forgejo.Mcp;
using Forgejo.Client;
using Xunit;
using StatusCode = System.Net.HttpStatusCode;

/// <summary>
/// MCP tool-surface tests for <c>create_release</c> (issue #40).
///
/// Wire contract (verified via the instance's swagger + live probes,
/// 2026-12-05, git.home.internal 17.0.2+gitea-1.22.0):
/// - <c>POST /repos/{o}/{n}/releases</c> with the sparse
///   <c>CreateReleaseOption</c> body <c>{tag_name, name?, body?,
///   draft?, prerelease?, target_commitish?}</c> → 201 + the release
///   document.
/// - Duplicate tag → 409 <c>{"message":"Release has no Tag"}</c> —
///   misleading Gitea wording; the status code is the reliable signal
///   (typed <c>tag_already_exists</c>).
/// - Assets: multipart <c>POST /repos/{o}/{n}/releases/{id}/assets</c>
///   with an <c>attachment</c> file part; the display name is the
///   <c>name</c> QUERY parameter → 201 +
///   <c>{id, name, size, download_count, uuid, browser_download_url,
///   type}</c>. NOT a PUT to the <c>upload_url</c> the release response
///   advertises.
/// - The draft+prerelease combo is allowed on this instance (verified
///   live, 201) — pass-through, never rejected client-side; a stricter
///   build's 422 passes through as <c>http_422</c>.
/// - Per-asset upload failures do NOT abort the release — they land in
///   <c>asset_errors</c> with the typed code <c>upload_failed</c>.
///
/// Acceptance criteria covered (issue #40): sparse/full wire bodies,
/// tag_already_exists, no_permission, 422/404 pass-through, blank-input
/// invalid_request with zero HTTP, multipart asset upload with a temp
/// file, content-type from extension, per-asset failure isolation,
/// missing asset path fail-fast before the release is created.
/// </summary>
public class ForgejoMcpCreateReleaseToolSurfaceTests : IDisposable
{
    private const string Owner = "dark-eternity";
    private const string Repo = "mcp-forgejo-server";
    private const string Base = "/api/v1/repos/dark-eternity/mcp-forgejo-server";

    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var f in _tempFiles)
            try { File.Delete(f); } catch (IOException) { /* best effort */ }
    }

    private static (ForgejoMcpToolSurface surface, TestHttpHandler handler) Build(
        IEnumerable<HttpResponseMessage>? responses = null, int maxRetries = 3)
    {
        var handler = new TestHttpHandler(responses);
        var client = new ForgejoClient(
            new Uri("https://git.example.com"),
            ForgejoCredentials.Anonymous(),
            maxRetries: maxRetries,
            retryBaseDelay: TimeSpan.Zero,
            httpClient: new HttpClient(handler));
        return (new ForgejoMcpToolSurface(client), handler);
    }

    private static HttpResponseMessage Ok(string body)
        => new(StatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(StatusCode code, string body = "{}")
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>Release document as the create/list endpoints answer it.</summary>
    private static string ReleaseJson(long id = 19, string tag = "v9.9.9")
        => $$$"""
            {
              "id": {{{id}}},
              "tag_name": "{{{tag}}}",
              "name": "Probe release",
              "draft": false,
              "prerelease": false,
              "created_at": "2026-12-05T10:00:00Z",
              "published_at": "2026-12-05T10:00:00Z",
              "html_url": "https://git.example.com/dark-eternity/mcp-forgejo-server/releases/{{{id}}}",
              "assets": [],
              "upload_url": "https://git.example.com/api/v1/repos/dark-eternity/mcp-forgejo-server/releases/{{{id}}}/assets",
              "target_commitish": "main"
            }
            """;

    /// <summary>Asset upload response: {id, name, size, download_count, uuid, browser_download_url, type}.</summary>
    private static string AssetJson(long id = 27, string name = "probe.bin", long size = 1024)
        => $$$"""
            {
              "id": {{{id}}},
              "name": "{{{name}}}",
              "size": {{{size}}},
              "download_count": 0,
              "created_at": "2026-12-05T10:00:01Z",
              "uuid": "5508f2b4-0000-0000-0000-000000000027",
              "browser_download_url": "https://git.example.com/attachments/5508f2b4-0000-0000-0000-000000000027",
              "type": "attachment"
            }
            """;

    /// <summary>Writes a temp file with the given bytes and returns its path.</summary>
    private string TempFile(string name, byte[]? bytes = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"create-release-test-{Guid.NewGuid():N}-{name}");
        File.WriteAllBytes(path, bytes ?? Encoding.UTF8.GetBytes("release asset payload\n"));
        _tempFiles.Add(path);
        return path;
    }

    // ------------------------------------------------------------------
    // wire body: sparse vs full
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateRelease_minimal_posts_sparse_body_with_only_tag_name()
    {
        var (surface, handler) = Build([Ok(ReleaseJson())]);

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9");

        Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal($"{Base}/releases", handler.Requests[0].RequestUri!.AbsolutePath);

        // Sparse wire: only tag_name; every optional key stays absent
        // (no "draft":null etc. on the wire).
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("v9.9.9", body.RootElement.GetProperty("tag_name").GetString());
        foreach (var absent in new[] { "name", "body", "draft", "prerelease", "target_commitish" })
            Assert.False(body.RootElement.TryGetProperty(absent, out _), $"optional key '{absent}' must not be sent when unset");

        // Success envelope: {release, assets, asset_errors}.
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
        var release = doc.RootElement.GetProperty("release");
        Assert.Equal(19, release.GetProperty("id").GetInt64());
        Assert.Equal("v9.9.9", release.GetProperty("tag_name").GetString());
        Assert.Equal(0, doc.RootElement.GetProperty("assets").GetArrayLength());
        Assert.Equal(0, doc.RootElement.GetProperty("asset_errors").GetArrayLength());
    }

    [Fact]
    public async Task CreateRelease_full_fields_all_land_on_the_wire()
    {
        var (surface, handler) = Build([Ok(ReleaseJson())]);

        var json = await surface.CreateRelease(
            Owner, Repo, "v9.9.9",
            release_name: "Version 9.9.9",
            body: "Release notes **here**",
            draft: false,
            prerelease: true,
            target_commitish: "main");

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("v9.9.9", body.RootElement.GetProperty("tag_name").GetString());
        Assert.Equal("Version 9.9.9", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("Release notes **here**", body.RootElement.GetProperty("body").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.False, body.RootElement.GetProperty("draft").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.True, body.RootElement.GetProperty("prerelease").ValueKind);
        Assert.Equal("main", body.RootElement.GetProperty("target_commitish").GetString());

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
    }

    [Fact]
    public async Task CreateRelease_draft_plus_prerelease_combo_is_pass_through_not_rejected()
    {
        // Issue #40: "Rejects draft+prerelease combo ONLY if the instance
        // forbids it" — this instance allows it (verified live, 201), so
        // the surface must send the combo and NOT reject it client-side.
        var (surface, handler) = Build([Ok(ReleaseJson())]);

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9-rc1", draft: true, prerelease: true);

        Assert.Single(handler.Requests); // one POST, no client-side rejection
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal(System.Text.Json.JsonValueKind.True, body.RootElement.GetProperty("draft").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.True, body.RootElement.GetProperty("prerelease").ValueKind);

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
    }

    // ------------------------------------------------------------------
    // typed errors
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateRelease_duplicate_tag_409_maps_to_tag_already_exists()
    {
        var (surface, handler) = Build([Status(StatusCode.Conflict, """{"message":"Release has no Tag","url":"https://git.example.com/api/swagger"}""")]);

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9");

        Assert.Single(handler.Requests); // no retry storm, no second call
        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("tag_already_exists", error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString()!;
        Assert.Contains("v9.9.9", message);
        Assert.Contains("already has a release", message);
        // The misleading server wording is called out so the caller is not confused.
        Assert.Contains("Release has no Tag", message);
    }

    [Fact]
    public async Task CreateRelease_403_maps_to_no_permission()
    {
        var (surface, _) = Build([Status(StatusCode.Forbidden, """{"message":"missing write access"}""")]);

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9");

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("no_permission", error.GetProperty("code").GetString());
        Assert.Contains("write permission", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task CreateRelease_404_passes_through_as_not_found()
    {
        var (surface, _) = Build([Status(StatusCode.NotFound, """{"message":"repo not found"}""")]);

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("not_found", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task CreateRelease_422_passes_through_as_http_422()
    {
        // A stricter instance build that forbids the draft+prerelease
        // combo (or any other server-side validation) answers 422 — the
        // surface must pass it through typed, not swallow it.
        var (surface, _) = Build([Status(StatusCode.UnprocessableEntity, """{"message":"[draft]: forbidden with prerelease"}""")]);

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9", draft: true, prerelease: true);

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("http_422", error.GetProperty("code").GetString());
        Assert.Contains("forbidden with prerelease", error.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateRelease_blank_tag_is_invalid_request_with_zero_http(string tag)
    {
        var (surface, handler) = Build();

        var json = await surface.CreateRelease(Owner, Repo, tag);

        Assert.Empty(handler.Requests); // fail fast — no release is created
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("invalid_request", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("", "repo")]
    [InlineData("owner", "")]
    [InlineData(null, "repo")]
    [InlineData("owner", null)]
    public async Task CreateRelease_blank_owner_or_name_is_invalid_request(string? owner, string? repo)
    {
        var (surface, handler) = Build();

        var json = await surface.CreateRelease(owner!, repo!, "v9.9.9");

        Assert.Empty(handler.Requests);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("invalid_request", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    // ------------------------------------------------------------------
    // asset uploads (temp files, issue #40 acceptance)
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateRelease_with_asset_uploads_multipart_after_the_release_is_created()
    {
        var assetPath = TempFile("probe.bin", Enumerable.Range(0, 1024).Select(i => (byte)(i % 251)).ToArray());
        var leaf = Path.GetFileName(assetPath); // what the wire carries as the part filename
        var (surface, handler) = Build([Ok(ReleaseJson(id: 19)), Ok(AssetJson(id: 27, name: leaf, size: 1024))]);

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9", assets: [assetPath]);

        // Sequence: POST /releases, then POST /releases/19/assets.
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal($"{Base}/releases", handler.Requests[0].RequestUri!.AbsolutePath);
        var upload = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, upload.Method);
        Assert.Equal($"{Base}/releases/19/assets", upload.RequestUri!.AbsolutePath);
        // No `name` query parameter when the caller did not override the display name.
        Assert.True(string.IsNullOrEmpty(upload.RequestUri.Query), "expected no query, got: " + upload.RequestUri.Query);

        // Multipart wire: the request content is a form with an
        // `attachment` file part carrying the temp file's bytes. (.NET 10
        // writes Content-Disposition tokens unquoted — RFC 7578-valid;
        // the live acceptance round-trip confirms the server accepts it.)
        Assert.StartsWith("multipart/form-data", upload.Content!.Headers.ContentType!.MediaType);
        var wire = handler.Bodies[1];
        Assert.Contains("name=attachment", wire);
        Assert.Contains("filename=" + leaf, wire);

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
        var assets = doc.RootElement.GetProperty("assets");
        Assert.Equal(1, assets.GetArrayLength());
        Assert.Equal(27, assets[0].GetProperty("id").GetInt64());
        Assert.Equal(leaf, assets[0].GetProperty("name").GetString());
        Assert.Equal(1024, assets[0].GetProperty("size").GetInt64());
        Assert.Contains("browser_download_url", assets[0].ToString());
        Assert.Equal(0, doc.RootElement.GetProperty("asset_errors").GetArrayLength());
    }

    [Theory]
    [InlineData("probe.zip", "application/zip")]
    [InlineData("probe.tar.gz", "application/gzip")]
    [InlineData("notes.md", "text/markdown; charset=utf-8")]
    [InlineData("probe.unknownext", "application/octet-stream")]
    public async Task CreateRelease_asset_content_type_comes_from_the_extension(string fileName, string expectedContentType)
    {
        var assetPath = TempFile(fileName);
        var (surface, handler) = Build([Ok(ReleaseJson()), Ok(AssetJson(name: fileName))]);

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9", assets: [assetPath]);

        Assert.StartsWith("multipart/form-data", handler.Requests[1].Content!.Headers.ContentType!.MediaType);
        Assert.Contains(expectedContentType, handler.Bodies[1]);
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
    }

    [Fact]
    public async Task CreateRelease_missing_asset_path_fails_fast_without_creating_the_release()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"does-not-exist-{Guid.NewGuid():N}.bin");
        var (surface, handler) = Build(); // NO responses queued — any HTTP call would 503

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9", assets: [missing]);

        Assert.Empty(handler.Requests); // zero HTTP: the release is NOT created for a bad path
        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.Contains("asset file not found", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task CreateRelease_asset_upload_failure_does_not_abort_the_release()
    {
        // Issue #40: "per-asset failure surfaces which asset failed
        // without aborting the release" — the release stays, the failure
        // is reported per asset with the typed code `upload_failed`.
        var goodPath = TempFile("good.bin");
        var badPath = TempFile("bad.bin");
        var (surface, handler) = Build(
            [
                Ok(ReleaseJson(id: 19)),                          // POST /releases → 201
                Ok(AssetJson(id: 27, name: "good.bin", size: 22)), // upload good → 201
                Status(StatusCode.InternalServerError, """{"message":"storage hiccup"}"""), // upload bad → 500
            ],
            maxRetries: 0); // deterministic: one upload attempt per asset, no retry loop

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9", assets: [goodPath, badPath]);

        Assert.Equal(3, handler.Requests.Count); // create + upload(good) + upload(bad)

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "the release was created — not an error envelope: " + json);

        // The good upload landed...
        var assets = doc.RootElement.GetProperty("assets");
        Assert.Equal(1, assets.GetArrayLength());
        Assert.Equal(27, assets[0].GetProperty("id").GetInt64());

        // ...and the failure is reported per asset, mapped to the input path.
        var assetErrors = doc.RootElement.GetProperty("asset_errors");
        Assert.Equal(1, assetErrors.GetArrayLength());
        Assert.Equal(badPath, assetErrors[0].GetProperty("path").GetString());
        Assert.Equal("upload_failed", assetErrors[0].GetProperty("code").GetString());
        Assert.Contains("500", assetErrors[0].GetProperty("message").GetString());

        // The release itself survived (id + url present).
        Assert.Equal(19, doc.RootElement.GetProperty("release").GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task CreateRelease_two_assets_one_forbidden_reports_only_the_failed_one()
    {
        var first = TempFile("first.bin");
        var second = TempFile("second.bin");
        var (surface, handler) = Build(
            [Ok(ReleaseJson(id: 19)), Ok(AssetJson(id: 27, name: "first.bin")), Status(StatusCode.Forbidden, """{"message":"attachment quota"}""")],
            maxRetries: 0);

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9", assets: [first, second]);

        Assert.Equal(3, handler.Requests.Count);
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.Equal(1, doc.RootElement.GetProperty("assets").GetArrayLength());
        var assetErrors = doc.RootElement.GetProperty("asset_errors");
        Assert.Equal(1, assetErrors.GetArrayLength());
        Assert.Equal(second, assetErrors[0].GetProperty("path").GetString());
        Assert.Equal("upload_failed", assetErrors[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task CreateRelease_empty_assets_array_creates_without_upload_calls()
    {
        var (surface, handler) = Build([Ok(ReleaseJson())]);

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9", assets: []);

        Assert.Single(handler.Requests); // no upload requests
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.Equal(0, doc.RootElement.GetProperty("assets").GetArrayLength());
    }

    [Fact]
    public async Task CreateRelease_blank_entry_in_assets_is_invalid_request_with_zero_http()
    {
        var goodPath = TempFile("good.bin");
        var (surface, handler) = Build(); // no responses queued

        var json = await surface.CreateRelease(Owner, Repo, "v9.9.9", assets: [goodPath, "  "]);

        Assert.Empty(handler.Requests); // blank entry aborts before any HTTP
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("invalid_request", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }
}