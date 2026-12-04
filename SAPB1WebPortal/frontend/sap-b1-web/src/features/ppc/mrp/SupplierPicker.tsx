import { useEffect, useRef, useState, type CSSProperties } from 'react';
import { Search } from 'lucide-react';
import { decisions, type MrpSupplierOption } from './decisions';

/**
 * Choose a supplier for one MRP line from the supplier master: the item's own suppliers first (Item Planning, item suppliers, SAP's preferred
 * vendor), then a search over SAP's business partners of type supplier. There is no free text: the server checks the code against SAP again.
 */
export function SupplierPicker({ itemCode, current, onPick, disabled }: {
  itemCode: string; current: string | null; onPick: (code: string, name: string | null) => void; disabled?: boolean;
}) {
  const [open, setOpen] = useState(false);
  const [term, setTerm] = useState('');
  const [mine, setMine] = useState<MrpSupplierOption[] | null>(null);
  const [master, setMaster] = useState<MrpSupplierOption[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const box = useRef<HTMLDivElement>(null);
  const btn = useRef<HTMLButtonElement>(null);
  const [pos, setPos] = useState<CSSProperties>({});

  // The table scrolls inside its own box, so the list is placed against the window (fixed) and never clipped; it opens upwards near the bottom.
  useEffect(() => {
    if (!open) return;
    const place = () => {
      const r = btn.current?.getBoundingClientRect();
      if (!r) return;
      const left = Math.max(8, Math.min(r.right - 288, window.innerWidth - 296));
      setPos(window.innerHeight - r.bottom < 340 && r.top > 340
        ? { position: 'fixed', left, bottom: window.innerHeight - r.top + 4 }
        : { position: 'fixed', left, top: r.bottom + 4 });   // 340 px is about the list's full height
    };
    place();
    window.addEventListener('scroll', place, true);
    window.addEventListener('resize', place);
    return () => { window.removeEventListener('scroll', place, true); window.removeEventListener('resize', place); };
  }, [open]);

  useEffect(() => {
    if (!open || mine) return;
    decisions.suppliers(itemCode).then(setMine).catch(() => setMine([]));
  }, [open, mine, itemCode]);

  useEffect(() => {
    if (!open) return;
    let live = true;
    const t = window.setTimeout(() => {
      setError(null);
      decisions.supplierMaster(term).then((r) => { if (live) setMaster(r); }).catch(() => { if (live) { setMaster([]); setError('Could not search the supplier master.'); } });
    }, 250);
    return () => { live = false; window.clearTimeout(t); };
  }, [open, term]);

  useEffect(() => {
    if (!open) return;
    const close = (e: MouseEvent) => { if (box.current && !box.current.contains(e.target as Node)) setOpen(false); };
    const esc = (e: KeyboardEvent) => { if (e.key === 'Escape') setOpen(false); };
    document.addEventListener('mousedown', close);
    document.addEventListener('keydown', esc);
    return () => { document.removeEventListener('mousedown', close); document.removeEventListener('keydown', esc); };
  }, [open]);

  const pick = (o: MrpSupplierOption) => { onPick(o.supplierCode, o.supplierName); setOpen(false); setTerm(''); };
  const q = term.trim().toLowerCase();
  const own = (mine ?? []).filter((o) => !q || o.supplierCode.toLowerCase().includes(q) || (o.supplierName ?? '').toLowerCase().includes(q));
  const rest = (master ?? []).filter((o) => !own.some((m) => m.supplierCode === o.supplierCode));
  const row = (o: MrpSupplierOption) => (
    <li key={`${o.source}-${o.supplierCode}`}>
      <button type="button" className={`w-full text-left px-2 py-1.5 rounded hover:bg-surface-tertiary ${o.supplierCode === current ? 'font-semibold' : ''}`} data-supplier={o.supplierCode} onClick={() => pick(o)}>
        <span className="font-medium">{o.supplierCode}</span> <span className="text-ink-secondary">{o.supplierName ?? ''}</span>
        <span className="block text-[11px] text-ink-tertiary">{o.source}{o.isDefault ? ' · default' : ''}{o.price !== null ? ` · ${o.price} ${o.currency ?? ''}` : ''}{o.leadTimeDays !== null ? ` · ${o.leadTimeDays} d` : ''}</span>
      </button>
    </li>
  );

  return (
    <div className="relative inline-block" ref={box}>
      <button ref={btn} type="button" className="btn-ghost !px-1.5 !py-0.5 text-xs" disabled={disabled} aria-haspopup="listbox" aria-expanded={open} aria-label={`Choose supplier for ${itemCode}`} onClick={() => setOpen((o) => !o)}>
        {current ? 'Change' : 'Choose supplier'}
      </button>
      {open && (
        <div style={pos} className="z-50 w-72 rounded-lg border border-border bg-surface shadow-lg p-2 space-y-2" role="dialog" aria-label={`Suppliers for ${itemCode}`}>
          <div className="relative">
            <Search className="absolute left-2 top-1/2 -translate-y-1/2 h-3.5 w-3.5 text-ink-tertiary" aria-hidden />
            <input autoFocus className="ctl w-full pl-7" placeholder="Search supplier code or name" aria-label={`Search suppliers for ${itemCode}`} value={term} onChange={(e) => setTerm(e.target.value)} />
          </div>
          <div className="max-h-64 overflow-y-auto text-xs space-y-2">
            {own.length > 0 && (
              <div>
                <div className="px-2 text-[10px] font-semibold uppercase text-ink-tertiary">For this item</div>
                <ul>{own.map(row)}</ul>
              </div>
            )}
            <div>
              <div className="px-2 text-[10px] font-semibold uppercase text-ink-tertiary">Supplier master (SAP, read only)</div>
              {master === null ? <div className="px-2 py-2 text-ink-tertiary">Searching…</div>
                : error ? <div className="px-2 py-2 text-danger">{error}</div>
                : rest.length === 0 ? <div className="px-2 py-2 text-ink-tertiary">No supplier matches.</div>
                : <ul>{rest.map(row)}</ul>}
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
