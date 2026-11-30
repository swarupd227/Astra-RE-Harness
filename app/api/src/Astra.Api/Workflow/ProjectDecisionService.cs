using System.Text.Json;
using Astra.Api.Artefacts;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Workflow;

/// <summary>A refused workflow write (decision, deferral): HTTP status, a stable code and a sentence.</summary>
public sealed record WorkflowError(int Status, string Code, string Message)
{
    public IResult ToHttpResult() => Results.Json(new { error = new { code = Code, message = Message } }, statusCode: Status);
}

/// <summary>What an Admin decides in phase 2 (the route body and the copilot tool's input).</summary>
/// <param name="Mode">canonical (default) or faithful / 1:1.</param>
/// <param name="Modules">Path prefixes in scope (e.g. <c>application/model/</c>); exclusive with <paramref name="Units"/>.</param>
/// <param name="Units">Code-unit ids or exact names in scope; exclusive with <paramref name="Modules"/>.</param>
public sealed record DecisionInput(
    string? TargetStack,
    string? Mode = null,
    IReadOnlyList<string>? Modules = null,
    IReadOnlyList<string>? Units = null,
    bool? UseTemplates = null,
    string? Rationale = null);

public sealed record NormalisedDecision(
    string TargetStack, string Mode, string ScopeKind, IReadOnlyList<string> Scope, bool UseTemplates, string Rationale);

/// <summary>The rules of a decision and a deferral, without I/O (tested).</summary>
public static class ProjectDecisionRules
{
    public const int MaxModules = 50;
    public const int MaxUnits = 500;
    public const int MaxRationale = 2000;
    public const int MaxDeferReason = 1000;

    /// <summary>The decision is recorded by an Admin (plan: "decision signed by an Admin").</summary>
    public static bool MayDecide(Persona p) => p == Persona.Admin;

    /// <summary>A unit is deferred out of Specify by the SME who reviews it, or by an Admin.</summary>
    public static bool MayDefer(Persona p) => p is Persona.Sme or Persona.Admin;

    private static readonly HashSet<string> Faithful = new(StringComparer.OrdinalIgnoreCase)
    {
        "faithful", "1:1", "1-1", "one-to-one", "one to one", "like-for-like", "like for like", "faithful-1to1",
    };

    /// <summary>
    /// Normalise a decision: the stack (a phrase such as "Java Spring" becomes <c>java-spring</c>; empty or "default"
    /// takes <paramref name="defaultTarget"/>), the mode (faithful 1:1 targets .NET 10 and is recorded as
    /// <c>dotnet10-faithful</c>), the scope (modules or units, not both; neither = the whole project).
    /// </summary>
    public static (NormalisedDecision? Decision, IReadOnlyList<string> Errors) Validate(DecisionInput input, string? defaultTarget)
    {
        var errors = new List<string>();
        var target = Copilot.CopilotToolRegistry.NormaliseTarget(input.TargetStack) ?? defaultTarget;
        var modeRaw = (input.Mode ?? "").Trim();
        var mode = modeRaw.Length == 0 || modeRaw.Equals("canonical", StringComparison.OrdinalIgnoreCase) ? "canonical"
            : Faithful.Contains(modeRaw) ? "faithful"
            : null;
        if (mode is null) errors.Add($"mode '{modeRaw}' is not a mode: canonical or faithful (1:1)");

        if (string.IsNullOrWhiteSpace(target)) errors.Add("name the target stack (e.g. java-spring, dotnet10, react-python)");
        else if (mode == "faithful")
        {
            if (target is "dotnet10" or Llm.FaithfulConversion.Stack) target = Llm.FaithfulConversion.Stack;
            else errors.Add($"the faithful 1:1 mode converts to .NET 10 only, not {target}");
        }
        if (target is not null && !Llm.TargetStacks.IsKnown(target))
            errors.Add($"'{input.TargetStack}' is not a target stack (e.g. java-spring, dotnet10, dotnet8, react-python)");

        var modules = (input.Modules ?? Array.Empty<string>()).Select(NormaliseModule).Where(m => m.Length > 0)
            .Distinct(StringComparer.Ordinal).ToList();
        var units = (input.Units ?? Array.Empty<string>()).Select(u => u.Trim()).Where(u => u.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (modules.Count > 0 && units.Count > 0) errors.Add("the scope is a list of modules or a list of code units, not both");
        if (modules.Count > MaxModules) errors.Add($"at most {MaxModules} modules");
        if (modules.Any(m => m.Length > 200)) errors.Add("a module path is at most 200 characters");
        if (units.Count > MaxUnits) errors.Add($"at most {MaxUnits} code units");

        var rationale = (input.Rationale ?? "").Trim();
        if (rationale.Length > MaxRationale) errors.Add($"the rationale is at most {MaxRationale} characters");

        if (errors.Count > 0) return (null, errors);
        var (kind, scope) = modules.Count > 0 ? ("modules", (IReadOnlyList<string>)modules)
            : units.Count > 0 ? ("units", units)
            : ("all", Array.Empty<string>());
        return (new NormalisedDecision(target!, mode!, kind, scope, input.UseTemplates ?? false, rationale), Array.Empty<string>());
    }

    /// <summary>"application\model" → "application/model/"; leading "./" and "/" dropped.</summary>
    public static string NormaliseModule(string raw)
    {
        var m = (raw ?? "").Trim().Trim('`', '"', '\'').Replace('\\', '/');
        while (m.StartsWith("./", StringComparison.Ordinal)) m = m[2..];
        m = m.TrimStart('/');
        if (m.Length == 0) return "";
        return m.EndsWith('/') || Path.HasExtension(m) ? m : m + "/";
    }

    public static string? ValidateDeferReason(string? reason)
    {
        var r = (reason ?? "").Trim();
        if (r.Length < 3) return "a deferral needs a reason (why this code unit leaves the wave)";
        if (r.Length > MaxDeferReason) return $"the reason is at most {MaxDeferReason} characters";
        return null;
    }
}

/// <summary>
/// Writes the workflow's own records: the Admin's phase-2 decision (history kept; recording it also sets the
/// project's target stack) and per-unit deferrals out of Specify. Persona rules are enforced here, server-side, for the
/// route and the copilot tool alike.
/// </summary>
public sealed class ProjectDecisionService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly WorkflowNarrator? _narrator;

