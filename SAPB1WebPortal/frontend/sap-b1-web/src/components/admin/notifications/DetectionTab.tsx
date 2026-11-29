import { useEffect, useState } from 'react';
import { RefreshCw } from 'lucide-react';
import { EmptyState, ErrorState, LoadingState } from '../../StateViews';
import { getDetectionStatus, type DetectionStatus } from '../../../api/notifications';
import { formatWhen } from './format';

const STATE: Record<string, { label: string; badge: string }> = {
  New: { label: 'Not started', badge: 'badge-neutral' },
  Ok: { label: 'Working', badge: 'badge-success' },
  EngineOff: { label: 'Engine off', badge: 'badge-neutral' },
  Halted: { label: 'Halted', badge: 'badge-danger' },
  Error: { label: 'Error', badge: 'badge-danger' }
};
const WAITING: [string, string][] = [['Pending', 'Waiting'], ['RetryPending', 'Will retry'], ['CheckNeeded', 'Outcome unknown'], ['Failed', 'Failed']];

/** The stored state is the last run's. Say so when nothing is running now, instead of showing it as current. */
function stateOf(d: DetectionStatus['detectors'][number], data: DetectionStatus) {
  if (!d.ruleActive) return { label: 'Rule not active', badge: 'badge-neutral' };
  if (!data.engineEnabled) return STATE.EngineOff;
  if (!data.detectionEnabled && d.status === 'Ok') return { label: 'Not running', badge: 'badge-neutral' };
  return STATE[d.status] ?? { label: d.status, badge: 'badge-neutral' };
}

function Fact({ label, value, note }: { label: string; value: string | number; note?: string }) {
  return (
    <div className="card">
      <div className="text-xs uppercase tracking-wide text-ink-tertiary">{label}</div>
      <div className="text-lg font-semibold text-ink-primary break-words">{value}</div>
      {note && <div className="text-xs text-ink-secondary mt-0.5">{note}</div>}
    </div>
  );
}

/** Read only. The engine switch and server settings are changed outside the portal, on purpose. */
export default function DetectionTab() {
  const [data, setData] = useState<DetectionStatus | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [reload, setReload] = useState(0);

  useEffect(() => {
    let live = true;
    setError(null);
    getDetectionStatus().then((d) => { if (live) setData(d); }).catch((e: Error) => { if (live) setError(e.message); });
    return () => { live = false; };
  }, [reload]);

  if (error) return <div className="card"><ErrorState message={error} onRetry={() => setReload((n) => n + 1)} /></div>;
  if (!data) return <LoadingState />;

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <p className="text-sm text-ink-secondary">This page only shows the current state of company {data.companyCode}.</p>
        <button type="button" className="btn-secondary" aria-label="Refresh detection status" onClick={() => setReload((n) => n + 1)}><RefreshCw className="h-4 w-4" /></button>
      </div>
      {data.configurationErrors.length > 0 && (
        <div role="alert" className="card text-sm text-danger">Detection is off because of the server configuration: {data.configurationErrors.join(' ')}</div>
      )}
      <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
        <Fact label="Notification engine" value={data.engineEnabled ? 'On' : 'Off'} note={data.engineActivatedAtUtc ? `Since ${formatWhen(data.engineActivatedAtUtc)}` : 'Nothing is queued while off'} />
        <Fact label="Detection setting" value={data.detectionEnabled ? 'On' : 'Off'} note={`Every ${Math.round(data.pollSeconds / 60)} min; catches up at most ${data.catchUpHours} h`} />
        <Fact label="Read-only SAP login" value={data.readConnectionConfigured ? 'Set' : 'Not set'} note={data.readConnectionConfigured ? 'Not tested here' : 'Background SAP reads are refused'} />
        <Fact label="Email delivery" value={data.deliveryAvailable ? 'Available' : 'Not available'} />
      </div>

      {data.builtDetectors.map((b) => (
        <div key={b.detector} className="card text-sm flex flex-wrap items-center gap-2">
          <span className="font-medium text-ink-primary">{b.label} detector</span>
          <span className={`${b.connected ? 'badge-info' : 'badge-neutral'} whitespace-nowrap`}>{b.connected ? 'Registered' : 'Not connected to SAP'}</span>
          <span className="text-xs text-ink-tertiary break-all">{b.events.join(', ')}</span>
        </div>
      ))}

      <div className="grid gap-3 grid-cols-2 lg:grid-cols-5">
        {WAITING.map(([key, label]) => <Fact key={key} label={label} value={data.queue[key] ?? 0} />)}
        <Fact label="Expired, last 7 days" value={data.expiredLast7Days} note={data.oldestWaitingUtc ? `Oldest waiting: ${formatWhen(data.oldestWaitingUtc)}` : undefined} />
      </div>

      <div className="card p-0 overflow-hidden">
        <div className="overflow-x-auto">
          <table className="w-full text-sm">
            <thead>
              <tr className="text-left text-xs uppercase tracking-wide text-ink-tertiary border-b border-border">
                {['Rule', 'Status', 'Last run', 'Last success', 'Next run', 'Queued', 'Not queued', 'Failed', 'Result'].map((h) => <th key={h} className="px-3 py-2.5 font-medium whitespace-nowrap">{h}</th>)}
              </tr>
            </thead>
            <tbody>
              {data.detectors.length === 0 ? (
                <tr><td colSpan={9}><EmptyState message={data.registeredEvents.length === 0 ? 'No event detector is installed yet.' : 'No active rule has been checked yet.'} /></td></tr>
              ) : data.detectors.map((d) => {
                const s = stateOf(d, data);
                return (
                  <tr key={`${d.ruleId}-${d.detector}`} className="border-b border-border last:border-0 align-top">
                    <td className="px-3 py-2.5 min-w-[12rem]"><div className="text-ink-primary">{d.ruleName ?? `Rule ${d.ruleId}`}</div><div className="text-xs text-ink-tertiary">{d.eventId}</div></td>
                    <td className="px-3 py-2.5"><span className={`${s.badge} whitespace-nowrap`}>{s.label}</span>{d.consecutiveFailures > 0 && <div className="text-xs text-ink-tertiary mt-1">{d.consecutiveFailures} failure(s)</div>}</td>
                    <td className="px-3 py-2.5 whitespace-nowrap">{formatWhen(d.lastRunAtUtc)}</td>
                    <td className="px-3 py-2.5 whitespace-nowrap">{formatWhen(d.lastSuccessAtUtc)}</td>
                    <td className="px-3 py-2.5 whitespace-nowrap">{formatWhen(d.nextRunAtUtc)}</td>
                    <td className="px-3 py-2.5">{d.queuedTotal}</td>
                    <td className="px-3 py-2.5">{(d.outcomes.NotQueued ?? 0) + (d.outcomes.Duplicate ?? 0) + (d.outcomes.TooOld ?? 0)}</td>
                    <td className="px-3 py-2.5">{d.outcomes.Failed ?? 0}</td>
                    <td className="px-3 py-2.5 min-w-[14rem] break-words text-ink-secondary">{d.note}</td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      </div>
    </div>
  );
}
