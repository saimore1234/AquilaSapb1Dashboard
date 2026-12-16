import { useCallback, useEffect, useState } from 'react';
import Tabs from '../../components/ui/Tabs';
import Modal from '../../components/ui/Modal';
import { useAuth } from '../../context/AuthContext';
import {
  createPortalSeries, getSapSeries, getSeriesAudit, getSeriesDocTypes, listPortalSeries, previewPortalSeries, setPortalSeriesActive, setPortalSeriesDefault, updatePortalSeries,
  type PortalSeries, type PortalSeriesInput, type SapSeriesList, type SeriesAudit, type SeriesDocType
} from '../../api/series';

const errText = (e: unknown) => (e as { response?: { data?: { message?: string } }; message?: string })?.response?.data?.message ?? (e as Error)?.message ?? 'Something went wrong.';
const blank = (docType: string): PortalSeriesInput => ({ docType, seriesCode: '', seriesName: '', prefix: '', separator: '-', startNumber: 1, numberLength: 6, isDefault: false, version: 0 });
const day = (v?: string | null) => (v ? v.slice(0, 10) : '');

function SapTab({ types }: { types: SeriesDocType[] }) {
  const sapTypes = types.filter((t) => t.source === 'SAP');
  const [docType, setDocType] = useState(sapTypes[0]?.code ?? '');
  const [data, setData] = useState<SapSeriesList | null>(null);
  const [error, setError] = useState('');
  useEffect(() => {
    if (!docType) return;
    setData(null); setError('');
    getSapSeries(docType).then(setData).catch((e) => setError(errText(e)));
  }, [docType]);
  return (
    <div className="space-y-3">
      <div className="card text-sm" role="note">
        <strong>SAP-owned numbering.</strong> {data?.capability ?? 'These series live in SAP Business One. The portal can read them and pick one when creating a document; it cannot create, edit or lock them.'}
      </div>
      <label className="text-sm text-ink-secondary">Document type{' '}
        <select className="input-field ml-2 w-auto" value={docType} onChange={(e) => setDocType(e.target.value)} aria-label="SAP document type">
          {sapTypes.map((t) => <option key={t.code} value={t.code}>{t.label}</option>)}
        </select>
      </label>
      {error && <div className="card text-sm text-red-600">{error}</div>}
      <div className="card p-0 overflow-x-auto">
        <table className="w-full text-sm">
          <thead><tr className="text-left text-ink-secondary"><th className="p-2">Series</th><th className="p-2">Name</th><th className="p-2">Prefix</th><th className="p-2 text-right">Next no.</th><th className="p-2">Status</th><th className="p-2">Default</th></tr></thead>
          <tbody>
            {data?.series.map((s) => (
              <tr key={s.series} className="border-t border-border">
                <td className="p-2">{s.series}</td><td className="p-2">{s.seriesName}</td><td className="p-2">{s.prefix ?? '—'}</td>
                <td className="p-2 text-right">{s.nextNumber}</td>
                <td className="p-2">{s.locked ? 'Locked' : s.isManual ? 'Manual' : 'Open'}</td>
                <td className="p-2">{s.isDefault ? 'Default' : ''}</td>
              </tr>
            ))}
            {data && !data.series.length && <tr><td className="p-3 text-ink-secondary" colSpan={6}>SAP has no series for this document type.</td></tr>}
          </tbody>
        </table>
      </div>
    </div>
  );
}

