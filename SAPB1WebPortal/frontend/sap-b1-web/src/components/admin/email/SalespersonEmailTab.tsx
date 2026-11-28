import { useEffect, useRef, useState } from 'react';
import { Download, Upload } from 'lucide-react';
import { EmptyState, ErrorState, LoadingState } from '../../StateViews';
import Pagination from '../../Pagination';
import { getSalespersonEmails, saveSalespersonEmails, type SalespersonEmail } from '../../../api/email';
import { downloadCsv } from '../../sales/salesUtils';
import { useToast } from '../../../context/ToastContext';

const PAGE_SIZE = 10;
const EMAIL = /^[^\s@;,<>]+@[^\s@;,<>]+\.[^\s@;,<>]+$/;
type Draft = { email: string; enabled: boolean };

/** Reads "code,...,email,...,enabled" by header name; quoted cells are supported. */
export function parseCsv(text: string): string[][] {
  const rows: string[][] = [];
  let row: string[] = [], cell = '', quoted = false;
  for (let i = 0; i < text.length; i++) {
    const ch = text[i];
    if (quoted) {
      if (ch === '"' && text[i + 1] === '"') { cell += '"'; i++; } else if (ch === '"') quoted = false; else cell += ch;
    } else if (ch === '"') quoted = true;
    else if (ch === ',') { row.push(cell); cell = ''; }
    else if (ch === '\n') { row.push(cell); rows.push(row); row = []; cell = ''; }
    else if (ch !== '\r') cell += ch;
  }
  if (cell || row.length) { row.push(cell); rows.push(row); }
  return rows;
}

