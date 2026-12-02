using System.Text;
using System.Text.Json;
using Astra.Api.Assembly;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Astra.Api.Runs;
using Astra.Api.Storage;
using Astra.Api.Validation;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Acceptance;

/// <summary>Why acceptance tests cannot be run on an assembly.</summary>
public sealed record AcceptanceRefusal(string Code, string Message);

/// <summary>
/// Acceptance tests from requirements, on an assembled application: reads the project's requirements pack, traces each
/// requirement to the code units in the assembly, writes the tests that are not cached yet (at most
/// <see cref="AcceptanceWriter.MaxNewPerRun"/> per run), builds and runs them (<see cref="AcceptanceRunner"/> through the
/// Maven build service for java-spring, <see cref="PythonAcceptanceRunner"/> with pytest in process for react-python) and
/// records every requirement's result on the assembly. It runs as part of assembling a java-spring or react-python application
/// (<see cref="AssemblyService"/>) and on its own ("Run the acceptance tests"), always on the
/// <see cref="RunEventBus"/> so the conversation narrates it.
/// </summary>
public sealed class AcceptanceService
{
    public const string Agent = "validation";
    /// <summary>The default stack (and the one the assemble tool offers acceptance tests for when none is named).</summary>
    public const string Stack = AcceptanceRules.JavaSpringStack;
    /// <summary>The stacks whose assembled applications get acceptance tests: JUnit through the Maven build service, pytest in process.</summary>
    public static readonly IReadOnlyList<string> Stacks = new[] { AcceptanceRules.JavaSpringStack, AcceptanceRules.ReactPythonStack };

    public static bool Supports(string? stack) => Stacks.Any(s => string.Equals(s, stack?.Trim(), StringComparison.OrdinalIgnoreCase));
    /// <summary>A run still marked running after this long was interrupted; another may start.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);
    private const int BatchTimeoutMs = 200_000;

    private readonly IServiceScopeFactory _scopes;
    private readonly RunEventBus _bus;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly AcceptanceWriter _writer;
    private readonly ILogger<AcceptanceService> _log;

    public AcceptanceService(IServiceScopeFactory scopes, RunEventBus bus, IHostApplicationLifetime lifetime, AcceptanceWriter writer,
        ILogger<AcceptanceService> log)
    {
        _scopes = scopes;
        _bus = bus;
        _lifetime = lifetime;
        _writer = writer;
        _log = log;
    }

    public int MaxNewPerRun => _writer.MaxNewPerRun;
    public int RequirementsPerCall => _writer.RequirementsPerCall;
    /// <summary>What writing tests for this many requirements will cost, for a Confirm card.</summary>
    public string CostPhrase(int requirements) => _writer.CostPhrase(requirements);

    /// <summary>The project's requirements pack as the tests see it (see <see cref="AcceptanceRules.ReadRequirements"/>).</summary>
    public static async Task<IReadOnlyList<AcceptanceRequirement>> LoadRequirementsAsync(AppDbContext db, Guid corpusId, Guid? versionId, CancellationToken ct)
    {
        var kinds = AcceptanceRules.RequirementKinds;
        var rows = await db.DocSections.AsNoTracking()
            .Where(s => s.CorpusId == corpusId && kinds.Contains(s.SectionKind) && s.State != "REJECTED" && s.State != "SUPERSEDED")
            .Select(s => new { s.Id, s.SectionKind, s.State, s.SourceVersionId, s.PayloadJson, s.CreatedAt })
            .ToListAsync(ct);
        var latest = versionId ?? await db.Corpora.AsNoTracking().Where(c => c.Id == corpusId).Select(c => c.LatestVersionId).FirstOrDefaultAsync(ct);
        return AcceptanceRules.ReadRequirements(
            rows.Select(r => new RequirementRow(r.Id, r.SectionKind, r.State, r.SourceVersionId, r.PayloadJson.RootElement, r.CreatedAt)), latest);
    }

