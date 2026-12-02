using System.Text.Json;
using Astra.Api.Assembly;
using Astra.Api.Auth;
using Astra.Api.Conversations;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Copilot;

/// <summary>
/// One application from many code units: the per-unit packages that passed their gates are merged into a single
/// project, which is then built and tested once (<see cref="AssemblyService"/>). Deterministic — no model call.
/// </summary>
public sealed partial class CopilotToolRegistry
{
    private void RegisterAssemblyTools()
    {
        _tools.Add(new CopilotTool
        {
            Name = "assemble_module",
            Agent = "migration",
            Mutating = true,
            AllowedPersonas = new[] { Persona.Engineer },
            Description = "Assemble one deployable application from a module's code units: take each unit's latest generated package that compiles (or whose tests pass, with requireTests), merge them into a single project (one build file, one application, shared classes held once, schemas and settings merged, every disagreement reported), then build it and run all its tests together. Select the module by source-path prefix (e.g. 'htdocs/societe/'), a migration wave number, or code unit names; with none, the whole programme. java-spring only so far. Runs in the background and is narrated. Engineer only. Use for 'assemble the societe module', 'build one application for wave 2', 'merge these units into one service'.",
            InputSchema = Obj(
                ("corpusId", Str("Programme id or name. Optional in a programme thread.")),
                ("pathPrefix", Str("Source-path prefix of the module, e.g. htdocs/societe/. Optional.")),
                ("wave", Int("Migration wave number of the latest plan. Optional.")),
                ("units", Arr("Code unit names or ids. Optional.")),
                ("requireTests", Bool("Only include units whose test pack passes (default: units that compile).")),
                ("acceptanceTests", Bool("java-spring and react-python: also write (model calls, cached; the Confirm card states the estimated cost) and run acceptance tests from the requirements pack. Default true; false to assemble without them.")),
                ("name", Str("Name for the application. Optional.")),
                ("targetStack", Str("Target stack; java-spring (default) is the one that can be assembled so far."))),
            Describe = async (input, ctx) =>
            {
                var corpus = await ResolveCorpusAsync(input, ctx);
                var what = Read(input, "pathPrefix") is { Length: > 0 } p ? $"the code units under `{p}`"
                    : ReadInt(input, "wave") is { } w ? $"wave {w}'s code units"
                    : ReadArray(input, "units").Count is var n and > 0 ? $"{n} code unit{(n == 1 ? "" : "s")}"
                    : "every code unit";
                var sentence = $"assemble {what} of {corpus?.Name ?? "this project"} into one application, then build it and run all its tests together";
                var target = Read(input, "targetStack") is { Length: > 0 } t ? t.Trim().ToLowerInvariant() : Acceptance.AcceptanceService.Stack;
                if (corpus is not null && Acceptance.AcceptanceService.Supports(target) && ReadBoolOr(input, "acceptanceTests", true))
                {
                    var requirements = (await Acceptance.AcceptanceService.LoadRequirementsAsync(ctx.Db, corpus.Id, corpus.LatestVersionId, ctx.Ct)).Count;
                    if (requirements > 0)
                    {
                        var svc = ctx.Services.GetRequiredService<Acceptance.AcceptanceService>();
                        sentence += $", and write and run acceptance tests for the requirements it covers ({requirements} in the pack, at most {svc.MaxNewPerRun} new tests, {svc.RequirementsPerCall} per model call; {svc.CostPhrase(requirements)})";
                    }
                }
                return sentence;
            },
            Execute = AssembleModuleAsync,
        });
        _tools.Add(new CopilotTool
        {
            Name = "accept_acceptance_requirement",
            Agent = "validation",
            Mutating = true,
            AllowedPersonas = new[] { Persona.Sme, Persona.Admin },
            Description = "Accept one requirement's acceptance result on an assembled application after review — a test that failed, did not run or could not be written because the behaviour only exists in the legacy UI and is checked another way (e.g. by equivalence). The result reads 'accepted by <who>: <reason>' and counts with the passes, said apart. Needs a reason. SME or Admin. Use for 'accept FR-004 on wave 3 because …'.",
            InputSchema = Obj(
                ("corpusId", Str("Programme id or name. Optional in a programme thread.")),
                ("assemblyId", Str("Assembly id. Optional.")),
                ("wave", Int("Wave number of the approved plan. Optional.")),
                ("reference", Str("The requirement reference, e.g. FR-004.")),
                ("reason", Str("Why it is accepted (at least 20 characters)."))),
            Describe = async (input, ctx) =>
            {
                var (_, assembly, failure) = await AcceptanceTargetAsync(input, ctx);
                return assembly is null ? $"accept a requirement (it will report: {failure?.Summary})"
                    : $"accept requirement {Read(input, "reference") ?? "?"} on {assembly.Name} as {ctx.Actor.DisplayName} — reason: \"{Read(input, "reason") ?? "(none: it will be refused)"}\"";
            },
            Execute = AcceptAcceptanceRequirementAsync,
        });
        _tools.Add(new CopilotTool
        {
            Name = "run_acceptance_tests",
            Agent = "validation",
            Mutating = true,
            AllowedPersonas = new[] { Persona.Engineer },
            Description = "Write (from the project's requirements pack: functional requirements and process flows) and run the acceptance tests of an assembled java-spring (JUnit) or react-python (pytest) application, recording pass / fail / did not compile / not covered per requirement on the assembly (the Verify gate reads it). Tests are cached by their inputs; regenerate=true writes them again. Defaults to the latest such assembly (of the wave, when one is named). Runs in the background and is narrated. Engineer only. Use for 'run the acceptance tests', 'run the acceptance tests for wave 2'. Assembling already runs them.",
            InputSchema = Obj(
                ("corpusId", Str("Programme id or name. Optional in a programme thread.")),
                ("assemblyId", Str("Assembly id. Optional.")),
                ("wave", Int("Wave number of the approved plan. Optional.")),
                ("regenerate", Bool("Write every test again instead of reusing cached ones. Default false."))),
            Describe = async (input, ctx) =>
            {
                var (corpus, assembly, failure) = await AcceptanceTargetAsync(input, ctx);
                if (assembly is null) return $"run the acceptance tests (it will report: {failure?.Summary})";
                var requirements = (await Acceptance.AcceptanceService.LoadRequirementsAsync(ctx.Db, corpus!.Id, assembly.SourceVersionId, ctx.Ct)).Count;
                var svc = ctx.Services.GetRequiredService<Acceptance.AcceptanceService>();
                return $"run the acceptance tests of \"{assembly.Name}\" against {requirements} requirement(s): write the missing tests "
                    + (ReadBool(input, "regenerate") ? "(all of them again) " : "(cached ones are reused) ")
                    + $"with model calls ({svc.RequirementsPerCall} requirements per call, at most {svc.MaxNewPerRun} new tests), then build and run them on the assembled application; "
                    + svc.CostPhrase(requirements);
            },
            Execute = RunAcceptanceTestsAsync,
        });
        _tools.Add(new CopilotTool
        {
            Name = "get_assembly",
            Agent = "migration",
            Description = "An assembled application: which code units it holds, which were left out and why, what is held once, the disagreements found, whether it builds and its tests pass, and each requirement's acceptance test result (passed, failed, did not compile, not run, no test, not covered). Defaults to the programme's latest. Use for 'how did the assembly go', 'show the assembled application', 'show the acceptance results'.",
            InputSchema = Obj(
                ("assemblyId", Str("Assembly id. Optional.")),
                ("corpusId", Str("Programme id or name. Optional in a programme thread."))),
            Execute = GetAssemblyAsync,
        });
    }

