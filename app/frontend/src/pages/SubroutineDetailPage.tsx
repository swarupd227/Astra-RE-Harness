import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { AlertTriangle, ArrowRight, Boxes, FileCode, GitCommit, Sparkles } from 'lucide-react';
import { api } from '@/lib/api';
import { Card, CardBody, CardHeader } from '@/components/Card';
import { Badge } from '@/components/Badge';
import { ErrorBlock } from '@/components/ErrorBlock';
import { Skeleton } from '@/components/Skeleton';
import { Button } from '@/components/Button';
import { MonacoSource } from '@/components/MonacoSource';
import { TargetSelector } from '@/components/TargetSelector';
import { ConfirmModal } from '@/components/ConfirmModal';
import { WorkflowStatus, nextStepFor } from '@/components/WorkflowRail';
import { PageHero } from '@/components/PageHero';
import { useTargetStack } from '@/hooks/useTargetStack';
import { isOfficeDocumentPath, prettySchema, prettyStack } from '@/lib/targetStacks';
import { formatState } from '@/lib/labels';
import { unitKind } from '@/lib/unitKind';

export function SubroutineDetailPage() {
  const { id = '' } = useParams();
  const navigate = useNavigate();
  const sub = useQuery({
    queryKey: ['subroutine', id],
    queryFn: () => api.getSubroutine(id),
    enabled: !!id,
  });
  const source = useQuery({
    queryKey: ['subroutine-source', id],
    queryFn: () => api.getSubroutineSource(id),
    enabled: !!id,
  });
  const whoami = useQuery({ queryKey: ['whoami'], queryFn: api.whoami });
  const [confirmReextract, setConfirmReextract] = useState(false);

  if (sub.isPending || source.isPending) {
    // A query that fails and can't be retried (offline, a backgrounded tab
    // that lost connectivity) sits in status "pending" / fetchStatus
    // "paused" indefinitely — isPending alone would show the skeleton
    // forever, since refetchOnWindowFocus is off app-wide and nothing else
    // nudges it. Treat a paused fetch as an error case instead of a loading
    // one; checked as its own early return so the isPending/isError checks
    // below keep their original shape and TS can still narrow sub.data.
    if (sub.fetchStatus === 'paused' || source.fetchStatus === 'paused') {
      return (
        <div className="mx-auto max-w-[1700px] p-4 lg:p-6">
          <ErrorBlock
            title="Could not load code unit"
            message="Couldn't reach the server — check your connection and retry."
            onRetry={() => { sub.refetch(); source.refetch(); }}
          />
        </div>
      );
    }
    return (
      <div className="mx-auto max-w-[1700px] space-y-4 p-4 lg:p-6">
        <Skeleton className="h-10 w-96" />
        <Skeleton className="h-[520px] w-full" />
      </div>
    );
  }
  if (sub.isError || source.isError) {
    return (
      <div className="mx-auto max-w-[1700px] p-4 lg:p-6">
        <ErrorBlock
          title="Could not load code unit"
          message={(sub.error ?? source.error)!.message}
          onRetry={() => { sub.refetch(); source.refetch(); }}
        />
      </div>
    );
  }

  const s = sub.data;
  // Phase 10.1.b.1 — language-aware help text now reads the schema
  // straight off the subroutine row (Phase 9.2.c originally inferred
  // it from the corpus name regex; SubroutineEndpoints has projected
  // `sourceLanguage` since ingest, the frontend type just omitted it).
  const officeVba = isOfficeDocumentPath(s.file.relativePath);
  const help = officeVba ? null : helpForSchemaId(s.sourceLanguage);
  // Any state past PARSED means a spec exists whose reviews re-extraction
  // would discard.
  const hasExistingSpec = ['DRAFT', 'IN_REVIEW', 'SIGNED', 'SCAFFOLDED'].includes(s.state);

  return (
    <div className="mx-auto max-w-[1700px] space-y-4 p-4 lg:p-6 fadeup">
      <PageHero
        eyebrow={
          <span className="font-mono normal-case tracking-normal">
            <Link to={`/projects/${s.corpus.id}`} className="hover:text-ink-primary">
              {s.corpus.name}
            </Link>
            <span className="mx-1 text-ink-tertiary">›</span>
            <span className="text-ink-secondary">{s.file.relativePath}</span>
          </span>
        }
        title={<span className="font-mono">{s.name}</span>}
        lead={<span className="font-mono text-caption text-ink-tertiary">{s.signature}</span>}
        actions={<>
          <Badge data-testid="unit-kind">{unitKind(officeVba ? 'vba' : s.sourceLanguage, s.signature, s.name, s.file.relativePath)}</Badge>
          <Badge tone={badgeToneForState(s.state)}>{formatState(s.state)}</Badge>
          {hasExistingSpec && (
            <Link to={s.state === 'DRAFT' ? `/subroutines/${s.id}/spec` : `/subroutines/${s.id}/review`} data-testid="view-spec">
              <Button variant="secondary" size="md">
                {s.state === 'DRAFT' ? 'View draft spec' : s.state === 'IN_REVIEW' ? 'Open review' : 'View signed spec'}
                <ArrowRight className="h-4 w-4" />
              </Button>
            </Link>
          )}
          <Button
            // Re-extraction replaces the draft and drops every claim review
            // taken against it — it used to fire straight off this button.
            // With a spec in place this is the rare, costly action: quiet, beside the spec link rather than its equal.
            variant={hasExistingSpec ? 'ghost' : 'primary'}
            size="md"
            onClick={() =>
              hasExistingSpec
                ? setConfirmReextract(true)
                : navigate(`/subroutines/${s.id}/extract`)
            }
            data-testid="extract-cta"
          >
            <Sparkles className="h-4 w-4" />
            {hasExistingSpec ? 'Re-extract spec' : 'Extract spec'}
          </Button>
        </>}
      />

      {/* Where this routine is in the workflow, and what happens next. */}
      <WorkflowStatus
        state={s.state}
        persona={whoami.data?.persona as any}
        className="rounded-lg border border-line-subtle bg-raised px-4 py-2.5"
      />

      {help && (
        <div
          className={`rounded-lg border border-line-subtle border-l-4 ${help.borderClass} bg-raised px-4 py-3`}
          data-testid={`extraction-help-${help.id}`}
        >
          <p className="flex flex-wrap items-baseline gap-2 text-body text-ink-secondary">
            <span className={`text-caption font-medium uppercase tracking-wider ${help.labelTextClass}`}>
              {help.label}
            </span>
            <span className="text-ink-tertiary">·</span>
            <span>{help.body}</span>
          </p>
        </div>
      )}

      <div className="grid gap-4 lg:grid-cols-[1fr_340px]">
        <Card className="overflow-hidden">
          <CardHeader
            title={
              <span className="flex items-center gap-2">
                <FileCode className="h-4 w-4 text-ink-tertiary" aria-hidden="true" />
                <span className="font-mono text-body">{s.file.relativePath}</span>
              </span>
            }
            description={`Lines ${s.lineStart}–${s.lineEnd} · ${s.file.lineCount} total`}
            action={
              <span className="font-mono text-[11px] text-ink-tertiary">
                <GitCommit className="mr-1 inline h-3 w-3" aria-hidden="true" />
                {s.file.fileHash.slice(0, 19)}…
              </span>
            }
          />
          <CardBody className="p-0">
            <MonacoSource
              value={source.data!.content}
              height={Math.max(480, (typeof window === 'undefined' ? 860 : window.innerHeight) - 260)}
              highlightLine={s.lineStart}
              theme="astra-dark"
            />
          </CardBody>
        </Card>

        <aside className="space-y-4">
          <NextStepCard subroutineId={s.id} state={s.state} />
          <TargetStackCard sourceLanguage={s.sourceLanguage} preferred={officeVba ? 'react-python' : null} />
          <StructurePanel sub={s} />
          <MigrationContextPanel subroutineId={s.id} />
        </aside>
      </div>

      <ConfirmModal
        open={confirmReextract}
        title="Re-extract this spec?"
        body={
          s.state === 'DRAFT' || s.state === 'EXTRACTING'
            ? `${s.name} already has a draft spec. Re-extracting calls the model again and replaces it.`
            : `${s.name} has a ${s.state === 'IN_REVIEW' ? 'spec in review' : 'signed spec'}. Re-extracting calls the model again and replaces it with a new draft — every claim decision${s.state === 'IN_REVIEW' ? '' : ' and the sign-off'} has to be made again. The current version stays in the audit trail.`
        }
        consequences={[
          'Every claim decision taken on the current draft is discarded.',
          s.state === 'SIGNED' || s.state === 'SCAFFOLDED'
            ? 'This spec is signed — the signature covers the current claims, not the new ones.'
            : 'The code unit returns to DRAFT and must be routed to the SME again.',
          'The new extraction is billed as a fresh model call.',
        ]}
        confirmLabel="Re-extract"
        onConfirm={() => navigate(`/subroutines/${s.id}/extract`)}
        onClose={() => setConfirmReextract(false)}
        testId="reextract-confirm"
      />
    </div>
  );
}

