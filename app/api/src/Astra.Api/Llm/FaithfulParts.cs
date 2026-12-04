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

    /// <summary>Types the VB6 runtime defines that a stub in the app's namespace must never redeclare: C# cannot extend a
    /// static class across namespaces, so such a stub silently hides the runtime type (every Vb.MsgBox then fails).</summary>
    public static readonly HashSet<string> RuntimeTypeNames = new(StringComparer.Ordinal)
    {
        "Vb", "App", "Err", "Screen", "Forms", "Layout", "VbForm", "VbKey", "VbColor", "VbConst", "VbMousePointer",
        "VbMsgBoxStyle", "VbMsgBoxResult", "VbException", "VbPicture", "VbFont", "VbToolbarButton", "VbToolbarButtons",
    };

    /// <param name="ownClass">The unit's own class: a stub file never declares it (another part writes the real members).</param>
    public static List<FaithfulConversion.PackageFile> Dedupe(IReadOnlyList<FaithfulConversion.PackageFile> files, string? ownClass = null)
    {
        files = UnifyOwnUsings(files.Select(f => FixRefDefaultsInStubs(FixMixedNamespaces(DropForbiddenStubTypes(f, ownClass)))).ToList(), ownClass);
        files = UnqualifyTopLevelTypes(HoistSelfNamedConstants(files.Select(f => RewriteFunctionNameReturns(CharLiteralComparisons(IndexedPropertyCalls(RewriteVb6Calls(f))))).ToList()));
        files = QualifyBareEnumMembers(files.ToList(), ownClass);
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
                    || RuntimeTypeNames.Contains(t.Identifier.Text)   // a stub "extending" a runtime type hides it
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

    /// <summary>
    /// A repair answer for one part must change only what the errors need. Whatever the part had before and the answer
    /// dropped — a whole file, a type, or a member of a type (field, property, method) — is put back, unless the repair
    /// hint names it (then dropping it may be the fix). Other parts kept as they were rely on those declarations, so a
    /// part that "tidies" its declarations would otherwise break code that compiled. Pure.
    /// </summary>
    public static List<FaithfulConversion.PackageFile> RestoreDropped(
        IReadOnlyList<FaithfulConversion.PackageFile> answer, IReadOnlyList<FaithfulConversion.PackageFile> previous, string? repairHint)
    {
        var hint = repairHint ?? "";
        bool Named(string name) => name.Length > 0 && System.Text.RegularExpressions.Regex.IsMatch(hint, $@"\b{System.Text.RegularExpressions.Regex.Escape(name)}\b");
        var result = answer.ToList();
        foreach (var before in previous)
        {
            var i = result.FindIndex(f => string.Equals(f.Path, before.Path, StringComparison.OrdinalIgnoreCase));
            if (i < 0)
            {
                if (!hint.Contains(before.Path, StringComparison.OrdinalIgnoreCase)) result.Add(before);
                continue;
            }
            if (!before.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
            var oldTree = CSharpSyntaxTree.ParseText(before.Content);
            var newTree = CSharpSyntaxTree.ParseText(result[i].Content);
            if (oldTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)
                || newTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) continue;
            var oldRoot = oldTree.GetCompilationUnitRoot();
            var newRoot = newTree.GetCompilationUnitRoot();
            var newTypes = newRoot.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().ToDictionary(WholeTypeKey, t => t, StringComparer.Ordinal);
            var changed = false;

            // Members a surviving type lost.
            var lost = new Dictionary<TypeDeclarationSyntax, List<MemberDeclarationSyntax>>();
            var lostTypes = new List<BaseTypeDeclarationSyntax>();
            foreach (var oldType in oldRoot.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()
                         .Where(t => t.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax))
            {
                if (!newTypes.TryGetValue(WholeTypeKey(oldType), out var newType))
                {
                    if (!Named(oldType.Identifier.Text)) lostTypes.Add(oldType);
                    continue;
                }
                if (oldType is not TypeDeclarationSyntax oldT || newType is not TypeDeclarationSyntax newT) continue;
                var have = newT.Members.Where(m => m is not BaseTypeDeclarationSyntax).Select(MemberKey).ToHashSet(StringComparer.Ordinal);
                var missing = oldT.Members.Where(m => m is not BaseTypeDeclarationSyntax && !have.Contains(MemberKey(m)) && !MemberNames(m).Any(Named)).ToList();
                if (missing.Count > 0) lost[newT] = missing;
            }
            if (lost.Count > 0)
            {
                newRoot = newRoot.ReplaceNodes(lost.Keys, (o, r) => r.AddMembers(lost[o].ToArray()));
                changed = true;
            }
            if (lostTypes.Count > 0)
            {
                var ns = newRoot.Members.OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
                newRoot = ns is null
                    ? newRoot.AddMembers(lostTypes.Cast<MemberDeclarationSyntax>().ToArray())
                    : newRoot.ReplaceNode(ns, ns.AddMembers(lostTypes.Cast<MemberDeclarationSyntax>().ToArray()));
                changed = true;
            }
            if (changed) result[i] = result[i] with { Content = newRoot.ToFullString() };
        }
        return result;
    }

    /// <summary>
    /// A stored package re-merged with the current rules (<see cref="Dedupe"/> over its src/*.cs files, runtime and
    /// provenance left alone): the manifest JSON when anything changed, else null. The fix loop runs this before it
    /// asks the model for anything, since a package written under older rules may only need the deterministic fix.
    /// Pure.
    /// </summary>
    public static string? RemergeManifest(string manifestJson, string? ownClass, IReadOnlyDictionary<string, string>? currentReserved = null)
    {
        System.Text.Json.Nodes.JsonNode? root;
        try { root = System.Text.Json.Nodes.JsonNode.Parse(manifestJson); }
        catch (System.Text.Json.JsonException) { return null; }
        if (root?["files"] is not System.Text.Json.Nodes.JsonArray files) return null;

        // The reviewed runtime the package carries is refreshed to the current archetype's: the rules below may write
        // calls (Vb.FileGet overloads) that only the current runtime has.
        var refreshed = false;
        if (currentReserved is not null)
            foreach (var n in files.OfType<System.Text.Json.Nodes.JsonObject>())
            {
                var path = (n["path"]?.GetValue<string>() ?? "").Replace('\\', '/');
                if (FaithfulConversion.IsReserved(path) && currentReserved.TryGetValue(path, out var now) && n["content"]?.GetValue<string>() != now)
                {
                    n["content"] = now;
                    refreshed = true;
                }
            }
        var nodes = files.OfType<System.Text.Json.Nodes.JsonObject>()
            .Select(n => (Node: n, Path: (n["path"]?.GetValue<string>() ?? "").Replace('\\', '/'), Content: n["content"]?.GetValue<string>() ?? ""))
            .Where(x => x.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) && x.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                        && !FaithfulConversion.IsReserved(x.Path) && !x.Path.EndsWith("Provenance.cs", StringComparison.OrdinalIgnoreCase)
                        && x.Content.Length > 0)
            // Main files before their parts, as the parts loop wrote them: the first copy of a member is the one kept.
            .OrderBy(x => x.Path.Contains(".Part", StringComparison.OrdinalIgnoreCase) ? 1 : 0).ThenBy(x => x.Path, StringComparer.Ordinal)
            .ToList();
        var merged = Dedupe(nodes.Select(x => new FaithfulConversion.PackageFile(x.Path, "csharp", x.Content, [])).ToList(), ownClass);
        var changed = refreshed;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (merged[i].Content == nodes[i].Content) continue;
            nodes[i].Node["content"] = merged[i].Content;
            changed = true;
        }
        return changed ? root.ToJsonString() : null;
    }

    /// <summary>
    /// A VB6 Enum from a referenced library whose member has the enum's own name (VSPrinter's
    /// <c>pdPageSetup = 1</c> in <c>Enum pdPageSetup</c>) is often stubbed as a static class of constants, which C#
    /// rejects (CS0542). Such a class in a stub file becomes constants of <c>Globals</c> — where VB6's unqualified use
    /// of them belongs anyway — and every <c>T.Member</c> in the VB6 files becomes <c>Globals.Member</c>. Pure.
    /// </summary>
    private static List<FaithfulConversion.PackageFile> HoistSelfNamedConstants(List<FaithfulConversion.PackageFile> files)
    {
        var hoisted = new HashSet<string>(StringComparer.Ordinal);
        var result = files.Select(f =>
        {
            if (!f.Path.StartsWith("src/Stubs/", StringComparison.OrdinalIgnoreCase) || !f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return f;
            var tree = CSharpSyntaxTree.ParseText(f.Content);
            if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) return f;
            var root = tree.GetCompilationUnitRoot();
            var targets = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Where(c => c.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax)
                .Where(c => c.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() == FaithfulConversion.Vb6Namespace)
                .Where(c => c.Members.All(m => m is FieldDeclarationSyntax)
                            && c.Members.OfType<FieldDeclarationSyntax>().Any(fd => fd.Declaration.Variables.Any(v => v.Identifier.Text == c.Identifier.Text)))
                .ToList();
            // A name the code also uses on its own (a type in a signature, a value) is not a constants holder: left alone.
            targets = targets.Where(c => !files.Any(other => !ReferenceEquals(other, f)
                    && System.Text.RegularExpressions.Regex.IsMatch(other.Content,
                        $@"(?<![\w.]){System.Text.RegularExpressions.Regex.Escape(c.Identifier.Text)}\b(?!\s*\.)")))
                .ToList();
            if (targets.Count == 0) return f;
            var replaced = root.ReplaceNodes(targets, (o, _) =>
            {
                hoisted.Add(o.Identifier.Text);
                return SyntaxFactory.ClassDeclaration("Globals")
                    .WithModifiers(SyntaxFactory.TokenList(
                        SyntaxFactory.Token(SyntaxKind.PublicKeyword).WithTrailingTrivia(SyntaxFactory.Space),
                        SyntaxFactory.Token(SyntaxKind.StaticKeyword).WithTrailingTrivia(SyntaxFactory.Space),
                        SyntaxFactory.Token(SyntaxKind.PartialKeyword).WithTrailingTrivia(SyntaxFactory.Space)))
                    .WithMembers(o.Members)
                    .WithLeadingTrivia(o.GetLeadingTrivia())
                    .WithTrailingTrivia(o.GetTrailingTrivia())
                    .NormalizeWhitespace();
            });
            return f with { Content = replaced.ToFullString() };
        }).ToList();
        if (hoisted.Count == 0) return result;
        var qualified = new System.Text.RegularExpressions.Regex(
            @"(?<![\w.])(?:" + string.Join("|", hoisted.Select(System.Text.RegularExpressions.Regex.Escape)) + @")\.(?=\w)");
        return result.Select(f =>
            f.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) && !FaithfulConversion.IsReserved(f.Path)
            && f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && f.Content.Contains("using Faithful.Vb6;", StringComparison.Ordinal)
                ? f with { Content = qualified.Replace(f.Content, "Globals.") }
                : f).ToList();
    }

    /// <summary>
    /// VB6 names a module's Enum or Type through the module (<c>ScheduleMod.cFileMode</c>), but the conversion declares
    /// them at namespace level, so the qualified C# name does not exist (CS0426). In the VB6 files, <c>Unit.T</c> where T
    /// is a namespace-level type of the app and is not nested in Unit becomes <c>T</c>. Pure.
    /// </summary>
    private static List<FaithfulConversion.PackageFile> UnqualifyTopLevelTypes(List<FaithfulConversion.PackageFile> files)
    {
        var vb6 = files.Where(f => f.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) && !FaithfulConversion.IsReserved(f.Path)
                                   && f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                                   && f.Content.Contains("namespace " + FaithfulConversion.Vb6Namespace, StringComparison.Ordinal)).ToList();
        if (vb6.Count == 0) return files;
        var topLevel = new HashSet<string>(StringComparer.Ordinal);
        var nested = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);   // class → its nested type names
        foreach (var f in vb6)
        {
            var root = CSharpSyntaxTree.ParseText(f.Content).GetCompilationUnitRoot();
            foreach (var t in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                if (t.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax)
                {
                    topLevel.Add(t.Identifier.Text);
                    // Its members count as "nested" names too: Globals.X where Globals has a member X is a real reference.
                    if (t is TypeDeclarationSyntax td)
                    {
                        if (!nested.TryGetValue(td.Identifier.Text, out var own)) nested[td.Identifier.Text] = own = new(StringComparer.Ordinal);
                        foreach (var m in td.Members)
                            foreach (var n in MemberNames(m).Concat(m is BaseMethodDeclarationSyntax or PropertyDeclarationSyntax ? [RoutineName(m)] : []))
                                own.Add(n);
                    }
                    continue;
                }
                if (t.Parent is TypeDeclarationSyntax outer)
                {
                    if (!nested.TryGetValue(outer.Identifier.Text, out var set)) nested[outer.Identifier.Text] = set = new(StringComparer.Ordinal);
                    set.Add(t.Identifier.Text);
                }
            }
        }
        // Classes are the qualifiers; a type nested anywhere under that name is a real qualified reference, left alone.
        var qualifiers = topLevel.ToList();
        if (qualifiers.Count == 0) return files;
        var pattern = new System.Text.RegularExpressions.Regex(
            @"(?<![\w.])(?<q>" + string.Join("|", qualifiers.Select(System.Text.RegularExpressions.Regex.Escape)) + @")\.(?<t>\w+)\b(?!\s*\()");
        return files.Select(f =>
        {
            if (!vb6.Contains(f)) return f;
            var rewritten = pattern.Replace(f.Content, m =>
            {
                var q = m.Groups["q"].Value;
                var t = m.Groups["t"].Value;
                var isNested = nested.TryGetValue(q, out var set) && set.Contains(t);
                return topLevel.Contains(t) && !isNested && q != t ? t : m.Value;
            });
            return rewritten == f.Content ? f : f with { Content = rewritten };
        }).ToList();
    }

    /// <summary>
    /// VB6 returns a Function's value by assigning to its name (<c>Num2Date = d</c>) and may read it back; carried into
    /// C# unchanged that is an assignment to, or a read of, a method group (CS1656 / CS0428). In each non-void method
    /// of a VB6 file whose body does that, those uses become a local <c>{Name}_Result</c> declared first (VB6's
    /// default value), <c>return {Name};</c> becomes <c>return {Name}_Result;</c>, and a body that can fall off its end
    /// returns the local — exactly VB6's semantics. Calls <c>Name(…)</c> are untouched. Pure.
    /// </summary>
    private static FaithfulConversion.PackageFile RewriteFunctionNameReturns(FaithfulConversion.PackageFile f)
    {
        if (!f.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) || FaithfulConversion.IsReserved(f.Path)
            || !f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || !f.Content.Contains("using Faithful.Vb6;", StringComparison.Ordinal)) return f;
        var tree = CSharpSyntaxTree.ParseText(f.Content);
        if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) return f;
        var root = tree.GetCompilationUnitRoot();
        var targets = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Body is not null && !(m.ReturnType is PredefinedTypeSyntax p && p.Keyword.IsKind(SyntaxKind.VoidKeyword)))
            .Where(m => NameUsesAsValue(m).Any())
            .ToList();
        if (targets.Count == 0) return f;
        var rewritten = root.ReplaceNodes(targets, (original, _) =>
        {
            var local = original.Identifier.Text + "_Result";
            var uses = NameUsesAsValue(original).ToList();
            var body = original.Body!.ReplaceNodes(
                uses.Select(u => (SyntaxNode)u),
                (o, _) => SyntaxFactory.IdentifierName(local).WithTriviaFrom(o));
            var decl = SyntaxFactory.ParseStatement($"{original.ReturnType.WithoutTrivia()} {local} = default!;\n")
                .WithLeadingTrivia(body.Statements.FirstOrDefault()?.GetLeadingTrivia() ?? default);
            var statements = body.Statements.Insert(0, decl);
            if (statements.LastOrDefault() is not (ReturnStatementSyntax or ThrowStatementSyntax))
                statements = statements.Add(SyntaxFactory.ParseStatement($"return {local};\n")
                    .WithLeadingTrivia(decl.GetLeadingTrivia()));
            return original.WithBody(body.WithStatements(statements));
        });
        return f with { Content = rewritten.ToFullString() };
    }

    /// <summary>The identifiers in a method's body that use the method's own name as a value: assigned to, returned,
    /// or read — anything but a call (or a member access on something else).</summary>
    private static IEnumerable<IdentifierNameSyntax> NameUsesAsValue(MethodDeclarationSyntax m)
    {
        var name = m.Identifier.Text;
        foreach (var id in m.Body!.DescendantNodes().OfType<IdentifierNameSyntax>().Where(i => i.Identifier.Text == name))
        {
            if (id.Parent is InvocationExpressionSyntax inv && inv.Expression == id) continue;          // Name(…)
            if (id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id) continue;                // x.Name
            if (id.Parent is NameColonSyntax or NameEqualsSyntax) continue;                             // named argument
            if (id.Ancestors().Any(a => a is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)) continue;
            yield return id;
        }
    }

    /// <summary>The unit's own (non-stub, non-reserved) files: those that declare a part of its class.</summary>
    private static bool IsOwnFile(FaithfulConversion.PackageFile f, string ownClass, CompilationUnitSyntax root) =>
        f.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) && f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        && !f.Path.StartsWith("src/Stubs/", StringComparison.OrdinalIgnoreCase) && !FaithfulConversion.IsReserved(f.Path)
        && root.DescendantNodes().OfType<ClassDeclarationSyntax>().Any(c => c.Identifier.Text == ownClass);

    /// <summary>
    /// Each part of a unit is written by its own call and brings its own <c>using</c> list, so one part can reach another
    /// module's members unqualified (<c>using static …mApFile</c>) and the next cannot (CS0103 on <c>maxRecs</c>,
    /// <c>HandleError</c>). VB6 had one namespace for the whole unit: every own file gets the union of the parts' usings.
    /// </summary>
    internal static List<FaithfulConversion.PackageFile> UnifyOwnUsings(List<FaithfulConversion.PackageFile> files, string? ownClass)
    {
        if (string.IsNullOrEmpty(ownClass)) return files;
        var own = new Dictionary<int, HashSet<string>>();
        for (var i = 0; i < files.Count; i++)
        {
            var root = CSharpSyntaxTree.ParseText(files[i].Content).GetCompilationUnitRoot();
            if (root.ContainsDiagnostics || !IsOwnFile(files[i], ownClass, root)) continue;
            own[i] = root.DescendantNodes().OfType<UsingDirectiveSyntax>().Where(u => u.Alias is null)
                .Select(u => u.WithoutTrivia().NormalizeWhitespace().ToFullString()).ToHashSet(StringComparer.Ordinal);
        }
        if (own.Count < 2) return files;
        var all = own.Values.SelectMany(s => s).ToHashSet(StringComparer.Ordinal);
        var result = files.ToList();
        foreach (var (i, has) in own)
        {
            var add = all.Where(u => !has.Contains(u)).OrderBy(u => u, StringComparer.Ordinal).ToList();
            if (add.Count == 0) continue;
            // After a file-scoped namespace line when there is one, so a relative name (using static mApFile;) resolves
            // the same way it did in the part that wrote it.
            var content = result[i].Content;
            var ns = FileScopedNamespace.Match(content);
            var at = ns.Success ? ns.Index + ns.Length : 0;
            var block = (ns.Success ? "\n" : "") + string.Join("\n", add) + (ns.Success ? "" : "\n");
            result[i] = result[i] with { Content = content.Insert(at, block) };
        }
        return result;
    }

    /// <summary>
    /// VB6 lets an enum member be used bare (<c>cErrorCritical</c>); C# needs its enum (<c>cErrorType.cErrorCritical</c>).
    /// In the unit's own files, a bare name that nothing declares except exactly one enum member is qualified with that enum.
    /// </summary>
    internal static List<FaithfulConversion.PackageFile> QualifyBareEnumMembers(List<FaithfulConversion.PackageFile> files, string? ownClass)
    {
        if (string.IsNullOrEmpty(ownClass)) return files;
        var roots = files.Select(f => f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            ? CSharpSyntaxTree.ParseText(f.Content).GetCompilationUnitRoot() : null).ToList();
        var enumOf = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);   // member → qualified enum names
        var otherwise = new HashSet<string>(StringComparer.Ordinal);                      // names declared as anything else
        foreach (var root in roots.Where(r => r is not null))
            foreach (var n in root!.DescendantNodes())
                switch (n)
                {
                    case EnumMemberDeclarationSyntax e when e.Parent is EnumDeclarationSyntax en:
                        var qualified = string.Join(".",
                            en.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(x => x.Name.ToString())
                                .Where(x => x != "Faithful.Vb6App")
                                .Concat(en.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.Text)));
                        (enumOf.TryGetValue(e.Identifier.Text, out var s) ? s : enumOf[e.Identifier.Text] = new(StringComparer.Ordinal)).Add(qualified);
                        break;
                    case MethodDeclarationSyntax m: otherwise.Add(m.Identifier.Text); break;
                    case PropertyDeclarationSyntax p: otherwise.Add(p.Identifier.Text); break;
                    case VariableDeclaratorSyntax v: otherwise.Add(v.Identifier.Text); break;
                    case ParameterSyntax p: otherwise.Add(p.Identifier.Text); break;
                    case BaseTypeDeclarationSyntax t: otherwise.Add(t.Identifier.Text); break;
                    case SingleVariableDesignationSyntax d: otherwise.Add(d.Identifier.Text); break;
                    case ForEachStatementSyntax fe: otherwise.Add(fe.Identifier.Text); break;
                }
        if (enumOf.Count == 0) return files;
        var result = files.ToList();
        for (var i = 0; i < files.Count; i++)
        {
            var root = roots[i];
            if (root is null || root.ContainsDiagnostics || !IsOwnFile(files[i], ownClass, root)) continue;
            var targets = root.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(id => enumOf.TryGetValue(id.Identifier.Text, out var e) && e.Count == 1 && !otherwise.Contains(id.Identifier.Text))
                .Where(id => !(id.Parent is MemberAccessExpressionSyntax ma && (ma.Name == id || ma.Expression == id)) && id.Parent is not QualifiedNameSyntax
                             && id.Parent is not NameColonSyntax && id.Parent is not NameEqualsSyntax)
                .OrderByDescending(id => id.SpanStart).ToList();
            // The model's other slip: the member named as its own enum (cErrorCritical.cErrorCritical).
            var selfNamed = root.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Where(ma => ma.Expression is IdentifierNameSyntax x && x.Identifier.Text == ma.Name.Identifier.Text
                             && enumOf.TryGetValue(x.Identifier.Text, out var e) && e.Count == 1 && !otherwise.Contains(x.Identifier.Text))
                .Select(ma => (Span: ma.Span, Text: $"{enumOf[ma.Name.Identifier.Text].Single()}.{ma.Name.Identifier.Text}"));
            var edits = targets.Select(id => (Span: id.Span, Text: $"{enumOf[id.Identifier.Text].Single()}.{id.Identifier.Text}"))
                .Concat(selfNamed).OrderByDescending(e => e.Span.Start).ToList();
            if (edits.Count == 0) continue;
            var text = files[i].Content;
            foreach (var (span, replacement) in edits)
                text = text.Remove(span.Start, span.Length).Insert(span.Start, replacement);
            result[i] = result[i] with { Content = text };
        }
        return result;
    }

    private static readonly System.Text.RegularExpressions.Regex FileScopedNamespace = new(
        @"^[ \t]*namespace[ \t]+([\w.]+)[ \t]*;[ \t]*\r?$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex BlockNamespace = new(
        @"^[ \t]*namespace[ \t]+[\w.]+\s*\{", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// A file may not mix <c>namespace X;</c> with <c>namespace Y { }</c> (CS8955, a declaration error that stops the
    /// whole build): the file-scoped line becomes a block around the rest of the file, so Y nests inside X as written.
    /// </summary>
    internal static FaithfulConversion.PackageFile FixMixedNamespaces(FaithfulConversion.PackageFile f)
    {
        if (!f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return f;
        var scoped = FileScopedNamespace.Match(f.Content);
        if (!scoped.Success || !BlockNamespace.IsMatch(f.Content)) return f;
        var content = f.Content.Remove(scoped.Index, scoped.Length).Insert(scoped.Index, $"namespace {scoped.Groups[1].Value}\n{{");
        return f with { Content = content.TrimEnd() + "\n}\n" };
    }

    /// <summary>
    /// C# allows no default on a ref/out parameter (CS1741, a declaration error that stops the whole build), and the
    /// model keeps writing one in stubs for VB6 <c>Optional ByRef</c>. A stub only throws, so it is rewritten
    /// deterministically: the full signature with no defaults, plus one overload per shorter call form (each taking the
    /// leading parameters up to an optional one), every one throwing like the stub did. Only files under src/Stubs/.
    /// </summary>
    internal static FaithfulConversion.PackageFile FixRefDefaultsInStubs(FaithfulConversion.PackageFile f)
    {
        if (!f.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) || !f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || FaithfulConversion.IsReserved(f.Path)
            || !f.Content.Contains("ref ", StringComparison.Ordinal) && !f.Content.Contains("out ", StringComparison.Ordinal)) return f;
        var isStub = f.Path.StartsWith("src/Stubs/", StringComparison.OrdinalIgnoreCase);
        var root = CSharpSyntaxTree.ParseText(f.Content).GetCompilationUnitRoot();
        // Also a default followed by a parameter without one (CS1737): the model dropped the default from a later
        // `Optional ByRef`. In VB6 every parameter after an Optional one is optional, so the same overloads apply.
        static bool DefaultBeforeRequired(SeparatedSyntaxList<ParameterSyntax> ps)
        {
            var first = ps.IndexOf(p => p.Default is not null);
            return first >= 0 && ps.Skip(first).Any(p => p.Default is null && !p.Modifiers.Any(x => x.IsKind(SyntaxKind.ParamsKeyword)));
        }
        var bad = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.ParameterList.Parameters.Any(p => p.Default is not null
                         && p.Modifiers.Any(x => x.IsKind(SyntaxKind.RefKeyword) || x.IsKind(SyntaxKind.OutKeyword)))
                        || DefaultBeforeRequired(m.ParameterList.Parameters))
            .ToList();
        if (bad.Count == 0) return f;
        var replacements = new Dictionary<MethodDeclarationSyntax, List<MemberDeclarationSyntax>>();
        foreach (var m in bad)
        {
            var ps = m.ParameterList.Parameters;
            var firstOptional = ps.IndexOf(p => p.Default is not null);
            var isVoid = m.ReturnType is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword };
            string Params(int count) => string.Join(", ", ps.Take(count).Select(p => p.WithDefault(null).WithoutTrivia().ToString()));
            string Head(int count, bool attributes) =>
                $"{(attributes ? m.AttributeLists.ToFullString().Trim() : "")} {m.Modifiers.ToString().Replace("partial ", "")} {m.ReturnType} {m.Identifier}{m.TypeParameterList}({Params(count)}){m.ConstraintClauses.ToString()}";
            static string Pass(ParameterSyntax p) =>
                (p.Modifiers.FirstOrDefault(x => x.IsKind(SyntaxKind.RefKeyword) || x.IsKind(SyntaxKind.OutKeyword) || x.IsKind(SyntaxKind.InKeyword)) is { RawKind: not 0 } k
                    ? k.Text + " " : "") + p.Identifier.Text;
            static string Local(ParameterSyntax p)
            {
                var value = p.Default?.Value;
                var init = p.Modifiers.Any(x => x.IsKind(SyntaxKind.ParamsKeyword)) ? "[]"
                    : value is null or RefExpressionSyntax || value.IsKind(SyntaxKind.DefaultLiteralExpression) ? "default!"
                    : value.ToString();
                return $"{p.Type} {p.Identifier.Text} = {init};";
            }
            // A stub only throws; real code keeps its body in the full method, and each shorter form declares the omitted
            // arguments as locals with the source's defaults and calls the full method — the form the CS1741 hint asks for.
            string Overload(int count) => isStub
                ? $"{Head(count, true)} => throw new NotImplementedException();"
                : $"{Head(count, false)}\n{{\n    {string.Join("\n    ", ps.Skip(count).Select(Local))}\n    " +
                  $"{(isVoid ? "" : "return ")}{m.Identifier}({string.Join(", ", ps.Select(Pass))});\n}}";
            var members = new List<MemberDeclarationSyntax>();
            MemberDeclarationSyntax full = isStub
                ? SyntaxFactory.ParseMemberDeclaration($"{Head(ps.Count, true)} => throw new NotImplementedException();")!
                : m.WithParameterList(m.ParameterList.WithParameters(SyntaxFactory.SeparatedList(ps.Select(p => p.WithDefault(null)))));
            if (full is null) continue;
            foreach (var count in Enumerable.Range(firstOptional, ps.Count - firstOptional))
                if (SyntaxFactory.ParseMemberDeclaration(Overload(count).Trim()) is { } member && !member.ContainsDiagnostics)
                    members.Add(member.WithLeadingTrivia(m.GetLeadingTrivia()).WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed));
            members.Add(full.WithLeadingTrivia(m.GetLeadingTrivia()).WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed));
            replacements[m] = members;
        }
        CompilationUnitSyntax result = root;
        foreach (var (m, members) in replacements)
        {
            var current = result.DescendantNodes().OfType<MethodDeclarationSyntax>()
                .First(x => x.Identifier.Text == m.Identifier.Text && x.ParameterList.ToString() == m.ParameterList.ToString());
            result = result.ReplaceNode(current, members);
        }
        return f with { Content = result.ToFullString() };
    }

    private static readonly System.Text.RegularExpressions.Regex OverflowingIntCast = new(
        @"(?<!unchecked\()\(int\)\s*(?<lit>0[xX][0-9A-Fa-f]{8}|\d{10})(?![\w.])", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex FromWin32 = new(
        @"(?:System\.Drawing\.)?ColorTranslator\.FromWin32\(", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex FileOpenLine = new(
        @"^.*\bFileOpen\(.*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The runtime's VB6 indexed properties: C# indexers, which VB6 code calls with parentheses.</summary>
    private static readonly HashSet<string> RuntimeIndexedProperties = new(StringComparer.Ordinal)
    {
        "ColAlignment", "ColWidth", "ItemData", "List", "RowHeight", "Selected", "TextMatrix",
    };

    /// <summary>
    /// <c>grid.RowHeight(r)</c> → <c>grid.RowHeight[r]</c>: VB6 reads an indexed property with parentheses, the runtime
    /// exposes it as an indexer (CS1955). Only member calls named like a runtime indexed property, with plain arguments.
    /// </summary>
    internal static FaithfulConversion.PackageFile IndexedPropertyCalls(FaithfulConversion.PackageFile f)
    {
        if (!f.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) || FaithfulConversion.IsReserved(f.Path)
            || !f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || !f.Content.Contains("using Faithful.Vb6;", StringComparison.Ordinal)) return f;
        var root = CSharpSyntaxTree.ParseText(f.Content).GetCompilationUnitRoot();
        if (root.ContainsDiagnostics) return f;
        var declared = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Select(m => m.Identifier.Text).ToHashSet(StringComparer.Ordinal);
        var calls = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression is MemberAccessExpressionSyntax ma && RuntimeIndexedProperties.Contains(ma.Name.Identifier.Text)
                        && !declared.Contains(ma.Name.Identifier.Text) && i.ArgumentList.Arguments.Count > 0
                        && i.ArgumentList.Arguments.All(a => a.NameColon is null && a.RefKindKeyword.IsKind(SyntaxKind.None)))
            .OrderByDescending(i => i.SpanStart).ToList();
        if (calls.Count == 0) return f;
        var text = f.Content;
        foreach (var i in calls)   // innermost/last first, so earlier spans stay valid
        {
            var close = i.ArgumentList.CloseParenToken.SpanStart;
            var open = i.ArgumentList.OpenParenToken.SpanStart;
            text = text.Remove(close, 1).Insert(close, "]").Remove(open, 1).Insert(open, "[");
        }
        return f with { Content = text };
    }

    /// <summary>
    /// VB6 has no char type: <c>Mid(s, i, 1) == 'A'</c> compares two strings, but the model sometimes writes the
    /// literal as a C# char (CS0019 string == char). A char literal compared with anything that is not a string index
    /// (<c>s[i]</c>) or a char cast becomes a one-character string literal.
    /// </summary>
    internal static FaithfulConversion.PackageFile CharLiteralComparisons(FaithfulConversion.PackageFile f)
    {
        if (!f.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) || FaithfulConversion.IsReserved(f.Path)
            || !f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || !f.Content.Contains("using Faithful.Vb6;", StringComparison.Ordinal) || !f.Content.Contains('\'')) return f;
        var root = CSharpSyntaxTree.ParseText(f.Content).GetCompilationUnitRoot();
        if (root.ContainsDiagnostics) return f;
        static bool CharTyped(ExpressionSyntax e) => e.Unparen() switch
        {
            ElementAccessExpressionSyntax => true,
            LiteralExpressionSyntax l => l.IsKind(SyntaxKind.CharacterLiteralExpression),
            CastExpressionSyntax c => c.Type is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.CharKeyword },
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } =>
                ma.Expression is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.CharKeyword } || ma.Name.Identifier.Text is "ElementAt" or "First" or "Last",
            _ => false,
        };
        var literals = root.DescendantNodes().OfType<BinaryExpressionSyntax>()
            .Where(b => b.IsKind(SyntaxKind.EqualsExpression) || b.IsKind(SyntaxKind.NotEqualsExpression))
            .SelectMany(b => new[] { (lit: b.Right, other: b.Left), (lit: b.Left, other: b.Right) })
            .Where(x => x.lit.Unparen().IsKind(SyntaxKind.CharacterLiteralExpression) && !CharTyped(x.other))
            .Select(x => (LiteralExpressionSyntax)x.lit.Unparen())
            .ToList();
        if (literals.Count == 0) return f;
        var result = root.ReplaceNodes(literals, (old, _) => SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression,
            SyntaxFactory.Literal(((char)old.Token.Value!).ToString())).WithTriviaFrom(old));
        return f with { Content = result.ToFullString() };
    }

    private static ExpressionSyntax Unparen(this ExpressionSyntax e) { while (e is ParenthesizedExpressionSyntax p) e = p.Expression; return e; }

    private static readonly System.Text.RegularExpressions.Regex FileGetCall =
        new(@"(?<![\w.])(?:Microsoft\.VisualBasic\.)?FileSystem\.FileGet\(", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Calls in a VB6 conversion that have one right form the model does not always pick: <c>Get #</c> is
    /// <c>Vb.FileGet</c> (the runtime's overloads take a struct record by <c>ref</c>, which
    /// <c>FileSystem.FileGet</c> cannot). Only files that use the VB6 runtime are touched.
    /// </summary>
    private static FaithfulConversion.PackageFile RewriteVb6Calls(FaithfulConversion.PackageFile f)
    {
        if (!f.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) || FaithfulConversion.IsReserved(f.Path)
            || !f.Content.Contains("using Faithful.Vb6;", StringComparison.Ordinal)) return f;
        // VbMousePointer holds int constants (MousePointer is an int everywhere in the runtime): a cast to it is a cast to int.
        var rewritten = FileGetCall.Replace(f.Content, "Vb.FileGet(").Replace("(VbMousePointer)", "(int)", StringComparison.Ordinal);
        // A VB6 Long is 32-bit: &H8000000F (a system colour) IS a negative int, which C# only accepts unchecked (CS0221).
        rewritten = OverflowingIntCast.Replace(rewritten, m =>
        {
            var lit = m.Groups["lit"].Value;
            var big = lit.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? ulong.TryParse(lit[2..], System.Globalization.NumberStyles.HexNumber, null, out var h) && h is > int.MaxValue and <= uint.MaxValue
                : ulong.TryParse(lit, out var d) && d is > int.MaxValue and <= uint.MaxValue;
            return big ? $"unchecked((int){lit})" : m.Value;
        });
        // Runtime colours are VB6 OLE_COLOR ints, never System.Drawing.Color: FromWin32(x) of an int colour is x itself.
        rewritten = FromWin32.Replace(rewritten, "(");
        // FileSystem.FileOpen names its parameters Share/Access, not the enum names (CS1739).
        rewritten = FileOpenLine.Replace(rewritten, m => m.Value.Replace("OpenShare:", "Share:").Replace("OpenAccess:", "Access:"));
        return ReferenceEquals(rewritten, f.Content) || rewritten == f.Content ? f : f with { Content = rewritten };
    }

    /// <summary>The name of a method or property (a constructor is named after its type).</summary>
    public static string RoutineName(SyntaxNode n) => n switch
    {
        MethodDeclarationSyntax x => x.Identifier.Text,
        ConstructorDeclarationSyntax x => x.Identifier.Text,
        PropertyDeclarationSyntax x => x.Identifier.Text,
        _ => "",
    };

    /// <summary>
    /// Puts routines a repair rewrote back into the part they came from: in <paramref name="previous"/>, every member
    /// of the unit's class named in <paramref name="names"/> (or named like a member of the answer) is replaced, in
    /// place, by the answer's members of that class; everything else in the file stays byte for byte. Returns null
    /// when the answer has no members of the class to splice. Pure.
    /// </summary>
    public static string? SpliceRoutines(string previous, string answer, string ownClass, IReadOnlyCollection<string> names)
    {
        var answerRoot = CSharpSyntaxTree.ParseText(answer).GetCompilationUnitRoot();
        var root = CSharpSyntaxTree.ParseText(previous).GetCompilationUnitRoot();
        var type = root.DescendantNodes().OfType<TypeDeclarationSyntax>().FirstOrDefault(t => t.Identifier.Text == ownClass);
        if (type is null) return null;
        var existing = type.Members.Select(RoutineName).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);

        // Only the routines asked for, and members the file does not have yet (a helper the fix needs), are taken from
        // the answer: an answer that rewrote the whole part does not get to replace routines that compiled.
        var replace = new HashSet<string>(names, StringComparer.Ordinal);
        var fresh = answerRoot.DescendantNodes().OfType<TypeDeclarationSyntax>()
            .Where(t => t.Identifier.Text == ownClass)
            .SelectMany(t => t.Members.Where(m => m is BaseMethodDeclarationSyntax or PropertyDeclarationSyntax))
            .Where(m => replace.Contains(RoutineName(m)) || !existing.Contains(RoutineName(m)))
            .ToList();
        if (fresh.Count == 0 || !fresh.Any(m => replace.Contains(RoutineName(m)))) return null;
        var kept = new List<MemberDeclarationSyntax>();
        var inserted = false;
        foreach (var m in type.Members)
        {
            if (m is BaseMethodDeclarationSyntax or PropertyDeclarationSyntax && replace.Contains(RoutineName(m)))
            {
                if (!inserted) { kept.AddRange(fresh); inserted = true; }
                continue;
            }
            kept.Add(m);
        }
        if (!inserted) kept.AddRange(fresh);
        return root.ReplaceNode(type, type.WithMembers(SyntaxFactory.List(kept))).ToFullString();
    }

    private static IEnumerable<string> MemberNames(MemberDeclarationSyntax m) => m switch
    {
        MethodDeclarationSyntax x => [x.Identifier.Text],
        PropertyDeclarationSyntax x => [x.Identifier.Text],
        EventDeclarationSyntax x => [x.Identifier.Text],
        BaseFieldDeclarationSyntax x => x.Declaration.Variables.Select(v => v.Identifier.Text),
        _ => [],
    };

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
        // A field, a property and an event share one namespace in a type: one part's `int X;` and another's
        // `int X { get; set; }` are the same member (CS0102 otherwise), so they key by name alone.
        PropertyDeclarationSyntax x => $"name:{x.Identifier.Text}",
        IndexerDeclarationSyntax x => $"indexer/{x.ParameterList.Parameters.Count}",
        FieldDeclarationSyntax x => "name:" + string.Join(",", x.Declaration.Variables.Select(v => v.Identifier.Text)),
        EventFieldDeclarationSyntax x => "name:" + string.Join(",", x.Declaration.Variables.Select(v => v.Identifier.Text)),
        EventDeclarationSyntax x => $"name:{x.Identifier.Text}",
        DelegateDeclarationSyntax x => $"delegate:{x.Identifier.Text}",
        OperatorDeclarationSyntax x => $"op:{x.OperatorToken.Text}/{x.ParameterList.Parameters.Count}",
        _ => "other:" + m.ToString().GetHashCode(StringComparison.Ordinal),
    };
}
