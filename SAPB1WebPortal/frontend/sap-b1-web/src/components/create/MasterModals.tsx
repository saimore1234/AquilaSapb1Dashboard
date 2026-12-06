import { FormEvent, useEffect, useRef, useState } from 'react';
import Modal from '../ui/Modal';
import { useToast } from '../../context/ToastContext';
import {
  apiError, createCustomer, createItem, createSupplier, createWarehouse, newIdempotencyKey,
  type BpAddress, type CreateBusinessPartnerPayload
} from '../../api/sapCreate';
import { cleanNum, ErrorBox, Field, Select, SapWritesOffBanner, SubmitButton, useLookup, useSapWritesEnabled } from './formKit';
import { getWarehouses } from '../../api/warehouses';
import type { Warehouse } from '../../types';

interface BaseProps { open: boolean; onClose: () => void }
const GSTIN = /^\d{2}[A-Z]{5}\d{4}[A-Z][1-9A-Z]Z[0-9A-Z]$/;

function Shell({ title, subtitle, children, onClose, open }: { title: string; subtitle: string; children: React.ReactNode } & BaseProps) {
  return (
    <Modal open={open} onClose={onClose} variant="sheet" labelledBy="create-master-title">
      <div className="card w-full max-w-3xl mx-auto">
        <h2 id="create-master-title" className="text-lg font-semibold text-ink-primary">{title}</h2>
        <p className="text-sm text-ink-secondary mb-4">{subtitle}</p>
        {children}
      </div>
    </Modal>
  );
}

/** Shared submit lifecycle: one idempotency key per opening of the form, a busy guard against double clicks, server errors shown verbatim. */
function useSubmit<T extends { key: string }>(open: boolean, run: (key: string) => Promise<T>, onCreated: (r: T) => void, onClose: () => void, success: (r: T) => string) {
  const toast = useToast();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const key = useRef(newIdempotencyKey());
  useEffect(() => { if (open) { key.current = newIdempotencyKey(); setError(null); } }, [open]);
  async function submit(e: FormEvent, validate: () => string | null) {
    e.preventDefault();
    if (busy) return;
    const v = validate();
    if (v) { setError(v); return; }
    setBusy(true); setError(null);
    try {
      const r = await run(key.current);
      toast.show({ variant: 'success', title: 'Created in SAP Business One', description: success(r) });
      onCreated(r); onClose();
    } catch (err) { setError(apiError(err, 'Could not create the record.')); } finally { setBusy(false); }
  }
  return { busy, error, submit };
}

