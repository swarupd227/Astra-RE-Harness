using System.Text.Json;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Llm;
using Astra.Api.Llm.Archetypes;
using Astra.Api.Persistence;
using Astra.Api.Storage;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Endpoints;

public static class ScaffoldEndpoints
{
    /// <summary>The platform's own choice among the stacks that have an
    /// archetype for a source language: .NET 10 first (the plain stack, then
    /// a <c>dotnet10-*</c> variant), .NET 8 for estates standardised on the
    /// older LTS, else the first candidate. Empty input → the default.</summary>
    public static string PreferredStack(IEnumerable<string> candidates)
    {
        var list = candidates.ToList();
        return list.FirstOrDefault(s => string.Equals(s, "dotnet10", StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(s => s.StartsWith("dotnet10-", StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(s => string.Equals(s, "dotnet8", StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault()
            ?? Astra.Api.Llm.ScaffoldPipeline.TargetPlatform;
    }

    /// <summary>
    /// The default target for a routine: the project's own target when an archetype for it exists, else the source
    /// language's default target (<see cref="Astra.Api.Llm.TargetStacks"/>, the same one its spec was extracted for)
    /// when one exists, else <see cref="PreferredStack(IEnumerable{string})"/>.
    /// </summary>
    public static string PreferredStack(IEnumerable<string> candidates, string? projectTarget, string? sourceLanguage)
    {
        var list = candidates.ToList();
        string? Have(string? s) => s is null ? null : list.FirstOrDefault(c => string.Equals(c, s, StringComparison.OrdinalIgnoreCase));
        return Have(projectTarget) ?? Have(Astra.Api.Llm.TargetStacks.DefaultFor(sourceLanguage)) ?? PreferredStack(list);
    }

    /// <summary>The target stack a project names in its settings, or null.</summary>
    public static async Task<string?> ProjectTargetAsync(AppDbContext db, Guid subroutineId, CancellationToken ct)
    {
        var json = await db.Subroutines.AsNoTracking()
            .Where(s => s.Id == subroutineId)
            .Select(s => db.Corpora.Where(c => c.Id == s.SourceFile!.SourceVersion!.CorpusId).Select(c => c.SettingsJson).FirstOrDefault())
            .FirstOrDefaultAsync(ct);
        return Astra.Api.Artefacts.ProjectSettings.Parse(json).TargetStack;
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static IEndpointRouteBuilder MapScaffoldEndpoints(this IEndpointRouteBuilder app)
    {
        // ─── Stage-5 streaming generate ──────────────────────────────────
        app.MapPost("/api/v1/specs/{id:guid}/scaffold", async (
            Guid id,
            string? targetStack,
            HttpContext ctx,
            ScaffoldPipeline pipeline,
            ArchetypeRegistry archetypes,
            AppDbContext db,
            DevPersonaContext persona,
            ILogger<ScaffoldEndpointMarker> log,
            CancellationToken ct) =>
        {
            if (persona.Persona != Persona.Engineer)
            {
                ctx.Response.StatusCode = 403;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = new { code = "auth.engineer_required", message = "Only engineers can generate scaffolds." }
                }, ct);
                return;
            }

            // Phase #4 / value-add #3 — target-stack selection.
            // Phase 5.4 — gate evaluates the archetype that actually
            // matches the spec's subroutine, not "first by stack". With
            // multiple archetypes per stack (e.g. java-spring has both
            // canonical-rollstock @ preview and cobol-canonical-payroll
            // @ production), the previous gate rejected production
            // requests whenever a preview archetype was registered first.

            // Look up the spec's subroutine name so PickForSubroutine
            // can match correctly. Spec → Subroutine join lives in the DB.
            var spec = await db.Specs
                .Include(s => s.Subroutine)
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == id, ct);
            var subroutineName = spec?.Subroutine?.Name ?? "";
            var sourceLanguage = spec?.Subroutine?.SourceLanguage ?? "";

            // The guided workflow: out-of-order code generation on an enforced project is refused with 409 and the next
            // step (an Admin may override with X-Workflow-Override-Reason); otherwise a refusal is only logged.
            if (spec is not null)
            {
                var verdict = await ctx.RequestServices.GetRequiredService<Astra.Api.Workflow.WorkflowGuard>().CheckAsync(null,
                    new Astra.Api.Workflow.GuardRequest(Astra.Api.Workflow.WorkflowAction.GenerateScaffold, new[] { spec.SubroutineId },
                        OverrideReason: Astra.Api.Workflow.WorkflowOverrides.Reason(ctx)), persona, ct);
                if (verdict.Blocks)
                {
                    ctx.Response.StatusCode = verdict.StatusCode;
                    await ctx.Response.WriteAsJsonAsync(verdict.RefusalBody(), ct);
                    return;
                }
            }

            // Phase 10.3.b — when no targetStack is supplied, pick a sensible
            // default based on which target stacks actually have archetypes
            // compatible with this spec's schema. The previous "always
            // dotnet8" default silently scaffolded VB6 specs into the
            // alphabetical-first dotnet8 archetype (canonical-cpp-fmt) — a
            // foot-gun that took the whole demo recording session to
            // diagnose. Logic:
            //   - explicit ?targetStack=X wins, no matter what
            //   - else: stacks whose archetypes list `compatibleSchemas`
            //     including this spec's schemaId become the candidate set
            //   - prefer .NET 10 (plain "dotnet10", then a "dotnet10-*"
            //     variant), then "dotnet8" for estates on the older LTS,
            //     otherwise the first stack alphabetically — see
            //     PreferredStack, which the copilot tool shares
            string chosenTarget;
            if (!string.IsNullOrWhiteSpace(targetStack))
            {
                chosenTarget = targetStack.Trim();
            }
            else
            {
                var compatibleStacks = archetypes.All()
                    .Where(a => string.IsNullOrEmpty(sourceLanguage)
                        || a.Manifest.CompatibleSchemas.Any(s =>
                            string.Equals(s, sourceLanguage, StringComparison.OrdinalIgnoreCase)))
                    .Select(a => a.Manifest.TargetStack)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var projectTarget = spec?.Subroutine is { } routine ? await ProjectTargetAsync(db, routine.Id, ct) : null;
                chosenTarget = PreferredStack(compatibleStacks, projectTarget, sourceLanguage);
                log.LogInformation(
                    "Scaffold default targetStack for spec {SpecId} (schema={Schema}): {Stack} (from candidates {Candidates})",
                    id, sourceLanguage, chosenTarget, string.Join(",", compatibleStacks));
            }

            // Any archetype registered for this target stack at all?
            var anyForTarget = archetypes.All()
                .Where(a => string.Equals(a.Manifest.TargetStack, chosenTarget, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (anyForTarget.Length == 0)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = new
                    {
                        code = "scaffold.unknown_target",
                        message = $"No archetype is registered for target stack '{chosenTarget}'. " +
                                  $"Available: {string.Join(", ", archetypes.All().Select(a => a.Manifest.TargetStack).Distinct())}.",
                    }
                }, ct);
                return;
            }

            // Phase 15.0.a — narrow to archetypes actually compatible with
            // this spec's source schema BEFORE falling back to "any
            // archetype for the stack". Without this, a schema with no
            // compatible archetype (or whose routine name doesn't match one)
            // would silently fall back to an unrelated language's archetype
            // (e.g. a java-sourced routine resolving to canonical-abl-*).
            var compatibleForTarget = anyForTarget
                .Where(a => a.Manifest.CompatibleSchemas.Count == 0
                    || string.IsNullOrEmpty(sourceLanguage)
                    || a.Manifest.CompatibleSchemas.Any(s => string.Equals(s, sourceLanguage, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (compatibleForTarget.Length == 0)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = new
                    {
                        code = "scaffold.no_compatible_archetype",
                        message = $"No archetype compatible with source language '{sourceLanguage}' is registered for target " +
                                  $"'{chosenTarget}'. This language/target pairing needs an archetype authored — propose one from " +
                                  "Pattern Analysis, or ask your Astra administrator.",
                    }
                }, ct);
                return;
            }

            // Pick the archetype the scaffold pipeline will actually use.
            // Falls back to the first schema-compatible archetype for the
            // stack when the subroutine name doesn't match any anyOf clause —
            // same behaviour as ArchetypeRegistry.PickForSubroutine.
            var match = archetypes.PickForSubroutine(chosenTarget, subroutineName, sourceLanguage)
                ?? compatibleForTarget[0];

            // Production archetypes are self-service. Anything else is gated.
            var status = match.Manifest.Status ?? "";
            if (!status.StartsWith("production", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = new
                    {
                        code = "scaffold.target_gated",
                        message = $"Archetype '{match.Manifest.Id}' for target '{chosenTarget}' is currently {status}. " +
                                  "It is not yet released for self-service generation — ask your Astra administrator to enable it.",
                    }
                }, ct);
                return;
            }

            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers["Cache-Control"] = "no-cache, no-transform";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            ctx.Response.Headers["Connection"] = "keep-alive";
            await ctx.Response.Body.FlushAsync(ct);

            // A long model call sends nothing for minutes; the keep-alive stops App Service cutting the stream at ~230 s.
            await using var stream = new SseKeepAlive(ctx.Response, ct);
            try
            {
                await foreach (var evt in pipeline.RunAsync(id, chosenTarget, ct))
                {
                    await stream.WriteAsync(Frame(evt), ct);
                }
            }
            catch (OperationCanceledException) { /* client disconnected */ }
            catch (Exception ex)
            {
                log.LogError(ex, "Scaffold pipeline failed for spec {Id}", id);
                await Copilot.BackgroundRunService.RevertScaffoldingAsync(
                    ctx.RequestServices.GetRequiredService<IServiceScopeFactory>(), id, log);
                await stream.WriteAsync(Frame(new ExtractionEvent("error", new
                {
                    code = "scaffold.unhandled_exception",
                    message = Copilot.BackgroundRunService.Reason(ex),
                    retryable = true,
                })), ct);
            }
        });

        // ─── List every generated package ────────────────────────────────
        // Until this existed the only way back to generated code was the
        // spec-review CTA or the live-generation page: close the tab and the
        // artifact was unreachable unless you remembered which routine made
        // it. Powers the Generated code index in the UI.
        app.MapGet("/api/v1/scaffolds", async (
            string? targetStack,
            Guid? corpusId,
            string? state,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var q = db.Scaffolds.AsNoTracking()
                .Include(s => s.Spec)
                    .ThenInclude(sp => sp!.Subroutine)
                        .ThenInclude(sub => sub!.SourceFile)
                            .ThenInclude(f => f!.SourceVersion)
                                .ThenInclude(v => v!.Corpus)
                .AsQueryable();

            if (!string.IsNullOrWhiteSpace(targetStack))
                q = q.Where(s => s.TargetPlatform == targetStack);
            if (!string.IsNullOrWhiteSpace(state))
                q = q.Where(s => s.State == state);
            if (corpusId is { } cid)
                q = q.Where(s => s.Spec!.Subroutine!.SourceFile!.SourceVersion!.CorpusId == cid);

            var rows = await q
                .OrderByDescending(s => s.GeneratedAt)
                .Select(s => new
                {
                    id = s.Id,
                    specId = s.SpecId,
                    subroutineId = s.Spec!.SubroutineId,
                    routineName = s.Spec!.Subroutine!.Name,
                    sourceLanguage = s.Spec!.Subroutine!.SourceLanguage,
                    sourcePath = s.Spec!.Subroutine!.SourceFile!.RelativePath,
                    corpusId = s.Spec!.Subroutine!.SourceFile!.SourceVersion!.CorpusId,
                    corpusName = s.Spec!.Subroutine!.SourceFile!.SourceVersion!.Corpus!.Name,
                    targetPlatform = s.TargetPlatform,
                    state = s.State,
                    fileCount = s.FileCount,
                    totalLines = s.TotalLines,
                    todoCount = s.TodoCount,
                    generatedAt = s.GeneratedAt,
                    gitBranch = s.GitBranch,
                    gitCommitHash = s.GitCommitHash,
                })
                .ToListAsync(ct);

            // Latest result per gate for each package, so the list can say "builds / tests pass" without a call per row.
            var ids = rows.Select(r => r.id).ToList();
            var runs = ids.Count == 0
                ? []
                : await db.ValidationRuns.AsNoTracking()
                    .Where(v => ids.Contains(v.ScaffoldId) && (v.Stage == "COMPILE" || v.Stage == "TEST_PACK"))
                    .Select(v => new { v.ScaffoldId, v.Stage, v.Status, v.StartedAt })
                    .ToListAsync(ct);
            var latest = runs
                .GroupBy(v => (v.ScaffoldId, v.Stage))
                .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.StartedAt).First().Status);
            string? Gate(Guid id, string stage) => latest.TryGetValue((id, stage), out var st) ? st : null;

            return Results.Ok(new
            {
                data = rows.Select(r => new
                {
                    r.id, r.specId, r.subroutineId, r.routineName, r.sourceLanguage, r.sourcePath, r.corpusId,
                    r.corpusName, r.targetPlatform, r.state, r.fileCount, r.totalLines, r.todoCount, r.generatedAt,
                    r.gitBranch, r.gitCommitHash,
                    gates = new { compile = Gate(r.id, "COMPILE"), tests = Gate(r.id, "TEST_PACK") },
                }),
            });
        });

        // ─── Read scaffold by spec id (the demo entry point) ─────────────
        app.MapGet("/api/v1/specs/{id:guid}/scaffold", async (
            Guid id,
            string? targetStack,
            AppDbContext db,
            IBlobClient blob,
            CancellationToken ct) =>
        {
            // A spec can carry an independent scaffold per target stack
            // (Phase 15.1). Pass ?targetStack= to ask about one specifically
            // — e.g. so the Spec Review CTA offers "Generate" instead of
            // "Open" for a target that hasn't been built yet. Omit it to get
            // the most recently generated one, for callers that just want
            // "a" scaffold for this spec (Evidence, older callers).
            var query = db.Scaffolds.Include(s => s.LlmCall).AsNoTracking()
                .Where(s => s.SpecId == id);
            if (!string.IsNullOrWhiteSpace(targetStack))
                query = query.Where(s => s.TargetPlatform == targetStack);

            var scaffold = await query
                .OrderByDescending(s => s.GeneratedAt)
                .FirstOrDefaultAsync(ct);
            if (scaffold is null)
                return Results.NotFound(new { error = new { code = "scaffold.not_found" } });

            return Results.Ok(await ToResponseAsync(scaffold, blob, ct));
        });

        // ─── Read scaffold by id ─────────────────────────────────────────
        app.MapGet("/api/v1/scaffolds/{id:guid}", async (
            Guid id,
            AppDbContext db,
            IBlobClient blob,
            CancellationToken ct) =>
        {
            var scaffold = await db.Scaffolds
                .Include(s => s.LlmCall)
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == id, ct);
            if (scaffold is null)
                return Results.NotFound(new { error = new { code = "scaffold.not_found" } });

            return Results.Ok(await ToResponseAsync(scaffold, blob, ct));
        });

