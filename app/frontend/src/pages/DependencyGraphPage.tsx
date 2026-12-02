import { useEffect, useMemo, useRef, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import cytoscape from 'cytoscape';
// @ts-expect-error — no bundled types for cytoscape-fcose
import fcose from 'cytoscape-fcose';
import { ZoomIn, ZoomOut, Maximize2, X } from 'lucide-react';
import { api } from '@/lib/api';
import { CardBody, Card } from '@/components/Card';
import { ErrorBlock } from '@/components/ErrorBlock';
import { PageHero } from '@/components/PageHero';
import { Skeleton } from '@/components/Skeleton';
import { StateBadge } from '@/components/StateBadge';
import { EmptyState } from '@/components/EmptyState';
import { AwaitingDataIllustration } from '@/illustrations/AwaitingData';
import { chartTheme } from '@/theme/charts';
import { themeHex, useTheme } from '@/theme';

cytoscape.use(fcose);

/**
 * Phase 8.0.a — Interactive dependency graph for a corpus.
 *
 * Powered by Cytoscape with the fcose (Fast Compound Spring Embedder)
 * layout — the same engine ACE uses for its ontology graph. Click any
 * routine to highlight its full upstream + downstream neighbourhood
 * (orange edges, focused-node halo, everything else fades). Double-click
 * to drill into the routine.
 */
export function DependencyGraphPage() {
  const params = useParams<{ id: string }>();
  const corpusId = params.id!;
  const navigate = useNavigate();
  // State, not a ref: the container appears only once the loading skeleton is gone, which can be after
  // the graph itself has arrived, and the drawing effect has to run again when it does.
  const [container, setContainer] = useState<HTMLDivElement | null>(null);
  const cyRef = useRef<cytoscape.Core | null>(null);
  const lastTapRef = useRef<{ id: string; t: number } | null>(null);

  const [hideSharedStorage, setHideSharedStorage] = useState(true);
  const [selected, setSelected] = useState<string | null>(null);
  // Every canvas colour comes from the theme table; the effect below re-runs
  // on toggle so the graph repaints for the new palette.
  const { theme } = useTheme();
  const ct = useMemo(() => chartTheme(theme), [theme]);
  const stateDot = useMemo<Record<string, string>>(() => ({
    PARSED:     ct.state.parsed,
    DRAFT:      ct.state.draft,
    IN_REVIEW:  ct.state.draft,
    SIGNED:     ct.state.signed,
    SCAFFOLDED: ct.state.scaffolded,
    COMMITTED:  ct.state.committed,
  }), [ct]);

  const graph = useQuery({
    queryKey: ['dependency-graph', corpusId],
    queryFn: () => api.getDependencyGraph(corpusId),
    staleTime: 5 * 60_000,
  });

  const corpus = useQuery({
    queryKey: ['corpus', corpusId],
    queryFn: () => api.getCorpus(corpusId),
  });

  const plan = useQuery({
    queryKey: ['migration-plan', corpusId],
    queryFn: () => api.getCurrentMigrationPlan(corpusId).catch(() => null),
    retry: false,
  });

  const waveByRoutine = useMemo(() => {
    const m = new Map<string, number>();
    if (!plan.data) return m;
    for (const w of plan.data.waves) {
      for (const r of w.routines) m.set(r.id, w.waveNumber);
    }
    return m;
  }, [plan.data]);

  const nodeById = useMemo(() => {
    const m = new Map<string, { name: string; state: string; calleeCount: number; callerCount: number }>();
    if (!graph.data) return m;
    for (const n of graph.data.nodes) m.set(n.id, n);
    return m;
  }, [graph.data]);

  // Build Cytoscape elements + style + layout. Runs once per (graph,
  // wave-plan, hideSharedStorage) change. We tear down the previous
  // Cytoscape instance on cleanup so React doesn't double-mount.
  useEffect(() => {
    if (!graph.data || !container) return;
    const visibleEdges = graph.data.edges.filter(
      (e) => !(hideSharedStorage && e.type === 'shared-storage'),
    );
    // A routine no plan has put in a wave yet is drawn in readable secondary ink, not the border colour (which all but
    // vanished on the dark canvas and made a project without a plan look like a blank page).
    const unplanned = themeHex('ink-secondary', theme);
    const elements: cytoscape.ElementDefinition[] = [
      ...graph.data.nodes.map((n) => {
        const wave = waveByRoutine.get(n.id);
        const accent = wave !== undefined ? ct.wave[Math.min(5, wave) as 1 | 2 | 3 | 4 | 5] : unplanned;
        return {
          data: {
            id: n.id,
            label: n.name,
            wave: wave ?? null,
            state: n.state,
            accent,
            statedot: stateDot[n.state] ?? ct.neutral,
          },
        };
      }),
      ...visibleEdges.map((e, i) => ({
        data: {
          id: `e${i}`,
          source: e.from,
          target: e.to,
          rel: e.type === 'shared-storage' ? 'COMMON' : 'call',
          shared: e.type === 'shared-storage' ? 1 : 0,
        },
      })),
    ];

    const ink = themeHex('ink-primary', theme);
    const edge = themeHex('line-strong', theme);
    const cy = cytoscape({
      container,
      elements,
      style: [
        {
          selector: 'node',
          style: {
            'background-color': 'data(accent)',
            'background-opacity': 0.28,
            'border-color': 'data(accent)',
            'border-width': 2,
            'border-opacity': 1,
            label: 'data(label)',
            'font-size': 12,
            color: ink,
            'font-weight': 600,
            'text-valign': 'bottom',
            'text-halign': 'center',
            'text-margin-y': 4,
            width: 32,
            height: 32,
            shape: 'ellipse',
          } as cytoscape.Css.Node,
        },
        // Coloured ring around each node keyed to wave (already on
        // border-color above). Add a small inner glyph showing the
        // wave number when assigned.
        {
          selector: 'node[wave]',
          style: {
            'font-size': 13,
            color: 'data(accent)',
            'font-weight': 800,
            // Replace the routine name in the centre with the wave
            // number — the routine name still shows below the node.
            'text-margin-y': 4,
          } as cytoscape.Css.Node,
        },
        {
          selector: 'edge',
          style: {
            width: 1.4,
            'line-color': edge,
            'curve-style': 'bezier',
            'target-arrow-shape': 'triangle',
            'target-arrow-color': edge,
            'arrow-scale': 0.9,
          } as cytoscape.Css.Edge,
        },
        {
          selector: 'edge[shared = 1]',
          style: {
            'line-style': 'dashed',
            'line-dash-pattern': [4, 4],
          } as cytoscape.Css.Edge,
        },
        // Dimmed-out class for everything outside the focused subtree.
        {
          selector: '.faded',
          style: { opacity: 0.12 } as cytoscape.Css.Node,
        },
        // Highlighted-edge class — volt (the agent-working / focus accent).
        {
          selector: 'edge.hl',
          style: {
            'line-color': ct.volt,
            'target-arrow-color': ct.volt,
            width: 2.6,
            opacity: 1,
          } as cytoscape.Css.Edge,
        },
        // Highlighted-node class — kept fully opaque so the focused
        // subtree pops against the dimmed background.
        {
          selector: 'node.hl',
          style: {
            'border-width': 3,
            'border-color': ct.volt,
            opacity: 1,
          } as cytoscape.Css.Node,
        },
        // Selected node — bigger, volt-bordered.
        {
          selector: 'node:selected',
          style: {
            'border-width': 4,
            'border-color': ct.volt,
            'background-color': ct.volt,
            'background-opacity': 0.22,
            width: 42,
            height: 42,
          } as cytoscape.Css.Node,
        },
      ],
      layout: {
        name: 'fcose',
        animate: true,
        animationDuration: 600,
        randomize: true,
        // Small corpora (few edges, many disconnected nodes) pack into a
        // tight grid where the long routine labels overlap — spread them
        // much wider. Disconnected (degree-0) nodes are placed by fcose's
        // tiling pass, so the tiling padding is what actually separates
        // them, not repulsion. Large graphs keep the denser defaults.
        idealEdgeLength: graph.data.nodes.length <= 30 ? 190 : 95,
        nodeRepulsion: graph.data.nodes.length <= 30 ? 50000 : 7000,
        padding: 24,
        nodeSeparation: graph.data.nodes.length <= 30 ? 240 : 80,
        tilingPaddingVertical: graph.data.nodes.length <= 30 ? 90 : 10,
        tilingPaddingHorizontal: graph.data.nodes.length <= 30 ? 130 : 10,
      } as cytoscape.LayoutOptions,
      wheelSensitivity: 0.25,
      minZoom: 0.25,
      maxZoom: 3,
    });
    cyRef.current = cy;

    // Open with the whole graph in view: fit once the layout settles, and again whenever the canvas changes size
    // (it can mount while its pane is still being laid out, which left the graph off-canvas — a blank box).
    cy.one('layoutstop', () => {
      cy.resize();
      cy.fit(undefined, 32);
    });
    const ro =
      typeof ResizeObserver !== 'undefined'
        ? new ResizeObserver(() => {
            cy.resize();
            if (!cy.elements('.faded').length) cy.fit(undefined, 32);
          })
        : null;
    ro?.observe(container);

    // Single-tap on node: focus its neighbourhood.
    // Double-tap on the same node: drill into the routine page.
    cy.on('tap', 'node', (evt) => {
      const id = evt.target.id();
      const now = Date.now();
      const last = lastTapRef.current;
      if (last && last.id === id && now - last.t < 340) {
        lastTapRef.current = null;
        navigate(`/subroutines/${id}`);
        return;
      }
      lastTapRef.current = { id, t: now };
      setSelected(id);
      // Compute the WHOLE neighbourhood (any-hop predecessors +
      // any-hop successors). Cytoscape's `closedNeighborhood` only
      // walks 1 hop — we need the full transitive closure to match
      // the "blast radius" semantics in the sidebar.
      cy.elements().addClass('faded').removeClass('hl');
      const node = evt.target as cytoscape.NodeSingular;
      const upstream = node.predecessors();
      const downstream = node.successors();
      const subtree = node.union(upstream).union(downstream);
      subtree.removeClass('faded').addClass('hl');
    });

    // Background tap = clear.
    cy.on('tap', (evt) => {
      if (evt.target === cy) {
        setSelected(null);
        cy.elements().removeClass('faded hl');
      }
    });

    return () => {
      ro?.disconnect();
      cy.destroy();
      cyRef.current = null;
    };
  }, [container, graph.data, waveByRoutine, hideSharedStorage, navigate, theme, ct, stateDot]);

  const focused = selected ? nodeById.get(selected) : null;

  if (graph.isPending || corpus.isPending) {
    return (
      <div className="mx-auto max-w-[1700px] space-y-3 p-6">
        <Skeleton className="h-8 w-72" />
        <Skeleton className="h-[600px]" />
      </div>
    );
  }
  if (graph.isError || !graph.data) {
    return (
      <div className="mx-auto max-w-[1700px] p-6">
        <ErrorBlock title="Could not load dependency graph" message={String(graph.error)} />
      </div>
    );
  }

  const g = graph.data;

  if (g.nodes.length === 0) {
    return (
      <div className="mx-auto max-w-[1700px] space-y-4 p-4 lg:p-6 fadeup">
        <PageHero
          tone="violet"
          eyebrow={corpus.data?.name ?? corpusId}
          title="Dependency graph"
          lead="Parser-extracted call graph + shared-storage references."
        />
        <Card>
          <CardBody>
            <EmptyState
              illustration={<AwaitingDataIllustration size={140} />}
              title="No call graph yet"
              description="No dependencies found between code units in this project. Parsing may still be in progress."
            />
          </CardBody>
        </Card>
      </div>
    );
  }

  return (
    <div
      className="mx-auto max-w-[1700px] space-y-4 p-4 lg:p-6 fadeup"
      data-testid="dependency-graph-page"
    >
      <PageHero
        tone="violet"
        eyebrow={corpus.data?.name ?? corpusId}
        title="Dependency graph"
        lead="Which code units call which, coloured by migration wave."
      />

      <div className="grid grid-cols-1 gap-4 lg:grid-cols-[1fr_280px]">
        <Card className="overflow-hidden">
          <CardBody className="p-0">
            <div className="relative bg-sunken" style={{ height: 640 }}>
              <div ref={setContainer} className="absolute inset-0" data-testid="dep-graph-canvas" />
              {/* Floating control cluster — top-right. */}
              <div className="absolute right-3 top-3 flex flex-col gap-1 rounded-lg border border-line-subtle bg-raised/95 p-1 shadow-card">
                <button
                  type="button"
                  onClick={() => cyRef.current?.zoom(cyRef.current.zoom() * 1.25)}
                  className="flex h-7 w-7 items-center justify-center rounded-md text-ink-secondary hover:bg-sunken"
                  title="Zoom in"
                >
                  <ZoomIn size={14} />
                </button>
                <button
                  type="button"
                  onClick={() => cyRef.current?.zoom(cyRef.current.zoom() * 0.8)}
                  className="flex h-7 w-7 items-center justify-center rounded-md text-ink-secondary hover:bg-sunken"
                  title="Zoom out"
                >
                  <ZoomOut size={14} />
                </button>
                <button
                  type="button"
                  onClick={() => cyRef.current?.fit(undefined, 32)}
                  className="flex h-7 w-7 items-center justify-center rounded-md text-ink-secondary hover:bg-sunken"
                  title="Fit to view"
                >
                  <Maximize2 size={14} />
                </button>
              </div>
              {/* Floating wave + state legend — bottom-left. */}
              <div className="pointer-events-none absolute bottom-3 left-3 rounded-lg border border-line-subtle bg-raised/95 p-2.5 shadow-card">
                <p className="label mb-1.5">Wave</p>
                <div className="space-y-1">
                  {[1, 2, 3, 4, 5].filter((w) => w <= Math.max(1, ...[...waveByRoutine.values()])).map((w) => (
                    <div key={w} className="flex items-center gap-2">
                      <span
                        className="inline-block h-2.5 w-2.5 rounded-full"
                        style={{ background: ct.wave[w as 1 | 2 | 3 | 4 | 5] }}
                      />
                      <span className="font-mono text-[10px] text-ink-secondary">{w}</span>
                    </div>
                  ))}
                </div>
              </div>
              {selected && (
                <button
                  type="button"
                  onClick={() => {
                    setSelected(null);
                    cyRef.current?.elements().removeClass('faded hl');
                  }}
                  className="pointer-events-auto absolute bottom-3 right-3 inline-flex items-center gap-1.5 rounded-full bg-raised/95 px-2.5 py-1 text-[11px] font-semibold text-ink-secondary shadow-card hover:text-ink-primary"
                >
                  <X size={12} /> Clear focus
                </button>
              )}
            </div>
            <div className="flex flex-wrap items-center justify-between gap-3 border-t border-line-subtle bg-sunken px-3 py-2 font-mono text-[11px] text-ink-tertiary">
              <span>
                {focused
                  ? <>Focused on <span className="font-semibold text-ink-primary">{focused.name}</span> · click background to clear · double-click to drill in</>
                  : <>Drag to pan · scroll to zoom · click a code unit to focus its path · double-click to drill in</>
                }
              </span>
            </div>
          </CardBody>
        </Card>

        <aside className="space-y-3">
          <div className="card p-4">
            <p className="label mb-2">In this graph</p>
            <ul className="space-y-1.5 text-caption text-ink-secondary" data-testid="dep-graph-stats">
              <li>
                <strong className="text-ink-primary">{g.stats.nodeCount}</strong> code units,{' '}
                <strong className="text-ink-primary">{g.stats.callEdgeCount}</strong> calls between them
              </li>
              <li>
                {g.stats.rootCount} entry point{g.stats.rootCount === 1 ? '' : 's'} (nothing calls them) ·{' '}
                {g.stats.leafCount} call nothing else
              </li>
              <li className={g.stats.sccCount > 0 ? 'text-status-warn' : undefined}>
                {g.stats.sccCount === 0 ? 'No call cycles' : `${g.stats.sccCount} call cycle${g.stats.sccCount === 1 ? '' : 's'} — these migrate together`}
              </li>
              {g.stats.externalCalleeCount > 0 && (
                <li>{g.stats.externalCalleeCount} call{g.stats.externalCalleeCount === 1 ? '' : 's'} to outside code (listed below)</li>
              )}
              <li>
                <span title="Code units that share state: COMMON blocks in Fortran, worksheet cells in a workbook, globals or class fields elsewhere">
                  {g.stats.sharedStorageEdgeCount} shared-state link{g.stats.sharedStorageEdgeCount === 1 ? '' : 's'}
                </span>{' '}·{' '}
                {g.moduleGraph.stats.moduleCount} module{g.moduleGraph.stats.moduleCount === 1 ? '' : 's'}
                {g.moduleGraph.stats.cyclicGroupCount > 0 ? ` · ${g.moduleGraph.stats.cyclicGroupCount} module cycle(s)` : ''}
              </li>
            </ul>
          </div>

          {g.moduleGraph.cycles.length > 0 && (
            <div className="card p-4" data-testid="module-cycles">
              <p className="label mb-2">Module cycles</p>
              <ul className="space-y-2 font-mono text-[11px] text-ink-secondary">
                {g.moduleGraph.cycles.map((c) => (
                  <li key={c.id}>
                    <span className="font-semibold text-ink-primary">{c.id}</span>
                    <span className="text-ink-tertiary"> · {c.members.length} modules</span>
                    <ul className="mt-1 space-y-0.5 pl-3">
                      {c.members.map((m) => (
                        <li key={m} className="truncate" title={m}>{m}</li>
                      ))}
                    </ul>
                  </li>
                ))}
              </ul>
              <p className="mt-2 text-[11px] text-ink-tertiary">
                Modules in a cycle call each other both ways — they must be modernized together as one slice.
              </p>
            </div>
          )}

          <div className="card p-4">
            <p className="label mb-2">Filters</p>
            <label className="flex items-center gap-2 text-[12px] text-ink-secondary">
              <input
                type="checkbox"
                checked={hideSharedStorage}
                onChange={(e) => setHideSharedStorage(e.target.checked)}
                className="rounded border-line accent-volt"
              />
              Hide shared-state links
            </label>
          </div>

          {focused && (
            <div className="card p-4">
              <p className="label mb-2">Focused code unit</p>
              <p className="font-mono text-[13px] font-semibold text-ink-primary">{focused.name}</p>
              <div className="mt-2 flex items-center gap-2">
                <StateBadge state={focused.state} />
                {selected && waveByRoutine.has(selected) && (
                  <span className="pill bg-status-info/10 text-status-info ring-1 ring-status-info/25">
                    wave {waveByRoutine.get(selected)}
                  </span>
                )}
              </div>
              <ul className="mt-2 space-y-1 font-mono text-[11px] text-ink-tertiary">
                <li>callees: {focused.calleeCount}</li>
                <li>callers: {focused.callerCount}</li>
              </ul>
              <Link
                to={`/subroutines/${selected}`}
                className="mt-2 inline-block text-[12px] font-semibold text-volt-ink hover:underline hover:underline"
              >
                Open code unit →
              </Link>
            </div>
          )}

          {g.externalCallees.length > 0 && (
            <div className="card p-4">
              <p className="label mb-2">External callees ({g.externalCallees.length})</p>
              <p className="mb-2 text-[12px] text-ink-secondary">
                Names called by code units in this project but not resolved here. Typically system / OS / library calls.
              </p>
              <ul className="space-y-0.5 font-mono text-[11px] text-ink-secondary">
                {g.externalCallees.slice(0, 16).map((n) => <li key={n}>{n}</li>)}
                {g.externalCallees.length > 16 && (
                  <li className="opacity-60">…and {g.externalCallees.length - 16} more</li>
                )}
              </ul>
            </div>
          )}

          <div className="card p-4">
            <Link
              to={`/corpora/${corpusId}`}
              className="text-[12px] font-semibold text-volt-ink hover:underline hover:underline"
            >
              ← Back to project
            </Link>
          </div>
        </aside>
      </div>
    </div>
  );
}

// Wave + state colours come from `chartTheme()` (src/theme/charts.ts) so the
// canvas follows the theme toggle like every Tailwind-styled element does.
