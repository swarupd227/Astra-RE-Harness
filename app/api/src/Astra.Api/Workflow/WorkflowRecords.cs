using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Workflow;

/// <summary>
/// The decision's scope (W3): which code units the plan's waves, wave runs and the guard take in. <c>all</c> takes
/// everything; <c>modules</c> takes units whose source path starts with one of the path prefixes (or is that file);
/// <c>units</c> takes the code-unit ids recorded. Pure.
/// </summary>
public static class WorkflowScopeRules
{
    public static bool InScope(WorkflowDecision? decision, Guid unitId, string? path) =>
        decision is null || InScope(decision.ScopeKind, decision.Scope, unitId, path);

    public static bool InScope(string scopeKind, IReadOnlyList<string> scope, Guid unitId, string? path)
    {
        switch (scopeKind)
        {
            case "modules":
                var p = (path ?? "").Replace('\\', '/').TrimStart('/');
                while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
                return scope.Any(prefix =>
                    p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p, prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            case "units":
                return scope.Any(s => Guid.TryParse(s, out var g) && g == unitId);
            default:
                return true;
        }
    }
}

/// <summary>
/// Standing overrides (W3): what an Admin may grant and what a grant covers. Pure.
/// </summary>
public static class WorkflowGrants
{
    public const int DefaultHours = 24;
    public const int MaxHours = 24 * 7;
    public const string All = "all";

    /// <summary>The action keys a grant may name: "all", "specs", "plan", or one guarded action.</summary>
    public static readonly IReadOnlyList<string> Keys = new[]
    {
        All, "specs", "plan", nameof(WorkflowAction.StartWorkRun), nameof(WorkflowAction.GenerateScaffold), nameof(WorkflowAction.StartAssembly),
    };

    /// <summary>
    /// "wave runs" / "work runs" / "run_wave" → StartWorkRun; "code generation" / "generate" / "scaffold" →
    /// GenerateScaffold; "assembly" / "assemble" → StartAssembly; "specs" / "extract" → specs; "plan" → plan;
    /// empty / "all" / "everything" → all. Null when it names nothing the guard orders.
    /// </summary>
    public static string? NormaliseAction(string? raw)
    {
        var a = (raw ?? "").Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' ');
        if (a.Length == 0 || a is "all" or "everything" or "every step" or "any" or "all steps") return All;
        if (a.Contains("assembl")) return nameof(WorkflowAction.StartAssembly);
        if (a.Contains("scaffold") || a.Contains("generat") || a is "code" or "build") return nameof(WorkflowAction.GenerateScaffold);
        if (a.Contains("run") || a.Contains("wave")) return nameof(WorkflowAction.StartWorkRun);
        if (a.Contains("spec") || a.Contains("extract")) return "specs";
        if (a.Contains("plan")) return "plan";
        return null;
    }

    public static bool Covers(string grantAction, WorkflowAction action) => grantAction switch
    {
        All => true,
        "specs" => action is WorkflowAction.ExtractSpec or WorkflowAction.BulkExtract,
        "plan" => action is WorkflowAction.GeneratePlan or WorkflowAction.ApprovePlan,
        _ => string.Equals(grantAction, action.ToString(), StringComparison.OrdinalIgnoreCase),
    };

    /// <summary>"every out-of-order step", "wave and work runs", "code generation" …</summary>
    public static string Describe(string action) => action switch
    {
        All => "every out-of-order step",
        "specs" => "spec drafting",
        "plan" => "plan generation and approval",
        nameof(WorkflowAction.StartWorkRun) => "wave and work runs",
        nameof(WorkflowAction.GenerateScaffold) => "code generation",
        nameof(WorkflowAction.StartAssembly) => "assemblies",
        _ => action,
    };

    /// <summary>The newest active grant that covers the action, null when none does.</summary>
    public static WorkflowGrant? Covering(IReadOnlyList<WorkflowGrant> grants, WorkflowAction action) =>
        grants.Where(g => Covers(g.Action, action)).OrderByDescending(g => g.GrantedAt).FirstOrDefault();

    public static bool IsActive(WorkflowOverrideGrant g, DateTimeOffset now) => g.RevokedAt is null && g.ExpiresAt > now;

