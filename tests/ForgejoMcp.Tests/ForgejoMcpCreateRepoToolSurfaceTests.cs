namespace Forgejo.Tests;

using System.Net.Http;
using System.Text;
using System.Text.Json;
using Forgejo.Mcp;
using Forgejo.Client;
using Xunit;
using StatusCode = System.Net.HttpStatusCode;

/// <summary>
/// MCP tool-surface tests for <c>create_repo</c> / <c>fork_repo</c> /
/// <c>update_repo</c> (issue #41).
///
/// Wire contract (verified via the instance's swagger + live probes,
/// 2026-12-05, git.home.internal 17.0.2+gitea-1.22.0):
/// - Create: <c>POST /user/repos</c> (user route) or
///   <c>POST /orgs/{org}/repos</c> (org route — picked from the
///   owner-vs-login comparison via <c>GET /user</c>) with the sparse
///   <c>CreateRepoOption</c> body → 201 + full Repository document.
///   Duplicate name → 409
///   <c>{"message":"The repository with the same name already exists."}</c>
///   → typed <c>repo_exists</c>. The instance accepts uppercase names
///   (verified live) — the client-side charset check is a fail-fast
///   courtesy mapped to the shared <c>name_invalid</c> code.
/// - Fork: <c>POST /repos/{o}/{n}/forks</c> with <c>{organization?}</c>
///   → 202 + forked Repository document (synchronous on this instance
///   despite the 202). Existing fork → 409
///   <c>{"message":"repository is already forked by user [uname: …,
///   repo path: …, fork path: …]"}</c> → typed <c>fork_exists</c>
///   carrying the fork's path + browser url (never a bare 409 crash).
/// - Settings: <c>PATCH /repos/{o}/{n}</c> with the sparse
///   <c>EditRepoOption</c> body → 200 + updated Repository document.
///   Zero fields → <c>no_fields</c> (invalid_request, zero HTTP). Rename
///   collision → 422 <c>{"message":"repository already exists [uname: …,
///   name: …]"}</c> → typed <c>name_taken</c>; other 422s pass through.
///
/// Acceptance criteria covered (issue #41): route selection (user vs
/// org), sparse/full wire bodies, name charset 1–100 with zero HTTP,
/// repo_exists, fork_exists with the fork's url, no_fields, name_taken,
/// 403/404/422 pass-through, blank-input invalid_request.
/// </summary>
public class ForgejoMcpCreateRepoToolSurfaceTests
{
    private const string Owner = "dark-eternity";
    private const string Repo = "mcp-forgejo-server";
    private const string Base = "/api/v1/repos/dark-eternity/mcp-forgejo-server";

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

    /// <summary>Created/forked/updated repository document as the endpoints answer it.</summary>
    private static string RepoJson(
        long id = 33, string name = "cb41-accept-1", bool fork = false, string? description = null)
        => $$$"""
            {
              "id": {{{id}}},
              "name": "{{{name}}}",
              "full_name": "hermes-agent/{{{name}}}",
              "description": {{{(description is null ? "null" : "\"" + description + "\"")}}},
              "private": false,
              "empty": true,
              "fork": {{{(fork ? "true" : "false")}}},
              "default_branch": "main",
              "html_url": "https://git.example.com/hermes-agent/{{{name}}}",
              "created_at": "2026-12-05T12:00:00Z",
              "updated_at": "2026-12-05T12:00:00Z"
            }
            """;

    /// <summary>The authenticated user document (GET /user).</summary>
    private const string UserJson = """{"id":1,"login":"hermes-agent","full_name":"Hermes Agent"}""";

    // ------------------------------------------------------------------
    // create_repo — route selection + wire body
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateRepo_without_owner_posts_to_the_user_route_with_sparse_body()
    {
        var (surface, handler) = Build([Ok(RepoJson())]);

        var json = await surface.CreateRepo(name: "cb41-accept-1");

        // No owner → straight to POST /user/repos (no GET /user needed).
        Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal("/api/v1/user/repos", handler.Requests[0].RequestUri!.AbsolutePath);

        // Sparse wire: only name; optional keys stay absent.
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("cb41-accept-1", body.RootElement.GetProperty("name").GetString());
        foreach (var absent in new[] { "description", "private", "auto_init", "default_branch" })
            Assert.False(body.RootElement.TryGetProperty(absent, out _), $"optional key '{absent}' must not be sent when unset");

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.Equal(33, doc.RootElement.GetProperty("id").GetInt64());
        Assert.Equal("hermes-agent/cb41-accept-1", doc.RootElement.GetProperty("full_name").GetString());
    }