/**
 * Target stack, chosen here rather than only after sign-off.
 *
 * The picker used to live exclusively on the spec-review surface, gated on
 * SIGNED + engineer — the last possible moment, in the least likely place, so
 * "which stack will this become?" had no answer while you were still deciding
 * whether to migrate the routine at all.
 */
function TargetStackCard({ sourceLanguage, preferred }: { sourceLanguage: string | null; preferred?: string | null }) {
  const { targetStack, setTargetStack, overriddenFrom, savedOverridesRecommended } =
    useTargetStack(sourceLanguage, preferred);
  return (
    <Card>
      <CardHeader
        title={
          <span className="flex items-center gap-2">
            <Boxes className="h-4 w-4 text-ink-tertiary" aria-hidden="true" />
            Target stack
          </span>
        }
        description="The stack this code unit's generated code is built on."

      />
      <CardBody className="space-y-2">
        <TargetSelector
          value={targetStack}
          onChange={setTargetStack}
          sourceLanguage={sourceLanguage}
          compact
        />
        {overriddenFrom && (
          <p
            className="flex items-start gap-1.5 rounded-md border border-status-scaffolded/40 bg-status-warn/10 px-2.5 py-2 text-caption text-ink-primary"
            data-testid="target-overridden-notice"
          >
            <AlertTriangle className="mt-0.5 h-3.5 w-3.5 shrink-0 text-status-scaffolded" aria-hidden="true" />
            <span>
              Your saved target <strong className="font-mono">{prettyStack(overriddenFrom)}</strong> has no
              production archetype for {prettySchema(sourceLanguage ?? '')} — using{' '}
              <strong className="font-mono">{prettyStack(targetStack)}</strong>.
            </span>
          </p>
        )}
        {savedOverridesRecommended && (
          <p className="text-caption text-ink-tertiary" data-testid="target-saved-notice">
            Using your saved target. Recommended here:{' '}
            <strong className="font-mono text-ink-secondary">{prettyStack(savedOverridesRecommended)}</strong>.{' '}
            <button
              type="button"
              onClick={() => setTargetStack(savedOverridesRecommended)}
              className="underline decoration-dotted underline-offset-2 hover:text-volt-ink"
              data-testid="use-recommended-target"
            >
              Use recommended
            </button>
          </p>
        )}
      </CardBody>
    </Card>
  );
}

