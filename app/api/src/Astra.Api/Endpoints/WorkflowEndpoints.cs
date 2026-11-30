using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Persistence;
using Astra.Api.Workflow;

namespace Astra.Api.Endpoints;

/// <summary>
/// The guided workflow's routes.
/// <list type="bullet">
/// <item>GET /api/v1/corpora/{id}/workflow — the project's workflow (phases 0–7, each with its state, its gate and the
/// numbers behind it, the single next action), derived from existing data on every read. Any persona; the copilot's
/// <c>get_workflow</c> tool returns the same shape as its <c>workflow</c> card.</item>
/// <item>POST /api/v1/corpora/{id}/workflow/decision — the Admin's phase-2 decision (target stack, mode, scope, pattern
/// templates, rationale). Admin only; supersedes the previous decision and sets the project's target stack.</item>
/// <item>GET /api/v1/corpora/{id}/workflow/decisions — every decision, newest first, superseded ones included.</item>
/// <item>POST /api/v1/corpora/{id}/workflow/defer — defer code units out of the Specify gate with a reason. SME or Admin.</item>
/// </list>
/// </summary>
public static class WorkflowEndpoints
{
    public static IEndpointRouteBuilder MapWorkflowEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/corpora/{id:guid}/workflow", async (Guid id, AppDbContext db, ProjectWorkflowService workflows, CancellationToken ct) =>
        {
            var workflow = await workflows.GetAsync(db, id, ct);
            return workflow is null
                ? Results.NotFound(new { error = new { code = "corpus.not_found" } })
                : Results.Ok(workflow);
        });

        app.MapPost("/api/v1/corpora/{id:guid}/workflow/decision", async (
            Guid id, DecisionBody body, AppDbContext db, ProjectDecisionService decisions, ProjectWorkflowService workflows,
            DevPersonaContext actor, IAuditLogger audit, HttpContext http, CancellationToken ct) =>
        {
            var (row, error) = await decisions.RecordAsync(db, id, body.ToInput(), actor, audit, http, ct);
            if (error is not null) return error.ToHttpResult();
            var workflow = await workflows.GetAsync(db, id, ct);
            return Results.Ok(new { decision = ProjectWorkflowService.ToDecision(row!), workflow });
        });

        app.MapGet("/api/v1/corpora/{id:guid}/workflow/decisions", async (Guid id, AppDbContext db, ProjectDecisionService decisions, CancellationToken ct) =>
            Results.Ok(new { data = await decisions.HistoryAsync(db, id, ct) }));

        app.MapPost("/api/v1/corpora/{id:guid}/workflow/defer", async (
            Guid id, DeferBody body, AppDbContext db, ProjectDecisionService decisions, ProjectWorkflowService workflows,
            DevPersonaContext actor, IAuditLogger audit, HttpContext http, CancellationToken ct) =>
        {
            var (count, names, error) = await decisions.DeferAsync(db, id, body.UnitIds ?? Array.Empty<string>(), body.Reason, actor, audit, http, ct);
            if (error is not null) return error.ToHttpResult();
            var workflow = await workflows.GetAsync(db, id, ct);
            return Results.Ok(new { deferred = count, units = names, reason = body.Reason?.Trim(), workflow });
        });
        return app;
    }

    /// <param name="Modules">Path prefixes in scope; <c>Units</c> is the alternative (code-unit ids or names).</param>
    public sealed record DecisionBody(
        string? TargetStack,
        string? Mode,
        IReadOnlyList<string>? Modules,
        IReadOnlyList<string>? Units,
        bool? UseTemplates,
        string? Rationale)
    {
        public DecisionInput ToInput() => new(TargetStack, Mode, Modules, Units, UseTemplates, Rationale);
    }

    public sealed record DeferBody(IReadOnlyList<string>? UnitIds, string? Reason);
}
