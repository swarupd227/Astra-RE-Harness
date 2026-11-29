using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Astra.Api.Storage;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Validation;

/// <summary>
/// Stage-2 validation: materialise the scaffold (which by this point
/// includes the auto-generated SignedSpecPack) and run <c>dotnet test</c>.
/// Captures the test runner output to a MinIO blob, parses pass/fail/skip
/// counts out of the standard <c>Passed!</c>/<c>Failed!</c> summary line,
/// and writes a <see cref="ValidationRun"/> row with stage = TEST_PACK.
///
/// Test-pack failures don't crash the validator — they're a normal output
/// state. The commit-blocker in <c>ScaffoldEndpoints</c> uses the PASSED
/// status here as the gate.
/// </summary>
public sealed class TestPackValidator
{
    // Two known dotnet-test summary formats:
    //   A) Single-line:  "Passed!  - Failed: 0, Passed: 11, Skipped: 0, Total: 11, Duration: 3 s"
    //                    (older "console-logger" output, still used in some 6.0 builds)
    //   B) Multi-line:   "Test Run Successful." / "Total tests: N" / "     Passed: N"
    //                    (default vstest output on .NET 8 SDK 8.0.421)
    private static readonly Regex SummaryLineSingle = new(
        @"^(?<verdict>Passed|Failed)!\s+-\s+Failed:\s*(?<failed>\d+),\s*Passed:\s*(?<passed>\d+),\s*Skipped:\s*(?<skipped>\d+),\s*Total:\s*(?<total>\d+)",
        RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex VerdictMulti = new(
        @"^Test Run (?<verdict>Successful|Failed)\.\s*$",
        RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex TotalMulti = new(
        @"^Total tests:\s*(?<total>\d+)",
        RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex PassedMulti = new(
        @"^\s+Passed:\s*(?<passed>\d+)",
        RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex FailedMulti = new(
        @"^\s+Failed:\s*(?<failed>\d+)",
        RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex SkippedMulti = new(
        @"^\s+Skipped:\s*(?<skipped>\d+)",
        RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromMinutes(10);
    // npm install can legitimately take longer than a dotnet build on a
    // cold cache — this is only exercised by angular-dotnet8.
    private static readonly TimeSpan NpmTimeout = TimeSpan.FromMinutes(8);

    // Jest's default text-reporter summary: "Tests:       2 failed, 5 passed, 7 total"
    // (categories with a zero count are sometimes omitted entirely, so each
    // is parsed independently rather than with one fixed-order pattern).
    private static readonly Regex JestTestsLine = new(
        @"^Tests:\s+(?<body>.+)$", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex JestFailed = new(@"(?<n>\d+)\s+failed", RegexOptions.Compiled);
    private static readonly Regex JestPassed = new(@"(?<n>\d+)\s+passed", RegexOptions.Compiled);
    private static readonly Regex JestSkipped = new(@"(?<n>\d+)\s+skipped", RegexOptions.Compiled);
    private static readonly Regex JestTotal = new(@"(?<n>\d+)\s+total", RegexOptions.Compiled);

    private readonly AppDbContext _db;
    private readonly IBlobClient _blob;
    private readonly StorageOptions _storage;
    private readonly IAuditLogger _audit;
    private readonly MavenClient _maven;
    private readonly ILogger<TestPackValidator> _log;

    public TestPackValidator(
        AppDbContext db,
        IBlobClient blob,
        StorageOptions storage,
        IAuditLogger audit,
        MavenClient maven,
        ILogger<TestPackValidator> log)
    {
        _db = db;
        _blob = blob;
        _storage = storage;
        _audit = audit;
        _maven = maven;
        _log = log;
    }

    public async Task<ValidationRun> RunAsync(
        Guid scaffoldId,
        DevPersonaContext? actor,
        CancellationToken ct)
    {
        var scaffold = await _db.Scaffolds.FirstOrDefaultAsync(s => s.Id == scaffoldId, ct)
            ?? throw new InvalidOperationException($"Scaffold {scaffoldId} not found.");

        var run = new ValidationRun
        {
            Id = Guid.NewGuid(),
            ScaffoldId = scaffold.Id,
            SpecId = scaffold.SpecId,
            Stage = "TEST_PACK",
            Status = "RUNNING",
            Summary = "Test pack queued",
            StartedAt = DateTimeOffset.UtcNow,
        };
        _db.ValidationRuns.Add(run);
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(
            "validation.started", "scaffold", scaffold.Id, actor,
            payload: new { runId = run.Id, stage = run.Stage, targetPlatform = scaffold.TargetPlatform },
            ct: ct);

        try
        {
            // P5 — bounded executor pool: at most Validation:MaxConcurrentGates run at once; the rest queue here.
            using var gateSlot = await GateExecutorPool.Shared.AcquireForAsync(_db, run, "test", ct);
            if (run.Summary.StartsWith("Waiting for", StringComparison.Ordinal))
            {
                run.Summary = "Running";
                await _db.SaveChangesAsync(ct);
            }
            // Phase 5.5: dispatch by target platform. java-spring scaffolds
            // round-trip through the maven sidecar (mvn test); dotnet8
            // scaffolds keep the original in-process `dotnet test` path.
            // angular-dotnet8 runs both `dotnet test` (backend/) and
            // `npm test` / jest (frontend/) and reports one combined verdict.
            // angular-java pairs the same jest frontend/ run with a maven-
            // sidecar `mvn test` on backend/, like java-spring's backend half.
            if (string.Equals(scaffold.TargetPlatform, "java-spring", StringComparison.OrdinalIgnoreCase))
            {
                await RunJavaTestPackAsync(scaffold, run, actor, ct);
                return run;
            }
            if (string.Equals(scaffold.TargetPlatform, "angular-dotnet8", StringComparison.OrdinalIgnoreCase))
            {
                return await RunAngularDotnetTestPackAsync(scaffold, run, actor, ct);
            }
            if (string.Equals(scaffold.TargetPlatform, "angular-java", StringComparison.OrdinalIgnoreCase))
            {
                return await RunAngularJavaTestPackAsync(scaffold, run, actor, ct);
            }
            if (string.Equals(scaffold.TargetPlatform, CompileValidator.ReactPythonStack, StringComparison.OrdinalIgnoreCase))
            {
                return await RunReactPythonTestPackAsync(scaffold, run, actor, ct);
            }
            return await RunDotnetTestPackAsync(scaffold, run, actor, ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Test pack validation crashed for scaffold {Scaffold}", scaffold.Id);
            run.Status = "ERRORED";
            run.ErrorCode = "test_pack.runner_crashed";
            run.Summary = $"Runner error: {ex.GetType().Name}: {ex.Message}";
            run.CompletedAt = DateTimeOffset.UtcNow;
            try { await _db.SaveChangesAsync(ct); }
            catch (Exception saveEx) { _log.LogError(saveEx, "Could not persist ERRORED state"); }

            await _audit.LogAsync(
                "validation.completed", "scaffold", scaffold.Id, actor,
                payload: new { runId = run.Id, stage = run.Stage, status = run.Status, error = ex.Message },
                ct: ct);
            return run;
        }
    }

    private async Task<ValidationRun> RunDotnetTestPackAsync(
        Persistence.Entities.Scaffold scaffold,
        ValidationRun run,
        DevPersonaContext? actor,
        CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"astra-testpack-{run.Id:N}");
        try
        {
            // 1. Materialise the scaffold (including the generated SignedSpecPack).
            var manifestText = await _blob.GetTextAsync(scaffold.PackageBlobUri, ct);
            using var manifest = JsonDocument.Parse(manifestText);
            var files = manifest.RootElement.GetProperty("files");

            Directory.CreateDirectory(tempDir);
            int fileCount = 0;
            foreach (var file in files.EnumerateArray())
            {
                var relPath = file.GetProperty("path").GetString()!;
                var content = file.GetProperty("content").GetString() ?? "";
                var abs = Path.Combine(tempDir, relPath);
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                await File.WriteAllTextAsync(abs, content, ct);
                fileCount++;
            }

            // 2. Run `dotnet test`. We target the tests/ project explicitly
            //    so the runner doesn't try to also run src/ as a test project.
            var (exitCode, log) = await RunDotnetTestAsync(tempDir, ct);

            // 3. Parse the summary out of the log. Try the single-line format
            //    first; fall through to the multi-line format on .NET 8 SDK.
            int passed = 0, failed = 0, skipped = 0, total = 0;
            string verdict = "Unknown";
            var singleMatches = SummaryLineSingle.Matches(log);
            if (singleMatches.Count > 0)
            {
                foreach (Match m in singleMatches)
                {
                    if (verdict == "Unknown") verdict = m.Groups["verdict"].Value;
                    else if (m.Groups["verdict"].Value == "Failed") verdict = "Failed";
                    failed += int.Parse(m.Groups["failed"].Value);
                    passed += int.Parse(m.Groups["passed"].Value);
                    skipped += int.Parse(m.Groups["skipped"].Value);
                    total += int.Parse(m.Groups["total"].Value);
                }
            }
            else
            {
                // Multi-line. There can be multiple "Total tests:" sections
                // (one per assembly); sum across all of them.
                foreach (Match m in TotalMulti.Matches(log))   total += int.Parse(m.Groups["total"].Value);
                foreach (Match m in PassedMulti.Matches(log))  passed += int.Parse(m.Groups["passed"].Value);
                foreach (Match m in FailedMulti.Matches(log))  failed += int.Parse(m.Groups["failed"].Value);
                foreach (Match m in SkippedMulti.Matches(log)) skipped += int.Parse(m.Groups["skipped"].Value);
                var v = VerdictMulti.Matches(log);
                if (v.Count > 0)
                {
                    verdict = v.Cast<Match>().Any(m => m.Groups["verdict"].Value == "Failed") ? "Failed" : "Passed";
                }
            }

            // 4. Upload the runner log to MinIO.
            var logKey = $"validation/{run.Id:N}/test-pack.log";
            var logUri = await _blob.PutTextAsync(
                _storage.Buckets.Scaffolds, logKey, log, "text/plain", ct);

            // 5. Persist verdict + metrics.
            run.LogBlobUri = logUri;
            run.MetricsJson = JsonSerializer.Serialize(new
            {
                exitCode,
                verdict,
                passed,
                failed,
                skipped,
                total,
                fileCount,
            });
            run.CompletedAt = DateTimeOffset.UtcNow;

            if (total == 0 && exitCode != 0 && TestBuildFailure.TryRead(log, out var buildErrors, out var firstError))
            {
                // The tests did not compile: the generated code's fault, so FAILED — the fix loop regenerates with the
                // compiler errors in hand instead of stopping as if the runner were down.
                run.Status = "FAILED";
                run.ErrorCode = "test_pack.tests_did_not_compile";
                run.Summary = TestBuildFailure.Summary(buildErrors, firstError);
            }
            else if (total == 0)
            {
                // No tests detected at all and no compiler error to blame — a missing test project or a runner that
                // did not start. ERRORED, so the report-card page differentiates from "ran but every test failed".
                run.Status = "ERRORED";
                run.ErrorCode = "test_pack.no_tests_detected";
                run.Summary = exitCode == 0
                    ? "No tests detected"
                    : $"dotnet test exited {exitCode}; no test summary parsed";
            }
            else if (failed == 0 && exitCode == 0)
            {
                run.Status = "PASSED";
                run.Summary = skipped == 0
                    ? $"All {total} tests passed"
                    : $"{passed}/{total} passed · {skipped} skipped";
            }
            else
            {
                run.Status = "FAILED";
                run.ErrorCode = "test_pack.tests_failed";
                run.Summary = $"{failed} of {total} tests failed · {passed} passed · {skipped} skipped";
            }

            await _db.SaveChangesAsync(ct);

            await _audit.LogAsync(
                "validation.completed", "scaffold", scaffold.Id, actor,
                payload: new
                {
                    runId = run.Id,
                    stage = run.Stage,
                    status = run.Status,
                    summary = run.Summary,
                    metrics = JsonDocument.Parse(run.MetricsJson),
                },
                ct: ct);

            _log.LogInformation(
                "Test pack validation for scaffold {Scaffold}: {Status} ({Summary})",
                scaffold.Id, run.Status, run.Summary);

            return run;
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (Exception ex) { _log.LogWarning(ex, "Failed to clean up {Dir}", tempDir); }
        }
    }

    /// <summary>
    /// angular-dotnet8: runs `dotnet test` against backend/tests (the exact
    /// same helper the dotnet8-only path uses, pointed at the subdirectory)
    /// and `npm install` + `npm test` (jest, per the archetype's package.json
    /// — no Karma/headless-browser dependency) against frontend/, then sums
    /// both test runs into one PASSED/FAILED verdict and one combined
    /// pass/fail/skip/total count.
    /// </summary>
    private async Task<ValidationRun> RunAngularDotnetTestPackAsync(
        Persistence.Entities.Scaffold scaffold,
        ValidationRun run,
        DevPersonaContext? actor,
        CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"astra-testpack-{run.Id:N}");
        try
        {
            var manifestText = await _blob.GetTextAsync(scaffold.PackageBlobUri, ct);
            using var manifest = JsonDocument.Parse(manifestText);
            var files = manifest.RootElement.GetProperty("files");

            Directory.CreateDirectory(tempDir);
            int fileCount = 0;
            foreach (var file in files.EnumerateArray())
            {
                var relPath = file.GetProperty("path").GetString()!;
                var content = file.GetProperty("content").GetString() ?? "";
                var abs = Path.Combine(tempDir, relPath);
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                await File.WriteAllTextAsync(abs, content, ct);
                fileCount++;
            }

            var backendDir = Path.Combine(tempDir, "backend");
            var frontendDir = Path.Combine(tempDir, "frontend");

            var (dotnetExit, dotnetLog) = Directory.Exists(backendDir)
                ? await RunDotnetTestAsync(backendDir, ct)
                : (-1, "=== backend/ directory missing from scaffold ===\n");

            var (npmExit, npmLog) = Directory.Exists(frontendDir)
                ? await RunNpmTestAsync(frontendDir, ct)
                : (-1, "=== frontend/ directory missing from scaffold ===\n");

            // Backend counts: same dotnet-test summary parse RunDotnetTestPackAsync uses.
            int dnPassed = 0, dnFailed = 0, dnSkipped = 0, dnTotal = 0;
            var singleMatches = SummaryLineSingle.Matches(dotnetLog);
            if (singleMatches.Count > 0)
            {
                foreach (Match m in singleMatches)
                {
                    dnFailed += int.Parse(m.Groups["failed"].Value);
                    dnPassed += int.Parse(m.Groups["passed"].Value);
                    dnSkipped += int.Parse(m.Groups["skipped"].Value);
                    dnTotal += int.Parse(m.Groups["total"].Value);
                }
            }
            else
            {
                foreach (Match m in TotalMulti.Matches(dotnetLog))   dnTotal += int.Parse(m.Groups["total"].Value);
                foreach (Match m in PassedMulti.Matches(dotnetLog))  dnPassed += int.Parse(m.Groups["passed"].Value);
                foreach (Match m in FailedMulti.Matches(dotnetLog))  dnFailed += int.Parse(m.Groups["failed"].Value);
                foreach (Match m in SkippedMulti.Matches(dotnetLog)) dnSkipped += int.Parse(m.Groups["skipped"].Value);
            }

            // Frontend counts: Jest's "Tests:" summary line.
            int jsPassed = 0, jsFailed = 0, jsSkipped = 0, jsTotal = 0;
            var jestLine = JestTestsLine.Match(npmLog);
            if (jestLine.Success)
            {
                var body = jestLine.Groups["body"].Value;
                var f = JestFailed.Match(body); if (f.Success) jsFailed = int.Parse(f.Groups["n"].Value);
                var p = JestPassed.Match(body); if (p.Success) jsPassed = int.Parse(p.Groups["n"].Value);
                var s = JestSkipped.Match(body); if (s.Success) jsSkipped = int.Parse(s.Groups["n"].Value);
                var t = JestTotal.Match(body); if (t.Success) jsTotal = int.Parse(t.Groups["n"].Value);
            }

            int passed = dnPassed + jsPassed;
            int failed = dnFailed + jsFailed;
            int skipped = dnSkipped + jsSkipped;
            int total = dnTotal + jsTotal;

            var combinedLog = new StringBuilder();
            combinedLog.AppendLine("=== backend (dotnet test) ===");
            combinedLog.AppendLine(dotnetLog);
            combinedLog.AppendLine();
            combinedLog.AppendLine("=== frontend (npm install + npm test / jest) ===");
            combinedLog.AppendLine(npmLog);
            var combinedLogText = combinedLog.ToString();

            var logKey = $"validation/{run.Id:N}/test-pack.log";
            var logUri = await _blob.PutTextAsync(
                _storage.Buckets.Scaffolds, logKey, combinedLogText, "text/plain", ct);

            run.LogBlobUri = logUri;
            run.MetricsJson = JsonSerializer.Serialize(new
            {
                runner = "dotnet+jest",
                backendExitCode = dotnetExit,
                frontendExitCode = npmExit,
                backend = new { passed = dnPassed, failed = dnFailed, skipped = dnSkipped, total = dnTotal },
                frontend = new { passed = jsPassed, failed = jsFailed, skipped = jsSkipped, total = jsTotal },
                passed,
                failed,
                skipped,
                total,
                fileCount,
            });
            run.CompletedAt = DateTimeOffset.UtcNow;

            if (total == 0 && dotnetExit != 0 && TestBuildFailure.TryRead(dotnetLog, out var backendErrors, out var firstBackendError))
            {
                // The back end's tests did not compile: the code's fault (FAILED), so the fix loop can repair it.
                run.Status = "FAILED";
                run.ErrorCode = "test_pack.tests_did_not_compile";
                run.Summary = TestBuildFailure.Summary(backendErrors, firstBackendError);
            }
            else if (total == 0)
            {
                run.Status = "ERRORED";
                run.ErrorCode = "test_pack.no_tests_detected";
                run.Summary = dotnetExit == 0 && npmExit == 0
                    ? "No tests detected"
                    : $"backend exit {dotnetExit}, frontend exit {npmExit}; no test summary parsed";
            }
            else if (failed == 0 && dotnetExit == 0 && npmExit == 0)
            {
                run.Status = "PASSED";
                run.Summary = skipped == 0
                    ? $"All {total} tests passed ({dnTotal} backend + {jsTotal} frontend)"
                    : $"{passed}/{total} passed · {skipped} skipped ({dnTotal} backend + {jsTotal} frontend)";
            }
            else
            {
                run.Status = "FAILED";
                run.ErrorCode = "test_pack.tests_failed";
                run.Summary = $"{failed} of {total} tests failed · {passed} passed · {skipped} skipped";
            }

            await _db.SaveChangesAsync(ct);

            await _audit.LogAsync(
                "validation.completed", "scaffold", scaffold.Id, actor,
                payload: new
                {
                    runId = run.Id,
                    stage = run.Stage,
                    status = run.Status,
                    summary = run.Summary,
                    metrics = JsonDocument.Parse(run.MetricsJson),
                },
                ct: ct);

            _log.LogInformation(
                "Angular+dotnet test pack validation for scaffold {Scaffold}: {Status} ({Summary})",
                scaffold.Id, run.Status, run.Summary);

            return run;
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (Exception ex) { _log.LogWarning(ex, "Failed to clean up {Dir}", tempDir); }
        }
    }

    /// <summary>
    /// angular-java: pairs `npm test` / jest on frontend/ (in-process, the
    /// exact same helper angular-dotnet8 uses) with `mvn test` on backend/
    /// via the maven sidecar (like java-spring's RunJavaTestPackAsync),
    /// stripping the `backend/` prefix off every path first since the
    /// sidecar expects `pom.xml` at its own workdir root. Sums both into
    /// one combined pass/fail/skip/total, same shape as
    /// RunAngularDotnetTestPackAsync.
    /// </summary>
    private async Task<ValidationRun> RunAngularJavaTestPackAsync(
        Persistence.Entities.Scaffold scaffold,
        ValidationRun run,
        DevPersonaContext? actor,
        CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"astra-testpack-{run.Id:N}");
        try
        {
            var manifestText = await _blob.GetTextAsync(scaffold.PackageBlobUri, ct);
            using var manifest = JsonDocument.Parse(manifestText);
            var files = manifest.RootElement.GetProperty("files");

            Directory.CreateDirectory(tempDir);
            var mavenSources = new List<MavenClient.JavaSource>();
            int fileCount = 0;
            foreach (var file in files.EnumerateArray())
            {
                var relPath = file.GetProperty("path").GetString()!;
                var content = file.GetProperty("content").GetString() ?? "";
                var abs = Path.Combine(tempDir, relPath);
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                await File.WriteAllTextAsync(abs, content, ct);
                fileCount++;

                const string backendPrefix = "backend/";
                if (relPath.StartsWith(backendPrefix, StringComparison.Ordinal))
                    mavenSources.Add(new MavenClient.JavaSource(relPath[backendPrefix.Length..], content));
            }

            var frontendDir = Path.Combine(tempDir, "frontend");
            var (npmExit, npmLog) = Directory.Exists(frontendDir)
                ? await RunNpmTestAsync(frontendDir, ct)
                : (-1, "=== frontend/ directory missing from scaffold ===\n");

            MavenClient.CompileAndTestResponse? mavenResult = null;
            string mavenLog;
            if (mavenSources.Count == 0)
            {
                mavenLog = "=== backend/ directory missing from scaffold ===\n";
            }
            else if (!await _maven.PingAsync(ct))
            {
                mavenLog = "=== maven sidecar unreachable (GET /health failed) ===\n";
            }
            else
            {
                mavenResult = await _maven.CompileAndTestAsync(
                    new MavenClient.CompileAndTestRequest(mavenSources, TimeoutMs: 300_000), ct);
                var sb = new StringBuilder();
                sb.AppendLine("=== mvn compile ===");
                sb.AppendLine(mavenResult.Compile.Log);
                sb.AppendLine($"=== compile exit {mavenResult.Compile.ExitCode} · {mavenResult.Compile.DurationMs} ms ===");
                if (mavenResult.Test is not null)
                {
                    sb.AppendLine();
                    sb.AppendLine("=== mvn test (surefire) ===");
                    sb.AppendLine(mavenResult.Test.Stdout);
                    if (!string.IsNullOrWhiteSpace(mavenResult.Test.Stderr))
                    {
                        sb.AppendLine("--- stderr ---");
                        sb.AppendLine(mavenResult.Test.Stderr);
                    }
                    sb.AppendLine($"=== test exit {mavenResult.Test.ExitCode} · {mavenResult.Test.DurationMs} ms ===");
                }
                else
                {
                    sb.AppendLine();
                    sb.AppendLine($"=== test skipped: {mavenResult.SkippedTestReason ?? "(no reason given)"} ===");
                }
                mavenLog = sb.ToString();
            }

            // Backend counts: mvn/surefire, mapped the same way RunJavaTestPackAsync does.
            int jvPassed = 0, jvFailed = 0, jvSkipped = 0, jvTotal = 0;
            if (mavenResult?.Test is not null)
            {
                jvTotal = mavenResult.Test.Tests;
                jvFailed = mavenResult.Test.Failures + mavenResult.Test.Errors;
                jvSkipped = mavenResult.Test.Skipped;
                jvPassed = Math.Max(0, jvTotal - jvFailed - jvSkipped);
            }

            // Frontend counts: Jest's "Tests:" summary line.
            int jsPassed = 0, jsFailed = 0, jsSkipped = 0, jsTotal = 0;
            var jestLine = JestTestsLine.Match(npmLog);
            if (jestLine.Success)
            {
                var body = jestLine.Groups["body"].Value;
                var f = JestFailed.Match(body); if (f.Success) jsFailed = int.Parse(f.Groups["n"].Value);
                var p = JestPassed.Match(body); if (p.Success) jsPassed = int.Parse(p.Groups["n"].Value);
                var s = JestSkipped.Match(body); if (s.Success) jsSkipped = int.Parse(s.Groups["n"].Value);
                var t = JestTotal.Match(body); if (t.Success) jsTotal = int.Parse(t.Groups["n"].Value);
            }

            int passed = jvPassed + jsPassed;
            int failed = jvFailed + jsFailed;
            int skipped = jvSkipped + jsSkipped;
            int total = jvTotal + jsTotal;

            var combinedLog = new StringBuilder();
            combinedLog.AppendLine("=== backend (mvn test via maven sidecar) ===");
            combinedLog.AppendLine(mavenLog);
            combinedLog.AppendLine();
            combinedLog.AppendLine("=== frontend (npm install + npm test / jest) ===");
            combinedLog.AppendLine(npmLog);
            var combinedLogText = combinedLog.ToString();

            var logKey = $"validation/{run.Id:N}/test-pack.log";
            var logUri = await _blob.PutTextAsync(
                _storage.Buckets.Scaffolds, logKey, combinedLogText, "text/plain", ct);

            var backendExit = mavenResult?.Test?.ExitCode ?? mavenResult?.Compile.ExitCode ?? -1;
            run.LogBlobUri = logUri;
            run.MetricsJson = JsonSerializer.Serialize(new
            {
                runner = "maven+jest",
                backendExitCode = backendExit,
                frontendExitCode = npmExit,
                backend = new { passed = jvPassed, failed = jvFailed, skipped = jvSkipped, total = jvTotal },
                frontend = new { passed = jsPassed, failed = jsFailed, skipped = jsSkipped, total = jsTotal },
                passed,
                failed,
                skipped,
                total,
                fileCount,
            });
            run.CompletedAt = DateTimeOffset.UtcNow;

            if (mavenResult is not null && mavenResult.Compile.ExitCode != 0)
            {
                run.Status = "FAILED";
                run.ErrorCode = "test_pack.compile_failed";
                run.Summary = $"mvn compile failed before tests ran · {mavenResult.Compile.ErrorCount} error{(mavenResult.Compile.ErrorCount == 1 ? "" : "s")}";
            }
            else if (total == 0)
            {
                run.Status = "ERRORED";
                run.ErrorCode = "test_pack.no_tests_detected";
                run.Summary = backendExit == 0 && npmExit == 0
                    ? "No tests detected"
                    : $"backend exit {backendExit}, frontend exit {npmExit}; no test summary parsed";
            }
            else if (failed == 0 && backendExit == 0 && npmExit == 0)
            {
                run.Status = "PASSED";
                run.Summary = skipped == 0
                    ? $"All {total} tests passed ({jvTotal} backend + {jsTotal} frontend)"
                    : $"{passed}/{total} passed · {skipped} skipped ({jvTotal} backend + {jsTotal} frontend)";
            }
            else
            {
                run.Status = "FAILED";
                run.ErrorCode = "test_pack.tests_failed";
                run.Summary = $"{failed} of {total} tests failed · {passed} passed · {skipped} skipped";
            }

            await _db.SaveChangesAsync(ct);

            await _audit.LogAsync(
                "validation.completed", "scaffold", scaffold.Id, actor,
                payload: new
                {
                    runId = run.Id,
                    stage = run.Stage,
                    status = run.Status,
                    summary = run.Summary,
                    metrics = JsonDocument.Parse(run.MetricsJson),
                },
                ct: ct);

            _log.LogInformation(
                "Angular+Java test pack validation for scaffold {Scaffold}: {Status} ({Summary})",
                scaffold.Id, run.Status, run.Summary);

            return run;
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (Exception ex) { _log.LogWarning(ex, "Failed to clean up {Dir}", tempDir); }
        }
    }

    /// <summary>
    /// react-python: pytest on backend/ (in a per-run virtual environment, <see cref="PythonRunner"/>)
    /// and `npm install` + `npm test` / jest on frontend/, in-process. Counts come from pytest's
    /// summary line and Jest's "Tests:" line and are reported together, like the Angular stacks.
    /// </summary>
    private async Task<ValidationRun> RunReactPythonTestPackAsync(
        Persistence.Entities.Scaffold scaffold,
        ValidationRun run,
        DevPersonaContext? actor,
        CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"astra-testpack-{run.Id:N}");
        try
        {
            var manifestText = await _blob.GetTextAsync(scaffold.PackageBlobUri, ct);
            using var manifest = JsonDocument.Parse(manifestText);
            Directory.CreateDirectory(tempDir);
            var root = Path.GetFullPath(tempDir) + Path.DirectorySeparatorChar;
            var fileCount = 0;
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
            {
                var relPath = file.GetProperty("path").GetString()!;
                var abs = Path.GetFullPath(Path.Combine(tempDir, relPath));
                if (!abs.StartsWith(root, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Manifest path '{relPath}' points outside the package.");
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                await File.WriteAllTextAsync(abs, file.GetProperty("content").GetString() ?? "", ct);
                fileCount++;
            }

            var backendDir = Path.Combine(tempDir, "backend");
            var frontendDir = Path.Combine(tempDir, "frontend");
            var (pyExit, pyLog) = Directory.Exists(backendDir)
                ? await PythonRunner.TestAsync(backendDir, ct)
                : (-1, "=== backend/ directory missing from scaffold ===\n");
            var (npmExit, npmLog) = Directory.Exists(frontendDir)
                ? await RunNpmTestAsync(frontendDir, ct)
                : (-1, "=== frontend/ directory missing from scaffold ===\n");

            var py = PythonRunner.ParseSummary(pyLog) ?? (0, 0, 0, 0);
            int jsPassed = 0, jsFailed = 0, jsSkipped = 0, jsTotal = 0;
            var jestLine = JestTestsLine.Match(npmLog);
            if (jestLine.Success)
            {
                var body = jestLine.Groups["body"].Value;
                var f = JestFailed.Match(body); if (f.Success) jsFailed = int.Parse(f.Groups["n"].Value);
                var p = JestPassed.Match(body); if (p.Success) jsPassed = int.Parse(p.Groups["n"].Value);
                var s = JestSkipped.Match(body); if (s.Success) jsSkipped = int.Parse(s.Groups["n"].Value);
                var t = JestTotal.Match(body); if (t.Success) jsTotal = int.Parse(t.Groups["n"].Value);
            }
            int passed = py.Passed + jsPassed, failed = py.Failed + jsFailed, skipped = py.Skipped + jsSkipped, total = py.Total + jsTotal;

            var combinedLogText = new StringBuilder()
                .AppendLine("=== backend (pip install + pytest) ===").AppendLine(pyLog).AppendLine()
                .AppendLine("=== frontend (npm install + npm test / jest) ===").AppendLine(npmLog)
                .ToString();
            run.LogBlobUri = await _blob.PutTextAsync(
                _storage.Buckets.Scaffolds, $"validation/{run.Id:N}/test-pack.log", combinedLogText, "text/plain", ct);
            run.MetricsJson = JsonSerializer.Serialize(new
            {
                runner = "pytest+jest",
                backendExitCode = pyExit,
                frontendExitCode = npmExit,
                backend = new { passed = py.Passed, failed = py.Failed, skipped = py.Skipped, total = py.Total },
                frontend = new { passed = jsPassed, failed = jsFailed, skipped = jsSkipped, total = jsTotal },
                passed, failed, skipped, total, fileCount,
            });
            run.CompletedAt = DateTimeOffset.UtcNow;

            if (total == 0)
            {
                run.Status = "ERRORED";
                run.ErrorCode = "test_pack.no_tests_detected";
                run.Summary = pyExit == 0 && npmExit == 0
                    ? "No tests detected"
                    : $"backend exit {pyExit}, frontend exit {npmExit}; no test summary parsed";
            }
            else if (failed == 0 && pyExit == 0 && npmExit == 0)
            {
                run.Status = "PASSED";
                run.Summary = skipped == 0
                    ? $"All {total} tests passed ({py.Total} backend + {jsTotal} frontend)"
                    : $"{passed}/{total} passed · {skipped} skipped ({py.Total} backend + {jsTotal} frontend)";
            }
            else
            {
                run.Status = "FAILED";
                run.ErrorCode = "test_pack.tests_failed";
                run.Summary = failed > 0
                    ? $"{failed} of {total} tests failed · {passed} passed · {skipped} skipped"
                    : $"backend exit {pyExit}, frontend exit {npmExit} · {passed} of {total} passed";
            }

            await _db.SaveChangesAsync(ct);
            await _audit.LogAsync(
                "validation.completed", "scaffold", scaffold.Id, actor,
                payload: new { runId = run.Id, stage = run.Stage, status = run.Status, summary = run.Summary, metrics = JsonDocument.Parse(run.MetricsJson) },
                ct: ct);
            _log.LogInformation("React+Python test pack validation for scaffold {Scaffold}: {Status} ({Summary})", scaffold.Id, run.Status, run.Summary);
            return run;
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (Exception ex) { _log.LogWarning(ex, "Failed to clean up {Dir}", tempDir); }
        }
    }

    private async Task RunJavaTestPackAsync(
        Persistence.Entities.Scaffold scaffold,
        ValidationRun run,
        DevPersonaContext? actor,
        CancellationToken ct)
    {
        // 1. Pull the file manifest (Java sources + generated SignedSpecPack).
        var manifestText = await _blob.GetTextAsync(scaffold.PackageBlobUri, ct);
        using var manifest = JsonDocument.Parse(manifestText);
        var files = manifest.RootElement.GetProperty("files");

        var sources = new List<MavenClient.JavaSource>();
        foreach (var file in files.EnumerateArray())
        {
            var relPath = file.GetProperty("path").GetString()!;
            var content = file.GetProperty("content").GetString() ?? "";
            sources.Add(new MavenClient.JavaSource(relPath, content));
        }

        if (!await _maven.PingAsync(ct))
            throw new InvalidOperationException("maven sidecar unreachable (GET /health failed).");

        _log.LogInformation(
            "Forwarding {Files} files for scaffold {Scaffold} to maven sidecar for test-pack",
            sources.Count, scaffold.Id);

        // 2. POST /compile-and-test — single round-trip that runs
        //    `mvn test` and parses the surefire totals on the way out.
        var result = await _maven.CompileAndTestAsync(
            new MavenClient.CompileAndTestRequest(sources, TimeoutMs: 300_000), ct);

        // 3. Stitch the compile + test logs into one blob for the report card.
        var sb = new StringBuilder();
        sb.AppendLine("=== mvn compile ===");
        sb.AppendLine(result.Compile.Log);
        sb.AppendLine($"=== compile exit {result.Compile.ExitCode} · {result.Compile.DurationMs} ms ===");
        if (result.Test is not null)
        {
            sb.AppendLine();
            sb.AppendLine("=== mvn test (surefire) ===");
            sb.AppendLine(result.Test.Stdout);
            if (!string.IsNullOrWhiteSpace(result.Test.Stderr))
            {
                sb.AppendLine("--- stderr ---");
                sb.AppendLine(result.Test.Stderr);
            }
            sb.AppendLine($"=== test exit {result.Test.ExitCode} · {result.Test.DurationMs} ms ===");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine($"=== test skipped: {result.SkippedTestReason ?? "(no reason given)"} ===");
        }

        var logKey = $"validation/{run.Id:N}/test-pack.log";
        var logUri = await _blob.PutTextAsync(
            _storage.Buckets.Scaffolds, logKey, sb.ToString(), "text/plain", ct);

        // 4. Map mvn/surefire counts into the same shape the dotnet path
        //    persists, so the report card UI works for both.
        int passed = 0, failed = 0, skipped = 0, total = 0;
        if (result.Test is not null)
        {
            total = result.Test.Tests;
            failed = result.Test.Failures + result.Test.Errors;
            skipped = result.Test.Skipped;
            passed = Math.Max(0, total - failed - skipped);
        }

        run.LogBlobUri = logUri;
        run.MetricsJson = JsonSerializer.Serialize(new
        {
            runner = "maven",
            artifactId = result.Compile.ArtifactId,
            compileExitCode = result.Compile.ExitCode,
            compileErrorCount = result.Compile.ErrorCount,
            compileWarningCount = result.Compile.WarningCount,
            compileDurationMs = result.Compile.DurationMs,
            testExitCode = result.Test?.ExitCode,
            testDurationMs = result.Test?.DurationMs,
            testTimedOut = result.Test?.TimedOut ?? false,
            passed,
            failed,
            skipped,
            total,
            fileCount = sources.Count,
            // JaCoCo line coverage of the main classes (maven sidecar 0.2.0+); null when the sidecar did not measure it.
            coverage = result.Test?.Coverage is { } cov ? new { lines = cov.Lines, covered = cov.Covered, percent = cov.Percent } : null,
        });
        run.CompletedAt = DateTimeOffset.UtcNow;

        if (result.Compile.ExitCode != 0)
        {
            // Compile failure short-circuits the test-pack stage; the
            // compile-stage report card already explains the failure but
            // we want a sensible verdict here too so the gate stays simple.
            run.Status = "FAILED";
            run.ErrorCode = "test_pack.compile_failed";
            run.Summary = $"mvn compile failed before tests ran · {result.Compile.ErrorCount} error{(result.Compile.ErrorCount == 1 ? "" : "s")}";
        }
        else if (result.Test is null)
        {
            run.Status = "ERRORED";
            run.ErrorCode = "test_pack.no_tests_detected";
            run.Summary = result.SkippedTestReason ?? "No tests detected";
        }
        else if (result.Test.TimedOut)
        {
            run.Status = "FAILED";
            run.ErrorCode = "test_pack.timed_out";
            run.Summary = $"mvn test timed out after {result.Test.DurationMs} ms";
        }
        else if (total == 0)
        {
            run.Status = "ERRORED";
            run.ErrorCode = "test_pack.no_tests_detected";
            run.Summary = result.Test.ExitCode == 0
                ? "No tests detected"
                : $"mvn test exited {result.Test.ExitCode}; no test summary parsed";
        }
        else if (failed == 0 && result.Test.ExitCode == 0)
        {
            run.Status = "PASSED";
            run.Summary = skipped == 0
                ? $"All {total} tests passed"
                : $"{passed}/{total} passed · {skipped} skipped";
        }
        else
        {
            run.Status = "FAILED";
            run.ErrorCode = "test_pack.tests_failed";
            run.Summary = $"{failed} of {total} tests failed · {passed} passed · {skipped} skipped";
        }
        if (result.Test?.Coverage is { Percent: { } pct } && run.Summary is not null)
            run.Summary += $" · {pct:0.#}% line coverage";

        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(
            "validation.completed", "scaffold", scaffold.Id, actor,
            payload: new
            {
                runId = run.Id,
                stage = run.Stage,
                status = run.Status,
                summary = run.Summary,
                metrics = JsonDocument.Parse(run.MetricsJson),
            },
            ct: ct);

        _log.LogInformation(
            "Java test pack validation for scaffold {Scaffold}: {Status} ({Summary})",
            scaffold.Id, run.Status, run.Summary);
    }

    internal static async Task<(int ExitCode, string Log)> RunDotnetTestAsync(
        string workDir, CancellationToken ct)
    {
        // `dotnet test` without a project arg walks the cwd for the FIRST
        // .csproj it finds, which is the src project — that has no tests
        // and reports "Total: 0". Point at tests/ explicitly. If the
        // scaffold doesn't follow the tests/ convention, the validator
        // surfaces "no tests detected" with exit 0 which the caller can
        // see in the metrics.
        var testsDir = Path.Combine(workDir, "tests");
        var arg = Directory.Exists(testsDir) ? "test tests --nologo --verbosity normal" : "test --nologo --verbosity normal";
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = arg,
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var proc = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };

        if (!proc.Start())
            throw new InvalidOperationException("dotnet test failed to start.");

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeoutCts = new CancellationTokenSource(TestTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            await proc.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw new TimeoutException($"dotnet test did not finish within {TestTimeout.TotalSeconds}s.");
        }

        var combined = new StringBuilder();
        combined.AppendLine($"=== dotnet test (cwd={workDir}) ===");
        combined.AppendLine(stdout.ToString());
        if (stderr.Length > 0)
        {
            combined.AppendLine("=== stderr ===");
            combined.Append(stderr);
        }
        combined.AppendLine($"=== exit {proc.ExitCode} ===");
        return (proc.ExitCode, combined.ToString());
    }

    /// <summary>
    /// `npm install` then `npm test` (jest, per the archetype's package.json
    /// — jest compiles TypeScript on the fly per test file, so no prior
    /// `ng build` is needed, same as `dotnet test` needing no prior
    /// `dotnet build`). No package-lock.json ships in the scaffold; see the
    /// note on <see cref="CompileValidator"/>'s equivalent helper for why
    /// `npm install` rather than `npm ci`.
    /// </summary>
    internal static async Task<(int ExitCode, string Log)> RunNpmTestAsync(
        string workDir, CancellationToken ct)
    {
        var (installExit, installLog) = await RunNpmAsync(workDir, "install", ct);
        var combined = new StringBuilder();
        combined.AppendLine($"=== npm install (cwd={workDir}) ===");
        combined.AppendLine(installLog);
        if (installExit != 0)
            return (installExit, combined.ToString());

        var (testExit, testLog) = await RunNpmAsync(workDir, "test", ct);
        combined.AppendLine($"=== npm test (cwd={workDir}) ===");
        combined.AppendLine(testLog);
        return (testExit, combined.ToString());
    }

    private static async Task<(int ExitCode, string Log)> RunNpmAsync(
        string workDir, string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "npm.cmd" : "npm",
            Arguments = arguments,
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var proc = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };

        if (!proc.Start())
            throw new InvalidOperationException($"npm {arguments} failed to start.");

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeoutCts = new CancellationTokenSource(NpmTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            await proc.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw new TimeoutException($"npm {arguments} did not finish within {NpmTimeout.TotalSeconds}s.");
        }

        // Jest writes its summary (including the "Tests:" line the caller
        // parses) to stderr by default, not stdout — combine both into one
        // stream up front rather than appending stderr as an afterthought.
        var combined = new StringBuilder();
        combined.Append(stdout);
        if (stderr.Length > 0)
        {
            combined.AppendLine("--- stderr ---");
            combined.Append(stderr);
        }
        combined.AppendLine($"=== exit {proc.ExitCode} ===");
        return (proc.ExitCode, combined.ToString());
    }
}
