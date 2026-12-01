# The guided project workflow

*W1 derived and showed the workflow and logged out-of-order steps. W2 added the Admin's decision record, the plan and
template approval gate, deferring code units, and switched the guard on — per project, with an audited Admin override.
W3 runs the waves in order (the next wave unlocks only when the current one passes Verify), limits the waves to the
decision's scope, adds equivalence review records and the Admin's standing override, and has the programme agent narrate
every workflow change into the project's thread with the next step as a chip. W4 puts what Understand and Plan produced
to work: the module page and the glossary go into the spec and code prompts as background, approved pattern templates
are picked automatically for code generation, and Specify / Build report how much of the wave used them. W5 makes Verify
measure the wave: acceptance tests written from the requirements pack run on the assembled application, and equivalence
must have run for every code unit that has a check ("Verify the wave"). W6 closes the project: the platform generates
the closing report from its own records, and Close is met while a report of the current data exists and every wave is
verified.*

A project moves through eight phases; waves of the approved migration plan loop through 4–6, and the next wave opens
only once the previous one has passed Verify.

| # | Phase | Gate before the next phase |
|---|---|---|
| 0 | Intake | parsing has finished; counts are shown beside the expectations |
| 1 | Understand | patterns found; module docs and a glossary exist (draft is fine); the requirements pack is shown, not gating |
| 2 | Assess & decide | an assessment exists **and an Admin has recorded the decision** (target stack, mode, scope, pattern templates) |
| 3 | Plan | a migration plan is approved; when the decision uses pattern templates, each pattern with more than one member has an approved template (see below) |
| 4 | Specify (per wave) | every code unit in the wave is signed, **or deferred with a reason** |
| 5 | Build (per wave) | at least the project's threshold (default 90%) of the wave passes compile and the test pack (deferred units that have no code are left out of the count) |
| 6 | Verify (per wave) | the wave's assembled application builds and passes the threshold of its tests together; acceptance tests pass for the threshold of the requirements it covers (not covered = reported, not blocking); every code unit with an equivalence check has a run; every equivalence difference is reviewed as an accepted deviation (none unreviewed, none "must fix") |
| 7 | Close | every wave verified **and** a closing report (with its evidence pack) generated from the project's current data — see "The closing report" |

## Where it is computed

- `Workflow/ProjectWorkflow.cs` — `ProjectWorkflowDeriver.Derive(WorkflowSnapshot)`: pure, no I/O, no clock. Each
  phase gets a state (`not_started` / `in_progress` / `done` / `blocked`), its gate as plain text with each check
  met/unmet and the numbers behind it, and its next action — a sentence a person could type plus the copilot tool
  (with input) or REST route it maps to. The workflow also carries the active decision, the override count, the deferred
  count and whether the guard is enforced on the project (`enforce`, `enforceGlobal`, `enforceProject`).
- `Workflow/ProjectWorkflowService.cs` — reads the snapshot from existing rows (corpus, units of the latest version,
  latest spec / package / gate result per unit — the flow board's rule —, latest pattern run and its clusters, doc
  sections per kind, the approved-else-latest-draft plan and its waves, assemblies and the wave they were asked for) and
  from W2's records: the active `project_decisions` row, the active `workflow_deferrals`, the count of
  `workflow.override` audit rows, and the archetype proposals of the multi-member pattern clusters; from W6 the latest
  `closing_reports` row and the revision (ids, states, times) of the rows a report is built from. Nothing else is
  stored: the workflow is recomputed on every read.
- Thresholds and enforcement are project data: `settings_json.workflow.passThresholdPercent` (1–100, default 90) and
  `settings_json.workflow.enforce` (see below).

## The decision (phase 2)

`project_decisions` (additive SQL in `Program.cs`, mirrored in `AppDbContext`): target stack, mode (`canonical` or
`faithful` — 1:1 converts to .NET 10 only and is recorded as `dotnet10-faithful`), scope (`all`, `modules` = path
prefixes, or `units` = code-unit ids), `use_templates`, a rationale, the deciding Admin and the time, plus a version.
Recording a decision stamps the previous one `superseded_at` / `superseded_by`; superseded decisions stay readable
(`GET /api/v1/corpora/{id}/workflow/decisions`, newest first). Recording it also sets the project's `targetStack`.

- `POST /api/v1/corpora/{id}/workflow/decision` `{targetStack, mode?, modules? | units?, useTemplates?, rationale?}` —
  **Admin only**, refused server-side (403 `auth.admin_required`) for every other persona. Audited as
  `workflow.decision_recorded`.
