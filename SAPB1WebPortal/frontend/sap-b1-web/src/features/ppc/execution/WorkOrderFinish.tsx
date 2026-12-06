import { useState } from 'react';
import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { day, qty, useLoad } from '../shared';
import { StatusBadge } from '../kit/status';
import { itemTarget } from './WorkOrderClosure';
import { execution, newKey, type CardConsumptionLine, type FinishItem, type WorkOrder } from './api';

type Mode = 'Consumption' | 'Return';
/** One input row: a component of one job card, in one batch (or without a batch). */
interface Row { key: string; line: CardConsumptionLine; batchNo: string | null; transferred: number; consumed: number; returned: number; available: number }

function rowsOf(lines: CardConsumptionLine[]): Row[] {
  return lines.flatMap((l) => {
    const batched = l.batches.filter((b) => b.batchNo);
    if (l.batchManaged && batched.length > 0)
      return batched.map((b) => ({ key: `${l.jobCard}:${l.itemCode}:${b.batchNo}`, line: l, batchNo: b.batchNo, transferred: b.transferred, consumed: b.consumed, returned: b.returned, available: b.available }));
    return [{ key: `${l.jobCard}:${l.itemCode}`, line: l, batchNo: null, transferred: l.transferred, consumed: l.consumed, returned: l.returned, available: l.available }];
  });
}

/**
 * The work order's Material Consumption (job card transfer mode): the components of every job card in one list. The actual consumption entered on a row is
 * stored against that row's job card and batch, so card-level traceability stays; unused material can be returned from the same list.
 */
