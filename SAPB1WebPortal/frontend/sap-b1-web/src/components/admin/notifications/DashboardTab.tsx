import { useEffect, useState } from 'react';
import { RefreshCw } from 'lucide-react';
import { EmptyState, ErrorState, LoadingState } from '../../StateViews';
import { formatWhen } from './format';
import { getDashboard, getDetectionStatus, getEvents, type Dashboard, type DetectionStatus } from '../../../api/notifications';

const STATUS_BADGE: Record<string, string> = {
  Sent: 'badge-success', Pending: 'badge-info', Processing: 'badge-info', RetryPending: 'badge-warning', Failed: 'badge-danger', CheckNeeded: 'badge-danger', Cancelled: 'badge-neutral'
};

export default function DashboardTab() {
  const [days, setDays] = useState(7);
  const [eventId, setEventId] = useState('');
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(1);
  const [data, setData] = useState<Dashboard | null>(null);
  const [detection, setDetection] = useState<DetectionStatus | null>(null);
  const [names, setNames] = useState<Map<string, string>>(new Map());
  const [error, setError] = useState<string | null>(null);
  const [reload, setReload] = useState(0);

  useEffect(() => {
    getEvents().then((all) => setNames(new Map(all.map((e) => [e.id, e.name])))).catch(() => undefined);
  }, []);

  useEffect(() => {
    let live = true;
    setError(null);
    // typing in the search box waits a moment before asking
    const timer = setTimeout(() => {
      Promise.all([getDashboard({ days, eventId, search, page }), getDetectionStatus()])
        .then(([d, s]) => { if (live) { setData(d); setDetection(s); } })
        .catch((e: Error) => { if (live) setError(e.message); });
    }, search ? 300 : 0);
    return () => { live = false; clearTimeout(timer); };
  }, [days, eventId, search, page, reload]);

  if (error) return <div className="card"><ErrorState message={error} onRetry={() => setReload((n) => n + 1)} /></div>;
  if (!data || !detection) return <LoadingState />;

  const sum = (match: (c: Dashboard['counts'][number]) => boolean) => data.counts.filter(match).reduce((n, c) => n + c.total, 0);
  const facts: [string, number][] = [
    ['Total', sum(() => true)],
    ['Waiting', sum((c) => ['Pending', 'Processing', 'RetryPending'].includes(c.status) && !c.held)],
    ['Held or retrying', sum((c) => c.held === 1)],
    ['Sent', sum((c) => c.status === 'Sent')],
    ['Failed', sum((c) => c.status === 'Failed')],
    ['Needs checking', sum((c) => c.status === 'CheckNeeded')],
    ['Expired', sum((c) => c.expired === 1)],
    ['Cancelled (other)', sum((c) => c.status === 'Cancelled' && !c.expired)]
  ];

  const byRule = [...data.counts.reduce((map, c) => {
    const key = `${c.ruleId}|${c.eventId}`;
    const row = map.get(key) ?? { key, rule: c.ruleName ?? '(deleted rule)', eventId: c.eventId, total: 0, sent: 0, failed: 0 };
    row.total += c.total;
    if (c.status === 'Sent') row.sent += c.total;
    if (c.status === 'Failed' || c.status === 'CheckNeeded') row.failed += c.total;
    return map.set(key, row);
  }, new Map<string, { key: string; rule: string; eventId: string; total: number; sent: number; failed: number }>()).values()].sort((a, b) => b.total - a.total);

  const lastRun = detection.detectors.map((d) => d.lastRunAtUtc).filter(Boolean).sort().pop() ?? null;
  const unhealthy = detection.detectors.filter((d) => d.ruleActive && d.status !== 'Ok');
  const pages = Math.max(1, Math.ceil(data.recentTotal / 15));
  const head = 'text-left text-xs uppercase tracking-wide text-ink-tertiary border-b border-border';

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-center gap-2">
        <span className={`${data.sendingAvailable ? 'badge-success' : 'badge-warning'} whitespace-nowrap`}>{data.sendingAvailable ? 'Production sending on' : 'Test mode: no production sending'}</span>
        <span className="badge-neutral whitespace-nowrap">Company {data.companyCode}</span>
        <select className="input-field w-auto" aria-label="Period" value={days} onChange={(e) => { setDays(Number(e.target.value)); setPage(1); }}>
          <option value={1}>Last 24 hours</option><option value={7}>Last 7 days</option><option value={30}>Last 30 days</option><option value={90}>Last 90 days</option>
        </select>
        <select className="input-field w-full sm:w-56" aria-label="Event type" value={eventId} onChange={(e) => { setEventId(e.target.value); setPage(1); }}>
          <option value="">All events</option>
          {[...names].filter(([id]) => id === eventId || detection.registeredEvents.some((r) => r.eventId === id) || data.counts.some((c) => c.eventId === id))
            .map(([id, name]) => <option key={id} value={id}>{name}</option>)}
        </select>
        <button type="button" className="btn-secondary ml-auto" aria-label="Refresh dashboard" onClick={() => setReload((n) => n + 1)}><RefreshCw className="h-4 w-4" /></button>
      </div>

      <div className="grid gap-3 grid-cols-2 sm:grid-cols-4">
        {facts.map(([label, value]) => (
          <div key={label} className="card">
            <div className="text-xs uppercase tracking-wide text-ink-tertiary">{label}</div>
            <div className="text-2xl font-semibold text-ink-primary">{value}</div>
          </div>
        ))}
      </div>

      <div className="grid gap-3 lg:grid-cols-2">
        <div className="card text-sm space-y-1">
          <h3 className="font-medium text-ink-primary">Detection</h3>
          <div>Engine: <b>{detection.engineEnabled ? 'On' : 'Off'}</b> · Detection: <b>{detection.detectionEnabled ? 'On' : 'Off'}</b></div>
          <div>Last run: {formatWhen(lastRun)}</div>
          <div>{detection.detectors.length === 0 ? 'No rule has been checked yet.' : unhealthy.length === 0 ? `All ${detection.detectors.length} rule check(s) are healthy.` : `${unhealthy.length} rule check(s) need attention:`}</div>
          {unhealthy.slice(0, 5).map((d) => <div key={`${d.ruleId}-${d.detector}`} className="text-danger break-words">{d.ruleName}: {d.note || d.status}</div>)}
        </div>
        <div className="card text-sm space-y-1">
          <h3 className="font-medium text-ink-primary">Warnings and errors</h3>
          {data.problems.length === 0 ? <div className="text-ink-secondary">None in this period.</div>
            : data.problems.map((p) => (
              <div key={`${p.level}-${p.stage}`} className="flex flex-wrap justify-between gap-2">
                <span><span className={p.level === 'Error' ? 'badge-danger' : 'badge-warning'}>{p.level}</span> {p.stage}: {p.total}</span>
                <span className="text-xs text-ink-tertiary">latest {formatWhen(p.lastAtUtc)}</span>
              </div>
            ))}
          <p className="text-xs text-ink-tertiary">Details are under Delivery Logs.</p>
        </div>
      </div>

      <div className="card p-0 overflow-hidden">
        <h3 className="px-3 py-2.5 font-medium text-ink-primary text-sm">By rule</h3>
        <div className="overflow-x-auto">
          <table className="w-full text-sm">
            <thead><tr className={head}>{['Rule', 'Event', 'Total', 'Sent', 'Failed'].map((h) => <th key={h} className="px-3 py-2 font-medium">{h}</th>)}</tr></thead>
            <tbody>
              {byRule.length === 0 ? <tr><td colSpan={5}><EmptyState message="No notifications in this period." /></td></tr> : byRule.map((r) => (
                <tr key={r.key} className="border-b border-border last:border-0">
                  <td className="px-3 py-2 min-w-[10rem]">{r.rule}</td><td className="px-3 py-2 min-w-[10rem]">{names.get(r.eventId) ?? r.eventId}</td>
                  <td className="px-3 py-2">{r.total}</td><td className="px-3 py-2">{r.sent}</td><td className="px-3 py-2">{r.failed}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>

      <div className="card p-0 overflow-hidden">
        <div className="px-3 py-2.5 flex flex-wrap items-center justify-between gap-2">
          <h3 className="font-medium text-ink-primary text-sm">Recent activity</h3>
          <input className="input-field w-full sm:w-64" aria-label="Search activity" placeholder="Reference, number or rule" maxLength={100} value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
        </div>
        <div className="overflow-x-auto">
          <table className="w-full text-sm">
            <thead><tr className={head}>{['When', 'Event', 'Rule', 'Document', 'Status'].map((h) => <th key={h} className="px-3 py-2 font-medium">{h}</th>)}</tr></thead>
            <tbody>
              {data.recent.length === 0 ? <tr><td colSpan={5}><EmptyState message={search ? 'Nothing matches the search.' : 'Nothing has been queued in this period.'} /></td></tr> : data.recent.map((m) => (
                <tr key={m.id} className="border-b border-border last:border-0">
                  <td className="px-3 py-2 whitespace-nowrap">{formatWhen(m.createdAtUtc)}</td>
                  <td className="px-3 py-2 min-w-[10rem]">{names.get(m.eventId) ?? m.eventId}</td>
                  <td className="px-3 py-2 min-w-[10rem]">{m.ruleName ?? '(deleted rule)'}</td>
                  <td className="px-3 py-2">{m.documentNumber ?? m.eventReference}</td>
                  <td className="px-3 py-2 whitespace-nowrap"><span className={STATUS_BADGE[m.status] ?? 'badge-neutral'}>{m.cancelReason === 'Expired' ? 'Expired' : m.status}</span></td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        <div className="px-3 py-2 flex items-center justify-between gap-2 text-sm">
          <span className="text-ink-tertiary">{data.recentTotal} message(s), page {Math.min(page, pages)} of {pages}</span>
          <div className="flex gap-2">
            <button type="button" className="btn-secondary" disabled={page <= 1} onClick={() => setPage((p) => p - 1)}>Previous</button>
            <button type="button" className="btn-secondary" disabled={page >= pages} onClick={() => setPage((p) => p + 1)}>Next</button>
          </div>
        </div>
      </div>
    </div>
  );
}
