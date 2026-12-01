import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Ban, Check, Copy, KeyRound, Loader2, Plus } from 'lucide-react';
import { api, apiFetch, ApiError, type AccessToken } from '@/lib/api';
import { Card, CardBody, CardHeader } from '@/components/Card';
import { Badge } from '@/components/Badge';
import { Button } from '@/components/Button';
import { Skeleton } from '@/components/Skeleton';
import { ErrorBlock } from '@/components/ErrorBlock';

const PERSONAS = [
  { id: 'engineer', label: 'Engineer', note: 'extract, generate, run gates' },
  { id: 'sme', label: 'SME', note: 'review and sign specs' },
  { id: 'observer', label: 'Observer', note: 'read only' },
] as const;

/**
 * Automation tokens (password mode): an Admin issues one so a script or an agent can call the platform without a
 * password. The value is shown once; it acts only as the chosen roles (never Admin), expires, and can be revoked.
 */
export function AccessTokensPage() {
  const qc = useQueryClient();
  const whoami = useQuery({ queryKey: ['whoami'], queryFn: api.whoami });
  const isAdmin = whoami.data?.persona === 'admin';
  const authConfig = useQuery({ queryKey: ['auth-config'], queryFn: () => apiFetch<{ mode: string }>('/api/v1/auth/config') });
  const tokens = useQuery({ queryKey: ['access-tokens'], queryFn: api.listAccessTokens, enabled: isAdmin });

  const [name, setName] = useState('');
  const [personas, setPersonas] = useState<string[]>(['engineer']);
  const [days, setDays] = useState(30);
  const [issued, setIssued] = useState<{ value: string; name: string } | null>(null);
  const [copied, setCopied] = useState(false);

  const create = useMutation({
    mutationFn: () => api.createAccessToken(name.trim(), personas, days),
    onSuccess: (r) => {
      setIssued({ value: r.token, name: r.details.name });
      setCopied(false);
      setName('');
      qc.invalidateQueries({ queryKey: ['access-tokens'] });
    },
  });
  const revoke = useMutation({
    mutationFn: (id: string) => api.revokeAccessToken(id),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['access-tokens'] }),
  });

  const copy = async () => {
    if (!issued) return;
    try {
      await navigator.clipboard.writeText(issued.value);
      setCopied(true);
    } catch {
      setCopied(false);
    }
  };

  const error = (create.error as ApiError | null) ?? (revoke.error as ApiError | null) ?? (tokens.error as ApiError | null);
  const passwordMode = authConfig.data?.mode === 'password';

  return (
    <div className="mx-auto max-w-[900px] space-y-6 p-4 lg:p-6 fadeup" data-testid="access-tokens-page">
      <header>
        <p className="label">Platform · Admin</p>
        <h1 className="mt-1 text-h-lg font-semibold tracking-tight text-ink-primary">Automation tokens</h1>
        <p className="mt-2 max-w-2xl text-body text-ink-secondary">
          A token lets a script or an agent call the platform without a password. It acts only as the roles you choose
          (never Admin), expires, and can be revoked at any time. Its value is shown once.
        </p>
        {authConfig.data && !passwordMode && (
          <p className="mt-2 text-caption text-ink-tertiary" data-testid="access-tokens-mode-note">
            Sign-in is not switched on, so tokens are not needed yet: they take effect in password mode.
          </p>
        )}
      </header>

      {!isAdmin ? (
        <Card>
          <CardBody>
            <p className="text-body text-ink-secondary">Only an Admin issues or sees automation tokens.</p>
          </CardBody>
        </Card>
      ) : (
        <>
          <Card>
            <CardHeader title={<span className="flex items-center gap-2"><Plus className="h-4 w-4 text-ink-tertiary" />Issue a token</span>} />
            <CardBody className="space-y-3">
              <div className="flex flex-col gap-1">
                <label htmlFor="token-name" className="label">Name</label>
                <input
                  id="token-name"
                  value={name}
                  onChange={(e) => setName(e.target.value)}
                  placeholder="What uses it, e.g. Travel VBA run"
                  maxLength={100}
                  className="rounded border border-line-subtle bg-raised px-3 py-2 text-sm text-ink-primary placeholder:text-ink-tertiary focus:border-brand focus:outline-none"
                  data-testid="token-name"
                />
              </div>
              <fieldset className="space-y-1">
                <legend className="label">Acts as</legend>
                <div className="flex flex-wrap gap-4">
                  {PERSONAS.map((p) => (
                    <label key={p.id} className="flex items-center gap-1.5 text-sm text-ink-secondary">
                      <input
                        type="checkbox"
                        checked={personas.includes(p.id)}
                        onChange={(e) => setPersonas(e.target.checked ? [...personas, p.id] : personas.filter((x) => x !== p.id))}
                        data-testid={`token-persona-${p.id}`}
                      />
                      {p.label} <span className="text-caption text-ink-tertiary">({p.note})</span>
                    </label>
                  ))}
                </div>
              </fieldset>
              <div className="flex items-center gap-2">
                <label htmlFor="token-days" className="label">Expires after</label>
                <select
                  id="token-days"
                  value={days}
                  onChange={(e) => setDays(Number(e.target.value))}
                  className="rounded border border-line-subtle bg-raised px-2 py-1 text-sm text-ink-primary"
                  data-testid="token-days"
                >
                  {[7, 30, 60, 90].map((d) => (
                    <option key={d} value={d}>{d} days</option>
                  ))}
                </select>
              </div>
              <Button
                variant="primary"
                onClick={() => create.mutate()}
                disabled={name.trim().length === 0 || personas.length === 0 || create.isPending}
                data-testid="token-create"
              >
                {create.isPending ? <Loader2 className="h-4 w-4 animate-spin" /> : <KeyRound className="h-4 w-4" />}
                Issue token
              </Button>

              {issued && (
                <div className="space-y-2 rounded-md border border-volt/40 bg-volt/10 p-3" data-testid="token-issued">
                  <p className="text-sm font-medium text-ink-primary">
                    Token for “{issued.name}”: copy it now. It is not shown again.
                  </p>
                  <div className="flex items-center gap-2">
                    <code className="min-w-0 flex-1 overflow-x-auto rounded bg-sunken px-2 py-1 font-mono text-xs text-ink-primary" data-testid="token-value">
                      {issued.value}
                    </code>
                    <Button variant="secondary" onClick={copy} data-testid="token-copy">
                      {copied ? <Check className="h-4 w-4" /> : <Copy className="h-4 w-4" />}
                      {copied ? 'Copied' : 'Copy'}
                    </Button>
                  </div>
                  <p className="text-caption text-ink-secondary">
                    Give it to the script as an environment variable on the machine that runs it, e.g. in PowerShell:{' '}
                    <code className="font-mono">[Environment]::SetEnvironmentVariable('ASTRA_API_TOKEN', '&lt;paste&gt;', 'User')</code>.
                    It is sent as <code className="font-mono">Authorization: Bearer …</code>.
                  </p>
                  <Button variant="secondary" onClick={() => setIssued(null)}>Done, hide it</Button>
                </div>
              )}
            </CardBody>
          </Card>

          <Card>
            <CardHeader title="Tokens" description="Revoked and expired tokens stay listed; nothing is deleted." />
            <CardBody>
              {tokens.isPending ? (
                <Skeleton className="h-24 w-full" />
              ) : (tokens.data?.tokens.length ?? 0) === 0 ? (
                <p className="text-sm text-ink-tertiary">No tokens issued yet.</p>
              ) : (
                <table className="w-full text-sm" data-testid="token-list">
                  <thead>
                    <tr className="text-left text-caption text-ink-tertiary">
                      <th className="pb-1 pr-3 font-medium">Name</th>
                      <th className="pb-1 pr-3 font-medium">Acts as</th>
                      <th className="pb-1 pr-3 font-medium">Expires</th>
                      <th className="pb-1 pr-3 font-medium">Last used</th>
                      <th className="pb-1 font-medium" />
                    </tr>
                  </thead>
                  <tbody>
                    {tokens.data!.tokens.map((t: AccessToken) => (
                      <tr key={t.id} className="border-t border-line-subtle" data-testid="token-row">
                        <td className="py-1.5 pr-3">
                          <span className="text-ink-primary">{t.name}</span>
                          <span className="ml-2 font-mono text-caption text-ink-tertiary">{t.prefix}…</span>
                        </td>
                        <td className="py-1.5 pr-3 text-ink-secondary">{t.personas.join(', ')}</td>
                        <td className="py-1.5 pr-3 text-ink-secondary">{new Date(t.expiresAt).toLocaleDateString()}</td>
                        <td className="py-1.5 pr-3 text-ink-tertiary">{t.lastUsedAt ? new Date(t.lastUsedAt).toLocaleString() : 'never'}</td>
                        <td className="py-1.5 text-right">
                          {t.state === 'active' ? (
                            <Button
                              variant="secondary"
                              onClick={() => revoke.mutate(t.id)}
                              disabled={revoke.isPending}
                              data-testid="token-revoke"
                            >
                              <Ban className="h-4 w-4" />
                              Revoke
                            </Button>
                          ) : (
                            <Badge tone={t.state === 'revoked' ? 'failed' : 'neutral'}>
                              {t.state === 'revoked' ? `revoked by ${t.revokedBy ?? '—'}` : 'expired'}
                            </Badge>
                          )}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}
            </CardBody>
          </Card>
        </>
      )}

      {error && <ErrorBlock title="Request failed" message={error.message} />}
    </div>
  );
}
