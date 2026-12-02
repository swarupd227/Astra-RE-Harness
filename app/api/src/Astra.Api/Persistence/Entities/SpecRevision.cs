using System.Text.Json;

namespace Astra.Api.Persistence.Entities;

/// <summary>
/// A spec as it stood before it was revised: its JSON, its state, its signature and its claim reviews, kept whole so the
/// signed version and who signed it stay on record after the spec is re-opened, re-extracted and signed again. The signed
/// canonical JSON also stays where the signature archived it (<c>SignedBlobUri</c> inside <see cref="SignatureJson"/>).
/// </summary>
public sealed class SpecRevision
{
    public Guid Id { get; set; }
    public Guid SpecId { get; set; }
    public Guid SubroutineId { get; set; }
    /// <summary>1 for the first revision of this spec, then 2, 3 …</summary>
    public int Revision { get; set; }
    public JsonDocument SpecJson { get; set; } = JsonDocument.Parse("{}");
    public string SpecState { get; set; } = "";
    /// <summary>The signature that was in force, serialised whole (null when the spec was not signed).</summary>
    public string? SignatureJson { get; set; }
    /// <summary>Every claim review the spec had, serialised.</summary>
    public string ClaimReviewsJson { get; set; } = "[]";
    public string Reason { get; set; } = "";
    public string RevisedBy { get; set; } = "";
    public DateTimeOffset RevisedAt { get; set; }
}