        // ─── The generated package as a zip ──────────────────────────────
        // Every file of the package under its own path, ready to unzip and run. Also what a preview container
        // fetches. Ungated like every read; paths are checked so nothing escapes the archive root.
        app.MapGet("/api/v1/scaffolds/{id:guid}/package.zip", async (
            Guid id,
            AppDbContext db,
            IBlobClient blob,
            CancellationToken ct) =>
        {
            var scaffold = await db.Scaffolds.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
            if (scaffold is null)
                return Results.NotFound(new { error = new { code = "scaffold.not_found" } });

            using var manifest = JsonDocument.Parse(await blob.GetTextAsync(scaffold.PackageBlobUri, ct));
            var ms = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var f in manifest.RootElement.GetProperty("files").EnumerateArray())
                {
                    var path = f.TryGetProperty("path", out var p) ? p.GetString() : null;
                    if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.Contains("..")) continue;
                    var content = f.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                    var entry = zip.CreateEntry(path.Replace('\\', '/'), System.IO.Compression.CompressionLevel.Fastest);
                    await using var w = new StreamWriter(entry.Open(), new System.Text.UTF8Encoding(false));
                    await w.WriteAsync(content);
                }
            }
            ms.Position = 0;
            return Results.File(ms, "application/zip", $"{scaffold.TargetPlatform}-{id.ToString()[..8]}.zip");
        });

        // ─── Stub commit-to-Git ──────────────────────────────────────────
        // Phase B.4: records a faux commit hash + URL so the demo flow has a
        // realistic "committed" state. Real Octokit lands in Phase C.
        app.MapPost("/api/v1/scaffolds/{id:guid}/commit", async (
            Guid id,
            CommitRequest body,
            AppDbContext db,
            DevPersonaContext persona,
            IAuditLogger audit,
            IConfiguration cfg,
            HttpContext ctx,
            CancellationToken ct) =>
        {
            if (persona.Persona != Persona.Engineer)
                return Forbid("auth.engineer_required", "Only engineers can commit a scaffold.");

            var scaffold = await db.Scaffolds.Include(s => s.Spec).FirstOrDefaultAsync(s => s.Id == id, ct);
            if (scaffold is null) return NotFound("scaffold.not_found");
            if (scaffold.State == "COMMITTED")
                return BadRequest("scaffold.already_committed", "This scaffold has already been committed.");

            // ── Validation gate (Phase #2a/2b) ──────────────────────────────
            // Commit is blocked until the latest COMPILE and TEST_PACK runs
            // are both PASSED. An explicit `force=true` flag in the request
            // body bypasses the gate but records that bypass in the audit log,
            // so a CIO can still trace down "who shipped without a green test pack."
            //
            // Gate is config-controlled (Validation:CommitGateRequired) so
            // existing e2e fixtures that pre-date the validation surface keep
            // passing. Production deployments flip it on.
            var gateRequired = cfg.GetValue("Validation:CommitGateRequired", false);
            if (gateRequired && body.Force != true)
            {
                var latestByStage = await db.ValidationRuns.AsNoTracking()
                    .Where(r => r.ScaffoldId == id)
                    .GroupBy(r => r.Stage)
                    .Select(g => g.OrderByDescending(r => r.StartedAt).First())
                    .ToListAsync(ct);

                var compile = latestByStage.FirstOrDefault(r => r.Stage == "COMPILE");
                var testPack = latestByStage.FirstOrDefault(r => r.Stage == "TEST_PACK");

                if (compile is null || compile.Status != "PASSED")
                    return BadRequest("commit.compile_not_passed",
                        compile is null
                            ? "Run POST /scaffolds/{id}/validate/compile before committing."
                            : $"Latest COMPILE run is {compile.Status} ({compile.Summary}). Re-validate before committing.");

                if (testPack is null || testPack.Status != "PASSED")
                    return BadRequest("commit.test_pack_not_passed",
                        testPack is null
                            ? "Run POST /scaffolds/{id}/validate/test-pack before committing."
                            : $"Latest TEST_PACK run is {testPack.Status} ({testPack.Summary}). Re-validate before committing.");

                // Quality (security / standards): a run that found blocking issues stops the commit. A package
                // that was never checked is not blocked here, so scaffolds from before the gate existed still commit.
                var quality = latestByStage.FirstOrDefault(r => r.Stage == "QUALITY");
                if (quality is not null && quality.Status != "PASSED")
                    return BadRequest("commit.quality_not_passed",
                        $"Latest QUALITY run is {quality.Status} ({quality.Summary}). Fix the blocking findings or re-run the quality gate before committing.");

                var equivalence = latestByStage.FirstOrDefault(r => r.Stage == "EQUIVALENCE");
                if (equivalence is null || equivalence.Status != "PASSED")
                    return BadRequest("commit.equivalence_not_passed",
                        equivalence is null
                            ? "Run POST /scaffolds/{id}/validate/equivalence before committing."
                            : $"Latest EQUIVALENCE run is {equivalence.Status} ({equivalence.Summary}). Re-validate before committing.");
            }

            var branchName = string.IsNullOrWhiteSpace(body.Branch)
                ? $"scaffold/{(scaffold.Spec?.SubroutineId.ToString().Substring(0, 8))}-{DateTimeOffset.UtcNow:yyyyMMdd}"
                : body.Branch.Trim();

            // Faux commit hash + URL — Phase C swaps this for a real Octokit push.
            var fauxHash = Guid.NewGuid().ToString("N").Substring(0, 12);
            var fauxUrl = $"git://stub.local/astra-scaffold-output/commit/{fauxHash}";

            scaffold.State = "COMMITTED";
            scaffold.GitBranch = branchName;
            scaffold.GitCommitHash = fauxHash;
            scaffold.GitCommitUrl = fauxUrl;
            await db.SaveChangesAsync(ct);

            await audit.LogAsync(
                "scaffold.committed",
                "spec", scaffold.SpecId,
                persona,
                new
                {
                    scaffoldId = scaffold.Id,
                    branch = branchName,
                    commitHash = fauxHash,
                    commitUrl = fauxUrl,
                    commitMessage = body.CommitMessage,
                    validationBypassed = body.Force == true,
                    note = "Phase B.4 stub commit — real Octokit push lands in Phase C.",
                },
                ctx, ct);

            return Results.Ok(new
            {
                id = scaffold.Id,
                state = scaffold.State,
                branch = branchName,
                commitHash = fauxHash,
                commitUrl = fauxUrl,
                stub = true,
            });
        });

        return app;
    }

    private static async Task<object> ToResponseAsync(
        Persistence.Entities.Scaffold scaffold, IBlobClient blob, CancellationToken ct)
    {
        var manifestText = await blob.GetTextAsync(scaffold.PackageBlobUri, ct);
        using var manifest = JsonDocument.Parse(manifestText);
        var files = manifest.RootElement.GetProperty("files").Clone();
        // WS3 — a faithful 1:1 package records which unit it converted; older
        // manifests carry neither field and read as archetype packages.
        var mode = manifest.RootElement.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : "archetype";
        var unit = manifest.RootElement.TryGetProperty("unit", out var u) && u.ValueKind == JsonValueKind.Object ? u.Clone() : (JsonElement?)null;
        // W4 — what the package was generated with (module page, glossary, pattern template and why); null before W4.
        var context = manifest.RootElement.TryGetProperty("context", out var cx) && cx.ValueKind == JsonValueKind.Object ? cx.Clone() : (JsonElement?)null;
        var notes = Astra.Api.Llm.ProjectContextRules.Note(scaffold.ContextJson ?? context?.GetRawText());
        return new
        {
            id = scaffold.Id,
            specId = scaffold.SpecId,
            state = scaffold.State,
            targetPlatform = scaffold.TargetPlatform,
            mode,
            unit,
            context,
            notes,
            fileCount = scaffold.FileCount,
            totalLines = scaffold.TotalLines,
            todoCount = scaffold.TodoCount,
            generatedAt = scaffold.GeneratedAt,
            packageBlobUri = scaffold.PackageBlobUri,
            git = scaffold.GitCommitHash is null ? null : new
            {
                branch = scaffold.GitBranch,
                commitHash = scaffold.GitCommitHash,
                commitUrl = scaffold.GitCommitUrl,
            },
            llmCall = scaffold.LlmCall is null ? null : new
            {
                provider = scaffold.LlmCall.Provider,
                model = scaffold.LlmCall.Model,
                promptTemplateId = scaffold.LlmCall.PromptTemplateId,
                promptTemplateVersion = scaffold.LlmCall.PromptTemplateVersion,
                providerConfigVersion = scaffold.LlmCall.ProviderConfigVersion,
                inputTokens = scaffold.LlmCall.InputTokens,
                outputTokens = scaffold.LlmCall.OutputTokens,
                latencyMs = scaffold.LlmCall.LatencyMs,
                costUsd = scaffold.LlmCall.CostUsd,
            },
            files,
        };
    }

    private static string Frame(ExtractionEvent evt) =>
        $"event: {evt.Type}\ndata: {JsonSerializer.Serialize(evt.Data, JsonOpts)}\n\n";

    private static IResult NotFound(string code) => Results.NotFound(new { error = new { code } });
    private static IResult BadRequest(string code, string message) =>
        Results.BadRequest(new { error = new { code, message } });
    private static IResult Forbid(string code, string message) =>
        Results.Json(new { error = new { code, message } }, statusCode: 403);

    private sealed class ScaffoldEndpointMarker;
}

public sealed record CommitRequest(string? Branch, string? CommitMessage, bool? Force = false);