    private static async Task<ToolResult> AssembleModuleAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return ToolResult.Failure("corpus.not_found", "Which project? Name it, or ask from its thread.");
        var target = Read(input, "targetStack") is { Length: > 0 } t ? t.Trim().ToLowerInvariant() : "java-spring";
        if (ModuleAssemblers.For(target) is null)
            return ToolResult.Failure("assembly.stack_unsupported", $"Only {string.Join(", ", ModuleAssemblers.Supported)} code can be assembled so far.");

        Guid? waveId = null;
        if (ReadInt(input, "wave") is { } waveNo)
        {
            var plan = await ctx.Db.MigrationPlans.AsNoTracking()
                .Where(p => p.CorpusId == corpus.Id && p.ArchivedAt == null)
                .OrderByDescending(p => p.Status == "approved").ThenByDescending(p => p.CreatedAt)
                .Select(p => (Guid?)p.Id).FirstOrDefaultAsync(ctx.Ct);
            waveId = plan is null ? null : await ctx.Db.MigrationWaves.AsNoTracking()
                .Where(w => w.MigrationPlanId == plan && w.WaveNumber == waveNo).Select(w => (Guid?)w.Id).FirstOrDefaultAsync(ctx.Ct);
            if (waveId is null) return ToolResult.Failure("wave.not_found", $"{corpus.Name} has no wave {waveNo} in its migration plan.");
        }

