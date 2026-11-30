using Astra.Api.Persistence;
using Astra.Api.Workflow;

namespace Astra.Api.Endpoints;

/// <summary>
/// GET /api/v1/corpora/{id}/workflow — the project's guided workflow (phases 0–7, each with its state, its gate and
/// the numbers behind it, the single next action), derived from existing data on every read. Any persona may read it;
/// the copilot's <c>get_workflow</c> tool returns the same shape as its <c>workflow</c> card.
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
        return app;
    }
}