- Copilot tool `record_project_decision` (Admin, mutating → Confirm card naming the stack, mode, scope, templates,
  rationale and the decision it supersedes). With the mock brain, "Decide: migrate this project to Java Spring, modules
  application/model" routes to it (also "… with pattern templates", "… 1:1 to .NET 10, units \`A\`, \`B\`",
  "… because <rationale>").
- The gate needs an assessment AND a recorded decision; W1's stand-in ("target stack recorded" in the settings) no longer
  passes it. When it is the open gate, the next action is "Decide: migrate this project to <the project's target or its
  language's default>", which is what the stepper's button sends. `set_target_stack` ("Migrate this project to …") still
  only sets the target.

## Plan approval and pattern templates (phase 3)

The plan is approved with the existing route `POST /api/v1/migration-plans/{id}/approve` (Admin) or the new copilot tool
`approve_migration_plan` (Admin, mutating → Confirm card; defaults to the latest draft; "Approve the migration plan").

Templates: when the decision says `useTemplates`, the gate also reads the latest successful pattern run's clusters with
more than one member and the archetype proposals made for them (`archetype_proposals`, Phase 14 authoring; a proposal
counts for a cluster by cluster id or by the archetype id the cluster suggested). A cluster's template is approved when
it has a `PRODUCTION` proposal. **Template authoring is grounded in the members' specs** (`ArchetypeAuthoringService`),
and specs are drafted in Specify, after this gate — so until a proposal exists for some multi-member pattern the
template check is reported as *not measured* and does not gate (otherwise no project could ever leave Plan). Once
authoring has started, the check gates: every multi-member pattern needs an approved template, and the next action is
"Show the pattern clusters". No multi-member pattern = met.

## Deferring a unit (phase 4)

`workflow_deferrals`: one row per deferred unit with its reason, who deferred it and when; deferring the same unit again
lifts the earlier row (`lifted_at`) and adds a new one.

- `POST /api/v1/corpora/{id}/workflow/defer` `{unitIds, reason}` — **SME or Admin**; ids or exact names of code units of
  the latest version; a reason is required. Audited as `workflow.units_deferred`.
- Copilot tool `defer_units` (SME or Admin, mutating → Confirm card). Mock: "Defer \`A\` and \`B\` because …".
- The Specify gate counts a deferred unit (that is not signed) as resolved; Build and a wave's verification leave a
  deferred unit with no code out of the pass rate.

## Placement and "run outside the workflow"

The current phase is the first phase whose gate is unmet — unless work already exists further on (specs, code, an
assembly), in which case the project sits in the furthest phase its data supports. A project is flagged
`runOutsideWorkflow`, with the reasons, when specs or code exist without an approved plan, when units with specs or
code are in no wave of the approved plan, when a later wave has work before the current one is verified, or when work
reached a phase before an earlier gate was met. Phases 4–6 look at the current wave of the approved plan; without one
they look at every unit that has a spec or code ("the code units worked outside a plan"). The next action is always the
one that closes the earliest unmet gate, so a project run out of order is pointed back at what it skipped.

HUGE (28 Nov) is the reference case: docs, patterns and an assessment exist, no decision is recorded, the plan is a
draft, 157 of 159 specs are signed, 119 of 159 units pass compile and the test pack, and the whole-project assembly
builds with 1,831 of 1,856 tests passing while 11 units differ in equivalence. It lands in **Verify, blocked, run outside
the workflow**, and its next action is the skipped decision: "Decide: migrate this project to Java Spring".

## Surfaces

- `GET /api/v1/corpora/{id}/workflow` — any persona.
- Copilot tool `get_workflow` (read-only, any persona) returns the same shape as the `workflow` card. With the mock
  brain, "What's next for this project?", "Show the workflow", "Which phase are we in?" route to it; every next-action
  sentence the workflow names routes to the tool it names (tested).
- The project page shows the stepper (`data-testid="project-workflow"`): the phases with their state, the current gate,
  the records line (`project-workflow-records`: `project-workflow-decision`, `project-workflow-overrides`,
  `project-workflow-deferred`, `project-workflow-enforced`) and ONE next-action button (`project-workflow-next`) that
  sends the sentence into the project's thread.

## The guard (enforced per project in W2)

`Workflow/WorkflowGuard.cs` — `Decide(snapshot, workflow, request)` is pure; `Resolve(decision, enforceGlobal,
enforceProject, overrideReason, persona)` (pure) applies enforcement and the override; `ApplyAsync` records the outcome;
`CheckAsync(corpusId, request, actor)` loads the workflow in its own scope and calls them. Decisions: a plan needs
phases 0–2; specs, code, runs and assemblies need phases 0–3 (an approved plan, templates when gating); units must be in
a wave no later than the current one; code for the current wave waits for every unit in it to be signed or deferred; an
assembly is per wave and waits for the wave's build gate. A work run of gates only (compile / test pack on existing code)
is not ordered.

Guarded entry points (route and tool alike): work-run start (`POST /work-runs`, `run_wave`, `extract_many`,
`generate_many`; `run_gates_many` passes as gates-only), single spec extraction (`POST /subroutines/{id}/extract`,
`extract_spec`), the closing report (`POST /corpora/{id}/closing-report`, `generate_closing_report`), code generation (`POST /specs/{id}/scaffold`, `generate_scaffold` — not its "regenerate with the fix"
repair), assembly start (`POST /corpora/{id}/assemblies`, `assemble_module`), and migration-plan generate / approve
(routes, `generate_migration_plan`, `approve_migration_plan`). Read-only routes, SME sign-off, and gates or repairs on an
existing package are not guarded.

### Enforcement: per project, with a global kill switch

- **Project setting `workflow.enforce`** (bool). Projects created from W2 on are written with `true`
  (`ProjectSettings.ForNewProject`, in `IngestPipeline`). Every project that existed before has no value, which reads as
  `false`: it stays **log-only and flagged** — refusals are logged and audited (`workflow.guard_refused`,
  `enforced: false`) and the step goes ahead, exactly as in W1. A settings PUT that leaves `workflow.enforce` out keeps
  the stored value; changing it is Admin only.
- **App setting `Workflow:Enforce`** is the global kill switch: when false nothing is enforced anywhere. Its default in
  `appsettings.json` is `true` (W2), which is safe because the per-project default keeps every existing project
  log-only. The compose stack (local runs and the e2e suite, whose specs ingest a project and extract at once) sets it
  from `WORKFLOW_ENFORCE`, default `false`.
- **When enforced**, a refused step answers HTTP 409:
  `{error: "workflow.out_of_order", message, nextStep: {sentence, tool, route}, code, phase, action}` (`code` is the gate,
  e.g. `workflow.plan_gate_unmet`). The copilot tool returns the same reason as a failure (`error:
  "workflow.out_of_order"`, the message as its source chip, `details.nextStep`), never hidden. The frontend's `apiFetch`
  reads the flat body into `ApiError(status, "workflow.out_of_order", message, nextStep)`.

### Admin override

Any guarded request may carry an override: the body field `override: {reason}` (work runs, assemblies, plan
generate/approve) or the header `X-Workflow-Override-Reason` (every guarded route, including extract and scaffold). The
copilot's guarded tools accept `overrideReason`, and their Confirm card says "overriding the guided workflow (Admin only,
audited), reason: …"; with the mock brain a trailing "override: …" / "overriding the workflow because …" clause becomes
it. An override only matters when the step is refused on an enforced project:

- by an **Admin** with a non-empty reason (≤ 500 characters) → the step goes ahead and a `workflow.override` audit row
  is written with the action, the reason, the actor and the gate it bypassed (`gate`, `gateReason`). If that row cannot
  be written, the override is not applied.
- by anyone else → refused with **403** `{error: "workflow.override_admin_only", …}` and audited as refused.

Persona rules still apply first: the Engineer-only steps (code generation, wave runs, assembly) cannot be run by an
Admin at all, so a per-request override cannot reach them; W3's standing override (below) is how an Admin lets an
Engineer's out-of-order step through.

## Wave order (W3)

- **The current wave** is the lowest wave of the approved plan that has not passed Verify. Wave 1 is always unlocked; wave
  N+1 unlocks only when wave N passes Verify: every unit signed or deferred, the build pass rate at least the threshold,
  and every required Verify check (W5, below). `workflow.waves[]` carries `unlocked`, `outOfScope`,
  `equivalenceUnreviewed`, `equivalenceMustFix`, `equivalenceAccepted`, `equivalenceNotMeasured` per wave; `workflow.wave` is the current wave at a glance (`number`, `of`, `status` open |
  complete, the review counts with the first unreviewed / must-fix names, and `unlock`: "Wave 3 unlocks when wave 2
  passes Verify: Build — pass rate at least 90% (…)").
- **"Run the next wave"** (`run_wave` with no wave, or `POST /api/v1/work-runs` with only `corpusId`) takes the current
  wave (`WaveOrder.Pick`, `WorkRunService.SelectWaveAsync`). When it has nothing left for an agent (its specs wait for
  sign-off, its build or verification needs a person), an enforced project answers 409 `wave.waiting` with the open gate
  and the next step; every wave verified answers 409 `wave.all_verified`. A log-only project (every project older than
  W2) keeps the old behaviour — the first wave with agent work — and the run's Confirm card and result say that the
  current wave was skipped because order is logged, not enforced.
- **An explicit unit list outside the current wave is out of order** under the guard: units in a later wave
  (`workflow.wave_not_open`), units in an earlier wave that has passed Verify (`workflow.outside_current_wave` — work on
  a verified wave reopens it), units in no wave (`workflow.unit_outside_plan`) and units outside the decision's scope
  (`workflow.unit_out_of_scope`). Refused when the project is enforced, logged otherwise; gates on existing code stay
  unordered.

## The decision's scope (W3)

When the decision names modules (path prefixes, or files) or code units, only those units are in the waves:

- the workflow, the guard and wave runs use the plan's waves without the out-of-scope units
  (`ProjectWorkflowDeriver.EffectivePlan`; the loader computes `snapshot.OutOfScope` from the decision and each unit's
  source path, `WorkflowScopeRules.InScope`);
- the units left out are **reported, never dropped silently**: the Plan gate shows a non-gating check "Waves limited to
  the decision's scope" ("12 of 159 planned code units in scope (modules application/model/); 147 outside it are left out
  of the waves"), `workflow.outOfScopeCount` and each wave's `outOfScope` count them, a wave run names them in its
  warnings, and work found on an out-of-scope unit flags the project "run outside the workflow";
- a plan generated after the decision takes the scope in at generate time (`MigrationPlanner.GenerateDraftAsync`): the
  out-of-scope units are left out of the waves, empty waves are dropped, and the plan's summary and the
  `migration_plan.generated` audit row say how many were left out.

## Equivalence review records (W3)

`equivalence_reviews` (additive SQL, mirrored in `AppDbContext`): one row per review of a unit's equivalence
differences — the EQUIVALENCE validation run reviewed, the verdict `accepted` (an accepted deviation, e.g. "Spring MVC
shape; data and session effects match") or `must_fix`, the reason, who and when. A review counts only for the run it
names: when a newer EQUIVALENCE run fails, the unit is unreviewed again. A unit whose latest EQUIVALENCE run FAILED and
has no review is **unreviewed**; the Verify gate and the wave unlock need none unreviewed and none must-fix. A must-fix
unit's next action is "Regenerate the code for X with the equivalence errors fixed, then re-run the equivalence gate".

- `POST /api/v1/corpora/{id}/workflow/equivalence-reviews` `{unitIds, verdict, reason}` — **SME or Admin**; ids or
  exact names; a unit whose latest run did not fail is reported as skipped. Audited `workflow.equivalence_reviewed`.
  `GET` lists the reviews.
- Copilot tool `review_equivalence` (SME or Admin, mutating → Confirm card). Mock: "Accept the equivalence differences
  for \`X\` because …", "Mark the equivalence differences for \`X\` as must fix because …".
- Where a unit's equivalence result is shown (the gate results card's Equivalence tile), a failed unit has "Review the
  difference" (`equivalence-review-open`): a reason field and "Accept the deviation" / "Must fix"
  (`equivalence-review-accept`, `equivalence-review-mustfix`), which send those sentences. (The assembled application's
  workbook comparison is per assembly, not a unit's EQUIVALENCE run, so it has no review action.)

## Standing override (W3)

`workflow_override_grants`: `{action, reason, grantedBy, grantedAt, expiresAt (default 24 h, at most 168 h), revokedAt,
revokedBy}`; `action` is `all`, `specs`, `plan`, `StartWorkRun` (wave and work runs), `GenerateScaffold` (code generation)
or `StartAssembly`. While a grant is active (not revoked, not expired — read with the clock by the loader into
`snapshot.Grants`), `WorkflowGuard.Resolve` lets an enforced refusal of a covered action through for **whoever runs the
step** — persona rules still apply first, so the build steps stay the Engineer's — and every use writes a
`workflow.override` audit row with `grantId`, `grantedBy`, `viaGrant: true` and the grant's reason. A grant wins over a
per-request override reason (an Engineer giving one with a grant active is not refused 403).

- `POST /api/v1/corpora/{id}/workflow/override-grants` `{action?, reason, hours?}` — **Admin only**; audited
  `workflow.override_granted`. `GET` lists them with `active`. `POST …/override-grants/revoke` `{grantId?}` revokes one
  or every active grant; audited `workflow.override_revoked`.
- Copilot tools `grant_workflow_override` and `revoke_workflow_override` (Admin, mutating → Confirm card naming what is
  covered, for how long and why). Mock: "Grant an override for 24 hours because …" (also "… for wave runs / code
  generation / assembly / specs …", "… for 2 days …"), "Revoke the override".
- The workflow card and the stepper show the active grants (`project-workflow-grants`, `project-workflow-grant`).

## Narration and next-step chips (W3)

`Workflow/WorkflowNarration.cs`: `WorkflowNarration.Compare(before, after)` is pure — it compares the workflow derived
before an operation that can change it with the one derived after, and names what changed in one or two sentences: a
wave passing Verify ("Wave 1 passed Verify, so wave 2 is unlocked."), every wave verified, a gate met ("The Specify gate
is met for wave 1: …"), or a gate in the current wave no longer met. It ends with "Next: **<the next action>**", and the
next action's sentence is the suggestion chip. Nothing is polled:

- **runs** — the `Narrator` derives the workflow when it starts following a run (work runs, assemblies, gates, code
  generation, spec drafting, docs, assessments, pattern analysis) and again when the run ends; a change is added to the
  run's summary and, when the run's thread is not the project's, posted to the project's thread as the programme agent
  with the workflow card. **Every finished work run's and assembly's summary ends with the workflow's next step**
  ("Next for the workflow (Build, wave 2): **Run wave 2**.") and its chip comes first. A work run queued without a thread
  is now followed into the project's thread.
- **synchronous steps** — the decision, a deferral, a spec sign-off (single or bulk), plan approval and an equivalence
  review derive the workflow before writing and, in the background after it, narrate a change into the project's thread
  (`WorkflowNarrator.NarrateAfter`). Narration is best effort and never fails the step.

## Surfaces added in W3

The workflow card / stepper show the current wave and its unlock status (`project-workflow-wave`,
`project-workflow-unlock`), the unreviewed / must-fix / accepted equivalence counts (`project-workflow-equivalence`), the
active grants, and, in the full view, each wave's locked / unlocked state (`project-workflow-wave-unlocked`,
`project-workflow-wave-locked`). The model payload of `get_workflow` carries `activeGrants`, `outOfScope` and `wave`.

## Project context in the prompts (W4)

Before W4, the module docs, glossary, pattern clusters and templates were generated and then ignored by spec drafting
and code generation. Now (`Llm/ProjectContext.cs` — pure rules; `Llm/ProjectContextLoader.cs` — reads the rows):

**What goes in.** For each code unit, its **module page** (doc section kind `module` written for the unit's file — matched
by `payload.filePath`, else by module name = file name; rejected and superseded pages never count; the unit's own source
version first, then signed before draft, then the newest), with diagrams removed and cut at a line boundary at about
**2,000 tokens**; and the **glossary entries whose term the unit's own lines use** (whole word or phrase, any case, an
underscore counts as a boundary so `POL` is found in `POL_NO`; one entry per term, signed first; the most used first; at
most 40 terms and about **1,000 tokens**). Glossary terms are matched against the routine's lines (`line_start..line_end`)
for a spec or a canonical package, and against the whole unit for a faithful 1:1 conversion. When neither exists, nothing
is added and the prompt reads exactly as before.

**Where it goes.** One section, `## Project background (module page and glossary — background, not evidence)`, in the
**user turn**: for a spec after the neighbourhood (`{{neighbourhood}}`, which every extract prompt places in its `# User`
section) and before the source; for code after the archetype path's other notes (and in the in-place and faithful
paths' user turns). The cached system block is untouched — tests assert the system text is identical with and without
the section for the PHP, Fortran, COBOL and Office-VBA extract prompts and the Java Spring scaffold prompt.

