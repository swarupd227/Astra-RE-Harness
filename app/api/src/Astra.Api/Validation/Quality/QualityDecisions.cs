using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Astra.Api.Auth;
using Astra.Api.Persistence.Entities;

namespace Astra.Api.Validation.Quality;

/// <summary>
/// How a person's decision on a quality finding is matched and applied. Pure: the gate, the report and the tests
/// share it. A finding is identified by rule, file and message (digits in the message ignored, so "complexity of
/// 16" and "complexity of 17" stay the same finding); the line is left out so a small edit above it keeps the
/// decision. Only an SME or an Admin may decide, never on an AI reviewer's finding (those never block anyway), and
/// a reason of at least <see cref="MinReasonLength"/> characters is required.
/// </summary>
public static partial class QualityDecisions
{
    public const string AcceptRisk = "accept-risk";
    public const string FalsePositive = "false-positive";
    public const int MinReasonLength = 15;

    public static readonly IReadOnlyList<string> Kinds = [AcceptRisk, FalsePositive];

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    public static string FindingKey(string rule, string file, string message)
    {
        var norm = $"{rule.Trim()}|{file.Replace('\\', '/').Trim()}|{Digits().Replace(message.Trim(), "#")}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm)))[..32].ToLowerInvariant();
    }

    public static string FindingKey(QualityFinding f) => FindingKey(f.Rule, f.File, f.Message);

    /// <summary>Why a decision may not be recorded, or null when it may.</summary>
    public static string? Refusal(Persona persona, string decision, string? reason, string source)
    {
        if (persona is not (Persona.Sme or Persona.Admin))
            return "Only an SME or an Admin can accept a quality risk — the engineer who generated the code cannot waive its findings.";
        if (!Kinds.Contains(decision))
            return $"The decision must be one of: {string.Join(", ", Kinds)}.";
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < MinReasonLength)
            return $"Give a reason of at least {MinReasonLength} characters: it is shown in the quality report beside the finding.";
        if (source == "ai")
            return "AI reviewer findings are advisory and never block the gate, so there is nothing to accept; fix it or leave it.";
        return null;
    }

    /// <summary>The live decision for each finding key (the latest one not revoked).</summary>
    public static IReadOnlyDictionary<string, QualityDecision> Active(IEnumerable<QualityDecision> decisions) =>
        decisions.Where(d => d.RevokedAt is null)
            .GroupBy(d => d.FindingKey)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.DecidedAt).First());

    /// <summary>The findings that still count towards the verdict: AI findings and decided findings are left out.</summary>
    public static IReadOnlyList<QualityFinding> Counted(IReadOnlyList<QualityFinding> findings, IReadOnlyDictionary<string, QualityDecision> active) =>
        findings.Where(f => f.Source != "ai" && !active.ContainsKey(FindingKey(f))).ToList();
}