function StructurePanel({
  sub,
}: {
  sub: NonNullable<Awaited<ReturnType<typeof api.getSubroutine>>>;
}) {
  // The parser files shared state under one field for every language; name it the way that language does, and show
  // the I/O groups only where they apply (ISAM is UniBasic/Pick) instead of "—" rows on a Java method.
  const reads = sub.ioPatterns?.isam_reads ?? [];
  const writes = sub.ioPatterns?.isam_writes ?? [];
  const notes = sub.ioPatterns?.notifications ?? [];
  return (
    <Card>
      <CardHeader title="Structure" />
      <CardBody className="space-y-5">
        <Group title={sharedStateLabel(sub.sourceLanguage)} items={sub.commonBlockRefs ?? []} />
        <Group title="Calls" items={sub.calledSubroutines ?? []} />
        {reads.length > 0 && <Group title="File reads (ISAM)" items={reads} />}
        {writes.length > 0 && <Group title="File writes (ISAM)" items={writes} />}
        {notes.length > 0 && <Group title="Notifications" items={notes} />}
      </CardBody>
    </Card>
  );
}

function sharedStateLabel(lang: string | null | undefined): string {
  switch ((lang ?? '').toLowerCase()) {
    case 'fortran-f77':
    case 'fortran':
      return 'COMMON blocks';
    case 'cobol':
      return 'Shared records (copybooks)';
    case 'unibasic':
      return 'COMMON variables';
    default:
      return 'Shared state';
  }
}

