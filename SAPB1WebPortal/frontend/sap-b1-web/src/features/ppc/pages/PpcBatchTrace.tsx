import { useEffect, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { apiClient } from '../../../api/client';
import { errorText } from '../api';
import { day, Note, PageHeader, qty } from '../shared';
import { StatusBadge } from '../kit/status';

interface TraceStock { warehouse: string; quantity: number }
interface TraceSapDocument { documentType: string; docType: number; docEntry: number; docNum: number; docDate: string | null; warehouse: string | null; quantity: number }
interface TraceMovement {
  id: number; movementType: string; movementDate: string; quantity: number; fromWarehouse: string | null; toWarehouse: string | null; workOrderId: number; workOrderNumber: string;
  jobCardId: number | null; jobCardNumber: string | null; transferId: number | null; transferNumber: string | null; status: string; sapStatus: string;
}
interface TraceReceipt { id: number; workOrderId: number; workOrderNumber: string; itemCode: string; batchNo: string | null; quantity: number; warehouse: string; receiptDate: string; newBatch: boolean | null; status: string }
interface TraceComponent { workOrderId: number; workOrderNumber: string; itemCode: string; batchNo: string | null; consumed: number }
interface TraceItem {
  itemCode: string; itemName: string | null; stock: TraceStock[]; totals: { received: number; transferred: number; consumed: number; returned: number; finishedGoodsProduced: number };
  sapDocuments: TraceSapDocument[]; movements: TraceMovement[]; receivedInto: TraceReceipt[]; forward: TraceReceipt[]; backward: TraceComponent[]; workOrders: string[]; jobCards: string[];
}
interface BatchTraceResult { batchNo: string; items: TraceItem[]; note: string }

const traceLink = (batch: string | null, item: string) => (batch ? <Link className="text-brand-600 hover:underline" to={`/ppc/batch-trace?batch=${encodeURIComponent(batch)}&item=${encodeURIComponent(item)}`}>{batch}</Link> : '—');

/** Batch traceability: SAP stock and SAP documents of a batch (read only), its portal movements, and forward / backward tracing through work orders. */
export default function PpcBatchTrace() {
  const [params, setParams] = useSearchParams();
  const [batch, setBatch] = useState(params.get('batch') ?? '');
  const [item, setItem] = useState(params.get('item') ?? '');
  const [data, setData] = useState<BatchTraceResult | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const qb = params.get('batch'), qi = params.get('item');

  useEffect(() => {
    setBatch(qb ?? '');
    setItem(qi ?? '');
    if (!qb) { setData(null); return; }
    let live = true;
    setLoading(true);
    setError(null);
    apiClient.get('/ppc/batch-trace', { params: { batchNo: qb, itemCode: qi || undefined } })
      .then((r) => live && setData(r.data.data as BatchTraceResult))
      .catch((e) => { if (live) { setData(null); setError(errorText(e)); } })
      .finally(() => live && setLoading(false));
    return () => { live = false; };
  }, [qb, qi]);

  const search = (e: React.FormEvent) => {
    e.preventDefault();
    if (!batch.trim()) return;
    setParams(item.trim() ? { batch: batch.trim(), item: item.trim() } : { batch: batch.trim() });
  };

  return (
    <div className="space-y-4" data-page="batch-trace">
      <PageHeader title="Batch Traceability" subtitle="Where a batch came from, where it went and what it became. SAP figures are read only." />
      <form className="card flex flex-wrap items-end gap-3" onSubmit={search}>
        <label className="flex flex-col gap-1 text-sm">Batch number<input className="ctl w-56" aria-label="Batch number" maxLength={36} value={batch} onChange={(e) => setBatch(e.target.value)} /></label>
        <label className="flex flex-col gap-1 text-sm">Item (optional)<input className="ctl w-56" aria-label="Trace item" maxLength={50} value={item} onChange={(e) => setItem(e.target.value)} /></label>
        <button className="btn-primary" disabled={!batch.trim() || loading}>{loading ? 'Tracing…' : 'Trace'}</button>
      </form>
      {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
      {data && <Note>{data.note}</Note>}
      {data && data.items.length === 0 && <div className="card text-sm text-ink-tertiary" data-trace-empty>No item has batch {data.batchNo} in SAP or in the portal.</div>}
      {data?.items.map((t) => (
        <section key={t.itemCode} className="card space-y-4" data-trace-item={t.itemCode} aria-label={`Batch ${data.batchNo} of ${t.itemCode}`}>
          <div className="flex flex-wrap items-baseline gap-2">
            <h2 className="font-semibold text-ink-primary">{data.batchNo} · {t.itemCode}</h2><span className="text-sm text-ink-secondary">{t.itemName}</span>
          </div>
          <div className="grid gap-3 sm:grid-cols-3 lg:grid-cols-6 text-sm" data-section="trace-totals">
            {([['In stock (SAP)', t.stock.reduce((s, x) => s + x.quantity, 0), 'stock'], ['Received', t.totals.received, 'received'], ['Transferred', t.totals.transferred, 'transferred'],
              ['Consumed', t.totals.consumed, 'consumed'], ['Returned', t.totals.returned, 'returned'], ['Finished goods made from it', t.totals.finishedGoodsProduced, 'fg']] as const).map(([label, n, k]) => (
              <div key={k} className="panel p-2"><div className="text-xs text-ink-tertiary">{label}</div><div className="font-semibold tabular-nums" data-total={k}>{qty.format(n)}</div></div>
            ))}
          </div>
          <div className="text-sm">Stock per warehouse: {t.stock.length ? t.stock.map((s) => `${s.warehouse} ${qty.format(s.quantity)}`).join(' · ') : 'none in SAP'}
            {t.workOrders.length > 0 && <> · Work orders: {t.workOrders.join(', ')}</>}{t.jobCards.length > 0 && <> · Job cards: {t.jobCards.join(', ')}</>}</div>

          <div>
            <h3 className="text-sm font-semibold text-ink-primary mb-1">SAP documents</h3>
            <div className="overflow-x-auto"><table className="sheet text-sm" data-table="trace-sap">
              <thead><tr><th>Date</th><th>Document</th><th>Number</th><th>Warehouse</th><th className="num">Quantity</th></tr></thead>
              <tbody>{t.sapDocuments.map((d) => <tr key={`${d.docType}-${d.docEntry}-${d.warehouse}`} className="border-b border-border"><td className="px-3 py-1">{day(d.docDate)}</td><td className="px-3">{d.documentType}</td><td className="px-3">{d.docNum}</td><td className="px-3">{d.warehouse ?? '—'}</td><td className={`px-3 num tabular-nums ${d.quantity < 0 ? 'text-danger' : ''}`}>{qty.format(d.quantity)}</td></tr>)}
                {t.sapDocuments.length === 0 && <tr><td colSpan={5} className="px-3 py-2 text-ink-tertiary">No SAP document moved this batch.</td></tr>}</tbody>
            </table></div>
          </div>

          <div>
            <h3 className="text-sm font-semibold text-ink-primary mb-1">Portal movements</h3>
            <div className="overflow-x-auto"><table className="sheet text-sm" data-table="trace-movements">
              <thead><tr><th>Date</th><th>Type</th><th className="num">Quantity</th><th>From</th><th>To</th><th>Work order</th><th>Job card</th><th>Transfer</th><th>Status</th><th>SAP</th></tr></thead>
              <tbody>{t.movements.map((m) => <tr key={m.id} className={`border-b border-border ${m.status === 'Reversed' ? 'line-through text-ink-tertiary' : ''}`} data-trace-movement={m.movementType}>
                <td className="px-3 py-1">{day(m.movementDate)}</td><td className="px-3">{m.movementType}</td><td className="px-3 num tabular-nums">{qty.format(m.quantity)}</td><td className="px-3">{m.fromWarehouse ?? '—'}</td><td className="px-3">{m.toWarehouse ?? '—'}</td>
                <td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${m.workOrderId}`}>{m.workOrderNumber}</Link></td>
                <td className="px-3">{m.jobCardId ? <Link className="text-brand-600 hover:underline" to={`/ppc/job-cards/${m.jobCardId}`}>{m.jobCardNumber}</Link> : '—'}</td>
                <td className="px-3">{m.transferId ? <Link className="text-brand-600 hover:underline" to={`/ppc/material-transfers/${m.transferId}`}>{m.transferNumber}</Link> : '—'}</td>
                <td className="px-3"><StatusBadge status={m.status} /></td><td className="px-3 text-xs">{m.sapStatus === 'Posted' ? 'Posted' : 'Not posted'}</td></tr>)}
                {t.movements.length === 0 && <tr><td colSpan={10} className="px-3 py-2 text-ink-tertiary">No portal movement of this batch.</td></tr>}</tbody>
            </table></div>
          </div>

          {t.receivedInto.length > 0 && <div>
            <h3 className="text-sm font-semibold text-ink-primary mb-1">Finished goods received into this batch</h3>
            <ul className="text-sm list-disc pl-5" data-section="trace-received">{t.receivedInto.map((r) => <li key={r.id}>{day(r.receiptDate)}: {qty.format(r.quantity)} into {r.warehouse} by <Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${r.workOrderId}`}>{r.workOrderNumber}</Link>{r.newBatch ? ' (opened the batch)' : ''} · {r.status}</li>)}</ul>
          </div>}

          <div className="grid gap-4 lg:grid-cols-2">
            <div data-section="trace-forward">
              <h3 className="text-sm font-semibold text-ink-primary mb-1">Forward: what it went into</h3>
              {t.forward.length === 0 ? <p className="text-sm text-ink-tertiary">No finished goods received yet by the work orders that consumed it.</p>
                : <ul className="text-sm list-disc pl-5">{t.forward.map((r) => <li key={r.id}>{r.workOrderNumber}: {qty.format(r.quantity)} {r.itemCode} batch {traceLink(r.batchNo, r.itemCode)} on {day(r.receiptDate)}</li>)}</ul>}
            </div>
            <div data-section="trace-backward">
              <h3 className="text-sm font-semibold text-ink-primary mb-1">Backward: what it was made from</h3>
              {t.backward.length === 0 ? <p className="text-sm text-ink-tertiary">{t.receivedInto.length ? 'The work orders that made it consumed no recorded component batch.' : 'Not made by a portal work order.'}</p>
                : <ul className="text-sm list-disc pl-5">{t.backward.map((c) => <li key={`${c.workOrderId}-${c.itemCode}-${c.batchNo}`}>{c.workOrderNumber}: {qty.format(c.consumed)} {c.itemCode} batch {traceLink(c.batchNo, c.itemCode)}</li>)}</ul>}
            </div>
          </div>
        </section>
      ))}
    </div>
  );
}
