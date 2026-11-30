using System.Text.Json;

namespace Astra.Api.Persistence.Entities;

public sealed class Spec
{
    public Guid Id { get; set; }
    public Guid SubroutineId { get; set; }
    public Guid SourceVersionId { get; set; }
    public string State { get; set; } = "DRAFT";

    /// <summary>
    /// Canonical spec JSON conforming to spec/v1.json (data-model.md §4).
    /// </summary>
    public JsonDocument SpecJson { get; set; } = JsonDocument.Parse("{}");

    public Guid? LlmCallId { get; set; }

    /// <summary>
    /// W4: the project context the draft was written with — which module page and glossary entries (ids, states,
    /// versions) were in the prompt as background. Null for specs drafted before W4 or carried forward. See
    /// <see cref="Llm.ProjectContextRules"/>.
    /// </summary>
    public string? ContextJson { get; set; }

    public Guid? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// When this spec was carried forward from a previous source version
    /// during re-sync (hash unchanged), points at the prior spec row.
    /// Null for freshly extracted specs. Drives the audit trail when an
    /// auditor asks "what did this spec descend from?".
    /// </summary>
    public Guid? PreviousSpecId { get; set; }

    /// <summary>The reviewer this spec is assigned to (a row of the Users directory); null = anyone's.</summary>
    public Guid? AssignedUserId { get; set; }
    public DateTimeOffset? AssignedAt { get; set; }
    /// <summary>Display name of whoever assigned it.</summary>
    public string? AssignedBy { get; set; }

    public Subroutine? Subroutine { get; set; }
    public LlmCall? LlmCall { get; set; }
}
