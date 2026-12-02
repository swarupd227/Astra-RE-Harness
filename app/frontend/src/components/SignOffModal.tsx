import { useState } from 'react';
import { CheckCircle2, X, ShieldCheck, AlertTriangle } from 'lucide-react';
import { Button } from '@/components/Button';
import { useModalA11y } from '@/hooks/useModalA11y';
import type { SpecResponse } from '@/lib/api';
import type { CitationCheck } from '@/lib/citationCheck';

function CitationCheckSection({ check }: { check?: CitationCheck }) {
  const caveat = 'This checks where each citation points, not whether those lines say what the claim says — that is your review.';
  if (!check) {
    return (
      <section className="rounded-lg border border-line-subtle bg-sunken/60 p-3" data-testid="citation-check">
        <p className="text-micro font-medium uppercase tracking-wider text-ink-secondary">Citations</p>
        <p className="mt-1 text-caption text-ink-secondary">
          Not checked here — open the spec review to see where each citation points.
        </p>
      </section>
    );
  }
  const problems = check.invalid.length > 0;
  const warnings = !problems && check.outsideUnit.length > 0;
  // Literal class names: Tailwind only generates classes it can see in the source.
  const box = problems
    ? 'border-status-fail/30 bg-status-fail/10'
    : warnings
      ? 'border-status-warn/30 bg-status-warn/10'
      : 'border-status-ok/30 bg-status-ok/10';
  const ink = problems ? 'text-status-fail' : warnings ? 'text-status-warn' : 'text-status-ok';
  const list = problems ? check.invalid : check.outsideUnit;
  return (
    <section className={`rounded-lg border p-3 ${box}`} data-testid="citation-check">
      <div className="flex items-start gap-2">
        {problems || warnings ? (
          <AlertTriangle className={`mt-0.5 h-4 w-4 ${ink}`} aria-hidden="true" />
        ) : (
          <CheckCircle2 className="mt-0.5 h-4 w-4 text-status-ok" aria-hidden="true" />
        )}
        <div>
          <p className={`text-micro font-medium uppercase tracking-wider ${ink}`}>Citations</p>
          <p className="mt-1 text-caption text-ink-primary">
            {check.total === 0
              ? 'No claim cites a line.'
              : problems
                ? `${check.invalid.length} of ${check.total} citation${check.total === 1 ? '' : 's'} point at lines that do not exist in the file:`
                : warnings
                  ? `All ${check.total} citations exist; ${check.outsideUnit.length} point outside this code unit's lines — check they belong:`
                  : `All ${check.total} citations exist and lie within this code unit.`}
          </p>
          {list.length > 0 && (
            <ul className="mt-1 list-disc space-y-0.5 pl-5 font-mono text-caption text-ink-primary">
              {list.slice(0, 6).map((f) => <li key={f}>{f}</li>)}
              {list.length > 6 && <li className="text-ink-tertiary">…and {list.length - 6} more</li>}
            </ul>
          )}
          <p className="mt-1 text-caption text-ink-tertiary">{caveat}</p>
        </div>
      </div>
    </section>
  );
}

/** The modal only needs the spec's id and the source version its sentence binds to. */
export type SignOffSpec = Pick<SpecResponse, 'id' | 'sourceVersionId'>;

/**
 * Irrevocable sign-off. Posts the canonical confirmation sentence through
 * `onConfirm`; used by the spec review page and by the specSummary card in a
 * thread. v2 tokens throughout.
 */