// ---------------------------------------------------------------- Item
export function CreateItemModal({ open, onClose, onCreated, initialCode }: BaseProps & { onCreated: (itemCode: string) => void; initialCode?: string }) {
  const enabled = useSapWritesEnabled();
  const groups = useLookup('item-groups', open); const uomGroups = useLookup('uom-groups', open); const makers = useLookup('manufacturers', open);
  const [whs, setWhs] = useState<Warehouse[]>([]);
  useEffect(() => { if (open) getWarehouses().then(setWhs).catch(() => setWhs([])); }, [open]);
  const blank = { code: '', name: '', foreign: '', group: '', inv: true, sales: true, purch: true, invUom: '', salesUom: '', purchUom: '', uomGroup: '',
    hsn: '', gst: 'gstc_Regular', batch: false, serial: false, barcode: '', wh: '', maker: '' };
  const [f, setF] = useState(blank);
  useEffect(() => { if (open) setF({ ...blank, code: initialCode ?? '' }); /* eslint-disable-next-line react-hooks/exhaustive-deps */ }, [open]);
  const set = <K extends keyof typeof blank>(k: K, v: (typeof blank)[K]) => setF((x) => ({ ...x, [k]: v }));
  const { busy, error, submit } = useSubmit(open,
    (key) => createItem({
      itemCode: f.code.trim(), itemName: f.name.trim(), foreignName: f.foreign || undefined, itemGroupCode: cleanNum(f.group),
      inventoryItem: f.inv, salesItem: f.sales, purchaseItem: f.purch, inventoryUom: f.invUom || undefined, salesUom: f.salesUom || undefined,
      purchaseUom: f.purchUom || undefined, uomGroupEntry: cleanNum(f.uomGroup), hsn: f.hsn || undefined, gstTaxCategory: f.gst || undefined,
      manageBatches: f.batch, manageSerials: f.serial, barcode: f.barcode || undefined, defaultWarehouse: f.wh || undefined, manufacturerCode: cleanNum(f.maker)
    }, key),
    (r) => onCreated(r.key), onClose, (r) => `Item ${r.key}`);
  const validate = () => {
    if (!f.code.trim()) return 'Item Code is required.';
    if (!f.name.trim()) return 'Item Name is required.';
    if (!f.group) return 'Item Group is required.';
    if (!f.inv && !f.sales && !f.purch) return 'Tick at least one of Inventory, Sales or Purchase item.';
    if (f.batch && f.serial) return 'An item cannot be managed by both batches and serial numbers.';
    if (f.hsn && !/^\d{4,8}$/.test(f.hsn.trim())) return 'HSN/SAC must be 4 to 8 digits.';
    return null;
  };
  return (
    <Shell open={open} onClose={onClose} title="New Item" subtitle="Creates the item in the SAP Business One Item Master. It becomes available in every purchase and sales document.">
      <form onSubmit={(e) => submit(e, validate)} className="space-y-4" aria-label="New item">
        {enabled === false && <SapWritesOffBanner />}
        <ErrorBox message={error ?? groups.error} />
        <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
          <Field label="Item Code" required><input className="input-field" aria-label="Item Code" value={f.code} maxLength={50} onChange={(e) => set('code', e.target.value)} /></Field>
          <Field label="Item Name" required><input className="input-field" aria-label="Item Name" value={f.name} maxLength={100} onChange={(e) => set('name', e.target.value)} /></Field>
          <Field label="Foreign Name"><input className="input-field" value={f.foreign} onChange={(e) => set('foreign', e.target.value)} /></Field>
          <Field label="Item Group" required><Select id="item-group" value={f.group} onChange={(v) => set('group', v)} options={groups.options} /></Field>
        </div>
        <div className="flex flex-wrap gap-5 text-sm">
          {([['inv', 'Inventory item'], ['sales', 'Sales item'], ['purch', 'Purchase item'], ['batch', 'Manage by batches'], ['serial', 'Manage by serial numbers']] as const).map(([k, label]) => (
            <label key={k} className="inline-flex items-center gap-2"><input type="checkbox" checked={f[k]} onChange={(e) => set(k, e.target.checked)} /> {label}</label>
          ))}
        </div>
        <div className="grid grid-cols-1 sm:grid-cols-3 gap-4">
          <Field label="Inventory UoM"><input className="input-field" value={f.invUom} onChange={(e) => set('invUom', e.target.value)} /></Field>
          <Field label="Sales UoM"><input className="input-field" value={f.salesUom} onChange={(e) => set('salesUom', e.target.value)} /></Field>
          <Field label="Purchase UoM"><input className="input-field" value={f.purchUom} onChange={(e) => set('purchUom', e.target.value)} /></Field>
          <Field label="UoM Group"><Select value={f.uomGroup} onChange={(v) => set('uomGroup', v)} options={uomGroups.options} placeholder="None" /></Field>
          <Field label="HSN / SAC" hint="4 to 8 digits"><input className="input-field" aria-label="HSN" value={f.hsn} onChange={(e) => set('hsn', e.target.value)} /></Field>
          <Field label="GST category">
            <select className="input-field" value={f.gst} onChange={(e) => set('gst', e.target.value)}>
              <option value="gstc_Regular">Regular</option><option value="gstc_Exempt">Exempt</option><option value="gstc_NilRated">Nil rated</option><option value="gstc_NonGST">Non-GST</option>
            </select>
          </Field>
          <Field label="Barcode"><input className="input-field" value={f.barcode} onChange={(e) => set('barcode', e.target.value)} /></Field>
          <Field label="Default warehouse"><Select value={f.wh} onChange={(v) => set('wh', v)} placeholder="None" options={whs.map((w) => ({ value: w.warehouseCode, label: `${w.warehouseCode} — ${w.warehouseName}` }))} /></Field>
          <Field label="Manufacturer / brand"><Select value={f.maker} onChange={(v) => set('maker', v)} options={makers.options} placeholder="None" /></Field>
        </div>
        <div className="flex justify-end gap-2 pt-2"><button type="button" className="btn-secondary" onClick={onClose}>Cancel</button><SubmitButton busy={busy} disabled={enabled === false}>Create Item</SubmitButton></div>
      </form>
    </Shell>
  );
}

