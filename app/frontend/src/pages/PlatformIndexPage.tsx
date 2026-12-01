import { AdminOnlyNote } from '@/components/AdminOnlyNote';
import { Link } from 'react-router-dom';
import {
  ArrowRight,
  BarChart3,
  FileText,
  Gauge,
  GitMerge,
  KeyRound,
  Languages,
  ShieldCheck,
  SlidersHorizontal,
  Users,
} from 'lucide-react';
import { useQuery } from '@tanstack/react-query';
import { api } from '@/lib/api';
import { Card, CardBody, CardHeader } from '@/components/Card';
import { Badge } from '@/components/Badge';

/**
 * Platform index — value-add #2/3/4/5/6/8 entry point.
 *
 * The /platform/* sub-pages each surface one Nous-shipped asset that
 * production deployments care about: tuned prompts, multi-language
 * schemas, validation policy, signature health, role assignments. The
 * index gives an Admin a single map of what's configurable.
 *
 * Visible only to the Admin persona; non-admin personas don't see the
 * nav entry that links here.
 */

type Tile = {
  to: string;
  title: string;
  description: string;
  icon: typeof FileText;
  status: 'live' | 'coming';
  comingIn?: string;
};

const tiles: Tile[] = [
  {
    to: '/platform/prompts',
    title: 'Prompt Catalog',
    description:
      'Versioned prompt library per source language and target stack — view frontmatter, system + user templates.',
    icon: FileText,
    status: 'live',
  },
  {
    to: '/platform/languages',
    title: 'Languages',
    description:
      'Supported source languages and the typed claim schema each one uses.',
    icon: Languages,
    status: 'live',
  },
  {
    to: '/platform/validation',
    title: 'Validation Policy',
    description:
      'Independent gates (build, test pack, quality, equivalence), coverage thresholds, retry/flake policy, commit-blocking guarantee.',
    icon: SlidersHorizontal,
    status: 'live',
  },
  {
    to: '/platform/signatures',
    title: 'Signature Health',
    description:
      'Cross-project health board: every signed code unit, green if source unchanged since signing, drift-aged if a newer ingest exists.',
    icon: ShieldCheck,
    status: 'live',
  },
  {
    to: '/platform/roles',
    title: 'Roles & Permissions',
    description:
      'Who-can-do-what matrix across the Engineer, SME, Observer, and Admin personas — grouped by Pipeline / Review / Audit / Platform.',
    icon: Users,
    status: 'live',
  },
  {
    to: '/platform/tokens',
    title: 'Automation tokens',
    description:
      'Tokens an Admin issues so scripts and agents can call the platform without a password: chosen roles (never Admin), an expiry, revocable, last use shown.',
    icon: KeyRound,
    status: 'live',
  },
  {
    to: '/platform/golden-dataset',
    title: 'Golden Dataset',
    description:
      'Curated code samples paired with the claims each analysis should produce. Scores regressions on every prompt change.',
    icon: Gauge,
    status: 'live',
  },
  {
    to: '/platform/harmonisation',
    title: 'Harmonisation',
    description:
      'Cross-unit consistency pass. Sends every signed spec to the LLM in one call; surfaces inconsistent claims, COMMON-layout drift, terminology drift, missing invariants.',
    icon: GitMerge,
    status: 'live',
  },
  {
    to: '/platform/portfolio',
    title: 'Portfolio Dashboard',
    description:
      'Cross-corpus program-manager view: code unit counts, signature progress, LLM spend, recent activity. Aggregates every corpus, plan, and audit event in one place.',
    icon: BarChart3,
    status: 'live',
  },
];

export function PlatformIndexPage() {
  const whoami = useQuery({ queryKey: ['whoami'], queryFn: api.whoami });
  if (whoami.isPending) return null;
  if (whoami.data?.persona !== 'admin') {
    return (
      <AdminOnlyNote
        what="Platform overview is where an Admin configures prompts, languages, validation policy, roles and the model provider."
        instead={{ to: '/system', label: 'See System health instead' }}
      />
    );
  }

  return (
    <div className="mx-auto max-w-[1200px] space-y-6 p-4 lg:p-6 fadeup" data-testid="platform-index-page">
      <header>
        <p className="label">
          Platform configuration
        </p>
        <h1 className="mt-1 text-h-lg font-semibold tracking-tight text-ink-primary">Platform</h1>
        <p className="mt-2 max-w-2xl text-body text-ink-secondary">
          Every Nous-shipped asset that makes this deployment audit-grade —
          tuned prompts, multi-language schemas, validation gates, signature
          drift, role assignments — is configured from here.
        </p>
      </header>

      <div className="grid grid-cols-1 gap-4 md:grid-cols-2 lg:grid-cols-3">
        {tiles.map((t) => (
          <TileCard key={t.to} tile={t} />
        ))}
      </div>
    </div>
  );
}

function TileCard({ tile }: { tile: Tile }) {
  const Icon = tile.icon;
  const isLive = tile.status === 'live';
  return (
    <Card className="h-full" data-testid={`platform-tile-${slug(tile.title)}`}>
      <CardHeader
        title={
          <span className="inline-flex items-center gap-2">
            <span className="flex h-8 w-8 items-center justify-center rounded-md bg-volt/10 text-volt-ink">
              <Icon className="h-4 w-4" aria-hidden="true" />
            </span>
            {tile.title}
          </span>
        }
        action={
          isLive ? (
            <Badge tone="success">Live</Badge>
          ) : (
            <Badge tone="neutral">Phase {tile.comingIn}</Badge>
          )
        }
      />
      <CardBody className="space-y-3">
        <p className="text-body text-ink-secondary">{tile.description}</p>
        {isLive ? (
          <Link
            to={tile.to}
            className="inline-flex items-center gap-1 text-caption font-medium text-volt-ink hover:underline"
          >
            Open <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
          </Link>
        ) : (
          <span className="inline-flex items-center gap-1 font-mono text-caption text-ink-tertiary">
            Coming in Phase {tile.comingIn}
          </span>
        )}
      </CardBody>
    </Card>
  );
}

function slug(s: string): string {
  return s.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/(^-|-$)/g, '');
}
