import { useState } from 'react';
import { useSearchParams } from 'react-router-dom';
import { EmptyState, ErrorState, LoadingState } from '../../../components/StateViews';
import { ppc, type BomHeader } from '../api';
import BomTools from '../components/BomTools';
import BomTreeTable from '../components/BomTreeTable';
import DataGrid from '../components/DataGrid';
import { day, Field, PageHeader, qty, useDebounced, useLoad } from '../shared';

export default function PpcBoms() {
  const [params, setParams] = useSearchParams();
  const code = params.get('code') ?? '';
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(1);
  const [quantity, setQuantity] = useState(1);
  const query = useDebounced({ search, page, pageSize: 10 });
  const list = useLoad(() => ppc.boms(query), JSON.stringify(query));
  const amount = useDebounced(quantity);
  const tree = useLoad(() => (code ? ppc.bomTree(code, amount > 0 ? amount : 1) : Promise.resolve(null)), `${code}|${amount}`);

  return (
    <div className="space-y-4">
      <PageHeader title="BOM Explorer" subtitle="SAP production BOMs, exploded through every level. Read only." />
      <div className="panel p-3 flex flex-wrap gap-3">
        <Field label="Find a BOM"><input className="ctl w-72" placeholder="Item code or name" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} /></Field>
        <Field label="Quantity to explode"><input type="number" min="0.000001" step="any" className="ctl w-32" value={quantity} onChange={(e) => setQuantity(Number(e.target.value))} /></Field>
      </div>
      <DataGrid<BomHeader> data={list.data} error={list.error} loading={list.loading} retry={list.reload} onPage={setPage} rowKey={(r) => r.itemCode} empty="No production BOM matches."
        columns={[
          { header: 'Parent item', cell: (r) => <button className="font-medium text-brand-600 dark:text-brand-400 hover:underline" aria-current={r.itemCode === code} onClick={() => setParams({ code: r.itemCode })}>{r.itemCode}</button> },
          { header: 'Name', cell: (r) => r.itemName },
          { header: 'BOM quantity', right: true, cell: (r) => qty.format(r.quantity) },
          { header: 'Warehouse', cell: (r) => r.warehouse },
          { header: 'Lines', right: true, cell: (r) => r.components },
          { header: 'Changed', cell: (r) => day(r.updatedOn) }
        ]} />
      {!code ? <div className="card"><EmptyState message="Choose a parent item above to see its components." /></div>
        : tree.error ? <div className="card"><ErrorState message={tree.error} onRetry={tree.reload} /></div>
          : tree.loading || !tree.data ? <LoadingState label="Reading the bill of materials…" />
            : <><h2 className="font-semibold text-ink-primary">{tree.data.itemCode} · {tree.data.itemName}</h2><BomTools key={tree.data.itemCode} tree={tree.data} quantity={amount > 0 ? amount : 1} /><BomTreeTable roots={[tree.data]} /></>}
      <p className="text-xs text-ink-tertiary">SAP B1 production BOMs have no version number. Resource lines are not shown. By-products show a negative quantity.</p>
    </div>
  );
}
