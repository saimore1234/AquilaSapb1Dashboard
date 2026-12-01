import { useState } from 'react';
import { ChevronDown, ChevronRight } from 'lucide-react';
import type { BomNode, MrpLine } from '../api';
import { qty } from '../shared';

/** An expandable component tree. With MRP lines it also shows each item's stock and netted shortage. */
export default function BomTreeTable({ roots, lines }: { roots: BomNode[]; lines?: MrpLine[] }) {
  const [closed, setClosed] = useState<Set<string>>(new Set());
  // shortage is netted per item and warehouse across all branches, so it is shown as the item's total, not the branch's share
  const short = new Map<string, number>();
  for (const l of lines ?? []) short.set(`${l.itemCode}|${l.warehouse}`, (short.get(`${l.itemCode}|${l.warehouse}`) ?? 0) + l.netRequirement);
  const onHand = new Map((lines ?? []).map((l) => [`${l.itemCode}|${l.warehouse}`, l.onHand]));

  const rows: React.ReactNode[] = [];
  const expandable: string[] = [];
  const walk = (node: BomNode, path: string) => {
    const isOpen = !closed.has(path);
    const key = `${node.itemCode}|${node.warehouse}`;
    if (node.children.length) expandable.push(path);
    rows.push(
      <tr key={path} className="border-b border-border">
        <td className="px-3 py-1.5 whitespace-nowrap" style={{ paddingLeft: 12 + node.level * 22 }}>
          {node.children.length ? (
            <button className="inline-flex items-center gap-1" aria-expanded={isOpen} onClick={() => setClosed((c) => { const n = new Set(c); if (isOpen) n.add(path); else n.delete(path); return n; })}>
              {isOpen ? <ChevronDown className="h-4 w-4" /> : <ChevronRight className="h-4 w-4" />}<span className="font-medium">{node.itemCode}</span>
            </button>
          ) : <span className="font-medium ml-5">{node.itemCode}</span>}
          <span className="text-xs text-ink-tertiary ml-2">{node.itemName}</span>
          {node.circular && <span className="badge-danger ml-2">Circular: stopped here</span>}
        </td>
        <td className="px-3 tabular-nums">{node.level}</td>
        <td className="px-3">{node.supplyType === 'Missing BOM' ? <span className="badge-warning">Missing BOM</span> : node.supplyType}</td>
        <td className="px-3">{node.warehouse || '—'}</td>
        <td className="px-3 tabular-nums text-right">{node.level ? qty.format(node.quantityPerParent) : '—'}</td>
        <td className="px-3 tabular-nums text-right whitespace-nowrap">{qty.format(node.required)} {node.uom}</td>
        {lines && <td className="px-3 tabular-nums text-right">{onHand.has(key) ? qty.format(onHand.get(key)!) : '—'}</td>}
        {lines && <td className={`px-3 tabular-nums text-right ${(short.get(key) ?? 0) > 0 ? 'text-danger font-semibold' : ''}`}>{short.has(key) ? qty.format(short.get(key)!) : '—'}</td>}
      </tr>
    );
    if (isOpen) node.children.forEach((child, i) => walk(child, `${path}/${i}`));
  };
  roots.forEach((r, i) => walk(r, String(i)));

  return (
    <div className="card p-0 overflow-hidden">
      <div className="flex gap-2 p-2 border-b border-border">
        <button className="btn-secondary btn-compact" onClick={() => setClosed(new Set())}>Expand all</button>
        <button className="btn-secondary btn-compact" onClick={() => setClosed(new Set(expandable))}>Collapse all</button>
      </div>
      <div className="overflow-x-auto">
        <table className="sheet">
          <thead><tr className="text-left text-xs uppercase text-ink-tertiary border-b border-border">
            <th className="px-3 py-2">Product / component</th><th className="px-3">Level</th><th className="px-3">Supply type</th><th className="px-3">Whs</th>
            <th className="px-3 text-right">Per parent</th><th className="px-3 text-right" title="Before any stock is considered">Required (gross)</th>
            {lines && <th className="px-3 text-right">On hand</th>}
            {lines && <th className="px-3 text-right" title="The item's net shortage over all branches">Item shortage</th>}
          </tr></thead>
          <tbody>{rows}</tbody>
        </table>
      </div>
    </div>
  );
}
