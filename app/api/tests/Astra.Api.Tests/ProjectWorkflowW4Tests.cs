using System.Text.Json;
using Astra.Api.Llm;
using Astra.Api.Llm.Archetypes;
using Astra.Api.Llm.Prompts;
using Astra.Api.Workflow;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>
/// The guided workflow W4: the project's module page and glossary go into the spec and code prompts as background (user
/// turn only, capped, glossary filtered to the terms the unit uses, recorded as metadata), pattern templates are chosen
/// automatically for generation when the decision says so, and the Specify / Build gates report how much of the wave was
/// made with that context. No database: rows in, prompts and decisions out.
/// </summary>
public class ProjectWorkflowW4Tests
{
    private static readonly Guid V1 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid V2 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-01T00:00:00Z");

    private static ModuleDocInput Module(string name, string? path, string markdown, string state = "DRAFT", Guid? version = null, int day = 0) =>
        new(Guid.NewGuid(), name, path, state, version ?? V1, T0.AddDays(day), markdown);

    private static GlossaryEntryInput Term(string term, string definition, string state = "DRAFT", int day = 0) =>
        new(Guid.NewGuid(), term, definition, state, V1, T0.AddDays(day));

    private const string UnitSource = """
        <?php
        function save_pol($pol_no, $lob) {
            // POL is written to the POL table for the line of business
            $db->insert('POL', ['POL_NO' => $pol_no, 'LOB' => $lob]);
        }
        """;

    // ── module page ─────────────────────────────────────────────────────

    [Fact]
    public void The_module_page_is_the_one_written_for_the_units_path_else_the_one_named_after_its_file()
    {
        var other = Module("index", "admin/index.php", "Admin index.");
        var mine = Module("index", "application/index.php", "Front controller.");
        var named = Module("Policy", null, "Policy module.");
        Assert.Same(mine, ProjectContextRules.PickModuleDoc(new[] { other, mine }, "application/index.php", V1));
        Assert.Null(ProjectContextRules.PickModuleDoc(new[] { other }, "application/index.php", V1));
        Assert.Same(named, ProjectContextRules.PickModuleDoc(new[] { named }, "src/Policy.php", V1));
    }

    [Fact]
    public void Rejected_and_superseded_pages_never_count_and_the_units_own_version_and_signed_pages_come_first()
    {
        var rejected = Module("Policy", "Policy.php", "Rejected.", "REJECTED", day: 9);
        var superseded = Module("Policy", "Policy.php", "Old.", "SUPERSEDED", day: 8);
        Assert.Null(ProjectContextRules.PickModuleDoc(new[] { rejected, superseded }, "Policy.php", V1));

        var otherVersion = Module("Policy", "Policy.php", "Other version.", "SIGNED", V2, day: 5);
        var draft = Module("Policy", "Policy.php", "Draft.", "DRAFT", V1, day: 1);
        var signed = Module("Policy", "Policy.php", "Signed.", "SIGNED", V1, day: 0);
        Assert.Same(signed, ProjectContextRules.PickModuleDoc(new[] { otherVersion, draft, signed }, "Policy.php", V1));
        Assert.Same(draft, ProjectContextRules.PickModuleDoc(new[] { otherVersion, draft }, "Policy.php", V1));
    }

    [Fact]
    public void The_module_page_drops_diagrams_and_is_cut_at_a_line_under_the_cap()
    {
        var body = "# Policy\n\n```mermaid\ngraph TD; A-->B\n```\n\n" + string.Join("\n", Enumerable.Range(1, 400).Select(i => $"Line {i} of the module page."));
        var (full, cutFull) = ProjectContextRules.RenderModulePage(Module("Policy", "Policy.php", "# Policy\n\nShort."), 1000);
        Assert.False(cutFull);
        Assert.Equal("# Policy\n\nShort.", full);

        var (text, cut) = ProjectContextRules.RenderModulePage(Module("Policy", "Policy.php", body), 2000);
        Assert.True(cut);
        Assert.DoesNotContain("mermaid", text);
        Assert.True(text.Length <= 2000 + 100, $"length {text.Length}");
        Assert.Contains("left out to keep the prompt short", text);
        Assert.Matches(@"Line \d+ of the module page\.\n\n…", text);

        // The default cap is about 2,000 tokens.
        Assert.Equal(8000, ProjectContextRules.ModulePageMaxChars);
    }

