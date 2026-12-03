import { useState } from 'react';
import { Link } from 'react-router-dom';
import { RefreshCw } from 'lucide-react';
import { ErrorState } from '../../../components/StateViews';
import { Note, useLoad } from '../shared';
import { ppcKit, type AttentionRow } from '../kit/api';
import { BarsChart, ChartPanel, LinesChart, SERIES, StatusDonut } from '../kit/charts';
import { KpiCard, KpiGrid, ListHeader, Section } from '../kit/document';
import { DocLink, LinkedText } from '../kit/links';
import { StatusBadge } from '../kit/status';
import { fmt } from '../kit/table';

/** A short operational list: document, status, what needs doing, date. */
function AttentionList({ title, rows, empty, testKey }: { title: string; rows: AttentionRow[]; empty: string; testKey: string }) {
  return (
    <Section title={title} subtitle={rows.length ? `${rows.length} shown` : undefined}>
      {rows.length === 0 ? <p className="text-sm text-ink-tertiary" data-list={testKey}>{empty}</p> : (
        <ul className="divide-y divide-border text-sm -my-1" data-list={testKey}>
          {rows.map((r, i) => (
            <li key={`${r.number}-${i}`} className="flex items-start gap-2 py-1.5">
              <DocLink value={r.number} to={r.link} />
              {r.status && <StatusBadge status={r.status} />}
              <span className="min-w-0 flex-1 text-ink-secondary">{r.item && <span className="text-ink-primary">{r.item} · </span>}<LinkedText text={r.detail} /></span>
              {r.date && <span className="text-xs text-ink-tertiary whitespace-nowrap">{fmt.date(r.date)}</span>}
            </li>
          ))}
        </ul>
      )}
    </Section>
  );
}

const PERIODS = [7, 14, 30, 90];

