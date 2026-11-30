using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Astra.Api.Assembly;
using Astra.Api.Docs;
using Astra.Api.Llm;
using Astra.Api.Llm.Prompts;
using Astra.Api.Persistence;
using Microsoft.Extensions.Options;

namespace Astra.Api.Acceptance;

/// <summary>The assembled application the tests are written for and run against.</summary>
public sealed record AcceptanceApp(
    string ModuleName,
    string BasePackage,
    string ApplicationClass,
    IReadOnlyDictionary<string, string> Files,
    IReadOnlyList<AcceptanceUnit> Units);

/// <summary>What one run's model calls cost.</summary>
public sealed class AcceptanceUsage
{
    public int Calls { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public decimal CostUsd { get; set; }
}

/// <summary>
/// Writes the acceptance tests of an assembled application from its requirements: forced tool calls through
/// <see cref="IDocWriter"/> (so the limiter, the cached system block, the <c>LlmCall</c> row and the offline mock are the
/// platform's), a few requirements per call. The mock writer answers with deterministic placeholder tests.
/// </summary>
public sealed class AcceptanceWriter
{
    public const string ToolName = "write_acceptance_tests";
    private const string PromptKind = "acceptance-java";

    public const int DefaultRequirementsPerCall = 4;
    public const int DefaultMaxNewPerRun = 60;
    /// <summary>A requirement shows at most this many covering units' code; past it the whole application is booted.</summary>
    public const int MaxUnitsPerRequirement = 4;
    public const int MaxUnitChars = 14_000;
    public const int MaxCallChars = 90_000;
    private const int MaxSharedChars = 8_000, MaxSchemaChars = 8_000, MaxPropertiesChars = 2_000;
    private const int MaxTokens = 16_000;

    private readonly IDocWriter _writer;
    private readonly PromptLibrary _prompts;
    private readonly DocsOptions _docs;
    private readonly IConfiguration _config;

    public AcceptanceWriter(IDocWriter writer, PromptLibrary prompts, IOptions<DocsOptions> docs, IConfiguration config)
    {
        _writer = writer;
        _prompts = prompts;
        _docs = docs.Value;
        _config = config;
    }

    public string ProviderName => _writer.ProviderName;
    public string Model => _config["Workflow:Acceptance:Model"] is { Length: > 0 } m ? m : _docs.SonnetModel;
    /// <summary>Requirements per model call (<c>Workflow:Acceptance:RequirementsPerCall</c>, default 4).</summary>
    public int RequirementsPerCall => Math.Clamp(_config.GetValue("Workflow:Acceptance:RequirementsPerCall", DefaultRequirementsPerCall), 1, 8);
    /// <summary>New tests written per run (<c>Workflow:Acceptance:MaxRequirementsPerRun</c>, default 60); cached ones are free.</summary>
    public int MaxNewPerRun => Math.Clamp(_config.GetValue("Workflow:Acceptance:MaxRequirementsPerRun", DefaultMaxNewPerRun), 0, 500);

    private PromptLibrary.LoadedPrompt Prompt => _prompts.GetLatest("common", "acceptance", PromptKind)
        ?? throw new InvalidOperationException("The acceptance-test prompt (common/acceptance/acceptance-java) is missing.");

    // ── what a requirement is shown ─────────────────────────────────────

    private static string PackageDir(string package) => "src/main/java/" + package.Replace('.', '/') + "/";

    /// <summary>The unit's own test application when the assembly has one, else the application class.</summary>
    public static string BootClass(AcceptanceApp app, AcceptanceUnit unit) =>
        app.Files.ContainsKey($"src/test/java/{unit.Package.Replace('.', '/')}/{JavaSpringAssembler.UnitTestAppName}.java")
            ? $"{unit.Package}.{JavaSpringAssembler.UnitTestAppName}"
            : app.ApplicationClass;

