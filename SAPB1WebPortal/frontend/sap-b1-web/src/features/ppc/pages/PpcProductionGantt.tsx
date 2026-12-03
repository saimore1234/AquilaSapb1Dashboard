import { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { day, fromDayNumber, isoDay, Note, PageHeader, qty, todayIso, toDayNumber, useLoad } from '../shared';
import { insight, type GanttOperation, type GanttOrder } from '../insight/api';

const COLUMN = 34;   // pixels per day
const STATE: Record<string, string> = { Ready: 'bg-brand-600', Waiting: 'bg-amber-500', Done: 'bg-emerald-600', Blocked: 'bg-slate-400' };

/**
 * Work orders, their operations and the workstations' load on one timeline. An operation bar can be dragged to another day or edited by dates;
 * the server only saves it if the workstation works on those days, the step order holds and the capacity is enough, and says why when it refuses.
 */
export default function PpcProductionGantt() {
  const { canEdit } = usePermissions();
  const toast = useToast();
  const [from, setFrom] = useState(() => fromDayNumber(toDayNumber(todayIso()) - 3));
  const [round, setRound] = useState(0);
  const to = fromDayNumber(toDayNumber(from) + 34);
  const { data, error, loading, reload } = useLoad(() => insight.gantt(from, to), `prod-gantt:${from}:${round}`);
  const [view, setView] = useState<'orders' | 'stations'>('orders');
  const [drag, setDrag] = useState<{ order: GanttOrder; op: GanttOperation } | null>(null);
  const [editing, setEditing] = useState<{ order: GanttOrder; op: GanttOperation } | null>(null);
  const [start, setStart] = useState('');
  const [end, setEnd] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const days = useMemo(() => Array.from({ length: 35 }, (_, i) => fromDayNumber(toDayNumber(from) + i)), [from]);
  const left = (iso: string | null) => (iso ? (toDayNumber(isoDay(iso)) - toDayNumber(from)) * COLUMN : 0);
  const width = (a: string | null, b: string | null) => (a && b ? (toDayNumber(isoDay(b)) - toDayNumber(isoDay(a)) + 1) * COLUMN : COLUMN);
  const reload_ = () => setRound((r) => r + 1);

  async function save(order: GanttOrder, op: GanttOperation, s: string, e: string) {
    setBusy(true);
    setProblem(null);
    try {
      await insight.reschedule(order.id, op.id, { start: s, end: e, version: order.version });
      toast.show({ variant: 'success', title: `Step ${op.sequence} rescheduled` });
      setEditing(null);
      reload_();
    } catch (err) {
      const text = errorText(err);
      setProblem(text);
      toast.show({ variant: 'error', title: 'Schedule not saved', description: text });
    } finally {
      setBusy(false);
    }
  }

  function drop(iso: string) {
    if (!drag?.op.start || !drag.op.end) return;
    const length = toDayNumber(isoDay(drag.op.end)) - toDayNumber(isoDay(drag.op.start));
    const s = iso;
    const e = fromDayNumber(toDayNumber(iso) + length);
    const { order, op } = drag;
    setDrag(null);
    void save(order, op, s, e);
  }

  if (loading && !data) return <LoadingState />;
  if (error || !data) return <div className="card"><ErrorState message={error ?? 'Could not load the schedule.'} onRetry={reload} /></div>;

  const header = (
    <div className="flex sticky top-0 bg-surface z-10" style={{ marginLeft: '14rem' }}>
      {days.map((d) => <div key={d} className="text-[10px] text-center text-ink-tertiary border-l border-border" style={{ width: COLUMN }}>{d.slice(8)}<div>{new Date(d).toLocaleDateString('en', { weekday: 'narrow' })}</div></div>)}
    </div>
  );

  return (
    <div className="space-y-4">
      <PageHeader title="Production Gantt" subtitle="Work order operations and workstation load. Drag an operation to another day, or click it to change its dates.">
        <button className="btn-secondary" onClick={() => setFrom(fromDayNumber(toDayNumber(from) - 14))}>◀ Earlier</button>
        <button className="btn-secondary" onClick={() => setFrom(fromDayNumber(toDayNumber(todayIso()) - 3))}>Today</button>
        <button className="btn-secondary" onClick={() => setFrom(fromDayNumber(toDayNumber(from) + 14))}>Later ▶</button>
        <div role="tablist" className="panel p-1 flex">
          {(['orders', 'stations'] as const).map((v) => <button key={v} role="tab" aria-selected={view === v} className={`rounded-lg px-3 py-1 text-sm ${view === v ? 'bg-brand-600 text-white' : ''}`} onClick={() => setView(v)}>{v === 'orders' ? 'Work orders' : 'Workstations'}</button>)}
        </div>
      </PageHeader>
      {data.conflicts.length > 0 && (
        <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger" data-section="conflicts">
          <b>{data.conflicts.length} capacity conflict{data.conflicts.length === 1 ? '' : 's'}:</b>
          <ul className="list-disc pl-5">{data.conflicts.slice(0, 5).map((c) => <li key={c}>{c}</li>)}</ul>
        </div>
      )}
      <div className="flex flex-wrap gap-3 text-xs text-ink-secondary">
        {Object.entries(STATE).map(([k, c]) => <span key={k} className="inline-flex items-center gap-1"><span className={`inline-block h-3 w-3 rounded ${c}`} />{k === 'Ready' ? 'Ready to work' : k === 'Waiting' ? 'Waiting for the step before' : k === 'Done' ? 'Finished' : 'Draft or on hold'}</span>)}
      </div>

      <div className="card p-0 overflow-x-auto">
        <div style={{ minWidth: `calc(14rem + ${days.length * COLUMN}px)` }}>
          {header}
          {view === 'orders' && (data.orders.length === 0 ? <p className="p-6 text-sm text-ink-tertiary">No work order has scheduled operations in this period.</p> : data.orders.map((o) => (
            <div key={o.id} className="border-t border-border" data-gantt-order={o.number}>
              <div className="flex items-center text-sm font-medium bg-surface-secondary/50">
                <Link className="w-56 shrink-0 px-3 py-1 text-brand-600 hover:underline" to={`/ppc/work-orders/${o.id}`}>{o.number} · {o.itemCode}</Link>
                <span className="text-xs text-ink-tertiary">{o.status}{o.due ? ` · due ${day(o.due)}` : ''}</span>
              </div>
              {o.operations.map((op) => (
                <div key={op.id} className="flex items-center relative h-8" data-gantt-op={`${o.number}-${op.sequence}`}>
                  <div className="w-56 shrink-0 px-3 text-xs truncate" title={`${op.name} on ${op.workstationName}`}>{op.sequence} {op.name}<span className="text-ink-tertiary"> · {op.workstationName}</span></div>
                  <div className="relative h-full" style={{ width: days.length * COLUMN }} onDragOver={(e) => e.preventDefault()}>
                    {days.map((d, i) => <div key={d} className="absolute top-0 bottom-0 border-l border-border/60" style={{ left: i * COLUMN, width: COLUMN }} onDragOver={(e) => e.preventDefault()} onDrop={() => drop(d)} data-day={d} />)}
                    {op.start && op.end && (
                      <button type="button" draggable={canEdit && op.editable} aria-label={`Step ${op.sequence} ${op.name}: ${day(op.start)} to ${day(op.end)}`}
                        onDragStart={() => setDrag({ order: o, op })} onClick={() => { if (canEdit && op.editable) { setEditing({ order: o, op }); setStart(isoDay(op.start)); setEnd(isoDay(op.end)); setProblem(null); } }}
                        className={`absolute top-1 h-6 rounded text-[10px] text-white px-1 truncate ${STATE[op.state] ?? 'bg-slate-400'} ${canEdit && op.editable ? 'cursor-grab' : 'cursor-default opacity-80'}`}
                        style={{ left: left(op.start), width: width(op.start, op.end) }} title={`${qty.format(op.plannedMinutes)} planned minutes`}>{op.name}</button>
                    )}
                  </div>
                </div>
              ))}
            </div>
          )))}
          {view === 'stations' && data.stations.map((s) => (
            <div key={s.id} className="flex items-center border-t border-border h-9" data-gantt-station={s.name}>
              <div className="w-56 shrink-0 px-3 text-sm">{s.name}</div>
              {s.days.map((d) => (
                <div key={d.date} className={`text-[10px] text-center border-l border-border/60 leading-9 h-full ${d.hours === 0 ? 'bg-surface-tertiary text-ink-tertiary' : d.over ? 'bg-danger-bg text-danger font-semibold' : d.load > 0 ? 'bg-brand-600/15 text-ink-primary' : ''}`}
                  style={{ width: COLUMN }} title={`${s.name} ${d.date}: ${d.load} h planned of ${d.hours} h`}>{d.hours === 0 ? '·' : d.load > 0 ? qty.format(d.load) : ''}</div>
              ))}
            </div>
          ))}
        </div>
      </div>
      {view === 'stations' && <Note>Each cell is the planned hours on that day. Red means more is planned than the calendar allows; a dot means the workstation does not work that day.</Note>}

      {editing && (
        <div role="dialog" aria-label="Reschedule operation" className="fixed inset-0 z-40 flex items-center justify-center bg-black/40" onClick={() => setEditing(null)}>
          <form className="card w-full max-w-md space-y-3" onClick={(e) => e.stopPropagation()} onSubmit={(e) => { e.preventDefault(); void save(editing.order, editing.op, start, end); }}>
            <h2 className="font-semibold text-ink-primary">Reschedule step {editing.op.sequence} {editing.op.name}</h2>
            <p className="text-xs text-ink-tertiary">{editing.order.number} · {editing.op.workstationName} · {qty.format(editing.op.plannedMinutes)} planned minutes</p>
            <div className="grid grid-cols-2 gap-3">
              <label className="text-xs text-ink-tertiary">Start<input className="ctl w-full block" type="date" aria-label="Operation start" value={start} onChange={(e) => setStart(e.target.value)} /></label>
              <label className="text-xs text-ink-tertiary">End<input className="ctl w-full block" type="date" aria-label="Operation end" value={end} onChange={(e) => setEnd(e.target.value)} /></label>
            </div>
            {problem && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger" data-section="schedule-problem">{problem}</div>}
            <div className="flex justify-end gap-2"><button type="button" className="btn-secondary" onClick={() => setEditing(null)}>Cancel</button><button className="btn-primary" disabled={busy || !start || !end}>{busy ? 'Saving…' : 'Save schedule'}</button></div>
          </form>
        </div>
      )}
    </div>
  );
}
