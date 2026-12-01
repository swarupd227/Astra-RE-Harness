using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Conversations;
using Astra.Api.Copilot;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Astra.Api.Validation.Quality;
using Astra.Api.Workflow;

namespace Astra.Api.Endpoints;

/// <summary>
/// W6: the project's closing report.
/// <list type="bullet">
/// <item>POST /api/v1/corpora/{id}/closing-report — generate and store the next version. Admin only; before every wave
/// is verified the workflow guard asks for an override (body <c>override.reason</c> or the override header).</item>
/// <item>GET /api/v1/corpora/{id}/closing-report — the latest (or <c>?version=</c>) report, whether it matches the
/// project's current data, and the earlier versions. Any persona.</item>
/// <item>GET …/closing-report.md | .html | .pdf — downloads. GET …/closing-report/evidence-pack.zip — Admin, like the
/// project export.</item>
/// </list>
/// </summary>
public static class ClosingReportEndpoints
{
    public sealed record GenerateBody(WorkflowOverride? Override = null);

    public static IEndpointRouteBuilder MapClosingReportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/corpora/{id:guid}/closing-report", async (
            Guid id, GenerateBody? body, AppDbContext db, ClosingReportService reports, WorkflowNarrator narrator,
            ConversationService conversations, ProjectWorkflowService workflows, DevPersonaContext actor, IAuditLogger audit,
            HttpContext http, CancellationToken ct) =>
        {
            var before = await narrator.CaptureAsync(id, ct);
            try
            {
                var (stored, error) = await reports.GenerateAsync(db, id, actor, audit, http, WorkflowOverrides.Reason(http, body?.Override), ct);
                if (error is not null) return error.ToHttpResult();
                try
                {
                    // Whichever way it is generated (this route or the copilot), the project's thread hears of it.
                    var thread = await conversations.EnsureProgrammeAsync(id, ct);
                    var report = stored!.Report;
                    await conversations.AppendAsync(new ConversationMessage
                    {
                        ConversationId = thread.Id,
                        Role = "agent",
                        Agent = WorkflowNarrator.Agent,
                        AuthorDisplay = Narrator.AgentName(WorkflowNarrator.Agent),
                        Markdown = $"**{report.Header.Project}** — {actor.DisplayName} generated closing report version {stored.Record.Version}. {report.Header.Verdict}",
                        ArtifactsJson = ConversationJson.Serialize(new List<ArtifactDto> { ToolResult.Artifact("closingReport", id.ToString(), ClosingReportCards.From(stored)) }),
                        SuggestionsJson = ConversationJson.Serialize(new List<SuggestionDto> { new(ProjectWorkflowDeriver.ShowClosingSentence, ProjectWorkflowDeriver.ShowClosingSentence) }),
                    }, ct);
                    narrator.NarrateAfter(id, before);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(ClosingReportEndpoints))
                        .LogWarning(ex, "The closing report of corpus {CorpusId} was stored but not narrated", id);
                }
                return Results.Created($"/api/v1/corpora/{id}/closing-report?version={stored!.Record.Version}",
                    Shape(stored, await ClosingReportService.HistoryAsync(db, id, ct)));
            }
            catch (WorkflowRefusedException refused)
            {
                return refused.Decision.ToHttpResult();
            }
        });

        app.MapGet("/api/v1/corpora/{id:guid}/closing-report", async (Guid id, int? version, AppDbContext db, ClosingReportService reports, CancellationToken ct) =>
            await reports.GetAsync(db, id, version, ct) is { } stored
                ? Results.Ok(Shape(stored, await ClosingReportService.HistoryAsync(db, id, ct)))
                : NotFound());

        app.MapGet("/api/v1/corpora/{id:guid}/closing-report.md", async (Guid id, int? version, AppDbContext db, ClosingReportService reports, CancellationToken ct) =>
            await reports.GetAsync(db, id, version, ct) is { } s
                ? Results.File(System.Text.Encoding.UTF8.GetBytes(s.Record.Markdown), "text/markdown; charset=utf-8", FileName(s, "md"))
                : NotFound());

        app.MapGet("/api/v1/corpora/{id:guid}/closing-report.html", async (Guid id, int? version, AppDbContext db, ClosingReportService reports, CancellationToken ct) =>
            await reports.GetAsync(db, id, version, ct) is { } s
                ? Results.File(System.Text.Encoding.UTF8.GetBytes(ClosingReportRender.Html(s.Report)), "text/html; charset=utf-8", FileName(s, "html"))
                : NotFound());

        app.MapGet("/api/v1/corpora/{id:guid}/closing-report.pdf", async (Guid id, int? version, AppDbContext db, ClosingReportService reports,
            QualityReportService pdf, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (await reports.GetAsync(db, id, version, ct) is not { } s) return NotFound();
            try
            {
                return Results.File(await pdf.RenderPdfAsync(ClosingReportRender.Html(s.Report), ct), "application/pdf", FileName(s, "pdf"));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException && !ct.IsCancellationRequested)
            {
                logs.CreateLogger(nameof(ClosingReportEndpoints)).LogWarning(ex, "Closing report PDF of corpus {CorpusId} could not be rendered", id);
                return Results.Json(new { error = new { code = "closing_report.pdf_unavailable", message = $"The PDF could not be rendered: {ex.Message} The Markdown and HTML downloads hold the same report." } },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapGet("/api/v1/corpora/{id:guid}/closing-report/evidence-pack.zip", async (Guid id, int? version, AppDbContext db,
            ClosingReportService reports, DevPersonaContext actor, IAuditLogger audit, HttpContext http, CancellationToken ct) =>
        {
            if (actor.Persona != Persona.Admin)
                return Results.Json(new { error = new { code = "auth.admin_required", message = "Only an Admin downloads the evidence pack." } }, statusCode: 403);
            if (await reports.GetAsync(db, id, version, ct) is not { } s) return NotFound();
            var bytes = ClosingReportService.EvidencePack(s.Record, s.Report);
            await audit.LogAsync("closing_report.evidence_pack_downloaded", "corpus", id, actor, new { reportId = s.Record.Id, s.Record.Version, bytes = bytes.Length }, http, ct);
            return Results.File(bytes, "application/zip", FileName(s, "zip", "evidence-pack"));
        });

        return app;
    }

    private static object Shape(StoredClosingReport s, IReadOnlyList<object> history) => new
    {
        reportId = s.Record.Id,
        version = s.Record.Version,
        complete = s.Record.Complete,
        current = s.Current,
        summary = s.Record.Summary,
        generatedBy = s.Record.GeneratedBy,
        generatedAt = s.Record.GeneratedAt,
        report = s.Report,
        markdown = s.Record.Markdown,
        downloads = ClosingReportCards.Downloads(s.Record.CorpusId, s.Record.Version),
        history,
    };

    private static IResult NotFound() =>
        Results.Json(new { error = new { code = "closing_report.none", message = "No closing report has been generated for this project." } }, statusCode: 404);

    private static string FileName(StoredClosingReport s, string extension, string kind = "closing-report") =>
        $"{Docs.DocExportService.Slug(s.Report.Header.Project)}-{kind}-v{s.Record.Version}.{extension}";
}
