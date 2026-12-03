import { useState } from 'react';
import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { day, Note, PageHeader, qty, todayIso, useLoad } from '../shared';
import { masters } from '../masters/api';
import { capacity, stamp, type CapacityLane, type StationSettings } from '../capacity/api';

const plus = (iso: string, n: number) => new Date(new Date(`${iso}T00:00:00`).getTime() + n * 86_400_000).toISOString().slice(0, 10);

function Lane({ lane, from, days }: { lane: CapacityLane; from: string; days: number }) {
  const start = new Date(`${from}T00:00:00`).getTime();
  const span = days * 86_400_000;
  const pct = (t: string) => Math.min(100, Math.max(0, ((new Date(t).getTime() - start) / span) * 100));
  return (
    <div className="flex border-b border-border" data-lane={lane.code}>
      <div className="w-48 shrink-0 px-3 py-2 text-sm"><div className="font-medium">{lane.code} {lane.name}</div><div className="text-xs text-ink-tertiary">{lane.parallel} at a time</div></div>
      <div className="relative flex-1 h-14">
        <div className="absolute inset-0 flex">{lane.days.map((d) => {
          const load = d.capacityMinutes ? d.reservedMinutes / d.capacityMinutes : d.reservedMinutes ? 2 : 0;
          return <div key={d.date} title={`${day(d.date)}: ${qty.format(d.reservedMinutes)} of ${qty.format(d.capacityMinutes)} min reserved${d.note ? ` · ${d.note}` : ''}`} data-day={d.date}
            className={`flex-1 border-l border-border ${d.capacityMinutes === 0 ? 'bg-surface-tertiary' : load > 1 ? 'bg-danger-bg' : load > 0.8 ? 'bg-warning-bg' : ''}`} />;
        })}</div>
        {lane.bars.map((b, i) => (
          <Link key={`${b.operationRowId}-${i}`} to={`/ppc/work-orders/${b.workOrderId}`} data-bar={b.number} title={`${b.number} step ${b.sequence} ${b.operation}: ${stamp(b.start)} → ${stamp(b.end)}`}
            className="absolute top-3 h-8 rounded bg-brand-600/80 text-white text-[10px] leading-8 px-1 overflow-hidden whitespace-nowrap hover:bg-brand-600"
            style={{ left: `${pct(b.start)}%`, width: `${Math.max(0.6, pct(b.end) - pct(b.start))}%` }}>{b.number}·{b.sequence}</Link>
        ))}
      </div>
    </div>
  );
}

/** Finite capacity: what each workstation can do and what is reserved on it. Reservations come only from confirmed schedules. */
export default function PpcCapacity() {
  const [tab, setTab] = useState<'Gantt' | 'Workstations'>('Gantt');
  const [from, setFrom] = useState(todayIso());
  const [days, setDays] = useState(14);
  const board = useLoad(() => capacity.board(from, plus(from, days - 1)), `capacity:${from}:${days}`);

  return (
    <div className="space-y-4">
      <PageHeader title="Capacity Planning" subtitle="Workstation lanes with the capacity reserved by confirmed schedules. Shifts, working days, holidays, maintenance and parallel capacity are counted." />
      <div role="tablist" className="panel p-1 flex gap-1">{(['Gantt', 'Workstations'] as const).map((t) => <button key={t} role="tab" aria-selected={tab === t} type="button" onClick={() => setTab(t)} className={`rounded-lg px-3 py-1.5 text-sm ${tab === t ? 'bg-brand-600 text-white' : 'text-ink-primary hover:bg-surface-tertiary'}`}>{t === 'Gantt' ? 'Workstation Gantt' : 'Shifts, capabilities, parallel capacity'}</button>)}</div>
      {tab === 'Gantt' && (
        <>
          <div className="panel p-3 flex flex-wrap items-center gap-3 text-sm">
            <label className="flex items-center gap-2">From<input className="ctl" type="date" aria-label="Capacity from" value={from} onChange={(e) => setFrom(e.target.value)} /></label>
            <label className="flex items-center gap-2">Days<select className="ctl" aria-label="Capacity days" value={days} onChange={(e) => setDays(Number(e.target.value))}>{[7, 14, 28].map((d) => <option key={d}>{d}</option>)}</select></label>
            <span className="text-xs text-ink-tertiary">Grey: no working time · amber: over 80 % reserved · red: overbooked</span>
          </div>
          {board.error ? <ErrorState message={board.error} onRetry={board.reload} /> : !board.data ? <LoadingState /> : (
            <>
              {board.data.conflicts.length > 0 && (
                <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger" data-section="conflicts">
                  <b>{board.data.conflicts.length} capacity conflict(s).</b> Reschedule the work orders named here.
                  <ul className="list-disc pl-5">{board.data.conflicts.map((c, i) => <li key={i} data-conflict={c.kind}>{c.workstation} {day(c.date)}: {c.kind}, {qty.format(c.minutes)} min — {c.workOrders.join(', ')}</li>)}</ul>
                </div>
              )}
              <div className="card p-0 overflow-x-auto" data-section="capacity-gantt">
                <div className="flex border-b border-border text-xs text-ink-tertiary"><div className="w-48 shrink-0 px-3 py-1">Workstation</div>
                  <div className="flex flex-1">{Array.from({ length: days }, (_, i) => plus(from, i)).map((d) => <div key={d} className="flex-1 border-l border-border px-1 py-1 truncate">{day(d).slice(0, 5)}</div>)}</div></div>
                {board.data.lanes.length === 0 ? <p className="p-4 text-sm text-ink-tertiary">No workstations.</p> : board.data.lanes.map((l) => <Lane key={l.workstationId} lane={l} from={from} days={days} />)}
              </div>
              <Note>Bars are reservations made by confirming a work order's schedule (work order page). A machine recommendation or a schedule preview reserves nothing.</Note>
            </>
          )}
        </>
      )}
      {tab === 'Workstations' && <StationSettingsTable />}
    </div>
  );
}

