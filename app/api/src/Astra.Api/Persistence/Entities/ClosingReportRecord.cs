namespace Astra.Api.Persistence.Entities;

/// <summary>
/// W6: one generated closing report of a project (<c>closing_reports</c>), append-only: version 1, 2 … Each holds the
/// report as it was generated (<see cref="ReportJson"/>, <c>closing-report/v1</c>, kept as text so its key order and
/// bytes never move, and the Markdown rendered from it) and the fingerprint of the data it was generated from, which
/// the Close gate compares with the project's current data.
/// </summary>
public sealed class ClosingReportRecord
{
    public Guid Id { get; set; }
    public Guid CorpusId { get; set; }
    public int Version { get; set; }
    public Guid? SourceVersionId { get; set; }
    /// <summary>True when every wave of the approved plan was verified at generation time; false = an interim report.</summary>
    public bool Complete { get; set; }
    /// <summary><see cref="Astra.Api.Workflow.ClosingFingerprint"/> of the data the report was built from.</summary>
    public string Fingerprint { get; set; } = "";
    public string Summary { get; set; } = "";
    public string ReportJson { get; set; } = "{}";
    public string Markdown { get; set; } = "";
    public string GeneratedBy { get; set; } = "";
    public string GeneratedByPersona { get; set; } = "";
    public DateTimeOffset GeneratedAt { get; set; }
}
