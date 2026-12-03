import { useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { Download } from 'lucide-react';
import Pagination from '../../../components/Pagination';
import { EmptyState, ErrorState, LoadingState } from '../../../components/StateViews';
import { downloadCsv } from '../../../components/sales/salesUtils';
import { usePermissions } from '../../../permissions/usePermissions';
import { Badge, day, Note, PageHeader, qty, todayIso, useDebounced, useLoad } from '../shared';
import { insight, type ReportColumn } from '../insight/api';
import { LinkedText } from '../kit/links';
import { StatusBadge } from '../kit/status';
import { fmt } from '../kit/table';

const cell = (c: ReportColumn, v: unknown): React.ReactNode => {
  if (v === null || v === undefined || v === '') return '—';
  if (c.type === 'number') return qty.format(Number(v));
  if (c.type === 'date') return day(String(v));
  if (c.type === 'datetime') return fmt.dateTime(String(v));
  if (c.type === 'status') return <StatusBadge status={String(v)} />;
  return <LinkedText text={String(v)} />;
};

/** Columns that add up: quantities, minutes and values, never percentages, rates or day counts. */
const summable = (c: ReportColumn) => c.type === 'number' && !/pct|rate|perhour|days|^day$|workstations|cards$/i.test(c.key);

/** One page for every manufacturing report. The rows come from the server; filters, paging and export work on what the server returns. */
export default function PpcReports() {
  const { canExport } = usePermissions();
  const [params, setParams] = useSearchParams();
  const catalog = useLoad(() => insight.reports(), 'mfg-report-catalog');
  const key = params.get('report') ?? 'work-orders';
  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(1);
  const query = useDebounced({ from, to, search, page, pageSize: 50 });
  const report = useLoad(() => insight.report(key, query), `mfg-report:${key}:${JSON.stringify(query)}`);
  const groups = [...new Set((catalog.data ?? []).map((r) => r.group))];
  const info = catalog.data?.find((r) => r.key === key);

  async function exportAll() {
    const all = await insight.report(key, { from, to, search, page: 1, pageSize: 500 });
    downloadCsv(`${key}-${todayIso()}.csv`, all.columns.map((c) => c.label), all.rows.map((r) => all.columns.map((c) => (r[c.key] as string | number | null) ?? '')));
  }
  const href = (c: ReportColumn, row: Record<string, unknown>) => c.link?.replace(/\{(\w+)\}/g, (_, k: string) => String(row[k] ?? ''));

  return (
    <div className="space-y-4">
      <PageHeader title="Manufacturing Reports" subtitle={info?.description ?? 'Choose a report.'}>
        {canExport && report.data && report.data.rows.length > 0 && <button className="btn-secondary" onClick={() => void exportAll()}><Download className="h-4 w-4" /> CSV</button>}
        <Link className="btn-secondary" to="/ppc/production">Dashboard</Link>
      </PageHeader>
      <div className="grid gap-4 lg:grid-cols-[16rem_1fr]">
        <nav className="panel p-2 space-y-3 h-fit" aria-label="Reports">
          {groups.map((g) => (
            <div key={g}>
              <div className="ctl-label px-2">{g}</div>
              {(catalog.data ?? []).filter((r) => r.group === g).map((r) => (
                <button key={r.key} type="button" aria-current={key === r.key ? 'page' : undefined} data-report={r.key}
                  className={`block w-full text-left rounded-lg px-2 py-1.5 text-sm ${key === r.key ? 'bg-brand-600 text-white' : 'hover:bg-surface-tertiary text-ink-primary'}`}
                  onClick={() => { setParams({ report: r.key }); setPage(1); }}>{r.title}</button>
              ))}
            </div>
          ))}
          <p className="px-2 text-xs text-ink-tertiary">MRP and production plan reports: <Link className="underline" to="/ppc/mrp">MRP</Link>, <Link className="underline" to="/ppc/plans">Plans</Link>.</p>
        </nav>
        <div className="space-y-3 min-w-0">
          <div className="panel p-3 flex flex-wrap gap-3 items-end">
            <label className="text-xs text-ink-tertiary">From<input className="ctl block" type="date" aria-label="From date" value={from} onChange={(e) => { setFrom(e.target.value); setPage(1); }} /></label>
            <label className="text-xs text-ink-tertiary">To<input className="ctl block" type="date" aria-label="To date" value={to} onChange={(e) => { setTo(e.target.value); setPage(1); }} /></label>
            <input className="ctl w-64" placeholder="Search" aria-label="Search report" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
          </div>
          <div className="card p-0 overflow-hidden">
            {report.error ? <ErrorState message={report.error} onRetry={report.reload} /> : report.loading && !report.data ? <LoadingState /> : !report.data?.rows.length ? <EmptyState message="This report has no rows for these filters." /> : (
              <div className="overflow-x-auto">
                <table className="sheet" data-table="report" data-report-key={report.data.key}>
                  <thead><tr>{report.data.columns.map((c) => <th key={c.key} className={c.type === 'number' ? 'num' : undefined}>{c.label}</th>)}</tr></thead>
                  <tbody>{report.data.rows.map((row, i) => (
                    <tr key={i} className="border-b border-border">
                      {report.data!.columns.map((c) => <td key={c.key} className={`px-3 py-1.5 ${c.type === 'number' ? 'num tabular-nums' : ''} ${c.type === 'date' || c.type === 'status' ? 'whitespace-nowrap' : ''}`}>{c.link && row[c.key] ? <Link className="text-brand-600 hover:underline" to={href(c, row) ?? '#'}>{String(row[c.key])}</Link> : cell(c, row[c.key])}</td>)}
                    </tr>
                  ))}</tbody>
                  {report.data.columns.some(summable) && report.data.rows.length > 1 && (
                    <tfoot data-totals>
                      <tr>{report.data.columns.map((c, i) => (
                        <td key={c.key} className={`px-3 py-1.5 font-semibold ${c.type === 'number' ? 'num tabular-nums' : ''}`} data-total={summable(c) ? c.key : undefined}>
                          {summable(c) ? qty.format(report.data!.rows.reduce((s, r) => s + Number(r[c.key] ?? 0), 0)) : i === 0 ? (report.data!.totalPages > 1 ? 'Total (this page)' : 'Total') : ''}
                        </td>
                      ))}</tr>
                    </tfoot>
                  )}
                </table>
              </div>
            )}
            {report.data && report.data.totalPages > 1 && <Pagination page={report.data.page} totalPages={report.data.totalPages} onPageChange={setPage} />}
          </div>
          {report.data && <Note>{report.data.totalCount} row{report.data.totalCount === 1 ? '' : 's'}. Read from saved records; nothing here is estimated.</Note>}
        </div>
      </div>
    </div>
  );
}
