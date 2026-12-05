import type { Persona } from '@/lib/persona';

export const API_BASE = (import.meta.env.VITE_API_BASE_URL ?? 'http://localhost:8080').replace(/\/$/, '');

const PERSONA_KEY = 'astra.devPersona';

export function getPersona(): Persona {
  const v = localStorage.getItem(PERSONA_KEY);
  if (v === 'engineer' || v === 'sme' || v === 'observer' || v === 'admin') return v;
  return 'engineer';
}

export function setPersona(p: Persona) {
  localStorage.setItem(PERSONA_KEY, p);
}

export class ApiError extends Error {
  constructor(
    public readonly status: number,
    public readonly code: string,
    message: string,
    public readonly details?: unknown,
  ) {
    super(message);
    this.name = 'ApiError';
  }
}

/** A running (or starting) live preview of a generated package. */
export type PreviewInfo = {
  name: string;
  state: 'STARTING' | 'READY' | 'FAILED';
  url: string | null;
  expiresAt: string | null;
  detail: string | null;
};

export async function apiFetch<T>(path: string, init?: RequestInit): Promise<T> {
  const headers = new Headers(init?.headers);
  headers.set('X-Dev-Persona', getPersona());
  // A FormData body must keep the browser's multipart boundary, so it never gets the JSON type.
  if (init?.body && !(init.body instanceof FormData) && !headers.has('Content-Type')) {
    headers.set('Content-Type', 'application/json');
  }

  const res = await fetch(`${API_BASE}${path}`, { ...init, headers });
  const text = await res.text();
  const isJson = res.headers.get('content-type')?.includes('application/json');
  const body = isJson && text ? JSON.parse(text) : text;

  if (!res.ok) {
    // The guided workflow refuses an out-of-order step with a flat body:
    // { error: "workflow.out_of_order", message, nextStep: { sentence, tool } }.
    if (isJson && typeof body?.error === 'string') {
      throw new ApiError(res.status, body.error, body.message ?? `Request failed (${res.status})`, body.nextStep ?? body.details);
    }
    const err = isJson ? body?.error : null;
    throw new ApiError(
      res.status,
      err?.code ?? 'http.error',
      err?.message ?? `Request failed (${res.status})`,
      err?.details,
    );
  }
  return body as T;
}

/**
 * Fetch a file with the request's persona (and session) and hand it to the browser's save dialog; a plain link cannot
 * carry the persona header. The server's reason is thrown when it refuses.
 */
export async function downloadFile(url: string, fallbackName = 'download'): Promise<void> {
  const res = await fetch(url, { headers: { 'X-Dev-Persona': getPersona() } });
  if (!res.ok) {
    const body = await res.json().catch(() => null);
    throw new Error(body?.message ?? body?.error?.message ?? `Download failed (${res.status})`);
  }
  const name = /filename="?([^";]+)"?/.exec(res.headers.get('Content-Disposition') ?? '')?.[1] ?? fallbackName;
  const href = URL.createObjectURL(await res.blob());
  const a = document.createElement('a');
  a.href = href;
  a.download = name;
  document.body.appendChild(a);
  a.click();
  a.remove();
  URL.revokeObjectURL(href);
}

/** The stored bytes of an artefact (audio plays from here; the server honours Range requests). */
export const artefactContentUrl = (fileId: string) => `${API_BASE}/api/v1/artefacts/${fileId}/content`;

// ─── Endpoint helpers (Phase A surface) ──────────────────────────────
export type HealthResponse = { status: string; service: string };
export type ReadinessDep = { name: string; status: 'ok' | 'down'; error: string | null; version?: string | null };
export type ReadinessResponse = {
  status: 'ready' | 'degraded';
  service: string;
  /** The commit the API image was built from. */
  build?: string;
  dependencies: ReadinessDep[];
};
export type WhoamiResponse = {
  persona: Persona;
  displayName: string;
  isBypass: boolean;
  bypassEnabled: boolean;
  defaultPersona: string;
  llmProvider: string;
  llmModel: string;
};

// ─── Signature Health (value-add #8: drift detection) ───────────────
export type SignatureHealth = {
  specId: string;
  subroutineId: string;
  routineName: string;
  corpusId: string;
  corpusName: string;
  state: 'healthy' | 'drift' | 'unsigned';
  signedAt: string | null;
  signedSourceVersionId?: string;
  currentSourceVersionId?: string;
  signedSourceHash?: string;
  driftAgeDays?: number;
  signerDisplay?: string;
};

export type SignatureHealthPortfolio = {
  totalSigned: number;
  drifted: number;
  rows: SignatureHealth[];
};

// ─── Validation policy (value-add #7: three independent gates) ──────
export type ValidationGate = {
  id: string;
  label: string;
  description: string;
  required: boolean;
  coverageThreshold: string | null;
  retryPolicy: string;
  blockingCommitOnFailure: string;
};

export type ValidationPolicy = {
  scope: string;
  version: string;
  ownedBy: string;
  appliesTo: string;
  commitGate: { requireAllGreen: boolean; description: string };
  gates: ValidationGate[];
  retryDefaults: { transientFlakeWindow: string; autoRetryCount: number; note: string };
  overrideActive?: boolean;
  overrideUpdatedAt?: string | null;
  overrideUpdatedBy?: string | null;
};

export type ValidationPolicyOverride = {
  gates?: Array<Partial<ValidationGate> & { id: string }>;
  commitGate?: { requireAllGreen: boolean; description?: string };
  retryDefaults?: { transientFlakeWindow?: string; autoRetryCount: number; note?: string };
};

// ─── Personas & roles (value-add #5: clear separation of duties) ────
export type PersonaId = 'engineer' | 'sme' | 'observer' | 'admin';

export type PersonaDef = {
  id: PersonaId;
  displayName: string;
  charter: string;
  ownsStages: string[];
};

export type UserRow = {
  id: string;
  email: string;
  displayName: string;
  persona: PersonaId;
  createdAt: string;
  updatedAt: string;
};

export type PersonaActionDef = {
  id: string;
  label: string;
  description: string;
  category: string;
  allowedPersonas: string[];
};

export type PersonaMatrix = {
  personas: { id: string; displayName: string }[];
  actions: PersonaActionDef[];
};

// ─── Spec schemas (value-add #4: multi-language support) ────────────
export type ClaimKindSummary = {
  id: string;
  label: string;
  idPrefix: string;
  displayTone?: string;
  description: string;
};

export type SpecSchemaSummary = {
  id: string;
  displayName: string;
  description: string;
  supportedSourceExtensions: string[];
  compatibleTargetStacks: string[];
  claimKindCount: number;
  claimKinds: ClaimKindSummary[];
  owner?: string;
  /** May be a single label or a list of corpora the schema was tuned against. */
  calibratedAgainst?: string | string[] | null;
  status: string | null;
  platformReadiness?: string | null;
  /** Effective enabled state (merged canonical + override). Defaults to true. */
  enabled?: boolean;
  /** True when an admin override is in place for this language. */
  overrideActive?: boolean;
};

export type SchemaOverrideRequest = {
  enabled?: boolean;
  displayName?: string;
  description?: string;
  status?: string;
  platformReadiness?: string;
};

// ─── Prompt library (value-add #2: calibrated prompts) ──────────────
export type PromptSummary = {
  sourceSchema: string;
  targetStack: string;
  kind: string;
  version: string;
  promptId: string;
  owner?: string;
  status?: string;
  modelPreference?: string;
  path: string;
};

export type PromptDetail = PromptSummary & {
  frontmatter: Record<string, string>;
  systemTemplate: string;
  userTemplate: string;
  /** Raw markdown body of the prompt file (frontmatter + sections). */
  body?: string | null;
};

// ─── Compliance feed (value-add #6: audit log) ──────────────────────
export type ComplianceColumn = {
  id: string;
  header: string;
  description: string;
};

export type ComplianceFormat = {
  id: string;
  displayName: string;
  description: string;
  status: string;
  contentType: string;
  extension: string;
  columnCount: number;
  columns: ComplianceColumn[];
};

// ─── Archetypes (value-add #3: ready-made code templates) ───────────
export type ArchetypeManifest = {
  id: string;
  targetStack: string;
  displayName: string;
  description: string;
  compatibleSchemas: string[];
  owner?: string;
  /** "production" | "preview · pair-engagement only" | etc. */
  status: string;
  platformReadiness?: string;
  fileCount: number;
};

// ─── Golden dataset (Phase 6.0: prompt regression measurement) ──────
export type GoldenDatasetExpectedClaim = {
  kind: 'invariant' | 'section_contract' | 'io_side_effect' | 'edge_case' | 'open_question';
  id: string;
  pattern: string;
};

export type GoldenDatasetSummary = {
  id: string;
  entryId: string;
  schemaId: string;
  title: string;
  trapCategory: string;
  difficulty: string;
  status: string;
  sourcePath: string;
  sourceLines: string;
  expectedClaimCount: number;
  hasCanonicalInputs: boolean;
  notes: string;
  updatedAt: string;
  updatedBy: string | null;
  latestRun: {
    id: string;
    promptId: string;
    promptVersion: string;
    modelName: string;
    score: number;
    matched: number;
    total: number;
    completedAt: string;
  } | null;
};

export type GoldenDatasetEntry = {
  id: string;
  entryId: string;
  schemaId: string;
  title: string;
  trapCategory: string;
  difficulty: string;
  sourcePath: string;
  sourceLines: string;
  sourceContent: string;
  expectedClaims: GoldenDatasetExpectedClaim[];
  canonicalInputs: unknown[];
  notes: string;
  status: string;
  createdAt: string;
  updatedAt: string;
  updatedBy: string | null;
};

export type GoldenDatasetUpsert = Partial<{
  entryId: string;
  schemaId: string;
  title: string;
  trapCategory: string;
  difficulty: string;
  sourcePath: string;
  sourceLines: string;
  sourceContent: string;
  expectedClaims: GoldenDatasetExpectedClaim[];
  canonicalInputs: unknown[];
  notes: string;
  status: string;
}>;

export type GoldenDatasetRun = {
  id: string;
  entryId: string;
  promptId: string;
  promptVersion: string;
  modelName: string;
  score: number;
  matched: number;
  total: number;
  detail: Array<{
    expectedClaimId: string;
    kind: string;
    pattern: string;
    matched: boolean;
    matchedAgainst: string | null;
  }>;
  startedAt: string;
  completedAt: string;
  triggeredBy: string | null;
};

export type GoldenDatasetRunSummary = {
  id: string;
  entryId: string;
  promptId: string;
  promptVersion: string;
  modelName: string;
  score: number;
  matched: number;
  total: number;
  completedAt: string;
};

export type GoldenDatasetScoreAll = {
  inputCount: number;
  aggregateMatched: number;
  aggregateTotal: number;
  aggregateScore: number;
  runs: GoldenDatasetRun[];
};

// ─── Dependency graph (Phase 8.0.a) ──────────────────────────────────
export type DependencyGraphNode = {
  id: string;
  name: string;
  sourcePath: string;
  state: string;
  specId: string | null;
  isRoot: boolean;
  isLeaf: boolean;
  sccId: string | null;
  calleeCount: number;
  callerCount: number;
};

export type DependencyGraphEdge = {
  from: string;
  to: string;
  type: 'call' | 'shared-storage';
  viaBlock: string | null;
};

export type DependencyGraphSCC = { id: string; members: string[] };

export type ModuleGraphEdge = { from: string; to: string; count: number };

export type ModuleGraph = {
  modules: { path: string; routineCount: number; cycleId: string | null }[];
  callEdges: ModuleGraphEdge[];
  sharedStorageEdges: ModuleGraphEdge[];
  cycles: { id: string; members: string[] }[];
  stats: {
    moduleCount: number;
    crossModuleCallEdgeCount: number;
    crossModuleSharedStorageEdgeCount: number;
    cyclicGroupCount: number;
  };
};

// Phase C — requirements-pack completeness report.
export type RequirementsCoverageSection = {
  total: number;
  covered: number;
  percent: number;
  uncovered: { text: string; covered: boolean; coveredBy: string | null }[];
};

export type RequirementsCoverage = {
  corpusId: string;
  corpusName: string;
  requirementCount: number;
  nfrCount: number;
  businessRules: RequirementsCoverageSection;
  capabilities: RequirementsCoverageSection;
  requirementGaps: { requirement: string; missing: string[] }[];
  complete: boolean;
};

