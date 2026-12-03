import { useEffect, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { PageHeader, todayIso, useLoad } from '../shared';
import { CalculationSteps } from '../kit/CalculationSteps';
import { local, parse, scheduling, STATE_TONE, when, type MaintenanceInput, type MaintenanceResult, type MaintenanceWindow } from '../scheduling/api';

const blank = (workstationId: number): MaintenanceInput => {
  const start = new Date();
  start.setDate(start.getDate() + 1);
  start.setHours(8, 0, 0, 0);
  const end = new Date(start.getTime() + 4 * 3_600_000);
  return { workstationId, kind: 'Planned', startAt: local(start).slice(0, 16), endAt: local(end).slice(0, 16), reason: '' };
};

/**
 * Workstation calendar: shifts, breaks, working days, holidays, maintenance and booked time per day, and the maintenance windows.
 * A window over scheduled work lists that work, the next free slot and an alternative machine, and is saved only after confirmation.
 */
export default function PpcWorkstationCalendar() {
  const { canEdit } = usePermissions();
  const toast = useToast();
  const [params, setParams] = useSearchParams();
  const [from, setFrom] = useState(todayIso());
  const [round, setRound] = useState(0);
  const stations = useLoad(() => scheduling.availability(from, `${from}T23:59:00`), `cal-stations:${from}:${round}`);
  const [station, setStation] = useState<number | null>(params.get('workstation') ? Number(params.get('workstation')) : null);
  useEffect(() => { if (station === null && stations.data?.length) setStation(stations.data[0].workstationId); }, [stations.data, station]);
  const cal = useLoad(() => (station === null ? Promise.resolve(null) : scheduling.calendar(station, from, 14)), `cal:${station}:${from}:${round}`);
  const [form, setForm] = useState<(MaintenanceInput & { id: number | null }) | null>(null);
  const [impact, setImpact] = useState<MaintenanceResult | null>(null);
  const [moveAffected, setMoveAffected] = useState(false);
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const [history, setHistory] = useState<{ id: number; rows: { action: string; detail: string | null; changedBy: string; changedAt: string }[] } | null>(null);

  async function save(confirm: boolean) {
    if (!form) return;
    setBusy(true);
    setProblem(null);
    try {
      const result = await scheduling.saveMaintenance(form.id, { ...form, startAt: `${form.startAt}:00`.slice(0, 19), endAt: `${form.endAt}:00`.slice(0, 19), confirm, moveAffected });
      if (!result.saved) { setImpact(result); return; }
      toast.show({ variant: 'success', title: 'Maintenance saved', description: result.note });
      setForm(null);
      setImpact(null);
      setRound((r) => r + 1);
    } catch (err) { setProblem(errorText(err)); } finally { setBusy(false); }
  }

  async function cancel(w: MaintenanceWindow) {
    const reason = window.prompt(`Cancel ${w.kind.toLowerCase()} maintenance on ${w.workstation}? Reason:`);
    if (reason === null) return;
    try { await scheduling.cancelMaintenance(w.id, w.version, reason || null); toast.show({ variant: 'success', title: 'Maintenance cancelled' }); setRound((r) => r + 1); }
    catch (err) { toast.show({ variant: 'error', title: 'Not cancelled', description: errorText(err) }); }
  }

  if (stations.loading && !stations.data) return <LoadingState />;
  if (stations.error || !stations.data) return <div className="card"><ErrorState message={stations.error ?? 'Could not load the workstations.'} onRetry={stations.reload} /></div>;
  const view = cal.data;

  return (
    <div className="space-y-4">
      <PageHeader title="Workstation Calendar & Maintenance" subtitle="Shifts, breaks, working days, holidays, maintenance and booked time of each machine.">
        <Link className="btn-secondary" to="/ppc/gantt-production">Production Gantt</Link>
        <Link className="btn-secondary" to="/ppc/workstations">Workstation Master</Link>
      </PageHeader>
      <div className="flex flex-wrap items-end gap-3">
        <label className="text-xs text-ink-tertiary">Workstation
          <select className="ctl block" aria-label="Workstation" value={station ?? ''} onChange={(e) => { setStation(Number(e.target.value)); setParams({ workstation: e.target.value }); }}>
            {stations.data.map((s) => <option key={s.workstationId} value={s.workstationId}>{s.name} ({s.code})</option>)}
          </select>
        </label>
        <label className="text-xs text-ink-tertiary">From<input type="date" className="ctl block" aria-label="Calendar from" value={from} onChange={(e) => e.target.value && setFrom(e.target.value)} /></label>
        {canEdit && station !== null && <button type="button" className="btn-primary" onClick={() => { setForm({ ...blank(station), id: null }); setImpact(null); setProblem(null); }}>Add maintenance</button>}
      </div>

      <section className="panel p-3" aria-label="Machine availability today">
        <div className="sheet-wrap">
          <table className="sheet text-xs">
            <thead><tr><th>Machine</th><th>State</th><th className="num">Capacity today</th><th className="num">Scheduled</th><th className="num">Available</th><th className="num">Utilization</th><th>Earliest slot</th></tr></thead>
            <tbody>{stations.data.map((s) => (
              <tr key={s.workstationId} className={`cursor-pointer ${s.workstationId === station ? 'bg-brand-50 dark:bg-brand-900/20' : ''}`} onClick={() => setStation(s.workstationId)}>
                <td>{s.name}</td><td><span className={`rounded px-1.5 py-0.5 ${STATE_TONE[s.state] ?? ''}`}>{s.state}</span></td><td className="num">{s.capacityHours} h</td><td className="num">{s.scheduledHours} h</td><td className="num">{s.availableHours} h</td><td className="num">{s.utilization}%</td><td>{when(s.earliestSlot)}</td>
              </tr>
            ))}</tbody>
          </table>
        </div>
      </section>

      {cal.loading && !view ? <LoadingState /> : cal.error ? <ErrorState message={cal.error} onRetry={cal.reload} /> : view && (
        <>
          <section className="grid gap-3 md:grid-cols-3">
            <div className="panel p-3 text-sm"><h2 className="font-semibold text-ink-primary">{view.name}</h2>
              <p className="text-xs text-ink-tertiary">{view.code} · {view.status}{view.maintenanceStatus ? ` · maintenance ${view.maintenanceStatus}` : ''} · {view.parallel} job(s) at once · efficiency {view.efficiencyPercent ?? 100}%</p></div>
            <div className="panel p-3 text-xs" data-section="shifts"><b className="text-ink-primary">Shifts</b>
              {view.shifts.length === 0 ? <p className="text-ink-tertiary">No shift: the working hours of the workstation are used from 08:00.</p> :
                <ul>{view.shifts.map((s) => <li key={s.code} data-shift={s.code}>{s.name} ({s.code}): {s.startTime}–{s.endTime}, break {s.breakMinutes} min
                  {s.capacity && <> · net {s.capacity.netHours} h · effective <b>{s.capacity.effectiveHours} h</b> at {s.capacity.efficiencyPercent}%
                    <div className="mt-1"><CalculationSteps name={`shift-${s.code}`} steps={s.capacity.calculation} /></div></>}</li>)}</ul>}</div>
            <div className="panel p-3 text-xs"><b className="text-ink-primary">Working days</b><p>{view.workingDays.join(', ')}</p><p className="text-ink-tertiary">Holidays and shutdowns come from the calendar entries.</p></div>
          </section>
          <section className="panel p-3" aria-label="Daily capacity">
            <div className="sheet-wrap">
              <table className="sheet text-xs" data-table="calendar-days">
                <thead><tr><th>Date</th><th>Day</th><th>Working time</th><th className="num">Working</th><th className="num">Booked</th><th className="num">Maintenance</th><th className="num">Free</th><th className="num">Utilization</th><th>Note</th></tr></thead>
                <tbody>{view.days.map((d) => (
                  <tr key={d.date} data-day={d.date} className={d.workingHours === 0 ? 'text-ink-tertiary' : ''}>
                    <td>{d.date.split('-').reverse().join('-')}</td><td>{d.dayName}</td><td>{d.working.map((w) => `${local(parse(w.start)).slice(11, 16)}–${local(parse(w.end)).slice(11, 16)}`).join(', ') || '—'}</td>
                    <td className="num">{d.workingHours} h</td><td className="num">{d.bookedHours} h</td><td className="num">{d.maintenanceHours} h</td><td className="num">{d.freeHours} h</td><td className="num">{d.utilization}%</td><td>{d.note ?? ''}</td>
                  </tr>
                ))}</tbody>
              </table>
            </div>
          </section>
          <section className="panel p-3" aria-label="Maintenance windows" data-section="maintenance">
            <h2 className="text-sm font-semibold text-ink-primary mb-2">Maintenance and downtime</h2>
            {view.maintenance.length === 0 ? <p className="text-xs text-ink-tertiary">No maintenance recorded for this machine.</p> : (
              <table className="sheet text-xs">
                <thead><tr><th>Kind</th><th>From</th><th>To</th><th>Reason</th><th>Status</th><th>By</th><th /></tr></thead>
                <tbody>{view.maintenance.map((w) => (
                  <tr key={w.id} data-window={w.id}>
                    <td>{w.kind}</td><td>{when(w.startAt)}</td><td>{when(w.endAt)}</td><td>{w.reason}</td><td>{w.status}</td><td>{w.createdBy}</td>
                    <td className="whitespace-nowrap">
                      <button type="button" className="btn-ghost !py-0.5 text-xs" onClick={async () => setHistory({ id: w.id, rows: await scheduling.maintenanceHistory(w.id) })}>History</button>
                      {canEdit && w.status === 'Active' && <>
                        <button type="button" className="btn-ghost !py-0.5 text-xs" onClick={() => { setForm({ workstationId: w.workstationId, kind: w.kind as 'Planned', startAt: local(parse(w.startAt)).slice(0, 16), endAt: local(parse(w.endAt)).slice(0, 16), reason: w.reason, version: w.version, id: w.id }); setImpact(null); }}>Edit</button>
                        <button type="button" className="btn-ghost !py-0.5 text-xs text-danger" onClick={() => void cancel(w)}>Cancel</button>
                      </>}
                    </td>
                  </tr>
                ))}</tbody>
              </table>
            )}
            {history && (
              <div className="mt-2 text-xs" data-section="maintenance-history">
                <b>History of window {history.id}</b> <button type="button" className="btn-ghost !py-0 text-xs" onClick={() => setHistory(null)}>Close</button>
                <ul className="list-disc pl-5">{history.rows.map((h, i) => <li key={i}>{when(h.changedAt)} · {h.action} · {h.changedBy}{h.detail ? ` · ${h.detail}` : ''}</li>)}</ul>
              </div>
            )}
          </section>
        </>
      )}

      {form && (
        <div role="dialog" aria-label="Maintenance window" className="fixed inset-0 z-50 flex items-start justify-center overflow-y-auto bg-black/40 p-4" onClick={() => setForm(null)}>
          <form className="card w-full max-w-xl space-y-3 my-10" onClick={(e) => e.stopPropagation()} onSubmit={(e) => { e.preventDefault(); void save(false); }}>
            <h2 className="font-semibold text-ink-primary">{form.id ? 'Change maintenance' : 'Add maintenance'} · {stations.data.find((s) => s.workstationId === form.workstationId)?.name}</h2>
            <div className="grid grid-cols-2 gap-3 text-xs">
              <label className="text-ink-tertiary">Kind<select className="ctl w-full block" aria-label="Maintenance kind" value={form.kind} onChange={(e) => setForm({ ...form, kind: e.target.value as 'Planned' })}><option>Planned</option><option>Unplanned</option></select></label>
              <span />
              <label className="text-ink-tertiary">From<input type="datetime-local" step={900} className="ctl w-full block" aria-label="Maintenance from" value={form.startAt} onChange={(e) => setForm({ ...form, startAt: e.target.value })} /></label>
              <label className="text-ink-tertiary">To<input type="datetime-local" step={900} className="ctl w-full block" aria-label="Maintenance to" value={form.endAt} onChange={(e) => setForm({ ...form, endAt: e.target.value })} /></label>
              <label className="col-span-2 text-ink-tertiary">Reason<input className="ctl w-full block" aria-label="Maintenance reason" maxLength={300} value={form.reason} onChange={(e) => setForm({ ...form, reason: e.target.value })} required /></label>
            </div>
            {impact && (
              <section role="alert" className="rounded-lg bg-amber-50 dark:bg-amber-900/20 p-3 text-xs space-y-2" data-section="maintenance-impact">
                <p className="font-semibold">{impact.note}</p>
                <table className="sheet text-xs">
                  <thead><tr><th>Operation</th><th>Scheduled</th><th>Next free slot</th><th>Alternative machine</th></tr></thead>
                  <tbody>{impact.affected.map((a) => (
                    <tr key={a.operationRowId}><td>{a.workOrderNumber} step {a.sequence} {a.operationName}{a.running ? ' (running)' : ''}</td><td>{when(a.start)} – {when(a.end)}</td><td>{when(a.nextSlot)}</td><td>{a.alternative ? `${a.alternative} from ${when(a.alternativeStart)}` : '—'}</td></tr>
                  ))}</tbody>
                </table>
                <label className="flex items-center gap-2"><input type="checkbox" checked={moveAffected} onChange={(e) => setMoveAffected(e.target.checked)} /> Move the operations that have not started to the next free time after the maintenance</label>
                <button type="button" className="btn-primary !py-1 text-xs" disabled={busy} onClick={() => void save(true)}>Confirm and save maintenance</button>
              </section>
            )}
            {problem && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{problem}</div>}
            <div className="flex justify-end gap-2"><button type="button" className="btn-secondary" onClick={() => setForm(null)}>Close</button>{!impact && <button className="btn-primary" disabled={busy || !form.reason.trim()}>{busy ? 'Checking…' : 'Check and save'}</button>}</div>
          </form>
        </div>
      )}
    </div>
  );
}
