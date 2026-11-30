import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Boxes, CheckCircle2, Cloud, KeyRound, Loader2, PlugZap, RotateCcw, Save, ShieldCheck, XCircle,
} from 'lucide-react';
import { api, ApiError, type LlmTestResult } from '@/lib/api';
import { Card, CardBody, CardHeader } from '@/components/Card';
import { Badge } from '@/components/Badge';
import { Button } from '@/components/Button';
import { Skeleton } from '@/components/Skeleton';
import { ErrorBlock } from '@/components/ErrorBlock';

/**
 * LLM provider settings: set the Anthropic API key from the UI
 * and prove it works with a live Test Connection call.
 *
 * The key is write-only: this page sends it once and the API only ever
 * returns a masked hint (e.g. "sk-ant-…AA"). A key saved here is stored in
 * platform config and applied to the running process immediately; if the
 * API booted in mock fallback (no key at startup), the status endpoint
 * reports that a restart is needed and this page surfaces it honestly.
 */
export function LlmSettingsPage() {
  const qc = useQueryClient();
  const whoami = useQuery({ queryKey: ['whoami'], queryFn: api.whoami });
  const isAdmin = whoami.data?.persona === 'admin';

  const settings = useQuery({ queryKey: ['llm-settings'], queryFn: api.getLlmSettings });
  const models = useQuery({ queryKey: ['llm-models'], queryFn: () => api.getLlmModels(30) });

  const [draftKey, setDraftKey] = useState('');
  const [draftRoute, setDraftRoute] = useState<'direct' | 'foundry' | null>(null);
  const [draftEndpoint, setDraftEndpoint] = useState<string | null>(null);
  const [testResult, setTestResult] = useState<LlmTestResult | null>(null);

  const invalidate = () => qc.invalidateQueries({ queryKey: ['llm-settings'] });

  const saveKey = useMutation({
    mutationFn: (key: string) => api.setLlmKey(key),
    onSuccess: () => {
      setDraftKey('');
      setTestResult(null);
      invalidate();
    },
  });
  const clearKey = useMutation({
    mutationFn: api.clearLlmKey,
    onSuccess: () => {
      setTestResult(null);
      invalidate();
    },
  });
  const saveRoute = useMutation({
    mutationFn: (v: { route: 'direct' | 'foundry'; endpoint?: string }) => api.setLlmRoute(v.route, v.endpoint),
    onSuccess: () => {
      setDraftRoute(null);
      setDraftEndpoint(null);
      setTestResult(null);
      invalidate();
      qc.invalidateQueries({ queryKey: ['llm-models'] });
    },
  });
  const testFoundry = useMutation({
    mutationFn: (endpoint: string) => api.testFoundryRoute(endpoint),
    onSuccess: (r) => setTestResult(r),
    onError: () => setTestResult(null),
  });
  const test = useMutation({
    mutationFn: api.testLlmConnection,
    onSuccess: (r) => setTestResult(r),
    onError: () => setTestResult(null),
  });

  if (settings.isPending) {
    return (
      <div className="mx-auto max-w-[900px] space-y-4 p-4 lg:p-6">
        <Skeleton className="h-10 w-72" />
        <Skeleton className="h-64 w-full" />
      </div>
    );
  }
  if (settings.isError || !settings.data) {
    return (
      <div className="mx-auto max-w-[900px] p-4 lg:p-6">
        <ErrorBlock title="Could not load the model provider settings" message={String(settings.error)} />
      </div>
    );
  }

  const s = settings.data;
  const route = s.route ?? 'direct';
  const onFoundry = route === 'foundry';
  const chosenRoute = draftRoute ?? route;
  const endpointValue = draftEndpoint ?? s.foundry?.endpoint ?? '';
  const routeChanged = chosenRoute !== route || (chosenRoute === 'foundry' && endpointValue.trim() !== (s.foundry?.endpoint ?? ''));
  const mutationError =
    (saveKey.error as ApiError | null) ??
    (clearKey.error as ApiError | null) ??
    (saveRoute.error as ApiError | null) ??
    (testFoundry.error as ApiError | null) ??
    (test.error as ApiError | null);

  return (
    <div className="mx-auto max-w-[900px] space-y-6 p-4 lg:p-6 fadeup" data-testid="llm-settings-page">
      <header>
        <p className="label">
          Platform · Admin
        </p>
        <h1 className="mt-1 text-h-lg font-semibold tracking-tight text-ink-primary">Model provider</h1>
        <p className="mt-2 max-w-2xl text-body text-ink-secondary">
          Where the platform reaches Claude for extraction, generation and documentation: directly with an Anthropic
          API key, or through Azure AI Foundry with the API's own Azure identity (no key). Switch either way at any time.
        </p>
      </header>

      {/* ── Current status ─────────────────────────────────────────── */}
      <Card>
        <CardHeader
          title={<span className="flex items-center gap-2"><ShieldCheck className="h-4 w-4 text-ink-tertiary" />Current configuration</span>}
        />
        <CardBody>
          <dl className="grid grid-cols-1 gap-x-8 gap-y-3 sm:grid-cols-2">
            <div>
              <dt className="label">Provider</dt>
              <dd className="mt-0.5 flex items-center gap-2 font-mono text-sm text-ink-primary">
                {s.configuredProvider}
                {s.activeProvider === s.configuredProvider
                  ? <Badge tone="success">active</Badge>
                  : <Badge tone="review">running as {s.activeProvider}</Badge>}
              </dd>
            </div>
            <div>
              <dt className="label">Default model</dt>
              <dd className="mt-0.5 font-mono text-sm text-ink-primary">{s.model}</dd>
            </div>
            <div>
              <dt className="label">Route</dt>
              <dd className="mt-0.5 flex items-center gap-2 text-sm text-ink-primary" data-testid="llm-route-current">
                {onFoundry ? 'Azure AI Foundry · managed identity' : 'Anthropic · API key'}
                {onFoundry && s.foundry?.sendsModel && (
                  <span className="font-mono text-caption text-ink-tertiary">sends {s.foundry.sendsModel}</span>
                )}
              </dd>
            </div>
            <div>
              <dt className="label">Endpoint</dt>
              <dd className="mt-0.5 font-mono text-sm text-ink-primary">{s.endpoint ?? s.baseUrl}</dd>
            </div>
            <div>
              <dt className="label">API key</dt>
              <dd className="mt-0.5 flex items-center gap-2 font-mono text-sm text-ink-primary">
                {s.keyConfigured ? (
                  <>
                    <span>{s.keyHint || 'configured'}</span>
                    <Badge tone={s.keySource === 'database' ? 'info' : 'neutral'}>
                      {s.keySource === 'database' ? 'set here' : 'from environment'}
                    </Badge>
                    {/* Whether it works, not just whether it is set: the same signal as the top-bar status dot. */}
                    {onFoundry ? (
                      <Badge tone="neutral">kept, not used on the Foundry route</Badge>
                    ) : s.keyRejected ? (
                      <Badge tone="failed" data-testid="llm-key-rejected">rejected by Anthropic — calls are failing</Badge>
                    ) : (
                      <Badge tone="success">working</Badge>
                    )}
                  </>
                ) : (
                  <Badge tone="failed">not configured</Badge>
                )}
              </dd>
            </div>
          </dl>

          {/* Test beside the status it proves: a live, zero-cost call to the models endpoint with the effective key. */}
          <div className="mt-4 space-y-3 border-t border-line-subtle pt-4" data-testid="llm-test-connection">
            <Button
              variant="secondary"
              onClick={() => test.mutate()}
              disabled={!isAdmin || (!onFoundry && !s.keyConfigured) || test.isPending}
              title={!isAdmin ? 'Admin only' : !onFoundry && !s.keyConfigured ? 'No key configured' : undefined}
            >
              {test.isPending
                ? <Loader2 className="h-4 w-4 animate-spin" />
                : <PlugZap className="h-4 w-4" />}
              Test connection
            </Button>

            {testResult && (
              <div
                className={`flex items-start gap-2 rounded border px-3 py-2 text-sm ${
                  testResult.ok
                    ? 'border-status-ok/40 bg-status-ok/10 text-status-ok'
                    : 'border-status-fail/40 bg-status-fail/10 text-status-fail'
                }`}
                data-testid="llm-test-result"
              >
                {testResult.ok
                  ? <CheckCircle2 className="mt-0.5 h-4 w-4 shrink-0" />
                  : <XCircle className="mt-0.5 h-4 w-4 shrink-0" />}
                <div>
                  {testResult.ok ? (
                    <>
                      <p className="font-medium">
                        Connected to {testResult.endpoint} in {testResult.latencyMs} ms.
                      </p>
                      {testResult.models && testResult.models.length > 0 && (
                        <p className="mt-0.5 font-mono text-xs opacity-80">
                          models: {testResult.models.join(', ')}
                        </p>
                      )}
                    </>
                  ) : (
                    <p className="font-medium">{testResult.error}</p>
                  )}
                </div>
              </div>
            )}
            <p className="text-caption text-ink-tertiary">
              {onFoundry
                ? 'Sends a one-token request to the Foundry deployment with the API\'s Azure identity'
                : 'Makes a zero-cost call to Anthropic\'s models endpoint with the key in use now'}
              {!isAdmin ? ' · Admin only' : ''}.
            </p>
          </div>

          {s.requiresRestart && (
            <p className="mt-4 rounded border border-status-warn/40 bg-status-warn/10 px-3 py-2 text-sm text-status-warn">
              A key is saved, but the API started without one and is running the mock
              provider. Restart the API service to activate real Claude calls.
            </p>
          )}
        </CardBody>
      </Card>

      {/* ── Route: direct Anthropic or Azure AI Foundry ────────────── */}
      <Card data-testid="llm-route">
        <CardHeader
          title={<span className="flex items-center gap-2"><Cloud className="h-4 w-4 text-ink-tertiary" />Route to Claude</span>}
          description="Both routes stay available; switching takes effect on the next call, with no restart."
        />
        <CardBody className="space-y-3">
          <div className="grid gap-2 sm:grid-cols-2" role="radiogroup" aria-label="Route to Claude">
            {([
              { id: 'direct', title: 'Anthropic API', note: 'Anthropic\'s API with the key below.' },
              { id: 'foundry', title: 'Azure AI Foundry', note: 'Claude deployed in your Azure subscription; the API signs in with its managed identity, no key.' },
            ] as const).map((o) => (
              <button
                key={o.id}
                type="button"
                role="radio"
                aria-checked={chosenRoute === o.id}
                disabled={!isAdmin}
                onClick={() => setDraftRoute(o.id)}
                data-testid={`llm-route-${o.id}`}
                className={`rounded-md border px-3 py-2 text-left disabled:cursor-not-allowed ${
                  chosenRoute === o.id ? 'border-volt bg-volt/10' : 'border-line-subtle hover:bg-sunken'
                }`}
              >
                <span className="flex items-center gap-2 text-sm font-medium text-ink-primary">
                  {o.title}
                  {route === o.id && <Badge tone="success">in use</Badge>}
                </span>
                <span className="mt-0.5 block text-caption text-ink-tertiary">{o.note}</span>
              </button>
            ))}
          </div>
          {chosenRoute === 'foundry' && (
            <div className="space-y-1">
              <label className="label" htmlFor="llm-foundry-endpoint">Foundry endpoint</label>
              <input
                id="llm-foundry-endpoint"
                value={endpointValue}
                onChange={(e) => setDraftEndpoint(e.target.value)}
                disabled={!isAdmin}
                placeholder="https://my-resource.services.ai.azure.com"
                className="w-full rounded border border-line-subtle bg-raised px-3 py-2 font-mono text-sm text-ink-primary placeholder:text-ink-tertiary focus:border-brand focus:outline-none disabled:cursor-not-allowed disabled:opacity-60"
                data-testid="llm-foundry-endpoint"
              />
              {s.foundry && (
                <p className="font-mono text-caption text-ink-tertiary">
                  deployments: Sonnet → {s.foundry.deployments.sonnet} · Haiku → {s.foundry.deployments.haiku} · Opus → {s.foundry.deployments.opus}
                </p>
              )}
            </div>
          )}
          <div className="flex flex-wrap items-center gap-2">
            <Button
              variant="primary"
              onClick={() => saveRoute.mutate({ route: chosenRoute, endpoint: chosenRoute === 'foundry' ? endpointValue.trim() : undefined })}
              disabled={!isAdmin || !routeChanged || saveRoute.isPending}
              data-testid="llm-route-save"
            >
              {saveRoute.isPending ? <Loader2 className="h-4 w-4 animate-spin" /> : <Save className="h-4 w-4" />}
              Use this route
            </Button>
            {chosenRoute === 'foundry' && !onFoundry && (
              <Button
                variant="secondary"
                onClick={() => testFoundry.mutate(endpointValue.trim())}
                disabled={!isAdmin || endpointValue.trim().length === 0 || testFoundry.isPending}
                data-testid="llm-route-test-foundry"
              >
                {testFoundry.isPending ? <Loader2 className="h-4 w-4 animate-spin" /> : <PlugZap className="h-4 w-4" />}
                Test Foundry first
              </Button>
            )}
            <span className="text-caption text-ink-tertiary">
              {isAdmin ? 'Then press Test connection above to prove it.' : 'Only an Admin can change the route.'}
            </span>
          </div>
          {testFoundry.isSuccess && testResult && (
            <p
              className={`text-sm ${testResult.ok ? 'text-status-ok' : 'text-status-fail'}`}
              data-testid="llm-route-test-result"
            >
              {testResult.ok
                ? `Foundry answered in ${testResult.latencyMs} ms (${testResult.models?.join(', ') ?? 'deployment'}). Nothing has changed yet.`
                : testResult.error}
            </p>
          )}
        </CardBody>
      </Card>

      {/* ── Models in use ──────────────────────────────────────────── */}
      {/* One key, several models: each job is configured separately, and what was actually called comes from the
          call ledger — so "Default model" above is not mistaken for the whole story. */}
      <Card data-testid="llm-models-in-use">
        <CardHeader
          title={<span className="flex items-center gap-2"><Boxes className="h-4 w-4 text-ink-tertiary" />Models in use</span>}
          description="Every job uses the key above; each picks its own model."
        />
        <CardBody>
          {models.isPending ? (
            <Skeleton className="h-32 w-full" />
          ) : models.isError || !models.data ? (
            <p className="text-sm text-ink-tertiary">Could not load the model list: {String(models.error)}</p>
          ) : (
            <div className="space-y-5">
              <div>
                <p className="label mb-1.5">Configured</p>
                <table className="w-full text-sm">
                  <tbody>
                    {models.data.configured.map((c) => (
                      <tr key={c.purpose} className="border-t border-line-subtle first:border-t-0">
                        <td className="py-1.5 pr-4 text-ink-secondary">{c.purpose}</td>
                        <td className="py-1.5 font-mono text-ink-primary">{c.model}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
              <div>
                <p className="label mb-1.5">Called in the last {models.data.days} days</p>
                {models.data.used.length === 0 ? (
                  <p className="text-sm text-ink-tertiary">No real model calls in this period.</p>
                ) : (
                  <table className="w-full text-sm" data-testid="llm-models-used">
                    <thead>
                      <tr className="text-left text-caption text-ink-tertiary">
                        <th className="pb-1 pr-4 font-medium">Job</th>
                        <th className="pb-1 pr-4 font-medium">Model</th>
                        <th className="pb-1 pr-4 text-right font-medium">Calls</th>
                        <th className="pb-1 pr-4 text-right font-medium">Cost</th>
                        <th className="pb-1 text-right font-medium">Last used</th>
                      </tr>
                    </thead>
                    <tbody>
                      {models.data.used.map((u) => (
                        <tr key={u.model + u.purpose} className="border-t border-line-subtle" title={`Prompts: ${u.prompts.join(', ')}`}>
                          <td className="py-1.5 pr-4 text-ink-secondary">{u.purpose}</td>
                          <td className="py-1.5 pr-4 font-mono text-ink-primary">{u.model}</td>
                          <td className="py-1.5 pr-4 text-right font-mono text-ink-primary">
                            {u.calls.toLocaleString()}
                            {u.failures > 0 && <span className="ml-1 text-status-fail">({u.failures.toLocaleString()} failed)</span>}
                          </td>
                          <td className="py-1.5 pr-4 text-right font-mono text-ink-secondary">${u.costUsd.toFixed(2)}</td>
                          <td className="py-1.5 text-right text-ink-tertiary">{new Date(u.lastUsedAt).toLocaleDateString()}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                )}
              </div>
            </div>
          )}
        </CardBody>
      </Card>

      {/* ── Set key ────────────────────────────────────────────────── */}
      <Card>
        <CardHeader title={<span className="flex items-center gap-2"><KeyRound className="h-4 w-4 text-ink-tertiary" />Set API key</span>} />
        <CardBody>
          {/* Same shape for everyone: a non-Admin sees the field disabled, with who can change it as its hint. */}
          {(
            <div className="space-y-3">
              <div className="flex flex-col gap-2 sm:flex-row">
                <input
                  type="password"
                  autoComplete="off"
                  value={draftKey}
                  onChange={(e) => setDraftKey(e.target.value)}
                  disabled={!isAdmin}
                  placeholder={isAdmin ? 'sk-ant-…' : 'Admin only'}
                  aria-label="Anthropic API key"
                  className="min-w-0 flex-1 rounded border border-line-subtle bg-raised px-3 py-2 font-mono text-sm text-ink-primary placeholder:text-ink-tertiary focus:border-brand focus:outline-none disabled:cursor-not-allowed disabled:opacity-60"
                />
                <Button
                  variant="primary"
                  onClick={() => saveKey.mutate(draftKey)}
                  disabled={!isAdmin || draftKey.trim().length === 0 || saveKey.isPending}
                >
                  {saveKey.isPending
                    ? <Loader2 className="h-4 w-4 animate-spin" />
                    : <Save className="h-4 w-4" />}
                  Save key
                </Button>
              </div>
              <p className="text-xs text-ink-tertiary">
                {isAdmin
                  ? 'Paste a key from the Anthropic Console. It is stored server-side and never displayed again — only the masked hint above.'
                  : 'Only an Admin can change the API key — switch persona in the menu at the top right.'}
              </p>
              {isAdmin && s.keySource === 'database' && (
                <Button
                  variant="secondary"
                  onClick={() => clearKey.mutate()}
                  disabled={clearKey.isPending}
                >
                  {clearKey.isPending
                    ? <Loader2 className="h-4 w-4 animate-spin" />
                    : <RotateCcw className="h-4 w-4" />}
                  Remove UI-set key (revert to environment)
                </Button>
              )}
            </div>
          )}
        </CardBody>
      </Card>

      {mutationError && (
        <ErrorBlock title="Request failed" message={mutationError.message} />
      )}
    </div>
  );
}
