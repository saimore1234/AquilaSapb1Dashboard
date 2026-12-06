import { useCallback, useEffect, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { apiClient } from '../../../api/client';
import { errorText } from '../api';
import { day, Note, PageHeader, qty } from '../shared';
import { StatusBadge } from '../kit/status';
import GenealogyTree from '../kit/GenealogyTree';
import { newKey } from '../execution/api';
import { genealogy, type BatchQuality, type BatchQualityEvent, type GenealogyGraph, type GenealogyLink, type RegisterPage } from '../execution/genealogyApi';
import { usePermissions } from '../../../permissions/usePermissions';
import { downloadCsv } from '../../../components/sales/salesUtils';

interface TraceStock { warehouse: string; quantity: number }
interface TraceSapDocument { documentType: string; docType: number; docEntry: number; docNum: number; docDate: string | null; warehouse: string | null; quantity: number; counterparty?: string | null }
interface TraceMovement {
  id: number; movementType: string; movementDate: string; quantity: number; fromWarehouse: string | null; toWarehouse: string | null; workOrderId: number; workOrderNumber: string;
  jobCardId: number | null; jobCardNumber: string | null; transferId: number | null; transferNumber: string | null; status: string; sapStatus: string;
}
interface TraceReceipt { id: number; workOrderId: number; workOrderNumber: string; itemCode: string; batchNo: string | null; quantity: number; warehouse: string; receiptDate: string; newBatch: boolean | null; status: string }
interface TraceComponent { workOrderId: number; workOrderNumber: string; itemCode: string; batchNo: string | null; consumed: number }
interface InspectionRow { inspectionId: number; number: string; inspectionType: string; template: string; status: string; inspectedAt: string; inspector: string; workOrderId: number; workOrderNumber: string; operation: string | null; inspectedQty: number | null; acceptedQty: number | null; rejectedQty: number | null }
interface ScrapRow { id: number; number: string; workOrderId: number; workOrderNumber: string; kind: string; category: string; batchNo: string | null; batchAllocation: string; quantity: number; reason: string; status: string; scrapDate: string }
interface ReworkRow { id: number; number: string; workOrderId: number; workOrderNumber: string; batchNo: string | null; resultBatchNo: string | null; quantity: number; goodQty: number; scrapQty: number; status: string; reason: string }
interface TraceItem {
  itemCode: string; itemName: string | null; stock: TraceStock[]; totals: { received: number; transferred: number; consumed: number; returned: number; finishedGoodsProduced: number; scrapped: number };
  sapDocuments: TraceSapDocument[]; movements: TraceMovement[]; receivedInto: TraceReceipt[]; forward: TraceReceipt[]; backward: TraceComponent[]; workOrders: string[]; jobCards: string[];
  quality?: BatchQuality | null; qualityEvents?: BatchQualityEvent[] | null; inspections?: InspectionRow[] | null; scrap?: ScrapRow[] | null; rework?: ReworkRow[] | null; genealogy?: GenealogyLink[] | null;
  origin?: string | null; lastMovement?: string | null; warnings?: string[] | null;
}
interface BatchTraceResult { batchNo: string; items: TraceItem[]; note: string }

const VIEWS = ['Overview', 'Forward', 'Backward', 'Movement register'] as const;
type View = (typeof VIEWS)[number];
const MOVEMENT_TYPES = ['', 'Transfer', 'Issue', 'Consumption', 'Return', 'Receipt', 'Scrap'];
const link = 'text-brand-600 hover:underline';

/** Batch traceability: stock and SAP documents (read only), the portal movements, quality, scrap and rework of a batch, and its genealogy forward and backward. */
export default function PpcBatchTrace() {
  const [params, setParams] = useSearchParams();
  const [batch, setBatch] = useState(params.get('batch') ?? '');
  const [item, setItem] = useState(params.get('item') ?? '');
  const [data, setData] = useState<BatchTraceResult | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [round, setRound] = useState(0);
  const qb = params.get('batch'), qi = params.get('item');
  const view = (VIEWS as readonly string[]).includes(params.get('view') ?? '') ? (params.get('view') as View) : 'Overview';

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
  }, [qb, qi, round]);

  const go = (next: Record<string, string>) => setParams(next);
  const search = (e: React.FormEvent) => {
    e.preventDefault();
    if (!batch.trim()) return;
    go({ batch: batch.trim(), ...(item.trim() ? { item: item.trim() } : {}), ...(view !== 'Overview' ? { view } : {}) });
  };
  const setView = (v: View) => { const n: Record<string, string> = {}; if (qb) n.batch = qb; if (qi) n.item = qi; if (v !== 'Overview') n.view = v; go(n); };

  return (
    <div className="space-y-4" data-page="batch-trace">
      <PageHeader title="Batch Traceability" subtitle="Where a batch came from, where it went and what it became. SAP figures are read only." />
      <form className="card flex flex-wrap items-end gap-3" onSubmit={search} role="search" aria-label="Find a batch">
        <label className="flex flex-col gap-1 text-sm">Batch number<input className="ctl w-56" aria-label="Batch number" maxLength={36} value={batch} onChange={(e) => setBatch(e.target.value)} /></label>
        <label className="flex flex-col gap-1 text-sm">Item (optional)<input className="ctl w-56" aria-label="Trace item" maxLength={50} value={item} onChange={(e) => setItem(e.target.value)} /></label>
        <button className="btn-primary" disabled={!batch.trim() || loading}>{loading ? 'Tracing…' : 'Trace'}</button>
      </form>
      <div role="tablist" aria-label="Trace views" className="panel p-1 flex flex-wrap gap-1">
        {VIEWS.map((v) => <button key={v} role="tab" type="button" aria-selected={view === v} onClick={() => setView(v)} className={`rounded-lg px-3 py-1.5 text-sm ${view === v ? 'bg-brand-600 text-white' : 'text-ink-primary hover:bg-surface-tertiary'}`}>{v}</button>)}
      </div>
      {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
      {view === 'Movement register' ? <Register batch={qb ?? ''} item={qi ?? ''} /> : (
        <>
          {data && <Note>{data.note}</Note>}
          {data && data.items.length === 0 && <div className="card text-sm text-ink-tertiary" data-trace-empty>No item has batch {data.batchNo} in SAP or in the portal.</div>}
          {data?.items.map((t) => <ItemTrace key={t.itemCode} t={t} batchNo={data.batchNo} view={view} onChanged={() => setRound((r) => r + 1)} />)}
          {!data && !loading && !error && <div className="card text-sm text-ink-tertiary">Enter a batch number to trace it, or open the Movement register to browse every portal batch movement.</div>}
        </>
      )}
    </div>
  );
}

