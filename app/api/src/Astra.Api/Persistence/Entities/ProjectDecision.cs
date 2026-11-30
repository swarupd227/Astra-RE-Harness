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
