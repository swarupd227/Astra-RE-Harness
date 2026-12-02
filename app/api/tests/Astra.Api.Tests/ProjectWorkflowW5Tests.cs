using System.Text.Json;
using Astra.Api.Acceptance;
using Astra.Api.Auth;
using Astra.Api.Copilot;
using Astra.Api.Docs;
using Astra.Api.Llm.Prompts;
using Astra.Api.Persistence.Entities;
using Astra.Api.Validation;
using Astra.Api.Work;
using Astra.Api.Workflow;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>
/// The guided workflow W5: acceptance tests written from the requirements pack (tracing, the writer's answer, the build
/// that leaves out what does not compile, per-requirement results), acceptance and measured equivalence in the Verify
/// gate, the units "verify the wave" compares, and the mock brain's new sentences. No database and no build service.
/// </summary>
public class ProjectWorkflowW5Tests
{
    private static readonly Guid Corpus = Guid.Parse("c50f0f61-1ff5-40d3-8190-89e365929dc8");
    private static readonly Guid Version = Guid.Parse("99999999-9999-9999-9999-999999999999");
    private static readonly Guid Wave1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Wave2 = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static Guid U(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    // ── requirements and tracing ────────────────────────────────────────

    private static RequirementRow Row(string kind, object payload, string state = "DRAFT", Guid? version = null, int minute = 0) =>
        new(Guid.NewGuid(), kind, state, version ?? Version, JsonSerializer.SerializeToElement(payload), DateTimeOffset.UnixEpoch.AddMinutes(minute));

    [Fact]
    public void The_requirements_pack_is_read_with_references_criteria_and_source_names()
    {
        var rows = new[]
        {
            Row("functional-requirement", new { reference = "FR-002", statement = "The system shall save a product.", acceptanceCriteria = new[] { "A saved product is listed." }, sourceRoutines = new[] { "save" } }, minute: 2),
            Row("functional-requirement", new { reference = "FR-001", statement = "The system shall list products.", acceptanceCriteria = new[] { "All products show." }, sourceRoutines = new[] { "index" } }, minute: 1),
            Row("functional-requirement", new { reference = "FR-003", statement = "Rejected.", sourceRoutines = new[] { "x" } }, state: "REJECTED"),
            Row("functional-requirement", new { reference = "FR-004", statement = "Superseded.", sourceRoutines = new[] { "x" } }, state: "SUPERSEDED"),
            Row("functional-requirement", new { reference = "FR-009", statement = "Of an older version.", sourceRoutines = new[] { "x" } }, version: Guid.NewGuid()),
            Row("process-flow", new { name = "Create a product", steps = new[] { "Open the form.", "Save." }, gatingRules = new[] { "A name is required." }, outcome = "The product exists.", supportingRoutines = new[] { "Product_model::save" } }),
            Row("nfr", new { reference = "NFR-001", statement = "Not tested." }),
        };

        var pack = AcceptanceRules.ReadRequirements(rows, Version);

        Assert.Equal(new[] { "FR-001", "FR-002", "PF-001" }, pack.Select(r => r.Ref));
        var flow = pack[2];
        Assert.Equal("Create a product", flow.Title);
        Assert.Equal(new[] { "Step: Open the form.", "Step: Save.", "Rule: A name is required.", "Outcome: The product exists." }, flow.Criteria);
        Assert.Equal(new[] { "Product_model::save" }, flow.SourceNames);
    }

    private static readonly AcceptanceUnit Save = new(U(1), "save", "application/model/Product_model.php", "com.astra.shop.save");
    private static readonly AcceptanceUnit Index = new(U(2), "index", "application/controllers/Products.php", "com.astra.shop.index");

    [Theory]
    [InlineData("save", true)]
    [InlineData("save()", true)]
    [InlineData("`Product_model::save`", true)]
    [InlineData("Product_model->save", true)]
    [InlineData("product_model", true)]
    [InlineData("Other_model::save", false)]
    [InlineData("saveAll", false)]
    [InlineData("", false)]
    public void A_requirement_names_a_code_unit_by_its_name_class_or_file(string name, bool matches) =>
        Assert.Equal(matches, AcceptanceRules.NameMatches(name, Save));

    private static AcceptanceRequirement Req(string reference, params string[] names) =>
        new(reference, "functional-requirement", Guid.NewGuid(), $"The system shall do {reference}.", new[] { $"{reference} holds." }, names);

    [Fact]
    public void A_requirement_no_unit_implements_is_not_covered_and_names_what_is_outside()
    {
        var traced = AcceptanceRules.Trace(new[] { Req("FR-001", "save", "audit_log"), Req("FR-002", "invoice"), Req("FR-003") }, new[] { Save, Index });

        Assert.True(traced[0].Covered);
        Assert.Equal(new[] { "save" }, traced[0].Units.Select(u => u.Name));
        Assert.Equal(new[] { "audit_log" }, traced[0].Outside);
        Assert.False(traced[1].Covered);
        Assert.False(traced[2].Covered);

        var results = AcceptanceService.Results(traced, new Dictionary<string, GeneratedTest>(), new Dictionary<string, ExecutedTest>(),
            new Dictionary<string, string> { ["FR-001"] = "the model call failed: 401 invalid x-api-key" });
        Assert.Equal(new[] { "not_generated", "not_covered", "not_covered" }, results.Select(r => r.Status));
        Assert.Contains("401 invalid x-api-key", results[0].Detail);
        Assert.Contains("invoice", results[1].Detail);
        var counts = AcceptanceRules.Count(results);
        Assert.Equal((3, 1, 0, 2), (counts.Requirements, counts.Covered, counts.Passed, counts.NotCovered));
        Assert.Equal("FAILED", AcceptanceRules.Verdict(counts).Status);
        Assert.Contains("2 not covered", AcceptanceRules.Verdict(counts).Summary);
    }

    [Fact]
    public void Nothing_covered_and_no_requirements_are_never_a_pass()
    {
        Assert.Equal("NOT_COVERED", AcceptanceRules.Verdict(new(3, 0, 0, 0, 0, 0, 0, 3)).Status);
        Assert.Equal("NO_REQUIREMENTS", AcceptanceRules.Verdict(new(0, 0, 0, 0, 0, 0, 0, 0)).Status);
        var (status, summary) = AcceptanceRules.Verdict(new(5, 2, 2, 0, 0, 0, 0, 3));
        Assert.Equal("PASSED", status);
        Assert.Equal("Acceptance: 2 of 2 covered requirement(s) pass (100%); 3 not covered by these code units.", summary);
    }

    // ── the writer's answer ─────────────────────────────────────────────

    private static TracedRequirement Traced(string reference, params AcceptanceUnit[] units) =>
        new(Req(reference, units.Select(u => u.Name).ToArray()), units, Array.Empty<string>());

    [Fact]
    public void The_answer_is_put_in_the_expected_class_and_only_traced_cases_are_kept()
    {
        var java = """
            ```java
            package wrong.pkg;

            import org.junit.jupiter.api.Test;

            class ProductTest {
                @Test
                @org.junit.jupiter.api.DisplayName("saves (once)")
                void savesTheProduct() { }
                @Test void untraced() { }
                void helper() { }
            }
            ```
            """;
        var answer = JsonSerializer.Serialize(new
        {
            tests = new object[]
            {
                new
                {
                    requirement = "FR-001", testable = true, source = java,
                    cases = new object[]
                    {
                        new { method = "savesTheProduct", criterion = "A saved product is listed.", units = new[] { "save", "elsewhere" }, endpoints = new[] { "POST /products" } },
                        new { method = "untraced", criterion = "x", units = new[] { "elsewhere" } },
                        new { method = "missing", criterion = "x", units = new[] { "save" } },
                    },
                },
                new { requirement = "FR-002", testable = false, reason = "it is about the page layout" },
                new { requirement = "FR-003", testable = true, source = "class T { void none() {} }", cases = Array.Empty<object>() },
                new { requirement = "FR-999", testable = true, source = java, cases = Array.Empty<object>() },
            },
        });

        var outcomes = AcceptanceRules.ParseAnswer(answer,
            new[] { Traced("FR-001", Save), Traced("FR-002", Save), Traced("FR-003", Save), Traced("FR-004", Save) }, "com.astra.shop");

        Assert.Equal(new[] { "FR-001", "FR-002", "FR-003", "FR-004" }, outcomes.Select(o => o.Ref));
        var test = outcomes[0].Test!;
        Assert.Equal("AcceptanceFr001Test", test.ClassName);
        Assert.Contains("package com.astra.shop.acceptance;", test.Source);
        Assert.Contains("class AcceptanceFr001Test", test.Source);
        Assert.DoesNotContain("```", test.Source);
        var only = Assert.Single(test.Cases);
        Assert.Equal("savesTheProduct", only.Method);
        Assert.Equal(new[] { "save" }, only.Units);
        Assert.Equal(new[] { "POST /products" }, only.Endpoints);
        Assert.Contains("page layout", outcomes[1].Reason);
        Assert.Contains("no test method", outcomes[2].Reason);
        Assert.Contains("had no test", outcomes[3].Reason);
    }

    // ── the writer: prompt, mock, batches, cache ────────────────────────

    private sealed class Env : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Astra.Api";
        public string ContentRootPath { get; set; } = SourceTree.ApiRoot();
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static AcceptanceWriter Writer(params (string Key, string Value)[] settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            settings.Append(("Llm:PromptDir", Path.Combine(SourceTree.ApiRoot(), "Llm", "Prompts")))
                .ToDictionary(s => s.Item1, s => (string?)s.Item2)).Build();
        var prompts = new PromptLibrary(new Env(), config, NullLogger<PromptLibrary>.Instance);
        return new AcceptanceWriter(new MockDocWriter(), prompts, Options.Create(new DocsOptions()), config);
    }

