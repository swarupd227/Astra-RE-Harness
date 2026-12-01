using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Astra.Api.Artefacts;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Evidence;
using Astra.Api.Llm.Dependency;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Workflow;

/// <summary>A generated report with what the project's data says about it now.</summary>
public sealed record StoredClosingReport(ClosingReportRecord Record, ClosingReport Report, bool Current);

/// <summary>
/// W6: loads the records a closing report is built from, builds it (<see cref="ClosingReportBuilder"/>, no model),
/// stores it as the project's next version and serves it: JSON, Markdown, HTML, and the evidence pack. Generating is an
/// Admin's step, ordered by the workflow guard: before every wave is verified it needs an override, and the report
/// says it is interim.
/// </summary>
public sealed class ClosingReportService
{
    public const string GeneratedEvent = "closing_report.generated";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ProjectWorkflowService _workflows;
    private readonly WorkflowGuard _guard;
    private readonly DependencyGraphBuilder _graphs;
    private readonly InventoryService _inventory;
    private readonly ILogger<ClosingReportService> _logger;

    public ClosingReportService(ProjectWorkflowService workflows, WorkflowGuard guard, DependencyGraphBuilder graphs,
        InventoryService inventory, ILogger<ClosingReportService> logger)
    {
        _workflows = workflows;
        _guard = guard;
        _graphs = graphs;
        _inventory = inventory;
        _logger = logger;
    }

