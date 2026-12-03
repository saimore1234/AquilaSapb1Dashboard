import { useState } from 'react';
import { Link } from 'react-router-dom';
import { Plus, Trash2 } from 'lucide-react';
import Pagination from '../../../components/Pagination';
import { EmptyState, ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { apiClient } from '../../../api/client';
import { errorText } from '../api';
import { day, Field, Note, PageHeader, qty, useDebounced, useLoad } from '../shared';
import { TableSkeletonRows } from '../ui';
import { execution, type QualityTemplate, type WorkOrder } from '../execution/api';
import { Quality, ScrapRework } from '../execution/panels';
import WorkOrderPicker from '../execution/picker';
import { insight } from '../insight/api';
import { StatusBadge } from '../kit/status';
import { docNumber } from '../kit/links';
import { fmt } from '../kit/table';

interface ParamRow { key: number; name: string; paramType: 'Numeric' | 'PassFail'; min: string; max: string; target: string; unit: string }
let nextKey = 1;
const blank = (): ParamRow => ({ key: nextKey++, name: '', paramType: 'Numeric', min: '', max: '', target: '', unit: '' });
const n = (v: string) => (v.trim() === '' ? null : Number(v));

/** Quality inspection templates: the master that inspections are made from. */
export function PpcQualityTemplates() {
  const { canCreate, canEdit } = usePermissions();
  const toast = useToast();
  const [round, setRound] = useState(0);
  const list = useLoad(() => execution.templates({ pageSize: 100 }), `qt:${round}`);
  const [editing, setEditing] = useState<'new' | QualityTemplate | null>(null);
  const [code, setCode] = useState('');
  const [name, setName] = useState('');
  const [type, setType] = useState<'Incoming' | 'InProcess' | 'Final'>('InProcess');
  const [rows, setRows] = useState<ParamRow[]>([blank()]);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function open(t: 'new' | QualityTemplate) {
    setError(null);
    if (t === 'new') { setCode(''); setName(''); setType('InProcess'); setRows([blank()]); setEditing('new'); return; }
    const full = await execution.template(t.id);
    setCode(full.code); setName(full.name); setType(full.inspectionType);
    setRows(full.params.map((p) => ({ key: nextKey++, name: p.name, paramType: p.paramType, min: p.minValue == null ? '' : String(p.minValue), max: p.maxValue == null ? '' : String(p.maxValue), target: p.targetValue == null ? '' : String(p.targetValue), unit: p.unit ?? '' })));
    setEditing(full);
  }

  async function save(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    const body = { code, name, inspectionType: type, version: editing && editing !== 'new' ? editing.version : 0, params: rows.map((r) => ({ name: r.name, paramType: r.paramType, minValue: r.paramType === 'Numeric' ? n(r.min) : null, maxValue: r.paramType === 'Numeric' ? n(r.max) : null, targetValue: r.paramType === 'Numeric' ? n(r.target) : null, unit: r.unit || null })) };
    try {
      if (editing === 'new') await apiClient.post('/ppc/quality/templates', body); else await apiClient.put(`/ppc/quality/templates/${(editing as QualityTemplate).id}`, body);
      toast.show({ variant: 'success', title: 'Template saved' });
      setEditing(null);
      setRound((r) => r + 1);
    } catch (err) {
      setError(errorText(err));
    } finally {
      setBusy(false);
    }
  }

  async function toggle(t: QualityTemplate) {
    try {
      await apiClient.put(`/ppc/quality/templates/${t.id}/status`, { to: t.status === 'Active' ? 'Inactive' : 'Active', version: t.version });
      setRound((r) => r + 1);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not changed', description: errorText(err) });
    }
  }

  return (
    <div className="space-y-4">
      <PageHeader title="Quality Inspection Templates" subtitle="What to check, with its limits. A numeric parameter passes between its minimum and maximum; a pass/fail one passes when the inspector says so.">
        {canCreate && <button className="btn-primary" onClick={() => void open('new')}>New template</button>}
      </PageHeader>
      {list.error ? <div className="card"><ErrorState message={list.error} onRetry={list.reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <table className="sheet" data-table="quality-templates">
            <thead><tr><th>Code</th><th>Name</th><th>Type</th><th>Parameters</th><th>Status</th><th /></tr></thead>
            <tbody>
              {list.loading && !list.data ? <TableSkeletonRows columns={6} /> : !list.data?.items.length ? <tr><td colSpan={6}><EmptyState message="No templates yet." /></td></tr> : list.data.items.map((t) => (
                <tr key={t.id} className="border-b border-border" data-template={t.code}>
                  <td className="px-3 py-2 font-medium">{t.code}</td><td className="px-3">{t.name}</td><td className="px-3">{t.inspectionType}</td><td className="px-3 tabular-nums">{t.parameters}</td>
                  <td className="px-3"><span className={t.status === 'Active' ? 'badge-success' : 'badge-neutral'}>{t.status}</span></td>
                  <td className="px-3 space-x-1">{canEdit && <><button className="btn-ghost !py-1" onClick={() => void open(t)}>Edit</button><button className="btn-ghost !py-1" onClick={() => void toggle(t)}>{t.status === 'Active' ? 'Retire' : 'Activate'}</button></>}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {editing && (
        <div role="dialog" aria-label="Quality template" className="fixed inset-0 z-40 flex items-start justify-center overflow-auto bg-black/40 py-10" onClick={() => setEditing(null)}>
          <form className="card w-full max-w-3xl space-y-3" onClick={(e) => e.stopPropagation()} onSubmit={save}>
            <h2 className="font-semibold text-ink-primary">{editing === 'new' ? 'New template' : `Edit ${editing.code}`}</h2>
            <div className="grid gap-3 sm:grid-cols-3">
              <Field label="Code"><input className="ctl w-full" aria-label="Template code" maxLength={20} disabled={editing !== 'new'} value={code} onChange={(e) => setCode(e.target.value)} /></Field>
              <Field label="Name"><input className="ctl w-full" aria-label="Template name" maxLength={100} value={name} onChange={(e) => setName(e.target.value)} /></Field>
              <Field label="Inspects"><select className="ctl w-full" aria-label="Inspection type" value={type} onChange={(e) => setType(e.target.value as typeof type)}><option value="Incoming">Incoming material</option><option value="InProcess">An operation (in process)</option><option value="Final">The finished item</option></select></Field>
            </div>
            <table className="sheet"><thead><tr><th>Parameter</th><th>Kind</th><th>Min</th><th>Target</th><th>Max</th><th>Unit</th><th /></tr></thead>
              <tbody>{rows.map((r, i) => (
                <tr key={r.key} className="border-b border-border">
                  <td className="px-2 py-1"><input className="ctl w-40" aria-label={`Parameter ${i + 1}`} value={r.name} onChange={(e) => setRows(rows.map((x) => (x.key === r.key ? { ...x, name: e.target.value } : x)))} /></td>
                  <td className="px-2"><select className="ctl" aria-label={`Kind ${i + 1}`} value={r.paramType} onChange={(e) => setRows(rows.map((x) => (x.key === r.key ? { ...x, paramType: e.target.value as ParamRow['paramType'] } : x)))}><option value="Numeric">Measured</option><option value="PassFail">Pass / fail</option></select></td>
                  {(['min', 'target', 'max'] as const).map((f) => <td key={f} className="px-2"><input className="ctl w-20" type="number" step="any" aria-label={`${f} ${i + 1}`} disabled={r.paramType === 'PassFail'} value={r[f]} onChange={(e) => setRows(rows.map((x) => (x.key === r.key ? { ...x, [f]: e.target.value } : x)))} /></td>)}
                  <td className="px-2"><input className="ctl w-16" aria-label={`Unit ${i + 1}`} disabled={r.paramType === 'PassFail'} value={r.unit} onChange={(e) => setRows(rows.map((x) => (x.key === r.key ? { ...x, unit: e.target.value } : x)))} /></td>
                  <td className="px-2"><button type="button" className="btn-ghost btn-compact" aria-label={`Remove parameter ${i + 1}`} onClick={() => setRows(rows.filter((x) => x.key !== r.key))}><Trash2 className="h-4 w-4" /></button></td>
                </tr>))}</tbody></table>
            <button type="button" className="btn-secondary" onClick={() => setRows([...rows, blank()])}><Plus className="h-4 w-4" /> Add parameter</button>
            {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
            <div className="flex justify-end gap-2"><button type="button" className="btn-secondary" onClick={() => setEditing(null)}>Cancel</button><button className="btn-primary" disabled={busy || !code.trim() || !name.trim() || rows.some((r) => !r.name.trim())}>{busy ? 'Saving…' : 'Save template'}</button></div>
          </form>
        </div>
      )}
    </div>
  );
}

function usePerms() {
  const p = usePermissions();
  return { canCreate: p.canCreate, canEdit: p.canEdit, canApprove: p.canApprove };
}

/** Inspections of every work order, with the results of each, and the form to record a new one. */
export function PpcInspections() {
  const perms = usePerms();
  const [status, setStatus] = useState('');
  const [type, setType] = useState('');
  const [page, setPage] = useState(1);
  const [order, setOrder] = useState<WorkOrder | null>(null);
  const [round, setRound] = useState(0);
  const [open, setOpen] = useState<number | null>(null);
  const query = useDebounced({ status, type, page, pageSize: 25 });
  const { data, error, loading, reload } = useLoad(() => insight.inspections(query), `inspections:${JSON.stringify(query)}:${round}`);
  return (
    <div className="space-y-4">
      <PageHeader title="Quality Inspection" subtitle="Inspections of materials, operations and finished goods. A step marked for quality cannot be completed until its latest inspection has passed." />
      {perms.canCreate && (
        <div className="card space-y-3" data-section="new-inspection">
          <h2 className="font-semibold text-ink-primary">Record an inspection</h2>
          <WorkOrderPicker onPick={setOrder} statuses={['Released', 'InProgress', 'OnHold', 'Completed']} refreshKey={round} />
          {order && <Quality key={order.id} order={order} live perms={perms} onChanged={() => { setRound((r) => r + 1); reload(); }} />}
        </div>
      )}
      <div className="panel p-3 flex flex-wrap gap-3">
        <select className="ctl" aria-label="Result" value={status} onChange={(e) => { setStatus(e.target.value); setPage(1); }}><option value="">Passed and failed</option><option>Passed</option><option>Failed</option></select>
        <select className="ctl" aria-label="Inspection type" value={type} onChange={(e) => { setType(e.target.value); setPage(1); }}><option value="">All types</option><option>Incoming</option><option>InProcess</option><option>Final</option></select>
      </div>
      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <table className="sheet" data-table="inspection-register">
            <thead><tr><th>Inspection</th><th>Result</th><th>Work order</th><th>Type</th><th>Item</th><th className="num">Sample</th><th>Inspector</th><th>When</th></tr></thead>
            <tbody>
              {loading && !data ? <TableSkeletonRows columns={8} /> : !data?.items.length ? <tr><td colSpan={8}><EmptyState message="No inspections yet." /></td></tr> : data.items.map((i) => (
                <>
                  <tr key={i.id} className="border-b border-border cursor-pointer hover:bg-surface-tertiary/60" onClick={() => setOpen(open === i.id ? null : i.id)} data-inspection={i.id}>
                    <td className="px-3 py-1.5 whitespace-nowrap"><Link className="font-medium text-brand-600 hover:underline" to={`/ppc/quality/inspections/${i.id}`}>{i.number}</Link><div className="text-xs text-ink-tertiary">{i.templateName}</div></td>
                    <td className="px-3 whitespace-nowrap"><StatusBadge status={i.status} /></td><td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${Number(i.workOrderNumber.slice(3))}`}>{i.workOrderNumber}</Link></td>
                    <td className="px-3">{i.inspectionType}</td><td className="px-3">{i.itemCode}</td><td className="px-3 num tabular-nums">{qty.format(i.sampleQty)}</td>
                    <td className="px-3">{i.inspectorName}</td><td className="px-3">{day(i.inspectedAt)}</td>
                  </tr>
                  {open === i.id && <tr key={`${i.id}-r`}><td colSpan={8} className="px-6 py-2 bg-surface-secondary/50"><InspectionResults id={i.id} /></td></tr>}
                </>
              ))}
            </tbody>
          </table>
          {data && <Pagination page={data.page} totalPages={data.totalPages} onPageChange={setPage} />}
        </div>
      )}
    </div>
  );
}

function InspectionResults({ id }: { id: number }) {
  const r = useLoad(async () => (await apiClient.get<{ data: { results: { paramName: string; paramType: string; targetValue: number | null; minValue: number | null; maxValue: number | null; unit: string | null; actualValue: number | null; passed: boolean }[] } }>(`/ppc/quality/inspections/${id}`)).data.data.results, `inspection-results:${id}`);
  if (r.loading) return <LoadingState />;
  return (
    <table className="sheet" data-table="inspection-results"><thead><tr><th>Parameter</th><th>Limits</th><th>Measured</th><th>Result</th></tr></thead>
      <tbody>{(r.data ?? []).map((x) => <tr key={x.paramName} className="border-b border-border"><td className="px-3 py-1">{x.paramName}</td><td className="px-3 text-xs">{x.paramType === 'Numeric' ? `${x.minValue ?? '…'} to ${x.maxValue ?? '…'} ${x.unit ?? ''}` : 'pass / fail'}</td><td className="px-3 tabular-nums">{x.actualValue ?? '—'}</td><td className="px-3"><span className={x.passed ? 'badge-success' : 'badge-danger'}>{x.passed ? 'Pass' : 'Fail'}</span></td></tr>)}</tbody></table>
  );
}

/** Scrap entries across work orders, with the form to scrap against a chosen one (also shows the rejected-unit pool). */
export function PpcScrapRegister() {
  const perms = usePerms();
  const [page, setPage] = useState(1);
  const [order, setOrder] = useState<WorkOrder | null>(null);
  const [round, setRound] = useState(0);
  const { data, error, loading, reload } = useLoad(() => insight.scrap({ page, pageSize: 25 }), `scrap-register:${page}:${round}`);
  return (
    <div className="space-y-4">
      <PageHeader title="Scrap Entry" subtitle="Rejected units and material lost at an operation. Every rejected unit is scrapped or sent to rework once.">
        <Link className="btn-secondary" to="/ppc/reports?report=scrap">Scrap report</Link>
      </PageHeader>
      {perms.canCreate && (
        <div className="card space-y-3" data-section="new-scrap">
          <h2 className="font-semibold text-ink-primary">Record scrap or rework</h2>
          <WorkOrderPicker onPick={setOrder} statuses={['Released', 'InProgress', 'OnHold', 'Completed']} refreshKey={round} />
          {order && <ScrapRework key={order.id} order={order} live perms={perms} onChanged={() => { setRound((r) => r + 1); reload(); }} />}
        </div>
      )}
      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <table className="sheet" data-table="scrap-register">
            <thead><tr><th>Scrap entry</th><th>Status</th><th>Date</th><th>Work order</th><th>Kind</th><th>Item</th><th className="num">Quantity</th><th>Reason</th><th className="num">Value</th><th>SAP</th></tr></thead>
            <tbody>
              {loading && !data ? <TableSkeletonRows columns={10} /> : !data?.items.length ? <tr><td colSpan={10}><EmptyState message="No scrap has been recorded." /></td></tr> : data.items.map((s) => (
                <tr key={s.id} className={`border-b border-border ${s.status === 'Reversed' ? 'line-through text-ink-tertiary' : ''}`}>
                  <td className="px-3 py-1.5 whitespace-nowrap"><Link className="font-medium text-brand-600 hover:underline" to={`/ppc/quality/scrap/${s.id}`}>{docNumber('SE', s.id)}</Link></td><td className="px-3 whitespace-nowrap"><StatusBadge status={s.status} /></td><td className="px-3">{day(s.scrapDate)}</td><td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${Number((s as unknown as { workOrderId: number }).workOrderId)}`}>{(s as unknown as { workOrderNumber: string }).workOrderNumber}</Link></td>
                  <td className="px-3">{s.kind}</td><td className="px-3">{s.itemCode}</td><td className="px-3 num tabular-nums">{qty.format(s.quantity)}</td><td className="px-3">{s.reason}</td><td className="px-3 num tabular-nums">{s.amount ? fmt.money(s.amount) : '—'}</td><td className="px-3">{s.sapStatus === 'Posted' ? 'Posted' : 'Not posted'}</td>
                </tr>
              ))}
            </tbody>
          </table>
          {data && <Pagination page={data.page} totalPages={data.totalPages} onPageChange={setPage} />}
        </div>
      )}
    </div>
  );
}

/** Rework orders across work orders: who is being recovered, and how many units came back. */
export function PpcReworkRegister() {
  const perms = usePerms();
  const [status, setStatus] = useState('');
  const [page, setPage] = useState(1);
  const [order, setOrder] = useState<WorkOrder | null>(null);
  const [round, setRound] = useState(0);
  const { data, error, loading, reload } = useLoad(() => insight.rework({ status, page, pageSize: 25 }), `rework-register:${status}:${page}:${round}`);
  return (
    <div className="space-y-4">
      <PageHeader title="Rework Orders" subtitle="Rejected units sent back for repair. Completing a rework order accounts for every unit; recovered units count as good output.">
        <Link className="btn-secondary" to="/ppc/reports?report=rework">Rework report</Link>
      </PageHeader>
      {perms.canCreate && (
        <div className="card space-y-3" data-section="new-rework">
          <h2 className="font-semibold text-ink-primary">Create or progress rework</h2>
          <WorkOrderPicker onPick={setOrder} statuses={['Released', 'InProgress', 'OnHold', 'Completed']} refreshKey={round} />
          {order && <ScrapRework key={order.id} order={order} live perms={perms} onChanged={() => { setRound((r) => r + 1); reload(); }} />}
        </div>
      )}
      <div className="panel p-3"><select className="ctl" aria-label="Status" value={status} onChange={(e) => { setStatus(e.target.value); setPage(1); }}><option value="">All statuses</option>{['Draft', 'InProgress', 'Completed', 'Cancelled'].map((s) => <option key={s}>{s}</option>)}</select></div>
      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <table className="sheet" data-table="rework-register">
            <thead><tr><th>Rework</th><th>Status</th><th>Work order</th><th>Item</th><th className="num">Units</th><th className="num">Recovered</th><th className="num">Scrapped</th><th>Reason</th></tr></thead>
            <tbody>
              {loading && !data ? <TableSkeletonRows columns={8} /> : !data?.items.length ? <tr><td colSpan={8}><EmptyState message="No rework orders." /></td></tr> : data.items.map((w) => (
                <tr key={w.id} className="border-b border-border">
                  <td className="px-3 py-1.5 whitespace-nowrap"><Link className="font-medium text-brand-600 hover:underline" to={`/ppc/quality/rework/${w.id}`}>{w.number}</Link></td><td className="px-3 whitespace-nowrap"><StatusBadge status={w.status} /></td><td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${Number((w as unknown as { workOrderId: number }).workOrderId)}`}>{(w as unknown as { workOrderNumber: string }).workOrderNumber}</Link></td>
                  <td className="px-3">{w.itemCode}</td><td className="px-3 num tabular-nums">{qty.format(w.quantity)}</td><td className="px-3 num tabular-nums">{qty.format(w.goodQty)}</td><td className="px-3 num tabular-nums">{qty.format(w.scrapQty)}</td><td className="px-3">{w.reason}</td>
                </tr>
              ))}
            </tbody>
          </table>
          {data && <Pagination page={data.page} totalPages={data.totalPages} onPageChange={setPage} />}
        </div>
      )}
      <Note>Rework orders do not have operations, materials or job cards of their own yet; they track the units and the outcome.</Note>
    </div>
  );
}