    // ── glossary ────────────────────────────────────────────────────────

    [Fact]
    public void Only_glossary_terms_the_units_source_uses_are_chosen_the_most_used_first()
    {
        var entries = new[]
        {
            Term("POL", "Policy."),
            Term("LOB", "Line of business."),
            Term("CLM", "Claim."),                 // not in the source
            Term("line of business", "The product family a policy is sold under."),
            Term("P", "Too short to match."),
        };
        var (hits, used, cut) = ProjectContextRules.SelectGlossary(entries, UnitSource, 40, 4000);
        Assert.Equal(new[] { "POL", "LOB", "line of business" }, hits.Select(h => h.Entry.Term));
        Assert.Equal(3, used);
        Assert.False(cut);
        // save_pol, $pol_no ×2, POL ×3, POL_NO — an underscore is a word boundary, a letter is not.
        Assert.Equal(7, hits[0].Occurrences);
    }

    [Theory]
    [InlineData("POL", "POL_NO = 1", 1)]
    [InlineData("POL", "POLICY = 1", 0)]
    [InlineData("POL", "xPOL = 1", 0)]
    [InlineData("pol", "$pol->save()", 1)]
    [InlineData("line of business", "the line   of\nbusiness", 1)]
    [InlineData("C++", "uses C++ here", 1)]
    [InlineData("X", "X X X", 0)]
    public void A_term_matches_whole_words_in_any_case(string term, string source, int expected) =>
        Assert.Equal(expected, ProjectContextRules.Occurrences(term, source));

    [Fact]
    public void The_glossary_is_capped_by_terms_and_characters_and_one_entry_per_term_signed_first()
    {
        var source = string.Join(" ", Enumerable.Range(1, 60).Select(i => $"T{i:D2}"));
        var entries = Enumerable.Range(1, 60).Select(i => Term($"T{i:D2}", $"Definition {i}.")).ToList();
        var (byCount, used, cut) = ProjectContextRules.SelectGlossary(entries, source, 10, 100_000);
        Assert.Equal(10, byCount.Count);
        Assert.Equal(60, used);
        Assert.True(cut);

        var (byChars, _, cut2) = ProjectContextRules.SelectGlossary(entries, source, 40, 200);
        Assert.True(byChars.Count is > 0 and < 10, $"{byChars.Count} terms");
        Assert.True(cut2);

        var dupes = new[] { Term("POL", "Draft meaning.", "DRAFT", day: 5), Term("pol", "Signed meaning.", "SIGNED", day: 1), Term("POL", "Rejected.", "REJECTED", day: 9) };
        var (one, _, _) = ProjectContextRules.SelectGlossary(dupes, UnitSource, 40, 4000);
        Assert.Equal("Signed meaning.", Assert.Single(one).Entry.Definition);

        Assert.Empty(ProjectContextRules.SelectGlossary(entries, "", 40, 4000).Hits);
    }

    [Fact]
    public void The_glossary_is_matched_against_the_routines_own_lines()
    {
        var file = "line one POL\nline two LOB\nline three CLM\n";
        Assert.Equal("line two LOB", ProjectContextRules.UnitSlice(file, 2, 2));
        Assert.Equal("line two LOB\nline three CLM", ProjectContextRules.UnitSlice(file, 2, 3));
        Assert.Equal(file, ProjectContextRules.UnitSlice(file, 0, 0));
        Assert.Equal(file, ProjectContextRules.UnitSlice(file, 50, 60));

        var ctx = ProjectContextRules.Build(Array.Empty<ModuleDocInput>(), new[] { Term("POL", "Policy."), Term("LOB", "Line of business.") },
            "a.php", V1, ProjectContextRules.UnitSlice(file, 2, 2));
        Assert.Equal("LOB", Assert.Single(ctx.Glossary).Entry.Term);
    }

    // ── rendering and the prompts ───────────────────────────────────────

    private static UnitProjectContext Context() => ProjectContextRules.Build(
        new[] { Module("Policy", "application/Policy.php", "# Policy\n\nSaves and reads policies.", "SIGNED") },
        new[] { Term("POL", "Policy."), Term("LOB", "Line of business.") },
        "application/Policy.php", V1, UnitSource);

