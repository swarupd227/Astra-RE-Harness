using System.Text.Json;
using Astra.Api.Auth;
using Astra.Api.Llm;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Astra.Api.Runs;
using Astra.Api.Storage;
using Astra.Api.Validation;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Copilot;

/// <summary>
/// "Fix until green": the platform's bounded repair loop for one routine's generated code. Each round runs every gate
/// — COMPILE, then the claim test pack, then QUALITY — and, when any fails, regenerates once with all the failures in
/// one instruction (<see cref="RepairHints"/>), then runs every gate again so a fix that breaks something else is seen
/// at once. It stops when all three pass or after the allowed rounds; the best version seen is kept (a round that
/// makes things worse is rolled back to it) and the gates are re-run on whatever stays, so the recorded results always
/// describe the package that is there. A gate that could not run (ERRORED — the runner, not the code) stops the loop
/// instead of burning a regeneration on it. Every step is narrated on the <see cref="RunEventBus"/>.
/// </summary>
public sealed class AutoFixService
{
    public const int DefaultRounds = 2;
    public const int MaxRounds = 5;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RunEventBus _bus;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<AutoFixService> _logger;

    public AutoFixService(IServiceScopeFactory scopeFactory, RunEventBus bus, IHostApplicationLifetime lifetime, ILogger<AutoFixService> logger)
    {
        _scopeFactory = scopeFactory;
        _bus = bus;
        _lifetime = lifetime;
        _logger = logger;
    }

    /// <param name="equivalence">Also run the cross-runtime comparison with the original each round and count its
    /// differences as failures, so the regeneration is told what the original returns for the same inputs.</param>
    public Guid Start(Guid specId, string routineName, string targetStack, int rounds, Persona persona, string displayName, bool equivalence = false)
    {
        var runId = Guid.NewGuid();
        rounds = Math.Clamp(rounds, 1, MaxRounds);
        _bus.State(runId, "validation", "RUNNING", $"Fixing `{routineName}` until its gates are green{(equivalence ? " and it behaves like the original" : "")} (up to {rounds} regeneration{(rounds == 1 ? "" : "s")})…");
        _ = Task.Run(() => RunAsync(runId, specId, routineName, targetStack, rounds, persona, displayName, equivalence));
        return runId;
    }

    /// <summary>One round's gate results, and how good the package is: higher is better.</summary>
    internal sealed record RoundResult(IReadOnlyList<ValidationRun> Runs)
    {
        public ValidationRun? Get(string stage) => Runs.FirstOrDefault(r => r.Stage == stage);
        /// <summary>Set once an earlier round of the same loop could compare the code with the original: from then on a
        /// regeneration that only makes the comparison impossible (renamed method, unrunnable inputs) is not a fix.</summary>
        public bool MustCompare { get; init; }
        // When the round also ran the PHP/Java comparison it must pass too. SKIPPED (no vector could run fairly on both
        // sides) does not block a unit that was never comparable, because no regeneration can change that.
        public bool Green => Runs.Count > 0 && new[] { "COMPILE", "TEST_PACK", QualityValidator.Stage }.All(s => Get(s)?.Status == "PASSED")
            && Get("EQUIVALENCE") is not { Status: not ("PASSED" or "SKIPPED") }
            && !(MustCompare && Get("EQUIVALENCE") is { Status: "SKIPPED" });
        public bool RunnerProblem => Runs.Any(r => r.Status == "ERRORED");
        public IReadOnlyList<ValidationRun> Failed => Runs.Where(r => r.Status == "FAILED").ToList();
        public int Score => Scoring(this);
        public string Line => string.Join(" · ", Runs.Select(r => $"{Label(r.Stage)} {r.Status.ToLowerInvariant()}{(r.Status == "PASSED" ? "" : $" ({r.Summary})")}"));
    }

