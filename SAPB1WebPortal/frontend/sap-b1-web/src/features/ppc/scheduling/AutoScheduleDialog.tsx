import { useMemo, useState } from 'react';
import { Loader2 } from 'lucide-react';
import { errorText } from '../api';
import { label } from './ScheduleDialog';
import { hours, local, scheduling, when, type AutoPlan, type AutoRequest, type Board, type Strategy } from './api';

const STRATEGIES: { value: Strategy; label: string; hint: string }[] = [
  { value: 'Forward', label: 'Forward scheduling', hint: 'Each step as early as possible on its own machine.' },
  { value: 'Backward', label: 'Backward scheduling', hint: 'Finish by the due date, as late as possible.' },
  { value: 'EarliestAvailable', label: 'Earliest available machine', hint: 'The compatible machine that can start first.' },
  { value: 'HighestCapacity', label: 'Highest available capacity', hint: 'The compatible machine with the most free hours.' },
  { value: 'LowestCost', label: 'Lowest estimated cost', hint: 'The cheapest machine per hour (where costs are configured).' },
  { value: 'EarliestCompletion', label: 'Earliest completion', hint: 'The compatible machine that finishes first.' },
  { value: 'Manual', label: 'Manual assignment', hint: 'Keep every machine; only times are proposed.' }
];

