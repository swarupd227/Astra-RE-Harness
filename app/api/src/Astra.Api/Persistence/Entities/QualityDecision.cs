namespace Astra.Api.Persistence.Entities;

/// <summary>
/// A person's decision on one quality finding of a package: the risk is accepted, or the finding is a false positive,
/// always with a reason. Made by an SME or an Admin, never by the engineer whose code it is. An accepted finding no
/// longer blocks the QUALITY gate from the next run on; the quality report shows who decided, when and why. A
/// decision is revoked (<see cref="RevokedAt"/>), never deleted. A finding is matched by <see cref="FindingKey"/>
/// (rule, file and message — not the line, so it survives a small edit above it).
/// </summary>
public sealed class QualityDecision
{
    public Guid Id { get; set; }
    public Guid ScaffoldId { get; set; }
    public string FindingKey { get; set; } = "";
    public string Rule { get; set; } = "";
    public string File { get; set; } = "";
    public int? Line { get; set; }
    public string Message { get; set; } = "";
    public string Severity { get; set; } = "";
    /// <summary><c>accept-risk</c> or <c>false-positive</c>.</summary>
    public string Decision { get; set; } = "";
    public string Reason { get; set; } = "";
    public string DecidedBy { get; set; } = "";
    public string DecidedByPersona { get; set; } = "";
    public DateTimeOffset DecidedAt { get; set; }
    public Guid? ValidationRunId { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedBy { get; set; }
    public string? RevokeReason { get; set; }
}

/// <summary>The triage agent's plain-language reading of one quality run's findings (advisory; one row per request).</summary>
public sealed class QualityTriageRow
{
    public Guid Id { get; set; }
    public Guid ValidationRunId { get; set; }
    public Guid ScaffoldId { get; set; }
    /// <summary><c>quality-triage/v1</c>: <c>{ items: [{ findingKey, rule, file, line, plain, impact, recommendation, rationale, source }] }</c>.</summary>
    public string ItemsJson { get; set; } = "{}";
    public string Model { get; set; } = "";
    public Guid? LlmCallId { get; set; }
    public decimal CostUsd { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
