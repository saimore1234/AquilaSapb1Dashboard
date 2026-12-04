import { useState } from 'react';
import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { day, qty, useLoad } from '../shared';
import { StatusBadge } from '../kit/status';
import { newKey, type WorkOrder } from './api';
import { jobCards, type CardMaterialBalance, type CardMaterialView } from './jobCardApi';
import { BatchCell, type BatchAllocation } from '../kit/BatchSelection';

/** The exact text shown wherever a work order level material action is closed because material moves against job cards. */
export const JOB_CARD_MODE_MESSAGE = 'Material transfer is configured against Job Cards for this Work Order. Please open the relevant Job Card to perform material transfer.';

/** True when the work order moves material against its job cards (transfer to WIP not skipped). */
export const jobCardMode = (o: Pick<WorkOrder, 'transferAgainst' | 'skipTransfer'> | null | undefined) => !!o && o.transferAgainst === 'JobCard' && !o.skipTransfer;

/** Replaces every work order level material action of a job card mode work order. The backend refuses these actions too. */
export function JobCardModeGuard({ order }: { order: Pick<WorkOrder, 'id' | 'number'> }) {
  return (
    <div role="alert" data-guard="job-card-mode" className="rounded-lg border border-warning/40 bg-warning-bg px-4 py-3 text-sm text-warning space-y-2">
      <p className="font-medium">{JOB_CARD_MODE_MESSAGE}</p>
      <p><Link className="text-brand-600 hover:underline font-medium" to={`/ppc/job-cards?workOrder=${encodeURIComponent(order.number)}`}>Open the job cards of {order.number}</Link></p>
    </div>
  );
}

/** A small indicator for headers: how this work order handles material. */
export function MaterialModeBadge({ order }: { order: Pick<WorkOrder, 'transferAgainst' | 'skipTransfer'> }) {
  const label = order.skipTransfer ? 'Material: direct issue (no WIP transfer)' : order.transferAgainst === 'JobCard' ? 'Material: Job Card-based' : 'Material: Work Order-based';
  return <span data-material-mode={order.skipTransfer ? 'SkipTransfer' : order.transferAgainst ?? 'WorkOrder'} className="badge-neutral whitespace-nowrap">{label}</span>;
}

const sum = (lines: CardMaterialBalance[], f: (l: CardMaterialBalance) => number) => lines.filter((l) => l.stocked).reduce((s, l) => s + f(l), 0);