**Background, not evidence.** The section says so in the prompt. For a spec: every claim must still cite lines of the
source file, a citation never names the background, and something only the background supports is left out or asked as
an open question. For code: the signed spec stays the ground truth for behaviour; the glossary is used for naming
(`POL_NO` → `policyNumber` when the glossary says POL = policy) where the spec does not name a thing itself. A faithful
conversion keeps every source name; the background only helps comments. The citation rule itself is unchanged — claims
cite line ranges of the unit's source — and extraction now also flags, as a `citation_missing` warning beside the
existing `citation_unresolved` one, any claim whose citations name no line range inside the file (e.g. one that leans
on the module page). Like the out-of-range warning, it does not block the draft; the SME reviews it.

**What is recorded.** `specs.context_json` and `scaffolds.context_json` (additive SQL, mirrored in `AppDbContext`), the
`spec.extracted` / `scaffold.generated` audit rows (`projectContext`) and the package manifest (`context`, `notes`) carry
`{v, approxTokens, moduleDoc: {sectionId, moduleName, filePath, state, sourceVersionId, updatedAt, chars, truncated},
glossary: {entries: [{sectionId, term, state, sourceVersionId, updatedAt, occurrences}], usedInSource, truncated},
template?: {applied, archetypeId, proposalId, clusterId, clusterLabel, reason}}`. The extraction stream and the scaffold
stream emit `project_context_attached` when something was added.

