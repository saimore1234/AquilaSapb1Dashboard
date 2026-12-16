import { FormEvent, useEffect, useMemo, useRef, useState } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { ArrowLeft, Loader2, Plus, Search, Trash2 } from 'lucide-react';
import { useAuth } from '../../context/AuthContext';
import { useToast } from '../../context/ToastContext';
import ItemPicker from '../purchase/ItemPicker';
import { getWarehouses } from '../../api/warehouses';
import { apiError, createDocument, findDocType, getCopyFrom, getItemPrice, newIdempotencyKey, type CopyFrom } from '../../api/sapCreate';
import { getDocumentSeries, type DocumentSeries } from '../../api/series';
import { CreateItemModal } from './MasterModals';
import BusinessPartnerSelect from './BusinessPartnerSelect';
import { ErrorBox, Field, SapWritesOffBanner, SubmitButton, useLookup, useSapWritesEnabled } from './formKit';
import type { ItemListItem, Warehouse } from '../../types';

interface Row {
  id: number; itemCode: string; itemName: string; qty: string; wh: string; price: string; disc: string; tax: string;
  baseKind?: string; baseEntry?: number; baseLine?: number; maxQty?: number;
}
let rid = 1;
const blankRow = (): Row => ({ id: rid++, itemCode: '', itemName: '', qty: '1', wh: '', price: '', disc: '', tax: '' });
const today = () => new Date().toISOString().slice(0, 10);
const num = (s: string) => (s.trim() === '' ? 0 : Number(s));

/**
 * One create form for every purchase/sales document type. The behaviour that differs between types (supplier vs customer,
 * which documents it can be copied from, the due-date wording, the SAP entity) comes from the document type — each document
 * is sent to its own SAP endpoint; they are not treated as interchangeable.
 */
