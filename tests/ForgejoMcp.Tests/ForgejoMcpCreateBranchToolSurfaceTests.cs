namespace Forgejo.Tests;

using System.Net.Http;
using System.Text;
using System.Text.Json;
using Forgejo.Mcp;
using Forgejo.Client;
using Xunit;
using StatusCode = System.Net.HttpStatusCode;

/// <summary>
/// MCP tool-surface tests for <c>create_branch</c> (issue #42).
///
/// Wire contract (verified via the instance's swagger + live probes,
/// 2026-12-05, git.home.internal 17.0.2+gitea-1.22.0):
/// - <c>POST /repos/{o}/{n}/branches</c> with
///   <c>{new_branch_name, old_ref_name?}</c> → 201 +
///   <c>{name, commit:{id,message,…}}</c>.
/// - Omitted <c>old_ref_name</c> → the server branches from the default
///   branch HEAD (verified live).
/// - Duplicate branch → 409 <c>{"message":"The branch already exists."}</c>.
/// - Unknown <c>old_ref_name</c> → a bare HTTP 500 with an EMPTY message
///   (verified live) — the client resolves the ref up front (git/refs for
///   branches and tags, git/commits for SHAs) so the typed
///   <c>ref_not_found</c> is possible without hitting that 500.
/// - Invalid branch name → 422 <c>{"message":"[BranchName]: GitRefName"}</c>
///   server-side; the surface pre-validates (git check-ref-format subset)
///   and answers the typed <c>name_invalid</c> with zero HTTP.
///
/// Acceptance criteria covered: hit from SHA / branch / tag / abbreviated
/// SHA, omitted-from default-branch behaviour (no resolution calls),
/// branch_exists with HEAD sha, ref_not_found without a POST, name_invalid
/// fail-fast, 422 pass-through, repo 404 pass-through.
/// </summary>
public class ForgejoMcpCreateBranchToolSurfaceTests
{
    private const string Owner = "dark-eternity";
    private const string Repo = "mcp-forgejo-server";
    private const string Base = "/api/v1/repos/dark-eternity/mcp-forgejo-server";
    private const string Sha = "da2d963b962ff265cb36f0cc1f6872b9c40c5d1f";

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

    private static HttpResponseMessage Status(StatusCode code, string body = "{}")
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>Wire body of the branch endpoints: {name, commit:{id,message,url}}.</summary>
    private static string BranchJson(string name, string commitId = Sha, string message = "tip commit")
        => $$"""
            {
              "name": "{{name}}",
              "commit": {
                "id": "{{commitId}}",
                "message": "{{message}}",
                "url": "https://git.example.com/commit/{{commitId}}"
              }
            }
            """;

    /// <summary>git/commits/{sha} detail body — only the status matters for resolution.</summary>
    private const string CommitJson = """{"sha":"da2d963b962ff265cb36f0cc1f6872b9c40c5d1f","commit":{"message":"tip"}}""";

    /// <summary>git/refs/{heads,tags}/{name} body — an array of refs.</summary>
    private static string RefsJson(string ns, string name)
        => $$$"""[{"ref":"refs/{{{ns}}}/{{{name}}}","object":{"type":"commit","sha":"{{{Sha}}}"}}]""";