    private static AcceptanceApp App() => new("Shop — Wave 1", "com.astra.shop", "com.astra.shop.ShopApplication",
        new Dictionary<string, string>
        {
            ["pom.xml"] = "<project><dependencies><dependency><groupId>g</groupId><artifactId>spring-boot-starter-test</artifactId></dependency></dependencies></project>",
            ["src/main/java/com/astra/shop/save/ProductService.java"] = "package com.astra.shop.save;\n@Service public class ProductService { public void save(String name) {} }\n",
            ["src/main/java/com/astra/shop/index/ProductController.java"] = "package com.astra.shop.index;\n@RestController public class ProductController {}\n",
            ["src/test/java/com/astra/shop/save/UnitTestApplication.java"] = "package com.astra.shop.save;\nclass UnitTestApplication {}\n",
            ["src/test/java/com/astra/shop/save/ProductServiceTest.java"] = "package com.astra.shop.save;\nclass ProductServiceTest {}\n",
            ["src/main/resources/schema.sql"] = "CREATE TABLE product (id int);",
            ["units/save/README.md"] = "kept for reference",
            ["ASSEMBLY.md"] = "report",
        },
        new[] { Save, Index });

    [Fact]
    public async Task The_mock_writer_answers_with_a_deterministic_traced_test_per_requirement()
    {
        var writer = Writer();
        var app = App();
        var batch = new[] { Traced("FR-001", Save), Traced("PF-001", Save, Index) };

        var request = writer.Request(app, batch);
        var answer = await new MockDocWriter().WriteAsync(request, CancellationToken.None);
        var outcomes = AcceptanceRules.ParseAnswer(answer.ToolInputJson, batch, app.BasePackage);

        Assert.Equal(AcceptanceWriter.ToolName, request.ToolName);
        Assert.Equal(0d, request.Temperature);
        Assert.Equal(answer.ToolInputJson, AcceptanceWriter.MockAnswer(app, batch));
        Assert.All(outcomes, o => Assert.NotNull(o.Test));
        Assert.Equal("AcceptancePf001Test", outcomes[1].Test!.ClassName);
        Assert.Equal(new[] { "save", "index" }, Assert.Single(outcomes[1].Test!.Cases).Units);
        // The unit with its own test application boots it; the other boots the whole application, which then covers both.
        Assert.Contains("classes = { com.astra.shop.save.UnitTestApplication.class }", request.UserMessage);
        Assert.Contains("classes = { com.astra.shop.ShopApplication.class }", request.UserMessage);
        Assert.Contains("public void save(String name)", request.UserMessage);
        Assert.Contains("CREATE TABLE product", request.UserMessage);
        Assert.Contains("spring-boot-starter-test", request.UserMessage);
        Assert.DoesNotContain("FR-001 holds.", request.SystemBlocks[0]);
    }

    [Fact]
    public void Calls_are_bounded_and_the_cache_key_follows_what_the_writer_is_shown()
    {
        var many = Enumerable.Range(1, 9).Select(n => Traced($"FR-{n:000}", Save)).ToList();
        Assert.Equal(new[] { 4, 4, 1 }, AcceptanceWriter.Batches(many, 4, 90_000, _ => 1_000).Select(b => b.Count));
        // Two requirements over different large units do not share a call.
        Assert.Equal(2, AcceptanceWriter.Batches(new[] { Traced("FR-001", Save), Traced("FR-002", Index) }, 4, 15_000, _ => 10_000).Count);

        var writer = Writer();
        var app = App();
        var key = writer.CacheKey(app, many[0]);
        Assert.Equal(key, writer.CacheKey(app, many[0]));
        Assert.NotEqual(key, writer.CacheKey(app, many[1]));
        var changed = app with { Files = new Dictionary<string, string>(app.Files) { ["src/main/java/com/astra/shop/save/ProductService.java"] = "changed" } };
        Assert.NotEqual(key, writer.CacheKey(changed, many[0]));
        Assert.NotEqual(key, Writer(("Workflow:Acceptance:Model", "claude-opus-4-8")).CacheKey(app, many[0]));

        Assert.Equal((4, 60), (writer.RequirementsPerCall, writer.MaxNewPerRun));
        Assert.Equal((8, 5), (Writer(("Workflow:Acceptance:RequirementsPerCall", "50"), ("Workflow:Acceptance:MaxRequirementsPerRun", "5")).RequirementsPerCall,
            Writer(("Workflow:Acceptance:MaxRequirementsPerRun", "5")).MaxNewPerRun));

        var test = new GeneratedTest("FR-001", "AcceptanceFr001Test", "class A {}", new[] { new AcceptanceCase("m", "c", new[] { "save" }, Array.Empty<string>()) });
        Assert.True(AcceptanceWriter.Reusable(new(test, true, 1)));
        Assert.True(AcceptanceWriter.Reusable(new(test, null, 1)));
        Assert.False(AcceptanceWriter.Reusable(new(test, false, 1)));
        Assert.True(AcceptanceWriter.Reusable(new(test, false, AcceptanceWriter.MaxAttempts)));
        var back = AcceptanceWriter.FromJson(AcceptanceWriter.ToJson(new(test, false, 1)))!;
        Assert.Equal((false, 1, "save"), (back.Compiled, back.Attempts, back.Test.Cases[0].Units[0]));
    }

