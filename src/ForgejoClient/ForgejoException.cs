namespace Forgejo.Client;

/// <summary>
/// Thrown when a Forgejo API call fails: a non-2xx response (after retries),
/// a transport error, or a deserialization problem. Carries the HTTP status
/// and the raw server body when available.
/// </summary>
public sealed class ForgejoException : Exception
{
    /// <summary>The HTTP status code, or <c>null</c> for transport-level failures.</summary>
    public int? StatusCode { get; }

    /// <summary>The machine-readable error code from the server body, when present.</summary>
    public string? ErrorCode { get; }

    /// <summary>The raw response body, for diagnostics.</summary>
    public string? ResponseBody { get; }

    public ForgejoException(string message, int? statusCode = null, string? errorCode = null, string? responseBody = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        ResponseBody = responseBody;
    }
}

/// <summary>
/// Thrown by the search endpoints (<c>GET /repos/search</c>,
/// <c>GET /repos/search/code</c>) when the instance does not serve the
/// route (HTTP 403/404) — i.e. the search capability is disabled or
/// unknown on this Forgejo build. Distinct from <see cref="ForgejoException"/>
/// because the caller's next step differs: this is a capability-level
/// failure, not a missing object — the MCP surface maps it to the typed
/// <c>search_disabled</c> error instead of <c>not_found</c> /
/// <c>forbidden</c> (see issue #38).
/// </summary>
public sealed class SearchDisabledException : Exception
{
    /// <summary>The HTTP status that revealed the route is not served.</summary>
    public int? StatusCode { get; }

    /// <summary>The raw server body (usually a plain "page not found").</summary>
    public string? ServerBody { get; }

    public SearchDisabledException(string message, int? statusCode = null, string? serverBody = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ServerBody = serverBody;
    }
}

/// <summary>
/// Thrown by <c>GET /orgs/{org}/repos</c> when the organization does not
/// exist or is not visible to the token (HTTP 404). Distinct from
/// <see cref="ForgejoException"/> because the caller's next step differs:
/// the org itself is missing (check the login), not "some object inside a
/// valid scope". The MCP surface maps it to the typed <c>org_not_found</c>
/// error instead of the generic <c>not_found</c> (see issue #43).
/// </summary>
public sealed class OrgNotFoundException : Exception
{
    /// <summary>The organization login that could not be resolved.</summary>
    public string Org { get; }

    /// <summary>The raw server body, for diagnostics.</summary>
    public string? ServerBody { get; }

    public OrgNotFoundException(string org, string message, string? serverBody = null, Exception? inner = null)
        : base(message, inner)
    {
        Org = org;
        ServerBody = serverBody;
    }
}

/// <summary>
/// Thrown by <c>create_branch</c> when the <c>from</c> ref cannot be
/// resolved to a branch, tag, or commit. The instance answers an unknown
/// <c>old_ref_name</c> on the create endpoint with a bare HTTP 500
/// (verified live 2026-12-05), so the client resolves the ref up front
/// (git/refs for branches and tags, git/commits for SHAs) to make the
/// typed <c>ref_not_found</c> error possible (issue #42).
/// </summary>
public sealed class RefNotFoundException : Exception
{
    /// <summary>The unresolvable ref the caller passed as <c>from</c>.</summary>
    public string From { get; }

    /// <summary>The raw server body, for diagnostics (when available).</summary>
    public string? ServerBody { get; }

    public RefNotFoundException(string from, string message, string? serverBody = null, Exception? inner = null)
        : base(message, inner)
    {
        From = from;
        ServerBody = serverBody;
    }
}

/// <summary>
/// Thrown by <c>create_branch</c> when the branch already exists (HTTP
/// 409). Carries the current HEAD sha of the existing branch when it
/// could be fetched, so the caller can decide whether to reuse it instead
/// of crashing on the conflict (issue #42: typed <c>branch_exists</c>).
/// </summary>
public sealed class BranchExistsException : Exception
{
    /// <summary>The branch name that already exists.</summary>
    public string Branch { get; }

    /// <summary>
    /// Full SHA of the existing branch's HEAD, or <c>null</c> when the
    /// best-effort lookup failed (e.g. a racing delete).
    /// </summary>
    public string? HeadSha { get; }

    /// <summary>The raw server body, for diagnostics.</summary>
    public string? ServerBody { get; }

    public BranchExistsException(string branch, string? headSha, string message, string? serverBody = null, Exception? inner = null)
        : base(message, inner)
    {
        Branch = branch;
        HeadSha = headSha;
        ServerBody = serverBody;
    }
}

/// <summary>
/// Thrown by <c>create_release</c> when the tag already has a release
/// (HTTP 409). Mapped to the typed <c>tag_already_exists</c> error
/// (issue #40). NOTE: the instance's 409 message reads "Release has no
/// Tag" — a known misleading Gitea wording for this conflict; the
/// status code is the reliable signal, and the exception message says
/// so explicitly.
/// </summary>
public sealed class TagAlreadyExistsException : Exception
{
    /// <summary>The tag that already has a release.</summary>
    public string Tag { get; }

    /// <summary>The raw server body, for diagnostics.</summary>
    public string? ServerBody { get; }

    public TagAlreadyExistsException(string tag, string message, string? serverBody = null, Exception? inner = null)
        : base(message, inner)
    {
        Tag = tag;
        ServerBody = serverBody;
    }
}

