namespace Forgejo.Client;

/// <summary>
/// Availability state of one instance capability, as concluded by a
/// startup probe (issue #61).
/// </summary>
public enum CapabilityState
{
    /// <summary>The probed route was served (HTTP 2xx) — the capability works on this build.</summary>
    Available,

    /// <summary>The instance does not serve the route (403/404/405) — the capability is off on this build.</summary>
    Disabled,

    /// <summary>
    /// The probe could not conclude (5xx, transport failure, unexpected
    /// body). Fail-open: clients must treat this as "maybe", never as
    /// <see cref="Disabled"/> — infra flakiness is not a missing feature.
    /// </summary>
    Unknown,
}

/// <summary>
/// One capability's probe result: what was probed, what the instance
/// answered, and the evidence behind the conclusion.
/// </summary>
/// <param name="Capability">snake_case capability key (e.g. <c>code_search</c>).</param>
/// <param name="State">The probe's conclusion.</param>
/// <param name="Route">The API route that was probed.</param>
/// <param name="Status">
/// The HTTP status when the instance answered with an error; <c>null</c>
/// when the probe succeeded or never reached an HTTP response.
/// </param>
/// <param name="Detail">Human-readable evidence (server message / exception message).</param>
public sealed record CapabilityProbeResult(
    string Capability,
    CapabilityState State,
    string Route,
    int? Status,
    string? Detail);

/// <summary>
/// Snapshot of all startup capability probes (issue #61), taken once per
/// process at server start and served verbatim by the
/// <c>forgejo://capabilities</c> MCP resource.
/// </summary>
/// <param name="ProbedAt">Instant the probes ran.</param>
/// <param name="Probes">One result per capability, in probe order.</param>
public sealed record CapabilitiesReport(DateTimeOffset ProbedAt, IReadOnlyList<CapabilityProbeResult> Probes);