export function CardConsumptionDialog({ order, canConsume, canReturn, onClose, onChanged }: { order: WorkOrder; canConsume: boolean; canReturn: boolean; onClose: () => void; onChanged: () => void }) {
  const toast = useToast();
  const [stamp, setStamp] = useState(0);
  const view = useLoad(() => execution.cardConsumption(order.id), `wo-card-consumption:${order.id}:${stamp}`);
  // a store manager sees only the return side: consumption is a production action
  const [mode, setMode] = useState<Mode>(canConsume ? 'Consumption' : 'Return');
  const modes = (['Consumption', 'Return'] as const).filter((m) => (m === 'Consumption' ? canConsume : canReturn));
  const [values, setValues] = useState<Record<string, string>>({});
  const [reason, setReason] = useState('');
  const [key, setKey] = useState(newKey);
  const [busy, setBusy] = useState(false);

  const rows = view.data ? rowsOf(view.data.lines) : [];
  const entered = rows.map((r) => ({ r, q: Number(values[r.key] || 0) })).filter((x) => x.q > 0);
  const over = entered.filter((x) => x.q > x.r.available);
  const switchMode = (m: Mode) => { setMode(m); setValues({}); setReason(''); setKey(newKey()); };

  async function submit() {
    setBusy(true);
    try {
      const body = { requestKey: key, reason: reason.trim() || null, lines: entered.map((x) => ({ jobCardId: x.r.line.jobCardId, itemCode: x.r.line.itemCode, batchNo: x.r.batchNo, quantity: x.q })) };
      const saved = await (mode === 'Return' ? execution.returnCards(order.id, body) : execution.consumeCards(order.id, body));
      toast.show({ variant: 'success', title: mode === 'Return' ? `Returned from ${new Set(entered.map((x) => x.r.line.jobCard)).size} job card(s)` : `Consumption recorded on ${new Set(entered.map((x) => x.r.line.jobCard)).size} job card(s)`, description: saved.sapPosting });
      setValues({});
      setReason('');
      setKey(newKey());
      setStamp((s) => s + 1);
      onChanged();
    } catch (err) {
      toast.show({ variant: 'error', title: mode === 'Return' ? 'Nothing was returned' : 'Nothing was consumed', description: errorText(err) });
      setStamp((s) => s + 1);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div role="dialog" aria-modal="true" aria-label="Material Consumption" className="fixed inset-0 z-50 flex items-start justify-center overflow-y-auto bg-black/40 p-4" onClick={onClose}>
      <div className="card w-full max-w-6xl space-y-3 my-6" onClick={(e) => e.stopPropagation()} data-dialog="card-consumption">
        <header className="flex items-start justify-between gap-3">
          <div>
            <h2 className="text-lg font-semibold">Material Consumption — {order.number}</h2>
            <p className="text-xs text-ink-tertiary">Material transferred against the job cards is in WIP; consume it here directly, no separate issue. Each quantity is recorded on its own job card and batch. Transferring is not consuming: only what you enter here counts as used.</p>
          </div>
          <button className="btn-ghost" onClick={onClose} aria-label="Close dialog">✕</button>
        </header>
        <div role="tablist" aria-label="Consumption or return" className="flex gap-1">
          {modes.map((m) => <button key={m} role="tab" aria-selected={mode === m} className={mode === m ? 'btn-primary !py-1' : 'btn-secondary !py-1'} onClick={() => switchMode(m)}>{m === 'Consumption' ? 'Actual consumption' : 'Return unused'}</button>)}
        </div>
        {view.error && <ErrorState message={view.error} onRetry={view.reload} />}
        {!view.data && !view.error && <LoadingState />}
        {view.data && (
          <>
            {view.data.blocked && <p role="alert" className="text-sm text-warning" data-section="consumption-blocked">{view.data.blocked}</p>}
            <div className="overflow-x-auto">
              <table className="sheet" data-table="wo-card-consumption">
                <thead><tr><th>Job card</th><th>Operation</th><th>Item</th><th className="num">Required</th><th className="num">Transferred</th><th className="num">Previously consumed</th><th className="num">Returned</th><th className="num">Available WIP</th><th className="num">{mode === 'Return' ? 'Return now' : 'Actual consumption'}</th><th>Batch</th><th>Warehouse</th></tr></thead>
                <tbody>
                  {rows.map((r) => {
                    const v = values[r.key] ?? '';
                    const editable = r.available > 0 && (mode === 'Return' ? r.line.cardStatus !== 'Draft' : r.line.canConsume);
                    return (
                      <tr key={r.key} className="border-b border-border" data-row={r.key} data-card={r.line.jobCard}>
                        <td className="px-3 py-1.5"><Link className="text-brand-600 hover:underline font-medium" to={`/ppc/job-cards/${r.line.jobCardId}`}>{r.line.jobCard}</Link> <StatusBadge status={r.line.cardStatus} /></td>
                        <td className="px-3">{r.line.sequence} {r.line.operationName}</td>
                        <td className="px-3">{r.line.itemCode} <span className="text-xs text-ink-tertiary">{r.line.itemName}</span></td>
                        <td className="px-3 num tabular-nums" data-cell="required">{r.batchNo && r.line.batches[0]?.batchNo !== r.batchNo ? '' : qty.format(r.line.required)}</td>
                        <td className="px-3 num tabular-nums" data-cell="transferred">{qty.format(r.transferred)}</td>
                        <td className="px-3 num tabular-nums" data-cell="consumed">{qty.format(r.consumed)}</td>
                        <td className="px-3 num tabular-nums" data-cell="returned">{qty.format(r.returned)}</td>
                        <td className="px-3 num tabular-nums" data-cell="available">{qty.format(r.available)}</td>
                        <td className="px-3">{editable
                          ? <input className={`ctl w-24 text-right ${Number(v || 0) > r.available ? 'border-danger' : ''}`} type="number" min={0} step="any" max={r.available} value={v}
                              aria-label={`${mode === 'Return' ? 'Return' : 'Consume'} ${r.line.jobCard} ${r.line.itemCode}${r.batchNo ? ' ' + r.batchNo : ''}`} onChange={(e) => setValues({ ...values, [r.key]: e.target.value })} />
                          : <span className="text-xs text-ink-tertiary" title={r.line.blocked ?? undefined}>{r.line.blocked && r.available > 0 ? r.line.blocked : '—'}</span>}</td>
                        <td className="px-3" data-cell="batch">{r.batchNo ?? '—'}</td>
                        <td className="px-3">{r.line.warehouse ?? '—'}</td>
                      </tr>
                    );
                  })}
                  {rows.length === 0 && <tr><td colSpan={11} className="px-3 py-3 text-sm text-ink-tertiary">No job card of this work order needs stocked components.</td></tr>}
                </tbody>
              </table>
            </div>
            {mode === 'Return'
              ? <label className="block text-sm">Reason (required)<input className="ctl w-full" aria-label="Return reason" value={reason} onChange={(e) => setReason(e.target.value)} maxLength={400} /></label>
              : <label className="block text-sm">Remarks<input className="ctl w-full" aria-label="Consumption remarks" value={reason} onChange={(e) => setReason(e.target.value)} maxLength={400} /></label>}
            {over.length > 0 && <p className="text-sm text-danger" data-section="consumption-over">{over.map((x) => `${x.r.line.jobCard} ${x.r.line.itemCode}${x.r.batchNo ? ' ' + x.r.batchNo : ''}: at most ${qty.format(x.r.available)}`).join('; ')}</p>}
            <div className="flex items-center gap-2">
              <button className="btn-primary" disabled={busy || entered.length === 0 || over.length > 0 || (mode === 'Return' && !reason.trim())} onClick={() => void submit()}>
                {mode === 'Return' ? 'Return' : 'Record consumption'} ({entered.length} line{entered.length === 1 ? '' : 's'})
              </button>
              <button className="btn-ghost" onClick={onClose}>Close</button>
              <span className="text-xs text-ink-tertiary">{view.data.sapPosting}</span>
            </div>
            <div data-section="return-history">
              <h3 className="text-sm font-semibold mb-1">Return history</h3>
              <div className="overflow-x-auto">
                <table className="sheet" data-table="card-returns">
                  <thead><tr><th>Date</th><th>Job card</th><th>Step</th><th>Item</th><th>Batch</th><th className="num">Quantity</th><th>From</th><th>To</th><th>Reason</th><th>Status</th><th>By</th></tr></thead>
                  <tbody>
                    {view.data.returns.map((r) => (
                      <tr key={r.movementId} className="border-b border-border" data-return={`${r.jobCard}:${r.itemCode}:${r.batchNo ?? ''}`}>
                        <td className="px-3 py-1">{day(r.movementDate)}</td>
                        <td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/job-cards/${r.jobCardId}`}>{r.jobCard}</Link></td>
                        <td className="px-3">{r.operationSeq ?? '—'}</td><td className="px-3">{r.itemCode}</td><td className="px-3" data-cell="batch">{r.batchNo ?? '—'}</td>
                        <td className="px-3 num tabular-nums" data-cell="quantity">{qty.format(r.quantity)}</td><td className="px-3" data-cell="from">{r.fromWarehouse ?? '—'}</td><td className="px-3" data-cell="to">{r.toWarehouse ?? '—'}</td>
                        <td className="px-3 text-xs">{r.reason ?? '—'}</td><td className="px-3"><StatusBadge status={r.status} /></td><td className="px-3 text-xs">{r.createdBy}</td>
                      </tr>
                    ))}
                    {view.data.returns.length === 0 && <tr><td colSpan={11} className="px-3 py-2 text-sm text-ink-tertiary">Nothing has been returned from the job cards of this work order.</td></tr>}
                  </tbody>
                </table>
              </div>
            </div>
          </>
        )}
      </div>
    </div>
  );
}

function Items({ items, kind, orderId }: { items: FinishItem[]; kind: string; orderId: number }) {
  return (
    <ul className="space-y-1" data-section={`finish-${kind}`}>
      {items.map((i, n) => (
        <li key={n} className="text-sm flex flex-wrap items-baseline gap-2" data-kind={i.kind}>
          <span>{i.message}</span>
          {itemTarget(i, orderId) && <Link className="text-brand-600 hover:underline text-xs font-medium" to={itemTarget(i, orderId)!}>{i.linkLabel ?? 'Open'}</Link>}
        </li>
      ))}
    </ul>
  );
}

/** Finish: the server checks job cards, sequence, consumption, quality, open movements and quantities; anything still open is listed with a link, nothing is closed. */
export function FinishDialog({ order, canApprove, onClose, onFinished }: { order: WorkOrder; canApprove: boolean; onClose: () => void; onFinished: (o: WorkOrder) => void }) {
  const toast = useToast();
  const check = useLoad(() => execution.finishCheck(order.id), `wo-finish:${order.id}:${order.version}`);
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const c = check.data;
  const needsReason = !!c && c.needReason.length > 0;

  async function finish() {
    if (!c) return;
    setBusy(true);
    try {
      const done = await execution.finish(order.id, c.version, reason.trim() || null);
      toast.show({ variant: 'success', title: `${done.number} finished`, description: 'The work order is Completed.' });
      onFinished(done);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not finished', description: errorText(err) });
      check.reload();
    } finally {
      setBusy(false);
    }
  }

  return (
    <div role="dialog" aria-modal="true" aria-label="Finish work order" className="fixed inset-0 z-50 flex items-start justify-center overflow-y-auto bg-black/40 p-4" onClick={onClose}>
      <div className="card w-full max-w-3xl space-y-3 my-6" onClick={(e) => e.stopPropagation()} data-dialog="finish">
        <header className="flex items-start justify-between gap-3">
          <div>
            <h2 className="text-lg font-semibold">Finish {order.number}</h2>
            <p className="text-xs text-ink-tertiary">Finishing completes the work order. It is checked again on the server when you confirm.</p>
          </div>
          <button className="btn-ghost" onClick={onClose} aria-label="Close dialog">✕</button>
        </header>
        {check.error && <ErrorState message={check.error} onRetry={check.reload} />}
        {!c && !check.error && <LoadingState />}
        {c && (
          <>
            {c.blocking.length > 0
              ? <div className="rounded-lg border border-danger/40 bg-danger-bg px-4 py-3 space-y-2" role="alert">
                  <p className="font-medium text-danger" data-finish="blocked">Cannot finish yet: {c.blocking.length} pending item{c.blocking.length === 1 ? '' : 's'}</p>
                  <Items items={c.blocking} kind="blocking" orderId={order.id} />
                </div>
              : <p className="rounded-lg bg-success-bg text-success px-4 py-2 text-sm font-medium" data-finish="ready">All required steps are done: job cards, consumption, quality and material movements.</p>}
            {needsReason && (
              <div className="rounded-lg border border-warning/40 bg-warning-bg px-4 py-3 space-y-2">
                <p className="font-medium text-warning">Closing short</p>
                <Items items={c.needReason} kind="short" orderId={order.id} />
                {canApprove
                  ? <label className="block text-sm">Reason to close short<input className="ctl w-full" aria-label="Reason to close short" value={reason} onChange={(e) => setReason(e.target.value)} maxLength={400} /></label>
                  : <p className="text-sm">Closing short needs the approve permission.</p>}
              </div>
            )}
            {c.notes.length > 0 && <div className="panel px-4 py-3 space-y-1"><p className="text-sm font-medium">Notes</p><Items items={c.notes} kind="notes" orderId={order.id} /></div>}
            <div className="flex gap-2">
              <button className="btn-primary" data-action="confirm-finish" disabled={busy || !c.canFinish || (needsReason && (!canApprove || !reason.trim()))} onClick={() => void finish()}>Finish work order</button>
              <button className="btn-ghost" onClick={onClose}>Close</button>
            </div>
          </>
        )}
      </div>
    </div>
  );
}
