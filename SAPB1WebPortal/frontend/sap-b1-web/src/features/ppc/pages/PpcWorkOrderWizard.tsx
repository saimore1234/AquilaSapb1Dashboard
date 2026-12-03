import { useEffect, useState } from 'react';
import { Link, useNavigate, useParams, useSearchParams } from 'react-router-dom';
import { Check } from 'lucide-react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { errorText, ppc } from '../api';
import { day, Field, isoDay, Note, PageHeader, qty, todayIso, useDebounced, useLoad } from '../shared';
import { masters } from '../masters/api';
import { execution, type OrderInput, type Preview } from '../execution/api';
import { boms as bomApi, type BomSource } from '../bom/api';

const STEPS = ['Item', 'BOM', 'Quantity', 'Warehouses & dates', 'Review'];

interface Form {
  from: 'item' | 'plan'; planId: number | null; planLineId: number | null; itemCode: string; itemName: string; quantity: string; mode: string; routingId: string;
  warehouse: string; source: string; wip: string; scrap: string; start: string; due: string; remarks: string;
  bomSource: BomSource | ''; bomRef: string; bomVersion: number | null; priority: string;
}
const blank: Form = { from: 'item', planId: null, planLineId: null, itemCode: '', itemName: '', quantity: '', mode: 'JobCard', routingId: '', warehouse: '', source: '', wip: '', scrap: '', start: todayIso(), due: '', remarks: '', bomSource: '', bomRef: '', bomVersion: null, priority: 'Normal' };