**Pattern templates.** When the project's active decision says `useTemplates`, code generation (canonical mode) looks
for the unit's pattern: the latest successful pattern run's cluster that has the unit as a member (or, after a
re-ingest gave the unit a new id, an approved template whose `matches` name it). A proposal counts for a cluster by id or
by the archetype id the cluster suggested (the Plan gate's rule). If that pattern has a **PRODUCTION** proposal for the
same target stack and source language, the package is generated from that archetype (`ScaffoldRequest.ArchetypeId`;
`ArchetypeRegistry.PickFor` — registered live from its proposal row if the registry does not hold it yet) instead of the
default pick. Otherwise generation picks the archetype exactly as before. Either way the reason is recorded ("Pattern
template `crud-save` (approved) was used: the decision uses pattern templates and `save_pol` belongs to the pattern
“CRUD save”." / "… has a template that is not approved yet (verified), so the default archetype was used.") and shown as
the package's note: in `GET /scaffolds/{id}` and `/specs/{id}/scaffold` (`context`, `notes`), and on the scaffold card
(`scaffold-context-note`). The mock providers accept the background and ignore it; the mock scaffold provider honours the
template, so the loop is visible offline.

**Coverage in the workflow (report only).** The loader reads each unit's latest spec and package `context_json`;
`workflow.contextCoverage` = `{specs, specsWithModuleDoc, specsWithGlossary, built, builtWithModuleDoc,
builtWithGlossary, builtWithTemplate}` for the current wave (or the units worked outside a plan). The Specify gate shows
"Specs drafted with the module docs and glossary" (e.g. "2 of 4 specs drafted with the module page · 2 with glossary
terms") and the Build gate "Code generated with the module docs, glossary and pattern templates" (… "· 1 from an approved
pattern template", or "pattern templates not used by the decision"). Both are `Required: false`: they never gate, and
specs drafted before W4 simply count as without.

**Cost.** Only the user turn grows. At the caps the section is at most about 3,000 tokens per call; a typical PHP unit
gets a module page of 500–1,500 tokens and 5–20 glossary terms (100–400 tokens). At Sonnet input prices ($3 per million)
that is about $0.002–$0.009 per call, i.e. roughly $1–$3 for a 159-unit project's specs plus packages, against the ~$35 run.

## Acceptance tests from requirements (W5)

An assembled **java-spring** application is tested against the project's requirements pack (`Acceptance/`).

**Requirements.** Functional requirements (`FR-nnn`) and process flows (`PF-nnn`, numbered in the order they were
written) — rejected and superseded sections left out, the latest source version's when it has any, one per reference.
NFRs are not tested. A flow's acceptance criteria are its steps, gating rules and outcome.

**Tracing.** A requirement is *covered* by the code units its `sourceRoutines` / `supportingRoutines` name: the unit's
own name, its name qualified by class or file (`Product_model::save`), or the class / file it lives in. Names that match
no unit of the application are kept as `outside`. **A requirement no unit covers is "not covered" — never a pass, never
blocking.**

**Writing the tests** (`AcceptanceWriter`, prompt `Prompts/common/acceptance/acceptance-java.v1.md`): forced tool call
`write_acceptance_tests` through `IDocWriter` (Sonnet by default — `Workflow:Acceptance:Model`, else
`Docs:Generator:SonnetModel`; temperature 0; cached system block; one `LlmCall` row per call; the mock writer answers
with deterministic placeholder tests). One JUnit 5 class per requirement (`<base>.acceptance.AcceptanceFr001Test`),
booting the covering units' `UnitTestApplication` (the whole application past four units). Shown: those units' main
sources (≤ 14,000 characters each), the shared classes they use, `schema.sql`, `application.properties` and the
dependencies. Every case names its criterion, the code units it exercises and the endpoints it calls; a case naming no
covering unit is dropped, and a requirement left with no traced case has no test, with the reason.

**Cost bounds.** `Workflow:Acceptance:RequirementsPerCall` (default 4; a call also carries at most 90,000 characters of
unit code) and `Workflow:Acceptance:MaxRequirementsPerRun` (default 60 **new** tests per run — the rest are "no test"
and the next run writes them). Each test is cached in the scaffolds bucket
(`acceptance/<project>/<hash>.json`) under a hash of the prompt version, model and everything shown about that
requirement, so an unchanged requirement over unchanged code costs nothing. A cached test that did not compile is written
once more (two attempts in all). No model call is made when the build service is unreachable.

**Running them** (`AcceptanceRunner`). The assembly's own build and unit tests are unchanged and run first. The
acceptance tests are then built **apart** from the units' tests (application sources and resources, each unit's test
application, the acceptance classes), so a broken test can never change the assembly's build or test result. A class the
compiler blames is recorded **not compiled** (with the message), left out, and the rest are built again (at most five
rounds). The classes run six per request through the gate pool; surefire's per-class lines give each verdict.

**Recorded** on the assembly (`assemblies.acceptance_json`, additive jsonb): status (`RUNNING`, `PASSED`, `FAILED`,
`NOT_COVERED`, `NO_REQUIREMENTS`, `ERRORED`), counts, and per requirement `passed` | `failed` | `not_compiled` |
`not_run` | `not_generated` | `not_covered` with its detail, units, outside names and cases; calls, tokens, cost, cache
hits and a log (generated sources and build output: `GET /api/v1/assemblies/{id}/acceptance/log`). The assembly's
summary carries the acceptance sentence.

- **Never unasked.** `POST …/assemblies` and the project page's Assemble button leave them out unless asked
  (`acceptanceTests: true`; the checkbox `assembly-acceptance-tests` is unticked by default). The copilot's
  `assemble_module` includes them (`acceptanceTests: false` leaves them out) because its Confirm card states the number
  of requirements, the cap on new tests and the **estimated model cost range** (`AcceptanceWriter.EstimateCost`: from
  about 4,000 tokens in / 2,000 out per requirement up to the calls' caps — on Sonnet about $0.04–$0.33 for one new
  requirement and $2.52–$6.30 for a full run of 60; with the mock provider it says there is no model cost).
- On its own: copilot tool `run_acceptance_tests` (Engineer, mutating → Confirm card; `wave`, `assemblyId`,
  `regenerate`) and `POST /api/v1/assemblies/{id}/validate/acceptance` (202). Mock: "Run the acceptance tests (for wave
  2)", "Regenerate the acceptance tests and run them"; "Show the acceptance results" reads the assembly. Narrated: a
  halfway figure, a closing summary with the cost, the assembly card and the workflow's next step.
- dotnet10-faithful and react-python assemblies have no acceptance tests yet: reported "not measured", not blocking.

## Verify measures the wave (W5)

The Verify gate and a wave's unlock use the same checks (`ProjectWorkflowDeriver.VerifyChecks`):

| Check | Blocks when |
|---|---|
| Assembled application builds | no assembly, or its build did not pass |
| Tests pass together at least N% | fewer pass, or none ran |
| Acceptance tests pass for at least N% of covered requirements | the project has requirements, the assembly is java-spring, and the tests never ran / are running / could not run ("not measured"), or the passing share of **covered** requirements is below N (failed, not compiled, not run and "no test" all count against it). Zero covered = met. No requirements pack, or another stack = "not measured", not blocking |
| Equivalence measured for every code unit that has a check | an applicable unit's latest code has no run, or only an errored / running one. A `SKIPPED` run counts (it says why the unit cannot be compared). No applicable unit = "not measured", not blocking |
| Equivalence differences reviewed | a difference is unreviewed or "must fix" (W3) |

**Applicable** (`EquivalenceApplicability`) means a check that runs the unit's generated package against its source: PHP →
java-spring / angular-java, and workbook VBA → React + Python. The other languages' equivalence runs are smoke or fixed
reference checks, so they are not required (a failed one still needs a review).

An Admin passes a blocked wave the usual way: an override on the next step, or a standing grant.

**"Verify the wave"** — copilot tool `verify_wave` (Engineer, mutating → Confirm card; mock: "Verify the wave", "Verify
wave 2", "Run equivalence for the wave"; `rerun` for "… again"): one work run (kind `verify`, stage `equivalence`, two at
a time, pause / cancel / retry, narrated like any batch) over the wave's applicable units whose latest code has not been
measured. The Confirm card names how many are left out and why. A difference is a failed step (an SME or Admin reviews
it), "cannot be compared" a skipped one. A gates-only run is not ordered by the guard.

**Surfaces.** The workflow card / stepper show `project-workflow-verification` (`project-workflow-acceptance`,
`project-workflow-equivalence-measured`) for the current wave from `workflow.verification`; the assembly card shows each
requirement's result (`assembly-acceptance`, `assembly-acceptance-requirement`, `assembly-acceptance-run`,
`assembly-acceptance-log`).

