/**
 * `workflow` — the project's guided workflow (phases 0–7, the per-wave loop through Specify, Build and Verify): each
 * phase's state, the current gate with the numbers behind it, whether the project was run outside the workflow, and
 * ONE next action. The action button sends the same sentence a person would type. The same view is the stepper at the
 * top of the project page (`WorkflowStepper`), so the card and the page can never disagree.
 *
 * Props contract: `ProjectWorkflow` from `GET /api/v1/corpora/{id}/workflow` (API `Workflow/ProjectWorkflow.cs`).
 */
import { AlertTriangle, ArrowRight, Check, Circle, CircleDot } from 'lucide-react';
import { clsx } from 'clsx';
import { useThreadActions } from '../ThreadActions';
import { arr, bool, num, obj, str } from '../format';
import type { ArtifactRenderProps, ArtifactSize } from './registry';

type Props = Record<string, unknown>;

const STATE_LABEL: Record<string, string> = {
  done: 'Done',
  in_progress: 'In progress',
  blocked: 'Blocked',
  not_started: 'Not started',
};

function PhaseIcon({ state }: { state: string }) {
  if (state === 'done') return <Check className="h-3 w-3 text-status-ok" aria-hidden="true" />;
  if (state === 'blocked') return <AlertTriangle className="h-3 w-3 text-status-warn" aria-hidden="true" />;
  if (state === 'in_progress') return <CircleDot className="h-3 w-3 text-status-info" aria-hidden="true" />;
  return <Circle className="h-3 w-3 text-ink-tertiary" aria-hidden="true" />;
}

/** The phases in a row; the current one is outlined. */
function PhaseRow({ phases, current }: { phases: Props[]; current: number }) {
  return (
    <ol className="flex flex-wrap items-center gap-x-1 gap-y-1 text-caption" aria-label="Project phases" data-testid="project-workflow-phases">
      {phases.map((p, i) => {
        const n = num(p.number, i);
        const state = str(p.state, 'not_started');
        const isCurrent = n === current;
        return (
          <li key={str(p.key, String(n))} className="flex items-center gap-x-1">
            {i > 0 && <span aria-hidden="true" className="mx-0.5 h-px w-3 bg-line" />}
            <span
              data-testid={`project-workflow-phase-${str(p.key)}`}
              data-phase-state={state}
              data-current={isCurrent ? 'true' : undefined}
              aria-current={isCurrent ? 'step' : undefined}
              title={`${str(p.title)} — ${STATE_LABEL[state] ?? state}: ${str(obj(p.gate).text)}`}
              className={clsx(
                'inline-flex items-center gap-1.5 rounded-full px-2 py-0.5',
                isCurrent ? 'bg-sunken font-semibold text-ink-primary ring-1 ring-inset ring-line-strong' : state === 'done' ? 'text-ink-secondary' : 'text-ink-tertiary',
              )}
            >
              <PhaseIcon state={state} />
              {str(p.title)}
            </span>
          </li>
        );
      })}
    </ol>
  );
}

function GateChecks({ checks }: { checks: Props[] }) {
  return (
    <ul className="space-y-0.5" data-testid="project-workflow-gate-checks">
      {checks.map((c) => (
        <li key={str(c.label)} className="flex items-baseline gap-2 text-micro" data-met={bool(c.met) ? 'true' : 'false'}>
          {bool(c.met) ? (
            <Check className="h-3 w-3 shrink-0 translate-y-0.5 text-status-ok" aria-label="met" />
          ) : (
            <Circle className={clsx('h-3 w-3 shrink-0 translate-y-0.5', c.required === false ? 'text-ink-tertiary' : 'text-status-warn')} aria-label="not met" />
          )}
          <span className="text-ink-primary">{str(c.label)}</span>
          <span className="text-ink-tertiary">
            {str(c.detail)}
            {c.required === false ? ' · not gating' : ''}
          </span>
        </li>
      ))}
    </ul>
  );
}

const GRANT_COVERS: Record<string, string> = {
  all: 'every out-of-order step',
  specs: 'spec drafting',
  plan: 'plan generation and approval',
  StartWorkRun: 'wave and work runs',
  GenerateScaffold: 'code generation',
  StartAssembly: 'assemblies',
};

/**
 * The current wave (W3): which wave of the plan is open, what unlocks the next one, and the equivalence differences
 * still to review in it.
 */