export default function PpcWorkOrderWizard() {
  const editId = Number(useParams().id) || 0;
  const navigate = useNavigate();
  const [query] = useSearchParams();
  const fromBom = !editId && query.get('bomRef') ? { source: (query.get('bomSource') === 'SAP' ? 'SAP' : 'Portal') as BomSource, ref: query.get('bomRef')!, version: query.get('bomVersion') ? Number(query.get('bomVersion')) : null, item: query.get('itemCode') ?? '' } : null;
  const existing = useLoad(() => (editId ? execution.order(editId) : Promise.resolve(null)), `wizard-order:${editId}`);
  const [form, setForm] = useState<Form>(() => (fromBom ? { ...blank, itemCode: fromBom.item, bomSource: fromBom.source, bomRef: fromBom.ref, bomVersion: fromBom.version } : blank));
  const [step, setStep] = useState(fromBom ? 2 : 0);
  const [search, setSearch] = useState('');
  const [preview, setPreview] = useState<Preview | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const set = (patch: Partial<Form>) => { setForm((f) => ({ ...f, ...patch })); setPreview(null); setError(null); };

  useEffect(() => {
    const w = existing.data;
    if (!w) return;
    setForm({
      from: w.planId ? 'plan' : 'item', planId: w.planId, planLineId: w.planLineId, itemCode: w.itemCode, itemName: w.itemName ?? '', quantity: String(w.quantity), mode: w.executionMode,
      routingId: w.routingId ? String(w.routingId) : '', warehouse: w.warehouse, source: w.sourceWarehouse ?? '', wip: w.wipWarehouse ?? '', scrap: w.scrapWarehouse ?? '',
      start: isoDay(w.plannedStart) || todayIso(), due: isoDay(w.dueDate), remarks: w.remarks ?? '',
      bomSource: w.bomSource ?? '', bomRef: w.bomRef ?? '', bomVersion: w.bomVersion, priority: w.priority ?? 'Normal'
    });
  }, [existing.data]);

  const term = useDebounced(search);
  // items that have a BOM of either owner (SAP or portal), one row per item
  const boms = useLoad(() => bomApi.list({ search: term, status: 'Active', page: 1, pageSize: 40 }).then((r) => ({ ...r, items: r.items.filter((b, i, all) => all.findIndex((x) => x.itemCode === b.itemCode) === i).slice(0, 12) })), `wizard-boms:${term}`);
  const lines = useLoad(() => execution.planLines(), 'wizard-lines');
  // the BOMs usable for this item today, from SAP and the portal alike; the suggested one is chosen for the user
  const choices = useLoad(() => (form.itemCode ? bomApi.forItem(form.itemCode) : Promise.resolve(null)), `wizard-bom-choices:${form.itemCode}`);
  const bomDoc = useLoad(() => (form.bomRef && form.bomSource ? bomApi.get(form.bomSource, form.bomRef, form.bomVersion ?? undefined) : Promise.resolve(null)), `wizard-bom:${form.bomSource}:${form.bomRef}:${form.bomVersion}`);
  useEffect(() => {
    const d = bomDoc.data;
    if (fromBom && d) setForm((f) => (f.itemName ? f : { ...f, itemName: d.itemName ?? '', warehouse: f.warehouse || d.warehouse || '', quantity: f.quantity || String(d.quantity) }));
  }, [bomDoc.data]);   // eslint-disable-line react-hooks/exhaustive-deps
  useEffect(() => {
    const c = choices.data;
    if (!c?.suggestedCode || editId) return;
    setForm((f) => (f.bomRef ? f : { ...f, bomSource: c.suggestedSource ?? '', bomRef: c.suggestedCode ?? '', bomVersion: c.suggestedVersion }));
  }, [choices.data, editId]);
  // only routings that are active and effective today are offered; when exactly one is valid it is chosen for the user
  const options = useLoad(() => (form.itemCode ? execution.routingOptions(form.itemCode) : Promise.resolve(null)), `wizard-routing-options:${form.itemCode}`);
  const picked = useLoad(() => (form.routingId ? masters.routing(+form.routingId) : Promise.resolve(null)), `wizard-routing:${form.routingId}`);
  useEffect(() => {
    const suggested = options.data?.suggestedId;
    if (suggested && !editId) setForm((f) => (f.routingId ? f : { ...f, routingId: String(suggested) }));
  }, [options.data, editId]);
  const warehouses = useLoad(() => ppc.warehouses(), 'wizard-warehouses');

  const input = (): OrderInput => ({
    planId: form.from === 'plan' ? form.planId : null, planLineId: form.from === 'plan' ? form.planLineId : null, itemCode: form.itemCode, quantity: Number(form.quantity), executionMode: form.mode,
    routingId: form.routingId ? +form.routingId : null, warehouse: form.warehouse || null, sourceWarehouse: form.source || null, wipWarehouse: form.wip || null, scrapWarehouse: form.scrap || null,
    plannedStart: form.start || null, dueDate: form.due || null, remarks: form.remarks || null, version: existing.data?.version ?? 0,
    bomSource: form.bomSource || null, bomRef: form.bomRef || null, bomVersion: form.bomVersion, priority: form.priority
  });
  const bomHasOperations = (bomDoc.data?.operations.length ?? 0) > 0;

  const problem = [
    !form.itemCode ? 'Choose the item to make.' : '',
    !choices.loading && form.itemCode && !form.bomRef ? (choices.data?.message ?? 'Choose a BOM.') : '',
    !(Number(form.quantity) > 0) ? 'Enter a quantity above zero.' : form.mode === 'JobCard' && !bomHasOperations && !form.routingId ? (options.data?.message ?? 'Job card execution needs a routing.') : '',
    '', ''
  ][step];

  async function next() {
    setError(null);
    if (step < 3) return setStep(step + 1);
    setBusy(true);
    try {
      setPreview(editId ? await execution.previewDraft(editId, input()) : await execution.preview(input()));
      setStep(4);
    } catch (err) {
      setError(errorText(err));
    } finally {
      setBusy(false);
    }
  }

  async function save() {
    setBusy(true);
    setError(null);
    try {
      const order = editId ? await execution.updateOrder(editId, input()) : await execution.createOrder(input());
      navigate(`/ppc/work-orders/${order.id}`);
    } catch (err) {
      setError(errorText(err));
      setBusy(false);
    }
  }

  if (editId && existing.loading) return <LoadingState />;
  if (editId && (existing.error || !existing.data)) return <div className="card"><ErrorState message={existing.error ?? 'Work order not found.'} onRetry={existing.reload} /></div>;
  if (existing.data && existing.data.status !== 'Draft') return <Note tone="warning">Only a draft work order can be edited. <Link className="underline" to={`/ppc/work-orders/${editId}`}>Back to {existing.data.number}</Link></Note>;

  const warehouseSelect = (label: string, value: string, key: 'warehouse' | 'source' | 'wip' | 'scrap', emptyText: string, disabled = false) => (
    <Field label={label}>
      <select className="ctl w-full" aria-label={label} disabled={disabled} value={value} onChange={(e) => set({ [key]: e.target.value })}>
        <option value="">{emptyText}</option>{(warehouses.data ?? []).map((w) => <option key={w.code} value={w.code}>{w.code} — {w.name}</option>)}
      </select>
    </Field>
  );

  return (
    <div className="space-y-4">
      <PageHeader title={editId ? `Edit ${existing.data!.number}` : 'New work order'} subtitle="Saved as a draft in the portal. Nothing is reserved or written in SAP.">
        <Link className="btn-secondary" to={editId ? `/ppc/work-orders/${editId}` : '/ppc/work-orders'}>Cancel</Link>
      </PageHeader>

      <ol className="panel p-2 flex flex-wrap gap-1" aria-label="Steps">
        {STEPS.map((label, i) => (
          <li key={label}>
            <button type="button" disabled={i > step} aria-current={i === step ? 'step' : undefined} onClick={() => setStep(i)}
              className={`flex items-center gap-2 rounded-lg px-3 py-1.5 text-sm ${i === step ? 'bg-brand-600 text-white' : i < step ? 'text-ink-primary hover:bg-surface-tertiary' : 'text-ink-tertiary'}`}>
              <span className="flex h-5 w-5 items-center justify-center rounded-full border text-xs">{i < step ? <Check className="h-3 w-3" /> : i + 1}</span>{label}
            </button>
          </li>
        ))}
      </ol>

      {step === 0 && (
        <div className="card space-y-3">
          <div className="flex gap-4 text-sm">
            {(['item', 'plan'] as const).map((v) => (
              <label key={v} className="flex items-center gap-1.5"><input type="radio" name="from" checked={form.from === v} disabled={!!editId} onChange={() => set({ from: v, itemCode: '', itemName: '', planId: null, planLineId: null, routingId: '', warehouse: '', quantity: '', bomSource: '', bomRef: '', bomVersion: null })} />{v === 'item' ? 'Choose an item' : 'From an approved production plan'}</label>
            ))}
          </div>
          {form.itemCode && <Note>Selected: <b>{form.itemCode}</b> {form.itemName}</Note>}
          {!editId && form.from === 'item' && (
            <>
              <input className="ctl w-full max-w-md" aria-label="Search items" placeholder="Search items that have a production BOM" value={search} onChange={(e) => setSearch(e.target.value)} />
              {boms.error ? <p className="text-danger text-sm">{boms.error}</p> : boms.loading ? <LoadingState /> : (
                <table className="sheet">
                  <thead><tr><th>Item</th><th>BOM quantity</th><th>Components</th><th>Warehouse</th><th /></tr></thead>
                  <tbody>{(boms.data?.items ?? []).map((b) => (
                    <tr key={b.itemCode} className="border-b border-border" data-item={b.itemCode}>
                      <td className="px-3 py-1.5">{b.itemCode}<div className="text-xs text-ink-tertiary">{b.itemName}</div></td><td className="px-3">{qty.format(b.quantity)}</td><td className="px-3">{b.components}</td><td className="px-3">{b.warehouse ?? '—'}</td>
                      <td className="px-3"><button type="button" className="btn-secondary btn-compact" onClick={() => set({ itemCode: b.itemCode, itemName: b.itemName ?? '', warehouse: b.warehouse ?? '', routingId: '', bomSource: '', bomRef: '', bomVersion: null })}>{form.itemCode === b.itemCode ? 'Selected' : 'Select'}</button></td>
                    </tr>
                  ))}</tbody>
                </table>
              )}
            </>
          )}
          {!editId && form.from === 'plan' && (lines.loading ? <LoadingState /> : lines.error ? <p className="text-danger text-sm">{lines.error}</p> : !lines.data!.length ? <Note>No approved plan has quantity left.</Note> : (
            <Field label="Approved plan line">
              <select className="ctl w-full" value={form.planLineId ?? ''} onChange={(e) => {
                const l = lines.data!.find((x) => String(x.planLineId) === e.target.value);
                set(l ? { planId: l.planId, planLineId: l.planLineId, itemCode: l.itemCode, itemName: l.itemName ?? '', warehouse: l.warehouse, quantity: String(l.open), routingId: '', bomSource: '', bomRef: '', bomVersion: null } : { planId: null, planLineId: null, itemCode: '', bomSource: '', bomRef: '', bomVersion: null });
              }}>
                <option value="">Choose…</option>{lines.data!.map((l) => <option key={l.planLineId} value={l.planLineId}>PP-{String(l.planId).padStart(6, '0')} {l.planName} · {l.itemCode} · {qty.format(l.open)} left</option>)}
              </select>
            </Field>
          ))}
        </div>
      )}

      {step === 1 && (
        <div className="card space-y-3">
          <h2 className="font-semibold text-ink-primary">Choose the BOM for {form.itemCode}</h2>
          {choices.loading ? <LoadingState /> : choices.error ? <ErrorState message={choices.error} onRetry={choices.reload} /> : !choices.data?.options.length ? (
            <Note tone="warning">{choices.data?.message} <Link className="underline" to="/ppc/bom/new">Create a portal BOM</Link></Note>
          ) : (
            <div role="radiogroup" aria-label="BOM" className="grid gap-2 md:grid-cols-2">
              {choices.data.options.map((o) => {
                const picked = form.bomRef === o.code && form.bomSource === o.source && (o.source === 'SAP' || form.bomVersion === o.versionNo);
                return (
                  <label key={`${o.source}:${o.code}:${o.versionNo}`} data-bom-option={o.code} className={`flex cursor-pointer items-start gap-3 rounded-lg border p-3 ${picked ? 'border-brand-600 bg-brand-50/50 dark:bg-brand-900/20' : 'border-border'}`}>
                    <input type="radio" name="bom" className="mt-1" checked={picked} onChange={() => set({ bomSource: o.source, bomRef: o.code, bomVersion: o.source === 'Portal' ? o.versionNo : null })} />
                    <span className="text-sm">
                      <span className="font-medium text-ink-primary">{o.source === 'SAP' ? `SAP BOM ${o.code}` : `${o.code} v${o.versionNo}`}</span>
                      {o.isDefault && <span className="badge-info ml-2">Default</span>}
                      <span className="block text-xs text-ink-tertiary">{o.source === 'SAP' ? 'Read from SAP, no operations' : 'Portal'} · {o.components} components · {o.source === 'SAP' ? 'routing needed for operations' : `${o.operations} operations`} · per {qty.format(o.quantity)} {o.uom}</span>
                    </span>
                  </label>
                );
              })}
            </div>
          )}
          {form.bomRef && (bomDoc.loading ? <LoadingState /> : bomDoc.error ? <ErrorState message={bomDoc.error} onRetry={bomDoc.reload} /> : bomDoc.data && (
            <>
              <p className="text-xs text-ink-tertiary">Quantities below are for {qty.format(bomDoc.data.quantity)} {bomDoc.data.uom}. {bomDoc.data.multiLevel ? 'Sub-assemblies with their own BOM are replaced by their materials when the work order is made.' : ''}</p>
              <table className="sheet" data-table="bom-components">
                <thead><tr><th>Component</th><th>Quantity</th><th>Scrap %</th><th>UOM</th><th>Warehouse</th><th>Rate</th></tr></thead>
                <tbody>{bomDoc.data.lines.map((c) => <tr key={c.lineNo} className="border-b border-border"><td className="px-3 py-1.5">{c.itemCode}<div className="text-xs text-ink-tertiary">{c.itemName}</div></td><td className="px-3 tabular-nums">{qty.format(c.quantity)}</td><td className="px-3 tabular-nums">{c.scrapPercent ? qty.format(c.scrapPercent) : '—'}</td><td className="px-3">{c.uom}</td><td className="px-3">{c.warehouse ?? '—'}</td><td className="px-3 tabular-nums">{c.rate ? qty.format(c.rate) : '—'}</td></tr>)}</tbody>
              </table>
              {bomDoc.data.operations.length > 0 ? (
                <div data-table="bom-operations">
                  <h3 className="text-sm font-semibold text-ink-primary mb-1">Operations from this BOM</h3>
                  <table className="sheet">
                    <thead><tr><th>Seq</th><th>Operation</th><th>Workstation</th><th>Setup min</th><th>Run min / batch</th><th>Batch</th><th>Quality</th></tr></thead>
                    <tbody>{bomDoc.data.operations.map((o) => <tr key={o.sequence} className="border-b border-border"><td className="px-3 py-1.5">{o.sequence}</td><td className="px-3">{o.operationName}</td><td className="px-3">{o.workstationName}</td><td className="px-3 tabular-nums">{qty.format(o.setupMinutes)}</td><td className="px-3 tabular-nums">{qty.format(o.runMinutes)}</td><td className="px-3 tabular-nums">{qty.format(o.batchSize)}</td><td className="px-3">{o.qualityCheck ? 'Required' : '—'}</td></tr>)}</tbody>
                  </table>
                </div>
              ) : <Note>This BOM has no operations of its own, so the operations come from a routing, chosen in the next step.</Note>}
            </>
          ))}
        </div>
      )}

      {step === 2 && (
        <div className="card grid gap-3 sm:grid-cols-3">
          {form.bomRef && bomDoc.data && (
            <div className="sm:col-span-3 flex flex-wrap items-center gap-x-6 gap-y-1 text-sm" data-section="order-source">
              <span>BOM <b>{form.bomSource === 'SAP' ? `SAP ${form.bomRef}` : `${form.bomRef} v${form.bomVersion}`}</b></span>
              <span>Item <b data-field="item">{form.itemCode}</b> {bomDoc.data.itemName}</span>
              <span>BOM quantity <b>{qty.format(bomDoc.data.quantity)} {bomDoc.data.uom}</b></span>
            </div>
          )}
          <Field label="Quantity"><input className="ctl w-full" type="number" min={0} step="any" value={form.quantity} onChange={(e) => set({ quantity: e.target.value })} /></Field>
          <Field label="Execution mode">
            <select className="ctl w-full" value={form.mode} onChange={(e) => set({ mode: e.target.value })}><option value="JobCard">Job card based</option><option value="Direct">Direct work order based</option></select>
          </Field>
          {bomHasOperations ? (
            <div className="sm:col-span-2"><Note>The operations come from the BOM ({form.bomRef}{form.bomVersion ? ` v${form.bomVersion}` : ''}), so no routing is needed. They are listed in the BOM step and in the review.</Note></div>
          ) : (<>
          <Field label={form.mode === 'JobCard' ? 'Routing (required)' : 'Routing (optional)'}>
            <select className="ctl w-full" aria-label="Routing" value={form.routingId} onChange={(e) => set({ routingId: e.target.value })}>
              <option value="">{form.mode === 'Direct' ? 'No routing' : 'Choose…'}</option>
              {(options.data?.options ?? []).map((r) => <option key={r.id} value={r.id}>{r.code} v{r.versionNo} — {r.name} ({r.operations} operations)</option>)}
            </select>
          </Field>
          {options.data?.suggestedId && String(options.data.suggestedId) === form.routingId && <p className="text-sm text-ink-tertiary sm:col-span-3">Selected automatically: this is the only active routing that is effective today.</p>}
          {!options.loading && options.data?.message && !form.routingId && <p className="text-sm text-warning sm:col-span-3">{options.data.message} <Link className="underline" to="/ppc/routings/new">Create a routing</Link></p>}
          </>)}
          {form.bomRef && bomDoc.data && Number(form.quantity) > 0 && (() => {
            const d = bomDoc.data; const f = Number(form.quantity) / d.quantity;
            const rows = d.lines.map((c) => ({ ...c, required: c.quantity * f * (1 + c.scrapPercent / 100) }));
            const cost = rows.reduce((a, r) => a + r.required * r.rate, 0);
            return (
              <div className="sm:col-span-3 overflow-x-auto" data-table="required-materials">
                <h3 className="text-sm font-semibold text-ink-primary mb-1">Required materials for {qty.format(Number(form.quantity))} {d.uom}</h3>
                <table className="sheet"><thead><tr><th>Item</th><th>Per BOM</th><th>Required</th><th>UOM</th><th>Rate</th><th>Amount</th></tr></thead>
                  <tbody>{rows.map((r) => <tr key={r.lineNo} className="border-b border-border" data-material={r.itemCode}><td className="px-3 py-1.5">{r.itemCode}<div className="text-xs text-ink-tertiary">{r.itemName}</div></td><td className="px-3 tabular-nums">{qty.format(r.quantity)}</td><td className="px-3 tabular-nums" data-cell="required">{qty.format(r.required)}</td><td className="px-3">{r.uom}</td><td className="px-3 tabular-nums">{r.rate ? qty.format(r.rate) : '—'}</td><td className="px-3 tabular-nums">{r.rate ? qty.format(r.required * r.rate) : '—'}</td></tr>)}</tbody>
                  <tfoot><tr><td colSpan={5} className="px-3 py-1.5 text-right text-xs text-ink-tertiary">Material cost (scrap allowance included; items without a rate use the SAP price in the review)</td><td className="px-3 font-semibold tabular-nums" data-cell="material-cost">{qty.format(cost)}</td></tr></tfoot></table>
              </div>
            );
          })()}
          {!bomHasOperations && form.routingId && (
            <div className="sm:col-span-3 overflow-x-auto" data-table="routing-operations">
              <h3 className="text-sm font-semibold text-ink-primary mb-1">Operations that will be on the work order</h3>
              {picked.loading ? <LoadingState /> : picked.error ? <p className="text-danger text-sm">{picked.error}</p> : (
                <table className="sheet">
                  <thead><tr><th>Seq</th><th>Operation</th><th>Workstation</th><th>Setup min</th><th>Run min/unit</th><th>Planned min</th><th>Quality</th></tr></thead>
                  <tbody>{(picked.data?.lines ?? []).map((l) => (
                    <tr key={l.sequence} className="border-b border-border"><td className="px-3 py-1.5">{l.sequence}</td><td className="px-3">{l.operationName}</td><td className="px-3">{l.workstationName ?? '—'}</td>
                      <td className="px-3 tabular-nums">{qty.format(l.setupMinutes)}</td><td className="px-3 tabular-nums">{qty.format(l.runMinutes)}</td>
                      <td className="px-3 tabular-nums">{qty.format(l.setupMinutes + l.runMinutes * (Number(form.quantity) || 0))}</td><td className="px-3">{l.qualityCheck ? 'Required' : '—'}</td></tr>
                  ))}</tbody>
                </table>
              )}
            </div>
          )}
        </div>
      )}

      {step === 3 && (
        <div className="card grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
          {warehouseSelect('Source warehouse', form.source, 'source', 'As in the BOM')}
          {warehouseSelect('WIP warehouse', form.wip, 'wip', 'Not set')}
          {warehouseSelect('Finished goods warehouse', form.warehouse, 'warehouse', 'BOM default', form.from === 'plan')}
          {warehouseSelect('Scrap warehouse', form.scrap, 'scrap', 'Not set')}
          <Field label="Planned start"><input className="ctl w-full" type="date" value={form.start} onChange={(e) => set({ start: e.target.value })} /></Field>
          {form.from === 'item' && <Field label="Due date"><input className="ctl w-full" type="date" value={form.due} onChange={(e) => set({ due: e.target.value })} /></Field>}
          <Field label="Priority"><select className="ctl w-full" aria-label="Priority" value={form.priority} onChange={(e) => set({ priority: e.target.value })}>{['Low', 'Normal', 'High', 'Urgent'].map((p) => <option key={p}>{p}</option>)}</select></Field>
          <div className="sm:col-span-2"><Field label="Remarks"><input className="ctl w-full" maxLength={500} value={form.remarks} onChange={(e) => set({ remarks: e.target.value })} /></Field></div>
          {warehouses.error && <p className="text-danger text-sm">{warehouses.error}</p>}
        </div>
      )}

      {step === 4 && preview && (
        <div className="space-y-4">
          {preview.warnings.map((w) => <Note key={w} tone="warning">{w}</Note>)}
          <div className="panel p-3 text-sm flex flex-wrap gap-x-6 gap-y-1">
            <span><b>{preview.itemCode}</b> {preview.itemName}</span><span>Quantity {qty.format(Number(form.quantity))}</span><span>Finished goods to {preview.warehouse}</span>
            <span>Planned {day(preview.plannedStart)} to {preview.plannedEnd ? day(preview.plannedEnd) : '—'}</span><span>{qty.format(preview.plannedMinutes)} planned minutes</span>
            <span data-review="bom">BOM {preview.bomSource} {preview.bomRef}{preview.bomVersion ? ` v${preview.bomVersion}` : ''} · operations from {preview.operationsFrom}</span>
            <span>Material cost {qty.format(preview.materialCost)} · operation cost {qty.format(preview.operationCost)}</span>
          </div>
          <div className="card p-0 overflow-x-auto">
            <h2 className="font-semibold text-ink-primary px-4 py-3">Materials</h2>
            <table className="sheet" data-table="materials">
              <thead><tr><th>Item</th><th>Warehouse</th><th>Required</th><th>Available</th><th>Shortage</th><th>UOM</th></tr></thead>
              <tbody>{preview.materials.map((m, i) => (
                <tr key={i} className="border-b border-border">
                  <td className="px-3 py-1.5">{m.itemCode}<div className="text-xs text-ink-tertiary">{m.itemName}</div></td><td className="px-3">{m.warehouse ?? '—'}</td><td className="px-3 tabular-nums">{qty.format(m.requiredQty)}</td>
                  <td className="px-3 tabular-nums">{m.availableQty == null ? '—' : qty.format(m.availableQty)}</td>
                  <td className="px-3 tabular-nums">{m.kind && m.kind !== 'Material' ? <span className="badge-neutral">{m.kind}</span> : m.shortageQty ? <span className="badge-danger">{qty.format(m.shortageQty)}</span> : <span className="badge-success">None</span>}</td><td className="px-3">{m.uom}</td>
                </tr>
              ))}</tbody>
            </table>
          </div>
          {preview.operations.length > 0 && (
            <div className="card p-0 overflow-x-auto">
              <h2 className="font-semibold text-ink-primary px-4 py-3">Operations <span className="text-xs font-normal text-ink-tertiary">(estimate from calendar hours; other work on the workstation is not considered)</span></h2>
              <table className="sheet" data-table="operations">
                <thead><tr><th>Seq</th><th>Operation</th><th>Workstation</th><th>Setup min</th><th>Run min/unit</th><th>Total min</th><th>Start</th><th>End</th></tr></thead>
                <tbody>{preview.operations.map((o) => <tr key={o.sequence} className="border-b border-border"><td className="px-3 py-1.5">{o.sequence}</td><td className="px-3">{o.operationName}</td><td className="px-3">{o.workstationName}</td><td className="px-3">{qty.format(o.setupMinutes ?? 0)}</td><td className="px-3">{qty.format(o.runMinutes ?? 0)}</td><td className="px-3">{qty.format(o.plannedMinutes)}</td><td className="px-3">{day(o.plannedStart)}</td><td className="px-3">{day(o.plannedEnd)}</td></tr>)}</tbody>
              </table>
            </div>
          )}
        </div>
      )}

      {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
      <div className="flex flex-wrap items-center justify-between gap-3">
        <button type="button" className="btn-secondary" disabled={step === 0 || busy} onClick={() => setStep(step - 1)}>Back</button>
        <span className="text-sm text-ink-tertiary">{problem}</span>
        {step < 4
          ? <button type="button" className="btn-primary" disabled={!!problem || busy || (step === 1 && (choices.loading || bomDoc.loading))} onClick={next}>{busy ? 'Checking…' : step === 3 ? 'Review' : 'Next'}</button>
          : <button type="button" className="btn-primary" disabled={busy || !preview} onClick={save}>{busy ? 'Saving…' : editId ? 'Save draft' : 'Create work order'}</button>}
      </div>
    </div>
  );
}
