import { useEffect, useRef, useState } from 'react';
import { ppc, type ItemRow } from '../api';
import { useDebounced } from '../shared';

/** Searchable SAP item chooser. Shows the code and name once chosen; typing searches SAP items (read only). */
export default function ItemPicker({ value, onPick, label, disabled, placeholder = 'Search items' }: {
  value: string; onPick: (item: ItemRow) => void; label: string; disabled?: boolean; placeholder?: string;
}) {
  const [text, setText] = useState(value);
  const [open, setOpen] = useState(false);
  const [rows, setRows] = useState<ItemRow[]>([]);
  const [busy, setBusy] = useState(false);
  const term = useDebounced(text);
  const box = useRef<HTMLDivElement>(null);

  useEffect(() => { setText(value); }, [value]);
  useEffect(() => {
    if (!open || term.length < 1 || term === value) return;
    let live = true;
    setBusy(true);
    ppc.items({ search: term, page: 1, pageSize: 8 }).then((r) => live && setRows(r.items)).catch(() => live && setRows([])).finally(() => live && setBusy(false));
    return () => { live = false; };
  }, [term, open, value]);
  useEffect(() => {
    const close = (e: MouseEvent) => { if (box.current && !box.current.contains(e.target as Node)) setOpen(false); };
    document.addEventListener('mousedown', close);
    return () => document.removeEventListener('mousedown', close);
  }, []);

  return (
    <div className="relative" ref={box}>
      <input className="ctl w-full" aria-label={label} placeholder={placeholder} disabled={disabled} value={text} autoComplete="off"
        onFocus={() => setOpen(true)} onChange={(e) => { setText(e.target.value); setOpen(true); }} />
      {open && !disabled && text && text !== value && (
        <ul className="absolute z-30 mt-1 max-h-64 w-full min-w-[18rem] overflow-auto rounded-lg border border-border bg-surface shadow-lg" role="listbox" aria-label={`${label} results`}>
          {busy && <li className="px-3 py-2 text-sm text-ink-tertiary">Searching…</li>}
          {!busy && rows.length === 0 && <li className="px-3 py-2 text-sm text-ink-tertiary">No item found.</li>}
          {rows.map((r) => (
            <li key={r.itemCode} role="option" aria-selected={r.itemCode === value}>
              <button type="button" className="flex w-full flex-col items-start px-3 py-1.5 text-left hover:bg-surface-tertiary" onClick={() => { onPick(r); setText(r.itemCode); setOpen(false); }}>
                <span className="text-sm font-medium text-ink-primary">{r.itemCode}</span>
                <span className="text-xs text-ink-tertiary">{r.itemName} · {r.uom ?? '—'}{r.inactive ? ' · inactive' : ''}</span>
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}