function WaveLine({ workflow }: { workflow: Props }) {
  if (!workflow.wave) return null;
  const w = obj(workflow.wave);
  const complete = str(w.status) === 'complete';
  const unreviewed = num(w.equivalenceUnreviewed);
  const mustFix = num(w.equivalenceMustFix);
  const accepted = num(w.equivalenceAccepted);
  const names = arr(w.unreviewedUnits).map((n) => String(n));
  return (
    <div className="space-y-0.5 text-micro text-ink-secondary" data-testid="project-workflow-wave" data-wave={num(w.number)} data-wave-status={str(w.status)}>
      <p>
        <span className="font-medium text-ink-primary">
          {complete ? `Every wave verified (${num(w.of)})` : `Wave ${num(w.number)} of ${num(w.of)} open`}
        </span>
        {!complete && (
          <span data-testid="project-workflow-unlock" className="text-ink-tertiary">
            {' '}
            — {str(w.unlock) || 'the last wave of the plan'}
          </span>
        )}
      </p>
      {!complete && (unreviewed > 0 || mustFix > 0 || accepted > 0) && (
        <p data-testid="project-workflow-equivalence" data-unreviewed={unreviewed} data-must-fix={mustFix} data-accepted={accepted}>
          <span className={unreviewed > 0 ? 'text-status-warn' : 'text-ink-secondary'}>
            {unreviewed === 1 ? '1 equivalence difference not reviewed' : `${unreviewed} equivalence differences not reviewed`}
          </span>
          {names.length > 0 && <span className="font-mono text-ink-tertiary"> ({names.slice(0, 5).join(', ')}{names.length > 5 ? ', …' : ''})</span>}
          {' · '}
          {mustFix} must fix · {accepted === 1 ? '1 accepted deviation' : `${accepted} accepted deviations`}
        </p>
      )}
    </div>
  );
}

/**
 * What Verify has measured in the current wave (W5): the acceptance tests from the requirements on its assembly, and how
 * many code units with an equivalence check have been compared with their source.
 */
function VerificationLine({ workflow }: { workflow: Props }) {
  const current = num(workflow.currentPhase);
  if (!workflow.verification || current < 4) return null;
  const v = obj(workflow.verification);
  const a = obj(v.acceptance);
  const e = obj(v.equivalence);
  const applicable = num(e.applicable);
  const notMeasured = num(e.notMeasured);
  const names = arr(e.notMeasuredUnits).map((n) => String(n));
  const acceptanceTone = !bool(a.gating) ? 'text-ink-tertiary' : bool(a.met) ? 'text-status-ok' : 'text-status-warn';
  return (
    <div className="space-y-0.5 text-micro text-ink-secondary" data-testid="project-workflow-verification">
      <p
        data-testid="project-workflow-acceptance"
        data-state={str(a.state)}
        data-met={bool(a.met) ? 'true' : 'false'}
        data-covered={num(a.covered)}
        data-passed={num(a.passed)}
        data-not-covered={num(a.notCovered)}
      >
        <span className="font-medium text-ink-primary">Acceptance ({str(v.scope)}):</span> <span className={acceptanceTone}>{str(a.detail)}</span>
      </p>
      <p
        data-testid="project-workflow-equivalence-measured"
        data-applicable={applicable}
        data-measured={num(e.measured)}
        data-not-measured={notMeasured}
      >
        <span className="font-medium text-ink-primary">Equivalence ({str(v.scope)}):</span>{' '}
        {applicable === 0 ? (
          <span className="text-ink-tertiary">not measured — no code unit here has an equivalence check</span>
        ) : (
          <>
            <span className={notMeasured > 0 ? 'text-status-warn' : 'text-status-ok'}>
              {num(e.measured)} of {applicable} compared{notMeasured > 0 ? `, ${notMeasured} not measured` : ''}
            </span>
            {names.length > 0 && <span className="font-mono text-ink-tertiary"> ({names.slice(0, 5).join(', ')}{notMeasured > 5 ? ', …' : ''})</span>}
            <span className="text-ink-tertiary">
              {' · '}
              {num(e.same)} same · {num(e.accepted) + num(e.mustFix) + num(e.unreviewed)} differ · {num(e.skipped)} could not be compared
              {num(e.notApplicable) > 0 ? ` · ${num(e.notApplicable)} without a check` : ''}
            </span>
          </>
        )}
      </p>
    </div>
  );
}

/**
 * The closing report (W6): the latest version, whether it still matches the project's data, and the sentence that opens
 * it. Generating one is the workflow's next action once every wave is verified.
 */
