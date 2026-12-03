import { useMemo, useState } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { Bell, RefreshCw, X } from 'lucide-react';
import { ErrorState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { Note, useDebounced, useLoad } from '../shared';
import { mrp, mrpTone, mrpWord, type MrpDoc } from '../mrp/api';
import { recommendations, type RecSummaryRow } from '../mrp/recommendations';
import { capacity, stamp } from '../capacity/api';
import { ppcKit } from '../kit/api';
import { BarsChart, ChartPanel, LinesChart, StatusDonut } from '../kit/charts';
import { KpiCard, KpiGrid, ListHeader, Section } from '../kit/document';
import { DocLink, SalesOrderLink } from '../kit/links';
import { StatusBadge } from '../kit/status';
import { DocTable, fmt, type Column } from '../kit/table';

export const MrpStatusPill = ({ status }: { status: string }) => <span className={mrpTone(status)} data-mrp-status={status}>{mrpWord(status)}</span>;

const MRP_STATUSES = ['PendingReview', 'NeedsCorrection', 'Approved', 'Rejected', 'Cancelled', 'Failed'];

/** The standard MRP list columns: number, status, then the demand it plans. */
const mrpColumns = (machines?: Map<number, RecSummaryRow>): Column<MrpDoc>[] => [
  { key: 'number', header: 'MRP', kind: 'id', cell: (d) => <DocLink value={d.number} to={`/ppc/mrp-runs/${d.id}`} />, sort: (d) => d.id },
  { key: 'status', header: 'Status', kind: 'status', cell: (d) => <span data-mrp-status={d.status}><StatusBadge status={d.status} /></span>, sort: (d) => d.status },
  { key: 'delivery', header: 'Delivery', kind: 'date', cell: (d) => fmt.date(d.deliveryDate), sort: (d) => d.deliveryDate },
  { key: 'so', header: 'Sales order', kind: 'id', cell: (d) => <span data-mrp={d.salesOrderNum}><SalesOrderLink docNum={d.salesOrderNum} /></span>, sort: (d) => d.salesOrderNum },
  { key: 'customer', header: 'Customer', cell: (d) => d.customerName ?? d.customerCode ?? '—', sort: (d) => d.customerName ?? d.customerCode },
  {
    key: 'version', header: 'Version', cell: (d) => (
      <>v{d.currentVersionNo}{d.approvedVersionNo && d.approvedVersionNo !== d.currentVersionNo ? <span className="text-xs text-ink-tertiary"> (v{d.approvedVersionNo} approved)</span> : null}</>
    ), sort: (d) => d.currentVersionNo, optional: true
  },
  { key: 'make', header: 'To make', kind: 'qty', cell: (d) => fmt.qty(d.toManufacture), sort: (d) => d.toManufacture },
  { key: 'buy', header: 'To buy', kind: 'qty', cell: (d) => fmt.qty(d.toPurchase), sort: (d) => d.toPurchase },
  { key: 'blocking', header: 'Blocking', cell: (d) => (d.blocking ? <span className="badge-danger">{d.blocking}</span> : '—'), sort: (d) => d.blocking, optional: true },
  { key: 'planner', header: 'Planner', cell: (d) => d.planner ?? '—', sort: (d) => d.planner, optional: true },
  ...(machines ? [{
    key: 'machines', header: 'Machines', cell: (d: MrpDoc) => {
      const r = machines.get(d.id);
      const state = !r ? null : r.state === 'Stale' ? 'RecalculationRequired' : r.state === 'Current' ? (r.conflicts + r.noMachine > 0 ? 'CapacityConflict' : r.manual > 0 ? 'ManualSelectionRequired' : 'RecommendationAvailable') : r.state;
      return state ? <Link to={`/ppc/mrp-runs/${d.id}/machine-recommendations`} data-machines={state}><StatusBadge status={state} title={r ? `${r.recommended} of ${r.lines} operation(s) recommended` : undefined} /></Link> : '—';
    }
  } as Column<MrpDoc>] : [])
];

function SyncButton({ onDone }: { onDone: () => void }) {
  const toast = useToast();
  const { canEdit } = usePermissions();
  const [syncing, setSyncing] = useState(false);
  if (!canEdit) return null;
  async function sync() {
    setSyncing(true);
    try {
      const r = await mrp.sync();
      toast.show({ variant: r.failed ? 'error' : 'success', title: `Sales orders read: ${r.created} new, ${r.amended} amended, ${r.cancelled} cancelled${r.failed ? `, ${r.failed} failed` : ''}`, description: r.messages.slice(0, 2).join(' ') || undefined });
      onDone();
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not synchronised', description: errorText(err) });
    } finally {
      setSyncing(false);
    }
  }
  return <button className="btn-primary" disabled={syncing} onClick={sync}><RefreshCw className={`h-4 w-4 ${syncing ? 'animate-spin' : ''}`} /> {syncing ? 'Reading SAP…' : 'Read sales orders now'}</button>;
}

interface Filters { salesOrder: string; customer: string; deliveryFrom: string; deliveryTo: string; status: string; item: string; planner: string; warehouse: string }
const NO_FILTERS: Filters = { salesOrder: '', customer: '', deliveryFrom: '', deliveryTo: '', status: '', item: '', planner: '', warehouse: '' };

/** MRP dashboard: every number and chart is computed by the API from the MRP documents of this company, under the filters chosen here. */
function MrpDashboardView() {
  const navigate = useNavigate();
  const [filters, setFilters] = useState<Filters>(NO_FILTERS);
  const q = useDebounced(filters);
  const board = useLoad(() => ppcKit.mrpDashboard(q as unknown as Record<string, unknown>), `mrp-dash:${JSON.stringify(q)}`);
  const legacy = useLoad(() => mrp.dashboard(), 'mrp-board');
  const notes = useLoad(() => mrp.notifications(), 'mrp-notes');
  const syncStatus = useLoad(() => capacity.syncStatus(), 'mrp-sync-status');
  const set = (k: keyof Filters) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => setFilters((f) => ({ ...f, [k]: e.target.value }));
  const active = Object.values(filters).some(Boolean);
  const d = board.data;
  const reloadAll = () => { board.reload(); legacy.reload(); notes.reload(); syncStatus.reload(); };

  async function open(id: number, link: string) {
    try { await mrp.markRead(id); } catch { /* opening matters more than the read mark */ }
    navigate(link);
  }

  return (
    <div className="space-y-4" data-page="mrp-dashboard">
      <ListHeader title="MRP Dashboard" section="MRP" subtitle="Material requirements planning from submitted SAP sales orders. Approving an MRP authorises what is made and bought; it starts no production and orders nothing.">
        <Link className="btn-secondary" to="/ppc/mrp-runs">All MRP runs</Link>
        <SyncButton onDone={reloadAll} />
      </ListHeader>

      <div className="panel p-3 flex flex-wrap items-end gap-2" data-section="mrp-filters" role="search" aria-label="MRP dashboard filters">
        <label className="w-28"><span className="ctl-label">Sales order</span><input className="ctl w-full" inputMode="numeric" value={filters.salesOrder} onChange={set('salesOrder')} aria-label="Sales order" /></label>
        <label className="w-44"><span className="ctl-label">Customer</span>
          <select className="ctl w-full" value={filters.customer} onChange={set('customer')} aria-label="Customer"><option value="">All customers</option>{d?.customers.map((c) => <option key={c} value={c}>{c}</option>)}</select>
        </label>
        <label><span className="ctl-label">Delivery from</span><input type="date" className="ctl" value={filters.deliveryFrom} onChange={set('deliveryFrom')} aria-label="Delivery from" /></label>
        <label><span className="ctl-label">Delivery to</span><input type="date" className="ctl" value={filters.deliveryTo} onChange={set('deliveryTo')} aria-label="Delivery to" /></label>
        <label className="w-40"><span className="ctl-label">Status</span>
          <select className="ctl w-full" value={filters.status} onChange={set('status')} aria-label="MRP status"><option value="">All statuses</option>{MRP_STATUSES.map((s) => <option key={s} value={s}>{mrpWord(s)}</option>)}</select>
        </label>
        <label className="w-36"><span className="ctl-label">Item</span><input className="ctl w-full" value={filters.item} onChange={set('item')} aria-label="Item" /></label>
        <label className="w-36"><span className="ctl-label">Planner</span>
          <select className="ctl w-full" value={filters.planner} onChange={set('planner')} aria-label="Planner"><option value="">All planners</option>{d?.planners.map((p) => <option key={p} value={p}>{p}</option>)}</select>
        </label>
        <label className="w-36"><span className="ctl-label">Warehouse</span>
          <select className="ctl w-full" value={filters.warehouse} onChange={set('warehouse')} aria-label="Warehouse"><option value="">All warehouses</option>{d?.warehouses.map((w) => <option key={w} value={w}>{w}</option>)}</select>
        </label>
        {active && <button type="button" className="btn-ghost" onClick={() => setFilters(NO_FILTERS)}><X className="h-4 w-4" /> Clear</button>}
      </div>

      <div className="grid gap-2 md:grid-cols-2 text-xs text-ink-secondary" data-section="sync-line">
        <p className="panel px-3 py-2">
          <b className="text-ink-primary">Sales order sync</b> (reads SAP, creates or amends MRP documents): {syncStatus.data?.mode ?? '…'}{syncStatus.data?.enabled ? ` every ${syncStatus.data.intervalSeconds} s` : ''} · last read {stamp(d?.lastSyncAt ?? syncStatus.data?.lastSuccessAt)}
          {d?.lastSyncOutcome ? <> · <StatusBadge status={d.lastSyncOutcome} /></> : null}
          {syncStatus.data?.state?.consecutiveFailures ? <span className="text-danger"> · {syncStatus.data.state.consecutiveFailures} failed attempt(s): {syncStatus.data.state.lastError}</span> : null}
          {' '}<Link className="underline" to="/ppc/system-status">System status</Link>
        </p>
        <p className="panel px-3 py-2"><b className="text-ink-primary">MRP calculation</b> (explodes BOMs, nets stock, proposes make and buy): last calculated {stamp(d?.lastCalculatedAt)}. Reading a sales order again creates nothing new unless it changed.</p>
      </div>

      {board.error ? <div className="card"><ErrorState message={board.error} onRetry={board.reload} /></div> : (
        <>
          <KpiGrid cols={5}>
            {(d?.kpis ?? Array.from({ length: 10 }, (_, i) => ({ key: `k${i}`, label: '…', value: 0, unit: '', link: null, tone: 'neutral', hint: null }))).map((k) => (
              <KpiCard key={k.key} testKey={k.key} label={k.label} value={d ? fmt.qty(k.value) : '…'} unit={k.unit} tone={k.tone} hint={k.hint} to={k.link} />
            ))}
          </KpiGrid>
          {d && (
            <div className="grid gap-4 lg:grid-cols-2 2xl:grid-cols-3" data-section="mrp-charts">
              <ChartPanel title="Demand vs stock" subtitle="Gross requirement and stock on hand, top items" points={d.demandVsStock} columns={['Demand', 'On hand']} empty="No requirements in the documents shown.">
                <BarsChart points={d.demandVsStock} names={['Demand', 'On hand']} />
              </ChartPanel>
              <ChartPanel title="Make vs buy" subtitle="Requirement lines by planned action" points={d.makeVsBuy} columns={['Lines', 'Quantity']} empty="No make or buy proposals.">
                <BarsChart points={d.makeVsBuy} names={['Lines']} />
              </ChartPanel>
              <ChartPanel title="MRP status" subtitle="Documents by status" points={d.statusDistribution} columns={['Documents']} empty="No MRP documents match the filters.">
                <StatusDonut points={d.statusDistribution} />
              </ChartPanel>
              <ChartPanel title="Shortage by item" subtitle="MRP documents short of each item" points={d.shortageByItem} columns={['Documents']} empty="No shortages. Every requirement is covered by stock.">
                <BarsChart points={d.shortageByItem} names={['Documents']} horizontal />
              </ChartPanel>
              <ChartPanel title="Production required by week" subtitle="Net quantity to manufacture, by required date" points={d.productionByDate} columns={['Quantity', 'Lines']} empty="Nothing to manufacture.">
                <BarsChart points={d.productionByDate} names={['Quantity']} />
              </ChartPanel>
              <ChartPanel title="Purchase required by week" subtitle="Net quantity to buy, by required date" points={d.purchaseByDate} columns={['Quantity', 'Lines']} empty="Nothing to purchase.">
                <BarsChart points={d.purchaseByDate} names={['Quantity']} colors={() => '#f47230'} />
              </ChartPanel>
              <ChartPanel title="MRP documents over time" subtitle="Documents created per day" points={d.runsOverTime} columns={['Documents']} empty="No MRP documents in the period." className="2xl:col-span-2">
                <LinesChart points={d.runsOverTime} names={['Documents']} />
              </ChartPanel>
              <ChartPanel title="Top shortages" subtitle="Largest net requirements" points={d.topShortages} columns={['Net requirement']} empty="No net requirements.">
                <BarsChart points={d.topShortages} names={['Net requirement']} horizontal />
              </ChartPanel>
            </div>
          )}
        </>
      )}

      <div className="grid gap-4 2xl:grid-cols-3">
        <div className="2xl:col-span-2 space-y-4">
          <Section title="Pending approvals" flush>
            <DocTable rows={legacy.data?.pending} columns={mrpColumns()} rowKey={(r) => r.id} loading={legacy.loading} error={legacy.error} retry={legacy.reload} empty="Nothing is waiting for a decision." dense />
          </Section>
          {d && d.recent.length > 0 && (
            <Section title="Recent MRP documents">
              <ul className="divide-y divide-border text-sm">
                {d.recent.map((r) => (
                  <li key={r.number} className="flex items-center gap-3 py-1.5">
                    <DocLink value={r.number} to={r.link} /><StatusBadge status={r.status} /><span className="text-ink-secondary truncate">{r.item} · {r.detail}</span>
                    <span className="ml-auto text-xs text-ink-tertiary whitespace-nowrap">{fmt.date(r.date)}</span>
                  </li>
                ))}
              </ul>
            </Section>
          )}
        </div>
        <div className="card p-0 overflow-hidden self-start" data-section="notifications">
          <h2 className="font-semibold text-ink-primary px-4 py-3 flex items-center gap-2"><Bell className="h-4 w-4" /> Notifications {notes.data?.unread ? <span className="badge-danger" data-unread>{notes.data.unread}</span> : null}</h2>
          {!notes.data?.items.length ? <p className="px-4 pb-4 text-sm text-ink-tertiary">No notifications. Only users who may approve MRP are notified.</p> : (
            <ul className="divide-y divide-border">
              {notes.data.items.slice(0, 8).map((n) => (
                <li key={n.id}>
                  <button type="button" data-notification={n.mrpId} className={`w-full text-left px-4 py-2 text-sm hover:bg-surface-tertiary ${n.readAt ? 'text-ink-secondary' : 'font-medium text-ink-primary'}`} onClick={() => open(n.id, n.link)}>
                    {!n.readAt && <span className="mr-1 inline-block h-2 w-2 rounded-full bg-brand-600" aria-label="unread" />}{n.title}
                    <span className="block text-xs font-normal text-ink-tertiary">{n.body}</span>
                  </button>
                </li>
              ))}
            </ul>
          )}
        </div>
      </div>

      <Section title="All MRP runs" flush><MrpRunsTable /></Section>
      <Note>PPC (production plans, work orders, job cards, machines) works only from approved MRP versions. A change to approved demand goes through an MRP revision request.</Note>
    </div>
  );
}

const URL_FILTERS = ['status', 'item', 'action', 'blocked', 'delayed', 'requiredFrom', 'requiredTo', 'planner', 'warehouse', 'deliveryFrom', 'deliveryTo'] as const;
const FILTER_LABEL: Record<string, string> = { blocked: 'Blocked', delayed: 'Delayed', requiredFrom: 'Required from', requiredTo: 'Required to', deliveryFrom: 'Delivery from', deliveryTo: 'Delivery to' };

/** The MRP list. Filters arrive in the URL (dashboard tiles and chart points link here), so a filtered list can be bookmarked and shared. */
function MrpRunsTable() {
  const [params, setParams] = useSearchParams();
  const [search, setSearch] = useState(params.get('search') ?? '');
  const [page, setPage] = useState(1);
  const status = params.get('status') ?? '';
  const urlFilters = useMemo(() => Object.fromEntries(URL_FILTERS.filter((k) => params.get(k)).map((k) => [k, k === 'blocked' || k === 'delayed' ? true : params.get(k)!])), [params]);
  const query = useDebounced({ search, page, pageSize: 20, ...urlFilters });
  const list = useLoad(() => mrp.list(query), `mrp-list:${JSON.stringify(query)}`);
  const recs = useLoad(() => recommendations.summary(), `mrp-list-recs:${list.data?.page ?? 0}:${list.data?.totalCount ?? 0}`);
  const machines = useMemo(() => new Map((recs.data?.runs ?? []).map((r) => [r.mrpId, r])), [recs.data]);
  const setFilter = (k: string, v: string) => { const n = new URLSearchParams(params); if (v) n.set(k, v); else n.delete(k); setParams(n, { replace: true }); setPage(1); };
  const chips = Object.keys(urlFilters).filter((k) => k !== 'status');

  return (
    <DocTable testId="mrp-runs" rows={list.data?.items} columns={mrpColumns(machines)} rowKey={(d) => d.id} loading={list.loading} error={list.error} retry={list.reload}
      page={list.data?.page} totalPages={list.data?.totalPages} totalCount={list.data?.totalCount} onPage={setPage}
      empty={Object.keys(urlFilters).length || search ? 'No MRP runs match these filters.' : 'No MRP runs. They appear when submitted sales orders are read from SAP.'}
      toolbar={(
        <>
          {chips.map((k) => (
            <button key={k} type="button" className="badge-info" onClick={() => setFilter(k, '')} title="Remove filter">
              {FILTER_LABEL[k] ?? k[0].toUpperCase() + k.slice(1)}{k === 'blocked' || k === 'delayed' ? '' : `: ${String(urlFilters[k]).slice(0, 10)}`} <X className="h-3 w-3" />
            </button>
          ))}
          <input className="ctl w-56" placeholder="Search MRP, sales order, customer" aria-label="Search MRP" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
          <select className="ctl" aria-label="MRP status" value={status} onChange={(e) => setFilter('status', e.target.value)}>
            <option value="">All statuses</option>{MRP_STATUSES.map((s) => <option key={s} value={s}>{mrpWord(s)}</option>)}
          </select>
        </>
      )} />
  );
}

/** The MRP workspace: demand, shortages and decisions. Production execution is in the PPC workspace, never here. */
export default function PpcMrpWorkspace({ listOnly = false }: { listOnly?: boolean }) {
  const [key, setKey] = useState(0);
  if (!listOnly) return <MrpDashboardView />;
  return (
    <div className="space-y-4" data-page="mrp-runs">
      <ListHeader title="MRP Runs" section="MRP" subtitle="One MRP document per submitted SAP sales order. Open one to review its requirements and decide.">
        <SyncButton onDone={() => setKey((k) => k + 1)} />
      </ListHeader>
      <MrpRunsTable key={key} />
    </div>
  );
}

export const PpcMrpRuns = () => <PpcMrpWorkspace listOnly />;
