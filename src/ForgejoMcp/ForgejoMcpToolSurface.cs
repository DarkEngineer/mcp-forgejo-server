using System.ComponentModel;
using Forgejo.Client;
using ModelContextProtocol.Server;

namespace Forgejo.Mcp;

/// <summary>
/// The MCP tool surface of the server: one method per Forgejo operation, all
/// wrapping <see cref="ForgejoClient"/>.
/// </summary>
/// <remarks>
/// Conventions for every tool method:
/// <list type="bullet">
/// <item>Parameters arrive as JSON from the MCP client; names must be
/// <c>snake_case</c> — that is what clients (mcp-inspector, LLM tooling)
/// emit and match against <c>inputSchema</c>.</item>
/// <item>On success the method returns a JSON string serialized with
/// <see cref="ForgejoJson.Default"/> (snake_case property names), so the tool
/// result matches the wire shape of the Forgejo API.</item>
/// <item>On failure the <c>call_tool</c> result carries
/// <c>isError=true</c> with a stable, machine-readable error string
/// (<c>{"error":{"code":...,"message":...}</c>).</item>
/// </list>
/// The hosting app constructs the client from configuration and passes it in
/// (see <c>Program.cs</c>); no tool reads configuration itself so the surface
/// stays unit-testable with fake handlers.
/// </remarks>
[McpServerToolType]
public sealed class ForgejoMcpToolSurface
{
    private readonly ForgejoClient _client;

