using System.Text.Json;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Copilot;
using Astra.Api.Llm.CleanArchitecture;
using Astra.Api.Persistence;
using Astra.Api.Storage;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Endpoints;

/// <summary>
/// The Clean Architecture stage of a 1:1 package: POST starts it (Engineer; a background run the Migration agent
/// narrates into the project thread), GET reads the layered package made from it — its own scaffold row
/// (<see cref="CleanLayers.TargetStack"/>), its report and gates.
/// </summary>
public static class CleanArchitectureEndpoints
{
    public static IEndpointRouteBuilder MapCleanArchitectureEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/scaffolds/{id:guid}/clean-architecture", async (
            Guid id, AppDbContext db, CleanArchitectureService service, Narrator narrator, Conversations.ConversationService conversations,
            DevPersonaContext actor, IAuditLogger audit, HttpContext http, CancellationToken ct) =>
        {
            if (actor.Persona != Persona.Engineer)
                return Results.Json(new { error = new { code = "auth.engineer_required", message = "Only engineers restructure code." } }, statusCode: 403);
            var started = await CleanArchitectureTrigger.StartAsync(db, service, narrator, conversations, id, actor.Persona, actor.DisplayName, ct);
            if (started.Error is { } e) return Results.BadRequest(new { error = new { code = e.Code, message = e.Message } });
            await audit.LogAsync("scaffold.clean_architecture.started", "scaffold", id, actor, new { started.RunId }, http, ct);
            return Results.Accepted($"/api/v1/scaffolds/{id}/clean-architecture",
                new { runId = started.RunId, sourceScaffoldId = id, eventsUrl = $"/api/v1/runs/{started.RunId}/events" });
        });

        app.MapGet("/api/v1/scaffolds/{id:guid}/clean-architecture", async (Guid id, AppDbContext db, IBlobClient blob, CancellationToken ct) =>
        {
            var source = await db.Scaffolds.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
            if (source is null) return Results.NotFound(new { error = new { code = "scaffold.not_found" } });
            var variant = await db.Scaffolds.AsNoTracking()
                .FirstOrDefaultAsync(s => s.SpecId == source.SpecId && s.TargetPlatform == CleanLayers.TargetStack, ct);
            if (variant is null) return Results.NotFound(new { error = new { code = "clean_architecture.none", message = "This package has not been restructured yet." } });
            object? info = null;
            try
            {
                using var manifest = JsonDocument.Parse(await blob.GetTextAsync(variant.PackageBlobUri, ct));
                if (manifest.RootElement.TryGetProperty("cleanArchitecture", out var ca)) info = JsonSerializer.Deserialize<object>(ca.GetRawText());
            }
            catch (Exception) { /* the row is still shown */ }
            var gates = await db.ValidationRuns.AsNoTracking().Where(v => v.ScaffoldId == variant.Id)
                .OrderByDescending(v => v.StartedAt).Select(v => new { v.Stage, v.Status, v.Summary, v.StartedAt }).ToListAsync(ct);
            return Results.Ok(new
            {
                sourceScaffoldId = id,
                scaffoldId = variant.Id,
                targetPlatform = variant.TargetPlatform,
                generatedAt = variant.GeneratedAt,
                fileCount = variant.FileCount,
                report = info,
                gates = gates.GroupBy(g => g.Stage).Select(g => g.First()),
                downloadUrl = $"/api/v1/scaffolds/{variant.Id}/package.zip",
            });
        });
        return app;
    }
}

/// <summary>Starting the stage, shared by the endpoint, the copilot tool and the automatic trigger after a green 1:1 package.</summary>
public static class CleanArchitectureTrigger
{
    public sealed record Started(Guid RunId, (string Code, string Message)? Error = null);

    public static async Task<Started> StartAsync(AppDbContext db, CleanArchitectureService service, Narrator narrator,
        Conversations.ConversationService conversations, Guid scaffoldId, Persona persona, string displayName, CancellationToken ct)
    {
        var s = await db.Scaffolds.AsNoTracking()
            .Where(x => x.Id == scaffoldId)
            .Select(x => new { x.Id, x.TargetPlatform, Name = x.Spec!.Subroutine!.Name, Path = x.Spec.Subroutine.SourceFile!.RelativePath, CorpusId = x.Spec.Subroutine.SourceFile.SourceVersion!.CorpusId })
            .FirstOrDefaultAsync(ct);
        if (s is null) return new(Guid.Empty, ("scaffold.not_found", "No such package."));
        if (!CleanLayers.CanRestructure(s.TargetPlatform))
            return new(Guid.Empty, ("clean_architecture.not_faithful", $"Only a 1:1 (dotnet10-faithful) package can be restructured; this one is {s.TargetPlatform}."));
        var unit = Path.GetFileName(s.Path);
        var runId = service.Start(s.Id, unit, persona, displayName);
        try
        {
            var thread = await conversations.EnsureProgrammeAsync(s.CorpusId, ct);
            narrator.Track(runId, thread.Id, CleanArchitectureService.Agent, "clean-architecture", $"Clean architecture · {unit}", s.CorpusId,
                persona.ToString().ToLowerInvariant(), displayName);
        }
        catch (Exception) { /* narration is best-effort */ }
        return new(runId);
    }

    /// <summary>
    /// After a 1:1 package's compile and claim tests pass: starts the stage when the project has Clean Architecture on
    /// and the package has no layered version newer than itself. Returns the run id, or null when nothing started.
    /// </summary>
    public static async Task<Guid?> StartIfEnabledAsync(IServiceProvider sp, Guid scaffoldId, Persona persona, string displayName, CancellationToken ct)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var s = await db.Scaffolds.AsNoTracking().Where(x => x.Id == scaffoldId)
            .Select(x => new { x.SpecId, x.TargetPlatform, x.GeneratedAt, Settings = db.Corpora.Where(c => c.Id == x.Spec!.Subroutine!.SourceFile!.SourceVersion!.CorpusId).Select(c => c.SettingsJson).FirstOrDefault() })
            .FirstOrDefaultAsync(ct);
        if (s is null || !CleanLayers.CanRestructure(s.TargetPlatform) || !Artefacts.ProjectSettings.Parse(s.Settings).CleanArchitecture) return null;
        var layeredAt = await db.Scaffolds.AsNoTracking().Where(x => x.SpecId == s.SpecId && x.TargetPlatform == CleanLayers.TargetStack)
            .Select(x => (DateTimeOffset?)x.GeneratedAt).FirstOrDefaultAsync(ct);
        if (layeredAt is { } at && at >= s.GeneratedAt) return null;
        var started = await StartAsync(db, sp.GetRequiredService<CleanArchitectureService>(), sp.GetRequiredService<Narrator>(),
            sp.GetRequiredService<Conversations.ConversationService>(), scaffoldId, persona, displayName, ct);
        return started.Error is null ? started.RunId : null;
    }
}
