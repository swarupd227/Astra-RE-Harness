/**
 * The guided workflow, end to end (W6): a small PHP repository walks every phase — Intake, Understand, Assess &
 * decide, Plan, then per wave Specify, Build, Verify, then Close — with workflow order ENFORCED, driven by sentences
 * typed into the project's thread and confirmed on their cards, against the mock providers.
 *
 *   - An out-of-order step is refused with the reason and the next step, and nothing is done.
 *   - An Admin's override lets one through (the interim closing report) and is audited.
 *   - Wave 2 cannot start before wave 1 has passed Verify.
 *   - The closing report closes the project; new data makes it out of date; a new version closes it again.
 *
 * Needs the API with WORKFLOW_ENFORCE=true (Workflow:Enforce), the parser sidecar, the maven sidecar (compile, test
 * pack, assembly, acceptance tests) and the php sidecar (equivalence). On a stack with enforcement off the spec is
 * skipped: the rest of the suite runs log-only.
 *
 * WALK_CORPUS_ID reuses a project an earlier run already walked, to run one part again (e.g. `-g "Close:"`).
 */
import { expect, test, type APIRequestContext, type Page } from '@playwright/test';

import { API_BASE } from './helpers/projects';

type Persona = 'engineer' | 'sme' | 'admin' | 'observer';
const headers = (persona: Persona) => ({ 'X-Dev-Persona': persona, 'Content-Type': 'application/json' });
const T = 120_000;
const LONG = 600_000;

/** Two code units in two files; `orderAmount` calls `clampQuantity`, so the plan has two waves, leaves first. */
const PRICING = ['<?php', 'function clampQuantity($input) {', "    $qty = $input['qty'] ?? 1;", '    if (empty($qty)) $qty = 1;', '    return (int)$qty;', '}', ''].join('\n');
// No top-level statements (PHP's own script code would be a code unit of its own), and names no preview archetype
// claims by name, so code generation picks the production Spring service.
const TOTAL = [
  '<?php',
  'function orderAmount($input) {',
  "    $price = (int)($input['price'] ?? 0);",
  '    return clampQuantity($input) * $price;',
  '}',
  '',
].join('\n');

type ToolCall = { name: string; summary: string; ok: boolean };
type Message = { id: string; role: string; markdown: string; toolCalls: ToolCall[]; artifacts: Array<{ kind: string; props: any }> };

let corpusId = '';
let threadId = '';
let openedAs: Persona | null = null;

async function getJson<R = any>(request: APIRequestContext, path: string, persona: Persona = 'admin'): Promise<R> {
  const res = await request.get(`${API_BASE}${path}`, { headers: headers(persona), timeout: T });
  expect(res.ok(), `${path}: ${res.status()} ${await res.text()}`).toBe(true);
  return (await res.json()) as R;
}

const workflow = (request: APIRequestContext) => getJson(request, `/api/v1/corpora/${corpusId}/workflow`);
const messages = async (request: APIRequestContext): Promise<Message[]> => (await getJson(request, `/api/v1/conversations/${threadId}`)).messages;
const phase = (wf: any, key: string) => wf.phases.find((p: any) => p.key === key);
const unmet = (wf: any, key: string) =>
  phase(wf, key)
    .gate.checks.filter((c: any) => !c.met && c.required)
    .map((c: any) => `${c.label}: ${c.detail}`)
    .join(' | ');

async function openThread(page: Page, persona: Persona) {
  if (openedAs === persona) return;
  await page.goto('/');
  await page.evaluate((p) => localStorage.setItem('astra.devPersona', p), persona);
  await page.goto(`/w/${threadId}`);
  await expect(page.getByTestId('composer-input')).toBeVisible({ timeout: 60_000 });
  openedAs = persona;
}

async function say(page: Page, sentence: string) {
  const input = page.getByTestId('composer-input');
  await expect(input).toBeEnabled({ timeout: T });
  await input.click();
  await input.fill(sentence);
  await page.keyboard.press('Enter');
}