    public static WorkflowGrant ToGrant(WorkflowOverrideGrant g) => new(g.Id, g.Action, g.Reason, g.GrantedBy, g.GrantedAt, g.ExpiresAt);
}

/// <summary>
/// W5: which code units have an equivalence check that runs their generated package against the source — PHP converted
/// to a Java package (<c>PhpEquivalenceRunner</c>), and VBA inside a workbook converted to React + Python
/// (<c>WorkbookEquivalenceRunner</c>). The other languages' runs are smoke checks that do not exercise the package, so
/// the Verify gate does not require them. Pure.
/// </summary>
public static class EquivalenceApplicability
{
    public static bool Applies(string? sourceLanguage, string? targetStack, string? sourcePath)
    {
        var language = (sourceLanguage ?? "").Trim().ToLowerInvariant();
        var target = (targetStack ?? "").Trim().ToLowerInvariant();
        return language switch
        {
            "php" => target is "java-spring" or "angular-java",
            "vb6" => target == Validation.CompileValidator.ReactPythonStack
                     && sourcePath is not null && Office.OfficeHostContext.SplitPath(sourcePath) is not null,
            _ => false,
        };
    }
}

/// <summary>
/// W5: which code units "verify the wave" compares: those with a check whose latest code has no run that measured
/// anything (all of them with <c>rerun</c> — a newer failing run needs a new review, so accepted differences are not
/// re-run unless asked).
/// </summary>
public sealed record VerifySelection(IReadOnlyList<Guid> Run, int Applicable, int AlreadyMeasured, int NotApplicable, int WithoutCode)
{
    /// <summary>"3 of 5 code units with an equivalence check …": what the Confirm card and the result say about the rest.</summary>
    public string Describe() =>
        $"{Run.Count} of {Applicable} code unit(s) with an equivalence check to compare"
        + (AlreadyMeasured > 0 ? $"; {AlreadyMeasured} already compared on their latest code (say 'verify the wave again' to re-run them)" : "")
        + (NotApplicable > 0 ? $"; {NotApplicable} with no equivalence check for their language and target" : "")
        + (WithoutCode > 0 ? $"; {WithoutCode} without generated code" : "") + ".";
}

public static class WaveVerification
{
    public static VerifySelection Select(IReadOnlyList<Guid> units, IReadOnlyDictionary<Guid, WorkflowUnit> byId, bool rerun)
    {
        var run = new List<Guid>();
        int applicable = 0, measured = 0, notApplicable = 0, withoutCode = 0;
        foreach (var id in units.Distinct())
        {
            if (!byId.TryGetValue(id, out var u) || !u.HasCode) { withoutCode++; continue; }
            if (!u.EquivalenceApplicable) { notApplicable++; continue; }
            applicable++;
            if (rerun || !ProjectWorkflowDeriver.EqMeasured(u)) run.Add(id);
            else measured++;
        }
        return new VerifySelection(run, applicable, measured, notApplicable, withoutCode);
    }
}

/// <summary>An equivalence review: accepted deviation or must fix (W3). Pure rules.</summary>
public static class EquivalenceReviewRules
{
    public const string Accepted = "accepted";
    public const string MustFix = "must_fix";
    public const int MaxReason = 1000;

    /// <summary>The equivalence review is an SME's or an Admin's.</summary>
    public static bool MayReview(Persona p) => p is Persona.Sme or Persona.Admin;

    /// <summary>"accepted" / "accept" / "accepted deviation" / "ok" → accepted; "must fix" / "must_fix" / "fix" / "reject" → must_fix.</summary>
    public static string? NormaliseVerdict(string? raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        return v switch
        {
            "" or "accepted" or "accept" or "accepted_deviation" or "deviation" or "ok" => Accepted,
            "must_fix" or "mustfix" or "fix" or "reject" or "rejected" => MustFix,
            _ => null,
        };
    }

    public static string? ValidateReason(string? reason)
    {
        var r = (reason ?? "").Trim();
        if (r.Length < 3) return "a review needs a reason (e.g. \"Spring MVC shape; data and session effects match\")";
        if (r.Length > MaxReason) return $"the reason is at most {MaxReason} characters";
        return null;
    }
}

/// <summary>One unit's outcome of an equivalence review request.</summary>
public sealed record EquivalenceReviewOutcome(Guid UnitId, string Name, string Outcome, string? Reason = null);

