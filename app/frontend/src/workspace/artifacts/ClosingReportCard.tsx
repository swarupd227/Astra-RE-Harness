/**
 * `closingReport` — the project's stored closing report (the Close phase): whether it is complete or interim, whether it
 * still matches the project's data, the results stage by stage and wave by wave, what is not done, the cost statement and
 * the downloads. An item that was not measured says so; it is never shown as a pass. Whether the report is out of date is
 * read live, so an old card in a thread cannot claim a report is still current.
 *
 * Props contract: API `Workflow/ClosingReportCards.cs`. Its buttons send the same sentences a person would type, except
 * the downloads, which save a file.
 */
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { FileDown } from 'lucide-react';
import { clsx } from 'clsx';
import { API_BASE, apiFetch, downloadFile, getPersona } from '@/lib/api';
import { useThreadActions } from '../ThreadActions';
import { absoluteTime, arr, bool, num, obj, str } from '../format';
import type { ArtifactRenderProps } from './registry';

type Props = Record<string, unknown>;

const BUTTON =
  'inline-flex items-center gap-1.5 rounded-md border border-line px-2.5 py-1 text-caption text-ink-primary hover:border-line-strong disabled:cursor-not-allowed disabled:opacity-50 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-volt';

const DOWNLOADS: Array<{ key: string; label: string; testid: string; adminOnly?: boolean }> = [
  { key: 'markdown', label: 'Markdown', testid: 'closing-report-download-md' },
  { key: 'html', label: 'HTML', testid: 'closing-report-download-html' },
  { key: 'pdf', label: 'PDF', testid: 'closing-report-download-pdf' },
  { key: 'evidencePack', label: 'Evidence pack (.zip)', testid: 'closing-report-download-pack', adminOnly: true },
];

function Downloads({ downloads }: { downloads: Props }) {
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const admin = getPersona() === 'admin';
  const save = async (key: string, path: string) => {
    setBusy(key);
    setError(null);
    try {
      await downloadFile(`${API_BASE}${path}`);
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(null);
    }
  };
  return (
    <div className="space-y-1">
      <div className="flex flex-wrap items-center gap-2" data-testid="closing-report-downloads">
        {DOWNLOADS.filter((d) => str(downloads[d.key]) && (!d.adminOnly || admin)).map((d) => (
          <button key={d.key} type="button" className={BUTTON} data-testid={d.testid} disabled={busy !== null} onClick={() => void save(d.key, str(downloads[d.key]))}>
            <FileDown className="h-3.5 w-3.5" aria-hidden="true" />
            {busy === d.key ? 'Preparing…' : d.label}
          </button>
        ))}
      </div>
      {error && (
        <p className="text-micro text-status-fail" data-testid="closing-report-download-error">
          {error}
        </p>
      )}
    </div>
  );
}