/** The production dashboard: every figure is counted by the API from this company's portal work orders, job cards, reports, movements and logs. */
export default function PpcMfgDashboard() {
  const [days, setDays] = useState(14);
  const { data: d, error, loading, reload } = useLoad(() => ppcKit.productionDashboard(days), `prod-dash:${days}`);
  const hasWork = d?.kpis.some((k) => k.value > 0);

  return (
    <div className="space-y-4" data-page="production-dashboard">
      <ListHeader title="Production Dashboard" section="Manufacturing" subtitle="Portal work orders, job cards, material movements and production entries. SAP production orders are on the Manufacturing Dashboard.">
        <label className="flex items-center gap-2 text-sm text-ink-secondary">Period
          <select className="ctl" aria-label="Period" value={days} onChange={(e) => setDays(Number(e.target.value))}>{PERIODS.map((p) => <option key={p} value={p}>Last {p} days</option>)}</select>
        </label>
        <button className="btn-secondary" onClick={reload} disabled={loading}><RefreshCw className={`h-4 w-4 ${loading ? 'animate-spin' : ''}`} /> Refresh</button>
        <Link className="btn-primary" to="/ppc/work-orders/new">New work order</Link>
      </ListHeader>

      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <>
          {d && !hasWork && <Note>Nothing has been produced yet. Create a work order, release it and report production, and the figures below fill in.</Note>}
          <KpiGrid cols={5}>
            {(d?.kpis ?? Array.from({ length: 10 }, (_, i) => ({ key: `k${i}`, label: '…', value: 0, unit: '', link: null, tone: 'neutral', hint: null }))).map((k) => (
              <KpiCard key={k.key} testKey={k.key} label={k.label} value={d ? (k.unit === '%' ? fmt.qty(k.value, 1) : fmt.qty(k.value)) : '…'} unit={k.unit} tone={k.tone} hint={k.hint} to={k.link}
                progress={k.unit === '%' ? Math.min(100, k.value) : undefined} />
            ))}
          </KpiGrid>

          {d && (
            <div className="grid gap-4 lg:grid-cols-2 2xl:grid-cols-3" data-section="production-charts">
              <ChartPanel title="Planned vs actual" subtitle={`Planned and good quantity by day, last ${d.days} days`} points={d.plannedVsActual} columns={['Planned', 'Actual']} empty="No planned or reported production in the period.">
                <BarsChart points={d.plannedVsActual} names={['Planned', 'Actual']} />
              </ChartPanel>
              <ChartPanel title="Daily production trend" subtitle="Good and rejected quantity reported" points={d.dailyTrend} columns={['Good', 'Rejected']} empty="No production reported in the period.">
                <LinesChart points={d.dailyTrend} names={['Good', 'Rejected']} />
              </ChartPanel>
              <ChartPanel title="Work orders by status" points={d.statusDistribution} columns={['Work orders']} empty="No work orders yet.">
                <StatusDonut points={d.statusDistribution} />
              </ChartPanel>
              <ChartPanel title="Workstation utilisation" subtitle="Worked time as % of available time" points={d.workstationUtilization} columns={['Utilisation %', 'Hours']} empty="No time recorded on workstations in the period.">
                <BarsChart points={d.workstationUtilization} names={['Utilisation']} unit="%" horizontal />
              </ChartPanel>
              <ChartPanel title="Machine utilisation" subtitle="Worked time as % of available time" points={d.machineUtilization} columns={['Utilisation %', 'Hours']} empty="No time recorded on machines in the period.">
                <BarsChart points={d.machineUtilization} names={['Utilisation']} unit="%" horizontal colors={() => SERIES[2]} />
              </ChartPanel>
              <ChartPanel title="Material shortages" subtitle="Quantity still short for open work orders" points={d.materialShortages} columns={['Short']} empty="No material shortages on open work orders.">
                <BarsChart points={d.materialShortages} names={['Short']} horizontal colors={() => SERIES[1]} />
              </ChartPanel>
              <ChartPanel title="Scrap and rework" subtitle="Quantity per day" points={d.scrapReworkTrend} columns={['Scrap', 'Rework']} empty="No scrap or rework in the period.">
                <BarsChart points={d.scrapReworkTrend} names={['Scrap', 'Rework']} stacked />
              </ChartPanel>
              <ChartPanel title="Production by item" subtitle="Good quantity, top items" points={d.byItem} columns={['Good', 'Rejected']} empty="No production reported in the period.">
                <BarsChart points={d.byItem} names={['Good', 'Rejected']} horizontal stacked />
              </ChartPanel>
              <ChartPanel title="Production by department" subtitle="Good quantity by workstation department" points={d.byDepartment} columns={['Good']} empty="No production by department in the period.">
                <BarsChart points={d.byDepartment} names={['Good']} />
              </ChartPanel>
            </div>
          )}

          {d && (
            <div className="grid gap-4 lg:grid-cols-2" data-section="attention">
              <AttentionList testKey="needs-attention" title="Work orders needing attention" rows={d.needsAttention} empty="No work order needs attention." />
              <AttentionList testKey="delayed-operations" title="Delayed operations" rows={d.delayedOperations} empty="No operation is past its planned end." />
              <AttentionList testKey="pending-job-cards" title="Pending job cards" rows={d.pendingJobCards} empty="No job card is waiting to start." />
              <AttentionList testKey="pending-transfers" title="Pending material transfers" rows={d.pendingTransfers} empty="All released work orders have their material in WIP." />
              <AttentionList testKey="shortages" title="Material shortages" rows={d.shortages} empty="No shortages." />
              <AttentionList testKey="quality-holds" title="Quality holds" rows={d.qualityHolds} empty="No open quality hold or failed inspection." />
              <AttentionList testKey="recent-entries" title="Recent production entries" rows={d.recentEntries} empty="No production reported yet." />
              <AttentionList testKey="recent-activity" title="Recent activity" rows={d.recentActivity} empty="No activity recorded yet." />
            </div>
          )}
        </>
      )}
    </div>
  );
}