// Delivery state of the requirements pack — each requirement joined to
// the routines it derives from and how far those have progressed.
export type RequirementRoutineStatus = {
  name: string;
  subroutineId: string | null;
  status: 'unresolved' | 'parsed' | 'specified' | 'signed' | 'built' | 'verified' | 'failed';
  wave: number | null;
};

export type RequirementDelivery = {
  reference: string;
  statement: string;
  capability: string;
  priority: string;
  status: string;
  waves: number[];
  routinesNamed: number;
  routinesResolved: number;
  routines: RequirementRoutineStatus[];
};

export type RequirementsDelivery = {
  corpusId: string;
  corpusName: string;
  requirementCount: number;
  statusCounts: Record<string, number>;
  requirementsWithoutTraceableRoutine: number;
  routineNamesUnresolved: number;
  requirements: RequirementDelivery[];
};

export type DependencyGraphResponse = {
  corpusId: string;
  sourceVersionId: string;
  nodes: DependencyGraphNode[];
  edges: DependencyGraphEdge[];
  externalCallees: string[];
  sccs: DependencyGraphSCC[];
  moduleGraph: ModuleGraph;
  stats: {
    nodeCount: number;
    callEdgeCount: number;
    sharedStorageEdgeCount: number;
    sccCount: number;
    cyclicSccCount: number;
    externalCalleeCount: number;
    leafCount: number;
    rootCount: number;
  };
};

// ─── Portfolio dashboard (Phase 8.0.d) ───────────────────────────────
export type PortfolioCorpusRow = {
  corpusId: string;
  name: string;
  state: string;
  fileCount: number;
  totalLoc: number;
  lastActivity: string;
  counts: {
    total: number;
    signed: number;
    scaffolded: number;
    committed: number;
    draft: number;
    parsed: number;
  };
  planStatus: 'draft' | 'approved' | 'archived' | null;
  planId: string | null;
  totalWaves: number | null;
};

export type PortfolioActivity = {
  eventType: string;
  actorDisplay: string;
  actorPersona: string;
  targetType: string;
  targetId: string | null;
  occurredAt: string;
};

export type PortfolioSummaryResponse = {
  totals: {
    corpusCount: number;
    totalRoutines: number;
    signedCount: number;
    scaffoldedCount: number;
    committedCount: number;
    draftCount: number;
    parsedCount: number;
  };
  llmTotals: {
    callCount: number;
    inputTokens: number;
    outputTokens: number;
    costUsd: number;
  };
  corpora: PortfolioCorpusRow[];
  recent: PortfolioActivity[];
};

// ─── Per-routine migration context (Phase 8.0.c) ─────────────────────
export type BlastRadiusEntry = {
  id: string;
  name: string;
  state: string;
  reason: 'direct-caller' | 'transitive-caller' | 'shared-storage' | 'direct-caller+shared-storage';
  sharedBlocks: string[];
};

export type BlastRadiusResponse = {
  subroutineId: string;
  subroutineName: string;
  directCallerCount: number;
  transitiveCallerCount: number;
  sharedStorageConsumerCount: number;
  stateBreakdown: { signed: number; scaffolded: number; draft: number; parsed: number };
  affected: BlastRadiusEntry[];
};

export type MigrationReadinessResponse = {
  subroutineId: string;
  subroutineName: string;
  classification: 'safe-leaf' | 'safe-with-deps-done' | 'blocked-on-deps' | 'coordinated-only';
  reasons: string[];
  blockingRoutineIds: string[];
  calleeCount: number;
  callerCount: number;
  sharedBlockNames: string[];
};

export type WaveAssignmentResponse = {
  planId: string;
  planStatus: 'draft' | 'approved' | 'archived';
  strategyName: string;
  waveNumber: number;
  totalWaves: number;
  waveName: string;
};

// ─── Migration plan strategies (Phase 8.0.e) ─────────────────────────
export type MigrationPlanStrategy = {
  name: string;
  description: string;
  isDefault: boolean;
  optionsSchema: Record<string, unknown>;
};

// ─── Migration plan (Phase 8.0.b) ────────────────────────────────────
export type MigrationPlanSummary = {
  id: string;
  corpusId: string;
  sourceVersionId: string;
  status: 'draft' | 'approved' | 'archived';
  strategyName: string;
  totalRoutines: number;
  totalWaves: number;
  summary: string;
  generatedBy: string | null;
  approvedBy: string | null;
  createdAt: string;
  approvedAt: string | null;
  archivedAt: string | null;
};

export type MigrationPlanWaveRoutine = {
  id: string;
  name: string;
  state: string;
  specId: string | null;
};

export type MigrationPlanWave = {
  id: string;
  waveNumber: number;
  name: string;
  status: 'planned' | 'in_progress' | 'completed';
  routineCount: number;
  liveCounts: { signed: number; scaffolded: number; committed: number };
  routines: MigrationPlanWaveRoutine[];
};

export type MigrationPlanDetail = {
  plan: MigrationPlanSummary;
  waves: MigrationPlanWave[];
};

// ─── Routine flow board (WS2) ─────────────────────────────────────────
export type FlowBoardColumnKey =
  | 'parsed'
  | 'extracting'
  | 'draft'
  | 'in_review'
  | 'signed'
  | 'built'
  | 'verified'
  | 'committed';

export type FlowBoardRoutine = {
  id: string;
  name: string;
  filePath: string;
  lineStart: number;
  lineEnd: number;
  /** Only set once a scaffold exists — "SCAFFOLDED" | "COMMITTED" | "FAILED". */
  scaffoldState: string | null;
};

export type FlowBoardColumn = {
  key: FlowBoardColumnKey;
  label: string;
  total: number;
  routines: FlowBoardRoutine[];
  /** true when `total` exceeds `routines.length` — the column was capped. */
  hasMore: boolean;
};

export type FlowBoard = {
  corpusId: string;
  corpusName: string;
  totalRoutines: number;
  columns: FlowBoardColumn[];
};

// ─── Harmonisation (Phase 7.1: cross-routine consistency check) ──────
export type HarmonisationRunSummary = {
  id: string;
  corpusId: string;
  sourceVersionId: string;
  status: 'RUNNING' | 'COMPLETED' | 'FAILED';
  promptId: string;
  promptVersion: string;
  modelName: string;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheCreationTokens: number;
  specCount: number;
  findingCount: number;
  summary: string;
  errorMessage: string | null;
  triggeredBy: string | null;
  startedAt: string;
  completedAt: string;
};

export type HarmonisationFinding = {
  id: string;
  harmonisationRunId: string;
  category: string;
  severity: 'low' | 'medium' | 'high';
  title: string;
  detail: string;
  affectedSpecIds: string[];
  status: 'open' | 'accepted' | 'dismissed';
  adminNote: string | null;
  createdAt: string;
  updatedAt: string;
  updatedBy: string | null;
};

export type HarmonisationRunDetail = {
  run: HarmonisationRunSummary;
  findings: HarmonisationFinding[];
};

// ─── Provider Settings (value-add #1: AI hygiene visibility) ─────────
export type ProviderSettings = {
  provider: {
    name: string;
    displayName: string;
    model: string;
    endpointHostname: string | null;
    apiVersion: string | null;
    maxOutputTokens: number | null;
  };
  residency: {
    configVersion: string;
    zdr: boolean;
    noTraining: boolean;
    noRetention: boolean;
    enterpriseEndpoint: boolean;
    offline: boolean;
  };
  promptLibrary: {
    schemaId: string;
    targetStack: string;
    extractPromptId: string | null;
    extractPromptVersion: string | null;
  };
};

// ─── Evidence Trail types ────────────────────────────────────────────
export type EvidenceResponse = {
  id: string;
  state: string;
  createdAt: string;
  updatedAt: string;
  subroutine: {
    id: string;
    name: string;
    signature: string;
    lineStart: number;
    lineEnd: number;
    state: string;
    sourceLanguage: string | null;
    commonBlockRefs: string[] | null;
    calledSubroutines: string[] | null;
    file: { id: string; relativePath: string; lineCount: number; fileHash: string } | null;
    corpus: { id: string; name: string; sourceType: string; sourceUrl: string | null } | null;
    sourceVersion: { id: string; gitCommitHash: string | null; ingestedAt: string } | null;
  } | null;
  llmCall: {
    id: string;
    provider: string;
    model: string;
    promptTemplateId: string;
    promptTemplateVersion: string;
    providerConfigVersion: string;
    inputTokens: number;
    outputTokens: number;
    latencyMs: number;
    costUsd: number;
    calledAt: string;
  } | null;
  review: { total: number; byAction: Record<string, number> };
  signature: {
    id: string;
    signedAt: string;
    signerDisplay: string;
    algorithm: string;
    keyId: string;
    specCanonicalHash: string;
    sourceVersionHash: string;
    signatureBase64: string;
    signedBlobUri: string;
  } | null;
  scaffold: {
    id: string;
    state: string;
    targetPlatform: string;
    fileCount: number;
    totalLines: number;
    todoCount: number;
    gitBranch: string | null;
    gitCommitHash: string | null;
    gitCommitUrl: string | null;
    generatedAt: string;
  } | null;
};

export type SignedManifest = {
  manifestVersion?: number;
  specId: string;
  subroutineId: string;
  sourceVersionId: string;
  sourceVersionHash: string;
  specCanonicalHash: string;
  algorithm: string;
  keyId: string;
  signatureBase64: string;
  signedAt: string;
  signerDisplay: string;
  /** Canonical-JSON bytes verbatim — present for signatures made after the manifest-v1 change. */
  specCanonical?: string;
  spec: unknown;
};

export type PublicKeyResponse = {
  keyId: string;
  algorithm: string;
  publicKeyPem: string;
  createdAt?: string;
  source: 'db' | 'signer-cache';
};

// ─── System stats (home rollup) ──────────────────────────────────────
export type SystemStats = {
  corpora: { total: number; files: number; totalLoc: number; byState: Record<string, number> };
  subroutines: { total: number; byState: Record<string, number> };
  specs: { total: number; byState: Record<string, number> };
  scaffolds: { total: number; todoTotal: number };
  llm: {
    totalCalls: number;
    totalCostUsd: number;
    totalInputTokens: number;
    totalOutputTokens: number;
    avgLatencyMs: number | null;
    lastCalledAt: string | null;
  };
};

// ─── Phase B.1 types ─────────────────────────────────────────────────
export type CorpusListItem = {
  id: string;
  name: string;
  sourceType: 'git' | 'upload';
  state: string;
  fileCount: number;
  totalLoc: number;
  /** True when the code is VBA inside Office documents (shown as "VBA"; the language id stays vb6). */
  officeVba?: boolean;
  /**
   * Phase 10.1.b.2 — dominant source language across the corpus's
   * LATEST SourceVersion. Returns a SourceLanguageDetector constant
   * ('fortran-f77' / 'cobol' / 'delphi' / 'cpp' / 'vb6'); null on
   * ties or empty corpora.
   */
  sourceLanguage: string | null;
  updatedAt: string;
  /** Marked as a QA / scratch project in its settings; hidden from the list by default. */
  isTest?: boolean;
};
// ─── Artefact kinds + project settings (WS7) ─────────────────────────
export type ArtefactKindInfo = {
  id: string;
  label: string;
  description: string;
  extensions: string[];
  /** structured = parser-derived facts; narrative = what people said or wrote. */
  trustTier: 'structured' | 'narrative';
  maxBytes: number;
  text: boolean;
  /** Core kinds (source code) are always on. */
  core: boolean;
};

export type ProjectSettings = {
  /** Optional kinds switched on for this project; source code is always on and not listed. */
  artefactKinds: string[];
  pack: string | null;
  banner: string | null;
  metadata: {
    tier: number | null;
    knowledgeHolder: string | null;
    wave: { name: string | null; endDate: string | null } | null;
  };
  expectedCounts: Record<string, number>;
  demo: boolean;
  /** A QA / scratch project, hidden from the Projects list by default. */
  test?: boolean;
  /** The stack this project migrates to; null means each language's default. Specs are extracted for it. */
  targetStack?: string | null;
  /** Clean Architecture: green 1:1 code units are also restructured into layers (same tests). */
  cleanArchitecture?: boolean;
  /** Guided workflow thresholds: a wave's build and assembled tests must pass this share (default 90). */
  workflow?: { passThresholdPercent: number } | null;
};

/** What happened to one file in an attach: added | replaced | unchanged | rejected. */
export type ArtefactFileStatus = 'added' | 'replaced' | 'unchanged' | 'rejected';

