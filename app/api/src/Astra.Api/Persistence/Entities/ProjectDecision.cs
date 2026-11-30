namespace Astra.Api.Persistence.Entities;

/// <summary>
/// The guided workflow's phase-2 decision for a project (<c>project_decisions</c>): the target stack, the conversion
/// mode, the scope and whether pattern templates are used, with the deciding Admin's rationale. Append-only history:
/// recording a new decision stamps the previous one <see cref="SupersededAt"/> / <see cref="SupersededBy"/>, so every
/// earlier decision stays readable. The active decision is the one with no <see cref="SupersededAt"/>.
/// </summary>
public sealed class ProjectDecision
{
    public Guid Id { get; set; }
    public Guid CorpusId { get; set; }
    /// <summary>1 for the project's first decision, then 2, 3 … as decisions are superseded.</summary>
    public int Version { get; set; }
    /// <summary>The stack recorded (also written to the project's <c>targetStack</c> setting).</summary>
    public string TargetStack { get; set; } = "";
    /// <summary>canonical | faithful (1:1).</summary>
    public string Mode { get; set; } = "canonical";
    /// <summary>all | modules | units.</summary>
    public string ScopeKind { get; set; } = "all";
    /// <summary>JSON array: path prefixes for <c>modules</c>, code-unit ids for <c>units</c>, empty for <c>all</c>.</summary>
    public string ScopeJson { get; set; } = "[]";
    public bool UseTemplates { get; set; }
    public string Rationale { get; set; } = "";
    public string DecidedBy { get; set; } = "";
    public string DecidedByPersona { get; set; } = "";
    public DateTimeOffset DecidedAt { get; set; }
    public DateTimeOffset? SupersededAt { get; set; }
    public Guid? SupersededBy { get; set; }
}

/// <summary>
/// A code unit deferred out of the Specify gate with a reason (<c>workflow_deferrals</c>). Deferring the same unit
/// again lifts the earlier row (<see cref="LiftedAt"/>) and adds a new one, so the history is kept.
/// </summary>
public sealed class WorkflowDeferral
{
    public Guid Id { get; set; }
    public Guid CorpusId { get; set; }
    public Guid SubroutineId { get; set; }
    public string Reason { get; set; } = "";
    public string DeferredBy { get; set; } = "";
    public string DeferredByPersona { get; set; } = "";
    public DateTimeOffset DeferredAt { get; set; }
    public DateTimeOffset? LiftedAt { get; set; }
}

/// <summary>
/// An SME's or Admin's review of a code unit's equivalence differences (<c>equivalence_reviews</c>, W3): the latest
/// EQUIVALENCE run of the unit's latest generated code FAILED, and a person recorded whether the difference is an
/// accepted deviation (with the reason, e.g. "Spring MVC shape; data and session effects match") or must be fixed. A
/// review applies to the run it names (<see cref="ValidationRunId"/>): a newer failing run is unreviewed again.
/// Append-only; the latest review per unit and run is the one that counts.
/// </summary>
public sealed class EquivalenceReview
{
    public Guid Id { get; set; }
    public Guid CorpusId { get; set; }
    public Guid SubroutineId { get; set; }
    /// <summary>The EQUIVALENCE validation run reviewed.</summary>
    public Guid? ValidationRunId { get; set; }
    /// <summary>accepted | must_fix.</summary>
    public string Verdict { get; set; } = "accepted";
    public string Reason { get; set; } = "";
    public string ReviewedBy { get; set; } = "";
    public string ReviewedByPersona { get; set; } = "";
    public DateTimeOffset ReviewedAt { get; set; }
}

/// <summary>
/// A standing override an Admin grants on a project (<c>workflow_override_grants</c>, W3): while it is active (not
/// revoked, not expired) the workflow guard lets an out-of-order step of the named action — or of every action —
/// through for whoever is allowed to run it (the Engineer-only build steps included), and writes a
/// <c>workflow.override</c> audit row citing the grant each time.
/// </summary>
public sealed class WorkflowOverrideGrant
{
    public Guid Id { get; set; }
    public Guid CorpusId { get; set; }
    /// <summary>"all", or a guarded action key (see <c>WorkflowGrants.NormaliseAction</c>).</summary>
    public string Action { get; set; } = "all";
    public string Reason { get; set; } = "";
    public string GrantedBy { get; set; } = "";
    public string GrantedByPersona { get; set; } = "";
    public DateTimeOffset GrantedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedBy { get; set; }
}