        var unitIds = new List<Guid>();
        foreach (var u in ReadArray(input, "units"))
        {
            if (Guid.TryParse(u, out var g)) { unitIds.Add(g); continue; }
            var ids = await ctx.Db.Subroutines.AsNoTracking()
                .Where(s => s.Name == u && s.SourceFile!.SourceVersionId == corpus.LatestVersionId).Select(s => s.Id).ToListAsync(ctx.Ct);
            if (ids.Count == 0) return ToolResult.Failure("unit.not_found", $"No code unit named `{u}` in {corpus.Name}.");
            unitIds.AddRange(ids);
        }

        var request = new AssemblyRequest(Read(input, "pathPrefix"), waveId, unitIds.Count > 0 ? unitIds : null, target,
            ReadBool(input, "requireTests"), Read(input, "name"), OverrideReasonOf(input), ReadBoolOr(input, "acceptanceTests", true));
        Persistence.Entities.ModuleAssembly row;
        try
        {
            row = await ctx.Services.GetRequiredService<AssemblyService>()
                .StartAsync(ctx.Db, corpus, request, ctx.Actor.Persona, ctx.Actor.DisplayName, ctx.Ct);
        }
        catch (Astra.Api.Workflow.WorkflowRefusedException refused)
        {
            return WorkflowRefusal(refused.Decision);
        }
        ctx.Services.GetRequiredService<Narrator>().Track(row.Id, ctx.ConversationId, AssemblyService.Agent, "assembly", row.Name, corpus.Id,
            ctx.Actor.Persona.ToString().ToLowerInvariant(), ctx.Actor.DisplayName);
        var props = new
        {
            kind = "assembly",
            corpusId = corpus.Id,
            label = $"Assembling · {row.Name}",
            agent = AssemblyService.Agent,
            state = "RUNNING",
            startedAt = DateTimeOffset.UtcNow,
            links = new[] { new { label = "Status", href = $"/api/v1/assemblies/{row.Id}" } },
        };
        return new ToolResult(true,
            new { runId = row.Id, assemblyId = row.Id, name = row.Name, targetStack = target, status = "started" },
            $"assembling {row.Name}",
            new[] { ToolResult.Artifact("runProgress", row.Id.ToString(), props) },
            row.Id);
    }

    private static bool ReadBoolOr(JsonElement input, string name, bool fallback) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : fallback;

    /// <summary>The assembly the acceptance tests run on: the one named, else the wave's latest, else the project's latest of a stack the tests cover.</summary>
    private static async Task<(Persistence.Entities.Corpus? Corpus, Persistence.Entities.ModuleAssembly? Assembly, ToolResult? Failure)> AcceptanceTargetAsync(
        JsonElement input, ToolContext ctx)
    {
        Persistence.Entities.ModuleAssembly? a = null;
        Persistence.Entities.Corpus? corpus = null;
        if (Read(input, "assemblyId") is { Length: > 0 } s && Guid.TryParse(s, out var id))
        {
            a = await ctx.Db.ModuleAssemblies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ctx.Ct);
            if (a is not null) corpus = await ctx.Db.Corpora.AsNoTracking().FirstOrDefaultAsync(c => c.Id == a.CorpusId, ctx.Ct);
        }
        else
        {
            corpus = await ResolveCorpusAsync(input, ctx);
            if (corpus is null) return (null, null, ToolResult.Failure("corpus.not_found", "Which project? Name it, or ask from its thread."));
            var stacks = Acceptance.AcceptanceService.Stacks.ToList();
            var rows = await ctx.Db.ModuleAssemblies.AsNoTracking()
                .Where(x => x.CorpusId == corpus.Id && stacks.Contains(x.TargetStack))
                .OrderByDescending(x => x.CreatedAt).Take(100).ToListAsync(ctx.Ct);
            if (ReadInt(input, "wave") is { } waveNo)
            {
                var plan = await ctx.Db.MigrationPlans.AsNoTracking()
                    .Where(p => p.CorpusId == corpus.Id && p.ArchivedAt == null)
                    .OrderByDescending(p => p.Status == "approved").ThenByDescending(p => p.CreatedAt)
                    .Select(p => (Guid?)p.Id).FirstOrDefaultAsync(ctx.Ct);
                var waveId = plan is null ? null : await ctx.Db.MigrationWaves.AsNoTracking()
                    .Where(w => w.MigrationPlanId == plan && w.WaveNumber == waveNo).Select(w => (Guid?)w.Id).FirstOrDefaultAsync(ctx.Ct);
                if (waveId is null) return (corpus, null, ToolResult.Failure("wave.not_found", $"{corpus.Name} has no wave {waveNo} in its migration plan."));
                a = rows.FirstOrDefault(x => Astra.Api.Workflow.ProjectWorkflowService.WaveIdOf(x.SelectionJson) == waveId);
                if (a is null) return (corpus, null, ToolResult.Failure("assembly.not_found", $"Wave {waveNo} of {corpus.Name} has no assembled application the acceptance tests cover ({string.Join(" or ", stacks)}) yet — say \"Assemble wave {waveNo}\"."));
            }
            else a = rows.FirstOrDefault();
        }
        return a is null || corpus is null
            ? (corpus, null, ToolResult.Failure("assembly.not_found", "No assembled java-spring or react-python application yet — ask me to assemble a module or a wave first."))
            : (corpus, a, null);
    }

    private static async Task<ToolResult> AcceptAcceptanceRequirementAsync(JsonElement input, ToolContext ctx)
    {
        var (_, assembly, failure) = await AcceptanceTargetAsync(input, ctx);
        if (assembly is null) return failure!;
        var (ok, error, _) = await Endpoints.AssemblyEndpoints.AcceptRequirementAsync(ctx.Db, assembly.Id, Read(input, "reference") ?? "", Read(input, "reason"),
            ctx.Actor, ctx.Services.GetRequiredService<Audit.IAuditLogger>(), null, ctx.Ct);
        return error is { } e ? ToolResult.Failure(e.Code, e.Message) : ToolResult.Success(ok!, $"accepted {Read(input, "reference")} on {assembly.Name}");
    }

    private static async Task<ToolResult> RunAcceptanceTestsAsync(JsonElement input, ToolContext ctx)
    {
        var (corpus, assembly, failure) = await AcceptanceTargetAsync(input, ctx);
        if (assembly is null || corpus is null) return failure!;
        if (Acceptance.AcceptanceService.Refusal(assembly, DateTimeOffset.UtcNow) is { } refusal)
            return ToolResult.Failure(refusal.Code, refusal.Message);
        var requirements = (await Acceptance.AcceptanceService.LoadRequirementsAsync(ctx.Db, corpus.Id, assembly.SourceVersionId, ctx.Ct)).Count;
        if (requirements == 0)
            return ToolResult.Failure("acceptance.no_requirements",
                $"{corpus.Name} has no functional requirements or process flows to test against. Generate the requirements pack first (the documentation run's functional-requirement and process-flow stages).");
        var runId = await ctx.Services.GetRequiredService<Acceptance.AcceptanceService>()
            .StartAsync(ctx.Db, assembly, ReadBool(input, "regenerate"), ctx.Actor.Persona, ctx.Actor.DisplayName, ctx.Ct);
        ctx.Services.GetRequiredService<Narrator>().Track(runId, ctx.ConversationId, Acceptance.AcceptanceService.Agent, "acceptance", assembly.Name, corpus.Id,
            ctx.Actor.Persona.ToString().ToLowerInvariant(), ctx.Actor.DisplayName);
        var props = new
        {
            kind = "acceptance",
            corpusId = corpus.Id,
            label = $"Acceptance tests · {assembly.Name}",
            agent = Acceptance.AcceptanceService.Agent,
            state = "RUNNING",
            startedAt = DateTimeOffset.UtcNow,
            links = new[] { new { label = "Assembly", href = $"/api/v1/assemblies/{assembly.Id}" } },
        };
        return new ToolResult(true,
            new { runId, assemblyId = assembly.Id, name = assembly.Name, requirements, status = "started" },
            $"running the acceptance tests of {assembly.Name}",
            new[] { ToolResult.Artifact("runProgress", runId.ToString(), props) },
            runId);
    }

    private static async Task<ToolResult> GetAssemblyAsync(JsonElement input, ToolContext ctx)
    {
        Persistence.Entities.ModuleAssembly? a = null;
        if (Read(input, "assemblyId") is { Length: > 0 } s && Guid.TryParse(s, out var id))
            a = await ctx.Db.ModuleAssemblies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ctx.Ct);
        else
        {
            var corpus = await ResolveCorpusAsync(input, ctx);
            if (corpus is not null)
                a = await ctx.Db.ModuleAssemblies.AsNoTracking().Where(x => x.CorpusId == corpus.Id)
                    .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(ctx.Ct);
        }
        if (a is null) return ToolResult.Failure("assembly.not_found", "No assembled application yet — ask me to assemble a module first.");
        return new ToolResult(true, AssemblyService.ModelShape(a), $"{a.Name}: {a.Summary}",
            new[] { AssemblyArtifact(a) });
    }

    /// <summary>The <c>assembly</c> card: what went in, what was left out and why, what is shared, what disagrees, how the build went.</summary>
    public static ArtifactDto AssemblyArtifact(Persistence.Entities.ModuleAssembly a) =>
        ToolResult.Artifact("assembly", a.Id.ToString(), AssemblyService.Shape(a));
}