export type AttachFileResult = {
  path: string;
  kind: string | null;
  status: ArtefactFileStatus;
  /** Stable code for a rejection (e.g. kind_not_enabled); null otherwise. */
  code: string | null;
  /** Plain-language reason for a rejection; null otherwise. */
  message: string | null;
  sizeBytes: number;
  lineCount: number;
  /** More than one enabled kind takes this extension; the first was chosen. */
  ambiguous: boolean;
  /** How many citable evidence chunks the file was indexed into. */
  chunks: number;
  /** Sentences about a file that was kept: what could not be read, or which transcript a recording plays with. */
  notes?: string[];
};

export type AttachResponse = {
  corpusId: string;
  versionId: string;
  counts: { added: number; replaced: number; unchanged: number; rejected: number };
  files: AttachFileResult[];
};

export type ArtefactSummaryFile = {
  id: string;
  path: string;
  sizeBytes: number | null;
  lineCount: number;
  hash: string;
  /** Citable evidence chunks the file is indexed into (0 until it has been read once). */
  chunkCount: number;
  /** Recordings only: the transcript this one plays with, or null when it plays with none. */
  linkedTo?: string | null;
};

export type ArtefactSummaryKind = {
  id: string;
  label: string;
  core: boolean;
  /** Source code is always on; the others follow the project's settings. */
  enabled: boolean;
  trustTier: 'structured' | 'narrative';
  extensions: string[];
  fileCount: number;
  totalBytes: number;
  /** False when some files predate size tracking, so totalBytes undercounts. */
  sizeKnown: boolean;
  chunkCount: number;
  /** Empty for source code, which is listed elsewhere. */
  files: ArtefactSummaryFile[];
};

export type ArtefactSummary = {
  corpusId: string;
  versionId: string | null;
  kinds: ArtefactSummaryKind[];
};

/** A file picked or dropped, with the path it should keep inside the project. */
export type ArtefactUpload = { file: File; path: string };

// ─── Evidence (WS7 K2) ───────────────────────────────────────────────
/** One citable piece of a file: a routine's lines, a window of a script, a ticket … */
export type EvidenceSummary = {
  /** The citation handle, e.g. SQL-f7f575c5. Unique within a version. */
  shortId: string;
  kind: string;
  kindLabel: string;
  trustTier: 'structured' | 'narrative';
  label: string;
  path: string;
  /** Where in the file: L120-168, row:INC-1, t=00:14:32-00:15:40 … */
  locator: string;
  lineStart: number | null;
  lineEnd: number | null;
  fileId: string;
};

/** A window of the file around the cited lines, with the cited ones marked. */
export type EvidenceView = {
  startLine: number;
  endLine: number;
  highlightStart: number;
  highlightEnd: number;
  text: string;
  /** The cited range was longer than the window shows. */
  truncated: boolean;
};

/** A chunk beside the one being read, with enough of itself to show in context. */
export type EvidenceNeighbour = {
  shortId: string;
  locator: string;
  label: string;
  text: string | null;
  structured: Record<string, unknown> | null;
};

/** The recording a transcript chunk can be played from. */
export type EvidenceAudio = {
  fileId: string;
  path: string;
  contentType: string;
  sizeBytes: number | null;
};

export type EvidenceDetail = EvidenceSummary & {
  text: string | null;
  view: EvidenceView | null;
  structured: Record<string, unknown> | null;
  sizeBytes: number | null;
  /** The chunks before and after this one in the same file. */
  previous: string | null;
  next: string | null;
  /** The turns or sections around this one (transcripts and documents only). */
  context?: { before: EvidenceNeighbour[]; after: EvidenceNeighbour[] } | null;
  /** The recording linked to this transcript, if any. */
  audio?: EvidenceAudio | null;
};

export type EvidencePage = {
  data: EvidenceSummary[];
  total: number;
  kinds: { kind: string; label: string; count: number }[];
};

export const EMPTY_PROJECT_SETTINGS: ProjectSettings = {
  artefactKinds: [],
  pack: null,
  banner: null,
  metadata: { tier: null, knowledgeHolder: null, wave: null },
  expectedCounts: {},
  demo: false,
  test: false,
};

export type CorpusDetail = {
  id: string;
  name: string;
  sourceType: string;
  state: string;
  fileCount: number;
  totalLoc: number;
  createdAt: string;
  updatedAt: string;
  settings?: ProjectSettings;
  latestVersion: {
    id: string;
    ingestedAt: string;
    files: {
      id: string;
      relativePath: string;
      /** Artefact kind id; "code" for source files. */
      kind?: string;
      lineCount: number;
      fileHash: string;
      subroutines: {
        id: string;
        name: string;
        signature?: string;
        sourceLanguage?: string;
        /** Java: the type the unit is declared in, so same-named members of one file can be told apart. */
        enclosingType?: string | null;
        lineStart: number;
        lineEnd: number;
        state: string;
        carriedForward?: boolean;
        previousSpecId?: string | null;
      }[];
    }[];
  } | null;
};
export type SubroutineDetail = {
  id: string;
  name: string;
  signature: string;
  lineStart: number;
  lineEnd: number;
  state: string;
  /**
   * Phase 10.1.b.1 — spec-schema id detected at ingest (one of the
   * SourceLanguageDetector constants: 'fortran-f77', 'cobol', 'delphi',
   * 'cpp', 'vb6'). Already projected by SubroutineEndpoints.cs:123;
   * the previous frontend type just omitted it, forcing surrounding
   * pages to guess from `corpus.name` regex. Nullable for forward-
   * compat with subroutines parsed before this column was populated.
   */
  sourceLanguage: string | null;
  commonBlockRefs: string[] | null;
  calledSubroutines: string[] | null;
  ioPatterns: { isam_reads?: string[]; isam_writes?: string[]; notifications?: string[] } | null;
  file: { id: string; relativePath: string; lineCount: number; fileHash: string };
  corpus: { id: string; name: string; state: string };
  version: { id: string; ingestedAt: string };
};
export type SubroutineSource = {
  relativePath: string;
  fileHash: string;
  lineCount: number;
  content: string;
};

// ─── Phase B.2/B.3 types ─────────────────────────────────────────────
export type SpecClaim = {
  id: string;
  claim?: string;
  description?: string;
  question?: string;
  // The extraction schema has drifted across prompt versions and signing
  // state — the same claim kind comes back with different field names
  // depending on which spec you're looking at (verified directly against
  // the API on real specs: pre-signing invariants use `statement` or
  // `condition`+`rationale`; pre-signing edge cases use `handling`/`scenario`;
  // signing normalizes onto `description`). Every consumer of a claim's body
  // text should go through claimBodyText() below rather than reading one of
  // these fields directly, or it'll render blank for whichever variant it
  // didn't expect.
  statement?: string;
  handling?: string;
  scenario?: string;
  condition?: string;
  rationale?: string;
  citations?: { lines: string }[];
  confidence?: string;
  behavior?: string;
  status?: string;
  // SME-applied annotations:
  sme_action?: 'accept' | 'edit' | 'reject' | 'question';
  sme_reason?: string;
  original_claim?: string;
  original_description?: string;
  original_question?: string;
};

/** The single source of truth for "what is this claim's body text" — see
 * the field-drift note on SpecClaim above. Always use this instead of
 * reading claim.claim/.description/.question directly. */
export function claimBodyText(claim: SpecClaim): string {
  return (
    claim.description ?? claim.statement ?? claim.condition ?? claim.claim ?? claim.handling ?? claim.question ?? ''
  );
}

export type ClaimReview = {
  id: string;
  claimPath: string;
  action: 'accept' | 'edit' | 'reject' | 'question';
  reason: string | null;
  editedText: string | null;
  reviewedAt: string;
};

export type SignatureInfo = {
  id: string;
  signedAt: string;
  signerDisplay: string;
  algorithm: string;
  keyId: string;
  specCanonicalHash: string;
  sourceVersionHash: string;
  signedBlobUri: string;
  signatureBase64: string;
};

export type SpecResponse = {
  id: string;
  subroutineId: string;
  sourceVersionId: string;
  state: string;
  createdAt: string;
  updatedAt: string;
  spec: {
    routine?: string;
    source_path?: string;
    source_lines?: string;
    summary?: string;
    inputs?: SpecClaim[];
    outputs?: SpecClaim[];
    invariants?: SpecClaim[];
    side_effects?: SpecClaim[];
    edge_cases?: SpecClaim[];
    open_questions?: SpecClaim[];
  };
  claimReviews: ClaimReview[];
  signature: SignatureInfo | null;
  llmCall: {
    id: string;
    provider: string;
    model: string;
    promptTemplateId: string;
    promptTemplateVersion: string;
    providerConfigVersion: string;
    inputTokens: number;
    outputTokens: number;
    latencyMs: number;
    costUsd: number;
    status: string;
    calledAt: string;
  } | null;
};

// Task #178 — LLM key management. The key value itself never round-trips;
// the API only ever returns a masked hint.
export type LlmSettings = {
  configuredProvider: string;
  activeProvider: string;
  model: string;
  baseUrl: string;
  keyConfigured: boolean;
  keySource: 'database' | 'environment' | 'none';
  keyHint: string;
  requiresRestart: boolean;
  /** Anthropic refused the key on the latest call that reached it. */
  keyRejected?: boolean;
  keyRejectedAt?: string | null;
  /** Where calls go now: direct (Anthropic API key) or foundry (Azure AI Foundry, the API's managed identity). */
  route?: 'direct' | 'foundry';
  endpoint?: string;
  foundry?: {
    endpoint: string;
    configured: boolean;
    deployments: { sonnet: string; haiku: string; opus: string };
    sendsModel: string | null;
  };
};
export type LlmModelsInUse = {
  days: number;
  configured: { purpose: string; model: string }[];
  used: {
    model: string; purpose: string; calls: number; failures: number; costUsd: number;
    lastUsedAt: string; prompts: string[];
  }[];
};

/** An automation token as the API lists it: never its value. */
export type AccessToken = {
  id: string;
  name: string;
  prefix: string;
  personas: string[];
  createdBy: string;
  createdAt: string;
  expiresAt: string;
  lastUsedAt: string | null;
  revokedAt: string | null;
  revokedBy: string | null;
  state: 'active' | 'expired' | 'revoked';
};

export type LlmTestResult = {
  ok: boolean;
  latencyMs: number;
  endpoint: string;
  models?: string[];
  error?: string;
};

