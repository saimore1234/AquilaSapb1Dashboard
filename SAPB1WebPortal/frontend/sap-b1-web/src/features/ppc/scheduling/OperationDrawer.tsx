import { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { X } from 'lucide-react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { errorText } from '../api';
import { useLoad } from '../shared';
import { MachineAdvice } from './MachineAdvice';
import { MrpMachineCheck } from '../mrp/MrpMachineCheck';
import { CalculationSteps } from '../kit/CalculationSteps';
import { hours, local, parse, scheduling, STATE_TONE, when, type BoardStation, type Change } from './api';

type Panel = 'none' | 'machine' | 'recommend' | 'compare' | 'reschedule' | 'duration' | 'history' | 'calculation';

/**
 * Everything about one operation, and its scheduling actions. Each action opens the preview of the change; nothing is saved here.
 */
export function OperationDrawer({ operationRowId, stations, canEdit, round, onChange, onClose, onUnscheduled }: {
  operationRowId: number; stations: BoardStation[]; canEdit: boolean; round: number; onChange: (change: Change) => void; onClose: () => void; onUnscheduled: () => void;
}) {
  const { data, error, loading, reload } = useLoad(() => scheduling.detail(operationRowId), `op-detail:${operationRowId}:${round}`);
  const [panel, setPanel] = useState<Panel>('none');
  const [search, setSearch] = useState('');
  const [start, setStart] = useState('');
  const [minutes, setMinutes] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const op = data?.operation;

  const choices = useMemo(() => {
    const q = search.trim().toLowerCase();
    return stations.filter((s) => !q || `${s.code} ${s.name} ${s.department ?? ''}`.toLowerCase().includes(q));
  }, [stations, search]);

  if (loading && !data) return <Shell onClose={onClose}><LoadingState /></Shell>;
  if (error || !data || !op) return <Shell onClose={onClose}><ErrorState message={error ?? 'Could not load the operation.'} onRetry={reload} /></Shell>;

  const base = { operationRowId: op.operationRowId, version: op.workOrderVersion };
  const keepStart = op.exact ? op.start : null;
  const toggle = (p: Panel) => { setPanel((x) => (x === p ? 'none' : p)); setProblem(null); };
  const fact = (k: string, v: React.ReactNode) => <div><dt className="text-ink-tertiary">{k}</dt><dd className="text-ink-primary font-medium">{v}</dd></div>;

  async function unschedule() {
    if (!op) return;
    const reason = window.prompt(`Take step ${op.sequence} ${op.operationName} off the schedule? Reason:`);
    if (reason === null) return;
    try { await scheduling.unschedule(op.operationRowId, op.workOrderVersion, reason || null); onUnscheduled(); } catch (err) { setProblem(errorText(err)); }
  }

  return (
    <Shell onClose={onClose} title={`${op.workOrderNumber} · step ${op.sequence} ${op.operationName}`}>
      <div className="space-y-4 text-sm" data-drawer-op={op.operationRowId}>
        <div className="flex flex-wrap gap-2 text-xs">
          <span className="rounded bg-surface-tertiary px-2 py-0.5" data-op-status>{op.status}</span>
          {op.priority && <span className="rounded bg-surface-tertiary px-2 py-0.5">Priority {op.priority}</span>}
          <span className="rounded bg-surface-tertiary px-2 py-0.5">{data.executionMode === 'JobCard' ? 'Job cards' : 'Direct'}{data.transferAgainst === 'JobCard' ? ' · material on job cards' : ''}</span>
        </div>
        <dl className="grid grid-cols-2 gap-x-4 gap-y-2 text-xs">
          {fact('Work order', <Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${op.workOrderId}`}>{op.workOrderNumber}</Link>)}
          {fact('Item', `${op.itemCode}${op.itemName ? ` · ${op.itemName}` : ''}`)}
          {fact('BOM', data.bomCode || '—')}
          {fact('Operation', `${op.sequence} ${op.operationName}`)}
          {fact('Required quantity', data.requiredQty)}
          {fact('Completed / pending', `${data.completedQty} / ${data.pendingQty}`)}
          {fact('Workstation', <span data-detail="workstation">{op.workstation}</span>)}
          {fact('Department', op.department ?? '—')}
          {fact('Planned start', <span data-detail="start">{when(op.start)}{op.exact ? '' : ' (day plan)'}</span>)}
          {fact('Planned end', <span data-detail="end">{when(op.end)}</span>)}
          {fact('Planned duration', <span data-detail="minutes">{hours(op.minutes)}</span>)}
          {fact('Routing time on this machine', hours(op.standardMinutes))}
          {fact('Actual start / end', `${when(data.actualStart)} / ${when(data.actualEnd)}`)}
          {fact('Actual duration', data.actualMinutes !== null ? hours(data.actualMinutes) : '—')}
          {fact('Operator', data.operator ?? '—')}
          {fact('Progress', `${op.progress}%`)}
          {fact('Previous step', data.previous ? `${data.previous.sequence} ${data.previous.operationName} · ends ${when(data.previous.end)}` : 'First step')}
          {fact('Next step', data.next ? `${data.next.sequence} ${data.next.operationName} · starts ${when(data.next.start)}` : 'Last step')}
        </dl>

        {data.availability && (
          <div className="rounded-lg border border-border p-2 text-xs" data-section="op-availability">
            <div className="flex items-center justify-between"><b>{data.availability.name}</b><span className={`rounded px-2 py-0.5 ${STATE_TONE[data.availability.state] ?? ''}`}>{data.availability.state}</span></div>
            <div className="mt-1 text-ink-secondary">{data.availability.capacityHours} h shift · {data.availability.scheduledHours} h scheduled · {data.availability.availableHours} h free · {data.availability.utilization}% used</div>
          </div>
        )}

        <section data-section="op-material">
          <h3 className="font-semibold text-ink-primary">Material readiness: <span data-material-state>{data.material.state}</span></h3>
          <p className="text-xs text-ink-tertiary">{data.material.note}</p>
          {data.material.lines.length > 0 && (
            <div className="sheet-wrap mt-1">
              <table className="sheet text-xs">
                <thead><tr><th>Item</th><th className="num">Required</th><th className="num">Available</th><th className="num">Reserved</th><th className="num">Transferred</th><th className="num">Consumed</th><th className="num">Pending</th><th className="num">Shortage</th></tr></thead>
                <tbody>{data.material.lines.map((l) => <tr key={l.itemCode}><td>{l.itemCode}</td><td className="num">{l.required}</td><td className="num">{l.available}</td><td className="num">{l.reserved}</td><td className="num">{l.transferred}</td><td className="num">{l.consumed}</td><td className="num">{l.pending}</td><td className={`num ${l.shortage > 0 ? 'text-danger font-semibold' : ''}`}>{l.shortage}</td></tr>)}</tbody>
              </table>
            </div>
          )}
        </section>

        <section data-section="op-mrp-recommendation">
          <h3 className="font-semibold text-ink-primary">MRP machine recommendation</h3>
          <MrpMachineCheck workOrderId={op.workOrderId} operationRowId={op.operationRowId} canEdit={canEdit && op.editable} refreshKey={`${round}:${op.workstationId}:${op.start ?? ''}`}
            onUse={(c) => c.mrpWorkstationId && onChange({ ...base, workstationId: c.mrpWorkstationId, start: keepStart, mode: keepStart ? 'exact' : 'next' })} />
        </section>

        <div className="flex flex-wrap gap-2" role="group" aria-label="Operation actions">
          {canEdit && op.editable && <button type="button" className="btn-secondary !py-1 text-xs" onClick={() => toggle('machine')}>Change Workstation</button>}
          <button type="button" className="btn-secondary !py-1 text-xs" onClick={() => toggle('recommend')}>Recommend Machine</button>
          <button type="button" className="btn-secondary !py-1 text-xs" onClick={() => toggle('compare')}>Compare Machines</button>
          {canEdit && op.editable && <button type="button" className="btn-secondary !py-1 text-xs" onClick={() => { toggle('reschedule'); setStart(op.start ? local(parse(op.start)).slice(0, 16) : ''); }}>Reschedule</button>}
          {canEdit && op.editable && <button type="button" className="btn-secondary !py-1 text-xs" onClick={() => { toggle('duration'); setMinutes(String(Math.round(op.minutes))); }}>Change Duration</button>}
          <Link className="btn-secondary !py-1 text-xs" to={`/ppc/work-orders/${op.workOrderId}`}>Open Work Order</Link>
          {op.jobCardId && <Link className="btn-secondary !py-1 text-xs" to={`/ppc/job-cards/${op.jobCardId}`}>Open Job Card</Link>}
          <button type="button" className="btn-secondary !py-1 text-xs" onClick={() => toggle('history')}>View History</button>
          <button type="button" className="btn-secondary !py-1 text-xs" onClick={() => toggle('calculation')}>Calculation Details</button>
          {canEdit && op.editable && op.start && <button type="button" className="btn-ghost !py-1 text-xs text-danger" onClick={() => void unschedule()}>Unschedule</button>}
        </div>
        {!op.editable && <p className="text-xs text-ink-tertiary">This operation is {op.status.toLowerCase()} or its work order is closed; it is not moved.</p>}
        {problem && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{problem}</div>}

        {panel === 'machine' && (
          <section className="space-y-2" data-section="machine-selector">
            <input className="ctl w-full" placeholder="Search machines…" aria-label="Search machines" value={search} onChange={(e) => setSearch(e.target.value)} autoFocus />
            <ul className="max-h-64 overflow-y-auto divide-y divide-border rounded-lg border border-border" role="listbox" aria-label="Machines">
              {choices.map((s) => {
                const ok = op.compatibleStationIds.includes(s.id);
                return (
                  <li key={s.id}>
                    <button type="button" role="option" aria-selected={s.id === op.workstationId} disabled={s.id === op.workstationId}
                      className="w-full text-left px-3 py-2 text-xs hover:bg-surface-secondary disabled:opacity-60 flex items-center justify-between gap-2"
                      onClick={() => onChange({ ...base, workstationId: s.id, start: keepStart, mode: keepStart ? 'exact' : 'next' })}>
                      <span><b>{s.name}</b> <span className="text-ink-tertiary">{s.code}{s.department ? ` · ${s.department}` : ''}</span>{!ok && <span className="ml-1 text-danger">not configured for this operation</span>}</span>
                      <span className={`rounded px-1.5 py-0.5 ${STATE_TONE[s.availability.state] ?? ''}`}>{s.availability.state} · {s.availability.utilization}%</span>
                    </button>
                  </li>
                );
              })}
            </ul>
          </section>
        )}
        {(panel === 'recommend' || panel === 'compare') && (
          <MachineAdvice operationRowId={op.operationRowId} mode={panel} canEdit={canEdit && op.editable} onClose={() => setPanel('none')}
            onAccept={(o) => onChange({ ...base, workstationId: o.workstationId, start: o.start, mode: 'exact' })} />
        )}
        {panel === 'reschedule' && (
          <form className="flex items-end gap-2" onSubmit={(e) => { e.preventDefault(); if (start) onChange({ ...base, start: `${start}:00`, mode: 'exact' }); }}>
            <label className="text-xs text-ink-tertiary">New start<input type="datetime-local" step={900} className="ctl block" aria-label="New start" value={start} onChange={(e) => setStart(e.target.value)} /></label>
            <button className="btn-primary !py-1 text-xs" disabled={!start}>Preview</button>
          </form>
        )}
        {panel === 'duration' && (
          <form className="flex items-end gap-2" onSubmit={(e) => { e.preventDefault(); const m = Number(minutes); if (m >= 15) onChange({ ...base, start: keepStart, minutes: m, mode: keepStart ? 'exact' : 'next' }); }}>
            <label className="text-xs text-ink-tertiary">Duration (minutes)<input type="number" min={15} step={15} className="ctl block w-32" aria-label="Duration in minutes" value={minutes} onChange={(e) => setMinutes(e.target.value)} /></label>
            <button className="btn-primary !py-1 text-xs" disabled={Number(minutes) < 15}>Preview</button>
          </form>
        )}
        {panel === 'calculation' && (
          <section data-section="op-calculation">
            <h3 className="font-semibold text-ink-primary mb-1">Calculation details</h3>
            <CalculationSteps name="operation" steps={data.calculation} />
          </section>
        )}
        {panel === 'history' && (
          <section data-section="op-history">
            <h3 className="font-semibold text-ink-primary mb-1">Schedule history</h3>
            {data.history.length === 0 ? <p className="text-xs text-ink-tertiary">No schedule changes yet.</p> : (
              <div className="sheet-wrap">
                <table className="sheet text-xs">
                  <thead><tr><th>Rev</th><th>Action</th><th>Workstation</th><th>From</th><th>To</th><th className="num">Minutes</th><th>Job card</th><th>By</th><th>Reason</th></tr></thead>
                  <tbody>{data.history.map((h) => (
                    <tr key={h.id} data-history-action={h.action}>
                      <td>{h.revisionNo ?? '—'}</td><td>{h.action}</td>
                      <td>{h.fromWorkstation && h.fromWorkstation !== h.toWorkstation ? `${h.fromWorkstation} → ${h.toWorkstation}` : h.toWorkstation ?? '—'}</td>
                      <td>{when(h.fromStart)}–{when(h.fromEnd).slice(-5)}</td><td>{when(h.toStart)}–{when(h.toEnd).slice(-5)}</td>
                      <td className="num">{h.fromMinutes ?? '—'} → {h.toMinutes ?? '—'}</td><td>{h.jobCardNumber ?? '—'}</td>
                      <td>{h.changedBy}<div className="text-ink-tertiary">{when(h.changedAt)}</div></td><td>{h.reason ?? ''}</td>
                    </tr>
                  ))}</tbody>
                </table>
              </div>
            )}
          </section>
        )}
      </div>
    </Shell>
  );
}

function Shell({ children, onClose, title = 'Operation' }: { children: React.ReactNode; onClose: () => void; title?: string }) {
  return (
    <aside role="dialog" aria-label="Operation details" className="fixed right-0 top-0 bottom-0 z-40 w-full max-w-xl overflow-y-auto pb-16 border-l border-border bg-surface shadow-2xl">
      <header className="sticky top-0 z-10 flex items-center justify-between gap-2 border-b border-border bg-surface px-4 py-3">
        <h2 className="font-semibold text-ink-primary truncate">{title}</h2>
        <button type="button" className="btn-ghost !p-1.5" aria-label="Close details" onClick={onClose}><X className="h-4 w-4" /></button>
      </header>
      <div className="p-4">{children}</div>
    </aside>
  );
}