    public ProjectDecisionService(WorkflowNarrator? narrator = null) => _narrator = narrator;

    public async Task<(ProjectDecision? Decision, WorkflowError? Error)> RecordAsync(
        AppDbContext db, Guid corpusId, DecisionInput input, DevPersonaContext actor, IAuditLogger audit, HttpContext? http, CancellationToken ct)
    {
        if (!ProjectDecisionRules.MayDecide(actor.Persona))
            return (null, new(StatusCodes.Status403Forbidden, "auth.admin_required", "The project decision is recorded by an Admin."));
        var corpus = await db.Corpora.FirstOrDefaultAsync(c => c.Id == corpusId, ct);
        if (corpus is null) return (null, new(StatusCodes.Status404NotFound, "corpus.not_found", "The project was not found."));

        var settings = ProjectSettings.Parse(corpus.SettingsJson);
        var language = corpus.LatestVersionId is { } vid
            ? await (from s in db.Subroutines.AsNoTracking()
                     join f in db.SourceFiles.AsNoTracking() on s.SourceFileId equals f.Id
                     where f.SourceVersionId == vid
                     group s by s.SourceLanguage into g
                     orderby g.Count() descending
                     select g.Key).FirstOrDefaultAsync(ct)
            : null;
        var (decision, errors) = ProjectDecisionRules.Validate(input, settings.TargetStack ?? Llm.TargetStacks.DefaultFor(language));
        if (decision is null)
            return (null, new(StatusCodes.Status400BadRequest, "workflow.decision_invalid", string.Join("; ", errors)));

        var scope = decision.Scope;
        if (decision.ScopeKind == "units")
        {
            var (ids, unknown) = await ResolveUnitsAsync(db, corpus, decision.Scope, ct);
            if (unknown.Count > 0)
                return (null, new(StatusCodes.Status400BadRequest, "routine.not_found",
                    $"No code unit of {corpus.Name} matches: {string.Join(", ", unknown.Take(10))}."));
            scope = ids.Select(i => i.ToString()).ToList();
        }

        var before = _narrator is null ? null : await _narrator.CaptureAsync(corpusId, ct);
        var now = DateTimeOffset.UtcNow;
        var previous = await db.ProjectDecisions.Where(d => d.CorpusId == corpusId && d.SupersededAt == null).ToListAsync(ct);
        var version = (await db.ProjectDecisions.Where(d => d.CorpusId == corpusId).MaxAsync(d => (int?)d.Version, ct) ?? 0) + 1;
        var row = new ProjectDecision
        {
            Id = Guid.NewGuid(),
            CorpusId = corpusId,
            Version = version,
            TargetStack = decision.TargetStack,
            Mode = decision.Mode,
            ScopeKind = decision.ScopeKind,
            ScopeJson = JsonSerializer.Serialize(scope, Json),
            UseTemplates = decision.UseTemplates,
            Rationale = decision.Rationale,
            DecidedBy = actor.DisplayName,
            DecidedByPersona = actor.Persona.ToString().ToLowerInvariant(),
            DecidedAt = now,
        };
        foreach (var p in previous)
        {
            p.SupersededAt = now;
            p.SupersededBy = row.Id;
        }
        db.ProjectDecisions.Add(row);
        // Recording the decision also sets the project's target: specs are drafted and code generated for it.
        var previousTarget = settings.TargetStack;
        corpus.SettingsJson = (settings with { TargetStack = decision.TargetStack }).ToJson();
        await db.SaveChangesAsync(ct);

        await audit.LogAsync("workflow.decision_recorded", "corpus", corpusId, actor, new
        {
            decisionId = row.Id,
            version,
            targetStack = row.TargetStack,
            previousTargetStack = previousTarget,
            mode = row.Mode,
            scopeKind = row.ScopeKind,
            scopeCount = scope.Count,
            useTemplates = row.UseTemplates,
            rationale = row.Rationale,
            superseded = previous.Select(p => p.Id),
        }, http, ct);
        _narrator?.NarrateAfter(corpusId, before);
        return (row, null);
    }

