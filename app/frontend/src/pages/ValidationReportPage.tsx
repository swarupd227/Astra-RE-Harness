import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useEffect, useRef, useState } from 'react';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import {
  ArrowLeft,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  CircleAlert,
  CircleDashed,
  FlaskConical,
  Hammer,
  Loader2,
  RefreshCw,
  ShieldCheck,
  XCircle,
} from 'lucide-react';
import {
  api,
  type FalsifyingMetrics,
  type ValidationRun,
  type ValidationStage,
  type ValidationStatus,
} from '@/lib/api';
import { prettySchema } from '@/lib/targetStacks';
import { openRunStream } from '@/lib/conversations';
import { QualityFindingsCard } from '@/components/QualityFindings';
import { Card, CardBody, CardHeader } from '@/components/Card';
import { Badge } from '@/components/Badge';
import { Button } from '@/components/Button';
import { Skeleton } from '@/components/Skeleton';
import { ErrorBlock } from '@/components/ErrorBlock';
import { ProviderSettingsCard } from '@/components/ProviderSettingsCard';
import { PageHero } from '@/components/PageHero';

// Source languages whose EQUIVALENCE gate (CrossRuntimeValidator.cs) is
// unconditionally a smoke test — proving a reference sidecar is reachable
// and agrees with a hardcoded example, not that THIS scaffold's generated
// code behaves like the actual routine. Verified directly against that
// file's per-language dispatch. Deliberately excludes cobol/fortran-f77:
// both have a genuine (if narrow — one named routine for cobol) per-routine
// equivalence path, so greying out their button would hide a real check.
const EQUIVALENCE_SMOKE_ONLY_LANGUAGES = new Set(['delphi', 'cpp', 'vb6', 'csharp', 'vbnet']);

/**
 * Compile/Test-pack subtitles used to unconditionally say "dotnet build" /
 * "xUnit" / "dotnet test" regardless of target stack — actively wrong for
 * java-spring (mvn/JUnit) and now angular-java (mvn+npm/JUnit+jest) too.
 * Matches the actual per-stack dispatch in CompileValidator.cs /
 * TestPackValidator.cs.
 */
function compileSubtitle(targetPlatform: string | undefined): string {
  switch (targetPlatform) {
    case 'java-spring':
      return 'mvn -o test-compile (maven sidecar) against the generated package';
    case 'angular-dotnet8':
      return 'dotnet build (backend) + npm run build (frontend)';
    case 'angular-java':
      return 'mvn -o test-compile (backend) + npm run build (frontend)';
    case 'react-python':
      return 'pip install + import every module (backend) + tsc + vite build (frontend)';
    default:
      return 'dotnet build against the generated package';
  }
}

function testPackSubtitle(targetPlatform: string | undefined): string {
  switch (targetPlatform) {
    case 'java-spring':
      return 'generated JUnit fixtures per signed claim + mvn test';
    case 'angular-dotnet8':
      return 'generated xUnit + jest fixtures per signed claim + dotnet test + npm test';
    case 'angular-java':
      return 'generated JUnit + jest fixtures per signed claim + mvn test + npm test';
    case 'react-python':
      return 'generated pytest + jest fixtures per signed claim + pytest + npm test';
    default:
      return 'generated xUnit fixtures per signed claim + dotnet test';
  }
}

/**
 * Phase #2d — Post-migration validation report card.
 *
 * Surfaces three stages (COMPILE, TEST_PACK, EQUIVALENCE) for a scaffold
 * as separate badges with drill-down to the latest run's metrics + log.
 * Engineers can trigger each stage from this surface; the result is
 * persisted as a ValidationRun row server-side and the page re-fetches.
 *
 * This is the page the commit gate (Validation:CommitGateRequired)
 * points engineers at when their commit is blocked — so each stage
 * has a clear "run this now" CTA right next to its current verdict.
 */
