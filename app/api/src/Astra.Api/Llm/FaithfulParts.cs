using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Astra.Api.Llm;

/// <summary>
/// Makes the files of a unit converted in parts compile together. Each part is a model call that writes one
/// partial-class file; two kinds of overlap creep in and are removed here, deterministically, so a slip by the model
/// never becomes a compile error:
///   - a member written by more than one part (same kind, name and parameter count): the first part's copy is kept;
///   - attributes of the class declaration ([SourceUnit]) repeated on each partial: only the first declaration keeps them.
/// The same applies across stub files that declare the same partial type. Files that do not parse are left as they are.
/// </summary>
public static class FaithfulParts
{
    /// <summary>Namespace of the reviewed compatibility runtime: nothing generated may declare types in it.</summary>
    public const string RuntimeNamespace = "Faithful.Vb6";

    /// <param name="ownClass">The unit's own class: a stub file never declares it (another part writes the real members).</param>
    public static List<FaithfulConversion.PackageFile> Dedupe(IReadOnlyList<FaithfulConversion.PackageFile> files, string? ownClass = null)
    {
        files = files.Select(f => DropForbiddenStubTypes(f, ownClass)).ToList();
        var seenMembers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);   // type → member keys
        var typesWithAttributes = new HashSet<string>(StringComparer.Ordinal);
        var enums = new HashSet<string>(StringComparer.Ordinal);   // enums already declared (an enum cannot be partial)

