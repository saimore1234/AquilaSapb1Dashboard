import { useState } from 'react';
import { Link } from 'react-router-dom';
import Pagination from '../../../components/Pagination';
import { EmptyState, ErrorState } from '../../../components/StateViews';
import { usePermissions } from '../../../permissions/usePermissions';
import { day, PageHeader, useDebounced, useLoad } from '../shared';
import { TableSkeletonRows } from '../ui';
import { masters } from '../masters/api';
import { StatusPill } from '../masters/parts';

export default function PpcRoutings() {
  const { canCreate } = usePermissions();
  const [search, setSearch] = useState('');
  const [status, setStatus] = useState('');
  const [page, setPage] = useState(1);
  const query = useDebounced({ search, status, page, pageSize: 25 });
  const { data, error, loading, reload } = useLoad(() => masters.routings(query), JSON.stringify(query));

  return (
    <div className="space-y-4">
      <PageHeader title="Routing Master" subtitle="The sequence of operations that makes an item. An activated version is never changed; create a new version.">
        {canCreate && <Link className="btn-primary" to="/ppc/routings/new">New routing</Link>}
      </PageHeader>
      <div className="panel p-3 flex flex-wrap gap-3">
        <input className="ctl w-64" placeholder="Search code, name or item" aria-label="Search routings" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
        <select className="ctl" aria-label="Status" value={status} onChange={(e) => { setStatus(e.target.value); setPage(1); }}>
          <option value="">All statuses</option>{['Draft', 'Active', 'Inactive'].map((s) => <option key={s}>{s}</option>)}
        </select>
      </div>
      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <div className="overflow-x-auto">
            <table className="sheet">
              <thead><tr><th>Routing</th><th>Version</th><th>Item</th><th>BOM</th><th>Effective</th><th>Expiry</th><th>Steps</th><th>Status</th></tr></thead>
              <tbody>
                {loading ? <TableSkeletonRows columns={8} /> : !data?.items.length ? <tr><td colSpan={8}><EmptyState message="No routings found." /></td></tr> : data.items.map((r) => (
                  <tr key={r.id} className="border-b border-border hover:bg-surface-tertiary/60">
                    <td className="px-3 py-2"><Link className="font-medium text-brand-600 dark:text-brand-400 hover:underline" to={`/ppc/routings/${r.id}`}>{r.code}</Link><div className="text-xs text-ink-tertiary">{r.name}</div></td>
                    <td className="px-3">v{r.versionNo}</td>
                    <td className="px-3">{r.itemCode ?? '—'}<div className="text-xs text-ink-tertiary">{r.itemName}</div></td>
                    <td className="px-3">{r.bomCode ?? '—'}</td><td className="px-3">{day(r.effectiveDate)}</td><td className="px-3">{day(r.expiryDate)}</td>
                    <td className="px-3 tabular-nums">{r.operationCount}</td><td className="px-3"><StatusPill status={r.status} /></td>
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
