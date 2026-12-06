import { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { qty } from '../shared';
import { StatusBadge } from './status';
import type { GenealogyEdge, GenealogyGraph, GenealogyNode } from '../execution/genealogyApi';

/** A batch the graph reaches from its parent, and the recorded allocation that links them. */
interface Child { edge: GenealogyEdge; node: GenealogyNode }

const traceTo = (n: GenealogyNode) => `/ppc/batch-trace?batch=${encodeURIComponent(n.batchNo)}&item=${encodeURIComponent(n.itemCode)}`;

/**
 * Interactive genealogy tree. A batch is expanded once; where the same batch is reached by another path it is shown as a reference ("shown above")
 * instead of repeating its subtree, so a batch never appears twice with children. Loops cannot occur (the server refuses them) but are guarded here as well.
 */
export default function GenealogyTree({ graph }: { graph: GenealogyGraph }) {
  const nodes = useMemo(() => new Map(graph.nodes.map((n) => [n.key, n])), [graph]);
  const children = useMemo(() => {
    const map = new Map<string, Child[]>();
    for (const e of graph.edges) {
      const parent = graph.direction === 'Forward' ? e.from : e.to;
      const child = graph.direction === 'Forward' ? e.to : e.from;
      const node = nodes.get(child);
      if (!node) continue;
      map.set(parent, [...(map.get(parent) ?? []), { edge: e, node }]);
    }
    return map;
  }, [graph, nodes]);
  const root = nodes.get(graph.rootKey);
  const [collapsed, setCollapsed] = useState<Set<string>>(new Set());
  if (!root) return <p className="text-sm text-ink-tertiary">Nothing to show.</p>;
  const shown = new Set<string>();
  const toggle = (k: string) => setCollapsed((s) => { const n = new Set(s); if (n.has(k)) n.delete(k); else n.add(k); return n; });

  const render = (n: GenealogyNode, edge: GenealogyEdge | null, path: string[]): React.ReactNode => {
    const kids = children.get(n.key) ?? [];
    const seen = shown.has(n.key) || path.includes(n.key);
    shown.add(n.key);
    const open = !collapsed.has(n.key);
    return (
      <li key={`${n.key}-${edge?.id ?? 'root'}`} data-node={n.batchNo} data-quality={n.quality} className="py-0.5">
        <div className={`flex flex-wrap items-center gap-2 rounded px-2 py-1 ${n.root ? 'bg-brand-50' : ''}`}>
          {kids.length > 0 && !seen
            ? <button type="button" className="btn-ghost !px-1 !py-0 text-xs" aria-expanded={open} aria-label={`${open ? 'Collapse' : 'Expand'} ${n.batchNo}`} onClick={() => toggle(n.key)}>{open ? '▾' : '▸'}</button>
            : <span className="w-5" />}
          <Link className="font-medium text-brand-600 hover:underline" to={traceTo(n)}>{n.batchNo}</Link>
          <span className="text-sm text-ink-secondary">{n.itemCode}{n.itemName ? ` · ${n.itemName}` : ''}</span>
          {n.quality !== 'NotInspected' && <StatusBadge status={n.quality} />}
          {edge && (
            <span className="text-xs text-ink-tertiary tabular-nums" data-edge={edge.id}>
              {qty.format(edge.quantity)}{edge.uom ? ` ${edge.uom}` : ''} ·{' '}
              <Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${edge.workOrderId}`}>{edge.workOrderNumber}</Link>
              {edge.jobCardId && <> · <Link className="text-brand-600 hover:underline" to={`/ppc/job-cards/${edge.jobCardId}`}>{edge.jobCardNumber}</Link></>}
              {edge.receiptNumber && <> · {edge.receiptNumber}</>}{edge.reworkNumber && <> · {edge.reworkNumber} (rework)</>}
            </span>
          )}
          {seen && kids.length > 0 && <span className="badge-neutral" data-ref="shown-above">shown above</span>}
          {n.hasMore && <span className="badge-warning" title="The trace was cut here. Open this batch to continue.">more…</span>}
        </div>
        {!seen && open && kids.length > 0 && <ul className="ml-5 border-l border-border pl-2">{kids.map((c) => render(c.node, c.edge, [...path, n.key]))}</ul>}
      </li>
    );
  };

  return (
    <div data-tree={graph.direction}>
      <ul role="tree" aria-label={`${graph.direction} genealogy of ${root.batchNo}`}>{render(root, null, [])}</ul>
      {graph.edges.some((e) => e.reversed) && <p className="text-xs text-ink-tertiary mt-1">Reversed allocations are not drawn; see the movement register and the batch origin of each receipt for the history.</p>}
    </div>
  );
}
