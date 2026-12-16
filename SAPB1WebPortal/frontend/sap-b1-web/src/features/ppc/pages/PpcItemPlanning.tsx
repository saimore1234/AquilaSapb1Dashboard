import { useState } from 'react';
import Pagination from '../../../components/Pagination';
import { EmptyState, ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc } from '../api';
import { Field, Note, PageHeader, qty, useDebounced, useLoad } from '../shared';
import { mrp, mrpWord, type ItemPlanning } from '../mrp/api';
import { ItemDecisionPanel } from '../mrp/ItemDecisionPanel';
import { SupplierPicker } from '../mrp/SupplierPicker';

const METHODS = ['Manufacture', 'Purchase', 'Subcontract', 'NonPlanning'];
const num = (v: string) => (v.trim() === '' ? null : Number(v));
const sapHint = (v: number | null) => (v ? <span className="block text-[11px] text-ink-tertiary mt-0.5">In SAP: {v}. Change it here if the plan should differ.</span> : null);

/** How each item is planned. Explicit settings only: the MRP never classifies an item from its name. */
export default function PpcItemPlanning() {
  const toast = useToast();
  const { canEdit } = usePermissions();
  const [search, setSearch] = useState('');
  const [onlyConfigured, setOnlyConfigured] = useState(false);
  const [page, setPage] = useState(1);
  const [editing, setEditing] = useState<ItemPlanning | null>(null);
  const [insight, setInsight] = useState<string | null>(null);
  const query = useDebounced({ search, configuredOnly: onlyConfigured, page, pageSize: 50 });
  const list = useLoad(() => mrp.itemPlanning(query), `item-planning:${JSON.stringify(query)}`);
  const warehouses = useLoad(() => ppc.warehouses(), 'item-planning-whs');

  return (
    <div className="space-y-4">
      <PageHeader title="Item Planning" subtitle="Make or buy, lead time, safety stock and order quantities per item, for the MRP. SAP's item master is only read." />
      <Note>Without a setting here, an item is planned by SAP's procurement method (Make or Buy). An item with neither is <b>Unclassified</b> and blocks the MRP until it is set: the MRP never guesses from the name. A manufactured item needs an active, valid BOM.</Note>
      <div className="panel p-3 flex flex-wrap gap-3 items-center">
        <input className="ctl w-64" placeholder="Search item code or name" aria-label="Search items" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
        <label className="text-sm flex items-center gap-2"><input type="checkbox" checked={onlyConfigured} onChange={(e) => { setOnlyConfigured(e.target.checked); setPage(1); }} />Only items with a setting</label>
      </div>
      {editing && <Editor item={editing} warehouses={(warehouses.data ?? []).map((w) => w.code)} onClose={(saved) => { setEditing(null); if (saved) { toast.show({ variant: 'success', title: `${saved.itemCode} saved` }); list.reload(); } }} />}
      {insight && <ItemDecisionPanel itemCode={insight} canEdit={canEdit} onClose={() => setInsight(null)} />}
      <div className="card p-0 overflow-hidden">
        {list.error ? <ErrorState message={list.error} onRetry={list.reload} /> : list.loading && !list.data ? <LoadingState /> : !list.data?.items.length ? <EmptyState message="No items found." /> : (
          <div className="overflow-x-auto">
            <table className="sheet" data-table="item-planning">
              <thead><tr><th>Item</th><th>SAP method</th><th>Planned as</th><th>Default BOM</th><th>Warehouse</th><th>Lead time</th><th>Safety stock</th><th>Min. order</th><th>Multiple</th><th>Supplier</th><th />{canEdit && <th />}</tr></thead>
              <tbody>{list.data.items.map((i) => (
                <tr key={i.itemCode} className="border-b border-border" data-item={i.itemCode}>
                  <td className="px-3 py-1.5"><span className="font-medium">{i.itemCode}</span><div className="text-xs text-ink-tertiary">{i.itemName} · {i.uom}</div></td>
                  <td className="px-3">{i.sapMethod === 'M' ? 'Make' : i.sapMethod === 'B' ? 'Buy' : '—'}</td>
                  <td className="px-3" data-cell="effective"><span className={i.effectiveMethod === 'Unclassified' ? 'badge-danger' : i.configured ? 'badge-info' : 'badge-neutral'}>{mrpWord(i.effectiveMethod)}</span>{i.configured && <div className="text-xs text-ink-tertiary">portal setting</div>}</td>
                  <td className="px-3">{i.defaultBomRef ?? '—'}</td><td className="px-3">{i.defaultWarehouse ?? '—'}</td><td className="px-3">{i.leadTimeDays ?? '—'}</td>
                  <td className="px-3 tabular-nums">{i.safetyStock == null ? '—' : qty.format(i.safetyStock)}</td><td className="px-3 tabular-nums">{i.minOrderQty == null ? '—' : qty.format(i.minOrderQty)}</td>
                  <td className="px-3 tabular-nums">{i.orderMultiple == null ? '—' : qty.format(i.orderMultiple)}</td><td className="px-3">{i.preferredSupplier ?? '—'}</td>
                  <td className="px-3"><button className="btn-ghost !py-1" aria-label={`Make / buy history of ${i.itemCode}`} onClick={() => setInsight(i.itemCode)}>Decisions</button></td>
                  {canEdit && <td className="px-3"><button className="btn-ghost !py-1" onClick={() => setEditing(i)}>{i.configured ? 'Edit' : 'Set'}</button></td>}
                </tr>
              ))}</tbody>
            </table>
          </div>
        )}
        {list.data && <Pagination page={list.data.page} totalPages={list.data.totalPages} onPageChange={setPage} />}
      </div>
    </div>
  );
}