function ClosingLine({ workflow, onIntent }: { workflow: Props; onIntent?: (intent: string) => void }) {
  if (!workflow.closingReport) return null;
  const c = obj(workflow.closingReport);
  const current = bool(c.current);
  return (
    <p
      className="flex flex-wrap items-baseline gap-x-2 text-micro text-ink-secondary"
      data-testid="project-workflow-closing"
      data-version={num(c.version)}
      data-current={current ? 'true' : 'false'}
      data-complete={bool(c.complete) ? 'true' : 'false'}
    >
      <span className="font-medium text-ink-primary">Closing report version {num(c.version)}</span>
      <span>{bool(c.complete) ? 'complete' : 'interim'}</span>
      <span className={current ? 'text-ink-secondary' : 'text-status-warn'}>{current ? 'matches the current data' : 'out of date'}</span>
      <span className="text-ink-tertiary">
        {str(c.generatedBy)}, {str(c.generatedAt).slice(0, 10)}
      </span>
      {onIntent && (
        <button
          type="button"
          onClick={() => onIntent('Show the closing report')}
          data-testid="project-workflow-closing-show"
          className="rounded-sm underline underline-offset-2 hover:text-ink-primary focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-volt"
        >
          Show the closing report
        </button>
      )}
    </p>
  );
}

/** The Admin's standing overrides that are active now (W3). */
function ActiveGrants({ workflow }: { workflow: Props }) {
  const grants = arr(workflow.activeGrants).map(obj);
  if (grants.length === 0) return null;
  return (
    <ul className="space-y-0.5 text-micro text-ink-secondary" data-testid="project-workflow-grants" data-count={grants.length}>
      {grants.map((g) => (
        <li key={str(g.id)} data-testid="project-workflow-grant" data-action={str(g.action)}>
          <span className="font-medium text-status-warn">Standing override</span> for {GRANT_COVERS[str(g.action)] ?? str(g.action)} until{' '}
          {str(g.expiresAt).slice(0, 16).replace('T', ' ')} UTC — {str(g.grantedBy)}: <span className="text-ink-tertiary">{str(g.reason)}</span>
        </li>
      ))}
    </ul>
  );
}

/**
 * The workflow's own records (W2): the Admin's decision, how many times the workflow was overridden, how many code
 * units are deferred, and whether the guard blocks on this project or only logs.
 */
function WorkflowRecords({ workflow }: { workflow: Props }) {
  const decision = workflow.decision ? obj(workflow.decision) : null;
  const overrides = num(workflow.overrideCount);
  const deferred = num(workflow.deferredCount);
  const enforced = bool(workflow.enforce);
  const decidedAt = str(decision?.decidedAt).slice(0, 10);
  return (
    <p className="flex flex-wrap items-baseline gap-x-3 gap-y-0.5 text-micro text-ink-secondary" data-testid="project-workflow-records">
      <span data-testid="project-workflow-decision" data-decided={decision ? 'true' : 'false'}>
        {decision ? (
          <>
            <span className="font-medium text-ink-primary">Decision {num(decision.version, 1)}:</span> {str(decision.label)}
            <span className="text-ink-tertiary">
              {' '}
              — {str(decision.decidedBy)}
              {decidedAt ? `, ${decidedAt}` : ''}
            </span>
          </>
        ) : (
          <span className="text-ink-tertiary">No decision recorded yet</span>
        )}
      </span>
      <span data-testid="project-workflow-overrides" data-count={overrides}>
        {overrides === 1 ? '1 override' : `${overrides} overrides`}
      </span>
      <span data-testid="project-workflow-deferred" data-count={deferred}>
        {deferred === 1 ? '1 code unit deferred' : `${deferred} code units deferred`}
      </span>
      <span
        data-testid="project-workflow-enforced"
        data-enforced={enforced ? 'true' : 'false'}
        className={enforced ? 'text-ink-primary' : 'text-ink-tertiary'}
        title={enforced ? 'Out-of-order steps are refused; an Admin may override with a reason.' : 'Out-of-order steps are logged, not refused.'}
      >
        {enforced ? 'Order enforced' : 'Order logged only'}
      </span>
    </p>
  );
}

/**
 * The workflow at card, pane or page size. `onIntent` sends the next action's sentence; without it the button is
 * hidden (a static host cannot send).
 */