    [Fact]
    public async Task CreateRepo_owner_matching_the_authenticated_user_uses_the_user_route()
    {
        // Case-insensitive owner==login → still POST /user/repos (after
        // the GET /user route-resolution call).
        var (surface, handler) = Build([Ok(UserJson), Ok(RepoJson())]);

        var json = await surface.CreateRepo(name: "cb41-accept-1", owner: "Hermes-Agent");

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("/api/v1/user", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
        Assert.Equal("/api/v1/user/repos", handler.Requests[1].RequestUri!.AbsolutePath);

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
    }

    [Fact]
    public async Task CreateRepo_other_owner_uses_the_org_route()
    {
        var (surface, handler) = Build([Ok(UserJson), Ok(RepoJson(name: "new-org-repo"))]);

        var json = await surface.CreateRepo(name: "new-org-repo", owner: Owner);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
        Assert.Equal("/api/v1/orgs/dark-eternity/repos", handler.Requests[1].RequestUri!.AbsolutePath);

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
    }

    [Fact]
    public async Task CreateRepo_full_fields_all_land_on_the_wire()
    {
        var (surface, handler) = Build([Ok(RepoJson())]);

        var json = await surface.CreateRepo(
            name: "cb41-full",
            description: "A probe repo",
            @private: true,
            auto_init: true,
            default_branch: "trunk");

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("cb41-full", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("A probe repo", body.RootElement.GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.True, body.RootElement.GetProperty("private").ValueKind);
        Assert.Equal(JsonValueKind.True, body.RootElement.GetProperty("auto_init").ValueKind);
        Assert.Equal("trunk", body.RootElement.GetProperty("default_branch").GetString());

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
    }

    [Fact]
    public async Task CreateRepo_explicit_private_false_is_sent_it_is_meaningful()
    {
        var (surface, handler) = Build([Ok(RepoJson())]);

        var json = await surface.CreateRepo(name: "cb41-public", @private: false);

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal(JsonValueKind.False, body.RootElement.GetProperty("private").ValueKind);
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
    }

    [Fact]
    public async Task CreateRepo_100_char_name_is_accepted_at_the_boundary()
    {
        var name = new string('a', 100);
        var (surface, handler) = Build([Ok(RepoJson(name: name))]);

        var json = await surface.CreateRepo(name: name);

        Assert.Single(handler.Requests); // validation passed — the call went out
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
    }

    // ------------------------------------------------------------------
    // create_repo — typed errors
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateRepo_duplicate_409_maps_to_repo_exists()
    {
        // owner=org → the client resolves the login first (GET /user),
        // then POSTs to the org route; the 409 lands on the POST.
        var (surface, handler) = Build(
            [
                Ok(UserJson),
                Status(StatusCode.Conflict,
                    """{"message":"The repository with the same name already exists.","url":"https://git.example.com/api/swagger"}"""),
            ]);

        var json = await surface.CreateRepo(name: "cb41-accept-1", owner: Owner);

        Assert.Equal(2, handler.Requests.Count); // GET /user + the POST (no retry storm)
        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("repo_exists", error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString()!;
        Assert.Contains("cb41-accept-1", message);
        Assert.Contains("already exists", message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad name")]
    [InlineData("bad/name")]
    [InlineData("bad!name")]
    [InlineData("bad#name")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901")] // 101 chars
    public async Task CreateRepo_invalid_names_fail_fast_with_zero_http(string name)
    {
        var (surface, handler) = Build(); // no responses queued — any HTTP call would 503

        var json = await surface.CreateRepo(name: name);

        Assert.Empty(handler.Requests); // fail fast — no repo is created
        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        // Blank names → invalid_request; charset violations → the shared
        // name_invalid code (RepoNameInvalidException).
        var code = error.GetProperty("code").GetString();
        Assert.Contains(code, new[] { "invalid_request", "name_invalid" });
        // Non-blank names are quoted back in the error message.
        if (!string.IsNullOrWhiteSpace(name))
            Assert.Contains(name, error.GetProperty("message").GetString() ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateRepo_403_passes_through_as_forbidden()
    {
        // The token cannot create repos in the org — a plain 403 pass-through
        // (repo tools do NOT map 403 to no_permission; that stays scoped to
        // the release tools per issue #40).
        var (surface, _) = Build([Ok(UserJson), Status(StatusCode.Forbidden, """{"message":"you may not create repos here"}""")]);

        var json = await surface.CreateRepo(name: "nope", owner: Owner);

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("forbidden", error.GetProperty("code").GetString());
    }

    // ------------------------------------------------------------------
    // fork_repo
    // ------------------------------------------------------------------

    [Fact]
    public async Task ForkRepo_without_organization_posts_an_empty_json_body()
    {
        var (surface, handler) = Build([Ok(RepoJson(fork: true))]); // 202 on the live wire; the fake answers 200 — the client treats any 2xx the same

        var json = await surface.ForkRepo(Owner, Repo);

        Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal($"{Base}/forks", handler.Requests[0].RequestUri!.AbsolutePath);

        // The instance expects a JSON object — {} when forking to self.
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal(JsonValueKind.Object, body.RootElement.ValueKind);
        Assert.Empty(body.RootElement.EnumerateObject());

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.True(doc.RootElement.GetProperty("fork").GetBoolean());
    }

    [Fact]
    public async Task ForkRepo_with_organization_sends_it_in_the_body()
    {
        var (surface, handler) = Build([Ok(RepoJson(name: "mcp-forgejo-server", fork: true))]);

        var json = await surface.ForkRepo(Owner, Repo, organization: "some-org");

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("some-org", body.RootElement.GetProperty("organization").GetString());
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
    }

    [Fact]
    public async Task ForkRepo_duplicate_409_maps_to_fork_exists_with_the_fork_url()
    {
        // The live 409 body names the fork ("fork path: hermes-agent/x") —
        // the client resolves its browser url with a best-effort GET and
        // carries both in the typed fork_exists error (issue #41: "not a
        // 409 crash").
        var conflict = """{"message":"repository is already forked by user [uname: hermes-agent, repo path: dark-eternity/mcp-forgejo-server, fork path: hermes-agent/mcp-forgejo-server]","url":"https://git.example.com/api/swagger"}""";
        var (surface, handler) = Build([
            Status(StatusCode.Conflict, conflict),
            Ok(RepoJson(name: "mcp-forgejo-server", fork: true)), // the best-effort GET /repos/{fork}
        ]);

        var json = await surface.ForkRepo(Owner, Repo);

        Assert.Equal(2, handler.Requests.Count); // the 409 + the fork lookup
        Assert.Equal("/api/v1/repos/hermes-agent/mcp-forgejo-server", handler.Requests[1].RequestUri!.AbsolutePath);

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("fork_exists", error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString()!;
        Assert.Contains("hermes-agent/mcp-forgejo-server", message); // the fork path
        Assert.Contains("https://git.example.com/hermes-agent/mcp-forgejo-server", message); // its url
    }

    [Fact]
    public async Task ForkRepo_duplicate_409_without_a_fork_path_still_maps_to_fork_exists()
    {
        // Defensive: a 409 whose body does not name the fork still answers
        // the typed code — no lookup call is made, no crash.
        var conflict = """{"message":"repository is already forked","url":"https://git.example.com/api/swagger"}""";
        var (surface, handler) = Build([Status(StatusCode.Conflict, conflict)]);

        var json = await surface.ForkRepo(Owner, Repo);

        Assert.Single(handler.Requests); // no best-effort lookup when no path was named
        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("fork_exists", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task ForkRepo_404_passes_through_as_not_found()
    {
        var (surface, _) = Build([Status(StatusCode.NotFound, """{"message":"repo not found"}""")]);

        var json = await surface.ForkRepo(Owner, "does-not-exist");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("not_found", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("", "repo")]
    [InlineData("owner", "")]
    [InlineData(null, "repo")]
    [InlineData("owner", null)]
    public async Task ForkRepo_blank_owner_or_repo_is_invalid_request(string? owner, string? repo)
    {
        var (surface, handler) = Build();

        var json = await surface.ForkRepo(owner!, repo!);

        Assert.Empty(handler.Requests);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("invalid_request", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    // ------------------------------------------------------------------
    // update_repo
    // ------------------------------------------------------------------

    [Fact]
    public async Task UpdateRepo_description_only_patches_a_sparse_body()
    {
        var (surface, handler) = Build([Ok(RepoJson(description: "new desc"))]);

        var json = await surface.UpdateRepo(Owner, Repo, description: "new desc");

        Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Patch, handler.Requests[0].Method);
        Assert.Equal(Base, handler.Requests[0].RequestUri!.AbsolutePath);

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("new desc", body.RootElement.GetProperty("description").GetString());
        foreach (var absent in new[] { "name", "private", "default_branch" })
            Assert.False(body.RootElement.TryGetProperty(absent, out _), $"untouched key '{absent}' must not be sent");

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.Equal("new desc", doc.RootElement.GetProperty("description").GetString());
    }

    [Fact]
    public async Task UpdateRepo_all_fields_all_land_on_the_wire()
    {
        var (surface, handler) = Build([Ok(RepoJson())]);

        var json = await surface.UpdateRepo(
            Owner, Repo,
            name: "cb41-renamed",
            description: "updated",
            @private: true,
            default_branch: "trunk");

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("cb41-renamed", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("updated", body.RootElement.GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.True, body.RootElement.GetProperty("private").ValueKind);
        Assert.Equal("trunk", body.RootElement.GetProperty("default_branch").GetString());
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
    }

    [Fact]
    public async Task UpdateRepo_zero_fields_is_no_fields_with_zero_http()
    {
        var (surface, handler) = Build(); // no responses queued — any HTTP call would 503

        var json = await surface.UpdateRepo(Owner, Repo);

        Assert.Empty(handler.Requests); // a zero-field update never reaches the wire
        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.Contains("no_fields", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task UpdateRepo_rename_collision_422_maps_to_name_taken()
    {
        // The live 422 body: {"message":"repository already exists [uname: …, name: …]"}
        var (surface, _) = Build([Status(StatusCode.UnprocessableEntity,
            """{"message":"repository already exists [uname: hermes-agent, name: cb41-accept-1]","url":"https://git.example.com/api/swagger"}""")]);

        var json = await surface.UpdateRepo(Owner, Repo, name: "cb41-accept-1");

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("name_taken", error.GetProperty("code").GetString());
        Assert.Contains("cb41-accept-1", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task UpdateRepo_other_422_passes_through_as_http_422()
    {
        // A 422 unrelated to the name (e.g. a bad default branch) must NOT
        // be mapped to name_taken — only the "repository already exists"
        // wording triggers the typed mapping.
        var (surface, _) = Build([Status(StatusCode.UnprocessableEntity,
            """{"message":"default branch does not exist","url":"https://git.example.com/api/swagger"}""")]);

        var json = await surface.UpdateRepo(Owner, Repo, default_branch: "no-such-branch");

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("http_422", error.GetProperty("code").GetString());
        Assert.Contains("default branch does not exist", error.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("Bad Name")]
    [InlineData("bad/name")]
    [InlineData(".")]
    public async Task UpdateRepo_invalid_new_name_fails_fast_with_name_invalid_and_zero_http(string newName)
    {
        var (surface, handler) = Build(); // no responses queued

        var json = await surface.UpdateRepo(Owner, Repo, name: newName);

        Assert.Empty(handler.Requests);
        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("name_invalid", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task UpdateRepo_404_passes_through_as_not_found()
    {
        var (surface, _) = Build([Status(StatusCode.NotFound, """{"message":"repo not found"}""")]);

        var json = await surface.UpdateRepo(Owner, "does-not-exist", description: "x");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("not_found", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }
}