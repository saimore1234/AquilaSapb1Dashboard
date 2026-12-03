import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useLoad } from '../shared';
import { hours, scheduling, STATE_TONE, when, type MachineOption } from './api';

const RESULT_TONE: Record<string, string> = {
  'Best Match': 'bg-emerald-100 text-emerald-800 dark:bg-emerald-900/40 dark:text-emerald-200',
  Alternative: 'bg-sky-100 text-sky-800 dark:bg-sky-900/40 dark:text-sky-200',
  Unavailable: 'bg-slate-200 text-slate-700 dark:bg-slate-800 dark:text-slate-300',
  'Not compatible': 'bg-red-100 text-red-800 dark:bg-red-900/40 dark:text-red-200'
};

/**
 * Ranked machines for one operation with the reasons, as cards (recommend) or a table (compare). A recommendation reserves nothing:
 * Accept only opens the preview of the move, which the planner confirms.
 */
export function MachineAdvice({ operationRowId, mode, canEdit, onAccept, onClose }: {
  operationRowId: number; mode: 'recommend' | 'compare'; canEdit: boolean; onAccept: (option: MachineOption) => void; onClose: () => void;
}) {
  const { data, error, loading, reload } = useLoad(() => scheduling.recommend(operationRowId), `advice:${operationRowId}`);
  if (loading && !data) return <LoadingState />;
  if (error || !data) return <ErrorState message={error ?? 'Could not load the recommendation.'} onRetry={reload} />;
  const ranked = data.options.filter((o) => o.rank !== null);
  const other = data.options.filter((o) => o.rank === null);
  return (
    <section className="space-y-3" data-section={mode === 'recommend' ? 'recommendation' : 'comparison'} aria-label={mode === 'recommend' ? 'Machine recommendation' : 'Machine comparison'}>
      <div className="flex items-center justify-between">
        <h3 className="font-semibold text-ink-primary">{mode === 'recommend' ? 'Recommended machine' : 'Compare machines'}</h3>
        <button type="button" className="btn-ghost !px-2 !py-1 text-xs" onClick={onClose}>{mode === 'recommend' ? 'Reject' : 'Close'}</button>
      </div>
      <p className="text-xs text-ink-tertiary">{data.note}</p>
      {mode === 'recommend' ? (
        <div className="space-y-2">
          {ranked.slice(0, 3).map((o) => (
            <article key={o.workstationId} className={`rounded-lg border p-3 text-sm ${o.result === 'Best Match' ? 'border-emerald-400' : 'border-border'}`} data-option={o.code}>
              <div className="flex items-center justify-between gap-2">
                <b className="text-ink-primary">{o.name}</b>
                <span className={`rounded px-2 py-0.5 text-xs ${RESULT_TONE[o.result] ?? ''}`} data-result>{o.result}</span>
              </div>
              <div className="mt-1 text-xs text-ink-secondary">{when(o.start)} – {when(o.end)} · {o.minutes !== null ? hours(o.minutes) : '—'} · {o.utilization}% booked{o.cost !== null ? ` · cost ${o.cost}` : ''}</div>
              <ul className="mt-1 list-disc pl-5 text-xs text-ink-tertiary">{o.reasons.map((r) => <li key={r}>{r}</li>)}</ul>
              {canEdit && <button type="button" className="btn-primary !py-1 text-xs mt-2" onClick={() => onAccept(o)}>Accept {o.name}</button>}
            </article>
          ))}
          {ranked.length === 0 && <p className="text-sm text-ink-tertiary">No compatible machine has free time.</p>}
          {other.length > 0 && <details className="text-xs"><summary className="cursor-pointer text-ink-secondary">{other.length} machine(s) not usable</summary>
            <ul className="mt-1 space-y-1">{other.map((o) => <li key={o.workstationId} data-option={o.code}><b>{o.name}</b> — <span data-result>{o.result}</span>: {o.reasons.join(' ')}</li>)}</ul></details>}
        </div>
      ) : (
        <div className="sheet-wrap">
          <table className="sheet text-xs" data-table="machine-comparison">
            <thead><tr><th>Machine</th><th>Available from</th><th>Finishes</th><th className="num">Duration</th><th className="num">Utilization</th><th className="num">Efficiency</th><th className="num">Cost</th><th>State</th><th>Result</th><th /></tr></thead>
            <tbody>
              {data.options.map((o) => (
                <tr key={o.workstationId} data-option={o.code}>
                  <td>{o.name}{o.workstationId === data.currentWorkstationId ? ' (current)' : ''}</td>
                  <td>{o.availableFrom ? when(o.availableFrom) : '—'}</td>
                  <td>{when(o.end)}</td>
                  <td className="num">{o.minutes !== null ? hours(o.minutes) : '—'}</td>
                  <td className="num">{o.utilization}%</td>
                  <td className="num">{o.efficiencyPercent ?? 100}%</td>
                  <td className="num">{o.cost ?? '—'}</td>
                  <td><span className={`rounded px-1.5 py-0.5 ${STATE_TONE[o.state] ?? ''}`}>{o.state}</span></td>
                  <td title={o.reasons.join(' ')}><span className={`rounded px-1.5 py-0.5 ${RESULT_TONE[o.result] ?? ''}`}>{o.result}</span></td>
                  <td>{canEdit && o.rank !== null && o.workstationId !== data.currentWorkstationId && <button type="button" className="btn-secondary !py-0.5 !px-2 text-xs" onClick={() => onAccept(o)}>Use</button>}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </section>
  );
}
