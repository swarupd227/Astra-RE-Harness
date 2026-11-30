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
/// <item>POST|GET /api/v1/corpora/{id}/workflow/equivalence-reviews — W3: accepted deviation / must fix per unit's latest failed equivalence run. SME or Admin.</item>
/// <item>POST|GET /api/v1/corpora/{id}/workflow/override-grants, POST …/override-grants/revoke — W3: standing overrides. Admin.</item>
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

        // W3 — an SME's or Admin's review of code units' equivalence differences (accepted deviation / must fix).
        app.MapPost("/api/v1/corpora/{id:guid}/workflow/equivalence-reviews", async (
            Guid id, EquivalenceReviewBody body, AppDbContext db, WorkflowRecordsService records, ProjectWorkflowService workflows,
            DevPersonaContext actor, IAuditLogger audit, HttpContext http, CancellationToken ct) =>
        {
            var (outcomes, error) = await records.ReviewEquivalenceAsync(db, id, body.UnitIds ?? Array.Empty<string>(), body.Verdict, body.Reason, actor, audit, http, ct);
            if (error is not null) return error.ToHttpResult();
            var workflow = await workflows.GetAsync(db, id, ct);
            return Results.Ok(new { reviews = outcomes, workflow });
        });

        app.MapGet("/api/v1/corpora/{id:guid}/workflow/equivalence-reviews", async (Guid id, AppDbContext db, CancellationToken ct) =>
            Results.Ok(new { data = await WorkflowRecordsService.ReviewsAsync(db, id, ct) }));

        // W3 — the Admin's standing overrides: granted for an action (or all) with a reason and an expiry, revocable.
        app.MapPost("/api/v1/corpora/{id:guid}/workflow/override-grants", async (
            Guid id, GrantBody body, AppDbContext db, WorkflowRecordsService records, ProjectWorkflowService workflows,
            DevPersonaContext actor, IAuditLogger audit, HttpContext http, CancellationToken ct) =>
        {
            var (grant, error) = await records.GrantAsync(db, id, body.Action, body.Reason, body.Hours, actor, audit, http, ct);
            if (error is not null) return error.ToHttpResult();
            var workflow = await workflows.GetAsync(db, id, ct);
            return Results.Ok(new { grant = WorkflowGrants.ToGrant(grant!), workflow });
        });

        app.MapGet("/api/v1/corpora/{id:guid}/workflow/override-grants", async (Guid id, AppDbContext db, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var rows = await WorkflowRecordsService.GrantsAsync(db, id, ct);
            return Results.Ok(new
            {
                data = rows.Select(g => new
                {
                    g.Id, g.Action, covers = WorkflowGrants.Describe(g.Action), g.Reason, g.GrantedBy, g.GrantedAt, g.ExpiresAt,
                    g.RevokedAt, g.RevokedBy, active = WorkflowGrants.IsActive(g, now),
                }),
            });
        });

        app.MapPost("/api/v1/corpora/{id:guid}/workflow/override-grants/revoke", async (
            Guid id, RevokeBody? body, AppDbContext db, WorkflowRecordsService records, ProjectWorkflowService workflows,
            DevPersonaContext actor, IAuditLogger audit, HttpContext http, CancellationToken ct) =>
        {
            var (revoked, error) = await records.RevokeAsync(db, id, body?.GrantId, actor, audit, http, ct);
            if (error is not null) return error.ToHttpResult();
            var workflow = await workflows.GetAsync(db, id, ct);
            return Results.Ok(new { revoked = revoked.Select(WorkflowGrants.ToGrant), workflow });
        });
        return app;
    }

    public sealed record EquivalenceReviewBody(IReadOnlyList<string>? UnitIds, string? Verdict, string? Reason);

    /// <param name="Action">all (default), specs, plan, wave runs, code generation or assembly.</param>
    /// <param name="Hours">Default 24, at most 168.</param>
    public sealed record GrantBody(string? Action, string? Reason, int? Hours);

    public sealed record RevokeBody(Guid? GrantId);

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
