import { useState } from 'react';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../components/StateViews';
import { useToast } from '../../context/ToastContext';
import { errorText } from '../../features/ppc/api';
import { useLoad } from '../../features/ppc/shared';
import { DocTable, fmt, type Column } from '../../features/ppc/kit/table';
import { DocLink, ItemCell, SalesOrderLink, docNumber } from '../../features/ppc/kit/links';
import { StatusBadge } from '../../features/ppc/kit/status';
import { ActivityList, DocumentHeader, InfoGrid, ListHeader, Notice, Section } from '../../features/ppc/kit/document';
import { portalPurchase, type PortalPurchaseLine, type PortalPurchaseOrder, type PortalPurchaseRequest } from '../../features/ppc/mrp/decisions';

const STATUSES = ['', 'Draft', 'Approved', 'Rejected', 'Converted'];
const money = (n: number | null | undefined, cur?: string | null) => (n == null ? '—' : `${fmt.money(n)}${cur ? ` ${cur}` : ''}`);

/** Draft purchase requests made from approved MRP buy quantities. Portal documents: nothing here is a SAP document. */
export function MrpPurchaseRequests() {
  const [params, setParams] = useSearchParams();
  const status = params.get('status') ?? '';
  const search = params.get('search') ?? '';
  const page = Number(params.get('page') ?? 1);
  const list = useLoad(() => portalPurchase.requests({ status, search, page, pageSize: 25 }), `prq:${status}:${search}:${page}`);
  const set = (k: string, v: string) => { const n = new URLSearchParams(params); if (v) n.set(k, v); else n.delete(k); if (k !== 'page') n.delete('page'); setParams(n); };
  const columns: Column<PortalPurchaseRequest>[] = [
    { key: 'no', header: 'Request', kind: 'id', cell: (r) => <DocLink value={r.number} />, sort: (r) => r.id },
    { key: 'status', header: 'Status', kind: 'status', cell: (r) => <StatusBadge status={r.status} /> },
    { key: 'supplier', header: 'Preferred supplier', cell: (r) => r.supplierCode ? <span>{r.supplierCode}<div className="text-xs text-ink-tertiary">{r.supplierName}</div></span> : <span className="text-warning">Not chosen</span> },
    { key: 'mrp', header: 'MRP', kind: 'id', cell: (r) => r.mrpId ? <DocLink value={`${docNumber('MRP', r.mrpId)}`} title={`version ${r.mrpVersionNo}`} /> : '—' },
    { key: 'so', header: 'Sales order', cell: (r) => <SalesOrderLink docNum={r.soDocNum} /> },
    { key: 'lines', header: 'Lines', kind: 'qty', cell: (r) => r.lineCount },
    { key: 'qty', header: 'Quantity', kind: 'qty', cell: (r) => fmt.qty(r.totalQty) },
    { key: 'value', header: 'Value', kind: 'money', cell: (r) => money(r.totalValue, r.currency) },
    { key: 'wh', header: 'Warehouse', cell: (r) => r.warehouse ?? 'Several' },
    { key: 'date', header: 'Required', kind: 'date', cell: (r) => fmt.date(r.requiredDate), sort: (r) => r.requiredDate },
    { key: 'by', header: 'Created', cell: (r) => <span className="text-xs">{fmt.dateTime(r.createdAt)}<div className="text-ink-tertiary">{r.createdBy}</div></span>, optional: true }
  ];
  return (
    <div className="space-y-4" data-page="mrp-purchase-requests">
      <ListHeader title="MRP Purchase Requests" section="Purchase" sectionTo="/purchase"
        subtitle="Draft requests made from approved MRP buy quantities. A purchase manager approves a request; only then can it become a draft purchase order. These are portal documents; nothing is sent to SAP." />
      <div className="flex flex-wrap gap-2">
        <input className="ctl" placeholder="Search number, item, supplier, SO" aria-label="Search requests" defaultValue={search} onKeyDown={(e) => { if (e.key === 'Enter') set('search', (e.target as HTMLInputElement).value); }} />
        <select className="ctl" aria-label="Request status" value={status} onChange={(e) => set('status', e.target.value)}>{STATUSES.map((s) => <option key={s} value={s}>{s || 'All statuses'}</option>)}</select>
        <Link className="btn-secondary ml-auto" to="/purchase/mrp-orders">Draft purchase orders</Link>
      </div>
      <DocTable table="mrp-purchase-requests" rows={list.data?.items} columns={columns} rowKey={(r) => r.id} loading={list.loading} error={list.error} retry={list.reload}
        page={page} totalPages={list.data?.totalPages} totalCount={list.data?.totalCount} onPage={(n) => set('page', String(n))} empty="No purchase requests yet. They are made when an MRP with buy quantities is approved." />
    </div>
  );
}