    public ForgejoMcpToolSurface(ForgejoClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    /// <summary>
    /// Lists the repositories visible to the authenticated identity on the
    /// configured Forgejo instance (backing endpoint: <c>GET /user/repos</c>;
    /// requires an access token).
    /// </summary>
    /// <param name="page">1-based page number; defaults to 1.</param>
    /// <param name="limit">Items per page; the instance default (30) applies when omitted, capped at the instance maximum (50).</param>
    [McpServerTool(Name = "list_repos", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Lists the repositories visible to the authenticated identity (GET /user/repos). Requires an access token. Returns an object with `items` (array of repository objects), `count`, `total` (when the instance reports it) and `next_page` (null when the last page was returned — see the Pagination section of the README).")]
    public async Task<string> ListRepos(
        [Description("1-based page number of the result page to fetch.")] int page = 1,
        [Description("Maximum number of repositories to return in this page (default 30; instance cap 50).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(() =>
            _client.ListRepositoriesAsync(new Page { Number = page, Size = limit ?? 30 }, cancellationToken),
            cancellationToken);

    /// <summary>
    /// Lists the repositories of an organization (backing: <c>GET
    /// /orgs/{org}/repos</c>) — the org-scoped counterpart of
    /// <c>list_repos</c> (user-scoped <c>/user/repos</c>), for enumerating
    /// the repos of another org the token can see on this multi-org
    /// instance (issue #43).
    /// </summary>
    [McpServerTool(Name = "list_org_repos", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Lists the repositories of an organization (GET /orgs/{org}/repos) — the org-scoped counterpart of list_repos (user-scoped /user/repos). `org` is required (no default-user fallback); an unknown or invisible org fails with the typed error `org_not_found` (not `not_found`) — check the login. `include_private` is forwarded to the endpoint verbatim when set (the current build ignores it — verified live: identical response with or without the flag, since the endpoint already returns every repo visible to the token); kept for forward compatibility. `limit` defaults to 20 and is clamped to 1…100, `page` is 1-based. Returns the standard list envelope: `items` (repository objects), `count`, `total` (this endpoint sends no x-total-count header, so `total` is typically null), `next_page`. An empty result is an empty `items` list, not an error.")]
    public async Task<string> ListOrgRepos(
        [Description("Organization login to enumerate (required — there is no default-user fallback; an unknown or invisible org fails with `org_not_found`).")] string org,
        [Description("Forwarded to the endpoint as `include_private=true` when set. The current Forgejo build ignores the flag (verified live — the endpoint returns every repo visible to the token either way); kept for forward compatibility. Optional.")] bool? include_private = null,
        [Description("1-based page number of the result page to fetch (default 1).")] int page = 1,
        [Description("Maximum number of repositories to return per page (default 20; clamped to 1…100).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(org, nameof(org));
            if (page < 1)
                throw new ArgumentOutOfRangeException(nameof(page), page, "page must be >= 1.");
            var clamped = limit switch { null => 20, < 1 => 1, > 100 => 100, _ => limit.Value };
            return await _client.ListOrgRepositoriesAsync(
                org, include_private == true, new Page { Number = page, Size = clamped }, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Gets metadata for a single repository (backing: <c>GET
    /// /repos/{owner}/{name}</c>). The same document is available as the
    /// <c>forgejo://repo/{owner}/{name}</c> resource.
    /// </summary>
    [McpServerTool(Name = "get_repo", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Gets metadata for a single repository (GET /repos/{owner}/{name}): name, full_name, description, owner, default branch, clone URLs, visibility, language, and timestamps. Errors with HTTP 401/403/404 code when the repository is missing or not visible to the token.")]
    public async Task<string> GetRepo(
        [Description("Repository owner: GitHub-style login or organization.")] string owner,
        [Description("Repository name (without the owner).")] string name,
        CancellationToken cancellationToken = default)
        => await CallAsync(() => _client.GetRepositoryAsync(owner, name, cancellationToken), cancellationToken);

    /// <summary>
    /// Creates an issue in a repository (mutating; backing:
    /// <c>POST /repos/{owner}/{name}/issues</c>).
    /// </summary>
    [McpServerTool(Name = "create_issue", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Creates a new issue in the given repository (POST /repos/{o}/{n}/issues). `title` is required; `assignees` (usernames) and the milestone (its global `id`, obtainable via `list_milestones`) must already exist on the instance. `labels` accepts either label ids (integers) or label names (strings): the surface resolves names to ids via `list_labels` before posting, because this Forgejo instance rejects label names with HTTP 422 (its create-issue endpoint expects numeric ids, not names). An unresolvable label — neither an existing name nor a parseable id — fails early with code `label_not_found` and a hint to call `list_labels`. Returns the created issue object. Requires write permission.")]
    public async Task<string> CreateIssue(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Issue title (required).")] string title,
        [Description("Issue body in Markdown (optional).")] string? body = null,
        [Description("Label names to attach (resolved to ids via list_labels), or label ids as integers. Each must already exist in the repository; an unknown name fails with `label_not_found`.")] string[]? labels = null,
        [Description("Usernames to assign the issue to; each must exist on the instance.")] string[]? assignees = null,
        [Description("Milestone id to attach, when the repository uses milestones. This is the milestone's global `id` field — not a repository-local `number` (verified live: the wire resolves this value as the global milestone id; a value that is only a repo-local number does not attach). Obtain valid ids via `list_milestones`.")] int? milestone = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            // Validation happens INSIDE the lambda so an invalid argument
            // produces the standard {"error":{...}} payload (CallAsync catches
            // ArgumentException) instead of a protocol-level exception.
            ArgumentException.ThrowIfNullOrWhiteSpace(title, nameof(title));

            // Resolve label names -> ids. Forgejo's create-issue endpoint
            // wants numeric ids (a 422 "cannot unmarshal string into ...
            // CreateIssueOption.labels of type int64" is returned for names),
            // so we normalize here. An entry that is already a bare integer
            // string is treated as an id directly; otherwise we look it up by
            // name in the repo's label set.
            long[] resolvedIds = Array.Empty<long>();
            if (labels is { Length: > 0 })
            {
                var ids = new List<long>(labels.Length);
                var names = new List<string>();
                foreach (var entry in labels)
                {
                    if (entry is null)
                        // Skip nulls rather than fail the whole request.
                        continue;
                    if (long.TryParse(entry, out var id))
                    {
                        ids.Add(id);
                    }
                    else
                    {
                        names.Add(entry);
                    }
                }

                // Only hit the API when there's at least one name to resolve;
                // a pure-id request needs no label lookup.
                if (names.Count > 0)
                {
                    var known = await _client.ListLabelsAsync(owner, name, cancellationToken).ConfigureAwait(false);
                    var byName = known
                        .Where(l => l is not null && l!.Name is not null)
                        .ToDictionary(l => l!.Name!, l => l!.Id, StringComparer.Ordinal);
                    foreach (var nameToResolve in names)
                    {
                        if (byName.TryGetValue(nameToResolve, out var resolved))
                        {
                            ids.Add(resolved);
                        }
                        else
                        {
                            // Machine-detectable code so an agent can branch on it
                            // (see issue #12's "validate early" requirement).
                            throw new ArgumentException(
                                "label_not_found: label '" + nameToResolve + "' does not exist on " +
                                owner + "/" + name + ". Call list_labels first to see the available names and ids.",
                                nameof(labels));
                        }
                    }
                }
                resolvedIds = ids.ToArray();
            }

            var request = new CreateIssueRequest
            {
                Title = title,
                Body = body,
                Labels = resolvedIds,
                Assignees = assignees ?? Array.Empty<string>(),
                Milestone = milestone,
            };
            return await _client.CreateIssueAsync(owner, name, request, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Lists issues of a repository (backing:
    /// <c>GET /repos/{owner}/{name}/issues</c>). Forgejo includes pull
    /// requests in the issue list; use <c>list_pull_requests</c> for the
    /// dedicated pulls endpoint.
    /// </summary>
    [McpServerTool(Name = "list_issues", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Lists the issues of a repository (GET /repos/{o}/{n}/issues). Filter by `state` (open/closed/all), `assigned_by` and `label`. Note: Forgejo includes pull requests in the issue list; use list_pull_requests for the dedicated endpoint. Returns `items`, `count`, `total`, `next_page`.")]
    public async Task<string> ListIssues(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Issue state filter: `open`, `closed`, or `all` (default `open`).")] string state = "open",
        [Description("Filter issues assigned to these usernames.")] string[]? assigned_by = null,
        [Description("Filter issues with any of these label names.")] string[]? label = null,
        [Description("1-based page number of the result page to fetch.")] int page = 1,
        [Description("Maximum number of issues to return in this page (default 30; instance cap 50).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(() => _client.ListIssuesAsync(
            owner, name,
            new IssueListOptions { State = state, AssignedBy = assigned_by ?? [], Labels = label ?? [] },
            new Page { Number = page, Size = limit ?? 30 }, cancellationToken), cancellationToken);

    /// <summary>
    /// Lists pull requests of a repository (backing:
    /// <c>GET /repos/{owner}/{name}/pulls</c>).
    /// </summary>
    [McpServerTool(Name = "list_pull_requests", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Lists the pull requests of a repository (GET /repos/{o}/{n}/pulls). Filter by `state` (open/closed/all), `assigned_by` and `label`. Returns `items`, `count`, `total`, `next_page`.")]
    public async Task<string> ListPullRequests(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("PR issue-state filter: `open`, `closed`, or `all` (default `open`).")] string state = "open",
        [Description("Filter PRs assigned to these usernames.")] string[]? assigned_by = null,
        [Description("Filter PRs with any of these label names.")] string[]? label = null,
        [Description("1-based page number of the result page to fetch.")] int page = 1,
        [Description("Maximum number of pull requests to return in this page (default 30; instance cap 50).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(() => _client.ListPullRequestsAsync(
            owner, name,
            new IssueListOptions { State = state, AssignedBy = assigned_by ?? [], Labels = label ?? [] },
            new Page { Number = page, Size = limit ?? 30 }, cancellationToken), cancellationToken);

    /// <summary>
    /// Reads the raw content of a file in a repository (backing:
    /// <c>GET /repos/{owner}/{name}/raw/{path}?ref=...</c>). Text files come
    /// back with the decoded string in <c>text</c>; binary payloads report
    /// <c>size</c> and <c>content_type</c> with <c>text</c> left empty.
    /// </summary>
    [McpServerTool(Name = "get_file", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Reads the raw content of a single file (GET /repos/{o}/{n}/raw/{path}). `branch` defaults to the repository's default branch. Returns `{path, size, content_type, text}` — `text` is populated when the payload decodes as UTF-8.")]
    public async Task<string> GetFile(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Path of the file in the repository, e.g. `README.md`.")] string path,
        [Description("Branch (or tag/SHA) to read from; the repository default branch when omitted.")] string? branch = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            var file = await _client.GetFileContentAsync(owner, name, path, branch, cancellationToken).ConfigureAwait(false);
            // `bytes` is intentionally out of the MCP payload — it would be
            // base64 bloat for a protocol whose content channel is text.
            return new
            {
                path = file.Path,
                size = file.Size,
                content_type = file.ContentType,
                text = file.Text,
            };
        }, cancellationToken);

    /// <summary>
    /// Lists commits of a repository (backing:
    /// <c>GET /repos/{owner}/{name}/commits</c>).
    /// </summary>
    [McpServerTool(Name = "list_commits", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Lists the commits of a repository (GET /repos/{o}/{n}/commits), newest first. `branch` defaults to the repository's default branch. Returns `items` (commit objects: sha, url — the API URL of the commit, pointing at the same endpoint `get_commit` resolves against, html_url — the repo commit page, created_at, commit.message/author/committer, author, committer), `count`, `total`, `next_page`.")]
    public async Task<string> ListCommits(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Branch to list commits of; the repository default branch when omitted.")] string? branch = null,
        [Description("1-based page number of the result page to fetch.")] int page = 1,
        [Description("Maximum number of commits to return in this page (default 30; instance cap 50).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(() => _client.ListCommitsAsync(
            owner, name,
            new Page { Number = page, Size = limit ?? 30 },
            new CommitListOptions { Branch = branch },
            cancellationToken), cancellationToken);

    /// <summary>
    /// Gets a single commit by SHA (full or short) (backing:
    /// <c>GET /repos/{owner}/{name}/git/commits/{sha}</c> — the Forgejo
    /// git-data route; the canonical <c>/commits/{sha}</c> route is 404
    /// \u201cpage not found\u201d for valid SHAs on the acceptance instance).
    /// </summary>
    /// <remarks>
    /// The response echoes the full <c>sha</c> even when a short one was
    /// requested, carries inline <c>stats</c> ({total, additions, deletions})
    /// and per-file <c>files</c> ({filename, status}) — no per-file churn and
    /// no per-file patch on this instance. The PGP signature block inside
    /// <c>commit.verification</c> is intentionally dropped by the client model
    /// so it does not bloat every payload.
    /// </remarks>
    [McpServerTool(Name = "get_commit", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Gets one commit by SHA (GET /repos/{o}/{n}/git/commits/{sha}; the canonical /commits/{sha} route is not served on the acceptance instance). `sha` accepts a 7\u201340 hex full or short SHA — the response always echoes the full sha. Returns `sha`, `created`, `html_url`, `author`/`committer` (Forgejo accounts), `commit` (message, author, committer), `parents` (list of {sha, url}), `stats` ({total, additions, deletions}) and `files` ({filename, status: added|removed|modified}; per-file churn/patches are not reported by this instance). Errors with code `invalid_request` for a malformed SHA (no HTTP call is made) and `not_found` (HTTP 404) for an unknown SHA.")]
    public async Task<string> GetCommit(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Commit SHA, full or short (7\u201340 hex characters).")] string sha,
        CancellationToken cancellationToken = default)
        => await CallAsync(() => _client.GetCommitAsync(owner, name, sha, cancellationToken), cancellationToken);

    /// <summary>
    /// Gets a single issue by its repository index (backing:
    /// <c>GET /repos/{owner}/{name}/issues/{index}</c>). Forgejo's issue
    /// endpoint also returns pull requests, so this is the unified form.
    /// </summary>
    [McpServerTool(Name = "get_issue", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Gets one issue by number (GET /repos/{o}/{n}/issues/{index}): id, number, title, body, state, labels, milestone, assignees, created_at, updated_at, html_url. Errors with code `not_found` (HTTP 404) when the issue number does not exist.")]
    public Task<string> GetIssue(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Issue number within the repository (>= 1).")] int index,
        CancellationToken cancellationToken = default)
        => CallAsync(() => _client.GetIssueAsync(owner, name, index, cancellationToken), cancellationToken);

    /// <summary>
    /// Gets a single pull request (backing:
    /// <c>GET /repos/{owner}/{name}/pulls/{index}</c>).
    /// </summary>
    [McpServerTool(Name = "get_pull_request", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Gets one pull request by number (GET /repos/{o}/{n}/pulls/{index}): id, number, title, body, state, merged, merged_at, base/head refs, labels, milestone, assignees, comments count, timestamps, html_url. Errors with code `not_found` (HTTP 404) when the PR number does not exist.")]
    public Task<string> GetPullRequest(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Pull request number within the repository (>= 1).")] int index,
        CancellationToken cancellationToken = default)
        => CallAsync(() => _client.GetPullRequestAsync(owner, name, index, cancellationToken), cancellationToken);

    /// <summary>
    /// Lists the changed files of a pull request (backing:
    /// <c>GET /repos/{owner}/{name}/pulls/{index}/files</c>). With
    /// <c>show_diff</c> the combined unified patch is fetched in one extra
    /// call (<c>GET /repos/{owner}/{name}/pulls/{index}.diff</c>) and returned
    /// as the <c>diff</c> field — no N+1 per-file requests.
    /// </summary>
    [McpServerTool(Name = "get_pull_request_files", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Lists the files changed by a pull request (GET /repos/{o}/{n}/pulls/{index}/files): each entry has filename, status, additions, deletions, changes, and patch (omitted when the instance omits per-file patches). Set `show_diff` to true to also receive the combined unified diff as text in the `diff` field (one extra round trip, fetched via .diff). Returns `{files, diff?}`. Errors with code `not_found` (HTTP 404) when the PR number does not exist.")]
    public async Task<string> GetPullRequestFiles(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Pull request number within the repository (>= 1).")] int index,
        [Description("Also fetch the combined unified diff as text in the `diff` field (one extra call to .diff). Defaults to false.")] bool show_diff = false,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            var files = await _client.GetPullRequestFilesAsync(owner, name, index, cancellationToken).ConfigureAwait(false);
            var diff = show_diff
                ? await _client.GetPullRequestDiffAsync(owner, name, index, cancellationToken).ConfigureAwait(false)
                : null;
            return new { files, diff };
        }, cancellationToken);

    /// <summary>
    /// Lists the releases of a repository (backing:
    /// <c>GET /repos/{owner}/{name}/releases</c>). Asset metadata only —
    /// bodies are never fetched.
    /// </summary>
    [McpServerTool(Name = "list_releases", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Lists the releases of a repository (GET /repos/{o}/{n}/releases): each entry has tag_name, name, body, draft, prerelease, created_at, published_at, html_url, and assets (name, url, size only — asset bodies are never fetched). Paged: pass `page` and `limit`; continue with the returned `next_page` while it is non-null.")]
    public Task<string> ListReleases(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("1-based page number of the result page to fetch.")] int page = 1,
        [Description("Maximum number of releases to return in this page (default 30; instance cap 50).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => CallAsync(() => _client.ListReleasesAsync(
            owner, name,
            new Page { Number = page, Size = limit ?? 30 }, cancellationToken), cancellationToken);

    /// <summary>
    /// Creates a repository release and optionally uploads local files as
    /// attachment assets (backing: <c>POST /repos/{o}/{n}/releases</c> +
    /// multipart <c>POST /repos/{o}/{n}/releases/{id}/assets</c>; issue #40).
    /// </summary>
    [McpServerTool(Name = "create_release", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Creates a repository release (POST /repos/{o}/{n}/releases) and optionally uploads local files as attachment assets (multipart POST /repos/{o}/{n}/releases/{id}/assets). `tag_name` is required; when the tag does not exist yet the server creates it from `target_commitish` (default: the repository default branch). `draft`/`prerelease` are pass-through — the draft+prerelease combo is allowed on this instance (verified live); a stricter build's 422 passes through as `http_422`. A tag that already HAS a release → typed `tag_already_exists` (this instance words the 409 \"Release has no Tag\" — misleading; the status code is the signal). A token without write permission → typed `no_permission`. Assets: every path must exist on the MCP server's machine and is read+validated BEFORE the release is created (a bad path → `invalid_request`, zero releases); uploads are binary-safe with the content type derived from the file extension; a failing upload does NOT abort the release — it is reported per asset in `asset_errors` (code `upload_failed`) while successes land in `assets`. Returns `{release, assets[], asset_errors[]}`.")]
    public async Task<string> CreateRelease(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Tag name for the release (e.g. `v1.2.3`). Required. A tag that already has a release fails with the typed `tag_already_exists`.")] string tag_name,
        [Description("Display name for the release (defaults to the tag on the web UI). Optional.")] string? release_name = null,
        [Description("Markdown release notes. Optional.")] string? body = null,
        [Description("Create as draft (not yet public). Pass-through — never rejected client-side. Optional.")] bool? draft = null,
        [Description("Mark as pre-release. Pass-through — the draft+prerelease combo is allowed on this instance. Optional.")] bool? prerelease = null,
        [Description("Branch/tag/commit the tag is created from when it does not exist yet (default: the repository default branch). Optional.")] string? target_commitish = null,
        [Description("Local file paths to upload as release attachments (on the MCP server's machine). Each is validated before the release is created; per-asset upload failures are reported in `asset_errors` without aborting the release. Optional.")] string[]? assets = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner, nameof(owner));
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(name));
            ArgumentException.ThrowIfNullOrWhiteSpace(tag_name, nameof(tag_name));

            // Read + validate ALL asset files BEFORE creating the release:
            // a typo'd path must fail with `invalid_request` and zero HTTP
            // side effects, not leave a half-made release behind.
            var specs = new List<(string RequestedPath, ReleaseAssetSpec Spec)>();
            if (assets is { Length: > 0 })
            {
                foreach (var assetPath in assets)
                {
                    ArgumentException.ThrowIfNullOrWhiteSpace(assetPath);
                    if (!File.Exists(assetPath))
                        throw new ArgumentException(
                            $"asset file not found: '{assetPath}' (paths are local to the MCP server's machine).", nameof(assets));
                    var bytes = await File.ReadAllBytesAsync(assetPath, cancellationToken).ConfigureAwait(false);
                    specs.Add((assetPath, new ReleaseAssetSpec
                    {
                        FileName = Path.GetFileName(assetPath),
                        Bytes = bytes,
                        ContentType = GuessContentType(assetPath),
                    }));
                }
            }

            var req = new CreateReleaseRequest
            {
                TagName = tag_name,
                Name = release_name,
                Body = body,
                Draft = draft,
                Prerelease = prerelease,
                TargetCommitish = target_commitish,
            };
            var release = await _client.CreateReleaseAsync(owner, name, req, cancellationToken).ConfigureAwait(false);

            // Per-asset uploads: a failing upload does NOT abort the release
            // (issue #40 contract) — it lands in `asset_errors` with the
            // typed code `upload_failed` while successes land in `assets`.
            var uploaded = new List<ReleaseAssetUpload>();
            var errors = new List<AssetUploadError>();
            foreach (var (requestedPath, spec) in specs)
            {
                try
                {
                    uploaded.Add(await _client.UploadReleaseAssetAsync(owner, name, release.Id, spec, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    errors.Add(new AssetUploadError
                    {
                        Path = requestedPath,
                        Message = e.Message,
                    });
                }
            }

            return new CreateReleaseResult { Release = release, Assets = uploaded, AssetErrors = errors };
        }, cancellationToken);

    /// <summary>
    /// Maps a file extension to a MIME content type for attachment uploads
    /// (issue #40: "respects content-type from extension"). Unknown or
    /// missing extensions default to <c>application/octet-stream</c>
    /// (binary-safe — the bytes travel as-is either way).
    /// </summary>
    private static string GuessContentType(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".zip" => "application/zip",
            ".gz" => "application/gzip",
            ".tgz" => "application/gzip",
            ".tar" => "application/x-tar",
            ".xz" => "application/x-xz",
            ".bz2" => "application/x-bzip2",
            ".7z" => "application/x-7z-compressed",
            ".txt" => "text/plain; charset=utf-8",
            ".md" or ".markdown" => "text/markdown; charset=utf-8",
            ".json" => "application/json",
            ".yaml" or ".yml" => "application/yaml",
            ".xml" => "application/xml",
            ".csv" => "text/csv",
            ".sha256" or ".sha512" or ".sig" or ".asc" => "text/plain; charset=utf-8",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".pdf" => "application/pdf",
            _ => "application/octet-stream",
        };
    }

    // ------------------------------------------------------------------
    // Repository creation / fork / settings (issue #41).
    //
    // Wire (verified live 2026-12-05 — git.home.internal 17.0.2+gitea-1.22.0):
    // - create_repo → POST /user/repos (user) or POST /orgs/{org}/repos (org),
    //   sparse CreateRepoOption body → 201 + full Repository doc. Duplicate
    //   name → 409 → typed `repo_exists`.
    // - fork_repo → POST /repos/{o}/{n}/forks {organization?} → 202 + forked
    //   Repository doc. Existing fork → 409 → typed `fork_exists` carrying
    //   the fork's path + browser url (not a 409 crash).
    // - update_repo → PATCH /repos/{o}/{n}, sparse EditRepoOption → 200 +
    //   updated Repository doc. Zero fields → `no_fields` (zero HTTP). Rename
    //   collision → 422 "repository already exists" → typed `name_taken`.
    // ------------------------------------------------------------------

    /// <summary>
    /// Creates a repository (backing: <c>POST /user/repos</c> or
    /// <c>POST /orgs/{org}/repos</c> — the route is picked from
    /// <c>owner</c>). Issue #41.
    /// </summary>
    [McpServerTool(Name = "create_repo", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Creates a repository (POST /user/repos for the authenticated user, POST /orgs/{org}/repos for any other owner — the route is picked automatically from `owner`, which is optional and defaults to the authenticated user). `name` is required and validated client-side: letters, digits, `.`, `_`, `-`; 1–100 characters (the instance itself accepts uppercase names — verified live — so the check is a fail-fast courtesy, not the server's rule) → `name_invalid` with zero HTTP. A name that already exists under that owner → typed `repo_exists` (409). Optional: `description`, `private` (true/false — sent only when supplied), `auto_init` (seed a README so the repo is not empty), `default_branch`. Returns the full created repository document (id, full_name, default_branch, html_url, empty, fork, …). Requires permission to create repos under the owner (a 403/404 passes through as `forbidden`/`not_found`).")]
    public async Task<string> CreateRepo(
        [Description("Repository name (required). Letters, digits, `.`, `_`, `-`; 1–100 characters — validated client-side (`name_invalid`, zero HTTP). A duplicate name under that owner → `repo_exists`.")] string name,
        [Description("Owner login for the new repository: omit (or pass the authenticated user's login) to create under the user; pass an organization login to create there. Optional — defaults to the authenticated user.")] string? owner = null,
        [Description("Short description for the repository (optional).")] string? description = null,
        [Description("Create the repository private. Sent only when supplied — an explicit `false` means public. Optional.")] bool? @private = null,
        [Description("Initialize the repository with a README so it is not empty (optional).")] bool? auto_init = null,
        [Description("Initial default branch name, typically used together with `auto_init` (optional; the instance default applies otherwise).")] string? default_branch = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(name));
            ValidateRepoName(name);
            var req = new CreateRepoRequest
            {
                Name = name,
                Description = description,
                Private = @private,
                AutoInit = auto_init,
                DefaultBranch = default_branch,
            };
            return await _client.CreateRepositoryAsync(owner, req, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Forks a repository (backing: <c>POST /repos/{owner}/{repo}/forks</c>;
    /// 202 + the forked Repository document on this instance). Issue #41.
    /// </summary>
    [McpServerTool(Name = "fork_repo", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Forks a repository (POST /repos/{o}/{n}/forks). Without `organization` the fork lands in the authenticated user's namespace; with it, in that organization (the token must be allowed to create repos there). The instance answers 202 with the forked repository document (a synchronous response despite the 202 — verified live 2026-12-05); the document has `full_name`, `fork=true`, `html_url`, … An identity that has ALREADY forked the source fails with the typed `fork_exists` carrying the existing fork's path and browser url — reuse it or delete it first (never a bare 409 crash). An unknown source repo → `not_found`.")]
    public async Task<string> ForkRepo(
        [Description("Repository owner of the SOURCE repository to fork.")] string owner,
        [Description("Repository name of the SOURCE repository to fork.")] string repo,
        [Description("Organization to fork into (optional — omit to fork into the authenticated user's namespace; the token must be allowed to create repos in that org).")] string? organization = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner, nameof(owner));
            ArgumentException.ThrowIfNullOrWhiteSpace(repo, nameof(repo));
            return await _client.ForkRepositoryAsync(owner, repo, organization, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Updates repository settings (backing: <c>PATCH /repos/{owner}/{repo}</c>,
    /// sparse <c>EditRepoOption</c>). Issue #41.
    /// </summary>
    [McpServerTool(Name = "update_repo", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Updates repository settings (PATCH /repos/{o}/{n}). Set at least one of `name` (rename), `description` (an empty string clears it), `private`, `default_branch`; a zero-field call is rejected with code `no_fields` before any HTTP call. Only the supplied fields change — the sparse body carries nothing else. A rename onto a name that already exists under that owner → typed `name_taken` (422 \"repository already exists\"); other server-side 422s pass through as `http_422`. Returns the updated repository document. Requires admin permission on the repository.")]
    public async Task<string> UpdateRepo(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string repo,
        [Description("New repository name (rename; optional). Validated client-side like `create_repo.name`; a collision → `name_taken`.")] string? name = null,
        [Description("New description (optional; an empty string clears the description).")] string? description = null,
        [Description("Set the private flag (optional — sent only when supplied; an explicit `false` means public).")] bool? @private = null,
        [Description("New default branch (optional; must exist in the repository).")] string? default_branch = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner, nameof(owner));
            ArgumentException.ThrowIfNullOrWhiteSpace(repo, nameof(repo));

            // Zero-field update is invalid — reject before any HTTP call
            // (the client repeats this check as a backstop for direct callers).
            if (string.IsNullOrWhiteSpace(name)
                && string.IsNullOrWhiteSpace(description)
                && @private is null
                && string.IsNullOrWhiteSpace(default_branch))
            {
                throw new ArgumentException(
                    "no_fields: provide at least one of name, description, private, default_branch (a zero-field update is not allowed).",
                    nameof(repo));
            }
            if (!string.IsNullOrWhiteSpace(name))
                ValidateRepoName(name!);

            var req = new UpdateRepoRequest
            {
                Name = name,
                Description = description,
                Private = @private,
                DefaultBranch = default_branch,
            };
            return await _client.UpdateRepositoryAsync(owner, repo, req, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Validates a repository name against the issue #41 charset rules
    /// (letters, digits, <c>.</c>, <c>_</c>, <c>-</c>; 1–100 characters).
    /// Throws <see cref="RepoNameInvalidException"/> — mapped to the shared
    /// <c>name_invalid</c> error — before any HTTP call is made. The
    /// instance itself is MORE permissive (it accepts and preserves
    /// uppercase names — verified live 2026-12-05); this check is a
    /// fail-fast courtesy so malformed names never reach the wire, and a
    /// server-side rejection still passes through as <c>http_422</c>.
    /// </summary>
    private static void ValidateRepoName(string name)
    {
        void Fail(string rule) => throw new RepoNameInvalidException(name, rule,
            $"Invalid repository name '{name}': {rule}");

        if (name.Length == 0) Fail("must not be empty.");
        if (name.Length > 100) Fail("must be at most 100 characters.");
        if (name is "." or "..") Fail("must not be '.' or '..' (reserved by the instance).");
        if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            Fail("must contain only letters, digits, '.', '_' and '-'.");
    }

    /// <summary>
    /// Lists the contents of a repository directory (backing:
    /// <c>GET /repos/{owner}/{name}/contents/{path}</c>). The flat directory
    /// listing an agent needs to navigate a repo without guessing filenames.
    /// </summary>
    [McpServerTool(Name = "list_file_tree", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Lists the entries of a repository directory (GET /repos/{o}/{n}/contents/{path}): each entry has name, type (file/dir/symlink), path, sha, size, html_url. `path` is the directory relative to the repository root (empty or omitted = root); this is the file-browser endpoint, not a recursive tree. `branch` defaults to the repository's default branch. Returns `{path, entries}`.")]
    public async Task<string> ListFileTree(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Directory path relative to the repository root (empty = root).")] string? path = null,
        [Description("Branch (or tag/SHA) to list from; the repository default branch when omitted.")] string? branch = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            var entries = await _client.ListFileTreeAsync(owner, name, path, branch, cancellationToken).ConfigureAwait(false);
            return new
            {
                path = (path ?? string.Empty).TrimStart('/'),
                entries,
            };
        }, cancellationToken);

    /// <summary>
    /// Lists the repository's branches (backing:
    /// <c>GET /repos/{owner}/{name}/branches</c>). Each entry carries the
    /// branch name plus the tip commit id and the first line of the tip
    /// commit message — enough to see what each branch points at without
    /// another call.
    /// </summary>
    [McpServerTool(Name = "list_branches", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Lists the branches of a repository (GET /repos/{o}/{n}/branches): each entry has `name`, `commit_id` (full SHA of the tip commit), `commit_message` (first line of the tip commit subject), and `commit_url`. Not paged — a branch list is small by nature. Errors with code `not_found` (HTTP 404) when the repo is missing or not visible to the token.")]
    public async Task<string> ListBranches(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            var branches = await _client.ListBranchesAsync(owner, name, cancellationToken).ConfigureAwait(false);
            return branches;
        }, cancellationToken);

    /// <summary>
    /// Gets a single branch (backing: <c>GET /repos/{o}/{n}/branches/{name}</c>).
    /// Returns the same shape as one entry of <c>list_branches</c>.
    /// </summary>
    [McpServerTool(Name = "get_branch", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Gets one branch (GET /repos/{o}/{n}/branches/{name}): `name`, `commit_id`, `commit_message` (first line of the tip commit subject), `commit_url`. Branch names may contain slashes (e.g. `feature/x`). Errors with code `not_found` (HTTP 404) when the branch or repo does not exist for this token.")]
    public async Task<string> GetBranch(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Branch name (e.g. `main`, `feature/x`).")] string branch,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(branch, nameof(branch));
            return await _client.GetBranchAsync(owner, name, branch, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Creates a new branch (backing: <c>POST /repos/{o}/{n}/branches</c>).
    /// </summary>
    [McpServerTool(Name = "create_branch", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Creates a new branch in a repository (POST /repos/{o}/{n}/branches). `from` is the ref to branch from: a branch name, a tag name, a full 40-hex SHA, or an abbreviated SHA (7+ hex digits); omit it to branch from the repository's default branch (verified live). `from` is resolved client-side first — the instance answers an unknown ref with a bare HTTP 500 — so an unresolvable ref fails with the typed `ref_not_found` without attempting the create. An existing branch fails with the typed `branch_exists` and the current HEAD sha of that branch in the message, so the caller can decide whether to reuse it. The branch name is validated client-side (git check-ref-format rules: no whitespace/control chars, no `..`, no `~^:?*[\\\\`, no leading/trailing or doubled slashes, no `@{`, no trailing dot, no `.lock` suffix, no leading dash, not a single `@`, 1–255 chars) → `name_invalid` with zero HTTP; the instance re-validates server-side (422 passes through). Returns the created branch object (name + tip commit). Requires write permission.")]
    public async Task<string> CreateBranch(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Name of the new branch (may contain `/` for nested names, e.g. `feature/x`). Validated client-side against git ref-name rules → `name_invalid`.")] string branch,
        [Description("Ref to branch from: a branch name, a tag name, a full 40-hex-digit SHA, or an abbreviated SHA (7+ hex digits). Omit to branch from the repository default branch. Unresolvable → typed `ref_not_found`. Optional.")] string? from = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner, nameof(owner));
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(name));
            ArgumentException.ThrowIfNullOrWhiteSpace(branch, nameof(branch));
            ValidateBranchName(branch);
            return await _client.CreateBranchAsync(owner, name, branch, from, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Validates a branch name against the git check-ref-format subset
    /// (issue #42). Throws <see cref="BranchNameInvalidException"/> with
    /// the typed <c>name_invalid</c> error before any HTTP call is made.
    /// </summary>
    private static void ValidateBranchName(string branch)
    {
        void Fail(string rule) => throw new BranchNameInvalidException(branch, rule,
            $"Invalid branch name '{branch}': {rule}.");

        if (branch.Length == 0) Fail("must not be empty.");
        if (branch.Length > 255) Fail("must be at most 255 characters.");
        if (branch.Any(c => c <= ' ' || c == '\u007f')) Fail("must not contain spaces or control characters.");
        if (branch.Contains("..")) Fail("must not contain '..'.");
        if (branch.IndexOfAny(['~', '^', ':', '?', '*', '[', '\\']) >= 0) Fail("must not contain ~ ^ : ? * [ or \\\\ .");
        if (branch.StartsWith('/') || branch.EndsWith('/')) Fail("must not start or end with '/'.");
        if (branch.Contains("//")) Fail("must not contain '//'.");
        if (branch.Contains("@{")) Fail("must not contain '@{'.");
        if (branch.EndsWith(".")) Fail("must not end with '.'.");
        if (branch.EndsWith(".lock")) Fail("must not end with '.lock'.");
        if (branch.StartsWith('-')) Fail("must not start with '-'.");
        if (branch == "@") Fail("must not be a single '@'.");
    }

    /// <summary>
    /// Lists the repository's issue labels (backing:
    /// <c>GET /repos/{owner}/{name}/labels</c>). Each entry carries id, name,
    /// colour, description — the id is what <c>update_issue</c> needs for its
    /// `labels` / `add_label_ids` / `remove_label_ids` arguments.
    /// </summary>
    [McpServerTool(Name = "list_labels", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Lists the labels of a repository (GET /repos/{o}/{n}/labels): each entry has `id`, `name`, `color`, `description`. Use `id` when mutating labels via `update_issue` (which takes label ids, not names). Not paged — a repo's label set is small by nature. Errors with code `not_found` (HTTP 404) when the repo is missing or not visible.")]
    public async Task<string> ListLabels(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            return await _client.ListLabelsAsync(owner, name, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Creates an issue label (backing: <c>POST /repos/{owner}/{name}/labels</c>).
    /// Idempotent by name: the MCP surface checks the existing label set first
    /// and, on collision, returns
    /// <c>{created:false, existing:{id,name,color,description}}</c> without
    /// creating a duplicate — covers both the case where the API would 201 a
    /// colliding name (this acceptance instance) and the case where the API
    /// 409s it (other Forgejo/Gitea flavours).
    /// </summary>
    [McpServerTool(Name = "create_label", Destructive = true, Idempotent = true, OpenWorld = true, ReadOnly = false)]
    [Description("Creates a label in the given repository (POST /repos/{o}/{n}/labels). `name` and `color` (#rrggbb hex) are required; `description` is optional. Idempotency by name: if a label with the same `name` already exists the tool returns `{created:false, existing:{id,name,color,description}}` without creating a duplicate, regardless of whether the instance would otherwise answer 201 or 409. On success returns `{created:true, label:{…}}` with the full label object. Errors with `not_found` (404) when the repo is missing.")]
    public async Task<string> CreateLabel(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Label name (required). Distinct per repository.")] string labelName,
        [Description("Label colour in #rrggbb hex (required).")] string color,
        [Description("Human-readable description (optional).")] string? description = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(labelName, nameof(labelName));
            ArgumentException.ThrowIfNullOrWhiteSpace(color, nameof(color));
            // Idempotency by name. The acceptance instance does not enforce
            // uniqueness on POST /labels (it answers 201 and creates a
            // duplicate), so we detect the collision ourselves by listing
            // first. On flavours that DO enforce uniqueness this path also
            // works — the pre-check finds the existing label before a 409.
            var existingLabels = await _client.ListLabelsAsync(owner, name, cancellationToken).ConfigureAwait(false);
            var existing = existingLabels.FirstOrDefault(l =>
                string.Equals(l?.Name, labelName, StringComparison.Ordinal));
            if (existing is not null)
            {
                return new CreateLabelResult
                {
                    Created = false,
                    Existing = new LabelView
                    {
                        Id = existing.Id,
                        Name = existing.Name,
                        Color = existing.Color,
                        Description = existing.Description,
                    },
                };
            }
            var req = new CreateLabelRequest
            {
                Name = labelName,
                Color = color,
                Description = description,
            };
            var created = await _client.CreateLabelAsync(owner, name, req, cancellationToken).ConfigureAwait(false);
            return new CreateLabelResult
            {
                Created = true,
                Existing = null,
                Label = new LabelView
                {
                    Id = created.Id,
                    Name = created.Name,
                    Color = created.Color,
                    Description = created.Description,
                },
            };
        }, cancellationToken);

    /// <summary>
    /// Updates a repository label — rename, recolor and/or re-describe
    /// (backing: <c>PATCH /repos/{owner}/{name}/labels/{labelId}</c>, the
    /// sparse <c>EditLabelOption</c> body). The label is addressed by id or
    /// by name: names are resolved to ids via <c>list_labels</c> first —
    /// the same name→id contract as <c>create_issue</c> — and an unknown
    /// name fails early with <c>label_not_found</c> (no HTTP PATCH is made).
    /// At least one of <c>label_name</c> / <c>color</c> / <c>description</c>
    /// must be present; a zero-field update is rejected with
    /// <c>no_fields</c> before any HTTP call.
    /// </summary>
    [McpServerTool(Name = "update_label", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Updates a repository label (PATCH /repos/{o}/{n}/labels/{id}). `label` is the target: a label id (integer) or a label name — names are resolved via list_labels, and an unknown name fails early with code `label_not_found` (same name→id contract as create_issue). Set at least one of `label_name` (rename), `color` (#rrggbb hex) and `description`; a call with none of them is rejected with code `no_fields` before any HTTP call. Only the supplied fields change — the sparse body carries nothing else. Returns the updated label object (id, name, color, description). Errors: `label_not_found` / `no_fields` (invalid_request, no HTTP made), `not_found` (404) when the repo or label id is missing. Verified against the acceptance instance 2026-11-25 (route + wire via its swagger: PATCH /repos/{o}/{n}/labels/{id}, integer id path parameter).")]
    public async Task<string> UpdateLabel(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("The label to update: a label id (integer) or a label name; names are resolved via list_labels (unknown name → `label_not_found`).")] string label,
        [Description("New label name (rename; optional).")] string? label_name = null,
        [Description("New label color in #rrggbb hex (optional).")] string? color = null,
        [Description("New label description (optional).")] string? description = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner, nameof(owner));
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(name));
            ArgumentException.ThrowIfNullOrWhiteSpace(label, nameof(label));

            // A zero-field update is invalid no matter which label was
            // addressed — reject before the name→id resolution so no HTTP
            // call (not even the list) is made. The client repeats this
            // check as a backstop for direct callers.
            if (string.IsNullOrWhiteSpace(label_name)
                && string.IsNullOrWhiteSpace(color)
                && string.IsNullOrWhiteSpace(description))
            {
                throw new ArgumentException(
                    "no_fields: provide at least one of label_name, color, description (a zero-field update is not allowed).",
                    nameof(label));
            }

            // Name→id resolution (same contract as create_issue): a bare
            // integer string is an id; anything else is looked up by name.
            long labelId;
            if (long.TryParse(label, out var asId) && asId > 0)
            {
                labelId = asId;
            }
            else
            {
                var known = await _client.ListLabelsAsync(owner, name, cancellationToken).ConfigureAwait(false);
                var byName = known
                    .Where(l => l is not null && l!.Name is not null)
                    .ToDictionary(l => l!.Name!, l => l!.Id, StringComparer.Ordinal);
                if (!byName.TryGetValue(label, out labelId))
                {
                    // Machine-detectable code so an agent can branch on it.
                    throw new ArgumentException(
                        "label_not_found: label '" + label + "' does not exist on " +
                        owner + "/" + name + ". Call list_labels first to see the available names and ids.",
                        nameof(label));
                }
            }

            return await _client.UpdateLabelAsync(owner, name, labelId,
                new UpdateLabelRequest
                {
                    Name = label_name,
                    Color = color,
                    Description = description,
                }, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Deletes a repository label (backing:
    /// <c>DELETE /repos/{owner}/{name}/labels/{labelId}</c> → 204). The
    /// label is addressed by id or by name (names resolve via
    /// <c>list_labels</c>; unknown names fail with <c>label_not_found</c>
    /// before any HTTP call — the typed not-found path). The acceptance
    /// instance answers 204 even for unknown numeric ids (idempotent
    /// delete), so name-based addressing is the documented, typed path.
    /// </summary>
    [McpServerTool(Name = "delete_label", Destructive = true, Idempotent = true, OpenWorld = true, ReadOnly = false)]
    [Description("Deletes a repository label (DELETE /repos/{o}/{n}/labels/{id} → 204). `label` is the target: a label id (integer) or a label name — names are resolved via list_labels, and an unknown name fails early with code `label_not_found` (no HTTP DELETE is made). Idempotent per the issue #39 contract: the typed not-found answer for an unknown label is `label_not_found`, not an unhandled exception. On success returns `{ok:true, deleted:<the address used>}`. Errors: `label_not_found` (invalid_request, no HTTP made), `not_found` (404) when the repo is missing. Verified against the acceptance instance 2026-11-25 (its swagger: DELETE /repos/{o}/{n}/labels/{id}, integer id path parameter; the instance answers 204 — idempotently — even for unknown ids).")]
    public async Task<string> DeleteLabel(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("The label to delete: a label id (integer) or a label name; names are resolved via list_labels (unknown name → `label_not_found`).")] string label,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner, nameof(owner));
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(name));
            ArgumentException.ThrowIfNullOrWhiteSpace(label, nameof(label));

            long labelId;
            if (long.TryParse(label, out var asId) && asId > 0)
            {
                labelId = asId;
            }
            else
            {
                var known = await _client.ListLabelsAsync(owner, name, cancellationToken).ConfigureAwait(false);
                var byName = known
                    .Where(l => l is not null && l!.Name is not null)
                    .ToDictionary(l => l!.Name!, l => l!.Id, StringComparer.Ordinal);
                if (!byName.TryGetValue(label, out labelId))
                {
                    throw new ArgumentException(
                        "label_not_found: label '" + label + "' does not exist on " +
                        owner + "/" + name + ". Call list_labels first to see the available names and ids.",
                        nameof(label));
                }
            }

            await _client.DeleteLabelAsync(owner, name, labelId, cancellationToken).ConfigureAwait(false);
            return new { ok = true, deleted = label };
        }, cancellationToken);

    /// <summary>
    /// Updates an issue in a repository (backing:
    /// <c>PATCH /repos/{owner}/{name}/issues/{index}</c>).
    /// <em>PATCH</em> — not POST, not PUT: the acceptance instance rejects
    /// both POST and PUT with 405 and advertises <c>Allow: GET, PATCH,
    /// <c>DELETE</c>; PATCH returns 201. See the <c>update_issue</c> notes in
    /// the README's "Mutacje i idempotentność (Tier 2)" section.
    /// </summary>
    [McpServerTool(Name = "update_issue", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Updates a repository issue (PATCH /repos/{o}/{n}/issues/{index}). Only the supplied fields are modified. `index` is the issue number shown in the UI — the same number `list_issues` returns, not a global id. Accepted fields: `title`, `body`, `state` (open|closed), `assignees` (list of logins), `clear_assignees` (explicit true to unassign — empty `assignees` without the flag is dropped rather than transmitted), `milestone_id`, `labels` (list of label IDs = replace the set), `add_label_ids` (list of IDs to add), `remove_label_ids` (list of IDs to remove). At least one field must be present. Errors with `not_found` (404) when the issue doesn't exist, `unauthorized` (401) / `forbidden` (403) for auth, and `http_405` if a future instance build rejects PATCH (fallback to POST/PUT is out of scope — this build's instance requires PATCH).")]
    public async Task<string> UpdateIssue(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Issue number within the repository (>= 1) — the same number `list_issues` shows in `number`.")] int index,
        [Description("New title (optional; omit to keep).")] string? title = null,
        [Description("New body in Markdown (optional; omit to keep).")] string? body = null,
        [Description("New state: `open` or `closed` (optional).")] string? state = null,
        [Description("New assignee logins (set semantics: the issue ends up with exactly these; omit / null to keep).")] string[]? assignees = null,
        [Description("Explicit opt-in to clear the assignees to zero. Without this flag, an empty `assignees` list is dropped rather than transmitted, to avoid accidental unassignment.")] bool clear_assignees = false,
        [Description("Milestone id to set (optional) — the milestone's global `id`, not a repository-local number. Obtain valid ids via `list_milestones`; the same value `create_issue.milestone` expects.")] long? milestone_id = null,
        [Description("Label ids to set (set semantics: the issue ends up with exactly these; caller must call `list_labels` first to obtain ids).")] long[]? labels = null,
        [Description("Label ids to ADD (incremental).")] long[]? add_label_ids = null,
        [Description("Label ids to REMOVE (incremental).")] long[]? remove_label_ids = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner, nameof(owner));
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(name));
            if (index < 1)
                throw new ArgumentException("index must be >= 1.", nameof(index));
            if (state is not null && state.Length > 0
                && !state.Equals("open", StringComparison.Ordinal)
                && !state.Equals("closed", StringComparison.Ordinal))
                throw new ArgumentException("state must be 'open' or 'closed'.", nameof(state));
            if (clear_assignees && assignees is { Length: > 0 })
                throw new ArgumentException("clear_assignees=true cannot be combined with a non-empty assignees list.", nameof(clear_assignees));

            var req = new UpdateIssueRequest
            {
                Title = title,
                Body = body,
                State = state,
                Assignees = assignees ?? [],
                ClearAssignees = clear_assignees,
                MilestoneId = milestone_id,
                Labels = labels,
                AddLabelIds = add_label_ids,
                RemoveLabelIds = remove_label_ids,
            };
            return await _client.UpdateIssueAsync(owner, name, index, req, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Adds a Markdown comment to an issue (or PR) — backing:
    /// <c>POST /repos/{o}/{n}/issues/{index}/comments</c>.
    /// </summary>
    [McpServerTool(Name = "add_issue_comment", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Adds a comment to an issue or PR (POST /repos/{o}/{n}/issues/{index}/comments). The wire field is `content` per the README's wording, and the acceptance instance expects the request body key to be `body` (422 `[Body]: Required` when we sent `content`) — this tool uses `content` at the tool boundary and sends it as `body` on the wire. Returns the created comment object with `id`, `user`, `created_at`, `html_url`.")]
    public async Task<string> AddIssueComment(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Issue number within the repository (>= 1).")] int index,
        [Description("Comment body in Markdown (required).")] string content,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(content, nameof(content));
            var req = new AddIssueCommentRequest { Body = content };
            return await _client.AddIssueCommentAsync(owner, name, index, req, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Adds a Markdown comment to a <b>pull request</b>. Forgejo treats PRs as
    /// issues, so the only difference from <see cref="AddIssueComment"/> is that
    /// <c>index</c> is the PR number. This reuses the existing comment plumbing
    /// end-to-end (validation, the <c>CallAsync</c> envelope, the
    /// <c>content</c>→<c>body</c> wire mapping, the client call) by delegating
    /// straight to it — no duplicated logic.
    /// </summary>
    [McpServerTool(Name = "add_pr_comment", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Adds a comment to a pull request (POST /repos/{o}/{n}/issues/{index}/comments) — PRs are treated as issues on Forgejo, so this is the same endpoint and wire as `add_issue_comment`; `index` is the PR number shown in the UI. The tool boundary takes `content` (Markdown), the wire sends it as `body` (this instance 422s the `content` key with `[Body]: Required`). Returns the created comment object with `id`, `user`, `created_at`, `html_url`.")]
    public Task<string> AddPrComment(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("PR number within the repository (>= 1).")] int index,
        [Description("Comment body in Markdown (required).")] string content,
        CancellationToken cancellationToken = default)
        => AddIssueComment(owner, name, index, content, cancellationToken);

    /// <summary>
    /// Creates a pull request (backing: <c>POST /repos/{o}/{n}/pulls</c>).
    /// Minimal surface — no labels/assignees/milestone selection, per the
    /// task scope. Returns the full created PR document.
    /// </summary>
    [McpServerTool(Name = "create_pull_request", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Creates a pull request in the given repository (POST /repos/{o}/{n}/pulls). `title`, `base` (target branch), `head` (source branch or `owner:branch` for cross-repo) are required; `body` (Markdown) and `draft` (bool) are optional. No labels/assignees/milestone — the surface is deliberately minimal. On success returns the created PR's identity: `id`, `number`, `html_url`, `state`, `draft`, `title`, `base_ref`, `head_ref`, `created_at`. Missing branch: the acceptance instance answers 404 (some flavours 422) with its `errors[]` body — the result is an error envelope with code `not_found` / `http_422`, the server's message verbatim, and a hint to check both branches with `list_branches`.")]
    public async Task<string> CreatePullRequest(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("PR title (required).")] string title,
        [Description("Target branch name (required).")] string @base,
        [Description("Source branch — bare name for same-repo `base` or `owner:branch` for cross-repo (required).")] string head,
        [Description("PR body in Markdown (optional).")] string? body = null,
        [Description("Open as draft (optional, defaults to false on the wire).")] bool? draft = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(title, "title");
            ArgumentException.ThrowIfNullOrWhiteSpace(@base, "base");
            ArgumentException.ThrowIfNullOrWhiteSpace(head, "head");
            var req = new CreatePullRequestRequest
            {
                Title = title,
                Body = body,
                Base = @base,
                Head = head,
                Draft = draft,
            };
            try
            {
                var created = await _client.CreatePullRequestAsync(owner, name, req, cancellationToken).ConfigureAwait(false);
                return new CreatePullRequestResult
                {
                    Id = created.Id,
                    Number = created.Number,
                    HtmlUrl = created.HtmlUrl,
                    State = created.State,
                    Draft = created.Draft,
                    Title = created.Title,
                    BaseRef = created.Base?.Ref,
                    HeadRef = created.Head?.Ref,
                    CreatedAt = created.CreatedAt,
                };
            }
            catch (ForgejoException e) when (e.StatusCode is 404 or 422)
            {
                // Missing-branch / missing-repo: rethrow with an actionable
                // hint so the standard error envelope (CallAsync → ErrorJson)
                // reports code `not_found` / `http_422` plus the server's
                // verbatim message and a concrete next step the agent can relay.
                var hint = e.StatusCode == 404
                    ? " The `head` or `base` branch does not exist on the instance — verify with list_branches before retrying, and check that `head` has at least one commit not on `base`."
                    : " The PR body/refs were rejected by the server — inspect the server response above and fix the offending field.";
                throw new ForgejoException(e.Message + hint, e.StatusCode, e.ErrorCode, e.ResponseBody, e);
            }
        }, cancellationToken);

    // ------------------------------------------------------------------
    // Milestones (issue #20): list / get (by global id) / create.
    //
    // Wire-shape note (verified live on the acceptance instance, 2026-09-03):
    // milestones carry no repository-local `number` — the identifier is the
    // global `id`, and `GET /repos/{o}/{n}/milestones/{id}` resolves by that
    // id. `list_milestones` returns the API's plain array (like
    // `list_branches` / `list_labels`), not a paged envelope. `due_on` is an
    // ISO-8601 *string* (null when unset).
    // ------------------------------------------------------------------

    /// <summary>
    /// Lists the repository's milestones (backing:
    /// <c>GET /repos/{o}/{n}/milestones</c>). Each entry carries <c>id</c>
    /// (a global id — the API has no repository-local number), <c>title</c>,
    /// <c>description</c>, <c>state</c>, <c>open_issues</c>,
    /// <c>closed_issues</c>, <c>created_at</c>, <c>updated_at</c>,
    /// <c>closed_at</c>, and <c>due_on</c> (ISO-8601 string or null).
    /// </summary>
    [McpServerTool(Name = "list_milestones", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Lists the milestones of a repository (GET /repos/{o}/{n}/milestones): each entry has `id` (a global id — the milestone lookup key; the API reports no repository-local number), `title`, `description`, `state` (open|closed), `open_issues`, `closed_issues`, `created_at`, `updated_at`, `closed_at`, and `due_on` (ISO-8601 string, null when unset). The instance returns a plain JSON array (like list_branches / list_labels). Errors with code `not_found` (HTTP 404) when the repo is missing or not visible to the token.")]
    public async Task<string> ListMilestones(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Maximum number of milestones to request (the instance default applies when omitted). This acceptance instance returns an unpaged plain array and may ignore this value, so do not rely on it as a page size.")] int? limit = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner, nameof(owner));
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(name));
            return await _client.ListMilestonesAsync(owner, name, limit, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Gets a single milestone by its (global) <c>id</c> — backing:
    /// <c>GET /repos/{o}/{n}/milestones/{id}</c>. Returns the same shape as one
    /// entry of <c>list_milestones</c>.
    /// </summary>
    [McpServerTool(Name = "get_milestone", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Gets one milestone (GET /repos/{o}/{n}/milestones/{id}): the same fields as one entry of `list_milestones` — `id` (the global lookup id), `title`, `description`, `state`, `open_issues`, `closed_issues`, `created_at`, `updated_at`, `closed_at`, `due_on`. `id` is the milestone's `id` field (the API has no repository-local `number`); obtain it from `list_milestones`. Errors with code `not_found` (HTTP 404) when the milestone or repo does not exist for this token.")]
    public async Task<string> GetMilestone(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Milestone id (>= 1) — the `id` field of a milestone from `list_milestones` (the API has no repository-local number).")] long id,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner, nameof(owner));
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(name));
            if (id < 1)
                throw new ArgumentException("id must be >= 1 (the milestone's id from list_milestones).", nameof(id));
            return await _client.GetMilestoneAsync(owner, name, id, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Creates a milestone in a repository (mutating; backing:
    /// <c>POST /repos/{o}/{n}/milestones</c>). <c>title</c> is required;
    /// <c>description</c> and <c>due_on</c> (ISO-8601 string) are optional
    /// and omitted from the wire when not supplied.
    /// </summary>
    [McpServerTool(Name = "create_milestone", Destructive = true, Idempotent = true, OpenWorld = true, ReadOnly = false)]
    [Description("Creates a milestone in the given repository (POST /repos/{o}/{n}/milestones). `title` is required; `description` is optional; `due_on` is an optional ISO-8601 date-time string (e.g. 2026-10-01T00:00:00Z) — omitted from the wire when not set. Returns the created milestone object, including its `id` (the global lookup id — use it with `get_milestone`; the API reports no repository-local `number`), `title`, `description`, `state`, `open_issues`, `closed_issues`, `created_at`, `updated_at`, `closed_at`, and `due_on`. Idempotency note: a same-title create may 200 or 422 (duplicate) — a 422 duplicate is an acceptable repeat and is surfaced as a `http_422` error envelope with the server's message. Requires write permission.")]
    public async Task<string> CreateMilestone(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Milestone title (required). Distinct per repository.")] string title,
        [Description("Human-readable description (optional).")] string? description = null,
        [Description("Due date as an ISO-8601 string (optional; omitted from the wire when not supplied).")] string? due_on = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner, nameof(owner));
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(name));
            ArgumentException.ThrowIfNullOrWhiteSpace(title, nameof(title));
            var req = new CreateMilestoneRequest
            {
                Title = title,
                Description = description,
                DueOn = due_on,
            };
            return await _client.CreateMilestoneAsync(owner, name, req, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    // ------------------------------------------------------------------
    // PR-state ops (issue #18): close + merge. Highest-priority gap per
    // #16 — we can create_pull_request but until now had no way to finish
    // the loop. Wire (verified against the acceptance instance):
    //
    //   close_pull_request → PATCH /repos/{o}/{n}/pulls/{index} {"state":"closed"}
    //   merge_pull_request → POST  /repos/{o}/{n}/pulls/{index}/merge {"Do":"…"?,"delete_branch":bool}
    //
    // Gitea's merge success body is the bare merge-commit sha string; the
    // surface projects it (along with a client-observed merged_at, since the
    // wire does not echo one) into the structured result below.
    // ------------------------------------------------------------------

    /// <summary>
    /// Closes a pull request (backing: <c>PATCH /repos/{owner}/{name}/pulls/{index}</c>).
    /// The head branch is preserved — a later <c>merge_pull_request</c> on
    /// the same number is still legal on most Gitea-compatible builds.
    /// Idempotent: closing an already-closed PR is a no-op state check,
    /// not a new action. This is the one intentional annotation divergence
    /// from the standard write pattern (called out in issue #18's README
    /// note).
    /// </summary>
    [McpServerTool(Name = "close_pull_request", Destructive = true, Idempotent = true, OpenWorld = true, ReadOnly = false)]
    [Description("Closes a pull request (PATCH /repos/{o}/{n}/pulls/{index} with state=closed). The PR number `index` is the same one `list_pull_requests` returns; the head branch is left in place (a later `merge_pull_request` on the same number is typically still legal). Idempotent — closing an already-closed PR is a no-op state check, not a new action. On success returns the updated PR document (id, number, state=closed, merged=false typically, base/head refs, …). Errors: `not_found` (404) for an unknown number; `forbidden`/`unauthorized` for auth; `http_405` / `http_422` if an instance build rejects PATCH (this instance accepts it live-verified).")]
    public async Task<string>
        ClosePullRequest(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("PR number within the repository (>= 1) — the same number `list_pull_requests` returns.")] int index,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            return await _client.ClosePullRequestAsync(owner, name, index, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Merges a pull request (backing: <c>POST /repos/{owner}/{name}/pulls/{index}/merge</c> with a <c>Do</c> strategy field).
    /// <c>accept_type</c> (stable MCP parameter — sent as <c>Do</c> on the wire) is
    /// exposed as a tool parameter so squash-vs-rebase
    /// isn't hard-wired — allowed values: <c>merge</c>, <c>rebase</c>,
    /// <c>fastforward</c>, <c>squash</c>. <c>delete_branch</c> defaults to
    /// <c>true</c> for this workflow (no separate branch-deletion tool exists;
    /// issue #18), and is overridable to keep the branch.
    /// </summary>
    [McpServerTool(Name = "merge_pull_request", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Merges a pull request (POST /repos/{o}/{n}/pulls/{index}/merge with a `Do` strategy field). `accept_type` (optional, stable MCP name — sent as `Do` on the wire) is one of `merge` (default when omitted), `rebase`, `fastforward`, or `squash`; `delete_branch` (optional, defaults to `true`) controls whether the source branch is removed after merge. On success the wire returns the new merge commit SHA string; the MCP surface projects it into the `merge_commit` field of the result envelope (plus `number`, `merged=true`, `merged_at` = client-observed timestamp, and `head_ref` for context). Errors: `not_found` (404) for an unknown number, `conflict` (409) for a PR that is not mergeable / is behind the base, `http_422` for a bad strategy or a PR that is not open; a 405 from the instance can carry a *policy* message (e.g. \"not enough approvals\") — that is the instance requiring an approval before merges, not a wire error (issue #45).")]
    public async Task<string>
        MergePullRequest(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("PR number within the repository (>= 1).")] int index,
        [Description("Merge strategy: 'merge' (default when omitted), 'rebase', 'fastforward', or 'squash'. Optional.")] string? accept_type = null,
        [Description("Delete the source branch after merging. Defaults to `true` for this workflow (there is no separate branch-deletion tool yet); set to `false` to keep the branch. Optional.")] bool delete_branch = true,
        [Description("Source (head) branch ref, echoed into the result for context (e.g. `feature/foo`). Optional — the surface uses it purely to populate `head_ref` in the envelope.")] string? head_ref = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            var req = new Forgejo.Client.MergePullRequestRequest
            {
                AcceptType = accept_type,
                DeleteBranch = delete_branch,
            };
            // The Gitea merge endpoint returns just the merge-commit SHA
            // string (or an empty body / a JSON object on some builds).
            // Surface that SHA plus a client-observed merged_at — the wire
            // does not echo one — so the envelope answers "did it merge,
            // and with what result?".
            var sha = await _client.MergePullRequestAsync(owner, name, index, req, cancellationToken).ConfigureAwait(false);
            return new Forgejo.Client.MergePullRequestResult
            {
                Number = index,
                Merged = true,
                MergedAt = DateTime.UtcNow,
                HeadRef = head_ref,
                MergeCommit = sha,
            };
        }, cancellationToken);

    // ------------------------------------------------------------------
    // File-write ops (issue #19): get_file_contents / edit_file / delete_file.

    // ------------------------------------------------------------------

    /// <summary>
    /// Reads one file's metadata + decoded content (backing:
    /// <c>GET /repos/{owner}/{name}/contents/{path}?ref={branch}</c>).
    /// Returns the content-blob SHA (as <c>sha</c>) plus name, path, size,
    /// html_url, and the decoded <c>content</c> string (base64 handled
    /// transparently). The <c>sha</c> is what <c>edit_file</c> (update) and
    /// <c>delete_file</c> must echo back.
    /// </summary>
    [McpServerTool(Name = "get_file_contents", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Reads a single file's metadata + content via GET /repos/{o}/{n}/contents/{path}?ref={branch}. Returns `{sha, name, path, size, html_url, content}` where `sha` is the content-blob SHA (required to update/delete via `edit_file` or `delete_file`) and `content` is the decoded file body (transparently decoded from the wire's base64). `branch` is optional and defaults to the repo's default branch. Errors: `not_found` (404) when the path does not exist on that ref.")]
    public async Task<string>
        GetFileContents(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Repository-relative file path (e.g. `src/Program.cs` or `docs/a.md`). Leading/slash is tolerated.")] string path,
        [Description("Branch / ref to read from. Optional — defaults to the repo's default branch.")] string? branch = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            return await _client.GetFileContentsAsync(owner, name, path, branch, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Creates or updates one file (backing:
    /// <c>POST</c>/<c>PUT /repos/{owner}/{name}/contents/{path}</c>).
    /// When <c>sha</c> is omitted the call is a <c>POST</c> (new file); when
    /// it is provided the call is a <c>PUT</c> (update against that blob SHA).
    /// <c>commit_message</c> is composed when omitted, per the issue #19 spec
    /// (<c>Add {path}</c> for creates, <c>Update {path}</c> for updates).
    /// </summary>
    [McpServerTool(Name = "edit_file", Destructive = true, Idempotent = false, OpenWorld = true, ReadOnly = false)]
    [Description("Creates or updates a single file. Omit `sha` for a new file (POST); provide the content-blob `sha` (from `get_file_contents` or `list_file_tree`) to update an existing file (PUT). `commit_message` is auto-composed when omitted — `Add {path}` for creates, `Update {path}` for updates. `branch` defaults to the repo's default branch when omitted. Returns `{commit_sha, commit_message, commit_html_url, file{sha,name,path,size,content}}`. Content is sent transparently base64-encoded — pass the file body as a plain string, not pre-encoded. Errors: `invalid_request` for blank owner/name/path, `not_found` (404, update against a path that doesn't exist), `conflict` (409, stale sha — re-read the file and retry with the current sha), `forbidden`/`unauthorized` for auth.")]
    public async Task<string>
        EditFile(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Repository-relative file path. Leading slash is tolerated.")] string path,
        [Description("New file content as a plain UTF-8 string (the server encodes to base64 over the wire).")] string content,
        [Description("Content-blob SHA to update against. Omit for CREATE — supply it for UPDATE (from `get_file_contents` or `list_file_tree`).")] string? sha = null,
        [Description("Branch / ref. Optional — defaults to the repo's default branch.")] string? branch = null,
        [Description("Commit message. Optional — auto-composed when omitted (\"Add {path}\" for creates, \"Update {path}\" for updates).")] string? commit_message = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            var isUpdate = !string.IsNullOrWhiteSpace(sha);
            // Per issue #19 the default is `Add {path}` / `Update {path}` — the
            // full repository-relative path (not just the leaf), so the commit
            // message is unambiguous for deep trees. A caller-supplied
            // commit_message always wins.
            var message = string.IsNullOrWhiteSpace(commit_message)
                ? (isUpdate ? $"Update {path}" : $"Add {path}")
                : commit_message;
            return await _client.CreateOrUpdateFileAsync(
                owner, name, path, message, content, sha, branch, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Deletes one file (backing:
    /// <c>DELETE /repos/{owner}/{name}/contents/{path}</c>).
    /// The content-blob SHA is required.
    /// </summary>
    [McpServerTool(Name = "delete_file", Destructive = true, Idempotent = true, OpenWorld = true, ReadOnly = false)]
    [Description("Deletes a single file via DELETE /repos/{o}/{n}/contents/{path}. `sha` is REQUIRED — the content-blob SHA from `get_file_contents` (not the commit sha). `branch` defaults to the repo's default branch. `commit_message` is auto-composed when omitted (\"Delete {path}\"). Idempotent per issue #19: deleting an already-deleted file is a 404, not a new action. Returns `{commit_sha, commit_message, commit_html_url}` (no `file` — the blob is gone). Errors: `invalid_request` for blank owner/name/path/sha, `not_found` (404, file does not exist on that ref), `conflict` (409, stale sha — re-read and retry), `forbidden`/`unauthorized` for auth.")]
    public async Task<string>
        DeleteFile(
        [Description("Repository owner.")] string owner,
        [Description("Repository name.")] string name,
        [Description("Repository-relative file path.")] string path,
        [Description("Content-blob SHA to delete (from `get_file_contents` or `list_file_tree`). REQUIRED.")] string sha,
        [Description("Branch / ref. Optional — defaults to the repo's default branch.")] string? branch = null,
        [Description("Commit message. Optional — auto-composed when omitted (\"Delete {path}\").")] string? commit_message = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            var message = string.IsNullOrWhiteSpace(commit_message)
                ? $"Delete {path}"
                : commit_message;
            return await _client.DeleteFileAsync(
                owner, name, path, sha, message, branch, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    // ------------------------------------------------------------------
    // Search (issue #38): search_repos + search_code.
    //
    // Contract (verified via the instance's swagger + live probes,
    // 2026-11-24, git.home.internal 16.0.3+gitea-1.22.0):
    // - search_repos → GET /repos/search?q=…&sort=…&order=…&limit=…
    //   (served; results scoped to repos the token can see —
    //   anonymous callers get the public subset).
    // - search_code  → GET /repos/search/code?q=…&owner=…&repo=…
    //   (NOT served on this instance — every candidate code-search
    //   route 404s and the swagger carries no such path). The client
    //   maps that 403/404 to SearchDisabledException, which the
    //   CallAsync envelope below turns into the typed `search_disabled`
    //   error instead of a crash (issue #38 acceptance criterion).
    // ------------------------------------------------------------------

    /// <summary>
    /// Searches repositories across the whole instance (backing:
    /// <c>GET /repos/search?q=…</c>) — unlike <c>list_repos</c>
    /// (user-scoped <c>/user/repos</c>), this finds repos in any
    /// organization the token can see.
    /// </summary>
    [McpServerTool(Name = "search_repos", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Searches repositories across the whole instance (GET /repos/search?q=…) — unlike list_repos (user-scoped /user/repos), this finds repos in any org the token can see. `query` is a free-form keyword (matches repo names/descriptions of the repos visible to the token). `sort` is pass-through — one of alpha, created, updated, size, git_size, lfs_size, id, stars, forks (the instance's enum; invalid values 422), `order` is asc or desc, `page` is the 1-based result page (default 1), `limit` defaults to 20 and is clamped to 1…100. Returns the standard list envelope: `items` (repository objects), `count`, `total` (when the instance reports it), `next_page`. An empty result is an empty `items` list, not an error. Errors: `search_disabled` when the instance does not serve the search route (403/404), `invalid_request` for a blank query.")]
    public async Task<string> SearchRepos(
        [Description("Free-form keyword to search repositories by (name/description).")] string query,
        [Description("Sort attribute, pass-through: alpha, created, updated, size, git_size, lfs_size, id, stars, or forks (the instance's enum). Optional.")] string? sort = null,
        [Description("Sort order: asc or desc (the instance default, asc, applies when omitted). Optional.")] string? order = null,
        [Description("1-based page number of the result page to fetch (default 1).")] int page = 1,
        [Description("Maximum number of repositories to return per page (default 20; clamped to 1…100).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(query, nameof(query));
            if (page < 1)
                throw new ArgumentOutOfRangeException(nameof(page), page, "page must be >= 1.");
            var clamped = limit switch { null => 20, < 1 => 1, > 100 => 100, _ => limit.Value };
            return await _client.SearchRepositoriesAsync(query, sort, order, page, clamped, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Searches code (backing: <c>GET /repos/search/code?q=…</c>).
    /// The acceptance instance does not serve this route (verified
    /// 2026-11-24), so against it the tool always answers the typed
    /// <c>search_disabled</c> error; on instances with the
    /// code-search indexer enabled, entries are returned verbatim.
    /// </summary>
    [McpServerTool(Name = "search_code", Destructive = false, Idempotent = true, OpenWorld = true, ReadOnly = true)]
    [Description("Searches code (GET /repos/search/code?q=…). `q` is the code keyword; `owner` and `repo` narrow the search (both optional); `limit` defaults to 20 and is clamped to 1…100. NOTE: this acceptance instance (git.home.internal, Forgejo 16.0.3+gitea-1.22.0) does not serve any code-search route — verified: 404 on /repos/search/code and no code-search path in the instance's swagger — so against it the tool returns the typed error `search_disabled` (do not retry; the capability is off on this build). On instances that run the code-search indexer, results are passed through verbatim as the instance returns them (the per-build entry shape varies), in the standard list envelope (`items`, `count`, `next_page`). The capability state is probed once at server startup — read the `forgejo://capabilities` resource (`capabilities.code_search.state`) before planning code-search-dependent work. Errors: `search_disabled` (route 403/404), `invalid_request` for a blank query.")]
    public async Task<string> SearchCode(
        [Description("Code keyword to search for.")] string q,
        [Description("Restrict the search to this repository owner (optional).")] string? owner = null,
        [Description("Restrict the search to this repository name (optional).")] string? repo = null,
        [Description("Maximum number of results to return (default 20; clamped to 1…100).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => await CallAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(q, nameof(q));
            var clamped = limit switch { null => 20, < 1 => 1, > 100 => 100, _ => limit.Value };
            return await _client.SearchCodeAsync(q, owner, repo, clamped, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    // ------------------------------------------------------------------
    // Error handling: surface a stable, machine-readable error payload
    // instead of throwing (a throw yields a protocol error, which is a
    // different class of failure from "the API told us the object does
    // not exist").
    // ------------------------------------------------------------------

    private static async Task<string> CallAsync<T>(Func<Task<T>> apiCall, CancellationToken cancellationToken)
    {
        try
        {
            var value = await apiCall().ConfigureAwait(false);
            return ForgejoJson.ToJson(value);
        }
        catch (SearchDisabledException e)
        {
            return ErrorJson("search_disabled", e.Message);
        }
        catch (OrgNotFoundException e)
        {
            return ErrorJson("org_not_found", e.Message);
        }
        catch (RefNotFoundException e)
        {
            return ErrorJson("ref_not_found", e.Message);
        }
        catch (BranchExistsException e)
        {
            return ErrorJson("branch_exists", e.Message);
        }
        catch (BranchNameInvalidException e)
        {
            return ErrorJson("name_invalid", e.Message);
        }
        catch (RepoNameInvalidException e)
        {
            // Issue #41: the shared name_invalid code also covers
            // client-side repository-name charset violations.
            return ErrorJson("name_invalid", e.Message);
        }
        catch (RepoExistsException e)
        {
            return ErrorJson("repo_exists", e.Message);
        }
        catch (ForkExistsException e)
        {
            return ErrorJson("fork_exists", e.Message);
        }
        catch (NameTakenException e)
        {
            return ErrorJson("name_taken", e.Message);
        }
        catch (TagAlreadyExistsException e)
        {
            return ErrorJson("tag_already_exists", e.Message);
        }
        catch (NoPermissionException e)
        {
            return ErrorJson("no_permission", e.Message);
        }
        catch (ForgejoException e)
        {
            return ErrorJson(e);
        }
        catch (ArgumentException e)
        {
            return ErrorJson("invalid_request", "Invalid tool input: " + e.Message);
        }
    }

    private static string ErrorJson(string code, string message)
        => ForgejoJson.ToJson(new { error = new { code, message } });

    private static string ErrorJson(ForgejoException e)
    {
        var code = e.StatusCode switch
        {
            null => "transport_error",
            401 => "unauthorized",
            403 => "forbidden",
            404 => "not_found",
            409 => "conflict",
            _ => $"http_{e.StatusCode}",
        };
        var message = $"Forgejo API error: {e.Message}" +
                      (string.IsNullOrEmpty(e.ErrorCode) ? "" : $" (server code: {e.ErrorCode})") +
                      (e.ResponseBody is { Length: > 0 } body ? $"\nServer response: {body.Trim()}" : "");
        return ForgejoJson.ToJson(new { error = new { code, message } });
    }
}
