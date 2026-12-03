/** One step of a server calculation: what it is, the formula with the figures used, and the result. Always from the calculation record, never typed. */
export interface CalcStep { label: string; formula: string; result: number }

/** The steps of a calculation as a compact table. */
export function CalculationSteps({ steps, name, empty = 'No calculation recorded.' }: { steps: CalcStep[] | null | undefined; name: string; empty?: string }) {
  if (!steps?.length) return <p className="text-xs text-ink-tertiary">{empty}</p>;
  return (
    <table className="sheet text-xs" data-calc={name}>
      <thead><tr><th>Step</th><th>Formula with the figures used</th></tr></thead>
      <tbody>
        {steps.map((s, i) => (
          <tr key={i} data-step={s.label}>
            <td className="whitespace-nowrap font-medium text-ink-secondary align-top">{s.label}</td>
            <td className="font-mono text-[11px] text-ink-primary" data-formula>{s.formula}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}