/** The tool call a sentence ended in: the first one named `tool` on a message newer than the `before` ones. */
async function toolCall(request: APIRequestContext, before: Set<string>, tool: string): Promise<{ call: ToolCall; message: Message }> {
  let found: { call: ToolCall; message: Message } | null = null;
  await expect
    .poll(
      async () => {
        for (const m of await messages(request)) {
          if (before.has(m.id)) continue;
          const call = m.toolCalls?.find((c) => c.name === tool);
          if (call) {
            found = { call, message: m };
            return true;
          }
        }
        return false;
      },
      { message: `waiting for ${tool}`, timeout: T, intervals: [500, 1000, 2000] },
    )
    .toBe(true);
  return found!;
}

/** Type a state-changing sentence, read the Confirm card, confirm it, and return what the tool answered. */
async function typedAndConfirmed(page: Page, request: APIRequestContext, persona: Persona, sentence: string, tool: string, cardSays?: string) {
  await openThread(page, persona);
  const before = new Set((await messages(request)).map((m) => m.id));
  await say(page, sentence);
  const button = page.getByTestId('confirm-action').last();
  await expect(button).toBeEnabled({ timeout: T });
  const card = page.getByTestId('confirm-card').last();
  await expect(card).toContainText(tool);
  if (cardSays) await expect(card.getByTestId('confirm-summary')).toContainText(cardSays);
  await button.click();
  return toolCall(request, before, tool);
}

async function done(page: Page, request: APIRequestContext, persona: Persona, sentence: string, tool: string, cardSays?: string) {
  const result = await typedAndConfirmed(page, request, persona, sentence, tool, cardSays);
  expect(result.call.ok, `"${sentence}" → ${result.call.summary}`).toBe(true);
  return result;
}

async function refused(page: Page, request: APIRequestContext, persona: Persona, sentence: string, tool: string, reason: RegExp) {
  const result = await typedAndConfirmed(page, request, persona, sentence, tool);
  expect(result.call.ok, result.call.summary).toBe(false);
  expect(result.call.summary).toMatch(reason);
  expect(result.call.summary).toContain('Next step:');
  return result;
}

async function waitGate(request: APIRequestContext, key: string, timeout = T) {
  let last = '';
  await expect
    .poll(
      async () => {
        const wf = await workflow(request);
        last = unmet(wf, key);
        return phase(wf, key).gate.met;
      },
      { message: `waiting for the ${key} gate`, timeout, intervals: [1000, 2000, 3000] },
    )
    .toBe(true)
    .catch((e: Error) => {
      throw new Error(`${e.message}\n${key} still unmet: ${last}`);
    });
}

async function latestRun(request: APIRequestContext, kind: string): Promise<string> {
  const runs = (await getJson(request, `/api/v1/work-runs?corpusId=${corpusId}`)).items as Array<{ id: string; kind: string; createdAt: string }>;
  const mine = runs.filter((r) => r.kind === kind).sort((a, b) => b.createdAt.localeCompare(a.createdAt));
  expect(mine.length, `a ${kind} run`).toBeGreaterThan(0);
  return mine[0].id;
}

async function waitRun(request: APIRequestContext, runId: string, what: string, ready: (r: any) => boolean, timeout = LONG) {
  let last: any = null;
  await expect
    .poll(
      async () => {
        last = await getJson(request, `/api/v1/work-runs/${runId}`);
        return ready(last);
      },
      { message: what, timeout, intervals: [1000, 2000, 5000] },
    )
    .toBe(true)
    .catch((e: Error) => {
      throw new Error(`${e.message}\n${JSON.stringify(last?.items?.map((i: any) => [i.name, i.kind, i.state, i.error]))}`);
    });
  return last;
}