**Existing projects.** Nothing newly blocks a log-only project: refusals are logged as before. Their stepper now shows
Verify open until acceptance tests and equivalence are measured. An enforced project (created since W2) is held to the new
checks, so a wave it had passed shows as open again until they are measured (or an Admin grants an override).

## The closing report (W6)

`Workflow/ClosingReportService.cs` reads the records, `ClosingReportBuilder.Build` (pure: no model, no clock) turns them
into `closing-report/v1`, `ClosingReportRender` writes Markdown and HTML from one document model, and
`closing_reports` (additive SQL, mirrored in `AppDbContext`) stores each generation as the project's next version:
JSON as generated, Markdown, the generating Admin and the **data fingerprint**.

**What it states** (each from a stored row; the last section names the tables):

| Section | Contents |
|---|---|
| Outcome | complete (every wave verified) or interim, waves verified, threshold, whether order is enforced |
| The repository | source, branch, commit, files, lines, code units, languages; expected counts beside found |
| Analysis and planning deliverables | inventory, dependency graph, patterns, assessment, plan, documentation and requirements per kind (signed / not signed) |
| Scope and decision | every decision (superseded ones too), code units in the waves, left out by the scope, in no wave, deferred |
| Results, stage by stage | specs signed / deferred / bulk, compile, test pack, quality gate, build pass rate, equivalence, acceptance; assembled applications; units that do not compile, fail tests, differ (with the review), and why units could not be compared |
| Waves | per wave: the same tallies, the unmet checks, acceptance **per requirement**, the assembly's result |
| Gates | phases 0–6 with their checks (Close is not frozen into the report) |
| Overrides and deviations | why the project ran outside the workflow, every override with its reason, standing grants, steps logged but not refused, equivalence reviews, deferrals, quality decisions, bulk signatures |
| Cost | see below |
| What is not done | unmet gates and waves, and by stage the code units still open, with names |
| Appendix | one line per code unit |

