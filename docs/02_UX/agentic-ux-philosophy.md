# Astra — the agentic UX philosophy

*How the product is meant to feel, why, and the rules that keep every screen honest to it.
This is the reference; `CLAUDE.md` at the repo root carries the short version every session loads.*

## The one-sentence model

**You talk to a team of agents, and they talk back.** Every programme is a conversation; every action is an
intent expressed in natural language (typed, or a chip phrased as one); every run narrates itself in plain
language; every result arrives as an agent message with a rich card attached. Pages are not the navigation
model — they are *artifact views* the agents open for you.

The product before this model was a workflow app: steppers, "Extract → Review → Sign → Generate" buttons,
admin tables, JSON-shaped claim cards. It was correct and it was not demoable. Nothing about the underlying
pipelines changed; what changed is that the *conversation is the primary surface* and the pipelines became
the hands of named agents.

## The named agents

| Agent | Speaks for | Code |
|---|---|---|
| **Astra** (orchestrator) | routes intents, keeps the thread honest | `Copilot/CopilotOrchestrator.cs` |
| Discovery | parse, survey, cluster patterns | `Llm/PatternAnalysis/*`, `IngestPipeline` |
| Spec | draft and review behavioural specs | `Llm/ExtractionPipeline.cs`, `Specs/SpecReviewService.cs` |
| Migration | generate target code from signed specs | `Llm/ScaffoldPipeline.cs` |
| Validation | compile, test-pack, equivalence, falsifying | `Validation/*` |
| Planning | dependency graph → waves | `Llm/Dependency/*` |
| Architecture | assessment, blueprint, consolidation | `Assessment/AssessmentService.cs` (blueprint: WS3) |
| Data | schemas, CRUD matrix, target model | WS4 |
| Release | commit, cutover, sign-offs | commit endpoints (cutover: later) |
| Programme | cross-programme status, cost, telemetry | `/api/v1/copilot/overview`, `/agents` |

Humans keep the gates: **Spec sign-off**, **Archetype approval**, **Commit gate**, and (WS3) **Blueprint
sign-off** and **Cutover sign-off**. Agents never cross a gate on their own.

## Ten rules (apply to every screen, every card, every message)

1. **Natural language everywhere.** The primary way to do anything is to say it. Buttons that remain
   inside artifact views are the *same* actions, never different ones, and their labels are stable.
2. **Every fact comes from a tool.** The orchestrator never asserts a status, count, claim or run result it
   did not read from a tool in the same turn. Tool calls stay on the message as **Sources** chips; tool
   cards become the message's **artifacts**. If a tool fails, the reply says so and proposes the next step.
3. **State-changing actions pause for confirmation.** A mutating tool (survey, extract, route, review,
   sign, generate, gate, docs, plan, assessment) never runs on a first pass. The turn stops on a
   **Confirm / Not now** card that names the tool and its input. Persona rules are enforced server-side
   (Engineer: extract/route/generate/gates · SME: review/sign · Admin: survey/docs/plan/assessment ·
   Observer: read-only); the UI only *hides* what a persona cannot do.
4. **Agents narrate.** Long runs post into the thread themselves (the `Narrator` follows the
   `RunEventBus`): stage boundaries, a halfway line with a real figure, and a final summary with the right
   card and 2–4 **suggestion chips phrased as the next thing the user would type**. Nobody polls a page.
5. **Results are explained, then shown.** A cluster grid, a gate report, a wave plan, a CRUD matrix — each
   is introduced in one or two plain sentences with the numbers, then rendered as a card. Cards open in the
   artifact pane; "Open full view" leads to the page.
6. **Plain language in the content, not just the chrome.** A claim is "This routine frees `Conn` twice if
   `Open` throws — lines 120–134", with Accept / Reject-because / Edit-to / Why? inline. The structured
   claim stays underneath as the record.
7. **Honesty over polish.** Failures are reported with the provider's reason. Estimates show their
   drivers. Anything not measured says "not measured". A narration must be reproducible from the run row.
8. **One accent.** Dark-first Artizent palette; `#FFDD00` (volt) is the *only* accent and it means exactly
   three things: *an agent is working*, *the primary action*, *focus*. Status uses its own four colours.
   Persona colours are fixed (Engineer volt, SME sand-200, Observer sand-400, Admin status-warn).
9. **Motion tells the truth.** Motion signals live work (the volt pulsing ring, the run card ticking) and
   arrival (a message entering) — nothing decorative. `prefers-reduced-motion` collapses it all.
