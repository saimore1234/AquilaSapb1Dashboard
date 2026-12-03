import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useLoad } from '../shared';
import { StatusBadge } from '../kit/status';
import { recommendations, type RecWorkOrderCheck } from './recommendations';

const when = (iso: string | null) => (iso ? `${iso.slice(8, 10)}-${iso.slice(5, 7)} ${iso.slice(11, 16)}` : '—');

/**
 * The machine chosen in the MRP preview for each operation of a work order, checked again now (compatibility, maintenance, batch size, free capacity).
 * "Use this machine" is the planner's normal machine assignment; the recommendation itself never moves or reserves anything.
 */
export function MrpMachineCheck({ workOrderId, operationRowId, canEdit, busy, onUse, refreshKey }: {
  workOrderId: number; operationRowId?: number; canEdit: boolean; busy?: boolean; refreshKey?: string | number;
  onUse?: (check: RecWorkOrderCheck) => void;
}) {
  const { data, error, loading, reload } = useLoad(() => recommendations.workOrderCheck(workOrderId), `mrp-check:${workOrderId}:${refreshKey ?? ''}`);
  if (loading && !data) return <LoadingState label="Checking the MRP machine choice…" />;
  if (error || !data) return <ErrorState message={error ?? 'Not loaded.'} onRetry={reload} />;
  if (!data.mrpId) return null;   // not made from an MRP
  const ops = data.operations.filter((o) => operationRowId == null || o.operationRowId === operationRowId);
  return (
    <div className="space-y-2" data-section="mrp-machine-check">
      <div className="text-xs text-ink-tertiary">
        From the MRP preview{data.recommendationId ? <> · <Link className="text-brand-600 hover:underline" to={`/ppc/mrp-runs/${data.mrpId}/machine-recommendations`}>open the recommendations</Link></> : ' · no recommendation was calculated for this MRP version'}. {data.note}
      </div>
      {ops.length > 0 && (
        <div className="overflow-x-auto">
          <table className="sheet text-sm" data-table="mrp-machine-check">
            <thead><tr><th>Step</th><th>Operation</th><th>Now on</th><th>MRP choice</th><th>Check</th><th>Free slot</th><th>Detail</th>{canEdit && onUse && <th />}</tr></thead>
            <tbody>{ops.map((o) => (
              <tr key={o.operationRowId} className="border-b border-border align-top" data-check={o.sequence} data-result={o.result}>
                <td>{o.sequence}</td><td>{o.operationName}</td><td>{o.currentWorkstation}</td>
                <td>{o.mrpWorkstation ?? '—'}{o.selectionMode === 'Manual' && <> <StatusBadge status="Manual" /></>}{o.score != null && <div className="text-xs text-ink-tertiary">score {o.score}</div>}</td>
                <td><StatusBadge status={o.result} /></td>
                <td className="whitespace-nowrap text-xs">{o.start ? `${when(o.start)} → ${when(o.end)}` : '—'}</td>
                <td className="text-xs text-ink-secondary">{o.message}</td>
                {canEdit && onUse && <td>{o.result === 'Valid' && o.mrpWorkstationId && o.mrpWorkstationId !== o.currentWorkstationId &&
                  <button className="btn-ghost !py-1 whitespace-nowrap" disabled={busy} data-action="use-mrp-machine" onClick={() => onUse(o)}>Use this machine</button>}</td>}
              </tr>))}</tbody>
          </table>
        </div>
      )}
    </div>
  );
}
