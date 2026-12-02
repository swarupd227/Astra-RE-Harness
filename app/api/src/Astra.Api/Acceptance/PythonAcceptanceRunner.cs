using System.Text;
using Astra.Api.Validation;

namespace Astra.Api.Acceptance;

/// <summary>
/// The two Python steps the react-python acceptance run needs, so the loop can be tested without pip or pytest:
/// <c>Prepare</c> makes the back end's virtual environment and installs its requirements (<see cref="PythonRunner.PrepareAsync"/>),
/// <c>Test</c> runs python with the given arguments in it from the back end's directory (<see cref="PythonRunner.RunInVenvAsync"/>).
/// </summary>
public sealed record PythonBuild(
    Func<string, CancellationToken, Task<(int ExitCode, string Log)>> Prepare,
    Func<string, string, CancellationToken, Task<(int ExitCode, string Log)>> Test)
{
    public static PythonBuild Venv { get; } = new(PythonRunner.PrepareAsync, PythonRunner.RunInVenvAsync);
}

/// <summary>
/// Runs the generated acceptance tests of an assembled react-python application: its back end is written to a directory of
/// its own with the tests under <c>backend/tests_acceptance/</c>, its requirements installed in a fresh virtual environment,
/// and pytest runs the test modules a few at a time (each run bounded by <see cref="PythonRunner.RunTimeout"/>). The
/// units' own tests are not run and the assembly's own build and test result is never touched: a module that does not
/// load is reported as not compiled, the rest still run.
/// </summary>
public static class PythonAcceptanceRunner
{
    public const int ModulesPerBatch = 8;

    /// <summary>The back end's files (the application's own acceptance folder left out) and the generated test modules.</summary>
    public static Dictionary<string, string> Sources(IReadOnlyDictionary<string, string> files, IEnumerable<GeneratedTest> tests)
    {
        var sources = files
            .Where(f => f.Key.StartsWith("backend/", StringComparison.Ordinal)
                        && !f.Key.StartsWith(AcceptanceRules.PythonTestDir + "/", StringComparison.Ordinal))
            .ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
        foreach (var t in tests) sources[AcceptanceRules.PythonTestPath(t.ClassName)] = t.Source;
        sources[AcceptanceRules.PythonTestDir + "/conftest.py"] = NetworkGuard;
        return sources;
    }

    /// <summary>
    /// Written beside the generated tests: any connection to a host other than this machine fails at once with a message
    /// that says so, so a test that forgot to replace an outside call fails clearly instead of calling a live service.
    /// The in-process TestClient opens no socket and is unaffected.
    /// </summary>
    public const string NetworkGuard = """
        # Acceptance tests run without the network: an outside call that a test did not replace fails here, clearly.
        import socket

        import pytest

        _real_connect = socket.socket.connect


        def _guarded_connect(self, address, *args, **kwargs):
            host = address[0] if isinstance(address, tuple) else address
            if host in ("127.0.0.1", "::1", "localhost"):
                return _real_connect(self, address, *args, **kwargs)
            raise ConnectionRefusedError(
                f"network is blocked in acceptance tests: the test reached {host!r}; replace the outside call "
                "the way the unit's own tests do (app.dependency_overrides)")


        @pytest.fixture(autouse=True)
        def _no_network(monkeypatch):
            monkeypatch.setattr(socket.socket, "connect", _guarded_connect)
            yield
        """;

    /// <summary>The pytest arguments of one batch, from the back end's directory.</summary>
    public static string Arguments(IEnumerable<GeneratedTest> batch) =>
        "-m pytest -p no:cacheprovider --continue-on-collection-errors -rA "
        + string.Join(" ", batch.Select(t => $"{AcceptanceRules.PythonTestDir["backend/".Length..]}/{t.ClassName}.py"));

