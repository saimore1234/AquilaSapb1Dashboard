import { useEffect, useMemo, useState } from 'react';
import { Link, useLocation, useNavigate, useParams } from 'react-router-dom';
import { ChevronDown, Lock, Plus, Trash2 } from 'lucide-react';
import { useAuth } from '../../../context/AuthContext';
import { resolveRoute } from '../../../permissions/registry';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc } from '../api';
import { day, Field, Note, PageHeader, qty, useLoad } from '../shared';
import { masters } from '../masters/api';
import { StatusPill } from '../masters/parts';
import { boms, type BomDocument, type BomInput, type BomSource } from '../bom/api';
import ItemPicker from '../bom/ItemPicker';
import { CreateWorkOrderDialog } from '../bom/CreateWorkOrderDialog';
import { BomQuantityStrip, BomWorkOrders } from '../bom/BomWorkOrders';
import { execution } from '../execution/api';

const TABS = ['Overview', 'Items', 'Operations', 'Configuration', 'Costing', 'Work Orders', 'Instructions', 'Versions', 'History'] as const;
type Tab = (typeof TABS)[number];

interface LineRow { key: number; itemCode: string; itemName: string; uom: string; quantity: string; scrapPercent: string; warehouse: string; rate: string; operationSeq: string; remarks: string }
interface OpRow { key: number; sequence: string; operationId: string; workstationId: string; setupMinutes: string; runMinutes: string; batchSize: string; fixedTime: boolean; hourRate: string; mandatory: boolean; qualityCheck: boolean; allowOverlap: boolean; dependsOnSeq: string; instructions: string }
interface Form { itemCode: string; itemName: string; uom: string; quantity: string; effectiveFrom: string; effectiveTo: string; multiLevel: boolean; instructions: string; remarks: string; lines: LineRow[]; ops: OpRow[] }

let nextKey = 1;
const blankForm: Form = { itemCode: '', itemName: '', uom: '', quantity: '1', effectiveFrom: '', effectiveTo: '', multiLevel: false, instructions: '', remarks: '', lines: [], ops: [] };
const num = (v: string) => (v.trim() === '' ? NaN : Number(v));
const orNull = (v: string) => (v.trim() === '' ? null : Number(v));

function toForm(d: BomDocument): Form {
  return {
    itemCode: d.itemCode, itemName: d.itemName ?? '', uom: d.uom ?? '', quantity: String(d.quantity), effectiveFrom: d.effectiveFrom?.slice(0, 10) ?? '', effectiveTo: d.effectiveTo?.slice(0, 10) ?? '', multiLevel: d.multiLevel,
    instructions: d.instructions ?? '', remarks: d.remarks ?? '',
    lines: d.lines.map((l) => ({ key: nextKey++, itemCode: l.itemCode, itemName: l.itemName ?? '', uom: l.uom ?? '', quantity: String(l.quantity), scrapPercent: String(l.scrapPercent), warehouse: l.warehouse ?? '', rate: String(l.rate), operationSeq: l.operationSeq == null ? '' : String(l.operationSeq), remarks: l.remarks ?? '' })),
    ops: d.operations.map((o) => ({ key: nextKey++, sequence: String(o.sequence), operationId: String(o.operationId), workstationId: String(o.workstationId), setupMinutes: String(o.setupMinutes), runMinutes: String(o.runMinutes), batchSize: String(o.batchSize), fixedTime: !!o.fixedTime, hourRate: String(o.hourRate), mandatory: o.mandatory, qualityCheck: o.qualityCheck, allowOverlap: !!o.allowOverlap, dependsOnSeq: o.dependsOnSeq == null ? '' : String(o.dependsOnSeq), instructions: o.instructions ?? '' }))
  };
}

