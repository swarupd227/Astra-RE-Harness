using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Astra.Api.Auth;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Astra.Api.Runs;
using Astra.Api.Storage;
using Astra.Api.Validation;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Llm.CleanArchitecture;

/// <summary>
/// The Clean Architecture stage: a green 1:1 package becomes a layered package in a scaffold row of its own
/// (<see cref="CleanLayers.TargetStack"/>, same spec; the 1:1 row is never changed). Each part of the unit's class is
/// restructured in turn, the result is compiled, the parts whose files have errors are asked again (up to
/// <see cref="RepairRounds"/> rounds), and a part that still fails falls back to its 1:1 file — so the layered package
/// compiles and passes the same claim tests whenever the 1:1 package did, and its report says how far it got.
/// A background run narrated on the <see cref="RunEventBus"/>.
/// </summary>
public sealed class CleanArchitectureService
{
    public const string Agent = "migration";
    public const int RepairRounds = 2;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RunEventBus _bus;
    private readonly ILogger<CleanArchitectureService> _log;

    public CleanArchitectureService(IServiceScopeFactory scopeFactory, RunEventBus bus, ILogger<CleanArchitectureService> log)
    {
        _scopeFactory = scopeFactory;
        _bus = bus;
        _log = log;
    }

    public Guid Start(Guid sourceScaffoldId, string unitName, Persona persona, string displayName)
    {
        var runId = Guid.NewGuid();
        _bus.State(runId, Agent, "RUNNING", $"Restructuring `{unitName}` into a clean architecture (Domain / Application / Infrastructure), keeping the 1:1 code as the reference…");
        _ = Task.Run(() => RunAsync(runId, sourceScaffoldId, unitName, persona, displayName));
        return runId;
    }

    private sealed record Gates(ValidationRun Compile, ValidationRun? Tests)
    {
        public bool Green => Compile.Status == "PASSED" && Tests?.Status == "PASSED";
    }

