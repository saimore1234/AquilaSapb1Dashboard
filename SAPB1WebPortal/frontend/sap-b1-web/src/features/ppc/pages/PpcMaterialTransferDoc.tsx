import { useEffect, useMemo, useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { ArrowRightLeft } from 'lucide-react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { useAuth } from '../../../context/AuthContext';
import { resolveRoute } from '../../../permissions/registry';
import { errorText, ppc } from '../api';
import { day, Field, Note, PageHeader, qty, todayIso, useLoad } from '../shared';
import { StatusBadge } from '../kit/status';
import { execution, newKey, type TransferDocument, type TransferLineView } from '../execution/api';
import { JobCardModeGuard, jobCardMode } from '../execution/JobCardMaterialMode';
import { BatchCell, type BatchAllocation } from '../kit/BatchSelection';
import { Breadcrumbs } from '../kit/document';

const TONE: Record<string, string> = { 'Not stocked': 'badge-neutral', Ready: 'badge-success', Transferred: 'badge-neutral', 'Partial stock': 'badge-warning', 'No stock': 'badge-danger' };

interface Row { quantity: string; from: string; batches: BatchAllocation[] }

/** The transfer documents of a work order (or of the company) with authorised reversal. */
export function TransferHistory({ workOrderId, onChanged }: { workOrderId?: number; onChanged?: () => void }) {
  const toast = useToast();
  const { hasPermission } = useAuth();
  const route = resolveRoute('/ppc/work-orders');
  const mayReverse = !!route && hasPermission(route.module.key, route.page?.key, 'Edit');
  const docs = useLoad(() => (workOrderId ? execution.transfers(workOrderId) : execution.allTransfers()), `transfers:${workOrderId ?? 'all'}`);
  const [open, setOpen] = useState<number | null>(null);

  async function reverse(d: TransferDocument) {
    const reason = window.prompt(`Reverse ${d.number}? Every line goes back to its source warehouse. Reason (required):`);
    if (!reason?.trim()) return;
    try {
      await execution.reverseTransfer(d.workOrderId, d.id, reason.trim());
      toast.show({ variant: 'success', title: `${d.number} reversed` });
      docs.reload();
      onChanged?.();
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not reversed', description: errorText(err) });
    }
  }

  if (docs.error) return <ErrorState message={docs.error} onRetry={docs.reload} />;
  if (!docs.data) return <LoadingState />;
  if (docs.data.length === 0) return <p className="text-sm text-ink-tertiary px-4 pb-4">No transfer documents yet.</p>;
  return (
    <div className="overflow-x-auto">
      <table className="sheet" data-table="transfer-history">
        <thead><tr><th>Transfer</th><th>Status</th><th>Work order</th><th>Date</th><th>From</th><th>To</th><th>Items</th><th className="num">Quantity</th><th>User</th><th>SAP</th><th /></tr></thead>
        <tbody>{docs.data.map((d) => [
          <tr key={d.id} className="border-b border-border" data-transfer={d.number}>
            <td className="px-3 py-1.5"><button type="button" className="text-brand-600 hover:underline font-medium" onClick={() => setOpen(open === d.id ? null : d.id)}>{d.number}</button>{d.referenceNo && <div className="text-xs text-ink-tertiary">{d.referenceNo}</div>}<div className="text-xs"><Link className="text-ink-tertiary hover:underline" to={`/ppc/material-transfers/${d.id}`}>Open document</Link></div></td>
            <td className="px-3 whitespace-nowrap"><StatusBadge status={d.status} />{d.reversedBy && <div className="text-xs text-ink-tertiary">by {d.reversedBy}: {d.reversalReason}</div>}</td>
            <td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${d.workOrderId}`}>{d.workOrderNumber}</Link></td>
            <td className="px-3">{day(d.transferDate)}</td><td className="px-3">{[...new Set(d.lines.map((l) => l.fromWarehouse))].join(', ')}</td><td className="px-3">{d.toWarehouse}</td>
            <td className="px-3">{d.lines.map((l) => l.itemCode).join(', ')}</td><td className="px-3 num tabular-nums">{qty.format(d.lines.reduce((s, l) => s + l.quantity, 0))}</td><td className="px-3">{d.createdBy}</td>
            <td className="px-3 text-xs">{d.postedToSap ? 'Posted' : <span className="badge-warning" data-sap="not-posted">Portal only – not posted to SAP</span>}</td>
            <td className="px-3">{mayReverse && d.status === 'Posted' && <button className="btn-ghost !py-1 text-danger" onClick={() => reverse(d)}>Reverse</button>}</td>
          </tr>,
          open === d.id && (
            <tr key={`${d.id}-lines`} className="border-b border-border bg-surface-secondary/50"><td colSpan={11} className="px-3 py-2" data-transfer-lines={d.number}>
              <table className="sheet"><thead><tr><th>Item</th><th>Quantity</th><th>From</th><th>To</th><th>Batch</th><th>Line status</th></tr></thead>
                <tbody>{d.lines.map((l) => <tr key={l.movementId}><td className="px-3 py-1">{l.itemCode} <span className="text-xs text-ink-tertiary">{l.itemName}</span></td><td className="px-3 tabular-nums">{qty.format(l.quantity)} {l.uom}</td><td className="px-3">{l.fromWarehouse}</td><td className="px-3">{l.toWarehouse}</td><td className="px-3">{l.batchNo ?? '—'}</td><td className="px-3">{l.status}</td></tr>)}</tbody></table>
              {d.skipped.length > 0 && <p className="text-xs text-warning mt-1">Skipped for short stock: {d.skipped.map((s) => `${s.itemCode} (wanted ${qty.format(s.wanted)}, ${qty.format(s.available)} in ${s.warehouse})`).join('; ')}</p>}
              {d.excessReason && <p className="text-xs mt-1">Excess approved: {d.excessReason}</p>}
              {d.remarks && <p className="text-xs mt-1">Remarks: {d.remarks}</p>}
            </td></tr>
          )
        ])}</tbody>
      </table>
    </div>
  );
}

/**
 * Material Transfer for Manufacture: every component of a released work order to its WIP warehouse in one document. Transfer All proposes the
 * pending quantities and shows a summary first; short components are either waited for or, on explicit confirmation, left out.
 */
export default function PpcMaterialTransferDoc() {
  const id = Number(useParams().id);
  const toast = useToast();
  const { hasPermission } = useAuth();
  const route = resolveRoute('/ppc/work-orders');
  const mayCreate = !!route && hasPermission(route.module.key, route.page?.key, 'Create');
  const order = useLoad(() => execution.order(id), `transfer-order:${id}`);
  const plan = useLoad(() => execution.transferPlan(id), `transfer-plan:${id}`);
  const warehouses = useLoad(() => ppc.warehouses(), 'transfer-whs');
  const [rows, setRows] = useState<Record<string, Row>>({});
  const [toWarehouse, setTo] = useState('');
  const [date, setDate] = useState(todayIso());
  const [reference, setReference] = useState('');
  const [remarks, setRemarks] = useState('');
  const [excessReason, setExcess] = useState('');
  const [review, setReview] = useState(false);
  const [key, setKey] = useState(newKey);   // one key per submission: a double click or a retry is stored once
  const [busy, setBusy] = useState(false);
  const [historyVersion, setHistoryVersion] = useState(0);

  useEffect(() => {
    if (!plan.data) return;
    setTo((t) => t || plan.data!.wipWarehouse || '');
    setRows((r) => Object.fromEntries(plan.data!.lines.map((l) => [l.itemCode, r[l.itemCode] ?? { quantity: '', from: l.sourceWarehouse, batches: [] }])));
  }, [plan.data]);

  const lines = plan.data?.lines ?? [];
  const stockedLines = lines.filter((l) => l.stocked);
  const chosen = useMemo(() => stockedLines.map((l) => ({ l, r: rows[l.itemCode] ?? { quantity: '', from: l.sourceWarehouse, batches: [] } })).filter((x) => Number(x.r.quantity) > 0), [stockedLines, rows]);
  const short = chosen.filter((x) => x.r.from === x.l.sourceWarehouse && Number(x.r.quantity) > x.l.available);
  const excess = chosen.filter((x) => Number(x.r.quantity) > x.l.pending);
  // a transfer moves material from a store into a different (WIP) warehouse
  const wip = plan.data?.wipWarehouse ?? '';
  const same = chosen.filter((x) => !!wip && x.r.from.toUpperCase() === wip.toUpperCase());
  const set = (item: string, patch: Partial<Row>) => { setRows((r) => ({ ...r, [item]: { ...r[item], ...patch } })); setReview(false); };
  /** Batch proposals follow the quantity and do not close the summary; a warehouse change from the batch list does. */
  const setBatches = (item: string, batches: BatchAllocation[], from?: string | null) => { setRows((r) => ({ ...r, [item]: { ...r[item], batches, ...(from ? { from } : {}) } })); if (from) setReview(false); };

  function transferAll() {
    setRows((r) => Object.fromEntries(lines.map((l) => [l.itemCode, { ...(r[l.itemCode] ?? { from: l.sourceWarehouse, batches: [] }), quantity: l.stocked && l.pending > 0 ? String(l.pending) : '' }])));
    setReview(true);
  }

  /** Saves the chosen WIP (and default source) warehouse on the work order, so issue and consumption use it too. */
  async function saveWarehouses() {
    setBusy(true);
    try {
      const order = await execution.order(id);
      await execution.setWarehouses(id, { sourceWarehouse: order.sourceWarehouse, wipWarehouse: toWarehouse || null, scrapWarehouse: order.scrapWarehouse, version: order.version });
      toast.show({ variant: 'success', title: `WIP warehouse ${toWarehouse} set on ${order.number}` });
      plan.reload();
    } catch (err) {
      toast.show({ variant: 'error', title: 'Warehouse not set', description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }

  async function submit(skipShort: boolean) {
    setBusy(true);
    try {
      const doc = await execution.transfer(id, {
        requestKey: key, toWarehouse: plan.data?.wipWarehouse ?? null, transferDate: date || null, referenceNo: reference || null, remarks: remarks || null, excessReason: excessReason || null, skipShort,
        lines: chosen.map(({ l, r }) => ({ itemCode: l.itemCode, quantity: Number(r.quantity), fromWarehouse: r.from || null, batchNo: null, batches: r.batches.length ? r.batches : null }))
      });
      toast.show({ variant: 'success', title: `${doc.number}: ${doc.lines.length} component(s) transferred to ${doc.toWarehouse}`, description: doc.skipped.length ? `Skipped for short stock: ${doc.skipped.map((s) => s.itemCode).join(', ')}` : 'Portal only – not posted to SAP.' });
      setKey(newKey());
      setReview(false);
      setRows({});
      setExcess('');
      plan.reload();
      setHistoryVersion((v) => v + 1);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Nothing was transferred', description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }

  // job card mode: the work order level transfer is closed (the server refuses it too); the job cards move their own material
  if (order.data && jobCardMode(order.data)) return (
    <div className="space-y-4" data-page="material-transfer">
      <Breadcrumbs trail={[{ label: 'Work Orders', to: '/ppc/work-orders' }, { label: order.data.number, to: `/ppc/work-orders/${id}` }, { label: 'Material Transfer' }]} />
      <PageHeader title={`Material Transfer for Manufacture · ${order.data.number}`} subtitle="Job Card-based material"><Link className="btn-secondary" to={`/ppc/work-orders/${id}?tab=${encodeURIComponent('Job Cards')}`}>Back to work order</Link></PageHeader>
      <JobCardModeGuard order={order.data} />
    </div>
  );
  if (plan.error) return <div className="card"><ErrorState message={plan.error} onRetry={plan.reload} /></div>;
  if (!plan.data || order.loading) return <LoadingState />;
  const p = plan.data;
  const readiness = stockedLines.length ? Math.round((stockedLines.reduce((s, l) => s + Math.min(l.transferred, l.required), 0) / Math.max(0.000001, stockedLines.reduce((s, l) => s + l.required, 0))) * 100) : 100;

  return (
    <div className="space-y-4" data-page="material-transfer">
      <Breadcrumbs trail={[{ label: 'Work Orders', to: '/ppc/work-orders' }, { label: p.number, to: `/ppc/work-orders/${id}` }, { label: 'Material Transfer' }]} />
      <PageHeader title={`Material Transfer for Manufacture · ${p.number}`} subtitle={`${p.itemCode} — ${p.itemName ?? ''} · planned ${qty.format(p.quantity)} · ${p.status} · ${readiness}% of the material is in WIP`}>
        <Link className="btn-secondary" to={`/ppc/work-orders/${id}?tab=${encodeURIComponent('Material Transfer')}`}>Back to work order</Link>
      </PageHeader>
      <Note tone="warning">{p.sapNote}</Note>
      {!p.canTransfer && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{p.blocked}</div>}

      <div className="card grid gap-3 sm:grid-cols-2 lg:grid-cols-5">
        <Field label="Default source warehouse"><div className="text-sm">{p.sourceWarehouse ?? 'per component'}</div></Field>
        <Field label="Destination (WIP) warehouse">
          <div className="flex gap-2">
            <select className="ctl w-full" aria-label="WIP warehouse" value={toWarehouse} onChange={(e) => setTo(e.target.value)}>
              <option value="">Choose…</option>{(warehouses.data ?? []).map((w) => <option key={w.code} value={w.code}>{w.code}{w.name ? ` — ${w.name}` : ''}</option>)}
            </select>
            {mayCreate && (p.status === 'Released' || p.status === 'InProgress') && toWarehouse && toWarehouse !== p.wipWarehouse &&
              <button type="button" className="btn-secondary btn-compact whitespace-nowrap" disabled={busy} onClick={saveWarehouses}>{p.wipWarehouse ? 'Change WIP' : 'Set as WIP'}</button>}
          </div>
          {!p.wipWarehouse && <div className="text-xs text-warning mt-1">This work order has no WIP warehouse yet. Choose one and press "Set as WIP".</div>}
        </Field>
        <Field label="Transfer date"><input className="ctl w-full" type="date" aria-label="Transfer date" max={todayIso()} value={date} onChange={(e) => setDate(e.target.value)} /></Field>
        <Field label="Reference"><input className="ctl w-full" aria-label="Transfer reference" maxLength={100} value={reference} onChange={(e) => setReference(e.target.value)} /></Field>
        <Field label="Remarks"><input className="ctl w-full" aria-label="Transfer remarks" maxLength={500} value={remarks} onChange={(e) => setRemarks(e.target.value)} /></Field>
      </div>

      <div className="card p-0 overflow-hidden">
        <div className="flex flex-wrap items-center justify-between gap-2 px-4 py-3">
          <h2 className="font-semibold text-ink-primary flex items-center gap-2"><ArrowRightLeft className="h-4 w-4" /> Components</h2>
          {p.canTransfer && mayCreate && <div className="flex gap-2">
            <button className="btn-secondary" onClick={transferAll} disabled={busy || stockedLines.every((l) => l.pending <= 0)}>Transfer All</button>
            <button className="btn-primary" onClick={() => setReview(true)} disabled={busy || chosen.length === 0}>Review transfer</button>
          </div>}
        </div>
        <div className="overflow-x-auto">
          <table className="sheet" data-table="transfer-lines">
            <thead><tr><th>Item</th><th>Required</th><th>Transferred</th><th>Pending</th><th>In WIP</th><th>Consumed</th><th>Source</th><th>Available</th><th>Readiness</th><th>Transfer now</th><th>UOM</th><th>Batch</th></tr></thead>
            <tbody>{lines.map((l: TransferLineView) => {
              const r = rows[l.itemCode] ?? { quantity: '', from: l.sourceWarehouse, batches: [] };
              const over = Number(r.quantity) > l.pending;
              return (
                <tr key={l.itemCode} className="border-b border-border" data-line={l.itemCode}>
                  <td className="px-3 py-1.5">{l.itemCode}<div className="text-xs text-ink-tertiary">{l.itemName}</div></td>
                  <td className="px-3 tabular-nums">{qty.format(l.required)}</td><td className="px-3 tabular-nums" data-cell="transferred">{qty.format(l.transferred)}</td>
                  <td className="px-3 tabular-nums" data-cell="pending">{qty.format(l.pending)}</td><td className="px-3 tabular-nums">{qty.format(l.inWip)}</td><td className="px-3 tabular-nums">{qty.format(l.consumed)}</td>
                  <td className="px-3"><select className="ctl w-24" aria-label={`Source ${l.itemCode}`} value={r.from} disabled={!p.canTransfer} onChange={(e) => set(l.itemCode, { from: e.target.value })}>{(warehouses.data ?? []).map((w) => <option key={w.code}>{w.code}</option>)}</select></td>
                  <td className="px-3 tabular-nums" data-cell="available">{r.from === l.sourceWarehouse ? qty.format(l.available) : 'checked on save'}</td>
                  <td className="px-3"><span className={TONE[l.readiness] ?? 'badge-neutral'} data-readiness={l.readiness}>{l.readiness}</span></td>
                  <td className="px-3">{!l.stocked ? <span className="text-xs text-ink-tertiary" data-not-stocked>not an inventory item in SAP — nothing to transfer</span> : <><input className={`ctl w-24 ${over ? 'border-warning' : ''}`} type="number" min={0} step="any" aria-label={`Transfer ${l.itemCode}`} disabled={!p.canTransfer} value={r.quantity} onChange={(e) => set(l.itemCode, { quantity: e.target.value })} /></>}
                    {over && <div className="text-xs text-warning">over pending (max {qty.format(l.pending + l.excessRoom)})</div>}
                    {Number(r.quantity) > 0 && wip && r.from.toUpperCase() === wip.toUpperCase() && <div className="text-xs text-danger" data-same-warehouse>source is the WIP warehouse</div>}</td>
                  <td className="px-3">{l.uom}</td>
                  <td className="px-3"><BatchCell itemCode={l.itemCode} itemName={l.itemName} source={l.stocked && r.from ? { kind: 'store', warehouse: r.from } : null} quantity={Number(r.quantity) || 0} value={r.batches}
                    disabled={!p.canTransfer} warehouses={(warehouses.data ?? []).map((w) => w.code)}
                    onChange={(batches, from) => setBatches(l.itemCode, batches, from && from !== r.from ? from : null)} onQuantity={(q) => set(l.itemCode, { quantity: String(q) })} /></td>
                </tr>
              );
            })}
            {lines.length === 0 && <tr><td colSpan={12} className="px-3 py-6 text-center text-sm text-ink-tertiary">This work order has no materials.</td></tr>}</tbody>
          </table>
        </div>
      </div>

      {review && chosen.length > 0 && (
        <section className="card space-y-2 border-2 border-brand-600/40" data-section="transfer-review" aria-label="Transfer summary">
          <h2 className="font-semibold text-ink-primary">Transfer summary</h2>
          {toWarehouse !== (p.wipWarehouse ?? '') && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger" data-section="wip-not-saved">
            The destination {toWarehouse || '(none)'} is not the work order's WIP warehouse ({p.wipWarehouse ?? 'not set'}). Material always goes to the work order's WIP warehouse: press {p.wipWarehouse ? 'Change WIP' : 'Set as WIP'} first, or choose {p.wipWarehouse ?? 'a warehouse'} again.</div>}
          <ul className="text-sm list-disc pl-5">{chosen.map(({ l, r }) => <li key={l.itemCode} data-review={l.itemCode}>{qty.format(Number(r.quantity))} {l.uom} {l.itemCode} from {r.from} to {p.wipWarehouse}{r.batches.length > 0 && <span className="text-ink-secondary" data-review-batches> · batches {r.batches.map((b) => `${b.batchNo} (${qty.format(b.quantity)})`).join(', ')}</span>}{short.some((x) => x.l.itemCode === l.itemCode) ? <b className="text-danger"> — short: only {qty.format(l.available)} available, will be skipped</b> : ''}</li>)}</ul>
          {same.length > 0 && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger" data-section="same-warehouse">
            {same.map((x) => x.l.itemCode).join(', ')}: the source warehouse is the WIP warehouse ({wip}). Choose a different WIP warehouse (and press Change WIP) or a different source.</div>}
          {excess.length > 0 && <Field label="Reason for transferring more than pending (needs approval)"><input className="ctl w-full" aria-label="Excess reason" maxLength={400} value={excessReason} onChange={(e) => setExcess(e.target.value)} /></Field>}
          <div className="flex flex-wrap gap-2">
            {short.length === 0
              ? <button className="btn-primary" disabled={busy || same.length > 0 || toWarehouse !== (p.wipWarehouse ?? '') || (excess.length > 0 && !excessReason.trim())} onClick={() => submit(false)}>Confirm transfer</button>
              : <>
                <button className="btn-primary" disabled={busy || same.length > 0 || toWarehouse !== (p.wipWarehouse ?? '') || short.length === chosen.length || (excess.length > 0 && !excessReason.trim())} onClick={() => submit(true)}>Transfer available components only (skip {short.length})</button>
                <span className="text-sm text-ink-secondary self-center">or lower the quantities, choose another source warehouse, or wait for stock.</span>
              </>}
            <button className="btn-secondary" onClick={() => setReview(false)}>Back to editing</button>
          </div>
        </section>
      )}

      <div className="card p-0 overflow-hidden">
        <h2 className="font-semibold text-ink-primary px-4 py-3">Material transfer history</h2>
        <TransferHistory key={historyVersion} workOrderId={id} onChanged={plan.reload} />
      </div>
    </div>
  );
}

/** All transfer documents of the company. */
export function PpcTransferDocuments() {
  return (
    <div className="space-y-4">
      <PageHeader title="Material Transfers for Manufacture" subtitle="Transfer documents of every work order. Portal only – not posted to SAP." />
      <div className="card p-0 overflow-hidden"><TransferHistory /></div>
    </div>
  );
}