    public static async Task<AcceptanceExecution> RunAsync(
        IReadOnlyDictionary<string, string> files, IReadOnlyList<GeneratedTest> tests, PythonBuild build,
        Action<int, int> progress, Action<string> note, CancellationToken ct)
    {
        var byRef = new Dictionary<string, ExecutedTest>(StringComparer.Ordinal);
        var log = new StringBuilder();
        var dir = Path.Combine(Path.GetTempPath(), $"astra-acceptance-{Guid.NewGuid():N}");
        string? error = null;
        try
        {
            foreach (var (path, content) in Sources(files, tests))
            {
                var abs = Path.Combine(dir, path);
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                await File.WriteAllTextAsync(abs, content, ct);
            }
            var backend = Path.Combine(dir, "backend");
            if (!File.Exists(Path.Combine(backend, "main.py")))
                error = "the assembled application has no backend/main.py to test";
            else
            {
                var (prepExit, prepLog) = await build.Prepare(backend, ct);
                log.AppendLine("=== acceptance: virtual environment + pip install -r requirements.txt ===").AppendLine(Tail(prepLog, 20_000));
                if (prepExit != 0) error = "the back end's requirements could not be installed (the log says why)";
            }
            if (error is not null)
            {
                log.AppendLine("=== " + error + " ===");
                foreach (var t in tests) byRef[t.Ref] = new(RequirementStatus.NotRun, error, 0, 0);
                return new AcceptanceExecution(byRef, error, log.ToString());
            }

            var done = 0;
            for (var i = 0; i < tests.Count; i += ModulesPerBatch)
            {
                ct.ThrowIfCancellationRequested();
                var batch = tests.Skip(i).Take(ModulesPerBatch).ToList();
                progress(done, tests.Count);
                var (exit, output) = await build.Test(backend, Arguments(batch), ct);
                var timedOut = output.Contains("=== timed out after", StringComparison.Ordinal);
                log.AppendLine().AppendLine($"=== acceptance tests: {string.Join(", ", batch.Select(t => t.Ref))} · exit {exit}{(timedOut ? " · timed out" : "")} ===")
                    .AppendLine(Tail(output, 60_000));
                var results = AcceptanceRules.PytestResults(output);
                foreach (var t in batch) byRef[t.Ref] = Judge(results.GetValueOrDefault(t.ClassName), timedOut);
                var unloaded = batch.Count(t => byRef[t.Ref].Status == RequirementStatus.NotCompiled);
                if (unloaded > 0) note($"{unloaded} acceptance test module(s) do not load and are reported as such; the rest ran.");
                done += batch.Count;
            }
            return new AcceptanceExecution(byRef, null, log.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var why = $"the Python test run failed: {ex.Message}";
            log.AppendLine().AppendLine("=== " + why + " ===");
            foreach (var t in tests.Where(t => !byRef.ContainsKey(t.Ref))) byRef[t.Ref] = new(RequirementStatus.NotRun, why, 0, 0);
            return new AcceptanceExecution(byRef, why, log.ToString());
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// A requirement passes only when its module ran at least one test and none failed; a module that did not load is
    /// "not compiled", the reason pytest gave.
    /// </summary>
    public static ExecutedTest Judge(AcceptanceRules.PytestModuleResult? result, bool timedOut)
    {
        if (result is null)
            return new(RequirementStatus.NotRun, timedOut ? "its batch did not finish in time" : "pytest reported no result for the test module", 0, 0);
        if (result.LoadError is { } load && result.Tests == 0)
            return new(RequirementStatus.NotCompiled, "the test module does not load: " + Cut(load), 0, 0);
        if (result.Failed > 0)
        {
            var excerpt = Cut(string.Join(" · ", result.Failures));
            return new(RequirementStatus.Failed, $"{result.Failed} of {result.Tests} test(s) fail" + (excerpt.Length > 0 ? $": {excerpt}" : ""), result.Tests, result.Failed);
        }
        if (result.Tests - result.Skipped <= 0)
            return new(RequirementStatus.NotRun, "no test of the module ran (all skipped or none found)", result.Tests, 0);
        return new(RequirementStatus.Passed,
            $"{result.Tests - result.Skipped} test(s) pass" + (result.Skipped > 0 ? $", {result.Skipped} skipped" : ""), result.Tests, 0);
    }

    private static string Cut(string s, int max = 400) => s.Length <= max ? s : s[..max] + "…";

    private static string Tail(string s, int max) => string.IsNullOrEmpty(s) || s.Length <= max ? s ?? "" : "…" + s[^max..];
}