export function ClosingReportCard({ artifact, size, onIntent }: ArtifactRenderProps) {
  const p = artifact.props;
  const threadActions = useThreadActions();
  const send = onIntent ?? threadActions.sendIntent;
  const corpusId = str(p.corpusId) || (artifact.refId ?? '');
  const version = num(p.version);
  const latest = useQuery({
    queryKey: ['closing-report', corpusId],
    queryFn: () => apiFetch<Props>(`/api/v1/corpora/${corpusId}/closing-report`),
    enabled: !!corpusId,
    staleTime: 10_000,
    refetchOnMount: 'always',
    retry: false,
  });
  const newest = num(latest.data?.version);
  const superseded = newest > version;
  // An answer older than this card (cached before it was generated) says nothing about it: keep what it was born with.
  const current = superseded ? false : latest.data && newest === version ? bool(latest.data.current) : bool(p.current);
  const complete = bool(p.complete);
  const full = size === 'pane';
  const results = arr(p.results).map(obj);
  const waves = arr(p.waves).map(obj);
  const open = arr(p.notDone).map(obj);
  const openCount = num(p.notDoneCount);
  const shownOpen = full ? open : open.slice(0, 5);
  const overrides = num(p.overrides);
  const cost = obj(p.cost);

  return (
    <div
      className="space-y-3"
      data-testid="closing-report-card"
      data-version={version}
      data-complete={complete ? 'true' : 'false'}
      data-current={current ? 'true' : 'false'}
    >
      <div className="space-y-1">
        <p className="flex flex-wrap items-center gap-2 text-micro">
          <span className="font-mono text-ink-primary">Version {version}</span>
          <span
            data-testid="closing-report-kind"
            className={clsx('rounded-full border px-2 py-0.5', complete ? 'border-status-ok/40 text-status-ok' : 'border-status-warn/40 text-status-warn')}
          >
            {complete ? 'Complete' : 'Interim'}
          </span>
          <span
            data-testid="closing-report-currency"
            className={clsx('rounded-full border px-2 py-0.5', current ? 'border-line text-ink-secondary' : 'border-status-warn/40 text-status-warn')}
          >
            {current ? 'Matches the current data' : superseded ? `Replaced by version ${newest}` : 'Out of date'}
          </span>
          <span className="text-ink-tertiary">
            {str(p.generatedBy)}
            {str(p.generatedAt) ? ` · ${absoluteTime(str(p.generatedAt))}` : ''}
          </span>
        </p>
        <p className="text-caption text-ink-primary" data-testid="closing-report-verdict">
          {str(p.verdict)}
        </p>
      </div>

      <dl className="space-y-0.5 text-micro" data-testid="closing-report-results">
        {results.map((r) => (
          <div key={str(r.item)} className="flex items-baseline gap-2" data-measured={bool(r.measured) ? 'true' : 'false'}>
            <dt className="w-24 shrink-0 text-ink-secondary">{str(r.item)}</dt>
            <dd className={bool(r.measured) ? 'text-ink-primary' : 'text-ink-tertiary'}>{str(r.result)}</dd>
          </div>
        ))}
      </dl>

      {waves.length > 0 && (
        <ul className="space-y-1 text-micro text-ink-secondary" data-testid="closing-report-waves">
          {waves.map((w, i) => (
            <li key={w.number == null ? `outside-${i}` : num(w.number)} data-testid="closing-report-wave" data-verified={bool(w.verified) ? 'true' : 'false'}>
              <span className="font-mono text-ink-primary">{w.number == null ? str(w.name) : `Wave ${num(w.number)}`}</span>{' '}
              <span className={bool(w.verified) ? 'text-status-ok' : 'text-status-warn'}>{bool(w.verified) ? 'verified' : 'not verified'}</span> · {str(w.specs)}
              {full && (
                <div className="space-y-0.5 pl-3 text-ink-tertiary">
                  <div>Compile: {str(w.compile)}</div>
                  <div>Test pack: {str(w.testPack)}</div>
                  <div>Equivalence: {str(w.equivalence)}</div>
                  <div>Acceptance: {str(w.acceptance)}</div>
                  {arr(w.requirements).map(obj).map((q) => (
                    <div key={str(q.ref)} className="pl-3">
                      <span className="font-mono">{str(q.ref)}</span> {str(q.status).replace('_', ' ')} — {str(q.title)}
                    </div>
                  ))}
                  <div>Assembly: {str(w.assembly)}</div>
                </div>
              )}
            </li>
          ))}
        </ul>
      )}

      <p className="text-micro text-ink-secondary" data-testid="closing-report-overrides" data-count={overrides}>
        {overrides === 1 ? '1 workflow override' : `${overrides} workflow overrides`} · {num(p.deferred) === 1 ? '1 code unit deferred' : `${num(p.deferred)} code units deferred`}
        {full &&
          arr(p.overrideReasons)
            .map(obj)
            .map((o, i) => (
              <span key={i} className="block pl-3 text-ink-tertiary">
                {str(o.action)} by {str(o.by)}: {str(o.reason)}
              </span>
            ))}
      </p>

      <div className="space-y-0.5 text-micro" data-testid="closing-report-open" data-count={openCount}>
        <p className="font-medium text-ink-primary">{openCount === 0 ? 'Nothing is recorded as not done.' : `Not done (${openCount})`}</p>
        <ul className="space-y-0.5">
          {shownOpen.map((x, i) => (
            <li key={i} className="text-ink-secondary">
              <span className="text-ink-tertiary">{str(x.area)}:</span> {str(x.detail)}
            </li>
          ))}
        </ul>
        {openCount > shownOpen.length && <p className="text-ink-tertiary">+{openCount - shownOpen.length} more in the report</p>}
      </div>

      <p className="text-micro text-ink-tertiary" data-testid="closing-report-cost">
        {str(cost.statement)}
      </p>

      <Downloads downloads={obj(p.downloads)} />

      {!current && !superseded && send && getPersona() === 'admin' && (
        <button type="button" className={BUTTON} data-testid="closing-report-regenerate" onClick={() => send('Generate the closing report')}>
          Generate the closing report again
        </button>
      )}
    </div>
  );
}
