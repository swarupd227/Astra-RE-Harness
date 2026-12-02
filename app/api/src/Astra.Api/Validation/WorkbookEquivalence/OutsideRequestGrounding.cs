using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Astra.Api.Validation.WorkbookEquivalence;

/// <summary>
/// An <c>outside_requests</c> claim stays on a spec only when the evidence says the routine sends that request: its own
/// lines open or send an HTTP object, or it calls (directly or through other routines) one whose lines do. A routine that
/// only builds the body and returns it sends nothing, and its claim would make the equivalence gate expect a request
/// from code that never makes one. Pure: the caller supplies the routine's lines and a way to read a callee's lines.
/// </summary>
public static class OutsideRequestGrounding
{
    private static readonly Regex Sends = new(@"\.\s*(?:Send|Open)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>True when the lines open or send an HTTP object (<c>http.Open "POST", …</c>, <c>.Send body</c>).</summary>
    public static bool SendsRequest(string? lines) => lines is not null && Sends.IsMatch(lines);

    /// <summary>
    /// The spec with its outside_requests claims removed when the routine neither sends nor calls a sender, or null when it
    /// keeps them (or has none). <paramref name="callees"/> gives a routine's direct callees' names;
    /// <paramref name="linesOf"/> a routine's own lines by name (null when unknown).
    /// </summary>
    public static JsonElement? Ground(JsonElement spec, string unitLines, IReadOnlyCollection<string> directCallees,
        Func<string, IReadOnlyCollection<string>> callees, Func<string, string?> linesOf, int maxDepth = 6)
    {
        if (spec.ValueKind != JsonValueKind.Object || !spec.TryGetProperty("outside_requests", out var osr)
            || osr.ValueKind != JsonValueKind.Array || osr.GetArrayLength() == 0) return null;
        if (SendsRequest(unitLines)) return null;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var frontier = new Queue<(string Name, int Depth)>(directCallees.Select(c => (c, 1)));
        while (frontier.Count > 0)
        {
            var (name, depth) = frontier.Dequeue();
            if (!seen.Add(name)) continue;
            var lines = linesOf(name);
            if (lines is null) return null;                     // a callee we cannot read: keep the claim rather than guess
            if (SendsRequest(lines)) return null;
            if (depth < maxDepth) foreach (var c in callees(name)) frontier.Enqueue((c, depth + 1));
        }

        var node = JsonNode.Parse(spec.GetRawText())!.AsObject();
        node["outside_requests"] = new JsonArray();
        return JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();
    }
}
