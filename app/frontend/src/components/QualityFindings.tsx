import { formatState } from '@/workspace/format';
import { useEffect, useMemo, useState } from 'react';
import { Loader2, ShieldAlert, Sparkles } from 'lucide-react';
import {
  API_BASE,
  ApiError,
  api,
  getPersona,
  type QualityCategory,
  type QualityDecision,
  type QualityDecisionKind,
  type QualityFinding,
  type QualityMetrics,
  type QualitySeverity,
  type QualityTriage,
  type ValidationRun,
} from '@/lib/api';
import { Card, CardBody } from '@/components/Card';
import { withToken } from '@/lib/auth';
import { Badge } from '@/components/Badge';
import { Button } from '@/components/Button';

const SEVERITIES: QualitySeverity[] = ['blocker', 'critical', 'major', 'minor', 'info'];
const CATEGORIES: { id: QualityCategory | 'all'; label: string }[] = [
  { id: 'all', label: 'All' },
  { id: 'security', label: 'Security' },
  { id: 'standards', label: 'Coding standards' },
  { id: 'maintainability', label: 'Maintainability' },
  { id: 'review', label: 'Spec & correctness' },
];

const TOOL_LABELS: Record<string, string> = {
  spotbugs: 'SpotBugs + FindSecBugs',
  pmd: 'PMD',
  checkstyle: 'Checkstyle',
  ruff: 'ruff',
  bandit: 'bandit',
  dependencies: 'Known vulnerabilities (OSV.dev)',
  'java-tools': 'Java tools',
  'python-tools': 'Python tools',
  eslint: 'ESLint',
  'js-tools': 'ESLint',
  'dotnet-analyzers': '.NET analyzers',
};

const RECOMMENDATION: Record<string, { label: string; className: string }> = {
  fix: { label: 'Fix it', className: 'bg-status-fail/15 text-status-fail' },
  'accept-risk': { label: 'Could accept the risk', className: 'bg-status-warn/15 text-status-warn' },
  'likely-false-positive': { label: 'Likely a false positive', className: 'bg-status-info/15 text-status-info' },
};

type TriageItem = QualityTriage['items'][number];

const SEVERITY_TEXT: Record<QualitySeverity, string> = {
  blocker: 'text-status-fail',
  critical: 'text-status-fail',
  major: 'text-status-warn',
  minor: 'text-ink-secondary',
  info: 'text-ink-tertiary',
};

/**
 * The QUALITY gate on the validation report: a verdict line, counts by severity, and the findings grouped by
 * category — each with where it is, why it matters and how to fix it. Blocker and critical findings fail the gate.
 */