    [Fact]
    public void Nothing_to_say_renders_nothing()
    {
        var empty = ProjectContextRules.Build(Array.Empty<ModuleDocInput>(), Array.Empty<GlossaryEntryInput>(), "a.php", V1, UnitSource);
        Assert.True(empty.IsEmpty);
        Assert.Equal("", ProjectContextRules.Render(empty, ProjectContextUse.Spec));
        Assert.Equal("", ProjectContextRules.Render(UnitProjectContext.Empty, ProjectContextUse.Code));
    }

    [Fact]
    public void The_background_says_it_is_not_evidence_and_claims_still_cite_the_source()
    {
        var spec = ProjectContextRules.Render(Context(), ProjectContextUse.Spec);
        Assert.StartsWith(ProjectContextRules.Heading, spec);
        Assert.Contains("NOT evidence", spec);
        Assert.Contains("every claim must still cite lines of the source file", spec);
        Assert.Contains("### Module page: `Policy` (application/Policy.php) — signed", spec);
        Assert.Contains("- **POL** — Policy.", spec);
        Assert.Contains("- **LOB** — Line of business.", spec);

        var code = ProjectContextRules.Render(Context(), ProjectContextUse.Code);
        Assert.Contains("The signed spec stays the ground truth", code);
        Assert.Contains("prefer the glossary's expansion", code);
        var faithful = ProjectContextRules.Render(Context(), ProjectContextUse.Faithful);
        Assert.Contains("renames nothing", faithful);
    }