    /// <summary>Generate and store the next version. Throws <see cref="WorkflowRefusedException"/> when the guard blocks it.</summary>
    public async Task<(StoredClosingReport? Stored, WorkflowError? Error)> GenerateAsync(
        AppDbContext db, Guid corpusId, DevPersonaContext actor, IAuditLogger audit, HttpContext? http, string? overrideReason, CancellationToken ct)
    {
        if (actor.Persona != Persona.Admin)
            return (null, new WorkflowError(StatusCodes.Status403Forbidden, "auth.admin_required", "Only an Admin generates the closing report."));
        if (!await db.Corpora.AsNoTracking().AnyAsync(c => c.Id == corpusId, ct))
            return (null, new WorkflowError(StatusCodes.Status404NotFound, "corpus.not_found", "No such project."));

        // First the guard: an override it records is part of the data the report is then built from.
        var decision = await _guard.CheckAsync(corpusId, new GuardRequest(WorkflowAction.GenerateClosingReport, OverrideReason: overrideReason), actor, ct);
        if (decision.Blocks) throw new WorkflowRefusedException(decision);

        var input = await LoadInputAsync(db, corpusId, actor.DisplayName, ct);
        if (input is null) return (null, new WorkflowError(StatusCodes.Status404NotFound, "corpus.not_found", "No such project."));
        var report = ClosingReportBuilder.Build(input);
        var record = new ClosingReportRecord
        {
            Id = Guid.NewGuid(),
            CorpusId = corpusId,
            Version = report.Header.Version,
            SourceVersionId = await db.Corpora.AsNoTracking().Where(c => c.Id == corpusId).Select(c => c.LatestVersionId).FirstOrDefaultAsync(ct),
            Complete = report.Header.Complete,
            Fingerprint = ClosingFingerprint.Of(input.Snapshot),
            Summary = Summary(report),
            ReportJson = JsonSerializer.Serialize(report, Json),
            Markdown = ClosingReportRender.Markdown(report),
            GeneratedBy = actor.DisplayName,
            GeneratedByPersona = actor.Persona.ToString().ToLowerInvariant(),
            GeneratedAt = input.GeneratedAt,
        };
        db.ClosingReports.Add(record);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            db.Entry(record).State = EntityState.Detached;
            _logger.LogWarning(ex, "Closing report version {Version} of corpus {CorpusId} was not stored", record.Version, corpusId);
            return (null, new WorkflowError(StatusCodes.Status409Conflict, "closing_report.version_conflict",
                "Another closing report was stored at the same moment. Generate it again."));
        }
        await audit.LogAsync(GeneratedEvent, "corpus", corpusId, actor, new
        {
            reportId = record.Id, record.Version, record.Complete, record.Fingerprint,
            overrideReason = decision.Overridden ? decision.OverrideReason : null,
        }, http, ct);
        return (new StoredClosingReport(record, report, await IsCurrentAsync(db, record, ct)), null);
    }

    /// <summary>The latest report (or one version of it) with whether it still matches the project's data; null when none.</summary>
    public async Task<StoredClosingReport?> GetAsync(AppDbContext db, Guid corpusId, int? version, CancellationToken ct)
    {
        var q = db.ClosingReports.AsNoTracking().Where(r => r.CorpusId == corpusId);
        if (version is { } v) q = q.Where(r => r.Version == v);
        var record = await q.OrderByDescending(r => r.Version).FirstOrDefaultAsync(ct);
        if (record is null) return null;
        var report = Read(record.ReportJson);
        return report is null ? null : new StoredClosingReport(record, report, await IsCurrentAsync(db, record, ct));
    }

    public static async Task<IReadOnlyList<object>> HistoryAsync(AppDbContext db, Guid corpusId, CancellationToken ct) =>
        (await db.ClosingReports.AsNoTracking().Where(r => r.CorpusId == corpusId).OrderByDescending(r => r.Version)
            .Select(r => new { r.Id, r.Version, r.Complete, r.Summary, r.GeneratedBy, r.GeneratedAt }).ToListAsync(ct))
        .Cast<object>().ToList();

    public static ClosingReport? Read(string json)
    {
        try { return JsonSerializer.Deserialize<ClosingReport>(json, Json) is { Header: not null } r ? r : null; }
        catch (JsonException) { return null; }
    }

    private async Task<bool> IsCurrentAsync(AppDbContext db, ClosingReportRecord record, CancellationToken ct)
    {
        var snapshot = await _workflows.LoadSnapshotAsync(db, record.CorpusId, ct);
        return snapshot is not null && string.Equals(ClosingFingerprint.Of(snapshot), record.Fingerprint, StringComparison.Ordinal);
    }

    public static string Summary(ClosingReport r) =>
        $"{(r.Header.Complete ? "Complete" : "Interim")} closing report, version {r.Header.Version}: "
        + (r.Header.Waves == 0 ? "no approved plan" : $"{r.Header.WavesVerified} of {r.Header.Waves} waves verified")
        + $"; specs {r.Results.Tally.Specs.Signed} of {r.Results.Tally.Specs.Units} signed; "
        + $"{(r.NotDone.Count == 0 ? "nothing" : r.NotDone.Count.ToString())} listed as not done.";

    // ── the evidence pack ───────────────────────────────────────────────

    /// <summary>
    /// One zip of a stored report version: the report (Markdown, HTML, JSON) and each part of its evidence as its own
    /// JSON file. Everything comes from the stored report, so the pack always agrees with the report it carries.
    /// </summary>
    public static byte[] EvidencePack(ClosingReportRecord record, ClosingReport report)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            WriteInto(zip, "", record, report);
        return ms.ToArray();
    }

    /// <summary>The same files under a folder of another archive (the project export).</summary>
    public static IReadOnlyList<string> WriteInto(ZipArchive zip, string prefix, ClosingReportRecord record, ClosingReport report)
    {
        var written = new List<string>();
        void Text(string path, string content)
        {
            var entry = zip.CreateEntry(prefix + path, CompressionLevel.Optimal);
            using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            w.Write(content);
            written.Add(prefix + path);
        }
        void Part(string path, object value) => Text(path, JsonSerializer.Serialize(value, Indented));

        Text("closing-report.md", record.Markdown);
        Text("closing-report.html", ClosingReportRender.Html(report));
        Part("closing-report.json", report);
        Part("evidence/code-units.json", report.Units);
        Part("evidence/waves.json", report.Waves);
        Part("evidence/gates.json", report.Gates);
        Part("evidence/assemblies.json", report.Results.Assemblies);
        Part("evidence/decisions.json", report.Scope);
        Part("evidence/overrides-and-deviations.json", report.Deviations);
        Part("evidence/cost.json", report.Cost);
        Part("manifest.json", new
        {
            project = report.Header.Project,
            corpusId = record.CorpusId,
            reportId = record.Id,
            version = record.Version,
            generatedAt = record.GeneratedAt,
            generatedBy = record.GeneratedBy,
            complete = record.Complete,
            dataFingerprint = record.Fingerprint,
            platformBuild = report.Header.Build,
            files = written.ToList(),
        });
        return written;
    }

    // ── loading ─────────────────────────────────────────────────────────

    public async Task<ClosingInput?> LoadInputAsync(AppDbContext db, Guid corpusId, string generatedBy, CancellationToken ct)
    {
        var snapshot = await _workflows.LoadSnapshotAsync(db, corpusId, ct);
        if (snapshot is null) return null;
        var corpus = await db.Corpora.AsNoTracking().FirstAsync(c => c.Id == corpusId, ct);
        var now = DateTimeOffset.UtcNow;
        var versionId = corpus.LatestVersionId ?? Guid.Empty;

        var subs = await (
            from s in db.Subroutines.AsNoTracking()
            join f in db.SourceFiles.AsNoTracking() on s.SourceFileId equals f.Id
            join v in db.SourceVersions.AsNoTracking() on f.SourceVersionId equals v.Id
            where v.CorpusId == corpusId
            select new { s.Id, s.Name, s.SourceLanguage, f.RelativePath, FileId = f.Id, VersionId = v.Id }).ToListAsync(ct);
        var latestSubs = subs.Where(s => s.VersionId == versionId).ToList();
        var nameOf = subs.ToDictionary(s => s.Id, s => s.Name);
        var allSubIds = subs.Select(s => s.Id).ToList();

        var specs = await db.Specs.AsNoTracking().Where(sp => allSubIds.Contains(sp.SubroutineId))
            .Select(sp => new { sp.Id, sp.SubroutineId, sp.State, sp.UpdatedAt, sp.LlmCallId }).ToListAsync(ct);
        var specIds = specs.Select(x => x.Id).ToList();
        var scaffolds = await db.Scaffolds.AsNoTracking().Where(sc => specIds.Contains(sc.SpecId))
            .Select(sc => new { sc.Id, sc.SpecId, sc.GeneratedAt, sc.TargetPlatform, sc.LlmCallId }).ToListAsync(ct);
        var scaffoldIds = scaffolds.Select(x => x.Id).ToList();
        var latestSpec = specs.GroupBy(x => x.SubroutineId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).First());
        var latestScaffold = scaffolds.GroupBy(x => x.SpecId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.GeneratedAt).First());

        var latestSpecIds = latestSpec.Values.Select(x => x.Id).ToList();
        var signatures = (await db.Signatures.AsNoTracking().Where(s => latestSpecIds.Contains(s.SpecId))
                .Select(s => new { s.SpecId, s.SignerDisplay, s.SignedAt, s.SpecCanonicalHash, s.Bulk }).ToListAsync(ct))
            .GroupBy(s => s.SpecId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.SignedAt).First());
        var latestScaffoldIds = latestScaffold.Values.Select(x => x.Id).ToList();
        var runs = (await db.ValidationRuns.AsNoTracking().Where(r => latestScaffoldIds.Contains(r.ScaffoldId))
                .Select(r => new { r.Id, r.ScaffoldId, r.Stage, r.Status, r.Summary, r.StartedAt }).ToListAsync(ct))
            .GroupBy(r => (r.ScaffoldId, r.Stage)).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.StartedAt).First());

        var units = latestSubs.Select(s =>
        {
            var spec = latestSpec.GetValueOrDefault(s.Id);
            var signature = spec is null ? null : signatures.GetValueOrDefault(spec.Id);
            var scaffold = spec is null ? null : latestScaffold.GetValueOrDefault(spec.Id);
            var quality = scaffold is null ? null : runs.GetValueOrDefault((scaffold.Id, "QUALITY"));
            string? SummaryOf(string stage) => scaffold is null ? null : runs.GetValueOrDefault((scaffold.Id, stage))?.Summary;
            var signed = spec?.State == "SIGNED";
            return new ClosingUnitFacts(s.Id, s.Name, s.RelativePath, s.SourceLanguage,
                signed ? signature?.SignerDisplay : null, signed ? signature?.SignedAt : null, signed ? signature?.SpecCanonicalHash : null,
                signed && signature?.Bulk == true, scaffold?.TargetPlatform, scaffold?.Id, quality?.Status,
                SummaryOf("COMPILE"), SummaryOf("TEST_PACK"), SummaryOf("EQUIVALENCE"));
        }).ToList();

        var version = await db.SourceVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId, ct);
        var settings = ProjectSettings.Parse(corpus.SettingsJson);
        DependencyGraph? graph = null;
        try { graph = await _graphs.BuildAsync(corpusId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Closing report: the dependency graph of corpus {CorpusId} could not be built", corpusId);
        }
        var expected = new List<ClosingExpectation>();
        if (settings.ExpectedCounts.Count > 0)
        {
            var measures = version is null ? null : (await _inventory.GetAsync(corpusId, version.Id, ct)).Measures;
            expected = settings.ExpectedCounts.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x =>
            {
                var m = measures?.FirstOrDefault(m => m.Key == x.Key);
                return new ClosingExpectation(m?.Label ?? x.Key, m?.Found, x.Value);
            }).ToList();
        }
        var repository = new ClosingRepository(
            corpus.SourceType, corpus.SourceUrl, corpus.Branch, version?.GitCommitHash, version?.IngestedAt,
            corpus.FileCount, corpus.TotalLoc, latestSubs.Count,
            latestSubs.GroupBy(s => s.SourceLanguage).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new ClosingLanguage(g.Key, g.Select(x => x.FileId).Distinct().Count(), g.Count())).ToList(),
            graph?.Stats.CallEdgeCount, graph?.Stats.SharedStorageEdgeCount, graph?.Stats.CyclicSccCount, graph?.Stats.ExternalCalleeCount,
            expected);

        // ── analysis and planning ──
        var docs = await db.DocSections.AsNoTracking().Where(d => d.CorpusId == corpusId && d.State != "SUPERSEDED")
            .Select(d => new { d.SectionKind, d.State, d.LlmCallId }).ToListAsync(ct);
        var patternState = await db.PatternAnalysisRuns.AsNoTracking().Where(r => r.CorpusId == corpusId)
            .OrderByDescending(r => r.StartedAt).Select(r => r.State).FirstOrDefaultAsync(ct);
        var goodRun = await db.PatternAnalysisRuns.AsNoTracking().Where(r => r.CorpusId == corpusId && r.State == "SUCCEEDED")
            .OrderByDescending(r => r.StartedAt).Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
        var clusters = goodRun is { } run
            ? await db.PatternClusters.AsNoTracking().Where(c => c.PatternAnalysisRunId == run)
                .Select(c => new { c.MemberCount, c.MemberSubroutineIdsJson }).ToListAsync(ct)
            : new();
        var covered = clusters.Where(c => c.MemberCount > 1).SelectMany(c => MemberIds(c.MemberSubroutineIdsJson)).Distinct().Count();
        var assessment = await Assessment.AssessmentService.LatestAsync(db, corpusId, ct);
        var plan = snapshot.Plan is { } sp ? await db.MigrationPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == sp.Id, ct) : null;
        var analysis = new ClosingAnalysis(
            patternState, clusters.Count, clusters.Count(c => c.MemberCount > 1), covered,
            docs.GroupBy(d => d.SectionKind).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new ClosingDocKind(g.Key, g.Count(), g.Count(x => x.State == "SIGNED"))).ToList(),
            assessment is null ? null : AssessmentLine(assessment),
            plan?.Status, plan?.StrategyName, snapshot.Plan?.Waves.Count ?? 0, snapshot.Plan?.Waves.Sum(w => w.UnitIds.Count) ?? 0,
            plan?.Status == "approved" ? plan.ApprovedBy : null);

        // ── assemblies and acceptance ──
        var assemblyRows = await db.ModuleAssemblies.AsNoTracking().Where(a => a.CorpusId == corpusId).ToListAsync(ct);
        var assemblies = assemblyRows.OrderBy(a => a.CreatedAt).Select(a =>
        {
            var acceptance = Acceptance.AcceptanceRules.ReadReport(a.AcceptanceJson);
            return new ClosingAssemblyFacts(a.Id, a.Name, ProjectWorkflowService.WaveIdOf(a.SelectionJson), a.State, a.UnitCount, a.ExcludedCount,
                a.CompileStatus, a.TestsTotal, a.TestsFailed, a.CreatedAt, a.Summary,
                (acceptance?.Results ?? Array.Empty<Acceptance.AcceptanceResult>())
                    .OrderBy(r => r.Ref, StringComparer.Ordinal)
                    .Select(r => new ClosingRequirement(r.Ref, r.Title, r.Status, r.Detail, r.Units)).ToList(),
                ConflictsOf(a.ReportJson));
        }).ToList();

        // ── decisions, overrides, deviations ──
        var decisions = (await db.ProjectDecisions.AsNoTracking().Where(d => d.CorpusId == corpusId).ToListAsync(ct))
            .Select(d => new ClosingDecision(d.Version, ProjectWorkflowService.ToDecision(d).Label, d.Rationale, d.DecidedBy, d.DecidedAt, d.SupersededAt is not null))
            .ToList();
        var audits = await db.AuditEvents.AsNoTracking()
            .Where(e => e.TargetType == "corpus" && e.TargetId == corpusId
                        && (e.EventType == WorkflowGuard.OverrideEvent || e.EventType == WorkflowGuard.RefusedEvent))
            .OrderBy(e => e.OccurredAt).ToListAsync(ct);
        var overrides = audits.Where(e => e.EventType == WorkflowGuard.OverrideEvent).Select(OverrideOf).ToList();
        var logged = audits.Where(e => e.EventType == WorkflowGuard.RefusedEvent && !Bool(e.Payload.RootElement, "enforced")).Select(OverrideOf).ToList();
        var grants = (await db.WorkflowOverrideGrants.AsNoTracking().Where(g => g.CorpusId == corpusId).ToListAsync(ct))
            .Select(g => new ClosingGrant(WorkflowGrants.Describe(g.Action), g.Reason, g.GrantedBy, g.GrantedAt, g.ExpiresAt, g.RevokedAt, g.RevokedBy)).ToList();
        var latestIds = latestSubs.Select(s => s.Id).ToHashSet();
        var deferrals = (await db.WorkflowDeferrals.AsNoTracking().Where(d => d.CorpusId == corpusId && d.LiftedAt == null).ToListAsync(ct))
            .Where(d => latestIds.Contains(d.SubroutineId))
            .Select(d => new ClosingDeferral(d.SubroutineId, nameOf.GetValueOrDefault(d.SubroutineId, d.SubroutineId.ToString()), d.Reason, d.DeferredBy, d.DeferredAt))
            .ToList();
        var latestEquivalence = await ProjectWorkflowService.LatestEquivalenceRunsAsync(db, latestIds.ToList(), ct);
        var reviews = (await db.EquivalenceReviews.AsNoTracking().Where(r => r.CorpusId == corpusId).ToListAsync(ct))
            .Select(r => new ClosingReview(nameOf.GetValueOrDefault(r.SubroutineId, r.SubroutineId.ToString()), r.Verdict, r.Reason, r.ReviewedBy, r.ReviewedAt,
                latestEquivalence.TryGetValue(r.SubroutineId, out var latest) && latest.RunId == r.ValidationRunId))
            .ToList();
        var quality = await db.QualityDecisions.AsNoTracking().Where(q => scaffoldIds.Contains(q.ScaffoldId)).ToListAsync(ct);
        var unitOfScaffold = (from sc in scaffolds
                              join s in specs on sc.SpecId equals s.Id
                              select (sc.Id, Name: nameOf.GetValueOrDefault(s.SubroutineId, ""))).ToDictionary(x => x.Id, x => x.Name);
        var risks = quality.Where(q => q.RevokedAt is null)
            .Select(q => new ClosingAcceptedRisk(unitOfScaffold.GetValueOrDefault(q.ScaffoldId, ""), q.Rule, q.File, q.Decision, q.Reason, q.DecidedBy, q.DecidedAt))
            .ToList();

        // ── cost: the ledger rows this project's records point at, each counted once ──
        var digests = await db.RoutineDigests.AsNoTracking().Where(d => allSubIds.Contains(d.SubroutineId) && d.LlmCallId != null)
            .Select(d => d.LlmCallId).ToListAsync(ct);
        var templates = await db.ArchetypeProposals.AsNoTracking().Where(p => p.CorpusId == corpusId && p.LlmCallId != null)
            .Select(p => p.LlmCallId).ToListAsync(ct);
        var triage = await db.QualityTriages.AsNoTracking().Where(t => scaffoldIds.Contains(t.ScaffoldId) && t.LlmCallId != null)
            .Select(t => t.LlmCallId).ToListAsync(ct);
        var allDocs = await db.DocSections.AsNoTracking().Where(d => d.CorpusId == corpusId && d.LlmCallId != null)
            .Select(d => new { d.SectionKind, d.LlmCallId }).ToListAsync(ct);
        var requirementKinds = new HashSet<string>(StringComparer.Ordinal) { "capability-map", "process-flow", "functional-requirement", "nfr" };
        var categories = new (string Category, IEnumerable<Guid?> Ids)[]
        {
            ("Spec drafting", specs.Select(x => x.LlmCallId)),
            ("Code generation", scaffolds.Select(x => x.LlmCallId)),
            ("Assessment", allDocs.Where(d => d.SectionKind == Assessment.AssessmentService.SectionKind).Select(d => d.LlmCallId)),
            ("Requirements", allDocs.Where(d => requirementKinds.Contains(d.SectionKind)).Select(d => d.LlmCallId)),
            ("Documentation", allDocs.Select(d => d.LlmCallId)),
            ("Pattern survey", digests),
            ("Pattern templates", templates),
            ("Quality triage", triage),
        };
        var wanted = categories.SelectMany(c => c.Ids).Where(x => x is not null).Select(x => x!.Value).Distinct().ToList();
        var calls = (await db.LlmCalls.AsNoTracking().Where(c => wanted.Contains(c.Id))
                .Select(c => new { c.Id, c.Provider, c.InputTokens, c.OutputTokens, c.CacheReadTokens, c.CacheCreationTokens, c.CostUsd }).ToListAsync(ct))
            .ToDictionary(c => c.Id);
        var counted = new HashSet<Guid>();
        var lines = new List<ClosingCostLine>();
        foreach (var (category, ids) in categories)
        {
            var mine = ids.Where(x => x is { } id && calls.ContainsKey(id) && counted.Add(id)).Select(x => calls[x!.Value]).ToList();
            if (mine.Count > 0)
                lines.Add(new ClosingCostLine(category, mine.Count,
                    mine.Sum(c => (long)c.InputTokens + c.CacheReadTokens + c.CacheCreationTokens), mine.Sum(c => (long)c.OutputTokens), mine.Sum(c => c.CostUsd)));
        }
        var workRuns = await db.WorkRuns.AsNoTracking().Where(r => r.CorpusId == corpusId).Select(r => new { r.Calls, r.CostUsd }).ToListAsync(ct);
        var acceptanceRuns = assemblyRows.Select(a => Acceptance.AcceptanceRules.ReadReport(a.AcceptanceJson)).Where(r => r is not null).ToList();
        var window = db.LlmCalls.AsNoTracking().Where(c => c.CalledAt >= corpus.CreatedAt && c.CalledAt <= now);
        var ledgerCalls = await window.CountAsync(ct);
        var ledgerCost = ledgerCalls == 0 ? 0m : await window.SumAsync(c => c.CostUsd, ct);
        var cost = new ClosingCostFacts(lines,
            workRuns.Count, workRuns.Sum(r => r.Calls), workRuns.Sum(r => r.CostUsd),
            acceptanceRuns.Count, acceptanceRuns.Sum(r => r!.Calls), acceptanceRuns.Sum(r => r!.CostUsd),
            corpus.CreatedAt, now, ledgerCalls, ledgerCost,
            counted.Count(id => string.Equals(calls[id].Provider, "mock", StringComparison.OrdinalIgnoreCase)));

        var next = (await db.ClosingReports.AsNoTracking().Where(r => r.CorpusId == corpusId)
            .OrderByDescending(r => r.Version).Select(r => (int?)r.Version).FirstOrDefaultAsync(ct) ?? 0) + 1;

        return new ClosingInput
        {
            Snapshot = snapshot,
            Workflow = ProjectWorkflowDeriver.Derive(snapshot),
            Repository = repository,
            Analysis = analysis,
            Cost = cost,
            Units = units,
            Assemblies = assemblies,
            Decisions = decisions,
            Overrides = overrides,
            LoggedRefusals = logged,
            Grants = grants,
            Deferrals = deferrals,
            Reviews = reviews,
            AcceptedRisks = risks,
            Version = next,
            GeneratedAt = now,
            GeneratedBy = generatedBy,
            Build = Endpoints.HealthEndpoints.Build,
        };
    }

    private static ClosingOverride OverrideOf(AuditEvent e)
    {
        var p = e.Payload.RootElement;
        return new ClosingOverride(e.OccurredAt, e.ActorDisplay,
            Text(p, "action") ?? "unknown step",
            Text(p, "gate") ?? Text(p, "code") ?? "not recorded",
            Text(p, "gateReason") ?? Text(p, "reason") ?? "not recorded",
            e.EventType == WorkflowGuard.OverrideEvent ? Text(p, "reason") : Text(p, "overrideReason"),
            Bool(p, "viaGrant"));
    }

    private static string AssessmentLine(DocSection section)
    {
        if (Assessment.AssessmentService.CardOf(section) is not { ValueKind: JsonValueKind.Object } card) return "run (no summary recorded)";
        var parts = new List<string>();
        if (card.TryGetProperty("recommendation", out var r) && r.ValueKind == JsonValueKind.Object)
            parts.Add($"recommends {Text(r, "mode") ?? "an unrecorded mode"} on {Text(r, "targetStack") ?? "an unrecorded target"}");
        if (card.TryGetProperty("effort", out var e) && e.ValueKind == JsonValueKind.Object)
        {
            var weeks = e.TryGetProperty("personWeeks", out var w) && w.ValueKind == JsonValueKind.Object
                        && w.TryGetProperty("low", out var lo) && lo.ValueKind == JsonValueKind.Number
                        && w.TryGetProperty("high", out var hi) && hi.ValueKind == JsonValueKind.Number
                ? FormattableString.Invariant($" ({lo.GetDouble():0.#}–{hi.GetDouble():0.#} person-weeks)") : "";
            parts.Add($"effort {Text(e, "band") ?? "not recorded"}{weeks}");
        }
        if (card.TryGetProperty("risk", out var k) && k.ValueKind == JsonValueKind.Object) parts.Add($"risk {Text(k, "band") ?? "not recorded"}");
        return parts.Count == 0 ? "run (no summary recorded)" : string.Join("; ", parts);
    }

    private static int ConflictsOf(string? reportJson)
    {
        if (string.IsNullOrWhiteSpace(reportJson)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(reportJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("report", out var r)
                   && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("conflicts", out var c) && c.ValueKind == JsonValueKind.Array
                ? c.GetArrayLength() : 0;
        }
        catch (JsonException) { return 0; }
    }

    /// <summary>The code-unit ids of a pattern cluster's stored members: <c>[{subroutineId, subroutineName}]</c> (or bare ids).</summary>
    public static IReadOnlyList<string> MemberIds(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
            return doc.RootElement.EnumerateArray()
                .Select(m => m.ValueKind == JsonValueKind.String ? m.GetString() : Text(m, "subroutineId"))
                .Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).ToList();
        }
        catch (JsonException) { return Array.Empty<string>(); }
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
