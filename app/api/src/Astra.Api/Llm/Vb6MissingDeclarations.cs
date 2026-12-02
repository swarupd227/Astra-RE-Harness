using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Astra.Api.Llm;

/// <summary>
/// A converted VB6 unit often uses names it never got declared: a routine or global of another module the model did
/// not stub (<c>FileExists</c> in cAP_File.bas), or one of the unit's own module-level constants a part dropped
/// (<c>SUPER_DELUXE_SPEC_FILE</c>). Both are known exactly — the project symbol table lists every public member of
/// every module with its VB6 declaration, and the unit's own source has its declarations section — so they are added
/// deterministically: another module's member to that module's stub class (as a stub, like the model's own), the
/// unit's own constant or variable to a partial file of the unit's class. Pure.
/// </summary>
public static class Vb6MissingDeclarations
{
    public sealed record Declaration(string Owner, string Kind, string Name, string Vb6);

    /// <summary>The PROJECT SYMBOLS text (as <see cref="Vb6ProjectSymbols.RenderFor"/> writes it) read back.</summary>
    public static IReadOnlyList<Declaration> ParseSymbols(string? symbolsText)
    {
        var result = new List<Declaration>();
        if (string.IsNullOrWhiteSpace(symbolsText)) return result;
        string? owner = null;
        foreach (var raw in symbolsText.Replace("\r\n", "\n").Split('\n'))
        {
            var o = Regex.Match(raw, @"^- (module|class|form) `(?<o>[^`]+)`:");
            if (o.Success) { owner = o.Groups[1].Value == "module" ? o.Groups["o"].Value : null; continue; }
            if (owner is null) continue;   // only modules: their public members are reachable without an object
            var m = Regex.Match(raw, @"^\s+- (?<k>routine|variable|constant) `(?<n>[^`]+)` — `(?<d>.+)`\s*$");
            if (m.Success) result.Add(new Declaration(owner, m.Groups["k"].Value, m.Groups["n"].Value, m.Groups["d"].Value));
        }
        return result;
    }

    /// <summary>The unit's own module-level constants and variables, from its VB6 declarations section.</summary>
    public static IReadOnlyList<Declaration> OwnDeclarations(string unitSource, string className)
    {
        var result = new List<Declaration>();
        foreach (var raw in unitSource.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (Regex.IsMatch(line, @"^(Public |Private |Friend )?(Static )?(Sub|Function|Property) ", RegexOptions.IgnoreCase)) break;
            var c = Regex.Match(line, @"^(?:(?:Public|Global|Private)\s+)?Const\s+(?<n>\w+)", RegexOptions.IgnoreCase);
            if (c.Success) { result.Add(new Declaration(className, "constant", c.Groups["n"].Value, line)); continue; }
            var v = Regex.Match(line, @"^(?:Public|Global|Private|Dim)\s+(?<n>\w+)[%&$!#@]?(\(.*?\))?\s+As\s+", RegexOptions.IgnoreCase);
            if (v.Success) result.Add(new Declaration(className, "variable", v.Groups["n"].Value, line));
        }
        return result;
    }