function Group({ title, items }: { title: string; items: string[] }) {
  if (!items || items.length === 0) {
    return (
      <div>
        <h4 className="label">{title}</h4>
        <p className="mt-1 text-caption text-ink-tertiary">—</p>
      </div>
    );
  }
  return (
    <div>
      <h4 className="label">{title}</h4>
      <ul className="mt-1.5 flex flex-wrap gap-1.5">
        {items.map((item) => (
          <li key={item}>
            <span className="inline-flex items-center rounded-sm border border-line-subtle bg-canvas px-1.5 py-0.5 font-mono text-caption text-ink-primary">
              {item}
            </span>
          </li>
        ))}
      </ul>
    </div>
  );
}

/**
 * Up-next card. Was hardcoded to "Live extraction · Not yet extracted"
 * regardless of state, so a signed or scaffolded routine still advertised the
 * first step. Now it reads the lifecycle state and links to the surface where
 * the next action actually lives.
 */
function NextStepCard({ subroutineId, state }: { subroutineId: string; state: string }) {
  const next = nextStepFor(state);
  // The page header already carries the "Extract spec" button: here the card only explains it (E12), so the same
  // action is not offered three times on one screen.
  const headerHasAction = next.step === 'extract';
  return (
    <Card className="border-volt/40 bg-volt/10">
      <CardBody>
        <p className="text-caption font-medium uppercase tracking-wider text-volt-ink">
          {next.done ? 'Done' : 'Up next'}
        </p>
        <p className="mt-2 text-body font-semibold text-ink-primary">
          {headerHasAction ? 'A spec of this code unit' : next.action}
        </p>
        <p className="mt-1 text-caption text-ink-secondary">
          {next.hint}
          {headerHasAction && ' Start it with the button at the top of the page.'}
        </p>
        {!headerHasAction && <Link
          to={next.href(subroutineId)}
          className="mt-3 inline-flex items-center gap-1.5 text-caption font-medium text-volt-ink hover:underline"
          data-testid="next-step-cta"
        >
          {next.done ? 'Open it' : 'Go there'}
          <ArrowRight className="h-3 w-3" aria-hidden="true" />
        </Link>}
        <p className="mt-2 text-caption text-ink-tertiary">
          Owned by <strong className="text-ink-secondary">{next.ownerLabel}</strong>
        </p>
      </CardBody>
    </Card>
  );
}

function badgeToneForState(state: string): 'draft' | 'review' | 'signed' | 'scaffolded' | 'neutral' {
  switch (state) {
    case 'DRAFT': return 'draft';
    case 'IN_REVIEW': return 'review';
    case 'SIGNED': return 'signed';
    case 'SCAFFOLDED': return 'scaffolded';
    default: return 'neutral';
  }
}

// ─── Phase 8.0.c — Migration context sidebar panel ─────────────────
// Three cards stacked: wave assignment (only if a plan exists),
// migration readiness classification, blast-radius summary. All
// three fetch in parallel via react-query. 404s render as compact
// "n/a" states rather than error blocks so the panel doesn't
// dominate the page when no migration plan exists yet.

function MigrationContextPanel({ subroutineId }: { subroutineId: string }) {
  const wave = useQuery({
    queryKey: ['wave-assignment', subroutineId],
    queryFn: () => api.getWaveAssignment(subroutineId),
    retry: false,
  });
  const readiness = useQuery({
    queryKey: ['migration-readiness', subroutineId],
    queryFn: () => api.getMigrationReadiness(subroutineId),
    retry: false,
  });
  const blast = useQuery({
    queryKey: ['blast-radius', subroutineId],
    queryFn: () => api.getBlastRadius(subroutineId),
    retry: false,
  });

  return (
    <div className="space-y-3" data-testid="migration-context-panel">
      <WaveCard q={wave} />
      <ReadinessCard q={readiness} />
      <BlastRadiusCard q={blast} />
    </div>
  );
}

