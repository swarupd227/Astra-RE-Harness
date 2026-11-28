using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Validation.Quality;

/// <summary>
/// Records and revokes people's decisions on quality findings (<see cref="QualityDecisions"/> holds the rules). A
/// decision names a finding of the package's latest quality run by rule and file (a file name alone is enough when
/// it is unique; a line narrows it): every distinct finding that matches gets its own decision, audited. Nothing is
/// ever deleted — a revoked decision keeps its row with who revoked it and why.
/// </summary>
public sealed class QualityDecisionService
{
    private readonly AppDbContext _db;
    private readonly IAuditLogger _audit;

    public QualityDecisionService(AppDbContext db, IAuditLogger audit)
    {
        _db = db;
        _audit = audit;
    }

    public sealed record Outcome(IReadOnlyList<QualityDecision> Recorded, string? ErrorCode, string? Error, int Status);

    public async Task<IReadOnlyList<QualityDecision>> ListAsync(Guid scaffoldId, CancellationToken ct) =>
        await _db.QualityDecisions.AsNoTracking().Where(d => d.ScaffoldId == scaffoldId)
            .OrderByDescending(d => d.DecidedAt).ToListAsync(ct);

    public async Task<Outcome> RecordAsync(Guid scaffoldId, string rule, string file, int? line, string decision, string? reason,
        DevPersonaContext actor, CancellationToken ct)
    {
        var run = await _db.ValidationRuns.AsNoTracking()
            .Where(r => r.ScaffoldId == scaffoldId && r.Stage == QualityValidator.Stage && r.MetricsJson != null)
            .OrderByDescending(r => r.StartedAt).FirstOrDefaultAsync(ct);
        if (run is null)
            return new([], "quality.not_run", "The quality gate has not run on this code yet, so there is no finding to decide on.", 404);
        var matches = Match(QualityTriageService.ReadFindings(run.MetricsJson), rule, file, line);
        if (matches.Count == 0)
            return new([], "quality.finding_not_found", $"The latest quality run has no {rule} finding in {file}{(line is { } l ? $" at line {l}" : "")}.", 404);
        var source = matches.All(m => m.Source == "ai") ? "ai" : "rule";
        if (QualityDecisions.Refusal(actor.Persona, decision, reason, source) is { } refusal)
            return new([], actor.Persona is Persona.Sme or Persona.Admin ? "quality.decision_invalid" : "auth.sme_or_admin_required", refusal,
                actor.Persona is Persona.Sme or Persona.Admin ? 400 : 403);

        var recorded = new List<QualityDecision>();
        foreach (var f in matches.Where(m => m.Source != "ai").GroupBy(m => m.Key).Select(g => g.First()))
        {
            var d = new QualityDecision
            {
                Id = Guid.NewGuid(), ScaffoldId = scaffoldId, FindingKey = f.Key, Rule = f.Rule, File = f.File, Line = f.Line,
                Message = f.Message, Severity = f.Severity, Decision = decision, Reason = reason!.Trim(),
                DecidedBy = actor.DisplayName, DecidedByPersona = actor.Persona.ToString().ToLowerInvariant(),
                DecidedAt = DateTimeOffset.UtcNow, ValidationRunId = run.Id,
            };
            _db.QualityDecisions.Add(d);
            recorded.Add(d);
        }
        await _db.SaveChangesAsync(ct);
        foreach (var d in recorded)
            await _audit.LogAsync("quality.decision.recorded", "scaffold", scaffoldId, actor,
                payload: new { decisionId = d.Id, d.Rule, d.File, d.Line, d.Severity, d.Decision, d.Reason, runId = run.Id }, ct: ct);
        return new(recorded, null, null, 200);
    }

    public async Task<Outcome> RevokeAsync(Guid decisionId, string? reason, DevPersonaContext actor, CancellationToken ct)
    {
        if (actor.Persona is not (Persona.Sme or Persona.Admin))
            return new([], "auth.sme_or_admin_required", "Only an SME or an Admin can revoke a quality decision.", 403);
        var d = await _db.QualityDecisions.FirstOrDefaultAsync(x => x.Id == decisionId, ct);
        if (d is null) return new([], "quality.decision_not_found", "No such decision.", 404);
        if (d.RevokedAt is not null) return new([d], null, null, 200);
        d.RevokedAt = DateTimeOffset.UtcNow;
        d.RevokedBy = actor.DisplayName;
        d.RevokeReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        await _db.SaveChangesAsync(ct);
        await _audit.LogAsync("quality.decision.revoked", "scaffold", d.ScaffoldId, actor,
            payload: new { decisionId = d.Id, d.Rule, d.File, reason = d.RevokeReason }, ct: ct);
        return new([d], null, null, 200);
    }

    /// <summary>The findings a person means by rule + file (+ line): rule case-insensitive, file by full path or a
    /// unique trailing part ("service.py" for backend/app/service.py).</summary>
    internal static IReadOnlyList<QualityTriageService.RunFinding> Match(
        IReadOnlyList<QualityTriageService.RunFinding> findings, string rule, string file, int? line)
    {
        var byRule = findings.Where(f => string.Equals(f.Rule, rule.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        var want = file.Replace('\\', '/').Trim().TrimStart('/');
        var exact = byRule.Where(f => string.Equals(f.File, want, StringComparison.Ordinal)).ToList();
        var chosen = exact.Count > 0 ? exact : byRule.Where(f => f.File.EndsWith("/" + want, StringComparison.Ordinal)).ToList();
        if (chosen.Select(f => f.File).Distinct().Count() > 1) return [];
        return line is { } l ? chosen.Where(f => f.Line == l).ToList() : chosen;
    }
}
