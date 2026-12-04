import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { day, qty } from '../shared';
import { StatusBadge } from '../kit/status';
import type { BomUsage } from '../execution/api';

const tile = (label: string, value: number, key: string, hint?: string) => (
  <div className="panel p-3" title={hint}>
    <div className="ctl-label">{label}</div>
    <div className="text-lg font-semibold tabular-nums" data-total={key}>{qty.format(value)}</div>
  </div>
);

/** The quantity strip of a BOM: planned through work orders, completed, rejected and still open (cancelled work orders left out). */
export function BomQuantityStrip({ usage }: { usage: BomUsage }) {
  return (
    <div className="grid grid-cols-2 sm:grid-cols-5 gap-2" data-section="bom-quantities">
      {tile('Planned on work orders', usage.plannedQty, 'planned', 'Sum of every work order made from this BOM that is not cancelled')}
      {tile('Completed', usage.completedQty, 'completed', 'Good units reported on those work orders')}
      {tile('Rejected', usage.rejectedQty, 'rejected')}
      {tile('Still open', usage.openQty, 'open', 'Planned and not yet produced, on work orders that are not completed, closed or cancelled')}
      <div className="panel p-3"><div className="ctl-label">Work orders</div><div className="text-lg font-semibold tabular-nums" data-total="count">{usage.workOrderCount}</div>
        {usage.cancelledCount > 0 && <div className="text-[11px] text-ink-tertiary">+ {usage.cancelledCount} cancelled</div>}</div>
    </div>
  );
}

/** The Work Orders tab of a BOM: the demand they are planned against with what is left, and every linked work order (each opens its page). */
export function BomWorkOrders({ usage, loading, error, onRetry }: { usage: BomUsage | null; loading: boolean; error: string | null; onRetry: () => void }) {
  if (error) return <div className="card"><ErrorState message={error} onRetry={onRetry} /></div>;
  if (loading || !usage) return <div className="card"><LoadingState /></div>;
  return (
    <div className="space-y-3" data-section="bom-work-orders">
      <div className="card p-0 overflow-x-auto">
        <h2 className="ctl-label px-4 pt-3">Demand and remaining quantity</h2>
        {usage.demand.length === 0 ? <p className="px-4 pb-4 text-sm text-ink-tertiary">No work order has been made from this BOM yet.</p> : (
          <table className="sheet" data-table="bom-demand">
            <thead><tr><th>Planned against</th><th>Reference</th><th>Demand</th><th>On these work orders</th><th>Planned elsewhere</th><th>Left to plan</th><th>Note</th></tr></thead>
            <tbody>
              {usage.demand.map((d) => (
                <tr key={`${d.kind}-${d.reference}`} className="border-b border-border" data-demand={d.reference}>
                  <td className="px-3 py-1.5">{d.kind}</td>
                  <td className="px-3">{d.link ? <Link className="text-brand-600 hover:underline" to={d.link}>{d.reference}</Link> : d.reference}</td>
                  <td className="px-3 tabular-nums">{d.demand == null ? 'No limit' : qty.format(d.demand)}</td>
                  <td className="px-3 tabular-nums">{qty.format(d.onWorkOrders)}</td>
                  <td className="px-3 tabular-nums">{qty.format(d.plannedElsewhere)}</td>
                  <td className="px-3 tabular-nums font-semibold" data-cell="remaining">{d.remaining == null ? '—' : qty.format(d.remaining)}</td>
                  <td className="px-3 text-xs text-ink-secondary">{d.note ?? ''}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
      <div className="card p-0 overflow-x-auto">
        <h2 className="ctl-label px-4 pt-3">Linked work orders ({usage.workOrders.length})</h2>
        {usage.workOrders.length === 0 ? <p className="px-4 pb-4 text-sm text-ink-tertiary">None yet. Use Create → Work Order.</p> : (
          <table className="sheet" data-table="bom-work-orders">
            <thead><tr><th>Work order</th><th>Status</th><th>BOM version</th><th>Quantity</th><th>Completed</th><th>Rejected</th><th>Remaining</th><th>Sales order</th><th>Plan / MRP</th><th>Planned start</th><th>Due</th></tr></thead>
            <tbody>
              {usage.workOrders.map((w) => (
                <tr key={w.id} className="border-b border-border" data-work-order={w.number}>
                  <td className="px-3 py-1.5"><Link className="text-brand-600 hover:underline font-medium" to={`/ppc/work-orders/${w.id}`}>{w.number}</Link></td>
                  <td className="px-3"><StatusBadge status={w.status} /></td>
                  <td className="px-3">{w.bomVersion ? `v${w.bomVersion}` : '—'}</td>
                  <td className="px-3 tabular-nums">{qty.format(w.quantity)}</td>
                  <td className="px-3 tabular-nums">{qty.format(w.completedQty)}</td>
                  <td className="px-3 tabular-nums">{qty.format(w.rejectedQty)}</td>
                  <td className="px-3 tabular-nums">{qty.format(w.remainingQty)}</td>
                  <td className="px-3">{w.salesOrderNum ? <Link className="text-brand-600 hover:underline" to={`/ppc/sales-order/${w.salesOrderNum}`}>SO {w.salesOrderNum}{w.soLineNum != null ? ` line ${w.soLineNum + 1}` : ''}</Link> : '—'}</td>
                  <td className="px-3">{w.mrpId ? <Link className="text-brand-600 hover:underline" to={`/ppc/mrp-runs/${w.mrpId}`}>{w.mrpNumber}</Link> : w.planId ? <Link className="text-brand-600 hover:underline" to={`/ppc/plans/${w.planId}`}>{w.planNumber}</Link> : '—'}</td>
                  <td className="px-3">{day(w.plannedStart)}</td>
                  <td className="px-3">{day(w.dueDate)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </div>
  );
}