// ---------------------------------------------------------------- Business partner
function AddressFields({ title, a, onChange }: { title: string; a: BpAddress; onChange: (a: BpAddress) => void }) {
  const p = (k: keyof BpAddress) => ({ className: 'input-field', value: a[k] ?? '', onChange: (e: React.ChangeEvent<HTMLInputElement>) => onChange({ ...a, [k]: e.target.value }) });
  return (
    <fieldset className="rounded-xl border border-border p-4"><legend className="px-1 text-sm font-medium text-ink-secondary">{title}</legend>
      <div className="grid grid-cols-1 sm:grid-cols-3 gap-3">
        <input {...p('street')} placeholder="Street / address" aria-label={`${title} street`} /><input {...p('city')} placeholder="City" aria-label={`${title} city`} /><input {...p('state')} placeholder="State code" aria-label={`${title} state`} />
        <input {...p('zipCode')} placeholder="PIN code" aria-label={`${title} PIN`} /><input {...p('country')} placeholder="Country code (IN)" aria-label={`${title} country`} /><input {...p('gstin')} placeholder="Address GSTIN" aria-label={`${title} GSTIN`} />
      </div>
    </fieldset>
  );
}

export function CreateBusinessPartnerModal({ open, onClose, onCreated, supplier }: BaseProps & { supplier: boolean; onCreated: (cardCode: string) => void }) {
  const who = supplier ? 'Supplier' : 'Customer';
  const enabled = useSapWritesEnabled();
  const groups = useLookup(supplier ? 'supplier-groups' : 'customer-groups', open); const terms = useLookup('payment-terms', open);
  const blank = { code: '', name: '', group: '', phone: '', email: '', contact: '', gstin: '', pan: '', terms: '', credit: '' };
  const [f, setF] = useState(blank); const [bill, setBill] = useState<BpAddress>({}); const [ship, setShip] = useState<BpAddress>({});
  useEffect(() => { if (open) { setF(blank); setBill({}); setShip({}); } /* eslint-disable-next-line react-hooks/exhaustive-deps */ }, [open]);
  const set = <K extends keyof typeof blank>(k: K, v: string) => setF((x) => ({ ...x, [k]: v }));
  const payload = (): CreateBusinessPartnerPayload => ({
    cardCode: f.code.trim(), cardName: f.name.trim(), groupCode: cleanNum(f.group), phone: f.phone || undefined, email: f.email || undefined, contactPerson: f.contact || undefined,
    gstin: f.gstin.trim().toUpperCase() || undefined, pan: f.pan.trim().toUpperCase() || undefined, paymentTermsCode: cleanNum(f.terms),
    creditLimit: supplier ? undefined : cleanNum(f.credit), billTo: bill, shipTo: ship
  });
  const { busy, error, submit } = useSubmit(open, (key) => (supplier ? createSupplier : createCustomer)(payload(), key), (r) => onCreated(r.key), onClose, (r) => `${who} ${r.key}`);
  const validate = () => {
    if (!f.code.trim()) return `${who} Code is required.`;
    if (f.code.trim().length > 15) return `${who} Code can be at most 15 characters.`;
    if (!f.name.trim()) return `${who} Name is required.`;
    if (!f.group) return `${who} Group is required.`;
    if (f.email && !/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(f.email.trim())) return 'Email address is not valid.';
    if (f.gstin && !GSTIN.test(f.gstin.trim().toUpperCase())) return 'GSTIN is not a valid 15-character GSTIN.';
    return null;
  };
  return (
    <Shell open={open} onClose={onClose} title={`New ${who}`} subtitle={`Creates the ${who.toLowerCase()} as a SAP Business One business partner. The same record is used in every ${supplier ? 'purchase' : 'sales'} document.`}>
      <form onSubmit={(e) => submit(e, validate)} className="space-y-4" aria-label={`New ${who.toLowerCase()}`}>
        {enabled === false && <SapWritesOffBanner />}
        <ErrorBox message={error ?? groups.error} />
        <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
          <Field label={`${who} Code`} required><input className="input-field" aria-label={`${who} Code`} value={f.code} maxLength={15} onChange={(e) => set('code', e.target.value)} /></Field>
          <Field label={`${who} Name`} required><input className="input-field" aria-label={`${who} Name`} value={f.name} onChange={(e) => set('name', e.target.value)} /></Field>
          <Field label="Group" required><Select value={f.group} onChange={(v) => set('group', v)} options={groups.options} /></Field>
          <Field label="Payment terms"><Select value={f.terms} onChange={(v) => set('terms', v)} options={terms.options} placeholder="None" /></Field>
          <Field label="Phone"><input className="input-field" value={f.phone} onChange={(e) => set('phone', e.target.value)} /></Field>
          <Field label="Email"><input className="input-field" aria-label="Email" value={f.email} onChange={(e) => set('email', e.target.value)} /></Field>
          <Field label="Contact person"><input className="input-field" value={f.contact} onChange={(e) => set('contact', e.target.value)} /></Field>
          <Field label="GSTIN" hint="15 characters, e.g. 27AAPFU0939F1ZV"><input className="input-field" aria-label="GSTIN" value={f.gstin} maxLength={15} onChange={(e) => set('gstin', e.target.value)} /></Field>
          <Field label="PAN"><input className="input-field" value={f.pan} maxLength={10} onChange={(e) => set('pan', e.target.value)} /></Field>
          {!supplier && <Field label="Credit limit"><input className="input-field" inputMode="decimal" value={f.credit} onChange={(e) => set('credit', e.target.value)} /></Field>}
        </div>
        <AddressFields title="Billing address" a={bill} onChange={setBill} />
        <AddressFields title="Shipping address" a={ship} onChange={setShip} />
        <div className="flex justify-end gap-2 pt-2"><button type="button" className="btn-secondary" onClick={onClose}>Cancel</button><SubmitButton busy={busy} disabled={enabled === false}>Create {who}</SubmitButton></div>
      </form>
    </Shell>
  );
}