/// <summary>
/// W3's workflow records: an Admin's standing overrides (grant / revoke) and the SME's or Admin's review of a code unit's
/// equivalence differences. Persona rules are enforced here, server-side, for the routes and the copilot tools alike;
/// every write is audited.
/// </summary>
public sealed class WorkflowRecordsService
{
    public const string GrantedEvent = "workflow.override_granted";
    public const string RevokedEvent = "workflow.override_revoked";
    public const string ReviewedEvent = "workflow.equivalence_reviewed";

    private readonly WorkflowNarrator? _narrator;

    public WorkflowRecordsService(WorkflowNarrator? narrator = null) => _narrator = narrator;

    // ── standing overrides ──────────────────────────────────────────────

    public async Task<(WorkflowOverrideGrant? Grant, WorkflowError? Error)> GrantAsync(
        AppDbContext db, Guid corpusId, string? action, string? reason, int? hours, DevPersonaContext actor, IAuditLogger audit,
        HttpContext? http, CancellationToken ct, DateTimeOffset? now = null)
    {
        if (actor.Persona != Persona.Admin)
            return (null, new(StatusCodes.Status403Forbidden, "auth.admin_required", "A standing override is granted by an Admin."));
        var key = WorkflowGrants.NormaliseAction(action);
        if (key is null)
            return (null, new(StatusCodes.Status400BadRequest, "workflow.grant_invalid",
                $"'{action}' is not a step the workflow orders: all, specs, plan, wave runs, code generation or assembly."));
        var why = WorkflowOverrides.Normalise(reason);
        if (why is null || why.Length < 3)
            return (null, new(StatusCodes.Status400BadRequest, "workflow.grant_invalid", "a standing override needs a reason"));
        var h = hours ?? WorkflowGrants.DefaultHours;
        if (h < 1 || h > WorkflowGrants.MaxHours)
            return (null, new(StatusCodes.Status400BadRequest, "workflow.grant_invalid", $"a standing override lasts 1 to {WorkflowGrants.MaxHours} hours"));
        if (!await db.Corpora.AsNoTracking().AnyAsync(c => c.Id == corpusId, ct))
            return (null, new(StatusCodes.Status404NotFound, "corpus.not_found", "The project was not found."));

        var at = now ?? DateTimeOffset.UtcNow;
        var row = new WorkflowOverrideGrant
        {
            Id = Guid.NewGuid(),
            CorpusId = corpusId,
            Action = key,
            Reason = why,
            GrantedBy = actor.DisplayName,
            GrantedByPersona = actor.Persona.ToString().ToLowerInvariant(),
            GrantedAt = at,
            ExpiresAt = at.AddHours(h),
        };
        db.WorkflowOverrideGrants.Add(row);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(GrantedEvent, "corpus", corpusId, actor,
            new { grantId = row.Id, action = row.Action, reason = row.Reason, hours = h, expiresAt = row.ExpiresAt }, http, ct);
        return (row, null);
    }

    /// <summary>Revoke one grant (by id) or every active grant of the project. Admin only.</summary>
    public async Task<(IReadOnlyList<WorkflowOverrideGrant> Revoked, WorkflowError? Error)> RevokeAsync(
        AppDbContext db, Guid corpusId, Guid? grantId, DevPersonaContext actor, IAuditLogger audit, HttpContext? http, CancellationToken ct,
        DateTimeOffset? now = null)
    {
        if (actor.Persona != Persona.Admin)
            return (Array.Empty<WorkflowOverrideGrant>(), new(StatusCodes.Status403Forbidden, "auth.admin_required", "A standing override is revoked by an Admin."));
        var at = now ?? DateTimeOffset.UtcNow;
        var q = db.WorkflowOverrideGrants.Where(g => g.CorpusId == corpusId && g.RevokedAt == null && g.ExpiresAt > at);
        if (grantId is { } id) q = q.Where(g => g.Id == id);
        var rows = await q.ToListAsync(ct);
        if (rows.Count == 0)
            return (rows, new(StatusCodes.Status404NotFound, "workflow.no_active_grant",
                grantId is null ? "The project has no active standing override to revoke." : "That standing override is not active (revoked, expired or not this project's)."));
        foreach (var g in rows)
        {
            g.RevokedAt = at;
            g.RevokedBy = actor.DisplayName;
        }
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(RevokedEvent, "corpus", corpusId, actor, new { grants = rows.Select(r => r.Id), actions = rows.Select(r => r.Action) }, http, ct);
        return (rows, null);
    }