    private async Task RunAsync(Guid runId, Guid sourceId, string unitName, Persona persona, string displayName)
    {
        using var scope = _scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        var actor = sp.GetRequiredService<DevPersonaContext>();
        actor.Persona = persona;
        actor.DisplayName = displayName;
        var ct = sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        try
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var blob = sp.GetRequiredService<IBlobClient>();
            var storage = sp.GetRequiredService<StorageOptions>();
            var writer = sp.GetRequiredService<ILayeredWriter>();

            var source = await db.Scaffolds.AsNoTracking().Include(s => s.Spec).FirstOrDefaultAsync(s => s.Id == sourceId, ct);
            if (source is null || !CleanLayers.CanRestructure(source.TargetPlatform))
            {
                _bus.State(runId, Agent, "FAILED", "Only a 1:1 (dotnet10-faithful) package can be restructured.");
                return;
            }
            var manifest = JsonNode.Parse(await blob.GetTextAsync(source.PackageBlobUri, ct)) as JsonObject ?? new JsonObject();
            var entries = (manifest["files"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .Where(f => f["path"] is not null && f["content"] is not null)
                .ToDictionary(f => f["path"]!.GetValue<string>().Replace('\\', '/'), f => f, StringComparer.Ordinal);
            var original = entries.ToDictionary(e => e.Key, e => e.Value["content"]!.GetValue<string>(), StringComparer.Ordinal);
            var parts = CleanLayers.OwnParts(original);
            if (parts.Count == 0)
            {
                _bus.State(runId, Agent, "FAILED", $"`{unitName}`'s package has no class file to restructure.");
                return;
            }
            var className = parts[0].ClassName;
            var tests = string.Join("\n\n", original
                .Where(f => f.Key.StartsWith("tests/", StringComparison.Ordinal) && f.Key.EndsWith(".cs", StringComparison.Ordinal)
                            && !f.Key.EndsWith("/UnitTests.cs", StringComparison.Ordinal) && !f.Key.Contains("_SignedSpecPack", StringComparison.Ordinal))
                .OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"// {f.Key}\n{f.Value}"));

            var variantId = await EnsureVariantAsync(db, source, ct);
            var restructured = new Dictionary<int, IReadOnlyDictionary<string, string>>();
            var answers = new Dictionary<int, string>();
            var notes = new List<string>();
            decimal cost = 0;

            // ── restructure each part in order; later parts see what earlier ones wrote ──
            _bus.Publish(runId, Agent, "restructuring", "stage", null,
                $"{className}: {parts.Count} part(s) to restructure with the {writer.Name} writer.");
            foreach (var part in parts)
            {
                ct.ThrowIfCancellationRequested();
                _bus.Progress(runId, Agent, "restructuring", part.Number - 1, parts.Count);
                _bus.Log(runId, Agent, "restructuring", $"Part {part.Number} of {parts.Count}: `{part.Path}`…");
                var answer = await writer.WriteAsync(db, Request(part, parts, original, restructured, className, tests), ct);
                cost += answer.CostUsd;
                if (Take(runId, part, answer, restructured, answers, notes) is { } why)
                    _bus.Log(runId, Agent, "restructuring", $"Part {part.Number} stays 1:1: {why}");
            }
            _bus.Progress(runId, Agent, "restructuring", parts.Count, parts.Count);

            // ── compile; ask the failing parts again ──
            var gates = await GateAsync(runId, sp, db, blob, storage, source, variantId, entries, original, restructured, parts, className, compileOnly: true, ct);
            for (var round = 1; round <= RepairRounds && gates.Compile.Status == "FAILED" && restructured.Count > 0; round++)
            {
                var errors = CleanLayers.Errors(await LogAsync(blob, gates.Compile), CleanLayers.Compose(original, restructured, parts).Keys);
                var bad = CleanLayers.PartsWithErrors(errors, restructured, parts);
                if (bad.Count == 0) break;
                // A repair can change a declaration other parts use and spread the errors (seen: 6 → 28 over all six parts
                // of a form); a round that does not lower the count is undone, so the fallback starts from the best state.
                var beforeRound = new Dictionary<int, IReadOnlyDictionary<string, string>>(restructured);
                var answersBefore = new Dictionary<int, string>(answers);
                var gatesBefore = gates;
                _bus.Log(runId, Agent, "repairing", $"Round {round} of {RepairRounds}: {errors.Count} compile error(s) in part(s) {string.Join(", ", bad.Order())}; asking those parts again…");
                foreach (var n in bad.Order())
                {
                    var part = parts.First(p => p.Number == n);
                    var mine = restructured[n].Keys.Append(part.Path).ToHashSet(StringComparer.Ordinal);
                    var lines = string.Join("\n", errors.Where(e => mine.Contains(e.Path)).Take(60).Select(e => $"{e.Path}({e.Line}): {e.Code} {e.Message}"));
                    var answer = await writer.WriteAsync(db, Request(part, parts, original, restructured, className, tests) with
                    {
                        RepairErrors = lines,
                        PreviousAnswer = answers.GetValueOrDefault(n),
                    }, ct);
                    cost += answer.CostUsd;
                    var keep = restructured[n];
                    if (Take(runId, part, answer, restructured, answers, notes) is { } why)
                    {
                        restructured[n] = keep;   // a failed repair call keeps the previous attempt for the fallback to judge
                        _bus.Log(runId, Agent, "repairing", $"Part {n}: the repair produced nothing usable ({why}).");
                    }
                }
                gates = await GateAsync(runId, sp, db, blob, storage, source, variantId, entries, original, restructured, parts, className, compileOnly: true, ct);
                if (gates.Compile.Status == "FAILED")
                {
                    var after = CleanLayers.Errors(await LogAsync(blob, gates.Compile), CleanLayers.Compose(original, restructured, parts).Keys).Count;
                    if (after >= errors.Count)
                    {
                        restructured.Clear();
                        foreach (var (k, v) in beforeRound) restructured[k] = v;
                        answers.Clear();
                        foreach (var (k, v) in answersBefore) answers[k] = v;
                        gates = gatesBefore;
                        notes.Add($"Repair round {round} was undone: it did not lower the compile errors ({errors.Count} → {after}).");
                        _bus.Log(runId, Agent, "repairing", $"Round {round} did not help ({errors.Count} → {after} errors); undone, keeping the earlier attempt.");
                        break;
                    }
                }
            }

            // ── fallback: parts that still do not compile go back to 1:1 ──
            while (gates.Compile.Status == "FAILED" && restructured.Count > 0)
            {
                var errors = CleanLayers.Errors(await LogAsync(blob, gates.Compile), CleanLayers.Compose(original, restructured, parts).Keys);
                var bad = CleanLayers.PartsWithErrors(errors, restructured, parts);
                // Errors only in shared files (a stub, the facade of a part kept 1:1) point at no part: the last layered part
                // goes first, since later parts depend on earlier layers and never the other way round.
                var drop = bad.Count > 0 ? bad.ToList() : [restructured.Keys.Max()];
                foreach (var n in drop) restructured.Remove(n);
                notes.Add($"Part(s) {string.Join(", ", drop.Order())} went back to 1:1: their restructure did not compile.");
                _bus.Log(runId, Agent, "fallback", $"Part(s) {string.Join(", ", drop.Order())} still did not compile; keeping their 1:1 code and building again.");
                gates = await GateAsync(runId, sp, db, blob, storage, source, variantId, entries, original, restructured, parts, className, compileOnly: true, ct);
            }

            // ── the same claim tests; parts go back to 1:1, last first, until they pass ──
            gates = await GateAsync(runId, sp, db, blob, storage, source, variantId, entries, original, restructured, parts, className, compileOnly: false, ct);
            while (!gates.Green && gates.Compile.Status == "PASSED" && gates.Tests?.Status == "FAILED" && restructured.Count > 0)
            {
                var n = restructured.Keys.Max();
                restructured.Remove(n);
                notes.Add($"Part {n} went back to 1:1: with it restructured, the claim tests failed ({gates.Tests.Summary}).");
                _bus.Log(runId, Agent, "fallback", $"The claim tests failed ({gates.Tests.Summary}); keeping part {n}'s 1:1 code and testing again.");
                gates = await GateAsync(runId, sp, db, blob, storage, source, variantId, entries, original, restructured, parts, className, compileOnly: false, ct);
            }

            _bus.Log(runId, Agent, "gates", "Running the quality checks…");
            var quality = await sp.GetRequiredService<QualityValidator>().RunAsync(variantId, actor, ct, aiReview: false);

            // ── the report: which parts are layered, where each routine went ──
            var final = CleanLayers.Compose(original, restructured, parts);
            var map = CleanLayers.LayerMap(final);
            if (cost > 0) notes.Add($"Model cost of the restructure: ${cost:0.00}.");
            var report = CleanLayers.Describe(className, sourceId.ToString(), parts, restructured.Keys.ToHashSet(), map, notes);
            await StoreAsync(db, blob, storage, source, variantId, entries, final, report,
                new { restructuredFrom = sourceId, parts = parts.Count, layered = restructured.Keys.Order().ToArray(), mapped = map.Count, costUsd = cost }, ct);

            var line = $"compile {gates.Compile.Status.ToLowerInvariant()} · tests {gates.Tests?.Status.ToLowerInvariant() ?? "not run"}" +
                       (gates.Tests is { } t ? $" ({t.Summary})" : "") + $" · quality {quality.Status.ToLowerInvariant()}";
            _bus.Publish(runId, Agent, "done", "item",
                new { kind = "cleanArchitecture", sourceScaffoldId = sourceId, scaffoldId = variantId, parts = parts.Count, layered = restructured.Count, mapped = map.Count, costUsd = cost },
                $"Layered package: {restructured.Count} of {parts.Count} part(s) restructured, {map.Count} routine(s) traced to their VB6 lines.");
            if (gates.Green)
                _bus.State(runId, Agent, "SUCCEEDED", restructured.Count == 0
                    ? $"No part of `{unitName}` could be restructured without breaking it; the layered package equals the 1:1 code ({line})."
                    : map.Count == 0
                    ? $"No routine of `{unitName}` moved into the layers: {restructured.Count} of {parts.Count} part(s) kept a restructured file, but none traced a routine to Domain / Application / Infrastructure ({line}). Treat it as 1:1."
                    : $"`{unitName}` is restructured into a clean architecture: {restructured.Count} of {parts.Count} part(s) layered, the same claim tests pass ({line}). The 1:1 code is kept as the reference.");
            else
                _bus.State(runId, Agent, "FAILED", $"`{unitName}`'s layered package is not green even with every part back to 1:1 ({line}) — check the 1:1 package's gates first.");
        }
        catch (OperationCanceledException)
        {
            _bus.State(runId, Agent, "FAILED", "Interrupted by an API restart — run it again.");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Clean architecture stage failed for scaffold {Scaffold}", sourceId);
            _bus.State(runId, Agent, "FAILED", $"The restructure stopped: {ex.Message}");
        }
        finally
        {
            _bus.Complete(runId);
        }
    }

