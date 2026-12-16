import { useState } from 'react';
import type { PlanningRules } from '../api';
import { Field } from '../shared';
import WarehousePicker from './WarehousePicker';
import CalculationBasis from './CalculationBasis';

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
      <CalculationBasis value={draft.calculationBasis} onChange={(calculationBasis) => set({ calculationBasis, ...(calculationBasis === 'SalesOrderOnly' ? { includeForecast: false } : {}) })} />
      <label className="ctl inline-flex items-center gap-2 cursor-pointer" title={draft.calculationBasis === 'SalesOrderOnly' ? 'Forecast is not sales order demand: it is left out of Sales Order Demand Only.' : undefined}><input type="checkbox" aria-label="Include Forecast" disabled={draft.calculationBasis === 'SalesOrderOnly'} checked={draft.includeForecast} onChange={(e) => set({ includeForecast: e.target.checked })} /> Include Forecast</label>
      {draft.includeForecast && <>
        <Field label="Forecast from"><input type="date" className="ctl" value={draft.forecastFrom?.slice(0, 10) ?? ''} onChange={(e) => set({ forecastFrom: e.target.value || null })} /></Field>
        <Field label="Forecast to"><input type="date" className="ctl" value={draft.forecastTo?.slice(0, 10) ?? ''} onChange={(e) => set({ forecastTo: e.target.value || null })} /></Field>
      </>}
      <Field label="Stock below the minimum is replenished to">
        <select className="ctl" aria-label="Replenish to" value={draft.replenishTarget} onChange={(e) => set({ replenishTarget: e.target.value as PlanningRules['replenishTarget'] })}>
          <option value="Minimum">Minimum inventory</option><option value="Maximum">Maximum inventory</option><option value="Required">Required inventory level</option>
        </select>
      </Field>
      <button className="btn-primary btn-compact" disabled={busy || !changed}>Recalculate</button>
    </form>
  );
}