export const api = {
  health: () => apiFetch<HealthResponse>('/health'),
  readiness: () => apiFetch<ReadinessResponse>('/health/ready'),
  whoami: () => apiFetch<WhoamiResponse>('/api/v1/whoami'),
  systemStats: () => apiFetch<SystemStats>('/api/v1/system/stats'),

  // Task #178 — LLM key setup + test connection (admin-only writes)
  getLlmSettings: () => apiFetch<LlmSettings>('/api/v1/settings/llm'),
  getLlmModels: (days = 30) => apiFetch<LlmModelsInUse>(`/api/v1/settings/llm/models?days=${days}`),
  setLlmKey: (apiKey: string) =>
    apiFetch<LlmSettings>('/api/v1/settings/llm/key', {
      method: 'PUT',
      body: JSON.stringify({ apiKey }),
    }),
  clearLlmKey: () => apiFetch<LlmSettings>('/api/v1/settings/llm/key', { method: 'DELETE' }),
  testLlmConnection: () => apiFetch<LlmTestResult>('/api/v1/settings/llm/test', { method: 'POST' }),
  // Automation tokens (password mode): an Admin issues them for scripts and agents; the value is returned once.
  listAccessTokens: () => apiFetch<{ tokens: AccessToken[] }>('/api/v1/auth/tokens'),
  createAccessToken: (name: string, personas: string[], days: number) =>
    apiFetch<{ token: string; shownOnce: boolean; details: AccessToken }>('/api/v1/auth/tokens', {
      method: 'POST',
      body: JSON.stringify({ name, personas: personas.join(','), days }),
    }),
  revokeAccessToken: (id: string) =>
    apiFetch<{ token: AccessToken }>(`/api/v1/auth/tokens/${id}/revoke`, { method: 'POST' }),
  /** Test Azure AI Foundry before switching to it: nothing changes. */
  testFoundryRoute: (endpoint: string) =>
    apiFetch<LlmTestResult>(`/api/v1/settings/llm/test?route=foundry&endpoint=${encodeURIComponent(endpoint)}`, { method: 'POST' }),
  // Direct Anthropic (key) or Azure AI Foundry (managed identity): switchable either way, applied live.
  setLlmRoute: (route: 'direct' | 'foundry', foundryEndpoint?: string) =>
    apiFetch<LlmSettings>('/api/v1/settings/llm/route', {
      method: 'PUT',
      body: JSON.stringify({ route, foundryEndpoint }),
    }),

  // Phase #4 / value-add #1: provider trust signals
  getProviderSettings: () => apiFetch<ProviderSettings>('/api/v1/providers/settings'),

  // Phase #4 / value-add #4: spec-schema discovery (multi-language)
  listSpecSchemas: () => apiFetch<{ data: SpecSchemaSummary[] }>('/api/v1/spec-schemas'),
  // Phase #4.4 admin override (admin-only)
  putSchemaOverride: (id: string, body: SchemaOverrideRequest) =>
    apiFetch<SpecSchemaSummary>(`/api/v1/spec-schemas/${id}/override`, {
      method: 'PUT',
      body: JSON.stringify(body),
    }),
  revertSchemaOverride: (id: string) =>
    apiFetch<void>(`/api/v1/spec-schemas/${id}/override`, { method: 'DELETE' }),

  // Phase #4 / value-add #5: persona model & permissions matrix
  listPersonas: () => apiFetch<{ data: PersonaDef[] }>('/api/v1/personas'),
  getPersonaMatrix: () => apiFetch<PersonaMatrix>('/api/v1/personas/matrix'),

  // Phase #4 / users CRUD (admin-only)
  listUsers: () => apiFetch<{ data: UserRow[] }>('/api/v1/users'),
  createUser: (body: { email: string; displayName: string; persona: PersonaId }) =>
    apiFetch<UserRow>('/api/v1/users', {
      method: 'POST',
      body: JSON.stringify(body),
    }),
  updateUserPersona: (id: string, persona: PersonaId) =>
    apiFetch<{ id: string; persona: PersonaId; previousPersona?: PersonaId }>(
      `/api/v1/users/${id}/persona`,
      { method: 'PUT', body: JSON.stringify({ persona }) },
    ),
  deleteUser: (id: string) =>
    apiFetch<void>(`/api/v1/users/${id}`, { method: 'DELETE' }),

  // Phase #4 / value-add #7: validation policy
  getValidationPolicy: () => apiFetch<ValidationPolicy>('/api/v1/validation/policy'),
  updateValidationPolicy: (body: ValidationPolicyOverride) =>
    apiFetch<ValidationPolicy>('/api/v1/validation/policy', {
      method: 'PUT',
      body: JSON.stringify(body),
    }),
  revertValidationPolicy: () =>
    apiFetch<void>('/api/v1/validation/policy/override', { method: 'DELETE' }),

  // Phase #4 / value-add #8: signature health (drift detection)
  getSignatureHealth: (specId: string) =>
    apiFetch<SignatureHealth>(`/api/v1/specs/${specId}/signature-health`),
  getSignatureHealthPortfolio: () =>
    apiFetch<SignatureHealthPortfolio>('/api/v1/signature-health'),
  // Phase #4.5 admin re-verify actions
  reverifySpec: (specId: string) =>
    apiFetch<{ specId: string; state: string; previousSourceVersionId: string; newSourceVersionId: string; routineName: string }>(
      `/api/v1/specs/${specId}/re-verify`,
      { method: 'POST' },
    ),
  reverifyAllDrifted: () =>
    apiFetch<{ resetCount: number; specIds: string[] }>(
      '/api/v1/signature-health/re-verify-all',
      { method: 'POST' },
    ),

  // Phase #4 / value-add #2: prompt library
  listPrompts: () => apiFetch<{ data: PromptSummary[] }>('/api/v1/prompts'),
  getPrompt: (source: string, target: string, kind: string, version?: string) =>
    apiFetch<PromptDetail>(
      version
        ? `/api/v1/prompts/${source}/${target}/${kind}/${version}`
        : `/api/v1/prompts/${source}/${target}/${kind}`,
    ),

  // Phase #4.3 admin mutations (filesystem-backed)
  createPrompt: (body: {
    sourceSchema: string;
    targetStack: string;
    kind: string;
    version: string;
    markdown: string;
  }) =>
    apiFetch<PromptDetail>('/api/v1/prompts', {
      method: 'POST',
      body: JSON.stringify(body),
    }),
  updatePrompt: (source: string, target: string, kind: string, version: string, markdown: string) =>
    apiFetch<PromptDetail>(
      `/api/v1/prompts/${source}/${target}/${kind}/${version}`,
      { method: 'PUT', body: JSON.stringify({ markdown }) },
    ),
  deletePrompt: (source: string, target: string, kind: string, version: string) =>
    apiFetch<void>(
      `/api/v1/prompts/${source}/${target}/${kind}/${version}`,
      { method: 'DELETE' },
    ),

  // Phase #4 / value-add #3: scaffold archetype catalog
  listArchetypes: () => apiFetch<{ data: ArchetypeManifest[] }>('/api/v1/archetypes'),

  // Phase 6.0 — golden dataset (calibration corpus for prompt regression)
  listGoldenDataset: (params?: { schemaId?: string; status?: string }) => {
    const qs = new URLSearchParams();
    if (params?.schemaId) qs.set('schemaId', params.schemaId);
    if (params?.status) qs.set('status', params.status);
    const q = qs.toString();
    return apiFetch<{ data: GoldenDatasetSummary[] }>(
      `/api/v1/golden-dataset${q ? `?${q}` : ''}`,
    );
  },
  getGoldenDatasetEntry: (entryId: string) =>
    apiFetch<GoldenDatasetEntry>(`/api/v1/golden-dataset/${encodeURIComponent(entryId)}`),
  createGoldenDatasetEntry: (body: GoldenDatasetUpsert) =>
    apiFetch<GoldenDatasetEntry>('/api/v1/golden-dataset', {
      method: 'POST',
      body: JSON.stringify(body),
    }),
  updateGoldenDatasetEntry: (entryId: string, body: GoldenDatasetUpsert) =>
    apiFetch<GoldenDatasetEntry>(`/api/v1/golden-dataset/${encodeURIComponent(entryId)}`, {
      method: 'PUT',
      body: JSON.stringify(body),
    }),
  deleteGoldenDatasetEntry: (entryId: string) =>
    apiFetch<void>(`/api/v1/golden-dataset/${encodeURIComponent(entryId)}`, {
      method: 'DELETE',
    }),
  scoreGoldenDatasetEntry: (entryId: string) =>
    apiFetch<GoldenDatasetRun>(
      `/api/v1/golden-dataset/${encodeURIComponent(entryId)}/score`,
      { method: 'POST' },
    ),
  scoreGoldenDatasetAll: (schemaId?: string) => {
    const q = schemaId ? `?schemaId=${encodeURIComponent(schemaId)}` : '';
    return apiFetch<GoldenDatasetScoreAll>(
      `/api/v1/golden-dataset/score-all${q}`,
      { method: 'POST' },
    );
  },
  // Phase 8.0.a — dependency graph
  getDependencyGraph: (corpusId: string) =>
    apiFetch<DependencyGraphResponse>(
      `/api/v1/corpora/${encodeURIComponent(corpusId)}/dependency-graph`,
    ),

  // Phase 8.0.c — per-routine migration context
  getBlastRadius: (subroutineId: string) =>
    apiFetch<BlastRadiusResponse>(
      `/api/v1/subroutines/${encodeURIComponent(subroutineId)}/blast-radius`,
    ),
  getMigrationReadiness: (subroutineId: string) =>
    apiFetch<MigrationReadinessResponse>(
      `/api/v1/subroutines/${encodeURIComponent(subroutineId)}/migration-readiness`,
    ),
  getWaveAssignment: (subroutineId: string) =>
    apiFetch<WaveAssignmentResponse>(
      `/api/v1/subroutines/${encodeURIComponent(subroutineId)}/wave-assignment`,
    ),

  // Phase 8.0.b/e — migration plan (strategy + per-strategy options)
  generateMigrationPlan: (
    corpusId: string,
    body?: { strategy?: string; options?: Record<string, unknown> },
  ) =>
    apiFetch<MigrationPlanSummary>(
      `/api/v1/corpora/${encodeURIComponent(corpusId)}/migration-plan/generate`,
      { method: 'POST', body: JSON.stringify(body ?? {}) },
    ),
  listMigrationPlanStrategies: () =>
    apiFetch<{ data: MigrationPlanStrategy[] }>('/api/v1/migration-plan-strategies'),
  approveMigrationPlan: (planId: string) =>
    apiFetch<MigrationPlanSummary>(
      `/api/v1/migration-plans/${encodeURIComponent(planId)}/approve`,
      { method: 'POST' },
    ),
  archiveMigrationPlan: (planId: string) =>
    apiFetch<MigrationPlanSummary>(
      `/api/v1/migration-plans/${encodeURIComponent(planId)}/archive`,
      { method: 'POST' },
    ),
  getFlowBoard: (corpusId: string) =>
    apiFetch<FlowBoard>(`/api/v1/corpora/${encodeURIComponent(corpusId)}/flow-board`),
  getCurrentMigrationPlan: (corpusId: string) =>
    apiFetch<MigrationPlanDetail>(
      `/api/v1/corpora/${encodeURIComponent(corpusId)}/migration-plan`,
    ),
  getMigrationPlan: (planId: string) =>
    apiFetch<MigrationPlanDetail>(
      `/api/v1/migration-plans/${encodeURIComponent(planId)}`,
    ),

  // Phase 8.0.d — portfolio dashboard (cross-corpus aggregates, admin only)
  getPortfolioSummary: () =>
    apiFetch<PortfolioSummaryResponse>(`/api/v1/platform/portfolio-summary`),

  // Phase 7.1 — cross-routine harmonisation
  runHarmonisation: (corpusId: string) =>
    apiFetch<HarmonisationRunSummary>(`/api/v1/corpora/${encodeURIComponent(corpusId)}/harmonise`, {
      method: 'POST',
    }),
  listHarmonisationRuns: (corpusId: string, limit?: number) => {
    const q = limit ? `?limit=${limit}` : '';
    return apiFetch<{ data: HarmonisationRunSummary[] }>(
      `/api/v1/corpora/${encodeURIComponent(corpusId)}/harmonisation${q}`,
    );
  },
  getHarmonisationRun: (runId: string) =>
    apiFetch<HarmonisationRunDetail>(`/api/v1/harmonisation/runs/${encodeURIComponent(runId)}`),
  updateHarmonisationFinding: (findingId: string, body: { status: string; adminNote?: string }) =>
    apiFetch<HarmonisationFinding>(
      `/api/v1/harmonisation/findings/${encodeURIComponent(findingId)}`,
      { method: 'PUT', body: JSON.stringify(body) },
    ),

  listGoldenDatasetRuns: (params?: { entryId?: string; promptId?: string; limit?: number }) => {
    const qs = new URLSearchParams();
    if (params?.entryId) qs.set('entryId', params.entryId);
    if (params?.promptId) qs.set('promptId', params.promptId);
    if (params?.limit) qs.set('limit', String(params.limit));
    const q = qs.toString();
    return apiFetch<{ data: GoldenDatasetRunSummary[] }>(
      `/api/v1/golden-dataset/runs${q ? `?${q}` : ''}`,
    );
  },

  // Phase #4 / value-add #6: SOX/HIPAA/PCI evidence bundles
  listComplianceFormats: () =>
    apiFetch<{ data: ComplianceFormat[] }>('/api/v1/compliance/formats'),
  // Downloads as a Blob so we can attach a synthetic <a> click for the
  // browser save dialog. Sends the X-Dev-Persona header that apiFetch
  // would set, since plain href= cannot carry custom headers.
  downloadComplianceFeed: async (params: {
    format: string;
    since?: string;
    until?: string;
    severity?: string;
    limit?: number;
  }): Promise<{ blob: Blob; fileName: string; rowCount: number }> => {
    const qs = new URLSearchParams();
    qs.set('format', params.format);
    if (params.since) qs.set('since', params.since);
    if (params.until) qs.set('until', params.until);
    if (params.severity) qs.set('severity', params.severity);
    if (params.limit) qs.set('limit', String(params.limit));
    const res = await fetch(`${API_BASE}/api/v1/compliance/feed?${qs}`, {
      headers: { 'X-Dev-Persona': getPersona() },
    });
    if (!res.ok) {
      let msg = `Feed download failed (${res.status})`;
      try {
        const j = await res.json();
        msg = j?.error?.message ?? msg;
      } catch { /* ignore */ }
      throw new Error(msg);
    }
    const cd = res.headers.get('Content-Disposition') ?? '';
    const fileNameMatch = /filename="([^"]+)"/.exec(cd);
    const fileName = fileNameMatch?.[1] ?? `compliance-${params.format}.csv`;
    const rowCount = Number(res.headers.get('X-Astra-Row-Count') ?? '0');
    const blob = await res.blob();
    return { blob, fileName, rowCount };
  },

  // Phase C UX polish: evidence-trail endpoints
  getSpec: (specId: string) => apiFetch<EvidenceResponse>(`/api/v1/specs/${specId}`),
  getSignedManifest: (specId: string) =>
    apiFetch<SignedManifest>(`/api/v1/specs/${specId}/signed-manifest`),
  getPublicKey: (keyId: string) => apiFetch<PublicKeyResponse>(`/api/v1/signing-keys/${keyId}/public`),

  listCorpora: () => apiFetch<{ data: CorpusListItem[] }>('/api/v1/corpora'),
  getCorpus: (id: string) => apiFetch<CorpusDetail>(`/api/v1/corpora/${id}`),
  listArtefactKinds: () => apiFetch<{ data: ArtefactKindInfo[] }>('/api/v1/artefact-kinds'),
  getCorpusSettings: (id: string) =>
    apiFetch<ProjectSettings>(`/api/v1/corpora/${encodeURIComponent(id)}/settings`),
  renameCorpus: (id: string, name: string) =>
    apiFetch<{ id: string; name: string }>(`/api/v1/corpora/${id}/name`, { method: 'PUT', body: JSON.stringify({ name }) }),
  putCorpusSettings: (id: string, settings: ProjectSettings) =>
    apiFetch<ProjectSettings>(`/api/v1/corpora/${encodeURIComponent(id)}/settings`, {
      method: 'PUT',
      body: JSON.stringify(settings),
    }),
  getArtefacts: (id: string) =>
    apiFetch<ArtefactSummary>(`/api/v1/corpora/${encodeURIComponent(id)}/artefacts`),
  // Adds or replaces artefacts on the project's current version. A refused file comes back
  // in the result (status "rejected" with a reason); only a whole-request fault throws.
  attachArtefacts: (id: string, uploads: ArtefactUpload[], kind?: string) => {
    const fd = new FormData();
    for (const u of uploads) {
      fd.append('files', u.file, u.file.name);
      fd.append('path', u.path); // aligned with the files above, in the same order
    }
    if (kind) fd.append('kind', kind);
    return apiFetch<AttachResponse>(`/api/v1/corpora/${encodeURIComponent(id)}/artefacts`, {
      method: 'POST',
      body: fd,
    });
  },
  // Evidence behind citations (WS7 K2). Every call reads the project's current version.
  listEvidence: (
    id: string,
    params: { kind?: string; q?: string; path?: string; limit?: number; offset?: number } = {},
  ) => {
    const qs = new URLSearchParams();
    if (params.kind) qs.set('kind', params.kind);
    if (params.q) qs.set('q', params.q);
    if (params.path) qs.set('path', params.path);
    if (params.limit) qs.set('limit', String(params.limit));
    if (params.offset) qs.set('offset', String(params.offset));
    const suffix = qs.toString() ? `?${qs.toString()}` : '';
    return apiFetch<EvidencePage>(`/api/v1/corpora/${encodeURIComponent(id)}/evidence${suffix}`);
  },
  getEvidence: (id: string, shortId: string) =>
    apiFetch<EvidenceDetail>(`/api/v1/corpora/${encodeURIComponent(id)}/evidence/${encodeURIComponent(shortId)}`),
  /** Many ids at once; an id that does not resolve comes back null. */
  resolveEvidence: (id: string, ids: string[]) =>
    apiFetch<{ data: Record<string, EvidenceSummary | null>; found: number; missing: string[] }>(
      `/api/v1/corpora/${encodeURIComponent(id)}/evidence/resolve`,
      { method: 'POST', body: JSON.stringify({ ids }) },
    ),
  removeArtefact: (id: string, path: string) =>
    apiFetch<{ removed: boolean; path: string }>(
      `/api/v1/corpora/${encodeURIComponent(id)}/artefacts?path=${encodeURIComponent(path)}`,
      { method: 'DELETE' },
    ),
  /** Links a recording to the transcript it plays with; a null transcript goes back to matching by name. */
  linkArtefact: (id: string, path: string, transcript: string | null) =>
    apiFetch<{ path: string; transcript: string | null }>(
      `/api/v1/corpora/${encodeURIComponent(id)}/artefacts/link`,
      { method: 'PUT', body: JSON.stringify({ path, transcript }) },
    ),
  getSubroutine: (id: string) => apiFetch<SubroutineDetail>(`/api/v1/subroutines/${id}`),
  getSubroutineSource: (id: string) => apiFetch<SubroutineSource>(`/api/v1/subroutines/${id}/source`),

  // Phase C.12: cross-corpus subroutine search
  searchSubroutines: (params: {
    q?: string;
    corpus?: string;
    state?: string;
    /** Several states, comma-separated ("IN_REVIEW,DRAFT"). */
    states?: string;
    lang?: string;
    sort?: 'project' | 'name' | 'lines' | 'state';
    dir?: 'asc' | 'desc';
    excludeTest?: boolean;
    limit?: number;
    offset?: number;
  } = {}) => {
    const qs = new URLSearchParams();
    if (params.q) qs.set('q', params.q);
    if (params.corpus) qs.set('corpus', params.corpus);
    if (params.state) qs.set('state', params.state);
    if (params.states) qs.set('states', params.states);
    if (params.lang) qs.set('lang', params.lang);
    if (params.sort) qs.set('sort', params.sort);
    if (params.dir) qs.set('dir', params.dir);
    if (params.excludeTest) qs.set('excludeTest', 'true');
    if (params.limit) qs.set('limit', String(params.limit));
    if (params.offset) qs.set('offset', String(params.offset));
    const suffix = qs.toString() ? `?${qs.toString()}` : '';
    return apiFetch<SubroutineSearchResponse>(`/api/v1/subroutines${suffix}`);
  },
  getSpecForSubroutine: (id: string) => apiFetch<SpecResponse>(`/api/v1/subroutines/${id}/spec`),

  routeSpec: (specId: string, body: { reviewerIds?: string[]; routingNote?: string }) =>
    apiFetch<{ id: string; state: string }>(`/api/v1/specs/${specId}/route`, {
      method: 'POST',
      body: JSON.stringify(body),
    }),

  reviewClaim: (specId: string, body: { claimPath: string; action: string; reason?: string; editedText?: string }) =>
    apiFetch<ClaimReview>(`/api/v1/specs/${specId}/claims/review`, {
      method: 'POST',
      body: JSON.stringify(body),
    }),

  signSpec: (specId: string, confirmation: string) =>
    apiFetch<SignatureInfo & { state: string }>(`/api/v1/specs/${specId}/sign`, {
      method: 'POST',
      body: JSON.stringify({ confirmation }),
    }),

  // A spec can carry an independent scaffold per target stack — pass
  // targetStack to ask about one specifically (e.g. so the Spec Review CTA
  // offers "Generate" instead of "Open" for a target that isn't built yet).
  // Omit it to get the most recently generated one for this spec.
  getScaffoldForSpec: (specId: string, targetStack?: string) =>
    apiFetch<ScaffoldResponse>(
      `/api/v1/specs/${specId}/scaffold${targetStack ? `?targetStack=${encodeURIComponent(targetStack)}` : ''}`,
    ),
  getScaffold: (id: string) => apiFetch<ScaffoldResponse>(`/api/v1/scaffolds/${id}`),
  // Generated-code index — every package the platform has produced, across
  // every routine. Previously there was no way back to a scaffold once you
  // navigated away from the spec-review or live-generation surfaces.
  listScaffolds: (params?: { targetStack?: string; state?: string; corpusId?: string }) => {
    const qs = new URLSearchParams();
    if (params?.targetStack) qs.set('targetStack', params.targetStack);
    if (params?.state) qs.set('state', params.state);
    if (params?.corpusId) qs.set('corpusId', params.corpusId);
    const q = qs.toString();
    return apiFetch<{ data: ScaffoldSummary[] }>(`/api/v1/scaffolds${q ? `?${q}` : ''}`);
  },
  commitScaffold: (id: string, body: { branch?: string; commitMessage?: string }) =>
    apiFetch<{ id: string; state: string; branch: string; commitHash: string; commitUrl: string; stub: boolean }>(
      `/api/v1/scaffolds/${id}/commit`,
      { method: 'POST', body: JSON.stringify(body) },
    ),

  // Live preview of a generated React + Python package, run in its own short-lived container.
  previewEnabled: () => apiFetch<{ enabled: boolean }>('/api/v1/previews/status'),
  getPreview: async (scaffoldId: string): Promise<PreviewInfo | null> => {
    try {
      return await apiFetch<PreviewInfo>(`/api/v1/scaffolds/${scaffoldId}/preview`);
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) return null;
      throw e;
    }
  },
  startPreview: (scaffoldId: string) =>
    apiFetch<PreviewInfo>(`/api/v1/scaffolds/${scaffoldId}/preview`, { method: 'POST' }),
  stopPreview: (scaffoldId: string) =>
    apiFetch<{ stopped: boolean }>(`/api/v1/scaffolds/${scaffoldId}/preview`, { method: 'DELETE' }),

  // ─── Phase C.1: ingest ────────────────────────────────────────────
  // Every ingest route answers with the finished result when the run ends
  // inside the server's deadline, and with 202 + a run id otherwise (the
  // platform cuts long requests; the work carries on server-side and the
  // Discovery agent narrates it). `awaitIngestRun` hides the difference.
  ingestText: (body: { name: string; files: { path: string; content: string }[] }) =>
    apiFetch<IngestResult | IngestAccepted>('/api/v1/ingest/text', {
      method: 'POST',
      body: JSON.stringify(body),
    }).then((r) => awaitIngestRun<IngestResult>(r)),
  ingestUpload: async (name: string, files: File[]): Promise<IngestResult> => {
    const fd = new FormData();
    fd.append('name', name);
    for (const f of files) fd.append('files', f);
    const headers = new Headers();
    headers.set('X-Dev-Persona', getPersona());
    const res = await fetch(`${API_BASE}/api/v1/ingest/upload`, {
      method: 'POST',
      headers,
      body: fd,
    });
    const text = await res.text();
    const isJson = res.headers.get('content-type')?.includes('application/json');
    const body = isJson && text ? JSON.parse(text) : text;
    if (!res.ok) {
      const err = isJson ? body?.error : null;
      throw new ApiError(
        res.status,
        err?.code ?? 'http.error',
        err?.message ?? `Upload failed (${res.status})`,
        err?.details,
      );
    }
    return awaitIngestRun<IngestResult>(body as IngestResult | IngestAccepted);
  },
  ingestGit: (body: { name: string; url: string; branch?: string; sourceRoot?: string }) =>
    apiFetch<IngestGitResult | IngestAccepted>('/api/v1/ingest/git', {
      method: 'POST',
      body: JSON.stringify(body),
    }).then((r) => awaitIngestRun<IngestGitResult>(r)),

  // ─── Phase C.3: re-sync ───────────────────────────────────────────
  reingestUpload: async (corpusId: string, files: File[]): Promise<ReingestResult> => {
    const fd = new FormData();
    for (const f of files) fd.append('files', f);
    const headers = new Headers();
    headers.set('X-Dev-Persona', getPersona());
    const res = await fetch(`${API_BASE}/api/v1/corpora/${corpusId}/reingest/upload`, {
      method: 'POST',
      headers,
      body: fd,
    });
    const text = await res.text();
    const isJson = res.headers.get('content-type')?.includes('application/json');
    const body = isJson && text ? JSON.parse(text) : text;
    if (!res.ok) {
      const err = isJson ? body?.error : null;
      throw new ApiError(
        res.status,
        err?.code ?? 'http.error',
        err?.message ?? `Re-sync failed (${res.status})`,
        err?.details,
      );
    }
    return awaitIngestRun<ReingestResult>(body as ReingestResult | IngestAccepted);
  },
  reingestGit: (corpusId: string, body: { url: string; branch?: string; sourceRoot?: string }) =>
    apiFetch<(ReingestResult & { gitCommitHash: string | null }) | IngestAccepted>(
      `/api/v1/corpora/${corpusId}/reingest/git`,
      {
        method: 'POST',
        // The reingest/git endpoint reuses the IngestGitRequest shape, so the
        // `name` is optional but not used — pass through what the user gave
        // us if any (the URL itself is what matters server-side).
        body: JSON.stringify({ name: '', ...body }),
      },
    ).then((r) => awaitIngestRun<ReingestResult & { gitCommitHash: string | null }>(r)),

  // ─── Phase #2a/2b/2c: post-migration validation ────────────────────
  listValidationRuns: (scaffoldId: string) =>
    apiFetch<ValidationRunsResponse>(`/api/v1/scaffolds/${scaffoldId}/validation`),
  validateCompile: (scaffoldId: string) =>
    apiFetch<ValidationRun>(`/api/v1/scaffolds/${scaffoldId}/validate/compile`, { method: 'POST' }),
  generateTestPack: (scaffoldId: string) =>
    apiFetch<TestPackGenerationResult>(`/api/v1/scaffolds/${scaffoldId}/generate-test-pack`, {
      method: 'POST',
    }),
  validateTestPack: (scaffoldId: string) =>
    apiFetch<ValidationRun>(`/api/v1/scaffolds/${scaffoldId}/validate/test-pack`, { method: 'POST' }),
  // Quality gate: security, coding-standard and maintainability checks on the generated package (reads it; builds nothing).
  validateQuality: (scaffoldId: string) =>
    apiFetch<ValidationRun>(`/api/v1/scaffolds/${scaffoldId}/validate/quality`, { method: 'POST' }),
  // Quality triage: the triage agent explains a run's findings (advisory); an SME or Admin decides on a finding.
  getQualityTriage: (runId: string) => apiFetch<QualityTriage>(`/api/v1/validation-runs/${runId}/triage`),
  triageQualityRun: (runId: string) =>
    apiFetch<QualityTriage>(`/api/v1/validation-runs/${runId}/triage`, { method: 'POST' }),
  listQualityDecisions: (scaffoldId: string) =>
    apiFetch<{ scaffoldId: string; decisions: QualityDecision[] }>(`/api/v1/scaffolds/${scaffoldId}/quality-decisions`),
  decideQualityFinding: (
    scaffoldId: string,
    body: { rule: string; file: string; line: number | null; decision: QualityDecisionKind; reason: string },
  ) =>
    apiFetch<{ scaffoldId: string; recorded: QualityDecision[]; note: string }>(`/api/v1/scaffolds/${scaffoldId}/quality-decisions`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    }),
  revokeQualityDecision: (decisionId: string, reason: string) =>
    apiFetch<{ decision: QualityDecision }>(`/api/v1/quality-decisions/${decisionId}/revoke`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ reason }),
    }),
  // Fix until green: regenerate and re-run compile, tests and quality in a bounded loop (runs in the background).
  startAutoFix: (scaffoldId: string, rounds?: number) =>
    apiFetch<{ runId: string; scaffoldId: string; rounds: number; eventsUrl: string }>(
      `/api/v1/scaffolds/${scaffoldId}/autofix${rounds ? `?rounds=${rounds}` : ''}`,
      { method: 'POST' },
    ),
  validateEquivalence: (scaffoldId: string) =>
    apiFetch<ValidationRun>(`/api/v1/scaffolds/${scaffoldId}/validate/equivalence`, { method: 'POST' }),
  // Phase 9.3.b — 4th gate (property-based testing / falsifying-input search).
  // v1 runs in "shadow mode" — sidecar exercises the spec end-to-end but the
  // callback returns agree=true without ref-vs-candidate comparison.
  validateFalsifying: (scaffoldId: string) =>
    apiFetch<ValidationRun>(`/api/v1/scaffolds/${scaffoldId}/validate/falsifying`, { method: 'POST' }),
  getValidationRunLog: async (runId: string): Promise<string> => {
    const headers = new Headers();
    headers.set('X-Dev-Persona', getPersona());
    const res = await fetch(`${API_BASE}/api/v1/validation-runs/${runId}/log`, { headers });
    if (!res.ok) throw new ApiError(res.status, 'http.error', `Could not fetch log (${res.status})`);
    return await res.text();
  },

  // Phase 11.0 — Documentation review
  getDocSummary: (corpusId: string) =>
    apiFetch<DocSummary>(`/api/v1/corpora/${corpusId}/docs/summary`),
  listDocSections: (corpusId: string, params?: { kind?: string; state?: string; page?: number; pageSize?: number }) => {
    const q = new URLSearchParams();
    if (params?.kind) q.set('kind', params.kind);
    if (params?.state) q.set('state', params.state);
    if (params?.page) q.set('page', String(params.page));
    if (params?.pageSize) q.set('pageSize', String(params.pageSize));
    const qs = q.size ? `?${q.toString()}` : '';
    return apiFetch<DocSectionListResult>(`/api/v1/corpora/${corpusId}/docs/sections${qs}`);
  },
  getDocSection: (sectionId: string) =>
    apiFetch<DocSectionDetail>(`/api/v1/docs/sections/${sectionId}`),
  acceptDocSection: (sectionId: string) =>
    apiFetch<{ id: string; state: string; updatedAt: string }>(
      `/api/v1/docs/sections/${sectionId}/accept`, { method: 'POST' }
    ),
  rejectDocSection: (sectionId: string) =>
    apiFetch<void>(`/api/v1/docs/sections/${sectionId}`, { method: 'DELETE' }),

  // Phase C — sign a whole section kind at once (a requirements pack is
  // reviewed as one document, not 40 independent cards).
  acceptDocSectionKind: (corpusId: string, kind: string) =>
    apiFetch<{ corpusId: string; kind: string; signed: number }>(
      `/api/v1/corpora/${corpusId}/docs/sections/accept?kind=${encodeURIComponent(kind)}`,
      { method: 'POST' }
    ),

  // Phase C — requirements-pack completeness report.
  getRequirementsDelivery: (corpusId: string) =>
    apiFetch<RequirementsDelivery>(`/api/v1/corpora/${corpusId}/requirements/delivery`),

  downloadRequirementsBacklog: async (corpusId: string): Promise<{ blob: Blob; filename: string }> => {
    const headers = new Headers();
    headers.set('X-Dev-Persona', getPersona());
    const res = await fetch(
      `${API_BASE}/api/v1/corpora/${encodeURIComponent(corpusId)}/requirements/backlog.csv`,
      { headers }
    );
    if (!res.ok) {
      const text = await res.text().catch(() => '');
      throw new ApiError(res.status, 'requirements.backlog.failed', `Backlog export failed (${res.status}): ${text}`);
    }
    const match = (res.headers.get('Content-Disposition') ?? '').match(/filename="([^"]+)"/);
    return { blob: await res.blob(), filename: match?.[1] ?? 'backlog.csv' };
  },

  getRequirementsCoverage: (corpusId: string) =>
    apiFetch<RequirementsCoverage>(`/api/v1/corpora/${corpusId}/requirements/coverage`),

  generateDocs: (corpusId: string, opts?: { stages?: string[]; take?: number; force?: boolean }) => {
    const q = new URLSearchParams();
    const stages = opts?.stages ?? ['routine-summary', 'module', 'overview', 'data-dictionary', 'glossary', 'interface', 'business-rules', 'sequence-diagram', 'dependency-diagram'];
    q.set('stages', stages.join(','));
    if (opts?.take != null) q.set('take', String(opts.take));
    if (opts?.force) q.set('force', 'true');
    return apiFetch<DocGenerateResult>(`/api/v1/corpora/${corpusId}/docs/generate?${q.toString()}`, { method: 'POST' });
  },
  getDocRun: (runId: string) =>
    apiFetch<DocRun>(`/api/v1/docs/runs/${runId}`),

  // Phase 12.0 — Pattern analysis (survey digests + claim-kind clustering).
  // Phase 15.2 — `stages` selects the pass: 'survey,cluster' (default,
  // minutes), 'extract,cluster' (the old full-extraction path), 'survey'.
  runPatternAnalysis: (corpusId: string, opts?: { force?: boolean; stages?: string }) => {
    const q = new URLSearchParams();
    if (opts?.force) q.set('force', 'true');
    if (opts?.stages) q.set('stages', opts.stages);
    const qs = q.size ? `?${q.toString()}` : '';
    return apiFetch<PatternAnalysisStartResult>(
      `/api/v1/corpora/${corpusId}/pattern-analysis${qs}`, { method: 'POST' }
    );
  },
  getPatternAnalysisRun: (runId: string) =>
    apiFetch<PatternAnalysisRun>(`/api/v1/pattern-analysis/runs/${runId}`),
  listPatternAnalysisRuns: (corpusId: string, limit = 5) =>
    apiFetch<{ data: PatternAnalysisRun[] }>(`/api/v1/corpora/${corpusId}/pattern-analysis-runs?limit=${limit}`),
  cancelPatternAnalysisRun: (runId: string) =>
    apiFetch<{ runId: string; state: string }>(`/api/v1/pattern-analysis/runs/${runId}/cancel`, { method: 'POST' }),
  pausePatternAnalysisRun: (runId: string) =>
    apiFetch<{ runId: string; state: string }>(`/api/v1/pattern-analysis/runs/${runId}/pause`, { method: 'POST' }),
  resumePatternAnalysisRun: (runId: string) =>
    apiFetch<{ runId: string; state: string }>(`/api/v1/pattern-analysis/runs/${runId}/resume`, { method: 'POST' }),
  listPatternClusters: (corpusId: string) =>
    apiFetch<PatternClusterListResult>(`/api/v1/corpora/${corpusId}/pattern-clusters`),

  // Phase 14.0 — Live archetype authoring.
  proposeArchetype: (clusterId: string) =>
    apiFetch<ArchetypeProposal>(`/api/v1/pattern-clusters/${clusterId}/propose-archetype`, { method: 'POST' }),
  getArchetypeProposal: (id: string) =>
    apiFetch<ArchetypeProposalDetail>(`/api/v1/archetype-proposals/${id}`),
  listArchetypeProposals: (corpusId: string) =>
    apiFetch<{ data: ArchetypeProposal[] }>(`/api/v1/corpora/${corpusId}/archetype-proposals`),
  approveArchetypeProposal: (id: string) =>
    apiFetch<ArchetypeProposal>(`/api/v1/archetype-proposals/${id}/approve`, { method: 'POST' }),
  rejectArchetypeProposal: (id: string, reason: string) =>
    apiFetch<ArchetypeProposal>(`/api/v1/archetype-proposals/${id}/reject`, {
      method: 'POST',
      body: JSON.stringify({ reason }),
    }),

  // Phase 11.0.g — documentation export.
  // Returns a Blob + the server-provided filename (from Content-Disposition).
  // Formats: mkdocs (zip), docx, pdf, confluence (json).
  exportDocs: async (corpusId: string, format: string): Promise<{ blob: Blob; filename: string }> => {
    const headers = new Headers();
    headers.set('X-Dev-Persona', getPersona());
    const res = await fetch(
      `${API_BASE}/api/v1/corpora/${encodeURIComponent(corpusId)}/docs/export?format=${encodeURIComponent(format)}`,
      { headers }
    );
    if (!res.ok) {
      const text = await res.text().catch(() => '');
      throw new ApiError(res.status, 'docs.export.failed', `Export failed (${res.status}): ${text}`);
    }
    const disposition = res.headers.get('Content-Disposition') ?? '';
    const match = disposition.match(/filename="([^"]+)"/);
    const filename = match?.[1] ?? `docs-export-${format}`;
    const blob = await res.blob();
    return { blob, filename };
  },

  // Project-level artifact bundle export: docs + dependency graph +
  // migration plan + pattern analysis, plus (includeSources) the original
  // source tree, latest scaffold packages, and validation logs.
  exportProjectBundle: async (corpusId: string, includeSources: boolean): Promise<{ blob: Blob; filename: string }> => {
    const headers = new Headers();
    headers.set('X-Dev-Persona', getPersona());
    const res = await fetch(
      `${API_BASE}/api/v1/corpora/${encodeURIComponent(corpusId)}/export?includeSources=${includeSources}`,
      { headers }
    );
    if (!res.ok) {
      const text = await res.text().catch(() => '');
      throw new ApiError(res.status, 'project.export.failed', `Export failed (${res.status}): ${text}`);
    }
    const disposition = res.headers.get('Content-Disposition') ?? '';
    const match = disposition.match(/filename="([^"]+)"/);
    const filename = match?.[1] ?? 'project-artifacts.zip';
    const blob = await res.blob();
    return { blob, filename };
  },
};