    public static async Task<IReadOnlyList<WorkflowOverrideGrant>> GrantsAsync(AppDbContext db, Guid corpusId, CancellationToken ct) =>
        await db.WorkflowOverrideGrants.AsNoTracking().Where(g => g.CorpusId == corpusId).OrderByDescending(g => g.GrantedAt).ToListAsync(ct);

    // ── equivalence reviews ─────────────────────────────────────────────

    /// <summary>
    /// Record a verdict on each named unit's latest failed EQUIVALENCE run. A unit whose latest run did not fail (or
    /// never ran) is reported and not reviewed. SME or Admin.
    /// </summary>
    public async Task<(IReadOnlyList<EquivalenceReviewOutcome> Outcomes, WorkflowError? Error)> ReviewEquivalenceAsync(
        AppDbContext db, Guid corpusId, IReadOnlyList<string> units, string? verdict, string? reason, DevPersonaContext actor,
        IAuditLogger audit, HttpContext? http, CancellationToken ct)
    {
        var none = Array.Empty<EquivalenceReviewOutcome>();
        if (!EquivalenceReviewRules.MayReview(actor.Persona))
            return (none, new(StatusCodes.Status403Forbidden, "auth.sme_or_admin_required", "Equivalence differences are reviewed by an SME or an Admin."));
        var v = EquivalenceReviewRules.NormaliseVerdict(verdict);
        if (v is null)
            return (none, new(StatusCodes.Status400BadRequest, "workflow.review_invalid", $"'{verdict}' is not a verdict: accepted (an accepted deviation) or must_fix"));
        if (EquivalenceReviewRules.ValidateReason(reason) is { } bad)
            return (none, new(StatusCodes.Status400BadRequest, "workflow.review_invalid", bad));
        var asked = units.Select(u => u.Trim().Trim('`')).Where(u => u.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (asked.Count == 0)
            return (none, new(StatusCodes.Status400BadRequest, "workflow.review_invalid", "name the code units whose equivalence differences are reviewed"));
        if (asked.Count > ProjectDecisionRules.MaxUnits)
            return (none, new(StatusCodes.Status400BadRequest, "workflow.review_invalid", $"at most {ProjectDecisionRules.MaxUnits} code units at once"));
        var corpus = await db.Corpora.AsNoTracking().FirstOrDefaultAsync(c => c.Id == corpusId, ct);
        if (corpus?.LatestVersionId is not { } vid)
            return (none, new(StatusCodes.Status404NotFound, "corpus.not_found", "The project was not found."));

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
        if (unknown.Count > 0)
            return (none, new(StatusCodes.Status400BadRequest, "routine.not_found", $"No code unit of {corpus.Name} matches: {string.Join(", ", unknown.Take(10))}."));

        var ids = found.Select(x => x.Id).Distinct().ToList();
        var latest = await ProjectWorkflowService.LatestEquivalenceRunsAsync(db, ids, ct);
        var text = reason!.Trim();
        var now = DateTimeOffset.UtcNow;
        var outcomes = new List<EquivalenceReviewOutcome>();
        foreach (var u in found.GroupBy(x => x.Id).Select(g => g.First()))
        {
            if (!latest.TryGetValue(u.Id, out var run))
            {
                outcomes.Add(new(u.Id, u.Name, "skipped", "equivalence has not run on its latest code"));
                continue;
            }
            if (run.Status != "FAILED")
            {
                outcomes.Add(new(u.Id, u.Name, "skipped", $"its latest equivalence run is {run.Status.ToLowerInvariant()}, so there is no difference to review"));
                continue;
            }
            db.EquivalenceReviews.Add(new EquivalenceReview
            {
                Id = Guid.NewGuid(),
                CorpusId = corpusId,
                SubroutineId = u.Id,
                ValidationRunId = run.RunId,
                Verdict = v,
                Reason = text,
                ReviewedBy = actor.DisplayName,
                ReviewedByPersona = actor.Persona.ToString().ToLowerInvariant(),
                ReviewedAt = now,
            });
            outcomes.Add(new(u.Id, u.Name, v));
        }
        var reviewed = outcomes.Where(o => o.Outcome != "skipped").ToList();
        if (reviewed.Count == 0)
            return (outcomes, new(StatusCodes.Status409Conflict, "workflow.nothing_to_review",
                string.Join("; ", outcomes.Select(o => $"{o.Name}: {o.Reason}"))));
        var before = _narrator is null ? null : await _narrator.CaptureAsync(corpusId, ct);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(ReviewedEvent, "corpus", corpusId, actor, new
        {
            verdict = v,
            reason = text,
            units = reviewed.Select(o => o.UnitId),
            names = reviewed.Select(o => o.Name),
            runs = reviewed.Select(o => latest[o.UnitId].RunId),
            skipped = outcomes.Where(o => o.Outcome == "skipped").Select(o => o.Name),
        }, http, ct);
        _narrator?.NarrateAfter(corpusId, before);
        return (outcomes, null);
    }

    public static async Task<IReadOnlyList<EquivalenceReview>> ReviewsAsync(AppDbContext db, Guid corpusId, CancellationToken ct) =>
        await db.EquivalenceReviews.AsNoTracking().Where(r => r.CorpusId == corpusId).OrderByDescending(r => r.ReviewedAt).Take(500).ToListAsync(ct);
}

/// <summary>What a wave run with no wave named takes (W3). Pure.</summary>
/// <param name="Kind">See the constants on <see cref="WaveOrder"/>.</param>
public sealed record WaveOrderPick(string Kind, string? Message = null);

/// <summary>
/// W3: wave order for "run the next wave" (<c>run_wave</c> or <c>POST /work-runs</c> with no wave and no unit list).
/// With an approved plan the workflow's current wave is taken — the lowest wave that has not passed Verify; the next
/// one unlocks only when it has. When the current wave has nothing left for an agent (its specs wait for sign-off, its
/// build or verification needs a person), an enforced project is told why and what to do next; a log-only project
/// (every project older than W2) keeps the old behaviour — the first wave with agent work — and the run says so.
/// </summary>
public static class WaveOrder
{
    /// <summary>Take the workflow's current wave.</summary>
    public const string Current = "current";
    /// <summary>Log-only project whose current wave has nothing for an agent: the first wave with work (noted).</summary>
    public const string Fallback = "fallback";
    /// <summary>No workflow order applies (no approved plan the workflow reads): the first wave with work.</summary>
    public const string Free = "free";
    /// <summary>Every wave has passed Verify (409).</summary>
    public const string AllVerified = "wave.all_verified";
    /// <summary>Enforced project, current wave has nothing for an agent (409, with the reason and the next step).</summary>
    public const string Waiting = "wave.waiting";