function problems(f: Form): string[] {
  const out: string[] = [];
  if (!f.itemCode) out.push('Choose the finished item.');
  if (!(num(f.quantity) > 0)) out.push('The BOM quantity must be above zero.');
  if (f.effectiveFrom && f.effectiveTo && f.effectiveFrom > f.effectiveTo) out.push('The BOM ends before it starts.');
  f.lines.forEach((l, i) => {
    if (!l.itemCode) out.push(`Component line ${i + 1}: choose an item.`);
    else if (l.itemCode === f.itemCode) out.push(`Component line ${i + 1}: an item cannot be a component of itself.`);
    if (!(num(l.quantity) > 0)) out.push(`Component ${l.itemCode || i + 1}: the quantity must be above zero.`);
    if (num(l.scrapPercent) < 0 || num(l.scrapPercent) >= 100) out.push(`Component ${l.itemCode || i + 1}: scrap must be from 0 up to 100 percent.`);
  });
  const seqs = f.ops.map((o) => o.sequence);
  f.ops.forEach((o, i) => {
    if (!(num(o.sequence) > 0)) out.push(`Operation row ${i + 1}: give a sequence number.`);
    else if (seqs.filter((s) => s === o.sequence).length > 1) out.push(`Operation sequence ${o.sequence} is used twice.`);
    if (!o.operationId) out.push(`Operation row ${i + 1}: choose an operation.`);
    if (o.dependsOnSeq && !(num(o.dependsOnSeq) < num(o.sequence) && seqs.includes(o.dependsOnSeq))) out.push(`Operation ${o.sequence} must depend on an earlier operation of this BOM.`);
  });
  f.lines.forEach((l) => { if (l.operationSeq && !seqs.includes(l.operationSeq)) out.push(`${l.itemCode}: operation ${l.operationSeq} is not on this BOM.`); });
  return out;
}

function toInput(f: Form, version: number): BomInput {
  return {
    itemCode: f.itemCode, quantity: Number(f.quantity), effectiveFrom: f.effectiveFrom || null, effectiveTo: f.effectiveTo || null, multiLevel: f.multiLevel, instructions: f.instructions || null, remarks: f.remarks || null, version,
    lines: f.lines.map((l, i) => ({ lineNo: i + 1, itemCode: l.itemCode, quantity: Number(l.quantity), scrapPercent: Number(l.scrapPercent || 0), warehouse: l.warehouse || null, rate: orNull(l.rate), operationSeq: orNull(l.operationSeq), remarks: l.remarks || null })),
    operations: f.ops.map((o) => ({ sequence: Number(o.sequence), operationId: Number(o.operationId), workstationId: orNull(o.workstationId), setupMinutes: Number(o.setupMinutes || 0), runMinutes: Number(o.runMinutes || 0), batchSize: orNull(o.batchSize), fixedTime: o.fixedTime, hourRate: orNull(o.hourRate), mandatory: o.mandatory, qualityCheck: o.qualityCheck, allowOverlap: o.allowOverlap, dependsOnSeq: orNull(o.dependsOnSeq), instructions: o.instructions || null }))
  };
}