/** Specify → Build → Verify for one wave, every step a sentence. */
async function walkWave(page: Page, request: APIRequestContext, wave: number, unit: string) {
  let wf = await workflow(request);
  expect(wf.scope.waveNumber).toBe(wave);
  expect(wf.nextAction.sentence).toBe(`Run wave ${wave}`);

  await done(page, request, 'engineer', `Run wave ${wave}`, 'run_wave');
  const runId = await latestRun(request, 'wave');
  await waitRun(request, runId, `wave ${wave} to wait for sign-off`, (r) => r.run.idleOnPeople && r.run.waitingForSignoffCount === 1);

  await done(page, request, 'sme', 'Sign all specs in review', 'sign_all_in_review');
  await waitGate(request, 'specify');
  await waitRun(request, runId, `wave ${wave} to be built`, (r) => r.run.state === 'COMPLETED');
  await waitGate(request, 'build');

  wf = await workflow(request);
  expect(wf.nextAction.sentence).toBe(`Assemble wave ${wave}`);
  await done(page, request, 'engineer', `Assemble wave ${wave}`, 'assemble_module');
  let assembly: any = null;
  await expect
    .poll(
      async () => {
        const list = (await getJson(request, `/api/v1/corpora/${corpusId}/assemblies`)).data as any[];
        assembly = list[0] ?? null;
        return !!assembly && assembly.state !== 'RUNNING' && assembly.acceptance?.status !== 'RUNNING';
      },
      { message: `wave ${wave}'s assembly`, timeout: LONG, intervals: [2000, 5000] },
    )
    .toBe(true);
  expect(assembly.state, assembly.summary).toBe('PASSED');

  await done(page, request, 'engineer', `Verify wave ${wave}`, 'verify_wave');
  await waitRun(request, await latestRun(request, 'verify'), `wave ${wave}'s equivalence`, (r) => r.run.state === 'COMPLETED');

  // A difference is a finding for a person, not a failure of the walk: the SME reviews it, by sentence.
  wf = await workflow(request);
  if (wf.wave?.number === wave && wf.wave.equivalenceUnreviewed > 0) {
    await done(page, request, 'sme', `Accept the equivalence differences for \`${unit}\` because reviewed in the walk test: expected from the mock package`, 'review_equivalence');
  }
  await expect
    .poll(
      async () => {
        wf = await workflow(request);
        return wf.waves.find((w: any) => w.number === wave)?.verified;
      },
      { message: `wave ${wave} to pass Verify`, timeout: T, intervals: [1000, 3000] },
    )
    .toBe(true)
    .catch((e: Error) => {
      throw new Error(`${e.message}\n${unmet(wf, 'verify')}`);
    });
}

