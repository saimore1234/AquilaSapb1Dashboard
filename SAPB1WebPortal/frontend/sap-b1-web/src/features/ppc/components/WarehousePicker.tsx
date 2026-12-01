import { useState } from 'react';
import { ppc } from '../api';
import { useLoad } from '../shared';

/** Choose any number of warehouses; none chosen means every warehouse on its own. */
export default function WarehousePicker({ value, onChange }: { value: string[]; onChange: (codes: string[]) => void }) {
  const { data, error } = useLoad(() => ppc.warehouses(), 'warehouses');
  const [find, setFind] = useState('');
  const term = find.toLowerCase();
  const shown = (data ?? []).filter((w) => !term || `${w.code} ${w.name}`.toLowerCase().includes(term));
  const toggle = (code: string) => onChange(value.includes(code) ? value.filter((c) => c !== code) : [...value, code]);
  return (
    <details className="relative">
      <summary className="ctl cursor-pointer select-none inline-flex items-center w-52 truncate">{value.length === 0 ? 'All warehouses' : value.length <= 3 ? value.join(', ') : `${value.length} warehouses`}</summary>
      <div className="absolute z-30 mt-1 w-72 max-h-72 overflow-auto bg-surface border border-border rounded-lg shadow-popover p-2 space-y-1 text-sm">
        <input className="ctl w-full" placeholder="Find warehouse" aria-label="Find warehouse" value={find} onChange={(e) => setFind(e.target.value)} />
        <div className="flex gap-3 text-xs">
          <button type="button" className="text-brand-600 hover:underline" onClick={() => onChange([])}>Clear</button>
          <button type="button" className="text-brand-600 hover:underline" onClick={() => onChange((data ?? []).filter((w) => w.nettable && !w.inactive).map((w) => w.code))}>All active, nettable</button>
        </div>
        {error && <p className="text-danger">{error}</p>}
        {shown.map((w) => (
          <label key={w.code} className="flex items-center gap-2 cursor-pointer">
            <input type="checkbox" checked={value.includes(w.code)} onChange={() => toggle(w.code)} />
            <span className="truncate">{w.code} — {w.name}{w.inactive ? ' (inactive)' : ''}{!w.nettable ? ' (not nettable)' : ''}</span>
          </label>
        ))}
      </div>
    </details>
  );
}