    /// <summary>Why the tests cannot be run on this assembly now; null when they can.</summary>
    public static AcceptanceRefusal? Refusal(ModuleAssembly a, DateTimeOffset now)
    {
        if (!Supports(a.TargetStack))
            return new("acceptance.stack_unsupported", $"Acceptance tests from requirements cover {string.Join(" and ", Stacks)} applications so far; this one is {a.TargetStack}.");
        if (a.State == "RUNNING")
            return new("assembly.running", "The application is still being assembled; its acceptance tests run as part of that.");
        if (a.CompileStatus != "PASSED")
            return new("acceptance.not_built", "The assembled application does not build, so no test can run against it. Assemble it again once it builds.");
        if (a.PackageBlobUri is not { Length: > 0 })
            return new("assembly.no_package", "This assembly has no stored application.");
        if (AcceptanceRules.ReadReport(a.AcceptanceJson) is { Status: AcceptanceStatus.Running } r && now - r.StartedAt < StaleAfter)
            return new("acceptance.running", "The acceptance tests of this application are already running.");
        return null;
    }

    /// <summary>Marks the assembly's tests as running and starts the run on its own; the caller has checked <see cref="Refusal"/>.</summary>
    public async Task<Guid> StartAsync(AppDbContext db, ModuleAssembly assembly, bool regenerate, Persona persona, string displayName, CancellationToken ct)
    {
        var runId = Guid.NewGuid();
        var row = await db.ModuleAssemblies.FirstAsync(a => a.Id == assembly.Id, ct);
        row.AcceptanceJson = AcceptanceRules.Serialize(Running(runId));
        await db.SaveChangesAsync(ct);
        _bus.State(runId, Agent, "RUNNING", $"Running the acceptance tests of {row.Name}…");
        _ = Task.Run(() => RunAloneAsync(row.Id, runId, regenerate, persona, displayName));
        return runId;
    }

    private async Task RunAloneAsync(Guid assemblyId, Guid runId, bool regenerate, Persona persona, string displayName)
    {
        var ct = _lifetime.ApplicationStopping;
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var actor = sp.GetRequiredService<DevPersonaContext>();
        actor.Persona = persona;
        actor.DisplayName = displayName;
        var db = sp.GetRequiredService<AppDbContext>();
        try
        {
            var row = await db.ModuleAssemblies.FirstAsync(a => a.Id == assemblyId, ct);
            var blob = sp.GetRequiredService<IBlobClient>();
            using var manifest = JsonDocument.Parse(await blob.GetTextAsync(row.PackageBlobUri!, ct));
            var files = manifest.RootElement.GetProperty("files").EnumerateArray()
                .ToDictionary(f => f.GetProperty("path").GetString()!, f => f.GetProperty("content").GetString() ?? "");
            var app = FromStored(row.Name, row.ReportJson, files, row.TargetStack)
                      ?? throw new InvalidOperationException("The assembly's report does not say which code units it holds.");
            var report = await VerifyAsync(db, sp, row, app, runId, runId, Agent, regenerate, ct);
            _bus.State(runId, Agent, report.Status is AcceptanceStatus.Failed or AcceptanceStatus.Errored ? "FAILED" : "SUCCEEDED", report.Summary);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await RecordErrorAsync(assemblyId, runId, "Stopped: the API restarted while the acceptance tests ran. Run them again.");
            _bus.State(runId, Agent, "FAILED", "Interrupted by an API restart — run the acceptance tests again.");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Acceptance tests of assembly {Assembly} failed to run", assemblyId);
            await RecordErrorAsync(assemblyId, runId, $"The acceptance tests could not run: {ex.Message}");
            _bus.State(runId, Agent, "FAILED", $"The acceptance tests could not run: {ex.Message}");
        }
        finally
        {
            _bus.Complete(runId);
        }
    }

