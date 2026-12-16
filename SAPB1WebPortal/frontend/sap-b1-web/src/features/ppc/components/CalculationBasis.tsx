import { useId } from 'react';
import type { CalculationBasisValue } from '../api';

/** The label of a saved basis, as shown wherever a run or an MRP version is described. A run saved before the choice existed used the original (safety stock) behaviour. */
export const basisLabel = (basis?: CalculationBasisValue | null) =>
  basis === 'SalesOrderOnly' ? 'Sales Order Demand Only' : basis === 'SafetyStock' ? 'Safety Stock / Minimum Stock' : 'Safety Stock / Minimum Stock (default)';

const CHOICES: { value: CalculationBasisValue; title: string; hint: string; description: string }[] = [
  {
    value: 'SafetyStock', title: 'Consider Safety Stock / Minimum Stock',
    hint: 'Plan the demand together with the safety stock and the minimum stock level (the original behaviour).',
    description: 'Calculate requirements considering Sales Order demand, available inventory, commitments, and configured safety/minimum stock levels.',
  },
  {
    value: 'SalesOrderOnly', title: 'Consider Only Sales Order Demand',
    hint: 'Plan only the sales order demand. Stock, commitments and open supply still count; nothing is raised to restore a minimum level. Forecast is not planned.',
    description: 'Calculate only the uncovered Sales Order demand. Do not replenish stock merely to restore minimum or safety stock.',
  },
];

type Props = { value?: CalculationBasisValue | null; onChange: (v: CalculationBasisValue | null) => void; disabled?: boolean; variant?: 'compact' | 'cards' };

/**
 * MRP Calculation Basis: two mutually exclusive choices. Neither ticked keeps the original behaviour. The server validates and applies the choice;
 * this only sends it. "cards" is the full-width section of a planning page; "compact" sits inside a rules bar or a small panel.
 */
export default function CalculationBasis({ value, onChange, disabled, variant = 'compact' }: Props) {
  const id = useId();
  const pick = (v: CalculationBasisValue, on: boolean) => onChange(on ? v : null);

  if (variant === 'cards') return (
    <section className="panel p-3" aria-labelledby={`${id}-title`} data-section="calculation-basis">
      <h2 id={`${id}-title`} className="text-sm font-semibold text-ink-primary">MRP Calculation Basis</h2>
      <p className="text-xs text-ink-tertiary">Select how material requirements should be calculated.</p>
      <div className="mt-2 grid grid-cols-1 md:grid-cols-2 gap-3">
        {CHOICES.map((c) => {
          const on = value === c.value;
          return (
            <label key={c.value} data-selected={on} className={`flex items-start gap-3 rounded-md border p-3 transition-colors focus-within:ring-2 focus-within:ring-brand-500/40 ${disabled ? 'opacity-60' : 'cursor-pointer'} ${on ? 'border-brand-500 bg-info-bg' : 'border-border-strong hover:bg-surface-secondary'}`}>
              <input type="checkbox" className="mt-0.5 h-4 w-4 shrink-0" disabled={disabled} checked={on} onChange={(e) => pick(c.value, e.target.checked)}
                aria-labelledby={`${id}-${c.value}`} aria-describedby={`${id}-${c.value}-about`} />
              <span className="min-w-0 flex-1">
                <span className="flex flex-wrap items-center justify-between gap-2">
                  <span id={`${id}-${c.value}`} className="text-sm font-medium text-ink-primary">{c.title}</span>
                  {on && <span className="rounded-full border border-brand-500 px-2 text-xs font-medium text-ink-primary">Selected</span>}
                </span>
                <span id={`${id}-${c.value}-about`} className="mt-1 block text-xs text-ink-secondary">{c.description}</span>
              </span>
            </label>
          );
        })}
      </div>
    </section>
  );

  return (
    <fieldset className="rounded-lg border border-border px-3 py-1.5 min-w-0" aria-label="MRP Calculation Basis" data-section="calculation-basis" disabled={disabled}>
      <legend className="px-1 text-xs font-semibold uppercase tracking-wide text-muted-foreground">MRP Calculation Basis</legend>
      <div className="flex flex-wrap gap-x-4 gap-y-1">
        {CHOICES.map((c) => (
          <label key={c.value} className="inline-flex items-center gap-2 cursor-pointer" title={c.hint}>
            <input type="checkbox" className="shrink-0" checked={value === c.value} onChange={(e) => pick(c.value, e.target.checked)} /> {c.title}
          </label>
        ))}
      </div>
    </fieldset>
  );
}
