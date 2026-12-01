import { useState } from 'react';
import { Download } from 'lucide-react';
import { downloadCsv } from '../../../components/sales/salesUtils';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc, type BomNode } from '../api';
import { Field, qty, todayIso } from '../shared';

const flatten = (root: BomNode): BomNode[] => [root, ...root.children.flatMap(flatten)];

/** Each component's total over every level and branch of one exploded BOM. */
function totals(root: BomNode) {
  const map = new Map<string, { name: string; uom: string | null; quantity: number }>();
  for (const node of flatten(root).slice(1)) {
    const entry = map.get(node.itemCode) ?? { name: node.itemName, uom: node.uom, quantity: 0 };
    entry.quantity += node.required;
    map.set(node.itemCode, entry);
  }
  return map;
}

/** CSV export of the exploded tree, and a side-by-side comparison with another item's BOM. Reads only. */
export default function BomTools({ tree, quantity }: { tree: BomNode; quantity: number }) {
  const { canExport } = usePermissions();
  const [code, setCode] = useState('');
  const [other, setOther] = useState<BomNode | null>(null);
  const [error, setError] = useState('');

  const exportTree = () =>
    downloadCsv(`bom-${tree.itemCode.replace(/[^A-Za-z0-9_-]/g, '_')}-${todayIso()}.csv`,
      ['Level', 'Item', 'Description', 'Supply type', 'Warehouse', 'Per parent', 'Required (gross)', 'UoM'],
      flatten(tree).map((n) => [n.level, n.itemCode, n.itemName, n.supplyType, n.warehouse, n.level ? n.quantityPerParent : '', n.required, n.uom]));

  async function compare(e: React.FormEvent) {
    e.preventDefault();
    setError('');
    try {
      setOther(await ppc.bomTree(code.trim(), quantity > 0 ? quantity : 1));
    } catch (err) {
      setOther(null);
      setError(errorText(err));
    }
  }

  const a = totals(tree);
  const b = other ? totals(other) : null;
  const items = b ? [...new Set([...a.keys(), ...b.keys()])].sort() : [];
  const differs = (item: string) => Math.abs((a.get(item)?.quantity ?? 0) - (b?.get(item)?.quantity ?? 0)) > 1e-6;

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-end gap-3">
        {canExport && <button className="btn-secondary btn-compact" onClick={exportTree}><Download className="h-4 w-4" /> Export BOM (CSV)</button>}
        <form className="flex items-end gap-2" onSubmit={compare}>
          <Field label="Compare with item"><input required className="ctl w-48" value={code} onChange={(e) => setCode(e.target.value)} /></Field>
          <button className="btn-secondary btn-compact">Compare</button>
          {other && <button type="button" className="btn-secondary btn-compact" onClick={() => setOther(null)}>Clear</button>}
        </form>
        {error && <p className="text-danger text-sm">{error}</p>}
      </div>
      {other && b && (
        <div className="card p-0 overflow-x-auto">
          <p className="px-3 py-2 text-sm text-ink-secondary">Component totals for {quantity} of each. {items.filter(differs).length} of {items.length} differ.</p>
          <table className="sheet">
            <thead><tr className="text-left text-xs uppercase text-ink-tertiary border-b border-border">
              <th className="px-3 py-2">Component</th><th className="px-3 text-right">{tree.itemCode}</th><th className="px-3 text-right">{other.itemCode}</th><th className="px-3 text-right">Difference</th>
            </tr></thead>
            <tbody>
              {items.map((item) => (
                <tr key={item} className={`border-b border-border ${differs(item) ? 'bg-warning-bg/40' : ''}`}>
                  <td className="px-3 py-1.5"><span className="font-medium">{item}</span> <span className="text-xs text-ink-tertiary">{a.get(item)?.name ?? b.get(item)?.name}</span></td>
                  <td className="px-3 text-right tabular-nums">{a.has(item) ? qty.format(a.get(item)!.quantity) : '—'}</td>
                  <td className="px-3 text-right tabular-nums">{b.has(item) ? qty.format(b.get(item)!.quantity) : '—'}</td>
                  <td className="px-3 text-right tabular-nums">{differs(item) ? qty.format((b.get(item)?.quantity ?? 0) - (a.get(item)?.quantity ?? 0)) : '='}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </div>
  );
}
