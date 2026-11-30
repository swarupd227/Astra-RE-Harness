import { useMemo, useRef, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { CheckCircle2, FileCode, GitBranch, Loader2, Upload, X } from 'lucide-react';
import { ApiError, api, EMPTY_PROJECT_SETTINGS, type IngestResult, type SpecSchemaSummary } from '@/lib/api';
import { ArtefactKindPicker } from '@/components/ArtefactKindPicker';
import { Card, CardBody, CardHeader } from '@/components/Card';
import { Button } from '@/components/Button';
import { Badge } from '@/components/Badge';
import { ErrorBlock } from '@/components/ErrorBlock';

type Mode = 'upload' | 'git';

// .zip stays whitelisted for every language because the API unpacks
// archives server-side before per-file extension detection.
const ARCHIVE_EXTS = ['.zip'];

function extensionsForSchema(schema: SpecSchemaSummary | undefined): string[] {
  const exts = schema?.supportedSourceExtensions ?? [];
  return [...exts, ...ARCHIVE_EXTS];
}

function isAcceptable(name: string, exts: string[]): boolean {
  const lower = name.toLowerCase();
  return exts.some((e) => lower.endsWith(e));
}

/**
 * The language, not one version or framework of it: a schema's displayName describes the migration it was written for
 * ("PHP / Magento → …", "Java 11 → …"), which reads as if only that flavour were accepted.
 */
const SOURCE_NAME: Record<string, string> = {
  vb6: 'VB6 / Office VBA (.bas, .frm, .xlsm, .docm …)',
  php: 'PHP',
  java: 'Java',
};

export function NewCorpusPage() {
  const navigate = useNavigate();
  const qc = useQueryClient();

  const [mode, setMode] = useState<Mode>('upload');
  const [name, setNameState] = useState('');
  // The name follows the source (repository or archive name) until the user types one of their own.
  const [nameTouched, setNameTouched] = useState(false);
  const setName = (v: string) => { setNameTouched(true); setNameState(v); };
  const [isTest, setIsTest] = useState(false);
  const [files, setFiles] = useState<File[]>([]);
  const [dragging, setDragging] = useState(false);
  const [rejected, setRejected] = useState<string[]>([]);
  const inputRef = useRef<HTMLInputElement>(null);

  // Git fields
  const [gitUrl, setGitUrl] = useState('');
  const [branch, setBranch] = useState('');
  const [sourceRoot, setSourceRoot] = useState('');

  // Phase 9.2.a — language picker. The picked schema drives the file-
  // extension filter on the dropzone. Default `''` means "auto-detect"
  // (accept any registered language's extensions).
  const [schemaId, setSchemaId] = useState<string>('');
  const schemasQuery = useQuery({
    queryKey: ['spec-schemas'],
    queryFn: () => api.listSpecSchemas(),
  });
  const schemas = schemasQuery.data?.data ?? [];
  const selectedSchema = useMemo(
    () => schemas.find((s) => s.id === schemaId),
    [schemas, schemaId],
  );
  // When auto-detect is active, accept any of the registered schemas'
  // extensions; otherwise filter strictly to the picked schema.
  const acceptedExts = useMemo(() => {
    if (selectedSchema) return extensionsForSchema(selectedSchema);
    const all = new Set<string>(ARCHIVE_EXTS);
    for (const s of schemas) for (const e of s.supportedSourceExtensions) all.add(e);
    return Array.from(all);
  }, [selectedSchema, schemas]);

  // WS7 — optional artefact kinds beyond source code. Recorded as project
  // settings once the project exists; the files themselves are added from the
  // project page.
  const [artefactKinds, setArtefactKinds] = useState<string[]>([]);

  const ingest = useMutation<IngestResult, ApiError>({
    mutationFn: async () => {
      const result =
        mode === 'upload'
          ? await api.ingestUpload(name, files)
          : await api.ingestGit({
              name,
              url: gitUrl,
              branch: branch.trim() || undefined,
              sourceRoot: sourceRoot.trim() || undefined,
            });
      if ((artefactKinds.length > 0 || isTest) && result.corpusId && result.state === 'PARSED') {
        try {
          // Merge into what the project already has (a default target, workflow …), never replace it.
          const current = await api.getCorpusSettings(result.corpusId).catch(() => EMPTY_PROJECT_SETTINGS);
          await api.putCorpusSettings(result.corpusId, {
            ...EMPTY_PROJECT_SETTINGS,
            ...current,
            ...(artefactKinds.length > 0 ? { artefactKinds } : {}),
            ...(isTest ? { test: true } : {}),
          });
        } catch {
          // The project exists and is usable; the kinds can be set again on the settings page.
        }
      }
      return result;
    },
    onSuccess: (result) => {
      qc.invalidateQueries({ queryKey: ['corpora'] });
      if (result.state === 'PARSED') {
        // Brief visual confirmation before navigating to the detail page.
        setTimeout(() => navigate(`/projects/${result.corpusId}`), 700);
      }
    },
  });

  // "Must be unique" used to be learned only from a failed submit: check as you type against the project list.
  const existing = useQuery({ queryKey: ['corpora'], queryFn: api.listCorpora, staleTime: 30_000 });
  const nameTaken =
    name.trim().length > 0 &&
    (existing.data?.data ?? []).some((c) => c.name.trim().toLowerCase() === name.trim().toLowerCase());
  const canSubmit =
    !ingest.isPending &&
    !ingest.isSuccess &&
    name.trim().length > 0 &&
    !nameTaken &&
    (mode === 'upload' ? files.length > 0 : gitUrl.trim().length > 0);

  function handleFiles(picked: FileList | null) {
    if (!picked) return;
    const accepted: File[] = [];
    const rej: string[] = [];
    for (const f of picked) {
      if (isAcceptable(f.name, acceptedExts)) accepted.push(f);
      else rej.push(f.name);
    }
    // Surface skipped files instead of dropping them silently.
    setRejected(rej);
    if (accepted.length === 0) return;
    if (!nameTouched && files.length === 0) setNameState(nameFromFiles(accepted));
    setFiles((prev) => {
      const seen = new Set(prev.map((p) => `${p.name}:${p.size}`));
      const merged = [...prev];
      for (const f of accepted) {
        const key = `${f.name}:${f.size}`;
        if (!seen.has(key)) merged.push(f);
      }
      return merged;
    });
  }

  function removeFile(idx: number) {
    setFiles((prev) => prev.filter((_, i) => i !== idx));
  }

  return (
    <div className="mx-auto max-w-[820px] space-y-6 p-4 lg:p-6">
      <header>
        <p className="label">
          Ingest
        </p>
        <h1 className="mt-2 text-h-lg font-semibold tracking-tight text-ink-primary">New project</h1>
        <p className="mt-2 max-w-2xl text-body text-ink-secondary">
          Upload source files (or a <span className="font-mono">.zip</span> archive) or
          point at a Git repository. Every file is parsed to build an inventory of
          its code units. Pick a source language to narrow the file filter, or
          leave <em>auto-detect</em> on.
        </p>
      </header>

      <Card>
        <CardHeader title="Source" description="Choose one." />
        <CardBody className="space-y-5">
          <div role="tablist" aria-label="Ingest source type" className="flex gap-2">
            <button
              role="tab"
              aria-selected={mode === 'upload'}
              onClick={() => setMode('upload')}
              className={tabClass(mode === 'upload')}
              data-testid="ingest-tab-upload"
              type="button"
            >
              <Upload className="h-4 w-4" aria-hidden="true" /> Upload files
            </button>
            <button
              role="tab"
              aria-selected={mode === 'git'}
              onClick={() => setMode('git')}
              className={tabClass(mode === 'git')}
              data-testid="ingest-tab-git"
              type="button"
            >
              <GitBranch className="h-4 w-4" aria-hidden="true" /> Git URL
            </button>
          </div>


          {/* Phase 9.2.a — language picker. Default 'Auto-detect' keeps
              the existing extension-based heuristic; picking a specific
              language tightens the file filter to that schema's
              extensions only. */}
          <FieldRow
            label="Source language"
            htmlFor="corpus-schema"
            hint={
              selectedSchema
                ? `Accepts ${selectedSchema.supportedSourceExtensions.join(', ')} (+ .zip)`
                : 'Auto-detect from file extensions — accepts any registered language.'
            }
          >
            <select
              id="corpus-schema"
              value={schemaId}
              onChange={(e) => setSchemaId(e.target.value)}
              className={inputClass}
              data-testid="corpus-schema"
              disabled={ingest.isPending || ingest.isSuccess || schemasQuery.isPending}
            >
              <option value="">Auto-detect from file extensions</option>
              {/* Source languages only. The target stack is chosen per routine later, so "→ .NET 8 …" here only
                  contradicted it; "doc" (transition documentation) is not a language. */}
              {schemas
                .filter((s) => s.id !== 'doc')
                .map((s) => (
                  <option key={s.id} value={s.id}>
                    {SOURCE_NAME[s.id] ?? s.displayName.split('→')[0].trim()}
                  </option>
                ))}
            </select>
          </FieldRow>

          {mode === 'upload' ? (
            <FieldRow label="Files" htmlFor="corpus-files" hint={
              selectedSchema
                ? `${selectedSchema.supportedSourceExtensions.slice(0, 5).join(', ')}${
                    selectedSchema.supportedSourceExtensions.length > 5 ? '…' : ''
                  } — or a single .zip`
                : 'Source files matching any registered language — or a single .zip'
            }>
              <div
                onDragOver={(e) => { e.preventDefault(); setDragging(true); }}
                onDragLeave={() => setDragging(false)}
                onDrop={(e) => {
                  e.preventDefault();
                  setDragging(false);
                  handleFiles(e.dataTransfer.files);
                }}
                className={
                  'rounded-md border-2 border-dashed transition-colors duration-fast ' +
                  (dragging ? 'border-volt bg-volt/5' : 'border-line bg-sunken')
                }
                data-testid="dropzone"
              >
                <div className="flex flex-col items-center justify-center gap-2 px-6 py-8 text-center">
                  <Upload className="h-6 w-6 text-ink-tertiary" aria-hidden="true" />
                  <p className="text-body text-ink-secondary">
                    Drag and drop, or{' '}
                    <button
                      type="button"
                      onClick={() => inputRef.current?.click()}
                      className="font-medium text-volt-ink underline-offset-2 hover:underline"
                    >
                      browse
                    </button>
                    .
                  </p>
                  <input
                    ref={inputRef}
                    id="corpus-files"
                    type="file"
                    multiple
                    accept={acceptedExts.join(',')}
                    className="hidden"
                    onChange={(e) => handleFiles(e.target.files)}
                    data-testid="file-input"
                  />
                </div>
              </div>
              {rejected.length > 0 && (
                <div
                  role="alert"
                  className="mt-3 rounded-md border border-status-scaffolded/40 bg-status-warn/10 px-4 py-3 text-caption text-status-scaffolded"
                  data-testid="rejected-files"
                >
                  <p className="font-medium">
                    Skipped {rejected.length} unsupported {rejected.length === 1 ? 'file' : 'files'}:{' '}
                    <span className="font-mono">{rejected.slice(0, 5).join(', ')}</span>
                    {rejected.length > 5 ? ` +${rejected.length - 5} more` : ''}
                  </p>
                  <p className="mt-0.5 text-ink-secondary">
                    Accepted: <span className="font-mono">{acceptedExts.join(', ')}</span>
                  </p>
                </div>
              )}
              {files.length > 0 && (
                <ul className="mt-3 divide-y divide-line-subtle rounded-md border border-line-subtle bg-raised">
                  {files.map((f, i) => (
                    <li key={`${f.name}:${i}`} className="flex items-center gap-3 px-4 py-2 text-body">
                      <FileCode className="h-4 w-4 text-ink-tertiary" aria-hidden="true" />
                      <span className="font-mono text-ink-primary">{f.name}</span>
                      <span className="ml-auto font-mono text-caption text-ink-tertiary">
                        {(f.size / 1024).toFixed(1)} KiB
                      </span>
                      <button
                        type="button"
                        onClick={() => removeFile(i)}
                        className="rounded p-1 text-ink-tertiary hover:bg-sunken hover:text-status-failed focus-visible:outline-2 focus-visible:outline-ink-primary"
                        aria-label={`Remove ${f.name}`}
                      >
                        <X className="h-4 w-4" />
                      </button>
                    </li>
                  ))}
                </ul>
              )}
            </FieldRow>
          ) : (
            <>
              <FieldRow label="Git URL" htmlFor="git-url" hint="Public HTTPS clone URL (GitHub, GitLab …), or a Git host the platform can reach." required>
                <input
                  id="git-url"
                  type="url"
                  value={gitUrl}
                  onChange={(e) => {
                    setGitUrl(e.target.value);
                    if (!nameTouched) setNameState(nameFromGitUrl(e.target.value));
                  }}
                  placeholder="https://github.com/your-org/legacy-source.git"
                  className={inputClass}
                  data-testid="git-url"
                  disabled={ingest.isPending || ingest.isSuccess}
                  required
                  aria-describedby="git-url-hint"
                />
              </FieldRow>
              <div className="grid gap-4 sm:grid-cols-2">
                <FieldRow label="Branch (optional)" htmlFor="git-branch" hint="Default branch if blank.">
                  <input
                    id="git-branch"
                    type="text"
                    value={branch}
                    onChange={(e) => setBranch(e.target.value)}
                    placeholder="main"
                    className={inputClass}
                    disabled={ingest.isPending || ingest.isSuccess}
                  />
                </FieldRow>
                <FieldRow label="Source root (optional)" htmlFor="git-root" hint="Sub-directory containing the source tree.">
                  <input
                    id="git-root"
                    type="text"
                    value={sourceRoot}
                    onChange={(e) => setSourceRoot(e.target.value)}
                    placeholder="src/legacy"
                    className={inputClass}
                    disabled={ingest.isPending || ingest.isSuccess}
                  />
                </FieldRow>
              </div>
            </>
          )}

          <FieldRow
            label="Project name"
            htmlFor="corpus-name"
            hint={nameTaken ? 'A project with this name already exists — choose another name.' : nameTouched || !name ? 'Displayed in the projects list. Must be unique.' : 'Taken from the source — change it if you like. Must be unique.'}
            required
          >
            <input
              id="corpus-name"
              type="text"
              value={name}
              onChange={(e) => setName(e.target.value)}
              placeholder="e.g. legacy inventory subset"
              className={inputClass}
              data-testid="corpus-name"
              disabled={ingest.isPending || ingest.isSuccess}
              required
              aria-describedby="corpus-name-hint"
              aria-invalid={nameTaken || undefined}
            />
          </FieldRow>

          <label className="flex items-start gap-2 text-body text-ink-primary" data-testid="corpus-test-label">
            <input
              type="checkbox"
              checked={isTest}
              onChange={(e) => setIsTest(e.target.checked)}
              disabled={ingest.isPending || ingest.isSuccess}
              className="mt-1 accent-volt"
              data-testid="corpus-test"
            />
            <span>
              Test or scratch project
              <span className="block text-caption text-ink-tertiary">
                Kept out of Home, the dashboard and estate totals. Can be changed later in project settings.
              </span>
            </span>
          </label>

          <details role="group" aria-labelledby="artefact-kinds-label" open={artefactKinds.length > 0} data-testid="artefact-kinds-fold">
            <summary id="artefact-kinds-label" className="cursor-pointer text-body font-medium text-ink-primary">
              Other evidence this project will take (optional{artefactKinds.length > 0 ? ` · ${artefactKinds.length} chosen` : ''})
            </summary>
            <p className="mt-0.5 text-caption text-ink-secondary">
              Tick what you plan to add besides source code — the files themselves go on the project page after it
              is created, and this can be changed any time in project settings.
            </p>
            <div className="mt-2">
              <ArtefactKindPicker
                value={artefactKinds}
                onChange={setArtefactKinds}
                disabled={ingest.isPending || ingest.isSuccess}
              />
            </div>
          </details>

          {/* Always reachable: the evidence list above is long, the action should not be 1 800 px down. */}
          <div className="sticky bottom-0 -mx-6 -mb-6 flex items-center justify-end gap-3 border-t border-line-subtle bg-raised/95 px-6 py-3 backdrop-blur">
            <span className="mr-auto text-caption text-ink-secondary">
              Astra reads every file and lists its code units — usually under a minute; large repositories carry on in the background.
            </span>
            <Button
              variant="ghost"
              onClick={() => navigate('/projects')}
              disabled={ingest.isPending}
            >
              Cancel
            </Button>
            <Button
              variant="primary"
              onClick={() => ingest.mutate()}
              disabled={!canSubmit}
              loading={ingest.isPending}
              data-testid="ingest-submit"
            >
              {ingest.isPending
                ? 'Creating…'
                : ingest.isSuccess
                  ? 'Ingested'
                  : mode === 'upload'
                    ? 'Create project'
                    : 'Clone & create project'}
            </Button>
          </div>
        </CardBody>
      </Card>

      {ingest.isPending && (
        <ProgressCard label="Storing files and parsing… A large repository takes a few minutes; the Discovery agent narrates progress in the programme thread." />
      )}

      {ingest.isError && (
        <ErrorBlock
          title="Ingest failed"
          message={ingest.error.message}
          onRetry={() => ingest.reset()}
        />
      )}

      {ingest.isSuccess && (
        <ResultCard result={ingest.data} onOpen={() => navigate(`/projects/${ingest.data.corpusId}`)} />
      )}
    </div>
  );
}

/** "https://github.com/org/SimpleBankProject.git" → "SimpleBankProject". */
export function nameFromGitUrl(url: string): string {
  const path = url.trim().replace(/[?#].*$/, '').replace(/\/+$/, '');
  const last = path.split(/[/:]/).pop() ?? '';
  return last.replace(/\.git$/i, '');
}

/** One archive → its name without ".zip"; loose files → the first file's folder-less name. */
function nameFromFiles(picked: File[]): string {
  const zip = picked.find((f) => f.name.toLowerCase().endsWith('.zip'));
  const base = (zip ?? picked[0]).name;
  return zip ? base.replace(/\.zip$/i, '') : base.replace(/\.[^.]+$/, '');
}

// ────────────────────────────────────────────────────────────────────
// Sub-components
// ────────────────────────────────────────────────────────────────────

function tabClass(active: boolean): string {
  return (
    'inline-flex items-center gap-2 rounded-md border px-3 py-2 text-body font-medium transition-colors duration-fast ' +
    (active
      ? 'border-volt bg-volt/10 text-volt-ink'
      : 'border-line bg-raised text-ink-secondary hover:bg-sunken')
  );
}

const inputClass =
  'mt-1 w-full rounded-md border border-line bg-raised px-3 py-2 font-mono text-body text-ink-primary placeholder:text-ink-tertiary focus:border-volt focus:outline-none focus:ring-2 focus:ring-volt/20 disabled:cursor-not-allowed disabled:opacity-60';

function FieldRow({
  label,
  htmlFor,
  hint,
  required,
  children,
}: {
  label: string;
  htmlFor: string;
  hint?: string;
  required?: boolean;
  children: React.ReactNode;
}) {
  return (
    <div>
      <label htmlFor={htmlFor} className="text-body font-medium text-ink-primary">
        {label}
        {required && (
          <span className="ml-1 text-status-failed" aria-hidden="true">*</span>
        )}
        {required && <span className="sr-only"> (required)</span>}
      </label>
      {hint && (
        <p id={`${htmlFor}-hint`} className="mt-0.5 text-caption text-ink-tertiary">
          {hint}
        </p>
      )}
      {children}
    </div>
  );
}

function ProgressCard({ label }: { label: string }) {
  return (
    <Card>
      <CardBody>
        <div className="flex items-center gap-3" role="status" aria-live="polite">
          <Loader2 className="h-5 w-5 animate-spin text-volt-ink" aria-hidden="true" />
          <p className="text-body text-ink-secondary">{label}</p>
        </div>
      </CardBody>
    </Card>
  );
}

function ResultCard({ result, onOpen }: { result: IngestResult; onOpen: () => void }) {
  const isPersisted = result.state === 'PARSED';
  return (
    <Card data-testid="ingest-result">
      <CardBody>
        <header className="flex items-center justify-between">
          <div className="flex items-center gap-3">
            {isPersisted ? (
              <CheckCircle2 className="h-5 w-5 text-status-signed" aria-hidden="true" />
            ) : (
              <Loader2 className="h-5 w-5 animate-spin text-status-failed" aria-hidden="true" />
            )}
            <h3 className="text-h-md font-semibold text-ink-primary">
              {isPersisted ? 'Project parsed' : `State: ${result.state}`}
            </h3>
          </div>
          <Badge tone={isPersisted ? 'signed' : 'failed'}>{result.state}</Badge>
        </header>
        <dl className="mt-4 grid grid-cols-3 gap-4 text-body">
          <Stat label="Files" value={result.fileCount.toString()} />
          <Stat label="Lines of code" value={result.totalLoc.toLocaleString()} />
          <Stat label="Code units" value={result.subroutineCount.toString()} />
        </dl>
        {result.warnings.length > 0 && (
          <details className="mt-4 rounded-md border border-line-subtle bg-sunken p-3">
            <summary className="cursor-pointer text-body font-medium text-ink-primary">
              {result.warnings.length} note{result.warnings.length === 1 ? '' : 's'} on this ingest
            </summary>
            <ul className="mt-2 list-disc space-y-1 pl-5 font-mono text-caption text-ink-secondary">
              {result.warnings.map((w, i) => (
                <li key={i}>{w}</li>
              ))}
            </ul>
          </details>
        )}
        {result.errorMessage && (
          <p className="mt-3 font-mono text-caption text-status-failed">{result.errorMessage}</p>
        )}
        {isPersisted && (
          <div className="mt-5 flex justify-end">
            <Button variant="primary" onClick={onOpen} data-testid="open-corpus">
              Open project
            </Button>
          </div>
        )}
      </CardBody>
    </Card>
  );
}

function Stat({ label, value }: { label: string; value: string }) {
  return (
    <div>
      <dt className="text-caption text-ink-tertiary">{label}</dt>
      <dd className="mt-0.5 font-mono text-h-md font-semibold text-ink-primary">{value}</dd>
    </div>
  );
}