// ─── Validation types ─────────────────────────────────────────────────

export type ValidationStage = 'COMPILE' | 'TEST_PACK' | 'QUALITY' | 'EQUIVALENCE' | 'FALSIFYING';

export type QualitySeverity = 'blocker' | 'critical' | 'major' | 'minor' | 'info';
export type QualityCategory = 'security' | 'standards' | 'maintainability' | 'review';

/** One finding of the QUALITY gate: rule, severity, where, why it matters and how to fix it. */
export type QualityFinding = {
  rule: string;
  category: QualityCategory;
  severity: QualitySeverity;
  file: string;
  line: number | null;
  message: string;
  why: string;
  fix: string;
  /** rule = deterministic check (decides the verdict); ai = the reviewer agent (advisory, verified against the code). */
  source?: 'rule' | 'tool' | 'ai';
  specClaimId?: string | null;
  /** Identifies the finding across runs (rule, file and message): a person's decision is matched on it. */
  findingKey?: string;
  /** An SME's or Admin's decision on it: the risk accepted, or a false positive, with a reason. */
  decision?: { id: string; kind: QualityDecisionKind; reason: string; by: string; persona: string; at: string } | null;
};

export type QualityDecisionKind = 'accept-risk' | 'false-positive';

export type QualityDecision = {
  id: string;
  scaffoldId: string;
  findingKey: string;
  rule: string;
  file: string;
  line: number | null;
  message: string;
  severity: string;
  decision: QualityDecisionKind;
  reason: string;
  decidedBy: string;
  decidedByPersona: string;
  decidedAt: string;
  revokedAt: string | null;
  revokedBy: string | null;
};

