import { useState } from 'react';
import { Link } from 'react-router-dom';
import { ppc, type ItemRow } from '../api';
import DataGrid from '../components/DataGrid';
import { Field, PageHeader, qty, useDebounced, useLoad } from '../shared';

const EMPTY = { search: '', group: '', kind: '', method: '', state: '', hasBom: '' };

export default function PpcItems() {
  const [filters, setFilters] = useState(EMPTY);
  const [page, setPage] = useState(1);
  const query = useDebounced({ ...filters, page, pageSize: 50 });
  const { data, error, loading, reload } = useLoad(() => ppc.items(query), JSON.stringify(query));
  const groups = useLoad(() => ppc.itemGroups(), 'groups');
  const set = (patch: Partial<typeof EMPTY>) => { setFilters((f) => ({ ...f, ...patch })); setPage(1); };
  const select = (key: keyof typeof EMPTY, label: string, options: [string, string][]) => (
    <Field label={label}><select className="ctl w-full" value={filters[key]} onChange={(e) => set({ [key]: e.target.value })}><option value="">All</option>{options.map(([v, t]) => <option key={v} value={v}>{t}</option>)}</select></Field>
  );
  const yes = (v: boolean) => (v ? 'Yes' : '—');

  return (
    <div className="space-y-4">
      <PageHeader title="Item Master" subtitle="Every item in the SAP company, read only. Stock figures are totals over all warehouses." />
      <div className="panel p-3 grid grid-cols-2 md:grid-cols-4 xl:grid-cols-6 gap-3">
        <Field label="Item code or name"><input className="ctl w-full" value={filters.search} onChange={(e) => set({ search: e.target.value })} /></Field>
        {select('group', 'Item group', (groups.data ?? []).map((g) => [g.code, g.name ?? g.code]))}
        {select('kind', 'Item type', [['inventory', 'Inventory'], ['sales', 'Sales'], ['purchase', 'Purchase']])}
        {select('method', 'Procurement', [['make', 'Make'], ['buy', 'Buy']])}
        {select('state', 'Status', [['active', 'Active'], ['inactive', 'Inactive (frozen)']])}
        {select('hasBom', 'Production BOM', [['true', 'Has one'], ['false', 'None']])}
      </div>
      <DataGrid<ItemRow> data={data} error={error} loading={loading} retry={reload} onPage={setPage} rowKey={(r) => r.itemCode} empty="No items match."
        columns={[
          { header: 'Item code', cell: (r) => <span className="font-medium whitespace-nowrap">{r.itemCode}</span> },
          { header: 'Name', cell: (r) => r.itemName },
          { header: 'UoM', cell: (r) => r.uom },
          { header: 'Group', cell: (r) => r.groupName },
          { header: 'Inventory', cell: (r) => yes(r.inventory) },
          { header: 'Sales', cell: (r) => yes(r.sales) },
          { header: 'Purchase', cell: (r) => yes(r.purchase) },
          { header: 'Procurement', cell: (r) => r.method ?? '—' },
          { header: 'BOM', cell: (r) => (r.hasBom ? <Link className="text-brand-600 dark:text-brand-400 hover:underline" to={`/ppc/boms?code=${encodeURIComponent(r.itemCode)}`}>View</Link> : r.method === 'Make' ? <span className="badge-warning">Missing</span> : '—') },
          { header: 'Phantom', cell: (r) => yes(r.phantom) },
          { header: 'Lead days', right: true, cell: (r) => r.leadTimeDays },
          { header: 'Min level', right: true, cell: (r) => qty.format(r.minLevel) },
          { header: 'Vendor', cell: (r) => r.preferredVendor ?? '—' },
          { header: 'On hand', right: true, cell: (r) => qty.format(r.onHand) },
          { header: 'Committed', right: true, cell: (r) => qty.format(r.committed) },
          { header: 'Ordered', right: true, cell: (r) => qty.format(r.ordered) },
          { header: 'Status', cell: (r) => (r.inactive ? <span className="badge-neutral">Inactive</span> : <span className="badge-success">Active</span>) }
        ]} />
    </div>
  );
}
