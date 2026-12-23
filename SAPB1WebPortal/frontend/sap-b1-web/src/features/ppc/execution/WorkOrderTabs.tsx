import { useState } from 'react';
import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { day, qty, useLoad } from '../shared';
import { stampUtc } from '../../../utils/appTime';
import { execution, type WorkOrder, type WorkOrderConnection } from './api';
import ItemPicker from '../bom/ItemPicker';
import { CalculationSteps } from '../kit/CalculationSteps';

const READY: Record<string, string> = { 'Not stocked': 'badge-neutral', Transferred: 'badge-success', Available: 'badge-success', 'On order': 'badge-warning', Short: 'badge-danger' };

/** The BOM copy of the work order with material readiness against SAP stock and open purchase orders, and controlled changes. */
export function BomComponents({ order, canEdit, canApprove, onChanged }: { order: WorkOrder; canEdit: boolean; canApprove: boolean; onChanged: (o: WorkOrder) => void }) {
  const toast = useToast();
  const readiness = useLoad(() => execution.readiness(order.id), `readiness:${order.id}:${order.version}`);
  const amendments = useLoad(() => execution.amendments(order.id), `amendments:${order.id}:${order.version}`);
  const [item, setItem] = useState('');
  const [quantity, setQuantity] = useState('');
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const draft = order.status === 'Draft';
  const closed = ['Completed', 'Closed', 'Cancelled'].includes(order.status);
  const mayChange = !closed && canEdit && (draft || canApprove);

  async function amend(code: string, to: number) {
    if (!draft && !reason.trim()) { toast.show({ variant: 'error', title: 'Give the reason for changing a released work order' }); return; }
    setBusy(true);
    try {
      onChanged(await execution.amendMaterial(order.id, { itemCode: code, requiredQty: to, reason: reason.trim() || null, version: order.version }));
      toast.show({ variant: 'success', title: to === 0 ? `${code} removed` : `${code} set to ${qty.format(to)}` });
      setItem(''); setQuantity(''); setReason('');
    } catch (err) {
      toast.show({ variant: 'error', title: 'Material not changed', description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }

  function exportCsv() {
    const rows = [['Item', 'Description', 'Per unit', 'Required', 'UOM', 'On hand', 'Committed', 'Available', 'Incoming', 'Still to transfer', 'Shortage', 'Readiness', 'Estimated cost'],
      ...(readiness.data ?? []).map((r) => [r.itemCode, r.itemName ?? '', r.perUnit, r.required, r.uom ?? '', r.onHand, r.committed, r.available, r.incoming, r.stillToTransfer, r.shortage, r.readiness, r.estimatedCost])];
    const blob = new Blob([rows.map((r) => r.map((c) => `"${String(c).replace(/"/g, '""')}"`).join(',')).join('\n')], { type: 'text/csv' });
    const a = document.createElement('a');
    a.href = URL.createObjectURL(blob);
    a.download = `${order.number}-components.csv`;
    a.click();
  }

  return (
    <div className="space-y-3" data-panel="bom-components">
      <div className="flex flex-wrap items-center justify-between gap-2 text-sm">
        <span className="text-ink-secondary">{order.bomSource} {order.bomRef}{order.bomVersion ? ` v${order.bomVersion}` : ''} — the copy saved with this work order. Master BOM changes never reach it; changes here are kept as amendments.</span>
        <span className="flex gap-2">{(order.status === 'Released' || order.status === 'InProgress') && <Link className="btn-primary btn-compact" to={`/ppc/work-orders/${order.id}/transfer`}>Material Transfer</Link>}<button className="btn-secondary btn-compact" onClick={readiness.reload}>Check stock</button><button className="btn-secondary btn-compact" onClick={exportCsv}>Export CSV</button></span>
      </div>
      {readiness.error ? <ErrorState message={readiness.error} onRetry={readiness.reload} /> : !readiness.data ? <LoadingState /> : (
        <div className="overflow-x-auto">
          <table className="sheet" data-table="components">
            <thead><tr><th>Component</th><th>Per unit</th><th>Required</th><th>UOM</th><th>On hand</th><th>Committed</th><th>Incoming</th><th>Available</th><th>Transferred</th><th>Consumed</th><th>Remaining</th><th>Shortage</th><th>Readiness</th><th>Est. cost</th>{mayChange && <th />}</tr></thead>
            <tbody>{readiness.data.map((r) => (
              <tr key={r.itemCode} className="border-b border-border" data-component={r.itemCode}>
                <td className="px-3 py-1.5">{r.itemCode}<div className="text-xs text-ink-tertiary">{r.itemName} · {r.warehouse ?? 'source warehouse'}{r.operationSeq ? ` · step ${r.operationSeq}` : ''}</div></td>
                <td className="px-3 tabular-nums">{qty.format(r.perUnit)}</td><td className="px-3 tabular-nums" data-cell="required">{qty.format(r.required)}</td><td className="px-3">{r.uom}</td>
                <td className="px-3 tabular-nums">{qty.format(r.onHand)}</td><td className="px-3 tabular-nums">{qty.format(r.committed)}</td><td className="px-3 tabular-nums">{qty.format(r.incoming)}</td>
                <td className="px-3 tabular-nums">{qty.format(r.available)}</td><td className="px-3 tabular-nums" data-cell="transferred">{qty.format(r.transferred)}</td><td className="px-3 tabular-nums">{qty.format(r.consumed)}</td><td className="px-3 tabular-nums">{qty.format(Math.max(0, r.required - r.consumed))}</td>
                <td className="px-3 tabular-nums">{r.shortage > 0 ? <span className="text-danger font-semibold">{qty.format(r.shortage)}</span> : '—'}</td>
                <td className="px-3"><span className={READY[r.readiness] ?? 'badge-neutral'} data-readiness={r.readiness}>{r.readiness}</span></td><td className="px-3 tabular-nums">{qty.format(r.estimatedCost)}</td>
                {mayChange && <td className="px-3 whitespace-nowrap">
                  <button className="btn-ghost !py-1" disabled={busy} onClick={() => { const v = window.prompt(`New required quantity of ${r.itemCode}`, String(r.required)); if (v !== null && Number(v) >= 0) void amend(r.itemCode, Number(v)); }}>Change</button>
                  <button className="btn-ghost !py-1 text-danger" disabled={busy || r.transferred > 0} title={r.transferred > 0 ? 'Material was transferred; return it first' : undefined} onClick={() => { if (window.confirm(`Remove ${r.itemCode} from ${order.number}?`)) void amend(r.itemCode, 0); }}>Remove</button>
                </td>}
              </tr>
            ))}</tbody>
          </table>
        </div>
      )}
      {mayChange && (
        <div className="panel p-3 flex flex-wrap items-end gap-3" data-section="add-component">
          <div className="text-sm min-w-[14rem]">Add material<ItemPicker label="New material" value={item} onPick={(i) => setItem(i.itemCode)} /></div>
          <label className="text-sm">Required quantity<input className="ctl w-28" type="number" min={0} step="any" aria-label="New material quantity" value={quantity} onChange={(e) => setQuantity(e.target.value)} /></label>
          <label className="text-sm flex-1 min-w-[14rem]">Reason{!draft && ' (required after release)'}<input className="ctl w-full" aria-label="Amendment reason" maxLength={400} value={reason} onChange={(e) => setReason(e.target.value)} /></label>
          <button className="btn-secondary" disabled={busy || !item || !(Number(quantity) > 0)} onClick={() => amend(item, Number(quantity))}>Add material</button>
          {!draft && <p className="basis-full text-xs text-ink-tertiary">The work order is {order.status}: changes need the approve permission and a reason, and cannot go below what was already transferred.</p>}
        </div>
      )}
      {(amendments.data ?? []).length > 0 && (
        <div className="overflow-x-auto"><h3 className="text-sm font-semibold text-ink-primary mb-1">Amendments</h3>
          <table className="sheet" data-table="amendments"><thead><tr><th>When</th><th>Who</th><th>Material</th><th>From</th><th>To</th><th>Work order was</th><th>Reason</th></tr></thead>
            <tbody>{amendments.data!.map((a, i) => <tr key={i} className="border-b border-border"><td className="px-3 py-1.5">{stampUtc(a.changedAt)}</td><td className="px-3">{a.changedBy}</td><td className="px-3">{a.itemCode}</td>
              <td className="px-3 tabular-nums">{a.fromQty == null ? 'added' : qty.format(a.fromQty)}</td><td className="px-3 tabular-nums">{a.toQty === 0 ? 'removed' : qty.format(a.toQty)}</td><td className="px-3">{a.workOrderStatus}</td><td className="px-3">{a.reason ?? '—'}</td></tr>)}</tbody></table></div>
      )}
    </div>
  );
}

/** Planned against actual cost, from the server. A figure that cannot be calculated is shown as not available, never estimated. */
export function CostingPlannedActual({ order }: { order: WorkOrder }) {
  const costing = useLoad(() => execution.costing(order.id), `costing:${order.id}:${order.version}:${order.reports.length}`);
  if (costing.error) return <ErrorState message={costing.error} onRetry={costing.reload} />;
  if (!costing.data) return <LoadingState />;
  const c = costing.data;
  const n = (v: number | null) => (v == null ? <span className="text-ink-tertiary">n/a</span> : qty.format(v));
  const rows: [string, number | null, number | null][] = [['Material', c.plannedMaterial, c.actualMaterial], ['Scrap allowance / scrap', c.plannedScrapAllowance, c.scrapCost], ['Labour', c.plannedLabour, c.actualLabour],
    ['Machine', c.plannedMachine, c.actualMachine], ['Rework', null, c.reworkCost]];
  return (
    <div className="space-y-3" data-panel="costing">
      <div className="grid gap-3 grid-cols-2 md:grid-cols-5">
        {([['Planned total', c.plannedTotal], ['Actual total', c.actualTotal], ['Variance', c.variance], ['Per unit (planned)', c.plannedPerUnit], ['Per unit (actual)', c.actualPerUnit]] as const)
          .map(([k, v]) => <div key={k} className="panel p-3" data-cost={k}><div className="text-xs text-ink-tertiary">{k}</div><div className={`text-lg font-semibold tabular-nums ${k === 'Variance' && (v ?? 0) > 0 ? 'text-danger' : ''}`}>{n(v)}</div></div>)}
      </div>
      {c.categories ? (
        <table className="sheet" data-table="cost-summary"><thead><tr><th>Cost</th><th>Planned</th><th>Actual</th><th>Variance</th><th>Not configured</th></tr></thead>
          <tbody>{c.categories.map((k) => <tr key={k.name} className="border-b border-border" data-cost-category={k.name}><td className="px-3 py-1.5">{k.name}</td><td className="px-3 tabular-nums">{n(k.planned)}</td>
            <td className="px-3 tabular-nums">{n(k.actual)}</td><td className={`px-3 tabular-nums ${(k.variance ?? 0) > 0 ? 'text-danger' : ''}`}>{n(k.variance)}</td><td className="px-3 text-xs text-ink-tertiary">{k.missing.join(', ')}</td></tr>)}
            <tr className="font-semibold" data-cost-category="Total"><td className="px-3 py-1.5">Total (every category)</td><td className="px-3 tabular-nums">{n(c.plannedTotalComplete)}</td><td className="px-3 tabular-nums">{n(c.actualTotalComplete)}</td>
              <td className="px-3 tabular-nums">{c.plannedTotalComplete != null && c.actualTotalComplete != null ? qty.format(c.actualTotalComplete - c.plannedTotalComplete) : n(null)}</td><td className="px-3 text-xs">unit cost per accepted unit: {n(c.actualUnitCostComplete)}</td></tr>
          </tbody></table>
      ) : (
        <table className="sheet" data-table="cost-summary"><thead><tr><th>Cost</th><th>Planned</th><th>Actual</th></tr></thead>
          <tbody>{rows.map(([k, p, a]) => <tr key={k} className="border-b border-border"><td className="px-3 py-1.5">{k}</td><td className="px-3 tabular-nums">{n(p)}</td><td className="px-3 tabular-nums">{n(a)}</td></tr>)}</tbody></table>
      )}
      {c.calculation && <details className="panel p-3"><summary className="cursor-pointer text-sm font-medium">Calculation details</summary><div className="mt-2"><CalculationSteps name="costing" steps={c.calculation} /></div></details>}
      <div className="grid gap-3 lg:grid-cols-2">
        <table className="sheet"><thead><tr><th>Material</th><th>Planned qty</th><th>Used</th><th>Rate</th><th>Planned</th><th>Actual</th></tr></thead>
          <tbody>{c.materials.map((m) => <tr key={m.key} className="border-b border-border"><td className="px-3 py-1.5">{m.key}</td><td className="px-3 tabular-nums">{qty.format(m.plannedQty)}</td><td className="px-3 tabular-nums">{qty.format(m.actualQty)}</td><td className="px-3 tabular-nums">{qty.format(m.rate)}</td><td className="px-3 tabular-nums">{qty.format(m.planned)}</td><td className="px-3 tabular-nums">{n(m.actual)}</td></tr>)}</tbody></table>
        <table className="sheet"><thead><tr><th>Operation</th><th>Planned min</th><th>Worked min</th><th>Hour rate</th><th>Planned</th><th>Actual</th></tr></thead>
          <tbody>{c.operations.map((o) => <tr key={o.key} className="border-b border-border"><td className="px-3 py-1.5">{o.name}</td><td className="px-3 tabular-nums">{qty.format(o.plannedQty)}</td><td className="px-3 tabular-nums">{qty.format(o.actualQty)}</td><td className="px-3 tabular-nums">{qty.format(o.rate)}</td><td className="px-3 tabular-nums">{qty.format(o.planned)}</td><td className="px-3 tabular-nums">{n(o.actual)}</td></tr>)}</tbody></table>
      </div>
      <ul className="list-disc pl-5 text-xs text-ink-tertiary">{c.notes.map((x) => <li key={x}>{x}</li>)}</ul>
    </div>
  );
}

/**
 * Connections of a work order, read from the portal database: where it came from (BOM version, sales order line, production plan or MRP) and
 * every document made from it. Each entry opens its real page; an empty kind says so instead of showing a made-up link.
 */
export function Connections({ order }: { order: WorkOrder }) {
  return <ConnectionList load={() => execution.connections(order.id)} loadKey={`connections:${order.id}:${order.version}`} />;
}

/** Connections of any manufacturing document, grouped as the server sends them; every entry opens its own page. */
export function ConnectionList({ load, loadKey }: { load: () => Promise<WorkOrderConnection[]>; loadKey: string }) {
  const links = useLoad(load, loadKey);
  if (links.error) return <ErrorState message={links.error} onRetry={links.reload} />;
  if (!links.data) return <LoadingState />;
  const groups = [...new Set(links.data.map((c) => c.group))];
  return (
    <div className="space-y-4" data-panel="connections">
      {groups.map((g) => (
        <section key={g}>
          <h3 className="ctl-label mb-1">{g}</h3>
          <table className="sheet">
            <tbody>
              {links.data!.filter((c) => c.group === g).map((c) => (
                <tr key={c.kind} className="border-b border-border align-top" data-connection={c.kind}>
                  <td className="px-3 py-1.5 w-56 text-ink-secondary">{c.kind} <span className="text-ink-tertiary">({c.items.length})</span></td>
                  <td className="px-3 py-1.5">
                    {c.items.length === 0 ? <span className="text-ink-tertiary">None</span> : (
                      <span className="flex flex-wrap gap-x-4 gap-y-1">
                        {c.items.map((i) => (
                          <span key={`${i.number}-${i.link}`} className="inline-flex items-center gap-1.5">
                            <Link className="text-brand-600 hover:underline" to={i.link}>{i.number}</Link>
                            {i.status && <span className="text-[11px] text-ink-tertiary">{i.status}</span>}
                          </span>
                        ))}
                      </span>
                    )}
                    {c.note && <div className="text-[11px] text-ink-tertiary mt-0.5">{c.note}</div>}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </section>
      ))}
      <p className="text-xs text-ink-tertiary">SAP documents are not created by the portal; every movement and receipt says NotPosted until an authorised SAP posting adapter exists.</p>
    </div>
  );
}
