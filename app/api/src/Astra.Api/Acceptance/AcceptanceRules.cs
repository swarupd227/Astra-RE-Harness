using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Astra.Api.Acceptance;

/// <summary>A functional requirement or a process flow of the project's requirements pack.</summary>
/// <param name="Kind">functional-requirement | process-flow.</param>
/// <param name="Criteria">Acceptance criteria (a flow: its steps, gating rules and outcome).</param>
/// <param name="SourceNames">The routine or class names the requirement says it is derived from.</param>
public sealed record AcceptanceRequirement(
    string Ref, string Kind, Guid SectionId, string Title, IReadOnlyList<string> Criteria, IReadOnlyList<string> SourceNames);

/// <summary>One doc section as the requirement reader sees it.</summary>
public sealed record RequirementRow(Guid Id, string Kind, string State, Guid SourceVersionId, JsonElement Payload, DateTimeOffset CreatedAt);

/// <summary>A code unit of the assembled application and the Java package its code lives in.</summary>
public sealed record AcceptanceUnit(Guid UnitId, string Name, string SourcePath, string Package);

/// <summary>A requirement against one application: the units that implement it, and the names it gives that are not in it.</summary>
public sealed record TracedRequirement(AcceptanceRequirement Requirement, IReadOnlyList<AcceptanceUnit> Units, IReadOnlyList<string> Outside)
{
    public bool Covered => Units.Count > 0;
}

/// <summary>One test method, traced to an acceptance criterion, the code units it exercises and the endpoints it calls.</summary>
public sealed record AcceptanceCase(string Method, string Criterion, IReadOnlyList<string> Units, IReadOnlyList<string> Endpoints);

/// <summary>The generated test class of one requirement.</summary>
public sealed record GeneratedTest(string Ref, string ClassName, string Source, IReadOnlyList<AcceptanceCase> Cases);

/// <summary>A requirement's generated test, or why there is none.</summary>
public sealed record GenerationOutcome(string Ref, GeneratedTest? Test, string? Reason);

/// <summary>A requirement's result on one assembled application.</summary>
public sealed record AcceptanceResult(
    string Ref,
    string Kind,
    Guid SectionId,
    string Title,
    string Status,
    string Detail,
    IReadOnlyList<string> Units,
    IReadOnlyList<string> Outside,
    IReadOnlyList<AcceptanceCase> Cases,
    string? TestClass = null,
    int Tests = 0,
    int Failed = 0,
    bool Cached = false);

/// <summary>The counts the Verify gate reads.</summary>
public sealed record AcceptanceCounts(
    int Requirements, int Covered, int Passed, int Failed, int NotCompiled, int NotRun, int NotGenerated, int NotCovered, int Accepted = 0);

/// <summary>What an acceptance run recorded on an assembly (<c>assemblies.acceptance_json</c>).</summary>
public sealed record AcceptanceReport(
    string Status,
    string Summary,
    AcceptanceCounts Counts,
    IReadOnlyList<AcceptanceResult> Results,
    Guid RunId,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt = null,
    string? Provider = null,
    string? Model = null,
    int Calls = 0,
    long InputTokens = 0,
    long OutputTokens = 0,
    decimal CostUsd = 0m,
    int CacheHits = 0,
    string? LogUri = null);

/// <summary>Per-requirement results: only <see cref="Passed"/> is a pass.</summary>
public static class RequirementStatus
{
    public const string Passed = "passed";
    public const string Failed = "failed";
    /// <summary>The generated test class did not compile.</summary>
    public const string NotCompiled = "not_compiled";
    /// <summary>The test was written but gave no result (batch timed out, build unreachable).</summary>
    public const string NotRun = "not_run";
    /// <summary>No test was written (per-run cap, provider failure, not testable in process).</summary>
    public const string NotGenerated = "not_generated";
    /// <summary>No code unit of the application implements it. Never a pass, never blocking.</summary>
    public const string NotCovered = "not_covered";
    /// <summary>
    /// An SME or Admin reviewed a requirement whose test failed, did not run or could not be written (behaviour that only
    /// exists in the legacy UI, checked another way) and accepted it, with a reason. Counts with the passes, said apart.
    /// </summary>
    public const string Accepted = "accepted";
}

