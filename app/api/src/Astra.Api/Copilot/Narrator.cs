using System.Collections.Concurrent;
using System.Text.Json;
using Astra.Api.Conversations;
using Astra.Api.Llm.Schemas;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Astra.Api.Runs;
using Astra.Api.Storage;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Copilot;

/// <summary>
/// Agents narrate. The Narrator follows a tracked run on the
/// <see cref="RunEventBus"/> and posts into the run's thread: a short note at
/// stage boundaries and a real summary (with artifact card + next-step
/// chips) when the run ends. Deterministic templates — the facts come from
/// the run row / the bus, never from a model — so what it says is exactly
/// what happened.
/// </summary>
public sealed class Narrator
{
    private readonly RunEventBus _bus;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<Narrator> _logger;
    private readonly Astra.Api.Workflow.WorkflowNarrator? _workflow;
    private readonly ConcurrentDictionary<Guid, Tracked> _tracked = new();

    public sealed record Tracked(Guid RunId, Guid ConversationId, string Agent, string Kind, string Label, Guid? CorpusId, string? Persona, string? DisplayName);

    public Narrator(RunEventBus bus, IServiceScopeFactory scopeFactory, IHostApplicationLifetime lifetime, ILogger<Narrator> logger,
        Astra.Api.Workflow.WorkflowNarrator? workflow = null)
    {
        _workflow = workflow;
        _bus = bus;
        _scopeFactory = scopeFactory;
        _lifetime = lifetime;
        _logger = logger;
    }

    /// <summary>
    /// Start following a run. Idempotent per run id. A <paramref name="conversationId"/> of <see cref="Guid.Empty"/> with a
    /// <paramref name="corpusId"/> follows the run into the project's (programme) thread (W3: work runs queued without a thread).
    /// </summary>
    public void Track(Guid runId, Guid conversationId, string agent, string kind, string label, Guid? corpusId = null, string? persona = null, string? displayName = null)
    {
        var t = new Tracked(runId, conversationId, agent, kind, label, corpusId, persona, displayName);
        if (!_tracked.TryAdd(runId, t)) return;
        _ = Task.Run(() => FollowAsync(t));
    }

    public bool IsTracking(Guid runId) => _tracked.ContainsKey(runId);

    /// <summary>Runs currently being followed, grouped by agent — the rail's
    /// "who is busy" signal.</summary>
    public IReadOnlyDictionary<string, List<Tracked>> ActiveByAgent() =>
        _tracked.Values.GroupBy(t => t.Agent).ToDictionary(g => g.Key, g => g.ToList());

