import { useState } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { Copy, Lock, Pencil } from 'lucide-react';
import Pagination from '../../../components/Pagination';
import { EmptyState, ErrorState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { day, PageHeader, useDebounced, useLoad, qty, Note } from '../shared';
import { TableSkeletonRows } from '../ui';
import { StatusPill } from '../masters/parts';
import { boms, type BomSummary } from '../bom/api';

const link = (b: BomSummary) => (b.source === 'SAP' ? `/ppc/bom/sap/${encodeURIComponent(b.code)}` : `/ppc/bom/portal/${b.id}`);

export default function PpcBomList() {
  const { canCreate } = usePermissions();
  const toast = useToast();
  const navigate = useNavigate();
  const [search, setSearch] = useState('');
  const [source, setSource] = useState('');
  const [status, setStatus] = useState('');
  const [page, setPage] = useState(1);
  const [busy, setBusy] = useState(false);
  const query = useDebounced({ search, source, status, page, pageSize: 25 });
  const { data, error, loading, reload } = useLoad(() => boms.list(query), JSON.stringify(query));

  async function copy(b: BomSummary) {
    setBusy(true);
    try {
      const draft = await boms.duplicate(b.source, b.code, b.source === 'Portal' ? b.versionNo : undefined);
      toast.show({ variant: 'success', title: 'Copied', description: `${draft.reference} is a new draft in the portal. ${b.source === 'SAP' ? 'SAP was not changed.' : ''}` });
      navigate(`/ppc/bom/portal/${draft.id}`);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not copied', description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="space-y-4">
      <PageHeader title="Bills of Material" subtitle="SAP BOMs are read from SAP and cannot be changed here. Portal BOMs are made and versioned in the portal and are never written to SAP.">
        {canCreate && <Link className="btn-primary" to="/ppc/bom/new">New portal BOM</Link>}
      </PageHeader>
      <Note>Work orders can be made from either kind. A work order keeps its own copy of the BOM it was made from.</Note>
      <div className="panel p-3 flex flex-wrap gap-3">
        <input className="ctl w-64" placeholder="Search BOM, item or name" aria-label="Search BOMs" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
        <select className="ctl" aria-label="Owner" value={source} onChange={(e) => { setSource(e.target.value); setPage(1); }}>
          <option value="">SAP and portal</option><option value="Portal">Portal only</option><option value="SAP">SAP only</option>
        </select>
        <select className="ctl" aria-label="Status" value={status} onChange={(e) => { setStatus(e.target.value); setPage(1); }}>
          <option value="">Not archived</option>{['Draft', 'Active', 'Inactive', 'Archived'].map((s) => <option key={s}>{s}</option>)}
        </select>
      </div>
      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <div className="overflow-x-auto">
            <table className="sheet" data-table="boms">
              <thead><tr><th>BOM</th><th>Status</th><th>Owner</th><th>Item</th><th className="num">Base qty</th><th className="num">Components</th><th className="num">Operations</th><th>Effective</th><th /></tr></thead>
              <tbody>
                {loading ? <TableSkeletonRows columns={9} /> : !data?.items.length ? <tr><td colSpan={9}><EmptyState message="No BOMs found." /></td></tr> : data.items.map((b) => (
                  <tr key={`${b.source}:${b.code}:${b.versionNo}`} className="border-b border-border hover:bg-surface-tertiary/60" data-bom={b.code}>
                    <td className="px-3 py-2">
                      <Link className="font-medium text-brand-600 dark:text-brand-400 hover:underline" to={link(b)}>{b.source === 'SAP' ? b.code : `${b.code} v${b.versionNo}`}</Link>
                      {b.isDefault && <span className="badge-info ml-2">Default</span>}
                    </td>
                    <td className="px-3 whitespace-nowrap"><StatusPill status={b.status} /></td>
                    <td className="px-3">{b.source === 'SAP' ? <span className="inline-flex items-center gap-1 text-xs text-ink-secondary"><Lock className="h-3 w-3" />SAP, read only</span> : <span className="inline-flex items-center gap-1 text-xs text-ink-secondary"><Pencil className="h-3 w-3" />Portal</span>}</td>
                    <td className="px-3">{b.itemCode}<div className="text-xs text-ink-tertiary">{b.itemName}</div></td>
                    <td className="px-3 num tabular-nums">{qty.format(b.quantity)} {b.uom}</td>
                    <td className="px-3 num tabular-nums">{b.components}</td><td className="px-3 num tabular-nums">{b.source === 'SAP' ? '—' : b.operations}</td>
                    <td className="px-3 text-xs">{b.source === 'SAP' ? '—' : `${day(b.effectiveFrom)} to ${day(b.effectiveTo)}`}</td>
                    <td className="px-3 text-right">{canCreate && <button className="btn-ghost btn-compact" disabled={busy} onClick={() => copy(b)} title={b.source === 'SAP' ? 'Copy into the portal as an editable draft' : 'Copy as a new BOM'}><Copy className="h-4 w-4" /> Copy</button>}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {data && <Pagination page={data.page} totalPages={data.totalPages} onPageChange={setPage} />}
        </div>
      )}
    </div>
  );
}
