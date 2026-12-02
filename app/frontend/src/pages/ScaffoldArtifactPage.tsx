import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useMemo, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { ArrowLeft, ChevronDown, ClipboardCheck, Cog, GitCommit, GitBranch, RefreshCcw, ShieldCheck } from 'lucide-react';
import { api, type ScaffoldFile } from '@/lib/api';
import { Skeleton } from '@/components/Skeleton';
import { ErrorBlock } from '@/components/ErrorBlock';
import { Badge } from '@/components/Badge';
import { Button } from '@/components/Button';
import { ProviderStrip } from '@/components/ProviderStrip';
import { ProviderSettingsCard } from '@/components/ProviderSettingsCard';
import { MonacoSource, type TodoMarker } from '@/components/MonacoSource';
import { ScaffoldFileTree } from '@/components/ScaffoldFileTree';
import { TraceabilityPanel } from '@/components/TraceabilityPanel';
import { TargetSelector } from '@/components/TargetSelector';
import { ConfirmModal } from '@/components/ConfirmModal';
import { WorkflowRail } from '@/components/WorkflowRail';
import { prettyStack } from '@/lib/targetStacks';
import { PreviewButton, PreviewPanel, usePreview } from '@/components/PreviewPanel';

export function ScaffoldArtifactPage() {
  const { id = '' } = useParams<{ id: string }>();    // scaffold id
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const scaffold = useQuery({
    queryKey: ['scaffold', id],
    queryFn: () => api.getScaffold(id),
    enabled: !!id,
  });
  // getSpec(specId) — the evidence endpoint — carries subroutine.id and
  // .sourceLanguage directly. This replaces a walk through /my-reviews that
  // only worked by accident (that endpoint's rows happen to carry specId,
  // but a routine already SCAFFOLDED/COMMITTED falls out of the review
  // queue entirely, which silently broke the traceability panel and made
  // a "regenerate" flow impossible to build on top of it).
  const evidence = useQuery({
    queryKey: ['spec-by-id', scaffold.data?.specId],
    queryFn: () => api.getSpec(scaffold.data!.specId),
    enabled: !!scaffold.data?.specId,
  });
  // Full claim text for the traceability panel lives on the subroutine-keyed
  // spec endpoint, not the evidence one — chain off the subroutine id above.
  const spec = useQuery({
    queryKey: ['spec-for-subroutine', evidence.data?.subroutine?.id],
    queryFn: () => api.getSpecForSubroutine(evidence.data!.subroutine!.id),
    enabled: !!evidence.data?.subroutine?.id,
  });

  const [activePath, setActivePath] = useState<string | null>(null);
  const [committing, setCommitting] = useState(false);
  const [commitError, setCommitError] = useState<string | null>(null);
  const [regenTarget, setRegenTarget] = useState<string | null>(null);
  const previewState = usePreview(id, scaffold.data?.targetPlatform ?? '');
  const [detailsOpen, setDetailsOpen] = useState(false);

  const files = scaffold.data?.files ?? [];
  const treeFiles = files.map((f) => ({ path: f.path, language: f.language, todoCount: f.todoCount }));
  const active = useMemo<ScaffoldFile | null>(() => {
    if (!files.length) return null;
    // Default to the first file that actually cites a spec claim, not just
    // files[0] — which is whatever the generator emitted first (often a
    // build-config file like pom.xml with zero citations). Landing there
    // makes the "Derived from" panel show "0 signed-spec claims" on first
    // load even when the package is fully traceable, which reads as broken
    // rather than as "you happen to be looking at the one file with none."
    // Among those, open the code that carries the behaviour — a service / controller / handler in main source —
    // rather than a schema.sql or properties file that happens to cite a claim too.
    const rank = (p: string) => {
      const name = p.split('/').pop() ?? p;
      let r = 0;
      if (/\.(sql|properties|xml|json|ya?ml|md|txt|csproj|toml|cfg|ini)$/i.test(name)) r += 4;
      if (/(^|\/)(test|tests|__tests__)\//i.test(p) || /tests?\.\w+$/i.test(name)) r += 2;
      if (!/(service|controller|handler|calculator|logic|api)/i.test(name)) r += 1;
      return r;
    };
    const cited = files.filter((f) => f.derivedFromClaimIds.length > 0);
    const pool = cited.length ? cited : files;
    const defaultPath = [...pool].sort((a, b) => rank(a.path) - rank(b.path))[0].path;
    const path = activePath ?? defaultPath;
    return files.find((f) => f.path === path) ?? files[0];
  }, [files, activePath]);

  const todoMarkers = useMemo<TodoMarker[]>(() => {
    if (!active) return [];
    const marks: TodoMarker[] = [];
    const lines = active.content.split('\n');
    lines.forEach((line, i) => {
      if (line.includes('TODO') || line.includes('NotImplementedException')) {
        const tooltip = active.derivedFromClaimIds.length > 0
          ? `Engineer-implementation TODO · derived from ${active.derivedFromClaimIds.join(', ')}`
          : 'Engineer-implementation TODO';
        marks.push({ lineStart: i + 1, lineEnd: i + 1, tooltip });
      }
    });
    return marks;
  }, [active]);

  if (scaffold.isPending) {
    return <div className="mx-auto max-w-[1600px] space-y-4 p-4 lg:p-6"><Skeleton className="h-12 w-96" /><Skeleton className="h-[600px] w-full" /></div>;
  }
  if (scaffold.isError) {
    return <div className="mx-auto max-w-[1700px] p-4 lg:p-6"><ErrorBlock title="Could not load scaffold" message={scaffold.error.message} onRetry={() => scaffold.refetch()} /></div>;
  }

  const sc = scaffold.data;
  const sourceLanguage = evidence.data?.subroutine?.sourceLanguage ?? null;

  const onCommit = async () => {
    setCommitting(true);
    setCommitError(null);
    try {
      await api.commitScaffold(sc.id, { commitMessage: `scaffold(${sc.specId.slice(0, 8)}): generated package` });
      await queryClient.invalidateQueries({ queryKey: ['scaffold', id] });
    } catch (e) {
      setCommitError(e instanceof Error ? e.message : String(e));
    } finally {
      setCommitting(false);
    }
  };

  const isCommitted = sc.state === 'COMMITTED';

  return (
    <div className="flex h-full min-h-0 flex-col">
      <header className="border-b border-line-subtle bg-raised px-6 py-2">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <div className="flex items-center gap-3">
            <Link
              to={evidence.data?.subroutine?.id ? `/subroutines/${evidence.data.subroutine.id}` : '/scaffolds'}
              className="rounded-md p-1.5 text-ink-secondary hover:bg-sunken hover:text-ink-primary"
              aria-label={evidence.data?.subroutine?.name ? `Back to ${evidence.data.subroutine.name}` : 'Back to generated code'}
            >
              <ArrowLeft className="h-4 w-4" aria-hidden="true" />
            </Link>
            <span className="flex h-8 w-8 items-center justify-center rounded-md bg-status-warn/10 text-status-scaffolded">
              <Cog className="h-4 w-4" aria-hidden="true" />
            </span>
            <div>
              {/* Name the routine above the heading (the heading text itself is what the demo specs look for). */}
              <p className="label">
                Generated package{evidence.data?.subroutine?.name ? ` · ${evidence.data.subroutine.name}` : ''}
              </p>
              <h1 className="font-mono text-h-md font-semibold text-ink-primary">
                {sc.fileCount} files · {sc.todoCount} TODOs · {prettyStack(sc.targetPlatform)}
              </h1>
              {sc.unit && (
                <p className="text-caption text-ink-secondary" data-testid="scaffold-unit">
                  Faithful 1:1 conversion of <span className="font-mono">{sc.unit.path}</span> · {sc.unit.routineCount} code units, {sc.unit.signedSpecCount} with a signed spec
                </p>
              )}
            </div>
            <Badge tone={isCommitted ? 'signed' : 'scaffolded'}>{isCommitted ? 'Committed' : 'Generated'}</Badge>
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <Link
              to={`/scaffolds/${sc.id}/validation`}
              className="inline-flex items-center gap-1.5 rounded-md border border-line-subtle bg-canvas px-3 py-1.5 font-mono text-caption text-ink-secondary hover:bg-sunken hover:text-ink-primary"
              data-testid="open-validation-report"
              title="Validation: compile · test pack · cross-runtime equivalence"
            >
              <ClipboardCheck className="h-3.5 w-3.5" aria-hidden="true" />
              Validation report
            </Link>
            {/* The target picker used to live only on spec-review, before a
                scaffold existed — once one did, there was no way back to it.
                Regeneration overwrites the package in place (one scaffold per
                spec), so it goes through a confirmation, same as re-extract. */}
            <button
              type="button"
              onClick={() => setRegenTarget(sc.targetPlatform)}
              className="inline-flex items-center gap-1.5 rounded-md border border-line-subtle bg-canvas px-3 py-1.5 font-mono text-caption text-ink-secondary hover:bg-sunken hover:text-ink-primary"
              data-testid="regenerate-cta"
            >
              <RefreshCcw className="h-3.5 w-3.5" aria-hidden="true" />
              Regenerate · other stack
            </button>
            <PreviewButton state={previewState} />
            {!isCommitted && (
              <Button
                variant="secondary"
                size="md"
                onClick={onCommit}
                loading={committing}
                title="Records a placeholder commit — Git isn't connected for this project yet"
              >
                <GitCommit className="h-4 w-4" />
                Commit to Git
                <span className="ml-1.5 text-micro font-normal text-ink-tertiary">(not connected)</span>
              </Button>
            )}
            {isCommitted && sc.git && (
              <a
                href={sc.git.commitUrl}
                target="_blank"
                rel="noreferrer"
                onClick={(e) => e.preventDefault()}
                className="inline-flex items-center gap-1.5 rounded-md border border-line-subtle bg-canvas px-3 py-1.5 font-mono text-caption text-ink-secondary hover:bg-sunken hover:text-ink-primary"
                title={`Simulated commit\n${sc.git.commitUrl}`}
              >
                <GitBranch className="h-3.5 w-3.5" aria-hidden="true" />
                {sc.git.branch}
                <span className="text-ink-tertiary">·</span>
                {sc.git.commitHash}
              </a>
            )}
          </div>
        </div>
        <div className="mt-1">
          <WorkflowRail state={sc.state} />
          {/* Whether the package builds, passes its tests and its quality checks — on the page, not only in the report. */}
          <GateStrip scaffoldId={sc.id} />
        </div>
      </header>

      <PreviewPanel state={previewState} />

      {commitError && (
        <div className="px-6 py-3"><ErrorBlock title="Commit failed" message={commitError} /></div>
      )}

      {/* One thin row: what this package derives from, and a toggle for how it was generated. The code gets the room. */}
      <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1 border-b border-line-subtle bg-raised px-6 py-1.5 font-mono text-caption text-ink-secondary">
        {spec.data?.signature ? (
          <div className="flex flex-wrap items-center gap-x-4 gap-y-1">
            <span className="inline-flex items-center gap-1.5 text-status-signed">
              <ShieldCheck className="h-3.5 w-3.5" aria-hidden="true" />
              <span className="font-semibold">Derived from a signed spec</span>
            </span>
            <span>signer <span className="text-ink-primary">{spec.data.signature.signerDisplay}</span></span>
            <span title={spec.data.signature.specCanonicalHash}>hash <span className="text-ink-primary">{spec.data.signature.specCanonicalHash.slice(0, 16)}…</span></span>
          </div>
        ) : <span />}
        <button
          type="button"
          onClick={() => setDetailsOpen((v) => !v)}
          aria-expanded={detailsOpen}
          className="inline-flex items-center gap-1 rounded px-1.5 py-0.5 text-ink-tertiary hover:text-ink-primary"
          data-testid="generation-details-toggle"
        >
          Generation details
          <ChevronDown className={`h-3.5 w-3.5 transition-transform ${detailsOpen ? 'rotate-180' : ''}`} aria-hidden="true" />
        </button>
      </div>

      {detailsOpen && (
        <div data-testid="generation-details">
          <ProviderStrip
            info={sc.llmCall ? {
              name: sc.llmCall.provider,
              model: sc.llmCall.model,
              configVersion: sc.llmCall.providerConfigVersion,
              promptTemplateId: sc.llmCall.promptTemplateId,
              promptTemplateVersion: sc.llmCall.promptTemplateVersion,
            } as any : null}
            latencyMs={sc.llmCall?.latencyMs}
            tokens={sc.llmCall ? { in: sc.llmCall.inputTokens, out: sc.llmCall.outputTokens } : undefined}
          />
          <div className="border-b border-line-subtle bg-canvas/40 px-6 py-2">
            <ProviderSettingsCard
              compact
              chipsOnly
              override={
                sc.llmCall
                  ? {
                      provider: sc.llmCall.provider,
                      model: sc.llmCall.model,
                      configVersion: sc.llmCall.providerConfigVersion,
                      promptId: sc.llmCall.promptTemplateId,
                      promptVersion: sc.llmCall.promptTemplateVersion,
                    }
                  : undefined
              }
            />
          </div>
        </div>
      )}

      <div className="grid flex-1 min-h-0 grid-cols-1 divide-y divide-line-subtle overflow-y-auto bg-canvas lg:grid-cols-[240px_minmax(0,1fr)_minmax(0,360px)] lg:divide-x lg:divide-y-0 lg:overflow-visible">
        {/* File tree */}
        <div className="h-52 min-h-0 overflow-y-auto bg-raised lg:h-auto">
          <div className="border-b border-line-subtle px-3 py-2 label">
            Package
          </div>
          <ScaffoldFileTree files={treeFiles} activePath={active?.path ?? null} onSelect={setActivePath} />
        </div>

        {/* Code editor */}
        <div className="h-[420px] min-h-0 flex flex-col bg-canvas lg:h-auto">
          <div className="shrink-0 flex items-center justify-between border-b border-line-subtle bg-raised px-4 py-2 font-mono text-caption text-ink-secondary">
            <span>{active?.path}</span>
            <span className="text-ink-tertiary">{active?.lineCount ?? '—'} lines · {active?.todoCount ?? 0} TODOs</span>
          </div>
          {active ? (
            <div className="flex-1 min-h-0">
              <MonacoSource
                value={active.content}
                language={active.language as any}
                height="100%"
                todoMarkers={todoMarkers}
                theme="astra-dark"
              />
            </div>
          ) : (
            <div className="flex flex-1 items-center justify-center font-mono text-caption text-ink-tertiary">
              Empty package
            </div>
          )}
        </div>

        {/* Traceability panel */}
        <div
          role="region"
          aria-label="Traceability"
          tabIndex={0}
          className="max-h-64 min-h-0 overflow-y-auto bg-raised lg:max-h-none"
        >
          <TraceabilityPanel spec={spec.data ?? null} claimIds={active?.derivedFromClaimIds ?? []} />
        </div>
      </div>

      <ConfirmModal
        open={regenTarget !== null}
        title="Regenerate this package?"
        body={`This overwrites the ${prettyStack(sc.targetPlatform)} package with a fresh generation for the stack you pick below.`}
        consequences={[
          'The current files are replaced — anything you read here is gone unless you copied it out.',
          isCommitted
            ? 'This package was committed to Git. Regenerating does not touch that commit, but the two will now disagree.'
            : 'Any validation runs against the current package become stale.',
          'Generation calls the model again and is billed as a fresh request.',
        ]}
        confirmLabel={regenTarget ? `Generate ${prettyStack(regenTarget)}` : 'Generate'}
        confirmDisabled={!regenTarget}
        onConfirm={() => {
          if (!regenTarget) return;
          navigate(`/specs/${sc.specId}/scaffold?target=${encodeURIComponent(regenTarget)}`);
        }}
        onClose={() => setRegenTarget(null)}
        testId="regenerate-confirm"
      >
        {regenTarget && (
          <TargetSelector value={regenTarget} onChange={setRegenTarget} sourceLanguage={sourceLanguage} compact />
        )}
      </ConfirmModal>
    </div>
  );
}

const GATE_STAGES: Array<{ stage: string; label: string }> = [
  { stage: 'COMPILE', label: 'Build' },
  { stage: 'TEST_PACK', label: 'Tests' },
  { stage: 'QUALITY', label: 'Quality' },
];

function GateStrip({ scaffoldId }: { scaffoldId: string }) {
  const runs = useQuery({
    queryKey: ['validation-runs', scaffoldId],
    queryFn: () => api.listValidationRuns(scaffoldId),
    refetchInterval: 20_000,
  });
  if (!runs.data) return null;
  const latest = (stage: string) =>
    [...runs.data.runs]
      .filter((r) => r.stage === stage)
      .sort((a, b) => String(b.startedAt).localeCompare(String(a.startedAt)))[0];
  return (
    <div className="flex flex-wrap items-center gap-x-4 gap-y-1 text-caption" data-testid="scaffold-gate-strip">
      {GATE_STAGES.map(({ stage, label }) => {
        const r = latest(stage);
        const st = r?.status ?? 'NOT_RUN';
        const tone =
          st === 'PASSED' ? 'text-status-ok' : st === 'FAILED' || st === 'ERRORED' ? 'text-status-failed' : 'text-ink-secondary';
        const word =
          st === 'PASSED' ? 'passed' : st === 'FAILED' ? 'failed' : st === 'ERRORED' ? 'errored' : st === 'RUNNING' ? 'running…' : 'not run';
        return (
          <span key={stage} className={tone} title={r?.summary || undefined}>
            {label} <strong>{word}</strong>
          </span>
        );
      })}
      {runs.data.runs.length === 0 ? (
        <Link
          to={`/scaffolds/${scaffoldId}/validation?start=checks`}
          className="font-medium text-ink-link hover:underline"
          data-testid="scaffold-gate-run-checks"
        >
          Run the checks
        </Link>
      ) : (
        <Link to={`/scaffolds/${scaffoldId}/validation`} className="text-ink-link hover:underline">
          Details
        </Link>
      )}
    </div>
  );
}
