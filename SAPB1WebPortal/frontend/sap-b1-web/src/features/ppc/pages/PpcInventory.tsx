import { useState } from 'react';
import StatCard from '../../../components/StatCard';
import { ppc, type InventoryRow } from '../api';
import DataGrid from '../components/DataGrid';
import WarehousePicker from '../components/WarehousePicker';
import { Field, PageHeader, qty, useDebounced, useLoad } from '../shared';

export default function PpcInventory() {
  const [search, setSearch] = useState('');
  const [show, setShow] = useState('stock');
  const [byWarehouse, setByWarehouse] = useState(false);
  const [warehouses, setWarehouses] = useState<string[]>([]);
  const [page, setPage] = useState(1);
  const request = useDebounced({ query: { search, show: show === 'all' ? '' : show, byWarehouse, page, pageSize: 50 }, warehouses });
  const { data, error, loading, reload } = useLoad(() => ppc.inventory(request.query, request.warehouses), JSON.stringify(request));
  const first = () => setPage(1);
  const number = (v: number) => <span className={v < 0 ? 'text-danger font-semibold' : ''}>{qty.format(v)}</span>;

  return (
    <div className="space-y-4">
      <PageHeader title="Inventory by Warehouse" subtitle="Inventory items from SAP, read only." />
      <div className="panel p-3 flex flex-wrap items-end gap-3">
        <Field label="Item code or name"><input className="ctl w-64" value={search} onChange={(e) => { setSearch(e.target.value); first(); }} /></Field>
        <Field label="Show"><select className="ctl" value={show} onChange={(e) => { setShow(e.target.value); first(); }}>
          <option value="stock">With stock</option><option value="all">All</option><option value="zero">Zero stock</option><option value="short">Committed more than on hand</option><option value="belowmin">Below minimum stock</option>
        </select></Field>
        <Field label="View"><select className="ctl" value={byWarehouse ? 'w' : 'i'} onChange={(e) => { setByWarehouse(e.target.value === 'w'); first(); }}><option value="i">One row per item</option><option value="w">Item and warehouse</option></select></Field>
        <div><span className="ctl-label">Warehouses</span><WarehousePicker value={warehouses} onChange={(w) => { setWarehouses(w); first(); }} /></div>
      </div>
      {data && (
        <div className="grid grid-cols-3 gap-3">
          <StatCard variant="compact" label="Rows" value={data.totalCount.toLocaleString('en-IN')} />
          <StatCard variant="compact" label="With stock" value={data.itemsWithStock.toLocaleString('en-IN')} />
          <StatCard variant="compact" label="Committed over on hand" value={data.itemsShort.toLocaleString('en-IN')} />
        </div>
      )}
      <DataGrid<InventoryRow> data={data} error={error} loading={loading} retry={reload} onPage={setPage} rowKey={(r) => `${r.itemCode}|${r.warehouse}`} empty="No inventory rows match."
        columns={[
          { header: 'Item code', cell: (r) => <span className="font-medium whitespace-nowrap">{r.itemCode}</span> },
          { header: 'Name', cell: (r) => r.itemName },
          ...(request.query.byWarehouse ? [{ header: 'Warehouse', cell: (r: InventoryRow) => r.warehouse }] : []),
          { header: 'UoM', cell: (r) => r.uom },
          { header: 'On hand', right: true, cell: (r) => number(r.onHand) },
          { header: 'Committed', right: true, cell: (r) => number(r.committed) },
          { header: 'Ordered', right: true, cell: (r) => number(r.ordered) },
          { header: 'Free', right: true, cell: (r) => number(r.free) },
          { header: 'Available', right: true, cell: (r) => number(r.available) },
          { header: 'Min stock', right: true, cell: (r) => qty.format(r.minStock) }
        ]} />
      <p className="text-xs text-ink-tertiary">
        Free = on hand − committed. Available = on hand − committed + ordered, as in the SAP B1 item master. Committed and ordered include old open documents that SAP still carries;
        MRP applies its own age rule to supply. Item totals add the chosen warehouses once each.
      </p>
    </div>
  );
}