    internal static int Scoring(RoundResult r)
    {
        var score = 0;
        if (r.Get("COMPILE") is { } compile)
        {
            if (compile.Status == "PASSED") score += 10_000;
            // Between two failed builds the one with fewer errors is closer (2 errors beats 36): at most 999 off, so a
            // failed build never outranks a passed one.
            // A build stopped at declaration errors never reached the method bodies: its small count is not progress, so
            // it ranks below any build that did (otherwise a loop keeps restoring "1 error" over a real 97).
            else score -= Flag(compile, "declarationErrorsOnly") ? 999 : Math.Min(998, Metric(compile, "errorCount"));
        }
        if (r.Get("TEST_PACK") is { } tp)
        {
            if (tp.Status == "PASSED") score += 5_000;
            score += Metric(tp, "passed") * 10 - Metric(tp, "failed") * 10;
        }
        if (r.Get(QualityValidator.Stage) is { } q)
        {
            if (q.Status == "PASSED") score += 1_000;
            score -= Metric(q, "blocking") * 20;
        }
        // Behaving like the original outranks quality and is worth less than passing the claim tests.
        if (r.Get("EQUIVALENCE") is { } eq)
        {
            if (eq.Status == "PASSED") score += 3_000;
            else if (eq.Status == "SKIPPED" && r.MustCompare) score -= 3_000;   // escaping the comparison is worse than failing it
            score += Metric(eq, "passed") * 100 - Metric(eq, "failed") * 100;
        }
        return score;
    }