    /// <summary>What the test boots: the covering units' own applications, or the whole application when there are many.</summary>
    public static IReadOnlyList<string> BootClasses(AcceptanceApp app, TracedRequirement t)
    {
        if (t.Units.Count > MaxUnitsPerRequirement) return new[] { app.ApplicationClass };
        var boots = t.Units.Select(u => BootClass(app, u)).Distinct(StringComparer.Ordinal).ToList();
        return boots.Contains(app.ApplicationClass) ? new[] { app.ApplicationClass } : boots;
    }

    /// <summary>A unit's main Java files (controllers and services first), cut at <see cref="MaxUnitChars"/>.</summary>
    public static string UnitBlock(AcceptanceApp app, AcceptanceUnit unit)
    {
        var dir = PackageDir(unit.Package);
        var files = app.Files.Where(f => f.Key.StartsWith(dir, StringComparison.Ordinal) && f.Key.EndsWith(".java", StringComparison.Ordinal))
            .OrderBy(f => f.Value.Contains("Controller", StringComparison.Ordinal) ? 0 : f.Value.Contains("@Service", StringComparison.Ordinal) ? 1 : 2)
            .ThenBy(f => f.Key, StringComparer.Ordinal).ToList();
        var sb = new StringBuilder($"### Code unit `{unit.Name}` — package `{unit.Package}` (from {unit.SourcePath})\n\n");
        var used = 0;
        var left = new List<string>();
        foreach (var (path, content) in files)
        {
            if (used + content.Length > MaxUnitChars && used > 0) { left.Add(path[dir.Length..]); continue; }
            var text = content.Length > MaxUnitChars ? content[..MaxUnitChars] + "\n// … (truncated)" : content;
            sb.Append("```java\n// ").Append(path).Append('\n').Append(text.TrimEnd()).Append("\n```\n\n");
            used += text.Length;
        }
        if (left.Count > 0) sb.Append("Not shown: ").Append(string.Join(", ", left)).Append(".\n\n");
        if (files.Count == 0) sb.Append("(no Java source in this package)\n\n");
        return sb.ToString();
    }

    private static string Shared(AcceptanceApp app, string unitCode)
    {
        var dir = PackageDir(app.BasePackage + ".common");
        var sb = new StringBuilder();
        foreach (var (path, content) in app.Files.Where(f => f.Key.StartsWith(dir, StringComparison.Ordinal)).OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var name = path[(path.LastIndexOf('/') + 1)..].Replace(".java", "");
            if (!Regex.IsMatch(unitCode, $@"\b{Regex.Escape(name)}\b")) continue;
            if (sb.Length + content.Length > MaxSharedChars) continue;
            sb.Append("```java\n// ").Append(path).Append('\n').Append(content.TrimEnd()).Append("\n```\n\n");
        }
        return sb.Length == 0 ? "(none used)" : sb.ToString();
    }

    private static IReadOnlyList<AcceptanceUnit> Shown(TracedRequirement t) => t.Units.Take(MaxUnitsPerRequirement).ToList();

    public static string RequirementBlock(AcceptanceApp app, TracedRequirement t)
    {
        var r = t.Requirement;
        var className = AcceptanceRules.TestClassName(r.Ref);
        var sb = new StringBuilder();
        sb.Append("### ").Append(r.Ref).Append(" (").Append(r.Kind == AcceptanceRules.ProcessFlow ? "process flow" : "functional requirement").Append(")\n\n");
        sb.Append(r.Title).Append("\n\n");
        foreach (var c in r.Criteria.Take(20)) sb.Append("- ").Append(c).Append('\n');
        sb.Append("\nTest class: `").Append(app.BasePackage).Append(AcceptanceRules.AcceptancePackageSuffix).Append('.').Append(className).Append("`\n");
        sb.Append("Boot with: `@SpringBootTest(classes = { ").Append(string.Join(", ", BootClasses(app, t).Select(b => b + ".class"))).Append(" })`\n");
        sb.Append("Covering code units: ").Append(string.Join(", ", t.Units.Select(u => $"`{u.Name}` ({u.Package})"))).Append('\n');
        if (t.Outside.Count > 0) sb.Append("Also named by the requirement but not in this application: ").Append(string.Join(", ", t.Outside.Take(12))).Append('\n');
        return sb.ToString();
    }