    /// <summary>
    /// Adds a declaration for every name the package's code uses but nothing in it declares and the symbol table (or
    /// the unit's own declarations) knows. Returns the package with the added stub/partial files (and members added to
    /// existing stub classes); unchanged when nothing is missing.
    /// </summary>
    public static List<FaithfulConversion.PackageFile> Fill(
        IReadOnlyList<FaithfulConversion.PackageFile> files, string? symbolsText, string unitSource, string className, bool isModule)
    {
        // A module's own declarations are static members of its class; a class or form's are instance members, which a
        // static partial file cannot restore — those are left to the repair.
        var known = ParseSymbols(symbolsText).Concat(isModule ? OwnDeclarations(unitSource, className) : [])
            .GroupBy(d => d.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        if (known.Count == 0) return files.ToList();

        // A name counts as declared only where it would resolve: in its owning module's class, in the unit's own class,
        // or in another module class / Globals (which a using static would make ambiguous). The same name on an
        // unrelated type (FileSystemObject.FileExists) does not declare mApFile.FileExists.
        var typeNames = new HashSet<string>(StringComparer.Ordinal);
        var membersOf = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        void AddMember(SyntaxNode n, string name)
        {
            var owner = n.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text;
            if (owner is null) return;
            (membersOf.TryGetValue(owner, out var s) ? s : membersOf[owner] = new(StringComparer.Ordinal)).Add(name);
        }
        foreach (var f in files.Where(f => f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
        {
            var root = CSharpSyntaxTree.ParseText(f.Content).GetCompilationUnitRoot();
            foreach (var n in root.DescendantNodes())
                switch (n)
                {
                    case BaseTypeDeclarationSyntax t: typeNames.Add(t.Identifier.Text); break;
                    case MethodDeclarationSyntax m: AddMember(m, m.Identifier.Text); break;
                    case PropertyDeclarationSyntax p: AddMember(p, p.Identifier.Text); break;
                    case VariableDeclaratorSyntax v when v.Parent?.Parent is FieldDeclarationSyntax: AddMember(v, v.Identifier.Text); break;
                    case EnumMemberDeclarationSyntax e: AddMember(e, e.Identifier.Text); break;
                    case IdentifierNameSyntax i when !FaithfulConversion.IsReserved(f.Path) && !f.Path.StartsWith("src/Stubs/", StringComparison.OrdinalIgnoreCase):
                        used.Add(i.Identifier.Text); break;
                }
        }
        var resolvers = known.Values.Select(d => d.Owner).Append(className).Append("Globals").ToHashSet(StringComparer.Ordinal);
        bool Resolves(string name) => typeNames.Contains(name)
            || resolvers.Any(t => membersOf.TryGetValue(t, out var s) && s.Contains(name));
        var missing = used.Where(u => known.ContainsKey(u) && !Resolves(u)).Select(u => known[u]).ToList();
        if (missing.Count == 0) return files.ToList();

        var result = files.ToList();
        foreach (var group in missing.GroupBy(d => d.Owner, StringComparer.Ordinal))
        {
            var own = string.Equals(group.Key, className, StringComparison.Ordinal);
            var members = group.Select(d => ToCSharp(d, stub: !own)).Where(s => s is not null).ToList();
            if (members.Count == 0) continue;
            var path = own ? $"src/{className}.Declarations.cs" : $"src/Stubs/Units/{group.Key}.Missing.cs";
            var sb = new StringBuilder();
            sb.Append(own
                ? $"// Module-level declarations of {className} the conversion left out, restored from its VB6 source.\n"
                : $"// TODO(faithful): stub for {group.Key} — members this unit uses, from the project symbol table; replaced by the real conversion in the assembled application.\n");
            sb.Append("namespace Faithful.Vb6App;\n\nusing Faithful.Vb6;\n\n");
            sb.Append($"public static partial class {group.Key}\n{{\n");
            foreach (var m in members) sb.Append("    ").Append(m).Append('\n');
            sb.Append("}\n");
            var existing = result.FindIndex(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                // Keep what an earlier merge added (those members now count as declared and would otherwise be lost).
                var old = result[existing].Content;
                var close = old.LastIndexOf('}');
                if (close < 0) continue;
                var added = string.Concat(members.Select(m => "    " + m + "\n"));
                result[existing] = result[existing] with { Content = old[..close] + added + old[close..] };
            }
            else result.Add(new FaithfulConversion.PackageFile(path, "csharp", sb.ToString(), []));
        }
        return result;
    }

    private static readonly Dictionary<string, string> TypeMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Integer"] = "short", ["Long"] = "int", ["Single"] = "float", ["Double"] = "double", ["Currency"] = "decimal",
        ["String"] = "string", ["Boolean"] = "bool", ["Date"] = "DateTime", ["Variant"] = "object", ["Object"] = "object",
        ["Byte"] = "byte",
    };

    private static readonly Dictionary<char, string> SuffixMap = new()
    {
        ['%'] = "short", ['&'] = "int", ['$'] = "string", ['!'] = "float", ['#'] = "double", ['@'] = "decimal",
    };

    private static string CsType(string? vbType, char? suffix) =>
        vbType is { Length: > 0 } ? (TypeMap.TryGetValue(vbType, out var t) ? t : vbType)
        : suffix is { } s && SuffixMap.TryGetValue(s, out var st) ? st : "object";

    private static string Default(string cs) => cs switch
    {
        "string" => "\"\"",
        "bool" => "false",
        "short" or "int" or "float" or "double" or "decimal" or "byte" => "0",
        _ => "default!",
    };

    /// <summary>One VB6 declaration as a C# member; null when it is not a shape this knows.</summary>
    internal static string? ToCSharp(Declaration d, bool stub)
    {
        var vb = Regex.Replace(d.Vb6, @"'.*$", "").Trim();
        switch (d.Kind)
        {
            case "constant":
            {
                var m = Regex.Match(vb, @"Const\s+(?<n>\w+)(?<s>[%&$!#@])?(\s+As\s+(?<t>\w+))?\s*=\s*(?<v>.+)$", RegexOptions.IgnoreCase);
                if (!m.Success) return null;
                var value = m.Groups["v"].Value.Trim();
                var type = m.Groups["t"].Success ? CsType(m.Groups["t"].Value, null)
                    : m.Groups["s"].Success ? CsType(null, m.Groups["s"].Value[0])
                    : value.StartsWith('"') ? "string"
                    : Regex.IsMatch(value, @"^-?\d+$") ? (long.TryParse(value, out var l) && l is >= int.MinValue and <= int.MaxValue ? "int" : "long")
                    : Regex.IsMatch(value, @"^-?\d*\.\d+$") ? "double"
                    : Regex.IsMatch(value, @"^(True|False)$", RegexOptions.IgnoreCase) ? "bool"
                    : null;
                if (type is null) return null;
                if (type == "bool") value = value.ToLowerInvariant();
                if (!Regex.IsMatch(value, @"^("".*""|-?[\d.]+|true|false)$")) return null;
                return $"public const {type} {m.Groups["n"].Value} = {value};";
            }
            case "variable":
            {
                var m = Regex.Match(vb, @"(?<n>\w+)(?<s>[%&$!#@])?(?<a>\(.*?\))?\s+As\s+(New\s+)?(?<t>\w+)", RegexOptions.IgnoreCase);
                if (!m.Success) return null;
                var type = CsType(m.Groups["t"].Value, m.Groups["s"].Success ? m.Groups["s"].Value[0] : null);
                return m.Groups["a"].Success
                    ? $"public static {type}[] {m.Groups["n"].Value} = new {type}[0];"
                    : $"public static {type} {m.Groups["n"].Value} = {Default(type)};";
            }
            case "routine":
            {
                var m = Regex.Match(vb, @"(?<k>Sub|Function|Property\s+Get)\s+(?<n>\w+)(?<s>[%&$!#@])?\s*\((?<p>.*)\)(\s+As\s+(?<t>\w+))?", RegexOptions.IgnoreCase);
                if (!m.Success) return null;
                var ret = m.Groups["k"].Value.Equals("Sub", StringComparison.OrdinalIgnoreCase) ? "void"
                    : CsType(m.Groups["t"].Success ? m.Groups["t"].Value : null, m.Groups["s"].Success ? m.Groups["s"].Value[0] : null);
                var ps = new List<string>();
                var optional = false;
                foreach (var p in SplitParams(m.Groups["p"].Value))
                {
                    var pm = Regex.Match(p.Trim(), @"^(?<o>Optional\s+)?(?:(ByVal|ByRef)\s+)?(?<pa>ParamArray\s+)?(?<n>\w+)(?<s>[%&$!#@])?(?<a>\(\))?(\s+As\s+(?<t>\w+))?(\s*=\s*(?<d>.+))?$", RegexOptions.IgnoreCase);
                    if (!pm.Success) return null;
                    var pt = CsType(pm.Groups["t"].Success ? pm.Groups["t"].Value : null, pm.Groups["s"].Success ? pm.Groups["s"].Value[0] : null);
                    if (pm.Groups["a"].Success || pm.Groups["pa"].Success) pt += "[]";
                    var isOpt = pm.Groups["o"].Success || optional;
                    optional |= isOpt;
                    var def = pm.Groups["d"].Success ? pm.Groups["d"].Value.Trim() : Default(pt);
                    if (pt == "bool") def = def.ToLowerInvariant() is "true" or "false" ? def.ToLowerInvariant() : "false";
                    if (!Regex.IsMatch(def, @"^("".*""|-?[\d.]+|true|false|default!?)$")) def = "default!";
                    ps.Add(pm.Groups["pa"].Success ? $"params {pt} {pm.Groups["n"].Value}"
                        : isOpt ? $"{pt} {pm.Groups["n"].Value} = {def.TrimEnd('!')}" : $"{pt} {pm.Groups["n"].Value}");
                }
                var body = stub ? "throw new NotImplementedException();" : "throw new NotImplementedException();";
                return $"public static {ret} {m.Groups["n"].Value}({string.Join(", ", ps)}) => {body}";
            }
        }
        return null;
    }

    private static IEnumerable<string> SplitParams(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) yield break;
        var depth = 0; var start = 0;
        for (var i = 0; i < p.Length; i++)
        {
            if (p[i] == '(') depth++;
            else if (p[i] == ')') depth--;
            else if (p[i] == ',' && depth == 0) { yield return p[start..i]; start = i + 1; }
        }
        yield return p[start..];
    }
}