    private static LayeredRequest Request(CleanLayers.OwnPart part, IReadOnlyList<CleanLayers.OwnPart> parts, IReadOnlyDictionary<string, string> original,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> restructured, string className, string tests) =>
        new(className, part, parts.Count, original[part.Path],
            CleanLayers.Outline(parts.Where(p => p.Number != part.Number).Select(p => new KeyValuePair<string, string>(p.Path, original[p.Path]))),
            CleanLayers.Outline(restructured.Where(r => r.Key != part.Number)
                .SelectMany(r => r.Value.Where(f => f.Key != parts.First(p => p.Number == r.Key).Path))),
            tests);

    /// <summary>Keeps a part's answer when it has the facade; returns why not otherwise.</summary>
    private string? Take(Guid runId, CleanLayers.OwnPart part, LayeredAnswer answer, Dictionary<int, IReadOnlyDictionary<string, string>> restructured,
        Dictionary<int, string> answers, List<string> notes)
    {
        if (answer.Error is { } error) { restructured.Remove(part.Number); return error; }
        var (accepted, dropped) = CleanLayers.Accept(answer.Files, part);
        if (dropped.Count > 0)
            _bus.Log(runId, Agent, "restructuring", $"Part {part.Number}: ignored {dropped.Count} file(s) outside its own file and layer folders ({string.Join(", ", dropped.Take(4))}).");
        if (!accepted.ContainsKey(part.Path)) { restructured.Remove(part.Number); return "the answer had no facade for the part's file"; }
        restructured[part.Number] = accepted;
        answers[part.Number] = string.Join("\n\n", accepted.Select(f => $"// {f.Key}\n```csharp\n{f.Value}\n```"));
        return null;
    }

