# Astra RE Harness — working rules for Claude sessions

Astra is Artizent's agentic legacy-modernization platform: React + Vite + Tailwind frontend (`app/frontend`),
.NET 10 minimal API (`app/api`), Postgres, Anthropic Claude, language parser sidecars (`app/parser-sidecar` and
per-language validation sidecars), deployed to Azure App Service. Branch of record: `phase-8.0.e-strategy-plugins`.

## The product model (read before touching any UI or agent code)

**You talk to a team of agents, and they talk back.** The conversation is the primary surface; pages are
artifact views the agents open. Full philosophy, agents, surfaces, card registry and extension recipe:
**`docs/02_UX/agentic-ux-philosophy.md`** — read it before UI work. The non-negotiables:

1. Natural language is the primary way to do anything; buttons inside artifact views are the *same* actions.
2. Every fact the orchestrator states comes from a tool call in the same turn; tool calls stay on the message
   as Sources, tool cards become artifacts. Failures are reported with the provider's reason, never hidden.
3. State-changing tools pause on a Confirm / Not now card; persona rules are enforced server-side.
4. Long runs narrate themselves into the thread (stage, halfway figure, final summary + suggestion chips).
5. Results are explained in one or two plain sentences, then shown as a card.
6. Dark-first Artizent tokens only (`src/theme/palette.json`); `#FFDD00` volt is the single accent and means
   *agent working / primary action / focus*. No `bg-white`, `slate-*`, hex literals in components.
7. Routes, `data-testid`s and demo-spec button labels are stable. New surfaces add ids; they never rename.

New capability → a tool in `Copilot/CopilotToolRegistry.cs` (persona, mutating, describe, payload, artifact)
→ maybe a card in `src/workspace/artifacts/` → maybe a page. New long run → publish on `RunEventBus` and
`Narrator.Track` it. Anything new must be demonstrable as a sentence typed into a thread.

## Engineering conventions

- **Schema**: no EF migrations. Startup applies additive raw SQL (`CREATE/ALTER … IF NOT EXISTS`) in
  `Program.cs`; a fresh database builds its schema from the model. Mirror every new column in `AppDbContext`.
- **Anthropic calls** are built only with `AnthropicHttp.BuildMessagesRequest` / `AnthropicRoute.Prepare`, which pick the
  route set in Platform → LLM: `direct` (Anthropic API key) or `foundry` (Claude in Azure AI Foundry, managed identity,
  model ids mapped to deployments); a test fails if anything else sets `x-api-key`. They go through
  `Llm/AnthropicHttp.SendWithRetryAsync` + `AnthropicRateLimiter`, record an
  `LlmCall` row priced by `ModelPricing.Estimate`, cache the system block, and use forced tool-use for
  structured output. Sonnet for anything signable and for the orchestrator; Haiku for survey digests and
  narration-scale calls.
- **Ingest is a narrated background run** (`Ingest/IngestRunService`): every ingest/re-sync route hands the
  files to the run service, which runs `IngestPipeline` detached on the app-lifetime token and publishes
  stages/progress on the `RunEventBus` for the Discovery agent to narrate. The route answers with the finished
  result when the run ends within 60 s (the shape every caller always got) and with `202 {runId, corpusId,
  statusUrl}` otherwise; `GET /api/v1/ingest/runs/{runId}` carries the same result once done and the frontend's
  `awaitIngestRun` polls it. Never make a route wait on a long pipeline: App Service cuts requests at 230 s.
- **Evidence and the entity graph** (WS7): every artefact file is cut into citable chunks by a pure adapter per kind
  (`Evidence/Adapters/`), and SQL, job, package and config adapters also state *facts* (entities and links, each
  pointing at its chunk) stored per file in `file_facts`; the graph (`graph_entities`/`graph_links`) is the
  deterministic merge of those facts, rebuilt after any attach/replace/remove/re-sync, never patched. C# code is read
  with Roslyn (syntax only, the whole version at once, `Evidence/Code/`) for the settings a class reads, the web
  endpoints and queues it uses and the SQL it names; a fact points at lines and is shown by the routine containing them
  (or a chunk of just those lines). `LinkingRules` then joins files deterministically (setting ↔ address ↔ endpoint;
  tickets/transcripts/documents that name a thing are listed on it as `mentions`, kept apart from structured
  evidence) and `/inventory` counts what was found beside `expectedCounts` and names the gaps. Deliverables are
  written as **statements** (`statements/v1`, `Knowledge/`): each cites evidence and fills a slot, a pure
  `GroundingGate` drops what is uncited, cites nothing real, uses a name the evidence lacks, or is not said by its
  evidence (a separate small model checks that; the writer never grades itself) and gives the rest a status by rule
  (Supported / Unverified / Conflict). Packs (`Llm/Packs/<id>/pack.json`) are data — deliverables, weights, slots,
  credit rules — and `Completeness` scores approved slots as pure arithmetic. Every knowledge model call goes through
  `IDocWriter` at temperature 0 with a replay key (no `HttpClient` under `Knowledge/`, enforced by a test).
  Rules and formats: **`docs/03_Evidence/statements-and-grounding.md`**. Office documents with
  macros (`.xlsm`, `.xls`, `.docm` …) are read statically (`Office/`; `.xls` by `LegacyWorkbook`, BIFF8): at intake their
  VBA becomes source files under the document (`Book.xlsm/Module1.bas`), and a spreadsheet is also attached as the
  `workbook` kind (sheets, named inputs, input rules, formulas, controls → the macros they run, UserForm controls with
  their labels). A routine from such a document is extracted with its own prompt and the workbook's view of it
  (`Llm/Prompts/vb6/office-vba`, `Office/OfficeHostContext`). Anything that
  cites uses `CitationChip`; secrets never enter a chunk or a fact. Formats, locators and how to add an adapter:
  **`docs/03_Evidence/artefact-adapters.md`**. jsonb does not keep object key order — store anything order-sensitive
  as an array.