function ItemTrace({ t, batchNo, view, onChanged }: { t: TraceItem; batchNo: string; view: View; onChanged: () => void }) {
  const q = t.quality;
  return (
    <section className="card space-y-4" data-trace-item={t.itemCode} aria-label={`Batch ${batchNo} of ${t.itemCode}`}>
      <div className="flex flex-wrap items-center gap-2">
        <h2 className="font-semibold text-ink-primary">{batchNo} · {t.itemCode}</h2><span className="text-sm text-ink-secondary">{t.itemName}</span>
        {q && <span data-quality-status={q.status}><StatusBadge status={q.status} /></span>}
        {t.lastMovement && <span className="text-xs text-ink-tertiary">last movement {day(t.lastMovement)}</span>}
      </div>
      {view === 'Overview' && <Overview t={t} batchNo={batchNo} onChanged={onChanged} />}
      {(view === 'Forward' || view === 'Backward') && <Graph item={t.itemCode} batchNo={batchNo} direction={view} />}
    </section>
  );
}

function Graph({ item, batchNo, direction }: { item: string; batchNo: string; direction: 'Forward' | 'Backward' }) {
  const [graph, setGraph] = useState<GenealogyGraph | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [depth, setDepth] = useState(6);
  useEffect(() => {
    let live = true;
    setGraph(null); setError(null);
    genealogy.graph({ batchNo, itemCode: item, direction, depth, maxNodes: 200 }).then((g) => live && setGraph(g)).catch((e) => live && setError(errorText(e)));
    return () => { live = false; };
  }, [item, batchNo, direction, depth]);
  if (error) return <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>;
  if (!graph) return <p className="text-sm text-ink-tertiary">Loading…</p>;
  const linked = graph.nodes.length > 1;
  return (
    <div className="space-y-2" data-section={`genealogy-${direction.toLowerCase()}`}>
      <div className="flex flex-wrap items-center gap-3 text-sm">
        <span className="font-semibold text-ink-primary">{direction === 'Forward' ? 'Forward: what it went into' : 'Backward: what it was made from'}</span>
        <label className="flex items-center gap-1">Depth<select className="ctl" aria-label="Trace depth" value={depth} onChange={(e) => setDepth(Number(e.target.value))}>{[2, 4, 6, 8, 12].map((d) => <option key={d} value={d}>{d}</option>)}</select></label>
        <span className="text-ink-tertiary">{graph.nodes.length} batches · {graph.edges.length} links</span>
      </div>
      {graph.truncated && <Note tone="warning">The trace was cut at {graph.maxNodes} batches or depth {graph.maxDepth}. Open a batch in the tree to continue from it.</Note>}
      {graph.warnings.map((w) => <Note key={w} tone="warning">{w}</Note>)}
      {linked
        ? <GenealogyTree graph={graph} />
        : <p className="text-sm text-ink-tertiary" data-empty="genealogy">No recorded {direction === 'Forward' ? 'use of this batch in an output batch' : 'input batch for this batch'}. Batches are linked only where an operator recorded the allocation.</p>}
    </div>
  );
}

