using System.Text;
using System.Text.Json;
using Astra.Api.Auth;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Astra.Api.Runs;
using Astra.Api.Storage;
using Astra.Api.Validation;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Assembly;

/// <summary>What to assemble: the module's code units by path prefix, wave or explicit ids (none = every unit).</summary>
public sealed record AssemblyRequest(
    string? PathPrefix = null,
    Guid? WaveId = null,
    IReadOnlyList<Guid>? UnitIds = null,
    string? TargetStack = null,
    bool RequireTests = false,
    string? Name = null,
    string? OverrideReason = null,
    // W5: acceptance tests cost model calls, so they run only when asked for (the copilot's Confirm card states the cost).
    bool AcceptanceTests = false);

/// <summary>A unit the request matched but the application could not include, and why.</summary>
public sealed record ExcludedUnit(Guid UnitId, string UnitName, string SourcePath, string Reason);

/// <summary>
/// Builds one application from a module's code units: picks each unit's latest package for the target stack that
/// passed its gates, merges them with the stack's <see cref="IModuleAssembler"/>, stores the project, then builds and
/// tests it once through the gate pool; a java-spring or react-python application that builds then runs the acceptance tests written
/// from the project's requirements (<see cref="Acceptance.AcceptanceService"/>). A background run on the
/// <see cref="RunEventBus"/> (agent "migration"), so the conversation narrates it and no request waits on a build.
/// </summary>
public sealed class AssemblyService
{
    public const string Agent = "migration";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RunEventBus _bus;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<AssemblyService> _logger;
    private readonly Workflow.WorkflowGuard _guard;
    private readonly Acceptance.AcceptanceService _acceptance;

    public AssemblyService(IServiceScopeFactory scopeFactory, RunEventBus bus, IHostApplicationLifetime lifetime, ILogger<AssemblyService> logger,
        Workflow.WorkflowGuard guard, Acceptance.AcceptanceService acceptance)
    {
        _guard = guard;
        _acceptance = acceptance;
        _scopeFactory = scopeFactory;
        _bus = bus;
        _lifetime = lifetime;
        _logger = logger;
    }

    /// <summary>A name for a module from its request: the path's last folder, the wave name, or the project.</summary>
    public static string DefaultName(AssemblyRequest r, string corpusName, string? waveName) =>
        r.Name is { Length: > 0 } n ? n.Trim()
        : r.PathPrefix is { Length: > 0 } p ? $"{corpusName} — {p.TrimEnd('/').Split('/').Last()}"
        : waveName is { Length: > 0 } w ? $"{corpusName} — {w}"
        : corpusName;

