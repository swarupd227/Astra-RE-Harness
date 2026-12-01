using Astra.Api.Conversations;
using Astra.Api.Copilot;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;

namespace Astra.Api.Workflow;

/// <summary>A change of the workflow worth telling the project's thread: one or two sentences, the next step, its chip.</summary>
public sealed record WorkflowChange(IReadOnlyList<string> Sentences, string Markdown, SuggestionDto Chip);

/// <summary>
/// W3: what the programme agent says when the workflow moves. <see cref="Compare"/> is pure: it reads the workflow
/// derived before an operation that can change it and the one derived after, and names what changed — a gate met (or no
/// longer met in the current wave), a wave passing Verify and unlocking the next, every wave verified — in one or two
/// plain sentences ending with the workflow's next step, whose sentence is also the suggestion chip. Nothing is polled:
/// the callers derive the workflow before and after the operation.
/// </summary>
public static class WorkflowNarration
{
    public static WorkflowChange? Compare(ProjectWorkflow? before, ProjectWorkflow? after)
    {
        if (before is null || after is null || before.CorpusId != after.CorpusId) return null;
        var sentences = new List<string>();
        var b = before.Scope;
        var a = after.Scope;
        var sameWave = b.Kind == a.Kind && b.WaveNumber == a.WaveNumber;

        if (b.Kind == "wave" && a.Kind == "complete")
            sentences.Add($"Wave {b.WaveNumber} passed Verify, so every wave of the plan is now verified.");
        else if (b.Kind == "wave" && a.Kind == "wave" && a.WaveNumber > b.WaveNumber)
            sentences.Add($"Wave {b.WaveNumber} passed Verify, so wave {a.WaveNumber} is unlocked.");
        else
        {
            var met = new List<WorkflowPhase>();
            var lost = new List<WorkflowPhase>();
            for (var i = 0; i < Math.Min(before.Phases.Count, after.Phases.Count); i++)
            {
                if (i == ProjectWorkflowDeriver.Close) continue;
                var was = before.Phases[i].Gate.Met;
                var now = after.Phases[i].Gate.Met;
                // Phases 4–6 are per wave: compare them only while the wave is the same one.
                var perWave = i >= ProjectWorkflowDeriver.Specify;
                if (perWave && !sameWave) continue;
                if (!was && now) met.Add(after.Phases[i]);
                else if (was && !now && perWave) lost.Add(after.Phases[i]);
            }
            var forWave = a.Kind == "wave" ? $" for wave {a.WaveNumber}" : "";
            if (met.Count == 1)
            {
                var p = met[0];
                var wave = p.Number >= ProjectWorkflowDeriver.Specify ? forWave : "";
                sentences.Add($"The {p.Title} gate is met{wave}: {LowerFirst(p.Gate.Text.TrimEnd('.'))}.");
            }
            else if (met.Count > 1)
            {
                var titles = met.Select(p => p.Title).ToList();
                var list = titles.Count == 2 ? $"{titles[0]} and {titles[1]}" : $"{string.Join(", ", titles.Take(titles.Count - 1))} and {titles[^1]}";
                sentences.Add($"The {list} gates are met{(met.Any(p => p.Number >= ProjectWorkflowDeriver.Specify) ? forWave : "")}.");
            }
            if (lost.Count > 0)
            {
                var p = lost[0];
                var gap = p.Gate.Checks.FirstOrDefault(c => c.Required && !c.Met);
                sentences.Add($"The {p.Title} gate{forWave} is no longer met" + (gap is null ? "." : $": {LowerFirst(gap.Label)} — {gap.Detail}."));
            }
        }
        // W6: the Close gate — met when the report is generated for the project's current data, lost when that data moves.
        if (before.Phases.Count > ProjectWorkflowDeriver.Close && after.Phases.Count > ProjectWorkflowDeriver.Close)
        {
            var was = before.Phases[ProjectWorkflowDeriver.Close].Gate.Met;
            var now = after.Phases[ProjectWorkflowDeriver.Close].Gate.Met;
            if (!was && now)
                sentences.Add($"Closing report version {after.ClosingReport?.Version ?? 1} is generated and every wave is verified, so the Close gate is met.");
            else if (was && !now)
                sentences.Add(after.ClosingReport is { Current: false } stale
                    ? $"The Close gate is no longer met: closing report version {stale.Version} is out of date because the project's data changed after it."
                    : "The Close gate is no longer met.");
        }
        if (sentences.Count == 0) return null;
        var kept = sentences.Take(2).ToList();
        var next = after.NextAction.Sentence;
        var markdown = $"**{after.CorpusName}** — {string.Join(" ", kept)} Next: **{next}**.";
        return new WorkflowChange(kept, markdown, Chip(after));
    }

