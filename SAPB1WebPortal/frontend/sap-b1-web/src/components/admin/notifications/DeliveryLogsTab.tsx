import { useEffect, useState, type FormEvent } from 'react';
import { ChevronLeft, ChevronRight, RefreshCw } from 'lucide-react';
import { EmptyState, ErrorState, LoadingState } from '../../StateViews';
import { getLogs, type LogEntry, type LogFilter } from '../../../api/notifications';
import { formatWhen } from './format';

const PAGE_SIZE = 20;
const STAGES = ['Detect', 'Queue', 'Check', 'Send', 'Expiry', 'Recovery', 'Manual', 'Retention', 'Resolve', 'TestSend'];
const LEVEL: Record<string, string> = { Info: 'badge-neutral', Warning: 'badge-warning', Error: 'badge-danger' };
const EMPTY: LogFilter = { level: '', stage: '', queueId: '', from: '', to: '', search: '' };

export default function DeliveryLogsTab() {
  const [filter, setFilter] = useState<LogFilter>(EMPTY);
  const [typed, setTyped] = useState({ queueId: '', search: '' });
  const [page, setPage] = useState(0);
  const [rows, setRows] = useState<LogEntry[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [reload, setReload] = useState(0);

  useEffect(() => {
    let live = true;
    setError(null);
    // one row more than shown tells whether there is a next page
    getLogs({ ...filter, skip: page * PAGE_SIZE, take: PAGE_SIZE + 1 })
      .then((r) => { if (live) setRows(r); })
      .catch((e: Error) => { if (live) setError(e.message); });
    return () => { live = false; };
  }, [filter, page, reload]);

  const change = (next: Partial<LogFilter>) => { setFilter((f) => ({ ...f, ...next })); setPage(0); };
  const search = (e: FormEvent) => { e.preventDefault(); change({ queueId: typed.queueId.trim(), search: typed.search.trim() }); };

  if (error) return <div className="card"><ErrorState message={error} onRetry={() => { setFilter(EMPTY); setReload((n) => n + 1); }} /></div>;
  if (!rows) return <LoadingState />;

  return (
    <div className="space-y-3">
      <form className="card flex flex-wrap items-end gap-3" onSubmit={search}>
        <label className="text-sm text-ink-secondary">Level
          <select className="input-field mt-1" aria-label="Level filter" value={filter.level} onChange={(e) => change({ level: e.target.value })}>
            <option value="">All</option>
            {Object.keys(LEVEL).map((l) => <option key={l} value={l}>{l}</option>)}
          </select>
        </label>
        <label className="text-sm text-ink-secondary">Step
          <select className="input-field mt-1" aria-label="Step filter" value={filter.stage} onChange={(e) => change({ stage: e.target.value })}>
            <option value="">All</option>
            {STAGES.map((s) => <option key={s} value={s}>{s}</option>)}
          </select>
        </label>
        <label className="text-sm text-ink-secondary">Message number
          <input className="input-field mt-1 w-28" inputMode="numeric" aria-label="Message number" value={typed.queueId} onChange={(e) => setTyped((t) => ({ ...t, queueId: e.target.value.replace(/\D/g, '') }))} />
        </label>
        <label className="text-sm text-ink-secondary">From
          <input type="date" className="input-field mt-1" aria-label="Log from date" value={filter.from} onChange={(e) => change({ from: e.target.value })} />
        </label>
        <label className="text-sm text-ink-secondary">To
          <input type="date" className="input-field mt-1" aria-label="Log to date" value={filter.to} onChange={(e) => change({ to: e.target.value })} />
        </label>
        <label className="text-sm text-ink-secondary flex-1 min-w-[12rem]">Search
          <input className="input-field mt-1" aria-label="Search logs" maxLength={100} value={typed.search} onChange={(e) => setTyped((t) => ({ ...t, search: e.target.value }))} />
        </label>
        <button type="submit" className="btn-primary">Search</button>
        <button type="button" className="btn-secondary" aria-label="Refresh logs" onClick={() => setReload((n) => n + 1)}><RefreshCw className="h-4 w-4" /></button>
      </form>

      <div className="card p-0 overflow-hidden">
        <div className="overflow-x-auto">
          <table className="w-full text-sm">
            <thead>
              <tr className="text-left text-xs uppercase tracking-wide text-ink-tertiary border-b border-border">
                {['Time', 'Level', 'Step', 'Message', 'Detail'].map((h) => <th key={h} className="px-3 py-2.5 font-medium whitespace-nowrap">{h}</th>)}
              </tr>
            </thead>
            <tbody>
              {rows.length === 0 ? (
                <tr><td colSpan={5}><EmptyState message="No log lines match." /></td></tr>
              ) : rows.slice(0, PAGE_SIZE).map((l, i) => (
                <tr key={i} className="border-b border-border last:border-0 align-top">
                  <td className="px-3 py-2 whitespace-nowrap">{formatWhen(l.atUtc)}</td>
                  <td className="px-3 py-2"><span className={LEVEL[l.level] ?? 'badge-neutral'}>{l.level}</span></td>
                  <td className="px-3 py-2">{l.stage}</td>
                  <td className="px-3 py-2">{l.queueId ? `#${l.queueId}` : '—'}</td>
                  <td className="px-3 py-2 min-w-[18rem] break-words text-ink-secondary">{l.message}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        {(page > 0 || rows.length > PAGE_SIZE) && (
          <div className="flex items-center justify-between border-t border-border px-4 py-3">
            <span className="text-sm text-ink-secondary">Page {page + 1}</span>
            <div className="flex gap-2">
              <button className="btn-secondary btn-compact" disabled={page === 0} onClick={() => setPage(page - 1)}><ChevronLeft className="h-4 w-4" /> Previous</button>
              <button className="btn-secondary btn-compact" disabled={rows.length <= PAGE_SIZE} onClick={() => setPage(page + 1)}>Next <ChevronRight className="h-4 w-4" /></button>
            </div>
          </div>
        )}
      </div>
    </div>
  );
}
