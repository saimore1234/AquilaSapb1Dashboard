import { useEffect, useState } from 'react';
import { Plus, Search } from 'lucide-react';
import { getCustomers } from '../../api/customers';
import { getSuppliers } from '../../api/suppliers';
import { useAuth } from '../../context/AuthContext';
import { CreateBusinessPartnerModal } from './MasterModals';

interface Opt { cardCode: string; cardName: string }

/**
 * Searchable customer/supplier selector over the existing SAP lists. "New" creates the partner in SAP, then selects it here
 * without touching anything else on the form (the parent keeps all unsaved document details).
 */
export default function BusinessPartnerSelect({ supplier, value, label, onChange, disabled }: { supplier: boolean; value: string; label?: string; onChange: (code: string, name: string) => void; disabled?: boolean }) {
  const { can } = useAuth();
  const [q, setQ] = useState('');
  const [opts, setOpts] = useState<Opt[]>([]);
  const [open, setOpen] = useState(false);
  const [creating, setCreating] = useState(false);
  const [err, setErr] = useState<string | null>(null);
  const canCreate = can(supplier ? 'Suppliers.Create' : 'Customers.Create');
  const who = supplier ? 'supplier' : 'customer';

  useEffect(() => {
    if (!open) return;
    let live = true;
    const t = setTimeout(() => {
      (supplier ? getSuppliers({ page: 1, pageSize: 10, search: q || undefined, active: true }) : getCustomers({ page: 1, pageSize: 10, search: q || undefined, active: true }))
        .then((r) => live && (setOpts(r.items.map((i) => ({ cardCode: i.cardCode, cardName: i.cardName }))), setErr(null)))
        .catch((e) => live && setErr(e?.response?.data?.message || e.message));
    }, 250);
    return () => { live = false; clearTimeout(t); };
  }, [q, open, supplier]);

  async function pickCreated(code: string) {
    // The list is read from SAP, so the new record is visible straight away; show its name when we can find it.
    const r = await (supplier ? getSuppliers({ page: 1, pageSize: 5, search: code }) : getCustomers({ page: 1, pageSize: 5, search: code })).catch(() => null);
    const hit = r?.items.find((i) => i.cardCode === code);
    onChange(code, hit?.cardName ?? code);
  }

  return (
    <div className="relative">
      <div className="flex gap-2">
        <button type="button" disabled={disabled} aria-label={`Select ${who}`} onClick={() => setOpen((o) => !o)} className="input-field text-left flex items-center gap-2 flex-1 min-w-0">
          <Search className="h-4 w-4 shrink-0 text-ink-tertiary" />
          {value ? <span className="truncate"><b>{value}</b>{label && <span className="text-ink-tertiary"> — {label}</span>}</span> : <span className="text-ink-tertiary">Search {who}…</span>}
        </button>
        {canCreate && !disabled && <button type="button" className="btn-secondary text-sm px-3" onClick={() => setCreating(true)} aria-label={`New ${who}`}><Plus className="h-4 w-4" /> New</button>}
      </div>
      {open && (
        <div className="absolute z-20 mt-1 w-full card p-2 shadow-lg">
          <input autoFocus className="input-field mb-2" placeholder={`Code or name`} value={q} onChange={(e) => setQ(e.target.value)} aria-label={`Search ${who}`} />
          {err && <p className="text-xs text-danger px-1">{err}</p>}
          <ul className="max-h-56 overflow-y-auto">
            {opts.map((o) => (
              <li key={o.cardCode}><button type="button" className="w-full text-left px-2 py-1.5 rounded hover:bg-surface-tertiary text-sm" onClick={() => { onChange(o.cardCode, o.cardName); setOpen(false); }}><b>{o.cardCode}</b> — {o.cardName}</button></li>
            ))}
            {!err && opts.length === 0 && <li className="px-2 py-2 text-sm text-ink-tertiary">No active {who} found.</li>}
          </ul>
        </div>
      )}
      <CreateBusinessPartnerModal open={creating} supplier={supplier} onClose={() => setCreating(false)} onCreated={(c) => { void pickCreated(c); setOpen(false); }} />
    </div>
  );
}
