import { useState } from 'react';
import { useSearchParams } from 'react-router-dom';
import Pagination from '../../../components/Pagination';
import { EmptyState, ErrorState, LoadingState } from '../../../components/StateViews';
import { usePermissions } from '../../../permissions/usePermissions';
import { PageHeader, useDebounced, useLoad } from '../shared';
import { masters } from '../masters/api';
import { execution } from '../execution/api';
import { JobCardTable, useUsers, word } from '../execution/parts';
import { jobCards } from '../execution/jobCardApi';

/** The same list for the Job Cards page and the Shop Floor (only released, running and paused cards). */
function Cards({ shopFloor, mine = false }: { shopFloor: boolean; mine?: boolean }) {
  const { canEdit, canCreate, can } = usePermissions();
  // an operator may run their own cards with the Operate permission alone
  const operate = can('Operate');
  const [search, setSearch] = useState('');
  const [status, setStatus] = useState('');
  const [station, setStation] = useState('');
  const [operatorName, setOperatorName] = useState('');
  const [params] = useSearchParams();
  const [workOrder, setWorkOrder] = useState(params.get('workOrder') ?? '');
  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  const [page, setPage] = useState(1);
  const workOrderId = /^\D*0*(\d+)$/.exec(workOrder.trim())?.[1] ?? '';
  const query = useDebounced({ search, status, workstationId: station, openOnly: shopFloor || mine, mine, page, pageSize: 25, operator: operatorName, workOrderId, from, to });
  const { data, error, loading, reload } = useLoad(() => execution.cards(query), JSON.stringify(query));
  const filters = { workstationId: station, operator: mine ? '' : operatorName, workOrderId, from, to };
  const board = useLoad(() => jobCards.dashboard(filters), `cards-board:${JSON.stringify(filters)}:${data?.totalCount}`);
  const users = useUsers();
  const b = board.data;
  const tiles: [string, number | undefined, string][] = [
    ['Draft', b?.byStatus.Draft, 'Draft'], ['Released', b?.byStatus.Released, 'Released'], ['In progress', b?.byStatus.InProgress, 'InProgress'], ['Paused', b?.byStatus.Paused, 'Paused'],
    ['Completed', b?.byStatus.Completed, 'Completed'], ['Overdue', b?.overdue, ''], ['Requests to approve', b?.pendingRequests, ''], ['Approved, awaiting transfer', b?.approvedAwaitingTransfer, '']
  ];
  const stations = useLoad(() => masters.list('workstations', { pageSize: 500 }), 'cards-stations');
  const statuses = shopFloor ? ['Released', 'InProgress', 'Paused'] : ['Draft', 'Released', 'InProgress', 'Paused', 'Completed', 'Cancelled'];

  return (
    <div className="space-y-4">
      <PageHeader title={mine ? 'My Job Cards' : shopFloor ? 'Shop Floor' : 'Job Cards'}
        subtitle={mine ? 'The job cards assigned to you: start, pause, report and complete.' : shopFloor ? 'Job cards ready or running: start, pause, report and complete.' : 'All job cards. New job cards are added on their work order.'}>
        <button className="btn-secondary" onClick={reload}>Refresh</button>
      </PageHeader>
      {!mine && (
        <div className="grid gap-2 grid-cols-2 md:grid-cols-4 xl:grid-cols-8" data-section="card-dashboard">
          {tiles.map(([label, n, s]) => (
            <button key={label} type="button" disabled={!s} onClick={() => { setStatus(status === s ? '' : s); setPage(1); }}
              className={`panel p-3 text-left ${s && status === s ? 'ring-2 ring-brand-600' : ''} ${label === 'Overdue' && (n ?? 0) > 0 ? 'text-danger' : ''}`} data-tile={label}>
              <div className="text-xs text-ink-tertiary">{label}</div><div className="text-2xl font-semibold tabular-nums">{n ?? '…'}</div>
            </button>
          ))}
        </div>
      )}
      <div className="panel p-3 flex flex-wrap gap-3">
        <input className="ctl w-64" placeholder="Search item, operation or operator" aria-label="Search job cards" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
        <select className="ctl" aria-label="Status" value={status} onChange={(e) => { setStatus(e.target.value); setPage(1); }}>
          <option value="">All statuses</option>{statuses.map((s) => <option key={s} value={s}>{word(s)}</option>)}
        </select>
        <select className="ctl" aria-label="Workstation" value={station} onChange={(e) => { setStation(e.target.value); setPage(1); }}>
          <option value="">All workstations</option>{(stations.data?.items ?? []).map((s) => <option key={s.id} value={s.id}>{String(s.code)} — {String(s.name)}</option>)}
        </select>
        {!mine && <select className="ctl" aria-label="Operator" value={operatorName} onChange={(e) => { setOperatorName(e.target.value); setPage(1); }}>
          <option value="">All operators</option>{(users.data ?? []).map((u) => <option key={u.code} value={u.code}>{u.name ?? u.code}</option>)}
        </select>}
        <input className="ctl w-36" placeholder="Work order (WO-…)" aria-label="Work order" value={workOrder} onChange={(e) => { setWorkOrder(e.target.value); setPage(1); }} />
        <label className="flex items-center gap-1 text-sm text-ink-secondary">From<input className="ctl" type="date" aria-label="From date" value={from} onChange={(e) => { setFrom(e.target.value); setPage(1); }} /></label>
        <label className="flex items-center gap-1 text-sm text-ink-secondary">To<input className="ctl" type="date" aria-label="To date" value={to} onChange={(e) => { setTo(e.target.value); setPage(1); }} /></label>
      </div>
      <div className="card p-0 overflow-hidden">
        {error ? <ErrorState message={error} onRetry={reload} /> : loading && !data ? <LoadingState /> : !data?.items.length ? <EmptyState message={mine ? 'No job card is assigned to you.' : shopFloor ? 'Nothing is waiting on the shop floor.' : 'No job cards found.'} />
          : <JobCardTable cards={data.items} showOrder canEdit={canEdit || (mine && operate)} canCreate={canCreate || (mine && operate)} onChanged={reload} />}
        {data && <Pagination page={data.page} totalPages={data.totalPages} onPageChange={setPage} />}
      </div>
    </div>
  );
}

export const PpcJobCards = () => <Cards key="cards" shopFloor={false} />;
export const PpcShopFloor = () => <Cards key="floor" shopFloor />;
export const PpcMyJobCards = () => <Cards key="mine" shopFloor mine />;