    public async Task<IReadOnlyList<WorkflowDecision>> HistoryAsync(AppDbContext db, Guid corpusId, CancellationToken ct) =>
        (await db.ProjectDecisions.AsNoTracking().Where(d => d.CorpusId == corpusId)
            .OrderByDescending(d => d.DecidedAt).ToListAsync(ct))
        .Select(ProjectWorkflowService.ToDecision).ToList();

    /// <summary>Defer code units out of the Specify gate with a reason. SME or Admin.</summary>
    public async Task<(int Deferred, IReadOnlyList<string> Names, WorkflowError? Error)> DeferAsync(
        AppDbContext db, Guid corpusId, IReadOnlyList<string> units, string? reason, DevPersonaContext actor, IAuditLogger audit,
        HttpContext? http, CancellationToken ct)
    {
        if (!ProjectDecisionRules.MayDefer(actor.Persona))
            return (0, Array.Empty<string>(), new(StatusCodes.Status403Forbidden, "auth.sme_or_admin_required", "Code units are deferred by an SME or an Admin."));
        if (ProjectDecisionRules.ValidateDeferReason(reason) is { } bad)
            return (0, Array.Empty<string>(), new(StatusCodes.Status400BadRequest, "workflow.defer_invalid", bad));
        var asked = units.Select(u => u.Trim()).Where(u => u.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (asked.Count == 0)
            return (0, Array.Empty<string>(), new(StatusCodes.Status400BadRequest, "workflow.defer_invalid", "name the code units to defer"));
        if (asked.Count > ProjectDecisionRules.MaxUnits)
            return (0, Array.Empty<string>(), new(StatusCodes.Status400BadRequest, "workflow.defer_invalid", $"at most {ProjectDecisionRules.MaxUnits} code units at once"));
        var corpus = await db.Corpora.AsNoTracking().FirstOrDefaultAsync(c => c.Id == corpusId, ct);
        if (corpus is null) return (0, Array.Empty<string>(), new(StatusCodes.Status404NotFound, "corpus.not_found", "The project was not found."));

        var (ids, unknown) = await ResolveUnitsAsync(db, corpus, asked, ct);
        if (unknown.Count > 0)
            return (0, Array.Empty<string>(), new(StatusCodes.Status400BadRequest, "routine.not_found",
                $"No code unit of {corpus.Name} matches: {string.Join(", ", unknown.Take(10))}."));

        var before = _narrator is null ? null : await _narrator.CaptureAsync(corpusId, ct);
        var now = DateTimeOffset.UtcNow;
        var text = reason!.Trim();
        foreach (var old in await db.WorkflowDeferrals.Where(d => d.CorpusId == corpusId && d.LiftedAt == null && ids.Contains(d.SubroutineId)).ToListAsync(ct))
            old.LiftedAt = now;
        db.WorkflowDeferrals.AddRange(ids.Select(id => new WorkflowDeferral
        {
            Id = Guid.NewGuid(),
            CorpusId = corpusId,
            SubroutineId = id,
            Reason = text,
            DeferredBy = actor.DisplayName,
            DeferredByPersona = actor.Persona.ToString().ToLowerInvariant(),
            DeferredAt = now,
        }));
        await db.SaveChangesAsync(ct);
        var names = await db.Subroutines.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => s.Name).ToListAsync(ct);
        await audit.LogAsync("workflow.units_deferred", "corpus", corpusId, actor, new { units = ids, names, reason = text }, http, ct);
        _narrator?.NarrateAfter(corpusId, before);
        return (ids.Count, names, null);
    }

    /// <summary>Ids or exact names (case-insensitive) of code units in the project's latest version.</summary>
    private static async Task<(List<Guid> Ids, List<string> Unknown)> ResolveUnitsAsync(
        AppDbContext db, Corpus corpus, IReadOnlyList<string> asked, CancellationToken ct)
    {
        if (corpus.LatestVersionId is not { } vid) return (new(), asked.ToList());
        var guids = asked.Select(a => Guid.TryParse(a, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
        var lower = asked.Where(a => !Guid.TryParse(a, out _)).Select(a => a.ToLowerInvariant()).ToList();
        var found = await (
            from s in db.Subroutines.AsNoTracking()
            join f in db.SourceFiles.AsNoTracking() on s.SourceFileId equals f.Id
            where f.SourceVersionId == vid && (guids.Contains(s.Id) || lower.Contains(s.Name.ToLower()))
            select new { s.Id, s.Name }).ToListAsync(ct);
        var unknown = asked.Where(a => Guid.TryParse(a, out var g)
            ? found.All(x => x.Id != g)
            : found.All(x => !string.Equals(x.Name, a, StringComparison.OrdinalIgnoreCase))).ToList();
        return (found.Select(x => x.Id).Distinct().ToList(), unknown);
    }
}