    /// <summary>Creates the assembly row and starts the run; the run id is the assembly id.</summary>
    public async Task<ModuleAssembly> StartAsync(AppDbContext db, Corpus corpus, AssemblyRequest request, Persona persona, string displayName, CancellationToken ct)
    {
        // The guided workflow: refused (WorkflowRefusedException → 409 / tool failure) when out of order on an enforced project.
        var verdict = await _guard.CheckAsync(corpus.Id, new Workflow.GuardRequest(Workflow.WorkflowAction.StartAssembly,
            request.UnitIds, request.WaveId, PathPrefix: request.PathPrefix, OverrideReason: request.OverrideReason),
            new Auth.DevPersonaContext { Persona = persona, DisplayName = displayName, IsBypass = false }, ct);
        if (verdict.Blocks) throw new Workflow.WorkflowRefusedException(verdict);

        var target = (request.TargetStack ?? "java-spring").Trim().ToLowerInvariant();
        string? waveName = null;
        if (request.WaveId is { } wid)
            waveName = await db.MigrationWaves.AsNoTracking().Where(w => w.Id == wid).Select(w => w.Name).FirstOrDefaultAsync(ct);
        var row = new ModuleAssembly
        {
            Id = Guid.NewGuid(),
            CorpusId = corpus.Id,
            SourceVersionId = corpus.LatestVersionId,
            Name = DefaultName(request, corpus.Name, waveName),
            TargetStack = target,
            State = "RUNNING",
            SelectionJson = JsonSerializer.Serialize(new { request.PathPrefix, request.WaveId, request.UnitIds, request.RequireTests, request.AcceptanceTests }, Json),
            Summary = "Starting…",
            CreatedBy = displayName,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.ModuleAssemblies.Add(row);
        await db.SaveChangesAsync(ct);
        _bus.State(row.Id, Agent, "RUNNING", $"Assembling {row.Name} into one {target} application…");
        _ = Task.Run(() => RunAsync(row.Id, request with { TargetStack = target }, persona, displayName));
        return row;
    }

    private async Task RunAsync(Guid id, AssemblyRequest request, Persona persona, string displayName)
    {
        var ct = _lifetime.ApplicationStopping;
        using var scope = _scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        var actor = sp.GetRequiredService<DevPersonaContext>();
        actor.Persona = persona;
        actor.DisplayName = displayName;
        var db = sp.GetRequiredService<AppDbContext>();
        var row = await db.ModuleAssemblies.FirstAsync(a => a.Id == id, ct);
        try
        {
            var assembler = ModuleAssemblers.For(row.TargetStack);
            if (assembler is null)
            {
                await FinishAsync(db, row, "FAILED", $"{row.TargetStack} code cannot be assembled yet (supported: {string.Join(", ", ModuleAssemblers.Supported)}).", ct);
                return;
            }

            // ── select ──
            _bus.Publish(id, Agent, "select", "stage", null, "Choosing each code unit's latest checked package…");
            var (included, excluded) = await SelectAsync(db, sp.GetRequiredService<IBlobClient>(), row, request, ct);
            row.UnitCount = included.Count;
            row.ExcludedCount = excluded.Count;
            if (included.Count == 0)
            {
                row.ReportJson = JsonSerializer.Serialize(new { excluded }, Json);
                var why = excluded.Count == 0 ? "no code units matched" : $"none of the {excluded.Count} matching code units has a {(request.RequireTests ? "package whose tests pass" : "package that compiles")}";
                await FinishAsync(db, row, "FAILED", $"Nothing to assemble: {why}.", ct);
                return;
            }
            _bus.Log(id, Agent, "select", $"{included.Count} code unit(s) included, {excluded.Count} left out.");

            // ── assemble ──
            _bus.Publish(id, Agent, "assemble", "stage", null, $"Merging {included.Count} packages into one project…");
            // Entry units — those nothing else in the project calls — are what an assembler with a user interface gives a screen.
            IReadOnlySet<Guid>? entries = null;
            try
            {
                var graph = await sp.GetRequiredService<Astra.Api.Llm.Dependency.DependencyGraphBuilder>().BuildAsync(row.CorpusId, ct);
                if (graph is not null)
                {
                    var ids = included.Select(u => u.UnitId).ToHashSet();
                    entries = graph.Nodes.Where(n => n.IsRoot && ids.Contains(n.Id)).Select(n => n.Id).ToHashSet();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Assembly {Id}: call graph unavailable; every unit counts as an entry", id);
            }
            var module = assembler.Assemble(included, new AssemblyOptions(row.Name, EntryUnits: entries));
            row.FileCount = module.Files.Count;
            row.ReportJson = JsonSerializer.Serialize(new { report = module.Report, excluded }, Json);
            var blob = sp.GetRequiredService<IBlobClient>();
            var storage = sp.GetRequiredService<StorageOptions>();
            var manifest = JsonSerializer.Serialize(new
            {
                assemblyId = row.Id,
                name = row.Name,
                targetStack = row.TargetStack,
                files = module.Files.Select(f => new { path = f.Key, content = f.Value }),
            }, Json);
            row.PackageBlobUri = await blob.PutTextAsync(storage.Buckets.Scaffolds, $"assemblies/{row.Id:N}/package.json", manifest, "application/json", ct);
            row.Summary = $"Assembled {included.Count} code units into {module.Files.Count} files; building…";
            await db.SaveChangesAsync(ct);
            _bus.Log(id, Agent, "assemble",
                $"{module.Report.Shared.Count} item(s) held once, {module.Report.Conflicts.Count} disagreement(s) recorded.");

            // ── compile + test, one gate slot ──
            if (string.Equals(row.TargetStack, Astra.Api.Llm.FaithfulConversion.Stack, StringComparison.OrdinalIgnoreCase))
                await DotnetGateAsync(db, sp.GetRequiredService<IAssemblyReconciler>(), blob, storage, row, module, ct);
            else if (string.Equals(row.TargetStack, CompileValidator.ReactPythonStack, StringComparison.OrdinalIgnoreCase))
                await ReactPythonGateAsync(db, sp, blob, storage, row, module, request.AcceptanceTests, ct);
            else
                await GateAsync(db, sp, blob, storage, row, module, request.AcceptanceTests, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            row.State = "ERRORED";
            row.Summary = "Stopped: the API restarted while this assembly ran. Start it again.";
            if (Acceptance.AcceptanceRules.ReadReport(row.AcceptanceJson) is { Status: Acceptance.AcceptanceStatus.Running } running)
                row.AcceptanceJson = Acceptance.AcceptanceRules.Serialize(
                    Acceptance.AcceptanceService.Errored(running.RunId, "Stopped: the API restarted while the acceptance tests ran. Run them again."));
            row.CompletedAt = DateTimeOffset.UtcNow;
            try { await db.SaveChangesAsync(CancellationToken.None); } catch { /* best effort */ }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Assembly {Id} failed", id);
            await FinishAsync(db, row, "ERRORED", $"The assembly could not run: {ex.Message}", CancellationToken.None);
        }
    }

    private async Task<(List<UnitPackage> Included, List<ExcludedUnit> Excluded)> SelectAsync(
        AppDbContext db, IBlobClient blob, ModuleAssembly row, AssemblyRequest request, CancellationToken ct)
    {
        var q = db.Subroutines.AsNoTracking().Where(s => s.SourceFile!.SourceVersion!.CorpusId == row.CorpusId);
        var ids = request.UnitIds?.ToList() ?? new List<Guid>();
        if (request.WaveId is { } wid)
        {
            var planned = await db.MigrationWaves.AsNoTracking().Where(w => w.Id == wid).Select(w => w.PlannedRoutineIdsJson).FirstOrDefaultAsync(ct);
            if (planned is not null)
                try { ids.AddRange(JsonSerializer.Deserialize<List<Guid>>(planned) ?? new()); } catch (JsonException) { }
        }
        if (ids.Count > 0) q = q.Where(s => ids.Contains(s.Id));
        else if (row.SourceVersionId is { } vid) q = q.Where(s => s.SourceFile!.SourceVersionId == vid);
        if (request.PathPrefix is { Length: > 0 } prefix)
        {
            var p = prefix.Replace('\\', '/').Trim().TrimStart('/');
            if (p.Contains('/'))
                q = q.Where(s => s.SourceFile!.RelativePath.StartsWith(p));
            else
            {
                // A bare module name ("societe") means that folder wherever it sits: societe/… or htdocs/societe/….
                var folder = p + "/";
                var inner = "/" + p + "/";
                q = q.Where(s => s.SourceFile!.RelativePath.StartsWith(folder) || s.SourceFile!.RelativePath.Contains(inner));
            }
        }
        var units = await q.OrderBy(s => s.SourceFile!.RelativePath).ThenBy(s => s.LineStart)
            .Select(s => new { s.Id, s.Name, Path = s.SourceFile!.RelativePath }).ToListAsync(ct);

        var unitIds = units.Select(u => u.Id).ToList();
        var scaffolds = await db.Scaffolds.AsNoTracking()
            .Where(s => s.TargetPlatform == row.TargetStack && unitIds.Contains(s.Spec!.SubroutineId))
            .Select(s => new { s.Id, s.Spec!.SubroutineId, s.GeneratedAt })
            .ToListAsync(ct);
        var latest = scaffolds.GroupBy(s => s.SubroutineId).ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.GeneratedAt).First().Id);
        var generatedAt = scaffolds.ToDictionary(s => s.Id, s => s.GeneratedAt);
        var scaffoldIds = latest.Values.ToList();
        var runs = await db.ValidationRuns.AsNoTracking()
            .Where(v => scaffoldIds.Contains(v.ScaffoldId) && (v.Stage == "COMPILE" || v.Stage == "TEST_PACK"))
            .Select(v => new { v.ScaffoldId, v.Stage, v.Status, v.StartedAt })
            .ToListAsync(ct);
        var gate = runs.GroupBy(v => (v.ScaffoldId, v.Stage)).ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.StartedAt).First().Status);