**Not measured is never a pass.** A tally with no run says "not measured" (and how many units that is), a gate that ran
on some packages names the ones it did not measure, a unit with no equivalence check is never counted as equivalent, an
acceptance run that never happened lists no requirement result, and a missing count is shown as "not measured".

**Cost is not attributable per project**, and the report says so: `llm_calls` has no project column. It adds the ledger
rows this project's records point at (specs, packages, assessment, requirements, documentation, pattern survey and
templates, quality triage; each call once) as a **lower bound**, shows the work runs' own meter and the latest acceptance
runs beside it, and the whole ledger over the project's lifetime labelled as every project's.

**Current or out of date.** `ClosingFingerprint.Of(snapshot)` hashes everything the report reports on: units and their
latest results, assemblies and acceptance, plan, decision, deferrals, override count, settings, documentation counts, and
the revision of the underlying rows (so a re-run with the same outcome counts as a change). Not hashed: the report
itself, grants that are merely active "now", the global kill switch and the model ledger. The **Close gate** is met when
every wave of the approved plan is verified and the latest report's fingerprint equals the project's; its checks are
"Every wave verified", "Closing report generated" and "Closing report matches the project's current data". The next
action is "Generate the closing report" (or, once closed, "Show the closing report"). The programme agent narrates the
gate being met and being lost.

