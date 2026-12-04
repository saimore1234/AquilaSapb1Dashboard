import { useEffect, useMemo, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import { Loader2, X } from 'lucide-react';
import { useAuth } from '../../../context/AuthContext';
import { errorText, ppc } from '../api';
import { day, qty, useLoad } from '../shared';
import { StatusBadge } from '../kit/status';
import { execution, type DemandOption, type Preview, type WorkOrder } from '../execution/api';
import type { BomDocument } from './api';

const todayIso = () => new Date().toISOString().slice(0, 10);
const newKey = () => (typeof crypto !== 'undefined' && 'randomUUID' in crypto ? crypto.randomUUID().replace(/-/g, '') : `${Date.now()}${Math.random().toString(36).slice(2)}`);

/**
 * Create -> Work Order on an active BOM. The BOM, its item and its operations are fixed; the planner sets the quantity, warehouses, dates,
 * multi-level explosion and, optionally, the sales order line the order is planned against. The materials and schedule shown are the server's
 * own preview, and the server checks everything again on save (BOM still active, quantity still left on the sales order line, under the
 * company lock). One request key per dialog: a double click or a retry makes one work order.
 */
export function CreateWorkOrderDialog({ bom, onClose, onCreated }: { bom: BomDocument; onClose: () => void; onCreated: (order: WorkOrder) => void }) {
  const { user } = useAuth();
  const warehouses = useLoad(() => ppc.warehouses(), 'create-wo-warehouses');
  const demand = useLoad(() => execution.demandFor(bom.itemCode), `create-wo-demand:${bom.itemCode}`);
  const firstLineWarehouse = bom.lines.find((l) => l.warehouse)?.warehouse ?? '';
  const [quantity, setQuantity] = useState(String(bom.quantity || 1));
  const [fg, setFg] = useState(bom.warehouse ?? firstLineWarehouse);
  const [source, setSource] = useState(firstLineWarehouse);
  const [wip, setWip] = useState('');
  const [start, setStart] = useState(todayIso());
  const [due, setDue] = useState('');
  const [multi, setMulti] = useState(bom.multiLevel);
  const [mode, setMode] = useState<'JobCard' | 'Direct'>(bom.operations.length > 0 ? 'JobCard' : 'Direct');
  const [line, setLine] = useState('');            // "docEntry:lineNum", or '' = without a sales order
  const [preview, setPreview] = useState<Preview | null>(null);
  const [previewError, setPreviewError] = useState<string | null>(null);
  const [checking, setChecking] = useState(false);
  const [saving, setSaving] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const key = useRef(newKey());

  const chosen: DemandOption | undefined = useMemo(() => (demand.data ?? []).find((d) => `${d.docEntry}:${d.lineNum}` === line), [demand.data, line]);
  const n = Number(quantity);
  const quantityProblem = !quantity.trim() || !Number.isFinite(n) || n <= 0 ? 'Enter a quantity above zero.'
    : Math.round(n * 1000) !== n * 1000 ? 'Use at most three decimals.'
    : chosen && n > chosen.remaining ? `Only ${qty.format(chosen.remaining)} of SO ${chosen.docNum} line ${chosen.lineNum + 1} is left to plan.`
    : null;
  const dateProblem = due && start && due < start ? 'The expected delivery date is before the planned start.' : null;

  // choosing a sales order line fills its warehouse and date, and offers what is left of it as the quantity
  function pickLine(value: string) {
    setLine(value);
    const d = (demand.data ?? []).find((o) => `${o.docEntry}:${o.lineNum}` === value);
    if (!d) return;
    if (d.warehouse) setFg(d.warehouse);
    setDue(d.requiredDate.slice(0, 10));
    if (d.remaining > 0) setQuantity(String(d.remaining));
  }

  const body = () => ({
    planId: null, planLineId: null, quantity: n, executionMode: mode, routingId: null, remarks: null, version: 0, itemCode: bom.itemCode,
    warehouse: fg || null, sourceWarehouse: source || null, wipWarehouse: wip || null, scrapWarehouse: null, plannedStart: start || null, dueDate: due || null,
    bomSource: bom.source, bomRef: bom.code, bomVersion: bom.source === 'Portal' ? bom.versionNo : null, useMultiLevel: multi,
    salesOrderEntry: chosen ? chosen.docEntry : null, salesOrderLine: chosen ? chosen.lineNum : null, requestKey: key.current
  });

  // the server's preview: materials exploded with the real engine, operations and schedule (debounced while typing)
  useEffect(() => {
    if (quantityProblem || dateProblem) { setPreview(null); return; }
    let live = true;
    const t = window.setTimeout(async () => {
      setChecking(true);
      setPreviewError(null);
      try { const p = await execution.preview(body()); if (live) setPreview(p); } catch (err) { if (live) { setPreview(null); setPreviewError(errorText(err)); } } finally { if (live) setChecking(false); }
    }, 350);
    return () => { live = false; window.clearTimeout(t); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [quantity, fg, source, start, due, multi, mode, line]);

  async function create() {
    setSaving(true);
    setProblem(null);
    try { onCreated(await execution.createOrder(body())); } catch (err) { setProblem(errorText(err)); } finally { setSaving(false); }
  }

  const whs = warehouses.data ?? [];
  const select = (label: string, value: string, set: (v: string) => void, empty: string) => (
    <label className="block">
      <span className="ctl-label">{label}</span>
      <select className="ctl w-full" aria-label={label} value={value} onChange={(e) => set(e.target.value)}>
        <option value="">{empty}</option>
        {whs.map((w) => <option key={w.code} value={w.code}>{w.code}{w.name ? ` — ${w.name}` : ''}</option>)}
      </select>
    </label>
  );
  const info = (label: string, value: React.ReactNode, field?: string) => (
    <div><div className="ctl-label">{label}</div><div className="text-sm" data-field={field}>{value}</div></div>
  );
  const materials = (preview?.materials ?? []).filter((m) => m.kind !== 'By-product');

  return (
    <div role="dialog" aria-modal="true" aria-label="Create work order" className="fixed inset-0 z-50 flex items-start justify-center overflow-y-auto bg-black/40 p-4" onClick={onClose}>
      <div className="card w-full max-w-4xl space-y-4 my-6" onClick={(e) => e.stopPropagation()} data-dialog="create-work-order">
        <header className="flex items-start justify-between gap-3">
          <div>
            <h2 className="text-lg font-semibold">Create work order</h2>
            <p className="text-xs text-ink-tertiary">A draft portal work order with its own copy of this BOM. Nothing is sent to SAP; no stock moves.</p>
          </div>
          <button type="button" className="btn-ghost !p-1" aria-label="Close" onClick={onClose}><X className="h-5 w-5" /></button>
        </header>

        <section className="grid gap-3 sm:grid-cols-3 rounded-lg border border-border p-3" data-section="order-source">
          {info('Production item', <span className="font-medium">{bom.itemCode}</span>, 'item')}
          {info('Item description', bom.itemName ?? '—')}
          {info('BOM', `${bom.code}${bom.source === 'Portal' ? ` v${bom.versionNo}` : ''}`, 'bom')}
          {info('BOM status', <StatusBadge status={bom.status} />)}
          {info('Company', user?.companyName || user?.company || '—')}
          {info('Stock UOM', bom.uom ?? '—', 'uom')}
          {info('Operations', bom.operations.length ? `${bom.operations.length} from the BOM` : 'None (reported as a whole)')}
          {info('BOM quantity', `${qty.format(bom.quantity)} ${bom.uom ?? ''}`)}
        </section>

        <section className="grid gap-3 sm:grid-cols-3">
          <label className="block sm:col-span-3">
            <span className="ctl-label">Planned against</span>
            <select className="ctl w-full" aria-label="Sales order line" value={line} onChange={(e) => pickLine(e.target.value)} disabled={demand.loading}>
              <option value="">No sales order — plan a quantity of my own</option>
              {(demand.data ?? []).map((d) => (
                <option key={`${d.docEntry}:${d.lineNum}`} value={`${d.docEntry}:${d.lineNum}`} disabled={d.remaining <= 0}>
                  SO {d.docNum} line {d.lineNum + 1} · {d.customerName ?? d.customerCode} · due {day(d.requiredDate)} · open {qty.format(d.open)} · left {qty.format(d.remaining)}{d.remaining <= 0 ? ` (${d.status})` : ''}
                </option>
              ))}
            </select>
            {demand.error && <span className="text-xs text-danger">Sales orders could not be read: {demand.error}</span>}
            {!demand.loading && !demand.error && (demand.data ?? []).length === 0 && <span className="text-xs text-ink-tertiary">No open sales order line for {bom.itemCode}.</span>}
          </label>
          {chosen && (
            <div className="sm:col-span-3 grid grid-cols-2 sm:grid-cols-5 gap-2 rounded-lg bg-surface-tertiary px-3 py-2 text-xs" data-section="demand">
              <div><div className="text-ink-tertiary">Open in SAP</div><div className="font-semibold tabular-nums" data-cell="open">{qty.format(chosen.open)}</div></div>
              <div><div className="text-ink-tertiary">On work orders</div><div className="font-semibold tabular-nums" data-cell="on-work-orders">{qty.format(chosen.onWorkOrders)}</div></div>
              <div><div className="text-ink-tertiary">On production plans</div><div className="font-semibold tabular-nums">{qty.format(chosen.plannedByPlans)}</div></div>
              <div><div className="text-ink-tertiary">Covered by MRP</div><div className="font-semibold tabular-nums">{qty.format(chosen.coveredByMrp)}</div></div>
              <div><div className="text-ink-tertiary">Left to plan</div><div className="font-semibold tabular-nums" data-cell="remaining">{qty.format(chosen.remaining)}</div></div>
              {chosen.note && <div className="col-span-full text-warning">{chosen.note}</div>}
            </div>
          )}
          <label className="block">
            <span className="ctl-label">Quantity to manufacture{bom.uom ? ` (${bom.uom})` : ''}</span>
            <input className="ctl w-full" aria-label="Quantity to manufacture" type="number" min={0} step="any" value={quantity} onChange={(e) => setQuantity(e.target.value)} autoFocus />
            {quantityProblem && <span className="text-xs text-danger" data-error="quantity">{quantityProblem}</span>}
          </label>
          <label className="block">
            <span className="ctl-label">Planned start date</span>
            <input className="ctl w-full" aria-label="Planned start date" type="date" value={start} onChange={(e) => setStart(e.target.value)} />
          </label>
          <label className="block">
            <span className="ctl-label">Expected delivery date</span>
            <input className="ctl w-full" aria-label="Expected delivery date" type="date" value={due} onChange={(e) => setDue(e.target.value)} />
            {dateProblem && <span className="text-xs text-danger">{dateProblem}</span>}
          </label>
          {select('Source warehouse', source, setSource, 'Each component’s own warehouse')}
          {select('WIP warehouse', wip, setWip, 'Not set')}
          {select('Finished goods warehouse', fg, setFg, 'Choose…')}
          <label className="flex items-center gap-2 text-sm">
            <input type="checkbox" checked={multi} onChange={(e) => setMulti(e.target.checked)} aria-label="Use multi-level BOM" />
            Use multi-level BOM <span className="text-xs text-ink-tertiary">(explode sub-assemblies into their own materials)</span>
          </label>
          {bom.operations.length > 0 && (
            <label className="block">
              <span className="ctl-label">Execution</span>
              <select className="ctl w-full" aria-label="Execution" value={mode} onChange={(e) => setMode(e.target.value as 'JobCard' | 'Direct')}>
                <option value="JobCard">Job cards per operation</option>
                <option value="Direct">Direct (reported on the work order)</option>
              </select>
            </label>
          )}
        </section>

        <section className="space-y-2" data-section="order-preview">
          <div className="flex items-center gap-2 text-sm font-medium">Materials required {checking && <Loader2 className="h-4 w-4 animate-spin text-ink-tertiary" aria-label="Calculating" />}</div>
          {previewError ? <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{previewError}</div>
            : !preview ? <p className="text-sm text-ink-tertiary">{quantityProblem || dateProblem ? 'Fix the fields above to see the materials.' : 'Calculating…'}</p>
            : (
              <>
                <div className="overflow-x-auto max-h-64">
                  <table className="sheet" data-table="required-materials">
                    <thead><tr><th>Component</th><th>Per unit</th><th>Required</th><th>Scrap</th><th>UOM</th><th>Warehouse</th><th>Available</th><th>Short</th></tr></thead>
                    <tbody>
                      {materials.map((m) => (
                        <tr key={`${m.itemCode}-${m.warehouse}`} className="border-b border-border" data-material={m.itemCode}>
                          <td className="px-3 py-1"><span className="font-medium">{m.itemCode}</span> <span className="text-ink-tertiary text-xs">{m.itemName}</span></td>
                          <td className="px-3 tabular-nums">{qty.format(m.perUnit)}</td>
                          <td className="px-3 tabular-nums font-semibold" data-cell="required">{qty.format(m.requiredQty)}</td>
                          <td className="px-3 tabular-nums">{m.scrapPercent ? `${qty.format(m.scrapQty ?? 0)} (${qty.format(m.scrapPercent)}%)` : '—'}</td>
                          <td className="px-3">{m.uom ?? '—'}</td><td className="px-3">{m.warehouse ?? '—'}</td>
                          <td className="px-3 tabular-nums">{m.availableQty == null ? '—' : qty.format(m.availableQty)}</td>
                          <td className={`px-3 tabular-nums ${m.shortageQty ? 'text-danger font-semibold' : ''}`}>{m.shortageQty ? qty.format(m.shortageQty) : '—'}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
                <div className="flex flex-wrap gap-x-6 gap-y-1 text-xs text-ink-secondary">
                  <span>{preview.operations.length} operation(s), {qty.format(preview.plannedMinutes)} min planned</span>
                  <span>Planned end: {preview.plannedEnd ? day(preview.plannedEnd) : '—'}</span>
                  <span>Estimated material cost: <span data-cell="material-cost">{qty.format(preview.materialCost)}</span></span>
                  <span>Estimated operation cost: {qty.format(preview.operationCost)}</span>
                </div>
                {preview.warnings.length > 0 && <ul className="text-xs text-warning list-disc pl-5">{preview.warnings.map((w) => <li key={w}>{w}</li>)}</ul>}
              </>
            )}
        </section>

        {problem && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger" data-error="create">{problem}</div>}
        <footer className="flex flex-wrap items-center justify-between gap-2">
          <Link className="text-sm text-brand-600 hover:underline" to={`/ppc/work-orders/new?${new URLSearchParams({ bomSource: bom.source, bomRef: bom.code, ...(bom.source === 'Portal' ? { bomVersion: String(bom.versionNo) } : {}), itemCode: bom.itemCode })}`}>Open the full work order form</Link>
          <div className="flex gap-2">
            <button type="button" className="btn-secondary" onClick={onClose}>Cancel</button>
            <button type="button" className="btn-primary" disabled={saving || !!quantityProblem || !!dateProblem || !fg || !!previewError} title={!fg ? 'Choose the finished goods warehouse' : undefined} onClick={create}>
              {saving ? 'Creating…' : 'Create work order'}
            </button>
          </div>
        </footer>
      </div>
    </div>
  );
}