    /// <summary>The cache key of a requirement's test: the prompt, the model and everything shown about this requirement.</summary>
    public string CacheKey(AcceptanceApp app, TracedRequirement t) => AcceptanceRules.InputHash(
        new[] { Prompt.Version, Model, ProviderName, RequirementBlock(app, t), app.Files.GetValueOrDefault("src/main/resources/schema.sql") ?? "" }
            .Concat(Shown(t).Select(u => UnitBlock(app, u))).ToArray());

    /// <summary>The requirements in calls of at most <paramref name="perCall"/>, each call's unit code within the size limit.</summary>
    public static List<List<TracedRequirement>> Batches(IReadOnlyList<TracedRequirement> requirements, int perCall, int maxChars,
        Func<AcceptanceUnit, int> sizeOf)
    {
        var batches = new List<List<TracedRequirement>>();
        var current = new List<TracedRequirement>();
        var units = new HashSet<Guid>();
        var chars = 0;
        // Requirements over the same units sit together, so a call carries each unit's code once.
        foreach (var t in requirements.OrderBy(t => t.Units.Count > 0 ? t.Units[0].Package : "", StringComparer.Ordinal)
                     .ThenBy(t => t.Requirement.Ref, StringComparer.Ordinal))
        {
            var add = Shown(t).Where(u => !units.Contains(u.UnitId)).Sum(sizeOf);
            if (current.Count > 0 && (current.Count >= perCall || chars + add > maxChars))
            {
                batches.Add(current);
                current = new();
                units.Clear();
                chars = 0;
                add = Shown(t).Sum(sizeOf);
            }
            current.Add(t);
            foreach (var u in Shown(t)) units.Add(u.UnitId);
            chars += add;
        }
        if (current.Count > 0) batches.Add(current);
        return batches;
    }

    // ── what it will cost ───────────────────────────────────────────────

    /// <summary>
    /// The model cost of writing <paramref name="requirements"/> new tests, as a range from the call sizes the prompt
    /// allows: the low end about 4,000 tokens in and 2,000 out per requirement; the high end the larger of every call at
    /// its caps (about 30,000 in, the output limit out) and 15,000 in / 4,000 out per requirement.
    /// </summary>
    public static (decimal Low, decimal High) EstimateCost(int requirements, int maxNew, int perCall, string model)
    {
        var n = Math.Max(0, Math.Min(requirements, maxNew));
        if (n == 0) return (0m, 0m);
        var calls = (n + Math.Max(1, perCall) - 1) / Math.Max(1, perCall);
        var low = ModelPricing.Estimate("anthropic", model, n * 4_000, n * 2_000);
        var high = Math.Max(calls * ModelPricing.Estimate("anthropic", model, 30_000, MaxTokens),
            ModelPricing.Estimate("anthropic", model, n * 15_000, n * 4_000));
        return (low, high);
    }

    /// <summary>What a Confirm card says the tests will cost.</summary>
    public static string CostPhrase(int requirements, int maxNew, int perCall, string provider, string model)
    {
        if (string.Equals(provider, "mock", StringComparison.OrdinalIgnoreCase))
            return "no model cost here: the documentation provider is mock and writes placeholder tests";
        var (low, high) = EstimateCost(requirements, maxNew, perCall, model);
        static string Usd(decimal d) => "$" + d.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        return $"estimated model cost {Usd(low)}–{Usd(high)} on {model} if every test is new; nothing for cached tests or requirements these code units do not cover";
    }

    public string CostPhrase(int requirements) => CostPhrase(requirements, MaxNewPerRun, RequirementsPerCall, ProviderName, Model);

    // ── the call ────────────────────────────────────────────────────────