    private static bool Flag(ValidationRun run, string name)
    {
        if (string.IsNullOrWhiteSpace(run.MetricsJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(run.MetricsJson);
            return doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    private static int Metric(ValidationRun run, string name)
    {
        if (string.IsNullOrWhiteSpace(run.MetricsJson)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(run.MetricsJson);
            return doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
        }
        catch (JsonException) { return 0; }
    }

    private static string Label(string stage) => stage switch
    {
        "COMPILE" => "compile",
        "TEST_PACK" => "test pack",
        "QUALITY" => "quality",
        "EQUIVALENCE" => "equivalence with the original",
        _ => stage.ToLowerInvariant(),
    };

    private async Task RunAsync(Guid runId, Guid specId, string routineName, string targetStack, int rounds, Persona persona, string displayName, bool equivalence)
    {
        var ct = _lifetime.ApplicationStopping;
        try
        {
            using var scope = CreateScope(persona, displayName);
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            var blob = sp.GetRequiredService<IBlobClient>();
            var storage = sp.GetRequiredService<StorageOptions>();

            var scaffoldId = await db.Scaffolds.AsNoTracking()
                .Where(s => s.SpecId == specId && s.TargetPlatform == targetStack)
                .OrderByDescending(s => s.GeneratedAt).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
            if (scaffoldId is null)
            {
                _bus.Log(runId, "validation", "generating", $"No {targetStack} code yet for `{routineName}` — generating it first.");
                scaffoldId = await GenerateAsync(runId, sp, specId, targetStack, null, ct);
                if (scaffoldId is null) { _bus.State(runId, "validation", "FAILED", $"Could not generate code for `{routineName}`."); return; }
            }

            var faithful = targetStack.StartsWith("dotnet10-faithful", StringComparison.OrdinalIgnoreCase);

            (int Score, int Round, string SnapshotUri)? best = null;
            var compared = false;
            RoundResult? last = null;
            for (var round = 0; ; round++)
            {
                if (round > 0)
                {
                    var hint = await RepairHints.BuildAsync(db, blob, last!.Failed, ct);
                    _bus.Publish(runId, "validation", "regenerating", "stage", new { round, rounds },
                        $"Round {round} of {rounds}: regenerating with {last.Failed.Count} failing gate{(last.Failed.Count == 1 ? "" : "s")} in hand…");
                    var regenerated = await GenerateAsync(runId, sp, specId, targetStack, hint, ct);
                    if (regenerated is null)
                    {
                        _bus.Log(runId, "validation", "regenerating", "The regeneration produced no package; keeping the best version so far.");
                        await RestoreAsync(runId, sp, db, blob, scaffoldId.Value, best, ct);
                        _bus.State(runId, "validation", "FAILED", $"Stopped after round {round}: the regeneration failed. The best version (round {best?.Round ?? 0}) is kept.");
                        return;
                    }
                    scaffoldId = regenerated;
                }

                var result = await RunGatesAsync(runId, sp, scaffoldId.Value, equivalence, ct) with { MustCompare = compared };
                compared |= result.Get("EQUIVALENCE")?.Status is "PASSED" or "FAILED";
                last = result;
                _bus.Publish(runId, "validation", "gates", "item", new { kind = "autofixRound", round, scaffoldId, score = result.Score, green = result.Green },
                    $"{(round == 0 ? "Starting point" : $"After round {round}")}: {result.Line}");

                // The best version any earlier loop reached survives restarts: when it beats this starting point (a loop
                // was cut before it could restore, or a merge rule made things worse), it is put back first.
                if (round == 0 && await ReadPersistedBestAsync(blob, storage, scaffoldId.Value, ct) is { } earlier && earlier.Score > result.Score)
                {
                    _bus.Log(runId, "validation", "restoring",
                        $"An earlier fix loop left a better version (score {earlier.Score} vs {result.Score}); restoring it before round 1.");
                    await RestoreAsync(runId, sp, db, blob, scaffoldId.Value, (earlier.Score, 0, earlier.SnapshotUri), ct);
                    result = await RunGatesAsync(runId, sp, scaffoldId.Value, equivalence, ct) with { MustCompare = compared };
                    last = result;
                    _bus.Publish(runId, "validation", "gates", "item", new { kind = "autofixRound", round, scaffoldId, score = result.Score, green = result.Green },
                        $"Starting point (restored): {result.Line}");
                }

                // A faithful package written under older rules may only need the deterministic merge (a member two parts
                // both declared, a stub of a runtime type). It is tried before the model, and KEPT ONLY IF IT IS NOT WORSE:
                // a merge rule must never turn a near-green package into a broken one.
                if (round == 0 && faithful && !result.Green
                    && await RemergeAsync(runId, sp, db, blob, scaffoldId.Value, ct) is { } before)
                {
                    var merged = await RunGatesAsync(runId, sp, scaffoldId.Value, equivalence, ct) with { MustCompare = compared };
                    if (merged.Score >= result.Score)
                    {
                        result = merged;
                        last = result;
                        _bus.Publish(runId, "validation", "gates", "item", new { kind = "autofixRound", round, scaffoldId, score = result.Score, green = result.Green },
                            $"Starting point (re-merged): {result.Line}");
                    }
                    else
                    {
                        await SetPackageAsync(db, scaffoldId.Value, before, ct);
                        _bus.Log(runId, "validation", "remerging",
                            $"The re-merge made it worse ({merged.Line}); kept the package as it was.");
                        result = await RunGatesAsync(runId, sp, scaffoldId.Value, equivalence, ct) with { MustCompare = compared };
                        last = result;
                    }
                }

                if (best is null || result.Score > best.Value.Score)
                {
                    best = (result.Score, round, await SnapshotAsync(db, blob, storage, scaffoldId.Value, runId, round, ct));
                    await WritePersistedBestAsync(blob, storage, scaffoldId.Value, best.Value.Score, best.Value.SnapshotUri, ct);
                }

                if (result.Green)
                {
                    // A project with Clean Architecture on restructures a green 1:1 package next (its own run and row).
                    if (faithful && await Endpoints.CleanArchitectureTrigger.StartIfEnabledAsync(sp, scaffoldId.Value, persona, displayName, ct) is { } layeredRun)
                        _bus.Log(runId, "validation", "gates", $"Clean architecture is on for this project: restructuring `{routineName}` next (run {layeredRun}).");
                    _bus.State(runId, "validation", "SUCCEEDED", round == 0
                        ? $"`{routineName}` is already green: {result.Line}."
                        : $"`{routineName}` is green after {round} regeneration{(round == 1 ? "" : "s")}: {result.Line}.");
                    return;
                }
                if (result.RunnerProblem)
                {
                    var errored = result.Runs.First(r => r.Status == "ERRORED");
                    _bus.State(runId, "validation", "FAILED", $"Stopped: the {Label(errored.Stage)} gate could not run ({errored.Summary}). That is the platform, not the code — run it again once the runner is back.");
                    return;
                }
                if (round >= rounds)
                {
                    if (best is { } b && b.Round != round)
                    {
                        _bus.Log(runId, "validation", "restoring", $"Round {round} was worse than round {b.Round}; restoring round {b.Round}'s code and re-running its gates.");
                        await RestoreAsync(runId, sp, db, blob, scaffoldId.Value, best, ct);
                        result = await RunGatesAsync(runId, sp, scaffoldId.Value, equivalence, ct);
                    }
                    _bus.State(runId, "validation", "FAILED",
                        $"Still not green after {rounds} regeneration{(rounds == 1 ? "" : "s")} — this needs a person. What remains: {result.Line}");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _bus.State(runId, "validation", "FAILED", "Interrupted by an API restart — run it again.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Auto-fix loop failed for spec {Spec}", specId);
            _bus.State(runId, "validation", "FAILED", $"The fix loop stopped: {ex.Message}");
        }
        finally
        {
            _bus.Complete(runId);
        }
    }

    private async Task<RoundResult> RunGatesAsync(Guid runId, IServiceProvider sp, Guid scaffoldId, bool equivalence, CancellationToken ct)
    {
        var actor = sp.GetRequiredService<DevPersonaContext>();
        var runs = new List<ValidationRun>();
        _bus.Log(runId, "validation", "gates", "Running the compile gate…");
        var compile = await sp.GetRequiredService<CompileValidator>().RunAsync(scaffoldId, actor, ct);
        runs.Add(compile);
        if (compile.Status == "PASSED")
        {
            _bus.Log(runId, "validation", "gates", "Generating and running the claim test pack…");
            await sp.GetRequiredService<TestPackGenerator>().GenerateAsync(scaffoldId, actor, ct);
            runs.Add(await sp.GetRequiredService<TestPackValidator>().RunAsync(scaffoldId, actor, ct));
            if (equivalence)
            {
                _bus.Log(runId, "validation", "gates", "Running the code beside the original on the same inputs…");
                runs.Add(await sp.GetRequiredService<CrossRuntimeValidator>().RunAsync(scaffoldId, actor, ct));
            }
        }
        _bus.Log(runId, "validation", "gates", "Running the quality checks…");
        runs.Add(await sp.GetRequiredService<QualityValidator>().RunAsync(scaffoldId, actor, ct, aiReview: false));
        return new RoundResult(runs);
    }

    private async Task<Guid?> GenerateAsync(Guid runId, IServiceProvider sp, Guid specId, string targetStack, string? hint, CancellationToken ct)
    {
        var pipeline = sp.GetRequiredService<ScaffoldPipeline>();
        Guid? scaffoldId = null;
        await foreach (var evt in pipeline.RunAsync(specId, targetStack, ct, hint))
        {
            if (evt.Type == "done")
            {
                var d = evt.Data is JsonElement je ? je : JsonSerializer.SerializeToElement(evt.Data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (d.TryGetProperty("scaffoldId", out var sid) && Guid.TryParse(sid.GetString(), out var g)) scaffoldId = g;
            }
            else if (evt.Type == "stage")
            {
                // What the generation did with each part of a large unit (kept, repaired routine by routine, spliced) is
                // said in the fix loop's own thread, so a round that went wrong can be read without the scaffold stream.
                var s = evt.Data is JsonElement js ? js : JsonSerializer.SerializeToElement(evt.Data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (s.TryGetProperty("label", out var sm) && sm.ValueKind == JsonValueKind.String && sm.GetString() is { } text
                    && text.StartsWith("Part ", StringComparison.Ordinal))
                    _bus.Log(runId, "validation", "regenerating", text);
            }
            else if (evt.Type == "error")
            {
                var e = evt.Data is JsonElement je2 ? je2 : JsonSerializer.SerializeToElement(evt.Data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                _bus.Log(runId, "validation", "regenerating", $"Generation error: {(e.TryGetProperty("message", out var m) ? m.GetString() : "unknown")}");
            }
        }
        return scaffoldId;
    }

    /// <summary>Keeps a copy of the package as it is now, so a later, worse round can be rolled back to it.</summary>
    private static async Task<string> SnapshotAsync(AppDbContext db, IBlobClient blob, StorageOptions storage, Guid scaffoldId, Guid runId, int round, CancellationToken ct)
    {
        var scaffold = await db.Scaffolds.AsNoTracking().FirstAsync(s => s.Id == scaffoldId, ct);
        var manifest = await blob.GetTextAsync(scaffold.PackageBlobUri, ct);
        return await blob.PutTextAsync(storage.Buckets.Scaffolds, $"{scaffoldId}/autofix/{runId:N}-round{round}.json", manifest, "application/json", ct);
    }

    private async Task RestoreAsync(Guid runId, IServiceProvider sp, AppDbContext db, IBlobClient blob, Guid scaffoldId, (int Score, int Round, string SnapshotUri)? best, CancellationToken ct)
    {
        if (best is not { } b) return;
        var storage = sp.GetRequiredService<StorageOptions>();
        var manifest = await blob.GetTextAsync(b.SnapshotUri, ct);
        var uri = await blob.PutTextAsync(storage.Buckets.Scaffolds, $"{scaffoldId}/manifest.json", manifest, "application/json", ct);
        var scaffold = await db.Scaffolds.FirstAsync(s => s.Id == scaffoldId, ct);
        scaffold.PackageBlobUri = uri;
        await db.SaveChangesAsync(ct);
        _bus.Log(runId, "validation", "restoring", $"Restored the code from round {b.Round}.");
    }

    /// <summary>Bumped whenever <see cref="Scoring"/> changes meaning: a best recorded under another scoring is ignored
    /// (scores are not comparable across versions — v1 ranked a declaration-error-only build as nearly green, v2 a
    /// syntax-error-only one, v3 one whose error code was on neither list).</summary>
    internal const int ScoringVersion = 4;

    private sealed record PersistedBest(int Score, string SnapshotUri, int ScoringVersion = 1);

    private static string BestObject(Guid scaffoldId) => $"{scaffoldId}/autofix/best.json";

    private static async Task<PersistedBest?> ReadPersistedBestAsync(IBlobClient blob, StorageOptions storage, Guid scaffoldId, CancellationToken ct)
    {
        try
        {
            if (!await blob.ExistsAsync(storage.Buckets.Scaffolds, BestObject(scaffoldId), ct)) return null;
            var json = await blob.GetTextAsync($"minio://{storage.Buckets.Scaffolds}/{BestObject(scaffoldId)}", ct);
            var best = JsonSerializer.Deserialize<PersistedBest>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return best?.ScoringVersion == ScoringVersion ? best : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>Records the best version a loop has seen when it beats the one recorded before (never lowers it).</summary>
    private static async Task WritePersistedBestAsync(IBlobClient blob, StorageOptions storage, Guid scaffoldId, int score, string snapshotUri, CancellationToken ct)
    {
        try
        {
            if (await ReadPersistedBestAsync(blob, storage, scaffoldId, ct) is { } recorded && recorded.Score >= score) return;
            await blob.PutTextAsync(storage.Buckets.Scaffolds, BestObject(scaffoldId),
                JsonSerializer.Serialize(new PersistedBest(score, snapshotUri, ScoringVersion), new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                "application/json", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* the in-loop best still applies */ }
    }

    /// <summary>Re-merges the package with the current rules into a NEW blob and points the scaffold at it; returns the
    /// package it replaced (so a worse result can be undone), or null when nothing changed.</summary>
    private async Task<string?> RemergeAsync(Guid runId, IServiceProvider sp, AppDbContext db, IBlobClient blob, Guid scaffoldId, CancellationToken ct)
    {
        try
        {
            var scaffold = await db.Scaffolds.FirstAsync(s => s.Id == scaffoldId, ct);
            if (scaffold.PackageBlobUri is not { Length: > 0 } packageUri) return null;
            var runtime = sp.GetRequiredService<Astra.Api.Llm.Archetypes.ArchetypeRegistry>().Get("dotnet10-faithful", "faithful-vb6-unit")?.Files
                .Where(f => f.Path.Replace('\\', '/').StartsWith("src/Vb6Runtime/", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(f => f.Path.Replace('\\', '/'), f => f.Content, StringComparer.OrdinalIgnoreCase);
            var merged = Astra.Api.Llm.FaithfulParts.RemergeManifest(await blob.GetTextAsync(packageUri, ct), ownClass: null, runtime);
            if (merged is null) return null;
            var storage = sp.GetRequiredService<StorageOptions>();
            scaffold.PackageBlobUri = await blob.PutTextAsync(storage.Buckets.Scaffolds,
                $"{scaffoldId}/autofix/remerged-{runId:N}.json", merged, "application/json", ct);
            await db.SaveChangesAsync(ct);
            _bus.Log(runId, "validation", "remerging", "Re-merged the package's parts with the current rules (no model call).");
            return packageUri;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Re-merging scaffold {Scaffold} failed; continuing with the package as it is", scaffoldId);
            return null;
        }
    }

    private static async Task SetPackageAsync(AppDbContext db, Guid scaffoldId, string packageUri, CancellationToken ct)
    {
        var scaffold = await db.Scaffolds.FirstAsync(s => s.Id == scaffoldId, ct);
        scaffold.PackageBlobUri = packageUri;
        await db.SaveChangesAsync(ct);
    }

    private IServiceScope CreateScope(Persona persona, string displayName)
    {
        var scope = _scopeFactory.CreateScope();
        var actor = scope.ServiceProvider.GetRequiredService<DevPersonaContext>();
        actor.Persona = persona;
        actor.DisplayName = displayName;
        return scope;
    }
}
