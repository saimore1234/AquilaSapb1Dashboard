import { useEffect, useRef, useState } from 'react';
import { Download, History, Upload } from 'lucide-react';
import { EmptyState, ErrorState, LoadingState } from '../../StateViews';
import Pagination from '../../Pagination';
import Modal from '../../ui/Modal';
import { parseCsv } from '../email/SalespersonEmailTab';
import { downloadCsv } from '../../sales/salesUtils';
import { useToast } from '../../../context/ToastContext';
import { getManagerAudit, getManagers, saveManagers, type AuditEntry, type ManagerRow } from '../../../api/notifications';

const PAGE_SIZE = 10;
const EMAIL = /^[^\s@;,<>]+@[^\s@;,<>]+\.[^\s@;,<>]+$/;
type Draft = { name: string; email: string; username: string; active: boolean };

const original = (r: ManagerRow): Draft => ({ name: r.managerName ?? '', email: r.managerEmail ?? '', username: r.managerUsername ?? '', active: r.mappingActive });

export default function ManagerMappingTab() {
  const { show } = useToast();
  const [rows, setRows] = useState<ManagerRow[] | null>(null);
  const [drafts, setDrafts] = useState<Record<number, Draft>>({});
  const [search, setSearch] = useState('');
  const [filter, setFilter] = useState<'all' | 'mapped' | 'unmapped'>('all');
  const [showInactive, setShowInactive] = useState(false);
  const [page, setPage] = useState(1);
  const [error, setError] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [history, setHistory] = useState<{ row: ManagerRow; entries: AuditEntry[] | null } | null>(null);
  const [reload, setReload] = useState(0);
  const file = useRef<HTMLInputElement>(null);

  useEffect(() => {
    let live = true;
    setError(null);
    getManagers().then((r) => { if (live) setRows(r); }).catch((e: Error) => { if (live) setError(e.message); });
    return () => { live = false; };
  }, [reload]);

  if (error) return <div className="card"><ErrorState message={error} onRetry={() => setReload((n) => n + 1)} /></div>;
  if (!rows) return <LoadingState />;

  const value = (r: ManagerRow): Draft => drafts[r.slpCode] ?? original(r);
  // The server keeps the stored details of a switched-off mapping. So typing into a row that is off switches it on,
  // and unticking Active drops unsaved typing: nothing on screen may look saved when it will not be.
  const edit = (r: ManagerRow, change: Partial<Draft>) =>
    setDrafts((d) => {
      if (change.active === false) return { ...d, [r.slpCode]: { ...original(r), active: false } };
      const next = { ...value(r), ...change };
      if (!r.mappingActive && !('active' in change)) next.active = !!(next.name.trim() || next.email.trim());
      return { ...d, [r.slpCode]: next };
    });
  const changed = rows.filter((r) => {
    const v = value(r), o = original(r);
    return v.name.trim() !== o.name || v.email.trim() !== o.email || v.username.trim() !== o.username || v.active !== o.active;
  });
  const problem = (r: ManagerRow) => {
    const v = value(r);
    if (!v.active) return null;
    if (!v.name.trim()) return 'Enter the manager name';
    return EMAIL.test(v.email.trim()) ? null : 'Enter a valid email address';
  };
  const term = search.trim().toLowerCase();
  const filtered = rows.filter((r) => {
    const v = value(r);
    if (!showInactive && !r.salespersonActive) return false;
    if (filter === 'mapped' && !r.mappingActive) return false;
    if (filter === 'unmapped' && r.mappingActive) return false;
    return !term || [String(r.slpCode), r.salespersonName, v.name, v.email].some((t) => t.toLowerCase().includes(term));
  });
  const pages = Math.max(1, Math.ceil(filtered.length / PAGE_SIZE));
  const current = Math.min(page, pages);
  const visible = filtered.slice((current - 1) * PAGE_SIZE, current * PAGE_SIZE);

  async function save() {
    setSaving(true);
    setSaveError(null);
    try {
      setRows(await saveManagers(changed.map((r) => {
        const v = value(r);
        return { slpCode: r.slpCode, managerName: v.name.trim(), managerEmail: v.email.trim(), managerUsername: v.username.trim() || null, active: v.active };
      })));
      setDrafts({});
      show({ variant: 'success', title: 'Manager mapping saved' });
    } catch (e) {
      setSaveError((e as Error).message);
    } finally {
      setSaving(false);
    }
  }

  /** Fills the form from a CSV; nothing is stored until Save is pressed, and the server checks every row. */
  async function importCsv(f: File) {
    setSaveError(null);
    const [head, ...body] = parseCsv(await f.text());
    const col = (name: string) => head?.findIndex((h) => h.replace(/^﻿/, '').trim().toLowerCase() === name) ?? -1;
    const code = col('salesperson code'), name = col('manager name'), email = col('manager email'), username = col('portal user');
    if (code < 0 || name < 0 || email < 0) { setSaveError('The CSV needs the columns "Salesperson Code", "Manager Name" and "Manager Email" (export first to get the format).'); return; }
    const next: Record<number, Draft> = { ...drafts };
    let applied = 0, skipped = 0;
    for (const line of body) {
      if (!line.some((c) => c.trim())) continue;
      const r = rows!.find((x) => String(x.slpCode) === line[code]?.trim());
      const n = (line[name] ?? '').trim(), m = (line[email] ?? '').trim();
      if (!r || !r.salespersonActive || (!n && !m)) { if (!r || n || m) skipped++; continue; }
      next[r.slpCode] = { name: n, email: m, username: username < 0 ? value(r).username : (line[username] ?? '').trim(), active: true };
      applied++;
    }
    setDrafts(next);
    show({ variant: skipped ? 'warning' : 'info', title: `${applied} row(s) loaded from CSV`, description: `${skipped ? `${skipped} unknown or inactive salesperson row(s) skipped. ` : ''}Review, then press Save.` });
  }

  function openHistory(row: ManagerRow) {
    setHistory({ row, entries: null });
    getManagerAudit(row.slpCode)
      .then((entries) => setHistory({ row, entries }))
      .catch((e: Error) => { setHistory(null); show({ variant: 'error', title: 'Could not load the history', description: e.message }); });
  }

  return (
    <div className="space-y-3">
      <div className="card flex flex-wrap items-center gap-3">
        <input className="input-field sm:max-w-xs" aria-label="Search manager mapping" placeholder="Search salesperson or manager" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
        <select className="input-field sm:w-auto" aria-label="Mapping filter" value={filter} onChange={(e) => { setFilter(e.target.value as typeof filter); setPage(1); }}>
          <option value="all">All</option>
          <option value="mapped">With a manager</option>
          <option value="unmapped">Without a manager</option>
        </select>
        <label className="flex items-center gap-2 text-sm text-ink-secondary cursor-pointer select-none">
          <input type="checkbox" className="h-4 w-4 accent-brand-600" checked={showInactive} onChange={(e) => { setShowInactive(e.target.checked); setPage(1); }} />
          Show inactive salespersons
        </label>
        <div className="ml-auto flex flex-wrap gap-2">
          <button className="btn-secondary" onClick={() => downloadCsv('manager-mapping.csv', ['Salesperson Code', 'Salesperson Name', 'Manager Name', 'Manager Email', 'Portal User', 'Mapping Active'],
            filtered.map((r) => [r.slpCode, r.salespersonName, value(r).name, value(r).email, value(r).username, value(r).active ? 'Yes' : 'No']))}>
            <Download className="h-4 w-4" /> Export CSV
          </button>
          <button className="btn-secondary" onClick={() => file.current?.click()}><Upload className="h-4 w-4" /> Import CSV</button>
          <input ref={file} type="file" accept=".csv,text/csv" className="hidden" onChange={(e) => { const f = e.target.files?.[0]; e.target.value = ''; if (f) importCsv(f); }} />
          <button className="btn-primary" disabled={saving || changed.length === 0 || changed.some(problem)} onClick={save}>
            {saving ? 'Saving…' : `Save changes${changed.length ? ` (${changed.length})` : ''}`}
          </button>
        </div>
      </div>
      {saveError && <p role="alert" className="text-sm text-danger">{saveError}</p>}
      <div className="card p-0 overflow-hidden">
        <div className="overflow-x-auto">
          <table className="w-full text-sm">
            <thead>
              <tr className="text-left text-xs uppercase tracking-wide text-ink-tertiary border-b border-border">
                {['Salesperson', 'Manager name', 'Manager email', 'Portal user (optional)', 'Active', ''].map((h) => <th key={h} className="px-3 py-2.5 font-medium whitespace-nowrap">{h}</th>)}
              </tr>
            </thead>
            <tbody>
              {visible.length === 0 ? (
                <tr><td colSpan={6}><EmptyState message="No salesperson matches." /></td></tr>
              ) : visible.map((r) => (
                <tr key={r.slpCode} className="border-b border-border last:border-0 align-top">
                  <td className="px-3 py-2.5 text-ink-primary whitespace-nowrap">{r.slpCode} · {r.salespersonName}{!r.salespersonActive && <span className="badge-neutral ml-2">Inactive in SAP</span>}</td>
                  <td className="px-3 py-2 min-w-[11rem]">
                    <input className="input-field" aria-label={`Manager name for ${r.salespersonName}`} disabled={!r.salespersonActive} value={value(r).name} onChange={(e) => edit(r, { name: e.target.value })} />
                  </td>
                  <td className="px-3 py-2 min-w-[15rem]">
                    <input className="input-field" type="email" aria-label={`Manager email for ${r.salespersonName}`} disabled={!r.salespersonActive} value={value(r).email} onChange={(e) => edit(r, { email: e.target.value })} />
                    {changed.includes(r) && problem(r) && <span className="block text-xs text-danger mt-1">{problem(r)}</span>}
                  </td>
                  <td className="px-3 py-2 min-w-[10rem]">
                    <input className="input-field" aria-label={`Portal user for ${r.salespersonName}`} disabled={!r.salespersonActive} value={value(r).username} onChange={(e) => edit(r, { username: e.target.value })} />
                  </td>
                  <td className="px-3 py-3">
                    <input type="checkbox" className="h-4 w-4 accent-brand-600" aria-label={`Mapping active for ${r.salespersonName}`} checked={value(r).active}
                      disabled={!r.salespersonActive && !r.mappingActive} onChange={(e) => edit(r, { active: e.target.checked })} />
                  </td>
                  <td className="px-3 py-2">
                    <button className="btn-secondary btn-compact" aria-label={`History for ${r.salespersonName}`} onClick={() => openHistory(r)}><History className="h-4 w-4" /></button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        <Pagination page={current} totalPages={pages} onPageChange={setPage} />
      </div>

      <Modal open={history !== null} onClose={() => setHistory(null)} labelledBy="manager-history-title">
        <div className="p-5 space-y-3 max-h-[70vh] overflow-y-auto">
          <h2 id="manager-history-title" className="font-semibold text-ink-primary">History: {history?.row.salespersonName}</h2>
          {!history?.entries ? <LoadingState /> : history.entries.length === 0 ? <p className="text-sm text-ink-secondary">No changes recorded.</p> : (
            <ul className="space-y-2 text-sm">
              {history.entries.map((e, i) => (
                <li key={i} className="border-b border-border pb-2">
                  <div className="text-ink-primary">{e.action} by {e.username}</div>
                  <div className="text-xs text-ink-tertiary">{new Date(e.atUtc.endsWith('Z') ? e.atUtc : `${e.atUtc}Z`).toLocaleString('en-IN')}</div>
                  {e.detail && <div className="text-xs text-ink-secondary break-all">{e.detail}</div>}
                </li>
              ))}
            </ul>
          )}
          <div className="flex justify-end"><button className="btn-secondary" onClick={() => setHistory(null)}>Close</button></div>
        </div>
      </Modal>
    </div>
  );
}