public static class AcceptanceStatus
{
    public const string Running = "RUNNING";
    public const string Passed = "PASSED";
    public const string Failed = "FAILED";
    /// <summary>No requirement is covered by the application's code units.</summary>
    public const string NotCovered = "NOT_COVERED";
    public const string NoRequirements = "NO_REQUIREMENTS";
    /// <summary>The tests could not be run at all: not a measurement.</summary>
    public const string Errored = "ERRORED";
}

/// <summary>
/// The rules of the acceptance tests written from the requirements pack, all pure: reading requirements, tracing them to
/// the code units of an assembled application, validating what the writer answered (every case names its requirement, its
/// code units and endpoints), finding the test classes that do not compile, reading surefire's per-class results, and the
/// per-requirement verdicts. A requirement no unit covers is "not covered", never a pass; a test that does not compile
/// is reported as such, never dropped.
/// </summary>
public static partial class AcceptanceRules
{
    public const string FunctionalRequirement = "functional-requirement";
    public const string ProcessFlow = "process-flow";
    public static readonly string[] RequirementKinds = { FunctionalRequirement, ProcessFlow };

    public const string AcceptancePackageSuffix = ".acceptance";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ── requirements ────────────────────────────────────────────────────

    /// <summary>A section counts unless it was rejected or superseded.</summary>
    public static bool Counts(string state) => state is not ("REJECTED" or "SUPERSEDED");