function StationSettingsTable() {
  const toast = useToast();
  const { canEdit } = usePermissions();
  const stations = useLoad(() => capacity.stations(), 'capacity-stations');
  const shifts = useLoad(() => masters.list('shifts', { pageSize: 200 }), 'capacity-shifts');
  const operations = useLoad(() => masters.list('operations', { pageSize: 500 }), 'capacity-ops');
  const [editing, setEditing] = useState<StationSettings | null>(null);

  async function save(s: StationSettings) {
    try {
      await capacity.saveStation(s.workstationId, { parallelCapacity: s.parallel, shiftIds: s.shiftIds, operationIds: s.operationIds });
      toast.show({ variant: 'success', title: `${s.code} saved` });
      setEditing(null);
      stations.reload();
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not saved', description: errorText(err) });
    }
  }
  if (stations.error) return <ErrorState message={stations.error} onRetry={stations.reload} />;
  if (!stations.data) return <LoadingState />;
  const name = (list: { id: unknown; code?: unknown }[] | undefined, id: number) => String(list?.find((x) => Number(x.id) === id)?.code ?? id);
  return (
    <div className="card p-0 overflow-x-auto">
      <table className="sheet" data-table="station-settings">
        <thead><tr><th>Workstation</th><th>Jobs at a time</th><th>Shifts</th><th>Capable of (empty = any operation that names it)</th>{canEdit && <th />}</tr></thead>
        <tbody>{stations.data.map((s) => editing?.workstationId === s.workstationId ? (
          <tr key={s.workstationId} className="border-b border-border align-top" data-station={s.code}>
            <td className="px-3 py-1.5">{s.code} {s.name}</td>
            <td className="px-3"><input className="ctl w-20" type="number" min={1} max={100} aria-label="Parallel capacity" value={editing.parallel} onChange={(e) => setEditing({ ...editing, parallel: Number(e.target.value) })} /></td>
            <td className="px-3">{(shifts.data?.items ?? []).map((x) => <label key={String(x.id)} className="flex items-center gap-1 text-xs"><input type="checkbox" checked={editing.shiftIds.includes(Number(x.id))}
              onChange={(e) => setEditing({ ...editing, shiftIds: e.target.checked ? [...editing.shiftIds, Number(x.id)] : editing.shiftIds.filter((i) => i !== Number(x.id)) })} />{String(x.code)} {String(x.startTime ?? '')}-{String(x.endTime ?? '')}</label>)}</td>
            <td className="px-3"><div className="max-h-40 overflow-y-auto">{(operations.data?.items ?? []).map((x) => <label key={String(x.id)} className="flex items-center gap-1 text-xs"><input type="checkbox" checked={editing.operationIds.includes(Number(x.id))}
              onChange={(e) => setEditing({ ...editing, operationIds: e.target.checked ? [...editing.operationIds, Number(x.id)] : editing.operationIds.filter((i) => i !== Number(x.id)) })} />{String(x.code)} {String(x.name)}</label>)}</div></td>
            <td className="px-3 whitespace-nowrap"><button className="btn-primary btn-compact" onClick={() => save(editing)}>Save</button> <button className="btn-ghost btn-compact" onClick={() => setEditing(null)}>Cancel</button></td>
          </tr>
        ) : (
          <tr key={s.workstationId} className="border-b border-border" data-station={s.code}>
            <td className="px-3 py-1.5">{s.code} {s.name}</td><td className="px-3">{s.parallel}</td>
            <td className="px-3 text-xs">{[...(s.mainShiftId ? [s.mainShiftId] : []), ...s.shiftIds.filter((i) => i !== s.mainShiftId)].map((i) => name(shifts.data?.items, i)).join(', ') || '—'}</td>
            <td className="px-3 text-xs">{s.operationIds.map((i) => name(operations.data?.items, i)).join(', ') || 'any'}</td>
            {canEdit && <td className="px-3"><button className="btn-ghost !py-1" onClick={() => setEditing(s)}>Edit</button></td>}
          </tr>
        ))}</tbody>
      </table>
    </div>
  );
}