        // Which classes/structs/interfaces are declared in more than one place: those become partial everywhere, so
        // a stub one part wrote and another part extended merge into one type.
        var parsed = files.Select(f =>
        {
            if (!f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !f.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase)) return null;
            var tree = CSharpSyntaxTree.ParseText(f.Content);
            return tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) ? null : tree.GetCompilationUnitRoot();
        }).ToList();
        var declarations = parsed.Where(r => r is not null)
            .SelectMany(r => r!.DescendantNodes().OfType<TypeDeclarationSyntax>())
            .GroupBy(TypeKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var result = new List<FaithfulConversion.PackageFile>(files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            var f = files[i];
            var root = parsed[i];
            if (root is null)
            {
                result.Add(f);
                continue;
            }

            var changed = false;
            // An enum declared again in a later file — typically a stub two parts both wrote — is kept once.
            var duplicates = root.DescendantNodes().OfType<EnumDeclarationSyntax>()
                .Where(t => t.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax)
                .Where(t => !enums.Add(WholeTypeKey(t)))
                .ToList();
            if (duplicates.Count > 0)
            {
                root = root.RemoveNodes(duplicates, SyntaxRemoveOptions.KeepNoTrivia)!;
                changed = true;
            }
            var newRoot = root.ReplaceNodes(
                root.DescendantNodes().OfType<TypeDeclarationSyntax>()
                    .Where(t => t.Modifiers.Any(SyntaxKind.PartialKeyword) || declarations.GetValueOrDefault(TypeKey(t)) > 1),
                (original, rewritten) =>
                {
                    var key = TypeKey(original);
                    var seen = seenMembers.TryGetValue(key, out var s) ? s : seenMembers[key] = new HashSet<string>(StringComparer.Ordinal);
                    var keep = new List<MemberDeclarationSyntax>();
                    foreach (var m in rewritten.Members)
                    {
                        if (m is BaseTypeDeclarationSyntax) { keep.Add(m); continue; }
                        if (seen.Add(MemberKey(m))) keep.Add(m);
                        else changed = true;
                    }
                    var t = rewritten.WithMembers(SyntaxFactory.List(keep));
                    if (!t.Modifiers.Any(SyntaxKind.PartialKeyword))
                    {
                        // `partial` goes right before the type keyword (after public/static/sealed …).
                        t = t.WithModifiers(t.Modifiers.Add(SyntaxFactory.Token(SyntaxKind.PartialKeyword).WithTrailingTrivia(SyntaxFactory.Space)));
                        changed = true;
                    }
                    if (t.AttributeLists.Count > 0 && !typesWithAttributes.Add(key))
                    {
                        t = t.WithAttributeLists(default).WithLeadingTrivia(rewritten.GetLeadingTrivia());
                        changed = true;
                    }
                    return t;
                });
            result.Add(changed ? f with { Content = newRoot.ToFullString() } : f);
        }
        return result;
    }

    /// <summary>
    /// From a stub file (src/Stubs/…), drops type declarations a stub must never make: the unit's own class (its
    /// members are written by the unit's parts, and a stub of it shadows or duplicates them) and anything in the
    /// runtime's namespace (the runtime already defines those types). A file left with no type is kept empty of them.
    /// </summary>
    private static FaithfulConversion.PackageFile DropForbiddenStubTypes(FaithfulConversion.PackageFile f, string? ownClass)
    {
        if (!f.Path.StartsWith("src/Stubs/", StringComparison.OrdinalIgnoreCase) || !f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return f;
        var tree = CSharpSyntaxTree.ParseText(f.Content);
        if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) return f;
        var root = tree.GetCompilationUnitRoot();
        var drop = root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()
            .Where(t => t.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax)
            .Where(t =>
            {
                var ns = t.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() ?? "";
                return ns == RuntimeNamespace
                    || (ownClass is { Length: > 0 } && string.Equals(t.Identifier.Text, ownClass, StringComparison.Ordinal));
            })
            .ToList();
        if (drop.Count == 0) return f;
        return f with { Content = root.RemoveNodes(drop, SyntaxRemoveOptions.KeepNoTrivia)!.ToFullString() };
    }

    /// <summary>
    /// The routines a part was asked for that its own (non-stub) files do not declare as a member of the unit's class:
    /// a method, property or field of that name. A part that answered with a stub instead of the routine, or skipped
    /// it because an earlier part had stubbed it, is caught here before the package is assembled. Pure.
    /// </summary>
    public static IReadOnlyList<string> MissingRoutines(IEnumerable<FaithfulConversion.PackageFile> partFiles, string ownClass, IEnumerable<string> routineNames)
    {
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in partFiles)
        {
            if (!f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.Path.StartsWith("src/Stubs/", StringComparison.OrdinalIgnoreCase)) continue;
            var root = CSharpSyntaxTree.ParseText(f.Content).GetCompilationUnitRoot();
            foreach (var t in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t => t.Identifier.Text == ownClass))
                foreach (var m in t.Members)
                {
                    switch (m)
                    {
                        case MethodDeclarationSyntax x: declared.Add(x.Identifier.Text); break;
                        case PropertyDeclarationSyntax x: declared.Add(x.Identifier.Text); break;
                        case EventDeclarationSyntax x: declared.Add(x.Identifier.Text); break;
                        case BaseFieldDeclarationSyntax x: foreach (var v in x.Declaration.Variables) declared.Add(v.Identifier.Text); break;
                    }
                }
        }
        return routineNames.Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !declared.Contains(n)).ToList();
    }

    /// <summary>The method and property declarations of a C# file without bodies or attributes (one line each).</summary>
    public static IEnumerable<string> MemberSignatures(string content)
    {
        var root = CSharpSyntaxTree.ParseText(content).GetCompilationUnitRoot();
        foreach (var m in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            switch (m)
            {
                case MethodDeclarationSyntax x:
                    yield return $"{x.Modifiers} {x.ReturnType} {x.Identifier}{x.TypeParameterList}{x.ParameterList};".Trim();
                    break;
                case PropertyDeclarationSyntax x:
                    var accessors = x.AccessorList is null ? "get;" : string.Join(" ", x.AccessorList.Accessors.Select(a => a.Keyword.Text + ";"));
                    yield return $"{x.Modifiers} {x.Type} {x.Identifier} {{ {accessors} }}".Trim();
                    break;
            }
        }
    }

    private static string WholeTypeKey(BaseTypeDeclarationSyntax t)
    {
        var ns = t.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() ?? "";
        return $"{ns}|{t.Identifier.Text}";
    }

    private static string TypeKey(TypeDeclarationSyntax t)
    {
        var ns = t.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() ?? "";
        var outer = string.Join(".", t.Ancestors().OfType<TypeDeclarationSyntax>().Reverse().Select(x => x.Identifier.Text));
        return $"{ns}|{outer}|{t.Identifier.Text}";
    }

    internal static string MemberKey(MemberDeclarationSyntax m) => m switch
    {
        MethodDeclarationSyntax x => $"method:{x.Identifier.Text}/{x.ParameterList.Parameters.Count}",
        ConstructorDeclarationSyntax x => $"ctor:{(x.Modifiers.Any(SyntaxKind.StaticKeyword) ? "static" : "")}/{x.ParameterList.Parameters.Count}",
        DestructorDeclarationSyntax => "dtor",
        PropertyDeclarationSyntax x => $"prop:{x.Identifier.Text}",
        IndexerDeclarationSyntax x => $"indexer/{x.ParameterList.Parameters.Count}",
        FieldDeclarationSyntax x => "field:" + string.Join(",", x.Declaration.Variables.Select(v => v.Identifier.Text)),
        EventFieldDeclarationSyntax x => "event:" + string.Join(",", x.Declaration.Variables.Select(v => v.Identifier.Text)),
        EventDeclarationSyntax x => $"event:{x.Identifier.Text}",
        DelegateDeclarationSyntax x => $"delegate:{x.Identifier.Text}",
        OperatorDeclarationSyntax x => $"op:{x.OperatorToken.Text}/{x.ParameterList.Parameters.Count}",
        _ => "other:" + m.ToString().GetHashCode(StringComparison.Ordinal),
    };
}
