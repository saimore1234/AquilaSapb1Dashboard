import { useState } from 'react';
import { AlertTriangle, ArrowRight, CheckCircle2, Loader2, XCircle } from 'lucide-react';
import { errorText } from '../api';
import { hours, scheduling, STATE_TONE, when, type Change, type Preview } from './api';

/**
 * The before/after of one schedule change, its conflicts with their resolutions, the machine's availability, the later steps it pushes,
 * and the material position. Nothing is saved until "Confirm and save"; the server checks everything again.
 */
export function ScheduleDialog({ change, preview, onPreview, onClose, onSaved, onRecommend }: {
  change: Change; preview: Preview; onPreview: (change: Change) => Promise<void>; onClose: () => void; onSaved: (saved: Preview) => void; onRecommend?: () => void;
}) {
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState<'save' | 'preview' | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const errors = preview.conflicts.filter((c) => c.severity === 'error');
  const warnings = preview.conflicts.filter((c) => c.severity === 'warning');
  const machineChanged = preview.before.workstationId !== preview.after.workstationId;

  async function again(next: Partial<Change>) {
    setBusy('preview');
    setProblem(null);
    try { await onPreview({ ...change, ...next }); } catch (err) { setProblem(errorText(err)); } finally { setBusy(null); }
  }

  async function save() {
    setBusy('save');
    setProblem(null);
    try {
      const saved = await scheduling.apply({ ...change, reason: reason.trim() || null });
      onSaved(saved);
    } catch (err) {
      setProblem(errorText(err));
    } finally {
      setBusy(null);
    }
  }

  const row = (label: string, before: React.ReactNode, after: React.ReactNode, changed: boolean) => (
    <tr className={changed ? 'bg-brand-50/60 dark:bg-brand-900/20' : undefined}>
      <th className="text-left font-normal text-ink-tertiary pr-3 py-1">{label}</th>
      <td className="py-1">{before}</td>
      <td className="px-2 text-ink-tertiary"><ArrowRight className="h-3.5 w-3.5" /></td>
      <td className={`py-1 ${changed ? 'font-semibold text-ink-primary' : ''}`}>{after}</td>
    </tr>
  );

  return (
    <div role="dialog" aria-modal="true" aria-label="Confirm schedule change" className="fixed inset-0 z-50 flex items-start justify-center overflow-y-auto bg-black/40 p-4" onClick={onClose}>
      <div className="card w-full max-w-2xl space-y-4 my-8" onClick={(e) => e.stopPropagation()} data-dialog="schedule-change">
        <header>
          <h2 className="font-semibold text-ink-primary">{preview.action === 'Machine' ? 'Change workstation' : preview.action === 'Resize' ? 'Change duration' : preview.action === 'Place' ? 'Schedule operation' : 'Reschedule operation'}</h2>
          <p className="text-xs text-ink-tertiary">{preview.workOrderNumber} · {preview.itemCode} · step {preview.sequence} {preview.operationName}</p>
        </header>

        <table className="text-sm w-full" data-table="before-after">
          <thead><tr className="text-xs text-ink-tertiary"><th /><th className="text-left font-medium">Before</th><th /><th className="text-left font-medium">After</th></tr></thead>
          <tbody>
            {row('Workstation', preview.before.workstation, <span data-after="workstation">{preview.after.workstation}</span>, machineChanged)}
            {row('Start', when(preview.before.start), <span data-after="start">{when(preview.after.start)}</span>, preview.before.start !== preview.after.start)}
            {row('End', when(preview.before.end), <span data-after="end">{when(preview.after.end)}</span>, preview.before.end !== preview.after.end)}
            {row('Duration', hours(preview.before.minutes), <span data-after="minutes">{hours(preview.after.minutes)}</span>, preview.before.minutes !== preview.after.minutes)}
          </tbody>
        </table>
        {!preview.before.exact && preview.before.start && <p className="text-xs text-ink-tertiary">Before: planned by day only. After: an exact time with reserved machine capacity.</p>}
        {preview.segments.length > 1 && (
          <p className="text-xs text-ink-secondary">Runs in {preview.segments.length} stretches of working time: {preview.segments.map((s) => `${when(s.start)}–${when(s.end).slice(-5)}`).join(', ')}.</p>
        )}

        {preview.availability && (
          <section className="rounded-lg border border-border p-3 text-sm" data-section="target-availability">
            <div className="flex items-center justify-between gap-2">
              <b className="text-ink-primary">{preview.availability.name}</b>
              <span className={`rounded px-2 py-0.5 text-xs ${STATE_TONE[preview.availability.state] ?? ''}`} data-availability-state>{preview.availability.state}</span>
            </div>
            <div className="mt-2 grid grid-cols-4 gap-2 text-xs">
              <div><div className="text-ink-tertiary">Shift capacity</div><b>{preview.availability.capacityHours} h</b></div>
              <div><div className="text-ink-tertiary">Scheduled</div><b>{preview.availability.scheduledHours} h</b></div>
              <div><div className="text-ink-tertiary">Available</div><b>{preview.availability.availableHours} h</b></div>
              <div><div className="text-ink-tertiary">Utilization</div><b>{preview.availability.utilization}%</b></div>
            </div>
            <p className="mt-1 text-xs text-ink-tertiary">On {when(preview.after.start ?? preview.before.start).slice(0, 6)}. Required: {hours(preview.after.minutes)}.{preview.availability.note ? ` ${preview.availability.note}.` : ''}</p>
          </section>
        )}

        {errors.length > 0 && (
          <section role="alert" className="rounded-lg bg-danger-bg p-3 text-sm text-danger space-y-2" data-section="conflicts-blocking">
            {errors.map((c, i) => (
              <div key={i} data-conflict={c.code}>
                <div className="flex gap-2"><XCircle className="h-4 w-4 shrink-0 mt-0.5" /><span><b>{label(c.code)}:</b> {c.message}</span></div>
                {(c.resolution || c.suggestedStart) && (
                  <div className="ml-6 mt-1 flex flex-wrap items-center gap-2 text-xs">
                    {c.resolution && <span>{c.resolution}</span>}
                    {c.suggestedStart && <button type="button" className="btn-secondary !py-0.5 !px-2 text-xs" disabled={busy !== null} onClick={() => again({ start: c.suggestedStart, end: change.end ? null : change.end, mode: 'exact' })}>Use {when(c.suggestedStart)}</button>}
                  </div>
                )}
              </div>
            ))}
            <div className="flex flex-wrap gap-2 pt-1">
              {!change.end && <button type="button" className="btn-secondary !py-1 text-xs" disabled={busy !== null} onClick={() => again({ mode: 'next' })}>Use next free slot on {preview.after.workstation}</button>}
              {onRecommend && <button type="button" className="btn-secondary !py-1 text-xs" onClick={onRecommend}>Choose another machine</button>}
            </div>
          </section>
        )}

        {warnings.length > 0 && (
          <section className="rounded-lg bg-amber-50 dark:bg-amber-900/20 p-3 text-sm text-amber-900 dark:text-amber-100 space-y-1" data-section="conflicts-warnings">
            {warnings.map((c, i) => <div key={i} className="flex gap-2" data-warning={c.code}><AlertTriangle className="h-4 w-4 shrink-0 mt-0.5" /><span><b>{label(c.code)}:</b> {c.message}</span></div>)}
          </section>
        )}

        {preview.downstream.length > 0 && (
          <section className="text-sm" data-section="downstream">
            <h3 className="font-medium text-ink-primary mb-1">Impact on later steps</h3>
            <table className="sheet text-xs">
              <thead><tr><th>Step</th><th>Workstation</th><th>Now</th><th>Would move to</th></tr></thead>
              <tbody>{preview.downstream.map((d) => <tr key={d.operationRowId}><td>{d.sequence} {d.operationName}</td><td>{d.workstation}</td><td>{when(d.currentStart)}</td><td>{d.proposedStart ? `${when(d.proposedStart)} – ${when(d.proposedEnd)}` : 'No free time'}</td></tr>)}</tbody>
            </table>
            <label className="mt-2 flex items-center gap-2 text-sm">
              <input type="checkbox" checked={!!change.shiftDownstream} disabled={busy !== null} onChange={(e) => void again({ shiftDownstream: e.target.checked })} />
              Also move the later steps (confirm)
            </label>
          </section>
        )}

        {preview.material && (
          <section className="text-xs text-ink-secondary" data-section="material">
            <b className="text-ink-primary">Material: {preview.material.state}</b> — {preview.material.note}
          </section>
        )}

        <label className="block text-xs text-ink-tertiary">Reason (kept in the schedule history)
          <input className="ctl w-full block mt-1" value={reason} maxLength={300} onChange={(e) => setReason(e.target.value)} aria-label="Reason for the change" />
        </label>
        {problem && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger" data-section="save-problem">{problem}</div>}
        <footer className="flex items-center justify-between gap-2">
          <span className="text-xs text-ink-tertiary">{preview.canSave ? <span className="inline-flex items-center gap-1 text-emerald-700 dark:text-emerald-300"><CheckCircle2 className="h-3.5 w-3.5" /> Valid. {preview.note}</span> : 'Resolve the conflicts above to save.'}</span>
          <div className="flex gap-2">
            <button type="button" className="btn-secondary" onClick={onClose}>Cancel</button>
            <button type="button" className="btn-primary inline-flex items-center gap-1" disabled={!preview.canSave || busy !== null} onClick={() => void save()}>
              {busy === 'save' && <Loader2 className="h-4 w-4 animate-spin" />}{busy === 'save' ? 'Saving…' : 'Confirm and save'}
            </button>
          </div>
        </footer>
      </div>
    </div>
  );
}

export function label(code: string) {
  return ({
    DoubleBooking: 'Double booking', ShiftBoundary: 'Outside shift', Maintenance: 'Maintenance', Unsupported: 'Unsupported operation', Inactive: 'Inactive workstation',
    Dependency: 'Dependency', Status: 'Operation status', Capacity: 'Capacity', Material: 'Material', Downstream: 'Later steps', DueDate: 'Due date', Duration: 'Duration',
    Past: 'In the past', Batch: 'Batch size', Overdue: 'Overdue', Calendar: 'Calendar', Backward: 'Backward scheduling'
  } as Record<string, string>)[code] ?? code;
}