function WaveCard({ q }: { q: ReturnType<typeof useQuery<Awaited<ReturnType<typeof api.getWaveAssignment>>>> }) {
  const noPlan = q.isError; // 404 = no plan for this corpus
  return (
    <Card data-testid="wave-assignment-card">
      <CardHeader title="Wave assignment" description="From the current migration plan." />
      <CardBody className="space-y-2">
        {q.isPending && <Skeleton className="h-5 w-32" />}
        {noPlan && (
          <p className="font-mono text-caption text-ink-tertiary">
            No migration plan for this project yet.
          </p>
        )}
        {q.data && (
          <div className="space-y-1">
            <div className="flex items-center gap-2">
              <Badge tone={q.data.planStatus === 'approved' ? 'success' : 'review'}>
                {q.data.planStatus}
              </Badge>
              <span className="font-mono text-caption text-ink-primary">
                Wave {q.data.waveNumber} of {q.data.totalWaves}
              </span>
            </div>
            <p className="text-caption text-ink-secondary">{q.data.waveName}</p>
            <p className="font-mono text-caption text-ink-tertiary">{q.data.strategyName}</p>
          </div>
        )}
      </CardBody>
    </Card>
  );
}

function ReadinessCard({ q }: { q: ReturnType<typeof useQuery<Awaited<ReturnType<typeof api.getMigrationReadiness>>>> }) {
  return (
    <Card data-testid="migration-readiness-card">
      <CardHeader title="Migration readiness" description="Based on this code unit's dependencies." />
      <CardBody className="space-y-2">
        {q.isPending && <Skeleton className="h-5 w-40" />}
        {q.isError && (
          <p className="font-mono text-caption text-ink-tertiary">Could not classify.</p>
        )}
        {q.data && (
          <>
            <Badge tone={readinessTone(q.data.classification)} title={q.data.classification}>
              {READINESS_WORD[q.data.classification] ?? q.data.classification}
            </Badge>
            <ul className="space-y-1 text-caption text-ink-secondary">
              {q.data.reasons.map((r) => <li key={r}>{r}</li>)}
            </ul>
            <p className="text-caption text-ink-tertiary">
              Calls {q.data.calleeCount} · called by {q.data.callerCount}
              {q.data.sharedBlockNames.length > 0 && (
                <> · shares <span className="font-mono">{q.data.sharedBlockNames.join(', ')}</span></>
              )}
            </p>
            {q.data.blockingRoutineIds.length > 0 && (
              <p className="font-mono text-caption text-status-warn">
                Blocked by {q.data.blockingRoutineIds.length} code unit{q.data.blockingRoutineIds.length === 1 ? '' : 's'}
              </p>
            )}
          </>
        )}
      </CardBody>
    </Card>
  );
}

/** The classifier's ids (kept in the API and the e2e suite), in words. */
const READINESS_WORD: Record<string, string> = {
  'safe-leaf': 'Ready on its own',
  'safe-with-deps-done': 'Ready — its dependencies are done',
  'coordinated-only': 'Moves with others',
  'blocked-on-deps': 'Waiting on its dependencies',
};

function readinessTone(c: string): 'success' | 'review' | 'failed' | 'neutral' {
  switch (c) {
    case 'safe-leaf':
    case 'safe-with-deps-done': return 'success';
    case 'coordinated-only': return 'review';
    case 'blocked-on-deps': return 'failed';
    default: return 'neutral';
  }
}

function BlastRadiusCard({ q }: { q: ReturnType<typeof useQuery<Awaited<ReturnType<typeof api.getBlastRadius>>>> }) {
  return (
    <Card data-testid="blast-radius-card">
      <CardHeader title="Blast radius" description="Code units that depend on this one." />
      <CardBody className="space-y-2">
        {q.isPending && <Skeleton className="h-5 w-32" />}
        {q.isError && (
          <p className="font-mono text-caption text-ink-tertiary">Could not compute.</p>
        )}
        {q.data && (
          <>
            <p className="font-mono text-caption text-ink-primary">
              {q.data.transitiveCallerCount} downstream
              {q.data.directCallerCount > 0 && (
                <> ({q.data.directCallerCount} direct)</>
              )}
              {q.data.sharedStorageConsumerCount > 0 && (
                <> · {q.data.sharedStorageConsumerCount} shared-storage</>
              )}
            </p>
            {q.data.affected.length === 0 && (
              <p className="text-caption text-ink-secondary">
                Nothing in this project depends on this code unit.
              </p>
            )}
            {q.data.affected.length > 0 && (
              <details>
                <summary className="cursor-pointer text-caption text-volt-ink hover:underline">
                  Show {q.data.affected.length} affected code unit{q.data.affected.length === 1 ? '' : 's'}
                </summary>
                <ul className="mt-2 space-y-1 font-mono text-caption">
                  {q.data.affected.map((a) => (
                    <li key={a.id} className="flex items-center justify-between gap-2">
                      <Link to={`/subroutines/${a.id}`} className="truncate text-volt-ink hover:underline">
                        {a.name}
                      </Link>
                      <span className="flex items-center gap-1 text-ink-tertiary">
                        <Badge tone={badgeToneForState(a.state)}>{a.state}</Badge>
                        <span title={a.reason}>{a.reason.startsWith('direct') ? '↰' : a.reason === 'shared-storage' ? '↔' : '↑'}</span>
                      </span>
                    </li>
                  ))}
                </ul>
              </details>
            )}
          </>
        )}
      </CardBody>
    </Card>
  );
}

