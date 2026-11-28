import { arr, num, obj, str } from '../format';
import type { ArtifactRenderProps } from './registry';

const RECOMMENDATION: Record<string, { label: string; className: string }> = {
  fix: { label: 'Fix it', className: 'bg-status-fail/15 text-status-fail' },
  'accept-risk': { label: 'Could accept the risk', className: 'bg-status-warn/15 text-status-warn' },
  'likely-false-positive': { label: 'Likely a false positive', className: 'bg-status-info/15 text-status-info' },
};

/**
 * `qualityTriage` — the triage agent's plain-language reading of a quality run's findings: what each means, what
 * could go wrong and a recommendation. Advisory: an SME or Admin decides, in a sentence ("accept the risk of …
 * because …") or on the validation report.
 */
export function QualityTriageCard({ artifact, size, onIntent }: ArtifactRenderProps) {
  const p = artifact.props;
  const items = arr(p.items).map(obj);
  const shown = size === 'pane' ? items : items.slice(0, 6);
  const counts = items.reduce<Record<string, number>>((acc, i) => {
    const r = str(i.recommendation);
    acc[r] = (acc[r] ?? 0) + 1;
    return acc;
  }, {});
  const cost = num(p.costUsd);

  return (
    <div className="space-y-3" data-testid="quality-triage-card">
      <div className="flex flex-wrap items-center gap-2 text-caption text-ink-tertiary">
        <span className="font-mono text-body text-ink-primary">{str(p.routine, 'Routine')}</span>
        <span>
          {items.length} finding{items.length === 1 ? '' : 's'} explained by {str(p.model, 'the triage agent')}
          {cost > 0 && ` · US$ ${cost.toFixed(3)}`}
        </span>
      </div>
      <div className="flex flex-wrap gap-1.5">
        {Object.entries(counts).map(([k, v]) => (
          <span key={k} className={`rounded-sm px-1.5 py-0.5 text-[11px] ${RECOMMENDATION[k]?.className ?? 'bg-sunken text-ink-secondary'}`}>
            {RECOMMENDATION[k]?.label ?? k} · {v}
          </span>
        ))}
      </div>
      <ul className="divide-y divide-line-subtle rounded-md border border-line-subtle">
        {shown.map((i, n) => {
          const rec = RECOMMENDATION[str(i.recommendation)];
          const decision = obj(i.decision);
          const line = num(i.line);
          return (
            <li key={`${str(i.findingKey)}-${n}`} className="space-y-1 px-3 py-2" data-testid="quality-triage-item">
              <div className="flex flex-wrap items-center gap-2">
                <span className="font-mono text-caption text-ink-tertiary">{str(i.severity)}</span>
                <span className="font-mono text-caption text-ink-secondary">
                  {str(i.rule)} · {str(i.file)}
                  {line > 0 ? `:${line}` : ''}
                </span>
                {rec && <span className={`rounded-sm px-1.5 py-0.5 text-[10px] ${rec.className}`}>{rec.label}</span>}
                {str(decision.kind) && (
                  <span className="rounded-sm bg-volt/10 px-1.5 py-0.5 text-[10px] text-ink-primary">
                    {str(decision.kind) === 'false-positive' ? 'False positive' : 'Risk accepted'} by {str(decision.by)}
                  </span>
                )}
              </div>
              <p className="text-body text-ink-primary">{str(i.plain)}</p>
              {str(i.impact) && <p className="text-caption text-ink-secondary">If left: {str(i.impact)}</p>}
            </li>
          );
        })}
      </ul>
      {shown.length < items.length && (
        <p className="text-caption text-ink-tertiary">{items.length - shown.length} more in the full view.</p>
      )}
      {p.canDecide === true && onIntent && items.some((i) => str(i.recommendation) !== 'fix' && !str(obj(i.decision).kind)) && (
        <p className="text-caption text-ink-tertiary">
          To accept one, say e.g. “accept the risk of {str(items.find((i) => str(i.recommendation) !== 'fix')?.rule)} in{' '}
          {str(items.find((i) => str(i.recommendation) !== 'fix')?.file).split('/').pop()} for `{str(p.routine)}` because …”.
        </p>
      )}
    </div>
  );
}