**Guard.** Generating is Admin only (403 for others) and ordered: it needs the gates through Plan and every wave
verified (`workflow.waves_not_verified`). On an enforced project an earlier report needs an Admin override or a standing
grant covering every step; it says it is interim and does not close the project.

**Surfaces.**
- `POST /api/v1/corpora/{id}/closing-report` (body `override.reason` optional) → 201; `GET …/closing-report?version=`
  (any persona, with `current` and the history); `GET …/closing-report.md | .html | .pdf` (PDF through weasyprint, as the
  quality report; 503 with the reason when it cannot render); `GET …/closing-report/evidence-pack.zip` (Admin, audited):
  the three report files, one JSON per part of the evidence and a manifest with the fingerprint, all from the stored
  version. The project export zip carries the latest report under `closing-report/`.
- Copilot tools `generate_closing_report` (Admin, mutating → Confirm card saying whether it will close the project) and
  `get_closing_report` (any persona). Mock: "Generate the closing report", "Close the project", "Show the closing
  report", "Is the closing report current?", "Download the evidence pack"; also "Generate the requirements pack" for the
  four requirement stages.
- The `closingReport` card (`closing-report-card`, `closing-report-verdict`, `closing-report-currency` read live,
  `closing-report-results`, `closing-report-wave`, `closing-report-open`, `closing-report-cost`,
  `closing-report-download-*`) and the stepper's line `project-workflow-closing` with
  `project-workflow-closing-show`.

