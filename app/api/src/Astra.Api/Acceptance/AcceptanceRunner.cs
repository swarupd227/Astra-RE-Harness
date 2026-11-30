using System.Text;
using Astra.Api.Assembly;
using Astra.Api.Validation;

namespace Astra.Api.Acceptance;

/// <summary>The two Maven calls the acceptance run needs, so the loop can be tested without a build service.</summary>
public sealed record JavaBuild(
    Func<IReadOnlyList<MavenClient.JavaSource>, CancellationToken, Task<MavenClient.CompileSummary>> Compile,
    Func<string, IReadOnlyList<string>, CancellationToken, Task<MavenClient.TestSummary>> Test);

/// <summary>One requirement's test after the build and the run.</summary>
public sealed record ExecutedTest(string Status, string Detail, int Tests, int Failed);

/// <param name="Error">Set when the tests could not be run at all (the build service failed); nothing was measured.</param>
public sealed record AcceptanceExecution(IReadOnlyDictionary<string, ExecutedTest> ByRef, string? Error, string Log);

/// <summary>
/// Compiles the generated acceptance tests with the assembled application and runs them in batches. The tests are built
/// apart from the units' own tests, so a test that does not compile can never change the assembly's build or test
/// result: its class is reported as not compiled, left out, and the rest are built again.
/// </summary>
public static class AcceptanceRunner
{
    public const int ClassesPerBatch = 6;
    public const int MaxCompileRounds = 5;

    /// <summary>
    /// What is sent to the build: the application's sources and resources, each unit's test application (what a test
    /// boots) and the acceptance tests. The units' own test classes are left out.
    /// </summary>
    public static List<MavenClient.JavaSource> Sources(IReadOnlyDictionary<string, string> files, string basePackage, IEnumerable<GeneratedTest> tests)
    {
        var testApp = "/" + JavaSpringAssembler.UnitTestAppName + ".java";
        var sources = files
            .Where(f => !f.Key.StartsWith("units/", StringComparison.Ordinal) && f.Key != "ASSEMBLY.md")
            .Where(f => !f.Key.StartsWith("src/test/java/", StringComparison.Ordinal) || f.Key.EndsWith(testApp, StringComparison.Ordinal))
            .Select(f => new MavenClient.JavaSource(f.Key, f.Value)).ToList();
        sources.AddRange(tests.Select(t => new MavenClient.JavaSource(AcceptanceRules.TestPath(basePackage, t.ClassName), t.Source)));
        return sources;
    }

    public static async Task<AcceptanceExecution> RunAsync(
        IReadOnlyDictionary<string, string> files, string basePackage, IReadOnlyList<GeneratedTest> tests, JavaBuild build,
        Action<int, int> progress, Action<string> note, CancellationToken ct)
    {
        var byRef = new Dictionary<string, ExecutedTest>(StringComparer.Ordinal);
        var log = new StringBuilder();
        var remaining = tests.ToList();
        string? artifact = null;
        try
        {
            for (var round = 1; remaining.Count > 0 && artifact is null; round++)
            {
                ct.ThrowIfCancellationRequested();
                var compile = await build.Compile(Sources(files, basePackage, remaining), ct);
                log.AppendLine($"=== acceptance test-compile, round {round}: {remaining.Count} test class(es), exit {compile.ExitCode} ===").AppendLine(Tail(compile.Log, 40_000));
                if (compile.ExitCode == 0) { artifact = compile.ArtifactId; break; }

                var blamed = AcceptanceRules.CompileErrors(compile.Log, remaining.Select(t => t.ClassName).ToList());
                if (blamed.Count == 0 || round >= MaxCompileRounds)
                {
                    var why = blamed.Count == 0
                        ? "the acceptance build failed outside the generated test classes (the log says where)"
                        : $"the tests still did not build after {MaxCompileRounds} rounds";
                    foreach (var t in remaining)
                        byRef[t.Ref] = blamed.TryGetValue(t.ClassName, out var m)
                            ? new(RequirementStatus.NotCompiled, $"the test does not compile: {m}", 0, 0)
                            : new(RequirementStatus.NotRun, why, 0, 0);
                    remaining.Clear();
                    break;
                }
                foreach (var t in remaining.Where(t => blamed.ContainsKey(t.ClassName)).ToList())
                {
                    byRef[t.Ref] = new(RequirementStatus.NotCompiled, $"the test does not compile: {blamed[t.ClassName]}", 0, 0);
                    remaining.Remove(t);
                }
                note($"{blamed.Count} acceptance test class(es) do not compile and are reported as such; building the rest again.");
            }

            var package = basePackage + AcceptanceRules.AcceptancePackageSuffix;
            var done = 0;
            for (var i = 0; artifact is not null && i < remaining.Count; i += ClassesPerBatch)
            {
                ct.ThrowIfCancellationRequested();
                var batch = remaining.Skip(i).Take(ClassesPerBatch).ToList();
                progress(done, remaining.Count);
                var args = new List<string>
                {
                    "-Dtest=" + string.Join(",", batch.Select(t => $"{package}.{t.ClassName}")),
                    "-Dsurefire.failIfNoSpecifiedTests=false", "-DfailIfNoTests=false",
                };
                var run = await build.Test(artifact, args, ct);
                log.AppendLine().AppendLine($"=== acceptance tests: {string.Join(", ", batch.Select(t => t.Ref))} · exit {run.ExitCode}{(run.TimedOut ? " · timed out" : "")} ===")
                    .AppendLine(Tail(run.Stdout, 60_000));
                if (!string.IsNullOrWhiteSpace(run.Stderr)) log.AppendLine("--- stderr ---").AppendLine(Tail(run.Stderr, 8_000));
                var results = AcceptanceRules.ClassResults(run.Stdout);
                foreach (var t in batch) byRef[t.Ref] = Judge(t, results.GetValueOrDefault(t.ClassName), run);
                done += batch.Count;
            }
            return new AcceptanceExecution(byRef, null, log.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var why = $"the build service failed: {ex.Message}";
            log.AppendLine().AppendLine("=== " + why + " ===");
            foreach (var t in remaining.Where(t => !byRef.ContainsKey(t.Ref))) byRef[t.Ref] = new(RequirementStatus.NotRun, why, 0, 0);
            return new AcceptanceExecution(byRef, why, log.ToString());
        }
    }

    /// <summary>A requirement passes only when its test class ran at least one test and none failed.</summary>
    public static ExecutedTest Judge(GeneratedTest test, AcceptanceRules.ClassResult? result, MavenClient.TestSummary run)
    {
        if (result is null)
            return new(RequirementStatus.NotRun, run.TimedOut ? "its batch did not finish in time" : "the build reported no result for the test class", 0, 0);
        if (result.Failed > 0)
        {
            var excerpt = AcceptanceRules.FailureExcerpt(run.Stdout, test.ClassName);
            return new(RequirementStatus.Failed, $"{result.Failed} of {result.Tests} test(s) fail" + (excerpt.Length > 0 ? $": {excerpt}" : ""), result.Tests, result.Failed);
        }
        if (result.Tests - result.Skipped <= 0)
            return new(RequirementStatus.NotRun, "no test of the class ran (all skipped or none found)", result.Tests, 0);
        return new(RequirementStatus.Passed,
            $"{result.Tests - result.Skipped} test(s) pass" + (result.Skipped > 0 ? $", {result.Skipped} skipped" : ""), result.Tests, 0);
    }

    private static string Tail(string s, int max) => string.IsNullOrEmpty(s) || s.Length <= max ? s ?? "" : "…" + s[^max..];
}
