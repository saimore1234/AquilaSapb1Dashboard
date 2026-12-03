import { useState } from 'react';
import { CalendarClock } from 'lucide-react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { qty, useLoad } from '../shared';
import { capacity, stamp, type SchedulePlan } from '../capacity/api';
import type { WorkOrder } from './api';

const RISK: Record<string, string> = { meets: 'badge-success', tight: 'badge-warning', misses: 'badge-danger', unknown: 'badge-neutral' };

/** Finite-capacity schedule of a work order: a preview (reserves nothing) and the authorised confirmation that reserves capacity. */
export function SchedulePanel({ order, canEdit, onChanged }: { order: WorkOrder; canEdit: boolean; onChanged: () => void }) {
  const toast = useToast();
  const [plan, setPlan] = useState<SchedulePlan | null>(null);
  const [busy, setBusy] = useState(false);
  const preview = useLoad(() => capacity.preview(order.id), `schedule:${order.id}:${order.version}`);
  const revisions = useLoad(() => capacity.revisions(order.id), `schedule-rev:${order.id}:${order.version}`);
  const shown = plan ?? preview.data;
  const closed = order.status === 'Completed' || order.status === 'Cancelled';
  if (order.operations.length === 0 || closed) return null;
  const reserved = shown?.operations.some((o) => o.reserved) ?? false;

  async function confirm() {
    const reason = window.prompt(reserved ? 'Reschedule: why? (required)' : 'Confirm the schedule and reserve the capacity. Note (optional)', '');
    if (reason === null || (reserved && !reason.trim())) return;
    setBusy(true);
    try {
      setPlan(await capacity.confirm(order.id, order.version, reason.trim() || null));
      toast.show({ variant: 'success', title: 'Schedule confirmed: capacity reserved' });
      onChanged();
      revisions.reload();
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not scheduled', description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="card p-0 overflow-hidden" data-section="schedule">
      <div className="flex flex-wrap items-center justify-between gap-2 px-4 py-3">
        <h2 className="font-semibold text-ink-primary flex items-center gap-2"><CalendarClock className="h-4 w-4" /> Finite capacity schedule
          {shown && <span className={RISK[shown.deliveryRisk] ?? 'badge-neutral'} data-risk={shown.deliveryRisk}>{shown.deliveryRisk === 'unknown' ? 'no due date' : `${shown.deliveryRisk} the due date`}</span>}
          {reserved ? <span className="badge-info" data-reserved>capacity reserved</span> : <span className="badge-neutral">not reserved</span>}</h2>
        {canEdit && <button className="btn-primary" disabled={busy || !shown || shown.operations.some((o) => o.state === 'Unplaced')} onClick={confirm}>{reserved ? 'Reschedule' : 'Confirm schedule'}</button>}
      </div>
      {preview.error ? <ErrorState message={preview.error} onRetry={preview.reload} /> : !shown ? <LoadingState /> : (
        <div className="px-4 pb-4 space-y-2">
          <p className="text-xs text-ink-tertiary">{shown.note} Shifts, working days, holidays, maintenance, parallel capacity and other reservations are counted; a step starts after the step it depends on.</p>
          {shown.warnings.map((w) => <p key={w} className="text-sm text-warning">{w}</p>)}
          <div className="overflow-x-auto">
            <table className="sheet" data-table="schedule">
              <thead><tr><th>Step</th><th>Workstation</th><th>Minutes</th><th>After</th><th>Original</th><th>Planned now</th><th>Scheduled</th><th>Actual</th><th>State</th></tr></thead>
              <tbody>{shown.operations.map((o) => (
                <tr key={o.operationRowId} className="border-b border-border align-top" data-step={o.sequence}>
                  <td className="px-3 py-1.5">{o.sequence} {o.operationName}</td><td className="px-3">{o.workstationName}</td><td className="px-3 tabular-nums">{qty.format(o.minutes)}</td>
                  <td className="px-3">{o.afterSequence ?? '—'}</td>
                  <td className="px-3 text-xs">{stamp(o.originalStart)}</td><td className="px-3 text-xs">{stamp(o.currentStart)} → {stamp(o.currentEnd)}</td>
                  <td className="px-3 text-xs" data-cell="scheduled">{stamp(o.start)} → {stamp(o.end)}{o.segments.length > 1 && <div className="text-ink-tertiary">{o.segments.length} parts</div>}</td>
                  <td className="px-3 text-xs">{o.actualStart ? `${stamp(o.actualStart)} → ${stamp(o.actualEnd)}` : '—'}</td>
                  <td className="px-3">{o.state === 'Kept' ? <span className="badge-neutral">started: kept</span> : o.state === 'Unplaced' ? <span className="badge-danger">no capacity</span> : o.reserved ? <span className="badge-info">reserved</span> : <span className="badge-neutral">preview</span>}</td>
                </tr>
              ))}</tbody>
            </table>
          </div>
          {(revisions.data ?? []).length > 0 && (
            <details className="text-sm"><summary className="cursor-pointer text-ink-secondary">Schedule history ({revisions.data!.length})</summary>
              <ul className="mt-1 space-y-0.5 text-xs" data-section="schedule-history">{revisions.data!.map((r, i) => <li key={i}>{stamp(r.changedAt)} · {r.changedBy} · {r.kind} step row {r.operationRowId}: {stamp(r.fromStart)} → {stamp(r.toStart)}{r.reason ? ` — ${r.reason}` : ''}</li>)}</ul>
            </details>
          )}
        </div>
      )}
    </div>
  );
}
