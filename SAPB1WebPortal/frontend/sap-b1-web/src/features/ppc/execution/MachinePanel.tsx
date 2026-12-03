import { useState } from 'react';
import { Cpu } from 'lucide-react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { day, qty } from '../shared';
import { execution, type WorkOrder } from './api';
import { MrpMachineCheck } from '../mrp/MrpMachineCheck';

/** Ranked machines per operation with the reasons. Showing a recommendation reserves nothing; "Use" changes the machine, with a reason. */
export function MachinePanel({ order, canEdit, onChanged }: { order: WorkOrder; canEdit: boolean; onChanged: () => void }) {
  const toast = useToast();
  const [open, setOpen] = useState(false);
  const [data, setData] = useState<Awaited<ReturnType<typeof execution.machines>> | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function load() {
    setOpen(true);
    setError(null);
    try { setData(await execution.machines(order.id)); } catch (err) { setError(errorText(err)); }
  }
  async function use(operationRowId: number, workstationId: number, name: string) {
    const reason = window.prompt(`Put this operation on ${name}. Reason?`);
    if (!reason?.trim()) return;
    setBusy(true);
    try {
      await execution.assignMachine(order.id, operationRowId, { workstationId, reason: reason.trim(), version: order.version });
      toast.show({ variant: 'success', title: `Moved to ${name}` });
      onChanged();
      setData(null);
      setOpen(false);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not moved', description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }

  if (order.operations.length === 0) return null;
  return (
    <div className="card p-0 overflow-hidden" data-section="machines">
      <div className="flex flex-wrap items-center justify-between gap-2 px-4 py-3">
        <h2 className="font-semibold text-ink-primary flex items-center gap-2"><Cpu className="h-4 w-4" /> Machine recommendation</h2>
        <button className="btn-secondary" onClick={load}>{open ? 'Refresh' : 'Recommend machines'}</button>
      </div>
      {order.mrpId != null && (
        <div className="px-4 pb-3 border-b border-border">
          <MrpMachineCheck workOrderId={order.id} canEdit={canEdit} busy={busy} refreshKey={order.version}
            onUse={(c) => c.mrpWorkstationId && void use(c.operationRowId, c.mrpWorkstationId, c.mrpWorkstation ?? 'the MRP machine')} />
        </div>
      )}
      {open && (error ? <ErrorState message={error} onRetry={load} /> : !data ? <LoadingState /> : (
        <div className="px-4 pb-4 space-y-3">
          <p className="text-xs text-ink-tertiary">{data.note} Machines that fit come from the masters only (the operation's workstation, its default, the same workstation type).</p>
          {data.operations.map((op) => (
            <div key={op.operationRowId} className="space-y-1" data-machine-op={op.sequence}>
              <div className="text-sm"><b>Step {op.sequence} {op.operationName}</b> · {qty.format(op.minutes)} min · now on {op.currentWorkstation}{op.recommended && <> · recommended <b data-recommended>{op.recommended}</b></>}</div>
              {op.warnings.map((w) => <p key={w} className="text-sm text-warning">{w}</p>)}
              {op.candidates.length > 0 && (
                <table className="sheet"><thead><tr><th>Rank</th><th>Machine</th><th>Score</th><th>Booked</th><th>Start</th><th>Finish</th><th>Due date</th><th>Cost</th><th>Why</th>{canEdit && <th />}</tr></thead>
                  <tbody>{op.candidates.map((c) => (
                    <tr key={c.workstationId} className="border-b border-border align-top" data-candidate={c.name}>
                      <td className="px-3 py-1.5">{c.rank}</td><td className="px-3">{c.code} {c.name}</td><td className="px-3 tabular-nums">{c.score ?? '—'}</td><td className="px-3 tabular-nums">{c.utilization}%</td>
                      <td className="px-3">{day(c.start)}</td><td className="px-3">{day(c.end)}</td><td className="px-3">{c.deliveryRisk}</td><td className="px-3 tabular-nums">{c.costEstimate ?? '—'}</td>
                      <td className="px-3 text-xs"><ul className="list-disc pl-4">{c.explanation.map((e) => <li key={e}>{e}</li>)}</ul></td>
                      {canEdit && <td className="px-3">{c.workstationId !== op.currentWorkstationId && <button className="btn-ghost !py-1" disabled={busy} onClick={() => use(op.operationRowId, c.workstationId, c.name)}>Use</button>}</td>}
                    </tr>
                  ))}</tbody></table>
              )}
              {op.excluded.length > 0 && <p className="text-xs text-ink-tertiary">Not usable: {op.excluded.map((x) => `${x.name} (${x.reason})`).join('; ')}</p>}
            </div>
          ))}
        </div>
      ))}
    </div>
  );
}