/// <summary>
/// Thrown by the release tools when the instance answers 403 — the token
/// lacks write permission on the repository. Mapped to the typed
/// <c>no_permission</c> error (issue #40), scoped to the release tools so
/// the 403 mapping of every other tool is unchanged.
/// </summary>
public sealed class NoPermissionException : Exception
{
    /// <summary>The raw server body, for diagnostics.</summary>
    public string? ServerBody { get; }

    public NoPermissionException(string message, string? serverBody = null, Exception? inner = null)
        : base(message, inner)
    {
        ServerBody = serverBody;
    }
}

/// <summary>
/// Thrown by <c>create_repo</c> when a repository with the same name
/// already exists under the target owner (HTTP 409 —
/// <c>{"message":"The repository with the same name already exists."}</c>,
/// verified live 2026-12-05). Mapped to the typed <c>repo_exists</c>
/// error (issue #41).
/// </summary>
public sealed class RepoExistsException : Exception
{
    /// <summary>The repository name that collided.</summary>
    public string Name { get; }

    /// <summary>The raw server body, for diagnostics.</summary>
    public string? ServerBody { get; }

    public RepoExistsException(string name, string message, string? serverBody = null, Exception? inner = null)
        : base(message, inner)
    {
        Name = name;
        ServerBody = serverBody;
    }
}

/// <summary>
/// Thrown by <c>fork_repo</c> when the target identity has already forked
/// the source repository (HTTP 409 —
/// <c>{"message":"repository is already forked by user [uname: …, repo path: …, fork path: …]"}</c>,
/// verified live 2026-12-05). Mapped to the typed <c>fork_exists</c>
/// error carrying the existing fork's path — and, best effort, its
/// browser URL (issue #41: "existing fork → typed fork_exists with the
/// fork's url, not a 409 crash").
/// </summary>
public sealed class ForkExistsException : Exception
{
    /// <summary>The source repository (<c>owner/name</c>) that is already forked.</summary>
    public string SourceRepo { get; }

    /// <summary>The existing fork's <c>owner/name</c>, when the server named it.</summary>
    public string? ForkPath { get; }

    /// <summary>The existing fork's browser URL, when the best-effort lookup succeeded.</summary>
    public string? ForkUrl { get; }

    /// <summary>The raw server body, for diagnostics.</summary>
    public string? ServerBody { get; }

    public ForkExistsException(string sourceRepo, string? forkPath, string? forkUrl, string message, string? serverBody = null, Exception? inner = null)
        : base(message, inner)
    {
        SourceRepo = sourceRepo;
        ForkPath = forkPath;
        ForkUrl = forkUrl;
        ServerBody = serverBody;
    }
}

/// <summary>
/// Thrown by <c>update_repo</c> when the requested rename collides with
/// an existing repository (HTTP 422 —
/// <c>{"message":"repository already exists [uname: …, name: …]"}</c>,
/// verified live 2026-12-05). Mapped to the typed <c>name_taken</c>
/// error (issue #41). Other 422s (validation unrelated to the name) are
/// NOT mapped — they pass through as <c>http_422</c>.
/// </summary>
public sealed class NameTakenException : Exception
{
    /// <summary>The repository name the rename collided with.</summary>
    public string NewName { get; }

    /// <summary>The raw server body, for diagnostics.</summary>
    public string? ServerBody { get; }

    public NameTakenException(string newName, string message, string? serverBody = null, Exception? inner = null)
        : base(message, inner)
    {
        NewName = newName;
        ServerBody = serverBody;
    }
}

/// <summary>
/// Thrown by the repo tools when a repository name violates the
/// client-side charset rules (issue #41). Mapped to the shared
/// <c>name_invalid</c> error with zero HTTP calls (the same code
/// <c>create_branch</c> uses for branch names); the instance re-validates
/// server-side and a rejection there (422) passes through as
/// <c>http_422</c>.
/// </summary>
public sealed class RepoNameInvalidException : Exception
{
    /// <summary>The repository name that was rejected.</summary>
    public string RepoName { get; }

    /// <summary>The violated rule, in human-readable form.</summary>
    public string Rule { get; }

    /// <summary>The raw server body, when the rejection came from the server.</summary>
    public string? ServerBody { get; }

    public RepoNameInvalidException(string repoName, string rule, string message, string? serverBody = null, Exception? inner = null)
        : base(message, inner)
    {
        RepoName = repoName;
        Rule = rule;
        ServerBody = serverBody;
    }
}

/// <summary>
/// Thrown by the <c>create_branch</c> surface when the branch name
/// violates the client-side charset rules (git check-ref-format subset).
/// Mapped to the typed <c>name_invalid</c> error with zero HTTP calls
/// (issue #42); the instance re-validates server-side and a server-side
/// rejection (422) passes through as <c>http_422</c>.
/// </summary>
public sealed class BranchNameInvalidException : Exception
{
    /// <summary>The rejected branch name.</summary>
    public string Branch { get; }

    /// <summary>The rule the name violated (human-readable).</summary>
    public string Rule { get; }

    public BranchNameInvalidException(string branch, string rule, string message, Exception? inner = null)
        : base(message, inner)
    {
        Branch = branch;
        Rule = rule;
    }
}