/** Work order view in job card mode: every card with its material readiness, totals and a way into the card. */
export function JobCardMaterialSummary({ order }: { order: WorkOrder }) {
  const cards = order.jobCards.filter((c) => c.status !== 'Cancelled');
  const balances = useLoad(() => Promise.all(cards.map((c) => jobCards.balance(c.id))), `wo-card-balances:${order.id}:${order.version}:${cards.map((c) => c.id).join(',')}`);
  if (cards.length === 0) return <p className="text-sm text-ink-tertiary px-4 py-3">No job cards yet. Release the work order and generate job cards to move material.</p>;
  if (balances.error) return <ErrorState message={balances.error} onRetry={balances.reload} />;
  if (!balances.data) return <LoadingState />;
  const all = balances.data;
  const totals = (['required', 'transferred', 'consumed', 'returned', 'pendingTransfer'] as const).map((k) => [k, all.reduce((s, v) => s + sum(v.lines, (l) => l[k]), 0)] as const);
  return (
    <div className="space-y-3" data-section="job-card-materials">
      <div className="grid gap-2 grid-cols-2 lg:grid-cols-5">
        {totals.map(([k, v]) => <div key={k} className="panel p-3"><div className="text-xs text-ink-tertiary">{({ required: 'Required', transferred: 'Transferred', consumed: 'Consumed', returned: 'Returned', pendingTransfer: 'Pending transfer' })[k]}</div><div className="text-xl font-semibold tabular-nums" data-total={k}>{qty.format(v)}</div></div>)}
      </div>
      <div className="overflow-x-auto">
        <table className="sheet" data-table="job-card-readiness">
          <thead><tr><th>Job card</th><th>Step</th><th>Status</th><th>Material</th><th className="num">Required</th><th className="num">Transferred</th><th className="num">Consumed</th><th className="num">Returned</th><th className="num">Pending</th><th /></tr></thead>
          <tbody>
            {all.map((v) => {
              const c = cards.find((x) => x.id === v.jobCardId)!;
              return (
                <tr key={v.jobCardId} className="border-b border-border" data-card={v.number}>
                  <td className="px-3 py-1.5 font-medium">{v.number}</td><td className="px-3">{c.sequence} {c.operationName}</td><td className="px-3"><StatusBadge status={v.status} /></td>
                  <td className="px-3">{v.ready ? <span className="badge-success" data-ready="yes">Ready</span> : <span className="badge-warning" data-ready="no" title={v.blockers.join('\n')}>Not ready</span>}</td>
                  <td className="px-3 num tabular-nums">{qty.format(sum(v.lines, (l) => l.required))}</td><td className="px-3 num tabular-nums">{qty.format(sum(v.lines, (l) => l.transferred))}</td>
                  <td className="px-3 num tabular-nums">{qty.format(sum(v.lines, (l) => l.consumed))}</td><td className="px-3 num tabular-nums">{qty.format(sum(v.lines, (l) => l.returned))}</td>
                  <td className="px-3 num tabular-nums">{qty.format(sum(v.lines, (l) => l.pendingTransfer))}</td>
                  <td className="px-3"><Link className="btn-secondary !py-1" to={`/ppc/job-cards/${v.jobCardId}?tab=${encodeURIComponent('Material Balance')}`}>Open Job Card</Link></td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
    </div>
  );
}

type Mode = 'Consumption' | 'Return';

/** What the card holds in WIP of each batch of an item: transferred − returned − consumed, from its posted movements. */
function wipBatches(v: CardMaterialView, itemCode: string) {
  const held = new Map<string, number>();
  for (const m of v.movements) {
    if (m.status !== 'Posted' || !m.batchNo || m.itemCode.toUpperCase() !== itemCode.toUpperCase()) continue;
    const sign = m.movementType === 'Transfer' ? 1 : m.movementType === 'Consumption' || m.movementType === 'Return' ? -1 : 0;
    held.set(m.batchNo, (held.get(m.batchNo) ?? 0) + sign * m.quantity);
  }
  return [...held].filter(([, q]) => q > 0.0000005);
}

/**
 * A job card's own material in job card mode: per component what it received, consumed and returned and what is still in WIP, with consumption and return forms.
 * The transfer makes material available in WIP: consumption draws on it directly, with no separate issue step.
 * Every figure comes from posted movements; the server checks every limit again.
 */
export function CardMaterialPanel({ cardId, version, canConsume, canReturn, onChanged }: { cardId: number; version: string; canConsume: boolean; canReturn: boolean; onChanged: () => void }) {
  const toast = useToast();
  const view = useLoad(() => jobCards.balance(cardId), `card-balance:${cardId}:${version}`);
  const [mode, setMode] = useState<Mode | null>(null);
  const [rows, setRows] = useState<Record<string, string>>({});
  const [batches, setBatches] = useState<Record<string, BatchAllocation[]>>({});
  const [reason, setReason] = useState('');
  const [key, setKey] = useState(newKey);
  const [busy, setBusy] = useState(false);

  if (view.error) return <ErrorState message={view.error} onRetry={view.reload} />;
  if (!view.data) return <LoadingState />;
  const v: CardMaterialView = view.data;
  const stocked = v.lines.filter((l) => l.stocked);
  const limit = (l: CardMaterialBalance) => (mode === 'Return' ? l.returnable : l.consumable);
  const chosen = stocked.map((l) => ({ l, q: Number(rows[l.itemCode] || 0) })).filter((x) => x.q > 0);
  const over = chosen.filter((x) => x.q > limit(x.l));
  const live = v.status === 'InProgress' || v.status === 'Paused' || v.status === 'Completed';

  function open(m: Mode) {
    setMode(m);
    setRows({});
    setBatches({});
    setReason('');
    setKey(newKey());
  }

  async function submit() {
    if (!mode) return;
    setBusy(true);
    try {
      const body = { requestKey: key, lines: chosen.map((x) => ({ itemCode: x.l.itemCode, quantity: x.q, batches: batches[x.l.itemCode]?.length ? batches[x.l.itemCode] : null })), reason: reason.trim() || null };
      await (mode === 'Return' ? jobCards.returnMaterial(cardId, body) : jobCards.consume(cardId, body));
      toast.show({ variant: 'success', title: mode === 'Return' ? `Returned from ${v.number}` : `Consumption recorded on ${v.number}`, description: v.sapPosting });
      setMode(null);
      view.reload();
      onChanged();
    } catch (err) {
      toast.show({ variant: 'error', title: mode === 'Return' ? 'Nothing was returned' : 'Nothing was consumed', description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="space-y-3" data-section="card-material-balance">
      {v.mode !== 'JobCard' && (
        <div role="note" className="rounded-lg px-3 py-2 text-sm bg-info-bg text-info">
          {v.mode === 'SkipTransfer' ? 'This work order skips the transfer to WIP: material is issued straight from the source warehouse on the work order.' : 'This work order handles material on the work order, not on job cards.'}{' '}
          <Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${v.workOrderId}?tab=${encodeURIComponent('Material Consumption')}`}>Open {v.workOrderNumber}</Link>
        </div>
      )}
      {v.mode === 'JobCard' && (
        <div className="flex flex-wrap items-center gap-2">
          <span className="badge-neutral">Material: Job Card-based</span>
          {v.ready ? <span className="badge-success" data-card-ready="yes">Material transferred — ready for consumption</span> : <span className="badge-warning" data-card-ready="no">Not ready</span>}
          <span className="text-xs text-ink-tertiary">Backflush: {v.backflush} · WIP {v.wipWarehouse ?? '—'} · source {v.sourceWarehouse ?? '—'} · reported {qty.format(v.reportedQty)} of {qty.format(v.cardQuantity)}</span>
          <span className="flex-1" />
          <button className="btn-ghost !py-1" onClick={view.reload}>Refresh availability</button>
          {canConsume && live && <button className="btn-primary !py-1" onClick={() => open('Consumption')} disabled={stocked.every((l) => l.consumable <= 0)}>Material Consumption</button>}
          {canReturn && v.status !== 'Draft' && <button className="btn-secondary !py-1" onClick={() => open('Return')} disabled={stocked.every((l) => l.returnable <= 0)}>Return material</button>}
        </div>
      )}
      {v.mode === 'JobCard' && !v.ready && <ul className="text-xs text-warning list-disc pl-5" data-section="card-blockers">{v.blockers.map((b) => <li key={b}>{b}</li>)}</ul>}

      <div className="overflow-x-auto">
        <table className="sheet" data-table="card-material-balance">
          <thead><tr><th>Item</th><th>State</th><th className="num">Required</th><th className="num">Transferred</th><th className="num">Consumed</th><th className="num">Returned</th><th className="num">Available in WIP</th><th className="num">Remaining</th><th className="num">Pending transfer</th><th className="num">At source</th><th>Batches in WIP</th>{mode && <th className="num">{mode === 'Return' ? 'Return now' : 'Consume now'}</th>}{mode && <th>Batches</th>}</tr></thead>
          <tbody>
            {v.lines.map((l) => (
              <tr key={l.itemCode} className="border-b border-border" data-item={l.itemCode}>
                <td className="px-3 py-1.5">{l.itemCode} <span className="text-xs text-ink-tertiary">{l.itemName}</span></td><td className="px-3"><StatusBadge status={l.state} /></td>
                {([['required', l.required], ['transferred', l.transferred], ['consumed', l.consumed], ['returned', l.returned], ['in-wip', l.inWip], ['remaining', l.remaining], ['pending', l.pendingTransfer], ['at-source', l.availableAtSource]] as const)
                  .map(([k, n], i) => <td key={k} className="px-3 num tabular-nums" data-cell={k}>{l.stocked || i < 1 ? qty.format(n) : '—'}</td>)}
                <td className="px-3 text-xs" data-cell="wip-batches">{wipBatches(v, l.itemCode).map(([b, q]) => `${b} ${qty.format(q)}`).join(', ') || '—'}</td>
                {mode && <td className="px-3">{l.stocked && limit(l) > 0
                  ? <input className={`ctl w-24 text-right ${Number(rows[l.itemCode] || 0) > limit(l) ? 'border-danger' : ''}`} aria-label={`${mode === 'Return' ? 'Return' : 'Consume'} quantity for ${l.itemCode}`} type="number" min={0} step="any" max={limit(l)} value={rows[l.itemCode] ?? ''} onChange={(e) => setRows({ ...rows, [l.itemCode]: e.target.value })} />
                  : <span className="text-xs text-ink-tertiary">—</span>}</td>}
                {mode && <td className="px-3">{l.stocked && limit(l) > 0
                  ? <BatchCell itemCode={l.itemCode} itemName={l.itemName} source={{ kind: 'wip', workOrderId: v.workOrderId, jobCardId: cardId, movement: mode }} quantity={Number(rows[l.itemCode] || 0)}
                      value={batches[l.itemCode] ?? []} onChange={(a) => setBatches((b) => ({ ...b, [l.itemCode]: a }))} onQuantity={(q) => setRows((r) => ({ ...r, [l.itemCode]: String(q) }))} />
                  : <span className="text-xs text-ink-tertiary">—</span>}</td>}
              </tr>
            ))}
            {v.lines.length === 0 && <tr><td colSpan={13} className="px-3 py-3 text-sm text-ink-tertiary">This job card needs no components.</td></tr>}
          </tbody>
        </table>
      </div>

      {mode && (
        <div className="panel p-3 space-y-2" data-section={mode === 'Return' ? 'card-return-form' : 'card-consume-form'}>
          <p className="text-sm">{mode === 'Return' ? 'Unused material goes back from WIP to the source warehouse. Only what this card received and has not used can be returned.' : 'Record the actual consumption straight from the material transferred to this card (in WIP); no separate issue is needed. Consuming less than required is allowed; return what is not used.'}</p>
          <label className="block text-sm">{mode === 'Return' ? 'Reason (required)' : 'Remarks'}
            <input className="ctl w-full" aria-label={mode === 'Return' ? 'Return reason' : 'Consumption remarks'} value={reason} onChange={(e) => setReason(e.target.value)} maxLength={400} />
          </label>
          {over.length > 0 && <p className="text-sm text-danger">{over.map((x) => `${x.l.itemCode}: at most ${qty.format(limit(x.l))}`).join('; ')}</p>}
          <div className="flex gap-2">
            <button className="btn-primary" disabled={busy || chosen.length === 0 || over.length > 0 || (mode === 'Return' && !reason.trim())} onClick={() => void submit()}>{mode === 'Return' ? 'Return' : 'Consume'} {chosen.length} item{chosen.length === 1 ? '' : 's'}</button>
            <button className="btn-ghost" onClick={() => setMode(null)}>Cancel</button>
          </div>
          <p className="text-xs text-ink-tertiary">{v.sapPosting}</p>
        </div>
      )}

      <div>
        <h3 className="text-sm font-semibold mb-1">Movements of this job card</h3>
        <table className="sheet" data-table="card-movements">
          <thead><tr><th>Date</th><th>Type</th><th>Item</th><th className="num">Quantity</th><th>From</th><th>To</th><th>Batch</th><th>Document</th><th>Status</th><th>SAP</th><th>By</th></tr></thead>
          <tbody>
            {v.movements.map((m) => (
              <tr key={m.id} className="border-b border-border" data-movement={m.movementType}>
                <td className="px-3 py-1">{day(m.movementDate)}</td><td className="px-3" title={m.movementType === 'Issue' ? 'Recorded with the consumption: assigns the WIP material to this card (portal only, no stock moves)' : undefined}>{m.movementType === 'Issue' ? 'Assigned' : m.movementType}</td><td className="px-3">{m.itemCode}</td><td className="px-3 num tabular-nums">{qty.format(m.quantity)}</td>
                <td className="px-3">{m.fromWarehouse ?? '—'}</td><td className="px-3">{m.toWarehouse ?? '—'}</td>
                <td className="px-3" data-cell="batch">{m.batchNo ? <Link className="text-brand-600 hover:underline" to={`/ppc/batch-trace?batch=${encodeURIComponent(m.batchNo)}&item=${encodeURIComponent(m.itemCode)}`}>{m.batchNo}</Link> : '—'}</td>
                <td className="px-3">{m.transferId ? <Link className="text-brand-600 hover:underline" to={`/ppc/material-transfers/${m.transferId}`}>{m.transferNumber ?? `MT-${String(m.transferId).padStart(6, '0')}`}</Link> : m.reason ?? '—'}</td>
                <td className="px-3"><StatusBadge status={m.status} /></td><td className="px-3 text-xs">{m.sapStatus === 'Posted' ? 'Posted' : 'Portal only'}</td><td className="px-3 text-xs">{m.createdBy}</td>
              </tr>
            ))}
            {v.movements.length === 0 && <tr><td colSpan={11} className="px-3 py-3 text-sm text-ink-tertiary">No material has moved on this job card yet.</td></tr>}
          </tbody>
        </table>
      </div>
    </div>
  );
}