    private async Task FollowAsync(Tracked t)
    {
        var ct = _lifetime.ApplicationStopping;
        string? lastStage = null;
        var progressMilestone = 0;
        var acceptanceHalfway = false;
        var started = DateTimeOffset.UtcNow;
        var work = new Astra.Api.Work.WorkNarration();
        // W3: the workflow as the run starts, so its end can say what changed (a gate met, a wave unlocked) and what is next.
        Astra.Api.Workflow.ProjectWorkflow? before = null;
        try
        {
            if (t.ConversationId == Guid.Empty && t.CorpusId is { } programmeOf)
            {
                using var threadScope = _scopeFactory.CreateScope();
                var thread = await threadScope.ServiceProvider.GetRequiredService<ConversationService>().EnsureProgrammeAsync(programmeOf, ct);
                t = t with { ConversationId = thread.Id };
            }
            if (_workflow is not null && t.Kind != "ingest") before = await _workflow.CaptureAsync(t.CorpusId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Narrator could not prepare the workflow view for run {RunId}", t.RunId);
        }
        try
        {
            await foreach (var evt in _bus.SubscribeAsync(t.RunId, 0, ct))
            {
                try
                {
                    switch (evt.Type)
                    {
                        // An ingest narrates its stages only once it has been
                        // going a while: a three-file corpus is done in two
                        // seconds and nobody wants three posts about it.
                        case "stage" when t.Kind == "ingest":
                            if (evt.Stage is { Length: > 0 } && evt.Stage != lastStage)
                            {
                                lastStage = evt.Stage;
                                var sdata = ToElement(evt.Data);
                                var big = sdata.TryGetProperty("total", out var stotal) && stotal.ValueKind == JsonValueKind.Number && stotal.GetInt32() >= 50;
                                if (evt.Message is { Length: > 0 } && (big || DateTimeOffset.UtcNow - started > TimeSpan.FromSeconds(8)))
                                    await PostAsync(t, evt.Message.TrimEnd('.') + ".", null, null, ct);
                            }
                            break;
                        case "progress" when t.Kind == "ingest":
                        {
                            var pdata = ToElement(evt.Data);
                            if (evt.Stage == "parsing" && progressMilestone < 1
                                && pdata.TryGetProperty("total", out var ptotal) && pdata.TryGetProperty("done", out var pdone)
                                && ptotal.ValueKind == JsonValueKind.Number && pdone.ValueKind == JsonValueKind.Number)
                            {
                                var total = ptotal.GetInt32();
                                var done = pdone.GetInt32();
                                if (total >= 50 && done * 2 >= total)
                                {
                                    progressMilestone = 1;
                                    await PostAsync(t, $"Halfway: {done:N0} / {total:N0} files parsed.", null, null, ct);
                                }
                            }
                            break;
                        }
                        // A multi-routine run: aggregated figures, posted when something a
                        // person cares about happens (halfway, waiting on sign-off, paused).
                        case "progress" when t.Kind == "work-run":
                            if (evt.Data is Astra.Api.Work.WorkRunSnapshot snapshot && work.Next(snapshot) is { } note)
                                await PostWorkNoteAsync(t, snapshot, note, ct);
                            break;
                        // W5: acceptance tests (their own run, or part of an assembly): a halfway figure.
                        case "progress" when t.Kind is "acceptance" or "assembly" && evt.Stage == "acceptance":
                        {
                            var adata = ToElement(evt.Data);
                            if (!acceptanceHalfway && adata.TryGetProperty("total", out var atotal) && adata.TryGetProperty("done", out var adone)
                                && atotal.ValueKind == JsonValueKind.Number && adone.ValueKind == JsonValueKind.Number
                                && atotal.GetInt32() > Astra.Api.Acceptance.AcceptanceRunner.ClassesPerBatch
                                && adone.GetInt32() * 2 >= atotal.GetInt32() && adone.GetInt32() < atotal.GetInt32())
                            {
                                acceptanceHalfway = true;
                                await PostAsync(t, $"Halfway: {adone.GetInt32():N0} / {atotal.GetInt32():N0} acceptance test classes run.", null, null, ct);
                            }
                            break;
                        }
                        case "stage" when t.Kind == "pattern-analysis":
                            if (evt.Stage is { Length: > 0 } && evt.Stage != lastStage)
                            {
                                if (lastStage is not null)
                                    await PostAsync(t, $"{StageLabel(lastStage)} done — {StageLabel(evt.Stage).ToLowerInvariant()} next.", null, null, ct);
                                lastStage = evt.Stage;
                            }
                            break;
                        case "progress" when t.Kind == "pattern-analysis":
                            var data = ToElement(evt.Data);
                            if (data.TryGetProperty("total", out var totalEl) && data.TryGetProperty("done", out var doneEl)
                                && totalEl.ValueKind == JsonValueKind.Number && doneEl.ValueKind == JsonValueKind.Number)
                            {
                                var total = totalEl.GetInt32();
                                var done = doneEl.GetInt32();
                                if (total > 0 && done * 2 >= total && progressMilestone < 1)
                                {
                                    progressMilestone = 1;
                                    var propagated = data.TryGetProperty("propagated", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
                                    // `propagated` is the run-wide count of structural
                                    // duplicates decided up front, not a share of `done`
                                    // — dividing the two printed "137%" on oatpp.
                                    var dup = propagated > 0 ? $" — {propagated:N0} more are structural duplicates I won't need to read" : "";
                                    await PostAsync(t, $"Halfway: {done:N0} / {total:N0} code units surveyed{dup}.", null, null, ct);
                                }
                            }
                            break;
                        case "state":
                            var st = ToElement(evt.Data);
                            var state = st.TryGetProperty("state", out var s) ? s.GetString() : null;
                            if (state is "SUCCEEDED" or "PARTIAL" or "FAILED" or "CANCELLED" or "RESUMABLE")
                            {
                                await OnTerminalAsync(t, state, st.TryGetProperty("summary", out var sm) ? sm.GetString() : evt.Message, ct, before);
                                _tracked.TryRemove(t.RunId, out _);
                                return;
                            }
                            break;
                        case "done":
                            _tracked.TryRemove(t.RunId, out _);
                            return;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Narrator could not post for run {RunId}", t.RunId);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Narrator stopped following run {RunId}", t.RunId);
        }
        finally
        {
            _tracked.TryRemove(t.RunId, out _);
        }
    }

    private async Task OnTerminalAsync(Tracked t, string state, string? summary, CancellationToken ct, Astra.Api.Workflow.ProjectWorkflow? before = null)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var blob = scope.ServiceProvider.GetRequiredService<IBlobClient>();
        var schemas = scope.ServiceProvider.GetRequiredService<SpecSchemaProvider>();
        var conversations = scope.ServiceProvider.GetRequiredService<ConversationService>();

        var artifacts = new List<ArtifactDto>();
        var suggestions = new List<SuggestionDto>();
        string markdown;
        // An ingest of a brand-new corpus is followed in the global thread
        // (its programme thread does not exist while it runs); the summary
        // goes to the programme thread as well once the corpus is there.
        Guid? alsoTo = null;

        switch (t.Kind)
        {
            case "ingest":
            {
                var item = await LatestItemAsync(t.RunId, "ingest", ct);
                Guid? corpusId = item.TryGetProperty("corpusId", out var cidEl) && Guid.TryParse(cidEl.GetString(), out var cg) ? cg : t.CorpusId;
                var reingest = item.TryGetProperty("reingest", out var re) && re.ValueKind == JsonValueKind.True;
                var verb = reingest ? "Re-sync" : "Ingest";
                var corpus = corpusId is { } cid
                    ? await db.Corpora.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cid, ct)
                    : null;
                if (state == "SUCCEEDED" && corpus is not null)
                {
                    int N(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
                    var (_, _, statsLanguage) = await conversations.ProgrammeStatsAsync(corpus, ct);
                    var language = await conversations.DisplayLanguageAsync(corpus, statsLanguage, ct);
                    var bits = new List<string> { $"{N("fileCount"):N0} files", $"{N("totalLoc"):N0} lines", $"{N("subroutineCount"):N0} code units" };
                    if (N("carriedForwardCount") > 0) bits.Add($"{N("carriedForwardCount"):N0} specs carried forward");
                    if (N("supersededCount") > 0) bits.Add($"{N("supersededCount"):N0} superseded");
                    markdown = $"{verb} done for **{corpus.Name}**" + (string.IsNullOrWhiteSpace(language) ? "" : $" ({ConversationService.LanguageLabel(language)})") +
                               $": {string.Join(", ", bits)}." +
                               (N("warningCount") > 0 ? $" {N("warningCount"):N0} parse warning{(N("warningCount") == 1 ? " is" : "s are")} recorded on the project." : "") +
                               " Next: survey it to find the shared patterns.";
                    var (funnel, _) = await ArtifactBuilders.FunnelAsync(db, conversations, corpus, ct);
                    artifacts.Add(funnel);
                    suggestions.Add(new("Survey the programme", $"Survey the {corpus.Name} programme"));
                    suggestions.Add(new("Riskiest code units", $"Show me the riskiest code units in {corpus.Name}"));
                    suggestions.Add(new("Run an assessment", $"Run an assessment for {corpus.Name}"));
                    var programme = await conversations.EnsureProgrammeAsync(corpus.Id, ct);
                    if (programme.Id != t.ConversationId) alsoTo = programme.Id;
                }
                else
                {
                    markdown = $"{verb} of **{t.Label}** {StateWord(state)}: {summary}";
                    suggestions.Add(new("Try again", reingest ? $"Re-sync the {t.Label} programme" : $"Ingest {t.Label} again"));
                }
                break;
            }
            case "pattern-analysis":
            {
                var run = await db.PatternAnalysisRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == t.RunId, ct);
                var multi = 0;
                var singles = 0;
                if (run is not null)
                {
                    var sizes = await db.PatternClusters.AsNoTracking()
                        .Where(c => c.PatternAnalysisRunId == run.Id).Select(c => c.MemberCount).ToListAsync(ct);
                    multi = sizes.Count(s => s > 1);
                    singles = sizes.Count(s => s <= 1);
                }
                markdown = PatternAnalysisSummary(run, state, summary, multi, singles);
                if (state is "SUCCEEDED" or "PARTIAL" && t.CorpusId is { } cid)
                {
                    var grid = await ArtifactBuilders.ClusterGridAsync(db, cid, ct);
                    if (grid is { } g) artifacts.Add(g.Artifact);
                    suggestions.Add(new("Show the clusters", "Show me the pattern clusters"));
                    suggestions.Add(new("Biggest pattern first", "Which pattern has the most code units, and what would one archetype for it look like?"));
                    suggestions.Add(new("What's trivial?", "How many code units are trivial accessors, and can we skip them?"));
                }
                else if (state == "RESUMABLE")
                {
                    suggestions.Add(new("Resume the survey", "Resume the pattern analysis"));
                }
                else if (state == "FAILED")
                {
                    suggestions.Add(new("Run it again", "Run the pattern analysis again"));
                }
                break;
            }
            case "extraction":
            {
                var item = await LatestItemAsync(t.RunId, "spec", ct);
                Guid? specId = item.TryGetProperty("specId", out var sid) && Guid.TryParse(sid.GetString(), out var g) ? g : null;
                if (state == "SUCCEEDED" && specId is { } id)
                {
                    var spec = await db.Specs.AsNoTracking().Include(s => s.Subroutine).FirstOrDefaultAsync(s => s.Id == id, ct);
                    if (spec is not null)
                    {
                        var (artifact, _, claims) = await ArtifactBuilders.SpecSummaryAsync(db, schemas, spec, ct);
                        artifacts.Add(artifact);
                        int c(string s) => claims.Count(x => x.Section == s);
                        markdown = $"Spec drafted for `{spec.Subroutine?.Name ?? t.Label}` — {claims.Count} claims " +
                                   $"({c("invariants")} invariants, {c("side_effects")} side effects, {c("edge_cases")} edge cases, {c("open_questions")} open questions). " +
                                   "It's a draft until an SME signs it: route it for review when you're happy with the claims.";
                        suggestions.Add(new("Route for review", $"Route the spec for {spec.Subroutine?.Name} for review"));
                        suggestions.Add(new("Explain the claims", $"Explain the claims in the spec for {spec.Subroutine?.Name} in plain language"));
                        suggestions.Add(new("Show the source", $"Show me the source of {spec.Subroutine?.Name}"));
                    }
                    else markdown = summary ?? "Spec drafted.";
                }
                else
                {
                    markdown = $"Extraction for `{t.Label}` {StateWord(state)}: {summary}";
                    suggestions.Add(new("Try again", $"Extract the spec for {t.Label} again"));
                }
                break;
            }
            case "scaffold":
            {
                var item = await LatestItemAsync(t.RunId, "scaffold", ct);
                Guid? scaffoldId = item.TryGetProperty("scaffoldId", out var sid) && Guid.TryParse(sid.GetString(), out var g) ? g : null;
                if (state == "SUCCEEDED" && scaffoldId is { } id)
                {
                    var tree = await ArtifactBuilders.ScaffoldTreeAsync(db, blob, id, ct);
                    if (tree is { } tr) artifacts.Add(tr.Artifact);
                    markdown = summary ?? "Code generated.";
                    markdown += " Next: run the compile gate to prove it builds.";
                    suggestions.Add(new("Run the compile gate", $"Run the compile gate for {t.Label}"));
                    suggestions.Add(new("Open the code", $"Show me the generated code for {t.Label}"));
                }
                else
                {
                    markdown = $"Code generation for `{t.Label}` {StateWord(state)}: {summary}";
                    suggestions.Add(new("Try again", $"Generate the code for {t.Label} again"));
                }
                break;
            }
            case "gate":
            {
                var item = await LatestItemAsync(t.RunId, "gate", ct);
                Guid? scaffoldId = item.TryGetProperty("scaffoldId", out var sid) && Guid.TryParse(sid.GetString(), out var g) ? g : null;
                if (scaffoldId is { } id)
                {
                    var gates = await ArtifactBuilders.GateResultsAsync(db, id, ct);
                    if (gates is { } gr) artifacts.Add(gr.Artifact);
                }
                markdown = summary ?? $"Gate {StateWord(state)}.";
                if (state == "SUCCEEDED")
                {
                    suggestions.Add(new("Run the test pack", $"Run the test-pack gate for {t.Label}"));
                    suggestions.Add(new("What's left before commit?", $"What still has to pass before {t.Label} can be committed?"));
                }
                else
                {
                    // A failed gate is explained from its own log — file, line,
                    // code, message, what that usually means — and offered a
                    // regeneration that carries those errors into the prompt.
                    Guid? validationRunId = item.TryGetProperty("validationRunId", out var vr) && Guid.TryParse(vr.GetString(), out var vg) ? vg : null;
                    var run = validationRunId is { } rid
                        ? await db.ValidationRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == rid, ct)
                        : null;
                    string? log = null;
                    if (run?.LogBlobUri is { Length: > 0 } uri)
                    {
                        try { log = await blob.GetTextAsync(uri, ct); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Gate log unavailable for run {Run}", run.Id); }
                    }
                    var stage = run?.Stage ?? (item.TryGetProperty("stage", out var stEl) ? stEl.GetString() ?? "COMPILE" : "COMPILE");
                    var gateWord = stage.Replace('_', '-').ToLowerInvariant();
                    var digest = Astra.Api.Validation.GateFailureDigest.Parse(stage, log);
                    markdown = digest.ToMarkdown(t.Label, run?.Summary ?? summary);
                    suggestions.Add(new("Regenerate with the fix", $"Regenerate the code for {t.Label} with the {gateWord} errors fixed, then re-run the {gateWord} gate"));
                    suggestions.Add(new("Show the log", $"Show me the {gateWord} log for {t.Label}"));
                    suggestions.Add(new("Explain the failure", $"Explain why the {gateWord} gate failed for {t.Label} and what would fix it"));
                }
                break;
            }
            case "assembly":
            {
                var a = await db.ModuleAssemblies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == t.RunId, ct);
                if (a is null) { markdown = summary ?? "Assembly finished."; break; }
                artifacts.Add(CopilotToolRegistry.AssemblyArtifact(a));
                var left = a.ExcludedCount > 0 ? $" {a.ExcludedCount:N0} matching code unit(s) were left out — the card says why." : "";
                markdown = $"**{a.Name}**: {a.Summary}{left}";
                if (a.State == "PASSED")
                    suggestions.Add(new("What's in it?", $"Show the assembled application {a.Name}"));
                else
                {
                    suggestions.Add(new("Why did it fail?", $"Explain why the assembled application {a.Name} failed and what would fix it"));
                    if (a.ExcludedCount > 0) suggestions.Add(new("Fix the left-out units", $"Fix until green the code units left out of {a.Name}"));
                }
                if (Astra.Api.Acceptance.AcceptanceRules.ReadReport(a.AcceptanceJson) is { Status: Astra.Api.Acceptance.AcceptanceStatus.Failed })
                    suggestions.Add(new("Acceptance results", "Show the acceptance results"));
                break;
            }
            case "acceptance":
            {
                // The run's id is its own: the assembly whose report it wrote is the one carrying that run id.
                var rows = await db.ModuleAssemblies.AsNoTracking().Where(x => x.CorpusId == t.CorpusId).OrderByDescending(x => x.CreatedAt).Take(100).ToListAsync(ct);
                var a = rows.FirstOrDefault(x => Astra.Api.Acceptance.AcceptanceRules.ReadReport(x.AcceptanceJson)?.RunId == t.RunId);
                if (a is not null) artifacts.Add(CopilotToolRegistry.AssemblyArtifact(a));
                var report = Astra.Api.Acceptance.AcceptanceRules.ReadReport(a?.AcceptanceJson);
                var cost = report is { Calls: > 0 }
                    ? $" {report.Calls:N0} model call(s), ${report.CostUsd:0.00}" + (report.CacheHits > 0 ? $"; {report.CacheHits:N0} test(s) reused from the cache." : ".")
                    : report is { CacheHits: > 0 } ? $" {report.CacheHits:N0} test(s) reused from the cache; no model call." : "";
                markdown = $"**{t.Label}**: {summary}{cost}";
                if (report is { Status: Astra.Api.Acceptance.AcceptanceStatus.Failed })
                {
                    suggestions.Add(new("Acceptance results", "Show the acceptance results"));
                    if (report.Counts.NotGenerated + report.Counts.NotRun > 0) suggestions.Add(new("Run them again", "Run the acceptance tests"));
                }
                else if (state == "FAILED") suggestions.Add(new("Try again", "Run the acceptance tests"));
                break;
            }
            case "work-run":
            {
                var queue = scope.ServiceProvider.GetRequiredService<Astra.Api.Work.WorkQueue>();
                var snapshot = await queue.SnapshotAsync(t.RunId, ct);
                if (snapshot is null) { markdown = summary ?? "Run finished."; break; }
                markdown = Astra.Api.Work.WorkNarration.Final(snapshot);
                artifacts.Add(CopilotToolRegistry.WorkRunArtifact(snapshot));
                suggestions.AddRange(Astra.Api.Work.WorkNarration.FinalChips(snapshot));
                break;
            }
            case "docs":
                markdown = $"Documentation run {StateWord(state)}: {summary}";
                suggestions.Add(new("Open the docs", "Show me the generated documentation"));
                break;
            case "assessment":
            {
                var item = await LatestItemAsync(t.RunId, "assessment", ct);
                Guid? sectionId = item.TryGetProperty("sectionId", out var sid) && Guid.TryParse(sid.GetString(), out var g) ? g : null;
                var section = sectionId is { } id ? await db.DocSections.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) : null;
                var card = section is null ? null : Astra.Api.Assessment.AssessmentService.CardOf(section);
                if (state == "SUCCEEDED" && section is not null && card is { } c)
                {
                    artifacts.Add(new ArtifactDto("assessment", section.CorpusId.ToString(), c.Clone()));
                    string Str(string a, string b) => c.TryGetProperty(a, out var x) && x.TryGetProperty(b, out var y) && y.ValueKind == JsonValueKind.String ? y.GetString() ?? "" : "";
                    var mode = Str("recommendation", "mode");
                    var target = Str("recommendation", "targetStack");
                    var effortBand = Str("effort", "band");
                    var riskBand = Str("risk", "band");
                    markdown = $"Assessment ready for **{t.Label}**: effort **{effortBand}**, risk **{riskBand}** — I recommend **{mode}** on **{target}**. " +
                               Str("recommendation", "summary") + " The full write-up is in the card; open it for the fact sheet.";
                    suggestions.Add(new("Why that mode?", $"Why do you recommend {mode} for {t.Label}, and what would change the answer?"));
                    suggestions.Add(new("Riskiest code units", $"Show me the riskiest code units in {t.Label}"));
                    suggestions.Add(new("Draft the waves", $"Draft a migration plan for {t.Label}"));
                }
                else
                {
                    markdown = $"Assessment for `{t.Label}` {StateWord(state)}: {summary}";
                    suggestions.Add(new("Run it again", $"Run the assessment for {t.Label}"));
                }
                break;
            }
            default:
                markdown = $"{t.Label} {StateWord(state)}: {summary}";
                break;
        }

        // W3: the guided workflow after the run — what changed (a gate met, a wave unlocked) and the next step. A work
        // run's or an assembly's summary always ends with the workflow's next step; its sentence is the first chip.
        if (_workflow is not null && t.Kind != "ingest" && t.CorpusId is not null)
        {
            try
            {
                var (after, change) = await _workflow.ObserveAsync(t.CorpusId, before, ct);
                if (after is not null)
                {
                    var chip = Astra.Api.Workflow.WorkflowNarration.Chip(after);
                    if (change is not null)
                        markdown += "\n\n" + change.Markdown;
                    else if (t.Kind is "work-run" or "assembly" or "acceptance")
                        markdown += "\n\n" + Astra.Api.Workflow.WorkflowNarration.NextStepLine(after);
                    if (change is not null || t.Kind is "work-run" or "assembly" or "acceptance")
                    {
                        suggestions.RemoveAll(x => x.Intent == chip.Intent);
                        suggestions.Insert(0, chip);
                    }
                    if (change is not null)
                        await _workflow.PostAsync(after, change, t.ConversationId, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Narrator could not add the workflow's next step for run {RunId}", t.RunId);
            }
        }

        await PostAsync(t, markdown, artifacts, suggestions, ct, conversations);
        if (alsoTo is { } other)
            await PostAsync(t with { ConversationId = other }, markdown, artifacts, suggestions, ct, conversations);
    }

    private async Task PostWorkNoteAsync(Tracked t, Astra.Api.Work.WorkRunSnapshot snapshot, Astra.Api.Work.WorkNote note, CancellationToken ct)
    {
        var artifacts = new List<ArtifactDto>();
        if (note.ShowReviewQueue)
        {
            using var scope = _scopeFactory.CreateScope();
            var items = await scope.ServiceProvider.GetRequiredService<Astra.Api.Work.WorkRunService>()
                .ReviewQueueAsync(snapshot.CorpusId, 25, ct);
            artifacts.Add(ArtifactBuilders.ReviewQueue(snapshot.CorpusId, items));
        }
        if (note.ShowRun) artifacts.Add(CopilotToolRegistry.WorkRunArtifact(snapshot));
        await PostAsync(t, note.Markdown, artifacts, note.Chips.ToList(), ct);
    }

    private static string StageLabel(string stage) => stage switch
    {
        "survey" => "Survey",
        "extract" => "Bulk extraction",
        "cluster" => "Clustering",
        _ => stage,
    };

    private static string StateWord(string state) => state switch
    {
        "SUCCEEDED" => "finished",
        "PARTIAL" => "finished with some failures",
        "FAILED" => "failed",
        "CANCELLED" => "was cancelled",
        "RESUMABLE" => "was paused",
        _ => state.ToLowerInvariant(),
    };

    private static string PatternAnalysisSummary(PatternAnalysisRun? run, string state, string? summary, int multiMember = 0, int singletons = 0)
    {
        if (run is null) return $"Pattern analysis {StateWord(state)}. {summary}";
        var mins = run.CompletedAt is { } c ? (c - run.StartedAt).TotalMinutes : (DateTimeOffset.UtcNow - run.StartedAt).TotalMinutes;
        var took = mins < 1 ? "under a minute" : $"{mins:0.#} min";

        int surveyed = 0, propagated = 0, trivial = 0, clusters = 0, total = 0, fromSpec = 0;
        decimal cost = 0;
        try
        {
            if (run.MetricsJson is not null)
            {
                using var doc = JsonDocument.Parse(run.MetricsJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("survey", out var s))
                {
                    surveyed = Int(s, "surveyed");
                    propagated = Int(s, "propagated");
                    trivial = Int(s, "trivial");
                    total = Int(s, "total");
                    fromSpec = Int(s, "fromSpec");
                    if (s.TryGetProperty("costUsd", out var cu) && cu.ValueKind == JsonValueKind.Number) cost = cu.GetDecimal();
                }
                if (root.TryGetProperty("cluster", out var cl)) clusters = Int(cl, "clusterCount");
                if (clusters == 0) clusters = Int(root, "clusterCount");
            }
        }
        catch { /* metrics are informal */ }

        if (state is "SUCCEEDED" or "PARTIAL")
        {
            var parts = new List<string> { $"Pattern analysis {StateWord(state)} in {took}." };
            if (total > 0)
            {
                var read = surveyed + fromSpec;
                parts.Add($"{total:N0} code units: I read {read:N0}, propagated {propagated:N0} from structural duplicates and skipped {trivial:N0} trivial accessors" +
                          (cost > 0 ? $" (≈ ${cost:0.00})." : "."));
            }
            if (multiMember > 0 || singletons > 0)
                parts.Add($"**{multiMember:N0} shared patterns** (2+ code units each — the archetype candidates) and {singletons:N0} one-off code units to handle case by case.");
            else if (clusters > 0) parts.Add($"**{clusters:N0} distinct patterns** — each is a candidate archetype for the migration.");
            else if (!string.IsNullOrWhiteSpace(summary)) parts.Add(summary);
            return string.Join(" ", parts);
        }
        return $"Pattern analysis {StateWord(state)} after {took}. {summary}";
    }

    /// <summary>Case-insensitive numeric read — the run's MetricsJson is
    /// written from C# records whose casing depends on the serializer.</summary>
    private static int Int(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object) return 0;
        foreach (var p in e.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Number)
                return p.Value.TryGetInt32(out var i) ? i : (int)p.Value.GetDouble();
        return 0;
    }

    private async Task<JsonElement> LatestItemAsync(Guid runId, string kind, CancellationToken ct)
    {
        // The `item` event is in the ring buffer; replay it.
        JsonElement found = default;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await foreach (var evt in _bus.SubscribeAsync(runId, 0, cts.Token))
            {
                if (evt.Type == "item")
                {
                    var el = ToElement(evt.Data);
                    if (!el.TryGetProperty("kind", out var k) || k.GetString() == kind) found = el;
                }
                if (evt.Type == "done") break;
            }
        }
        catch (OperationCanceledException) { }
        return found.ValueKind == JsonValueKind.Undefined ? JsonDocument.Parse("{}").RootElement : found;
    }

    private async Task PostAsync(Tracked t, string markdown, List<ArtifactDto>? artifacts, List<SuggestionDto>? suggestions,
        CancellationToken ct, ConversationService? conversations = null)
    {
        IServiceScope? scope = null;
        try
        {
            if (conversations is null)
            {
                scope = _scopeFactory.CreateScope();
                conversations = scope.ServiceProvider.GetRequiredService<ConversationService>();
            }
            await conversations.AppendAsync(new ConversationMessage
            {
                ConversationId = t.ConversationId,
                Role = "agent",
                Agent = t.Agent,
                Persona = t.Persona,
                AuthorDisplay = AgentName(t.Agent),
                Markdown = markdown,
                ArtifactsJson = ConversationJson.Serialize(artifacts ?? new()),
                SuggestionsJson = ConversationJson.Serialize(suggestions ?? new()),
                RunId = t.RunId,
            }, ct);
        }
        finally
        {
            scope?.Dispose();
        }
    }

    public static string AgentName(string agent) => agent switch
    {
        "orchestrator" => "Astra",
        _ => char.ToUpperInvariant(agent[0]) + agent[1..],
    };

    private static JsonElement ToElement(object? data) =>
        data is JsonElement je ? je : JsonSerializer.SerializeToElement(data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
}
