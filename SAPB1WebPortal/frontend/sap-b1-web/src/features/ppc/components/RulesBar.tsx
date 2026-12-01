import { useState } from 'react';
import type { PlanningRules } from '../api';
import { Field } from '../shared';
import WarehousePicker from './WarehousePicker';

/** What counts as stock and supply in this MRP run. Nothing reloads until Recalculate is pressed. */
export default function RulesBar({ rules, onApply, busy }: { rules: PlanningRules; onApply: (r: PlanningRules) => void; busy: boolean }) {
  const [draft, setDraft] = useState(rules);
  const changed = JSON.stringify(draft) !== JSON.stringify(rules);
  const set = (patch: Partial<PlanningRules>) => setDraft((d) => ({ ...d, ...patch }));
  return (
    <form className="panel p-3 flex flex-wrap items-end gap-3" onSubmit={(e) => { e.preventDefault(); onApply(draft); }}>
      <div><span className="ctl-label">Warehouses (planned as one when chosen)</span><WarehousePicker value={draft.warehouses} onChange={(warehouses) => set({ warehouses })} /></div>
      <Field label="Count supply overdue up to (days)"><input type="number" min={0} max={3650} className="ctl w-28" value={draft.overdueDays} onChange={(e) => set({ overdueDays: Math.max(0, Number(e.target.value) || 0) })} /></Field>
      <label className="ctl inline-flex items-center gap-2 cursor-pointer"><input type="checkbox" checked={draft.includePlanned} onChange={(e) => set({ includePlanned: e.target.checked })} /> Count planned production orders</label>
      <label className="ctl inline-flex items-center gap-2 cursor-pointer"><input type="checkbox" checked={draft.ignoreStaleCommitments} onChange={(e) => set({ ignoreStaleCommitments: e.target.checked })} /> Ignore commitments of overdue orders</label>
      <button className="btn-primary btn-compact" disabled={busy || !changed}>Recalculate</button>
    </form>
  );
}
