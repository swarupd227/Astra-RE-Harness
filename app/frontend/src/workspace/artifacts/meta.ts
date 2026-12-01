/**
 * Per-kind metadata for artifact cards: icon, human label, and the
 * "Open full view" route (contract §3, Increment 2 additions).
 */
import {
  BarChart3,
  BookOpen,
  Boxes,
  Braces,
  ClipboardList,
  FileCheck2,
  FileText,
  FolderTree,
  Gauge,
  Kanban,
  LayoutGrid,
  ListChecks,
  ListTree,
  Package,
  Route,
  ScrollText,
  ShieldCheck,
  Waves,
  Workflow,
  type LucideIcon,
} from 'lucide-react';
import type { Artifact } from '@/lib/conversations';
import { str } from '../format';

type KindMeta = { label: string; icon: LucideIcon };

const KINDS: Record<string, KindMeta> = {
  funnel: { label: 'Programme funnel', icon: BarChart3 },
  runProgress: { label: 'Run', icon: Gauge },
  routineList: { label: 'Code units', icon: ListTree },
  clusterGrid: { label: 'Pattern clusters', icon: LayoutGrid },
  specSummary: { label: 'Spec', icon: FileCheck2 },
  programmeList: { label: 'Programmes', icon: Boxes },
  routine: { label: 'Code unit', icon: Braces },
  gateResults: { label: 'Validation gates', icon: ShieldCheck },
  scaffoldTree: { label: 'Generated code', icon: FolderTree },
  text: { label: 'Note', icon: FileText },
  assessment: { label: 'Assessment', icon: ClipboardList },
  planWaves: { label: 'Migration plan', icon: Waves },
  flowBoard: { label: 'Flow board', icon: Kanban },
  docSection: { label: 'Documentation', icon: BookOpen },
  workRun: { label: 'Agent run', icon: Workflow },
  reviewQueue: { label: 'Review queue', icon: ListChecks },
  assembly: { label: 'Assembled application', icon: Package },
  qualityReport: { label: 'Quality report', icon: ShieldCheck },
  qualityRollup: { label: 'Quality report', icon: ShieldCheck },
  qualityTriage: { label: 'Quality findings explained', icon: ShieldCheck },
  workflow: { label: 'Project workflow', icon: Route },
  closingReport: { label: 'Closing report', icon: ScrollText },
};

export function artifactKindLabel(kind: string): string {
  return KINDS[kind]?.label ?? kind;
}

export function artifactIcon(kind: string): LucideIcon {
  return KINDS[kind]?.icon ?? FileText;
}

/** A short, human title for the card header, derived from props. */
export function artifactTitle(artifact: Artifact): string {
  const p = artifact.props ?? {};
  switch (artifact.kind) {
    case 'funnel':
      return str(p.corpusName, artifactKindLabel(artifact.kind));
    case 'runProgress':
      return str(p.label, 'Run');
    case 'routineList': {
      const q = str(p.query);
      return q ? `Code units matching “${q}”` : 'Code units';
    }
    case 'clusterGrid':
      return 'Pattern clusters';
    case 'specSummary':
      return str(p.routineName) ? `Spec · ${str(p.routineName)}` : 'Spec';
    case 'programmeList':
      return 'Programmes';
    case 'routine':
      return str(p.name, 'Code unit');
    case 'gateResults':
      return str(p.routineName) ? `Gates · ${str(p.routineName)}` : 'Validation gates';
    case 'scaffoldTree':
      return str(p.routineName) ? `Generated · ${str(p.routineName)}` : 'Generated code';
    case 'text':
      return str(p.title, 'Note');
    case 'assessment':
      return str(p.corpusName) ? `Assessment · ${str(p.corpusName)}` : 'Assessment';
    case 'planWaves':
      return str(p.strategyName) ? `Migration plan · ${str(p.strategyName)}` : 'Migration plan';
    case 'flowBoard':
      return str(p.corpusName) ? `Flow board · ${str(p.corpusName)}` : 'Flow board';
    case 'docSection':
      return str(p.title, 'Documentation');
    case 'workRun':
      return str(p.label, 'Agent run');
    case 'reviewQueue':
      return 'Review queue';
    case 'assembly':
      return str(p.name, 'Assembled application');
    case 'qualityReport': {
      const r = str((p.subject as Record<string, unknown> | undefined)?.routine);
      return r ? `Quality report · ${r}` : 'Quality report';
    }
    case 'qualityRollup':
      return str(p.programme) ? `Quality report · ${str(p.programme)}` : 'Quality report';
    case 'qualityTriage':
      return str(p.routine) ? `Quality findings explained · ${str(p.routine)}` : 'Quality findings explained';
    case 'workflow':
      return str(p.corpusName) ? `Workflow · ${str(p.corpusName)}` : 'Project workflow';
    case 'closingReport':
      return str(p.project) ? `Closing report · ${str(p.project)}` : 'Closing report';
    default:
      return artifact.kind;
  }
}

/** "Open full view" target per contract §3 (+ Increment 2). Null when there is none. */
export function artifactLink(artifact: Artifact): { label: string; href: string } | null {
  const p = artifact.props ?? {};
  const ref = artifact.refId;
  switch (artifact.kind) {
    case 'funnel':
      return ref ? { label: 'Open project', href: `/projects/${ref}` } : null;
    case 'routine':
      return ref ? { label: 'Open code unit', href: `/subroutines/${ref}` } : null;
    case 'specSummary': {
      const sid = str(p.subroutineId);
      return sid ? { label: 'Open spec review', href: `/subroutines/${sid}/review` } : null;
    }
    case 'clusterGrid':
      return ref ? { label: 'Open pattern analysis', href: `/projects/${ref}/pattern-analysis` } : null;
    case 'gateResults':
    case 'qualityReport':
      return ref ? { label: 'Open validation report', href: `/scaffolds/${ref}/validation` } : null;
    case 'qualityTriage': {
      const sid = str(p.scaffoldId);
      return sid ? { label: 'Open validation report', href: `/scaffolds/${sid}/validation` } : null;
    }
    case 'scaffoldTree':
      return ref ? { label: 'Open scaffold', href: `/scaffolds/${ref}` } : null;
    case 'runProgress': {
      const kind = str(p.kind);
      const corpusId = str(p.corpusId);
      if (kind === 'pattern-analysis' && corpusId) {
        return { label: 'Open pattern analysis', href: `/projects/${corpusId}/pattern-analysis` };
      }
      if (kind === 'assessment' && corpusId) {
        return { label: 'Open assessment', href: `/projects/${corpusId}/assessment` };
      }
      return null;
    }
    case 'assessment': {
      const href = str(p.href) || (ref ? `/projects/${ref}/assessment` : '');
      return href ? { label: 'Open assessment', href } : null;
    }
    case 'planWaves': {
      const corpusId = str(p.corpusId);
      return corpusId ? { label: 'Open migration plan', href: `/corpora/${corpusId}/migration-plan` } : null;
    }
    case 'flowBoard': {
      const corpusId = str(p.corpusId) || (ref ?? '');
      return corpusId ? { label: 'Open flow board', href: `/corpora/${corpusId}/board` } : null;
    }
    case 'docSection': {
      const href = str(p.href) || (str(p.corpusId) ? `/projects/${str(p.corpusId)}/docs` : '');
      return href ? { label: 'Open documentation', href } : null;
    }
    case 'workflow':
    case 'closingReport':
      return ref ? { label: 'Open project', href: `/projects/${ref}` } : null;
    default:
      return null;
  }
}