10. **Nothing breaks what exists.** Routes stay, `data-testid`s stay, demo-spec button labels stay
    verbatim inside artifact views. New surfaces add test ids; they do not rename old ones.

**Words.** What the parser reads out of a file — a PHP page or method, a VBA macro, a COBOL paragraph, a Fortran
subroutine — is a **code unit** on every screen and in every message, with its own kind shown beside the name
(`lib/unitKind.ts`). "Routine"/"subroutine" survive only where renaming would break something: routes
(`/subroutines`), test ids, API fields, tool names, artifact kind keys and the spec schema. The agents understand all
three words.

## The surfaces (three, not thirty)

- **Workspace** (`/`, `/w/:conversationId`): left rail — *Ask Astra*, programme threads, the agents (live),
  then the old views; centre — the thread (`ProgrammeThread`: agent/user bubbles, working row, cards,
  Sources chips, suggestion chips, confirmation card, composer); right — the **artifact pane** showing the
  card the last message opened. **Mission Control** is the global thread's first screen (cross-programme
  funnel, per-programme rows, telemetry).
- **Artifact views** = the pages, restyled to the tokens and reached from cards. A page may embed a thread
  (`ThreadPanel`) — Spec review does — but it never replaces the conversation. Every other artifact view gets
  the **agent dock** (`src/agentdock/`): a top-bar toggle that opens that page's agent beside it, in the
  programme's own thread (the same one the Workspace shows, so history and confirm steps carry over). Wide
  screens dock it (choice remembered); narrow screens overlay it (starts closed, Esc closes).
- **⌘K** is natural language first: type anything → routed to Astra in the current context; programmes,
  navigation and theme are the fallbacks.

## The card registry (`src/workspace/artifacts/`)

`funnel · runProgress · routineList · clusterGrid · specSummary · programmeList · routine · gateResults ·
scaffoldTree · planWaves · flowBoard · assessment · docSection · workRun · reviewQueue · assembly · qualityReport · qualityRollup · qualityTriage · workflow · closingReport · text`. A card renders from `{kind, refId, props}` in the
message's `artifacts`; the same component powers the card size, the pane size, and (where one exists) the
page. Props contracts live in `ArtifactBuilders.cs`; the frontend must be defensive (`props.items ?? []`).
`workRun` (many agents across many routines) and `reviewQueue` (specs waiting for an SME) keep themselves current
from the API; see `docs/05_Runtime/parallel-agent-runs.md`.
`assembly` is one application built from a module's code units (`assemble_module`, or *One application* on the project
page): which units went in, which were left out and why, what is held once, where units disagreed, and whether the
merged project builds and its tests pass together. The merge is deterministic (`Assembly/`, one assembler per target
stack — java-spring so far); the card follows `GET /api/v1/assemblies/{id}` while it runs.
`qualityReport` ("quality report for X", tool `get_quality_report`) is the proof of what was checked on a routine's code:
each gate, each check with its tool and version (including checks that did not run or do not apply), findings, libraries,
tests and the verdict, built only from gate runs on the current version of the code (`Validation/Quality/QualityReport.cs`);
it downloads as PDF (`GET /api/v1/scaffolds/{id}/quality-report.pdf`). `qualityRollup` is the programme view
(`GET /api/v1/corpora/{id}/quality-report[?format=pdf]`).
`qualityTriage` ("explain the quality findings for X", tool `explain_quality_findings`) is the triage agent's plain-language
reading of the latest quality run: per finding what it means, what could go wrong, and a recommendation (fix / could
accept the risk / likely a false positive). It is advisory. A person decides: "accept the risk of RULE in file for `X`
because …" (tool `accept_quality_risk`, SME or Admin only, reason required, never on an AI finding) or *Accept the risk…*
on the validation report. An accepted finding stops counting from the next quality run; the quality report shows who
accepted it, when and why; a decision is revoked, never deleted (`Validation/Quality/QualityDecisions.cs`).

`closingReport` ("generate the closing report" / "show the closing report", tools `generate_closing_report` and
`get_closing_report`) is the project's stored closing report: complete or interim, current or out of date, results and
waves (unmeasured items say "not measured"), what is not done, the cost statement and the downloads
(`docs/05_Runtime/guided-workflow.md`).

## Citations and evidence (`src/evidence/`)

