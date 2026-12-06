import { useState } from 'react';
import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { day, Field, Note, qty, useLoad } from '../shared';
import { newKey, execution, type QualityTemplate, type WorkOrder } from './api';
import { insight } from '../insight/api';
import { DocLink, docNumber } from '../kit/links';
import BatchOrigin from './BatchAllocation';
import { BatchCell, NO_RECEIPT_BATCH, ReceiptBatchFields, type BatchAllocation, type BatchSource, type ReceiptBatchValue } from '../kit/BatchSelection';

const TABS = ['Materials', 'Finished goods', 'Quality', 'Scrap & rework', 'Costing'] as const;
type Tab = (typeof TABS)[number];
const MOVES = ['Transfer', 'Issue', 'Consumption', 'Return'] as const;

export interface Perms { canCreate: boolean; canEdit: boolean; canApprove: boolean }

/** Materials, finished goods, quality, scrap, rework and costing of one work order. Every action goes to the server, which checks it again. */
/** With <c>only</c>, one section without its own tab bar (the work order page has its own tabs). */
export default function WorkOrderPanels({ order, onChanged, perms, only }: { order: WorkOrder; onChanged: () => void; perms: Perms; only?: Tab }) {
  const [chosen, setTab] = useState<Tab>('Materials');
  const tab = only ?? chosen;
  const live = order.status !== 'Draft' && order.status !== 'Cancelled';
  return (
    <div className="card space-y-3" data-panels="work-order">
      {!only && <div role="tablist" aria-label="Work order sections" className="panel p-1 flex flex-wrap gap-1">
        {TABS.map((t) => <button key={t} role="tab" aria-selected={tab === t} type="button" onClick={() => setTab(t)} className={`rounded-lg px-3 py-1.5 text-sm ${tab === t ? 'bg-brand-600 text-white' : 'text-ink-primary hover:bg-surface-tertiary'}`}>{t}</button>)}
      </div>}
      {tab === 'Materials' && <Materials order={order} live={live} perms={perms} onChanged={onChanged} />}
      {tab === 'Finished goods' && <FinishedGoods order={order} live={live} perms={perms} onChanged={onChanged} />}
      {tab === 'Quality' && <Quality order={order} live={live} perms={perms} onChanged={onChanged} />}
      {tab === 'Scrap & rework' && <ScrapRework order={order} live={live} perms={perms} onChanged={onChanged} />}
      {tab === 'Costing' && <Costing order={order} />}
    </div>
  );
}

function useAct(onChanged: () => void) {
  const toast = useToast();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  async function act<T>(work: () => Promise<T>, ok: string, after?: (r: T) => void) {
    setBusy(true);
    setError(null);
    try {
      const r = await work();
      toast.show({ variant: 'success', title: ok });
      after?.(r);
      onChanged();
    } catch (err) {
      setError(errorText(err));
      onChanged();   // a bulk action may have saved some lines before one failed: show what is saved
    } finally {
      setBusy(false);
    }
  }
  return { act, busy, error };
}

// ------------------------------------------------------------------ materials

