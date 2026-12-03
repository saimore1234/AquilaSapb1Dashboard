import { Link } from 'react-router-dom';
import { Cpu } from 'lucide-react';
import { useLoad } from '../shared';
import { StatusBadge } from '../kit/status';
import { recommendations, REC_STATE_TEXT, sharedSummary } from './recommendations';

/** PPC dashboard card: machine recommendations of open MRPs (preliminary from the sales order, authoritative in the MRP preview). Advisory: nothing is reserved. */
export function RecommendationSummary() {
  const { data, error } = useLoad(() => recommendations.summary(), 'rec-summary');
  if (error) return <div className="panel px-3 py-2.5 text-sm text-ink-tertiary" data-section="machine-recommendations">Machine recommendations could not be loaded: {error}</div>;
  if (!data) return null;
  const c = data.counts;
  return (
    <section className="panel p-3 space-y-2" data-section="machine-recommendations" aria-label="Machine recommendations">
      <div className="flex flex-wrap items-center gap-4 text-sm">
        <span className="inline-flex items-center gap-1.5 text-ink-tertiary uppercase text-xs tracking-wide"><Cpu className="h-4 w-4" />Machine recommendations</span>
        <span data-count="evaluated"><strong className="tabular-nums">{data.evaluated}</strong> MRPs evaluated</span>
        <span data-count="not-evaluated"><strong className="tabular-nums">{data.notEvaluated}</strong> not evaluated</span>
        <span data-count="recommended"><strong className="tabular-nums">{c.recommended}</strong> operations recommended</span>
        <span data-count="conflicts" className={c.capacityConflicts ? 'text-danger' : ''}><strong className="tabular-nums">{c.capacityConflicts}</strong> capacity conflicts</span>
        <span data-count="nomachine" className={c.noSuitableMachine ? 'text-danger' : ''}><strong className="tabular-nums">{c.noSuitableMachine}</strong> no suitable machine</span>
        <span data-count="manual" className={c.manualSelectionRequired ? 'text-warning' : ''}><strong className="tabular-nums">{c.manualSelectionRequired}</strong> manual selection required</span>
        <span data-count="stale" className={data.recalculationRequired ? 'text-warning' : ''}><strong className="tabular-nums">{data.recalculationRequired}</strong> recalculation required</span>
      </div>
      {data.runs.length > 0 && (
        <div className="overflow-x-auto">
          <table className="sheet text-sm" data-table="recommendation-runs">
            <thead><tr><th>MRP</th><th>Sales order</th><th>Customer</th><th>State</th><th className="text-right">Operations</th><th className="text-right">Recommended</th><th className="text-right">Conflicts</th><th className="text-right">Manual</th><th /></tr></thead>
            <tbody>{data.runs.slice(0, 8).map((r) => (
              <tr key={r.mrpId} className="border-b border-border">
                <td>{r.mrpNumber} v{r.versionNo}</td><td>{r.salesOrderNum ? `SO ${r.salesOrderNum}` : '—'}</td><td>{r.customer ?? '—'}</td>
                <td><StatusBadge status={r.state === 'Stale' ? 'RecalculationRequired' : r.state} title={REC_STATE_TEXT[r.state]} /></td>
                <td className="text-right tabular-nums">{r.lines}</td><td className="text-right tabular-nums">{r.recommended}</td><td className="text-right tabular-nums">{r.conflicts + r.noMachine}</td><td className="text-right tabular-nums">{r.manual}</td>
                <td><Link className="text-brand-600 hover:underline whitespace-nowrap" to={`/ppc/mrp-runs/${r.mrpId}/machine-recommendations`}>Preview</Link></td>
              </tr>))}</tbody>
          </table>
        </div>
      )}
    </section>
  );
}

/** The recommendation state of an MRP summary row as one status word (for badges in lists). */
export const recStateWord = (r: { state: string; conflicts: number; noMachine: number; manual: number }) =>
  r.state === 'Stale' ? 'RecalculationRequired' : r.state === 'Current' ? (r.conflicts + r.noMachine > 0 ? 'CapacityConflict' : r.manual > 0 ? 'ManualSelectionRequired' : 'RecommendationAvailable') : r.state;

/** Badge with the preliminary machine recommendation of a sales order's MRP, linking to the preview; nothing when the order has no MRP. */
export function SalesOrderMachines({ salesOrderNum }: { salesOrderNum: number | null | undefined }) {
  const { data } = useLoad(() => sharedSummary(), 'rec-summary-shared');
  const r = salesOrderNum ? data?.runs.find((x) => x.salesOrderNum === salesOrderNum) : undefined;
  if (!r) return null;
  const word = recStateWord(r);
  return <Link to={`/ppc/mrp-runs/${r.mrpId}/machine-recommendations`} className="inline-block mt-0.5" data-so-machines={word} title="Preliminary machine recommendation from the sales order's MRP (advisory)"><StatusBadge status={word} /></Link>;
}
