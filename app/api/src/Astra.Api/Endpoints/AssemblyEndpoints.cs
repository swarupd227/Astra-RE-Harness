using System.Text.Json;
using Astra.Api.Acceptance;
using Astra.Api.Assembly;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Copilot;
using Astra.Api.Persistence;
using Astra.Api.Storage;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Endpoints;

public sealed record StartAssemblyBody(string? PathPrefix, Guid? WaveId, List<Guid>? UnitIds, string? TargetStack, bool? RequireTests, string? Name,
    Astra.Api.Workflow.WorkflowOverride? Override = null, bool? AcceptanceTests = null)
{
    /// <summary>The assembly asked for. Acceptance tests (model calls) run only when the body says so.</summary>
    public AssemblyRequest ToRequest(string? overrideReason) =>
        new(PathPrefix, WaveId, UnitIds, TargetStack, RequireTests ?? false, Name, overrideReason, AcceptanceTests ?? false);
}

/// <summary>
/// One application from a module's code units. POST starts a background run (202 with the assembly id, which is also
/// the run id to follow); GET reads it; package.zip downloads the assembled project.
/// </summary>
public static class AssemblyEndpoints
{
    public static IEndpointRouteBuilder MapAssemblyEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/corpora/{id:guid}/assemblies", async (
            Guid id, StartAssemblyBody? body, AppDbContext db, AssemblyService assemblies, Narrator narrator,
            Astra.Api.Conversations.ConversationService conversations, DevPersonaContext actor, IAuditLogger audit, HttpContext http, CancellationToken ct) =>
        {
            if (actor.Persona != Persona.Engineer)
                return Results.Json(new { error = new { code = "auth.engineer_required", message = "Only engineers assemble applications." } }, statusCode: 403);
            var corpus = await db.Corpora.FirstOrDefaultAsync(c => c.Id == id, ct);
            if (corpus is null) return Results.NotFound(new { error = new { code = "corpus.not_found" } });
            var overrideReason = Astra.Api.Workflow.WorkflowOverrides.Reason(http, body?.Override);
            var request = body?.ToRequest(overrideReason) ?? new AssemblyRequest(OverrideReason: overrideReason);
            if (ModuleAssemblers.For(request.TargetStack ?? "java-spring") is null)
                return Results.BadRequest(new { error = new { code = "assembly.stack_unsupported", message = $"Only {string.Join(", ", ModuleAssemblers.Supported)} code can be assembled so far." } });

            Persistence.Entities.ModuleAssembly row;
            try
            {
                row = await assemblies.StartAsync(db, corpus, request, actor.Persona, actor.DisplayName, ct);
            }
            catch (Astra.Api.Workflow.WorkflowRefusedException refused)
            {
                return refused.Decision.ToHttpResult();
            }
            try
            {
                // Whichever way it starts (this button or the copilot), the Migration agent narrates it into the programme's thread.
                var thread = await conversations.EnsureProgrammeAsync(corpus.Id, ct);
                narrator.Track(row.Id, thread.Id, AssemblyService.Agent, "assembly", row.Name, corpus.Id,
                    actor.Persona.ToString().ToLowerInvariant(), actor.DisplayName);
            }
            catch (Exception) { /* narration is best-effort */ }
            await audit.LogAsync("assembly.started", "assembly", row.Id, actor, new { corpusId = corpus.Id, row.Name, row.TargetStack, request.PathPrefix, request.WaveId, units = request.UnitIds?.Count }, http, ct);
            return Results.Accepted($"/api/v1/assemblies/{row.Id}", new { assemblyId = row.Id, runId = row.Id, statusUrl = $"/api/v1/assemblies/{row.Id}", assembly = AssemblyService.Shape(row) });
        });

        app.MapGet("/api/v1/assemblies/{id:guid}", async (Guid id, AppDbContext db, CancellationToken ct) =>
        {
            var a = await db.ModuleAssemblies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return a is null ? Results.NotFound(new { error = new { code = "assembly.not_found" } }) : Results.Ok(AssemblyService.Shape(a));
        });

        app.MapGet("/api/v1/corpora/{id:guid}/assemblies", async (Guid id, AppDbContext db, CancellationToken ct) =>
        {
            var rows = await db.ModuleAssemblies.AsNoTracking().Where(a => a.CorpusId == id)
                .OrderByDescending(a => a.CreatedAt).Take(50).ToListAsync(ct);
            return Results.Ok(new { data = rows.Select(AssemblyService.Shape) });
        });

        app.MapGet("/api/v1/assemblies/{id:guid}/log", async (Guid id, AppDbContext db, IBlobClient blob, CancellationToken ct) =>
        {
            var a = await db.ModuleAssemblies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (a?.GateLogBlobUri is not { Length: > 0 } uri) return Results.NotFound(new { error = new { code = "assembly.no_log" } });
            return Results.Text(await blob.GetTextAsync(uri, ct), "text/plain");
        });

        app.MapGet("/api/v1/assemblies/{id:guid}/package.zip", async (Guid id, AppDbContext db, IBlobClient blob, CancellationToken ct) =>
        {
            var a = await db.ModuleAssemblies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (a?.PackageBlobUri is not { Length: > 0 } uri) return Results.NotFound(new { error = new { code = "assembly.not_found" } });
            using var manifest = JsonDocument.Parse(await blob.GetTextAsync(uri, ct));
            var ms = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var f in manifest.RootElement.GetProperty("files").EnumerateArray())
                {
                    var path = f.TryGetProperty("path", out var p) ? p.GetString() : null;
                    if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.Contains("..")) continue;
                    var content = f.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                    var entry = zip.CreateEntry(path, System.IO.Compression.CompressionLevel.Fastest);
                    await using var w = new StreamWriter(entry.Open(), new System.Text.UTF8Encoding(false));
                    await w.WriteAsync(content);
                }
            }
            ms.Position = 0;
            return Results.File(ms, "application/zip", $"{ModuleAssemblers.Slug(a.Name)}-service.zip");
        });

        // EQUIVALENCE for the assembled application: each unit with a signed workbook cell contract, through the assembled code.
        // A background run (202 with its id); the verdict lands on the assembly's report under "equivalence".
        app.MapPost("/api/v1/assemblies/{id:guid}/validate/equivalence", async (
            Guid id, bool? live, AppDbContext db, AssemblyEquivalenceService equivalence, Narrator narrator,
            Astra.Api.Conversations.ConversationService conversations, DevPersonaContext actor, IAuditLogger audit, HttpContext http, CancellationToken ct) =>
        {
            if (actor.Persona != Persona.Engineer)
                return Results.Json(new { error = new { code = "auth.engineer_required", message = "Only engineers trigger validation." } }, statusCode: 403);
            var a = await db.ModuleAssemblies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (a is null) return Results.NotFound(new { error = new { code = "assembly.not_found" } });
            if (!string.Equals(a.TargetStack, Astra.Api.Validation.CompileValidator.ReactPythonStack, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = new { code = "equivalence.stack_unsupported", message = "Workbook equivalence for an assembled application covers React + Python so far." } });
            if (a.PackageBlobUri is not { Length: > 0 })
                return Results.BadRequest(new { error = new { code = "assembly.no_package", message = "This assembly has no stored application yet." } });
            var runId = equivalence.Start(id, live == true);
            try
            {
                var thread = await conversations.EnsureProgrammeAsync(a.CorpusId, ct);
                narrator.Track(runId, thread.Id, AssemblyService.Agent, "equivalence", a.Name, a.CorpusId, actor.Persona.ToString().ToLowerInvariant(), actor.DisplayName);
            }
            catch (Exception) { /* narration is best-effort */ }
            await audit.LogAsync("assembly.equivalence.started", "assembly", id, actor, new { runId, live = live == true }, http, ct);
            return Results.Accepted($"/api/v1/assemblies/{id}", new { runId, assemblyId = id, statusUrl = $"/api/v1/assemblies/{id}" });
        });

        // W5: the acceptance tests written from the requirements pack, run on a built java-spring application. A
        // background run (202 with its id); every requirement's result lands on the assembly under "acceptance".
        app.MapPost("/api/v1/assemblies/{id:guid}/validate/acceptance", async (
            Guid id, bool? regenerate, AppDbContext db, AcceptanceService acceptance, Narrator narrator,
            Astra.Api.Conversations.ConversationService conversations, DevPersonaContext actor, IAuditLogger audit, HttpContext http, CancellationToken ct) =>
        {
            if (actor.Persona != Persona.Engineer)
                return Results.Json(new { error = new { code = "auth.engineer_required", message = "Only engineers trigger validation." } }, statusCode: 403);
            var a = await db.ModuleAssemblies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (a is null) return Results.NotFound(new { error = new { code = "assembly.not_found" } });
            if (AcceptanceService.Refusal(a, DateTimeOffset.UtcNow) is { } refusal)
                return Results.Json(new { error = new { code = refusal.Code, message = refusal.Message } },
                    statusCode: refusal.Code == "acceptance.stack_unsupported" ? 400 : 409);
            var runId = await acceptance.StartAsync(db, a, regenerate == true, actor.Persona, actor.DisplayName, ct);
            try
            {
                var thread = await conversations.EnsureProgrammeAsync(a.CorpusId, ct);
                narrator.Track(runId, thread.Id, AcceptanceService.Agent, "acceptance", a.Name, a.CorpusId, actor.Persona.ToString().ToLowerInvariant(), actor.DisplayName);
            }
            catch (Exception) { /* narration is best-effort */ }
            await audit.LogAsync("assembly.acceptance.started", "assembly", id, actor, new { runId, regenerate = regenerate == true }, http, ct);
            return Results.Accepted($"/api/v1/assemblies/{id}", new { runId, assemblyId = id, statusUrl = $"/api/v1/assemblies/{id}" });
        });

        app.MapGet("/api/v1/assemblies/{id:guid}/acceptance/log", async (Guid id, AppDbContext db, IBlobClient blob, CancellationToken ct) =>
        {
            var json = await db.ModuleAssemblies.AsNoTracking().Where(x => x.Id == id).Select(x => x.AcceptanceJson).FirstOrDefaultAsync(ct);
            if (AcceptanceRules.ReadReport(json) is not { LogUri.Length: > 0 } r) return Results.NotFound(new { error = new { code = "acceptance.no_log" } });
            return Results.Text(await blob.GetTextAsync(r.LogUri!, ct), "text/plain");
        });

        // An SME or Admin accepts a requirement whose acceptance test failed, did not run or could not be written, with a reason.
        app.MapPost("/api/v1/assemblies/{id:guid}/acceptance/{reference}/accept", async (Guid id, string reference, AcceptRequirementBody body,
            AppDbContext db, DevPersonaContext actor, IAuditLogger audit, HttpContext http, CancellationToken ct) =>
        {
            var (ok, error, status) = await AcceptRequirementAsync(db, id, reference, body.Reason, actor, audit, http, ct);
            return error is null ? Results.Ok(ok) : Results.Json(new { error = new { code = error.Value.Code, message = error.Value.Message } }, statusCode: status);
        });

        // A live preview of the assembled application (the preview runner serves its app.main and built React app).
        app.MapPost("/api/v1/assemblies/{id:guid}/preview", async (Guid id, AppDbContext db, Astra.Api.Preview.PreviewService previews, DevPersonaContext persona, CancellationToken ct) =>
        {
            if (persona.Persona is Persona.Observer)
                return Results.Json(new { error = new { code = "auth.writer_required", message = "Starting a preview needs an Engineer, SME or Admin." } }, statusCode: 403);
            if (!previews.Enabled)
                return Results.Json(new { error = new { code = "preview.disabled", message = "Previews are not switched on for this environment." } }, statusCode: 409);
            var a = await db.ModuleAssemblies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (a is null) return Results.NotFound(new { error = new { code = "assembly.not_found" } });
            if (!string.Equals(a.TargetStack, Astra.Api.Validation.CompileValidator.ReactPythonStack, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = new { code = "preview.unsupported_target", message = $"Only React + Python applications can be previewed; this one is {a.TargetStack}." } });
            if (a.PackageBlobUri is not { Length: > 0 })
                return Results.BadRequest(new { error = new { code = "assembly.no_package", message = "This assembly has no stored application yet." } });
            try { return Results.Accepted($"/api/v1/assemblies/{id}/preview", await previews.StartAssemblyAsync(id, ct, a.PackageBlobUri)); }
            catch (InvalidOperationException ex) { return Results.Json(new { error = new { code = "preview.start_failed", message = ex.Message } }, statusCode: 409); }
        });

        app.MapGet("/api/v1/assemblies/{id:guid}/preview", async (Guid id, Astra.Api.Preview.PreviewService previews, CancellationToken ct) =>
        {
            if (!previews.Enabled) return Results.Json(new { error = new { code = "preview.disabled", message = "Previews are not switched on for this environment." } }, statusCode: 409);
            try
            {
                var info = await previews.GetAsync(id, ct);
                return info is null ? Results.NotFound(new { error = new { code = "preview.none", message = "No preview is running for this assembly." } }) : Results.Ok(info);
            }
            catch (InvalidOperationException ex) { return Results.Json(new { error = new { code = "preview.status_failed", message = ex.Message } }, statusCode: 502); }
        });

        app.MapDelete("/api/v1/assemblies/{id:guid}/preview", async (Guid id, Astra.Api.Preview.PreviewService previews, DevPersonaContext persona, CancellationToken ct) =>
        {
            if (persona.Persona is Persona.Observer)
                return Results.Json(new { error = new { code = "auth.writer_required", message = "Stopping a preview needs an Engineer, SME or Admin." } }, statusCode: 403);
            if (!previews.Enabled) return Results.Json(new { error = new { code = "preview.disabled", message = "Previews are not switched on for this environment." } }, statusCode: 409);
            try { return Results.Ok(new { stopped = await previews.StopAsync(id, ct) }); }
            catch (InvalidOperationException ex) { return Results.Json(new { error = new { code = "preview.stop_failed", message = ex.Message } }, statusCode: 502); }
        });

        return app;
    }

    public const int MinAcceptReason = 20;

    /// <summary>
    /// Records an SME's or Admin's acceptance of one requirement on an assembly's acceptance results (the route and the
    /// accept_acceptance_requirement tool share it). A new acceptance run writes fresh results; an acceptance is made again then.
    /// </summary>
    public static async Task<(object? Ok, (string Code, string Message)? Error, int Status)> AcceptRequirementAsync(
        AppDbContext db, Guid assemblyId, string reference, string? reason, DevPersonaContext actor, IAuditLogger audit, HttpContext? http, CancellationToken ct)
    {
        if (actor.Persona is not (Persona.Sme or Persona.Admin))
            return (null, ("auth.sme_required", "Only an SME or an Admin accepts a requirement's acceptance result."), 403);
        var why = (reason ?? "").Trim();
        if (why.Length < MinAcceptReason)
            return (null, ("acceptance.reason_required", $"Say why it is accepted (at least {MinAcceptReason} characters)."), 400);
        var row = await db.ModuleAssemblies.FirstOrDefaultAsync(a => a.Id == assemblyId, ct);
        if (row is null) return (null, ("assembly.not_found", "No such assembly."), 404);
        if (AcceptanceRules.ReadReport(row.AcceptanceJson) is not { } report || report.Status == AcceptanceStatus.Running)
            return (null, ("acceptance.no_results", "This application has no finished acceptance run to review."), 400);
        var (updated, error) = AcceptanceRules.Accept(report, reference, actor.DisplayName, why);
        if (updated is null) return (null, ("acceptance.not_acceptable", error!), 400);
        row.AcceptanceJson = AcceptanceRules.Serialize(updated);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync("acceptance.requirement_accepted", "assembly", row.Id, actor, new { reference, reason = why, summary = updated.Summary }, http, ct);
        return (new { assemblyId = row.Id, reference, status = updated.Status, summary = updated.Summary }, null, 200);
    }
}

public sealed record AcceptRequirementBody(string? Reason);