export type QualityTriageRecommendation = 'fix' | 'accept-risk' | 'likely-false-positive';

/** The triage agent's plain-language reading of one quality run's findings (advisory). */
export type QualityTriage = {
  schema: string;
  runId: string;
  scaffoldId: string;
  routine: string;
  model: string;
  costUsd: number;
  createdAt: string;
  canDecide: boolean;
  items: {
    findingKey: string;
    rule: string;
    severity: string;
    source: string;
    file: string;
    line: number | null;
    message: string;
    plain: string;
    impact: string;
    recommendation: QualityTriageRecommendation;
    rationale: string;
    writtenBy: 'ai' | 'rules';
    decision: { id: string; kind: QualityDecisionKind; reason: string; by: string; at: string } | null;
  }[];
};

/** Metrics on a QUALITY ValidationRun. */
export type QualityMetrics = {
  total: number;
  blocking: number;
  bySeverity: Record<QualitySeverity, number>;
  byCategory: Record<QualityCategory, number>;
  fileCount: number;
  blockOn: QualitySeverity[];
  truncated: boolean;
  findings: QualityFinding[];
  /** Findings an SME or Admin accepted (or marked false positive); they no longer count towards the verdict. */
  accepted?: number;
  /** Each analysis tool's run: SpotBugs, PMD, Checkstyle (Java), ruff, bandit (Python), ESLint, .NET analyzers, dependencies (OSV.dev). */
  tools?: Record<string, { ok: boolean; count: number; durationMs: number; error: string | null }>;
  /** The CycloneDX bill of materials kept with the run, when the package declares libraries. */
  sbom?: { components: number; ecosystems: string[] } | null;
  aiReview?: {
    status: 'reviewed' | 'skipped' | 'failed' | 'timed_out';
    kept: number;
    proposed: number;
    dropped: number;
    model: string | null;
    costUsd: number;
    note: string | null;
  } | null;
};
export type ValidationStatus = 'RUNNING' | 'PASSED' | 'FAILED' | 'ERRORED';