function PortalTab({ types }: { types: SeriesDocType[] }) {
  const { hasPermission } = useAuth();
  const can = (a: string) => hasPermission('Series', undefined, a);
  const portalTypes = types.filter((t) => t.source === 'Portal');
  const [rows, setRows] = useState<PortalSeries[]>([]);
  const [docType, setDocType] = useState('');
  const [active, setActive] = useState('');
  const [search, setSearch] = useState('');
  const [error, setError] = useState('');
  const [editing, setEditing] = useState<(PortalSeriesInput & { id?: number; inUse?: boolean }) | null>(null);
  const [preview, setPreview] = useState('');
  const [audit, setAudit] = useState<SeriesAudit[] | null>(null);
  const [reload, setReload] = useState(0);

  useEffect(() => {
    listPortalSeries({ docType: docType || undefined, active: active === '' ? undefined : active === 'yes', search: search || undefined })
      .then((r) => { setRows(r); setError(''); }).catch((e) => setError(errText(e)));
  }, [docType, active, search, reload]);

  useEffect(() => {
    if (!editing) { setPreview(''); return; }
    const t = setTimeout(() => previewPortalSeries(editing).then((p) => setPreview(p.preview)).catch(() => setPreview('')), 200);
    return () => clearTimeout(t);
  }, [editing]);

  const act = useCallback(async (fn: () => Promise<unknown>) => { try { await fn(); setReload((n) => n + 1); setError(''); } catch (e) { setError(errText(e)); } }, []);
  const save = async () => {
    if (!editing) return;
    try {
      if (editing.id) await updatePortalSeries(editing.id, editing); else await createPortalSeries(editing);
      setEditing(null); setReload((n) => n + 1); setError('');
    } catch (e) { setError(errText(e)); }
  };
  const set = <K extends keyof PortalSeriesInput>(k: K, v: PortalSeriesInput[K]) => setEditing((p) => (p ? { ...p, [k]: v } : p));
  const typeLabel = (c: string) => types.find((t) => t.code === c)?.label ?? c;

  return (
    <div className="space-y-3">
      <div className="card text-sm" role="note">
        <strong>Portal-only numbering.</strong> These series number portal documents only. They are never written to SAP and are not shown as SAP series. Portal documents other than the BOM are numbered from their record id and are not configurable.
        <ul className="mt-1 list-disc pl-5 text-ink-secondary">{types.filter((t) => t.source === 'Portal' && !t.configurable).map((t) => <li key={t.code}>{t.label}: {t.note ?? 'derived, not configurable'}</li>)}</ul>
      </div>
      <div className="flex flex-wrap gap-2 items-center">
        <select className="input-field w-auto" aria-label="Document type filter" value={docType} onChange={(e) => setDocType(e.target.value)}>
          <option value="">All document types</option>{portalTypes.filter((t) => t.configurable).map((t) => <option key={t.code} value={t.code}>{t.label}</option>)}
        </select>
        <select className="input-field w-auto" aria-label="Status filter" value={active} onChange={(e) => setActive(e.target.value)}>
          <option value="">Any status</option><option value="yes">Active</option><option value="no">Inactive</option>
        </select>
        <input className="input-field w-auto" placeholder="Search code or name" value={search} onChange={(e) => setSearch(e.target.value)} />
        <button className="btn-secondary" onClick={() => getSeriesAudit().then(setAudit).catch((e) => setError(errText(e)))}>Audit log</button>
        {can('Create') && portalTypes.some((t) => t.configurable) && <button className="btn-primary ml-auto" onClick={() => setEditing(blank(portalTypes.find((t) => t.configurable)!.code))}>New series</button>}
      </div>
      {error && <div className="card text-sm text-red-600" role="alert">{error}</div>}
      <div className="card p-0 overflow-x-auto">
        <table className="w-full text-sm">
          <thead><tr className="text-left text-ink-secondary"><th className="p-2">Code</th><th className="p-2">Name</th><th className="p-2">Document</th><th className="p-2">Next number</th><th className="p-2">FY</th><th className="p-2">Status</th><th className="p-2">Actions</th></tr></thead>
          <tbody>
            {rows.map((r) => (
              <tr key={r.id} className="border-t border-border">
                <td className="p-2">{r.seriesCode}</td><td className="p-2">{r.seriesName}</td><td className="p-2">{typeLabel(r.docType)}</td>
                <td className="p-2">{r.preview}</td><td className="p-2">{r.financialYear ?? '—'}</td>
                <td className="p-2">{r.isActive ? 'Active' : 'Inactive'}{r.isDefault ? ' · Default' : ''}</td>
                <td className="p-2 space-x-2 whitespace-nowrap">
                  {can('Edit') && <button className="btn-secondary" onClick={() => setEditing({ ...r, effectiveFrom: day(r.effectiveFrom), effectiveTo: day(r.effectiveTo) })}>Edit</button>}
                  {can('Activate') && <button className="btn-secondary" onClick={() => act(() => setPortalSeriesActive(r.id, !r.isActive, r.version))}>{r.isActive ? 'Deactivate' : 'Activate'}</button>}
                  {can('SetDefault') && r.isActive && !r.isDefault && <button className="btn-secondary" onClick={() => act(() => setPortalSeriesDefault(r.id, r.version))}>Make default</button>}
                  <button className="btn-secondary" onClick={() => getSeriesAudit(r.id).then(setAudit).catch((e) => setError(errText(e)))}>History</button>
                </td>
              </tr>
            ))}
            {!rows.length && <tr><td className="p-3 text-ink-secondary" colSpan={7}>No portal series yet. Until one is active, portal documents keep their built-in numbering.</td></tr>}
          </tbody>
        </table>
      </div>

      <Modal open={!!editing} onClose={() => setEditing(null)} labelledBy="series-edit-title">
        {editing && (
          <div className="p-5 space-y-3 text-sm max-h-[85vh] overflow-y-auto">
            <h2 id="series-edit-title" className="text-lg font-semibold">{editing.id ? 'Edit series' : 'New series'}</h2>
            <div className="grid grid-cols-2 gap-3">
              <label>Document type<select className="input-field w-full" value={editing.docType} disabled={!!editing.id} onChange={(e) => set('docType', e.target.value)}>{portalTypes.filter((t) => t.configurable).map((t) => <option key={t.code} value={t.code}>{t.label}</option>)}</select></label>
              <label>Series code<input className="input-field w-full" value={editing.seriesCode} onChange={(e) => set('seriesCode', e.target.value)} /></label>
              <label className="col-span-2">Series name<input className="input-field w-full" value={editing.seriesName} onChange={(e) => set('seriesName', e.target.value)} /></label>
              <label>Prefix<input className="input-field w-full" value={editing.prefix ?? ''} disabled={!!editing.inUse} onChange={(e) => set('prefix', e.target.value)} /></label>
              <label>Separator<input className="input-field w-full" value={editing.separator ?? ''} disabled={!!editing.inUse} onChange={(e) => set('separator', e.target.value)} /></label>
              <label>Starting number<input type="number" className="input-field w-full" value={editing.startNumber} disabled={!!editing.inUse} onChange={(e) => set('startNumber', Number(e.target.value))} /></label>
              <label>Ending number<input type="number" className="input-field w-full" value={editing.endNumber ?? ''} onChange={(e) => set('endNumber', e.target.value ? Number(e.target.value) : null)} /></label>
              <label>Number length<input type="number" className="input-field w-full" value={editing.numberLength} disabled={!!editing.inUse} onChange={(e) => set('numberLength', Number(e.target.value))} /></label>
              <label>Financial year<input className="input-field w-full" value={editing.financialYear ?? ''} onChange={(e) => set('financialYear', e.target.value)} /></label>
              <label>Effective from<input type="date" className="input-field w-full" value={editing.effectiveFrom ?? ''} onChange={(e) => set('effectiveFrom', e.target.value || null)} /></label>
              <label>Effective to<input type="date" className="input-field w-full" value={editing.effectiveTo ?? ''} onChange={(e) => set('effectiveTo', e.target.value || null)} /></label>
              <label className="col-span-2">Remarks<input className="input-field w-full" value={editing.remarks ?? ''} onChange={(e) => set('remarks', e.target.value)} /></label>
              {!editing.id && can('SetDefault') && <label className="col-span-2"><input type="checkbox" checked={editing.isDefault} onChange={(e) => set('isDefault', e.target.checked)} /> Make this the default for the document type</label>}
            </div>
            <div className="card" aria-live="polite">Next number preview: <strong>{preview || '—'}</strong><div className="text-ink-secondary">Illustrative until a document is saved; another user may take it first.</div></div>
            {editing.inUse && <div className="text-ink-secondary">Numbers have already been issued, so prefix, separator, length and start cannot change.</div>}
            <div className="flex justify-end gap-2"><button className="btn-secondary" onClick={() => setEditing(null)}>Cancel</button><button className="btn-primary" onClick={save}>Save</button></div>
          </div>
        )}
      </Modal>
      <Modal open={!!audit} onClose={() => setAudit(null)}>
        <div className="p-5 text-sm space-y-2">
          <h2 className="text-lg font-semibold">Series audit</h2>
          <div className="max-h-[60vh] overflow-auto">
            <table className="w-full"><thead><tr className="text-left text-ink-secondary"><th className="p-1">When</th><th className="p-1">User</th><th className="p-1">Action</th><th className="p-1">Detail</th></tr></thead>
              <tbody>{audit?.map((a) => <tr key={a.id} className="border-t border-border"><td className="p-1">{a.at.slice(0, 19).replace('T', ' ')}</td><td className="p-1">{a.userName}</td><td className="p-1">{a.action}{a.succeeded ? '' : ' (failed)'}</td><td className="p-1">{a.detail}</td></tr>)}
                {audit && !audit.length && <tr><td className="p-2" colSpan={4}>Nothing recorded yet.</td></tr>}</tbody></table>
          </div>
          <div className="flex justify-end"><button className="btn-secondary" onClick={() => setAudit(null)}>Close</button></div>
        </div>
      </Modal>
    </div>
  );
}

export default function SeriesCreationPage() {
  const [types, setTypes] = useState<SeriesDocType[] | null>(null);
  const [error, setError] = useState('');
  useEffect(() => { getSeriesDocTypes().then(setTypes).catch((e) => setError(errText(e))); }, []);
  return (
    <div className="space-y-4">
      <div>
        <h1 className="text-xl sm:text-2xl font-semibold text-ink-primary">Series Creation</h1>
        <p className="text-sm text-ink-secondary mt-0.5">Document numbering. SAP documents are numbered by SAP; portal series number portal-only documents and never change SAP.</p>
      </div>
      {error && <div className="card text-sm text-red-600">{error}</div>}
      {types && <Tabs tabs={[{ key: 'sap', label: 'SAP series (read-only)', content: <SapTab types={types} /> }, { key: 'portal', label: 'Portal series', content: <PortalTab types={types} /> }]} />}
    </div>
  );
}