    private async Task<Gates> GateAsync(Guid runId, IServiceProvider sp, AppDbContext db, IBlobClient blob, StorageOptions storage, Scaffold source, Guid variantId,
        IReadOnlyDictionary<string, JsonObject> entries, IReadOnlyDictionary<string, string> original,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> restructured, IReadOnlyList<CleanLayers.OwnPart> parts, string className,
        bool compileOnly, CancellationToken ct)
    {
        var actor = sp.GetRequiredService<DevPersonaContext>();
        var files = CleanLayers.Compose(original, restructured, parts);
        await StoreAsync(db, blob, storage, source, variantId, entries, files, null, new { restructuredFrom = source.Id, layered = restructured.Keys.Order().ToArray() }, ct);
        _bus.Log(runId, Agent, "gates", $"Building the layered package ({restructured.Count} of {parts.Count} part(s) layered)…");
        var compile = await sp.GetRequiredService<CompileValidator>().RunAsync(variantId, actor, ct);
        _bus.Log(runId, Agent, "gates", $"Compile {compile.Status.ToLowerInvariant()}: {compile.Summary}");
        if (compileOnly || compile.Status != "PASSED") return new Gates(compile, null);
        _bus.Log(runId, Agent, "gates", "Running the 1:1 claim tests against the layered code…");
        await sp.GetRequiredService<TestPackGenerator>().GenerateAsync(variantId, actor, ct);
        var tests = await sp.GetRequiredService<TestPackValidator>().RunAsync(variantId, actor, ct);
        _bus.Log(runId, Agent, "gates", $"Tests {tests.Status.ToLowerInvariant()}: {tests.Summary}");
        return new Gates(compile, tests);
    }