export function ValidationReportPage() {
  const { id = '' } = useParams<{ id: string }>(); // scaffold id
  const queryClient = useQueryClient();

  const scaffold = useQuery({
    queryKey: ['scaffold', id],
    queryFn: () => api.getScaffold(id),
    enabled: !!id,
  });

  // While the fix loop runs in the background, its gate results land here as each round finishes.
  const [autoFixRunning, setAutoFixRunning] = useState(false);
  const runs = useQuery({
    queryKey: ['validation', id],
    queryFn: () => api.listValidationRuns(id),
    enabled: !!id,
    refetchInterval: autoFixRunning ? 10_000 : false,
  });

  // ScaffoldResponse doesn't carry sourceLanguage (it's on the subroutine,
  // not the scaffold) — one extra round trip to find out whether this
  // routine's EQUIVALENCE gate is smoke-only. Stays disabled==false while
  // this is still loading; a stray enabled click just runs the honest
  // smoke test server-side, so there's no correctness risk in the gap.
  const spec = useQuery({
    queryKey: ['spec-for-scaffold-validation', scaffold.data?.specId],
    queryFn: () => api.getSpec(scaffold.data!.specId),
    enabled: !!scaffold.data?.specId,
  });
  const sourceLanguage = spec.data?.subroutine?.sourceLanguage?.toLowerCase() ?? null;
  // A workbook routine generated as React + Python has the real workbook equivalence gate; other packages from these
  // languages have none yet, and the button says so in one line.
  const equivalenceDisabledReason = sourceLanguage && EQUIVALENCE_SMOKE_ONLY_LANGUAGES.has(sourceLanguage)
    && scaffold.data?.targetPlatform !== 'react-python'
    ? `Equivalence is not available for ${prettySchema(sourceLanguage)} packages on this target yet.`
    : undefined;

  const refetchRuns = () => queryClient.invalidateQueries({ queryKey: ['validation', id] });

  // ── Mutations: trigger each stage. Test-pack also regenerates first. ──
  const compile = useMutation({
    mutationFn: () => api.validateCompile(id),
    onSuccess: refetchRuns,
  });
  const testPack = useMutation({
    mutationFn: async () => {
      await api.generateTestPack(id);
      return api.validateTestPack(id);
    },
    onSuccess: refetchRuns,
  });
  // The loop's own run stream says what it is doing and how it ended — the page follows it instead of guessing with a
  // timer ("Fixing…" for 30 minutes after a loop that had already stopped).
  const [autoFixRunId, setAutoFixRunId] = useState<string | null>(null);
  const [autoFixLine, setAutoFixLine] = useState<string | null>(null);
  const [autoFixEnd, setAutoFixEnd] = useState<string | null>(null);
  const autoFix = useMutation({
    mutationFn: () => api.startAutoFix(id),
    onSuccess: (r) => {
      setAutoFixRunning(true);
      setAutoFixEnd(null);
      setAutoFixLine(null);
      setAutoFixRunId(r.runId);
    },
  });
  useEffect(() => {
    if (!autoFixRunId) return;
    let last: string | null = null;
    const close = openRunStream(
      autoFixRunId,
      0,
      (evt) => {
        if (evt.message) {
          last = evt.message;
          setAutoFixLine(evt.message);
        }
        if (evt.type === 'item' || evt.type === 'state') refetchRuns();
      },
      () => {
        setAutoFixRunning(false);
        setAutoFixEnd(last);
        refetchRuns();
      },
    );
    return close;
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [autoFixRunId]);
  const quality = useMutation({
    mutationFn: () => api.validateQuality(id),
    onSuccess: refetchRuns,
  });
  const equivalence = useMutation({
    mutationFn: () => api.validateEquivalence(id),
    onSuccess: refetchRuns,
  });
  // Phase 9.3.b — 4th gate.
  const falsifying = useMutation({
    mutationFn: () => api.validateFalsifying(id),
    onSuccess: refetchRuns,
  });

  // One action for a fresh package: build, then write + run the tests, then the quality checks — one after another so
  // the live container is not asked to build three things at once. Nothing is regenerated (that is "Fix until green").
  const [checksStep, setChecksStep] = useState<string | null>(null);
  const runChecks = useMutation({
    mutationFn: async () => {
      try {
        setChecksStep('Building the package…');
        await api.validateCompile(id);
        await refetchRuns();
        setChecksStep('Writing and running the tests…');
        await api.generateTestPack(id);
        await api.validateTestPack(id);
        await refetchRuns();
        setChecksStep('Running the quality checks…');
        await api.validateQuality(id);
      } finally {
        setChecksStep(null);
        refetchRuns();
      }
    },
  });
  // "Run the checks" on the code-generation page lands here with ?start=checks: start once, then drop the parameter so
  // a reload does not start them again.
  const [searchParams, setSearchParams] = useSearchParams();
  const startedFromLink = useRef(false);
  useEffect(() => {
    if (searchParams.get('start') !== 'checks' || startedFromLink.current || !runs.data) return;
    startedFromLink.current = true;
    const next = new URLSearchParams(searchParams);
    next.delete('start');
    setSearchParams(next, { replace: true });
    if ((runs.data.runs ?? []).length === 0) runChecks.mutate();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [searchParams, runs.data]);

  if (scaffold.isPending || runs.isPending) {
    return (
      <div className="mx-auto max-w-[1200px] space-y-4 p-4 lg:p-6">
        <Skeleton className="h-10 w-72" />
        <div className="grid grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-4">
          <Skeleton className="h-48" />
          <Skeleton className="h-48" />
          <Skeleton className="h-48" />
          <Skeleton className="h-48" />
        </div>
      </div>
    );
  }
  if (scaffold.isError) {
    return (
      <div className="mx-auto max-w-[1200px] p-4 lg:p-6">
        <ErrorBlock
          title="Could not load scaffold"
          message={scaffold.error.message}
          onRetry={() => scaffold.refetch()}
        />
      </div>
    );
  }

  const sc = scaffold.data;
  const allRuns = runs.data?.runs ?? [];
  const latestByStage = (stage: ValidationStage): ValidationRun | undefined =>
    allRuns.find((r) => r.stage === stage);

  const compileRun = latestByStage('COMPILE');
  const testPackRun = latestByStage('TEST_PACK');
  const equivalenceRun = latestByStage('EQUIVALENCE');
  const falsifyingRun = latestByStage('FALSIFYING');
  const qualityRun = latestByStage('QUALITY');
  // The fix loop's rounds run the quality rules without the AI reviewer, so the newest QUALITY run may carry no AI
  // review; the card then also shows the most recent run that had one (runs are newest-first).
  const lastAiReviewRun = allRuns.find(
    (r) => r.stage === 'QUALITY' && (r.metrics as { aiReview?: { status?: string } } | null)?.aiReview?.status === 'reviewed',
  );

  // Quality counts once it has run; a package from before the gate existed is judged on the other four.
  const overall = computeOverall([compileRun, testPackRun, equivalenceRun, falsifyingRun, ...(qualityRun ? [qualityRun] : [])]);

  return (
    <div className="mx-auto max-w-[1200px] space-y-6 p-4 lg:p-6 fadeup">
      <PageHero
        eyebrow={
          <span className="inline-flex items-center gap-3">
            <Link
              to={`/scaffolds/${id}`}
              className="inline-flex items-center gap-1 text-ink-tertiary hover:text-ink-primary"
            >
              <ArrowLeft className="h-3.5 w-3.5" aria-hidden="true" /> Back to package
            </Link>
            <span aria-hidden="true">·</span>
            Post-migration validation
          </span>
        }
        title="Validation report"
        lead="Four independent gates run against the generated scaffold: buildability, claim-mapped test coverage, cross-runtime equivalence to the original source, and a property-based search for falsifying inputs against the signed spec. All four must be green before the scaffold can be committed. A fifth check reads the code itself for security problems, coding-standard breaches and maintainability issues."
        actions={
          <div className="flex flex-wrap items-center justify-end gap-2">
            {(allRuns.length === 0 || runChecks.isPending) && (
              <Button
                variant="secondary"
                onClick={() => runChecks.mutate()}
                disabled={runChecks.isPending || autoFixRunning}
                title="Build the package, write and run its tests, then run the quality checks — once, without regenerating anything."
                data-testid="run-checks"
              >
                {runChecks.isPending && <Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" />}
                {runChecks.isPending ? 'Running the checks…' : 'Run the checks'}
              </Button>
            )}
            {overall !== 'all-green' && (
              <Button
                variant="primary"
                onClick={() => autoFix.mutate()}
                disabled={autoFix.isPending || autoFixRunning}
                title="Run compile, the claim tests and the quality checks; regenerate with every failure in hand and run them again, until all pass or the allowed rounds are used."
                data-testid="fix-until-green"
              >
                {(autoFix.isPending || autoFixRunning) && <Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" />}
                {autoFixRunning ? 'Fixing…' : 'Fix until green'}
              </Button>
            )}
            <OverallBadge verdict={overall} />
          </div>
        }
      />

      {scaffold.data?.llmCall && (
        <ProviderSettingsCard
          override={{
            provider: scaffold.data.llmCall.provider,
            model: scaffold.data.llmCall.model,
            configVersion: scaffold.data.llmCall.providerConfigVersion,
            promptId: scaffold.data.llmCall.promptTemplateId,
            promptVersion: scaffold.data.llmCall.promptTemplateVersion,
            promptContext: `${scaffold.data.targetPlatform} scaffold`,
          }}
        />
      )}

      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-4">
        <StageCard
          title="Compile"
          subtitle={compileSubtitle(scaffold.data?.targetPlatform)}
          icon={<Hammer className="h-5 w-5" aria-hidden="true" />}
          run={compileRun}
          onRun={() => compile.mutate()}
          isRunning={compile.isPending}
          errorMessage={compile.error?.message}
          runLabel="Run compile"
        />
        <StageCard
          title="Test pack"
          subtitle={testPackSubtitle(scaffold.data?.targetPlatform)}
          icon={<ShieldCheck className="h-5 w-5" aria-hidden="true" />}
          run={testPackRun}
          onRun={() => testPack.mutate()}
          isRunning={testPack.isPending}
          errorMessage={testPack.error?.message}
          runLabel={testPackRun ? 'Regenerate + run' : 'Write tests + run'}
        />
        <StageCard
          title="Equivalence"
          subtitle="reference compile + run vs. scaffold output, byte-compared"
          icon={<CheckCircle2 className="h-5 w-5" aria-hidden="true" />}
          run={equivalenceRun}
          onRun={() => equivalence.mutate()}
          isRunning={equivalence.isPending}
          errorMessage={equivalence.error?.message}
          runLabel="Run equivalence"
          disabledReason={equivalenceDisabledReason}
        />
        <StageCard
          title="Falsifying"
          subtitle="Hypothesis-driven counterexample search per signed-spec invariant"
          icon={<FlaskConical className="h-5 w-5" aria-hidden="true" />}
          run={falsifyingRun}
          onRun={() => falsifying.mutate()}
          isRunning={falsifying.isPending}
          errorMessage={falsifying.error?.message}
          runLabel="Run 4th gate"
        />
      </div>

      {checksStep && (
        <p className="rounded-md border border-volt/40 bg-volt/10 px-4 py-2 text-body text-ink-primary" data-testid="checks-progress">
          {checksStep} Results appear on the cards as each check finishes.
        </p>
      )}
      {runChecks.error && <p className="text-caption text-status-fail">{runChecks.error.message}</p>}

      {autoFixRunning && (
        <div className="rounded-md border border-volt/40 bg-volt/10 px-4 py-2 text-body text-ink-primary" data-testid="autofix-running">
          <p>
            The fix loop is running: each round regenerates the code with every failure in hand and runs compile, the claim tests and the quality checks again. Results appear below as each round finishes.
          </p>
          {autoFixLine && <p className="mt-1 text-caption text-ink-secondary" data-testid="autofix-progress">{autoFixLine}</p>}
        </div>
      )}
      {!autoFixRunning && autoFixEnd && (
        <p className="rounded-md border border-line-subtle bg-raised px-4 py-2 text-body text-ink-primary" data-testid="autofix-result">
          Fix loop finished: {autoFixEnd}
        </p>
      )}
      {autoFix.error && <p className="text-caption text-status-fail">{autoFix.error.message}</p>}

      <QualityFindingsCard
        run={qualityRun}
        aiReviewRun={lastAiReviewRun}
        onRun={() => quality.mutate()}
        isRunning={quality.isPending}
        errorMessage={quality.error?.message}
      />

      <Card>
        <CardHeader
          title="All runs"
          description={`${allRuns.length} validation run${allRuns.length === 1 ? '' : 's'} on scaffold ${sc.id.slice(0, 8)}`}
        />
        <CardBody className="p-0">
          {allRuns.length === 0 ? (
            <div className="px-6 py-8 text-center text-body text-ink-tertiary">
              No validation runs yet. Use the cards above to start.
            </div>
          ) : (
            <ul className="divide-y divide-line-subtle">
              {allRuns.map((r) => <RunRow key={r.id} run={r} />)}
            </ul>
          )}
        </CardBody>
      </Card>
    </div>
  );
}

// ────────────────────────────────────────────────────────────────────────
// Per-stage card with verdict, summary, metrics, drill-in to log
// ────────────────────────────────────────────────────────────────────────

function StageCard({
  title,
  subtitle,
  icon,
  run,
  onRun,
  isRunning,
  errorMessage,
  runLabel,
  disabledReason,
}: {
  title: string;
  subtitle: string;
  icon: React.ReactNode;
  run: ValidationRun | undefined;
  onRun: () => void;
  isRunning: boolean;
  errorMessage: string | undefined;
  runLabel: string;
  /** When set, the run button is disabled and this explains why — e.g.
   * "smoke test only for this source language" — rather than letting an
   * engineer trigger a check whose PASSED badge could be misread as a
   * stronger guarantee than it actually gives. */
  disabledReason?: string;
}) {
  const [expanded, setExpanded] = useState(false);
  return (
    <Card
      className={`border-l-2 ${edgeColorClass(run?.status)} transition-colors duration-fast`}
      data-testid={`validation-card-${title.toLowerCase().replace(/\s+/g, '-')}`}
    >
      <CardBody className="space-y-4">
        <div className="flex items-start justify-between gap-3">
          <div className="flex items-start gap-3">
            <span className="mt-0.5 flex h-9 w-9 items-center justify-center rounded-md bg-volt/10 text-volt-ink">
              {icon}
            </span>
            <div>
              <h2 className="text-h-md font-semibold text-ink-primary">{title}</h2>
              <p className="mt-0.5 text-caption text-ink-tertiary">{subtitle}</p>
            </div>
          </div>
          <StatusGlyph status={run?.status} />
        </div>

        <div>
          <StatusBadge status={run?.status} />
          <p className="mt-2 text-body text-ink-secondary">
            {run?.summary ?? 'No run yet. Trigger one to see the verdict.'}
          </p>
          {run?.completedAt && (
            <p className="mt-1 font-mono text-caption text-ink-tertiary">
              Last run {new Date(run.completedAt).toLocaleString()}
            </p>
          )}
        </div>

        {run?.metrics && (
          <button
            type="button"
            onClick={() => setExpanded((e) => !e)}
            className="-mx-2 flex w-full items-center justify-between rounded px-2 py-1 text-caption text-ink-secondary hover:bg-sunken"
          >
            <span>{expanded ? 'Hide metrics' : 'Show metrics'}</span>
            {expanded
              ? <ChevronDown className="h-3.5 w-3.5" aria-hidden="true" />
              : <ChevronRight className="h-3.5 w-3.5" aria-hidden="true" />}
          </button>
        )}
        {expanded && run?.metrics && (
          run.stage === 'FALSIFYING'
            ? <FalsifyingDetail metrics={run.metrics as unknown as FalsifyingMetrics} />
            : (run.metrics as { mode?: string }).mode === 'per-vector' && Array.isArray((run.metrics as { vectors?: unknown }).vectors)
            ? <EquivalenceVectorsDetail metrics={run.metrics as unknown as EquivalenceVectorMetrics} />
            : (run.metrics as { mode?: string }).mode === 'workbook' && Array.isArray((run.metrics as { vectors?: unknown }).vectors)
            ? <WorkbookEquivalenceDetail metrics={run.metrics as unknown as WorkbookEquivalenceMetrics} />
            : (
              <pre className="overflow-x-auto rounded-sm bg-sunken px-3 py-2 font-mono text-caption text-ink-secondary">
                {JSON.stringify(run.metrics, null, 2)}
              </pre>
            )
        )}

        {errorMessage && (
          <p className="rounded-sm bg-status-fail/10 px-3 py-2 text-caption text-status-failed">
            {errorMessage}
          </p>
        )}

        <div className="flex items-center justify-between gap-2">
          <Button
            variant={run?.status === 'PASSED' ? 'ghost' : 'primary'}
            onClick={onRun}
            disabled={isRunning || !!disabledReason}
            loading={isRunning}
            title={disabledReason}
          >
            <RefreshCw className="h-4 w-4" aria-hidden="true" />
            {runLabel}
          </Button>
          {run?.id && <LogLink runId={run.id} />}
        </div>
        {disabledReason && (
          <p className="text-caption text-ink-tertiary">{disabledReason}</p>
        )}
      </CardBody>
    </Card>
  );
}

// ────────────────────────────────────────────────────────────────────────
// PHP track P7 — per-vector EQUIVALENCE drilldown
// ────────────────────────────────────────────────────────────────────────

type EquivalenceVector = {
  id: string;
  source: string;
  label: string;
  inputs: unknown;
  request?: unknown;
  status: string;
  reason: string;
  diff?: string | null;
  notes?: string[];
};

type EquivalenceVectorMetrics = {
  routine: string;
  javaTarget?: { className: string; method: string; why?: string };
  php?: { version?: string };
  vectorCount: number;
  passed: number;
  failed: number;
  skipped: number;
  errored: number;
  vectors: EquivalenceVector[];
};

/** Each input vector the source routine and the generated code were run on, with its verdict and reason. */
function EquivalenceVectorsDetail({ metrics }: { metrics: EquivalenceVectorMetrics }) {
  const tone = (s: string) =>
    s === 'PASSED' ? 'text-status-passed' : s === 'FAILED' || s === 'ERRORED' ? 'text-status-failed' : 'text-ink-tertiary';
  return (
    <div className="space-y-3 rounded-sm bg-sunken px-3 py-3" data-testid="equivalence-vectors">
      <p className="text-caption text-ink-secondary">
        PHP <span className="font-mono">{metrics.routine}</span>
        {metrics.php?.version ? ` (php ${metrics.php.version})` : ''} against Java{' '}
        <span className="font-mono">
          {metrics.javaTarget ? `${metrics.javaTarget.className.split('.').pop()}.${metrics.javaTarget.method}` : '—'}
        </span>
        {' · '}
        {metrics.passed} passed · {metrics.failed} failed · {metrics.skipped} skipped
        {metrics.errored > 0 ? ` · ${metrics.errored} errored` : ''}
      </p>
      <ul className="space-y-2">
        {metrics.vectors.map((v) => (
          <li key={v.id} className="rounded-sm border border-line px-2 py-1.5" data-testid={`equivalence-vector-${v.id}`}>
            <div className="flex flex-wrap items-baseline gap-2 text-caption">
              <span className={`font-mono font-semibold ${tone(v.status)}`}>{v.status}</span>
              <span className="font-mono text-ink-secondary">{v.id}</span>
              <span className="text-ink-tertiary">{v.source} · {v.label}</span>
            </div>
            <p className="mt-1 break-all font-mono text-caption text-ink-secondary">
              {JSON.stringify(v.inputs)}
              {v.request ? ` · request ${JSON.stringify(v.request)}` : ''}
            </p>
            <p className="mt-1 text-caption text-ink-secondary">{v.reason}</p>
            {v.diff && <p className="mt-0.5 font-mono text-caption text-status-failed">{v.diff}</p>}
            {(v.notes ?? []).map((n, i) => (
              <p key={i} className="mt-0.5 text-caption text-ink-tertiary">{n}</p>
            ))}
          </li>
        ))}
      </ul>
    </div>
  );
}

// ────────────────────────────────────────────────────────────────────────
// Workbook EQUIVALENCE drilldown: the workbook and its React + Python package, case by case
// ────────────────────────────────────────────────────────────────────────

type WorkbookCheck = { kind: string; what: string; passed: boolean; detail: string };

type WorkbookEquivalenceMetrics = {
  routine: string;
  workbook?: string;
  live?: boolean;
  vectorCount: number;
  passed: number;
  failed: number;
  skipped: number;
  vectors: { id: string; label: string; asSaved?: boolean; inputs: unknown; status: string; reason: string; checks: WorkbookCheck[] }[];
};

/** Each case the workbook and the package were run on: what changed, the verdict, and every check with its numbers. */
function WorkbookEquivalenceDetail({ metrics }: { metrics: WorkbookEquivalenceMetrics }) {
  const tone = (s: string) =>
    s === 'PASSED' ? 'text-status-passed' : s === 'FAILED' || s === 'ERRORED' ? 'text-status-failed' : 'text-ink-tertiary';
  return (
    <div className="space-y-3 rounded-sm bg-sunken px-3 py-3" data-testid="workbook-equivalence">
      <p className="text-caption text-ink-secondary">
        <span className="font-mono">{metrics.routine}</span>
        {metrics.workbook ? <> in <span className="font-mono">{metrics.workbook}</span></> : null} against its React + Python package
        {' · '}
        {metrics.live ? 'outside calls sent to the real service' : 'outside calls answered by the gate'}
        {' · '}
        {metrics.passed} passed · {metrics.failed} failed · {metrics.skipped} skipped
      </p>
      <ul className="space-y-2">
        {metrics.vectors.map((v) => (
          <li key={v.id} className="rounded-sm border border-line px-2 py-1.5" data-testid={`workbook-case-${v.id}`}>
            <div className="flex flex-wrap items-baseline gap-2 text-caption">
              <span className={`font-mono font-semibold ${tone(v.status)}`}>{v.status}</span>
              <span className="font-mono text-ink-secondary">{v.id}</span>
              <span className="text-ink-primary">{v.label}</span>
            </div>
            <ul className="mt-1 space-y-0.5">
              {v.checks.map((c, i) => (
                <li key={i} className="text-caption">
                  <span className={`font-mono ${c.passed ? 'text-status-passed' : 'text-status-failed'}`}>{c.passed ? 'agrees' : 'differs'}</span>
                  <span className="text-ink-tertiary"> {c.kind} </span>
                  <span className="font-mono text-ink-secondary">{c.what}</span>
                  <span className="text-ink-secondary">: {c.detail}</span>
                </li>
              ))}
              {v.checks.length === 0 && <li className="text-caption text-ink-tertiary">{v.reason}</li>}
            </ul>
          </li>
        ))}
      </ul>
    </div>
  );
}

// ────────────────────────────────────────────────────────────────────────
// Phase 9.3.d — Falsifying-gate drilldown
// ────────────────────────────────────────────────────────────────────────

/**
 * Per-claim breakdown of a FALSIFYING ValidationRun's metrics. The 4th
 * gate's verdict means little without seeing which claims were exercised
 * and which (if any) were falsified — this panel substitutes for the
 * generic JSON.stringify dump that the other 3 gates fall back to.
 *
 * Shadow-mode runs (v1) carry `mode: "shadow"` in their metrics; we
 * surface this as a small inline badge so engineers know the gate
 * exercised Hypothesis end-to-end but did NOT yet compare ref vs
 * candidate binaries. v1.1 will swap in real comparison and drop the
 * shadow indicator.
 */
function FalsifyingDetail({ metrics }: { metrics: FalsifyingMetrics }) {
  const perClaim = metrics.perClaim ?? [];
  const isShadow = metrics.mode === 'shadow';
  return (
    <div className="space-y-3 rounded-sm bg-sunken px-3 py-3">
      <div className="flex flex-wrap items-center gap-2 text-caption">
        {isShadow ? <ShadowModeBadge /> : <LiveModeBadge />}
        <span className="font-mono text-ink-secondary">
          {metrics.claimsExercised} claim{metrics.claimsExercised === 1 ? '' : 's'} exercised
        </span>
        <span className="text-ink-tertiary">·</span>
        <span className="font-mono text-ink-secondary">
          {metrics.totalExamplesTried} total examples
        </span>
        {typeof metrics.totalElapsedMs === 'number' && (
          <>
            <span className="text-ink-tertiary">·</span>
            <span className="font-mono text-ink-secondary">
              {Math.round(metrics.totalElapsedMs / 100) / 10}s
            </span>
          </>
        )}
      </div>

      {perClaim.length === 0 ? (
        <p className="text-caption text-ink-tertiary">
          No claims carry generatorHints on this signed spec. Re-extract with a
          property-test-aware prompt to populate the 4th gate.
        </p>
      ) : (
        <ul className="space-y-2">
          {perClaim.map((c) => <FalsifyingClaimRow key={c.claimId} claim={c} />)}
        </ul>
      )}
    </div>
  );
}

function FalsifyingClaimRow({ claim }: { claim: FalsifyingMetrics['perClaim'][number] }) {
  const isFalsified = claim.falsifying !== null;
  const isSkipped = claim.skipReason !== null;
  const tone: 'success' | 'failed' | 'neutral' | 'draft' =
    isFalsified ? 'failed' :
    isSkipped ? 'neutral' :
    claim.timedOut ? 'draft' :
    'success';
  const verdict =
    isFalsified ? 'Falsifying example found' :
    isSkipped ? `Skipped · ${claim.skipReason}` :
    claim.timedOut ? `Timed out at ${claim.examplesTried} examples` :
    `${claim.examplesTried} examples · no counterexample`;

  return (
    <li
      className="rounded-sm border border-line-subtle bg-raised px-3 py-2"
      data-testid={`falsifying-claim-${claim.claimId}`}
    >
      <div className="flex flex-wrap items-center gap-2">
        <Badge tone={tone}>{claim.claimId}</Badge>
        <span className="font-mono text-caption text-ink-secondary">{verdict}</span>
        {claim.elapsedMs > 0 && (
          <span className="ml-auto font-mono text-caption text-ink-tertiary">
            {Math.round(claim.elapsedMs)}ms
            {claim.callbackErrors > 0 && ` · ${claim.callbackErrors} callback errors`}
          </span>
        )}
      </div>
      {isFalsified && (
        <div className="mt-2 space-y-1">
          <p className="text-caption text-ink-tertiary">Minimal counterexample:</p>
          <pre className="overflow-x-auto rounded-sm bg-sunken px-2 py-1 font-mono text-caption text-ink-primary">
            {JSON.stringify(claim.falsifying, null, 2)}
          </pre>
          {(claim.refOutput || claim.candOutput) && (
            <div className="mt-2 grid grid-cols-1 gap-2 sm:grid-cols-2">
              <div>
                <p className="text-caption text-ink-tertiary">Reference output</p>
                <pre className="overflow-x-auto rounded-sm bg-sunken px-2 py-1 font-mono text-caption text-ink-primary">
                  {claim.refOutput ?? '(none)'}
                </pre>
              </div>
              <div>
                <p className="text-caption text-ink-tertiary">Candidate output</p>
                <pre className="overflow-x-auto rounded-sm bg-sunken px-2 py-1 font-mono text-caption text-status-failed">
                  {claim.candOutput ?? '(none)'}
                </pre>
              </div>
            </div>
          )}
        </div>
      )}
    </li>
  );
}

function ShadowModeBadge() {
  return (
    <span
      className="inline-flex items-center gap-1 rounded-sm bg-volt/10 px-2 py-0.5 font-mono text-caption text-status-draft"
      title="Sidecar exercised Hypothesis end-to-end, but candidate-binary comparison is not yet wired. Verdicts are based on the reference path only."
      data-testid="falsifying-shadow-mode"
    >
      shadow mode v1
    </span>
  );
}

/**
 * Phase 9.5 — shown on FALSIFYING runs whose metrics.mode === 'live'.
 * Live mode means the validator pre-compiled both a reference binary
 * and a candidate binary, then drove both with each Hypothesis-generated
 * input and compared outputs. Falsifying examples in this mode are
 * real semantic disagreements, not artefacts of the harness.
 */
function LiveModeBadge() {
  return (
    <span
      className="inline-flex items-center gap-1 rounded-sm bg-status-ok/10 px-2 py-0.5 font-mono text-caption text-status-review"
      title="Validator compiled both a reference binary and the candidate, then drove both with each Hypothesis-generated input and compared outputs. Falsifiers in this mode are real semantic disagreements."
      data-testid="falsifying-live-mode"
    >
      live mode
    </span>
  );
}

// ────────────────────────────────────────────────────────────────────────
// Run history row + log fetcher
// ────────────────────────────────────────────────────────────────────────

function RunRow({ run }: { run: ValidationRun }) {
  return (
    <li className="flex flex-wrap items-center gap-3 px-6 py-3">
      <StatusBadge status={run.status} />
      <span className="font-mono text-caption text-ink-tertiary">
        {run.stage}
      </span>
      <span className="min-w-0 flex-1 truncate text-body text-ink-secondary">
        {run.summary}
      </span>
      <span className="font-mono text-caption text-ink-tertiary">
        {new Date(run.startedAt).toLocaleString()}
      </span>
      <LogLink runId={run.id} />
    </li>
  );
}

function LogLink({ runId }: { runId: string }) {
  const [open, setOpen] = useState(false);
  const log = useQuery({
    queryKey: ['validation-log', runId],
    queryFn: () => api.getValidationRunLog(runId),
    enabled: open,
  });
  return (
    <>
      <button
        type="button"
        onClick={() => setOpen(true)}
        className="text-caption font-medium text-volt-ink hover:underline"
      >
        View log
      </button>
      {open && (
        <div
          className="fixed inset-0 z-50 flex items-center justify-center"
          role="dialog"
          aria-modal="true"
          aria-labelledby="validation-log-title"
          onClick={() => setOpen(false)}
        >
          <div className="absolute inset-0 bg-black/60 backdrop-blur-sm" />
          <div
            className="relative max-h-[80vh] w-[900px] max-w-[92vw] overflow-hidden rounded-lg border border-line-subtle bg-raised shadow-e3"
            onClick={(e) => e.stopPropagation()}
          >
            <header className="flex items-center justify-between border-b border-line-subtle px-6 py-3">
              <h3 id="validation-log-title" className="text-h-sm font-semibold text-ink-primary">Validation log</h3>
              <button
                type="button"
                onClick={() => setOpen(false)}
                className="text-caption text-ink-tertiary hover:text-ink-primary"
              >
                Close
              </button>
            </header>
            <div className="max-h-[68vh] overflow-auto bg-sunken px-6 py-4">
              {log.isPending ? (
                <Skeleton className="h-64 w-full" />
              ) : log.isError ? (
                <p className="text-body text-status-failed">{log.error.message}</p>
              ) : (
                <pre className="whitespace-pre-wrap font-mono text-caption text-ink-secondary">
                  {log.data}
                </pre>
              )}
            </div>
          </div>
        </div>
      )}
    </>
  );
}

// ────────────────────────────────────────────────────────────────────────
// Status helpers
// ────────────────────────────────────────────────────────────────────────

function StatusGlyph({ status }: { status: ValidationStatus | undefined }) {
  if (!status) return <CircleDashed className="h-5 w-5 text-ink-tertiary" aria-hidden="true" />;
  if (status === 'RUNNING')
    return <Loader2 className="h-5 w-5 animate-spin text-volt-ink" aria-hidden="true" />;
  if (status === 'PASSED')
    return <CheckCircle2 className="h-5 w-5 text-status-review" aria-hidden="true" />;
  if (status === 'FAILED')
    return <XCircle className="h-5 w-5 text-status-failed" aria-hidden="true" />;
  if (status === 'ERRORED')
    return <CircleAlert className="h-5 w-5 text-status-failed" aria-hidden="true" />;
  return <CircleDashed className="h-5 w-5 text-ink-tertiary" aria-hidden="true" />;
}

function StatusBadge({ status }: { status: ValidationStatus | undefined }) {
  if (!status) return <Badge tone="neutral">No run yet</Badge>;
  if (status === 'PASSED') return <Badge tone="success">Passed</Badge>;
  if (status === 'FAILED') return <Badge tone="failed">Failed</Badge>;
  if (status === 'ERRORED') return <Badge tone="failed">Errored</Badge>;
  if (status === 'RUNNING') return <Badge tone="draft">Running</Badge>;
  return <Badge tone="neutral">{status}</Badge>;
}

function edgeColorClass(status: ValidationStatus | undefined): string {
  if (status === 'PASSED') return 'border-l-status-review';
  if (status === 'FAILED' || status === 'ERRORED') return 'border-l-status-failed';
  if (status === 'RUNNING') return 'border-l-status-draft';
  return 'border-l-transparent';
}

function OverallBadge({
  verdict,
}: {
  verdict: 'all-green' | 'partial' | 'red' | 'none';
}) {
  if (verdict === 'all-green')
    return (
      <span className="inline-flex items-center gap-2 rounded-md bg-status-ok/10 px-4 py-2 text-h-sm font-semibold text-status-review">
        <CheckCircle2 className="h-5 w-5" aria-hidden="true" /> All 4 gates green — commit-ready
      </span>
    );
  if (verdict === 'red')
    return (
      <span className="inline-flex items-center gap-2 rounded-md bg-status-fail/10 px-4 py-2 text-h-sm font-semibold text-status-failed">
        <XCircle className="h-5 w-5" aria-hidden="true" /> Blocked — fix the red gates
      </span>
    );
  if (verdict === 'partial')
    return (
      <span className="inline-flex items-center gap-2 rounded-md bg-volt/10 px-4 py-2 text-h-sm font-semibold text-status-draft">
        <CircleDashed className="h-5 w-5" aria-hidden="true" /> Some gates pending
      </span>
    );
  return (
    <span className="inline-flex items-center gap-2 rounded-md bg-sunken px-4 py-2 text-h-sm font-semibold text-ink-secondary">
      <CircleDashed className="h-5 w-5" aria-hidden="true" /> No runs yet
    </span>
  );
}

function computeOverall(
  runs: (ValidationRun | undefined)[],
): 'all-green' | 'partial' | 'red' | 'none' {
  if (runs.every((r) => !r)) return 'none';
  if (runs.some((r) => r && (r.status === 'FAILED' || r.status === 'ERRORED'))) return 'red';
  if (runs.every((r) => r && r.status === 'PASSED')) return 'all-green';
  return 'partial';
}