// ──────────────────────────────────────────────────────────────────────
// Phase 9.2.c — language-aware extraction help text. Brief blurbs per
// language, calibrated to what reviewers can expect from the extractor
// on that schema. Shorter for Delphi (cleaner mapping vs .NET / Java);
// longer + cautionary for C++ (more open questions expected because of
// templates, ownership and UB).
// ──────────────────────────────────────────────────────────────────────

type ExtractionHelp = {
  id: string;
  label: string;
  /** Plain-English copy describing what the extractor will look for. */
  body: string;
  /** Tailwind classes for the bordered banner. */
  borderClass: string;
  labelTextClass: string;
};

const HELP_FORTRAN: ExtractionHelp = {
  id: 'fortran-f77',
  label: 'Fortran extraction',
  body: 'The extractor will look for invariants, section contracts, I/O side effects, and edge cases. COMMON-block reads, IMPLICIT typing surprises, and BLOCK DATA initialisers are first-class concerns; expect 3–6 invariants and 1–3 open questions on a typical subroutine.',
  borderClass: 'border-l-status-info',
  labelTextClass: 'text-status-info',
};
const HELP_COBOL: ExtractionHelp = {
  id: 'cobol',
  label: 'COBOL extraction',
  body: 'The extractor will look for invariants, section contracts, and I/O side effects with focus on VSAM keys, CICS interactions, and PIC field truncation. EVALUATE WHEN OTHER fall-through and copybook redefines are common open questions.',
  borderClass: 'border-l-status-ok',
  labelTextClass: 'text-status-ok',
};
const HELP_DELPHI: ExtractionHelp = {
  id: 'delphi',
  label: 'Delphi extraction',
  body: 'Cleanest mapping of the four — the curated RTL table (per ADR-025) means object lifetimes, properties, and events translate to .NET / Java with few open questions. Expect a tight extraction surface; SME review is usually short.',
  borderClass: 'border-l-wave-2',
  labelTextClass: 'text-wave-2',
};
const HELP_CPP: ExtractionHelp = {
  id: 'cpp',
  label: 'C++ extraction — expect more open questions',
  body: 'Templates, ownership models, undefined behaviour, and noexcept contracts each get their own claim kind. Many functions surface 2–3 open questions per extraction because the source under-specifies ownership or relies on UB that does not map cleanly. Per ADR-027, the Java target may suggest a JNA fallback when template constraints exceed what generics can express.',
  borderClass: 'border-l-status-warn',
  labelTextClass: 'text-status-warn',
};
const HELP_VB6: ExtractionHelp = {
  id: 'vb6',
  label: 'VB6 extraction — flag the swallows + the COM',
  body: 'On Error Resume Next blocks become on_error_handler claims; the extractor surfaces narrow Err.Number filters as Open Questions because most "intentional" swallows turn out to mask real errors at scale. Every CreateObject / GetObject site becomes a com_interop_contract claim — the customer must source modern equivalents during Discovery, not the harness. Default-property access (rs!Field, txtCustomer in a String context) explodes into typed reads in the .NET 10 port.',
  borderClass: 'border-l-sand-300',
  labelTextClass: 'text-ink-secondary',
};

function helpForSchemaId(schemaId: string | null): ExtractionHelp | null {
  switch (schemaId) {
    case 'fortran-f77': return HELP_FORTRAN;
    case 'cobol':       return HELP_COBOL;
    case 'delphi':      return HELP_DELPHI;
    case 'cpp':         return HELP_CPP;
    case 'vb6':         return HELP_VB6;
    default:            return null;
  }
}
