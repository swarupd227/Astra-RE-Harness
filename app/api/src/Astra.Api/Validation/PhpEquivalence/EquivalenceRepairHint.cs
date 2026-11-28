using System.Text;
using System.Text.Json.Nodes;

namespace Astra.Api.Validation.PhpEquivalence;

/// <summary>
/// Turns a failed cross-runtime comparison into the instruction a regeneration gets. For each vector that differed, it
/// states the inputs, the session and the seeded rows, then what the original did and what the generated code did, as
/// the comparison recorded it. The original is the reference. Pure: reads only the run's stored metrics.
/// </summary>
public static class EquivalenceRepairHint
{
    public const int MaxVectors = 6;
    private const int MaxValueChars = 400;

    public static string? Build(string? metricsJson)
    {
        if (string.IsNullOrWhiteSpace(metricsJson)) return null;
        JsonNode? root;
        try { root = JsonNode.Parse(metricsJson); }
        catch (System.Text.Json.JsonException) { return null; }
        if (root?["vectors"] is not JsonArray vectors) return null;
        var failed = vectors.OfType<JsonObject>().Where(v => v["status"]?.ToString() == "FAILED").ToList();
        if (failed.Count == 0) return null;

        var routine = root["routine"]?.ToString();
        var lang = root["sourceLanguage"]?.ToString() is { Length: > 0 } l ? l.ToUpperInvariant() : "original";
        var target = root["javaTarget"] is JsonObject t ? $"{t["className"]}.{t["method"]}" : null;
        var sb = new StringBuilder();
        sb.AppendLine($"The generated code{(target is null ? "" : $" (`{target}`)")} was run beside the {lang} original{(routine is null ? "" : $" `{routine}`")} " +
                      "on the same inputs, the same session and the same seeded database rows, and it behaves differently on " +
                      $"{failed.Count} of {vectors.Count} case{(vectors.Count == 1 ? "" : "s")}. The original is the reference: change the code so it gives the same result. " +
                      "That means the same return value (return false/null where the original does, rather than throwing an exception or returning a " +
                      "wrapper object), the same values written to the session, and the same rows in the tables afterwards. " +
                      "Keep the public signature the callers and tests use unless a difference below can only be fixed by changing it, and keep every behaviour the signed spec states.");
        foreach (var v in failed.Take(MaxVectors))
        {
            sb.AppendLine();
            var label = v["label"]?.ToString();
            sb.AppendLine($"- Case {v["id"]}{(string.IsNullOrEmpty(label) ? "" : $" ({label})")}:");
            if (v["inputs"] is JsonObject inputs && inputs.Count > 0) sb.AppendLine($"  inputs: {Clip(inputs.ToJsonString())}");
            if (v["request"]?["session"] is JsonObject session && session.Count > 0) sb.AppendLine($"  session before: {Clip(session.ToJsonString())}");
            if (v["seed"] is JsonObject seed && seed.Any(kv => kv.Value is JsonArray { Count: > 0 })) sb.AppendLine($"  seeded rows: {Clip(seed.ToJsonString())}");
            if (v["reason"]?.ToString() is { Length: > 0 } reason) sb.AppendLine($"  difference: {Clip(reason)}");
            if (v["diff"]?.ToString() is { Length: > 0 } diff && diff != v["reason"]?.ToString()) sb.AppendLine($"  detail: {Clip(diff)}");
        }
        if (failed.Count > MaxVectors) sb.AppendLine().AppendLine($"({failed.Count - MaxVectors} more case(s) differ in the same run.)");
        return sb.ToString().TrimEnd();
    }

    private static string Clip(string s) => s.Length <= MaxValueChars ? s : s[..MaxValueChars] + "…";
}