Whatever a statement rests on is **evidence**: a *chunk* of a file in one source version — a routine's lines,
a window of a script, later a ticket or a transcript turn — with a short id that says what it is
(`SRC-…` code, `SQL-…`, `TKT-…`, `TRN-…`; eight hex digits of a hash of file path + locator, so the same piece
of evidence has the same id on every rebuild and in every environment). The API is
`/api/v1/corpora/:id/evidence` (browse), `/evidence/:shortId` (one, with the surrounding lines) and
`/evidence/resolve` (many ids at once). Rules for any surface that cites:

- Render a citation with `CitationChip` (or `CitationList` for everything one statement cites: the chips plus
  *All n sources*, which opens the **stacked view** — the sources side by side). Never a bare id, never a
  link to a file. A citation that does not resolve in the current version is shown as unresolved, not hidden.
- One panel for the whole app: `EvidenceProvider` (mounted once in `App.tsx`) owns the drawer; open it with
  `useEvidence().open({corpusId, ids, focus})`. It floats over the page, Esc closes it and returns focus.
- Source is shown with `EvidenceCode` — highlight.js from the bundle, never Monaco (Monaco loads from a CDN and
  breaks offline). A kind with a richer view registers it in `EVIDENCE_VIEWS` (`src/evidence/views/`); nothing
  else changes. Today: a **transcript** opens as the cited turn between the turns around it, with a player that
  starts at the cited moment and stops where the turn ends (no recording linked → it says so, no dead player); a
  **ticket** as a record (number, priority, state, every column; its row in the file is one click away); a
  **setting** as name and value (a secret-looking value is never kept in the evidence, is hidden in the file lines
  shown around it, and the card says so); a
  **document** section under its headings. Everything else gets the numbered source with the cited lines marked.
- What each kind is cut into, and how a piece is located (`Evidence/Adapters/`, one pure adapter per kind): code
  routines `L120-168`; settings `json:$.Ofac.TimeoutSeconds`; tickets `row:INC-T-0412`; transcript turns
  `t=00:14:32-00:15:40`; document sections `h=Restart`; XML elements `xpath:/JOBP/Tasks/Task[3]`. A file an adapter
  cannot read is kept as line windows with a sentence saying why — never refused, never silently dropped. A
  recording has no chunks of its own: it is cited through the transcript it plays with (same name, or linked by
  hand on the Sources card).
- A link can open evidence on arrival: `/corpora/:id/evidence?open=ID,ID`.
- Agent tools to search and open evidence ship with the deliverables work (`search_evidence`); until then the
  evidence page is reached from the project's Sources card.

## Design system v2 (tokens are the only vocabulary)

`src/theme/palette.json` is the single source → generated RGB-triplet CSS variables (`theme.css`) → Tailwind
names. Surfaces `canvas / raised / sunken / codebg`; lines `line-subtle / line / line-strong`; ink
`ink-primary / secondary / tertiary`; accent `volt` (+ `volt-ink` on light, `on-volt` for text on volt);
`sand-100…500`; `status-ok / warn / fail / info`; `persona-*`; `wave-1…5`. Fonts self-hosted (Inter Variable,
JetBrains Mono). Never `bg-white`, `slate-*`, `indigo-*`, hex literals in components. Charts, cytoscape,
Mermaid and Monaco take their colours from `themeHex()` / `chartTheme()` and follow the theme toggle.

## How to extend it (the recipe)

- **New capability → a tool, not a page.** Add a `CopilotTool` to `CopilotToolRegistry` that calls the
  existing service directly, declares `AllowedPersonas` and `Mutating`, gives a `Describe` sentence for the
  confirmation card, and returns a compact `ModelPayload` plus an artifact. Then, if the result deserves
  it, a card kind; then, if the card deserves it, a page.
- **New long run → narrate it.** Publish `stage / progress / state / item` on the `RunEventBus` under a run
  id, `Narrator.Track(...)` it with the agent that owns it, and add its terminal summary + chips to
  `Narrator.OnTerminalAsync`.
- **New page → an artifact view.** Tokens only, compact header, a thread panel if the page is a place where
  decisions are made, stable test ids, "Open full view" from its card. A page that shows programme data gets
  its agent for free by adding one row to `DOCK_META` in `src/agentdock/dockMeta.ts` (route pattern, agent,
  starters as intents); a page that embeds its own thread is left out of the table.
- **Golden demo is typed, not clicked.** Anything added should be demonstrable as a sentence in a thread.