export default function SalespersonEmailTab({ canManage }: { canManage: boolean }) {
  const { show } = useToast();
  const [rows, setRows] = useState<SalespersonEmail[] | null>(null);
  const [drafts, setDrafts] = useState<Record<number, Draft>>({});
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(1);
  const [error, setError] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [reload, setReload] = useState(0);
  const [showAll, setShowAll] = useState(false);
  const [loading, setLoading] = useState(false);
  // every salesperson seen so far, so that an unsaved edit stays counted and saved after its row is hidden by the toggle
  const known = useRef(new Map<number, SalespersonEmail>());
  const file = useRef<HTMLInputElement>(null);

  const remember = (list: SalespersonEmail[]) => list.forEach((r) => known.current.set(r.slpCode, r));

  useEffect(() => {
    let live = true;
    setError(null);
    setLoading(true);
    getSalespersonEmails(showAll)
      .then((r) => { if (live) { remember(r); setRows(r); } })
      .catch((e: Error) => { if (live) setError(e.message); })
      .finally(() => { if (live) setLoading(false); });
    return () => { live = false; };
  }, [reload, showAll]);

  if (error) return <div className="card"><ErrorState message={error} onRetry={() => setReload((n) => n + 1)} /></div>;
  if (!rows) return <LoadingState />;

  const value = (r: SalespersonEmail): Draft => drafts[r.slpCode] ?? { email: r.notificationEmail ?? '', enabled: r.enabled };
  const edit = (r: SalespersonEmail, change: Partial<Draft>) => setDrafts((d) => ({ ...d, [r.slpCode]: { ...value(r), ...change } }));
  const isChanged = (r: SalespersonEmail) => {
    const v = value(r);
    return v.email.trim() !== (r.notificationEmail ?? '') || v.enabled !== r.enabled;
  };
  const changed = Array.from(known.current.values()).filter(isChanged);
  const problem = (r: SalespersonEmail) => {
    const v = value(r);
    if (v.email.trim() && !EMAIL.test(v.email.trim())) return 'Not a valid email address';
    return v.enabled && !v.email.trim() ? 'Add an email address to enable' : null;
  };
  const term = search.trim().toLowerCase();
  // the server already filters; this only avoids showing inactive rows for the moment between switching off and the new answer
  const inFilter = rows.filter((r) => showAll || r.activeInSap);
  const hiddenChanges = showAll ? 0 : changed.filter((r) => !r.activeInSap).length;
  const filtered = inFilter.filter((r) => !term || [String(r.slpCode), r.name, value(r).email, r.sapEmail ?? ''].some((t) => t.toLowerCase().includes(term)));
  const pages = Math.max(1, Math.ceil(filtered.length / PAGE_SIZE));
  const current = Math.min(page, pages);
  const visible = filtered.slice((current - 1) * PAGE_SIZE, current * PAGE_SIZE);

  async function save() {
    setSaving(true);
    setSaveError(null);
    try {
      const items = changed.map((r) => ({ slpCode: r.slpCode, email: value(r).email.trim(), enabled: value(r).enabled }));
      const saved = await saveSalespersonEmails(items, showAll);
      // hidden rows that were just saved are not in the answer: record their new values so they no longer count as changed
      items.forEach((i) => {
        const r = known.current.get(i.slpCode);
        if (r) known.current.set(i.slpCode, { ...r, notificationEmail: i.email || null, enabled: i.email ? i.enabled : false });
      });
      remember(saved);
      setRows(saved);
      setDrafts({});
      show({ variant: 'success', title: 'Salesperson emails saved' });
    } catch (e) {
      setSaveError((e as Error).message);
    } finally {
      setSaving(false);
    }
  }

  /** Fills the form from a CSV; nothing is stored until Save is pressed. */
  async function importCsv(f: File) {
    setSaveError(null);
    const [head, ...body] = parseCsv(await f.text());
    const col = (name: string) => head?.findIndex((h) => h.replace(/^﻿/, '').trim().toLowerCase() === name) ?? -1;
    const code = col('salesperson code'), email = col('notification email'), enabled = col('enabled');
    if (code < 0 || email < 0) { setSaveError('The CSV needs the columns "Salesperson Code" and "Notification Email" (export first to get the format).'); return; }
    // a file may name salespersons that the current filter hides: match against all of them
    try {
      remember(await getSalespersonEmails(true));
    } catch (e) {
      setSaveError((e as Error).message);
      return;
    }
    let inactive = 0;
    const next: Record<number, Draft> = { ...drafts };
    let applied = 0, unknown = 0;
    for (const line of body) {
      if (!line.some((c) => c.trim())) continue;
      const r = Array.from(known.current.values()).find((x) => String(x.slpCode) === line[code]?.trim());
      if (!r) { unknown++; continue; }
      if (!r.activeInSap) inactive++;
      next[r.slpCode] = {
        email: (line[email] ?? '').trim(),
        enabled: enabled < 0 ? value(r).enabled : /^(yes|true|1|y)$/i.test((line[enabled] ?? '').trim())
      };
      applied++;
    }
    setDrafts(next);
    show({ variant: unknown ? 'warning' : 'info', title: `${applied} row(s) loaded from CSV`, description: `${unknown ? `${unknown} unknown code(s) skipped. ` : ''}${inactive && !showAll ? `${inactive} row(s) are for inactive salespersons; turn on Show All to review them. ` : ''}Review, then press Save.` });
  }

  return (
    <div className="space-y-3">
      <div className="card flex flex-wrap items-center gap-3">
        <input className="input-field sm:max-w-xs" aria-label="Search salespersons" placeholder="Search code, name or email" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
        <label className="flex items-center gap-2 text-sm text-ink-secondary cursor-pointer select-none">
          <input type="checkbox" className="h-4 w-4 accent-brand-600" checked={showAll} onChange={(e) => { setShowAll(e.target.checked); setPage(1); }} />
          Show All Salespersons (Include Inactive)
        </label>
        {loading && <span role="status" className="text-xs text-ink-tertiary">Loading…</span>}
        <div className="ml-auto flex flex-wrap gap-2">
          <button className="btn-secondary" onClick={() => downloadCsv('salesperson-emails.csv', ['Salesperson Code', 'Salesperson Name', 'SAP Email', 'Notification Email', 'Enabled'],
            inFilter.map((r) => [r.slpCode, r.name, r.sapEmail ?? '', value(r).email, value(r).enabled ? 'Yes' : 'No']))} disabled={loading}>
            <Download className="h-4 w-4" /> Export CSV
          </button>
          {canManage && (
            <>
              <button className="btn-secondary" onClick={() => file.current?.click()}><Upload className="h-4 w-4" /> Import CSV</button>
              <input ref={file} type="file" accept=".csv,text/csv" className="hidden" onChange={(e) => { const f = e.target.files?.[0]; e.target.value = ''; if (f) importCsv(f); }} />
              <button className="btn-primary" disabled={saving || changed.length === 0 || changed.some(problem)} onClick={save}>
                {saving ? 'Saving…' : `Save changes${changed.length ? ` (${changed.length})` : ''}`}
              </button>
            </>
          )}
        </div>
      </div>
      {saveError && <p role="alert" className="text-sm text-danger">{saveError}</p>}
      {hiddenChanges > 0 && (
        <p role="status" className="text-sm text-warning">
          {hiddenChanges} unsaved change(s) are on inactive salespersons that are hidden. Save changes includes them; turn on Show All to review.
        </p>
      )}
      <div className="card p-0 overflow-hidden">
        <div className="overflow-x-auto">
          <table className="w-full text-sm">
            <thead>
              <tr className="text-left text-xs uppercase tracking-wide text-ink-tertiary border-b border-border">
                {['Code', 'Salesperson', 'SAP email', 'Notification email', 'Enabled'].map((h) => <th key={h} className="px-3 py-2.5 font-medium whitespace-nowrap">{h}</th>)}
              </tr>
            </thead>
            <tbody>
              {visible.length === 0 ? (
                <tr><td colSpan={5}><EmptyState message={term ? 'No salesperson matches the search.' : showAll ? 'No salespersons found in SAP.' : 'No active salespersons found in SAP.'} /></td></tr>
              ) : visible.map((r) => (
                <tr key={r.slpCode} className="border-b border-border last:border-0 align-top">
                  <td className="px-3 py-2.5">{r.slpCode}</td>
                  <td className="px-3 py-2.5 text-ink-primary">{r.name}{!r.activeInSap && <span className="badge-neutral ml-2">Inactive in SAP</span>}</td>
                  <td className="px-3 py-2.5 text-ink-secondary">{r.sapEmail ?? '—'}</td>
                  <td className="px-3 py-2 min-w-[16rem]">
                    <input className="input-field" type="email" aria-label={`Notification email for ${r.name}`} disabled={!canManage} value={value(r).email} onChange={(e) => edit(r, { email: e.target.value })} />
                    {problem(r) && <span className="block text-xs text-danger mt-1">{problem(r)}</span>}
                  </td>
                  <td className="px-3 py-3">
                    <input type="checkbox" className="h-4 w-4 accent-brand-600" aria-label={`Notifications for ${r.name}`} disabled={!canManage} checked={value(r).enabled} onChange={(e) => edit(r, { enabled: e.target.checked })} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        <Pagination page={current} totalPages={pages} onPageChange={setPage} />
      </div>
    </div>
  );
}