- **Target stacks**: `.NET 10` (`dotnet10`, and the `dotnet10-*` variants for C#/VB6/VB.NET) is the default
  target for every .NET-bound source language; `dotnet8` stays selectable for estates on the older LTS,
  `java-spring` is the default for COBOL/UniBasic/ABL/Java/PHP — one table, `Llm/TargetStacks`, which the
  assessment also reads. **Extraction is target-aware**: a spec is written with the extract prompt of the project's
  target (`targetStack` in project settings) or else the language's default, falling back to `dotnet10`; the
  extract stream names the prompt in `provider_info`. Code generation defaults the same way
  (`ScaffoldEndpoints.PreferredStack(candidates, projectTarget, language)`, shared by the copilot and wave runs), and
  the target is set on Project settings or by a sentence ("migrate this project to Java Spring" → `set_target_stack`).
  A language can add a scaffold mapping note, `Prompts/<source>/scaffold-mapping.<family>.md`, appended to the shared
  scaffold prompt (PHP → java-spring has one). **`java-spring/spring-rest-service`** is the production archetype for
  web routines (real Spring Boot 3.2: `@RestController` keeping each `http_contracts` status and body, `JdbcTemplate`
  repository with bound values, MockMvc + `@JdbcTest`/H2 tests); its starters must be in the maven sidecar's
  `warmup-spring/pom.xml`, which a unit test checks. Prompts live under
  `Llm/Prompts/<source>/<target>/`, scaffold prompts under `Llm/Prompts/common/<family>/` (every `dotnet10-*`
  variant shares `common/dotnet10`; see `AnthropicScaffoldProvider.ScaffoldPromptFamily`), archetypes under
  `Llm/Archetypes/<target>/<id>/` with `net10.0` csproj files. Adding a target = prompt + archetype + entry in
  `ScaffoldEndpoints.PreferredStack` / `Llm/TargetStacks` (default + known names) / frontend `targetStacks.ts`. The API
  image carries the .NET 10 and .NET 8 SDKs so the compile gate can build either. **`react-python`** (FastAPI back end +
  React/Vite/TypeScript front end, archetype `react-python/canonical-form-calculation`, prompt
  `common/react-python`) is the target for form-driven calculations such as workbook macros: its gates run in-process
  like the Angular stacks' — `Validation/PythonRunner` (a venv per run, `pip install`, import every module / pytest)
  plus `npm install` + build / jest — so the API image carries python3-venv and pip; the test pack is a pytest file
  (`TestPackGenerator`). It is not a default for any language. The API itself runs on
  .NET 10 (`DOTNET_VERSION` in `app/api/Dockerfile`, EF Core 10, Npgsql 10); the worker (`app/worker`) is still
  on .NET 8 and moves separately.
- **Two conversion modes** (WS3). The canonical path substitutes one routine into an archetype package. The
  **faithful 1:1 mode** is the target stack `dotnet10-faithful` (`Llm/FaithfulConversion.cs`): the routine's
  whole source unit becomes one C# file with the same types, names, order and call graph; the unit's signed
  specs are guardrails and are cited with `[SpecClaim]`, every member cites its source lines with
  `[SourceRoutine]`, foreign types are stubbed under `src/Stubs/` with a TODO. The single archetype
  (`Archetypes/dotnet10-faithful/faithful-delphi-unit`) is language-neutral — only the build shell plus a
  C#-shape exemplar (`src/Unit.cs`, never shipped) — and lists every source language in
  `compatibleSchemas`; what actually differs per language is the prompt, one file per source at
  `Prompts/<source>/dotnet10-faithful/faithful-transform.v1.md`, answered through a forced tool call.
  Covered so far: delphi, cpp, fortran-f77 (each verified locally end to end — signed spec → faithful
  package → COMPILE + TEST_PACK gates green — and delphi additionally on Azure with the real provider through
  several regenerate-with-fix rounds). Adding a language = write its prompt (mapping-table asset via
  `FaithfulConversion.MappingAssetFileName`, or none — see the fortran/php case) + add it to the archetype's
  `compatibleSchemas` + a case in `FaithfulConversionTests`; no other plumbing changes. Not yet done: php,
  vb6, vbnet, csharp, cobol (cobol/unibasic/openedge/java default to java-spring, not .NET, so "faithful to
  .NET 10" does not apply to them without first deciding a Java-target faithful mode — out of scope so far).
  Typed as "Convert `X` 1:1 to .NET 10"; the mock brain routes 1:1 / faithful / like-for-like to it.
  **Module assembly** (`Assembly/DotnetFaithfulAssembler` + `AssemblyService`) merges several units' 1:1 packages into
  one app: a stub of a converted unit is dropped (members only it declares are carried over), stubs merge per type and
  overload with a name-clash guard, then up to 3 **reconcile** rounds ask the model (prompt
  `common/dotnet10-faithful/assembly-reconcile`, small line-range edits, a round that does not lower the error count
  is undone) to adapt call sites to the real conversions. Proven on the VB6 Conflict Matrix slice (4 units → builds,
  86 pass / 15 skipped / 0 fail). **Clean Architecture** (`dotnet10-clean`, `Llm/CleanArchitecture/`, optional
  checkbox after a green 1:1 package) rewrites each part of the unit's class as a facade plus Domain / Application /
  Infrastructure files, repairs compile errors (a round that does not help is undone), and puts any part that still
  fails back to 1:1; the same claim tests must pass. Works on small classes (Menu.bas, ConflictMatrix.cls 4/4 parts);
  a class split into many parts that share fields (a 6-part form, ScheduleMod) falls back wholly to 1:1, because each
  part is restructured by its own call. Long model answers stream (`Llm/AnthropicStream`). VB6 packages run their tests
  serially (module state is static).
- **Mock providers must keep working** (`Llm:Provider=mock`, mock survey, mock copilot brain, mock doc
  writer) — that is how the UI loop is verified locally and in e2e.
- **Build/verify**: no local .NET SDK — Docker `mcr.microsoft.com/dotnet/sdk:10.0` for `dotnet build` / `dotnet test`
  (`app/api/tests/Astra.Api.Tests`); frontend `npx tsc -b && npx vite build`. Parser sidecar tests run inside
  its image (`astra-re-harness-parser-sidecar`, pytest). Local stack: see `.claude/launch.json`
  (`frontend-localapi`) and the compose file; run only `postgres minio minio-bootstrap parser-sidecar` via
  compose and the API from the `runtime` image (the compose `api` dev target does not boot on a Windows bind
  mount). MinIO images live on `quay.io/minio/…`.
- **Commits**: only verified work (build + tests + local run), one increment per commit with a message that
  says what changed and why. Push right after committing on this branch — the user deploys from GitHub the
  moment a commit is reported. Never push or deploy something half-verified.
- **Deploy** (user runs it in Azure Cloud Shell): every block must start with
  `az account set --subscription "Microsoft Azure Sponsorship"`, then `cd ~`, `rm -rf ~/astra`, a fresh clone,
  `git checkout <branch>`, then `az acr build … --target runtime ./api` / `./frontend` (with
  `--build-arg VITE_API_BASE_URL="https://astra-api.azurewebsites.net"`) and `az webapp restart` for each app
  that changed. State the origin tip in the same message. **Every build passes
  `--build-arg BUILD_SHA=$(git rev-parse --short HEAD)`**: the API reports it as `build` on `/health` and
  `/health/ready`, the frontend stamps it on `<html data-build>` (and the bundle contains the literal sha), so
  "is commit X deployed?" is answered by one GET, never by guessing from behaviour.
  **The parser sidecar the API uses is an Azure Container App** (`Parser__GrpcEndpoint` points at
  `parser-sidecar.<env>.centralus.azurecontainerapps.io`), not the App Service `astra-parser-sidecar`, which
  cannot pass App Service's warm-up probe on a gRPC-only port and serves nothing. Deploy it with
  `az acr build --registry astraharnessacr --image parser-sidecar:<sha> ./parser-sidecar` then
  `az containerapp update -g <rg> -n parser-sidecar --image astraharnessacr.azurecr.io/parser-sidecar:<sha>
  --revision-suffix v<sha>` (find rg/name with `az containerapp list`). Bump `parser_sidecar/__init__.py`
  `__version__` with every sidecar change; `GET /health/ready` on the API reports `astra-parser <version>` and is
  the only external proof the deploy landed (direct gRPC to the sidecar from outside times out).
  **The PHP sidecar** (`app/php-sidecar`, PHP → Java EQUIVALENCE, `docs/05_Runtime/php-equivalence.md`) is a Container
  App `php-sidecar` in the same environment, deployed the same way (image `php-sidecar:<sha>`, port 51060, HTTPS
  ingress); it runs code, so it requires `PHP_SIDECAR_TOKEN` and the API sends `Validation__PhpToken` with
  `Validation__PhpEndpoint`. `GET /health` on it reports its version and PHP's.
- **Production caution**: Compile / Test-pack validation runs execute in-process on the live API container;
  weigh before triggering them for testing. Never perform permanent deletions.
- **Persona model**: Engineer extracts/routes/generates/runs gates; SME reviews and signs; Admin surveys,
  generates docs and plans, runs assessments, manages the LLM key (Platform → LLM); Observer reads.