export function Materials({ order, live, perms, onChanged, initialType }: { order: WorkOrder; live: boolean; perms: Perms; onChanged: () => void; initialType?: (typeof MOVES)[number] }) {
  const [round, setRound] = useState(0);
  const view = useLoad(() => execution.materials(order.id), `wo-materials:${order.id}:${order.version}:${round}`);
  const { act, busy, error } = useAct(() => { setRound((r) => r + 1); onChanged(); });
  const [type, setType] = useState<(typeof MOVES)[number]>(initialType ?? 'Transfer');
  const [item, setItem] = useState('');
  const [quantity, setQuantity] = useState('');
  const [card, setCard] = useState('');
  const [reason, setReason] = useState('');
  const [batches, setBatches] = useState<BatchAllocation[]>([]);
  const [key, setKey] = useState(newKey());

  if (view.loading) return <LoadingState />;
  if (view.error || !view.data) return <ErrorState message={view.error ?? 'Could not load materials.'} onRetry={view.reload} />;
  const row = view.data.materials.find((m) => m.itemCode === item);
  const suggested = row ? { Transfer: row.pendingTransfer, Issue: row.inWip, Consumption: row.issued - row.consumed - row.scrapped, Return: row.inWip }[type] : 0;
  const usesCard = type === 'Issue' || type === 'Consumption';
  const valid = !!item && Number(quantity) > 0 && (type !== 'Return' || reason.trim().length > 0);
  // batches: out of a store for a transfer (and a direct issue), otherwise from what the work order or the job card holds in WIP
  const storeFrom = order.sourceWarehouse ?? order.materials.find((m) => m.itemCode === item)?.warehouse ?? null;
  const batchSource: BatchSource | null = !item || (view.data.notStocked ?? []).includes(item) ? null
    : type === 'Transfer' || (type === 'Issue' && order.skipTransfer) ? (storeFrom ? { kind: 'store', warehouse: storeFrom } : null)
    : { kind: 'wip', workOrderId: order.id, jobCardId: usesCard && card ? Number(card) : null, movement: type };

  return (
    <div className="space-y-3">
      <div className="overflow-x-auto" data-table="material-progress">
        <table className="sheet">
          <thead><tr><th>Material</th><th>Required</th><th>Scrap allowance</th><th>Transferred</th><th>Issued</th><th>Consumed</th><th>Returned</th><th>In WIP</th><th>Remaining</th><th>Variance</th></tr></thead>
          <tbody>{view.data.materials.map((m) => (
            <tr key={m.itemCode} className="border-b border-border" data-material={m.itemCode}>
              <td className="px-3 py-1.5">{m.itemCode}<div className="text-xs text-ink-tertiary">{m.itemName}</div></td>
              <td className="px-3 tabular-nums">{qty.format(m.required)}</td><td className="px-3 tabular-nums">{qty.format(m.scrapAllowance)}</td>
              <td className="px-3 tabular-nums" data-cell="transferred">{qty.format(m.transferred)}</td><td className="px-3 tabular-nums" data-cell="issued">{qty.format(m.issued)}</td>
              <td className="px-3 tabular-nums" data-cell="consumed">{qty.format(m.consumed)}</td><td className="px-3 tabular-nums">{qty.format(m.returned)}</td>
              {(view.data!.notStocked ?? []).includes(m.itemCode)
                ? <td colSpan={3} className="px-3 text-xs text-ink-tertiary" data-not-stocked>not an inventory item in SAP (a charge): not moved or consumed</td>
                : <><td className="px-3 tabular-nums">{qty.format(m.inWip)}</td><td className="px-3 tabular-nums">{qty.format(m.remaining)}</td><td className="px-3 tabular-nums">{qty.format(m.variance)}</td></>}
            </tr>
          ))}</tbody>
        </table>
      </div>
      {!order.wipWarehouse && live && <Note tone="warning">This work order has no WIP warehouse, so material cannot be transferred. Set one before releasing, or edit the draft.</Note>}
      <Note>These movements are recorded in the portal and tied to this work order. Whether SAP stock is also posted depends on the stock adapter; the status of each row below says which.</Note>
      {live && perms.canCreate && (() => {
        const toIssue = view.data.materials.filter((m) => m.inWip > 0 && !(view.data!.notStocked ?? []).includes(m.itemCode)).map((m) => ({ itemCode: m.itemCode, quantity: m.inWip }));
        const toConsume = view.data.materials.filter((m) => m.issued - m.consumed - m.scrapped > 0).map((m) => ({ itemCode: m.itemCode, quantity: m.issued - m.consumed - m.scrapped }));
        const bulk = (movementType: 'Issue' | 'Consumption', lines: { itemCode: string; quantity: number }[]) => {
          const list = lines.map((l) => `${qty.format(l.quantity)} ${l.itemCode}`).join(', ');
          if (!window.confirm(`${movementType === 'Issue' ? 'Issue to production' : 'Record as consumed'}: ${list}. Portal only – not posted to SAP.`)) return;
          void act(async () => {
            const r = await execution.bulkMove(order.id, { requestKey: key, movementType, lines, reason: null });
            setKey(newKey());
            if (r.failed.length) throw new Error(`${r.saved.length} saved; not saved: ${r.failed.map((f) => `${f.itemCode}: ${f.message}`).join(' ')}`);
            return r;
          }, `${movementType === 'Issue' ? 'Issued' : 'Consumed'}: ${lines.length} component(s)`);
        };
        return (
          <div className="panel p-3 flex flex-wrap items-center gap-2 text-sm" data-section="bulk-moves">
            <span className="mr-auto">All components at once: issue what is in WIP to production, then record what production used.</span>
            <button type="button" className="btn-secondary" disabled={busy || toIssue.length === 0} title={toIssue.length ? undefined : 'Nothing is waiting in WIP'} onClick={() => bulk('Issue', toIssue)}>Issue all in WIP ({toIssue.length})</button>
            <button type="button" className="btn-secondary" disabled={busy || toConsume.length === 0} title={toConsume.length ? undefined : 'Nothing is issued and unused'} onClick={() => bulk('Consumption', toConsume)}>Consume all issued ({toConsume.length})</button>
          </div>
        );
      })()}
      {live && perms.canCreate && (
        <form className="panel p-3 grid gap-3 sm:grid-cols-2 lg:grid-cols-6 items-end" aria-label="New material movement" onSubmit={(e) => {
          e.preventDefault();
          void act(() => execution.move(order.id, { requestKey: key, movementType: type, itemCode: item, quantity: Number(quantity), fromWarehouse: null, toWarehouse: null, jobCardId: usesCard && card ? Number(card) : null, batchNo: null, batches: batches.length ? batches : null, reason: reason || null }),
            `${type} saved`, () => { setQuantity(''); setReason(''); setBatches([]); setKey(newKey()); });
        }}>
          <Field label="Movement"><select className="ctl w-full" aria-label="Movement type" value={type} onChange={(e) => setType(e.target.value as (typeof MOVES)[number])}>{MOVES.map((m) => <option key={m}>{m}</option>)}</select></Field>
          <Field label="Material"><select className="ctl w-full" aria-label="Material" value={item} onChange={(e) => setItem(e.target.value)}><option value="">Choose…</option>{view.data.materials.map((m) => <option key={m.itemCode} value={m.itemCode}>{m.itemCode}</option>)}</select></Field>
          <Field label={`Quantity${row && suggested > 0 ? ` (up to ${qty.format(suggested)})` : ''}`}><input className="ctl w-full" aria-label="Movement quantity" type="number" min={0} step="any" value={quantity} onChange={(e) => setQuantity(e.target.value)} /></Field>
          {usesCard && order.jobCards.length > 0 && <Field label="Job card"><select className="ctl w-full" aria-label="Job card" value={card} onChange={(e) => setCard(e.target.value)}><option value="">Work order</option>{order.jobCards.filter((c) => c.status !== 'Cancelled' && c.status !== 'Completed').map((c) => <option key={c.id} value={c.id}>{c.number} step {c.sequence}</option>)}</select></Field>}
          {item && <Field label="Batches"><BatchCell key={`${type}:${item}:${card}`} itemCode={item} source={batchSource} quantity={Number(quantity) || 0} value={batches} onChange={(a) => setBatches(a)} onQuantity={(q) => setQuantity(String(q))} /></Field>}
          {type === 'Return' && <Field label="Reason"><input className="ctl w-full" aria-label="Return reason" value={reason} maxLength={400} onChange={(e) => setReason(e.target.value)} /></Field>}
          <button className="btn-primary" disabled={busy || !valid}>{busy ? 'Saving…' : `Save ${type.toLowerCase()}`}</button>
        </form>
      )}
      {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
      <div className="overflow-x-auto" data-table="movements">
        <table className="sheet">
          <thead><tr><th>Date</th><th>Type</th><th>Material</th><th>Quantity</th><th>From</th><th>To</th><th>Batch</th><th>SAP</th><th>By</th><th /></tr></thead>
          <tbody>
            {view.data.movements.length === 0 && <tr><td colSpan={10} className="px-3 py-4 text-center text-sm text-ink-tertiary">No movements yet.</td></tr>}
            {view.data.movements.map((m) => (
              <tr key={m.id} className={`border-b border-border ${m.status === 'Reversed' ? 'line-through text-ink-tertiary' : ''}`} data-movement={m.id}>
                <td className="px-3 py-1.5">{day(m.movementDate)}</td><td className="px-3">{m.movementType}</td><td className="px-3">{m.itemCode}</td><td className="px-3 tabular-nums">{qty.format(m.quantity)}</td>
                <td className="px-3">{m.fromWarehouse ?? '—'}</td><td className="px-3">{m.toWarehouse ?? '—'}</td><td className="px-3" data-cell="batch">{m.batchNo ? <Link className="text-brand-600 hover:underline" to={`/ppc/batch-trace?batch=${encodeURIComponent(m.batchNo)}&item=${encodeURIComponent(m.itemCode)}`}>{m.batchNo}</Link> : '—'}</td><td className="px-3">{m.movementType === 'Issue' ? 'internal' : m.sapStatus === 'Posted' ? 'Posted' : 'Not posted'}</td><td className="px-3">{m.createdBy}</td>
                <td className="px-3">{m.status === 'Reversed' ? `Reversed: ${m.reversalReason}` : m.transferId ? <Link className="text-brand-600 hover:underline text-xs" to={`/ppc/work-orders/${order.id}/transfer`} title="A transfer document is reversed as a whole, on the transfer page">{m.transferNumber}: reverse the document</Link> : perms.canApprove ? <button className="btn-ghost !py-1 text-danger" disabled={busy} onClick={() => { const why = window.prompt('Why is this movement reversed?'); if (why?.trim()) void act(() => execution.reverseMove(order.id, m.id, why), 'Movement reversed'); }}>Reverse</button> : '—'}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}

// ------------------------------------------------------------------ finished goods

export function FinishedGoods({ order, live, perms, onChanged }: { order: WorkOrder; live: boolean; perms: Perms; onChanged: () => void }) {
  const [round, setRound] = useState(0);
  const receipts = useLoad(() => execution.receipts(order.id), `wo-receipts:${order.id}:${order.version}:${round}`);
  const overview = useLoad(() => execution.quality(order.id), `wo-fg-quality:${order.id}:${order.version}:${round}`);
  const { act, busy, error } = useAct(() => { setRound((r) => r + 1); onChanged(); });
  const [loss, setLoss] = useState<Record<string, string>>({});
  const [rb, setRb] = useState<ReceiptBatchValue>(NO_RECEIPT_BATCH);
  const [originOf, setOriginOf] = useState<number | null>(null);
  if (receipts.loading) return <LoadingState />;
  if (receipts.error) return <ErrorState message={receipts.error} onRetry={receipts.reload} />;
  const lossInput = (key: string, max: number) => (
    <label className="flex items-center gap-1 text-xs text-ink-secondary" title="Quantity lost in processing (evaporation, trimming). It is not received and is recorded on the receipt.">Process loss
      <input className="ctl w-20 !py-0.5" type="number" min={0} max={max} step="any" aria-label="Process loss" value={loss[key] ?? ''} onChange={(e) => setLoss((l) => ({ ...l, [key]: e.target.value }))} />
    </label>
  );
  const lossOf = (key: string) => Number(loss[key] || 0);
  const live_ = (receipts.data ?? []).filter((r) => r.status === 'Posted');
  const last = [...order.operations].reverse().find((o) => o.mandatory) ?? order.operations[order.operations.length - 1];
  const reportsToReceive = order.reports.filter((r) => !r.reversedAt && r.goodQty > 0 && (!last || r.operationRowId === last.id) && !live_.some((x) => x.reportId === r.id));
  // batch-managed finished goods: the batch fields below apply to the receipt pressed next
  const batchOk = !rb.batchMode || !!rb.batchNo?.trim();
  const batchBody = { batchNo: rb.batchNo?.trim() || null, batchMode: rb.batchMode, batchManufacturingDate: rb.batchManufacturingDate, batchExpiryDate: rb.batchExpiryDate };
  const afterReceipt = () => setRb({ ...NO_RECEIPT_BATCH, batchMode: rb.batchMode });
  const reworkToReceive = (overview.data?.rework ?? []).filter((w) => w.status === 'Completed' && w.goodQty > 0 && !live_.some((x) => x.reworkId === w.id));

  return (
    <div className="space-y-3">
      {live && perms.canCreate && (reportsToReceive.length > 0 || reworkToReceive.length > 0) && (
        <div className="panel p-3 space-y-2" data-section="to-receive">
          <h3 className="text-sm font-semibold text-ink-primary">Ready to receive into {order.warehouse}</h3>
          {order.warehouse && <ReceiptBatchFields itemCode={order.itemCode} warehouse={order.warehouse} value={rb} onChange={setRb} />}
          {reportsToReceive.map((r) => <div key={`r${r.id}`} className="flex flex-wrap items-center gap-3 text-sm" data-receive-report={r.id}><span>Production {day(r.productionDate)}: {qty.format(r.goodQty)} good</span>{lossInput(`r${r.id}`, r.goodQty)}<button className="btn-secondary btn-compact" disabled={busy || !batchOk || lossOf(`r${r.id}`) < 0 || lossOf(`r${r.id}`) >= r.goodQty} onClick={() => void act(() => execution.receive(order.id, { requestKey: newKey(), reportId: r.id, reworkId: null, warehouse: null, ...batchBody, processLossQty: lossOf(`r${r.id}`) }), lossOf(`r${r.id}`) > 0 ? `Received ${qty.format(r.goodQty - lossOf(`r${r.id}`))}; process loss ${qty.format(lossOf(`r${r.id}`))}` : 'Finished goods received', afterReceipt)}>Receive</button></div>)}
          {reworkToReceive.map((w) => <div key={`w${w.id}`} className="flex items-center gap-3 text-sm"><span>{w.number}: {qty.format(w.goodQty)} recovered</span><button className="btn-secondary btn-compact" disabled={busy || !batchOk} onClick={() => void act(() => execution.receive(order.id, { requestKey: newKey(), reportId: null, reworkId: w.id, warehouse: null, ...batchBody }), 'Finished goods received', afterReceipt)}>Receive</button></div>)}
        </div>
      )}
      {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
      <div className="overflow-x-auto" data-table="receipts">
        <table className="sheet">
          <thead><tr><th>Receipt</th><th>Date</th><th>Source</th><th>Quantity</th><th>Process loss</th><th>Warehouse</th><th>Batch</th><th>Unit cost</th><th>Total cost</th><th>Quality</th><th>SAP</th><th /></tr></thead>
          <tbody>
            {(receipts.data ?? []).length === 0 && <tr><td colSpan={12} className="px-3 py-4 text-center text-sm text-ink-tertiary">Nothing received yet. Each production report (or recovered rework) is received once.</td></tr>}
            {(receipts.data ?? []).map((r) => (
              <tr key={r.id} className={`border-b border-border ${r.status === 'Reversed' ? 'line-through text-ink-tertiary' : ''}`}>
                <td className="px-3 py-1.5"><DocLink value={docNumber('FG', r.id)} /></td><td className="px-3">{day(r.receiptDate)}</td><td className="px-3">{r.reportId ? <DocLink value={docNumber('PE', r.reportId)} /> : <DocLink value={docNumber('RW', r.reworkId ?? 0)} />}</td><td className="px-3 tabular-nums">{qty.format(r.quantity)}</td><td className="px-3 tabular-nums" data-cell="process-loss">{qty.format(r.processLossQty ?? 0)}</td><td className="px-3">{r.warehouse}</td><td className="px-3" data-cell="batch">{r.batchNo ? <Link className="text-brand-600 hover:underline" to={`/ppc/batch-trace?batch=${encodeURIComponent(r.batchNo)}&item=${encodeURIComponent(r.itemCode)}`}>{r.batchNo}</Link> : '—'}{r.batchIsNew && <span className="badge-neutral ml-1">new</span>}{r.batchExpiryDate && <div className="text-[11px] text-ink-tertiary">expires {day(r.batchExpiryDate)}</div>}</td>
                <td className="px-3 tabular-nums">{qty.format(r.unitCost)}</td><td className="px-3 tabular-nums">{qty.format(r.totalCost)}</td><td className="px-3">{r.qualityStatus}</td><td className="px-3">{r.sapStatus === 'Posted' ? 'Posted' : 'Not posted'}</td>
                <td className="px-3 whitespace-nowrap">{r.batchNo && <button className="btn-ghost !py-1" type="button" data-action="batch-origin" onClick={() => setOriginOf(originOf === r.id ? null : r.id)}>Batch origin</button>}{r.status === 'Reversed' ? `Reversed: ${r.reversalReason}` : perms.canApprove ? <button className="btn-ghost !py-1 text-danger" disabled={busy} onClick={() => { const why = window.prompt('Why is this receipt reversed?'); if (why?.trim()) void act(() => execution.reverseReceipt(order.id, r.id, why), 'Receipt reversed'); }}>Reverse</button> : '—'}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {originOf !== null && <BatchOrigin workOrderId={order.id} receiptId={originOf} canCreate={perms.canCreate} canApprove={perms.canApprove} onClose={() => setOriginOf(null)} />}
    </div>
  );
}

// ------------------------------------------------------------------ quality

export function Quality({ order, live, perms, onChanged }: { order: WorkOrder; live: boolean; perms: Perms; onChanged: () => void }) {
  const [round, setRound] = useState(0);
  const templates = useLoad(() => execution.templates({ status: 'Active', pageSize: 200 }), 'wo-quality-templates');
  const inspections = useLoad(() => execution.inspections({ workOrderId: order.id, pageSize: 50 }), `wo-inspections:${order.id}:${order.version}:${round}`);
  const { act, busy, error } = useAct(() => { setRound((r) => r + 1); onChanged(); });
  const [templateId, setTemplateId] = useState('');
  const [detail, setDetail] = useState<QualityTemplate | null>(null);
  const [operation, setOperation] = useState('');
  const [item, setItem] = useState('');
  const [sample, setSample] = useState('1');
  const [values, setValues] = useState<Record<number, string>>({});

  async function pick(id: string) {
    setTemplateId(id);
    setValues({});
    setDetail(id ? await execution.template(Number(id)).catch(() => null) : null);
  }
  const inProcess = detail?.inspectionType === 'InProcess';
  const incoming = detail?.inspectionType === 'Incoming';
  const ready = !!detail && Number(sample) > 0 && (!inProcess || !!operation) && (!incoming || !!item) && detail.params.every((p) => values[p.position] !== undefined && values[p.position] !== '');

  return (
    <div className="space-y-3">
      {live && perms.canCreate && (
        <form className="panel p-3 space-y-3" aria-label="New inspection" onSubmit={(e) => {
          e.preventDefault();
          if (!detail) return;
          const card = inProcess ? order.jobCards.find((c) => String(c.operationRowId) === operation && c.status !== 'Cancelled') : undefined;
          void act(() => execution.inspect(order.id, {
            requestKey: newKey(), templateId: detail.id, jobCardId: card?.id ?? null, operationRowId: inProcess ? Number(operation) : null, itemCode: incoming ? item : null, sampleQty: Number(sample), remarks: null,
            results: detail.params.map((p) => ({ position: p.position, actualValue: p.paramType === 'Numeric' ? Number(values[p.position]) : null, passed: p.paramType === 'PassFail' ? values[p.position] === 'pass' : null }))
          }), 'Inspection saved', () => { setValues({}); });
        }}>
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
            <Field label="Template"><select className="ctl w-full" aria-label="Inspection template" value={templateId} onChange={(e) => void pick(e.target.value)}><option value="">Choose…</option>{(templates.data?.items ?? []).map((t) => <option key={t.id} value={t.id}>{t.code} — {t.inspectionType}</option>)}</select></Field>
            {inProcess && <Field label="Operation"><select className="ctl w-full" aria-label="Inspected operation" value={operation} onChange={(e) => setOperation(e.target.value)}><option value="">Choose…</option>{order.operations.map((o) => <option key={o.id} value={o.id}>{o.sequence} {o.operationName}{o.qualityCheck ? ' (quality required)' : ''}</option>)}</select></Field>}
            {incoming && <Field label="Material"><select className="ctl w-full" aria-label="Inspected material" value={item} onChange={(e) => setItem(e.target.value)}><option value="">Choose…</option>{order.materials.map((m) => <option key={m.itemCode}>{m.itemCode}</option>)}</select></Field>}
            <Field label="Sample quantity"><input className="ctl w-full" aria-label="Sample quantity" type="number" min={0} step="any" value={sample} onChange={(e) => setSample(e.target.value)} /></Field>
          </div>
          {detail && (
            <table className="sheet" data-table="inspection-parameters">
              <thead><tr><th>Parameter</th><th>Target</th><th>Range</th><th>Result</th></tr></thead>
              <tbody>{detail.params.map((p) => (
                <tr key={p.position} className="border-b border-border">
                  <td className="px-3 py-1.5">{p.name}</td><td className="px-3 tabular-nums">{p.targetValue ?? '—'} {p.unit}</td><td className="px-3 text-xs">{p.paramType === 'Numeric' ? `${p.minValue ?? '…'} to ${p.maxValue ?? '…'}` : 'Pass or fail'}</td>
                  <td className="px-3">{p.paramType === 'Numeric'
                    ? <input className="ctl w-28" aria-label={`Result ${p.name}`} type="number" step="any" value={values[p.position] ?? ''} onChange={(e) => setValues({ ...values, [p.position]: e.target.value })} />
                    : <select className="ctl w-28" aria-label={`Result ${p.name}`} value={values[p.position] ?? ''} onChange={(e) => setValues({ ...values, [p.position]: e.target.value })}><option value="">Choose…</option><option value="pass">Pass</option><option value="fail">Fail</option></select>}</td>
                </tr>
              ))}</tbody>
            </table>
          )}
          <button className="btn-primary" disabled={busy || !ready}>{busy ? 'Saving…' : 'Save inspection'}</button>
          <span className="ml-3 text-xs text-ink-tertiary">The result (passed or failed) is worked out from the template limits.</span>
        </form>
      )}
      {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
      <div className="overflow-x-auto" data-table="inspections">
        <table className="sheet">
          <thead><tr><th>Inspection</th><th>Type</th><th>Scope</th><th>Sample</th><th>Result</th><th>Inspector</th><th>When</th></tr></thead>
          <tbody>
            {(inspections.data?.items ?? []).length === 0 && <tr><td colSpan={7} className="px-3 py-4 text-center text-sm text-ink-tertiary">No inspections yet.</td></tr>}
            {(inspections.data?.items ?? []).map((i) => (
              <tr key={i.id} className="border-b border-border" data-inspection={i.id}>
                <td className="px-3 py-1.5">{i.number}<div className="text-xs text-ink-tertiary">{i.templateName}</div></td><td className="px-3">{i.inspectionType}</td>
                <td className="px-3">{i.operationRowId ? `Step ${order.operations.find((o) => o.id === i.operationRowId)?.sequence ?? ''}` : i.itemCode}</td><td className="px-3 tabular-nums">{qty.format(i.sampleQty)}</td>
                <td className="px-3"><span className={i.status === 'Passed' ? 'badge-success' : 'badge-danger'}>{i.status}</span></td><td className="px-3">{i.inspectorName}</td><td className="px-3">{day(i.inspectedAt)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}

// ------------------------------------------------------------------ scrap and rework

export function ScrapRework({ order, live, perms, onChanged }: { order: WorkOrder; live: boolean; perms: Perms; onChanged: () => void }) {
  const [round, setRound] = useState(0);
  const overview = useLoad(() => execution.quality(order.id), `wo-scrap:${order.id}:${order.version}:${round}`);
  const { act, busy, error } = useAct(() => { setRound((r) => r + 1); onChanged(); });
  const [kind, setKind] = useState('Product');
  const [item, setItem] = useState('');
  const [quantity, setQuantity] = useState('');
  const [reason, setReason] = useState('');
  const [rwQuantity, setRwQuantity] = useState('');
  const [rwReason, setRwReason] = useState('');
  const [batch, setBatch] = useState('');
  const [rwBatch, setRwBatch] = useState('');
  if (overview.loading) return <LoadingState />;
  if (overview.error || !overview.data) return <ErrorState message={overview.error ?? 'Could not load.'} onRetry={overview.reload} />;
  const o = overview.data;
  const tile = (label: string, value: number, key: string) => <div className="panel p-3"><div className="ctl-label">{label}</div><div className="text-lg font-semibold tabular-nums" data-pool={key}>{qty.format(value)}</div></div>;

  return (
    <div className="space-y-3">
      <div className="grid gap-3 grid-cols-2 md:grid-cols-4">{tile('Rejected', o.pool.rejected, 'rejected')}{tile('Scrapped', o.pool.scrapped, 'scrapped')}{tile('In rework', o.pool.inRework, 'rework')}{tile('Still open', o.pool.open, 'open')}</div>
      <Note>Every rejected unit is scrapped or sent to rework once. Recovered units count as good output of this work order.</Note>
      {live && perms.canCreate && (
        <div className="grid gap-3 lg:grid-cols-2">
          <form className="panel p-3 grid gap-3 sm:grid-cols-2 items-end" aria-label="New scrap entry" onSubmit={(e) => { e.preventDefault(); void act(() => execution.scrap(order.id, { requestKey: newKey(), kind, itemCode: kind === 'Material' ? item : null, quantity: Number(quantity), reason, batchNo: kind === 'Material' && batch.trim() ? batch.trim() : null }), 'Scrap saved', () => { setQuantity(''); setReason(''); setBatch(''); }); }}>
            <Field label="Scrap"><select className="ctl w-full" aria-label="Scrap kind" value={kind} onChange={(e) => setKind(e.target.value)}><option value="Product">Rejected finished units</option><option value="Material">Material lost at an operation</option></select></Field>
            {kind === 'Material' && <Field label="Material"><select className="ctl w-full" aria-label="Scrap material" value={item} onChange={(e) => setItem(e.target.value)}><option value="">Choose…</option>{order.materials.map((m) => <option key={m.itemCode}>{m.itemCode}</option>)}</select></Field>}
            {kind === 'Material' && <Field label="Batch (leave empty if not tracked)"><input className="ctl w-full" aria-label="Scrap batch" maxLength={36} value={batch} onChange={(e) => setBatch(e.target.value)} /></Field>}
            <Field label="Quantity"><input className="ctl w-full" aria-label="Scrap quantity" type="number" min={0} step="any" value={quantity} onChange={(e) => setQuantity(e.target.value)} /></Field>
            <Field label="Reason"><input className="ctl w-full" aria-label="Scrap reason" maxLength={400} value={reason} onChange={(e) => setReason(e.target.value)} /></Field>
            <button className="btn-primary" disabled={busy || !(Number(quantity) > 0) || !reason.trim() || (kind === 'Material' && !item)}>Save scrap</button>
          </form>
          <form className="panel p-3 grid gap-3 sm:grid-cols-2 items-end" aria-label="New rework order" onSubmit={(e) => { e.preventDefault(); void act(() => execution.rework(order.id, { quantity: Number(rwQuantity), reason: rwReason, instructions: null, batchNo: rwBatch.trim() || null }), 'Rework order created', () => { setRwQuantity(''); setRwReason(''); setRwBatch(''); }); }}>
            <Field label="Send to rework (units)"><input className="ctl w-full" aria-label="Rework quantity" type="number" min={0} step="any" value={rwQuantity} onChange={(e) => setRwQuantity(e.target.value)} /></Field>
            <Field label="Batch (optional)"><input className="ctl w-full" aria-label="Rework batch" maxLength={36} value={rwBatch} onChange={(e) => setRwBatch(e.target.value)} /></Field>
            <Field label="Reason"><input className="ctl w-full" aria-label="Rework reason" maxLength={400} value={rwReason} onChange={(e) => setRwReason(e.target.value)} /></Field>
            <button className="btn-primary" disabled={busy || !(Number(rwQuantity) > 0) || !rwReason.trim()}>Create rework order</button>
          </form>
        </div>
      )}
      {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
      <div className="overflow-x-auto" data-table="rework">
        <table className="sheet">
          <thead><tr><th>Rework</th><th>Units</th><th>Batch</th><th>Reason</th><th>Status</th><th>Recovered</th><th>Scrapped</th><th /></tr></thead>
          <tbody>
            {o.rework.length === 0 && <tr><td colSpan={8} className="px-3 py-4 text-center text-sm text-ink-tertiary">No rework orders.</td></tr>}
            {o.rework.map((w) => (
              <tr key={w.id} className="border-b border-border" data-rework={w.id}>
                <td className="px-3 py-1.5">{w.number}</td><td className="px-3 tabular-nums">{qty.format(w.quantity)}</td><td className="px-3" data-cell="rework-batch">{w.batchNo ?? '—'}{w.resultBatchNo && <div className="text-[11px] text-ink-tertiary">result {w.resultBatchNo}</div>}</td><td className="px-3">{w.reason}</td><td className="px-3">{w.status}</td>
                <td className="px-3 tabular-nums">{qty.format(w.goodQty)}</td><td className="px-3 tabular-nums">{qty.format(w.scrapQty)}</td>
                <td className="px-3 space-x-1 whitespace-nowrap">{perms.canEdit && w.status === 'Draft' && <button className="btn-ghost !py-1" disabled={busy} onClick={() => void act(() => execution.moveRework(order.id, w.id, { to: 'InProgress', version: w.version, goodQty: 0, scrapQty: 0, reason: null }), 'Rework started')}>Start</button>}
                  {perms.canEdit && w.status === 'InProgress' && <button className="btn-ghost !py-1" disabled={busy} onClick={() => { const good = window.prompt(`How many of the ${qty.format(w.quantity)} units were recovered?`); if (good === null) return; const g = Number(good); if (!(g >= 0 && g <= w.quantity)) return; void act(() => execution.moveRework(order.id, w.id, { to: 'Completed', version: w.version, goodQty: g, scrapQty: w.quantity - g, reason: null }), 'Rework completed'); }}>Complete</button>}
                  {perms.canEdit && (w.status === 'Draft' || w.status === 'InProgress') && <button className="btn-ghost !py-1 text-danger" disabled={busy} onClick={() => { const why = window.prompt('Why is this rework cancelled?'); if (why?.trim()) void act(() => execution.moveRework(order.id, w.id, { to: 'Cancelled', version: w.version, goodQty: 0, scrapQty: 0, reason: why }), 'Rework cancelled'); }}>Cancel</button>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <div className="overflow-x-auto" data-table="scrap">
        <table className="sheet">
          <thead><tr><th>Date</th><th>Kind</th><th>Item</th><th>Batch</th><th>Quantity</th><th>Reason</th><th>Value</th><th>SAP</th><th /></tr></thead>
          <tbody>
            {o.scrap.length === 0 && <tr><td colSpan={9} className="px-3 py-4 text-center text-sm text-ink-tertiary">No scrap entries.</td></tr>}
            {o.scrap.map((s) => (
              <tr key={s.id} className={`border-b border-border ${s.status === 'Reversed' ? 'line-through text-ink-tertiary' : ''}`}>
                <td className="px-3 py-1.5">{day(s.scrapDate)}</td><td className="px-3">{s.kind}</td><td className="px-3">{s.itemCode}</td><td className="px-3" data-cell="scrap-batch">{s.batchNo ? <Link className="text-brand-600 hover:underline" to={`/ppc/batch-trace?batch=${encodeURIComponent(s.batchNo)}&item=${encodeURIComponent(s.itemCode)}`}>{s.batchNo}</Link> : s.batchAllocation === 'Unallocated' ? <span className="badge-warning" title="Material scrap with no batch recorded: never assigned to a batch automatically">Unallocated</span> : '—'}</td><td className="px-3 tabular-nums">{qty.format(s.quantity)}</td><td className="px-3">{s.reason}</td>
                <td className="px-3 tabular-nums">{qty.format(s.amount)}</td><td className="px-3">{s.sapStatus === 'Posted' ? 'Posted' : 'Not posted'}</td>
                <td className="px-3">{s.status === 'Posted' && perms.canApprove ? <button className="btn-ghost !py-1 text-danger" disabled={busy} onClick={() => { const why = window.prompt('Why is this scrap entry reversed?'); if (why?.trim()) void act(() => execution.reverseScrap(order.id, s.id, why), 'Scrap reversed'); }}>Reverse</button> : s.status === 'Reversed' ? 'Reversed' : '—'}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}

// ------------------------------------------------------------------ costing

function Costing({ order }: { order: WorkOrder }) {
  const materials = order.materials.filter((m) => m.requiredQty > 0);
  const materialCost = materials.reduce((s, m) => s + m.requiredQty * m.rate, 0);
  const scrapCost = materials.reduce((s, m) => s + m.requiredQty * (m.scrapPercent / 100) * m.rate, 0);
  const operationCost = order.operations.reduce((s, o) => s + (o.plannedMinutes / 60) * (o.hourRate ?? 0), 0);
  const total = materialCost + scrapCost + operationCost;
  return (
    <div className="space-y-3" data-panel="costing">
      <p className="text-sm text-ink-secondary">Planned cost from the BOM copy saved with this work order{order.bomRef ? <> (<Link className="text-brand-600 hover:underline" to={order.bomSource === 'SAP' ? `/ppc/bom/sap/${encodeURIComponent(order.bomRef)}` : `/ppc/bom/portal`}>{order.bomSource} {order.bomRef}{order.bomVersion ? ` v${order.bomVersion}` : ''}</Link>)</> : ''}. It does not change when the BOM changes.</p>
      <div className="grid gap-3 grid-cols-2 md:grid-cols-5">
        {([['Material', materialCost], ['Scrap allowance', scrapCost], ['Operations', operationCost], ['Total', total], ['Per unit', order.quantity ? total / order.quantity : 0]] as const).map(([k, v]) => <div key={k} className="panel p-3"><div className="ctl-label">{k}</div><div className="text-lg font-semibold tabular-nums">{qty.format(Math.round(v * 100) / 100)}</div></div>)}
      </div>
      {materials.some((m) => m.rate === 0) && <Note tone="warning">Some materials have no rate, so the cost is understated.</Note>}
    </div>
  );
}

const READY_TONE: Record<string, string> = { Ready: 'badge-success', Waiting: 'badge-warning', Done: 'badge-neutral', Blocked: 'badge-danger' };

/** Which operations can take work now, and why the others cannot: the same rule that stops a card from starting and material from being used too early. */
export function Readiness({ order }: { order: WorkOrder }) {
  const rows = useLoad(() => insight.readiness(order.id), `readiness:${order.id}:${order.version}`);
  if (rows.error) return <div className="card"><ErrorState message={`Operation readiness could not be read: ${rows.error}`} onRetry={rows.reload} /></div>;
  if (rows.loading || !rows.data || rows.data.length === 0) return null;
  return (
    <div className="card p-0 overflow-x-auto" data-section="readiness">
      <h2 className="font-semibold text-ink-primary px-4 py-3">Operation readiness</h2>
      <table className="sheet" data-table="readiness">
        <thead><tr><th>Step</th><th>Operation</th><th>State</th><th>Handed over</th><th>Pending</th><th>Open job cards</th><th>Why not</th></tr></thead>
        <tbody>{rows.data.map((r) => (
          <tr key={r.operationRowId} className="border-b border-border" data-readiness={r.sequence}>
            <td className="px-3 py-1.5">{r.sequence}</td><td className="px-3">{r.operationName}</td><td className="px-3"><span className={READY_TONE[r.state] ?? 'badge-neutral'}>{r.state}</span></td>
            <td className="px-3 tabular-nums">{qty.format(r.availableQty)}</td><td className="px-3 tabular-nums">{qty.format(r.pendingQty)}</td><td className="px-3 tabular-nums">{r.openCards}</td><td className="px-3 text-xs">{r.reason ?? '—'}</td>
          </tr>
        ))}</tbody>
      </table>
    </div>
  );
}