    // ------------------------------------------------------------------
    // happy paths: from SHA / branch / tag / abbreviated SHA / omitted
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateBranch_from_full_sha_resolves_via_git_commits_then_posts()
    {
        var (surface, handler) = Build(new[]
        {
            Ok(CommitJson),                       // GET git/commits/{sha}
            Ok(BranchJson("cb-probe")),           // POST /branches → 201
        });

        var json = await surface.CreateBranch(Owner, Repo, "cb-probe", Sha);

        // Sequence: resolve the SHA, then create.
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal($"{Base}/git/commits/{Sha}", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
        Assert.Equal($"{Base}/branches", handler.Requests[1].RequestUri!.AbsolutePath);

        // The POST body carries both fields.
        using var body = JsonDocument.Parse(handler.Bodies[1]);
        Assert.Equal("cb-probe", body.RootElement.GetProperty("new_branch_name").GetString());
        Assert.Equal(Sha, body.RootElement.GetProperty("old_ref_name").GetString());

        // The success envelope is the flat Branch projection.
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.Equal("cb-probe", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal(Sha, doc.RootElement.GetProperty("commit_id").GetString());
        Assert.Equal("tip commit", doc.RootElement.GetProperty("commit_message").GetString());
    }

    [Fact]
    public async Task CreateBranch_from_branch_name_resolves_via_git_refs_heads()
    {
        var (surface, handler) = Build(new[]
        {
            Ok(RefsJson("heads", "main")),        // GET git/refs/heads/main
            Ok(BranchJson("feature/x")),          // POST /branches → 201 (slashed name)
        });

        var json = await surface.CreateBranch(Owner, Repo, "feature/x", "main");

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal($"{Base}/git/refs/heads/main", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal($"{Base}/branches", handler.Requests[1].RequestUri!.AbsolutePath);

        using var body = JsonDocument.Parse(handler.Bodies[1]);
        Assert.Equal("feature/x", body.RootElement.GetProperty("new_branch_name").GetString());
        Assert.Equal("main", body.RootElement.GetProperty("old_ref_name").GetString());

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("feature/x", doc.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task CreateBranch_from_tag_falls_through_heads_to_tags()
    {
        var (surface, handler) = Build(new[]
        {
            Status(StatusCode.NotFound, """{"message":"The target couldn't be found."}"""), // heads
            Ok(RefsJson("tags", "v3.1.2")),      // tags
            Ok(BranchJson("cb-from-tag")),       // POST /branches → 201
        });

        var json = await surface.CreateBranch(Owner, Repo, "cb-from-tag", "v3.1.2");

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal($"{Base}/git/refs/heads/v3.1.2", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal($"{Base}/git/refs/tags/v3.1.2", handler.Requests[1].RequestUri!.AbsolutePath);
        Assert.Equal($"{Base}/branches", handler.Requests[2].RequestUri!.AbsolutePath);

        using var body = JsonDocument.Parse(handler.Bodies[2]);
        Assert.Equal("v3.1.2", body.RootElement.GetProperty("old_ref_name").GetString());

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("cb-from-tag", doc.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task CreateBranch_from_abbreviated_sha_falls_back_to_git_commits()
    {
        const string shortSha = "da2d963";
        var (surface, handler) = Build(new[]
        {
            Status(StatusCode.NotFound, "{}"),    // heads
            Status(StatusCode.NotFound, "{}"),    // tags
            Ok(CommitJson),                       // git/commits/{short}
            Ok(BranchJson("cb-short")),           // POST /branches → 201
        });

        var json = await surface.CreateBranch(Owner, Repo, "cb-short", shortSha);

        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal($"{Base}/git/refs/heads/{shortSha}", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal($"{Base}/git/refs/tags/{shortSha}", handler.Requests[1].RequestUri!.AbsolutePath);
        Assert.Equal($"{Base}/git/commits/{shortSha}", handler.Requests[2].RequestUri!.AbsolutePath);
        Assert.Equal($"{Base}/branches", handler.Requests[3].RequestUri!.AbsolutePath);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("cb-short", doc.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task CreateBranch_from_omitted_posts_without_resolution_and_without_old_ref_name()
    {
        var (surface, handler) = Build(new[] { Ok(BranchJson("cb-default")) });

        var json = await surface.CreateBranch(Owner, Repo, "cb-default");

        // Exactly one HTTP call — no resolution round trips (the server
        // branches from the default branch when old_ref_name is omitted).
        var req = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal($"{Base}/branches", req.RequestUri!.AbsolutePath);

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("cb-default", body.RootElement.GetProperty("new_branch_name").GetString());
        Assert.False(body.RootElement.TryGetProperty("old_ref_name", out _),
            "old_ref_name must be absent from the wire when `from` is omitted");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("cb-default", doc.RootElement.GetProperty("name").GetString());
    }

    // ------------------------------------------------------------------
    // typed errors: ref_not_found / branch_exists / name_invalid
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateBranch_unknown_ref_maps_to_ref_not_found_without_posting()
    {
        var (surface, handler) = Build(new[]
        {
            Status(StatusCode.NotFound, """{"message":"The target couldn't be found."}"""), // heads
            Status(StatusCode.NotFound, """{"message":"The target couldn't be found."}"""), // tags
        });

        var json = await surface.CreateBranch(Owner, Repo, "cb-bad", "definitely-not-a-ref-xyz");

        // Only the two resolution GETs — the POST is never attempted, so
        // the instance's bare-500-on-unknown-ref is never hit.
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("ref_not_found", error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString()!;
        Assert.Contains("definitely-not-a-ref-xyz", message);
        Assert.Contains("branch name, a tag name", message);
    }

    [Fact]
    public async Task CreateBranch_duplicate_maps_to_branch_exists_with_head_sha()
    {
        const string existingSha = "1111111111111111111111111111111111111111";
        var (surface, handler) = Build(new[]
        {
            Ok(RefsJson("heads", "main")),                                          // resolve from
            Status(StatusCode.Conflict, """{"message":"The branch already exists."}"""), // POST → 409
            Ok(BranchJson("cb-dup", existingSha)),                                  // GET /branches/cb-dup
        });

        var json = await surface.CreateBranch(Owner, Repo, "cb-dup", "main");

        // Resolve GET, POST (409), then the best-effort HEAD lookup.
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
        Assert.Equal(HttpMethod.Get, handler.Requests[2].Method);
        Assert.Equal($"{Base}/branches/cb-dup", handler.Requests[2].RequestUri!.AbsolutePath);

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("branch_exists", error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString()!;
        // The acceptance criterion: the HEAD sha is in the message so the
        // caller can decide whether to reuse the existing branch.
        Assert.Contains(existingSha, message);
        Assert.Contains("cb-dup", message);
    }

    [Fact]
    public async Task CreateBranch_duplicate_head_lookup_failure_still_maps_to_branch_exists()
    {
        var (surface, handler) = Build(new[]
        {
            Ok(RefsJson("heads", "main")),                                          // resolve from
            Status(StatusCode.Conflict, """{"message":"The branch already exists."}"""), // POST → 409
            Status(StatusCode.NotFound, "{}"),                                      // HEAD lookup fails
        });

        var json = await surface.CreateBranch(Owner, Repo, "cb-race", "main");

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("branch_exists", error.GetProperty("code").GetString());
        // The racing-delete case is still a branch_exists — no crash.
        Assert.Contains("cb-race", error.GetProperty("message").GetString()!);
    }

    [Theory]
    [InlineData("bad..name")]                       // contains ..
    [InlineData("bad name")]                       // space
    [InlineData("tab\tname")]                      // control character
    [InlineData("foo//bar")]                       // doubled slash
    [InlineData("/foo")]                           // leading slash
    [InlineData("foo/")]                           // trailing slash
    [InlineData("foo.")]                           // trailing dot
    [InlineData("foo.lock")]                       // .lock suffix
    [InlineData("foo@{0}")]                        // @{
    [InlineData("~x")]                             // tilde
    [InlineData("^x")]                             // caret
    [InlineData(":x")]                             // colon
    [InlineData("?x")]                             // question mark
    [InlineData("*x")]                             // asterisk
    [InlineData("[x")]                             // opening bracket
    [InlineData("x\\y")]                           // backslash
    [InlineData("-foo")]                           // leading dash
    [InlineData("@")]                              // single at-sign
    public async Task CreateBranch_invalid_name_maps_to_name_invalid_with_zero_http(string badName)
    {
        var (surface, handler) = Build(); // no responses — any HTTP call would 503

        var json = await surface.CreateBranch(Owner, Repo, badName, "main");

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("name_invalid", error.GetProperty("code").GetString());
        Assert.Empty(handler.Requests); // fail-fast: zero HTTP calls
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateBranch_blank_name_is_invalid_request_not_name_invalid(string blankName)
    {
        // Blank names hit the ThrowIfNullOrWhiteSpace convention (shared
        // with every other tool → invalid_request), not the charset rules.
        var (surface, handler) = Build();

        var json = await surface.CreateBranch(Owner, Repo, blankName, "main");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("invalid_request",
            doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CreateBranch_name_over_255_chars_maps_to_name_invalid_with_zero_http()
    {
        var (surface, handler) = Build();

        var json = await surface.CreateBranch(Owner, Repo, new string('x', 256), "main");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("name_invalid",
            doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CreateBranch_slashed_name_passes_validation_and_reaches_the_wire()
    {
        // feature/x is a VALID name (slashes allowed) — validation must not
        // reject it; the resolution + create proceed.
        var (surface, handler) = Build(new[]
        {
            Ok(RefsJson("heads", "main")),
            Ok(BranchJson("feature/valid")),
        });

        var json = await surface.CreateBranch(Owner, Repo, "feature/valid", "main");

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.Equal("feature/valid", doc.RootElement.GetProperty("name").GetString());
    }

    // ------------------------------------------------------------------
    // server-side errors pass through
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateBranch_server_422_on_name_passes_through_as_http_422()
    {
        var (surface, handler) = Build(new[]
        {
            Ok(RefsJson("heads", "main")),
            Status(StatusCode.UnprocessableEntity, """{"message":"[BranchName]: GitRefName"}"""),
        });

        var json = await surface.CreateBranch(Owner, Repo, "ok-name", "main");

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("http_422", error.GetProperty("code").GetString());
        Assert.Contains("GitRefName", error.GetProperty("message").GetString()!);
    }

    [Fact]
    public async Task CreateBranch_missing_repo_passes_through_as_not_found()
    {
        var (surface, handler) = Build(new[]
        {
            Ok(RefsJson("heads", "main")),
            Status(StatusCode.NotFound, """{"message":"repository does not exist"}"""),
        });

        var json = await surface.CreateBranch(Owner, Repo, "cb-x", "main");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("not_found",
            doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }
}