function Overview({ t, batchNo, onChanged }: { t: TraceItem; batchNo: string; onChanged: () => void }) {
  const { canEdit, canApprove } = usePermissions();
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const q = t.quality;
  const act = async (event: 'Hold' | 'Release' | 'Reject') => {
    const reason = window.prompt(`Reason to ${event.toLowerCase()} batch ${batchNo}`);
    if (!reason?.trim()) return;
    setBusy(true); setProblem(null);
    try { await genealogy.setQuality({ requestKey: newKey(), itemCode: t.itemCode, batchNo, event, reason: reason.trim() }); onChanged(); } catch (e) { setProblem(errorText(e)); } finally { setBusy(false); }
  };
  const blocked = q?.status === 'OnHold' || q?.status === 'Failed' || q?.status === 'Rejected';
  const totals: [string, number, string][] = [['In stock (SAP)', t.stock.reduce((s, x) => s + x.quantity, 0), 'stock'], ['Received', t.totals.received, 'received'], ['Transferred', t.totals.transferred, 'transferred'],
    ['Consumed', t.totals.consumed, 'consumed'], ['Returned', t.totals.returned, 'returned'], ['Scrapped', t.totals.scrapped, 'scrapped'], ['Finished goods made (work order level)', t.totals.finishedGoodsProduced, 'fg']];
  return (
    <>
      <div className="grid gap-3 sm:grid-cols-3 lg:grid-cols-7 text-sm" data-section="trace-totals">
        {totals.map(([label, n, k]) => <div key={k} className="panel p-2"><div className="text-xs text-ink-tertiary">{label}</div><div className="font-semibold tabular-nums" data-total={k}>{qty.format(n)}</div></div>)}
      </div>
      <div className="text-sm">Stock per warehouse: {t.stock.length ? t.stock.map((s) => `${s.warehouse} ${qty.format(s.quantity)}`).join(' · ') : 'none in SAP'}
        {t.workOrders.length > 0 && <> · Work orders: {t.workOrders.join(', ')}</>}{t.jobCards.length > 0 && <> · Job cards: {t.jobCards.join(', ')}</>}</div>
      {t.origin && <p className="text-sm" data-origin>{t.origin}</p>}
      {(t.warnings ?? []).map((w) => <Note key={w} tone="warning">{w}</Note>)}

      <div className="panel p-3 space-y-2" data-section="batch-quality">
        <div className="flex flex-wrap items-center gap-3">
          <h3 className="text-sm font-semibold text-ink-primary">Quality</h3><StatusBadge status={q?.status ?? 'NotInspected'} />
          {q?.reason && <span className="text-sm text-ink-secondary">{q.reason}</span>}
          {blocked && <span className="text-xs text-danger">This batch cannot be transferred, issued or consumed until it is released.</span>}
          {canEdit && q?.status !== 'OnHold' && q?.status !== 'Rejected' && <button className="btn-secondary btn-compact" disabled={busy} onClick={() => void act('Hold')}>Hold</button>}
          {canApprove && blocked && <button className="btn-secondary btn-compact" disabled={busy} onClick={() => void act('Release')}>Release</button>}
          {canApprove && q?.status !== 'Rejected' && <button className="btn-ghost btn-compact text-danger" disabled={busy} onClick={() => void act('Reject')}>Reject</button>}
        </div>
        {problem && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{problem}</div>}
        {(t.qualityEvents ?? []).length > 0 && <ul className="text-xs text-ink-secondary" data-list="quality-events">{t.qualityEvents!.map((e) => <li key={e.id}>{day(e.createdAt)} · {e.eventType} by {e.createdBy}: {e.reason}</li>)}</ul>}
      </div>

      <Block title="Inspections" tbl="trace-inspections" empty="No inspection names this batch." cols={['Date', 'Inspection', 'Type', 'Result', 'Work order', 'Operation', 'Inspected', 'Rejected', 'By']}
        rows={(t.inspections ?? []).map((i) => [day(i.inspectedAt), i.number, i.inspectionType, <StatusBadge key="s" status={i.status} />, <Link key="w" className={link} to={`/ppc/work-orders/${i.workOrderId}`}>{i.workOrderNumber}</Link>, i.operation ?? '—', i.inspectedQty == null ? '—' : qty.format(i.inspectedQty), i.rejectedQty == null ? '—' : qty.format(i.rejectedQty), i.inspector])} />
      <Block title="Scrap" tbl="trace-scrap" empty="No scrap names this batch." cols={['Date', 'Entry', 'Kind', 'Quantity', 'Work order', 'Batch allocation', 'Status', 'Reason']}
        rows={(t.scrap ?? []).map((s) => [day(s.scrapDate), s.number, `${s.kind} · ${s.category}`, qty.format(s.quantity), <Link key="w" className={link} to={`/ppc/work-orders/${s.workOrderId}`}>{s.workOrderNumber}</Link>, s.batchAllocation === 'Unallocated' ? <span key="u" className="badge-warning">Unallocated</span> : s.batchAllocation, <StatusBadge key="s" status={s.status} />, s.reason])} />
      <Block title="Rework" tbl="trace-rework" empty="No rework names this batch." cols={['Rework', 'Work order', 'Batch', 'Result batch', 'Units', 'Recovered', 'Scrapped', 'Status', 'Reason']}
        rows={(t.rework ?? []).map((r) => [r.number, <Link key="w" className={link} to={`/ppc/work-orders/${r.workOrderId}`}>{r.workOrderNumber}</Link>, r.batchNo ?? '—', r.resultBatchNo ?? '—', qty.format(r.quantity), qty.format(r.goodQty), qty.format(r.scrapQty), <StatusBadge key="s" status={r.status} />, r.reason])} />
      <Block title="Recorded genealogy (input batch → output batch)" tbl="trace-genealogy" empty="No input→output allocation is recorded for this batch." cols={['When', 'Input', 'Output', 'Quantity', 'Work order', 'Receipt', 'Type', 'Status']}
        rows={(t.genealogy ?? []).map((g) => [day(g.createdAt), `${g.inputItem} ${g.inputBatch}`, `${g.outputItem} ${g.outputBatch}`, qty.format(g.quantity), <Link key="w" className={link} to={`/ppc/work-orders/${g.workOrderId}`}>{g.workOrderNumber}</Link>, g.receiptNumber ?? g.reworkNumber ?? '—', g.eventType, <StatusBadge key="s" status={g.status} />])} />

      <div>
        <h3 className="text-sm font-semibold text-ink-primary mb-1">SAP documents</h3>
        <div className="overflow-x-auto"><table className="sheet text-sm" data-table="trace-sap">
          <thead><tr><th>Date</th><th>Document</th><th>Number</th><th>Counterparty</th><th>Warehouse</th><th className="num">Quantity</th></tr></thead>
          <tbody>
            {t.sapDocuments.map((d) => <tr key={`${d.docType}-${d.docEntry}-${d.warehouse}`} className="border-b border-border"><td className="px-3 py-1">{day(d.docDate)}</td><td className="px-3">{d.documentType}</td><td className="px-3">{d.docNum}</td><td className="px-3">{d.counterparty ?? '—'}</td><td className="px-3">{d.warehouse ?? '—'}</td><td className={`px-3 num tabular-nums ${d.quantity < 0 ? 'text-danger' : ''}`}>{qty.format(d.quantity)}</td></tr>)}
            {t.sapDocuments.length === 0 && <tr><td colSpan={6} className="px-3 py-2 text-ink-tertiary">No SAP document moved this batch.</td></tr>}
          </tbody>
        </table></div>
      </div>

      <div>
        <h3 className="text-sm font-semibold text-ink-primary mb-1">Portal movements</h3>
        <div className="overflow-x-auto"><table className="sheet text-sm" data-table="trace-movements">
          <thead><tr><th>Date</th><th>Type</th><th className="num">Quantity</th><th>From</th><th>To</th><th>Work order</th><th>Job card</th><th>Transfer</th><th>Status</th><th>SAP</th></tr></thead>
          <tbody>
            {t.movements.map((m) => (
              <tr key={m.id} className={`border-b border-border ${m.status === 'Reversed' ? 'line-through text-ink-tertiary' : ''}`} data-trace-movement={m.movementType}>
                <td className="px-3 py-1">{day(m.movementDate)}</td><td className="px-3">{m.movementType}</td><td className="px-3 num tabular-nums">{qty.format(m.quantity)}</td><td className="px-3">{m.fromWarehouse ?? '—'}</td><td className="px-3">{m.toWarehouse ?? '—'}</td>
                <td className="px-3"><Link className={link} to={`/ppc/work-orders/${m.workOrderId}`}>{m.workOrderNumber}</Link></td>
                <td className="px-3">{m.jobCardId ? <Link className={link} to={`/ppc/job-cards/${m.jobCardId}`}>{m.jobCardNumber}</Link> : '—'}</td>
                <td className="px-3">{m.transferId ? <Link className={link} to={`/ppc/material-transfers/${m.transferId}`}>{m.transferNumber}</Link> : '—'}</td>
                <td className="px-3"><StatusBadge status={m.status} /></td><td className="px-3 text-xs">{m.sapStatus === 'Posted' ? 'Posted' : 'Not posted'}</td>
              </tr>
            ))}
            {t.movements.length === 0 && <tr><td colSpan={10} className="px-3 py-2 text-ink-tertiary">No portal movement of this batch.</td></tr>}
          </tbody>
        </table></div>
      </div>

      {t.receivedInto.length > 0 && (
        <div>
          <h3 className="text-sm font-semibold text-ink-primary mb-1">Finished goods received into this batch</h3>
          <ul className="text-sm list-disc pl-5" data-section="trace-received">{t.receivedInto.map((r) => <li key={r.id}>{day(r.receiptDate)}: {qty.format(r.quantity)} into {r.warehouse} by <Link className={link} to={`/ppc/work-orders/${r.workOrderId}`}>{r.workOrderNumber}</Link>{r.newBatch ? ' (opened the batch)' : ''} · {r.status}</li>)}</ul>
        </div>
      )}

      <details className="text-sm" data-section="work-order-level">
        <summary className="cursor-pointer text-ink-secondary">Work order level view (every batch the same work orders consumed or received; this is not an allocation)</summary>
        <div className="grid gap-4 lg:grid-cols-2 mt-2">
          <div data-section="trace-forward"><h4 className="font-semibold mb-1">Received by the work orders that consumed it</h4>
            {t.forward.length === 0 ? <p className="text-ink-tertiary">None.</p> : <ul className="list-disc pl-5">{t.forward.map((r) => <li key={r.id}>{r.workOrderNumber}: {qty.format(r.quantity)} {r.itemCode} batch {r.batchNo ?? '—'} on {day(r.receiptDate)}</li>)}</ul>}</div>
          <div data-section="trace-backward"><h4 className="font-semibold mb-1">Consumed by the work orders that received it</h4>
            {t.backward.length === 0 ? <p className="text-ink-tertiary">None.</p> : <ul className="list-disc pl-5">{t.backward.map((c) => <li key={`${c.workOrderId}-${c.itemCode}-${c.batchNo}`}>{c.workOrderNumber}: {qty.format(c.consumed)} {c.itemCode} batch {c.batchNo ?? '—'}</li>)}</ul>}</div>
        </div>
      </details>
    </>
  );
}