export default function DocumentCreate({ module, kind }: { module: 'purchase' | 'sales'; kind: string }) {
  const type = findDocType(module, kind)!;
  const purchase = module === 'purchase';
  const { user } = useAuth();
  const toast = useToast();
  const navigate = useNavigate();
  const [params] = useSearchParams();
  const enabled = useSapWritesEnabled();
  const taxes = useLookup('tax-codes'); const priceLists = useLookup('price-lists', !purchase);
  const [whs, setWhs] = useState<Warehouse[]>([]);
  const [card, setCard] = useState(''); const [cardName, setCardName] = useState('');
  const [docDate, setDocDate] = useState(today()); const [dueDate, setDueDate] = useState(''); const [ref, setRef] = useState(''); const [remarks, setRemarks] = useState('');
  const [priceList, setPriceList] = useState('');
  const [rows, setRows] = useState<Row[]>([blankRow()]);
  const [pickFor, setPickFor] = useState<number | null>(null); const [newItemFor, setNewItemFor] = useState<number | null>(null);
  const [copy, setCopy] = useState<CopyFrom | null>(null);
  const [error, setError] = useState<string | null>(null); const [busy, setBusy] = useState(false); const [loadingCopy, setLoadingCopy] = useState(false);
  const idem = useRef(newIdempotencyKey());
  const [seriesInfo, setSeriesInfo] = useState<DocumentSeries | null>(null); const [series, setSeries] = useState('');
  // the SAP series this document type can use; the default is preselected and SAP assigns the number when the document is saved
  useEffect(() => { getDocumentSeries(module, kind).then((d) => { setSeriesInfo(d); setSeries(d.defaultSeries != null ? String(d.defaultSeries) : ''); }).catch(() => setSeriesInfo(null)); }, [module, kind]);

  useEffect(() => { getWarehouses().then(setWhs).catch((e) => setError(apiError(e, 'Failed to load warehouses.'))); }, []);

  // Copy from: ?copyFrom=orders:123 — lines and open quantities are read from the base document in SAP.
  const copyParam = params.get('copyFrom');
  useEffect(() => {
    if (!copyParam) return;
    const [bk, be] = copyParam.split(':');
    if (!bk || !Number(be)) { setError('The copy-from link is not valid.'); return; }
    setLoadingCopy(true);
    getCopyFrom(module, kind, bk, Number(be))
      .then((c) => {
        setCopy(c); setCard(c.cardCode); setCardName(c.cardName ?? '');
        setRows(c.lines.map((l) => ({ id: rid++, itemCode: l.itemCode, itemName: l.description ?? '', qty: String(l.openQuantity), wh: l.warehouseCode ?? '', price: String(l.price), disc: l.discountPercent ? String(l.discountPercent) : '', tax: l.taxCode ?? '', baseKind: c.baseKind, baseEntry: c.baseEntry, baseLine: l.baseLine, maxQty: l.openQuantity })));
      })
      .catch((e) => setError(apiError(e, 'Could not load the base document.')))
      .finally(() => setLoadingCopy(false));
  }, [copyParam, module, kind]);

  const upd = (id: number, p: Partial<Row>) => setRows((r) => r.map((x) => (x.id === id ? { ...x, ...p } : x)));

  async function chooseItem(id: number, item: { itemCode: string; itemName: string }) {
    upd(id, { itemCode: item.itemCode, itemName: item.itemName });
    if (!purchase && priceList) { const p = await getItemPrice(item.itemCode, Number(priceList)).catch(() => null); if (p != null) upd(id, { price: String(p) }); }
  }
  // changing the price list re-prices lines the user has not typed a price for
  async function onPriceList(v: string) {
    setPriceList(v);
    if (!v) return;
    for (const r of rows) if (r.itemCode && !r.baseKind) { const p = await getItemPrice(r.itemCode, Number(v)).catch(() => null); if (p != null) upd(r.id, { price: String(p) }); }
  }

  const totals = useMemo(() => {
    let sub = 0, tax = 0;
    for (const r of rows) {
      const net = num(r.qty) * num(r.price) * (1 - num(r.disc) / 100);
      const rate = taxes.options.find((t) => t.value === r.tax)?.rate ?? 0;
      sub += net; tax += net * (rate / 100);
    }
    return { sub, tax, total: sub + tax };
  }, [rows, taxes.options]);

  function validate(): string | null {
    if (!card) return `${purchase ? 'Supplier' : 'Customer'} is required.`;
    if (!docDate) return 'Posting date is required.';
    if (type.needsDue && !dueDate) return `${type.dueLabel} is required.`;
    if (dueDate && dueDate < docDate && kind !== 'quotations') return 'Due date cannot be before the posting date.';
    if (rows.length === 0) return 'At least one line is required.';
    const seen = new Set<string>();
    for (const [i, r] of rows.entries()) {
      const n = `Line ${i + 1}`;
      if (!r.itemCode) return `${n}: choose an item.`;
      if (!(num(r.qty) > 0)) return `${n} (${r.itemCode}): quantity must be greater than zero.`;
      if (r.maxQty !== undefined && num(r.qty) > r.maxQty) return `${n} (${r.itemCode}): quantity exceeds the open quantity ${r.maxQty} on the base document.`;
      if (!r.baseKind) { if (!r.wh) return `${n} (${r.itemCode}): warehouse is required.`; const k = `${r.itemCode}|${r.wh}`; if (seen.has(k)) return `${n}: ${r.itemCode} in ${r.wh} appears twice — combine the quantities.`; seen.add(k); }
      if (r.price && num(r.price) < 0) return `${n}: price cannot be negative.`;
      if (r.disc && (num(r.disc) < 0 || num(r.disc) > 100)) return `${n}: discount must be between 0 and 100.`;
    }
    return null;
  }

  async function submit(e: FormEvent) {
    e.preventDefault();
    if (busy) return;
    const v = validate();
    if (v) { setError(v); return; }
    setBusy(true); setError(null);
    try {
      const r = await createDocument(module, kind, {
        // only a series other than SAP's default is sent; SAP applies its own default otherwise
        series: seriesInfo?.canChoose && series && Number(series) !== seriesInfo.defaultSeries ? Number(series) : undefined,
        cardCode: card, docDate, dueDate: dueDate || undefined, partnerReference: ref || undefined, remarks: remarks || undefined,
        lines: rows.map((x) => ({
          itemCode: x.itemCode, quantity: num(x.qty), warehouseCode: x.wh || undefined, unitPrice: x.price === '' ? undefined : num(x.price),
          discountPercent: x.disc === '' ? undefined : num(x.disc), taxCode: x.tax || undefined, baseKind: x.baseKind, baseEntry: x.baseEntry, baseLine: x.baseLine
        }))
      }, idem.current);
      toast.show({ variant: 'success', title: `${type.label} created in SAP`, description: `DocNum #${r.docNum}` });
      navigate(`/${module}/${kind}/${r.docEntry}`);
    } catch (err) {
      const m = apiError(err, `Could not create the ${type.label.toLowerCase()}.`);
      setError(m); toast.show({ variant: 'error', title: `${type.label} not created`, description: m });
    } finally { setBusy(false); }
  }

  return (
    <div className="space-y-5 max-w-6xl" data-testid="document-create">
      <Link to={`/${module}/${kind}`} className="inline-flex items-center gap-1.5 text-sm text-ink-secondary hover:text-ink-primary"><ArrowLeft className="h-4 w-4" /> Back to {type.label}s</Link>
      <div className="card">
        <p className="text-xs font-medium text-ink-tertiary uppercase tracking-wide mb-1">New Document</p>
        <h1 className="text-xl font-semibold text-ink-primary">{type.label}</h1>
        <p className="text-sm text-ink-secondary mt-0.5">Creates a real {type.label} in SAP Business One ({user?.companyName || user?.company}).</p>
        {copy && <p className="mt-2 text-sm rounded-lg bg-info-bg text-info px-3 py-2" data-testid="copy-banner">Copied from {copy.baseKind} #{copy.baseDocNum}. Quantities start at the open quantity and cannot exceed it; the link to the base document is kept in SAP.</p>}

        <form onSubmit={submit} className="space-y-5 mt-5" aria-label={`New ${type.label}`}>
          {enabled === false && <SapWritesOffBanner />}
          <ErrorBox message={error} />
          <div className="grid grid-cols-1 md:grid-cols-3 gap-4">
            {seriesInfo && seriesInfo.series.length > 0 && (
              <Field label="Series" hint="SAP assigns the document number when the document is created">
                <select className="input-field" aria-label="Series" value={series} disabled={!seriesInfo.canChoose} onChange={(e) => setSeries(e.target.value)}>
                  {seriesInfo.series.map((s) => <option key={s.series} value={s.series}>{s.seriesName} — next {s.preview}</option>)}
                </select>
                {!seriesInfo.canChoose && <span className="text-xs text-ink-tertiary">The default series is used; you do not have permission to choose another.</span>}
              </Field>
            )}
            <Field label={purchase ? 'Supplier' : 'Customer'} required>
              <BusinessPartnerSelect supplier={purchase} value={card} label={cardName} disabled={!!copy} onChange={(c, n) => { setCard(c); setCardName(n); }} />
            </Field>
            <Field label="Posting date" required><input type="date" className="input-field" aria-label="Posting date" value={docDate} onChange={(e) => setDocDate(e.target.value)} /></Field>
            <Field label={type.dueLabel} required={type.needsDue}><input type="date" className="input-field" aria-label={type.dueLabel} value={dueDate} onChange={(e) => setDueDate(e.target.value)} /></Field>
            <Field label={purchase ? 'Supplier reference no.' : 'Customer PO / reference'}><input className="input-field" value={ref} onChange={(e) => setRef(e.target.value)} /></Field>
            {!purchase && <Field label="Price list" hint="Fills unit prices from the SAP price list"><select className="input-field" aria-label="Price list" value={priceList} onChange={(e) => void onPriceList(e.target.value)}><option value="">None</option>{priceLists.options.map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}</select></Field>}
            <Field label="Remarks"><input className="input-field" value={remarks} onChange={(e) => setRemarks(e.target.value)} /></Field>
          </div>

          <div>
            <div className="flex items-center justify-between mb-2">
              <h2 className="font-semibold text-ink-primary">Lines {loadingCopy && <Loader2 className="inline h-4 w-4 animate-spin" />}</h2>
              {!copy && <button type="button" className="btn-secondary text-sm py-1.5 px-3" onClick={() => setRows((r) => [...r, blankRow()])}><Plus className="h-4 w-4" /> Add line</button>}
            </div>
            <div className="overflow-x-auto rounded-xl border border-border">
              <table className="w-full text-sm">
                <thead className="bg-surface-tertiary text-ink-secondary text-left"><tr>
                  <th className="p-2">#</th><th className="p-2 min-w-[14rem]">Item</th><th className="p-2 w-24">Qty</th><th className="p-2 w-32">Warehouse</th><th className="p-2 w-28">Unit price</th><th className="p-2 w-20">Disc %</th><th className="p-2 w-36">Tax code</th><th className="p-2 w-10" />
                </tr></thead>
                <tbody>
                  {rows.map((r, i) => (
                    <tr key={r.id} className="border-t border-border align-top" data-testid="doc-line">
                      <td className="p-2 text-ink-tertiary">{i + 1}</td>
                      <td className="p-2">
                        <div className="flex gap-1">
                          <button type="button" disabled={!!r.baseKind} onClick={() => setPickFor(r.id)} className="input-field text-left flex items-center gap-2 flex-1 min-w-0" aria-label={`Choose item for line ${i + 1}`}>
                            <Search className="h-4 w-4 shrink-0 text-ink-tertiary" />{r.itemCode ? <span className="truncate"><b>{r.itemCode}</b> <span className="text-ink-tertiary">{r.itemName}</span></span> : <span className="text-ink-tertiary">Search item…</span>}
                          </button>
                          {!r.baseKind && user && <button type="button" className="btn-secondary px-2" title="Create a new item" aria-label={`New item for line ${i + 1}`} onClick={() => setNewItemFor(r.id)}><Plus className="h-4 w-4" /></button>}
                        </div>
                      </td>
                      <td className="p-2"><input className="input-field" aria-label={`Quantity line ${i + 1}`} inputMode="decimal" value={r.qty} onChange={(e) => upd(r.id, { qty: e.target.value })} />{r.maxQty !== undefined && <span className="text-xs text-ink-tertiary">open {r.maxQty}</span>}</td>
                      <td className="p-2"><select className="input-field" aria-label={`Warehouse line ${i + 1}`} value={r.wh} onChange={(e) => upd(r.id, { wh: e.target.value })}><option value="">—</option>{whs.map((w) => <option key={w.warehouseCode} value={w.warehouseCode}>{w.warehouseCode}</option>)}</select></td>
                      <td className="p-2"><input className="input-field" aria-label={`Unit price line ${i + 1}`} inputMode="decimal" value={r.price} onChange={(e) => upd(r.id, { price: e.target.value })} /></td>
                      <td className="p-2"><input className="input-field" aria-label={`Discount line ${i + 1}`} inputMode="decimal" value={r.disc} onChange={(e) => upd(r.id, { disc: e.target.value })} /></td>
                      <td className="p-2"><select className="input-field" aria-label={`Tax line ${i + 1}`} value={r.tax} onChange={(e) => upd(r.id, { tax: e.target.value })}><option value="">Default</option>{taxes.options.map((t) => <option key={t.value} value={t.value}>{t.value}{t.rate != null ? ` (${t.rate}%)` : ''}</option>)}</select></td>
                      <td className="p-2">{(rows.length > 1 || copy) && <button type="button" className="text-ink-tertiary hover:text-danger" aria-label={`Remove line ${i + 1}`} onClick={() => setRows((x) => x.filter((y) => y.id !== r.id))}><Trash2 className="h-4 w-4" /></button>}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <dl className="mt-3 ml-auto max-w-xs text-sm space-y-1" aria-label="Estimated totals">
              <div className="flex justify-between"><dt className="text-ink-secondary">Subtotal</dt><dd className="tabular-nums" data-testid="total-sub">{totals.sub.toFixed(2)}</dd></div>
              <div className="flex justify-between"><dt className="text-ink-secondary">Tax (estimate)</dt><dd className="tabular-nums" data-testid="total-tax">{totals.tax.toFixed(2)}</dd></div>
              <div className="flex justify-between font-semibold"><dt>Total (estimate)</dt><dd className="tabular-nums" data-testid="total-all">{totals.total.toFixed(2)}</dd></div>
              <p className="text-xs text-ink-tertiary">SAP calculates the final tax and totals when the document is created.</p>
            </dl>
          </div>

          <div className="flex justify-end gap-2">
            <Link to={`/${module}/${kind}`} className="btn-secondary">Cancel</Link>
            <SubmitButton busy={busy} disabled={enabled === false || loadingCopy}>Create {type.label} in SAP</SubmitButton>
          </div>
        </form>
      </div>

      <ItemPicker open={pickFor !== null} onClose={() => setPickFor(null)} onSelect={(i: ItemListItem) => { if (pickFor !== null) void chooseItem(pickFor, i); }} />
      <CreateItemModal open={newItemFor !== null} onClose={() => setNewItemFor(null)} onCreated={(code) => { if (newItemFor !== null) void chooseItem(newItemFor, { itemCode: code, itemName: '' }); }} />
    </div>
  );
}
