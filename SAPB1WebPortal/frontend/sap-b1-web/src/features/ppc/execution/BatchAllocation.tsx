import { useState } from 'react';
import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { day, Note, qty, useLoad } from '../shared';
import { newKey } from './api';
import { genealogy } from './genealogyApi';
import { StatusBadge } from '../kit/status';

/**
 * Which input batches went into the batch one finished goods receipt put into stock. The operator chooses the input batches and quantities: nothing is split
 * or assumed. Only batches this work order consumed can be chosen, up to what is not yet given to another output batch.
 */
export default function BatchAllocation({ workOrderId, receiptId, canCreate, canApprove, onClose }: { workOrderId: number; receiptId: number; canCreate: boolean; canApprove: boolean; onClose: () => void }) {
  const [round, setRound] = useState(0);
  const view = useLoad(() => genealogy.ofReceipt(workOrderId, receiptId), `alloc:${workOrderId}:${receiptId}:${round}`);
  const toast = useToast();
  const [draft, setDraft] = useState<Record<string, string>>({});
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  if (view.loading) return <LoadingState />;
  if (view.error || !view.data) return <ErrorState message={view.error ?? 'Could not load.'} onRetry={view.reload} />;
  const v = view.data;
  const k = (item: string, batch: string) => `${item}\u0000${batch}`;
  const lines = v.candidates.map((c) => ({ c, n: Number(draft[k(c.itemCode, c.batchNo)] ?? '') })).filter((x) => x.n > 0);
  const tooMuch = lines.some((x) => x.n > x.c.available);
  const editable = canCreate && v.receiptStatus === 'Posted' && !!v.outputBatch;

  const run = async (work: () => Promise<unknown>, done: string) => {
    setBusy(true); setError(null);
    try { await work(); toast.show({ variant: 'success', title: done }); setDraft({}); setRound((r) => r + 1); } catch (e) { setError(errorText(e)); } finally { setBusy(false); }
  };

  return (
    <section className="panel p-3 space-y-3" data-panel="batch-allocation" aria-label={`Batch origin of ${v.receiptNumber}`}>
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h3 className="font-semibold text-ink-primary">Batch origin · {v.receiptNumber} · {v.outputItem} batch {v.outputBatch ?? '—'} · {qty.format(v.quantity)}</h3>
        <button className="btn-ghost" type="button" onClick={onClose}>Close</button>
      </div>
      <Note>{v.rule}</Note>
      {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}

      <div className="overflow-x-auto" data-table="allocation-links">
        <table className="sheet text-sm">
          <thead><tr><th>Input item</th><th>Input batch</th><th className="num">Quantity</th><th>Type</th><th>Status</th><th>Recorded by</th><th>When</th><th /></tr></thead>
          <tbody>
            {v.links.length === 0 && <tr><td colSpan={8} className="px-3 py-3 text-ink-tertiary" data-empty="allocation">No input batch is recorded for this output batch yet. Choose them below; nothing is assumed.</td></tr>}
            {v.links.map((l) => (
              <tr key={l.id} className={`border-b border-border ${l.status === 'Reversed' ? 'line-through text-ink-tertiary' : ''}`} data-link={l.id}>
                <td className="px-3 py-1">{l.inputItem}</td>
                <td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/batch-trace?batch=${encodeURIComponent(l.inputBatch)}&item=${encodeURIComponent(l.inputItem)}`}>{l.inputBatch}</Link></td>
                <td className="px-3 num tabular-nums">{qty.format(l.quantity)}{l.uom ? ` ${l.uom}` : ''}</td><td className="px-3">{l.eventType}</td><td className="px-3"><StatusBadge status={l.status} /></td>
                <td className="px-3">{l.createdBy}</td><td className="px-3">{day(l.createdAt)}</td>
                <td className="px-3">{l.status === 'Active' && l.eventType !== 'Reversal' && canApprove && v.receiptStatus === 'Posted' ? <button className="btn-ghost !py-1 text-danger" disabled={busy} onClick={() => { const why = window.prompt('Why is this allocation reversed?'); if (why?.trim()) void run(() => genealogy.reverse(workOrderId, l.id, why), 'Allocation reversed'); }}>Reverse</button> : l.reversalReason ? `Reversed: ${l.reversalReason}` : '—'}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      {editable && (
        <form onSubmit={(e) => { e.preventDefault(); void run(() => genealogy.allocate(workOrderId, receiptId, { requestKey: newKey(), lines: lines.map((x) => ({ itemCode: x.c.itemCode, batchNo: x.c.batchNo, quantity: x.n })) }), 'Batch origin recorded'); }} aria-label="Record input batches">
          <h4 className="text-sm font-semibold text-ink-primary mb-1">Record input batches</h4>
          <div className="overflow-x-auto" data-table="allocation-candidates">
            <table className="sheet text-sm">
              <thead><tr><th>Item</th><th>Batch consumed</th><th className="num">Consumed</th><th className="num">Already allocated</th><th className="num">Available</th><th className="num">Into this batch</th></tr></thead>
              <tbody>
                {v.candidates.length === 0 && <tr><td colSpan={6} className="px-3 py-3 text-ink-tertiary">This work order consumed no batch-tracked component, or all of it is already allocated.</td></tr>}
                {v.candidates.map((c) => {
                  const key = k(c.itemCode, c.batchNo), n = Number(draft[key] ?? '');
                  return (
                    <tr key={key} className="border-b border-border" data-candidate={c.batchNo}>
                      <td className="px-3 py-1">{c.itemCode}</td><td className="px-3">{c.batchNo}</td><td className="px-3 num tabular-nums">{qty.format(c.consumed)}</td><td className="px-3 num tabular-nums">{qty.format(c.allocated)}</td><td className="px-3 num tabular-nums">{qty.format(c.available)}</td>
                      <td className="px-3 num"><input className="ctl w-28 text-right" type="number" min={0} max={c.available} step="any" aria-label={`Quantity of ${c.itemCode} batch ${c.batchNo}`} value={draft[key] ?? ''} aria-invalid={n > c.available} onChange={(e) => setDraft({ ...draft, [key]: e.target.value })} disabled={c.available <= 0} /></td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
          {tooMuch && <p role="alert" className="text-sm text-danger mt-1">A quantity is more than is available to allocate.</p>}
          <div className="mt-2"><button className="btn-primary" disabled={busy || lines.length === 0 || tooMuch}>{busy ? 'Saving…' : 'Record batch origin'}</button></div>
        </form>
      )}
    </section>
  );
}