    /// <summary>
    /// The requirements pack as acceptance tests see it: functional requirements (FR-nnn) and process flows (PF-nnn),
    /// the latest source version's sections when it has any, one per reference (the newest), in reference order.
    /// </summary>
    public static IReadOnlyList<AcceptanceRequirement> ReadRequirements(IEnumerable<RequirementRow> rows, Guid? latestVersionId)
    {
        var live = rows.Where(r => RequirementKinds.Contains(r.Kind) && Counts(r.State)).ToList();
        if (latestVersionId is { } v && live.Any(r => r.SourceVersionId == v)) live = live.Where(r => r.SourceVersionId == v).ToList();

        var byRef = new Dictionary<string, (AcceptanceRequirement Req, DateTimeOffset At)>(StringComparer.Ordinal);
        var fr = 0;
        var pf = 0;
        foreach (var r in live.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id))
        {
            var p = r.Payload;
            AcceptanceRequirement req;
            if (r.Kind == FunctionalRequirement)
            {
                fr++;
                var reference = Str(p, "reference") is { Length: > 0 } x ? x : $"FR-{fr:000}";
                var title = Str(p, "statement") is { Length: > 0 } s ? s : "(no statement)";
                var criteria = Strings(p, "acceptanceCriteria");
                if (criteria.Count == 0 && Str(p, "detail") is { Length: > 0 } d) criteria.Add(d);
                req = new(reference, r.Kind, r.Id, title, criteria, Strings(p, "sourceRoutines"));
            }
            else
            {
                pf++;
                var reference = $"PF-{pf:000}";
                var title = Str(p, "name") is { Length: > 0 } n ? n : "(unnamed flow)";
                var criteria = Strings(p, "steps").Select(s => $"Step: {s}")
                    .Concat(Strings(p, "gatingRules").Select(s => $"Rule: {s}")).ToList();
                if (Str(p, "outcome") is { Length: > 0 } o) criteria.Add($"Outcome: {o}");
                req = new(reference, r.Kind, r.Id, title, criteria, Strings(p, "supportingRoutines"));
            }
            byRef[req.Ref] = (req, r.CreatedAt);
        }
        return byRef.Values.Select(x => x.Req).OrderBy(x => x.Ref, StringComparer.Ordinal).ToList();
    }

    // ── tracing ─────────────────────────────────────────────────────────

    /// <summary>
    /// Whether a name a requirement gives ("save", "Product_model::save", `ProductModel`, "save()") means the code unit:
    /// its own name, its name qualified by its class or file, or the class / file it lives in (which covers all of it).
    /// </summary>
    public static bool NameMatches(string sourceName, AcceptanceUnit unit)
    {
        var wanted = CleanName(sourceName);
        if (wanted.Length == 0) return false;
        var name = CleanName(unit.Name);
        if (Same(wanted, name)) return true;

        var stem = Stem(unit.SourcePath);
        var (wantedQualifier, wantedShort) = Split(wanted);
        var (unitQualifier, unitShort) = Split(name);
        if (wantedQualifier is not null)
            return Same(wantedShort, unitShort)
                   && (unitQualifier is not null && Same(wantedQualifier, unitQualifier) || Same(wantedQualifier, stem));
        // A bare name: the routine itself, or the class / file that holds it.
        return Same(wanted, unitShort) || unitQualifier is not null && Same(wanted, unitQualifier) || Same(wanted, stem);
    }

    public static string CleanName(string raw)
    {
        var n = (raw ?? "").Trim().Trim('`', '"', '\'').Trim();
        var paren = n.IndexOf('(');
        if (paren > 0) n = n[..paren].Trim();
        return n.TrimStart('$', '\\');
    }

    private static (string? Qualifier, string Short) Split(string name)
    {
        var parts = name.Split(new[] { "::", "->", ".", "#", "\\" }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2 ? (null, name) : (parts[^2], parts[^1]);
    }

    private static string Stem(string path)
    {
        var file = path.Replace('\\', '/').Split('/')[^1];
        var dot = file.LastIndexOf('.');
        return dot > 0 ? file[..dot] : file;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<TracedRequirement> Trace(IReadOnlyList<AcceptanceRequirement> requirements, IReadOnlyList<AcceptanceUnit> units) =>
        requirements.Select(r =>
        {
            var matched = new List<AcceptanceUnit>();
            var outside = new List<string>();
            foreach (var source in r.SourceNames)
            {
                var hits = units.Where(u => NameMatches(source, u)).ToList();
                if (hits.Count == 0) outside.Add(CleanName(source));
                else foreach (var u in hits) if (!matched.Contains(u)) matched.Add(u);
            }
            return new TracedRequirement(r, matched, outside.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }).ToList();

    // ── names ───────────────────────────────────────────────────────────

    /// <summary>"FR-001" → "AcceptanceFr001Test".</summary>
    public static string TestClassName(string reference)
    {
        var parts = Regex.Split(reference, "[^A-Za-z0-9]+").Where(p => p.Length > 0)
            .Select(p => char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant());
        return "Acceptance" + string.Concat(parts) + "Test";
    }

    public static string TestPath(string basePackage, string className) =>
        $"src/test/java/{(basePackage + AcceptancePackageSuffix).Replace('.', '/')}/{className}.java";

    /// <summary>Where a react-python application's acceptance tests live, beside its <c>main.py</c>.</summary>
    public const string PythonTestDir = "backend/tests_acceptance";

    /// <summary>"FR-001" → "test_fr_001": a pytest module name that is a safe file name and a valid Python identifier.</summary>
    public static string TestModuleName(string reference)
    {
        var parts = Regex.Split(reference ?? "", "[^A-Za-z0-9]+").Where(p => p.Length > 0).Select(p => p.ToLowerInvariant()).ToList();
        return parts.Count == 0 ? "test_requirement" : "test_" + string.Join("_", parts);
    }

    /// <summary>The file of a react-python acceptance test module, from the application's root.</summary>
    public static string PythonTestPath(string moduleName) => $"{PythonTestDir}/{moduleName}.py";

    /// <summary>The file of a generated test in an application of the given stack.</summary>
    public static string TestPathFor(string stack, string basePackage, string className) =>
        IsPython(stack) ? PythonTestPath(className) : TestPath(basePackage, className);

    public static bool IsPython(string? stack) => string.Equals(stack, ReactPythonStack, StringComparison.OrdinalIgnoreCase);

    public const string ReactPythonStack = "react-python";
    public const string JavaSpringStack = "java-spring";

    /// <summary>The cache key of one requirement's test: everything the writer is shown about it.</summary>
    public static string InputHash(params string[] parts)
    {
        var sb = new StringBuilder();
        foreach (var p in parts) sb.Append(p.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(p).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..40].ToLowerInvariant();
    }

    // ── the writer's answer ─────────────────────────────────────────────

    /// <summary>
    /// The forced tool call's input, per requirement asked for: the test class put in the expected package under the
    /// expected name, and the cases that trace to it — a method the class really declares as a test, naming at least one
    /// of the requirement's covering code units. A requirement the answer left out, called untestable, or answered with
    /// no traced case has no test, with the reason. Entries for requirements that were not asked for are ignored.
    /// </summary>
    public static IReadOnlyList<GenerationOutcome> ParseAnswer(string toolInputJson, IReadOnlyList<TracedRequirement> asked, string basePackage) =>
        Parse(toolInputJson, asked, TestClassName, (source, className) => NormaliseSource(source, basePackage + AcceptancePackageSuffix, className),
            TestMethods, "Java", "the answer's source declares no class", "the generated class declares no test method");

    /// <summary>
    /// The same for a react-python application: each requirement's pytest module under its own name
    /// (<see cref="TestModuleName"/>), its cases the <c>test_…</c> functions the module really defines.
    /// </summary>
    public static IReadOnlyList<GenerationOutcome> ParsePythonAnswer(string toolInputJson, IReadOnlyList<TracedRequirement> asked) =>
        Parse(toolInputJson, asked, TestModuleName, (source, _) => NormalisePython(source), PythonTestFunctions, "Python",
            "the answer's source is empty", "the generated module defines no test function");

    /// <summary>The answer of the writer for an application of the given stack.</summary>
    public static IReadOnlyList<GenerationOutcome> ParseAnswerFor(string stack, string toolInputJson, IReadOnlyList<TracedRequirement> asked, string basePackage) =>
        IsPython(stack) ? ParsePythonAnswer(toolInputJson, asked) : ParseAnswer(toolInputJson, asked, basePackage);

    private static IReadOnlyList<GenerationOutcome> Parse(string toolInputJson, IReadOnlyList<TracedRequirement> asked,
        Func<string, string> nameOf, Func<string, string, string?> normalise, Func<string, IReadOnlySet<string>> testsOf,
        string language, string unusable, string noTests)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(toolInputJson); } catch (JsonException) { root = null; }
        var entries = (root?["tests"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var result = new List<GenerationOutcome>();
        foreach (var t in asked)
        {
            var reference = t.Requirement.Ref;
            var entry = entries.FirstOrDefault(e => Same((Text(e, "requirement") ?? "").Trim(), reference));
            if (entry is null) { result.Add(new(reference, null, "the writer's answer had no test for it")); continue; }
            if (entry["testable"] is JsonValue tv && tv.TryGetValue<bool>(out var testable) && !testable)
            {
                result.Add(new(reference, null, $"the writer could not test it in process: {Text(entry, "reason") ?? "no reason given"}"));
                continue;
            }
            var source = Text(entry, "source");
            if (string.IsNullOrWhiteSpace(source)) { result.Add(new(reference, null, $"the answer carried no {language} source")); continue; }

            var className = nameOf(reference);
            var code = normalise(source!, className);
            if (code is null) { result.Add(new(reference, null, unusable)); continue; }

            var methods = testsOf(code);
            var covering = t.Units.Select(u => u.Name).ToList();
            var cases = new List<AcceptanceCase>();
            foreach (var c in (entry["cases"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var method = (Text(c, "method") ?? "").Trim();
                if (!methods.Contains(method) || cases.Any(x => x.Method == method)) continue;
                var units = TextList(c, "units")
                    .Select(n => covering.FirstOrDefault(u => Same(CleanName(u), CleanName(n)))
                                 ?? t.Units.FirstOrDefault(u => NameMatches(n, u))?.Name)
                    .Where(n => n is not null).Select(n => n!).Distinct().ToList();
                if (units.Count == 0) continue;
                cases.Add(new(method, Text(c, "criterion") ?? "", units, TextList(c, "endpoints")));
            }
            if (cases.Count == 0)
            {
                result.Add(new(reference, null, methods.Count == 0
                    ? noTests
                    : "no test method was traced to a code unit that covers the requirement"));
                continue;
            }
            result.Add(new(reference, new GeneratedTest(reference, className, code, cases), null));
        }
        return result;
    }

    /// <summary>A Python module with its code fences dropped; null when nothing is left.</summary>
    public static string? NormalisePython(string source)
    {
        var s = StripFences(source);
        return s.Length == 0 ? null : s + "\n";
    }

    private static string StripFences(string source)
    {
        var s = source.Replace("\r\n", "\n").Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var first = s.IndexOf('\n');
            s = first < 0 ? "" : s[(first + 1)..];
            if (s.EndsWith("```", StringComparison.Ordinal)) s = s[..^3];
            s = s.Trim();
        }
        return s;
    }

    /// <summary>The names of the test functions pytest collects from a module (<c>def test_…</c>, also inside a <c>Test…</c> class).</summary>
    public static IReadOnlySet<string> PythonTestFunctions(string python)
    {
        var code = Regex.Replace(python ?? "", @"(?m)^[ \t]*#[^\n]*", "");
        return PythonTestFunction().Matches(code).Select(m => m.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);
    }

    [GeneratedRegex(@"^[ \t]*(?:async[ \t]+)?def[ \t]+(?<name>test\w*)[ \t]*\(", RegexOptions.Multiline)]
    private static partial Regex PythonTestFunction();

    /// <summary>The source in the given package under the given class name (code fences dropped); null when it has no class.</summary>
    public static string? NormaliseSource(string source, string package, string className)
    {
        var s = source.Replace("\r\n", "\n").Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var first = s.IndexOf('\n');
            s = first < 0 ? "" : s[(first + 1)..];
            if (s.EndsWith("```", StringComparison.Ordinal)) s = s[..^3];
            s = s.Trim();
        }
        var declaration = ClassDeclaration().Match(s);
        if (!declaration.Success) return null;
        var written = declaration.Groups["name"].Value;
        if (written != className) s = Regex.Replace(s, $@"\b{Regex.Escape(written)}\b", className);
        s = PackageDeclaration().IsMatch(s)
            ? PackageDeclaration().Replace(s, $"package {package};", 1)
            : $"package {package};\n\n{s}";
        return s + "\n";
    }

    /// <summary>The names of the methods annotated as tests.</summary>
    public static IReadOnlySet<string> TestMethods(string java)
    {
        var code = Regex.Replace(java, @"/\*.*?\*/|//[^\n]*", " ", RegexOptions.Singleline);
        return TestMethod().Matches(code).Select(m => m.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);
    }

    [GeneratedRegex(@"^[ \t]*(?:(?:public|final|abstract)\s+)*class\s+(?<name>\w+)", RegexOptions.Multiline)]
    private static partial Regex ClassDeclaration();

    [GeneratedRegex(@"^\s*package\s+[\w.]+\s*;", RegexOptions.Multiline)]
    private static partial Regex PackageDeclaration();

    // @Test / @ParameterizedTest / @RepeatedTest, any further annotations, then the method header.
    [GeneratedRegex(@"@(?:Test|ParameterizedTest|RepeatedTest)\b(?:\s*\([^)]*\))?(?:\s*@[\w.]+(?:\s*\((?:[^()]|\([^()]*\))*\))?)*\s*(?:(?:public|protected|final)\s+)*void\s+(?<name>\w+)\s*\(")]
    private static partial Regex TestMethod();

    // ── compile errors ──────────────────────────────────────────────────

    /// <summary>
    /// Which of the generated test classes a Maven compile log blames, each with its compiler messages. An empty answer
    /// for a failed build means the failure is not in the generated tests.
    /// </summary>
    public static IReadOnlyDictionary<string, string> CompileErrors(string log, IReadOnlyCollection<string> classNames)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? current = null;
        foreach (var raw in (log ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("[ERROR]", StringComparison.Ordinal)) { current = null; continue; }
            var m = JavaErrorFile().Match(line);
            if (m.Success)
            {
                current = classNames.Contains(m.Groups["class"].Value) ? m.Groups["class"].Value : null;
                if (current is null) continue;
                if (!result.TryGetValue(current, out var list)) result[current] = list = new List<string>();
                // Maven prints each compiler error twice (the log, then the failed goal): kept once.
                var message = line[(m.Index + m.Length - m.Groups["tail"].Length)..].Trim();
                if (list.Count < 6 && !list.Contains(message)) list.Add(message);
            }
            else if (current is not null && result[current].Count < 6 && Regex.IsMatch(line, @"^\[ERROR\]\s+(symbol|location|required|found|reason):"))
                result[current].Add(line["[ERROR]".Length..].Trim());
        }
        return result.ToDictionary(kv => kv.Key, kv => string.Join(" · ", kv.Value), StringComparer.Ordinal);
    }

    [GeneratedRegex(@"[/\\](?<class>\w+)\.java:(?<tail>\[?\d+.*)$")]
    private static partial Regex JavaErrorFile();

    // ── test results ────────────────────────────────────────────────────

    public sealed record ClassResult(int Tests, int Failed, int Skipped);

    /// <summary>Surefire's per-class lines ("Tests run: 2, … - in com.x.AcceptanceFr001Test"), by simple class name.</summary>
    public static IReadOnlyDictionary<string, ClassResult> ClassResults(string stdout)
    {
        var result = new Dictionary<string, ClassResult>(StringComparer.Ordinal);
        foreach (Match m in SurefireClass().Matches(stdout ?? ""))
        {
            var fqn = m.Groups["class"].Value;
            var outer = fqn.Split('$')[0];
            var simple = outer[(outer.LastIndexOf('.') + 1)..];
            int N(string g) => int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
            var add = new ClassResult(N("tests"), N("failures") + N("errors"), N("skipped"));
            result[simple] = result.TryGetValue(simple, out var had)
                ? new ClassResult(had.Tests + add.Tests, had.Failed + add.Failed, had.Skipped + add.Skipped)
                : add;
        }
        return result;
    }

    [GeneratedRegex(@"Tests run:\s*(?<tests>\d+),\s*Failures:\s*(?<failures>\d+),\s*Errors:\s*(?<errors>\d+),\s*Skipped:\s*(?<skipped>\d+),\s*Time elapsed:[^\r\n]*?\bin\s+(?<class>[\w.$]+)")]
    private static partial Regex SurefireClass();

    /// <summary>
    /// One pytest module's results: its tests (passed, failed or errored, skipped) and, when it could not even be loaded
    /// (a syntax error, a failing import), the collection error. Failures carry pytest's one-line reasons.
    /// </summary>
    public sealed record PytestModuleResult(int Tests, int Failed, int Skipped, string? LoadError, IReadOnlyList<string> Failures);

    /// <summary>
    /// The per-module results of a pytest run with <c>-rA</c>, by module name (<c>test_fr_001</c>), read from its "short
    /// test summary info": <c>PASSED path::test</c>, <c>FAILED path::test - reason</c>, <c>ERROR path::test - reason</c> (a
    /// test that errored counts as failed), <c>ERROR path - reason</c> (the module did not load), <c>SKIPPED [n] path:line:
    /// reason</c>, <c>XFAIL</c> (skipped) and <c>XPASS</c> (passed).
    /// </summary>
    public static IReadOnlyDictionary<string, PytestModuleResult> PytestResults(string log)
    {
        var text = (log ?? "").Replace("\r\n", "\n");
        var marker = text.LastIndexOf("short test summary info", StringComparison.Ordinal);
        if (marker >= 0) text = text[marker..];
        var acc = new Dictionary<string, (int Tests, int Failed, int Skipped, string? LoadError, List<string> Failures)>(StringComparer.Ordinal);
        (int Tests, int Failed, int Skipped, string? LoadError, List<string> Failures) Of(string module) =>
            acc.TryGetValue(module, out var had) ? had : (0, 0, 0, null, new List<string>());
        foreach (var raw in text.Split('\n'))
        {
            var m = PytestLine().Match(raw.Trim());
            if (!m.Success) continue;
            var status = m.Groups["status"].Value;
            var rest = m.Groups["rest"].Value;
            if (status == "SKIPPED")
            {
                var s = PytestSkipped().Match(rest);
                if (!s.Success) continue;
                var module = ModuleOf(s.Groups["path"].Value);
                var r = Of(module);
                var n = int.Parse(s.Groups["n"].Value, CultureInfo.InvariantCulture);
                acc[module] = (r.Tests + n, r.Failed, r.Skipped + n, r.LoadError, r.Failures);
                continue;
            }
            var t = PytestTarget().Match(rest);
            if (!t.Success) continue;
            var mod = ModuleOf(t.Groups["path"].Value);
            var cur = Of(mod);
            var test = t.Groups["test"].Success ? t.Groups["test"].Value : null;
            var reason = t.Groups["reason"].Success ? t.Groups["reason"].Value.Trim() : "";
            switch (status)
            {
                case "PASSED" or "XPASS":
                    acc[mod] = (cur.Tests + 1, cur.Failed, cur.Skipped, cur.LoadError, cur.Failures);
                    break;
                case "XFAIL":
                    acc[mod] = (cur.Tests + 1, cur.Failed, cur.Skipped + 1, cur.LoadError, cur.Failures);
                    break;
                case "ERROR" when test is null:
                    acc[mod] = (cur.Tests, cur.Failed, cur.Skipped, reason.Length > 0 ? reason : "the module could not be loaded", cur.Failures);
                    break;
                default: // FAILED, or ERROR of one test
                    if (cur.Failures.Count < 4) cur.Failures.Add(reason.Length > 0 ? $"{test}: {reason}" : test!);
                    acc[mod] = (cur.Tests + 1, cur.Failed + 1, cur.Skipped, cur.LoadError, cur.Failures);
                    break;
            }
        }
        return acc.ToDictionary(kv => kv.Key, kv => new PytestModuleResult(kv.Value.Tests, kv.Value.Failed, kv.Value.Skipped, kv.Value.LoadError, kv.Value.Failures),
            StringComparer.Ordinal);
    }

    private static string ModuleOf(string path)
    {
        var file = path.Replace('\\', '/').Split('/')[^1];
        return file.EndsWith(".py", StringComparison.Ordinal) ? file[..^3] : file;
    }

    [GeneratedRegex(@"^(?<status>PASSED|FAILED|ERROR|SKIPPED|XFAIL|XPASS)\s+(?<rest>.+)$")]
    private static partial Regex PytestLine();

    // "tests_acceptance/test_fr_001.py::test_a - assert 404 == 200" | "tests_acceptance/test_fr_002.py - ImportError: …"
    [GeneratedRegex(@"^(?<path>[^\s:]+\.py)(?:::(?<test>.+?))?(?:\s+-\s+(?<reason>.*))?$")]
    private static partial Regex PytestTarget();

    // "[1] tests_acceptance/test_fr_004.py:5: needs the network"
    [GeneratedRegex(@"^\[(?<n>\d+)\]\s+(?<path>[^\s:]+\.py)")]
    private static partial Regex PytestSkipped();

    /// <summary>The first lines surefire printed about a failing class: the method and the assertion that did not hold.</summary>
    public static string FailureExcerpt(string stdout, string className, int max = 400)
    {
        var lines = (stdout ?? "").Replace("\r\n", "\n").Split('\n');
        var picked = new List<string>();
        for (var i = 0; i < lines.Length && picked.Count < 4; i++)
        {
            var l = lines[i].Trim();
            if (!l.Contains(className, StringComparison.Ordinal) || l.Contains("Tests run:", StringComparison.Ordinal)) continue;
            if (!l.StartsWith("[ERROR]", StringComparison.Ordinal)) continue;
            picked.Add(l["[ERROR]".Length..].Trim());
            // The exception's own message follows its header on a line without a prefix.
            if (i + 1 < lines.Length && lines[i + 1].Trim() is { Length: > 0 } next && !next.StartsWith('[') && !next.StartsWith("at ", StringComparison.Ordinal))
                picked.Add(next);
        }
        var text = string.Join(" · ", picked);
        return text.Length <= max ? text : text[..max] + "…";
    }

    // ── verdicts ────────────────────────────────────────────────────────

    public static AcceptanceCounts Count(IReadOnlyList<AcceptanceResult> results)
    {
        int C(string s) => results.Count(r => r.Status == s);
        var notCovered = C(RequirementStatus.NotCovered);
        var accepted = C(RequirementStatus.Accepted);
        return new AcceptanceCounts(results.Count, results.Count - notCovered, C(RequirementStatus.Passed) + accepted, C(RequirementStatus.Failed),
            C(RequirementStatus.NotCompiled), C(RequirementStatus.NotRun), C(RequirementStatus.NotGenerated), notCovered, accepted);
    }

    /// <summary>The run's status and its one sentence. Not-covered requirements are always named in it.</summary>
    public static (string Status, string Summary) Verdict(AcceptanceCounts c)
    {
        if (c.Requirements == 0)
            return (AcceptanceStatus.NoRequirements, "Acceptance: the project has no functional requirements or process flows, so nothing was tested.");
        var notCovered = c.NotCovered > 0 ? $"{c.NotCovered} not covered by these code units" : "";
        if (c.Covered == 0)
            return (AcceptanceStatus.NotCovered, $"Acceptance: none of the {c.Requirements} requirement(s) is covered by these code units, so nothing was tested.");
        var parts = new List<string> { $"{c.Passed} of {c.Covered} covered requirement(s) pass ({Percent(c.Passed, c.Covered)})"
                                       + (c.Accepted > 0 ? $", {c.Accepted} of them accepted by review" : "") };
        if (c.Failed > 0) parts.Add($"{c.Failed} failed");
        if (c.NotCompiled > 0) parts.Add($"{c.NotCompiled} test(s) did not compile");
        if (c.NotRun > 0) parts.Add($"{c.NotRun} did not run");
        if (c.NotGenerated > 0) parts.Add($"{c.NotGenerated} without a test");
        if (notCovered.Length > 0) parts.Add(notCovered);
        return (c.Passed == c.Covered ? AcceptanceStatus.Passed : AcceptanceStatus.Failed, "Acceptance: " + string.Join("; ", parts) + ".");
    }

    private static string Percent(int part, int whole)
    {
        var p = whole <= 0 ? 0 : 100.0 * part / whole;
        return p.ToString(p % 1 == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>
    /// The report with requirement <paramref name="reference"/> accepted by review, or why it cannot be: only a requirement
    /// whose test failed, did not run, did not compile or could not be written is accepted; the counts and the sentence
    /// are worked out again. Pure.
    /// </summary>
    public static (AcceptanceReport? Report, string? Error) Accept(AcceptanceReport report, string reference, string who, string reason)
    {
        var target = report.Results.FirstOrDefault(r => string.Equals(r.Ref, reference, StringComparison.OrdinalIgnoreCase));
        if (target is null) return (null, $"No requirement {reference} in this application's acceptance results.");
        if (target.Status is RequirementStatus.Passed or RequirementStatus.Accepted)
            return (null, $"{target.Ref} already {(target.Status == RequirementStatus.Passed ? "passes" : "is accepted")}.");
        if (target.Status == RequirementStatus.NotCovered)
            return (null, $"{target.Ref} is not covered by this application's code units, so there is nothing here to accept; it does not block.");
        var results = report.Results.Select(r => r != target ? r : r with
        {
            Status = RequirementStatus.Accepted,
            Detail = $"accepted by {who}: {reason} (was {r.Status.Replace('_', ' ')}: {r.Detail})",
        }).ToList();
        var counts = Count(results);
        var (status, summary) = Verdict(counts);
        return (report with { Results = results, Counts = counts, Status = status, Summary = summary }, null);
    }

    // ── the stored report ───────────────────────────────────────────────

    public static string Serialize(AcceptanceReport report) => JsonSerializer.Serialize(report, Json);

    public static AcceptanceReport? ReadReport(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<AcceptanceReport>(json, Json) is { Status: not null, Counts: not null } r ? r : null; }
        catch (JsonException) { return null; }
    }

    // ── JSON helpers ────────────────────────────────────────────────────

    private static string? Text(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static List<string> TextList(JsonObject o, string name) =>
        (o[name] as JsonArray ?? new JsonArray()).OfType<JsonValue>()
            .Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).ToList();

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static List<string> Strings(JsonElement e, string name)
    {
        var list = new List<string>();
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in a.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s) list.Add(s);
        return list;
    }
}