export default function PpcBomEditor() {
  const { id, code } = useParams();
  const { pathname } = useLocation();
  const navigate = useNavigate();
  const toast = useToast();
  const { canCreate, canEdit, canDelete } = usePermissions();
  const { hasPermission } = useAuth();
  const [createOpen, setCreateOpen] = useState(false);
  const [ordering, setOrdering] = useState(false);
  const isNew = pathname.endsWith('/new');
  const source: BomSource = pathname.includes('/sap/') ? 'SAP' : 'Portal';

  const loaded = useLoad<BomDocument | null>(() => (isNew ? Promise.resolve(null) : source === 'SAP' ? boms.get('SAP', code!) : boms.byId(Number(id))), `bom-doc:${pathname}`);
  const [form, setForm] = useState<Form>(blankForm);
  const [tab, setTab] = useState<Tab>('Overview');
  const [busy, setBusy] = useState(false);
  const [dirty, setDirty] = useState(false);
  const doc = loaded.data;
  const editable = isNew || !!doc?.editable;

  const operationsList = useLoad(() => masters.list('operations', { status: 'Active', pageSize: 500 }), 'bom-ops');
  const stations = useLoad(() => masters.list('workstations', { status: 'Active', pageSize: 500 }), 'bom-stations');
  const warehouses = useLoad(() => ppc.warehouses(), 'bom-warehouses');

  useEffect(() => { setForm(doc ? toForm(doc) : blankForm); setDirty(false); }, [doc]);
  const set = (patch: Partial<Form>) => { setForm((f) => ({ ...f, ...patch })); setDirty(true); };
  const setLine = (key: number, patch: Partial<LineRow>) => set({ lines: form.lines.map((l) => (l.key === key ? { ...l, ...patch } : l)) });
  const setOp = (key: number, patch: Partial<OpRow>) => set({ ops: form.ops.map((o) => (o.key === key ? { ...o, ...patch } : o)) });
  const issues = useMemo(() => problems(form), [form]);

  const costing = useLoad(() => (tab === 'Costing' && doc ? boms.costing(doc.source, doc.code, doc.source === 'Portal' ? doc.versionNo : undefined, Number(form.quantity) || undefined) : Promise.resolve(null)), `bom-cost:${doc?.id ?? doc?.code}:${doc?.version}:${tab}:${form.quantity}`);
  const versions = useLoad(() => (tab === 'Versions' && doc?.source === 'Portal' ? boms.versions(doc.code) : Promise.resolve(null)), `bom-versions:${doc?.code}:${tab}:${doc?.version}`);
  const history = useLoad(() => (tab === 'History' && doc?.id ? boms.history(doc.id) : Promise.resolve(null)), `bom-history:${doc?.id}:${tab}:${doc?.version}`);
  // the work orders made from this BOM (every version of a portal BOM) and their quantities
  const usage = useLoad(() => (doc ? execution.byBom(doc.source, doc.code) : Promise.resolve(null)), `bom-usage:${doc?.source}:${doc?.code}:${doc?.version}`);

  async function act<T>(label: string, work: () => Promise<T>, after?: (r: T) => void) {
    setBusy(true);
    try {
      const r = await work();
      toast.show({ variant: 'success', title: label });
      after?.(r);
    } catch (err) {
      toast.show({ variant: 'error', title: `${label} failed`, description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }

  const save = () => act('Saved', () => (isNew ? boms.create(toInput(form, 0)) : boms.update(doc!.id!, toInput(form, doc!.version))), (d) => { if (isNew) navigate(`/ppc/bom/portal/${d.id}`, { replace: true }); else loaded.reload(); });
  const status = (to: string, question: string) => { if (window.confirm(question)) void act(`BOM is now ${to}`, () => boms.setStatus(doc!.id!, to, doc!.version), () => loaded.reload()); };

  if (!isNew && loaded.loading) return <LoadingState />;
  if (!isNew && (loaded.error || !doc)) return <div className="card"><ErrorState message={loaded.error ?? 'BOM not found.'} onRetry={loaded.reload} /></div>;

  const sapOwned = doc?.source === 'SAP';
  const seqOptions = form.ops.map((o) => o.sequence).filter(Boolean);
  const ro = !editable || !(isNew ? canCreate : canEdit);
  const woRoute = resolveRoute('/ppc/work-orders');
  const canMakeOrder = !!woRoute && hasPermission(woRoute.module.key, woRoute.page?.key, 'Create');
  const today = new Date().toISOString().slice(0, 10);
  const orderBlock = !doc ? 'Save the BOM first.'
    : dirty ? 'Save your changes first.'
    : doc.status !== 'Active' ? `The BOM is ${doc.status.toLowerCase()}; only an active, approved BOM can make a work order.`
    : doc.effectiveFrom && doc.effectiveFrom.slice(0, 10) > today ? `The BOM is valid only from ${day(doc.effectiveFrom)}.`
    : doc.effectiveTo && doc.effectiveTo.slice(0, 10) < today ? `The BOM expired on ${day(doc.effectiveTo)}.`
    : doc.lines.length === 0 ? 'The BOM has no components.'
    : !canMakeOrder ? 'You do not have permission to create work orders.'
    : '';
  const toOrder = () => { setCreateOpen(false); setOrdering(true); };

  return (
    <div className="space-y-4">
      <PageHeader
        title={isNew ? 'New portal BOM' : sapOwned ? `SAP BOM ${doc!.code}` : `${doc!.code} version ${doc!.versionNo}`}
        subtitle={isNew ? 'A portal BOM lives in the portal only. It is never written to SAP.' : <span className="inline-flex flex-wrap items-center gap-2"><StatusPill status={doc!.status} />{doc!.isDefault && <span className="badge-info">Default for {doc!.itemCode}</span>}<span>{doc!.itemCode} {doc!.itemName}</span></span>}>
        <Link className="btn-secondary" to="/ppc/bom">Back to BOMs</Link>
        {!isNew && doc && (
          <div className="relative" data-section="create-menu">
            <button type="button" className="btn-primary" aria-haspopup="menu" aria-expanded={createOpen} title={orderBlock || undefined} onClick={() => setCreateOpen((o) => !o)}>Create <ChevronDown className="h-4 w-4" /></button>
            {createOpen && (
              <div role="menu" className="absolute right-0 z-50 mt-1 w-72 rounded-lg border border-border bg-surface p-1 shadow-popover">
                <button role="menuitem" type="button" className="w-full rounded-md px-3 py-2 text-left text-sm hover:bg-surface-tertiary disabled:opacity-50 disabled:hover:bg-transparent" disabled={!!orderBlock} onClick={toOrder}>Work Order</button>
                {orderBlock && <p data-section="create-blocked" className="px-3 pb-2 text-xs text-ink-tertiary">{orderBlock}</p>}
              </div>
            )}
          </div>
        )}
        {sapOwned && canCreate && <button className="btn-primary" disabled={busy} onClick={() => act('Copied into the portal', () => boms.duplicate('SAP', doc!.code), (d) => navigate(`/ppc/bom/portal/${d.id}`))}>Copy into portal as draft</button>}
        {!sapOwned && doc && canCreate && <button className="btn-secondary" disabled={busy} onClick={() => act('Duplicated', () => boms.duplicate('Portal', doc.code, doc.versionNo), (d) => navigate(`/ppc/bom/portal/${d.id}`))}>Duplicate</button>}
        {!sapOwned && doc && canCreate && doc.status !== 'Draft' && doc.status !== 'Archived' && <button className="btn-secondary" disabled={busy} onClick={() => act('New version created', () => boms.newVersion(doc.code), (d) => navigate(`/ppc/bom/portal/${d.id}`))}>New version</button>}
        {!sapOwned && doc?.status === 'Active' && !doc.isDefault && canEdit && <button className="btn-secondary" disabled={busy} onClick={() => act('Default set', () => boms.setDefault(doc.id!, doc.version), () => loaded.reload())}>Make default</button>}
        {!sapOwned && doc?.status === 'Active' && canEdit && <button className="btn-secondary" disabled={busy} onClick={() => status('Inactive', 'Make this BOM inactive? Work orders already made from it keep their own copy.')}>Deactivate</button>}
        {!sapOwned && doc?.status === 'Inactive' && canEdit && <><button className="btn-secondary" disabled={busy} onClick={() => status('Active', 'Activate this version again?')}>Reactivate</button><button className="btn-secondary" disabled={busy} onClick={() => status('Archived', 'Archive this BOM? It will be hidden from the list.')}>Archive</button></>}
        {!sapOwned && doc?.status === 'Draft' && canEdit && <button className="btn-secondary" disabled={busy || dirty || issues.length > 0} title={dirty ? 'Save first' : issues[0]} onClick={() => status('Active', 'Activate this BOM? An older active version of it becomes inactive, and it cannot be edited afterwards.')}>Activate</button>}
        {!sapOwned && doc?.status === 'Draft' && canDelete && <button className="btn-secondary text-danger" disabled={busy} onClick={() => { if (window.confirm('Delete this draft BOM?')) void act('Deleted', () => boms.remove(doc.id!, doc.version), () => navigate('/ppc/bom')); }}>Delete</button>}
        {!ro && <button className="btn-primary" disabled={busy || issues.length > 0 || (!dirty && !isNew)} title={issues[0]} onClick={save}>{busy ? 'Saving…' : 'Save'}</button>}
      </PageHeader>

      {ordering && doc && (
        <CreateWorkOrderDialog bom={doc} onClose={() => setOrdering(false)}
          onCreated={(o) => { setOrdering(false); toast.show({ variant: 'success', title: `${o.number} created as a draft`, description: `${qty.format(o.quantity)} × ${o.itemCode}` }); navigate(`/ppc/work-orders/${o.id}`); }} />
      )}
      {!isNew && usage.data && usage.data.workOrderCount + usage.data.cancelledCount > 0 && <BomQuantityStrip usage={usage.data} />}
      {sapOwned && <Note><Lock className="inline h-3.5 w-3.5 mr-1" />This BOM belongs to SAP Business One and is shown as SAP has it. It cannot be changed here. Copy it into the portal to edit a version of your own.</Note>}
      {!isNew && doc && !sapOwned && doc.status !== 'Draft' && <Note>An {doc.status.toLowerCase()} BOM is not edited in place. Use New version to change it; the older version stays as it is.</Note>}
      {editable && issues.length > 0 && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger"><ul className="list-disc pl-5">{issues.slice(0, 4).map((m) => <li key={m}>{m}</li>)}</ul></div>}

      <div role="tablist" aria-label="BOM sections" className="panel p-1 flex flex-wrap gap-1">
        {TABS.map((t) => <button key={t} role="tab" aria-selected={tab === t} type="button" onClick={() => setTab(t)} className={`rounded-lg px-3 py-1.5 text-sm ${tab === t ? 'bg-brand-600 text-white' : 'text-ink-primary hover:bg-surface-tertiary'}`}>{t}{t === 'Items' ? ` (${form.lines.length})` : t === 'Operations' ? ` (${form.ops.length})` : t === 'Work Orders' && usage.data ? ` (${usage.data.workOrders.length})` : ''}</button>)}
      </div>

      {tab === 'Work Orders' && (isNew ? <Note>Save and activate the BOM, then use Create → Work Order.</Note> : <BomWorkOrders usage={usage.data ?? null} loading={usage.loading} error={usage.error} onRetry={usage.reload} />)}

      {tab === 'Overview' && (
        <div className="card grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <Field label="Finished item">
            <ItemPicker label="Finished item" value={form.itemCode} disabled={ro} onPick={(i) => set({ itemCode: i.itemCode, itemName: i.itemName ?? '', uom: i.uom ?? '' })} />
            {form.itemName && <div className="text-xs text-ink-tertiary mt-1">{form.itemName}</div>}
          </Field>
          <Field label={`BOM quantity${form.uom ? ` (${form.uom})` : ''}`}><input className="ctl w-full" aria-label="BOM quantity" type="number" min={0} step="any" disabled={ro} value={form.quantity} onChange={(e) => set({ quantity: e.target.value })} /></Field>
          <Field label="Effective from"><input className="ctl w-full" aria-label="Effective from" type="date" disabled={ro} value={form.effectiveFrom} onChange={(e) => set({ effectiveFrom: e.target.value })} /></Field>
          <Field label="Effective to"><input className="ctl w-full" aria-label="Effective to" type="date" disabled={ro} value={form.effectiveTo} onChange={(e) => set({ effectiveTo: e.target.value })} /></Field>
          {doc && <>
            <Field label="Owner"><div className="text-sm">{doc.source === 'SAP' ? 'SAP Business One (read only)' : 'Portal'}</div></Field>
            <Field label="Version"><div className="text-sm">{doc.source === 'SAP' ? '—' : `v${doc.versionNo}`}</div></Field>
            <Field label="Created"><div className="text-sm">{doc.createdBy ? `${doc.createdBy}, ${day(doc.createdAt)}` : '—'}</div></Field>
            <Field label="Last changed"><div className="text-sm">{doc.updatedBy ? `${doc.updatedBy}, ${day(doc.updatedAt)}` : '—'}</div></Field>
          </>}
        </div>
      )}

      {tab === 'Items' && (
        <div className="card p-0 overflow-x-auto" data-table="bom-items">
          <table className="sheet">
            <thead><tr><th>#</th><th className="min-w-[14rem]">Component</th><th>Quantity</th><th>Scrap %</th><th>Rate</th><th>Amount</th><th>Warehouse</th><th>Operation</th>{!ro && <th />}</tr></thead>
            <tbody>
              {form.lines.map((l, i) => {
                const amount = (num(l.quantity) || 0) * (num(l.rate) || 0) * (1 + (num(l.scrapPercent) || 0) / 100);
                return (
                  <tr key={l.key} className="border-b border-border align-top" data-line={i + 1}>
                    <td className="px-3 py-2">{i + 1}</td>
                    <td className="px-3 py-1.5"><ItemPicker label={`Component ${i + 1}`} value={l.itemCode} disabled={ro} onPick={(it) => setLine(l.key, { itemCode: it.itemCode, itemName: it.itemName ?? '', uom: it.uom ?? '' })} />{l.itemName && <div className="text-xs text-ink-tertiary mt-0.5">{l.itemName} · {l.uom}</div>}</td>
                    <td className="px-3"><input className="ctl w-24" aria-label={`Quantity ${i + 1}`} type="number" min={0} step="any" disabled={ro} value={l.quantity} onChange={(e) => setLine(l.key, { quantity: e.target.value })} /></td>
                    <td className="px-3"><input className="ctl w-20" aria-label={`Scrap ${i + 1}`} type="number" min={0} max={99.999} step="any" disabled={ro} value={l.scrapPercent} onChange={(e) => setLine(l.key, { scrapPercent: e.target.value })} /></td>
                    <td className="px-3"><input className="ctl w-24" aria-label={`Rate ${i + 1}`} type="number" min={0} step="any" disabled={ro} value={l.rate} onChange={(e) => setLine(l.key, { rate: e.target.value })} /></td>
                    <td className="px-3 tabular-nums py-2">{qty.format(amount)}</td>
                    <td className="px-3"><select className="ctl w-28" aria-label={`Warehouse ${i + 1}`} disabled={ro} value={l.warehouse} onChange={(e) => setLine(l.key, { warehouse: e.target.value })}><option value="">Default</option>{(warehouses.data ?? []).map((w) => <option key={w.code} value={w.code}>{w.code}</option>)}</select></td>
                    <td className="px-3"><select className="ctl w-24" aria-label={`Operation ${i + 1}`} disabled={ro} value={l.operationSeq} onChange={(e) => setLine(l.key, { operationSeq: e.target.value })}><option value="">Any</option>{seqOptions.map((s) => <option key={s} value={s}>{s}</option>)}</select></td>
                    {!ro && <td className="px-3"><button type="button" className="btn-ghost btn-compact" aria-label={`Remove component ${i + 1}`} onClick={() => set({ lines: form.lines.filter((x) => x.key !== l.key) })}><Trash2 className="h-4 w-4" /></button></td>}
                  </tr>
                );
              })}
              {form.lines.length === 0 && <tr><td colSpan={9} className="px-3 py-6 text-center text-sm text-ink-tertiary">No components yet.</td></tr>}
            </tbody>
          </table>
          {!ro && <div className="p-3"><button type="button" className="btn-secondary" onClick={() => set({ lines: [...form.lines, { key: nextKey++, itemCode: '', itemName: '', uom: '', quantity: '1', scrapPercent: '0', warehouse: '', rate: '', operationSeq: '', remarks: '' }] })}><Plus className="h-4 w-4" /> Add component</button></div>}
        </div>
      )}

      {tab === 'Operations' && (
        <div className="card p-0 overflow-x-auto" data-table="bom-operations">
          {sapOwned && <p className="px-4 py-3 text-sm text-ink-tertiary">SAP production BOMs carry no operations. A work order from this BOM takes its operations from a routing.</p>}
          {!sapOwned && <table className="sheet">
            <thead><tr><th>Seq</th><th>Operation</th><th>Workstation</th><th>Setup min</th><th>Run min / batch</th><th>Batch size</th><th title="ERPNext Fixed Time: setup and run are taken once, whatever the quantity">Fixed time</th><th>Hour rate</th><th>Mandatory</th><th>Quality</th><th title="Allow overlap: this operation may start on the units the previous operation has already handed over, before that operation is completed">Overlap</th><th>After seq</th>{!ro && <th />}</tr></thead>
            <tbody>
              {form.ops.map((o, i) => (
                <tr key={o.key} className="border-b border-border align-top" data-op={o.sequence}>
                  <td className="px-3 py-1.5"><input className="ctl w-16" aria-label={`Sequence ${i + 1}`} type="number" min={1} disabled={ro} value={o.sequence} onChange={(e) => setOp(o.key, { sequence: e.target.value })} /></td>
                  <td className="px-3"><select className="ctl w-40" aria-label={`Operation ${i + 1}`} disabled={ro} value={o.operationId} onChange={(e) => {
                    const row = operationsList.data?.items.find((x) => String(x.id) === e.target.value);
                    setOp(o.key, { operationId: e.target.value, workstationId: o.workstationId || (row?.defaultWorkstationId ? String(row.defaultWorkstationId) : ''), setupMinutes: o.setupMinutes === '0' && row?.setupTime ? String(row.setupTime) : o.setupMinutes, runMinutes: o.runMinutes === '0' && row?.runTime ? String(row.runTime) : o.runMinutes });
                  }}><option value="">Choose…</option>{(operationsList.data?.items ?? []).map((x) => <option key={String(x.id)} value={String(x.id)}>{String(x.code)} — {String(x.name)}</option>)}</select></td>
                  <td className="px-3"><select className="ctl w-40" aria-label={`Workstation ${i + 1}`} disabled={ro} value={o.workstationId} onChange={(e) => {
                    const row = stations.data?.items.find((x) => String(x.id) === e.target.value);
                    setOp(o.key, { workstationId: e.target.value, hourRate: o.hourRate === '0' || o.hourRate === '' ? String(row?.costRatePerHour ?? 0) : o.hourRate });
                  }}><option value="">Operation default</option>{(stations.data?.items ?? []).map((x) => <option key={String(x.id)} value={String(x.id)}>{String(x.code)} — {String(x.name)}</option>)}</select></td>
                  <td className="px-3"><input className="ctl w-20" aria-label={`Setup ${i + 1}`} type="number" min={0} step="any" disabled={ro} value={o.setupMinutes} onChange={(e) => setOp(o.key, { setupMinutes: e.target.value })} /></td>
                  <td className="px-3"><input className="ctl w-20" aria-label={`Run ${i + 1}`} type="number" min={0} step="any" disabled={ro} value={o.runMinutes} onChange={(e) => setOp(o.key, { runMinutes: e.target.value })} /></td>
                  <td className="px-3"><input className="ctl w-20" aria-label={`Batch size ${i + 1}`} type="number" min={0} step="any" disabled={ro} value={o.batchSize} onChange={(e) => setOp(o.key, { batchSize: e.target.value })} /></td>
                  <td className="px-3 py-2"><input type="checkbox" aria-label={`Fixed time ${i + 1}`} disabled={ro} checked={o.fixedTime} onChange={(e) => setOp(o.key, { fixedTime: e.target.checked })} /></td>
                  <td className="px-3"><input className="ctl w-20" aria-label={`Hour rate ${i + 1}`} type="number" min={0} step="any" disabled={ro} value={o.hourRate} onChange={(e) => setOp(o.key, { hourRate: e.target.value })} /></td>
                  <td className="px-3 py-2"><input type="checkbox" aria-label={`Mandatory ${i + 1}`} disabled={ro} checked={o.mandatory} onChange={(e) => setOp(o.key, { mandatory: e.target.checked })} /></td>
                  <td className="px-3 py-2"><input type="checkbox" aria-label={`Quality check ${i + 1}`} disabled={ro} checked={o.qualityCheck} onChange={(e) => setOp(o.key, { qualityCheck: e.target.checked })} /></td>
                  <td className="px-3 py-2"><input type="checkbox" aria-label={`Allow overlap ${i + 1}`} title={'Allow overlap: this operation may start on the units the previous operation has already handed over, before that operation is completed'} disabled={ro || i === 0} checked={o.allowOverlap} onChange={(e) => setOp(o.key, { allowOverlap: e.target.checked })} /></td>
                  <td className="px-3"><select className="ctl w-20" aria-label={`Depends on ${i + 1}`} disabled={ro} value={o.dependsOnSeq} onChange={(e) => setOp(o.key, { dependsOnSeq: e.target.value })}><option value="">—</option>{seqOptions.filter((s) => s !== o.sequence).map((s) => <option key={s}>{s}</option>)}</select></td>
                  {!ro && <td className="px-3"><button type="button" className="btn-ghost btn-compact" aria-label={`Remove operation ${i + 1}`} onClick={() => set({ ops: form.ops.filter((x) => x.key !== o.key) })}><Trash2 className="h-4 w-4" /></button></td>}
                </tr>
              ))}
              {form.ops.length === 0 && <tr><td colSpan={12} className="px-3 py-6 text-center text-sm text-ink-tertiary">No operations. A work order from this BOM will use an active routing instead.</td></tr>}
            </tbody>
          </table>}
          {!ro && !sapOwned && <div className="p-3 space-y-2"><button type="button" className="btn-secondary" onClick={() => set({ ops: [...form.ops, { key: nextKey++, sequence: String(Math.max(0, ...form.ops.map((o) => Number(o.sequence) || 0)) + 10), operationId: '', workstationId: '', setupMinutes: '0', runMinutes: '0', batchSize: '1', fixedTime: false, hourRate: '0', mandatory: true, qualityCheck: false, allowOverlap: false, dependsOnSeq: '', instructions: '' }] })}><Plus className="h-4 w-4" /> Add operation</button><p className="text-xs text-ink-tertiary">Run time is per batch; planned minutes = setup + run × number of batches (batch size 1 = per unit). With Fixed time, planned minutes = setup + run, whatever the quantity. The hour rate starts from the workstation's cost rate.</p></div>}
        </div>
      )}

      {tab === 'Configuration' && (
        <div className="card space-y-3 text-sm">
          <label className="flex items-start gap-2"><input type="checkbox" aria-label="Multi-level BOM" disabled={ro} checked={form.multiLevel} onChange={(e) => set({ multiLevel: e.target.checked })} />
            <span><b>Multi-level BOM.</b> A component that has its own default BOM is replaced by that BOM's materials (scrap included) when a work order is made, and the materials are added up. A BOM that leads back to itself is refused.</span></label>
          <ul className="list-disc pl-5 text-ink-secondary">
            <li>Quantities are for the BOM quantity above; a work order scales them to its own quantity.</li>
            <li>Required quantity = component quantity × work order quantity ÷ BOM quantity. Scrap is an allowance on top of it.</li>
            <li>The BOM must be activated before a work order can use it, and must be effective on that day.</li>
            <li>Activating checks that every item, operation and workstation exists and is usable.</li>
            <li>A work order keeps a complete copy of the BOM it was made from. Later changes never reach it.</li>
          </ul>
        </div>
      )}

      {tab === 'Costing' && (
        <div className="card space-y-3">
          {isNew || dirty ? <Note>Save the BOM to see its costing.</Note> : costing.loading ? <LoadingState /> : costing.error ? <ErrorState message={costing.error} onRetry={costing.reload} /> : costing.data && (
            <>
              <div className="grid gap-3 sm:grid-cols-5 text-sm" data-costing="summary">
                {([['Material', costing.data.materialCost], ['Scrap allowance', costing.data.scrapCost], ['Operations', costing.data.operationCost], ['Total', costing.data.totalCost], ['Per unit', costing.data.unitCost]] as const).map(([k, v]) => <div key={k} className="panel p-3"><div className="text-xs text-ink-tertiary">{k}</div><div className="text-lg font-semibold tabular-nums">{qty.format(v)}</div></div>)}
              </div>
              {costing.data.warnings.map((w) => <Note key={w} tone="warning">{w}</Note>)}
              <table className="sheet"><thead><tr><th>Material</th><th>Quantity</th><th>Scrap</th><th>Rate</th><th>Amount</th></tr></thead>
                <tbody>{costing.data.materials.map((m) => <tr key={m.itemCode} className="border-b border-border"><td className="px-3 py-1.5">{m.itemCode}<div className="text-xs text-ink-tertiary">{m.itemName}</div></td><td className="px-3 tabular-nums">{qty.format(m.quantity)}</td><td className="px-3 tabular-nums">{qty.format(m.scrapQty)}</td><td className="px-3 tabular-nums">{qty.format(m.rate)}</td><td className="px-3 tabular-nums">{qty.format(m.amount)}</td></tr>)}</tbody></table>
              {costing.data.operations.length > 0 && <table className="sheet"><thead><tr><th>Operation</th><th>Workstation</th><th>Minutes</th><th>Hour rate</th><th>Cost</th></tr></thead>
                <tbody>{costing.data.operations.map((o) => <tr key={o.sequence} className="border-b border-border"><td className="px-3 py-1.5">{o.sequence} {o.operationName}</td><td className="px-3">{o.workstationName}</td><td className="px-3 tabular-nums">{qty.format(o.minutes)}</td><td className="px-3 tabular-nums">{qty.format(o.hourRate)}</td><td className="px-3 tabular-nums">{qty.format(o.cost)}</td></tr>)}</tbody></table>}
              <p className="text-xs text-ink-tertiary">Costed for {qty.format(costing.data.quantity)} {form.uom}. A material without a rate uses the item's average price in SAP.</p>
            </>
          )}
        </div>
      )}

      {tab === 'Instructions' && (
        <div className="card space-y-3">
          <Field label="Instructions for production"><textarea className="ctl w-full" rows={5} maxLength={2000} aria-label="Instructions" disabled={ro} value={form.instructions} onChange={(e) => set({ instructions: e.target.value })} /></Field>
          <Field label="Remarks"><textarea className="ctl w-full" rows={2} maxLength={500} aria-label="Remarks" disabled={ro} value={form.remarks} onChange={(e) => set({ remarks: e.target.value })} /></Field>
        </div>
      )}

      {tab === 'Versions' && (
        <div className="card p-0 overflow-x-auto">
          {sapOwned || isNew ? <p className="p-4 text-sm text-ink-tertiary">{sapOwned ? 'A SAP BOM has one version, as SAP keeps it.' : 'Save the BOM to see its versions.'}</p> : versions.loading ? <LoadingState /> : (
            <table className="sheet"><thead><tr><th>Version</th><th>Status</th><th>Components</th><th>Operations</th><th>Effective</th></tr></thead>
              <tbody>{(versions.data ?? []).map((v) => <tr key={v.id} className="border-b border-border"><td className="px-3 py-2"><Link className="text-brand-600 hover:underline" to={`/ppc/bom/portal/${v.id}`}>v{v.versionNo}</Link>{v.isDefault && <span className="badge-info ml-2">Default</span>}</td><td className="px-3"><StatusPill status={v.status} /></td><td className="px-3">{v.components}</td><td className="px-3">{v.operations}</td><td className="px-3 text-xs">{day(v.effectiveFrom)} to {day(v.effectiveTo)}</td></tr>)}</tbody></table>
          )}
        </div>
      )}

      {tab === 'History' && (
        <div className="card p-0 overflow-x-auto">
          {sapOwned || isNew ? <p className="p-4 text-sm text-ink-tertiary">{sapOwned ? 'SAP keeps the history of its own BOM.' : 'Nothing yet.'}</p> : history.loading ? <LoadingState /> : (
            <table className="sheet"><thead><tr><th>When</th><th>Who</th><th>Action</th><th>Detail</th></tr></thead>
              <tbody>{(history.data ?? []).map((h, i) => <tr key={i} className="border-b border-border"><td className="px-3 py-1.5">{day(h.changedAt)}</td><td className="px-3">{h.changedBy}</td><td className="px-3">{h.action}</td><td className="px-3 text-xs">{h.detail}</td></tr>)}</tbody></table>
          )}
        </div>
      )}
    </div>
  );
}