## The walk test

`app/e2e/tests/guided-workflow-walk.spec.ts` ingests a two-unit PHP repository (two waves) and takes it from Intake to
Close by sentences typed into the project's thread with order enforced, on the mock providers: an out-of-order spec draft
and an early closing report are refused, an Admin override generates the interim report, wave 2 is refused until wave 1
passes Verify, each wave is signed, built, assembled (with acceptance tests) and verified, the final report closes the
project, a new gate run makes it out of date and a new version closes it again. It needs the API with
`WORKFLOW_ENFORCE=true` and the parser, maven and php sidecars; on a log-only stack it skips.

One platform fix came out of the walk: module pages are written from the code unit summaries, so "Generate the module
docs and glossary" on a project without summaries used to succeed and write no module page, leaving the Understand gate
unmet. A run asked for module pages now writes the missing summaries first, and the Confirm card says so
(`DocsGenerationOrchestrator.WithPrerequisites`).

## Left for later steps

- A per-project model ledger (a project column on `llm_calls`), so the closing report can state cost exactly.
- A closing report records what the platform holds: it cannot tell a test sign-off from an SME's review, nor name work
  done outside the platform.
- Acceptance tests for dotnet10-faithful and react-python assemblies; a wave's assembly holds only its own units, so a
  requirement spanning waves is tested only on what each assembly holds (the outside names are recorded); no per-
  requirement review record (accept a failing requirement) beyond the wave's override.
- W3's equivalence reviews stay per unit: no per-difference review.