function Editor({ item, warehouses, onClose }: { item: ItemPlanning; warehouses: string[]; onClose: (saved: ItemPlanning | null) => void }) {
  const [f, setF] = useState({
    method: item.method ?? (item.sapMethod === 'M' ? 'Manufacture' : item.sapMethod === 'B' ? 'Purchase' : ''), planningEnabled: item.configured ? item.planningEnabled : true,
    defaultBomRef: item.defaultBomRef ?? '', defaultWarehouse: item.defaultWarehouse ?? '', leadTimeDays: item.leadTimeDays?.toString() ?? '', safetyStock: item.safetyStock?.toString() ?? '',
    minOrderQty: (item.minOrderQty ?? item.sapMinOrderQty)?.toString() ?? '', orderMultiple: (item.orderMultiple ?? item.sapOrderMultiple)?.toString() ?? '', maxOrderQty: item.maxOrderQty?.toString() ?? '', processLossPercent: item.processLossPercent?.toString() ?? '', preferredSupplier: item.preferredSupplier ?? ''
  });
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const set = (patch: Partial<typeof f>) => setF((x) => ({ ...x, ...patch }));
  async function save() {
    setBusy(true);
    setError(null);
    try {
      onClose(await mrp.saveItemPlanning(item.itemCode, {
        method: f.method, planningEnabled: f.planningEnabled, defaultBomRef: f.defaultBomRef || null, defaultWarehouse: f.defaultWarehouse || null, leadTimeDays: num(f.leadTimeDays),
        safetyStock: num(f.safetyStock), minOrderQty: num(f.minOrderQty), orderMultiple: num(f.orderMultiple), maxOrderQty: num(f.maxOrderQty), processLossPercent: num(f.processLossPercent), preferredSupplier: f.preferredSupplier || null, version: item.version
      }));
    } catch (err) {
      setError(errorText(err));
      setBusy(false);
    }
  }
  return (
    <div className="card space-y-3" data-section="item-planning-editor">
      <h2 className="font-semibold text-ink-primary">Planning of {item.itemCode} <span className="font-normal text-ink-tertiary">{item.itemName}</span></h2>
      <div className="grid gap-3 sm:grid-cols-3 lg:grid-cols-5">
        <Field label="Planned as"><select className="ctl w-full" aria-label="Planning method" value={f.method} onChange={(e) => set({ method: e.target.value })}><option value="">Choose…</option>{METHODS.map((m) => <option key={m} value={m}>{mrpWord(m)}</option>)}</select></Field>
        <Field label="Default portal BOM"><input className="ctl w-full" aria-label="Default BOM" placeholder="item's default" value={f.defaultBomRef} disabled={!(f.method === 'Manufacture' || f.method === 'Subcontract')} onChange={(e) => set({ defaultBomRef: e.target.value })} /></Field>
        <Field label="Default warehouse"><select className="ctl w-full" aria-label="Default warehouse" value={f.defaultWarehouse} onChange={(e) => set({ defaultWarehouse: e.target.value })}><option value="">—</option>{warehouses.map((w) => <option key={w}>{w}</option>)}</select></Field>
        <Field label="Lead time (days)"><input className="ctl w-full" aria-label="Lead time" type="number" min={0} value={f.leadTimeDays} onChange={(e) => set({ leadTimeDays: e.target.value })} /></Field>
        <Field label="Safety stock"><input className="ctl w-full" aria-label="Safety stock" type="number" min={0} step="any" value={f.safetyStock} onChange={(e) => set({ safetyStock: e.target.value })} /></Field>
        <Field label="Minimum order quantity"><input className="ctl w-full" aria-label="Minimum order quantity" type="number" min={0} step="any" value={f.minOrderQty} onChange={(e) => set({ minOrderQty: e.target.value })} />{sapHint(item.sapMinOrderQty)}</Field>
        <Field label="Order multiple"><input className="ctl w-full" aria-label="Order multiple" type="number" min={0} step="any" value={f.orderMultiple} onChange={(e) => set({ orderMultiple: e.target.value })} />{sapHint(item.sapOrderMultiple)}</Field>
        <Field label="Maximum order quantity"><input className="ctl w-full" aria-label="Maximum order quantity" type="number" min={0} step="any" value={f.maxOrderQty} onChange={(e) => set({ maxOrderQty: e.target.value })} /></Field>
        <Field label="Process loss %"><input className="ctl w-full" aria-label="Process loss percent" type="number" min={0} max={99.99} step="any" value={f.processLossPercent} onChange={(e) => set({ processLossPercent: e.target.value })} /></Field>
        <div>
          <Field label="Preferred supplier"><input className="ctl w-full" aria-label="Preferred supplier" placeholder="SAP supplier code" value={f.preferredSupplier} onChange={(e) => set({ preferredSupplier: e.target.value })} /></Field>
          <SupplierPicker itemCode={item.itemCode} current={f.preferredSupplier || null} onPick={(code) => set({ preferredSupplier: code })} />
        </div>
        <label className="text-sm flex items-center gap-2 pt-5"><input type="checkbox" aria-label="Planning enabled" checked={f.planningEnabled} onChange={(e) => set({ planningEnabled: e.target.checked })} />Planning enabled</label>
      </div>
      {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
      <div className="flex gap-2 justify-end"><button className="btn-secondary" onClick={() => onClose(null)}>Cancel</button><button className="btn-primary" disabled={busy || !f.method} onClick={save}>Save planning</button></div>
    </div>
  );
}
