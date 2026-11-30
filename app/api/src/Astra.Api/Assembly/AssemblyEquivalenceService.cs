using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Astra.Api.Runs;
using Astra.Api.Storage;
using Astra.Api.Validation.WorkbookEquivalence;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Assembly;

/// <summary>
/// EQUIVALENCE for an assembled React + Python application: every unit whose signed spec carries a workbook cell contract
/// is run against the workbook through the assembled code (<c>units.&lt;unit&gt;.app.contract</c>), case by case, exactly
/// as its own package would be (<see cref="WorkbookEquivalenceRunner"/>). A background run on the <see cref="RunEventBus"/>
/// (its id is returned), because several units' cases can take longer than one request may; the verdict and every unit's
/// cases are stored on the assembly's report under <c>equivalence</c>, the full transcript as a log.
/// </summary>
public sealed class AssemblyEquivalenceService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RunEventBus _bus;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<AssemblyEquivalenceService> _logger;

    public AssemblyEquivalenceService(IServiceScopeFactory scopeFactory, RunEventBus bus, IHostApplicationLifetime lifetime, ILogger<AssemblyEquivalenceService> logger)
    {
        _scopeFactory = scopeFactory; _bus = bus; _lifetime = lifetime; _logger = logger;
    }

    public sealed record UnitResult(Guid UnitId, string UnitName, string Status, string Summary, object? Metrics);

    public Guid Start(Guid assemblyId, bool live)
    {
        var runId = Guid.NewGuid();
        _bus.State(runId, AssemblyService.Agent, "RUNNING", $"Comparing the assembled application with its workbooks ({(live ? "live" : "offline")})…");
        _ = Task.Run(() => RunAsync(runId, assemblyId, live));
        return runId;
    }

    /// <summary>The verdict for the whole application from its units': a difference anywhere fails it; nothing compared skips it.</summary>
    public static (string Status, string Summary) Verdict(IReadOnlyList<UnitResult> units)
    {
        var compared = units.Where(u => u.Status is "PASSED" or "FAILED").ToList();
        var failed = compared.Count(u => u.Status == "FAILED");
        var errored = units.Count(u => u.Status == "ERRORED");
        if (failed > 0) return ("FAILED", $"{failed} of {compared.Count} compared units differ from their workbook: {string.Join(", ", compared.Where(u => u.Status == "FAILED").Select(u => u.UnitName))}.");
        if (compared.Count > 0)
            return ("PASSED", $"The assembled application agrees with the workbook on every compared unit ({string.Join("; ", compared.Select(u => $"{u.UnitName}: {u.Summary.TrimEnd('.')}"))})" +
                              (units.Count > compared.Count ? $"; {units.Count - compared.Count} unit(s) have no cell contract to compare." : "."));
        if (errored > 0) return ("ERRORED", $"No unit could be compared; {errored} errored.");
        return ("SKIPPED", "No unit of this application has a signed workbook cell contract, so there is nothing to compare cell by cell.");
    }

    private async Task RunAsync(Guid runId, Guid assemblyId, bool live)
    {
        var ct = _lifetime.ApplicationStopping;
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var blob = scope.ServiceProvider.GetRequiredService<IBlobClient>();
        var storage = scope.ServiceProvider.GetRequiredService<StorageOptions>();
        var log = new StringBuilder();
        try
        {
            var row = await db.ModuleAssemblies.FirstAsync(a => a.Id == assemblyId, ct);
            if (row.PackageBlobUri is not { Length: > 0 } uri) { await DoneAsync(db, row, null, "ERRORED", "The assembly has no stored package.", new(), log, blob, storage, runId, live, ct); return; }
            using var manifest = JsonDocument.Parse(await blob.GetTextAsync(uri, ct));
            var files = manifest.RootElement.GetProperty("files").EnumerateArray()
                .ToDictionary(f => f.GetProperty("path").GetString()!, f => f.GetProperty("content").GetString() ?? "");
            var units = ReportUnits(row.ReportJson);
            var results = new List<UnitResult>();
            var runner = new WorkbookEquivalenceRunner(db, blob, _logger);
            var done = 0;
            foreach (var (unitId, unitName, package) in units)
            {
                _bus.Progress(runId, AssemblyService.Agent, "equivalence", done++, units.Count, results.Count(r => r.Status == "FAILED"));
                var spec = await db.Specs.AsNoTracking().Include(s => s.Subroutine).ThenInclude(s => s!.SourceFile)
                    .Where(s => s.SubroutineId == unitId && s.State == "SIGNED").FirstOrDefaultAsync(ct);
                if (spec?.Subroutine?.SourceFile is null || WorkbookContract.FromSpec(spec.SpecJson.RootElement) is { IsEmpty: true } or { HasNothingToCompare: true })
                {
                    results.Add(new(unitId, unitName, "SKIPPED", "no signed workbook cell contract with an output or outside request to compare", null));
                    continue;
                }
                var contractPath = $"backend/{package.Replace('.', '/')}/app/contract.py";
                _bus.Log(runId, AssemblyService.Agent, "equivalence", $"Comparing {unitName} with its workbook through the assembled application…");
                var outcome = await runner.RunAgainstAsync(spec, files, $"{package}.app.contract", contractPath, live, ct);
                log.AppendLine($"######## {unitName} ({package}) — {outcome.Status}").AppendLine(outcome.Transcript).AppendLine();
                results.Add(new(unitId, unitName, outcome.Status, outcome.Summary, outcome.Metrics));
            }
            var (status, summary) = Verdict(results);
            await DoneAsync(db, row, results, status, summary, results, log, blob, storage, runId, live, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Assembly equivalence {Run} for {Assembly} failed", runId, assemblyId);
            _bus.State(runId, AssemblyService.Agent, "FAILED", $"The comparison could not run: {ex.Message}");
        }
    }

    private async Task DoneAsync(AppDbContext db, ModuleAssembly row, List<UnitResult>? units, string status, string summary, List<UnitResult> results,
        StringBuilder log, IBlobClient blob, StorageOptions storage, Guid runId, bool live, CancellationToken ct)
    {
        var logUri = await blob.PutTextAsync(storage.Buckets.Scaffolds, $"assemblies/{row.Id:N}/equivalence-{runId:N}.log", log.ToString(), "text/plain", ct);
        var report = (row.ReportJson is { Length: > 0 } rj ? JsonNode.Parse(rj) as JsonObject : null) ?? new JsonObject();
        report["equivalence"] = JsonSerializer.SerializeToNode(new
        {
            runId, status, summary, live, completedAt = DateTimeOffset.UtcNow, logUri,
            units = (units ?? new()).Select(u => new { unitId = u.UnitId, unitName = u.UnitName, status = u.Status, summary = u.Summary, metrics = u.Metrics }),
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        row.ReportJson = report.ToJsonString();
        await db.SaveChangesAsync(ct);
        _bus.State(runId, AssemblyService.Agent, status == "PASSED" ? "SUCCEEDED" : status == "SKIPPED" ? "SUCCEEDED" : "FAILED", summary);
        _logger.LogInformation("Assembly {Assembly} equivalence: {Status} ({Summary})", row.Id, status, summary);
    }

    /// <summary>The assembled units (id, name, python package) from the assembly's report.</summary>
    internal static List<(Guid UnitId, string UnitName, string Package)> ReportUnits(string? reportJson)
    {
        var list = new List<(Guid, string, string)>();
        if (string.IsNullOrWhiteSpace(reportJson)) return list;
        var root = JsonNode.Parse(reportJson);
        var units = root?["report"]?["units"] as JsonArray;
        foreach (var u in units?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
            if (Guid.TryParse(u["unitId"]?.ToString(), out var id) && u["package"]?.ToString() is { Length: > 0 } pkg)
                list.Add((id, u["unitName"]?.ToString() ?? pkg, pkg));
        return list;
    }
}