/** Automatic scheduling: choose what to schedule and how, review the proposal with its conflicts, then confirm. Nothing is saved before. */
export function AutoScheduleDialog({ board, canEdit, onClose, onSaved }: { board: Board; canEdit: boolean; onClose: () => void; onSaved: (text: string) => void }) {
  // every open work order, not only those with operations in the period on screen
  const orders = useMemo(() => board.orders.map((o) => ({ id: o.id, number: o.number, item: o.itemCode, priority: o.priority, due: o.dueDate }))
    .sort((a, b) => a.number.localeCompare(b.number)), [board]);
  const [picked, setPicked] = useState<number[]>([]);
  const [strategy, setStrategy] = useState<Strategy>('Forward');
  const [department, setDepartment] = useState('');
  const [priority, setPriority] = useState('');
  const [plan, setPlan] = useState('');
  const [onlyUnscheduled, setOnlyUnscheduled] = useState(false);
  const [from, setFrom] = useState(() => local(new Date(Date.now() + 15 * 60_000)).slice(0, 16));
  const [reason, setReason] = useState('');
  const [result, setResult] = useState<AutoPlan | null>(null);
  const [request, setRequest] = useState<AutoRequest | null>(null);
  const [busy, setBusy] = useState<'preview' | 'save' | null>(null);
  const [problem, setProblem] = useState<string | null>(null);

  async function preview() {
    const planId = plan.trim() ? Number(plan.replace(/\D/g, '')) : null;
    const req: AutoRequest = {
      strategy, workOrderIds: picked.length ? picked : undefined, departmentId: department ? Number(department) : null, priority: priority || null, planId: planId || null,
      from: from ? `${from}:00` : null, includeScheduled: !onlyUnscheduled
    };
    setBusy('preview');
    setProblem(null);
    try { setResult(await scheduling.autoPreview(req)); setRequest(req); } catch (err) { setProblem(errorText(err)); } finally { setBusy(null); }
  }

  async function confirm() {
    if (!result || !request) return;
    setBusy('save');
    setProblem(null);
    try {
      const saved = await scheduling.autoConfirm(request, result, reason.trim() || null);
      onSaved(`${saved.saved} operation(s) scheduled${saved.skipped ? `, ${saved.skipped} could not be placed` : ''}.`);
    } catch (err) { setProblem(errorText(err)); } finally { setBusy(null); }
  }

  const planned = result?.rows.filter((r) => r.state === 'Planned') ?? [];
  return (
    <div role="dialog" aria-modal="true" aria-label="Auto schedule" className="fixed inset-0 z-50 flex items-start justify-center overflow-y-auto bg-black/40 p-4" onClick={onClose}>
      <div className="card w-full max-w-6xl space-y-4 my-6" onClick={(e) => e.stopPropagation()}>
        <header className="flex items-center justify-between">
          <div><h2 className="font-semibold text-ink-primary">Auto Schedule</h2><p className="text-xs text-ink-tertiary">Proposes machines and times from real capacity. Running and completed operations are never moved. Nothing is saved until you confirm.</p></div>
          <button type="button" className="btn-ghost" onClick={onClose}>Close</button>
        </header>
        <div className="grid gap-3 md:grid-cols-4 text-xs">
          <label className="text-ink-tertiary">Strategy
            <select className="ctl w-full block" aria-label="Scheduling strategy" value={strategy} onChange={(e) => setStrategy(e.target.value as Strategy)}>
              {STRATEGIES.map((s) => <option key={s.value} value={s.value}>{s.label}</option>)}
            </select>
            <span className="block mt-1">{STRATEGIES.find((s) => s.value === strategy)?.hint}</span>
          </label>
          <label className="text-ink-tertiary">Scheduling from<input type="datetime-local" step={900} className="ctl w-full block" aria-label="Scheduling date" value={from} onChange={(e) => setFrom(e.target.value)} /></label>
          <label className="text-ink-tertiary">Department
            <select className="ctl w-full block" aria-label="Department" value={department} onChange={(e) => setDepartment(e.target.value)}>
              <option value="">All departments</option>{board.departments.map((d) => <option key={d.code} value={d.code}>{d.name}</option>)}
            </select>
          </label>
          <label className="text-ink-tertiary">Priority
            <select className="ctl w-full block" aria-label="Priority" value={priority} onChange={(e) => setPriority(e.target.value)}>
              <option value="">All priorities</option>{['Urgent', 'High', 'Normal', 'Low'].map((p) => <option key={p}>{p}</option>)}
            </select>
          </label>
          <label className="text-ink-tertiary">Production plan (PP number, optional)<input className="ctl w-full block" aria-label="Production plan" value={plan} onChange={(e) => setPlan(e.target.value)} placeholder="PP-000012" /></label>
          <label className="flex items-center gap-2 text-ink-secondary md:col-span-3 pt-4"><input type="checkbox" checked={onlyUnscheduled} onChange={(e) => setOnlyUnscheduled(e.target.checked)} /> Only operations without an exact schedule</label>
        </div>
        <fieldset className="text-xs">
          <legend className="text-ink-tertiary mb-1">Work orders ({picked.length ? `${picked.length} selected` : 'all open'})</legend>
          <div className="flex flex-wrap gap-1 max-h-28 overflow-y-auto">
            {orders.map((o) => (
              <label key={o.id} className={`cursor-pointer rounded border px-2 py-1 ${picked.includes(o.id) ? 'border-brand-500 bg-brand-50 dark:bg-brand-900/30' : 'border-border'}`}>
                <input type="checkbox" className="sr-only" aria-label={`Schedule ${o.number}`} checked={picked.includes(o.id)} onChange={(e) => setPicked((p) => (e.target.checked ? [...p, o.id] : p.filter((x) => x !== o.id)))} />
                {o.number} · {o.item}{o.priority && o.priority !== 'Normal' ? ` · ${o.priority}` : ''}
              </label>
            ))}
          </div>
        </fieldset>
        <div className="flex justify-end"><button type="button" className="btn-primary inline-flex items-center gap-1" disabled={busy !== null} onClick={() => void preview()}>{busy === 'preview' && <Loader2 className="h-4 w-4 animate-spin" />}Preview schedule</button></div>
        {problem && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{problem}</div>}

        {result && (
          <section className="space-y-3" data-section="auto-proposal">
            <div className="grid gap-2 md:grid-cols-4 text-xs">
              <div className="panel p-2"><div className="text-ink-tertiary">Operations to schedule</div><b className="text-lg" data-auto="planned">{planned.length}</b></div>
              <div className="panel p-2"><div className="text-ink-tertiary">Kept (running, completed, not selected)</div><b className="text-lg">{result.rows.filter((r) => r.state === 'Kept').length}</b></div>
              <div className="panel p-2"><div className="text-ink-tertiary">Unscheduled</div><b className="text-lg text-danger">{result.unscheduled.length}</b></div>
              <div className="panel p-2"><div className="text-ink-tertiary">Expected completion</div><b>{when((result.orders.map((o) => o.completion).filter(Boolean) as string[]).sort().pop() ?? null)}</b></div>
            </div>
            {result.conflicts.length > 0 && (
              <ul className="rounded-lg bg-amber-50 dark:bg-amber-900/20 p-3 text-xs space-y-1" data-section="auto-conflicts">
                {result.conflicts.map((c, i) => <li key={i} className={c.severity === 'error' ? 'text-danger' : ''}><b>{label(c.code)}:</b> {c.message}</li>)}
              </ul>
            )}
            <div className="sheet-wrap max-h-[45vh]">
              <table className="sheet text-xs" data-table="auto-rows">
                <thead><tr><th>Work order</th><th>Operation</th><th>Machine</th><th>Proposed start</th><th>Proposed end</th><th className="num">Duration</th><th className="num">Utilization</th><th>Material</th><th>Dependency</th><th>State</th><th>Notes</th></tr></thead>
                <tbody>
                  {result.rows.map((r) => (
                    <tr key={r.operationRowId} data-auto-row={`${r.workOrderNumber}-${r.sequence}`} className={r.state === 'Unplaced' ? 'text-danger' : r.state === 'Kept' ? 'text-ink-tertiary' : ''}>
                      <td>{r.workOrderNumber}</td><td>{r.sequence} {r.operationName}</td>
                      <td>{r.workstation ?? '—'}{r.workstationId && r.workstationId !== r.currentWorkstationId ? <span className="text-ink-tertiary"> (was {r.currentWorkstation})</span> : null}</td>
                      <td>{when(r.start)}</td><td>{when(r.end)}</td><td className="num">{hours(r.minutes)}</td><td className="num">{r.utilization !== null ? `${r.utilization}%` : '—'}</td>
                      <td className={r.material === 'Shortage' ? 'text-danger font-semibold' : ''}>{r.material || '—'}</td><td>{r.dependency}</td><td>{r.state}</td><td>{r.notes.join(' ')}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <div className="text-xs text-ink-secondary">{result.orders.map((o) => <span key={o.workOrderId} className="mr-3">{o.number}: completes {when(o.completion)} · <b className={o.deliveryRisk === 'misses' ? 'text-danger' : ''}>{o.deliveryRisk}</b></span>)}</div>
            <div className="flex items-end justify-between gap-2">
              <label className="text-xs text-ink-tertiary flex-1">Reason<input className="ctl w-full block" aria-label="Reason for automatic scheduling" value={reason} maxLength={300} onChange={(e) => setReason(e.target.value)} /></label>
              <button type="button" className="btn-primary inline-flex items-center gap-1" disabled={!canEdit || planned.length === 0 || busy !== null} onClick={() => void confirm()}>
                {busy === 'save' && <Loader2 className="h-4 w-4 animate-spin" />}Confirm schedule ({planned.length})
              </button>
            </div>
          </section>
        )}
      </div>
    </div>
  );
}
