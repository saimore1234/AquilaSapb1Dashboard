import { useState } from 'react';
import { ppc, type SupplyRow } from '../api';
import DataGrid from '../components/DataGrid';
import { Badge, day, Field, PageHeader, qty, useDebounced, useLoad } from '../shared';
import PpcTabs from './PpcTabs';

export default function PpcSupply() {
  const [kind, setKind] = useState<'purchase' | 'production'>('purchase');
  const [filters, setFilters] = useState({ search: '', warehouse: '', overdueDays: 30, countedOnly: false });
  const [page, setPage] = useState(1);
  const query = useDebounced({ ...filters, page, pageSize: 50 });
  const { data, error, loading, reload } = useLoad(() => (kind === 'purchase' ? ppc.purchaseSupply(query) : ppc.productionSupply(query)), `${kind}|${JSON.stringify(query)}`);
  const set = (patch: Partial<typeof filters>) => { setFilters((f) => ({ ...f, ...patch })); setPage(1); };
  const purchase = kind === 'purchase';

  return (
    <div className="space-y-4">
      <PageHeader title="Open Supply" subtitle="What SAP still expects to receive. Read only; MRP counts the rows marked Counted." />
      <PpcTabs value={kind} onChange={(k) => { setKind(k as typeof kind); setPage(1); }} tabs={[['purchase', 'Purchase orders'], ['production', 'Production orders']]} />
      <div className="panel p-3 flex flex-wrap items-end gap-3">
        <Field label="Search"><input className="ctl w-64" placeholder={purchase ? 'PO, vendor, item' : 'Order, item'} value={filters.search} onChange={(e) => set({ search: e.target.value })} /></Field>
        <Field label="Warehouse"><input className="ctl w-28" value={filters.warehouse} onChange={(e) => set({ warehouse: e.target.value })} /></Field>
        <Field label="Count overdue up to (days)"><input type="number" min={0} max={3650} className="ctl w-28" value={filters.overdueDays} onChange={(e) => set({ overdueDays: Math.max(0, Number(e.target.value) || 0) })} /></Field>
        <label className="ctl inline-flex items-center gap-2 cursor-pointer"><input type="checkbox" checked={filters.countedOnly} onChange={(e) => set({ countedOnly: e.target.checked })} /> Counted only</label>
      </div>
      <DataGrid<SupplyRow> data={data} error={error} loading={loading} retry={reload} onPage={setPage} rowKey={(r) => `${r.docEntry}|${r.itemCode}|${r.warehouse}|${r.expectedDate}|${r.ordered}|${r.open}`} empty="No open supply matches."
        columns={[
          { header: purchase ? 'PO number' : 'Production order', cell: (r) => r.docNum },
          ...(purchase ? [{ header: 'Vendor', cell: (r: SupplyRow) => <><div>{r.partnerName}</div><div className="text-xs text-ink-tertiary">{r.partnerCode}</div></> }] : []),
          { header: 'Item', cell: (r) => <><div className="font-medium">{r.itemCode}</div><div className="text-xs text-ink-tertiary">{r.itemName}</div></> },
          { header: 'Whs', cell: (r) => r.warehouse },
          { header: purchase ? 'Document date' : 'Planned start', cell: (r) => day(purchase ? r.documentDate : r.startDate) },
          { header: purchase ? 'Expected' : 'Planned end', cell: (r) => day(r.expectedDate) },
          { header: purchase ? 'Ordered' : 'Planned qty', right: true, cell: (r) => qty.format(r.ordered) },
          { header: purchase ? 'Received' : 'Completed', right: true, cell: (r) => qty.format(r.received) },
          { header: 'Open', right: true, cell: (r) => qty.format(r.open) },
          { header: 'Status', cell: (r) => <Badge text={r.status} /> },
          { header: 'In MRP', cell: (r) => (r.counted ? <span className="badge-success">Counted</span> : <span className="badge-neutral">Too old</span>) }
        ]} />
    </div>
  );
}