    private async Task RecordErrorAsync(Guid assemblyId, Guid runId, string why)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.ModuleAssemblies.FirstAsync(a => a.Id == assemblyId);
            row.AcceptanceJson = AcceptanceRules.Serialize(Errored(runId, why));
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not record the acceptance error on assembly {Assembly}", assemblyId);
        }
    }

    public static AcceptanceReport Running(Guid runId) =>
        new(AcceptanceStatus.Running, "Acceptance tests are running.", new(0, 0, 0, 0, 0, 0, 0, 0), Array.Empty<AcceptanceResult>(), runId, DateTimeOffset.UtcNow);

    public static AcceptanceReport Errored(Guid runId, string why) =>
        new(AcceptanceStatus.Errored, why.Length <= 600 ? why : why[..600] + "…", new(0, 0, 0, 0, 0, 0, 0, 0), Array.Empty<AcceptanceResult>(), runId,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    /// <summary>
    /// The application of a stored assembly: its files and, from its report, the units and their packages (Java packages, or
    /// <c>units.&lt;unit&gt;</c> for react-python, whose report's base package is <c>units</c>).
    /// </summary>
    public static AcceptanceApp? FromStored(string moduleName, string? reportJson, IReadOnlyDictionary<string, string> files, string? targetStack = null)
    {
        if (string.IsNullOrWhiteSpace(reportJson)) return null;
        using var doc = JsonDocument.Parse(reportJson);
        if (!doc.RootElement.TryGetProperty("report", out var report) || report.ValueKind != JsonValueKind.Object) return null;
        string S(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var units = new List<AcceptanceUnit>();
        if (report.TryGetProperty("units", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var u in list.EnumerateArray())
                if (Guid.TryParse(S(u, "unitId"), out var id) && S(u, "package") is { Length: > 0 } pkg)
                    units.Add(new(id, S(u, "unitName"), S(u, "sourcePath"), pkg));
        var basePackage = S(report, "basePackage");
        return basePackage.Length == 0 || units.Count == 0 ? null
            : new AcceptanceApp(moduleName, basePackage, S(report, "applicationClass"), files, units,
                targetStack is { Length: > 0 } stack ? stack.Trim().ToLowerInvariant() : Stack);
    }

    /// <summary>
    /// One acceptance run over an assembled application, recorded on its row. Progress goes to
    /// <paramref name="busRunId"/> (the assembly's own run, or a stand-alone one).
    /// </summary>
    public async Task<AcceptanceReport> VerifyAsync(AppDbContext db, IServiceProvider sp, ModuleAssembly row, AcceptanceApp app,
        Guid busRunId, Guid runId, string agent, bool regenerate, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var usage = new AcceptanceUsage();
        row.AcceptanceJson = AcceptanceRules.Serialize(Running(runId));
        await db.SaveChangesAsync(ct);

        var requirements = await LoadRequirementsAsync(db, row.CorpusId, row.SourceVersionId, ct);
        var traced = AcceptanceRules.Trace(requirements, app.Units);
        var covered = traced.Where(t => t.Covered).ToList();
        _bus.Publish(busRunId, agent, "acceptance", "stage", null, requirements.Count == 0
            ? "Acceptance tests: the project has no requirements pack."
            : $"Acceptance tests: {covered.Count} of {requirements.Count} requirement(s) are covered by these code units…");

        // No build service, no test: said before any model call is paid for. react-python runs in process and needs none.
        var maven = app.IsPython ? null : sp.GetRequiredService<MavenClient>();
        if (maven is not null && covered.Count > 0 && !await maven.PingAsync(ct))
            return await SaveAsync(db, sp, row, Errored(runId, "Acceptance tests did not run: the Java build service is unreachable."), ct);

        // ── the tests: cached ones first, then at most MaxNewPerRun written now ──
        var blob = sp.GetRequiredService<IBlobClient>();
        var bucket = sp.GetRequiredService<StorageOptions>().Buckets.Scaffolds;
        var keys = covered.ToDictionary(t => t.Requirement.Ref, t => $"acceptance/{row.CorpusId:N}/{_writer.CacheKey(app, t)}.json");
        var cached = new Dictionary<string, AcceptanceWriter.CachedTest>(StringComparer.Ordinal);
        foreach (var t in covered)
        {
            try
            {
                var key = keys[t.Requirement.Ref];
                if (await blob.ExistsAsync(bucket, key, ct)
                    && AcceptanceWriter.FromJson(await blob.GetTextAsync($"minio://{bucket}/{key}", ct)) is { } hit)
                    cached[t.Requirement.Ref] = hit;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Acceptance cache read failed for {Ref}", t.Requirement.Ref); }
        }
        var wanted = covered.Where(t => regenerate || !cached.TryGetValue(t.Requirement.Ref, out var c) || !AcceptanceWriter.Reusable(c)).ToList();
        var toWrite = wanted.Take(_writer.MaxNewPerRun).ToList();
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        var tests = new Dictionary<string, GeneratedTest>(StringComparer.Ordinal);
        var attempts = new Dictionary<string, int>(StringComparer.Ordinal);
        var fromCache = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in covered)
        {
            var reference = t.Requirement.Ref;
            if (toWrite.Contains(t)) continue;
            if (cached.TryGetValue(reference, out var c))
            {
                tests[reference] = c.Test;
                attempts[reference] = c.Attempts;
                fromCache.Add(reference);
            }
            else reasons[reference] = $"not written yet: a run writes at most {_writer.MaxNewPerRun} new tests; run the acceptance tests again for the rest";
        }

        var batches = AcceptanceWriter.Batches(toWrite, _writer.RequirementsPerCall, AcceptanceWriter.MaxCallChars, u => AcceptanceWriter.UnitBlockFor(app, u).Length);
        var written = 0;
        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();
            _bus.Log(busRunId, agent, "acceptance",
                $"Writing acceptance tests {written + 1}–{written + batch.Count} of {toWrite.Count} ({string.Join(", ", batch.Select(b => b.Requirement.Ref))})…");
            var outcomes = await _writer.WriteAsync(db, app, batch, usage, _log, ct);
            foreach (var o in outcomes)
            {
                var previous = cached.GetValueOrDefault(o.Ref);
                if (o.Test is { } test)
                {
                    tests[o.Ref] = test;
                    attempts[o.Ref] = (regenerate ? 0 : previous?.Attempts ?? 0) + 1;
                }
                else reasons[o.Ref] = o.Reason ?? "no test was written";
            }
            written += batch.Count;
        }

        // ── build and run ──
        var ordered = tests.Values.OrderBy(t => t.Ref, StringComparer.Ordinal).ToList();
        var execution = tests.Count == 0
            ? new AcceptanceExecution(new Dictionary<string, ExecutedTest>(), null, "")
            : maven is null
            ? await PythonAcceptanceRunner.RunAsync(app.Files, ordered,
                new PythonBuild(
                    async (backend, token) =>
                    {
                        using var slot = await GateExecutorPool.Shared.AcquireAsync(token, _ => Task.CompletedTask);
                        return await PythonRunner.PrepareAsync(backend, token);
                    },
                    async (backend, args, token) =>
                    {
                        using var slot = await GateExecutorPool.Shared.AcquireAsync(token, _ => Task.CompletedTask);
                        return await PythonRunner.RunInVenvAsync(backend, args, token);
                    }),
                (done, total) => _bus.Progress(busRunId, agent, "acceptance", done, total),
                line => _bus.Log(busRunId, agent, "acceptance", line),
                ct)
            : await AcceptanceRunner.RunAsync(app.Files, app.BasePackage,
                ordered,
                new JavaBuild(
                    async (sources, token) =>
                    {
                        using var slot = await GateExecutorPool.Shared.AcquireAsync(token, _ => Task.CompletedTask);
                        return await maven!.CompileAsync(new MavenClient.CompileRequest(sources), token);
                    },
                    async (artifact, args, token) =>
                    {
                        using var slot = await GateExecutorPool.Shared.AcquireAsync(token, _ => Task.CompletedTask);
                        return await maven!.TestAsync(new MavenClient.TestRequest(artifact, args, TimeoutMs: BatchTimeoutMs), token);
                    }),
                (done, total) => _bus.Progress(busRunId, agent, "acceptance", done, total),
                line => _bus.Log(busRunId, agent, "acceptance", line),
                ct);

        // ── remember each test, and whether it compiled ──
        foreach (var (reference, test) in tests)
        {
            bool? compiled = execution.ByRef.TryGetValue(reference, out var e)
                ? e.Status == RequirementStatus.NotCompiled ? false : e.Status is RequirementStatus.Passed or RequirementStatus.Failed ? true : null
                : null;
            if (fromCache.Contains(reference) && compiled is null) continue;
            try
            {
                await blob.PutTextAsync(bucket, keys[reference],
                    AcceptanceWriter.ToJson(new AcceptanceWriter.CachedTest(test, compiled, attempts.GetValueOrDefault(reference, 1))), "application/json", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Acceptance cache write failed for {Ref}", reference); }
        }

        // ── per-requirement results ──
        var results = Results(traced, tests, execution.ByRef, reasons, fromCache);
        var counts = AcceptanceRules.Count(results);
        var (status, summary) = AcceptanceRules.Verdict(counts);
        if (execution.Error is not null)
        {
            status = AcceptanceStatus.Errored;
            summary = $"Acceptance tests did not run: {execution.Error}";
        }

        var transcript = new StringBuilder();
        transcript.AppendLine($"=== acceptance tests of {row.Name} · {started:u} ===").AppendLine(summary)
            .AppendLine($"{usage.Calls} model call(s), {usage.InputTokens} tokens in, {usage.OutputTokens} out, ${usage.CostUsd:0.####}; {fromCache.Count} test(s) from the cache")
            .AppendLine();
        transcript.AppendLine(execution.Log).AppendLine();
        foreach (var t in tests.Values.OrderBy(t => t.Ref, StringComparer.Ordinal))
            transcript.AppendLine($"=== {t.Ref} · {AcceptanceRules.TestPathFor(app.TargetStack, app.BasePackage, t.ClassName)} ===").AppendLine(t.Source);
        string? logUri = null;
        try { logUri = await blob.PutTextAsync(bucket, $"assemblies/{row.Id:N}/acceptance-{runId:N}.log", transcript.ToString(), "text/plain", ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Acceptance log could not be stored for {Assembly}", row.Id); }

        return await SaveAsync(db, sp, row,
            new AcceptanceReport(status, summary, counts, results, runId, started, DateTimeOffset.UtcNow,
                _writer.ProviderName, _writer.Model, usage.Calls, usage.InputTokens, usage.OutputTokens, usage.CostUsd, fromCache.Count, logUri), ct);
    }

    /// <summary>
    /// Every requirement's result: not covered when no unit implements it (never a pass); otherwise what its test did, or
    /// why it has none.
    /// </summary>
    public static IReadOnlyList<AcceptanceResult> Results(
        IReadOnlyList<TracedRequirement> traced,
        IReadOnlyDictionary<string, GeneratedTest> tests,
        IReadOnlyDictionary<string, ExecutedTest> executed,
        IReadOnlyDictionary<string, string> reasons,
        IReadOnlySet<string>? cached = null) =>
        traced.Select(t =>
        {
            var r = t.Requirement;
            var units = t.Units.Select(u => u.Name).ToList();
            AcceptanceResult Of(string status, string detail) =>
                new(r.Ref, r.Kind, r.SectionId, r.Title.Length <= 300 ? r.Title : r.Title[..300] + "…", status, detail, units, t.Outside,
                    Array.Empty<AcceptanceCase>());
            if (!t.Covered)
                return Of(RequirementStatus.NotCovered, t.Outside.Count > 0
                    ? $"no code unit of this application implements it (it names {string.Join(", ", t.Outside.Take(8))})"
                    : "the requirement names no code unit, so none of this application is known to implement it");
            if (!tests.TryGetValue(r.Ref, out var test))
                return Of(RequirementStatus.NotGenerated, reasons.GetValueOrDefault(r.Ref, "no test was written"));
            var run = executed.GetValueOrDefault(r.Ref) ?? new ExecutedTest(RequirementStatus.NotRun, "the test was not run", 0, 0);
            return Of(run.Status, run.Detail) with
            {
                Cases = test.Cases,
                TestClass = test.ClassName,
                Tests = run.Tests,
                Failed = run.Failed,
                Cached = cached?.Contains(r.Ref) == true,
            };
        }).ToList();

    private async Task<AcceptanceReport> SaveAsync(AppDbContext db, IServiceProvider sp, ModuleAssembly row, AcceptanceReport report, CancellationToken ct)
    {
        row.AcceptanceJson = AcceptanceRules.Serialize(report);
        await db.SaveChangesAsync(ct);
        try
        {
            await sp.GetRequiredService<IAuditLogger>().LogAsync("assembly.acceptance.completed", "assembly", row.Id, sp.GetRequiredService<DevPersonaContext>(),
                new { corpusId = row.CorpusId, report.RunId, report.Status, report.Counts, report.Calls, report.CostUsd }, ct: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Acceptance audit row failed for {Assembly}", row.Id); }
        return report;
    }
}
