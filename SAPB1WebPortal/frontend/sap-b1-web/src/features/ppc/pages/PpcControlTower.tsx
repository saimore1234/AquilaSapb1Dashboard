import { Link } from 'react-router-dom';
import { RefreshCw } from 'lucide-react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { BarsChart, ChartPanel, StatusDonut, type Point } from '../kit/charts';
import { PageHeader, useLoad } from '../shared';
import { scheduling, when, type TowerChart } from '../scheduling/api';

const TONE: Record<string, string> = {
  delayed: 'text-red-600 dark:text-red-400', overdue: 'text-red-600 dark:text-red-400', material: 'text-amber-600 dark:text-amber-400',
  unscheduled: 'text-amber-600 dark:text-amber-400', maintenance: 'text-orange-600 dark:text-orange-400'
};

const points = (c: TowerChart): Point[] => c.points.map((p) => ({ label: p.label, value: p.value, value2: p.second, link: p.link }));

/**
 * PPC control tower: work orders, operations, machines and capacity from the live portal schedule. Every figure and chart opens the filtered list behind it.
 */
export default function PpcControlTower() {
  const { data, error, loading, reload } = useLoad(() => scheduling.controlTower(), 'control-tower');
  if (loading && !data) return <LoadingState />;
  if (error || !data) return <div className="card"><ErrorState message={error ?? 'Could not load the control tower.'} onRetry={reload} /></div>;
  const chart = (key: string) => data.charts.find((c) => c.key === key)!;
  const panel = (key: string, kind: 'bars' | 'hbars' | 'donut' | 'pair', empty: string) => {
    const c = chart(key);
    const p = points(c);
    return (
      <ChartPanel key={key} title={c.title} subtitle={`${c.unit}${c.secondLabel ? ` · ${c.secondLabel} beside` : ''} · click a mark to open the list`} points={p}
        columns={[c.unit, c.secondLabel ?? undefined]} empty={empty}>
        {kind === 'donut' ? <StatusDonut points={p} />
          : kind === 'pair' ? <BarsChart points={p} names={[key === 'duration' ? 'Planned' : 'Capacity', c.secondLabel ?? '']} unit={c.unit === 'h' ? ' h' : ''} horizontal={key === 'capacity'} />
          : <BarsChart points={p} names={[c.title]} unit={c.unit === '%' ? '%' : c.unit === 'h' ? ' h' : ''} horizontal={kind === 'hbars'} />}
      </ChartPanel>
    );
  };
  return (
    <div className="space-y-4">
      <PageHeader title="PPC Control Tower" subtitle={`Live from the portal schedule, work orders, job cards and machine calendars · checked ${when(data.checkedAt)}`}>
        <Link className="btn-secondary" to="/ppc/gantt-production">Production Gantt</Link>
        <button type="button" className="btn-ghost !px-2" aria-label="Refresh" onClick={reload}><RefreshCw className={`h-4 w-4 ${loading ? 'animate-spin' : ''}`} /></button>
      </PageHeader>
      <section className="grid gap-3 grid-cols-2 sm:grid-cols-3 lg:grid-cols-5 xl:grid-cols-7" aria-label="Key figures">
        {data.kpis.map((k) => (
          <Link key={k.key} to={k.link} className="panel p-3 hover:ring-2 hover:ring-brand-500 transition-shadow" data-kpi={k.key} title={k.note ?? k.label}>
            <div className="text-[11px] uppercase tracking-wide text-ink-tertiary leading-tight min-h-[2rem]">{k.label}</div>
            <div className={`mt-1 text-2xl font-semibold tabular-nums ${k.value > 0 ? TONE[k.key] ?? 'text-ink-primary' : 'text-ink-primary'}`} data-kpi-value>{k.value}{k.unit}</div>
          </Link>
        ))}
      </section>
      <section className="grid gap-3 lg:grid-cols-2" aria-label="Charts">
        {panel('utilization', 'hbars', 'No working capacity in the next 7 days.')}
        {panel('availability', 'donut', 'No workstations.')}
        {panel('workload', 'bars', 'Nothing is scheduled in the next 14 days.')}
        {panel('status', 'donut', 'No work orders yet.')}
        {panel('duration', 'pair', 'No job card has been worked yet.')}
        {panel('delayed', 'bars', 'No operation is overdue.')}
        {panel('department', 'hbars', 'Nothing is scheduled in the next 14 days.')}
        {panel('capacity', 'pair', 'No working capacity in the next 7 days.')}
      </section>
      {data.notes.length > 0 && <ul className="text-xs text-ink-tertiary list-disc pl-5">{data.notes.map((n) => <li key={n}>{n}</li>)}</ul>}
    </div>
  );
}
