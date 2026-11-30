/**
 * The per-unit equivalence review (guided workflow W3): where an equivalence difference is shown, an SME or Admin
 * records it as an accepted deviation or as must fix, with a reason. The buttons send the same sentence a person
 * would type — "Accept the equivalence differences for `X` because …" / "Mark the equivalence differences for `X` as
 * must fix because …" — so the review goes through the `review_equivalence` tool and its Confirm card. Without a
 * thread to send into, nothing is shown.
 */
import { useState } from 'react';
import { useThreadActions } from '../ThreadActions';

export function equivalenceReviewSentence(unit: string, verdict: 'accepted' | 'must_fix', reason: string): string {
  const why = reason.trim().replace(/\.$/, '');
  return verdict === 'accepted'
    ? `Accept the equivalence differences for \`${unit}\` because ${why}`
    : `Mark the equivalence differences for \`${unit}\` as must fix because ${why}`;
}

export function EquivalenceReviewAction({ unit, onIntent }: { unit: string; onIntent?: (intent: string) => void }) {
  const threadActions = useThreadActions();
  const send = onIntent ?? threadActions.sendIntent;
  const [open, setOpen] = useState(false);
  const [reason, setReason] = useState('');
  if (!send || !unit) return null;
  const button =
    'inline-flex items-center rounded-md border border-line-subtle px-2 py-0.5 text-micro text-ink-primary hover:border-line-strong disabled:opacity-50 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-volt';
  const ready = reason.trim().length >= 3;
  if (!open)
    return (
      <button type="button" className={button} onClick={() => setOpen(true)} data-testid="equivalence-review-open" data-unit={unit}>
        Review the difference
      </button>
    );
  return (
    <span className="inline-flex flex-wrap items-center gap-1.5" data-testid="equivalence-review" data-unit={unit}>
      <input
        type="text"
        value={reason}
        onChange={(e) => setReason(e.target.value)}
        placeholder="Why (e.g. Spring MVC shape; data and session effects match)"
        aria-label={`Reason for the equivalence review of ${unit}`}
        data-testid="equivalence-review-reason"
        className="min-w-[14rem] flex-1 rounded-md border border-line bg-raised px-2 py-0.5 text-micro text-ink-primary placeholder:text-ink-tertiary focus:border-volt focus:outline-none focus:ring-2 focus:ring-volt/20"
      />
      <button
        type="button"
        className={button}
        disabled={!ready}
        onClick={() => send(equivalenceReviewSentence(unit, 'accepted', reason))}
        data-testid="equivalence-review-accept"
      >
        Accept the deviation
      </button>
      <button
        type="button"
        className={button}
        disabled={!ready}
        onClick={() => send(equivalenceReviewSentence(unit, 'must_fix', reason))}
        data-testid="equivalence-review-mustfix"
      >
        Must fix
      </button>
    </span>
  );
}
