import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { LoadingState } from '../../../components/StateViews';
import { usePermissions } from '../../../permissions/usePermissions';
import { Note, PageHeader, qty, useLoad } from '../shared';
import { execution, type Step, type WorkOrder } from '../execution/api';
import { JobCardTable, ReportDialog } from '../execution/parts';
import WorkOrderPicker from '../execution/picker';
import { insight } from '../insight/api';

const TONE: Record<string, string> = { Ready: 'badge-success', Waiting: 'badge-warning', Done: 'badge-neutral', Blocked: 'badge-danger' };

/** Production entry for one work order: which operations can take production now, and the form to report it. Job card orders report on their cards. */
export default function PpcProductionEntry() {
  const { canCreate, canEdit } = usePermissions();
  const [picked, setPicked] = useState<WorkOrder | null>(null);
  const [order, setOrder] = useState<WorkOrder | null>(null);
  const [round, setRound] = useState(0);
  const [reporting, setReporting] = useState<{ step: Step | null } | null>(null);
  useEffect(() => { setOrder(picked); }, [picked]);
  const readiness = useLoad(() => (order ? insight.readiness(order.id) : Promise.resolve(null)), `entry-readiness:${order?.id}:${order?.version}:${round}`);
  const refresh = async () => { if (order) setOrder(await execution.order(order.id)); setRound((r) => r + 1); };
  const direct = order?.executionMode === 'Direct';

  return (
    <div className="space-y-4">
      <PageHeader title="Production Entry" subtitle="Report good and rejected quantity. A step takes only what the step before has handed over; nothing is over-produced." />
      <div className="card"><WorkOrderPicker onPick={setPicked} statuses={['Released', 'InProgress']} refreshKey={round} /></div>
      {order && (
        <div className="card space-y-3" data-section="entry">
          <div className="flex flex-wrap items-center gap-3 text-sm">
            <b>{order.number}</b><span>{order.itemCode}</span><span>Planned {qty.format(order.quantity)}</span><span>Good {qty.format(order.completedQty)}</span><span>Rejected {qty.format(order.rejectedQty)}</span><span>Remaining {qty.format(order.remainingQty)}</span>
            <Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${order.id}`}>Open work order</Link>
          </div>
          {readiness.loading ? <LoadingState /> : (
            <table className="sheet" data-table="entry-operations">
              <thead><tr><th>Step</th><th>Operation</th><th>State</th><th>Handed over</th><th>Pending</th><th>Why not</th><th /></tr></thead>
              <tbody>
                {(readiness.data ?? []).length === 0 && <tr><td colSpan={7} className="px-3 py-3 text-sm text-ink-tertiary">This work order has no operations. Report the whole quantity.</td></tr>}
                {(readiness.data ?? []).map((r) => {
                  const step = order.operations.find((o) => o.id === r.operationRowId)!;
                  return (
                    <tr key={r.operationRowId} className="border-b border-border" data-step={r.sequence}>
                      <td className="px-3 py-1.5">{r.sequence}</td><td className="px-3">{r.operationName}</td><td className="px-3"><span className={TONE[r.state] ?? 'badge-neutral'}>{r.state}</span></td>
                      <td className="px-3 tabular-nums">{qty.format(r.availableQty)}</td><td className="px-3 tabular-nums">{qty.format(r.pendingQty)}</td><td className="px-3 text-xs">{r.reason ?? '—'}</td>
                      <td className="px-3">{direct && canCreate && r.state === 'Ready' && <button className="btn-primary btn-compact" onClick={() => setReporting({ step })}>Report production</button>}</td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          )}
          {direct && (readiness.data ?? []).length === 0 && canCreate && <button className="btn-primary" onClick={() => setReporting({ step: null })}>Report production</button>}
          {!direct && (order.jobCards.length === 0 ? <Note>This work order reports on job cards, and it has none yet. Generate or create them on the work order.</Note> : <JobCardTable cards={order.jobCards} canEdit={canEdit} canCreate={canCreate} onChanged={() => void refresh()} />)}
        </div>
      )}
      {order && reporting && (
        <ReportDialog title={reporting.step ? `Report ${reporting.step.sequence} ${reporting.step.operationName}` : `Report ${order.number}`} available={reporting.step ? reporting.step.pendingQty : order.remainingQty} operator={null}
          onClose={() => { setReporting(null); void refresh(); }} submit={(body) => execution.reportOrder(order.id, { ...body, operationRowId: reporting.step?.id ?? null })} />
      )}
    </div>
  );
}