export function MrpPurchaseRequestDetail() {
  const id = Number(useParams().id);
  const toast = useToast();
  const loaded = useLoad(() => portalPurchase.request(id), `prq:${id}`);
  const [data, setData] = useState<PortalPurchaseRequest | null>(null);
  const r = data ?? loaded.data;
  const [busy, setBusy] = useState(false);
  const [supplier, setSupplier] = useState<Record<number, { code: string; price: string; currency: string }>>({});

  async function act(label: string, work: () => Promise<PortalPurchaseRequest>) {
    setBusy(true);
    try { setData(await work()); toast.show({ variant: 'success', title: label }); }
    catch (err) { toast.show({ variant: 'error', title: `${label}: not done`, description: errorText(err) }); }
    finally { setBusy(false); }
  }

  if (loaded.loading && !r) return <LoadingState />;
  if (loaded.error || !r) return <div className="card"><ErrorState message={loaded.error ?? 'Purchase request not found.'} onRetry={loaded.reload} /></div>;
  const draft = r.status === 'Draft';
  const lineCols: Column<PortalPurchaseLine>[] = [
    { key: 'n', header: '#', kind: 'id', cell: (l) => l.lineNumber },
    { key: 'item', header: 'Item', cell: (l) => <ItemCell code={l.itemCode} name={l.itemName} /> },
    { key: 'qty', header: 'Quantity', kind: 'qty', cell: (l) => `${fmt.qty(l.quantity)} ${l.uom ?? ''}` },
    { key: 'supplier', header: 'Supplier', cell: (l) => draft ? (
      <span className="flex flex-wrap gap-1 items-center" data-line-supplier={l.itemCode}>
        <input className="ctl w-24" aria-label={`Supplier for line ${l.lineNumber}`} placeholder="Code" value={supplier[l.id]?.code ?? l.supplierCode ?? ''} onChange={(e) => setSupplier((s) => ({ ...s, [l.id]: { ...(s[l.id] ?? { price: l.price?.toString() ?? '', currency: l.currency ?? '' }), code: e.target.value } }))} />
        <input className="ctl w-20" aria-label={`Price for line ${l.lineNumber}`} placeholder="Price" type="number" min={0} step="any" value={supplier[l.id]?.price ?? l.price?.toString() ?? ''} onChange={(e) => setSupplier((s) => ({ ...s, [l.id]: { ...(s[l.id] ?? { code: l.supplierCode ?? '', currency: l.currency ?? '' }), price: e.target.value } }))} />
        <input className="ctl w-14" aria-label={`Currency for line ${l.lineNumber}`} placeholder="Cur" maxLength={3} value={supplier[l.id]?.currency ?? l.currency ?? ''} onChange={(e) => setSupplier((s) => ({ ...s, [l.id]: { ...(s[l.id] ?? { code: l.supplierCode ?? '', price: l.price?.toString() ?? '' }), currency: e.target.value } }))} />
        {supplier[l.id] && <button className="btn-ghost !py-1" disabled={busy || !supplier[l.id].code.trim()} onClick={() => void act('Supplier set', () => portalPurchase.setSupplier(r.id, l.id, { supplierCode: supplier[l.id].code.trim(), price: supplier[l.id].price ? Number(supplier[l.id].price) : null, currency: supplier[l.id].currency.trim() || null, version: r.version }).then((x) => { setSupplier((s) => { const n = { ...s }; delete n[l.id]; return n; }); return x; }))}>Set</button>}
      </span>
    ) : (l.supplierCode ? <span>{l.supplierCode}<div className="text-xs text-ink-tertiary">{l.supplierName}</div></span> : <span className="text-warning">None</span>) },
    { key: 'sic', header: 'Supplier item', cell: (l) => l.supplierItemCode ?? '—', optional: true },
    { key: 'price', header: 'Price', kind: 'money', cell: (l) => money(l.price, l.currency) },
    { key: 'amount', header: 'Amount', kind: 'money', cell: (l) => money(l.amount, l.currency) },
    { key: 'wh', header: 'Warehouse', cell: (l) => l.warehouse },
    { key: 'date', header: 'Required', kind: 'date', cell: (l) => fmt.date(l.requiredDate) },
    { key: 'trace', header: 'MRP / SO', cell: (l) => <span className="text-xs">{l.mrpId ? <DocLink value={docNumber('MRP', l.mrpId)} /> : '—'} v{l.mrpVersionNo} · <SalesOrderLink docNum={l.soDocNum} line={l.soLineNum} /></span> },
    { key: 'po', header: 'Purchase order', kind: 'id', cell: (l) => l.orderId ? <DocLink value={docNumber('PPO', l.orderId)} /> : '—' }
  ];
  return (
    <div className="space-y-4" data-page="mrp-purchase-request">
      <DocumentHeader kind="Purchase request (portal)" number={r.number} status={r.status} trail={[{ label: 'Purchase', to: '/purchase' }, { label: 'MRP Purchase Requests', to: '/purchase/mrp-requests' }, { label: r.number }]}
        createdBy={r.createdBy} createdAt={r.createdAt}
        facts={[{ label: 'Preferred supplier', value: r.supplierCode ? `${r.supplierCode} ${r.supplierName ?? ''}` : 'Not chosen' }, { label: 'Required', value: fmt.date(r.requiredDate) }, { label: 'Quantity', value: fmt.qty(r.totalQty) }, { label: 'Value', value: money(r.totalValue, r.currency) }]}
        actions={<>
          {draft && <button className="btn-secondary text-danger" disabled={busy} onClick={() => { const c = window.prompt('Reject: give the reason'); if (c?.trim()) void act('Request rejected', () => portalPurchase.decide(r.id, 'Rejected', r.version, c.trim())); }}>Reject</button>}
          {draft && <button className="btn-primary" disabled={busy} onClick={() => { const c = window.prompt('Approve: comment (optional)', ''); if (c !== null) void act('Request approved', () => portalPurchase.decide(r.id, 'Approved', r.version, c.trim() || null)); }}>Approve request</button>}
          {r.status === 'Approved' && <button className="btn-primary" disabled={busy || r.missingSuppliers > 0} title={r.missingSuppliers ? 'Every line needs a supplier' : undefined} onClick={() => void act('Draft purchase order created', () => portalPurchase.convert(r.id, r.version))}>Convert to purchase order</button>}
        </>} />
      {r.missingSuppliers > 0 && <Notice tone="warning">{r.missingSuppliers} line(s) have no supplier. {draft ? 'Set the supplier before approving;' : 'The request cannot be'} converted to a purchase order without one.</Notice>}
      <Notice>A portal document. Approving and converting creates no SAP purchase request or order; SAP posting stays disabled.</Notice>
      <Section title="Details">
        <InfoGrid items={[
          { label: 'MRP', value: r.mrpId ? <DocLink value={docNumber('MRP', r.mrpId)} /> : '—' }, { label: 'MRP version', value: r.mrpVersionNo ? `v${r.mrpVersionNo}` : '—' },
          { label: 'Sales order', value: <SalesOrderLink docNum={r.soDocNum} /> }, { label: 'Customer', value: r.customerName }, { label: 'Warehouse', value: r.warehouse ?? 'Several' },
          { label: 'Decided', value: r.decidedBy ? `${r.decidedBy} · ${fmt.dateTime(r.decidedAt)}${r.decisionComment ? ` · ${r.decisionComment}` : ''}` : '—' }, { label: 'Remarks', value: r.remarks }
        ]} />
      </Section>
      <Section title="Lines" flush><DocTable table="request-lines" rows={r.lines} columns={lineCols} rowKey={(l) => l.id} rowAttrs={(l) => ({ 'data-line': l.itemCode })} /></Section>
      {r.orders.length > 0 && <Section title="Purchase orders">
        <ul className="text-sm space-y-1">{r.orders.map((o) => <li key={o.id} data-order={o.number}><DocLink value={o.number} /> <StatusBadge status={o.status} /> {o.supplierCode} · {fmt.qty(o.totalQty)} · {money(o.totalValue, o.currency)}</li>)}</ul>
      </Section>}
      <Section title="History"><ActivityList items={r.history.map((h) => ({ at: h.changedAt, who: h.changedBy, action: h.action, detail: h.detail }))} /></Section>
    </div>
  );
}

