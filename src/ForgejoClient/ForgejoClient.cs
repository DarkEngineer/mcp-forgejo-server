namespace Forgejo.Client;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>
/// A typed, retrying HTTP client for the Forgejo REST API (v1).
/// </summary>
/// <remarks>
/// Behaviour:
/// <list type="bullet">
/// <item>Auth: access token (<c>Authorization: token *</c> header) or HTTP basic, per
/// <see cref="ForgejoCredentials"/>.</item>
/// <item>Retries: transient failures (HTTP 429, HTTP 5xx, transport errors) are
/// retried up to <c>maxRetries</c> times with exponential backoff; a
/// <c>Retry-After</c> response header (delta or date) takes precedence as the
/// wait for that round.</item>
/// <item>Errors: non-2xx responses (after the retry budget) and transport
/// failures surface as <see cref="ForgejoException"/> carrying status + body.</item>
/// </list>
/// Tests and advanced callers may inject a pre-configured <see cref="HttpClient"/>
/// (e.g. over a fake <see cref="HttpMessageHandler"/>); the client then does not
/// own it and will not dispose it.
/// </remarks>
public sealed class ForgejoClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _baseUrl;
    private readonly ForgejoCredentials _credentials;
    private readonly int _maxRetries;
    private readonly TimeSpan _retryBaseDelay;

    /// <summary>Maximum number of retry attempts after the first request.</summary>
    public int MaxRetries { get; }

    /// <summary>The Forgejo instance this client talks to.</summary>
    public Uri BaseUrl => _baseUrl;

    /// <summary>The credentials in use.</summary>
    public ForgejoCredentials Credentials => _credentials;

    /// <summary>
    /// Creates a client for the Forgejo instance at <paramref name="baseUrl"/>.
    /// </summary>
    /// <param name="baseUrl">Instance root, e.g. <c>https://git.home.internal</c> (a trailing slash is tolerated).</param>
    /// <param name="credentials">Auth material; <see cref="ForgejoCredentials.Anonymous"/> for public data.</param>
    /// <param name="maxRetries">
    /// Retries after the first attempt for transient failures (default 3 ⇒ 4 total attempts).
    /// </param>
    /// <param name="retryBaseDelay">
    /// Base backoff delay: attempt n waits <c>retryBaseDelay * 2^n</c> (default 1s).
    /// <see cref="TimeSpan.Zero"/> disables artificial delays (tests).
    /// </param>
    /// <param name="httpClient">Optional pre-configured HTTP client; when omitted the client creates and owns one.</param>
    /// <exception cref="ArgumentNullException"><paramref name="baseUrl"/> or <paramref name="credentials"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRetries"/> &lt; 0 or <paramref name="retryBaseDelay"/> &lt; 0.</exception>
    public ForgejoClient(
        Uri baseUrl,
        ForgejoCredentials credentials,
        int maxRetries = 3,
        TimeSpan? retryBaseDelay = null,
        HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        ArgumentNullException.ThrowIfNull(credentials);
        if (maxRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(maxRetries), maxRetries, "maxRetries must be >= 0.");
        var baseDelay = retryBaseDelay ?? TimeSpan.FromSeconds(1);
        if (baseDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryBaseDelay), "retryBaseDelay must be >= TimeSpan.Zero.");

        _baseUrl = NormalizeApiRoot(baseUrl);
        _credentials = credentials;
        _maxRetries = maxRetries;
        _retryBaseDelay = baseDelay;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });
        _ownsHttp = httpClient is null;
        MaxRetries = maxRetries;
    }

    // ---------------------------------------------------------------------------
    // Public endpoint surface (wrapped by the MCP tools)
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Lists the repositories visible to the authenticated user — the backing
    /// endpoint of the <c>list_repos</c> MCP tool.
    /// </summary>
    /// <remarks>
    /// Backing call: <c>GET /user/repos</c> (requires a token; unauthenticated
    /// calls fail with 401). The response carries a <c>total_count</c> header
    /// which is surfaced as <see cref="ListResult{T}.Total"/>.
    /// </remarks>
    public Task<ListResult<Repository>> ListRepositoriesAsync(
        Page? page = default,
        CancellationToken ct = default)
    {
        page ??= new Page();
        return SendPagedAsync<Repository>("/user/repos", page.ToQuery(), page, null, ct);
    }

    /// <summary>
    /// Lists the repositories of an organization — the backing endpoint of
    /// the <c>list_org_repos</c> MCP tool (the org-scoped counterpart of
    /// <see cref="ListRepositoriesAsync"/>, which is user-scoped).
    /// </summary>
    /// <remarks>
    /// Backing call: <c>GET /orgs/{org}/repos</c>. On this build the
    /// endpoint does not send an <c>x-total-count</c> header, so
    /// <see cref="ListResult{T}.Total"/> is typically <c>null</c> (verified
    /// live 2026-12-05). An unknown or invisible organization (404) surfaces
    /// as <see cref="OrgNotFoundException"/>, which the MCP surface maps to
    /// the typed <c>org_not_found</c> error. <paramref name="includePrivate"/>
    /// is forwarded verbatim as <c>include_private=true</c> when set; the
    /// current build ignores the flag (verified live: identical response
    /// with or without it — the endpoint already returns every repo visible
    /// to the token) and it is kept for forward compatibility.
    /// </remarks>
    public async Task<ListResult<Repository>> ListOrgRepositoriesAsync(
        string org,
        bool includePrivate = false,
        Page? page = default,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(org);
        page ??= new Page();
        var query = page.ToQuery();
        if (includePrivate)
            query += "&include_private=true";
        try
        {
            return await SendPagedAsync<Repository>(
                $"/orgs/{Uri.EscapeDataString(org)}/repos", query, page, null, ct).ConfigureAwait(false);
        }
        catch (ForgejoException e) when (e.StatusCode == 404)
        {
            // Org-level 404: the organization does not exist or is not
            // visible to the token. Typed so the MCP surface reports
            // `org_not_found` instead of the generic `not_found`
            // (issue #43).
            throw new OrgNotFoundException(
                org,
                $"Organization '{org}' not found or not visible to the token (GET /orgs/{org}/repos -> 404). Check the org login; on this instance orgs and users share the account namespace, so a plain username also resolves here.",
                e.ResponseBody, e);
        }
    }

    /// <summary>
    /// Gets a single repository by owner and name — backing of <c>get_repo</c>.
    /// Errors: 404 (not found / no permission), 401 (missing auth), 403 (forbidden).
    /// </summary>
    public Task<Repository> GetRepositoryAsync(string owner, string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return SendAsync<Repository>(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}", ct: ct);
    }

    /// <summary>
    /// Creates an issue in <c>owner/name</c> from <paramref name="req"/> — backing of
    /// <c>create_issue</c> (a mutating operation; see <see cref="CreateIssueRequest"/> for
    /// the request shape, including the required <c>Title</c> field).
    /// </summary>
    /// <remarks>Back: <c>POST /repos/{owner}/{name}/issues</c>. Requires write permission.</remarks>
    public Task<Issue> CreateIssueAsync(string owner, string name, CreateIssueRequest req, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.Title))
            throw new ArgumentException("CreateIssueRequest.Title must not be empty.", nameof(req));
        return SendAsync<Issue>(HttpMethod.Post, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/issues", req, ct);
    }

    /// <summary>
    /// Lists the issues of <c>owner/name</c> — backing of <c>list_issues</c>.
    /// </summary>
    /// <remarks>Back: <c>GET /repos/{o}/{r}/issues</c>. Pull requests are included by
    /// default in Forgejo's issue list; the client surface exposes them via
    /// <c>list_pull_requests</c> as the dedicated endpoint.</remarks>
    public Task<ListResult<Issue>> ListIssuesAsync(
        string owner,
        string name,
        IssueListOptions? filters = default,
        Page? page = default,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        filters ??= new IssueListOptions();
        page ??= new Page();
        var q = filters.ToQuery();
        var full = q.Length == 0 ? page.ToQuery() : $"{q}&{page.ToQuery()}";
        return SendPagedAsync<Issue>($"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/issues", full, page, null, ct);
    }

    /// <summary>
    /// Lists the pull requests of <c>owner/name</c> — backing of <c>list_pull_requests</c>.
    /// </summary>
    /// <remarks>Back: <c>GET /repos/{o}/{r}/pulls</c>.</remarks>
    public Task<ListResult<PullRequest>> ListPullRequestsAsync(
        string owner,
        string name,
        IssueListOptions? filters = default,
        Page? page = default,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        filters ??= new IssueListOptions();
        page ??= new Page();
        var q = filters.ToQuery();
        var full = q.Length == 0 ? page.ToQuery() : $"{q}&{page.ToQuery()}";
        return SendPagedAsync<PullRequest>($"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/pulls", full, page, null, ct);
    }

    /// <summary>
    /// Reads the <em>raw</em> content of a file at <paramref name="path"/> on
    /// <paramref name="branch"/> — backing of <c>get_file</c>.
    /// </summary>
    /// <remarks>
    /// Back: <c>GET /repos/{o}/{r}/raw/{path}?ref={branch}</c> (defaults to the
    /// repository's default branch when <paramref name="branch"/> is null).
    /// The payload may be any binary; <see cref="FileContent.Text"/> is only set
    /// when the bytes are valid UTF-8.
    /// </remarks>
    public Task<FileContent> GetFileContentAsync(
        string owner,
        string name,
        string path,
        string? branch = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var relative = path.StartsWith('/') ? path[1..] : path;
        var qs = branch is null ? string.Empty : $"?ref={Uri.EscapeDataString(branch)}";
        return SendRawAsync(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/raw/{relative}{qs}", ct)
            .ContinueWith(t =>
            {
                var (bytes, contentType) = t.GetAwaiter().GetResult();
                string? text = null;
                if (IsLikelyText(bytes, contentType))
                    text = Encoding.UTF8.GetString(bytes);
                return new FileContent { Path = path, Bytes = bytes, Text = text ?? string.Empty, ContentType = contentType, Size = bytes.Length };
            }, TaskScheduler.Default);
    }

    /// <summary>
    /// Lists commits of <c>owner/name</c> on <paramref name="options.Branch"/> (or the
    /// default branch) — backing of <c>list_commits</c>.
    /// </summary>
    /// <remarks>Back: <c>GET /repos/{o}/{r}/commits</c>.</remarks>
    public Task<ListResult<RepositoryCommit>> ListCommitsAsync(
        string owner,
        string name,
        Page? page = default,
        CommitListOptions? options = default,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        page ??= new Page();
        options ??= new CommitListOptions();
        var b = string.IsNullOrEmpty(options.Branch) ? "" : $"&branch={Uri.EscapeDataString(options.Branch)}";
        return SendPagedAsync<RepositoryCommit>($"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/commits?{page.ToQuery()}{b}", null, page, null, ct);
    }

    /// <summary>
    /// Gets a single commit by SHA (full or short, 7\u201340 hex chars) —
    /// backing of <c>get_commit</c>.
    /// </summary>
    /// <remarks>
    /// Back: <c>GET /repos/{o}/{n}/git/commits/{sha}</c> (Forgejo git-data
    /// route). The canonical <c>/repos/{o}/{n}/commits/{sha}</c> route is 404
    /// \u201cpage not found\u201d for valid SHAs on the acceptance instance
    /// (verified live, git.home.internal 16.0.3+gitea-1.22.0), which is also
    /// the route <c>list_commits</c> items advertise as their
    /// <c>url</c>. A short SHA resolves server-side: the response always
    /// echoes the full <c>sha</c> (so the MCP payload is anchored to the full
    /// identity). Unknown SHAs surface as a 404 with a swagger-style body
    /// (<c>{\u0022message\u0022: &lt;sha&gt;, "url": \u2026/swagger,
    /// "errors": []}</c>) which the existing error pipeline maps to
    /// <c>not_found</c>. SHA validation is client-side (7\u201340 hex) so a
    /// malformed input fails fast with <c>invalid_request</c> and never reaches
    /// the wire. Errors: 404, 401, 403.
    /// </remarks>
    public Task<GitCommitDetail> GetCommitAsync(string owner, string name, string sha, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (string.IsNullOrWhiteSpace(sha) || sha.Length is < 7 or > 40 || sha.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new ArgumentException(
                "sha must be 7\u201340 hex characters (full or short commit SHA); " +
                $"got '{(string.IsNullOrWhiteSpace(sha) ? "<empty>" : sha)}'.", nameof(sha));
        }
        return SendAsync<GitCommitDetail>(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/git/commits/{Uri.EscapeDataString(sha)}", ct: ct);
    }

    /// <summary>
    /// Gets a single issue (or pull request, in Forgejo's model) — backing of
    /// <c>get_issue</c>. Errors: 404 (not found / no permission).
    /// </summary>
    /// <remarks>Back: <c>GET /repos/{o}/{n}/issues/{index}</c>.</remarks>
    public Task<Issue> GetIssueAsync(string owner, string name, int index, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (index < 1)
            throw new ArgumentOutOfRangeException(nameof(index), index, "issue index must be >= 1.");
        return SendAsync<Issue>(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/issues/{index}", ct: ct);
    }

    /// <summary>
    /// Gets a single pull request — backing of <c>get_pull_request</c>.
    /// Errors: 404 (not found / no permission).
    /// </summary>
    /// <remarks>Back: <c>GET /repos/{o}/{n}/pulls/{index}</c>.</remarks>
    public Task<PullRequest> GetPullRequestAsync(string owner, string name, int index, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (index < 1)
            throw new ArgumentOutOfRangeException(nameof(index), index, "pull request index must be >= 1.");
        return SendAsync<PullRequest>(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/pulls/{index}", ct: ct);
    }

    /// <summary>
    /// Lists the changed files of a pull request with per-file churn stats —
    /// backing of <c>get_pull_request_files</c>. Per-file <c>patch</c> is set
    /// only when the instance embeds it (the acceptance instance omits it).
    /// Errors: 404 (not found / no permission).
    /// </summary>
    /// <remarks>Back: <c>GET /repos/{o}/{n}/pulls/{index}/files</c>.</remarks>
    public async Task<IReadOnlyList<PullRequestFile>> GetPullRequestFilesAsync(
        string owner, string name, int index, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (index < 1)
            throw new ArgumentOutOfRangeException(nameof(index), index, "pull request index must be >= 1.");
        var json = await SendAsyncCore(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/pulls/{index}/files", null, null, ct).ConfigureAwait(false);
        return ForgejoJson.FromJson<IReadOnlyList<PullRequestFile>>(json)
            ?? throw new ForgejoException($"PR files response for {PathOnly($"/repos/{owner}/{name}/pulls/{index}/files")} was not a JSON array.");
    }

    /// <summary>
    /// Fetches the combined unified diff of a pull request as raw text —
    /// the single-round-trip alternative to per-file patches. Backs the
    /// <c>diff</c> output of <c>get_pull_request_files</c>.
    /// </summary>
    /// <remarks>
    /// Back: <c>GET /repos/{o}/{n}/pulls/{index}.diff</c> (Forgejo/Gitea).
    /// Returns the raw unified-patch body; 404 if the PR is missing.
    /// </remarks>
    public async Task<string> GetPullRequestDiffAsync(string owner, string name, int index, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (index < 1)
            throw new ArgumentOutOfRangeException(nameof(index), index, "pull request index must be >= 1.");
        return await SendTextAsync(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/pulls/{index}.diff", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists repository releases (asset metadata only; bodies are not
    /// fetched) — backing of <c>list_releases</c>. Errors: 404.
    /// </summary>
    /// <remarks>Back: <c>GET /repos/{o}/{n}/releases</c>; paged.</remarks>
    public Task<ListResult<Release>> ListReleasesAsync(
        string owner, string name, Page? page = default, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        page ??= new Page();
        return SendPagedAsync<Release>($"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/releases", page.ToQuery(), page, null, ct);
    }

    /// <summary>
    /// Creates a repository release — backing of <c>create_release</c>
    /// (issue #40, mutation). The tag is created server-side from
    /// <c>target_commitish</c> (default: the default branch) when it does
    /// not exist yet; a tag that already HAS a release conflicts.
    /// </summary>
    /// <remarks>
    /// Back: <c>POST /repos/{o}/{n}/releases</c> with the sparse
    /// <c>CreateReleaseOption</c> body <c>{tag_name, name?, body?,
    /// draft?, prerelease?, target_commitish?}</c> → 201 + the release
    /// document (verified live 2026-12-05). A duplicate tag answers
    /// <c>409 {"message":"Release has no Tag"}</c> — misleading Gitea
    /// wording for "this tag already has a release"; the STATUS CODE is
    /// the reliable signal, and <see cref="TagAlreadyExistsException"/>
    /// says so explicitly. <c>403</c> becomes
    /// <see cref="NoPermissionException"/> (scoped to the release tools —
    /// every other tool's 403 mapping is unchanged). The
    /// draft+prerelease combo is passed through, never rejected
    /// client-side (the instance allows it — verified live).
    /// </remarks>
    public async Task<Release> CreateReleaseAsync(
        string owner, string name, CreateReleaseRequest req, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.TagName))
            throw new ArgumentException(
                "CreateReleaseRequest.TagName must not be empty (the tag the release points at; the server creates it from target_commitish when it does not exist yet).",
                nameof(req));

        // Sparse wire body: only the fields the caller supplied go out, so
        // an un-dated release does not send "draft":null etc.
        var wire = new Dictionary<string, object?> { ["tag_name"] = req.TagName };
        if (!string.IsNullOrWhiteSpace(req.Name))
            wire["name"] = req.Name;
        if (req.Body is not null)
            wire["body"] = req.Body;
        if (req.Draft is { } draft)
            wire["draft"] = draft;
        if (req.Prerelease is { } prerelease)
            wire["prerelease"] = prerelease;
        if (!string.IsNullOrWhiteSpace(req.TargetCommitish))
            wire["target_commitish"] = req.TargetCommitish;

        try
        {
            var json = await SendAsyncCore(HttpMethod.Post,
                $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/releases",
                wire, null, ct).ConfigureAwait(false);
            return ForgejoJson.FromJson<Release>(json)
                ?? throw new ForgejoException($"{PathOnly($"/repos/{owner}/{name}/releases")} response was not an object.");
        }
        catch (ForgejoException e) when (e.StatusCode == 409)
        {
            throw new TagAlreadyExistsException(req.TagName,
                $"Tag '{req.TagName}' already has a release in {owner}/{name} — one release per tag is enforced (HTTP 409). " +
                "NOTE: this instance words the 409 as \"Release has no Tag\", which is misleading for this state; " +
                "the status code is the reliable signal. Pick another tag, or manage the existing release.",
                e.ResponseBody, e);
        }
        catch (ForgejoException e) when (e.StatusCode == 403)
        {
            throw new NoPermissionException(
                $"Token lacks write permission on {owner}/{name} (POST /repos/{owner}/{name}/releases -> 403).",
                e.ResponseBody, e);
        }
    }

    /// <summary>
    /// Uploads one attachment to a release — backing of the asset half of
    /// <c>create_release</c> (issue #40, mutation).
    /// </summary>
    /// <remarks>
    /// Back: multipart <c>POST /repos/{o}/{n}/releases/{id}/assets</c> with
    /// an <c>attachment</c> file part; the display name is the <c>name</c>
    /// QUERY parameter (omitted → the server falls back to the filename);
    /// → 201 + <c>{id, name, size, download_count, uuid,
    /// browser_download_url, type}</c> (verified live 2026-12-05 — NOT a
    /// PUT to the <c>upload_url</c> the release response advertises; on
    /// this instance <c>upload_url</c> points at the same assets
    /// collection). The bytes are sent as-is (binary-safe). A <c>403</c>
    /// becomes <see cref="NoPermissionException"/>.
    /// </remarks>
    public async Task<ReleaseAssetUpload> UploadReleaseAssetAsync(
        string owner, string name, long releaseId, ReleaseAssetSpec asset, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (releaseId < 1)
            throw new ArgumentOutOfRangeException(nameof(releaseId), releaseId, "releaseId must be >= 1.");
        ArgumentNullException.ThrowIfNull(asset);
        if (string.IsNullOrWhiteSpace(asset.FileName))
            throw new ArgumentException("ReleaseAssetSpec.FileName must not be empty.", nameof(asset));
        if (asset.Bytes is null || asset.Bytes.Length == 0)
            throw new ArgumentException($"ReleaseAssetSpec.Bytes must not be empty (asset '{asset.FileName}').", nameof(asset));

        var path = $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/releases/{releaseId}/assets";
        if (!string.IsNullOrWhiteSpace(asset.DisplayName))
            path += $"?name={Uri.EscapeDataString(asset.DisplayName)}";

        // Capture for the request hook (the lambda runs per attempt —
        // retries re-invoke it).
        var fileName = Path.GetFileName(asset.FileName);
        var contentType = string.IsNullOrWhiteSpace(asset.ContentType) ? "application/octet-stream" : asset.ContentType;
        var bytes = asset.Bytes;

        // Multipart via the per-request `extra` hook: SendOnceAsync only
        // sets a JSON body when `body` is non-null, so passing body=null
        // and assigning request.Content here is the supported route. The
        // hook builds a FRESH MultipartFormDataContent per attempt — a
        // content instance must not be shared across retried requests.
        var json = await SendAsyncCore(HttpMethod.Post, path, null, req =>
        {
            var multipart = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(bytes);
            fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            multipart.Add(fileContent, "attachment", fileName);
            req.Content = multipart;
        }, ct).ConfigureAwait(false);

        try
        {
            return ForgejoJson.FromJson<ReleaseAssetUpload>(json)
                ?? throw new ForgejoException($"{PathOnly(path)} response was not an object.");
        }
        catch (ForgejoException e) when (e.StatusCode == 403)
        {
            throw new NoPermissionException(
                $"Token lacks write permission to attach assets to release {releaseId} in {owner}/{name} (POST .../releases/{releaseId}/assets -> 403).",
                e.ResponseBody, e);
        }
    }

    // ------------------------------------------------------------------
    // Repository creation / fork / settings (issue #41).
    //
    // Wire (verified live 2026-12-05 — git.home.internal 17.0.2+gitea-1.22.0):
    // - Create: POST /user/repos (user route) or POST /orgs/{org}/repos
    //   (org route) with the sparse CreateRepoOption body {name,
    //   description?, private?, auto_init?, default_branch?, …} → 201 +
    //   the full Repository document. Duplicate name → 409
    //   {"message":"The repository with the same name already exists."}.
    //   The instance accepts AND PRESERVES uppercase in names (201, case
    //   kept) — the client-side charset check is a fail-fast courtesy,
    //   not the server's rule.
    // - Fork: POST /repos/{o}/{n}/forks with body {organization?} → 202 +
    //   the forked Repository document (a synchronous response despite
    //   the 202). Duplicate fork → 409 {"message":"repository is already
    //   forked by user [uname: …, repo path: …, fork path: …]"} — the
    //   fork path is parseable, so fork_exists can carry the fork's url.
    //   The source's fork list: GET /repos/{o}/{n}/forks → array of
    //   Repository documents (fork=true).
    // - Settings: PATCH /repos/{o}/{n} with the sparse EditRepoOption
    //   {name?, description?, private?, default_branch?, …} → 200 + the
    //   updated Repository document. Rename collision → 422
    //   {"message":"repository already exists [uname: …, name: …]"} —
    //   other 422s pass through unmapped.
    // - Delete (acceptance-script teardown only, not a tool):
    //   DELETE /repos/{o}/{n} → 204.
    // ------------------------------------------------------------------

    /// <summary>
    /// Creates a repository — backing of <c>create_repo</c> (issue #41,
    /// mutation). Route selection: a blank <paramref name="owner"/> (or
    /// one matching the authenticated user's login, case-insensitively)
    /// uses <c>POST /user/repos</c>; any other owner uses
    /// <c>POST /orgs/{org}/repos</c> (the org must exist and the token
    /// must be allowed to create there — a 403/404 passes through).
    /// </summary>
    /// <remarks>
    /// Back: sparse <c>CreateRepoOption</c> body → 201 + Repository doc.
    /// Duplicate name → <see cref="RepoExistsException"/> (typed
    /// <c>repo_exists</c>). Name charset validation lives on the MCP
    /// surface (fail-fast, zero HTTP); this method only enforces a
    /// non-blank name.
    /// </remarks>
    public async Task<Repository> CreateRepositoryAsync(
        string? owner, CreateRepoRequest req, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.Name))
            throw new ArgumentException("CreateRepoRequest.Name must not be empty.", nameof(req));

        var route = "/user/repos";
        if (!string.IsNullOrWhiteSpace(owner))
        {
            var login = await GetCurrentLoginAsync(ct).ConfigureAwait(false);
            route = string.Equals(owner, login, StringComparison.OrdinalIgnoreCase)
                ? "/user/repos"
                : $"/orgs/{Uri.EscapeDataString(owner)}/repos";
        }

        // Sparse wire body: only the fields the caller supplied go out.
        // `private`/`auto_init` are sent when explicitly set (a `false`
        // is meaningful), the strings when non-blank.
        var wire = new Dictionary<string, object?> { ["name"] = req.Name };
        if (!string.IsNullOrWhiteSpace(req.Description))
            wire["description"] = req.Description;
        if (req.Private is { } privateFlag)
            wire["private"] = privateFlag;
        if (req.AutoInit is { } autoInit)
            wire["auto_init"] = autoInit;
        if (!string.IsNullOrWhiteSpace(req.DefaultBranch))
            wire["default_branch"] = req.DefaultBranch;

        try
        {
            return await SendAsync<Repository>(HttpMethod.Post, route, wire, ct).ConfigureAwait(false);
        }
        catch (ForgejoException e) when (e.StatusCode == 409)
        {
            throw new RepoExistsException(req.Name,
                $"Repository '{owner ?? "self"}/{req.Name}' already exists (POST {route} -> 409: the instance says \"The repository with the same name already exists.\"). Pick another name.",
                e.ResponseBody, e);
        }
    }

    /// <summary>
    /// Forks a repository — backing of <c>fork_repo</c> (issue #41,
    /// mutation). A blank <paramref name="organization"/> forks to the
    /// authenticated user; a non-blank one forks into that organization
    /// (the token must be allowed to create repos there).
    /// </summary>
    /// <remarks>
    /// Back: <c>POST /repos/{o}/{n}/forks</c> with <c>{organization?}</c>
    /// → 202 + the forked Repository document (synchronous on this
    /// instance despite the 202; verified live 2026-12-05). An existing
    /// fork → <see cref="ForkExistsException"/> carrying the fork's path
    /// (parsed from the 409 body) and, best effort, its browser url —
    /// the typed <c>fork_exists</c> contract of issue #41 ("not a 409
    /// crash").
    /// </remarks>
    public async Task<Repository> ForkRepositoryAsync(
        string owner, string name, string? organization, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        // The instance expects a JSON object body — {} when forking to
        // self (verified live), {"organization": …} when forking into an
        // org.
        var wire = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(organization))
            wire["organization"] = organization.Trim();

        var source = $"{owner}/{name}";
        try
        {
            return await SendAsync<Repository>(
                HttpMethod.Post,
                $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/forks",
                wire, ct).ConfigureAwait(false);
        }
        catch (ForgejoException e) when (e.StatusCode == 409)
        {
            // fork_exists: extract the existing fork's path from the 409
            // body ("… fork path: hermes-agent/x]") and resolve its
            // browser url best-effort — a racing delete or a lookup
            // hiccup must not mask the 409.
            var forkPath = TryParseForkPath(e.ResponseBody) ?? TryParseForkPath(e.Message);
            string? forkUrl = null;
            if (forkPath is not null)
            {
                var parts = forkPath.Split('/', 2);
                if (parts.Length == 2)
                {
                    try
                    {
                        // Use the fetched document's own html_url — never
                        // reconstruct the domain by hand.
                        forkUrl = (await SendAsync<Repository>(
                            HttpMethod.Get,
                            $"/repos/{Uri.EscapeDataString(parts[0])}/{Uri.EscapeDataString(parts[1])}",
                            ct: ct).ConfigureAwait(false)).HtmlUrl;
                    }
                    catch (ForgejoException) { /* best effort — a racing delete or lookup hiccup must not mask the 409 */ }
                }
            }
            var msg = forkPath is not null
                ? $"Repository '{source}' is already forked as '{forkPath}'" +
                  (forkUrl is not null ? $" ({forkUrl})" : string.Empty) +
                  " — reuse the existing fork or delete it first. Server said: " + e.Message
                : $"Repository '{source}' is already forked by this identity (HTTP 409), but the server body did not name the fork. Server said: " + e.Message;
            throw new ForkExistsException(source, forkPath, forkUrl, msg, e.ResponseBody, e);
        }
    }

    /// <summary>
    /// Updates repository settings — backing of <c>update_repo</c>
    /// (issue #41, mutation). Sparse: only the supplied fields go on the
    /// wire; a zero-field call throws <see cref="ArgumentException"/>
    /// (the surface's <c>no_fields</c> convention) before any HTTP call.
    /// </summary>
    /// <remarks>
    /// Back: <c>PATCH /repos/{o}/{n}</c> with the sparse
    /// <c>EditRepoOption</c> body → 200 + the updated Repository document.
    /// A rename onto an existing name → 422
    /// <c>{"message":"repository already exists [uname: …, name: …]"}</c>
    /// → <see cref="NameTakenException"/> (typed <c>name_taken</c>);
    /// any OTHER 422 (validation unrelated to the name) passes through
    /// unmapped. <c>description</c> is sent when non-null (an empty
    /// string clears it); <c>private</c> when explicitly set.
    /// </remarks>
    public async Task<Repository> UpdateRepositoryAsync(
        string owner, string name, UpdateRepoRequest req, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(req);

        var wire = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(req.Name))
            wire["name"] = req.Name;
        if (req.Description is not null)
            wire["description"] = req.Description;
        if (req.Private is { } privateFlag)
            wire["private"] = privateFlag;
        if (!string.IsNullOrWhiteSpace(req.DefaultBranch))
            wire["default_branch"] = req.DefaultBranch;
        if (wire.Count == 0)
        {
            throw new ArgumentException(
                "no_fields: provide at least one of name, description, private, default_branch (a zero-field update is not allowed).",
                nameof(req));
        }

        try
        {
            return await SendAsync<Repository>(
                HttpMethod.Patch,
                $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}",
                wire, ct).ConfigureAwait(false);
        }
        catch (ForgejoException e) when (e.StatusCode == 422
            && e.ResponseBody?.Contains("repository already exists", StringComparison.OrdinalIgnoreCase) == true)
        {
            throw new NameTakenException(req.Name ?? name,
                $"Repository name '{req.Name ?? name}' is already taken under this owner (PATCH -> 422: {e.Message} server said: {e.ResponseBody}). Pick another name.",
                e.ResponseBody, e);
        }
    }

    /// <summary>
    /// Resolves the authenticated user's login (<c>GET /user</c>) — used
    /// by <see cref="CreateRepositoryAsync"/> to pick the user vs org
    /// creation route (issue #41).
    /// </summary>
    private async Task<string> GetCurrentLoginAsync(CancellationToken ct)
    {
        var json = await SendAsyncCore(HttpMethod.Get, "/user", null, null, ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("login", out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString() ?? string.Empty;
        }
        catch (JsonException) { /* fall through */ }
        return string.Empty;
    }

    /// <summary>
    /// Extracts the fork path from the instance's 409 fork message
    /// (<c>… fork path: hermes-agent/x]</c>; verified live 2026-12-05).
    /// Returns <c>null</c> when the body does not carry one.
    /// </summary>
    private static string? TryParseForkPath(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        var match = ForkPathRegex.Match(text);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static readonly System.Text.RegularExpressions.Regex ForkPathRegex =
        new(@"fork path:\s*([^\]\s,]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Lists the contents of a directory (or the repository root) — backing
    /// of <c>list_file_tree</c>. Each entry carries name/type/path/sha/size.
    /// </summary>
    /// <remarks>
    /// Back: <c>GET /repos/{o}/{n}/contents/{path}</c> (empty path = root).
    /// Returns the single-page array — repository directories are flat in a
    /// single Gitea/Forgejo response, so no page cursor.
    /// </remarks>
    public async Task<IReadOnlyList<ContentEntry>> ListFileTreeAsync(
        string owner, string name, string? path = null, string? branch = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var rel = (path ?? string.Empty).TrimStart('/');
        var qs = branch is null ? "" : $"?ref={Uri.EscapeDataString(branch)}";
        var p = $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/contents/{rel}{qs}";
        var json = await SendAsyncCore(HttpMethod.Get, p, null, null, ct).ConfigureAwait(false);
        return ForgejoJson.FromJson<IReadOnlyList<ContentEntry>>(json)
            ?? throw new ForgejoException($"Contents response for {PathOnly(p)} was not a JSON array.");
    }

    /// <summary>
    /// Lists the repository's milestones — backing of <c>list_milestones</c>.
    /// Each entry carries the milestone's fields verbatim from the wire:
    /// <c>id</c> (a global id — the Gitea/Forgejo wire has no
    /// repository-local <c>number</c>), <c>title</c>, <c>description</c>,
    /// <c>state</c> ("open" / "closed"), <c>open_issues</c>,
    /// <c>closed_issues</c>, <c>created_at</c>, <c>updated_at</c>,
    /// <c>closed_at</c>, and <c>due_on</c> (null when unset).
    /// </summary>
    /// <remarks>
    /// Back: <c>GET /repos/{o}/{n}/milestones</c>. The acceptance instance
    /// (verified 2026-09-03, live) returns a plain JSON array — not a paged
    /// envelope — so a <c>limit</c> query parameter is accepted for
    /// API-compatibility but the payload shape is what the server sends.
    /// Errors: 404 (repo not found / no permission).
    /// </remarks>
    public async Task<IReadOnlyList<RepositoryMilestone>> ListMilestonesAsync(
        string owner, string name, int? perPage = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var qs = perPage is { } p && p > 0 ? $"?limit={p}" : string.Empty;
        var json = await SendAsyncCore(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/milestones{qs}", null, null, ct).ConfigureAwait(false);
        return ForgejoJson.FromJson<IReadOnlyList<RepositoryMilestone>>(json)
            ?? throw new ForgejoException($"{PathOnly($"/repos/{owner}/{name}/milestones")} response was not a JSON array.");
    }

    /// <summary>
    /// Gets a single milestone by its global <c>id</c> — backing of
    /// <c>get_milestone</c>. Returns the same shape as one entry of
    /// <c>list_milestones</c>.
    /// </summary>
    /// <remarks>
    /// Back: <c>GET /repos/{o}/{n}/milestones/{id}</c>. The id is the
    /// <c>id</c> field of the milestone document (a global id — the Gitea/
    /// Forgejo wire has no repository-local "number"). Verified live
    /// (2026-09-03): <c>/milestones/{id}</c> resolves by the global id;
    /// there is no other key. Errors: 404 (milestone or repo not found).
    /// </remarks>
    public Task<RepositoryMilestone> GetMilestoneAsync(
        string owner, string name, long id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (id < 1)
            throw new ArgumentOutOfRangeException(nameof(id), id, "milestone id must be >= 1.");
        return SendAsync<RepositoryMilestone>(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/milestones/{id}", ct: ct);
    }

    /// <summary>
    /// Creates a milestone in <c>owner/name</c> — backing of
    /// <c>create_milestone</c> (mutation).
    /// </summary>
    /// <remarks>
    /// Back: <c>POST /repos/{o}/{n}/milestones</c> (201 with the created
    /// milestone). Required: <see cref="CreateMilestoneRequest.Title"/>.
    /// Optional: <see cref="CreateMilestoneRequest.Description"/> and
    /// <see cref="CreateMilestoneRequest.DueOn"/> (an ISO-8601
    /// <c>DateTime</c> — serialised to the wire as an ISO-8601 string;
    /// omitted when null, so an un-dated milestone does not send
    /// <c>"due_on":null</c>). Verified live (2026-09-03): a
    /// <c>due_on</c> of a later date is accepted and re-echoed verbatim.
    /// Errors: 404 (repo), 422 (validation, e.g. a malformed
    /// <c>due_on</c>).
    /// </remarks>
    public Task<RepositoryMilestone> CreateMilestoneAsync(
        string owner, string name, CreateMilestoneRequest req, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.Title))
            throw new ArgumentException("CreateMilestoneRequest.Title must not be empty.", nameof(req));
        return SendAsync<RepositoryMilestone>(HttpMethod.Post, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/milestones", req, ct);
    }

    /// <summary>
    /// Lists the repository's branches — backing of <c>list_branches</c>.
    /// Each entry carries the branch name plus tip-commit id/message (subject
    /// line only) so an agent can navigate without a second call.
    /// </summary>
    /// <remarks>
    /// Back: <c>GET /repos/{o}/{n}/branches</c>(?limit=100). The endpoint is
    /// not paged on the API (a single array is returned), so this returns a
    /// plain list, not a <c>ListResult</c> envelope. Errors: 404 (repo not
    /// found / no permission).
    /// </remarks>
    public async Task<IReadOnlyList<Branch>> ListBranchesAsync(
        string owner, string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var json = await SendAsyncCore(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/branches?limit=100", null, null, ct).ConfigureAwait(false);
        var raw = ForgejoJson.FromJson<IReadOnlyList<BranchWire>>(json)
            ?? throw new ForgejoException($"{PathOnly($"/repos/{owner}/{name}/branches")} response was not a JSON array.");
        return raw.Select(ToBranch).ToList();
    }

    /// <summary>
    /// Gets a single branch — backing of <c>get_branch</c>.
    /// Errors: 404 (branch / repo not found or no permission).
    /// </summary>
    /// <remarks>Back: <c>GET /repos/{o}/{n}/branches/{name}</c>. Branch names
    /// may contain slashes (e.g. <c>feature/x</c>); only the first segment is
    /// split into the path, the remainder is re-escaped in place.</remarks>
    public async Task<Branch> GetBranchAsync(string owner, string name, string branch, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        var clean = branch.TrimStart('/');
        var json = await SendAsyncCore(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/branches/{Uri.EscapeDataString(clean)}", null, null, ct).ConfigureAwait(false);
        var wire = ForgejoJson.FromJson<BranchWire>(json)
            ?? throw new ForgejoException($"{PathOnly($"/repos/{owner}/{name}/branches/{branch}")} response was not an object.");
        return ToBranch(wire);
    }

    /// <summary>
    /// Creates a new branch — backing of <c>create_branch</c>.
    /// Errors: <see cref="RefNotFoundException"/> (from ref cannot be resolved),
    /// <see cref="BranchExistsException"/> (branch already exists), 404 (repo not found or no permission),
    /// 422 (server-side validation rejected the name or ref).
    /// </summary>
    /// <remarks>
    /// Back: <c>POST /repos/{o}/{n}/branches</c> with <c>{new_branch_name, old_ref_name?}</c>.
    /// Omitted <paramref name="from"/> → the server branches from the default branch (verified live
    /// 2026-12-05). <paramref name="from"/> is resolved client-side first (branch/tag via <c>git/refs</c>,
    /// SHA via <c>git/commits</c>) because the instance answers an unknown ref with a bare HTTP 500 —
    /// the typed <see cref="RefNotFoundException"/> is what makes <c>ref_not_found</c> possible.
    /// HTTP 409 (branch exists) becomes <see cref="BranchExistsException"/> carrying the existing
    /// branch's HEAD sha (best effort) so the caller can decide whether to reuse it instead of crashing
    /// on the conflict.
    /// </remarks>
    public async Task<Branch> CreateBranchAsync(
        string owner,
        string name,
        string branch,
        string? from = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);

        if (!string.IsNullOrWhiteSpace(from))
            await ResolveFromRefAsync(owner, name, from.Trim(), ct).ConfigureAwait(false);

        var body = new Dictionary<string, object?> { ["new_branch_name"] = branch };
        if (!string.IsNullOrWhiteSpace(from))
            body["old_ref_name"] = from.Trim();

        try
        {
            var json = await SendAsyncCore(HttpMethod.Post,
                $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/branches",
                body, null, ct).ConfigureAwait(false);
            var wire = ForgejoJson.FromJson<BranchWire>(json)
                ?? throw new ForgejoException($"{PathOnly($"/repos/{owner}/{name}/branches")} response was not an object.");
            return ToBranch(wire);
        }
        catch (ForgejoException e) when (e.StatusCode == 409)
        {
            // branch_exists: carry the current HEAD sha of the existing branch so the caller can decide
            // (issue #42). Best effort — a racing delete or a permission hiccup must not mask the 409.
            // The sha goes into the *message* because the MCP error envelope only serializes the
            // message, not the exception properties.
            string? headSha = null;
            try
            {
                headSha = (await GetBranchAsync(owner, name, branch, ct).ConfigureAwait(false)).CommitId;
            }
            catch (ForgejoException) { /* best effort */ }
            var msg = headSha is not null
                ? $"Branch '{branch}' already exists — current HEAD is {headSha} (reuse it or pick another name). Server said: {e.Message}"
                : $"Branch '{branch}' already exists — HEAD lookup failed (branch may have been deleted concurrently). Server said: {e.Message}";
            throw new BranchExistsException(branch, headSha, msg, e.ResponseBody, e);
        }
    }

    /// <summary>
    /// Resolves a <c>from</c> ref (branch name, tag name, or SHA) to verify it exists before attempting
    /// to create a branch. The instance answers an unknown <c>old_ref_name</c> on the create endpoint
    /// with a bare HTTP 500 (verified live 2026-12-05), so resolution up front is what makes the typed
    /// <see cref="RefNotFoundException"/> possible (issue #42).
    /// </summary>
    /// <remarks>
    /// Resolution order:
    /// <list type="bullet">
    /// <item>Full 40-hex SHA → <c>git/commits/{sha}</c> (via <see cref="GetCommitAsync"/>)</item>
    /// <item>Otherwise → try <c>git/refs/heads/{name}</c>, then <c>git/refs/tags/{name}</c></item>
    /// <item>If both fail and the value is 7+ hex digits → try <c>git/commits/{sha}</c> (abbreviated SHA fallback)</item>
    /// </list>
    /// </remarks>
    private async Task ResolveFromRefAsync(string owner, string name, string from, CancellationToken ct)
    {
        var repo = $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}";
        // Escape each path segment separately so slashes stay separators
        // (multi-segment refs like feature/x resolve) while special
        // characters are still escaped.
        var escapedRef = string.Join('/', from.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString));

        // Full 40-hex SHA: verify via git/commits
        if (IsFullSha(from))
        {
            try
            {
                await GetCommitAsync(owner, name, from, ct).ConfigureAwait(false);
                return; // resolvable as a full SHA
            }
            catch (ForgejoException e) when (e.StatusCode == 404)
            {
                throw new RefNotFoundException(from,
                    $"Ref '{from}' not found in {owner}/{name}: no commit with this SHA. `from` accepts a branch name, a tag name, a full 40-hex-digit SHA, or an abbreviated SHA (7+ hex digits).",
                    e.ResponseBody, e);
            }
        }

        // Not a full SHA: try branch, then tag (the instance answers an unknown ref on the create
        // endpoint with a bare HTTP 500, so resolution up front is what makes ref_not_found typed)
        foreach (var ns in new[] { "heads", "tags" })
        {
            try
            {
                await SendAsyncCore(HttpMethod.Get, $"{repo}/git/refs/{ns}/{escapedRef}", null, null, ct).ConfigureAwait(false);
                return; // resolvable as this namespace
            }
            catch (ForgejoException e) when (e.StatusCode == 404)
            {
                // try next namespace
            }
        }

        // Abbreviated SHA fallback (git resolves short SHAs too)
        if (IsAbbrevSha(from))
        {
            try
            {
                await GetCommitAsync(owner, name, from, ct).ConfigureAwait(false);
                return;
            }
            catch (ForgejoException e) when (e.StatusCode == 404)
            {
                // fall through to ref_not_found
            }
        }

        throw new RefNotFoundException(from,
            $"Ref '{from}' not found in {owner}/{name}: no branch, tag, or commit matches. `from` accepts a branch name, a tag name, a full 40-hex-digit SHA, or an abbreviated SHA (7+ hex digits).");
    }

    /// <summary>
    /// Returns <c>true</c> if the string is exactly 40 hex digits (a full SHA;
    /// case-insensitive — git emits lowercase, callers may paste uppercase).
    /// </summary>
    private static bool IsFullSha(string s) =>
        s.Length == 40 && s.All(Uri.IsHexDigit);

    /// <summary>
    /// Returns <c>true</c> if the string is 7–39 hex digits (a potential abbreviated SHA).
    /// </summary>
    private static bool IsAbbrevSha(string s) =>
        s.Length is >= 7 and < 40 && s.All(Uri.IsHexDigit);

    private static Branch ToBranch(BranchWire w)
    {
        var message = string.IsNullOrEmpty(w.Commit?.Message)
            ? null
            : (w.Commit.Message.Split('\n')[0].TrimEnd('\r').Trim());
        return new Branch
        {
            Name = w.Name,
            CommitId = w.Commit?.Id ?? string.Empty,
            CommitMessage = string.IsNullOrEmpty(message) ? null : message,
            CommitUrl = w.Commit?.Url,
        };
    }

    /// <summary>
    /// Lists the repository's issue labels — backing of <c>list_labels</c>.
    /// Returns id, name, colour, description.
    /// </summary>
    /// <remarks>Back: <c>GET /repos/{o}/{n}/labels</c>. Single-array, not paged
    /// (a repository's label set is small); a plain list is returned. Errors: 404.</remarks>
    public async Task<IReadOnlyList<Label>> ListLabelsAsync(
        string owner, string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var json = await SendAsyncCore(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/labels", null, null, ct).ConfigureAwait(false);
        return ForgejoJson.FromJson<IReadOnlyList<Label>>(json)
            ?? throw new ForgejoException($"{PathOnly($"/repos/{owner}/{name}/labels")} response was not a JSON array.");
    }

    /// <summary>
    /// Creates an issue label — backing of <c>create_label</c> (mutation).
    /// </summary>
    /// <remarks>
    /// Back: <c>POST /repos/{o}/{n}/labels</c> (201 on success). Some
    /// Forgejo/Gitea flavours answer a duplicate name with <c>409</c>; others
    /// (including the acceptance instance) allow duplicate names and would
    /// otherwise return 201 — so the idempotency guarantee lives on the MCP
    /// surface (dedupe against <see cref="ListLabelsAsync"/> before POST),
    /// not here. Errors: 404 (repo), 409 (name collision, flavour-dependent).
    /// </remarks>
    public Task<Label> CreateLabelAsync(string owner, string name, CreateLabelRequest req, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.Name))
            throw new ArgumentException("CreateLabelRequest.Name must not be empty.", nameof(req));
        if (string.IsNullOrWhiteSpace(req.Color))
            throw new ArgumentException("CreateLabelRequest.Color must not be empty (use a #rrggbb hex colour).", nameof(req));
        return SendAsync<Label>(HttpMethod.Post, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/labels", req, ct);
    }

    /// <summary>
    /// UpdateLabelAsync: rename / recolor / re-describe a repository label.
    /// Back: <c>PATCH /repos/{owner}/{name}/labels/{labelId}</c> with the
    /// sparse <c>EditLabelOption</c> body <c>{name?, color?, description?}</c>
    /// → 200 with the updated <see cref="Label"/> document.
    /// </summary>
    /// <remarks>
    /// The label must be addressed by its numeric id — the MCP surface
    /// resolves label names to ids via <see cref="ListLabelsAsync"/>
    /// (label_not_found for unknown names), mirroring the create_issue
    /// name→id contract. Only the supplied fields go on the wire; a
    /// request with no fields throws ArgumentException (no_fields) before
    /// any HTTP call. Verified live on the acceptance instance
    /// (git.home.internal, Forgejo 16.0.3, 2026-11-25): PATCH applies
    /// name/color/description and returns the full Label document;
    /// swagger: PATCH/DELETE /repos/{o}/{n}/labels/{id}, id is an integer
    /// path parameter.
    /// </remarks>
    public Task<Label> UpdateLabelAsync(string owner, string name, long labelId, UpdateLabelRequest req, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (labelId <= 0)
            throw new ArgumentOutOfRangeException(nameof(labelId), labelId, "labelId must be positive.");

        var wire = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(req.Name)) wire["name"] = req.Name;
        if (!string.IsNullOrWhiteSpace(req.Color)) wire["color"] = req.Color;
        if (!string.IsNullOrWhiteSpace(req.Description)) wire["description"] = req.Description;
        if (wire.Count == 0)
        {
            throw new ArgumentException(
                "no_fields: provide at least one of name, color, description (a zero-field update is not allowed).",
                nameof(req));
        }

        return SendAsync<Label>(HttpMethod.Patch, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/labels/{labelId}", wire, ct);
    }

    /// <summary>
    /// DeleteLabelAsync: delete a repository label by its numeric id.
    /// Back: <c>DELETE /repos/{owner}/{name}/labels/{labelId}</c> → 204
    /// (empty body).
    /// </summary>
    /// <remarks>
    /// The acceptance instance answers 204 even for unknown ids
    /// (idempotent delete — verified live 2026-11-25), so a typed
    /// not-found error for an unknown label comes from the surface's
    /// name→id resolution (label_not_found), not from the API. A numeric
    /// id passed through for a label that no longer exists therefore
    /// reports success; the name-based path is the documented, typed one.
    /// </remarks>
    public Task DeleteLabelAsync(string owner, string name, long labelId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (labelId <= 0)
            throw new ArgumentOutOfRangeException(nameof(labelId), labelId, "labelId must be positive.");

        return SendAsyncCore(HttpMethod.Delete, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/labels/{labelId}", null, null, ct);
    }

    /// <summary>
    /// Updates an issue — backing of <c>update_issue</c> (mutation).
    /// </summary>
    /// <remarks>
    /// Back: <c>PATCH /repos/{o}/{n}/issues/{index}</c>. Verb discovery on the
    /// acceptance instance (live, 2026-08-26): <c>POST</c> and <c>PUT</c> both
    /// return <c>405 Method Not Allowed</c> with <c>Allow: GET, PATCH,
    /// DELETE</c>; <c>PATCH</c> returns <c>201</c> with the updated issue.
    /// This Gitea-compatible build therefore uses PATCH — not POST, not PUT —
    /// and the MCP <c>update_issue</c> tool documents that choice.
    /// The <see cref="UpdateIssueRequest"/> payload is sparse: only the
    /// supplied fields change. Label mutation is by <em>id</em>
    /// (<c>labels</c> = replace the set, <c>add_label_ids</c> /
    /// <c>remove_label_ids</c> = incremental). Assignees are logins; an empty
    /// <c>assignees</c> list is only sent when the caller explicitly cleared
    /// them (the MCP surface enforces that opt-in). Errors: 404, 422 (bad
    /// state/assignee/label).
    /// </remarks>
    public Task<Issue> UpdateIssueAsync(string owner, string name, int index, UpdateIssueRequest req, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(req);
        if (index < 1)
            throw new ArgumentOutOfRangeException(nameof(index), index, "issue number must be >= 1.");

        // Build a sparse wire body: only present (non-null / non-empty) fields
        // are sent, so an update to just `state` does not accidentally clear
        // the title or reset labels. `ClearAssignees` is a client-side opt-in
        // flag and never goes on the wire.
        var wire = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(req.Title))
            wire["title"] = req.Title;
        if (req.Body is not null)
            wire["body"] = req.Body;
        if (!string.IsNullOrWhiteSpace(req.State))
            wire["state"] = req.State;
        if (req.Assignees is { Count: > 0 })
            wire["assignees"] = req.Assignees;
        else if (req.Assignees is { Count: 0 } && req.ClearAssignees)
            wire["assignees"] = System.Array.Empty<string>();
        if (req.MilestoneId.HasValue)
            wire["milestone_id"] = req.MilestoneId.Value;
        if (req.Labels is not null)
            wire["labels"] = req.Labels;
        if (req.AddLabelIds is { Count: > 0 })
            wire["add_label_ids"] = req.AddLabelIds;
        if (req.RemoveLabelIds is { Count: > 0 })
            wire["remove_label_ids"] = req.RemoveLabelIds;
        if (wire.Count == 0)
            throw new ArgumentException(
                "UpdateIssueRequest has no mutable field set. Provide at least one of: title, body, state, assignees (with clear_assignees=true to unassign), milestone_id, labels, add_label_ids, remove_label_ids.",
                nameof(req));

        return SendAsync<Issue>(HttpMethod.Patch, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/issues/{index}", wire, ct);
    }

    /// <summary>
   /// Adds a comment to an issue (or PR) — backing of <c>add_issue_comment</c>
    /// (mutation).
    /// </summary>
    /// <remarks>
    /// Back: <c>POST /repos/{o}/{n}/issues/{index}/comments</c> (201). The
    /// wire field is <c>body</c> (Markdown) — the acceptance instance
    /// rejects <c>{"content": …}</c> with <c>422 [Body]: Required</c>, so
    /// <see cref="AddIssueCommentRequest"/> carries <c>Body</c>. Returns the
    /// created comment (id, user, created_at, html_url). Errors: 404 (issue).
    /// </remarks>
    public Task<IssueComment> AddIssueCommentAsync(string owner, string name, int index, AddIssueCommentRequest req, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(req);
        if (index < 1)
            throw new ArgumentOutOfRangeException(nameof(index), index, "issue number must be >= 1.");
        if (string.IsNullOrEmpty(req.Body))
            throw new ArgumentException("AddIssueCommentRequest.Body must not be empty (the API demands the `body` field).", nameof(req));
        return SendAsync<IssueComment>(HttpMethod.Post, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/issues/{index}/comments", req, ct);
    }

    /// <summary>
    /// Creates a pull request — backing of <c>create_pull_request</c>
    /// (mutation).
    /// </summary>
    /// <remarks>
    /// Back: <c>POST /repos/{o}/{n}/pulls</c> (201 with the created PR).
    /// When the <c>head</c> (or <c>base</c>) branch does not exist the
    /// acceptance instance answers <c>404</c> with an <c>errors[]</c> array
    /// (<c>could not find '…' to be a commit, branch or tag</c>); other
    /// flavours may answer <c>422</c>. Both surface as
    /// <see cref="ForgejoException"/> (code <c>not_found</c> /
    /// <c>http_422</c>) and the MCP tool maps them to a structured
    /// error envelope. Minimal payload: title, body, base, head, draft — no
    /// labels / assignees / milestone.
    /// </remarks>
    public Task<PullRequest> CreatePullRequestAsync(string owner, string name, CreatePullRequestRequest req, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.Title))
            throw new ArgumentException("CreatePullRequestRequest.Title must not be empty.", nameof(req));
        if (string.IsNullOrWhiteSpace(req.Base))
            throw new ArgumentException("CreatePullRequestRequest.Base must not be empty (target branch name).", nameof(req));
        if (string.IsNullOrWhiteSpace(req.Head))
            throw new ArgumentException("CreatePullRequestRequest.Head must not be empty (source branch, or owner:branch).", nameof(req));
        return SendAsync<PullRequest>(HttpMethod.Post, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/pulls", req, ct);
    }

    // ------------------------------------------------------------------
    // PR-state ops (issue #18): close + merge.
    //
    // Wire (verified live on the acceptance instance — Gitea/Forgejo):
    // - Close:  PATCH /repos/{o}/{n}/pulls/{index}  {"state":"closed"}
    // - Merge:  POST  /repos/{o}/{n}/pulls/{index}/merge  {"Do": ..., "delete_branch": ...}
    //   where Do ∈ {merge, rebase, fastforward, squash}; body of
    //   Gitea's successful merge is the new merge-commit sha string.
    //   (PUT + accept_type is a deprecated Gitea v1.16 shape — current builds
    //   reject it with 405. POST + Do verified: 200 on approved PRs.)
    // ------------------------------------------------------------------

    /// <summary>
    /// Closes a pull request — backing of <c>close_pull_request</c> (issue #18,
    /// mutation).
    /// </summary>
    /// <remarks>
    /// Back: <c>PATCH /repos/{o}/{n}/pulls/{index}</c> with the sparse wire
    /// <c>{"state":"closed"}</c> — the PR stays associated with the head
    /// branch, so a later <c>merge_pull_request</c> on the same number is
    /// still legal on most Gitea-compatible builds (some reject it with
    /// 422). Returns the updated PR document (id, number, state=closed,
    /// etc.). Errors: not_found (404) for an unknown number, http_405 /
    /// http_422 when an instance build rejects PATCH.
    /// </remarks>
    public Task<PullRequest> ClosePullRequestAsync(
        string owner, string name, int index, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (index < 1)
            throw new ArgumentOutOfRangeException(nameof(index), index, "PR number must be >= 1.");

        // Sparse wire: exactly the state change, nothing else. The wire
        // key is `state` (string `closed`), not a boolean.
        return SendAsync<PullRequest>(
            HttpMethod.Patch,
            $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/pulls/{index}",
            new Dictionary<string, object?> { ["state"] = "closed" },
            ct);
    }

    /// <summary>
    /// Merges a pull request — backing of <c>merge_pull_request</c> (issue #18,
    /// mutation).
    /// </summary>
    /// <remarks>
    /// Back: <c>POST /repos/{o}/{n}/pulls/{index}/merge</c> with a
    /// <c>{"Do": &lt;strategy&gt;, "delete_branch": &lt;bool&gt;}</c> body. The
    /// strategy field is <c>Do</c> (Gitea/Forgejo's wire name) and the verb is
    /// <c>POST</c>; older Gitea v1.16 docs showed a deprecated
    /// <c>PUT</c>-based contract with <c>accept_type</c>, which current
    /// builds (e.g. the git.home.internal Forgejo) reject with 405
    /// MethodNotAllowed. Verified live: <c>POST + {"Do":"merge"}</c> → 200,
    /// while <c>PUT + {"accept_type":"merge"}</c> → 405.
    /// <see cref="MergePullRequestRequest.DeleteBranch"/>'s value goes on the
    /// wire verbatim; <see cref="MergePullRequestRequest.AcceptType"/> (the
    /// stable MCP parameter name) is sent as <c>Do</c> only when non-null
    /// (server default: <c>merge</c>). The success body is
    /// a bare SHA string (the new merge commit) — this method parses it to
    /// <c>string?</c> (empty body → null) so the MCP surface can decide how
    /// to project it in its result envelope.
    /// Errors: 404 (PR), 409 (not mergeable / behind base), 422 (bad
    /// strategy / PR not open); 405 can also carry a policy message from the
    /// instance (e.g. "not enough approvals" — that is working as intended,
    /// not a wire error).
    /// </remarks>
    public async Task<string?> MergePullRequestAsync(
        string owner, string name, int index, MergePullRequestRequest req, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(req);
        if (index < 1)
            throw new ArgumentOutOfRangeException(nameof(index), index, "PR number must be >= 1.");

        // Only null means "use the server default (merge)". A non-null
        // accept_type must be one of the four valid strategies; empty
        // string is rejected as invalid input (typo / bug).
        if (req.AcceptType is not null
            && req.AcceptType is not ("merge" or "rebase" or "fastforward" or "squash"))
            throw new ArgumentException(
                "accept_type must be one of: merge, rebase, fastforward, squash — or null for the server default (merge). " +
                $"(got '{req.AcceptType}')",
                nameof(req));

        var wire = new Dictionary<string, object?> { ["delete_branch"] = req.DeleteBranch };
        if (!string.IsNullOrWhiteSpace(req.AcceptType))
            wire["Do"] = req.AcceptType;

        var json = await SendAsyncCore(
            HttpMethod.Post,
            $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/pulls/{index}/merge",
            wire,
            null,
            ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(json))
            return null;

        // Gitea's happy path: a bare 40-hex sha (no JSON envelope). Forgejo
        // 24.x+: a JSON object {"merge_commit_sha": "..."} — accept both.
        var trimmed = json.Trim();
        if (trimmed.Length >= 7 && trimmed.Length <= 40
            && trimmed.All(hex => char.IsAsciiHexDigit(hex)))
            return trimmed;

        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var key in new[] { "merge_commit_sha", "sha" })
            {
                if (doc.RootElement.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();
                    if (s is { Length: >= 7 })
                        return s;
                }
            }
        }
        catch (JsonException)
        {
            // fall through — treat as an opaque body; the surface only uses
            // the SHA when it parses cleanly, so an odd body degrades to null.
        }
        return null;
    }

    // ------------------------------------------------------------------
    // File-write ops (issue #19): read one file / create / update / delete.
    //
    // Wire (Gitea/Forgejo contents endpoints):
    // - Read:   GET    /repos/{o}/{n}/contents/{path}[?ref=...]
    //   → a content document with `sha`, `name`, `path`, `size`,
    //     `html_url`, and a base64 `content` field.
    // - Create: POST   /repos/{o}/{n}/contents/{path}
    //           {message, content(base64), branch?, sha?}
    //   → {commit{sha,message,html_url}, content{sha,name,path,size,content}}
    // - Update: PUT    /repos/{o}/{n}/contents/{path}
    //           {message, content(base64), branch?, sha (required)}
    //   → same success shape as create.
    // - Delete: DELETE /repos/{o}/{n}/contents/{path}
    //           {message, branch?, sha (required)}
    //   → {commit{...}} only.
    //
    // base64 is handled transparently here (the surface takes string
    // content); a stale sha surfaces as not_found (404) or conflict (409).
    // ------------------------------------------------------------------

    /// <summary>
    /// Reads one file's metadata + decoded content — backing of
    /// <c>get_file_contents</c> (issue #19). The call returns the content-blob
    /// <see cref="FileContents.Sha"/> that update / delete must echo back.
    /// </summary>
    /// <remarks>Back: <c>GET /repos/{o}/{n}/contents/{path}?ref={branch}</c>.</remarks>
    public async Task<FileContents> GetFileContentsAsync(
        string owner, string name, string path, string? branch = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var relative = path.StartsWith('/') ? path[1..] : path;
        var qs = branch is null ? string.Empty : $"?ref={Uri.EscapeDataString(branch)}";
        var json = await SendAsyncCore(
            HttpMethod.Get, $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/contents/{relative}{qs}", null, null, ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string GetString(string key)
            => root.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() ?? string.Empty
                : string.Empty;

        var content = GetString("content");
        string? decoded = null;
        if (content.Length > 0)
        {
            try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(content)); }
            catch (FormatException) { /* non-base64 (directory listing etc.) → leave undecoded */ }
        }

        return new FileContents
        {
            Sha = string.IsNullOrEmpty(GetString("sha")) ? null : GetString("sha"),
            Name = string.IsNullOrEmpty(GetString("name")) ? null : GetString("name"),
            Path = string.IsNullOrEmpty(GetString("path")) ? null : GetString("path"),
            Size = root.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0,
            HtmlUrl = string.IsNullOrEmpty(GetString("html_url")) ? null : GetString("html_url"),
            Content = decoded ?? string.Empty,
        };
    }

    /// <summary>
    /// Creates (<see cref="HttpMethod.Post"/>) or updates
    /// (<see cref="HttpMethod.Put"/>) one file — backing of <c>edit_file</c>
    /// (issue #19). Pass a blank <paramref name="sha"/> to create; supply the
    /// content-blob SHA to update an existing file.
    /// </summary>
    /// <remarks>Back: <c>POST|PUT /repos/{o}/{n}/contents/{path}</c>.</remarks>
    public async Task<FileWriteResult> CreateOrUpdateFileAsync(
        string owner, string name, string path,
        string message, string content, string? sha, string? branch,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        var relative = path.StartsWith('/') ? path[1..] : path;
        var wire = new Dictionary<string, object?>
        {
            ["message"] = message,
            ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)),
        };
        if (!string.IsNullOrWhiteSpace(branch))
            wire["branch"] = branch;

        var isUpdate = !string.IsNullOrWhiteSpace(sha);
        if (isUpdate)
            wire["sha"] = sha;

        var json = await SendAsyncCore(
            isUpdate ? HttpMethod.Put : HttpMethod.Post,
            $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/contents/{relative}",
            wire, null, ct).ConfigureAwait(false);

        return ProjectFileMutation(json);
    }

    /// <summary>
    /// Deletes one file — backing of <c>delete_file</c> (issue #19).
    /// The content-blob <paramref name="sha"/> is required by the API.
    /// </summary>
    /// <remarks>Back: <c>DELETE /repos/{o}/{n}/contents/{path}</c>.</remarks>
    public async Task<FileWriteResult> DeleteFileAsync(
        string owner, string name, string path, string sha, string message,
        string? branch = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        var relative = path.StartsWith('/') ? path[1..] : path;
        var wire = new Dictionary<string, object?>
        {
            ["message"] = message,
            ["sha"] = sha,
        };
        if (!string.IsNullOrWhiteSpace(branch))
            wire["branch"] = branch;

        var json = await SendAsyncCore(
            HttpMethod.Delete,
            $"/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/contents/{relative}",
            wire, null, ct).ConfigureAwait(false);

        return ProjectFileMutation(json);
    }

    /// <summary>
    /// Maps the <c>{commit{...}, content{...}}</c> mutation wire payload to the
    /// flattened stable <see cref="FileWriteResult"/> envelope.
    /// </summary>
    private static FileWriteResult ProjectFileMutation(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new FileWriteResult();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        FileMutationWireCommit? commit = null;
        if (root.TryGetProperty("commit", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            commit = new FileMutationWireCommit
            {
                Sha = c.TryGetProperty("sha", out var es) ? es.GetString() : null,
                Message = c.TryGetProperty("message", out var em) ? em.GetString() : null,
                HtmlUrl = c.TryGetProperty("html_url", out var eu) ? eu.GetString() : null,
            };
        }

        FileContents? file = null;
        if (root.TryGetProperty("content", out var ct2) && ct2.ValueKind == JsonValueKind.Object)
        {
            string? Str(string k) => ct2.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var raw = ct2.TryGetProperty("content", out var rc) && rc.ValueKind == JsonValueKind.String ? rc.GetString() ?? string.Empty : string.Empty;
            string? decoded = null;
            if (raw.Length > 0)
                try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(raw)); }
                catch (FormatException) { }
            file = new FileContents
            {
                Sha = Str("sha"),
                Name = Str("name"),
                Path = Str("path"),
                Size = ct2.TryGetProperty("size", out var rs) && rs.ValueKind == JsonValueKind.Number ? rs.GetInt64() : 0,
                HtmlUrl = Str("html_url"),
                Content = decoded ?? string.Empty,
            };
        }

        return new FileWriteResult
        {
            CommitSha = commit?.Sha,
            CommitMessage = commit?.Message,
            CommitHtmlUrl = commit?.HtmlUrl,
            File = file,
        };
    }

    // ------------------------------------------------------------------
    // Search (issue #38): search_repos + search_code.
    //
    // Wire (verified via the instance's swagger + live probes,
    // 2026-11-24 — git.home.internal 16.0.3+gitea-1.22.0):
    // - Repo search: GET /repos/search?q=...&sort=...&order=...&limit=...
    //   → the SearchResults envelope {ok: bool, data: Repository[]} —
    //   NOT the bare array the list endpoints use. Results are scoped to
    //   the repositories the calling identity can see (authenticated:
    //   its repos incl. private; anonymous: public only — verified: an
    //   anonymous search returns ok=true with data=[], the same query
    //   with a token returns the matching repos). `total` is best
    //   effort: the x-total-count header is present on some response
    //   paths and absent on others, so ListResult.Total may be null.
    // - Code search: GET /repos/search/code?q=...&owner=...&repo=...
    //   — NOT served on the acceptance instance: every candidate route
    //   404s and the instance's swagger carries no code-search path.
    //   The client surfaces that as SearchDisabledException → the MCP
    //   surface's typed `search_disabled` error (issue #38 contract:
    //   "403/404 on disabled instance feature returns a typed
    //   search_disabled error, not a crash").
    // ------------------------------------------------------------------

    /// <summary>
    /// Searches repositories instance-wide — backing of the
    /// <c>search_repos</c> MCP tool (issue #38). Unlike
    /// <see cref="ListRepositoriesAsync"/> (user-scoped
    /// <c>GET /user/repos</c>), this finds repositories in any
    /// organization the calling identity can see.
    /// </summary>
    /// <remarks>
    /// Back: <c>GET /repos/search?q=…&amp;sort=…&amp;order=…&amp;limit=…</c>. The
    /// response is the <c>{ok, data[]}</c> SearchResults envelope; this
    /// method parses it into the standard <see cref="ListResult{T}"/>
    /// shape (items + count + total + next_page) so the MCP payload
    /// matches every other list tool. <paramref name="sort"/> and
    /// <paramref name="order"/> are pass-through — the instance
    /// validates them (sort: alpha/created/updated/size/git_size/
    /// lfs_size/id/stars/forks; order: asc/desc) and answers 422 for
    /// anything else. <paramref name="limit"/> is expected pre-clamped
    /// by the caller (the MCP surface clamps to 1…100).
    /// Errors: <see cref="SearchDisabledException"/> when the instance
    /// does not serve the route (403/404); 422 for a bad sort value.
    /// </remarks>
    public Task<ListResult<Repository>> SearchRepositoriesAsync(
        string query, string? sort, string? order, int page, int limit, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (page < 1)
            throw new ArgumentOutOfRangeException(nameof(page), page, "page must be >= 1.");
        if (limit < 1)
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "limit must be >= 1.");
        var q = "q=" + Uri.EscapeDataString(query) + "&page=" + page + "&limit=" + limit;
        if (!string.IsNullOrWhiteSpace(sort))
            q += "&sort=" + Uri.EscapeDataString(sort);
        if (!string.IsNullOrWhiteSpace(order))
            q += "&order=" + Uri.EscapeDataString(order);
        return SendSearchAsync<Repository>("/repos/search", q, page, limit, ct);
    }

    /// <summary>
    /// Searches code — backing of the <c>search_code</c> MCP tool
    /// (issue #38).
    /// </summary>
    /// <remarks>
    /// Back: <c>GET /repos/search/code?q=…&amp;owner=…&amp;repo=…&amp;limit=…</c>
    /// (the Gitea 1.22 code-search route). The acceptance instance does
    /// not serve this route (verified 2026-11-24: 404 on every candidate
    /// route; no code-search path in the instance's swagger), so calls
    /// against it surface <see cref="SearchDisabledException"/> — the
    /// MCP <c>search_disabled</c> error. On instances that DO run the
    /// code-search indexer, the <c>{ok, data[]}</c> entries are passed
    /// through verbatim as JSON nodes (the per-build result shape
    /// varies, so no fixed projection is applied).
    /// </remarks>
    public Task<ListResult<JsonNode>> SearchCodeAsync(
        string q, string? owner, string? repo, int limit, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(q);
        if (limit < 1)
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "limit must be >= 1.");
        var query = "q=" + Uri.EscapeDataString(q) + "&limit=" + limit;
        if (!string.IsNullOrWhiteSpace(owner))
            query += "&owner=" + Uri.EscapeDataString(owner);
        if (!string.IsNullOrWhiteSpace(repo))
            query += "&repo=" + Uri.EscapeDataString(repo);
        return SendSearchAsync<JsonNode>("/repos/search/code", query, 1, limit, ct);
    }

    /// <summary>
    /// Shared pipeline for the search endpoints: GET with a pre-built
    /// query string, parse the <c>{ok, data[]}</c> SearchResults
    /// envelope (tolerating a bare top-level array on other builds),
    /// map 403/404 to <see cref="SearchDisabledException"/>, and project
    /// the paging metadata (x-total-count header, plus the Link /
    /// full-page heuristic via <see cref="ComputeNextPage"/>).
    /// </summary>
    private async Task<ListResult<T>> SendSearchAsync<T>(string path, string query, int page, int pageLimit, CancellationToken ct)
    {
        string json;
        long? total;
        string? link;
        try
        {
            (json, total, link) = await SendAsyncCoreWithTotal(
                HttpMethod.Get, AppendQuery(path, query), null, null, ct).ConfigureAwait(false);
        }
        catch (ForgejoException e) when (e.StatusCode is 404 or 403)
        {
            // Route not served (or the identity barred from it): a
            // capability-level failure, not a missing object. Typed so
            // the MCP surface maps it to `search_disabled` instead of
            // not_found / forbidden (issue #38).
            throw new SearchDisabledException(
                $"{PathOnly(path)} is not served by this Forgejo instance (HTTP {e.StatusCode}) — " +
                "the search capability is disabled or unknown on this build. Do not retry; use the " +
                "list_* tools instead.",
                e.StatusCode, e.ResponseBody, e);
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        // This instance answers {"ok":true,"data":[...]}; other builds
        // may answer a bare array — tolerate both.
        var dataEl = root.ValueKind == JsonValueKind.Array
            ? root
            : root.GetProperty("data");
        var items = ForgejoJson.FromJson<IReadOnlyList<T>>(dataEl.GetRawText())
            ?? throw new ForgejoException($"Search response for {PathOnly(path)} carried no usable `data` array.");
        return new ListResult<T>(items, total)
        {
            NextPageHint = ComputeNextPage(new Page { Number = page, Size = pageLimit }, link, items.Count),
        };
    }

    // ------------------------------------------------------------------
    // Capability probes (issue #61): startup detection of instance
    // features that this Forgejo build may not serve at all.
    //
    // Motivation: `search_code` only reveals a missing code-search
    // endpoint when it is CALLED (typed `search_disabled` error) — an
    // agent discovers the gap mid-task, after having spent a call and
    // possibly having planned around the wrong tool. The probe runs
    // once per process at startup (Program.cs) and feeds the
    // `forgejo://capabilities` MCP resource, so clients can read the
    // state BEFORE tool selection.
    //
    // Fail-open contract: the probe never throws on failure (only
    // genuine cancellation propagates) and never blocks startup — an
    // unexpected status or transport failure reports `unknown`, never
    // `disabled`, so infra flakiness is not misreported as a missing
    // capability. The runtime `search_disabled` error stays the
    // backstop (the capability can change without a server restart).
    // ------------------------------------------------------------------

    /// <summary>
    /// Route probed for the code-search capability — the same route the
    /// <c>search_code</c> tool uses, so the probe cannot diverge from
    /// the tool's actual capability check.
    /// </summary>
    public const string CodeSearchRoute = "/repos/search/code";

    /// <summary>
    /// Probes every known instance capability and snapshots the results.
    /// One cheap GET per capability; called once at server startup.
    /// </summary>
    /// <remarks>
    /// Fail-open by contract: probe failures are reported as
    /// <see cref="CapabilityState.Unknown"/>, never thrown (genuine
    /// <see cref="OperationCanceledException"/> aside), so a flaky or
    /// unreachable instance cannot block server startup.
    /// </remarks>
    public async Task<CapabilitiesReport> ProbeCapabilitiesAsync(CancellationToken ct = default)
    {
        var probes = new List<CapabilityProbeResult>
        {
            await ProbeCodeSearchAsync(ct).ConfigureAwait(false),
        };
        return new CapabilitiesReport(DateTimeOffset.UtcNow, probes);
    }

    /// <summary>
    /// Probes <see cref="CodeSearchRoute"/>: 2xx →
    /// <see cref="CapabilityState.Available"/>; 403/404/405 →
    /// <see cref="CapabilityState.Disabled"/>; anything else (5xx,
    /// transport failure, unexpected body) →
    /// <see cref="CapabilityState.Unknown"/> (fail-open).
    /// </summary>
    private async Task<CapabilityProbeResult> ProbeCodeSearchAsync(CancellationToken ct)
    {
        try
        {
            // Same route + pipeline as the search_code tool. limit=1 keeps
            // the probe cheap; the body is discarded — only the status
            // class matters.
            await SendSearchAsync<JsonNode>(
                    CodeSearchRoute, "q=capability-probe&limit=1", 1, 1, ct)
                .ConfigureAwait(false);
            return new CapabilityProbeResult(
                "code_search", CapabilityState.Available, CodeSearchRoute, null,
                "route served (HTTP 2xx)");
        }
        catch (SearchDisabledException e) when (e.StatusCode is 403 or 404 or 405)
        {
            // SendSearchAsync already typed 403/404 as SearchDisabled —
            // the same class of failure the runtime `search_disabled`
            // error reports. (Not a ForgejoException: it derives from
            // Exception directly, hence its own catch.)
            return new CapabilityProbeResult(
                "code_search", CapabilityState.Disabled, CodeSearchRoute, e.StatusCode, e.Message);
        }
        catch (ForgejoException e) when (e.StatusCode is 403 or 404 or 405)
        {
            // 405 (route exists, GET barred) lands here as a plain
            // ForgejoException. Either way: not served on this build.
            return new CapabilityProbeResult(
                "code_search", CapabilityState.Disabled, CodeSearchRoute, e.StatusCode, e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // 5xx, transport failure, unexpected body shape: fail open —
            // report unknown with the evidence, never claim "disabled".
            return new CapabilityProbeResult(
                "code_search", CapabilityState.Unknown, CodeSearchRoute,
                (e as ForgejoException)?.StatusCode, e.Message);
        }
    }

    // ------------------------------------------------------------------
    // Wire / retry / error pipeline
    // ---------------------------------------------------------------------------

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        var json = await SendAsyncCore(method, path, body, null, ct).ConfigureAwait(false);
        if (typeof(T) == typeof(string))
            return (T)(object)json;
        if (string.IsNullOrWhiteSpace(json))
            throw new ForgejoException($"Empty response deserialising to {typeof(T).Name} from {method} {PathOnly(path)}.");
        try
        {
            var v = ForgejoJson.FromJson<T>(json);
            if (v is null)
                throw new ForgejoException($"Null deserialising {typeof(T).Name} from {method} {PathOnly(path)}.");
            return v;
        }
        catch (JsonException je)
        {
            throw new ForgejoException($"Forgejo response for {method} {PathOnly(path)} is not valid {typeof(T).Name}: {je.Message}", responseBody: json, inner: je);
        }
    }

    private async Task<ListResult<T>> SendPagedAsync<T>(string path, string? query, Page page, Action<HttpRequestMessage>? extra, CancellationToken ct)
    {
        var full = AppendQuery(path, query);
        var (json, total, link) = await SendAsyncCoreWithTotal(HttpMethod.Get, full, null, extra, ct).ConfigureAwait(false);
        var items = ForgejoJson.FromJson<IReadOnlyList<T>>(json)
            ?? throw new ForgejoException($"List response for {path} was not a JSON array.");
        return new ListResult<T>(items, total)
        {
            NextPageHint = ComputeNextPage(page, link, items.Count),
        };
    }

    private async Task<(byte[] bytes, string contentType)> SendRawAsync(HttpMethod method, string path, CancellationToken ct)
    {
        var (bytes, status, contentType, _, _) = await SendAsyncCoreBytes(method, path, null, ct).ConfigureAwait(false);
        bytes ??= [];
        if (status < 200 || status >= 300)
            throw new ForgejoException($"GET {PathOnly(path)} failed with HTTP {status} {HttpDescription(status)}.", status, responseBody: Encoding.UTF8.GetString(bytes));
        if (bytes.Length == 0)
            throw new ForgejoException($"GET {PathOnly(path)} returned no body.");
        return (bytes, contentType ?? string.Empty);
    }

    private async Task<string> SendAsyncCore(
        HttpMethod method, string path, object? body, Action<HttpRequestMessage>? extra, CancellationToken ct)
        // Pass `extra` through (was `null!` — a dead parameter that dropped
        // per-request hooks; all existing callers pass null, so this is
        // behavior-preserving for them and required for the multipart
        // asset upload, issue #40).
        => (await SendAsyncCoreWithTotal(method, path, body, extra, ct).ConfigureAwait(false)).Json;

    /// <summary>
    /// Sends a JSON request and returns the response body decoded as UTF-8
    /// text — for endpoints whose payload is not a typed document (e.g. the
    /// <c>.diff</c> unified-patch endpoint). Errors: <see cref="ForgejoException"/>
    /// for non-2xx statuses / transport failures (same contract as <see cref="SendAsync{T}"/>).
    /// </summary>
    private Task<string> SendTextAsync(HttpMethod method, string path, CancellationToken ct)
        => SendAsyncCore(method, path, null, null, ct);

    private async Task<(string Json, long? Total, string? Link)> SendAsyncCoreWithTotal(
        HttpMethod method, string path, object? body, Action<HttpRequestMessage>? extra, CancellationToken ct)
    {
        var (bytes, status, contentType, totalCountHeader, link) = await SendAsyncCoreBytes(method, path, body, ct, extra).ConfigureAwait(false);
        if (status < 200 || status >= 300)
            throw new ForgejoException(
                $"{method} {PathOnly(path)} failed with HTTP {status} {HttpDescription(status)}.",
                status,
                TryExtractErrorCode(bytes) ?? null,
                Encoding.UTF8.GetString(bytes ?? Array.Empty<byte>()));

        var json = bytes is null ? string.Empty : Encoding.UTF8.GetString(bytes);
        // Prefer the instance's paging header (the canonical source of truth);
        // fall back to an embedded "total" field for shapes that carry one.
        long? total = null;
        if (!string.IsNullOrEmpty(totalCountHeader) && long.TryParse(totalCountHeader, out var t))
            total = t;
        else if (TryExtractTotal(bytes, out var t2))
            total = t2;
        return (json, total, link);
    }

    private async Task<(byte[]? bytes, int status, string contentType, string? totalCount, string? link)> SendAsyncCoreBytes(
        HttpMethod method, string path, object? body, CancellationToken ct, Action<HttpRequestMessage>? extra = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var url = BuildUrl(path);
        var totalAttempts = _maxRetries + 1;
        TimeSpan? lastRetryAfter = null;
        Exception? lastTransport = null;

        for (var attempt = 0; attempt < totalAttempts; attempt++)
        {
            if (attempt > 0)
            {
                var delay = ComputeDelay(attempt - 1);
                if (lastRetryAfter is { } ra && ra > delay)
                    delay = ra;
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
            }

            HttpResponseMessage? response = null;
            try
            {
                response = await SendOnceAsync(method, url, body, extra, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // User cancellation: don't retry.
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException)
            {
                lastTransport = ex;
                if (attempt == totalAttempts - 1)
                {
                    throw new ForgejoException(
                        $"Transport error contacting {method} {PathOnly(path)} after {totalAttempts} attempt(s): {ex.Message}",
                        inner: ex);
                }
                // Retryable: loop.
                continue;
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                var text = bytes is null || bytes.Length == 0 ? null : Encoding.UTF8.GetString(bytes);

                // Capture paging + retry hints before the response is disposed.
                lastRetryAfter = ParseRetryAfter(response);
                var totalCount = response.Headers.TryGetValues("x-total-count", out var tc)
                    ? string.Join(",", tc)
                    : null;
                var link = response.Headers.TryGetValues("Link", out var lk)
                    ? string.Join(",", lk)
                    : null;

                if (status < 200 || status >= 300)
                {
                    if (IsRetryable(status) && attempt < totalAttempts - 1)
                        continue; // transient failure: loop
                    throw new ForgejoException(
                        $"{method} {PathOnly(path)} failed with HTTP {status} {HttpDescription(status)}.",
                        statusCode: status,
                        errorCode: TryExtractErrorCode(bytes),
                        responseBody: text);
                }
                return (bytes ?? Array.Empty<byte>(), status, contentType, totalCount, link);
            }
        }

        throw new ForgejoException($"Retries exhausted contacting {method} {PathOnly(path)}.", inner: lastTransport);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        HttpMethod method, Uri url, object? body, Action<HttpRequestMessage>? extra, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url)
        {
            Headers = { Accept = { new MediaTypeWithQualityHeaderValue("application/json") } },
        };
        if (body is not null)
        {
            var json = body is string s ? s : ForgejoJson.ToJson(body);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        _credentials.ApplyTo(request);
        extra?.Invoke(request);

        // SendAsync owns the response; caller disposes.
        return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------

    private TimeSpan ComputeDelay(int n) =>
        _retryBaseDelay * Math.Pow(2, Math.Min(10, n));

    private Uri BuildUrl(string path)
    {
        var trimmed = path.StartsWith('/') ? path[1..] : path;
        if (string.IsNullOrEmpty(trimmed))
            return _baseUrl;
        return new Uri(_baseUrl, trimmed);
    }

    /// <summary>
    /// Normalizes an instance root (e.g. <c>https://git.home.internal</c> or
    /// <c>https://git.home.internal/forgejo</c>) to the REST API root
    /// <c>https://git.home.internal/api/v1/</c>. Idempotent: URLs that already
    /// end in <c>/api/v1</c> (or <c>/api/v1/</c>) are left unchanged.
    /// </summary>
    private static Uri NormalizeApiRoot(Uri instanceRoot)
    {
        // Strip any trailing slash, then check for /api/v1.
        var builder = new UriBuilder(instanceRoot);
        var path = builder.Path ?? "/";
        // Remove trailing slash(es) for comparison.
        var trailing = path.TrimEnd('/');
        var basePath = trailing.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase)
            ? trailing
            : trailing + "/api/v1";
        builder.Path = basePath + "/";
        return builder.Uri;
    }

    private static string PathOnly(string path)
    {
        var q = path.IndexOf('?');
        return q < 0 ? path : path[..q];
    }

    private static string AppendQuery(string path, string? query)
    {
        if (string.IsNullOrEmpty(query))
            return path;
        var sep = path.Contains('?') ? "&" : "?";
        return $"{path}{sep}{query}";
    }

    /// <summary>
    /// Derives the 1-based next-page hint for a list response.
    /// Preference order:
    /// <list type="number">
    /// <item>A <c>Link: rel="next"</c> header (the canonical source) — extract
    /// its <c>page</c> query parameter.</item>
    /// <item>Heuristic: the current page came back full (<paramref name="count"/>
    /// equals the page <c>Size</c>), so a next page may exist → <c>Number + 1</c>.</item>
    /// <item>A short page (<paramref name="count"/> &lt; <c>Size</c>) → no
    /// successor → <c>null</c>.</item>
    /// </list>
    /// </summary>
    private static int? ComputeNextPage(Page page, string? link, int count)
    {
        // 1) Link header wins.
        if (!string.IsNullOrEmpty(link) && TryParseLinkPage(link, out var linkPage) && linkPage >= 1)
            return linkPage;
        // 2) Heuristic.
        if (count < page.Size)
            return null;
        return page.Number + 1;
    }

    /// <summary>
    /// Extracts a 1-based <c>page</c> query parameter from the first
    /// <c>rel="next"</c> target in a <c>Link</c> header value. Returns
    /// <c>false</c> when the header has no <c>rel="next"</c> target or its
    /// <c>page</c> parameter is absent/non-numeric.
    /// </summary>
    private static bool TryParseLinkPage(string link, out int page)
    {
        page = 0;
        // The standard shape is <https://…/…?page=2&limit=30>; rel="next".
        // Scan each comma-separated field and pick the one tagged rel="next".
        var match = LinkNextRegex.Match(link);
        if (!match.Success)
            return false;
        var uriPart = match.Groups[1].Value.Trim().Trim('<', '>');
        var q = uriPart.IndexOf('?', StringComparison.Ordinal);
        if (q < 0)
            return false;
        foreach (var pair in uriPart[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 &&
                string.Equals(kv[0], "page", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(kv[1], out var p))
            {
                page = p;
                return true;
            }
        }
        return false;
    }

    private static readonly System.Text.RegularExpressions.Regex LinkNextRegex =
        new(@"<([^>]*?)>\s*;\s*rel=""next""",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsRetryable(int status)
        => status == 429 || (status >= 500 && status < 600);

    private static string HttpDescription(int status)
    {
        try
        {
            return ((HttpStatusCode)status).ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
    {
        var ra = response.Headers.RetryAfter;
        if (ra is null)
            return null;
        if (ra.Delta is { } delta)
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (ra.Date is { } date)
        {
            var span = date.ToUniversalTime() - DateTimeOffset.UtcNow;
            return span < TimeSpan.Zero ? TimeSpan.Zero : span;
        }
        return null;
    }

    private static string? TryExtractErrorCode(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var key in new[] { "error", "code", "message" })
            {
                if (doc.RootElement.TryGetProperty(key, out var el) && el.ValueKind is JsonValueKind.String)
                    return el.GetString();
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryExtractTotal(byte[]? bytes, out long total)
    {
        total = 0;
        if (bytes is null || bytes.Length == 0)
            return false;
        // Forgejo returns a total_count on the page envelope for some endpoints;
        // list endpoints return an array and total_count in the response header
        // "Total-Count", so this helper is currently used as a no-op fallback
        // for shapes that embed "total" in the JSON.
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            foreach (var key in new[] { "total_count", "totalCount", "total" })
            {
                if (doc.RootElement.TryGetProperty(key, out var el) && el.TryGetInt64(out var v))
                {
                    total = v;
                    return true;
                }
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsLikelyText(byte[]? bytes, string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            var ct = contentType.ToLowerInvariant();
            if (ct.StartsWith("text/", StringComparison.Ordinal) ||
                ct.Contains("json", StringComparison.Ordinal) ||
                ct.Contains("xml", StringComparison.Ordinal) ||
                ct.Contains("javascript", StringComparison.Ordinal) ||
                ct.Contains("yaml", StringComparison.Ordinal) ||
                ct.Contains("csv", StringComparison.Ordinal) ||
                ct.Contains("plain", StringComparison.Ordinal) ||
                ct.Contains("html", StringComparison.Ordinal))
                return true;
            return false;
        }
        if (bytes is null || bytes.Length == 0)
            return true;
        // Heuristic: no NUL byte in the first 1KB ⇒ treat as text.
        var n = Math.Min(1024, bytes.Length);
        for (var i = 0; i < n; i++)
            if (bytes[i] == 0)
                return false;
        return true;
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Mutation payload for <see cref="ForgejoClient.CreateIssueAsync"/>.
/// Maps to the <c>POST /repos/{o}/{r}/issues</c> body.
/// </summary>
public sealed record CreateIssueRequest
{
    /// <summary>Issue title (required).</summary>
    public string Title { get; init; } = null!;

    /// <summary>Issue body (Markdown; nullable).</summary>
    public string? Body { get; init; }

    /// <summary>
    /// Label ids to attach (must exist in the repo). The Forgejo issue-create
    /// endpoint expects numeric label ids, not names — sending names produces a
    /// 422 ("cannot unmarshal string into ... CreateIssueOption.labels of type
    /// int64"). Resolve names to ids first (e.g. via `list_labels`).
    /// </summary>
    public IReadOnlyList<long> Labels { get; init; } = [];

    /// <summary>Assignee usernames (must exist on the instance).</summary>
    public IReadOnlyList<string> Assignees { get; init; } = []
;

    /// <summary>Milestone number, when the repository has milestones.</summary>
    public long? Milestone { get; init; }
}

/// <summary>
/// Wire form of a branch endpoint entry: <c>{ name, commit: { id, message,
/// url, … } }</c>. The public <see cref="Branch"/> is a flatter, first-line-only
/// projection of this shape. Kept as raw JSON so future Forgejo revisions
/// keep deserialising even if they add fields.
/// </summary>
public sealed record BranchWire
{
    /// <summary>Branch name.</summary>
    public string Name { get; init; } = null!;

    /// <summary>Nested tip-commit (id/message/url).</summary>
    public BranchWireCommit? Commit { get; init; }
}

/// <summary>Nested commit of <see cref="BranchWire"/> (subset of fields).</summary>
public sealed record BranchWireCommit
{
    /// <summary>Full SHA.</summary>
    public string? Id { get; init; }

    /// <summary>Full commit message (subject + body).</summary>
    public string? Message { get; init; }

    /// <summary>Commit page URL.</summary>
    public string? Url { get; init; }
}

/// <summary>
/// Mutation payload for <see cref="ForgejoClient.UpdateIssueAsync"/>.
/// Maps to the sparse <c>PATCH /repos/{o}/{n}/issues/{index}</c> body.
/// Only the non-<c>null</c> fields are sent. Labels are mutated by <em>id</em>
/// (callers are expected to use <c>list_labels</c> first to obtain ids).
/// </summary>
public sealed record UpdateIssueRequest
{
    /// <summary>New title (set to non-empty to change).</summary>
    public string? Title { get; init; }

    /// <summary>New body (Markdown; set to non-null to change).</summary>
    public string? Body { get; init; }

    /// <summary>New state: <c>open</c> or <c>closed</c>.</summary>
    public string? State { get; init; }

    /// <summary>
    /// Replace the issue's assignee set with exactly these logins.
    /// An empty list is only valid here when <see cref="ClearAssignees"/> is
    /// also true (see the MCP surface opt-in contract) — otherwise passing
    /// an empty list without the flag is rejected on the tool side.
    /// </summary>
    public IReadOnlyList<string>? Assignees { get; init; }

    /// <summary>
    /// Explicit opt-in to clear the assignee set to zero. When <c>true</c>,
    /// <see cref="Assignees"/> (even empty) is transmitted as-is. When
    /// <c>false</c> (default), an empty <see cref="Assignees"/> list is
    /// dropped from the payload to avoid accidental unassignment.
    /// </summary>
    public bool ClearAssignees { get; init; }

    /// <summary>
    /// Milestone id to set (id; obtain from the instance's milestones or use
    /// the issue's current milestone id to preserve it).
    /// </summary>
    public long? MilestoneId { get; init; }

    /// <summary>
    /// Replace the issue's label set with exactly these label <em>ids</em>
    /// (caller must <c>list_labels</c> first). When <c>null</c>, labels are
    /// left untouched.
    /// </summary>
    public IReadOnlyList<long>? Labels { get; init; }

    /// <summary>Label ids to ADD (incremental; do not remove others).</summary>
    public IReadOnlyList<long>? AddLabelIds { get; init; }

    /// <summary>Label ids to REMOVE (incremental; do not change others).</summary>
    public IReadOnlyList<long>? RemoveLabelIds { get; init; }
}

/// <summary>
/// The sparse wire fields for updating a label (issue #39). All fields
/// optional; a request with no fields is rejected (no_fields) — a
/// zero-field update is a caller error, not a no-op against the API.
/// Maps to the <c>EditLabelOption</c> PATCH body
/// <c>{name?, color?, description?}</c> of
/// <c>PATCH /repos/{o}/{n}/labels/{id}</c>.
/// </summary>
public sealed record UpdateLabelRequest
{
    /// <summary>New label name (rename).</summary>
    public string? Name { get; init; }

    /// <summary>New label color, e.g. "ff0000".</summary>
    public string? Color { get; init; }

    /// <summary>New label description.</summary>
    public string? Description { get; init; }
}