    public static WaveOrderPick Pick(ProjectWorkflow? wf, bool enforce, bool currentHasAgentWork)
    {
        if (wf is null) return new(Free);
        if (wf.Scope.Kind == "complete")
            return new(AllVerified, $"Every wave of the plan has passed Verify; there is no next wave. Next step: \"{wf.NextAction.Sentence}\".");
        if (wf.Scope.Kind != "wave" || wf.Scope.WaveNumber is not { } n) return new(Free);
        if (currentHasAgentWork) return new(Current);
        var open = wf.Phases.Where(p => p.Number is >= ProjectWorkflowDeriver.Specify and <= ProjectWorkflowDeriver.Verify).FirstOrDefault(p => !p.Gate.Met);
        var gap = open?.Gate.Checks.FirstOrDefault(c => c.Required && !c.Met);
        var why = open is null ? "its gates are met" : $"{open.Title} — {gap?.Label.ToLowerInvariant() ?? open.Gate.Text}{(gap is null ? "" : $": {gap.Detail}")}";
        if (enforce)
        {
            var next = wf.NextAction.Tool == "run_wave" ? "Show the flow board" : wf.NextAction.Sentence;
            return new(Waiting,
                $"Wave {n} is the current wave and has nothing left for an agent at these stages ({why}); later waves unlock when it passes Verify. Next step: \"{next}\".");
        }
        return new(Fallback,
            $"Wave {n}, the workflow's current wave, has nothing left for an agent ({why}); the next wave with work was taken because this project's order is logged, not enforced.");
    }
}