    /// <summary>The line a finished run's summary ends with: "Next for the workflow (Build, wave 2): **Run wave 2**."</summary>
    public static string NextStepLine(ProjectWorkflow wf)
    {
        var wave = wf.Scope.Kind == "wave" && wf.CurrentPhase is >= ProjectWorkflowDeriver.Specify and <= ProjectWorkflowDeriver.Verify
            ? $", {wf.Scope.Label}" : "";
        return $"Next for the workflow ({wf.CurrentPhaseTitle}{wave}): **{wf.NextAction.Sentence}**.";
    }

    /// <summary>The next action as a suggestion chip: its text is the sentence.</summary>
    public static SuggestionDto Chip(ProjectWorkflow wf) => new(wf.NextAction.Sentence, wf.NextAction.Sentence);

    private static string LowerFirst(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];
}

/// <summary>
/// W3: derives a project's workflow before and after an operation that can change it, and when it changed posts
/// <see cref="WorkflowNarration.Compare"/>'s sentences into the project's (programme) thread as the programme agent,
/// with the workflow card and the next step as a chip. Never throws into its caller: narration is best effort.
/// </summary>
public sealed class WorkflowNarrator
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ProjectWorkflowService _workflows;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly ILogger<WorkflowNarrator> _logger;

    public const string Agent = "programme";

    public WorkflowNarrator(IServiceScopeFactory scopes, ProjectWorkflowService workflows, ILogger<WorkflowNarrator> logger,
        IHostApplicationLifetime? lifetime = null)
    {
        _scopes = scopes;
        _workflows = workflows;
        _logger = logger;
        _lifetime = lifetime;
    }

    /// <summary>The project's workflow now, in its own scope; null when there is no project or it cannot be derived.</summary>
    public async Task<ProjectWorkflow?> CaptureAsync(Guid? corpusId, CancellationToken ct)
    {
        if (corpusId is not { } id || id == Guid.Empty) return null;
        try
        {
            using var scope = _scopes.CreateScope();
            return await _workflows.GetAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Workflow narration could not derive the workflow of corpus {CorpusId}", id);
            return null;
        }
    }

    /// <summary>The workflow after an operation and what changed since <paramref name="before"/> (nothing is posted).</summary>
    public async Task<(ProjectWorkflow? After, WorkflowChange? Change)> ObserveAsync(Guid? corpusId, ProjectWorkflow? before, CancellationToken ct)
    {
        var after = await CaptureAsync(corpusId, ct);
        return (after, WorkflowNarration.Compare(before, after));
    }

    /// <summary>Post a change into the project's thread unless that thread is <paramref name="skipConversation"/>.</summary>
    public async Task PostAsync(ProjectWorkflow after, WorkflowChange change, Guid? skipConversation, CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var conversations = scope.ServiceProvider.GetRequiredService<ConversationService>();
            var thread = await conversations.EnsureProgrammeAsync(after.CorpusId, ct);
            if (thread.Id == skipConversation) return;
            await conversations.AppendAsync(new ConversationMessage
            {
                ConversationId = thread.Id,
                Role = "agent",
                Agent = Agent,
                AuthorDisplay = Narrator.AgentName(Agent),
                Markdown = change.Markdown,
                ArtifactsJson = ConversationJson.Serialize(new List<ArtifactDto> { CopilotToolRegistry.WorkflowArtifact(after) }),
                SuggestionsJson = ConversationJson.Serialize(new List<SuggestionDto> { change.Chip }),
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Workflow narration could not post for corpus {CorpusId}", after.CorpusId);
        }
    }

    /// <summary>
    /// After a synchronous operation (a decision, a deferral, a sign-off, a plan approval, an equivalence review): in
    /// the background, derive the workflow again and narrate what changed since <paramref name="before"/>.
    /// </summary>
    public void NarrateAfter(Guid? corpusId, ProjectWorkflow? before)
    {
        if (before is null || corpusId is null) return;
        var ct = _lifetime?.ApplicationStopping ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            try
            {
                var (after, change) = await ObserveAsync(corpusId, before, ct);
                if (after is not null && change is not null) await PostAsync(after, change, null, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Workflow narration failed for corpus {CorpusId}", corpusId);
            }
        }, ct);
    }
}