export function QualityFindingsCard({
  run,
  aiReviewRun,
  onRun,
  isRunning,
  errorMessage,
}: {
  run: ValidationRun | undefined;
  /** The most recent QUALITY run that included the AI review — shown when `run` itself has none. */
  aiReviewRun?: ValidationRun;
  onRun: () => void;
  isRunning: boolean;
  errorMessage: string | undefined;
}) {
  const latest = (run?.metrics ?? null) as QualityMetrics | null;
  const earlierAi = !latest?.aiReview && aiReviewRun && aiReviewRun.id !== run?.id
    ? (aiReviewRun.metrics as QualityMetrics | null)
    : null;
  // The rule findings come from the latest run; the AI findings from the latest run that had a review.
  const metrics: QualityMetrics | null = latest && earlierAi
    ? {
        ...latest,
        aiReview: earlierAi.aiReview ?? null,
        findings: [...latest.findings, ...earlierAi.findings.filter((f) => f.source === 'ai')],
        total: latest.total + earlierAi.findings.filter((f) => f.source === 'ai').length,
        bySeverity: Object.fromEntries(
          Object.entries(latest.bySeverity).map(([k, v]) => [k, v + earlierAi.findings.filter((f) => f.source === 'ai' && f.severity === k).length]),
        ) as QualityMetrics['bySeverity'],
        byCategory: Object.fromEntries(
          Object.entries(latest.byCategory).map(([k, v]) => [k, v + earlierAi.findings.filter((f) => f.source === 'ai' && f.category === k).length]),
        ) as QualityMetrics['byCategory'],
      }
    : latest;
  const [category, setCategory] = useState<QualityCategory | 'all'>('all');
  const [open, setOpen] = useState<string | null>(null);
  const persona = getPersona();
  const canDecide = persona === 'sme' || persona === 'admin';
  const [triage, setTriage] = useState<QualityTriage | null>(null);
  const [triaging, setTriaging] = useState(false);
  const [triageError, setTriageError] = useState<string | null>(null);
  const [decisions, setDecisions] = useState<QualityDecision[]>([]);
  const runId = run?.id;
  const scaffoldId = run?.scaffoldId;

  // The run's latest triage (if someone asked for one) and the decisions made since, so a row shows both.
  useEffect(() => {
    setTriage(null);
    if (!runId) return;
    let live = true;
    api.getQualityTriage(runId).then((t) => live && setTriage(t)).catch(() => undefined);
    return () => {
      live = false;
    };
  }, [runId]);
  const reloadDecisions = () => {
    if (!scaffoldId) return;
    api.listQualityDecisions(scaffoldId).then((r) => setDecisions(r.decisions)).catch(() => undefined);
  };
  useEffect(reloadDecisions, [scaffoldId]);

  const explain = async () => {
    if (!runId) return;
    setTriaging(true);
    setTriageError(null);
    try {
      setTriage(await api.triageQualityRun(runId));
    } catch (e) {
      setTriageError(e instanceof ApiError ? e.message : 'The findings could not be explained.');
    } finally {
      setTriaging(false);
    }
  };
  const triageByKey = useMemo(() => new Map((triage?.items ?? []).map((i) => [i.findingKey, i])), [triage]);
  const activeByKey = useMemo(
    () => new Map(decisions.filter((d) => !d.revokedAt).map((d) => [d.findingKey, d])),
    [decisions],
  );
  const findings = useMemo(
    () => (metrics?.findings ?? []).filter((f) => category === 'all' || f.category === category),
    [metrics, category],
  );
  const edge =
    run?.status === 'PASSED' ? 'border-l-status-ok' : run?.status === 'FAILED' || run?.status === 'ERRORED' ? 'border-l-status-fail' : 'border-l-line-subtle';

  return (
    <Card className={`border-l-2 ${edge}`} data-testid="validation-card-quality">
      <CardBody className="space-y-4">
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div className="flex items-start gap-3">
            <span className="mt-0.5 flex h-9 w-9 items-center justify-center rounded-md bg-volt/10 text-volt-ink">
              <ShieldAlert className="h-5 w-5" aria-hidden="true" />
            </span>
            <div>
              <h2 className="text-h-md font-semibold text-ink-primary">Quality</h2>
              <p className="mt-0.5 text-caption text-ink-tertiary">
                Security, coding standards and maintainability · blocker and critical findings fail the gate
              </p>
            </div>
          </div>
          <div className="flex items-center gap-2">
            {run && (
              <Badge tone={run.status === 'PASSED' ? 'signed' : run.status === 'RUNNING' ? 'draft' : 'failed'}>
                {formatState(run.status)}
              </Badge>
            )}
            <Button variant="secondary" onClick={onRun} disabled={isRunning} data-testid="run-quality">
              {isRunning && <Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" />}
              {run ? 'Run again' : 'Run quality checks'}
            </Button>
          </div>
        </div>

        {errorMessage && <p className="text-caption text-status-fail">{errorMessage}</p>}

        {!run ? (
          <p className="text-body text-ink-tertiary">
            Not run yet. The check reads the generated package for secrets, injection-prone queries, unsafe calls,
            disabled certificate checks and open CORS, and for the coding standards a reviewer raises first.
          </p>
        ) : (
          <>
            <p className="text-body text-ink-secondary" data-testid="quality-summary">{run.summary}</p>
            {metrics?.tools && Object.keys(metrics.tools).length > 0 && (
              <p className="font-mono text-caption text-ink-tertiary" data-testid="quality-tools">
                {Object.entries(metrics.tools)
                  .filter(([name]) => name !== 'compile')
                  .map(([name, t]) => (t.ok ? `${TOOL_LABELS[name] ?? name} ${t.count}` : `${TOOL_LABELS[name] ?? name} did not run`))
                  .join(' · ')}
              </p>
            )}
            {metrics?.sbom && run && (
              <a
                href={withToken(`${API_BASE}/api/v1/scaffolds/${run.scaffoldId}/sbom`)}
                target="_blank"
                rel="noreferrer"
                className="inline-block text-caption text-ink-secondary underline decoration-line-subtle underline-offset-2 hover:text-ink-primary"
                data-testid="quality-sbom"
              >
                Bill of materials (CycloneDX) · {metrics.sbom.components} libraries
              </a>
            )}
            {run && (
              <a
                href={`${API_BASE}/api/v1/scaffolds/${run.scaffoldId}/quality-report.pdf`}
                target="_blank"
                rel="noreferrer"
                className="ml-3 inline-block text-caption text-ink-secondary underline decoration-line-subtle underline-offset-2 hover:text-ink-primary"
                data-testid="quality-report-pdf-link"
              >
                Quality report (PDF): every check, tool version and finding
              </a>
            )}
            {metrics && metrics.total > 0 && persona !== 'observer' && (
              <div className="flex flex-wrap items-center gap-2">
                <Button variant="secondary" onClick={explain} disabled={triaging} data-testid="quality-explain">
                  {triaging ? <Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" /> : <Sparkles className="h-4 w-4" aria-hidden="true" />}
                  {triage ? 'Explain again' : 'Explain the findings'}
                </Button>
                {triage && (
                  <span className="text-caption text-ink-tertiary" data-testid="quality-triage-meta">
                    Plain-language notes by {triage.model}
                    {triage.costUsd > 0 && ` · US$ ${triage.costUsd.toFixed(3)}`} · advisory: a person decides
                  </span>
                )}
                {triageError && <span className="text-caption text-status-fail">{triageError}</span>}
              </div>
            )}
            {(metrics?.accepted ?? 0) > 0 && (
              <p className="text-caption text-ink-tertiary" data-testid="quality-accepted-count">
                {metrics?.accepted} finding{metrics?.accepted === 1 ? '' : 's'} accepted by a reviewer on this run; they do not count towards the verdict.
              </p>
            )}
            {metrics?.aiReview && (
              <p className="text-caption text-ink-tertiary" data-testid="quality-ai-review">
                {metrics.aiReview.status === 'reviewed'
                  ? `AI review (${metrics.aiReview.model ?? 'model'}): ${metrics.aiReview.kept} finding${metrics.aiReview.kept === 1 ? '' : 's'} kept of ${metrics.aiReview.proposed} proposed, each checked against the code it quotes; advisory, never blocking · US$ ${metrics.aiReview.costUsd.toFixed(3)}`
                  : metrics.aiReview.note ?? `AI review ${metrics.aiReview.status}`}
                {earlierAi && aiReviewRun && ` · from the review on ${new Date(aiReviewRun.startedAt).toLocaleString()}`}
              </p>
            )}
            {metrics && metrics.total > 0 && (
              <>
                <dl className="flex flex-wrap gap-x-5 gap-y-1 font-mono text-caption">
                  {SEVERITIES.map((s) => (
                    <div key={s} className="flex items-baseline gap-1.5">
                      <dt className="text-ink-tertiary">{s}</dt>
                      <dd className={metrics.bySeverity[s] > 0 ? SEVERITY_TEXT[s] : 'text-ink-tertiary'}>{metrics.bySeverity[s]}</dd>
                    </div>
                  ))}
                </dl>
                <div className="flex flex-wrap gap-1.5" role="tablist" aria-label="Finding category">
                  {CATEGORIES.map((c) => {
                    const count = c.id === 'all' ? metrics.findings.length : metrics.findings.filter((f) => f.category === c.id).length;
                    if (c.id === 'review' && count === 0) return null;
                    const active = category === c.id;
                    return (
                      <button
                        key={c.id}
                        type="button"
                        role="tab"
                        aria-selected={active}
                        onClick={() => setCategory(c.id)}
                        className={`rounded-md border px-2.5 py-1 text-caption ${active ? 'border-volt bg-volt/10 text-ink-primary' : 'border-line-subtle text-ink-secondary hover:bg-sunken'}`}
                        data-testid={`quality-tab-${c.id}`}
                      >
                        {c.label} · {count}
                      </button>
                    );
                  })}
                </div>
                <ul className="divide-y divide-line-subtle rounded-md border border-line-subtle" data-testid="quality-findings">
                  {findings.map((f, i) => (
                    <FindingRow
                      key={`${f.rule}-${f.file}-${f.line}-${i}`}
                      index={i}
                      finding={f}
                      open={open === `${i}`}
                      onToggle={() => setOpen(open === `${i}` ? null : `${i}`)}
                      triage={f.findingKey ? triageByKey.get(f.findingKey) : undefined}
                      decision={f.findingKey ? activeByKey.get(f.findingKey) : undefined}
                      canDecide={canDecide}
                      scaffoldId={run.scaffoldId}
                      onDecided={reloadDecisions}
                    />
                  ))}
                  {findings.length === 0 && <li className="px-3 py-3 text-caption text-ink-tertiary">Nothing in this category.</li>}
                </ul>
                {metrics.truncated && (
                  <p className="text-caption text-ink-tertiary">Only the first findings are listed; the full report is in the run's log below.</p>
                )}
              </>
            )}
          </>
        )}
      </CardBody>
    </Card>
  );
}

function FindingRow({
  index,
  finding: f,
  open,
  onToggle,
  triage,
  decision,
  canDecide,
  scaffoldId,
  onDecided,
}: {
  index: number;
  finding: QualityFinding;
  open: boolean;
  onToggle: () => void;
  triage: TriageItem | undefined;
  decision: QualityDecision | undefined;
  canDecide: boolean;
  scaffoldId: string;
  onDecided: () => void;
}) {
  const [deciding, setDeciding] = useState(false);
  const [kind, setKind] = useState<QualityDecisionKind>('accept-risk');
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // The live decision (it may have been made after this run, and then applies from the next run), else the one
  // this run recorded.
  const shown = decision
    ? { kind: decision.decision, reason: decision.reason, by: decision.decidedBy, id: decision.id, sinceRun: !f.decision }
    : f.decision
      ? { kind: f.decision.kind, reason: f.decision.reason, by: f.decision.by, id: f.decision.id, sinceRun: false }
      : null;
  const rec = triage ? RECOMMENDATION[triage.recommendation] : undefined;

  const submit = async () => {
    setBusy(true);
    setError(null);
    try {
      await api.decideQualityFinding(scaffoldId, { rule: f.rule, file: f.file, line: f.line, decision: kind, reason: reason.trim() });
      setDeciding(false);
      setReason('');
      onDecided();
    } catch (e) {
      setError(e instanceof ApiError ? e.message : 'The decision could not be recorded.');
    } finally {
      setBusy(false);
    }
  };
  const revoke = async () => {
    if (!shown) return;
    setBusy(true);
    setError(null);
    try {
      await api.revokeQualityDecision(shown.id, 'Revoked from the validation report');
      onDecided();
    } catch (e) {
      setError(e instanceof ApiError ? e.message : 'The decision could not be revoked.');
    } finally {
      setBusy(false);
    }
  };

  return (
    <li>
      <button type="button" onClick={onToggle} aria-expanded={open} className="flex w-full items-start gap-3 px-3 py-2 text-left hover:bg-sunken">
        <span className={`w-16 shrink-0 font-mono text-caption ${shown ? 'text-ink-tertiary line-through' : SEVERITY_TEXT[f.severity]}`}>{f.severity}</span>
        <span className="min-w-0 flex-1">
          <span className="block text-body text-ink-primary">
            {f.message}
            {f.source === 'ai' && (
              <span className="ml-2 rounded-sm bg-status-info/15 px-1.5 py-0.5 align-middle font-mono text-[10px] text-status-info">AI review</span>
            )}
            {rec && (
              <span className={`ml-2 rounded-sm px-1.5 py-0.5 align-middle text-[10px] ${rec.className}`} data-testid="quality-recommendation">
                {rec.label}
              </span>
            )}
            {shown && (
              <span className="ml-2 rounded-sm bg-volt/10 px-1.5 py-0.5 align-middle text-[10px] text-ink-primary" data-testid="quality-decision-badge">
                {shown.kind === 'false-positive' ? 'False positive' : 'Risk accepted'}
                {shown.sinceRun && ' · from the next run'}
              </span>
            )}
          </span>
          <span className="block truncate font-mono text-caption text-ink-tertiary">
            {f.file}{f.line ? `:${f.line}` : ''} · {f.rule}
          </span>
        </span>
      </button>
      {open && (
        <div className="space-y-1 px-3 pb-3 pl-[5.75rem] text-caption">
          {triage && (
            <div className="space-y-0.5 rounded-md border border-line-subtle bg-sunken px-2 py-1.5" data-testid={`quality-triage-note-${index}`}>
              <p className="text-ink-primary"><span className="text-ink-tertiary">In plain words: </span>{triage.plain}</p>
              {triage.impact && <p className="text-ink-secondary"><span className="text-ink-tertiary">If left: </span>{triage.impact}</p>}
              {triage.rationale && <p className="text-ink-secondary"><span className="text-ink-tertiary">Why this advice: </span>{triage.rationale}</p>}
            </div>
          )}
          <p className="text-ink-secondary"><span className="text-ink-tertiary">Why it matters: </span>{f.why}</p>
          <p className="text-ink-secondary"><span className="text-ink-tertiary">Fix: </span>{f.fix}</p>
          {shown && (
            <p className="text-ink-secondary" data-testid="quality-decision-reason">
              <span className="text-ink-tertiary">{shown.kind === 'false-positive' ? 'Marked a false positive' : 'Risk accepted'} by {shown.by}: </span>
              {shown.reason}
              {canDecide && (
                <button
                  type="button"
                  onClick={revoke}
                  disabled={busy}
                  className="ml-2 text-ink-secondary underline underline-offset-2 hover:text-ink-primary"
                  data-testid="quality-revoke"
                >
                  Revoke
                </button>
              )}
            </p>
          )}
          {canDecide && !shown && f.source !== 'ai' && !deciding && (
            <button
              type="button"
              onClick={() => setDeciding(true)}
              className="text-ink-secondary underline underline-offset-2 hover:text-ink-primary"
              data-testid={`quality-accept-${index}`}
            >
              Accept the risk or mark a false positive…
            </button>
          )}
          {deciding && (
            <div className="space-y-2 rounded-md border border-line-subtle p-2" data-testid="quality-accept-form">
              <div className="flex gap-3">
                {(['accept-risk', 'false-positive'] as const).map((k) => (
                  <label key={k} className="flex items-center gap-1.5 text-ink-secondary">
                    <input type="radio" name={`decision-${index}`} checked={kind === k} onChange={() => setKind(k)} />
                    {k === 'accept-risk' ? 'Accept the risk' : 'False positive'}
                  </label>
                ))}
              </div>
              <textarea
                value={reason}
                onChange={(e) => setReason(e.target.value)}
                rows={2}
                placeholder="Why (shown in the quality report beside the finding, at least 15 characters)"
                className="w-full rounded-md border border-line-subtle bg-sunken px-2 py-1 text-caption text-ink-primary focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-volt"
                data-testid="quality-accept-reason"
              />
              <div className="flex flex-wrap items-center gap-2">
                <Button onClick={submit} disabled={busy || reason.trim().length < 15} data-testid="quality-accept-submit">
                  {busy && <Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" />}
                  Record decision
                </Button>
                <Button variant="secondary" onClick={() => setDeciding(false)} disabled={busy}>
                  Cancel
                </Button>
                <span className="text-ink-tertiary">It stops counting from the next quality run.</span>
              </div>
            </div>
          )}
          {error && <p className="text-status-fail">{error}</p>}
        </div>
      )}
    </li>
  );
}
