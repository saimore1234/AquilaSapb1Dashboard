import { useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { Download } from 'lucide-react';
import Pagination from '../../../components/Pagination';
import { EmptyState, ErrorState } from '../../../components/StateViews';
import { downloadCsv } from '../../../components/sales/salesUtils';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc, type Plan, type Query } from '../api';
import { Badge, day, isoDay, PageHeader, todayIso, useDebounced, useLoad } from '../shared';
import { TableSkeletonRows } from '../ui';

type SortKey = 'name' | 'planDate' | 'periodFrom' | 'priority' | 'status' | 'lineCount';
const PRIORITY_ORDER = ['Low', 'Normal', 'High', 'Urgent'];

export default function PpcPlans() {
  const [params, setParams] = useSearchParams();
  const toast = useToast();
  const { canExport } = usePermissions();
  const [search, setSearch] = useState('');
  const status = params.get('status') ?? '';
  const [page, setPage] = useState(1);
  const [sort, setSort] = useState<{ key: SortKey; down: boolean }>({ key: 'planDate', down: true });
  const query = useDebounced<Query>({ search, status, page, pageSize: 25 });
  const { data, error, loading, reload } = useLoad(() => ppc.plans(query), JSON.stringify(query));

  // sorting orders the page shown; the server returns newest first
  const value = (p: Plan) => (sort.key === 'priority' ? PRIORITY_ORDER.indexOf(p.priority) : p[sort.key]);
  const rows = [...(data?.items ?? [])].sort((a, b) => (value(a) < value(b) ? -1 : value(a) > value(b) ? 1 : 0) * (sort.down ? -1 : 1));

  async function exportCsv() {
    try {
      const all = await ppc.plans({ search, status, page: 1, pageSize: 500 });
      downloadCsv(`production-plans-${todayIso()}.csv`, ['Plan', 'Name', 'Plan date', 'From', 'To', 'Unit', 'Priority', 'Status', 'Lines', 'Created by'],
        all.items.map((p) => [p.number, p.name, isoDay(p.planDate), isoDay(p.periodFrom), isoDay(p.periodTo), p.warehouse, p.priority, p.status, p.lineCount, p.createdBy]));
      if (all.totalCount > 500) toast.show({ variant: 'warning', title: 'Export shortened', description: `The first 500 of ${all.totalCount} plans were exported.` });
    } catch (err) {
      toast.show({ variant: 'error', title: 'Export failed', description: errorText(err) });
    }
  }

  const head = (k: SortKey, label: string) => (
    <th className="px-3 py-2" aria-sort={sort.key === k ? (sort.down ? 'descending' : 'ascending') : 'none'}>
      <button className="uppercase hover:text-ink-primary" onClick={() => setSort((s) => ({ key: k, down: s.key === k ? !s.down : false }))}>{label}{sort.key === k ? (sort.down ? ' ▼' : ' ▲') : ''}</button>
    </th>
  );

  return (
    <div className="space-y-4">
      <PageHeader title="Production Plans" subtitle="Draft → Planning → Review → Approved. Plans live in the portal; nothing is written to SAP.">
        {canExport && <button className="btn-secondary" disabled={!data?.totalCount} onClick={exportCsv}><Download className="h-4 w-4" /> CSV</button>}
        <Link className="btn-secondary" to="/ppc/demand">Quick plan from sales order lines</Link>
        <Link className="btn-primary" to="/ppc/plans/new">New Production Plan</Link>
      </PageHeader>
      <div className="panel p-3 flex flex-wrap gap-3">
        <input className="ctl w-64" placeholder="Search plan name" aria-label="Search plan name" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
        <select className="ctl" aria-label="Status" value={status} onChange={(e) => { setParams(e.target.value ? { status: e.target.value } : {}, { replace: true }); setPage(1); }}>
          <option value="">All statuses</option>{['Draft', 'Planning', 'Review', 'Approved', 'Cancelled', 'Closed'].map((s) => <option key={s}>{s}</option>)}
        </select>
      </div>
      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <div className="overflow-x-auto">
            <table className="sheet">
              <thead><tr className="text-left text-xs text-ink-tertiary border-b border-border">{head('name', 'Plan')}{head('planDate', 'Plan date')}{head('periodFrom', 'Period')}<th className="px-3 py-2 uppercase">Unit</th>{head('priority', 'Priority')}{head('status', 'Status')}{head('lineCount', 'Lines')}<th className="px-3 py-2 uppercase">Created by</th></tr></thead>
              <tbody>
                {loading ? <TableSkeletonRows columns={8} /> : rows.length === 0 ? <tr><td colSpan={8}><EmptyState message="No production plans yet." /></td></tr> : rows.map((p) => (
                  <tr key={p.id} className="border-b border-border hover:bg-surface-tertiary/60">
                    <td className="px-3 py-2"><Link className="font-medium text-brand-600 dark:text-brand-400 hover:underline" to={`/ppc/plans/${p.id}`}>{p.name}</Link><div className="text-xs text-ink-tertiary">{p.number}</div></td>
                    <td className="px-3">{day(p.planDate)}</td><td className="px-3 whitespace-nowrap">{day(p.periodFrom)} – {day(p.periodTo)}</td><td className="px-3">{p.warehouse ?? '—'}</td>
                    <td className="px-3"><Badge text={p.priority} /></td><td className="px-3"><Badge text={p.status} /></td><td className="px-3 tabular-nums">{p.lineCount}</td><td className="px-3">{p.createdBy}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {data && <Pagination page={data.page} totalPages={data.totalPages} onPageChange={setPage} />}
        </div>
      )}
    </div>
  );
}
