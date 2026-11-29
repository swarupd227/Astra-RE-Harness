using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Astra.Api.Llm;

/// <summary>
/// The archetype's dependency versions are a floor for every package generated from it. A model copies the versions it
/// has seen, so a package regenerated after the archetype moved to a fixed vite or pytest could come back with the old,
/// advisory-listed pin round after round. After generation, any dependency the archetype also pins is raised to at least
/// the archetype's version, in <c>frontend/package.json</c> and <c>backend/requirements.txt</c>; nothing is lowered and
/// nothing the archetype does not pin is touched. Pure.
/// </summary>
public static class DependencyFloor
{
    public const string PackageJson = "frontend/package.json";
    public const string Requirements = "backend/requirements.txt";

    private static readonly Regex Pin = new(@"^(?<name>[A-Za-z0-9_.\-\[\]]+)\s*==\s*(?<ver>[0-9][^\s;#]*)(?<rest>.*)$", RegexOptions.Compiled);

    /// <summary>Raises pins in <paramref name="files"/> (the package's {path, content} array) to <paramref name="reference"/>'s; returns what changed.</summary>
    public static List<string> Apply(JsonArray files, IReadOnlyDictionary<string, string> reference)
    {
        var changed = new List<string>();
        foreach (var node in files.OfType<JsonObject>())
        {
            var path = node["path"]?.GetValue<string>();
            if (path is null || node["content"]?.GetValue<string>() is not { } content || !reference.TryGetValue(path, out var refContent)) continue;
            var next = path == PackageJson ? RaisePackageJson(content, refContent, changed)
                     : path == Requirements ? RaiseRequirements(content, refContent, changed)
                     : content;
            if (!ReferenceEquals(next, content) && next != content) node["content"] = next;
        }
        return changed;
    }

    internal static string RaiseRequirements(string text, string reference, List<string> changed)
    {
        var floor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in reference.Split('\n'))
            if (Pin.Match(l.Trim()) is { Success: true } m) floor[m.Groups["name"].Value] = m.Groups["ver"].Value;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var m = Pin.Match(lines[i].Trim());
            if (!m.Success || !floor.TryGetValue(m.Groups["name"].Value, out var min) || !Older(m.Groups["ver"].Value, min)) continue;
            changed.Add($"{m.Groups["name"].Value} {m.Groups["ver"].Value} → {min}");
            lines[i] = $"{m.Groups["name"].Value}=={min}{m.Groups["rest"].Value}";
        }
        return string.Join("\n", lines);
    }

    internal static string RaisePackageJson(string text, string reference, List<string> changed)
    {
        JsonObject? pkg, refPkg;
        try { pkg = JsonNode.Parse(text) as JsonObject; refPkg = JsonNode.Parse(reference) as JsonObject; }
        catch (JsonException) { return text; }
        if (pkg is null || refPkg is null) return text;
        var touched = false;
        foreach (var section in new[] { "dependencies", "devDependencies" })
        {
            if (pkg[section] is not JsonObject deps) continue;
            var floors = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var s in new[] { "dependencies", "devDependencies" })
                if (refPkg[s] is JsonObject r)
                    foreach (var (k, v) in r) if (v?.ToString() is { } rv) floors[k] = rv;
            foreach (var name in deps.Select(kv => kv.Key).ToList())
            {
                var have = deps[name]?.ToString();
                if (have is null || !floors.TryGetValue(name, out var min) || !Older(Strip(have), Strip(min))) continue;
                changed.Add($"{name} {have} → {min}");
                deps[name] = min;
                touched = true;
            }
        }
        return touched ? pkg.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n" : text;
    }

    private static string Strip(string v) => v.TrimStart('^', '~', '=', ' ');

    /// <summary>Whether version <paramref name="a"/> is lower than <paramref name="b"/> (numeric parts; unparseable is never lower).</summary>
    internal static bool Older(string a, string b)
    {
        static int[]? Parts(string v)
        {
            var m = Regex.Match(v, @"^\d+(\.\d+)*");
            return m.Success ? m.Value.Split('.').Select(int.Parse).ToArray() : null;
        }
        var pa = Parts(a); var pb = Parts(b);
        if (pa is null || pb is null) return false;
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var x = i < pa.Length ? pa[i] : 0; var y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x < y;
        }
        return false;
    }
}