    public DocWriteRequest Request(AcceptanceApp app, IReadOnlyList<TracedRequirement> batch)
    {
        var prompt = Prompt;
        var units = batch.SelectMany(Shown).GroupBy(u => u.UnitId).Select(g => g.First()).ToList();
        var unitCode = string.Concat(units.Select(u => UnitBlock(app, u)));
        var pom = app.Files.GetValueOrDefault("pom.xml") ?? "";
        var dependencies = string.Join(", ", Regex.Matches(pom, @"<dependency>.*?<artifactId>\s*([^<\s]+)\s*</artifactId>.*?</dependency>", RegexOptions.Singleline)
            .Select(m => m.Groups[1].Value).Distinct().Take(40));
        var rendered = _prompts.Render(prompt, new Dictionary<string, string?>
        {
            ["moduleName"] = app.ModuleName,
            ["applicationClass"] = app.ApplicationClass,
            ["dependencies"] = dependencies.Length > 0 ? dependencies : "spring-boot-starter-test",
            ["properties"] = Cut(app.Files.GetValueOrDefault("src/main/resources/application.properties"), MaxPropertiesChars),
            ["schema"] = Cut(app.Files.GetValueOrDefault("src/main/resources/schema.sql"), MaxSchemaChars),
            ["units"] = unitCode,
            ["shared"] = Shared(app, unitCode),
            ["requirements"] = string.Join("\n", batch.Select(t => RequirementBlock(app, t))),
        });
        return new DocWriteRequest(
            prompt.PromptId, prompt.Version, new[] { rendered.System }, rendered.User,
            ToolName, "The acceptance test class of each requirement, with every test traced.", ToolSchema,
            Model, MaxTokens, CacheKey: $"acceptance:{prompt.Version}",
            MockPayload: () => MockAnswer(app, batch), Temperature: 0);
    }

    /// <summary>
    /// One call for a batch, recorded as an <c>LlmCall</c>. An answer cut off at the output limit is asked again in two
    /// halves. A provider failure is the reason each requirement of the batch has no test.
    /// </summary>
    public async Task<IReadOnlyList<GenerationOutcome>> WriteAsync(
        AppDbContext db, AcceptanceApp app, IReadOnlyList<TracedRequirement> batch, AcceptanceUsage usage, ILogger log, CancellationToken ct)
    {
        var request = Request(app, batch);
        DocWriteResult result;
        try
        {
            result = await _writer.WriteAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Acceptance tests could not be written for {Refs}", string.Join(", ", batch.Select(b => b.Requirement.Ref)));
            var why = ex.Message.Length <= 300 ? ex.Message : ex.Message[..300] + "…";
            return batch.Select(t => new GenerationOutcome(t.Requirement.Ref, null, $"the model call failed: {why}")).ToList();
        }
        var call = DocLlmCalls.Record(db, _writer, request, result);
        await db.SaveChangesAsync(CancellationToken.None);
        usage.Calls++;
        usage.InputTokens += result.Usage.InputTokens + result.Usage.CacheReadTokens + result.Usage.CacheCreationTokens;
        usage.OutputTokens += result.Usage.OutputTokens;
        usage.CostUsd += call.CostUsd;

        var truncated = string.Equals(result.StopReason, "max_tokens", StringComparison.OrdinalIgnoreCase);
        if (truncated && batch.Count > 1)
        {
            var half = batch.Count / 2;
            var first = await WriteAsync(db, app, batch.Take(half).ToList(), usage, log, ct);
            var second = await WriteAsync(db, app, batch.Skip(half).ToList(), usage, log, ct);
            return first.Concat(second).ToList();
        }
        var parsed = AcceptanceRules.ParseAnswer(result.ToolInputJson, batch, app.BasePackage);
        return truncated
            ? parsed.Select(o => o.Test is null ? o with { Reason = "the answer was cut off at the output limit" } : o).ToList()
            : parsed;
    }