export function WorkflowView({
  workflow,
  size,
  onIntent,
  testid = 'workflow-card',
}: {
  workflow: Props;
  size: ArtifactSize | 'page';
  onIntent?: (intent: string) => void;
  testid?: string;
}) {
  const phases = arr(workflow.phases).map(obj);
  const current = num(workflow.currentPhase);
  const currentPhase = phases.find((p) => num(p.number) === current) ?? {};
  const gate = obj(currentPhase.gate);
  const scope = obj(workflow.scope);
  const next = obj(workflow.nextAction);
  const outside = bool(workflow.runOutsideWorkflow);
  const reasons = arr(workflow.outsideReasons).map((r) => String(r));
  const nextPhase = phases.find((p) => num(p.number) === num(next.phase));
  const full = size === 'pane';
  const perWave = current >= 4 && current <= 6 && str(scope.kind) === 'wave';

  return (
    <div
      className="space-y-3"
      data-testid={testid}
      data-current-phase={str(workflow.currentPhaseKey)}
      data-current-state={str(workflow.currentState)}
      data-run-outside={outside ? 'true' : 'false'}
    >
      <PhaseRow phases={phases} current={current} />

      <div className="space-y-1.5">
        <p className="text-caption text-ink-secondary" data-testid="project-workflow-gate">
          <span className="font-medium text-ink-primary">
            {str(workflow.currentPhaseTitle)}
            {perWave ? ` · ${str(scope.label)}` : ''}
          </span>{' '}
          <span className="text-ink-tertiary">({(STATE_LABEL[str(workflow.currentState)] ?? str(workflow.currentState)).toLowerCase()})</span> — gate:{' '}
          {str(workflow.currentGate)}
        </p>
        {size !== 'page' && <GateChecks checks={arr(gate.checks).map(obj)} />}
      </div>

      <WaveLine workflow={workflow} />

      <VerificationLine workflow={workflow} />

      <WorkflowRecords workflow={workflow} />

      <ActiveGrants workflow={workflow} />

      <ClosingLine workflow={workflow} onIntent={onIntent} />

      {outside && (
        <div className="rounded-md border border-status-warn/40 bg-status-warn/10 px-2.5 py-1.5 text-micro text-ink-secondary" data-testid="project-workflow-outside">
          <span className="font-medium text-status-warn">Run outside the workflow.</span>{' '}
          {(full ? reasons : reasons.slice(0, 1)).join(' ')}
          {!full && reasons.length > 1 && <span className="text-ink-tertiary"> (+{reasons.length - 1} more)</span>}
        </div>
      )}

      <div className="flex flex-wrap items-center gap-x-3 gap-y-1.5">
        {onIntent && str(next.sentence) && (
          <button
            type="button"
            onClick={() => onIntent(str(next.sentence))}
            data-testid="project-workflow-next"
            data-intent={str(next.sentence)}
            data-tool={str(next.tool) || undefined}
            className="inline-flex h-8 items-center gap-1.5 rounded-md bg-volt px-3 text-caption font-semibold text-on-volt transition-opacity hover:opacity-90 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-volt focus-visible:ring-offset-2 focus-visible:ring-offset-canvas"
          >
            {str(next.sentence)}
            <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
          </button>
        )}
        <span className="text-micro text-ink-tertiary" data-testid="project-workflow-why">
          {nextPhase && num(next.phase) !== current ? `${str(nextPhase.title)}: ` : ''}
          {str(next.why)}
        </span>
      </div>

      {full && (
        <div className="space-y-2 border-t border-line-subtle pt-2" data-testid="project-workflow-all-gates">
          {phases.map((p) => (
            <div key={str(p.key)} className="space-y-0.5">
              <p className="flex items-center gap-1.5 text-caption">
                <PhaseIcon state={str(p.state)} />
                <span className="font-medium text-ink-primary">
                  {num(p.number)} · {str(p.title)}
                </span>
                <span className="text-micro text-ink-tertiary">{str(p.owner)}</span>
              </p>
              <p className="pl-[18px] text-micro text-ink-secondary">{str(obj(p.gate).text)}</p>
              <div className="pl-[18px]">
                <GateChecks checks={arr(obj(p.gate).checks).map(obj)} />
              </div>
            </div>
          ))}
          {arr(workflow.waves).length > 0 && (
            <ul className="space-y-0.5" data-testid="project-workflow-waves">
              {arr(workflow.waves).map(obj).map((w) => (
                <li key={num(w.number)} className="flex items-baseline gap-2 text-micro text-ink-secondary">
                  <span className="font-mono text-ink-primary">Wave {num(w.number)}</span>
                  <span>
                    {num(w.signed)} of {num(w.units)} signed · {num(w.passing)} passing
                    {num(w.equivalenceUnreviewed) > 0 ? ` · ${num(w.equivalenceUnreviewed)} equivalence not reviewed` : ''}
                    {num(w.equivalenceNotMeasured) > 0 ? ` · ${num(w.equivalenceNotMeasured)} equivalence not measured` : ''}
                    {num(w.outOfScope) > 0 ? ` · ${num(w.outOfScope)} outside the scope` : ''}
                  </span>
                  {bool(w.verified) ? (
                    <span className="text-status-ok">verified</span>
                  ) : bool(w.unlocked) ? (
                    <span className="text-ink-primary" data-testid="project-workflow-wave-unlocked">unlocked</span>
                  ) : (
                    <span className="text-ink-tertiary" data-testid="project-workflow-wave-locked">locked</span>
                  )}
                </li>
              ))}
            </ul>
          )}
        </div>
      )}
    </div>
  );
}

export function WorkflowCard({ artifact, size, onIntent }: ArtifactRenderProps) {
  const threadActions = useThreadActions();
  return <WorkflowView workflow={artifact.props} size={size} onIntent={onIntent ?? threadActions.sendIntent} />;
}