        var included = new List<UnitPackage>();
        var excluded = new List<ExcludedUnit>();
        foreach (var u in units)
        {
            if (!latest.TryGetValue(u.Id, out var sid)) { excluded.Add(new(u.Id, u.Name, u.Path, $"no {row.TargetStack} code generated yet")); continue; }
            var compile = gate.GetValueOrDefault((sid, "COMPILE"));
            var tests = gate.GetValueOrDefault((sid, "TEST_PACK"));
            if (compile != "PASSED") { excluded.Add(new(u.Id, u.Name, u.Path, compile is null ? "its code has not been compiled yet" : $"its code does not compile (latest compile: {compile.ToLowerInvariant()})")); continue; }
            if (request.RequireTests && tests != "PASSED") { excluded.Add(new(u.Id, u.Name, u.Path, tests is null ? "its test pack has not run yet" : $"its tests do not pass (latest test pack: {tests.ToLowerInvariant()})")); continue; }
            var files = await RepairHints.ReadPackageAsync(db, blob, sid, ct);
            if (files.Count == 0) { excluded.Add(new(u.Id, u.Name, u.Path, "its package could not be read")); continue; }
            included.Add(new UnitPackage(u.Id, u.Name, u.Path, sid, files, generatedAt.GetValueOrDefault(sid)));
        }
        // A 1:1 package is the routine's whole source file: every routine of a file already included comes with it,
        // whatever its own (older) package's gates said, so it is not "left out".
        if (Llm.FaithfulConversion.IsFaithful(row.TargetStack))
        {
            var covered = included.Select(i => i.SourcePath).ToHashSet(StringComparer.Ordinal);
            excluded = excluded.Where(e => !covered.Contains(e.SourcePath)).ToList();
        }
        return (included, excluded);
    }

    private async Task GateAsync(AppDbContext db, IServiceProvider sp, IBlobClient blob, StorageOptions storage, ModuleAssembly row, AssembledModule module,
        bool acceptanceTests, CancellationToken ct)
    {
        var maven = sp.GetRequiredService<MavenClient>();
        _bus.Publish(row.Id, Agent, "compile", "stage", null, "Waiting for a build slot…");
        using var slot = await GateExecutorPool.Shared.AcquireAsync(ct, ahead =>
        {
            _bus.Log(row.Id, Agent, "compile", $"Waiting for a build slot ({ahead} queued).");
            return Task.CompletedTask;
        });
        if (!await maven.PingAsync(ct))
        {
            row.CompileStatus = "ERRORED";
            await FinishAsync(db, row, "ERRORED", "Assembled, but the Java build service is unreachable, so it was not built or tested. Download it, or try again later.", ct);
            return;
        }
        _bus.Publish(row.Id, Agent, "compile", "stage", null, "Building the assembled application…");
        var sources = module.Files.Where(f => !f.Key.StartsWith("units/", StringComparison.Ordinal) && f.Key != "ASSEMBLY.md")
            .Select(f => new MavenClient.JavaSource(f.Key, f.Value)).ToList();
        var compile = await maven.CompileAsync(new MavenClient.CompileRequest(sources), ct);
        slot.Dispose();   // tests take a slot per batch below, so a long module does not hold other gates for its whole run

        var log = new StringBuilder();
        log.AppendLine("=== mvn compile ===").AppendLine(compile.Log)
            .AppendLine($"=== compile exit {compile.ExitCode} · {compile.ErrorCount} error(s) · {compile.DurationMs} ms ===");
        row.CompileStatus = compile.ExitCode == 0 ? "PASSED" : "FAILED";
        if (row.CompileStatus == "FAILED")
        {
            row.GateLogBlobUri = await blob.PutTextAsync(storage.Buckets.Scaffolds, $"assemblies/{row.Id:N}/gate.log", log.ToString(), "text/plain", ct);
            await FinishAsync(db, row, "FAILED", $"Assembled {row.UnitCount} code units, but the application does not build ({compile.ErrorCount} compile error(s)). The log says where.", ct);
            return;
        }

        // Tests run a few units at a time: one request per batch stays well inside the build service's request limit
        // (App Service cuts a request at ~230 s), however many units the module has. Each unit's tests start only that
        // unit (see JavaSpringAssembler's UnitTestApplication), so batching changes nothing about what they test.
        var batches = TestBatches(module.Report.Units.Select(u => u.Package).ToList(), UnitsPerTestBatch);
        int total = 0, failed = 0, timedOutBatches = 0, done = 0;
        var failingBatches = new List<string>();
        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();
            _bus.Progress(row.Id, Agent, "test", done, module.Report.Units.Count, failingBatches.Count);
            _bus.Log(row.Id, Agent, "test", $"Testing code units {done + 1}–{done + batch.Count} of {module.Report.Units.Count}…");
            using var testSlot = await GateExecutorPool.Shared.AcquireAsync(ct, _ => Task.CompletedTask);
            var args = new List<string>
            {
                "-Dtest=" + string.Join(",", batch.Select(p => p.Replace('.', '/') + "/**/*")),
                "-Dsurefire.failIfNoSpecifiedTests=false", "-DfailIfNoTests=false",
            };
            var t = await maven.TestAsync(new MavenClient.TestRequest(compile.ArtifactId, args, TimeoutMs: BatchTimeoutMs), ct);
            total += t.Tests;
            failed += t.Failures + t.Errors;
            if (t.TimedOut) timedOutBatches++;
            if (t.TimedOut || t.Failures + t.Errors > 0 || (t.ExitCode != 0 && t.Tests == 0))
                failingBatches.Add(string.Join(", ", batch.Select(p => p[(p.LastIndexOf('.') + 1)..])));
            log.AppendLine().AppendLine($"=== mvn test · units {done + 1}–{done + batch.Count}: {string.Join(", ", batch)} ===")
                .AppendLine(Tail(t.Stdout, 60_000));
            if (!string.IsNullOrWhiteSpace(t.Stderr)) log.AppendLine("--- stderr ---").AppendLine(Tail(t.Stderr, 10_000));
            log.AppendLine($"=== batch: {t.Tests} test(s), {t.Failures} failure(s), {t.Errors} error(s) · exit {t.ExitCode} · {t.DurationMs} ms{(t.TimedOut ? " · timed out" : "")} ===");
            done += batch.Count;
            row.TestsTotal = total;
            row.TestsFailed = failed;
            await db.SaveChangesAsync(ct);
        }
        log.AppendLine().AppendLine($"=== all batches: {total} test(s), {failed} failing; batches with failures: {(failingBatches.Count == 0 ? "none" : string.Join(" | ", failingBatches))} ===");
        row.GateLogBlobUri = await blob.PutTextAsync(storage.Buckets.Scaffolds, $"assemblies/{row.Id:N}/gate.log", log.ToString(), "text/plain", ct);

        _bus.Publish(row.Id, Agent, "test", "stage", null, "Tests ran.");
        row.TestStatus = timedOutBatches > 0 ? "ERRORED" : failed == 0 && failingBatches.Count == 0 ? "PASSED" : "FAILED";
        await db.SaveChangesAsync(ct);

        // W5: the requirements' acceptance tests, built apart from the units' tests; their result is recorded beside the
        // build and test result, never mixed into it.
        var acceptance = acceptanceTests ? await AcceptanceAsync(db, sp, row, module, ct) : null;
        var also = acceptance is null ? "" : " " + acceptance;

        if (row.TestStatus == "PASSED")
            await FinishAsync(db, row, "PASSED", $"One application from {row.UnitCount} code units: it builds and all {total} tests pass.{also}", ct);
        else if (timedOutBatches > 0)
            await FinishAsync(db, row, "FAILED", $"The application builds; {failed} of {total} tests fail and {timedOutBatches} batch(es) of units did not finish in time. The log names them.{also}", ct);
        else
            await FinishAsync(db, row, "FAILED", $"The application builds; {failed} of {total} tests fail together that passed unit by unit. The log names them.{also}", ct);
    }

    /// <summary>
    /// The acceptance tests of the assembled application; the sentence the assembly's summary carries about them (null
    /// when the project has no requirements to test against).
    /// </summary>
    private async Task<string?> AcceptanceAsync(AppDbContext db, IServiceProvider sp, ModuleAssembly row, AssembledModule module, CancellationToken ct)
    {
        var app = new Acceptance.AcceptanceApp(row.Name, module.Report.BasePackage, module.Report.ApplicationClass, module.Files,
            module.Report.Units.Select(u => new Acceptance.AcceptanceUnit(u.UnitId, u.UnitName, u.SourcePath, u.Package)).ToList(), row.TargetStack);
        try
        {
            var report = await _acceptance.VerifyAsync(db, sp, row, app, row.Id, row.Id, Agent, regenerate: false, ct);
            return report.Status == Acceptance.AcceptanceStatus.NoRequirements ? null : report.Summary;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Acceptance tests of assembly {Id} failed to run", row.Id);
            var why = $"Acceptance tests did not run: {ex.Message}";
            row.AcceptanceJson = Acceptance.AcceptanceRules.Serialize(Acceptance.AcceptanceService.Errored(row.Id, why));
            return why;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex DotnetSummary = new(
        @"(?<verdict>Passed|Failed)!\s*-\s*Failed:\s*(?<failed>\d+),\s*Passed:\s*(?<passed>\d+),\s*Skipped:\s*(?<skipped>\d+),\s*Total:\s*(?<total>\d+)",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    // `dotnet test` at normal verbosity ends each test run with a block instead: "Total tests: 101", "Passed: 86",
    // "Failed: 0", "Skipped: 15" (a count it has none of is left out).
    private static readonly System.Text.RegularExpressions.Regex DotnetBlock = new(
        @"^\s*Total tests:\s*(?<total>\d+)\s*$(?<rest>(?:\r?\n\s*(?:Passed|Failed|Skipped):\s*\d+\s*$)*)",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.Multiline);

    /// <summary>Total, failed and skipped tests over every test run in a <c>dotnet test</c> log, in either summary format.</summary>
    public static (int Total, int Failed, int Skipped) DotnetTestCounts(string log)
    {
        int total = 0, failed = 0, skipped = 0;
        var oneLine = DotnetSummary.Matches(log);
        if (oneLine.Count > 0)
        {
            foreach (System.Text.RegularExpressions.Match m in oneLine)
            {
                total += int.Parse(m.Groups["total"].Value);
                failed += int.Parse(m.Groups["failed"].Value);
                skipped += int.Parse(m.Groups["skipped"].Value);
            }
            return (total, failed, skipped);
        }
        foreach (System.Text.RegularExpressions.Match m in DotnetBlock.Matches(log))
        {
            total += int.Parse(m.Groups["total"].Value);
            var rest = m.Groups["rest"].Value;
            int Count(string label) => System.Text.RegularExpressions.Regex.Match(rest, label + @":\s*(\d+)") is { Success: true } c ? int.Parse(c.Groups[1].Value) : 0;
            failed += Count("Failed");
            skipped += Count("Skipped");
        }
        return (total, failed, skipped);
    }

    /// <summary>
    /// The .NET gate for an assembled application: `dotnet build` of the application, then `dotnet test` of every unit's
    /// tests together, in this container (the .NET SDK is in the API image), holding one gate slot for both.
    /// </summary>
    private const int ReconcileRounds = 3;

    /// <summary>
    /// Up to <see cref="ReconcileRounds"/> rounds: the files the build errors are in (application code and stubs, never
    /// the runtime or tests) each go to the reconciler with their errors and the declarations those name; the edits that
    /// check out are applied and the application is rebuilt. A round that does not lower the error count is undone and
    /// ends reconciling. Returns the files, the last build log and exit code, and how many edits were kept; the kept
    /// edits are listed in ASSEMBLY.md.
    /// </summary>
    private async Task<(IReadOnlyDictionary<string, string> Files, string Log, int Exit, int Applied)> ReconcileAsync(AppDbContext db,
        IAssemblyReconciler reconciler, ModuleAssembly row, IReadOnlyDictionary<string, string> original, string dir, string buildLog,
        StringBuilder log, CancellationToken ct)
    {
        var files = new Dictionary<string, string>(original, StringComparer.Ordinal);
        var applied = new List<(int Round, ReconcileEdit Edit)>();
        var notes = new List<string>();
        var exit = 1;
        var errorsBefore = Llm.CleanArchitecture.CleanLayers.Errors(buildLog, files.Keys).Count;
        var current = errorsBefore;
        for (var round = 1; round <= ReconcileRounds; round++)
        {
            var errors = Llm.CleanArchitecture.CleanLayers.Errors(buildLog, files.Keys)
                .Where(e => AssemblyReconcile.Editable(e.Path) && files.ContainsKey(e.Path)).ToList();
            if (errors.Count == 0) break;
            var byFile = errors.GroupBy(e => e.Path, StringComparer.Ordinal).ToList();
            _bus.Publish(row.Id, Agent, "reconcile", "stage", null,
                $"Round {round}: adapting {byFile.Count} file(s) with {errors.Count} error(s) to the real conversions of the units they call…");
            using var gate = new SemaphoreSlim(4);
            var snapshot = files;
            var answers = await Task.WhenAll(byFile.Select(async g =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var names = AssemblyReconcile.NamesIn(g, snapshot);
                    return await reconciler.ReconcileAsync(new ReconcileRequest(g.Key, snapshot[g.Key], g.ToList(),
                        AssemblyReconcile.Declarations(snapshot, names)), ct);
                }
                finally { gate.Release(); }
            }));
            foreach (var a in answers)
            {
                if (a.Call is { } call) db.LlmCalls.Add(call);
                if (a.Error is { } err) notes.Add($"round {round}: a reconcile call failed: {err}");
            }
            await db.SaveChangesAsync(ct);
            var (next, outcomes) = AssemblyReconcile.Apply(files, answers.SelectMany(a => a.Edits));
            var kept = outcomes.Where(o => o.Rejected is null).Select(o => o.Edit).ToList();
            var rejected = outcomes.Count - kept.Count;
            _bus.Log(row.Id, Agent, "reconcile", $"Round {round}: {kept.Count} edit(s) applied{(rejected > 0 ? $", {rejected} rejected (they did not match the file)" : "")}.");
            if (kept.Count == 0) break;

            foreach (var path in kept.Select(k => k.Path).Distinct()) await File.WriteAllTextAsync(Path.Combine(dir, path), next[path], ct);
            var (newExit, newLog) = await Astra.Api.Validation.CompileValidator.RunDotnetBuildAsync(dir, ct);
            var after = newExit == 0 ? 0 : Llm.CleanArchitecture.CleanLayers.Errors(newLog, next.Keys).Count;
            log.AppendLine($"── reconcile round {round}: {kept.Count} edit(s), {current} → {after} error(s) ──");
            log.AppendLine(Tail(newLog, 60_000));
            if (newExit != 0 && after >= current)
            {
                // Not better: undo this round and stop.
                foreach (var path in kept.Select(k => k.Path).Distinct()) await File.WriteAllTextAsync(Path.Combine(dir, path), files[path], ct);
                notes.Add($"round {round}: {kept.Count} edit(s) were undone ({current} → {after} errors, not fewer).");
                _bus.Log(row.Id, Agent, "reconcile", $"Round {round} did not reduce the errors ({current} → {after}); undone.");
                break;
            }
            files = next;
            applied.AddRange(kept.Select(k => (round, k)));
            buildLog = newLog;
            exit = newExit;
            current = after;
            _bus.Log(row.Id, Agent, "reconcile", newExit == 0 ? "The application builds." : $"{after} error(s) left.");
            if (newExit == 0) break;
        }
        if (applied.Count == 0) return (original, buildLog, exit, 0);
        if (files.TryGetValue("ASSEMBLY.md", out var md))
            files["ASSEMBLY.md"] = md.TrimEnd() + "\n" + AssemblyReconcile.Describe(applied, errorsBefore, current, notes);
        return (files, buildLog, exit, applied.Count);
    }

    private static async Task<string> StorePackageAsync(IBlobClient blob, StorageOptions storage, ModuleAssembly row,
        IReadOnlyDictionary<string, string> files, CancellationToken ct)
    {
        var manifest = JsonSerializer.Serialize(new
        {
            assemblyId = row.Id,
            name = row.Name,
            targetStack = row.TargetStack,
            files = files.Select(f => new { path = f.Key, content = f.Value }),
        }, Json);
        return await blob.PutTextAsync(storage.Buckets.Scaffolds, $"assemblies/{row.Id:N}/package.json", manifest, "application/json", ct);
    }

    private async Task DotnetGateAsync(AppDbContext db, IAssemblyReconciler reconciler, IBlobClient blob, StorageOptions storage,
        ModuleAssembly row, AssembledModule module, CancellationToken ct)
    {
        _bus.Publish(row.Id, Agent, "compile", "stage", null, "Waiting for a build slot…");
        using var slot = await GateExecutorPool.Shared.AcquireAsync(ct, ahead =>
        {
            _bus.Log(row.Id, Agent, "compile", $"Waiting for a build slot ({ahead} queued).");
            return Task.CompletedTask;
        });
        var dir = Path.Combine(Path.GetTempPath(), $"astra-assembly-{row.Id:N}");
        var log = new StringBuilder();
        try
        {
            foreach (var (path, content) in module.Files)
            {
                var abs = Path.Combine(dir, path);
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                await File.WriteAllTextAsync(abs, content, ct);
            }
            _bus.Publish(row.Id, Agent, "compile", "stage", null, "Building the assembled application…");
            var (buildExit, buildLog) = await Astra.Api.Validation.CompileValidator.RunDotnetBuildAsync(dir, ct);
            log.AppendLine(Tail(buildLog, 120_000));

            // ── reconcile: units were converted against stubs of each other; adapt call sites to the real conversions ──
            var reconciled = 0;
            if (buildExit != 0)
            {
                var (files, rebuilt, exit, applied) = await ReconcileAsync(db, reconciler, row, module.Files, dir, buildLog, log, ct);
                if (applied > 0)
                {
                    reconciled = applied;
                    buildExit = exit;
                    buildLog = rebuilt;
                    row.PackageBlobUri = await StorePackageAsync(blob, storage, row, files, ct);
                    row.FileCount = files.Count;
                }
            }

            row.CompileStatus = buildExit == 0 ? "PASSED" : "FAILED";
            var reconciledNote = reconciled > 0 ? $" after {reconciled} call site(s) were adapted to the real conversions (ASSEMBLY.md lists them)" : "";
            if (buildExit != 0)
            {
                var errors = System.Text.RegularExpressions.Regex.Matches(buildLog, @": error [A-Z]+\d+").Count;
                row.GateLogBlobUri = await blob.PutTextAsync(storage.Buckets.Scaffolds, $"assemblies/{row.Id:N}/gate.log", log.ToString(), "text/plain", ct);
                await FinishAsync(db, row, "FAILED", $"Assembled {row.UnitCount} code units, but the application does not build ({errors} compile error line(s){reconciledNote}). The log says where.", ct);
                return;
            }
            if (!Directory.Exists(Path.Combine(dir, "tests")))
            {
                row.TestStatus = "PASSED";
                row.GateLogBlobUri = await blob.PutTextAsync(storage.Buckets.Scaffolds, $"assemblies/{row.Id:N}/gate.log", log.ToString(), "text/plain", ct);
                await FinishAsync(db, row, "PASSED", $"One application from {row.UnitCount} code units: it builds (no tests were carried).", ct);
                return;
            }
            _bus.Publish(row.Id, Agent, "test", "stage", null, "Running every unit's tests together…");
            var (testExit, testLog) = await Astra.Api.Validation.TestPackValidator.RunDotnetTestAsync(dir, ct);
            log.AppendLine(Tail(testLog, 200_000));
            var (total, failed, skipped) = DotnetTestCounts(testLog);
            row.TestsTotal = total;
            row.TestsFailed = failed;
            row.GateLogBlobUri = await blob.PutTextAsync(storage.Buckets.Scaffolds, $"assemblies/{row.Id:N}/gate.log", log.ToString(), "text/plain", ct);
            row.TestStatus = total == 0 && testExit != 0 ? "ERRORED" : failed == 0 && testExit == 0 ? "PASSED" : "FAILED";
            var skippedNote = skipped > 0 ? $" ({skipped} skipped: they need code whose source is not in the project)" : "";
            if (row.TestStatus == "PASSED")
                await FinishAsync(db, row, "PASSED", $"One application from {row.UnitCount} code units: it builds{reconciledNote} and all {total - skipped} runnable tests pass{skippedNote}.", ct);
            else if (row.TestStatus == "ERRORED")
                await FinishAsync(db, row, "FAILED", "The application builds, but its tests did not run (the tests project does not build). The log says why.", ct);
            else
                await FinishAsync(db, row, "FAILED", $"The application builds; {failed} of {total} tests fail together{skippedNote}. The log names them.", ct);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The React + Python gate for an assembled application, in this container (like the per-unit gates): the back end
    /// gets a virtual environment, an import of every module and one pytest run over every unit's tests; the front end
    /// `npm install` + build, then jest. One gate slot for the whole run.
    /// </summary>
    private async Task ReactPythonGateAsync(AppDbContext db, IServiceProvider sp, IBlobClient blob, StorageOptions storage, ModuleAssembly row,
        AssembledModule module, bool acceptanceTests, CancellationToken ct)
    {
        _bus.Publish(row.Id, Agent, "compile", "stage", null, "Waiting for a build slot…");
        using var slot = await GateExecutorPool.Shared.AcquireAsync(ct, ahead =>
        {
            _bus.Log(row.Id, Agent, "compile", $"Waiting for a build slot ({ahead} queued).");
            return Task.CompletedTask;
        });
        var dir = Path.Combine(Path.GetTempPath(), $"astra-assembly-{row.Id:N}");
        var log = new StringBuilder();
        try
        {
            foreach (var (path, content) in module.Files)
            {
                var abs = Path.Combine(dir, path);
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                await File.WriteAllTextAsync(abs, content, ct);
            }
            var backend = Path.Combine(dir, "backend");
            var frontend = Path.Combine(dir, "frontend");
            _bus.Publish(row.Id, Agent, "compile", "stage", null, "Building the assembled application (back end, then front end)…");
            var (pyExit, pyLog) = await PythonRunner.CompileAsync(backend, ct);
            log.AppendLine("=== backend: pip install + compileall + import every module ===").AppendLine(Tail(pyLog, 80_000));
            var (npmExit, npmLog) = Directory.Exists(frontend) ? await CompileValidator.RunNpmBuildAsync(frontend, ct) : (0, "no front end\n");
            log.AppendLine("=== frontend: npm install + build ===").AppendLine(Tail(npmLog, 60_000));
            row.CompileStatus = pyExit == 0 && npmExit == 0 ? "PASSED" : "FAILED";
            if (row.CompileStatus == "FAILED")
            {
                row.GateLogBlobUri = await blob.PutTextAsync(storage.Buckets.Scaffolds, $"assemblies/{row.Id:N}/gate.log", log.ToString(), "text/plain", ct);
                await FinishAsync(db, row, "FAILED", $"Assembled {row.UnitCount} code units, but the application does not build ({(pyExit != 0 ? "back end" : "")}{(pyExit != 0 && npmExit != 0 ? " and " : "")}{(npmExit != 0 ? "front end" : "")}). The log says where.", ct);
                return;
            }
            _bus.Publish(row.Id, Agent, "test", "stage", null, "Running every unit's tests together…");
            var (testExit, testLog) = await PythonRunner.TestAsync(backend, ct);
            log.AppendLine("=== backend: pytest over every unit ===").AppendLine(Tail(testLog, 120_000));
            var py = PythonRunner.ParseSummary(testLog) ?? (0, 0, 0, 0);
            var (jestExit, jestLog) = Directory.Exists(frontend) ? await TestPackValidator.RunNpmTestAsync(frontend, ct) : (0, "");
            log.AppendLine("=== frontend: jest ===").AppendLine(Tail(jestLog, 60_000));
            var jest = System.Text.RegularExpressions.Regex.Match(jestLog, @"Tests:\s+(?:(?<f>\d+) failed, )?(?:(?<s>\d+) skipped, )?(?:(?<p>\d+) passed, )?(?<t>\d+) total");
            int jt = jest.Success ? int.Parse(jest.Groups["t"].Value) : 0, jf = jest.Success && jest.Groups["f"].Success ? int.Parse(jest.Groups["f"].Value) : 0;
            row.TestsTotal = py.Total + jt;
            row.TestsFailed = py.Failed + jf;
            row.GateLogBlobUri = await blob.PutTextAsync(storage.Buckets.Scaffolds, $"assemblies/{row.Id:N}/gate.log", log.ToString(), "text/plain", ct);
            var ran = py.Total + jt > 0;
            row.TestStatus = !ran ? "ERRORED" : testExit == 0 && jestExit == 0 && row.TestsFailed == 0 ? "PASSED" : "FAILED";
            await db.SaveChangesAsync(ct);

            // W5: the requirements' acceptance tests, in a directory and virtual environment of their own (they take their
            // own gate slots); their result is recorded beside the build and test result, never mixed into it.
            slot.Dispose();
            var acceptance = acceptanceTests ? await AcceptanceAsync(db, sp, row, module, ct) : null;
            var also = acceptance is null ? "" : " " + acceptance;

            if (row.TestStatus == "PASSED")
                await FinishAsync(db, row, "PASSED", $"One application from {row.UnitCount} code units: it builds and all {row.TestsTotal} tests pass ({py.Total} back end, {jt} front end).{also}", ct);
            else if (row.TestStatus == "ERRORED")
                await FinishAsync(db, row, "FAILED", $"The application builds, but its tests did not run. The log says why.{also}", ct);
            else
                await FinishAsync(db, row, "FAILED", $"The application builds; {row.TestsFailed} of {row.TestsTotal} tests fail together. The log names them.{also}", ct);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Units tested per request: small enough that a batch of Spring contexts finishes well inside the limit.</summary>
    public const int UnitsPerTestBatch = 6;
    private const int BatchTimeoutMs = 200_000;

    /// <summary>The units' packages in batches of <paramref name="size"/>, in order.</summary>
    public static List<List<string>> TestBatches(IReadOnlyList<string> packages, int size) =>
        packages.Select((p, i) => (p, i)).GroupBy(x => x.i / Math.Max(1, size)).Select(g => g.Select(x => x.p).ToList()).ToList();

    private static string Tail(string s, int max) => s.Length <= max ? s : "…" + s[^max..];

    private async Task FinishAsync(AppDbContext db, ModuleAssembly row, string state, string summary, CancellationToken ct)
    {
        row.State = state;
        row.Summary = summary.Length <= MaxSummary ? summary : summary[..(MaxSummary - 1)] + "…";
        row.CompletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        _bus.State(row.Id, Agent, state == "PASSED" ? "SUCCEEDED" : "FAILED", row.Summary);
    }

    /// <summary>The summary column's length.</summary>
    private const int MaxSummary = 1024;

    /// <summary>
    /// The acceptance run as the model reads it: the counts, the requirements that do not pass (with a short reason) and
    /// the ones not covered — not every test case, which the card shows.
    /// </summary>
    public static object? AcceptanceDigest(Acceptance.AcceptanceReport? r) => r is null ? null : new
    {
        status = r.Status,
        summary = r.Summary,
        counts = r.Counts,
        notPassing = r.Results
            .Where(x => x.Status is not (Acceptance.RequirementStatus.Passed or Acceptance.RequirementStatus.NotCovered))
            .Take(25).Select(x => new { x.Ref, x.Status, x.Title, detail = x.Detail.Length <= 200 ? x.Detail : x.Detail[..200] + "…", x.Units }),
        notCovered = r.Results.Where(x => x.Status == Acceptance.RequirementStatus.NotCovered).Take(40).Select(x => x.Ref),
        costUsd = r.CostUsd,
        calls = r.Calls,
    };

    /// <summary>The assembly as the API and the card show it.</summary>
    public static object Shape(ModuleAssembly a) => Build(a, forModel: false);

    /// <summary>The assembly as the model reads it: the same, with the acceptance results digested.</summary>
    public static object ModelShape(ModuleAssembly a) => Build(a, forModel: true);

    private static object Build(ModuleAssembly a, bool forModel)
    {
        JsonElement? report = null;
        if (a.ReportJson is { Length: > 0 } rj)
            try { report = JsonDocument.Parse(rj).RootElement.Clone(); } catch (JsonException) { }
        var acceptance = Acceptance.AcceptanceRules.ReadReport(a.AcceptanceJson);
        return new
        {
            id = a.Id,
            corpusId = a.CorpusId,
            name = a.Name,
            targetStack = a.TargetStack,
            state = a.State,
            summary = a.Summary,
            unitCount = a.UnitCount,
            excludedCount = a.ExcludedCount,
            fileCount = a.FileCount,
            compileStatus = a.CompileStatus,
            testStatus = a.TestStatus,
            testsTotal = a.TestsTotal,
            testsFailed = a.TestsFailed,
            createdBy = a.CreatedBy,
            createdAt = a.CreatedAt,
            completedAt = a.CompletedAt,
            downloadUrl = a.PackageBlobUri is null ? null : $"/api/v1/assemblies/{a.Id}/package.zip",
            report,
            acceptance = forModel ? AcceptanceDigest(acceptance) : acceptance,
        };
    }
}