function Block({ title, tbl, cols, rows, empty }: { title: string; tbl: string; cols: string[]; rows: React.ReactNode[][]; empty: string }) {
  return (
    <div>
      <h3 className="text-sm font-semibold text-ink-primary mb-1">{title}</h3>
      <div className="overflow-x-auto"><table className="sheet text-sm" data-table={tbl}>
        <thead><tr>{cols.map((c) => <th key={c}>{c}</th>)}</tr></thead>
        <tbody>
          {rows.length === 0 ? <tr><td colSpan={cols.length} className="px-3 py-2 text-ink-tertiary">{empty}</td></tr>
            : rows.map((r, i) => <tr key={i} className="border-b border-border">{r.map((c, j) => <td key={j} className="px-3 py-1">{c}</td>)}</tr>)}
        </tbody>
      </table></div>
    </div>
  );
}

/** Every portal batch movement (originals and reversals), filtered, sorted and paged on the server. */
function Register({ batch, item }: { batch: string; item: string }) {
  const [f, setF] = useState({ search: '', batchNo: batch, itemCode: item, warehouse: '', workOrderId: '', movementType: '', status: '', from: '', to: '' });
  const [applied, setApplied] = useState(f);
  const [sort, setSort] = useState('at');
  const [desc, setDesc] = useState(true);
  const [page, setPage] = useState(1);
  const [size, setSize] = useState(25);
  const [data, setData] = useState<RegisterPage | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);

  const query = useCallback((p: number, s: number) => ({ ...applied, workOrderId: applied.workOrderId ? Number(applied.workOrderId.replace(/\D/g, '')) || undefined : undefined, sort, desc, page: p, pageSize: s }), [applied, sort, desc]);
  useEffect(() => {
    let live = true;
    setLoading(true); setError(null);
    genealogy.register(query(page, size)).then((d) => live && setData(d)).catch((e) => live && setError(errorText(e))).finally(() => live && setLoading(false));
    return () => { live = false; };
  }, [query, page, size]);

  const pages = data ? Math.max(1, Math.ceil(data.totalCount / data.pageSize)) : 1;
  const apply = (e: React.FormEvent) => { e.preventDefault(); setPage(1); setApplied(f); };
  const csv = async () => {
    const all = await genealogy.register(query(1, 500));
    downloadCsv(`batch-movements-${new Date().toISOString().slice(0, 10)}.csv`,
      ['Date', 'Batch', 'Item', 'Movement', 'From', 'To', 'Quantity', 'UOM', 'Work order', 'Job card', 'Operation', 'Source document', 'Reference', 'User', 'Status', 'Origin'],
      all.items.map((r) => [r.at.slice(0, 19).replace('T', ' '), r.batchNo, r.itemCode, r.movementType, r.fromWarehouse, r.toWarehouse, r.quantity, r.uom, r.workOrderNumber, r.jobCardNumber, r.operation, r.sourceDocument, r.reference, r.user, r.status, r.origin]),
      all.totalCount > 500 ? [[`Only the first 500 of ${all.totalCount} rows are exported. Narrow the filters to export the rest.`]] : []);
  };
  const sortHeader = (key: string, label: string, cls = '') => (
    <th key={key} className={cls} aria-sort={sort === key ? (desc ? 'descending' : 'ascending') : 'none'}>
      <button type="button" className="font-semibold" onClick={() => { if (sort === key) setDesc(!desc); else { setSort(key); setDesc(false); } setPage(1); }}>{label}{sort === key ? (desc ? ' ▾' : ' ▴') : ''}</button>
    </th>
  );
  const textFilters = [['search', 'Search'], ['batchNo', 'Batch'], ['itemCode', 'Item'], ['warehouse', 'Warehouse'], ['workOrderId', 'Work order']] as const;

  return (
    <div className="space-y-3" data-section="batch-register">
      <form className="card grid gap-3 sm:grid-cols-3 lg:grid-cols-5 items-end" onSubmit={apply} aria-label="Register filters">
        {textFilters.map(([k, label]) => <label key={k} className="flex flex-col gap-1 text-sm">{label}<input className="ctl" aria-label={`Register ${label}`} value={f[k]} onChange={(e) => setF({ ...f, [k]: e.target.value })} /></label>)}
        <label className="flex flex-col gap-1 text-sm">Movement<select className="ctl" aria-label="Register movement" value={f.movementType} onChange={(e) => setF({ ...f, movementType: e.target.value })}>{MOVEMENT_TYPES.map((m) => <option key={m} value={m}>{m || 'All'}</option>)}</select></label>
        <label className="flex flex-col gap-1 text-sm">Status<select className="ctl" aria-label="Register status" value={f.status} onChange={(e) => setF({ ...f, status: e.target.value })}><option value="">All</option><option value="Posted">Posted</option><option value="Reversed">Reversed</option></select></label>
        <label className="flex flex-col gap-1 text-sm">From<input className="ctl" type="date" aria-label="Register from" value={f.from} onChange={(e) => setF({ ...f, from: e.target.value })} /></label>
        <label className="flex flex-col gap-1 text-sm">To<input className="ctl" type="date" aria-label="Register to" value={f.to} onChange={(e) => setF({ ...f, to: e.target.value })} /></label>
        <div className="flex gap-2"><button className="btn-primary">Apply</button><button type="button" className="btn-secondary" onClick={() => void csv()} disabled={!data || data.totalCount === 0}>Export CSV</button></div>
      </form>
      {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
      {data && <Note>{data.note}</Note>}
      <div className="overflow-x-auto" data-table="batch-register">
        <table className="sheet text-sm">
          <thead><tr>{sortHeader('at', 'Date')}{sortHeader('batch', 'Batch')}{sortHeader('item', 'Item')}{sortHeader('type', 'Movement')}<th>From</th><th>To</th>{sortHeader('quantity', 'Quantity', 'num')}{sortHeader('workorder', 'Work order')}<th>Job card</th><th>Operation</th><th>Source</th><th>User</th><th>Status</th><th>Origin</th></tr></thead>
          <tbody>
            {loading && !data && <tr><td colSpan={14} className="px-3 py-3 text-ink-tertiary">Loading…</td></tr>}
            {data?.items.length === 0 && <tr><td colSpan={14} className="px-3 py-3 text-ink-tertiary" data-empty="register">No batch movement matches these filters.</td></tr>}
            {data?.items.map((r, i) => (
              <tr key={`${r.sourceDocument}-${r.at}-${i}`} className={`border-b border-border ${r.status === 'Reversed' ? 'text-ink-tertiary' : ''}`} data-register-row={r.movementType} data-register-status={r.status}>
                <td className="px-3 py-1 whitespace-nowrap">{day(r.at)}</td>
                <td className="px-3"><Link className={link} to={`/ppc/batch-trace?batch=${encodeURIComponent(r.batchNo)}&item=${encodeURIComponent(r.itemCode)}`}>{r.batchNo}</Link></td>
                <td className="px-3">{r.itemCode}</td><td className="px-3">{r.movementType}</td><td className="px-3">{r.fromWarehouse ?? '—'}</td><td className="px-3">{r.toWarehouse ?? '—'}</td>
                <td className="px-3 num tabular-nums">{qty.format(r.quantity)}{r.uom ? ` ${r.uom}` : ''}</td>
                <td className="px-3">{r.workOrderId ? <Link className={link} to={`/ppc/work-orders/${r.workOrderId}`}>{r.workOrderNumber}</Link> : '—'}</td>
                <td className="px-3">{r.jobCardId ? <Link className={link} to={`/ppc/job-cards/${r.jobCardId}`}>{r.jobCardNumber}</Link> : '—'}</td>
                <td className="px-3">{r.operation ?? '—'}</td>
                <td className="px-3">{r.sourceLink ? <Link className={link} to={r.sourceLink}>{r.sourceDocument}</Link> : r.sourceDocument}</td>
                <td className="px-3">{r.user}</td><td className="px-3"><StatusBadge status={r.status} /></td><td className="px-3 text-xs">{r.origin}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <div className="flex flex-wrap items-center gap-3 text-sm" data-section="register-pager">
        <span>{data ? `${data.totalCount} movements` : ''}</span>
        <button className="btn-secondary btn-compact" disabled={page <= 1 || loading} onClick={() => setPage(page - 1)}>Previous</button>
        <span>Page {page} of {pages}</span>
        <button className="btn-secondary btn-compact" disabled={page >= pages || loading} onClick={() => setPage(page + 1)}>Next</button>
        <label className="flex items-center gap-1">Rows<select className="ctl" aria-label="Rows per page" value={size} onChange={(e) => { setSize(Number(e.target.value)); setPage(1); }}>{[10, 25, 50, 100].map((n) => <option key={n} value={n}>{n}</option>)}</select></label>
      </div>
    </div>
  );
}