    // ── never unasked, and the cost on the card ─────────────────────────

    [Fact]
    public void Assembling_runs_no_acceptance_tests_unless_the_request_asks()
    {
        var plain = new Astra.Api.Endpoints.StartAssemblyBody(null, Wave1, null, null, null, null);
        Assert.False(plain.ToRequest(null).AcceptanceTests);
        Assert.False(new Astra.Api.Assembly.AssemblyRequest().AcceptanceTests);
        Assert.Equal(Wave1, plain.ToRequest("why").WaveId);
        Assert.Equal("why", plain.ToRequest("why").OverrideReason);
        Assert.True((plain with { AcceptanceTests = true }).ToRequest(null).AcceptanceTests);
        Assert.False((plain with { AcceptanceTests = false }).ToRequest(null).AcceptanceTests);
        // The project page sends no such field: the web JSON of its body leaves the tests out.
        var page = JsonSerializer.Deserialize<Astra.Api.Endpoints.StartAssemblyBody>("""{"pathPrefix":"app/","requireTests":true}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.False(page.ToRequest(null).AcceptanceTests);
    }

    [Fact]
    public void The_confirm_card_states_the_estimated_cost_range()
    {
        const string model = "claude-sonnet-4-6";
        Assert.Equal((0.042m, 0.33m), AcceptanceWriter.EstimateCost(1, 60, 4, model));
        Assert.Equal((2.52m, 6.3m), AcceptanceWriter.EstimateCost(200, 60, 4, model));
        Assert.Equal((0m, 0m), AcceptanceWriter.EstimateCost(0, 60, 4, model));

        var phrase = AcceptanceWriter.CostPhrase(200, 60, 4, "anthropic", model);
        Assert.Contains("estimated model cost $2.52–$6.30", phrase);
        Assert.Contains("cached", phrase);
        Assert.Contains("no model cost", AcceptanceWriter.CostPhrase(200, 60, 4, "mock", model));
        Assert.Contains("no model cost", Writer().CostPhrase(3));
    }

    // ── build and run ───────────────────────────────────────────────────

    private static GeneratedTest Test(string reference) => new(reference, AcceptanceRules.TestClassName(reference),
        $"package com.astra.shop.acceptance;\nclass {AcceptanceRules.TestClassName(reference)} {{}}\n",
        new[] { new AcceptanceCase("m", "c", new[] { "save" }, Array.Empty<string>()) });

    private static MavenClient.TestSummary TestRun(string stdout, bool timedOut = false) =>
        new(0, 0, 0, 0, 0, 1, stdout, "", timedOut);

    [Fact]
    public async Task A_test_that_does_not_compile_is_reported_and_the_rest_are_built_and_run()
    {
        var app = App();
        var builds = new List<IReadOnlyList<MavenClient.JavaSource>>();
        var testArgs = new List<IReadOnlyList<string>>();
        var build = new JavaBuild(
            (sources, _) =>
            {
                builds.Add(sources);
                var broken = sources.Any(s => s.Path.EndsWith("AcceptanceFr002Test.java"));
                var log = broken
                    ? "[ERROR] /var/tmp/maven-runs/abc/src/test/java/com/astra/shop/acceptance/AcceptanceFr002Test.java:[5,9] cannot find symbol\n[ERROR]   symbol:   class Missing\n[ERROR]   location: class AcceptanceFr002Test\n[ERROR] /var/tmp/maven-runs/abc/src/test/java/com/astra/shop/acceptance/AcceptanceFr002Test.java:[5,9] cannot find symbol\n"
                    : "";
                return Task.FromResult(new MavenClient.CompileSummary("art-1", broken ? 1 : 0, log, 0, broken ? 1 : 0, 1));
            },
            (artifact, args, _) =>
            {
                testArgs.Add(args);
                return Task.FromResult(TestRun(
                    "[INFO] Tests run: 2, Failures: 0, Errors: 0, Skipped: 0, Time elapsed: 1.2 s - in com.astra.shop.acceptance.AcceptanceFr001Test\n"
                    + "[ERROR] Tests run: 1, Failures: 1, Errors: 0, Skipped: 0, Time elapsed: 0.1 s <<< FAILURE! -- in com.astra.shop.acceptance.AcceptanceFr003Test\n"
                    + "[ERROR] com.astra.shop.acceptance.AcceptanceFr003Test.m -- Time elapsed: 0.1 s <<< FAILURE!\n"
                    + "org.opentest4j.AssertionFailedError: expected: <200> but was: <404>\n"));
            });

        var run = await AcceptanceRunner.RunAsync(app.Files, app.BasePackage, new[] { Test("FR-001"), Test("FR-002"), Test("FR-003"), Test("FR-004") },
            build, (_, _) => { }, _ => { }, CancellationToken.None);

        Assert.Null(run.Error);
        Assert.Equal(2, builds.Count);
        Assert.Equal("passed", run.ByRef["FR-001"].Status);
        Assert.Equal("not_compiled", run.ByRef["FR-002"].Status);
        Assert.Contains("cannot find symbol", run.ByRef["FR-002"].Detail);
        Assert.Contains("class Missing", run.ByRef["FR-002"].Detail);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(run.ByRef["FR-002"].Detail, "cannot find symbol"));
        Assert.Equal("failed", run.ByRef["FR-003"].Status);
        Assert.Contains("expected: <200> but was: <404>", run.ByRef["FR-003"].Detail);
        Assert.Equal("not_run", run.ByRef["FR-004"].Status);
        // The units' own tests are not part of the acceptance build; their test applications are.
        var paths = builds[1].Select(s => s.Path).ToList();
        Assert.Contains("src/test/java/com/astra/shop/save/UnitTestApplication.java", paths);
        Assert.DoesNotContain("src/test/java/com/astra/shop/save/ProductServiceTest.java", paths);
        Assert.DoesNotContain("ASSEMBLY.md", paths);
        Assert.DoesNotContain(paths, p => p.StartsWith("units/"));
        Assert.DoesNotContain(paths, p => p.EndsWith("AcceptanceFr002Test.java"));
        Assert.Contains("-Dtest=com.astra.shop.acceptance.AcceptanceFr001Test,", Assert.Single(testArgs)[0]);
    }

    [Fact]
    public async Task A_build_failure_outside_the_tests_or_a_dead_build_service_measures_nothing()
    {
        var app = App();
        var outside = await AcceptanceRunner.RunAsync(app.Files, app.BasePackage, new[] { Test("FR-001") },
            new JavaBuild((_, _) => Task.FromResult(new MavenClient.CompileSummary("a", 1, "[ERROR] Non-resolvable parent POM", 0, 1, 1)),
                (_, _, _) => throw new InvalidOperationException("not reached")),
            (_, _) => { }, _ => { }, CancellationToken.None);
        Assert.Equal("not_run", outside.ByRef["FR-001"].Status);
        Assert.Contains("outside the generated test classes", outside.ByRef["FR-001"].Detail);

        var dead = await AcceptanceRunner.RunAsync(app.Files, app.BasePackage, new[] { Test("FR-001") },
            new JavaBuild((_, _) => throw new HttpRequestException("connection refused"), (_, _, _) => throw new InvalidOperationException()),
            (_, _) => { }, _ => { }, CancellationToken.None);
        Assert.Contains("connection refused", dead.Error);
        Assert.Equal("not_run", dead.ByRef["FR-001"].Status);

        Assert.Equal("not_run", AcceptanceRunner.Judge(Test("FR-001"), null, TestRun("", timedOut: true)).Status);
        Assert.Equal("not_run", AcceptanceRunner.Judge(Test("FR-001"), new(1, 0, 1), TestRun("")).Status);
    }

    [Fact]
    public void Acceptance_runs_only_on_a_built_java_spring_or_react_python_application()
    {
        ModuleAssembly A(string stack = "java-spring", string state = "PASSED", string? compile = "PASSED", string? acceptance = null) =>
            new() { TargetStack = stack, State = state, CompileStatus = compile, PackageBlobUri = "minio://b/p", AcceptanceJson = acceptance };
        var now = DateTimeOffset.UtcNow;

        Assert.Null(AcceptanceService.Refusal(A(), now));
        Assert.Null(AcceptanceService.Refusal(A(state: "FAILED"), now));
        Assert.Null(AcceptanceService.Refusal(A("react-python"), now));
        Assert.Equal("acceptance.not_built", AcceptanceService.Refusal(A("react-python", compile: "FAILED"), now)!.Code);
        Assert.Equal("acceptance.stack_unsupported", AcceptanceService.Refusal(A("dotnet10-faithful"), now)!.Code);
        Assert.Equal("assembly.running", AcceptanceService.Refusal(A(state: "RUNNING"), now)!.Code);
        Assert.Equal("acceptance.not_built", AcceptanceService.Refusal(A(compile: "FAILED"), now)!.Code);
        var running = AcceptanceRules.Serialize(AcceptanceService.Running(Guid.NewGuid()));
        Assert.Equal("acceptance.running", AcceptanceService.Refusal(A(acceptance: running), now)!.Code);
        Assert.Null(AcceptanceService.Refusal(A(acceptance: running), now.AddHours(2)));
        Assert.Equal("RUNNING", ProjectWorkflowService.AcceptanceOf(running)!.Status);
        Assert.Null(ProjectWorkflowService.AcceptanceOf(null));
    }

    // ── the Verify gate ─────────────────────────────────────────────────

    private static WorkflowDecision Decision(string stack = "java-spring") =>
        new(Guid.NewGuid(), 1, stack, "canonical", "all", Array.Empty<string>(), false, "", "Admin A", DateTimeOffset.UnixEpoch);

    private static WorkflowUnit Green(int n, string? eq = "PASSED", string? review = null, bool applicable = true) =>
        new(U(n), $"u{n}", "SIGNED", true, "PASSED", "PASSED", eq, review, EquivalenceApplicable: applicable);

    private static WorkflowAssemblyAcceptance Acceptance(int passed, int covered, int notCovered = 0, string status = "FAILED", int notGenerated = 0) =>
        new(status, covered + notCovered, covered, passed, covered - passed - notGenerated, 0, 0, notGenerated, notCovered, "Acceptance: …");

    private static WorkflowAssembly Assembly(WorkflowAssemblyAcceptance? acceptance, string stack = "java-spring") =>
        new(Guid.NewGuid(), Wave1, "PASSED", "PASSED", "PASSED", 100, 0, 2, DateTimeOffset.UnixEpoch, stack, acceptance);

    /// <summary>Decided and planned: wave 1 = units 1–2 (built, signed), wave 2 = unit 3.</summary>
    private static WorkflowSnapshot Snapshot(WorkflowAssembly? assembly, int requirements = 12, params WorkflowUnit[] units) => new()
    {
        CorpusId = Corpus,
        CorpusName = "Demo",
        HasVersion = true,
        RoutineCount = 3,
        DefaultTarget = "java-spring",
        PatternRunState = "SUCCEEDED",
        ClusterCount = 2,
        DocCounts = new Dictionary<string, int> { ["module"] = 1, ["glossary"] = 1, ["assessment"] = 1 },
        Decision = Decision(),
        Plan = new WorkflowPlan(Guid.NewGuid(), "approved", new[]
        {
            new WorkflowWave(Wave1, 1, "Wave 1", new[] { U(1), U(2) }),
            new WorkflowWave(Wave2, 2, "Wave 2", new[] { U(3) }),
        }),
        Units = units.Length > 0 ? units : new[] { Green(1), Green(2) },
        Assemblies = assembly is null ? Array.Empty<WorkflowAssembly>() : new[] { assembly },
        RequirementCount = requirements,
    };

    private static ProjectWorkflow Derive(WorkflowSnapshot s) => ProjectWorkflowDeriver.Derive(s);
    /// <summary>The plan cut to wave 1, so the Verify gate still shows that wave once it has passed.</summary>
    private static ProjectWorkflow DeriveWave1(WorkflowSnapshot s) => Derive(s with { Plan = s.Plan! with { Waves = s.Plan.Waves.Take(1).ToList() } });
    private static WorkflowPhase Verify(ProjectWorkflow wf) => wf.Phases[ProjectWorkflowDeriver.Verify];
    private static GateCheck Check(ProjectWorkflow wf, string prefix) => Verify(wf).Gate.Checks.Single(c => c.Label.StartsWith(prefix, StringComparison.Ordinal));

    [Fact]
    public void Acceptance_tests_that_never_ran_are_not_measured_and_block()
    {
        var wf = Derive(Snapshot(Assembly(null)));

        var check = Check(wf, ProjectWorkflowDeriver.AcceptanceLabelPrefix);
        Assert.True(check.Required);
        Assert.False(check.Met);
        Assert.Contains("not measured", check.Detail);
        Assert.False(Verify(wf).Gate.Met);
        Assert.Equal(1, wf.Scope.WaveNumber);
        Assert.False(wf.Waves[0].Verified);
        Assert.False(wf.Waves[1].Unlocked);
        Assert.Equal(("Run the acceptance tests for wave 1", "run_acceptance_tests"), (wf.NextAction.Sentence, wf.NextAction.Tool));
        Assert.Equal("not_measured", wf.Verification!.Acceptance.State);
        Assert.Contains("requirements no code unit covers are reported, not blocking", Verify(wf).Gate.Text);

        var errored = Derive(Snapshot(Assembly(new("ERRORED", 0, 0, 0, 0, 0, 0, 0, 0, "Acceptance tests did not run: the Java build service is unreachable."))));
        Assert.Contains("unreachable", Check(errored, ProjectWorkflowDeriver.AcceptanceLabelPrefix).Detail);
        Assert.False(Verify(errored).Gate.Met);
    }

    [Theory]
    [InlineData(9, 10, true)]
    [InlineData(8, 10, false)]
    [InlineData(10, 10, true)]
    public void The_covered_requirements_must_pass_at_the_threshold(int passed, int covered, bool met)
    {
        var snapshot = Snapshot(Assembly(Acceptance(passed, covered, notCovered: 5)));
        var wf = Derive(snapshot);

        var check = Check(DeriveWave1(snapshot), ProjectWorkflowDeriver.AcceptanceLabelPrefix);
        Assert.Equal(met, check.Met);
        Assert.Contains($"{passed} of {covered} covered requirements pass", check.Detail);
        Assert.Contains("5 not covered (reported, not blocking)", check.Detail);
        Assert.Equal(met, wf.Waves[0].Verified);
        Assert.Equal(met ? 2 : 1, wf.Scope.WaveNumber);
        if (!met) Assert.Equal("get_assembly", wf.NextAction.Tool);
    }

    [Fact]
    public void Tests_still_to_be_written_point_to_another_run()
    {
        var wf = Derive(Snapshot(Assembly(Acceptance(5, 10, notGenerated: 5))));
        Assert.Equal("run_acceptance_tests", wf.NextAction.Tool);
    }

    [Fact]
    public void Not_covered_requirements_a_missing_pack_and_other_stacks_do_not_block()
    {
        var uncovered = DeriveWave1(Snapshot(Assembly(Acceptance(0, 0, notCovered: 12, status: "NOT_COVERED"))));
        Assert.True(Check(uncovered, ProjectWorkflowDeriver.AcceptanceLabelPrefix).Met);
        Assert.True(uncovered.Waves[0].Verified);

        var none = DeriveWave1(Snapshot(Assembly(null), requirements: 0));
        var check = Check(none, ProjectWorkflowDeriver.AcceptanceLabelPrefix);
        Assert.False(check.Required);
        Assert.False(check.Met);
        Assert.Contains("no requirements pack", check.Detail);
        Assert.True(none.Waves[0].Verified);

        var faithful = DeriveWave1(Snapshot(Assembly(null, "dotnet10-faithful")));
        Assert.False(Check(faithful, ProjectWorkflowDeriver.AcceptanceLabelPrefix).Required);
        Assert.True(faithful.Waves[0].Verified);
    }

    [Fact]
    public void A_react_python_assembly_is_gated_on_its_acceptance_tests_like_a_java_one()
    {
        var never = DeriveWave1(Snapshot(Assembly(null, "react-python")));
        var check = Check(never, ProjectWorkflowDeriver.AcceptanceLabelPrefix);
        Assert.True(check.Required);
        Assert.False(check.Met);
        Assert.False(never.Waves[0].Verified);

        var passing = DeriveWave1(Snapshot(Assembly(Acceptance(9, 10, notCovered: 2), "react-python")));
        Assert.True(Check(passing, ProjectWorkflowDeriver.AcceptanceLabelPrefix).Met);
        Assert.Contains("9 of 10 covered requirements pass", Check(passing, ProjectWorkflowDeriver.AcceptanceLabelPrefix).Detail);
        var failing = DeriveWave1(Snapshot(Assembly(Acceptance(5, 10), "react-python")));
        Assert.False(Check(failing, ProjectWorkflowDeriver.AcceptanceLabelPrefix).Met);
    }

    // ── react-python: pytest modules ────────────────────────────────────

    private static readonly AcceptanceUnit Quote = new(U(11), "CalcQuote", "Book.xlsm/Module1.bas", "units.calcquote");
    private static readonly AcceptanceUnit Helper = new(U(12), "RoundPremium", "Book.xlsm/Module2.bas", "units.roundpremium");

    private static AcceptanceApp PyApp() => new("Quotes", "units", "backend/main.py",
        new Dictionary<string, string>
        {
            ["backend/main.py"] = "from fastapi import FastAPI\nfrom units.calcquote.app.main import app as calcquote_app\napp = FastAPI()\napp.mount(\"/u/calcquote\", calcquote_app)\n",
            ["backend/requirements.txt"] = "fastapi==0.115.0\nhttpx==0.27.2\nuvicorn==0.32.1\n",
            ["backend/pytest.ini"] = "[pytest]\ntestpaths = units\npythonpath = .\n",
            ["backend/units/calcquote/app/__init__.py"] = "",
            ["backend/units/calcquote/app/main.py"] = "from fastapi import FastAPI\nfrom units.calcquote.app.routes import router\napp = FastAPI()\napp.include_router(router)\n",
            ["backend/units/calcquote/app/routes.py"] = "@router.post(\"/api/calculate\")\ndef calculate(body: QuoteIn) -> QuoteOut:\n    return compute_premium(body)\n",
            ["backend/units/calcquote/tests/test_routes.py"] = "def test_own_unit_test(): assert SECRET_UNIT_TEST\n",
            ["backend/units/roundpremium/app/logic.py"] = "def round_premium(x):\n    return round(x, 2)\n",
            ["frontend/src/App.tsx"] = "export function App() { return null; }\n",
            ["ASSEMBLY.md"] = "report",
        },
        new[] { Quote, Helper }, "react-python");

    [Theory]
    [InlineData("FR-001", "test_fr_001")]
    [InlineData("PF 12/a", "test_pf_12_a")]
    [InlineData("--", "test_requirement")]
    public void A_requirement_s_pytest_module_has_a_safe_name(string reference, string module)
    {
        Assert.Equal(module, AcceptanceRules.TestModuleName(reference));
        Assert.Equal($"backend/tests_acceptance/{module}.py", AcceptanceRules.PythonTestPath(module));
        Assert.Equal($"backend/tests_acceptance/{module}.py", AcceptanceRules.TestPathFor("react-python", "units", module));
    }

    [Fact]
    public void A_python_answer_keeps_the_traced_test_functions_of_its_module()
    {
        var python = """
            ```python
            from fastapi.testclient import TestClient
            from main import app

            client = TestClient(app)

            # def test_commented_out():
            def test_premium_is_computed():
                assert client.post("/u/calcquote/api/calculate", json={"age": 30}).json()["premium"] == 120.5

            def test_untraced():
                pass

            def helper():
                pass
            ```
            """;
        var answer = JsonSerializer.Serialize(new
        {
            tests = new object[]
            {
                new
                {
                    requirement = "FR-001", testable = true, source = python,
                    cases = new object[]
                    {
                        new { method = "test_premium_is_computed", criterion = "The premium is computed.", units = new[] { "CalcQuote" }, endpoints = new[] { "POST /u/calcquote/api/calculate" } },
                        new { method = "test_untraced", criterion = "x", units = new[] { "elsewhere" } },
                        new { method = "test_commented_out", criterion = "x", units = new[] { "CalcQuote" } },
                        new { method = "helper", criterion = "x", units = new[] { "CalcQuote" } },
                    },
                },
                new { requirement = "FR-002", testable = true, source = "def helper():\n    pass\n", cases = Array.Empty<object>() },
                new { requirement = "FR-003", testable = true, source = "  ", cases = Array.Empty<object>() },
            },
        });

        var outcomes = AcceptanceRules.ParseAnswerFor("react-python", answer, new[] { Traced("FR-001", Quote), Traced("FR-002", Quote), Traced("FR-003", Quote) }, "units");

        var test = outcomes[0].Test!;
        Assert.Equal("test_fr_001", test.ClassName);
        Assert.DoesNotContain("```", test.Source);
        Assert.StartsWith("from fastapi.testclient import TestClient", test.Source);
        var only = Assert.Single(test.Cases);
        Assert.Equal(("test_premium_is_computed", "CalcQuote"), (only.Method, only.Units[0]));
        Assert.Contains("defines no test function", outcomes[1].Reason);
        Assert.Contains("no Python source", outcomes[2].Reason);
    }

    [Fact]
    public async Task The_writer_uses_the_react_python_prompt_and_shows_the_units_python_code()
    {
        var writer = Writer();
        var app = PyApp();
        var batch = new[] { Traced("FR-001", Quote), Traced("FR-002", Helper) };

        var request = writer.Request(app, batch);
        var answer = await new MockDocWriter().WriteAsync(request, CancellationToken.None);
        var outcomes = AcceptanceRules.ParseAnswerFor(app.TargetStack, answer.ToolInputJson, batch, app.BasePackage);

        Assert.Contains("acceptance-react-python", request.PromptId);
        Assert.Equal((AcceptanceWriter.ToolName, 0d), (request.ToolName, request.Temperature));
        Assert.Contains("pytest", request.SystemBlocks[0]);
        Assert.Contains("def calculate(body: QuoteIn)", request.UserMessage);
        Assert.Contains("def round_premium(x)", request.UserMessage);
        Assert.Contains("tests_acceptance/test_fr_001.py", request.UserMessage);
        Assert.Contains("routes at `/u/calcquote/…`", request.UserMessage);
        Assert.Contains("httpx==0.27.2", request.UserMessage);
        Assert.Contains("app.mount(\"/u/calcquote\"", request.UserMessage);
        // The unit's own tests and the front end are not what the writer reads.
        Assert.DoesNotContain("SECRET_UNIT_TEST", request.UserMessage);
        Assert.DoesNotContain("export function App", request.UserMessage);
        Assert.DoesNotContain("@SpringBootTest", request.UserMessage);

        // The mock answers with a placeholder module per requirement that loads the assembled application.
        Assert.Equal(answer.ToolInputJson, AcceptanceWriter.MockPythonAnswer(app, batch));
        Assert.All(outcomes, o => Assert.NotNull(o.Test));
        Assert.Equal("test_fr_001", outcomes[0].Test!.ClassName);
        Assert.Contains("from main import app", outcomes[0].Test!.Source);
        Assert.Contains("placeholder", outcomes[0].Test!.Source, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"/u/calcquote/openapi.json\"", outcomes[0].Test!.Source);
        Assert.Contains("\"/u\"", outcomes[1].Test!.Source);   // a helper with no routes of its own
        Assert.Equal("test_placeholder_for_fr_001", Assert.Single(outcomes[0].Test!.Cases).Method);

        // A python test and a java one for the same requirement never share a cache entry.
        Assert.NotEqual(writer.CacheKey(app, batch[0]), writer.CacheKey(app with { TargetStack = "java-spring" }, batch[0]));
        Assert.Equal(writer.CacheKey(app, batch[0]), writer.CacheKey(PyApp(), batch[0]));
    }

    [Fact]
    public void A_stored_react_python_assembly_is_read_with_its_units_and_stack()
    {
        var report = JsonSerializer.Serialize(new
        {
            report = new
            {
                moduleName = "quotes", basePackage = "units", applicationClass = "backend/main.py",
                units = new[] { new { unitId = U(11).ToString(), unitName = "CalcQuote", sourcePath = "Book.xlsm/Module1.bas", scaffoldId = Guid.NewGuid().ToString(), package = "units.calcquote" } },
            },
        });
        var app = AcceptanceService.FromStored("Quotes", report, PyApp().Files, "react-python")!;

        Assert.True(app.IsPython);
        Assert.Equal("units", app.BasePackage);
        Assert.Equal("calcquote", AcceptanceWriter.MountName(Assert.Single(app.Units)));
        Assert.False(AcceptanceService.FromStored("Quotes", report, PyApp().Files)!.IsPython);
    }

    private const string PytestLog = """
        ============================= test session starts ==============================
        collected 4 items / 1 error

        tests_acceptance/test_fr_001.py ..                                       [ 50%]
        tests_acceptance/test_fr_003.py F.                                       [100%]

        ==================================== ERRORS ====================================
        _______________ ERROR collecting tests_acceptance/test_fr_002.py _______________
        E   ModuleNotFoundError: No module named 'units.calcquote.app.missing'
        =================================== FAILURES ===================================
        PASSED tests_acceptance/test_fr_003.py::test_looks_like_a_summary_line_but_is_output
        =========================== short test summary info ============================
        PASSED tests_acceptance/test_fr_001.py::test_premium_is_computed
        PASSED tests_acceptance/test_fr_001.py::test_age_is_required
        PASSED tests_acceptance/test_fr_003.py::test_status
        FAILED tests_acceptance/test_fr_003.py::test_total - assert 404 == 200
        ERROR tests_acceptance/test_fr_002.py - ModuleNotFoundError: No module named 'units.calcquote.app.missing'
        SKIPPED [2] tests_acceptance/test_fr_005.py:4: needs the rating service
        ============= 1 failed, 3 passed, 2 skipped, 1 error in 0.52s =============
        """;

    [Fact]
    public void Pytest_results_are_judged_per_requirement_module()
    {
        var results = AcceptanceRules.PytestResults(PytestLog);

        Assert.Equal((2, 0), (results["test_fr_001"].Tests, results["test_fr_001"].Failed));
        Assert.Equal((2, 1), (results["test_fr_003"].Tests, results["test_fr_003"].Failed));
        Assert.Contains("ModuleNotFoundError", results["test_fr_002"].LoadError);

        var passed = PythonAcceptanceRunner.Judge(results["test_fr_001"], false);
        Assert.Equal(("passed", 2), (passed.Status, passed.Tests));
        var failed = PythonAcceptanceRunner.Judge(results["test_fr_003"], false);
        Assert.Equal(("failed", 1), (failed.Status, failed.Failed));
        Assert.Contains("test_total: assert 404 == 200", failed.Detail);
        Assert.Equal("not_compiled", PythonAcceptanceRunner.Judge(results["test_fr_002"], false).Status);
        Assert.Equal("not_run", PythonAcceptanceRunner.Judge(results["test_fr_005"], false).Status);   // all skipped
        Assert.Equal("not_run", PythonAcceptanceRunner.Judge(null, false).Status);
        Assert.Contains("did not finish in time", PythonAcceptanceRunner.Judge(null, true).Detail);
    }

    private static GeneratedTest PyTest(string reference) => new(reference, AcceptanceRules.TestModuleName(reference),
        "from main import app\n\ndef test_x():\n    assert app\n", new[] { new AcceptanceCase("test_x", "c", new[] { "CalcQuote" }, Array.Empty<string>()) });

    [Fact]
    public async Task The_python_runner_installs_once_runs_the_modules_and_never_the_units_own_tests()
    {
        var app = PyApp();
        var seen = new List<string>();
        var args = new List<string>();
        var build = new PythonBuild(
            (backend, _) =>
            {
                seen.AddRange(Directory.EnumerateFiles(backend, "*", SearchOption.AllDirectories)
                    .Select(f => Path.GetRelativePath(backend, f).Replace('\\', '/')));
                return Task.FromResult((0, "installed"));
            },
            (backend, a, _) =>
            {
                args.Add(a);
                return Task.FromResult((1, PytestLog));
            });

        var run = await PythonAcceptanceRunner.RunAsync(app.Files, new[] { PyTest("FR-001"), PyTest("FR-002"), PyTest("FR-003"), PyTest("FR-004") },
            build, (_, _) => { }, _ => { }, CancellationToken.None);

        Assert.Null(run.Error);
        Assert.Equal(("passed", "not_compiled", "failed", "not_run"),
            (run.ByRef["FR-001"].Status, run.ByRef["FR-002"].Status, run.ByRef["FR-003"].Status, run.ByRef["FR-004"].Status));
        Assert.Contains("main.py", seen);
        Assert.Contains("tests_acceptance/test_fr_001.py", seen);
        Assert.DoesNotContain(seen, f => f.StartsWith("../") || f.EndsWith(".tsx"));
        var a = Assert.Single(args);
        Assert.Contains("-m pytest", a);
        Assert.Contains("--continue-on-collection-errors", a);
        Assert.Contains("tests_acceptance/test_fr_004.py", a);
        Assert.DoesNotContain("units/", a);

        var broken = await PythonAcceptanceRunner.RunAsync(app.Files, new[] { PyTest("FR-001") },
            new PythonBuild((_, _) => Task.FromResult((1, "ERROR: No matching distribution found for fastapi==99")), (_, _, _) => throw new InvalidOperationException("not reached")),
            (_, _) => { }, _ => { }, CancellationToken.None);
        Assert.Contains("requirements could not be installed", broken.Error);
        Assert.Equal("not_run", broken.ByRef["FR-001"].Status);
        Assert.Contains("No matching distribution", broken.Log);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("ERRORED", false)]
    [InlineData("RUNNING", false)]
    [InlineData("PASSED", true)]
    [InlineData("SKIPPED", true)]
    public void Equivalence_that_never_measured_an_applicable_unit_blocks(string? status, bool measured)
    {
        var snapshot = Snapshot(Assembly(null), requirements: 0, Green(1), Green(2, status));
        var wf = Derive(snapshot);

        var check = Check(DeriveWave1(snapshot), ProjectWorkflowDeriver.EquivalenceMeasuredLabel);
        Assert.Equal(measured, check.Met);
        Assert.Equal(measured, wf.Waves[0].Verified);
        Assert.Equal(measured, wf.Waves[1].Unlocked);
        if (!measured)
        {
            Assert.Contains("not measured — 1 of 2 code units", check.Detail);
            Assert.Contains("`u2`", check.Detail);
            Assert.Equal(("Verify wave 1", "verify_wave"), (wf.NextAction.Sentence, wf.NextAction.Tool));
            Assert.Equal(1, wf.Verification!.Equivalence.NotMeasured);
            Assert.Equal(1, wf.Waves[0].EquivalenceNotMeasured);
        }
    }

    [Fact]
    public void Differences_still_need_a_review_and_units_without_a_check_are_reported_not_required()
    {
        var unreviewed = DeriveWave1(Snapshot(Assembly(null), requirements: 0, Green(1), Green(2, "FAILED")));
        Assert.True(Check(unreviewed, ProjectWorkflowDeriver.EquivalenceMeasuredLabel).Met);
        Assert.False(Check(unreviewed, ProjectWorkflowDeriver.EquivalenceReviewedLabel).Met);
        Assert.False(unreviewed.Waves[0].Verified);

        var accepted = DeriveWave1(Snapshot(Assembly(null), requirements: 0, Green(1), Green(2, "FAILED", "accepted")));
        Assert.True(accepted.Waves[0].Verified);

        var noCheck = DeriveWave1(Snapshot(Assembly(null), requirements: 0, Green(1, null, applicable: false), Green(2, null, applicable: false)));
        var check = Check(noCheck, ProjectWorkflowDeriver.EquivalenceMeasuredLabel);
        Assert.False(check.Required);
        Assert.Contains("not measured", check.Detail);
        Assert.True(noCheck.Waves[0].Verified);

        var mixed = DeriveWave1(Snapshot(Assembly(null), requirements: 0, Green(1), Green(2, null, applicable: false)));
        Assert.Contains("1 code unit has no equivalence check", Check(mixed, ProjectWorkflowDeriver.EquivalenceMeasuredLabel).Detail);
        Assert.True(mixed.Waves[0].Verified);
    }

    [Fact]
    public void The_next_wave_waits_on_enforced_projects_unless_an_Admin_overrides_and_old_projects_are_only_logged()
    {
        var s = Snapshot(Assembly(null), requirements: 0, Green(1), Green(2, null), new WorkflowUnit(U(3), "u3", null, false));
        var wf = Derive(s);
        var request = new GuardRequest(WorkflowAction.StartWorkRun, new[] { U(3) }, Stages: new[] { "extract" });
        var refused = WorkflowGuard.Decide(s, wf, request);
        Assert.Equal("workflow.wave_not_open", refused.Code);
        Assert.Contains("equivalence measured", refused.Reason);

        Assert.True(WorkflowGuard.Resolve(refused, true, true, null, Persona.Engineer).Blocks);
        Assert.False(WorkflowGuard.Resolve(refused, true, false, null, Persona.Engineer).Blocks);
        Assert.True(WorkflowGuard.Resolve(refused, true, true, "the sidecar is down", Persona.Admin).Overridden);
        var grant = new WorkflowGrant(Guid.NewGuid(), "all", "demo", "Admin A", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));
        Assert.True(WorkflowGuard.Resolve(refused, true, true, null, Persona.Engineer, new[] { grant }).Overridden);

        // Comparing code that exists is never an out-of-order step.
        Assert.True(WorkflowGuard.Decide(s, wf, new GuardRequest(WorkflowAction.StartWorkRun, new[] { U(2) }, Stages: new[] { "equivalence" })).Allowed);
    }

    // ── which checks exist, and what verify_wave takes ──────────────────

    [Theory]
    [InlineData("php", "java-spring", "a.php", true)]
    [InlineData("php", "angular-java", "a.php", true)]
    [InlineData("php", "dotnet10", "a.php", false)]
    [InlineData("vb6", "react-python", "Book.xlsm/Module1.bas", true)]
    [InlineData("vb6", "react-python", "src/Module1.bas", false)]
    [InlineData("vb6", "dotnet10", "Book.xlsm/Module1.bas", false)]
    [InlineData("cobol", "java-spring", "a.cbl", false)]
    [InlineData("delphi", "dotnet10-faithful", "a.pas", false)]
    public void An_equivalence_check_applies_where_the_gate_runs_the_package(string language, string target, string path, bool applies) =>
        Assert.Equal(applies, EquivalenceApplicability.Applies(language, target, path));

    [Fact]
    public void Verify_wave_takes_the_applicable_units_not_yet_compared()
    {
        var units = new[]
        {
            Green(1, null), Green(2, "ERRORED"), Green(3, "PASSED"), Green(4, "FAILED", "accepted"), Green(5, "SKIPPED"),
            Green(6, null, applicable: false), new WorkflowUnit(U(7), "u7", "SIGNED", false),
        };
        var byId = units.ToDictionary(u => u.Id);
        var wave = Enumerable.Range(1, 8).Select(U).ToList();

        var selection = WaveVerification.Select(wave, byId, rerun: false);
        Assert.Equal(new[] { U(1), U(2) }, selection.Run);
        Assert.Equal((5, 3, 1, 2), (selection.Applicable, selection.AlreadyMeasured, selection.NotApplicable, selection.WithoutCode));
        Assert.Contains("2 of 5", selection.Describe());

        Assert.Equal(5, WaveVerification.Select(wave, byId, rerun: true).Run.Count);
    }

    [Fact]
    public void A_verification_run_is_equivalence_steps_only_and_the_default_pipeline_leaves_them_out()
    {
        Assert.DoesNotContain(WorkStages.Equivalence, WorkStages.Normalise(null));
        Assert.Equal(new[] { WorkStages.Equivalence }, WorkStages.Normalise(new[] { "equivalence" }));
        Assert.Equal(2, WorkStages.DefaultCaps[WorkStages.Equivalence]);

        var plan = WorkPlanner.Expand(new[]
        {
            new RoutineSnapshot(U(1), "u1", "SCAFFOLDED", 1), new RoutineSnapshot(U(2), "u2", "COMMITTED", 1),
            new RoutineSnapshot(U(3), "u3", "SCAFFOLDING", 1),
        }, new[] { WorkStages.Equivalence });
        Assert.Equal(new[] { "u1", "u2" }, plan.Items.Select(i => i.SubjectName));
        Assert.All(plan.Items, i => Assert.Equal((WorkStages.Equivalence, 0), (i.Kind, i.DependsOn.Length)));
        Assert.Equal("u3", Assert.Single(plan.Skipped).Name);

        var request = new WorkRunRequest("verify", Corpus, new[] { (U(1), 1), (U(2), 1) }, new[] { WorkStages.Equivalence }, "Verify wave 1 · Demo",
            Notes: new[] { "note" });
        var sentence = BatchSentence.Describe(request, new WorkRunPreview(plan, WorkStages.DefaultCaps, new[] { "note" }));
        Assert.Contains("compare 2 code units with their source (equivalence)", sentence);

        Assert.Equal(StepVerdict.Succeeded, WorkStepExecutor.EquivalenceOutcome("PASSED", "same").Verdict);
        Assert.Equal(StepVerdict.Skipped, WorkStepExecutor.EquivalenceOutcome("SKIPPED", "needs the network").Verdict);
        var differs = WorkStepExecutor.EquivalenceOutcome("FAILED", "$.total differs");
        Assert.Equal((StepVerdict.Failed, false), (differs.Verdict, differs.Retryable));
        Assert.True(WorkStepExecutor.EquivalenceOutcome("ERRORED", "sidecar down").Retryable);

        var progress = WorkRunText.Progress(new[] { new StageCounts("equivalence", 4, 0, 0, 2, 1, 1, 0, 0, 2) }, 0, 1, 0m);
        Assert.Equal("2 of 4 agree with their source, 1 could not be compared, 1 failed, cost $0.00", progress);
    }

    // ── the mock brain ──────────────────────────────────────────────────

    private static (string Tool, JsonElement Input) Route(string sentence)
    {
        var routed = MockCopilotBrain.RouteOrNull(sentence);
        Assert.NotNull(routed);
        return (routed!.Value.Tool, JsonSerializer.SerializeToElement(routed.Value.Input));
    }

    [Theory]
    [InlineData("Verify the wave", "verify_wave", null)]
    [InlineData("Verify wave 2", "verify_wave", 2)]
    [InlineData("Please verify the current wave", "verify_wave", null)]
    [InlineData("Verify the code units", "verify_wave", null)]
    [InlineData("Run equivalence for the wave", "verify_wave", null)]
    [InlineData("Run the equivalence checks for wave 3", "verify_wave", 3)]
    [InlineData("Run the acceptance tests", "run_acceptance_tests", null)]
    [InlineData("Run the acceptance tests for wave 1", "run_acceptance_tests", 1)]
    public void Verification_sentences_route_to_their_tools(string sentence, string tool, int? wave)
    {
        var (routed, input) = Route(sentence);
        Assert.Equal(tool, routed);
        Assert.Equal(wave, input.TryGetProperty("wave", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetInt32() : null);
    }

    [Fact]
    public void The_neighbouring_sentences_keep_their_tools()
    {
        Assert.Equal("run_wave", Route("Run wave 2").Tool);
        Assert.Equal("run_wave", Route("Run the next wave").Tool);
        Assert.Equal("run_gate", Route("Run equivalence on `resolveQty`").Tool);
        Assert.Equal("review_equivalence", Route("Accept the equivalence differences for `save` because the data effects match").Tool);
        Assert.Equal("get_assembly", Route("Show the acceptance results").Tool);
        Assert.Equal("assemble_module", Route("Assemble wave 1").Tool);
        Assert.True(Route("Verify the wave again").Input.GetProperty("rerun").GetBoolean());
        Assert.False(Route("Run the acceptance tests").Input.GetProperty("regenerate").GetBoolean());
        Assert.True(Route("Regenerate the acceptance tests and run them").Input.GetProperty("regenerate").GetBoolean());
        var id = Guid.NewGuid();
        Assert.Equal(id.ToString(), Route($"Run the acceptance tests of assembly {id}").Input.GetProperty("assemblyId").GetString());
        var overridden = Route("Verify wave 2 override: the sidecar was down");
        Assert.Equal("verify_wave", overridden.Tool);
    }
}