// Phase 9.3.b/c — per-claim metrics shape on a FALSIFYING ValidationRun.
// The drilldown panel reads this when run.metrics.perClaim is present.
export type FalsifyingPerClaim = {
  claimId: string;
  examplesTried: number;
  falsifying: Record<string, unknown> | null;
  refOutput: string | null;
  candOutput: string | null;
  elapsedMs: number;
  timedOut: boolean;
  callbackErrors: number;
  skipReason: string | null;
};

export type FalsifyingMetrics = {
  mode?: 'shadow' | 'live';  // v1 always "shadow"; v1.1 introduces "live"
  claimsExercised: number;
  falsifyingClaimIds: string[];
  totalExamplesTried: number;
  perClaim: FalsifyingPerClaim[];
  overallFalsified: boolean;
  totalElapsedMs?: number;
};

export type ValidationRun = {
  id: string;
  scaffoldId: string;
  specId: string;
  stage: ValidationStage;
  status: ValidationStatus;
  summary: string;
  errorCode: string | null;
  logBlobUri: string | null;
  metrics: Record<string, unknown> | null;
  startedAt: string;
  completedAt: string | null;
};

export type ValidationRunsResponse = {
  scaffoldId: string;
  specId: string;
  runs: ValidationRun[];
};

export type TestPackGenerationResult = {
  scaffoldId: string;
  testFilePath: string;
  counts: {
    invariants: number;
    sideEffects: number;
    edgeCases: number;
    openQuestions: number;
    total: number;
  };
};

// ─── Phase C.7: comments + notifications ─────────────────────────────
export const commentsApi = {
  list: (specId: string, claimPath?: string) => {
    const qs = claimPath ? `?claimPath=${encodeURIComponent(claimPath)}` : '';
    return apiFetch<{ data: CommentItem[] }>(`/api/v1/specs/${specId}/comments${qs}`);
  },
  post: (specId: string, body: { body: string; claimPath?: string; parentCommentId?: string }) =>
    apiFetch<CommentItem>(`/api/v1/specs/${specId}/comments`, {
      method: 'POST',
      body: JSON.stringify(body),
    }),
  edit: (commentId: string, newBody: string) =>
    apiFetch<CommentItem>(`/api/v1/comments/${commentId}`, {
      method: 'PATCH',
      body: JSON.stringify({ body: newBody }),
    }),
  resolve: (commentId: string, unresolve = false) =>
    apiFetch<CommentItem>(`/api/v1/comments/${commentId}/resolve`, {
      method: 'POST',
      body: JSON.stringify({ unresolve }),
    }),
  delete: (commentId: string) =>
    apiFetch<void>(`/api/v1/comments/${commentId}`, { method: 'DELETE' }),
};

/** GET /api/v1/compliance/summary — the Compliance page's overview strip. */
export type ComplianceSummary = {
  total: number;
  signed: number;
  committed: number;
  validationBypassed: number;
  exports: number;
  byType: { type: string; count: number }[];
};
export type AuditEventRow = {
  id: string;
  eventType: string;
  actorPersona: string;
  actorDisplay: string;
  targetType: string;
  targetId: string | null;
  /** The target in words (a code unit or project name); absent on older APIs or a removed target. */
  targetName?: string | null;
  /** The code unit a spec / generated-package event is about, for a link. */
  subroutineId?: string | null;
  occurredAt: string;
  payload: Record<string, unknown>;
};
export const complianceApi = {
  summary: (p: { since?: string; until?: string }) => {
    const qs = new URLSearchParams();
    if (p.since) qs.set('since', p.since);
    if (p.until) qs.set('until', p.until);
    return apiFetch<ComplianceSummary>(`/api/v1/compliance/summary?${qs.toString()}`);
  },
  events: (p: { since?: string; until?: string; type?: string; limit?: number; offset?: number }) => {
    const qs = new URLSearchParams();
    if (p.since) qs.set('since', p.since);
    if (p.until) qs.set('until', p.until);
    if (p.type) qs.set('type', p.type);
    qs.set('limit', String(p.limit ?? 50));
    if (p.offset) qs.set('offset', String(p.offset));
    return apiFetch<{ data: AuditEventRow[] }>(`/api/v1/audit?${qs.toString()}`);
  },
};

export type SystemProblem = {
  id: string;
  scaffoldId: string;
  stage: string;
  status: string;
  summary: string;
  startedAt: string;
  routineName: string;
  subroutineId: string;
  /** The project the run belongs to; absent on older APIs. */
  corpusId?: string | null;
  corpusName?: string | null;
};
export const systemApi = {
  problems: () => apiFetch<{ stuck: SystemProblem[]; failed: SystemProblem[] }>('/api/v1/system/problems'),
};

export const notificationsApi = {
  list: (opts: { unreadOnly?: boolean; limit?: number; offset?: number } = {}) => {
    const qs = new URLSearchParams();
    if (opts.unreadOnly) qs.set('unreadOnly', 'true');
    if (opts.limit) qs.set('limit', String(opts.limit));
    if (opts.offset) qs.set('offset', String(opts.offset));
    const suffix = qs.toString() ? `?${qs.toString()}` : '';
    return apiFetch<NotificationInbox>(`/api/v1/notifications${suffix}`);
  },
  unreadCount: () =>
    apiFetch<{ unread: number; persona: string }>(`/api/v1/notifications/unread-count`),
  markRead: (id: string) =>
    apiFetch<{ id: string; readAt: string }>(`/api/v1/notifications/${id}/read`, { method: 'POST' }),
  markAllRead: () =>
    apiFetch<{ markedRead: number; persona: string }>(`/api/v1/notifications/read-all`, { method: 'POST' }),
  /** Following a spec: every new comment on it reaches your inbox. */
  followState: (specId: string) =>
    apiFetch<{ following: boolean; followers: number; personal: boolean }>(`/api/v1/specs/${specId}/follow`),
  follow: (specId: string) => apiFetch<{ following: boolean }>(`/api/v1/specs/${specId}/follow`, { method: 'PUT' }),
  unfollow: (specId: string) => apiFetch<{ following: boolean }>(`/api/v1/specs/${specId}/follow`, { method: 'DELETE' }),
  /** Newest comments across every spec — the Comments page's "Recent threads". */
  recentComments: (limit = 50) => apiFetch<{ data: RecentComment[] }>(`/api/v1/comments/recent?limit=${limit}`),
};

export type RecentComment = {
  id: string;
  specId: string;
  claimPath: string | null;
  isReply: boolean;
  body: string;
  authorPersona: string;
  authorDisplay: string;
  createdAt: string;
  resolved: boolean;
  subroutineId: string;
  subroutineName: string;
  corpusName: string;
};

export type CommentItem = {
  id: string;
  specId: string;
  claimPath: string | null;
  parentCommentId: string | null;
  body: string;
  deleted: boolean;
  authorPersona: string;
  authorDisplay: string;
  mentionedPersonas: string[];
  createdAt: string;
  editedAt: string | null;
  resolvedAt: string | null;
  resolvedByPersona: string | null;
};

export type NotificationItem = {
  id: string;
  recipientPersona: string;
  type: string;
  targetType: string;
  targetId: string;
  payload: {
    specId?: string;
    claimPath?: string | null;
    commentId?: string;
    parentCommentId?: string | null;
    excerpt?: string;
    authorPersona?: string;
    authorDisplay?: string;
    reason?: string;
  };
  createdAt: string;
  readAt: string | null;
  actorPersona: string | null;
  actorDisplay: string | null;
};

export type NotificationInbox = {
  data: NotificationItem[];
  total: number;
  unread: number;
  persona: string;
  /** True when someone signed in with a password: read marks and follows are theirs, not the persona's. */
  personal?: boolean;
};

// ─── Phase C.1 types ─────────────────────────────────────────────────
export type IngestResult = {
  corpusId: string;
  state: 'INGESTING' | 'PARSING' | 'PARSED' | 'FAILED';
  fileCount: number;
  totalLoc: number;
  subroutineCount: number;
  warnings: string[];
  errorMessage: string | null;
};

/** 202 body: the run outlived the server's synchronous deadline. */
export type IngestAccepted = {
  runId: string;
  corpusId: string | null;
  state: 'INGESTING';
  statusUrl: string;
  eventsUrl: string;
};

export type IngestRunStatus<T> = {
  runId: string;
  corpusId: string | null;
  kind: 'ingest' | 'reingest';
  state: 'RUNNING' | 'SUCCEEDED' | 'FAILED';
  result: T | null;
  errorCode: string | null;
  error: string | null;
};

function isIngestAccepted(body: unknown): body is IngestAccepted {
  return (
    typeof body === 'object' &&
    body !== null &&
    'runId' in body &&
    (body as { state?: string }).state === 'INGESTING'
  );
}

/**
 * Turn an ingest response into the finished result: pass a finished body
 * straight through, poll the run for a 202 until it ends. Polls every 3 s
 * for up to an hour; a failed run surfaces as the same ApiError a
 * synchronous failure would have raised.
 */
