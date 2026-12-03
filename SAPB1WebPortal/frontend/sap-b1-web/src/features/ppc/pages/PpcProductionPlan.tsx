import { useEffect, useMemo, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { ClipboardList, Download, Layers, PackageSearch, RefreshCw, Save, Send, ShieldCheck, Trash2 } from 'lucide-react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { useAuth } from '../../../context/AuthContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { day, Field, isoDay, qty, todayIso } from '../shared';
import { Breadcrumbs, DocumentHeader, Notice, Section } from '../kit/document';
import { DocLink } from '../kit/links';
import { StatusBadge } from '../kit/status';
import {
  DEFAULT_OPTIONS, productionPlans, type AssemblyRow, type Handoff, type LineInput, type MaterialRow, type PlanOptions, type PlanSave, type PpSalesOrder,
  type ProductionPlan, type Skipped, type SubAssemblyRow
} from '../plans/productionPlan';

/**
 * New Production Plan (as on ERPNext): Get Sales Orders → Get Finished Goods for Manufacture → Get Sub Assembly Items → Get Raw Materials for
 * Purchase / Transfer → Save → Submit → Approve. Approval hands the plan over as DRAFT work orders and DRAFT purchase requests in the portal.
 * The get buttons only calculate; nothing is stored until Save, and nothing is ever written to SAP.
 */
type Header = { name: string; planDate: string; priority: string; remarks: string; getItemsFrom: 'Sales Order' | 'Manual' };
const EDITABLE = ['Draft', 'Planning'];

/** The later of two yyyy-mm-dd days: an overdue line ends when it starts (late), never before it. */
const later = (a: string, b: string) => (a && b && b > a ? b : a);

const assemblyInput = (a: AssemblyRow): LineInput => ({
  soDocEntry: a.soDocEntry, soLineNum: a.soLineNum, itemCode: a.itemCode, warehouse: a.warehouse, quantity: a.plannedQty, plannedStart: a.plannedStart,
  requiredDate: a.requiredDate, plannedEnd: later(isoDay(a.requiredDate), isoDay(a.plannedStart)), lineType: 'Assembly', bomSource: a.bomSource, bomRef: a.bomRef, bomVersion: a.bomVersion
});
const subInput = (s: SubAssemblyRow): LineInput => ({
  itemCode: s.itemCode, warehouse: s.targetWarehouse, quantity: s.requiredQty, plannedStart: s.plannedStart, requiredDate: s.scheduleDate, plannedEnd: later(isoDay(s.scheduleDate), isoDay(s.plannedStart)),
  lineType: 'SubAssembly', bomLevel: s.bomLevel, parentItemCode: s.parentItemCode, manufacturingType: s.manufacturingType, bomSource: s.bomSource, bomRef: s.bomRef, bomVersion: s.bomVersion
});

export default function PpcProductionPlan() {
  const { id: idParam } = useParams();
  const id = idParam ? Number(idParam) : null;
  const navigate = useNavigate();
  const toast = useToast();
  const auth = useAuth();
  const { canCreate, canEdit, canApprove } = usePermissions();

  const [plan, setPlan] = useState<ProductionPlan | null>(null);
  const [handoff, setHandoff] = useState<Handoff | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [header, setHeader] = useState<Header>({ name: '', planDate: todayIso(), priority: 'Normal', remarks: '', getItemsFrom: 'Sales Order' });
  const [options, setOptions] = useState<PlanOptions>(DEFAULT_OPTIONS);
  const [filters, setFilters] = useState({ from: '', to: '', customer: '', item: '', warehouse: '' });
  const [orders, setOrders] = useState<PpSalesOrder[] | null>(null);
  const [picked, setPicked] = useState<number[]>([]);
  const [assemblies, setAssemblies] = useState<AssemblyRow[]>([]);
  const [skipped, setSkipped] = useState<Skipped[]>([]);
  const [subs, setSubs] = useState<SubAssemblyRow[]>([]);
  const [materials, setMaterials] = useState<MaterialRow[]>([]);
  const [warnings, setWarnings] = useState<string[]>([]);
  const [busy, setBusy] = useState<string | null>(null);
  const [dirty, setDirty] = useState(false);

  const status = plan?.status ?? 'Draft';
  const editable = EDITABLE.includes(status) && (id ? canEdit : canCreate);

  function load(view: { plan: ProductionPlan; handoff: Handoff }) {
    const p = view.plan;
    setPlan(p);
    setHandoff(view.handoff);
    setHeader({ name: p.name, planDate: isoDay(p.planDate), priority: p.priority, remarks: p.remarks ?? '', getItemsFrom: p.getItemsFrom === 'Sales Order' ? 'Sales Order' : 'Manual' });
    setOptions({ ...DEFAULT_OPTIONS, ...(p.options ?? {}) });
    setAssemblies(p.lines.filter((l) => l.lineType !== 'SubAssembly').map((l) => ({
      soDocEntry: l.soDocEntry, soDocNum: l.soDocNum ?? null, soLineNum: l.soLineNum, customerCode: l.customerCode ?? null, customerName: l.customerName ?? null, itemCode: l.itemCode,
      itemName: l.itemName ?? null, uom: l.uom, bomSource: l.bomSource, bomRef: l.bomRef, bomVersion: l.bomVersion, bomReference: l.bomRef ? (l.bomSource === 'Portal' ? `${l.bomRef} v${l.bomVersion}` : l.bomRef) : null,
      openQty: null, alreadyPlanned: null, plannedQty: l.quantity, warehouse: l.warehouse, requiredDate: isoDay(l.requiredDate), plannedStart: isoDay(l.plannedStart)
    })));
    setSubs(p.lines.filter((l) => l.lineType === 'SubAssembly').map((l) => ({
      itemCode: l.itemCode, itemName: l.itemName ?? null, uom: l.uom, parentItemCode: l.parentItemCode, bomLevel: l.bomLevel, targetWarehouse: l.warehouse, scheduleDate: isoDay(l.requiredDate),
      plannedStart: isoDay(l.plannedStart), grossQty: null, fromStock: null, requiredQty: l.quantity, bomSource: l.bomSource, bomRef: l.bomRef, bomVersion: l.bomVersion,
      bomReference: l.bomRef ? (l.bomSource === 'Portal' ? `${l.bomRef} v${l.bomVersion}` : l.bomRef) : null, manufacturingType: (l.manufacturingType as 'In House' | 'Subcontract') ?? 'In House', calculation: ''
    })));
    setMaterials(p.materials.map((m) => ({ ...m, requiredBy: isoDay(m.requiredBy) })));
    setDirty(false);
  }

  useEffect(() => {
    if (!id) return;
    productionPlans.get(id).then(load).catch((e) => setLoadError(errorText(e)));
  }, [id]);

  const touch = () => setDirty(true);
  async function run<T>(label: string, work: () => Promise<T>): Promise<T | undefined> {
    setBusy(label);
    try { return await work(); }
    catch (e) { toast.show({ variant: 'error', title: `${label} failed`, description: errorText(e) }); return undefined; }
    finally { setBusy(null); }
  }

  // ------------------------------------------------------------------ the get buttons (calculate only)
  const getSalesOrders = () => run('Get Sales Orders', async () => {
    const found = await productionPlans.salesOrders(filters);
    setOrders(found);
    setPicked(found.filter((o) => o.leftToPlan > 0).map((o) => o.docEntry));
  });
  const getFinishedGoods = () => run('Get Finished Goods', async () => {
    const r = await productionPlans.finishedGoods(picked, id);
    // a sales order line already on the plan is replaced by the fresh row; other rows stay
    const fresh = new Set(r.items.map((a) => `${a.soDocEntry}:${a.soLineNum}`));
    const items = r.items.map((a) => ({ ...a, plannedStart: isoDay(a.plannedStart), requiredDate: isoDay(a.requiredDate) }));
    setAssemblies((rows) => [...rows.filter((a) => !a.soDocEntry || !fresh.has(`${a.soDocEntry}:${a.soLineNum}`)), ...items]);
    setSkipped(r.skipped);
    touch();
    if (r.items.length === 0) toast.show({ variant: 'warning', title: 'No finished goods to plan', description: 'See the skipped lines below.' });
  });
  const getSubAssemblies = () => run('Get Sub Assembly Items', async () => {
    const r = await productionPlans.subAssemblies(assemblies.map(assemblyInput), options);
    setSubs(r.rows.map((s) => ({ ...s, plannedStart: isoDay(s.plannedStart), scheduleDate: isoDay(s.scheduleDate) })));
    setWarnings(r.warnings);
    touch();
  });
  const getRawMaterials = (type: 'Purchase' | 'Transfer') => run(`Get Raw Materials for ${type}`, async () => {
    const r = await productionPlans.rawMaterials(assemblies.map(assemblyInput), subs.map(subInput), options, type);
    // rows of the other type stay; rows of this type are replaced
    setMaterials((rows) => [...rows.filter((m) => m.materialType !== type), ...r.rows.map((m) => ({ ...m, requiredBy: isoDay(m.requiredBy) }))]);
    setWarnings(r.warnings);
    touch();
  });

  // ------------------------------------------------------------------ save, submit, approve, hand-off
  const payload = (): PlanSave => ({
    name: header.name.trim() || `Production plan ${header.planDate}`, planDate: header.planDate, priority: header.priority, remarks: header.remarks.trim() || null, version: plan?.version ?? 0,
    getItemsFrom: header.getItemsFrom === 'Sales Order' ? 'Sales Order' : null, options,
    lines: [...assemblies.map(assemblyInput), ...subs.map(subInput)], materials
  });
  const save = () => run('Save', async () => {
    const view = id ? await productionPlans.update(id, payload()) : await productionPlans.create(payload());
    load(view);
    toast.show({ variant: 'success', title: `${view.plan.number} saved`, description: 'Draft saved in the portal. Nothing was sent to SAP.' });
    if (!id) navigate(`/ppc/plans/${view.plan.id}/production`, { replace: true });
  });
  const submit = () => run('Submit', async () => { if (plan) load(await productionPlans.submit(plan.id, plan.version)); });
  const approve = () => run('Approve', async () => {
    if (!plan) return;
    const view = await productionPlans.approve(plan.id, plan.version);
    load(view);
    toast.show({ variant: 'success', title: `${view.plan.number} approved`, description: `${view.handoff.workOrders.length} draft work order(s), ${new Set(view.handoff.purchaseRequests.map((p) => p.id)).size} draft purchase request(s).` });
  });
  const redoHandoff = () => run('Hand-off', async () => {
    if (!plan) return;
    const h = await productionPlans.handoff(plan.id);
    setHandoff(h);
    if (h.problems.length) toast.show({ variant: 'warning', title: 'Some lines were not handed over', description: h.problems.map((p) => p.message).join(' ') });
  });

  const totals = useMemo(() => ({
    assembly: assemblies.reduce((s, a) => s + (a.plannedQty || 0), 0),
    sub: subs.reduce((s, a) => s + (a.requiredQty || 0), 0),
    buy: materials.filter((m) => m.materialType === 'Purchase' && m.planQty > 0).length,
    move: materials.filter((m) => m.materialType === 'Transfer' && m.planQty > 0).length
  }), [assemblies, subs, materials]);

  if (loadError) return <div className="card"><ErrorState message={loadError} onRetry={() => { setLoadError(null); if (id) productionPlans.get(id).then(load).catch((e) => setLoadError(errorText(e))); }} /></div>;
  if (id && !plan) return <LoadingState />;

  const set = <K extends keyof Header>(k: K, v: Header[K]) => { setHeader((h) => ({ ...h, [k]: v })); touch(); };
  const opt = <K extends keyof PlanOptions>(k: K, v: PlanOptions[K]) => { setOptions((o) => ({ ...o, [k]: v })); touch(); };
  const check = (k: keyof PlanOptions, label: string, hint: string) => (
    <label className="flex items-start gap-2 text-sm text-ink-primary" title={hint}>
      <input type="checkbox" className="mt-0.5" disabled={!editable} checked={Boolean(options[k])} onChange={(e) => opt(k, e.target.checked as never)} />
      <span>{label}<span className="block text-xs text-ink-tertiary">{hint}</span></span>
    </label>
  );
  const busyText = (label: string, text: string) => (busy === label ? 'Working…' : text);

  const actions = (
    <>
      {editable && <button className="btn-primary" disabled={!!busy || (!assemblies.length)} onClick={() => void save()}><Save className="h-4 w-4" /> {busyText('Save', dirty || !id ? 'Save' : 'Saved')}</button>}
      {plan && EDITABLE.includes(status) && canEdit && <button className="btn-secondary" disabled={!!busy || dirty} title={dirty ? 'Save first' : 'Send for approval'} onClick={() => void submit()}><Send className="h-4 w-4" /> {busyText('Submit', 'Submit')}</button>}
      {plan && status === 'Review' && canApprove && <button className="btn-primary" disabled={!!busy} onClick={() => void approve()}><ShieldCheck className="h-4 w-4" /> {busyText('Approve', 'Approve')}</button>}
      {plan && status === 'Approved' && canEdit && <button className="btn-secondary" disabled={!!busy} onClick={() => void redoHandoff()}><RefreshCw className="h-4 w-4" /> {busyText('Hand-off', 'Make missing documents')}</button>}
      {plan && <Link className="btn-secondary" to={`/ppc/plans/${plan.id}`}>Plan lines &amp; history</Link>}
    </>
  );

  return (
    <div className="space-y-4" data-page="production-plan" data-status={status}>
      {plan ? (
        <DocumentHeader kind="Production plan" number={plan.number} status={status} trail={[{ label: 'Production Plans', to: '/ppc/plans' }]} createdBy={plan.createdBy} createdAt={plan.createdAt}
          facts={[{ label: 'Posting date', value: day(plan.planDate) }, { label: 'Get items from', value: plan.getItemsFrom ?? 'Manual' }, { label: 'Assembly qty', value: qty.format(totals.assembly) },
            { label: 'Sub-assembly qty', value: qty.format(totals.sub) }, { label: 'To purchase', value: `${totals.buy} item(s)` }]} actions={actions} />
      ) : (
        <div className="space-y-1">
          <Breadcrumbs trail={[{ label: 'Production Plans', to: '/ppc/plans' }, { label: 'New Production Plan' }]} />
          <div className="flex flex-wrap items-end justify-between gap-3">
            <div>
              <h1 className="text-xl sm:text-2xl font-semibold text-ink-primary tracking-tight">New Production Plan</h1>
              <p className="text-ink-secondary text-sm mt-0.5">Open sales orders → finished goods → sub-assemblies → raw materials. Approval makes draft work orders and purchase requests in the portal; nothing is sent to SAP.</p>
            </div>
            <div className="flex flex-wrap gap-2">{actions}</div>
          </div>
        </div>
      )}

      {dirty && editable && <Notice tone="warning">Unsaved changes. The get buttons only calculate; press Save to keep them.</Notice>}
      {status === 'Review' && <Notice>Waiting for approval. Approving makes draft work orders for the assembly items and in-house sub-assemblies, and draft purchase requests for the raw materials to purchase and the subcontracted sub-assemblies.</Notice>}

      <Section title="Plan" subtitle="The header of the plan">
        <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-5">
          <Field label="Name"><input className="ctl w-full" maxLength={100} placeholder={`Production plan ${header.planDate}`} disabled={!editable} value={header.name} onChange={(e) => set('name', e.target.value)} /></Field>
          <Field label="Posting date"><input type="date" className="ctl w-full" disabled={!editable} value={header.planDate} onChange={(e) => set('planDate', e.target.value)} /></Field>
          <Field label="Company"><input className="ctl w-full" disabled value={auth.user?.companyName || auth.user?.company || ''} /></Field>
          <Field label="Get items from"><select className="ctl w-full" aria-label="Get items from" disabled={!editable} value={header.getItemsFrom} onChange={(e) => set('getItemsFrom', e.target.value as Header['getItemsFrom'])}><option>Sales Order</option><option value="Manual">Manual entry</option></select></Field>
          <Field label="Priority"><select className="ctl w-full" disabled={!editable} value={header.priority} onChange={(e) => set('priority', e.target.value)}>{['Low', 'Normal', 'High', 'Urgent'].map((p) => <option key={p}>{p}</option>)}</select></Field>
          <div className="sm:col-span-2 lg:col-span-5"><Field label="Remarks"><input className="ctl w-full" maxLength={1000} disabled={!editable} value={header.remarks} onChange={(e) => set('remarks', e.target.value)} /></Field></div>
        </div>
      </Section>

      {editable && header.getItemsFrom === 'Sales Order' && (
        <Section title="Sales orders" subtitle="Open sales orders in SAP (read only). Choose the ones to plan, then get their finished goods."
          actions={<button className="btn-secondary" disabled={!!busy} onClick={() => void getSalesOrders()}><PackageSearch className="h-4 w-4" /> {busyText('Get Sales Orders', 'Get Sales Orders')}</button>}>
          <div className="grid gap-3 sm:grid-cols-3 lg:grid-cols-5 mb-3">
            <Field label="Delivery from"><input type="date" className="ctl w-full" value={filters.from} onChange={(e) => setFilters({ ...filters, from: e.target.value })} /></Field>
            <Field label="Delivery to"><input type="date" className="ctl w-full" value={filters.to} onChange={(e) => setFilters({ ...filters, to: e.target.value })} /></Field>
            <Field label="Customer"><input className="ctl w-full" placeholder="Customer code" value={filters.customer} onChange={(e) => setFilters({ ...filters, customer: e.target.value })} /></Field>
            <Field label="Item"><input className="ctl w-full" placeholder="Item code" value={filters.item} onChange={(e) => setFilters({ ...filters, item: e.target.value })} /></Field>
            <Field label="Warehouse"><input className="ctl w-full" maxLength={8} value={filters.warehouse} onChange={(e) => setFilters({ ...filters, warehouse: e.target.value })} /></Field>
          </div>
          {orders && (
            <>
              <div className="overflow-x-auto max-h-80 overflow-y-auto border border-border rounded">
                <table className="sheet" data-table="sales-orders">
                  <thead><tr className="text-left text-xs uppercase text-ink-tertiary border-b border-border">
                    <th className="px-3 py-2"><input type="checkbox" aria-label="Choose all sales orders" checked={orders.length > 0 && picked.length === orders.length} onChange={(e) => setPicked(e.target.checked ? orders.map((o) => o.docEntry) : [])} /></th>
                    {['Sales order', 'Date', 'Delivery', 'Customer', 'Lines', 'Open qty', 'Planned', 'Left to plan', 'Items'].map((h) => <th key={h} className="px-3 py-2">{h}</th>)}
                  </tr></thead>
                  <tbody>
                    {orders.map((o) => (
                      <tr key={o.docEntry} className="border-b border-border" data-so={o.docNum}>
                        <td className="px-3 py-1.5"><input type="checkbox" aria-label={`Choose sales order ${o.docNum}`} checked={picked.includes(o.docEntry)} onChange={(e) => setPicked((p) => e.target.checked ? [...p, o.docEntry] : p.filter((x) => x !== o.docEntry))} /></td>
                        <td className="px-3"><DocLink value={`SO ${o.docNum}`} to={`/ppc/sales-order/${o.docNum}`} /></td>
                        <td className="px-3">{day(o.orderDate)}</td>
                        <td className="px-3">{day(o.deliveryDate)}</td>
                        <td className="px-3">{o.customerName ?? o.customerCode}</td>
                        <td className="px-3 text-right">{o.openLines}</td>
                        <td className="px-3 text-right tabular-nums">{qty.format(o.openQty)}</td>
                        <td className="px-3 text-right tabular-nums">{qty.format(o.plannedQty)}</td>
                        <td className="px-3 text-right tabular-nums font-medium">{qty.format(o.leftToPlan)}</td>
                        <td className="px-3 text-xs text-ink-tertiary">{o.items.join(', ')}</td>
                      </tr>
                    ))}
                    {orders.length === 0 && <tr><td colSpan={10} className="px-3 py-6 text-center text-ink-tertiary">No open sales order matches the filters.</td></tr>}
                  </tbody>
                </table>
              </div>
              <div className="mt-3 flex flex-wrap items-center gap-3">
                <button className="btn-primary" disabled={!!busy || picked.length === 0} onClick={() => void getFinishedGoods()}><Download className="h-4 w-4" /> {busyText('Get Finished Goods', 'Get Finished Goods for Manufacture')}</button>
                <span className="text-xs text-ink-tertiary">{picked.length} of {orders.length} chosen</span>
              </div>
            </>
          )}
        </Section>
      )}

      <Section title="Assembly items" subtitle="Select items to manufacture: the finished goods, each with its BOM. A sales order line can never be planned beyond what is still open."
        actions={editable && <ManualAssembly onAdd={(a) => { setAssemblies((rows) => [...rows, a]); touch(); }} />} flush>
        <div className="overflow-x-auto">
          <table className="sheet" data-table="assembly-items">
            <thead><tr className="text-left text-xs uppercase text-ink-tertiary border-b border-border">
              {['Item code', 'BOM No', 'Planned qty', 'UOM', 'Finished goods warehouse', 'Planned start date', 'Required', 'Sales order', ''].map((h) => <th key={h} className="px-3 py-2">{h}</th>)}
            </tr></thead>
            <tbody>
              {assemblies.map((a, i) => (
                <tr key={`${a.soDocEntry ?? 'm'}-${a.soLineNum ?? i}-${a.itemCode}`} className="border-b border-border" data-assembly={a.itemCode}>
                  <td className="px-3 py-1.5"><div className="font-medium">{a.itemCode}</div><div className="text-xs text-ink-tertiary">{a.itemName}</div></td>
                  <td className="px-3 text-xs">{a.bomReference ?? <span className="text-ink-tertiary">default BOM</span>}</td>
                  <td className="px-3">{editable ? <input type="number" min={0} step="any" aria-label={`Planned qty for ${a.itemCode}`} className="ctl w-28 text-right" value={a.plannedQty} onChange={(e) => { const v = Number(e.target.value); setAssemblies((r) => r.map((x, j) => j === i ? { ...x, plannedQty: v } : x)); touch(); }} /> : qty.format(a.plannedQty)}
                    {a.openQty != null && <div className="text-[11px] text-ink-tertiary">open {qty.format(a.openQty)}{a.alreadyPlanned ? `, planned ${qty.format(a.alreadyPlanned)}` : ''}</div>}</td>
                  <td className="px-3">{a.uom ?? '—'}</td>
                  <td className="px-3">{a.warehouse}</td>
                  <td className="px-3">{editable ? <input type="date" className="ctl w-36" aria-label={`Planned start for ${a.itemCode}`} value={a.plannedStart} onChange={(e) => { const v = e.target.value; setAssemblies((r) => r.map((x, j) => j === i ? { ...x, plannedStart: v } : x)); touch(); }} /> : day(a.plannedStart)}</td>
                  <td className="px-3">{day(a.requiredDate)}{a.requiredDate && a.requiredDate < todayIso() && <div className="text-[11px] font-medium text-danger" data-overdue>overdue: starts now, finishes late</div>}</td>
                  <td className="px-3">{a.soDocNum ? <><DocLink value={`SO ${a.soDocNum}`} to={`/ppc/sales-order/${a.soDocNum}`} /><div className="text-xs text-ink-tertiary">{a.customerName}</div></> : 'Manual'}</td>
                  <td className="px-3">{editable && <button className="text-danger text-xs hover:underline" aria-label={`Remove ${a.itemCode}`} onClick={() => { setAssemblies((r) => r.filter((_, j) => j !== i)); touch(); }}><Trash2 className="h-3.5 w-3.5" /></button>}</td>
                </tr>
              ))}
              {assemblies.length === 0 && <tr><td colSpan={9} className="px-3 py-6 text-center text-ink-tertiary">No assembly items yet. Get them from sales orders, or add one by hand.</td></tr>}
            </tbody>
          </table>
        </div>
        {skipped.length > 0 && (
          <div className="p-3 border-t border-border" data-section="skipped">
            <div className="text-xs font-semibold uppercase text-ink-tertiary mb-1">Not planned ({skipped.length})</div>
            <ul className="text-sm space-y-0.5">{skipped.map((s, i) => <li key={i} className="text-ink-secondary">{s.soDocNum ? `SO ${s.soDocNum} · ` : ''}<span className="font-medium">{s.itemCode}</span> — {s.reason}</li>)}</ul>
          </div>
        )}
      </Section>

      <Section title="Sub assembly items" subtitle="Semi-finished goods made for the assembly items. In House rows become draft work orders on approval; Subcontract rows become purchase requests."
        actions={editable && <button className="btn-secondary" disabled={!!busy || assemblies.length === 0} onClick={() => void getSubAssemblies()}><Layers className="h-4 w-4" /> {busyText('Get Sub Assembly Items', 'Get Sub Assembly Items')}</button>} flush>
        <div className="grid gap-3 p-4 sm:grid-cols-3 border-b border-border">
          {check('consolidateSubAssemblies', 'Consolidate sub assembly items', 'One row per item and warehouse instead of one per parent.')}
          {check('skipAvailableSubAssemblies', 'Skip available sub assembly items', 'Use what is in stock (on hand less committed) first; make only the rest.')}
          <Field label="Sub assembly warehouse"><input className="ctl w-full" maxLength={8} placeholder="Parent's warehouse" disabled={!editable} value={options.subAssemblyWarehouse ?? ''} onChange={(e) => opt('subAssemblyWarehouse', e.target.value || null)} /></Field>
        </div>
        <div className="overflow-x-auto">
          <table className="sheet" data-table="sub-assemblies">
            <thead><tr className="text-left text-xs uppercase text-ink-tertiary border-b border-border">
              {['Sub assembly item code', 'For', 'Target warehouse', 'Schedule date', 'Required qty', 'BOM No', 'Manufacturing type', ''].map((h) => <th key={h} className="px-3 py-2">{h}</th>)}
            </tr></thead>
            <tbody>
              {subs.map((s, i) => (
                <tr key={`${s.itemCode}-${s.parentItemCode}-${i}`} className="border-b border-border" data-sub={s.itemCode} title={s.calculation || undefined}>
                  <td className="px-3 py-1.5"><div className="font-medium">{s.itemCode}</div><div className="text-xs text-ink-tertiary">{s.itemName} · level {s.bomLevel}</div></td>
                  <td className="px-3 text-xs">{s.parentItemCode ?? 'several'}</td>
                  <td className="px-3">{s.targetWarehouse}</td>
                  <td className="px-3">{day(s.scheduleDate)}</td>
                  <td className="px-3">{editable ? <input type="number" min={0} step="any" aria-label={`Required qty for ${s.itemCode}`} className="ctl w-28 text-right" value={s.requiredQty} onChange={(e) => { const v = Number(e.target.value); setSubs((r) => r.map((x, j) => j === i ? { ...x, requiredQty: v } : x)); touch(); }} /> : qty.format(s.requiredQty)}
                    {s.calculation && <div className="text-[11px] text-ink-tertiary max-w-xs">{s.calculation}</div>}</td>
                  <td className="px-3 text-xs">{s.bomReference ?? '—'}</td>
                  <td className="px-3">{editable ? <select className="ctl" aria-label={`Manufacturing type for ${s.itemCode}`} value={s.manufacturingType} onChange={(e) => { const v = e.target.value as SubAssemblyRow['manufacturingType']; setSubs((r) => r.map((x, j) => j === i ? { ...x, manufacturingType: v } : x)); touch(); }}><option>In House</option><option>Subcontract</option></select> : s.manufacturingType}</td>
                  <td className="px-3">{editable && <button className="text-danger text-xs hover:underline" aria-label={`Remove ${s.itemCode}`} onClick={() => { setSubs((r) => r.filter((_, j) => j !== i)); touch(); }}><Trash2 className="h-3.5 w-3.5" /></button>}</td>
                </tr>
              ))}
              {subs.length === 0 && <tr><td colSpan={8} className="px-3 py-6 text-center text-ink-tertiary">No sub-assembly rows. Press Get Sub Assembly Items after the assembly items are in.</td></tr>}
            </tbody>
          </table>
        </div>
      </Section>

      <Section title="Material request planning" subtitle="Raw materials of the assembly items and the sub-assemblies. Purchase rows become draft purchase requests on approval; Transfer rows tell the stores what to move."
        actions={editable && (
          <div className="flex flex-wrap gap-2">
            <button className="btn-secondary" disabled={!!busy || assemblies.length === 0} onClick={() => void getRawMaterials('Purchase')}><ClipboardList className="h-4 w-4" /> {busyText('Get Raw Materials for Purchase', 'Get Raw Materials for Purchase')}</button>
            <button className="btn-secondary" disabled={!!busy || assemblies.length === 0} onClick={() => void getRawMaterials('Transfer')}><ClipboardList className="h-4 w-4" /> {busyText('Get Raw Materials for Transfer', 'Get Raw Materials for Transfer')}</button>
          </div>
        )} flush>
        <div className="grid gap-3 p-4 sm:grid-cols-2 lg:grid-cols-3 border-b border-border">
          {check('includeNonStockItems', 'Include non stock items', 'Service and non-inventory BOM lines are requested in full.')}
          {check('includeSubcontractedItems', 'Include subcontracted items', 'Plan the materials you supply to the subcontractor.')}
          {check('considerMinimumOrderQty', 'Consider minimum order qty', 'Item Planning minimum order and order multiple (purchase only).')}
          {check('includeSafetyStock', 'Include safety stock in required qty calculation', 'Item Planning safety stock, else SAP minimum stock of the warehouse.')}
          {check('ignoreAvailableStock', 'Ignore available stock', 'Request the whole BOM quantity whatever is in stock.')}
          <Field label="Raw materials warehouse"><input className="ctl w-full" maxLength={8} placeholder="BOM line warehouse" disabled={!editable} value={options.rawMaterialsWarehouse ?? ''} onChange={(e) => opt('rawMaterialsWarehouse', e.target.value || null)} /></Field>
        </div>
        <div className="overflow-x-auto">
          <table className="sheet" data-table="raw-materials">
            <thead><tr className="text-left text-xs uppercase text-ink-tertiary border-b border-border">
              {['Item code', 'For warehouse', 'Type', 'Plan to request qty', 'Qty as per BOM', 'Available', 'Required by', 'Supplier', 'Request', ''].map((h) => <th key={h} className="px-3 py-2">{h}</th>)}
            </tr></thead>
            <tbody>
              {materials.map((m, i) => (
                <tr key={`${m.materialType}-${m.itemCode}-${m.warehouse}-${i}`} className="border-b border-border" data-material={`${m.materialType}:${m.itemCode}`}>
                  <td className="px-3 py-1.5"><div className="font-medium">{m.itemCode}</div><div className="text-xs text-ink-tertiary">{m.itemName}</div></td>
                  <td className="px-3">{m.warehouse}</td>
                  <td className="px-3"><StatusBadge status={m.materialType} /></td>
                  <td className="px-3">{editable ? <input type="number" min={0} step="any" aria-label={`Plan to request qty for ${m.itemCode}`} className="ctl w-28 text-right" value={m.planQty} onChange={(e) => { const v = Number(e.target.value); setMaterials((r) => r.map((x, j) => j === i ? { ...x, planQty: v } : x)); touch(); }} /> : qty.format(m.planQty)} <span className="text-xs text-ink-tertiary">{m.uom}</span>
                    {m.calculation && <div className="text-[11px] text-ink-tertiary max-w-sm" data-calculation>{m.calculation}</div>}</td>
                  <td className="px-3 text-right tabular-nums">{qty.format(m.bomQty)}</td>
                  <td className="px-3 text-right tabular-nums">{m.availableQty == null ? <span className="text-ink-tertiary" title="Stock ignored or not checked">—</span> : qty.format(m.availableQty)}</td>
                  <td className="px-3">{day(m.requiredBy)}</td>
                  <td className="px-3 text-xs">{m.supplierCode ? `${m.supplierCode}${m.supplierName ? ` · ${m.supplierName}` : ''}` : <span className="text-ink-tertiary">choose in purchase</span>}</td>
                  <td className="px-3">{m.purchaseRequestNumber ? <DocLink value={m.purchaseRequestNumber} /> : '—'}</td>
                  <td className="px-3">{editable && <button className="text-danger text-xs hover:underline" aria-label={`Remove ${m.itemCode}`} onClick={() => { setMaterials((r) => r.filter((_, j) => j !== i)); touch(); }}><Trash2 className="h-3.5 w-3.5" /></button>}</td>
                </tr>
              ))}
              {materials.length === 0 && <tr><td colSpan={10} className="px-3 py-6 text-center text-ink-tertiary">No raw materials yet. Press Get Raw Materials for Purchase or for Transfer.</td></tr>}
            </tbody>
          </table>
        </div>
      </Section>

      {warnings.length > 0 && <Notice tone="warning"><ul className="space-y-0.5" data-section="warnings">{warnings.map((w) => <li key={w}>{w}</li>)}</ul></Notice>}

      {plan && handoff && (handoff.workOrders.length > 0 || handoff.purchaseRequests.length > 0 || status === 'Approved') && (
        <Section title="Hand-off" subtitle="Documents made from this plan on approval (portal drafts; nothing is sent to SAP)">
          <div className="grid gap-4 md:grid-cols-2" data-section="handoff">
            <div>
              <div className="text-xs font-semibold uppercase text-ink-tertiary mb-1">Work orders ({handoff.workOrders.length})</div>
              <ul className="text-sm space-y-1">{handoff.workOrders.map((w) => <li key={w.id} data-wo={w.itemCode}><DocLink value={w.number} /> · {w.itemCode} · {qty.format(w.quantity)} <StatusBadge status={w.status} /></li>)}</ul>
            </div>
            <div>
              <div className="text-xs font-semibold uppercase text-ink-tertiary mb-1">Purchase requests ({new Set(handoff.purchaseRequests.map((p) => p.id)).size})</div>
              <ul className="text-sm space-y-1">{handoff.purchaseRequests.map((p, i) => <li key={`${p.id}-${i}`} data-prq={p.itemCode}><DocLink value={p.number} /> · {p.itemCode} · {qty.format(p.quantity)} <StatusBadge status={p.status} /></li>)}</ul>
            </div>
          </div>
          {handoff.problems.length > 0 && <div className="mt-3"><Notice tone="warning"><ul>{handoff.problems.map((p, i) => <li key={i}>{p.message}</li>)}</ul></Notice></div>}
        </Section>
      )}
    </div>
  );
}

/** An assembly item that does not come from a sales order. The server checks the item, its BOM and the warehouse against SAP on save. */
function ManualAssembly({ onAdd }: { onAdd: (row: AssemblyRow) => void }) {
  const [open, setOpen] = useState(false);
  const [item, setItem] = useState('');
  const [warehouse, setWarehouse] = useState('');
  const [quantity, setQuantity] = useState('');
  const [start, setStart] = useState(todayIso());
  const [required, setRequired] = useState(todayIso());
  if (!open) return <button className="btn-secondary" onClick={() => setOpen(true)}>Add row</button>;
  return (
    <form className="flex flex-wrap items-end gap-2" aria-label="Add assembly item" onSubmit={(e) => {
      e.preventDefault();
      onAdd({ soDocEntry: null, soDocNum: null, soLineNum: null, customerCode: null, customerName: null, itemCode: item.trim(), itemName: null, uom: null, bomSource: null, bomRef: null, bomVersion: null,
        bomReference: null, openQty: null, alreadyPlanned: null, plannedQty: Number(quantity), warehouse: warehouse.trim(), requiredDate: required, plannedStart: start });
      setItem(''); setQuantity(''); setOpen(false);
    }}>
      <input required className="ctl w-32" placeholder="Item code" aria-label="Item code" value={item} onChange={(e) => setItem(e.target.value)} />
      <input required className="ctl w-20" maxLength={8} placeholder="Whs" aria-label="Warehouse" value={warehouse} onChange={(e) => setWarehouse(e.target.value)} />
      <input required type="number" min="0.000001" step="any" className="ctl w-24" placeholder="Qty" aria-label="Quantity" value={quantity} onChange={(e) => setQuantity(e.target.value)} />
      <input required type="date" className="ctl w-36" aria-label="Planned start" value={start} onChange={(e) => setStart(e.target.value)} />
      <input required type="date" className="ctl w-36" aria-label="Required" value={required} onChange={(e) => setRequired(e.target.value)} />
      <button className="btn-primary">Add</button>
      <button type="button" className="btn-secondary" onClick={() => setOpen(false)}>Cancel</button>
    </form>
  );
}