/** Draft purchase orders converted from approved MRP purchase requests. Portal documents only. */
export function MrpPurchaseOrders() {
  const [params, setParams] = useSearchParams();
  const search = params.get('search') ?? '';
  const page = Number(params.get('page') ?? 1);
  const list = useLoad(() => portalPurchase.orders({ search, page, pageSize: 25 }), `ppo:${search}:${page}`);
  const columns: Column<PortalPurchaseOrder>[] = [
    { key: 'no', header: 'Order', kind: 'id', cell: (o) => <DocLink value={o.number} />, sort: (o) => o.id },
    { key: 'status', header: 'Status', kind: 'status', cell: (o) => <StatusBadge status={o.status} /> },
    { key: 'supplier', header: 'Supplier', cell: (o) => <span>{o.supplierCode}<div className="text-xs text-ink-tertiary">{o.supplierName}</div></span> },
    { key: 'request', header: 'Request', kind: 'id', cell: (o) => <DocLink value={o.requestNumber} /> },
    { key: 'mrp', header: 'MRP', kind: 'id', cell: (o) => o.mrpId ? <DocLink value={docNumber('MRP', o.mrpId)} /> : '—' },
    { key: 'so', header: 'Sales order', cell: (o) => <SalesOrderLink docNum={o.soDocNum} /> },
    { key: 'qty', header: 'Quantity', kind: 'qty', cell: (o) => fmt.qty(o.totalQty) },
    { key: 'value', header: 'Value', kind: 'money', cell: (o) => money(o.totalValue, o.currency) },
    { key: 'date', header: 'Required', kind: 'date', cell: (o) => fmt.date(o.requiredDate) }
  ];
  return (
    <div className="space-y-4" data-page="mrp-purchase-orders">
      <ListHeader title="MRP Purchase Orders (draft)" section="Purchase" sectionTo="/purchase" subtitle="Draft purchase orders converted from approved MRP purchase requests, one per supplier. Portal documents: no SAP purchase order is created." />
      <input className="ctl" placeholder="Search item, supplier, SO" aria-label="Search orders" defaultValue={search} onKeyDown={(e) => { if (e.key === 'Enter') { const n = new URLSearchParams(params); n.set('search', (e.target as HTMLInputElement).value); setParams(n); } }} />
      <DocTable table="mrp-purchase-orders" rows={list.data?.items} columns={columns} rowKey={(o) => o.id} loading={list.loading} error={list.error} retry={list.reload}
        page={page} totalPages={list.data?.totalPages} totalCount={list.data?.totalCount} onPage={(n) => { const p = new URLSearchParams(params); p.set('page', String(n)); setParams(p); }} empty="No draft purchase orders yet." />
    </div>
  );
}