    /// <summary>
    /// The offline answer: one placeholder test per requirement that checks the class it would boot is on the class path.
    /// Deterministic, compiles against any assembly, and says in its own javadoc that it is a placeholder.
    /// </summary>
    public static string MockAnswer(AcceptanceApp app, IReadOnlyList<TracedRequirement> batch)
    {
        var tests = batch.Select(t =>
        {
            var reference = t.Requirement.Ref;
            var className = AcceptanceRules.TestClassName(reference);
            var method = "placeholderFor" + className["Acceptance".Length..^"Test".Length];
            var boot = BootClasses(app, t)[0];
            var source = $$"""
                package {{app.BasePackage}}{{AcceptanceRules.AcceptancePackageSuffix}};

                import org.junit.jupiter.api.Assertions;
                import org.junit.jupiter.api.Test;

                /** Placeholder written offline by the mock provider for {{reference}}: it checks no behaviour. */
                class {{className}} {
                    @Test
                    void {{method}}() throws Exception {
                        Assertions.assertNotNull(Class.forName("{{boot}}"));
                    }
                }
                """;
            return new
            {
                requirement = reference,
                testable = true,
                source,
                cases = new[]
                {
                    new
                    {
                        method,
                        criterion = t.Requirement.Criteria.FirstOrDefault() ?? t.Requirement.Title,
                        units = t.Units.Select(u => u.Name).ToArray(),
                        endpoints = Array.Empty<string>(),
                    },
                },
            };
        });
        return JsonSerializer.Serialize(new { tests });
    }

    private static string Cut(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? "(none)" : s.Length <= max ? s.TrimEnd() : s[..max] + "\n… (truncated)";

    private static object Str(string? description = null) =>
        description is null ? new Dictionary<string, object?> { ["type"] = "string" }
            : new Dictionary<string, object?> { ["type"] = "string", ["description"] = description };

    private static object Array_(object items) => new Dictionary<string, object?> { ["type"] = "array", ["items"] = items };

    public static readonly object ToolSchema = new Dictionary<string, object?>
    {
        ["type"] = "object",
        ["required"] = new[] { "tests" },
        ["properties"] = new Dictionary<string, object?>
        {
            ["tests"] = Array_(new Dictionary<string, object?>
            {
                ["type"] = "object",
                ["required"] = new[] { "requirement", "testable" },
                ["properties"] = new Dictionary<string, object?>
                {
                    ["requirement"] = Str("The requirement reference, such as FR-001."),
                    ["testable"] = new Dictionary<string, object?> { ["type"] = "boolean" },
                    ["reason"] = Str("Why it cannot be tested in process (when testable is false)."),
                    ["source"] = Str("The whole Java test class."),
                    ["cases"] = Array_(new Dictionary<string, object?>
                    {
                        ["type"] = "object",
                        ["required"] = new[] { "method", "criterion", "units" },
                        ["properties"] = new Dictionary<string, object?>
                        {
                            ["method"] = Str("The test method's name."),
                            ["criterion"] = Str("The acceptance criterion it checks."),
                            ["units"] = Array_(Str()),
                            ["endpoints"] = Array_(Str()),
                        },
                    }),
                },
            }),
        },
    };

    // ── the cache entry ─────────────────────────────────────────────────

    /// <param name="Compiled">Whether the class compiled the last time it was built; null = not built yet.</param>
    public sealed record CachedTest(GeneratedTest Test, bool? Compiled, int Attempts);

    /// <summary>A test that did not compile is written again at most this many times in all.</summary>
    public const int MaxAttempts = 2;

    /// <summary>Whether a cached test is used as it is (else it is written again: it did not compile and has attempts left).</summary>
    public static bool Reusable(CachedTest cached) => cached.Compiled != false || cached.Attempts >= MaxAttempts;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static string ToJson(CachedTest c) => JsonSerializer.Serialize(c, Web);

    public static CachedTest? FromJson(string json)
    {
        try { return JsonSerializer.Deserialize<CachedTest>(json, Web) is { Test.Source: not null, Test.Cases: not null } c ? c : null; }
        catch (JsonException) { return null; }
    }
}