    private static async Task<string> LogAsync(IBlobClient blob, ValidationRun run)
    {
        if (run.LogBlobUri is not { Length: > 0 } uri) return run.Summary ?? "";
        try { return await blob.GetTextAsync(uri, CancellationToken.None); } catch (Exception) { return run.Summary ?? ""; }
    }

    /// <summary>The layered row of a spec: one per spec, reused on a re-run (the 1:1 row is never touched).</summary>
    private static async Task<Guid> EnsureVariantAsync(AppDbContext db, Scaffold source, CancellationToken ct)
    {
        var existing = await db.Scaffolds.FirstOrDefaultAsync(s => s.SpecId == source.SpecId && s.TargetPlatform == CleanLayers.TargetStack, ct);
        if (existing is not null) return existing.Id;
        var row = new Scaffold
        {
            Id = Guid.NewGuid(),
            SpecId = source.SpecId,
            State = "SCAFFOLDING",
            TargetPlatform = CleanLayers.TargetStack,
            PackageBlobUri = source.PackageBlobUri,
            FileCount = source.FileCount,
            TotalLines = source.TotalLines,
            TodoCount = source.TodoCount,
            ContextJson = JsonSerializer.Serialize(new { restructuredFrom = source.Id }),
            GeneratedAt = DateTimeOffset.UtcNow,
        };
        db.Scaffolds.Add(row);
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    /// <summary>Writes the composed package as the layered row's manifest (files keep the 1:1 entry's metadata).</summary>
    private static async Task StoreAsync(AppDbContext db, IBlobClient blob, StorageOptions storage, Scaffold source, Guid variantId,
        IReadOnlyDictionary<string, JsonObject> entries, IReadOnlyDictionary<string, string> files, string? report, object info, CancellationToken ct)
    {
        var array = new JsonArray();
        int lines = 0, todos = 0;
        void Add(string path, string content, string language)
        {
            var entry = entries.TryGetValue(path, out var e) ? (JsonObject)e.DeepClone() : new JsonObject { ["derivedFromClaimIds"] = new JsonArray() };
            var lineCount = content.Count(c => c == '\n') + 1;
            var todoCount = System.Text.RegularExpressions.Regex.Matches(content, @"\bTODO\b").Count;
            entry["path"] = path;
            entry["content"] = content;
            entry["language"] ??= language;
            entry["lineCount"] = lineCount;
            entry["todoCount"] = todoCount;
            array.Add(entry);
            lines += lineCount;
            todos += todoCount;
        }
        foreach (var (path, content) in files.OrderBy(f => f.Key, StringComparer.Ordinal)) Add(path, content, path.EndsWith(".cs", StringComparison.Ordinal) ? "csharp" : "text");
        if (report is not null) Add("CLEAN-ARCHITECTURE.md", report, "markdown");

        var manifest = new JsonObject
        {
            ["scaffoldId"] = variantId.ToString(),
            ["specId"] = source.SpecId.ToString(),
            ["targetPlatform"] = CleanLayers.TargetStack,
            ["mode"] = "clean-architecture",
            ["cleanArchitecture"] = JsonSerializer.SerializeToNode(info),
            ["generatedAt"] = DateTimeOffset.UtcNow,
            ["files"] = array,
        };
        var uri = await blob.PutTextAsync(storage.Buckets.Scaffolds, $"{variantId}/manifest.json", manifest.ToJsonString(), "application/json", ct);
        var row = await db.Scaffolds.FirstAsync(s => s.Id == variantId, ct);
        row.PackageBlobUri = uri;
        row.State = "SCAFFOLDED";
        row.FileCount = array.Count;
        row.TotalLines = lines;
        row.TodoCount = todos;
        row.GeneratedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}
