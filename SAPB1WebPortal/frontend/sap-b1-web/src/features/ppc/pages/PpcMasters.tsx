import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { day, Field, fromDayNumber, Note, PageHeader, todayIso, toDayNumber, useLoad } from '../shared';
import { masters, type Availability, type Row } from '../masters/api';
import { MASTERS } from '../masters/config';
import MasterList from '../masters/MasterList';

function Days({ availability }: { availability: Availability }) {
  return (
    <div className="overflow-x-auto">
      {availability.notAssignableReason && <Note tone="warning">{availability.notAssignableReason} It cannot be assigned to new work.</Note>}
      <p className="text-sm text-ink-secondary my-2">Total available hours: {availability.totalHours}</p>
      <table className="sheet">
        <thead><tr><th>Date</th><th>Hours</th><th>Reason</th></tr></thead>
        <tbody>{availability.days.map((d) => <tr key={d.date} className="border-b border-border"><td className="px-3 py-1">{day(d.date)}</td><td className="px-3 tabular-nums">{d.hours}</td><td className="px-3">{d.reason}</td></tr>)}</tbody>
      </table>
    </div>
  );
}

function WorkstationDetail({ row }: { row: Row }) {
  const { data, error, loading, reload } = useLoad(() => masters.summary(row.id), `summary:${row.id}:${row.version}`);
  if (loading) return <LoadingState />;
  if (error || !data) return <ErrorState message={error ?? 'No data'} onRetry={reload} />;
  const section = (title: string, empty: string, items: React.ReactNode[]) => (
    <section>
      <h3 className="ctl-label">{title}</h3>
      {items.length ? <ul className="text-sm space-y-0.5">{items}</ul> : <p className="text-sm text-ink-tertiary">{empty}</p>}
    </section>
  );
  return (
    <div className="space-y-4">
      <div className="grid gap-4 md:grid-cols-3">
        {section('Default for operations', 'None', data.defaultFor.map((o) => <li key={o.code}>{o.code} — {o.name}</li>))}
        {section('Routing steps', 'Not used by any routing', data.routings.map((r) => (
          <li key={`${r.routingId}-${r.sequence}`}><Link className="text-brand-600 hover:underline" to={`/ppc/routings/${r.routingId}`}>{r.code} v{r.versionNo}</Link> ({r.status}) · {r.sequence} {r.operationName} · {r.setupMinutes + r.runMinutes} min</li>
        )))}
        {section('Assigned people', 'Nobody assigned', data.people.map((p) => <li key={`${p.code}-${p.name}`}>{p.code} — {p.name}</li>))}
      </div>
      <Note>{data.productionNote}</Note>
      <section><h3 className="ctl-label">Availability, next 14 days</h3><Days availability={data.next14Days} /></section>
    </div>
  );
}

const WEEK = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];

function Calendar() {
  const toast = useToast();
  const { canEdit } = usePermissions();
  const week = useLoad(() => masters.week(), 'week');
  const stations = useLoad(() => masters.list('workstations', { pageSize: 500 }), 'calendar-stations');
  const [days, setDays] = useState<number[]>([]);
  const [busy, setBusy] = useState(false);
  const [station, setStation] = useState('');
  const [from, setFrom] = useState(todayIso());
  const [round, setRound] = useState(0);
  useEffect(() => { if (week.data) setDays(week.data); }, [week.data]);
  const availability = useLoad(() => (station ? masters.availability(+station, from, fromDayNumber(toDayNumber(from) + 30)) : Promise.resolve(null)), `${station}:${from}:${round}`);

  async function saveWeek() {
    setBusy(true);
    try {
      await masters.saveWeek(days);
      toast.show({ variant: 'success', title: 'Working days saved' });
      week.reload();
      setRound((n) => n + 1);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not saved', description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="space-y-6">
      <PageHeader title="Production Calendar" subtitle="Working days, holidays, shutdowns, maintenance and workstation availability. This is not a scheduler." />
      <div className="card space-y-3">
        <h2 className="font-semibold text-ink-primary">Working days</h2>
        {week.loading ? <LoadingState /> : week.error ? <ErrorState message={week.error} onRetry={week.reload} /> : (
          <div className="flex flex-wrap items-center gap-4">
            {WEEK.map((label, i) => (
              <label key={label} className="flex items-center gap-1.5 text-sm">
                <input type="checkbox" checked={days.includes(i)} disabled={!canEdit} onChange={(e) => setDays((d) => (e.target.checked ? [...d, i] : d.filter((x) => x !== i)))} /> {label}
              </label>
            ))}
            {canEdit && <button className="btn-primary" disabled={busy || days.length === 0} onClick={saveWeek}>{busy ? 'Saving…' : 'Save working days'}</button>}
          </div>
        )}
      </div>
      <MasterList config={MASTERS.calendar} embedded onChanged={() => setRound((n) => n + 1)} />
      <div className="card space-y-3">
        <h2 className="font-semibold text-ink-primary">Workstation availability (31 days)</h2>
        <div className="flex flex-wrap gap-3">
          <Field label="Workstation">
            <select className="ctl" value={station} onChange={(e) => setStation(e.target.value)}>
              <option value="">Choose…</option>{(stations.data?.items ?? []).map((s) => <option key={s.id} value={s.id}>{String(s.code)} — {String(s.name)}</option>)}
            </select>
          </Field>
          <Field label="From"><input type="date" className="ctl" value={from} onChange={(e) => e.target.value && setFrom(e.target.value)} /></Field>
        </div>
        {stations.error && <p className="text-danger text-sm">{stations.error}</p>}
        {!station ? <p className="text-sm text-ink-tertiary">Choose a workstation.</p>
          : availability.loading ? <LoadingState />
          : availability.error ? <ErrorState message={availability.error} onRetry={availability.reload} />
          : availability.data && <Days availability={availability.data} />}
      </div>
    </div>
  );
}

export const PpcOperations = () => <MasterList key="operations" config={MASTERS.operations} />;
export const PpcWorkstations = () => <MasterList key="workstations" config={MASTERS.workstations} detailExtra={(row) => <WorkstationDetail row={row} />} />;
export const PpcDepartments = () => <MasterList key="departments" config={MASTERS.departments} />;
export const PpcShifts = () => <MasterList key="shifts" config={MASTERS.shifts} />;
export const PpcOperators = () => <MasterList key="operators" config={MASTERS.operators} />;
export const PpcCalendar = Calendar;
export const PpcBatchSafetyInstructions = () => <MasterList key="batch-safety-instructions" config={MASTERS['batch-safety-instructions']} />;
export const PpcBatchParameters = () => <MasterList key="batch-parameters" config={MASTERS['batch-parameters']} />;
export const PpcBatchProcessSteps = () => <MasterList key="batch-process-steps" config={MASTERS['batch-process-steps']} />;
export const PpcBatchMaterialCategories = () => <MasterList key="batch-material-categories" config={MASTERS['batch-material-categories']} />;
export const PpcDistillationCategories = () => <MasterList key="distillation-categories" config={MASTERS['distillation-categories']} />;
export const PpcDistillationVessels = () => <MasterList key="distillation-vessels" config={MASTERS['distillation-vessels']} />;