    private static string FindInSourceTree(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate) || Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate {relative} above {AppContext.BaseDirectory}");
    }

    private static IConfiguration Config(string key, string value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

    private sealed class Env : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Astra.Api";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static readonly Lazy<PromptLibrary> Prompts = new(() => new PromptLibrary(new Env(),
        Config("Llm:PromptDir", FindInSourceTree(Path.Combine("src", "Astra.Api", "Llm", "Prompts"))),
        NullLogger<PromptLibrary>.Instance));

    private static ExtractionRequest Extract(string? projectContext) => new(
        Guid.Empty, "save_pol", "application/Policy.php", UnitSource, 5, "php-extract", "v2",
        SourceLanguage: "php", TargetStack: "java-spring", ProjectContext: projectContext);

    [Theory]
    [InlineData("php", "java-spring")]
    [InlineData("fortran-f77", "dotnet10")]
    [InlineData("cobol", "java-spring")]
    [InlineData("vb6", "office-vba")]
    public void The_spec_prompt_carries_the_background_in_the_user_turn_and_the_cached_system_text_is_unchanged(string language, string target)
    {
        var lib = Prompts.Value;
        var prompt = lib.GetLatest(language, target, "extract")!;
        var rendered = ProjectContextRules.Render(Context(), ProjectContextUse.Spec);
        var without = AnthropicPromptTemplate.Build(lib, prompt, Extract(null) with { SourceLanguage = language, TargetStack = target });
        var with = AnthropicPromptTemplate.Build(lib, prompt, Extract(rendered) with { SourceLanguage = language, TargetStack = target });

        Assert.Equal(without.System, with.System);
        Assert.DoesNotContain(ProjectContextRules.Heading, with.System);
        Assert.DoesNotContain(ProjectContextRules.Heading, without.User);
        Assert.Contains(ProjectContextRules.Heading, with.User);
        // Background first, then the routine's source.
        Assert.True(with.User.IndexOf(ProjectContextRules.Heading, StringComparison.Ordinal) < with.User.IndexOf("save_pol($pol_no", StringComparison.Ordinal));
        // Without context the user turn reads exactly as before W4.
        Assert.Equal(without.User, AnthropicPromptTemplate.Build(lib, prompt, Extract("  ") with { SourceLanguage = language, TargetStack = target }).User);
    }

    private static ArchetypeRegistry.LoadedArchetype Archetype(string id, string target = "java-spring", params string[] matches) => new()
    {
        Manifest = new ArchetypeRegistry.ArchetypeManifest
        {
            Id = id, TargetStack = target, Description = $"{id} archetype", Status = "production",
            CompatibleSchemas = new List<string> { "php" },
            Matches = new ArchetypeRegistry.MatchRule { AnyOf = matches.Select(m => new ArchetypeRegistry.MatchClause { SubroutineName = m }).ToList() },
        },
        ArchetypeDir = "(test)",
        Files = new List<ArchetypeRegistry.LoadedFile> { new() { Path = "src/main/java/App.java", Language = "java", Content = "class App {}\n" } },
    };

    private static ScaffoldRequest Scaffold(string? projectContext, string? archetypeId = null) => new(
        Guid.Empty, "save_pol", "application/Policy.php", "{\"routine\":\"save_pol\"}", "java-spring",
        "dotnet-scaffold", "v2.0", "php", UnitSource, ProjectContext: projectContext, ArchetypeId: archetypeId);

    [Fact]
    public void The_code_prompt_carries_the_background_in_the_user_turn_and_the_cached_system_text_is_unchanged()
    {
        var lib = Prompts.Value;
        var loaded = lib.GetLatest("common", "java-spring", "scaffold-generate")!;
        var archetype = Archetype("spring-rest");
        var rendered = ProjectContextRules.Render(Context(), ProjectContextUse.Code);
        var (sysWithout, userWithout) = AnthropicScaffoldProvider.BuildArchetypePrompt(lib, loaded, Scaffold(null), archetype);
        var (sysWith, userWith) = AnthropicScaffoldProvider.BuildArchetypePrompt(lib, loaded, Scaffold(rendered), archetype);

        Assert.Equal(sysWithout, sysWith);
        Assert.DoesNotContain(ProjectContextRules.Heading, sysWith);
        Assert.DoesNotContain(ProjectContextRules.Heading, userWithout);
        Assert.Contains(ProjectContextRules.Heading, userWith);
        Assert.StartsWith(userWithout, userWith);
        Assert.Equal("user", AnthropicScaffoldProvider.WithProjectContext("user", null));
    }

    // ── metadata ────────────────────────────────────────────────────────

    [Fact]
    public void The_metadata_records_which_doc_sections_were_supplied()
    {
        var ctx = Context();
        var rendered = ProjectContextRules.Render(ctx, ProjectContextUse.Spec);
        var json = ProjectContextRules.ToMetadata(ctx, rendered);
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        Assert.Equal(1, r.GetProperty("v").GetInt32());
        Assert.Equal(ProjectContextRules.ApproxTokens(rendered), r.GetProperty("approxTokens").GetInt32());
        var m = r.GetProperty("moduleDoc");
        Assert.Equal(ctx.ModuleDoc!.SectionId.ToString(), m.GetProperty("sectionId").GetString());
        Assert.Equal("SIGNED", m.GetProperty("state").GetString());
        Assert.Equal(V1.ToString(), m.GetProperty("sourceVersionId").GetString());
        Assert.False(m.GetProperty("truncated").GetBoolean());
        var terms = r.GetProperty("glossary").GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("term").GetString()).ToList();
        Assert.Equal(new[] { "POL", "LOB" }, terms);
        Assert.All(r.GetProperty("glossary").GetProperty("entries").EnumerateArray(), e => Assert.True(Guid.TryParse(e.GetProperty("sectionId").GetString(), out _)));
        Assert.False(r.TryGetProperty("template", out _));
        Assert.Equal((true, true, false), ProjectContextRules.ReadUse(json));

        var none = ProjectContextRules.ToMetadata(UnitProjectContext.Empty, "");
        using var noneDoc = JsonDocument.Parse(none);
        Assert.Equal(JsonValueKind.Null, noneDoc.RootElement.GetProperty("moduleDoc").ValueKind);
        Assert.Equal(JsonValueKind.Null, noneDoc.RootElement.GetProperty("glossary").ValueKind);
        Assert.Equal((false, false, false), ProjectContextRules.ReadUse(none));
        Assert.Equal((false, false, false), ProjectContextRules.ReadUse(null));
        Assert.Equal((false, false, false), ProjectContextRules.ReadUse("not json"));
    }

    [Fact]
    public void A_packages_metadata_and_notes_say_which_template_was_used_and_why()
    {
        var choice = new TemplateChoice("crud-save", "Pattern template `crud-save` (approved) was used: because.", Guid.NewGuid(), Guid.NewGuid(), "CRUD save");
        var ctx = Context();
        var json = ProjectContextRules.ToMetadata(ctx, ProjectContextRules.Render(ctx, ProjectContextUse.Code), choice);
        using var doc = JsonDocument.Parse(json);
        var t = doc.RootElement.GetProperty("template");
        Assert.True(t.GetProperty("applied").GetBoolean());
        Assert.Equal("crud-save", t.GetProperty("archetypeId").GetString());
        Assert.Equal(choice.ProposalId.ToString(), t.GetProperty("proposalId").GetString());
        Assert.Equal("CRUD save", t.GetProperty("clusterLabel").GetString());
        Assert.Equal((true, true, true), ProjectContextRules.ReadUse(json));

        var note = ProjectContextRules.Note(json);
        Assert.StartsWith("Pattern template `crud-save` (approved) was used", note);
        Assert.Contains("Module page `Policy` (signed) given as background.", note);
        Assert.Contains("2 glossary terms given as background.", note);

        var notApplied = ProjectContextRules.ToMetadata(UnitProjectContext.Empty, "", TemplateChoice.None("No template."));
        Assert.Equal((false, false, false), ProjectContextRules.ReadUse(notApplied));
        Assert.Equal("No template.", ProjectContextRules.Note(notApplied));
        Assert.Equal("", ProjectContextRules.Note(null));
    }

    // ── pattern templates ───────────────────────────────────────────────

    private static readonly Guid Unit = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid Other = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid ClusterId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");

    private static TemplateCluster Cluster(string suggested = "crud-save") => new(ClusterId, "CRUD save", suggested, new[] { Unit, Other });

    private static TemplateProposal Proposal(string state = "PRODUCTION", string target = "java-spring", Guid? cluster = null, string id = "crud-save",
        string schema = "php", params string[] matches) =>
        new(Guid.NewGuid(), cluster ?? ClusterId, id, target, schema, state, matches, T0);

    private static TemplateChoice Choose(bool? use, IReadOnlyList<TemplateProposal> proposals, string target = "java-spring",
        IReadOnlyList<TemplateCluster>? clusters = null, Guid? unit = null, string name = "save_pol") =>
        ProjectContextRules.ChooseTemplate(use, target, "php", unit ?? Unit, name, clusters ?? new[] { Cluster() }, proposals);

    [Fact]
    public void A_member_of_a_pattern_with_an_approved_template_is_generated_from_it_when_the_decision_uses_templates()
    {
        var p = Proposal();
        var c = Choose(true, new[] { Proposal("DRAFT", id: "older"), p });
        Assert.True(c.Applied);
        Assert.Equal("crud-save", c.ArchetypeId);
        Assert.Equal(p.Id, c.ProposalId);
        Assert.Equal(ClusterId, c.ClusterId);
        Assert.Contains("belongs to the pattern “CRUD save”", c.Reason);
    }

    [Fact]
    public void Without_an_approved_template_generation_falls_back_to_the_default_pick_and_says_why()
    {
        Assert.Contains("No decision is recorded", Choose(null, new[] { Proposal() }).Reason);
        Assert.False(Choose(null, new[] { Proposal() }).Applied);
        Assert.Contains("does not use pattern templates", Choose(false, new[] { Proposal() }).Reason);
        Assert.False(Choose(false, new[] { Proposal() }).Applied);

        var draft = Choose(true, new[] { Proposal("VERIFIED") });
        Assert.False(draft.Applied);
        Assert.Contains("not approved yet (verified)", draft.Reason);

        var otherStack = Choose(true, new[] { Proposal(target: "dotnet10") });
        Assert.False(otherStack.Applied);
        Assert.Contains("for dotnet10, not java-spring", otherStack.Reason);

        var otherLanguage = Choose(true, new[] { Proposal(schema: "cobol") });
        Assert.False(otherLanguage.Applied);
        Assert.Contains("for cobol source, not php", otherLanguage.Reason);

        var none = Choose(true, Array.Empty<TemplateProposal>());
        Assert.False(none.Applied);
        Assert.Contains("has no template yet", none.Reason);

        var outside = Choose(true, new[] { Proposal() }, unit: Guid.NewGuid(), name: "lonely");
        Assert.False(outside.Applied);
        Assert.Contains("in no pattern with an approved template", outside.Reason);

        var faithful = Choose(true, new[] { Proposal(target: "dotnet10-faithful") }, target: "dotnet10-faithful");
        Assert.False(faithful.Applied);
        Assert.Contains("faithful 1:1", faithful.Reason);
    }

    [Fact]
    public void A_proposal_counts_for_its_pattern_by_the_suggested_archetype_and_a_re_ingested_unit_is_found_by_name()
    {
        // A re-run of the pattern analysis gives the pattern a new cluster id; the suggested archetype id still matches.
        var bySuggested = Choose(true, new[] { Proposal(cluster: Guid.NewGuid()) });
        Assert.True(bySuggested.Applied);

        // A re-ingested project gives the unit a new id; the approved template still names it.
        var byName = Choose(true, new[] { Proposal(matches: "SAVE_POL") }, unit: Guid.NewGuid());
        Assert.True(byName.Applied);
        Assert.Contains("the template names `save_pol`", byName.Reason);
    }

    [Fact]
    public void The_registry_and_the_mock_provider_use_the_chosen_template_and_fall_back_when_it_is_missing()
    {
        var empty = Directory.CreateTempSubdirectory("astra-w4-");
        try
        {
            var registry = new ArchetypeRegistry(new Env(), Config("Llm:ArchetypeDir", empty.FullName), NullLogger<ArchetypeRegistry>.Instance);
            registry.RegisterLive(Archetype("a-default"));
            registry.RegisterLive(Archetype("crud-save"));
            Assert.Equal("crud-save", registry.PickFor("java-spring", "save_pol", "php", "crud-save")!.Manifest.Id);
            Assert.Equal(registry.PickForSubroutine("java-spring", "save_pol", "php")!.Manifest.Id,
                registry.PickFor("java-spring", "save_pol", "php", "missing")!.Manifest.Id);
            Assert.Equal(registry.PickForSubroutine("java-spring", "save_pol", "php")!.Manifest.Id,
                registry.PickFor("java-spring", "save_pol", "php", null)!.Manifest.Id);
        }
        finally
        {
            empty.Delete(true);
        }
    }

    [Fact]
    public async Task The_mock_providers_accept_and_ignore_the_background_and_honour_the_template()
    {
        var events = new List<string>();
        await foreach (var ev in new MockLlmProvider().ExtractAsync(Extract(ProjectContextRules.Render(Context(), ProjectContextUse.Spec)) with { BulkMode = true }, CancellationToken.None))
            events.Add(ev.Type);
        Assert.Equal("__final__", events[^1]);

        var empty = Directory.CreateTempSubdirectory("astra-w4-");
        try
        {
            var registry = new ArchetypeRegistry(new Env(), Config("Llm:ArchetypeDir", empty.FullName), NullLogger<ArchetypeRegistry>.Instance);
            registry.RegisterLive(Archetype("a-default"));
            registry.RegisterLive(Archetype("crud-save"));
            var mock = new MockScaffoldProvider(registry, NullLogger<MockScaffoldProvider>.Instance);
            async Task<string?> ArchetypeOf(ScaffoldRequest r)
            {
                string? id = null;
                await foreach (var ev in mock.GenerateAsync(r, CancellationToken.None))
                    if (ev.Type == "__final__") id = JsonSerializer.SerializeToElement(ev.Data).GetProperty("archetypeId").GetString();
                return id;
            }
            Assert.Equal("crud-save", await ArchetypeOf(Scaffold(ProjectContextRules.Render(Context(), ProjectContextUse.Code), "crud-save")));
            Assert.Equal("a-default", await ArchetypeOf(Scaffold(null)));
        }
        finally
        {
            empty.Delete(true);
        }
    }

    // ── grounding stays on the source ───────────────────────────────────

    [Fact]
    public void A_claim_that_cites_no_lines_of_the_source_is_flagged()
    {
        using var doc = JsonDocument.Parse("""
            {
              "routine": "save_pol",
              "inputs": [ { "name": "pol_no", "citations": [ { "lines": "2" } ] } ],
              "invariants": [
                { "claim": "cited", "citations": [ { "lines": "3-4" } ] },
                { "claim": "from the glossary only", "citations": [] },
                { "claim": "cites the module page", "citations": [ { "doc": "MOD-1" } ] },
                { "claim": "outside the file", "citations": [ { "lines": "40-41" } ] }
              ],
              "open_questions": [ "What is LOB?" ]
            }
            """);
        Assert.Equal(new[] { "$.invariants[1]", "$.invariants[2]", "$.invariants[3]" }, ExtractionPipeline.UncitedClaims(doc.RootElement, 5));
    }

    // ── the workflow reports the coverage ───────────────────────────────

    private static Guid U(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    [Fact]
    public void The_Specify_and_Build_gates_report_how_much_of_the_wave_used_the_context_without_gating()
    {
        var wave = new WorkflowWave(Guid.NewGuid(), 1, "Wave 1", new[] { U(1), U(2), U(3), U(4) });
        var snapshot = new WorkflowSnapshot
        {
            CorpusId = Guid.NewGuid(),
            CorpusName = "Demo",
            HasVersion = true,
            FileCount = 4,
            RoutineCount = 4,
            PatternRunState = "SUCCEEDED",
            ClusterCount = 2,
            DocCounts = new Dictionary<string, int> { ["module"] = 4, ["glossary"] = 10, ["assessment"] = 1 },
            Decision = new WorkflowDecision(Guid.NewGuid(), 1, "java-spring", "canonical", "all", Array.Empty<string>(), true, "", "Admin", T0),
            Plan = new WorkflowPlan(Guid.NewGuid(), "approved", new[] { wave }),
            Units = new[]
            {
                new WorkflowUnit(U(1), "u1", "SIGNED", true, "PASSED", "PASSED", null, null, new UnitContextUse(true, true), new UnitContextUse(true, true, true)),
                new WorkflowUnit(U(2), "u2", "SIGNED", true, "PASSED", "PASSED", null, null, new UnitContextUse(true, false), new UnitContextUse(true, false, false)),
                new WorkflowUnit(U(3), "u3", "SIGNED", false, SpecContext: null),
                new WorkflowUnit(U(4), "u4", "DRAFT", false, SpecContext: new UnitContextUse(false, true)),
            },
        };
        var wf = ProjectWorkflowDeriver.Derive(snapshot);

        Assert.Equal(new WorkflowContextCoverage(4, 2, 2, 2, 2, 1, 1), wf.ContextCoverage);
        var specify = wf.Phases[ProjectWorkflowDeriver.Specify].Gate.Checks.Single(c => c.Label == ProjectWorkflowDeriver.SpecContextLabel);
        Assert.False(specify.Required);
        Assert.Equal("2 of 4 specs drafted with the module page · 2 with glossary terms (background only; claims cite the source)", specify.Detail);
        var build = wf.Phases[ProjectWorkflowDeriver.Build].Gate.Checks.Single(c => c.Label == ProjectWorkflowDeriver.BuildContextLabel);
        Assert.False(build.Required);
        Assert.Equal("2 of 2 packages generated with the module page · 1 with glossary terms · 1 from an approved pattern template", build.Detail);

        // Report only: the same snapshot without any context gives the same gates and next action.
        var bare = ProjectWorkflowDeriver.Derive(snapshot with
        {
            Units = snapshot.Units.Select(u => u with { SpecContext = null, BuildContext = null }).ToList(),
        });
        Assert.Equal(new WorkflowContextCoverage(4, 0, 0, 2, 0, 0, 0), bare.ContextCoverage);
        Assert.Equal(wf.Phases.Select(p => (p.State, p.Gate.Met)), bare.Phases.Select(p => (p.State, p.Gate.Met)));
        Assert.Equal(wf.NextAction.Sentence, bare.NextAction.Sentence);
        Assert.Equal(wf.CurrentPhase, bare.CurrentPhase);

        var noTemplates = ProjectWorkflowDeriver.Derive(snapshot with { Decision = snapshot.Decision! with { UseTemplates = false } });
        Assert.EndsWith("pattern templates not used by the decision",
            noTemplates.Phases[ProjectWorkflowDeriver.Build].Gate.Checks.Single(c => c.Label == ProjectWorkflowDeriver.BuildContextLabel).Detail);
    }

    [Fact]
    public void A_units_context_use_is_read_from_its_recorded_metadata()
    {
        Assert.Null(UnitContextUse.From(null));
        var ctx = Context();
        Assert.Equal(new UnitContextUse(true, true, false), UnitContextUse.From(ProjectContextRules.ToMetadata(ctx, "x")));
        Assert.Equal(new UnitContextUse(false, false, false), UnitContextUse.From(ProjectContextRules.ToMetadata(UnitProjectContext.Empty, "")));
    }

    [Fact]
    public void The_cluster_member_list_is_read_in_both_stored_shapes()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Assert.Equal(new[] { a, b }.ToHashSet(), ProjectContextLoader.ParseIds($$"""[{"subroutineId":"{{a}}","subroutineName":"x","specId":null},{"subroutineId":"{{b}}"}]""").ToHashSet());
        Assert.Equal(new[] { a }.ToHashSet(), ProjectContextLoader.ParseIds($"[\"{a}\"]").ToHashSet());
        Assert.Empty(ProjectContextLoader.ParseIds("not json"));
        Assert.Empty(ProjectContextLoader.ParseIds(null));
    }
}