export async function awaitIngestRun<T>(body: T | IngestAccepted): Promise<T> {
  if (!isIngestAccepted(body)) return body as T;
  const deadline = Date.now() + 60 * 60 * 1000;
  while (Date.now() < deadline) {
    await new Promise((r) => setTimeout(r, 3000));
    const status = await apiFetch<IngestRunStatus<T>>(`/api/v1/ingest/runs/${body.runId}`);
    if (status.state === 'RUNNING') continue;
    if (status.result) return status.result;
    throw new ApiError(
      status.errorCode === 'corpus.not_found' ? 404 : 400,
      status.errorCode ?? 'ingest.failed',
      status.error ?? 'Ingest failed.',
    );
  }
  throw new ApiError(504, 'ingest.timeout', 'The ingest is still running; check the project list in a while.');
}

export type IngestGitResult = IngestResult & {
  gitCommitHash: string | null;
};

// ─── Phase C.12 types ────────────────────────────────────────────────
export type SubroutineSearchHit = {
  id: string;
  name: string;
  signature: string;
  lineStart: number;
  lineEnd: number;
  state: string;
  sourceLanguage?: string | null;
  file: { id: string; relativePath: string; lineCount: number };
  corpus: { id: string; name: string };
};

export type SubroutineSearchResponse = {
  data: SubroutineSearchHit[];
  total: number;
  limit: number;
  offset: number;
  hasMore: boolean;
  query: string | null;
};

// ─── Phase C.3 types ─────────────────────────────────────────────────
export type ReingestResult = {
  corpusId: string;
  state: 'INGESTING' | 'PARSING' | 'PARSED' | 'FAILED';
  fileCount: number;
  totalLoc: number;
  subroutineCount: number;
  carriedForwardCount: number;
  supersededCount: number;
  /** Attached evidence (tickets, transcripts, …) kept from the previous version. */
  carriedArtefacts?: number;
  /** Parse warnings and notes on what intake left out (e.g. files that are not source code). */
  warnings: string[];
  errorMessage: string | null;
};

// ─── Phase B.4 types ─────────────────────────────────────────────────
export type ScaffoldFile = {
  path: string;
  language: string;
  content: string;
  lineCount: number;
  todoCount: number;
  derivedFromClaimIds: string[];
};

export type ScaffoldResponse = {
  id: string;
  specId: string;
  state: string;
  targetPlatform: string;
  /** 'archetype' for a canonical package; 'faithful-1to1' when a whole unit was converted. */
  mode?: string;
  /** The converted unit, for faithful packages only. */
  unit?: { name: string; path: string; routineCount: number; signedSpecCount: number } | null;
  fileCount: number;
  totalLines: number;
  todoCount: number;
  generatedAt: string;
  packageBlobUri: string;
  git: {
    branch: string;
    commitHash: string;
    commitUrl: string;
  } | null;
  llmCall: {
    provider: string;
    model: string;
    promptTemplateId: string;
    promptTemplateVersion: string;
    providerConfigVersion: string;
    inputTokens: number;
    outputTokens: number;
    latencyMs: number;
    costUsd: number;
  } | null;
  files: ScaffoldFile[];
};

/** One row of GET /api/v1/scaffolds — the generated-code index. */
export type ScaffoldSummary = {
  id: string;
  specId: string;
  subroutineId: string;
  routineName: string;
  sourceLanguage: string | null;
  sourcePath: string;
  corpusId: string;
  corpusName: string;
  targetPlatform: string;
  state: string;
  fileCount: number;
  totalLines: number;
  todoCount: number;
  generatedAt: string;
  gitBranch: string | null;
  gitCommitHash: string | null;
  /** Latest validation result per gate: "PASSED" | "FAILED" | "ERRORED" | "RUNNING", or null when never run. */
  gates?: { compile: string | null; tests: string | null };
};

/** Build the canonical claim path used by the API. */
export function claimPathFor(section: string, id: string): string {
  return `$.${section}[?(@.id=='${id}')]`;
}

// ─── Phase B.3.3: audit + my reviews ─────────────────────────────────
export type AuditEvent = {
  id: string;
  eventType: string;
  actorPersona: string;
  actorDisplay: string;
  targetType: string;
  targetId: string | null;
  /** The target in words (code unit / project name), from APIs that name it. */
  targetName?: string | null;
  occurredAt: string;
  payload: Record<string, unknown>;
};

export const auditApi = {
  forSpec: (specId: string) =>
    apiFetch<{ data: AuditEvent[] }>(`/api/v1/specs/${specId}/audit`),
  global: (params?: { type?: string; actor?: string; targetType?: string; limit?: number }) => {
    const q = new URLSearchParams();
    if (params?.type) q.set('type', params.type);
    if (params?.actor) q.set('actor', params.actor);
    if (params?.targetType) q.set('targetType', params.targetType);
    if (params?.limit) q.set('limit', String(params.limit));
    const suffix = q.toString() ? `?${q.toString()}` : '';
    return apiFetch<{ data: AuditEvent[] }>(`/api/v1/audit${suffix}`);
  },
};

export type MyReviewItem = {
  specId: string;
  subroutineId: string;
  subroutineName: string;
  corpusName: string;
  relativePath: string;
  state: string;
  updatedAt: string;
  routedAt: string;
  totalClaims: number;
  processedClaims: number;
  invariantsCount: number;
  edgeCaseCount: number;
  openQuestionCount: number;
  estimatedReviewMinutes: number;
  signature: {
    signedAt: string;
    signerDisplay: string;
    algorithm: string;
    specCanonicalHash: string;
  } | null;
  /** The reviewer it is assigned to (Users directory); null = anyone's. Absent from older APIs. */
  assignee?: Reviewer | null;
};

export type Reviewer = { id: string; displayName: string };

export type MyReviewsResponse = {
  persona: string;
  /** The signed-in person in the Users directory (password sign-in only); null with the shared dev personas. */
  me?: Reviewer | null;
  counts: { awaiting: number; inProgress: number; signed: number };
  awaiting: MyReviewItem[];
  inProgress: MyReviewItem[];
  signed: MyReviewItem[];
};

export const myReviewsApi = {
  list: () => apiFetch<MyReviewsResponse>(`/api/v1/my-reviews`),
  reviewers: () => apiFetch<{ data: Reviewer[] }>(`/api/v1/reviewers`),
  /** Assign a spec's review to a reviewer, or clear it with null. Engineer / Admin. */
  assign: (specId: string, userId: string | null) =>
    apiFetch<{ specId: string; assignee: Reviewer | null }>(`/api/v1/specs/${specId}/assign`, {
      method: 'POST',
      body: JSON.stringify({ userId }),
    }),
};

// ─── Phase 11.0 — Documentation types ────────────────────────────────
export type DocSectionSummaryItem = {
  id: string;
  kind: string;
  scope: string;
  state: string;
  moduleName?: string;
  title?: string | null;
  subroutineId?: string;
  subroutineName?: string;
  generationRunId?: string;
  createdAt: string;
  updatedAt: string;
};

/** WS6 — the critic pass's verdict on a section: a score out of 100 against a
 *  threshold, deterministic checks (citations resolve, no filler…), and the
 *  critique's per-axis scores and fixes when a model reviewed it. */
export type DocQuality = {
  score: number | null;
  threshold: number;
  provider?: string;
  criticModel?: string | null;
  checks: { name: string; passed: boolean; problems: string[] }[];
  critique?: {
    scores: { accuracy: number; completeness: number; clarity: number; structure: number };
    total: number;
    fixes: string[];
    summary: string;
  } | null;
  revised?: boolean;
  note?: string | null;
};

export type DocSectionDetail = DocSectionSummaryItem & {
  corpusId: string;
  sourceVersionId: string;
  renderedMarkdown?: string;
  payload: Record<string, unknown>;
  llmCallId?: string;
  quality?: DocQuality | null;
};

export type DocSectionListResult = {
  total: number;
  page: number;
  pageSize: number;
  data: DocSectionSummaryItem[];
};

export type DocSummaryBreakdown = { kind: string; state: string; count: number };
export type DocSummary = { corpusId: string; breakdown: DocSummaryBreakdown[] };

export type DocGenerateResult = {
  generationRunId: string;
  stages: string[];
  statusUrl: string;
};

export type DocRun = {
  id: string;
  corpusId: string;
  state: string;
  summary?: string;
  metrics?: Record<string, unknown>;
  startedAt: string;
  completedAt?: string;
  errorSummary?: string;
};

// Phase 12.0 — Pattern analysis (survey digests + claim-kind clustering).
export type PatternAnalysisStartResult = {
  runId: string;
  statusUrl: string;
  /** Phase 15.2 — set when the call re-attached to / resumed an existing run. */
  alreadyRunning?: boolean;
  resumed?: boolean;
};

/** QUEUED | RUNNING | SUCCEEDED | PARTIAL | FAILED | CANCELLED | RESUMABLE */
export type PatternAnalysisRun = {
  id: string;
  corpusId: string;
  sourceVersionId: string;
  stagesRequested: string;
  state: string;
  metrics?: Record<string, unknown>;
  summary?: string;
  errorSummary?: string;
  triggeredBy?: string;
  startedAt: string;
  completedAt?: string;
  heartbeatAt?: string;
  cancelRequested?: boolean;
};

/** Named `progress` SSE event from /pattern-analysis/runs/{id}/logs. */
export type PatternAnalysisProgress = {
  done: number;
  total: number;
  failed: number;
  propagated: number;
  etaSeconds?: number | null;
};

export type PatternClusterMember = { subroutineId: string; subroutineName: string; specId?: string };

export type PatternCluster = {
  id: string;
  patternAnalysisRunId: string;
  corpusId: string;
  claimKindSignature: string;
  label: string;
  suggestedArchetypeName: string;
  rationale: string;
  members: PatternClusterMember[];
  memberCount: number;
  createdAt: string;
};

export type PatternClusterListResult = {
  run: PatternAnalysisRun | null;
  clusters: PatternCluster[];
};

// Phase 14.0 — Live archetype authoring.
export type ArchetypeProposal = {
  id: string;
  patternClusterId: string;
  corpusId: string;
  targetStack: string;
  proposedArchetypeId: string;
  displayName: string;
  description: string;
  matches: string[];
  fileCount: number;
  state: string;
  compileErrorCount?: number;
  testCount?: number;
  testFailureCount?: number;
  generatedBy?: string;
  approvedBy?: string;
  rejectedReason?: string;
  createdAt: string;
  verifiedAt?: string;
  decidedAt?: string;
};

export type ArchetypeProposalFile = { path: string; language: string; content: string };

export type ArchetypeProposalDetail = ArchetypeProposal & {
  files: ArchetypeProposalFile[];
  compileLog?: string;
};

// ─── Module assembly: one application from a module's code units ───────────────

export type ModuleAssembly = {
  id: string;
  corpusId: string;
  name: string;
  targetStack: string;
  /** RUNNING, then PASSED (builds and tests pass together), FAILED or ERRORED. */
  state: 'RUNNING' | 'PASSED' | 'FAILED' | 'ERRORED' | string;
  summary: string;
  unitCount: number;
  excludedCount: number;
  fileCount: number;
  compileStatus: string | null;
  testStatus: string | null;
  testsTotal: number;
  testsFailed: number;
  createdBy: string | null;
  createdAt: string;
  completedAt: string | null;
  downloadUrl: string | null;
  report: Record<string, unknown> | null;
  /** Acceptance tests from the requirements pack (java-spring): status, counts and each requirement's result. */
  acceptance?: ({ status: string; summary: string } & Record<string, unknown>) | null;
};

export type StartAssemblyBody = {
  pathPrefix?: string;
  waveId?: string;
  unitIds?: string[];
  targetStack?: string;
  requireTests?: boolean;
  name?: string;
  /** java-spring: also write (model calls) and run the acceptance tests from the requirements pack (default false). */
  acceptanceTests?: boolean;
};

export const assemblyApi = {
  start: (corpusId: string, body: StartAssemblyBody) =>
    apiFetch<{ assemblyId: string; runId: string; statusUrl: string; assembly: ModuleAssembly }>(
      `/api/v1/corpora/${corpusId}/assemblies`,
      { method: 'POST', body: JSON.stringify(body) },
    ),
  list: (corpusId: string) => apiFetch<{ data: ModuleAssembly[] }>(`/api/v1/corpora/${corpusId}/assemblies`),
  get: (id: string) => apiFetch<ModuleAssembly>(`/api/v1/assemblies/${id}`),
  /** The assembled project as a zip (a link the browser opens; wrap with withToken). */
  packageUrl: (id: string) => `${API_BASE}/api/v1/assemblies/${id}/package.zip`,
};