// ---------------------------------------------------------------- Warehouse
export function CreateWarehouseModal({ open, onClose, onCreated }: BaseProps & { onCreated: (code: string) => void }) {
  const enabled = useSapWritesEnabled();
  const blank = { code: '', name: '', street: '', city: '', state: '', zip: '', country: '' };
  const [f, setF] = useState(blank);
  useEffect(() => { if (open) setF(blank); /* eslint-disable-next-line react-hooks/exhaustive-deps */ }, [open]);
  const set = (k: keyof typeof blank, v: string) => setF((x) => ({ ...x, [k]: v }));
  const { busy, error, submit } = useSubmit(open,
    (key) => createWarehouse({ warehouseCode: f.code.trim(), warehouseName: f.name.trim(), street: f.street || undefined, city: f.city || undefined, state: f.state || undefined, zipCode: f.zip || undefined, country: f.country || undefined }, key),
    (r) => onCreated(r.key), onClose, (r) => `Warehouse ${r.key}`);
  const validate = () => (!f.code.trim() ? 'Warehouse Code is required.' : f.code.trim().length > 8 ? 'Warehouse Code can be at most 8 characters.' : !f.name.trim() ? 'Warehouse Name is required.' : null);
  return (
    <Shell open={open} onClose={onClose} title="New Warehouse" subtitle="Creates the warehouse in SAP Business One. Warehouses exist only in SAP — the portal never keeps its own.">
      <form onSubmit={(e) => submit(e, validate)} className="space-y-4" aria-label="New warehouse">
        {enabled === false && <SapWritesOffBanner />}
        <ErrorBox message={error} />
        <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
          <Field label="Warehouse Code" required><input className="input-field" aria-label="Warehouse Code" value={f.code} maxLength={8} onChange={(e) => set('code', e.target.value)} /></Field>
          <Field label="Warehouse Name" required><input className="input-field" aria-label="Warehouse Name" value={f.name} onChange={(e) => set('name', e.target.value)} /></Field>
          <Field label="Street"><input className="input-field" value={f.street} onChange={(e) => set('street', e.target.value)} /></Field>
          <Field label="City"><input className="input-field" value={f.city} onChange={(e) => set('city', e.target.value)} /></Field>
          <Field label="State code"><input className="input-field" value={f.state} onChange={(e) => set('state', e.target.value)} /></Field>
          <Field label="PIN code"><input className="input-field" value={f.zip} onChange={(e) => set('zip', e.target.value)} /></Field>
        </div>
        <div className="flex justify-end gap-2 pt-2"><button type="button" className="btn-secondary" onClick={onClose}>Cancel</button><SubmitButton busy={busy} disabled={enabled === false}>Create Warehouse</SubmitButton></div>
      </form>
    </Shell>
  );
}
