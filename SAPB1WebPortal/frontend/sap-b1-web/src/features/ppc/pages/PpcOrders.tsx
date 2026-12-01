import { Link, useSearchParams } from 'react-router-dom';
import { Download } from 'lucide-react';
import Pagination from '../../../components/Pagination';
import { EmptyState, ErrorState } from '../../../components/StateViews';
import { downloadCsv } from '../../../components/sales/salesUtils';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc, type Query } from '../api';
import { Badge, day, Field, isoDay, PageHeader, qty, todayIso, useDebounced, useLoad } from '../shared';
import { TableSkeletonRows } from '../ui';

const FILTERS = ['search', 'status', 'item', 'customer', 'warehouse', 'salesOrder', 'priority', 'dateFrom', 'dateTo', 'delayedOnly'] as const;

export default function PpcOrders() {
  const [params, setParams] = useSearchParams();
  const toast = useToast();
  const { canExport } = usePermissions();
  const get = (k: string) => params.get(k) ?? '';
  const page = Number(params.get('page')) || 1;
  const filters: Query = Object.fromEntries(FILTERS.map((k) => [k, get(k)]));
  const query = useDebounced<Query>({ ...filters, page, pageSize: 50 });
  const { data, error, loading, reload } = useLoad(() => ppc.orders(query), JSON.stringify(query));

  // filters live in the address (dashboard cards link here); changing one goes back to page 1
  const set = (k: string, v: string) => setParams((current) => {
    const next = new URLSearchParams(current);
    if (v) next.set(k, v); else next.delete(k);
    if (k !== 'page') next.delete('page');
    return next;
  }, { replace: true });

  async function exportCsv() {
    try {
      const all = await ppc.orders({ ...filters, page: 1, pageSize: 500 });
      downloadCsv(`production-orders-${todayIso()}.csv`, ['Order', 'Item', 'Description', 'Warehouse', 'Planned', 'Completed', 'Remaining', 'Status', 'Start', 'Due', 'Priority', 'Sales order', 'Delayed'],
        all.items.map((o) => [o.docNum, o.itemCode, o.itemName, o.warehouse, o.plannedQuantity, o.completedQuantity, Math.max(0, o.plannedQuantity - o.completedQuantity), o.status,
          isoDay(o.startDate), isoDay(o.dueDate), o.priority, o.salesOrder, o.isDelayed ? 'Yes' : 'No']));
      if (all.totalCount > 500) toast.show({ variant: 'warning', title: 'Export shortened', description: `The first 500 of ${all.totalCount} orders were exported. Narrow the filters.` });
    } catch (err) {
      toast.show({ variant: 'error', title: 'Export failed', description: errorText(err) });
    }
  }

  const text = (k: string, label: string, props: React.InputHTMLAttributes<HTMLInputElement> = {}) => (
    <Field label={label}><input className="ctl w-full" value={get(k)} onChange={(e) => set(k, e.target.value)} {...props} /></Field>
  );

  return (
    <div className="space-y-4">
      <PageHeader title="Production Orders" subtitle="SAP work orders, read only. Open one for its components and material availability.">
        {canExport && <button className="btn-secondary" disabled={!data?.totalCount} onClick={exportCsv}><Download className="h-4 w-4" /> CSV</button>}
      </PageHeader>
      <div className="panel p-3 grid grid-cols-2 md:grid-cols-5 gap-3">
        {text('search', 'Search', { placeholder: 'Order or item' })}
        <Field label="Status"><select className="ctl w-full" value={get('status')} onChange={(e) => set('status', e.target.value)}><option value="">All but cancelled</option><option value="planned">Planned</option><option value="released">Released</option><option value="closed">Closed</option><option value="cancelled">Cancelled</option></select></Field>
        {text('item', 'Product', { placeholder: 'Item code' })}
        {text('customer', 'Customer', { placeholder: 'Code' })}
        {text('warehouse', 'Warehouse', { placeholder: 'Code' })}
        {text('salesOrder', 'Sales order', { inputMode: 'numeric' })}
        {text('priority', 'Priority', { inputMode: 'numeric' })}
        {text('dateFrom', 'Due from', { type: 'date' })}
        {text('dateTo', 'Due to', { type: 'date' })}
        <label className="ctl inline-flex items-center gap-2 self-end cursor-pointer"><input type="checkbox" checked={get('delayedOnly') === 'true'} onChange={(e) => set('delayedOnly', e.target.checked ? 'true' : '')} /> Delayed only</label>
      </div>
      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <div className="overflow-x-auto">
            <table className="sheet">
              <thead><tr className="text-left text-xs uppercase text-ink-tertiary border-b border-border">{['Order', 'Product', 'Whs', 'Planned', 'Completed', 'Progress', 'Status', 'Start', 'Due', 'Priority', 'Sales order'].map((h) => <th key={h} className="px-3 py-2">{h}</th>)}</tr></thead>
              <tbody>
                {loading ? <TableSkeletonRows columns={11} /> : !data?.items.length ? <tr><td colSpan={11}><EmptyState message="No production orders match." /></td></tr> : data.items.map((o) => {
                  const done = o.plannedQuantity > 0 ? Math.min(100, Math.round((o.completedQuantity / o.plannedQuantity) * 100)) : 0;
                  return (
                    <tr key={o.docEntry} className="border-b border-border hover:bg-surface-tertiary/60">
                      <td className="px-3 py-1.5"><Link className="font-medium text-brand-600 dark:text-brand-400 hover:underline" to={`/production/orders/${o.docEntry}`}>{o.docNum}</Link></td>
                      <td className="px-3"><div>{o.itemCode}</div><div className="text-xs text-ink-tertiary">{o.itemName}</div></td>
                      <td className="px-3">{o.warehouse}</td><td className="px-3 tabular-nums">{qty.format(o.plannedQuantity)}</td><td className="px-3 tabular-nums">{qty.format(o.completedQuantity)}</td>
                      <td className="px-3"><div className="flex items-center gap-2"><div role="progressbar" aria-valuenow={done} aria-valuemin={0} aria-valuemax={100} className="h-1.5 w-20 rounded bg-surface-tertiary overflow-hidden"><div className="h-full bg-brand-600" style={{ width: `${done}%` }} /></div><span className="text-xs tabular-nums">{done}%</span></div></td>
                      <td className="px-3"><Badge text={o.status} />{o.isDelayed && <span className="badge-danger ml-1">Delayed</span>}</td>
                      <td className="px-3 whitespace-nowrap">{day(o.startDate)}</td><td className="px-3 whitespace-nowrap">{day(o.dueDate)}</td><td className="px-3">{o.priority ?? '—'}</td><td className="px-3">{o.salesOrder ?? '—'}</td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
          {data && <Pagination page={data.page} totalPages={data.totalPages} onPageChange={(p) => set('page', p > 1 ? String(p) : '')} />}
        </div>
      )}
    </div>
  );
}