test.describe.serial('Guided workflow: every phase by typed sentences, order enforced', () => {
  test.setTimeout(900_000);

  test.beforeAll(async ({ request }) => {
    if (process.env.WALK_CORPUS_ID) {
      corpusId = process.env.WALK_CORPUS_ID;
      threadId = (await getJson(request, `/api/v1/conversations?corpusId=${corpusId}`)).data[0].id;
      return;
    }
    const res = await request.post(`${API_BASE}/api/v1/ingest/text`, {
      headers: headers('engineer'),
      timeout: T,
      data: { name: `workflow-walk-${Date.now()}`, files: [{ path: 'src/pricing.php', content: PRICING }, { path: 'src/total.php', content: TOTAL }] },
    });
    expect(res.ok(), await res.text()).toBe(true);
    corpusId = (await res.json()).corpusId;
    const threads = await getJson(request, `/api/v1/conversations?corpusId=${corpusId}`);
    threadId = threads.data[0].id;
  });

  test.beforeEach(async ({ request }) => {
    const wf = await workflow(request);
    test.skip(!wf.enforce, 'workflow order is not enforced on this stack (start the API with WORKFLOW_ENFORCE=true)');
    openedAs = null;
  });

  test('Intake is done by the ingest; a step out of order is refused; an Admin override lets one through', async ({ page, request }) => {
    const wf = await workflow(request);
    expect(phase(wf, 'intake').gate.met, unmet(wf, 'intake')).toBe(true);
    expect(wf.nextAction.sentence).toBe('Run the pattern analysis');

    await openThread(page, 'engineer');
    await say(page, "What's next for this project?");
    await expect(page.getByTestId('workflow-card').last()).toHaveAttribute('data-current-phase', 'understand', { timeout: T });

    // Specs before understanding, deciding and planning: refused, and nothing is drafted.
    await refused(page, request, 'engineer', 'Draft the spec for `clampQuantity`', 'extract_spec', /gate is not met/);
    expect((await getJson(request, `/api/v1/corpora/${corpusId}/flow-board`)).columns.find((c: any) => c.key === 'in_review').total).toBe(0);

    // The closing report before anything is verified: refused; with the Admin's stated reason it is generated, interim.
    await refused(page, request, 'admin', 'Generate the closing report', 'generate_closing_report', /gate is not met/);
    expect((await request.get(`${API_BASE}/api/v1/corpora/${corpusId}/closing-report`, { headers: headers('admin') })).status()).toBe(404);
    await done(page, request, 'admin', 'Generate the closing report override: interim figures for the walk test', 'generate_closing_report', 'overriding the guided workflow');
    const card = page.getByTestId('closing-report-card').last();
    await expect(card).toHaveAttribute('data-complete', 'false', { timeout: T });
    await expect(card.getByTestId('closing-report-results')).toContainText('not measured');
    const after = await workflow(request);
    expect(after.overrideCount).toBe(1);
    expect(phase(after, 'close').gate.met).toBe(false);
    expect(after.closingReport.version).toBe(1);

    // Only an Admin generates it; anyone reads it.
    const forbidden = await request.post(`${API_BASE}/api/v1/corpora/${corpusId}/closing-report`, { headers: headers('engineer'), data: {} });
    expect(forbidden.status()).toBe(403);
    await getJson(request, `/api/v1/corpora/${corpusId}/closing-report`, 'observer');
  });

  test('Understand, Assess & decide and Plan, each gate opened by a sentence', async ({ page, request }) => {
    await done(page, request, 'admin', 'Run the pattern analysis', 'survey_corpus');
    await expect
      .poll(async () => phase(await workflow(request), 'understand').gate.checks[0].met, { message: 'patterns', timeout: LONG })
      .toBe(true);
    await done(page, request, 'admin', 'Generate the module docs and glossary', 'generate_docs');
    await waitGate(request, 'understand', LONG);
    await done(page, request, 'admin', 'Generate the requirements pack', 'generate_docs');
    await expect
      .poll(async () => phase(await workflow(request), 'understand').gate.checks.find((c: any) => c.label === 'Requirements pack').met, {
        message: 'the requirements pack',
        timeout: LONG,
      })
      .toBe(true);

    let wf = await workflow(request);
    expect(wf.nextAction.sentence).toBe('Run the assessment');
    await done(page, request, 'admin', 'Run the assessment', 'run_assessment');
    await expect
      .poll(async () => phase(await workflow(request), 'assess').gate.checks[0].met, { message: 'the assessment', timeout: LONG })
      .toBe(true);
    wf = await workflow(request);
    expect(wf.nextAction.tool).toBe('record_project_decision');
    await done(page, request, 'admin', `${wf.nextAction.sentence} because the walk test converts the whole repository`, 'record_project_decision');
    await waitGate(request, 'assess');

    await done(page, request, 'admin', 'Draft a migration plan', 'generate_migration_plan');
    await done(page, request, 'admin', 'Approve the migration plan', 'approve_migration_plan');
    await waitGate(request, 'plan');
    wf = await workflow(request);
    expect(wf.waves.map((w: any) => [w.number, w.units])).toEqual([[1, 1], [2, 1]]);
    expect(wf.nextAction.sentence).toBe('Run wave 1');
  });

  test('wave 2 cannot start before wave 1 has passed Verify', async ({ page, request }) => {
    await refused(page, request, 'engineer', 'Run wave 2', 'run_wave', /Wave 2 can't start/);
    expect((await getJson(request, `/api/v1/work-runs?corpusId=${corpusId}`)).items).toHaveLength(0);
  });

  test('wave 1: specified, signed, built, assembled and verified', async ({ page, request }) => {
    await walkWave(page, request, 1, 'clampQuantity');
    const wf = await workflow(request);
    expect(wf.waves[1].unlocked).toBe(true);
    expect(wf.scope.waveNumber).toBe(2);
    expect(phase(wf, 'close').gate.met).toBe(false);
  });

  test('wave 2 follows', async ({ page, request }) => {
    await walkWave(page, request, 2, 'orderAmount');
    const wf = await workflow(request);
    expect(wf.waves.every((w: any) => w.verified)).toBe(true);
    expect(wf.currentPhaseKey).toBe('close');
    expect(wf.nextAction.sentence).toBe('Generate the closing report');
  });

  test('Close: the report closes the project, goes out of date with new data, and is generated again', async ({ page, request }) => {
    // Version 1 is the interim report of the first test; this is the one that closes the project.
    const version = (await workflow(request)).closingReport.version + 1;
    await done(page, request, 'admin', 'Generate the closing report', 'generate_closing_report', 'closes the project');
    const card = page.getByTestId('closing-report-card').last();
    await expect(card).toHaveAttribute('data-complete', 'true', { timeout: T });
    await expect(card).toHaveAttribute('data-current', 'true');
    await expect(card.getByTestId('closing-report-wave')).toHaveCount(2);

    let wf = await workflow(request);
    expect(phase(wf, 'close').gate.met, unmet(wf, 'close')).toBe(true);
    expect(wf.currentState).toBe('done');
    expect(wf.closingReport).toMatchObject({ version, current: true, complete: true });

    const base = `${API_BASE}/api/v1/corpora/${corpusId}`;
    const md = await (await request.get(`${base}/closing-report.md`, { headers: headers('observer') })).text();
    for (const text of ['Complete: every wave of the approved plan is verified (2 of 2)', 'clampQuantity', 'orderAmount', 'interim figures for the walk test', 'no project column', 'not measured'])
      expect(md).toContain(text);
    expect((await request.get(`${base}/closing-report.html`, { headers: headers('observer') })).ok()).toBe(true);
    const pdf = await request.get(`${base}/closing-report.pdf`, { headers: headers('observer'), timeout: T });
    expect(pdf.status(), pdf.ok() ? '' : await pdf.text()).toBe(200);
    expect((await pdf.body()).subarray(0, 5).toString()).toBe('%PDF-');
    expect((await request.get(`${base}/closing-report/evidence-pack.zip`, { headers: headers('engineer') })).status()).toBe(403);
    const pack = await request.get(`${base}/closing-report/evidence-pack.zip`, { headers: headers('admin'), timeout: T });
    expect((await pack.body()).subarray(0, 2).toString()).toBe('PK');
    const download = page.waitForEvent('download', { timeout: T });
    await card.getByTestId('closing-report-download-md').click();
    expect((await download).suggestedFilename()).toContain(`closing-report-v${version}.md`);

    // The project page shows the stepper closed and the report current.
    await page.goto(`/projects/${corpusId}`);
    await expect(page.getByTestId('project-workflow-closing')).toHaveAttribute('data-current', 'true', { timeout: T });
    await expect(page.getByTestId('project-workflow-phase-close')).toHaveAttribute('data-phase-state', 'done');
    openedAs = null;

    // New data after the report: it is out of date and the project is open again.
    await done(page, request, 'engineer', 'Run the compile gate for `clampQuantity`', 'run_gate');
    await expect.poll(async () => (await workflow(request)).closingReport.current, { message: 'the report to go out of date', timeout: LONG }).toBe(false);
    wf = await workflow(request);
    expect(phase(wf, 'close').gate.met).toBe(false);
    await expect
      .poll(async () => (await workflow(request)).phases.find((p: any) => p.key === 'build').gate.met, { timeout: LONG })
      .toBe(true);
    await expect.poll(async () => (await workflow(request)).nextAction.sentence, { timeout: LONG }).toBe('Generate the closing report');

    await done(page, request, 'admin', 'Generate the closing report', 'generate_closing_report');
    await expect.poll(async () => phase(await workflow(request), 'close').gate.met, { timeout: T }).toBe(true);
    await openThread(page, 'observer');
    await say(page, 'Show the closing report');
    await expect(page.getByTestId('closing-report-card').last()).toHaveAttribute('data-version', String(version + 1), { timeout: T });
    await expect(page.getByTestId('closing-report-card').last()).toHaveAttribute('data-current', 'true', { timeout: T });
  });
});