export function SignOffModal({
  spec,
  open,
  onClose,
  onConfirm,
  preconditionFailures,
  citationCheck,
}: {
  spec: SignOffSpec | null;
  open: boolean;
  onClose: () => void;
  onConfirm: (sentence: string) => Promise<void>;
  preconditionFailures: string[];
  /** The spec's citations checked against the file and the unit; absent where the caller cannot see the unit. */
  citationCheck?: CitationCheck;
}) {
  const [agreed, setAgreed] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const guardedClose = () => { if (!submitting) onClose(); };
  const dialogRef = useModalA11y<HTMLDivElement>(open, guardedClose);

  if (!open || !spec) return null;

  const sentence = `I have reviewed every claim and confirm this spec is accurate to the source as of version ${spec.sourceVersionId}`;

  const submit = async () => {
    setSubmitting(true);
    setError(null);
    try {
      await onConfirm(sentence);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setSubmitting(false);
    }
  };

  const blocked = preconditionFailures.length > 0;

  return (
    <div
      ref={dialogRef}
      tabIndex={-1}
      className="fixed inset-0 z-50 flex items-center justify-center outline-none motion-safe:animate-fade-in"
      role="dialog"
      aria-modal="true"
      aria-labelledby="sign-modal-title"
      onClick={guardedClose}
      data-testid="sign-off-modal"
    >
      <div className="absolute inset-0 bg-black/60 backdrop-blur-sm" />
      <div
        // A short or narrow window must still reach the Sign button: the dialog scrolls inside the viewport.
        className="relative max-h-[92vh] w-[640px] max-w-[92vw] overflow-y-auto rounded-xl border border-line bg-raised text-ink-primary shadow-e3"
        onClick={(e) => e.stopPropagation()}
      >
        <header className="flex items-start justify-between border-b border-line-subtle px-6 py-4">
          <div className="flex items-start gap-3">
            <span className="flex h-9 w-9 items-center justify-center rounded-lg bg-volt/15 text-volt">
              <ShieldCheck className="h-5 w-5" aria-hidden="true" />
            </span>
            <div>
              <h2 id="sign-modal-title" className="text-h-md font-semibold text-ink-primary">
                Sign spec — irrevocable
              </h2>
              <p className="mt-1 text-caption text-ink-secondary">
                The signature is HSM-backed and bound to source version <span className="font-mono">{spec.sourceVersionId.slice(0, 8)}…</span>. There is no un-sign.
              </p>
            </div>
          </div>
          {!submitting && (
            <button
              type="button"
              onClick={onClose}
              className="rounded-md p-1.5 text-ink-secondary hover:bg-sunken hover:text-ink-primary focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-volt"
              aria-label="Close"
            >
              <X className="h-4 w-4" aria-hidden="true" />
            </button>
          )}
        </header>

        <div className="space-y-4 px-6 py-5">
          {/* Citation check: what the citations actually are, not a fixed green box (E24). */}
          <CitationCheckSection check={citationCheck} />

          {/* Preconditions */}
          {blocked && (
            <section className="rounded-lg border border-status-fail/30 bg-status-fail/10 p-3">
              <div className="flex items-start gap-2">
                <AlertTriangle className="mt-0.5 h-4 w-4 text-status-fail" aria-hidden="true" />
                <div>
                  <p className="text-micro font-medium uppercase tracking-wider text-status-fail">
                    Preconditions unmet
                  </p>
                  <ul className="mt-1 list-disc space-y-0.5 pl-5 text-caption text-ink-primary">
                    {preconditionFailures.slice(0, 6).map((f, i) => (
                      <li key={i} className="font-mono">{f}</li>
                    ))}
                    {preconditionFailures.length > 6 && (
                      <li className="text-ink-tertiary">…and {preconditionFailures.length - 6} more</li>
                    )}
                  </ul>
                </div>
              </div>
            </section>
          )}

          {/* Canonical sentence + checkbox */}
          <section className="rounded-lg border border-line-subtle bg-sunken p-4">
            <p className="text-micro uppercase tracking-wide text-ink-tertiary">Canonical confirmation sentence</p>
            <p className="mt-1 text-body text-ink-primary">{sentence}</p>
            <label className="mt-3 flex cursor-pointer items-start gap-2">
              <input
                type="checkbox"
                className="mt-0.5 accent-volt"
                checked={agreed}
                onChange={(e) => setAgreed(e.target.checked)}
                disabled={blocked || submitting}
              />
              <span className="text-body text-ink-primary">
                I confirm the sentence above and accept that this signature is permanent.
              </span>
            </label>
          </section>

          {error && (
            <p className="rounded-lg border border-status-fail/30 bg-status-fail/10 p-2 text-caption text-status-fail">
              {error}
            </p>
          )}
        </div>

        <footer className="flex items-center justify-end gap-2 border-t border-line-subtle bg-sunken/60 px-6 py-3">
          <Button variant="ghost" size="md" onClick={onClose} disabled={submitting}>
            Cancel
          </Button>
          <Button
            variant="primary"
            size="md"
            onClick={submit}
            loading={submitting}
            disabled={!agreed || blocked || submitting}
          >
            <ShieldCheck className="h-4 w-4" /> Sign spec
          </Button>
        </footer>
      </div>
    </div>
  );
}
