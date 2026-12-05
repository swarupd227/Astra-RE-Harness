using System.Text.Json;
using Astra.Api.Artefacts;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Llm.CleanArchitecture;

namespace Astra.Api.Copilot;

/// <summary>
/// Clean Architecture as sentences: "turn on clean architecture for this project" (the same switch the Project settings
/// page has) and "restructure `ScheduleMod` into clean architecture" (the stage for one unit's green 1:1 package).
/// </summary>
public sealed partial class CopilotToolRegistry
{
    private void RegisterCleanArchitectureTools()
    {
        _tools.Add(new CopilotTool
        {
            Name = "set_clean_architecture",
            Agent = "planning",
            Mutating = true,
            AllowedPersonas = Drafters,
            Description = "Turn the project's Clean Architecture option on or off. When on, every 1:1 (dotnet10-faithful) code unit whose compile and claim tests pass is also restructured into Domain / Application / Infrastructure layers, checked by the same tests, with the 1:1 code kept as the reference. Use for 'turn on clean architecture', 'use clean architecture for this project', 'stop the clean architecture step'. Engineer or Admin.",
            InputSchema = Obj(
                ("corpusId", Str("Programme id or name. Optional in a programme thread.")),
                ("enabled", Bool("true to turn it on, false to turn it off."))),
            Describe = async (input, ctx) =>
            {
                var name = (await ResolveCorpusAsync(input, ctx))?.Name ?? "this project";
                return ReadBoolOr(input, "enabled", true) ? $"turn on Clean Architecture for {name}" : $"turn off Clean Architecture for {name}";
            },
            Execute = SetCleanArchitectureAsync,
        });

        _tools.Add(new CopilotTool
        {
            Name = "restructure_clean_architecture",
            Agent = CleanArchitectureService.Agent,
            Mutating = true,
            AllowedPersonas = new[] { Persona.Engineer },
            Description = "Restructure one code unit's green 1:1 (dotnet10-faithful) package into a clean architecture: Domain, Application and Infrastructure layers behind a facade with the same public surface, so the same claim tests check it. The layered package is a separate package; the 1:1 code stays as the reference; parts that cannot be layered without breaking stay 1:1. Runs in the background and narrates. Use for 'restructure X into clean architecture', 'make X clean architecture', 'layer X'. Engineer only.",
            InputSchema = Obj(
                ("scaffoldId", Str("The 1:1 package id, if known.")),
                ("subroutineId", Str("Routine id or exact name (any routine of the unit)."))),
            Describe = async (input, ctx) =>
                $"restructure `{(await ResolveScaffoldAsync(input, ctx))?.Spec?.Subroutine?.Name ?? "the code unit"}` into a clean architecture (the 1:1 code is kept)",
            Execute = RestructureCleanArchitectureAsync,
        });
    }

    private static async Task<ToolResult> SetCleanArchitectureAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return NoCorpus(input);
        var enabled = ReadBoolOr(input, "enabled", true);
        var tracked = await ctx.Db.Corpora.FindAsync(new object[] { corpus.Id }, ctx.Ct);
        if (tracked is null) return NoCorpus(input);
        var before = ProjectSettings.Parse(tracked.SettingsJson);
        tracked.SettingsJson = (before with { CleanArchitecture = enabled }).ToJson();
        await ctx.Db.SaveChangesAsync(ctx.Ct);
        await ctx.Services.GetRequiredService<IAuditLogger>().LogAsync(
            "corpus.settings.updated", "corpus", corpus.Id, ctx.Actor,
            new { cleanArchitecture = enabled, previous = before.CleanArchitecture, via = "copilot" }, ct: ctx.Ct);
        return ToolResult.Success(new { corpusId = corpus.Id, corpusName = corpus.Name, cleanArchitecture = enabled },
            enabled
                ? $"Clean Architecture is on for {corpus.Name}: each 1:1 code unit that passes its compile and claim tests is restructured into Domain / Application / Infrastructure next, checked by the same tests."
                : $"Clean Architecture is off for {corpus.Name}: green 1:1 code units are not restructured.");
    }

    private static async Task<ToolResult> RestructureCleanArchitectureAsync(JsonElement input, ToolContext ctx)
    {
        var scaffold = await ResolveScaffoldAsync(input, ctx);
        if (scaffold is null) return ToolResult.Failure("scaffold.not_found", "I could not find generated code for that routine.");
        var started = await Endpoints.CleanArchitectureTrigger.StartAsync(ctx.Db, ctx.Services.GetRequiredService<CleanArchitectureService>(),
            ctx.Services.GetRequiredService<Narrator>(), ctx.Services.GetRequiredService<Conversations.ConversationService>(),
            scaffold.Id, ctx.Actor.Persona, ctx.Actor.DisplayName, ctx.Ct);
        if (started.Error is { } e) return ToolResult.Failure(e.Code, e.Message);
        var name = scaffold.Spec?.Subroutine?.Name ?? "the code unit";
        var props = new
        {
            kind = "gate",
            corpusId = ctx.CorpusId,
            label = $"Clean architecture · {name}",
            agent = CleanArchitectureService.Agent,
            state = "RUNNING",
            startedAt = DateTimeOffset.UtcNow,
            links = new[] { new { label = "Open the 1:1 package", href = $"/scaffolds/{scaffold.Id}/validation" } },
        };
        return new ToolResult(true, new { runId = started.RunId, sourceScaffoldId = scaffold.Id, name, status = "started" },
            $"restructuring {name} into a clean architecture",
            new[] { ToolResult.Artifact("runProgress", started.RunId.ToString(), props) }, started.RunId);
    }
}
