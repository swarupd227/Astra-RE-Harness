using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Astra.Api.Workflow;

/// <summary>
/// W6: one hash over everything a closing report reports on, as the workflow snapshot holds it. A report stores the
/// fingerprint of the data it was generated from; while the project still gives the same one the report is current,
/// and the first change makes it out of date. Pure and order-independent.
///
/// Deliberately left out: the report itself, the standing grants that are active "now" and the global kill switch
/// (both change with the clock or the deployment, not with the project's data), and the model ledger (its cost lines
/// are a statement as at generation time; a chat turn must not make a report stale). Grants as records are in
/// <see cref="WorkflowSnapshot.DataRevision"/>.
/// </summary>
public static class ClosingFingerprint
{
    public static string Of(WorkflowSnapshot s)
    {
        var b = new StringBuilder();
        void Line(params object?[] parts) =>
            b.AppendLine(string.Join('|', parts.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture) ?? "")));

        Line("v1", s.CorpusId, s.CorpusName, s.CorpusState, s.HasVersion, s.FileCount, s.RoutineCount, s.ExpectedCountKeys);
        Line("analysis", s.PatternRunState, s.ClusterCount, s.RequirementCount);
        foreach (var (kind, n) in s.DocCounts.OrderBy(x => x.Key, StringComparer.Ordinal)) Line("doc", kind, n);
        Line("settings", s.TargetStack, s.DefaultTarget, s.ThresholdPercent, s.EnforceProject, s.OverrideCount);
        if (s.Decision is { } d) Line("decision", d.Id, d.Version, d.TargetStack, d.Mode, d.ScopeKind, string.Join(',', d.Scope), d.UseTemplates);
        if (s.Templates is { } t) Line("templates", t.MultiMemberPatterns, t.Proposed, t.Approved);
        if (s.Plan is { } p)
        {
            Line("plan", p.Id, p.Status);
            foreach (var w in p.Waves.OrderBy(w => w.Number))
                Line("wave", w.Id, w.Number, w.Name, string.Join(',', w.UnitIds.OrderBy(x => x)));
        }
        foreach (var u in s.Units.OrderBy(u => u.Id))
            Line("unit", u.Id, u.Name, u.SpecState, u.HasCode, u.Compile, u.TestPack, u.Equivalence, u.EquivalenceReview, u.EquivalenceApplicable);
        foreach (var a in s.Assemblies.OrderBy(a => a.Id))
        {
            Line("assembly", a.Id, a.WaveId, a.State, a.Compile, a.Tests, a.TestsTotal, a.TestsFailed, a.UnitCount, a.TargetStack);
            if (a.Acceptance is { } x)
                Line("acceptance", x.Status, x.Requirements, x.Covered, x.Passed, x.Failed, x.NotCompiled, x.NotRun, x.NotGenerated, x.NotCovered);
        }
        foreach (var (unit, reason) in s.Deferred.OrderBy(x => x.Key)) Line("deferred", unit, reason);
        Line("outofscope", string.Join(',', s.OutOfScope.OrderBy(x => x)));
        Line("revision", s.DataRevision);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(b.ToString()))).ToLowerInvariant();
    }
}