export function MrpPurchaseOrderDetail() {
  const id = Number(useParams().id);
  const loaded = useLoad(() => portalPurchase.order(id), `ppo:${id}`);
  const o = loaded.data;
  if (loaded.loading && !o) return <LoadingState />;
  if (loaded.error || !o) return <div className="card"><ErrorState message={loaded.error ?? 'Purchase order not found.'} onRetry={loaded.reload} /></div>;
  const cols: Column<PortalPurchaseLine>[] = [
    { key: 'n', header: '#', kind: 'id', cell: (l) => l.lineNumber },
    { key: 'item', header: 'Item', cell: (l) => <ItemCell code={l.itemCode} name={l.itemName} /> },
    { key: 'qty', header: 'Quantity', kind: 'qty', cell: (l) => `${fmt.qty(l.quantity)} ${l.purchaseUom ?? l.uom ?? ''}` },
    { key: 'sic', header: 'Supplier item', cell: (l) => l.supplierItemCode ?? '—' },
    { key: 'price', header: 'Price', kind: 'money', cell: (l) => money(l.price, l.currency) },
    { key: 'amount', header: 'Amount', kind: 'money', cell: (l) => money(l.amount, l.currency) },
    { key: 'wh', header: 'Warehouse', cell: (l) => l.warehouse },
    { key: 'date', header: 'Required', kind: 'date', cell: (l) => fmt.date(l.requiredDate) },
    { key: 'trace', header: 'Request / MRP / SO', cell: (l) => <span className="text-xs">{l.requestId ? <DocLink value={docNumber('PRQ', l.requestId)} /> : '—'} · {l.mrpId ? <DocLink value={docNumber('MRP', l.mrpId)} /> : '—'} v{l.mrpVersionNo} · <SalesOrderLink docNum={l.soDocNum} line={l.soLineNum} /></span> }
  ];
  return (
    <div className="space-y-4" data-page="mrp-purchase-order">
      <DocumentHeader kind="Purchase order (portal draft)" number={o.number} status={o.status} trail={[{ label: 'Purchase', to: '/purchase' }, { label: 'MRP Purchase Orders', to: '/purchase/mrp-orders' }, { label: o.number }]}
        createdBy={o.createdBy} createdAt={o.createdAt}
        facts={[{ label: 'Supplier', value: `${o.supplierCode} ${o.supplierName ?? ''}` }, { label: 'From request', value: <DocLink value={o.requestNumber} /> }, { label: 'Quantity', value: fmt.qty(o.totalQty) }, { label: 'Value', value: money(o.totalValue, o.currency) }]} />
      <Notice>A draft in the portal. No SAP purchase order is created; SAP posting stays disabled.</Notice>
      <Section title="Lines" flush><DocTable table="order-lines" rows={o.lines} columns={cols} rowKey={(l) => l.id} /></Section>
      <Section title="History"><ActivityList items={o.history.map((h) => ({ at: h.changedAt, who: h.changedBy, action: h.action, detail: h.detail }))} /></Section>
    </div>
  );
}
