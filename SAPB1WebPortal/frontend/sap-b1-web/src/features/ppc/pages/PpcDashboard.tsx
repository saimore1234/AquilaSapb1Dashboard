import { useState } from 'react';
import { Link } from 'react-router-dom';
import { Bar, BarChart, CartesianGrid, Cell, Legend, Pie, PieChart, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import { AlertTriangle, CalendarClock, CheckCircle2, ClipboardList, Factory, PackageX, PlayCircle, Timer } from 'lucide-react';
import StatCard from '../../../components/StatCard';
import ChartCard from '../../../components/ui/ChartCard';
import { CardGridSkeleton } from '../../../components/ui/Skeleton';
import { EmptyState, ErrorState } from '../../../components/StateViews';
import { useChartTheme } from '../../../components/sales/salesShared';
import { ppc, type Query } from '../api';
import { RecommendationSummary } from '../mrp/RecommendationSummary';
import { day, Field, Note, PageHeader, qty, useDebounced, useLoad } from '../shared';

const EMPTY = { dateFrom: '', dateTo: '', status: '', warehouse: '', item: '', customer: '', salesOrder: '', priority: '' };
const STATUS_COLOURS: Record<string, string> = { Planned: '#3d60a5', Released: '#d08700', Closed: '#2e8b57', Cancelled: '#8a94a6' };

export default function PpcDashboard() {
  const [filters, setFilters] = useState(EMPTY);
  const query = useDebounced<Query>(filters);
  const { data, error, loading, reload } = useLoad(() => ppc.dashboard(query), JSON.stringify(query));
  const { axisColor, gridColor, tooltipStyle, cur } = useChartTheme();
  const set = (patch: Partial<typeof EMPTY>) => setFilters((f) => ({ ...f, ...patch }));

  // each card opens the order list that holds exactly the rows it counted
  const ordersLink = (extra: Record<string, string>) => {
    const q = new URLSearchParams();
    const all = { ...filters, dateFrom: data?.dateFrom.slice(0, 10) ?? filters.dateFrom, dateTo: data?.dateTo.slice(0, 10) ?? filters.dateTo, ...extra };
    for (const [k, v] of Object.entries(all)) if (v) q.set(k, v);
    return `/ppc/orders?${q}`;
  };

  const axis = { tick: { fontSize: 11, fill: axisColor } };
  const chart = (rows: unknown[], body: React.ReactElement) =>
    rows.length === 0 ? <EmptyState message="Nothing in this selection." /> : <ResponsiveContainer width="100%" height={240}>{body}</ResponsiveContainer>;

  return (
    <div className="space-y-4">
      <PageHeader title="Production Planning" subtitle={data ? `SAP production orders due ${day(data.dateFrom)} to ${day(data.dateTo)}` : 'SAP production orders by due date'}>
        <Link className="btn-secondary" to="/ppc/demand">Plan from sales orders</Link>
        <Link className="btn-secondary" to="/ppc/gantt">Open Gantt</Link>
      </PageHeader>

      <div className="panel p-3 grid grid-cols-2 md:grid-cols-4 xl:grid-cols-8 gap-3">
        <Field label="Due from"><input type="date" className="ctl w-full" value={filters.dateFrom} onChange={(e) => set({ dateFrom: e.target.value })} /></Field>
        <Field label="Due to"><input type="date" className="ctl w-full" value={filters.dateTo} onChange={(e) => set({ dateTo: e.target.value })} /></Field>
        <Field label="Status">
          <select className="ctl w-full" value={filters.status} onChange={(e) => set({ status: e.target.value })}>
            <option value="">All but cancelled</option><option value="planned">Planned</option><option value="released">Released</option><option value="closed">Closed</option>
          </select>
        </Field>
        <Field label="Production unit"><input className="ctl w-full" placeholder="Warehouse code" value={filters.warehouse} onChange={(e) => set({ warehouse: e.target.value })} /></Field>
        <Field label="Product"><input className="ctl w-full" placeholder="Item code" value={filters.item} onChange={(e) => set({ item: e.target.value })} /></Field>
        <Field label="Customer"><input className="ctl w-full" placeholder="Customer code" value={filters.customer} onChange={(e) => set({ customer: e.target.value })} /></Field>
        <Field label="Sales order"><input className="ctl w-full" inputMode="numeric" value={filters.salesOrder} onChange={(e) => set({ salesOrder: e.target.value.replace(/\D/g, '') })} /></Field>
        <Field label="Priority"><input className="ctl w-full" inputMode="numeric" placeholder="SAP number" value={filters.priority} onChange={(e) => set({ priority: e.target.value.replace(/\D/g, '') })} /></Field>
      </div>

      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : loading || !data ? <CardGridSkeleton count={8} /> : (
        <>
          {data.truncated && <Note tone="warning">Only the newest 5,000 orders are counted. Narrow the dates.</Note>}
          {data.plansNote && <Note tone="warning">{data.plansNote}</Note>}
          <div className="grid grid-cols-2 md:grid-cols-4 gap-3">
            <StatCard variant="compact" label="Planned orders" value={data.planned} icon={ClipboardList} to={ordersLink({ status: 'planned' })} />
            <StatCard variant="compact" label="Released" value={data.released} icon={PlayCircle} to={ordersLink({ status: 'released' })} />
            <StatCard variant="compact" label="In progress" value={data.inProgress} icon={Factory} hint="Released, partly completed" />
            <StatCard variant="compact" label="Completed" value={data.completed} icon={CheckCircle2} hint="Closed or fully produced" />
            <StatCard variant="compact" label="Delayed" value={data.delayed} icon={AlertTriangle} to={ordersLink({ delayedOnly: 'true' })} hint="Past due, not finished" />
            <StatCard variant="compact" label="Material shortages" value={data.shortageItems >= 500 ? '500+' : data.shortageItems} icon={PackageX} hint="Components short of stock on hand" />
            <StatCard variant="compact" label="Starting today" value={data.startingToday} icon={CalendarClock} />
            <StatCard variant="compact" label="Due in 7 days" value={data.dueSoon} icon={Timer} />
          </div>

          {data.plans && (
            <div className="panel px-3 py-2.5 flex flex-wrap gap-4 text-sm">
              <span className="text-ink-tertiary uppercase text-xs tracking-wide self-center">Production plans</span>
              {['Draft', 'Planning', 'Review', 'Approved'].map((s) => (
                <Link key={s} to={`/ppc/plans?status=${s}`} className="hover:underline"><strong className="tabular-nums">{data.plans?.[s] ?? 0}</strong> {s}</Link>
              ))}
            </div>
          )}

          <RecommendationSummary />

          <div className="grid grid-cols-1 xl:grid-cols-2 gap-3">
            <ChartCard title="Planned vs completed" subtitle="Number of orders by due month">
              {chart(data.monthly, (
                <BarChart data={data.monthly}>
                  <CartesianGrid strokeDasharray="3 3" vertical={false} stroke={gridColor} />
                  <XAxis dataKey="month" {...axis} /><YAxis allowDecimals={false} {...axis} /><Tooltip contentStyle={tooltipStyle} /><Legend wrapperStyle={{ fontSize: 12 }} />
                  <Bar dataKey="due" name="Due" fill={cur} radius={[3, 3, 0, 0]} />
                  <Bar dataKey="completed" name="Completed" fill="#2e8b57" radius={[3, 3, 0, 0]} />
                  <Bar dataKey="delayed" name="Delayed" fill="#c2410c" radius={[3, 3, 0, 0]} />
                </BarChart>
              ))}
            </ChartCard>
            <ChartCard title="Status" subtitle="SAP production order status">
              {chart(data.byStatus, (
                <PieChart>
                  <Pie data={data.byStatus} dataKey="count" nameKey="name" innerRadius={55} outerRadius={90} stroke="none" label>
                    {data.byStatus.map((s) => <Cell key={s.name} fill={STATUS_COLOURS[s.name] ?? '#8a94a6'} />)}
                  </Pie>
                  <Tooltip contentStyle={tooltipStyle} /><Legend wrapperStyle={{ fontSize: 12 }} />
                </PieChart>
              ))}
            </ChartCard>
            <ChartCard title="Open orders by delivery date" subtitle="Planned and released, not finished">
              {chart(data.byDueDate.some((b) => b.count > 0) ? data.byDueDate : [], (
                <BarChart data={data.byDueDate}>
                  <CartesianGrid strokeDasharray="3 3" vertical={false} stroke={gridColor} />
                  <XAxis dataKey="name" {...axis} /><YAxis allowDecimals={false} {...axis} /><Tooltip contentStyle={tooltipStyle} />
                  <Bar dataKey="count" name="Orders" radius={[3, 3, 0, 0]}>{data.byDueDate.map((b) => <Cell key={b.name} fill={b.name === 'Overdue' ? '#c2410c' : cur} />)}</Bar>
                </BarChart>
              ))}
            </ChartCard>
            <ChartCard title="Orders by priority" subtitle="The priority number held on the SAP order">
              {chart(data.byPriority, (
                <BarChart data={data.byPriority}>
                  <CartesianGrid strokeDasharray="3 3" vertical={false} stroke={gridColor} />
                  <XAxis dataKey="name" {...axis} /><YAxis allowDecimals={false} {...axis} /><Tooltip contentStyle={tooltipStyle} />
                  <Bar dataKey="count" name="Orders" fill={cur} radius={[3, 3, 0, 0]} />
                </BarChart>
              ))}
            </ChartCard>
            <ChartCard title="Material shortages" subtitle="Open order components: quantity still needed less stock on hand">
              {chart(data.shortages.slice(0, 10), (
                <BarChart data={data.shortages.slice(0, 10)} layout="vertical">
                  <CartesianGrid strokeDasharray="3 3" horizontal={false} stroke={gridColor} />
                  <XAxis type="number" {...axis} /><YAxis type="category" dataKey="itemCode" width={110} {...axis} />
                  <Tooltip contentStyle={tooltipStyle} formatter={(v: number) => qty.format(v)} />
                  <Bar dataKey="shortage" name="Short" fill="#c2410c" radius={[0, 3, 3, 0]} />
                </BarChart>
              ))}
            </ChartCard>
            <ChartCard title="Delayed orders" subtitle="Oldest first (up to 20)">
              {data.delayedOrders.length === 0 ? <EmptyState message="No delayed orders." /> : (
                <div className="max-h-60 overflow-auto">
                  <table className="sheet">
                    <thead><tr className="text-left text-xs text-ink-tertiary"><th className="py-1">Order</th><th>Item</th><th>Due</th><th className="text-right">Remaining</th></tr></thead>
                    <tbody>
                      {data.delayedOrders.map((o) => (
                        <tr key={o.docEntry} className="border-t border-border">
                          <td className="py-1"><Link className="text-brand-600 dark:text-brand-400 hover:underline" to={`/production/orders/${o.docEntry}`}>{o.docNum}</Link></td>
                          <td title={o.itemName ?? ''}>{o.itemCode}</td><td>{day(o.dueDate)}</td>
                          <td className="text-right tabular-nums">{qty.format(o.plannedQuantity - o.completedQuantity)}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </ChartCard>
          </div>
          <Note>Capacity utilisation and job cards are not shown: the portal does not yet read any SAP resource or operation data, and no figures are estimated.</Note>
        </>
      )}
    </div>
  );
}
