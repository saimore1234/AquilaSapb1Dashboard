import { useState } from 'react';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { useLoad } from '../shared';
import { DocLink, SalesOrderLink } from '../kit/links';
import { StatusBadge } from '../kit/status';
import { fmt } from '../kit/table';
import { InfoGrid, Notice, Section } from '../kit/document';
import { decisions } from './decisions';

const num = (v: string) => (v.trim() === '' ? null : Number(v));

/**
 * Item Planning's view of how an item was really covered: the default recommendation (only a suggestion), the latest MRP decision, the
 * decision history and audit, the supplier defaults the MRP offers for buying, BOM availability and lead time.
 */
export function ItemDecisionPanel({ itemCode, canEdit, onClose }: { itemCode: string; canEdit: boolean; onClose: () => void }) {
  const toast = useToast();
  const insight = useLoad(() => decisions.insight(itemCode), `item-insight:${itemCode}`);
  const [f, setF] = useState({ supplier: '', sic: '', uom: '', price: '', currency: '', moq: '', mult: '', lead: '', isDefault: false });
  const [busy, setBusy] = useState(false);
  const d = insight.data;

  async function saveSupplier() {
    setBusy(true);
    try {
      await decisions.saveSupplier(itemCode, f.supplier.trim(), { supplierItemCode: f.sic.trim() || null, purchaseUom: f.uom.trim() || null, price: num(f.price), currency: f.currency.trim() || null,
        minOrderQty: num(f.mult === '' ? f.moq : f.moq), orderMultiple: num(f.mult), leadTimeDays: num(f.lead), isDefault: f.isDefault });
      toast.show({ variant: 'success', title: `Supplier ${f.supplier} saved for ${itemCode}` });
      setF({ supplier: '', sic: '', uom: '', price: '', currency: '', moq: '', mult: '', lead: '', isDefault: false });
      insight.reload();
    } catch (err) {
      toast.show({ variant: 'error', title: 'Supplier not saved', description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }

  return (
    <Section title={`${itemCode}: make / buy history and supplier defaults`} actions={<button className="btn-ghost" onClick={onClose}>Close</button>} className="space-y-0">
      <div className="p-4 space-y-4" data-section="item-decisions">
        {insight.loading && !d ? <p className="text-sm text-ink-tertiary">Loading…</p> : insight.error ? <Notice tone="danger">{insight.error}</Notice> : d && (
          <>
            <Notice>The planning method is only the <b>default suggestion</b>. In each MRP the planner can make, buy or split the same item; that choice never changes this setting.</Notice>
            <InfoGrid cols={4} items={[
              { label: 'Default recommendation', value: d.defaultRecommendation ?? 'None (the planner decides)', hideEmpty: false },
              { label: 'Latest MRP decision', value: d.latest ? <span data-latest-decision>{d.latest.decision ?? 'Undecided'} · make {fmt.qty(d.latest.makeQty)} / buy {fmt.qty(d.latest.buyQty)} · <DocLink value={d.latest.mrpNumber} /> v{d.latest.versionNo}</span> : 'No MRP yet', hideEmpty: false },
              { label: 'Usable BOMs', value: `${d.usableBoms}${d.bomMessage ? ` · ${d.bomMessage}` : ''}`, hideEmpty: false },
              { label: 'Lead time', value: d.leadTimeDays != null ? `${d.leadTimeDays} days` : '—', hideEmpty: false },
              { label: 'Default warehouse', value: d.defaultWarehouse ?? '—', hideEmpty: false },
              { label: 'SAP preferred vendor', value: d.sapPreferredSupplier ?? '—', hideEmpty: false }
            ]} />
            <div>
              <h3 className="text-sm font-semibold mb-1">Supplier defaults</h3>
              <table className="sheet" data-table="item-suppliers"><thead><tr><th>Supplier</th><th>Default</th><th>Supplier item</th><th>UOM</th><th className="num">Price</th><th className="num">MOQ</th><th className="num">Multiple</th><th className="num">Lead time</th>{canEdit && <th />}</tr></thead>
                <tbody>
                  {d.suppliers.map((s) => <tr key={s.supplierCode} data-supplier={s.supplierCode}><td className="px-3 py-1">{s.supplierCode}<div className="text-xs text-ink-tertiary">{s.supplierName}</div></td><td className="px-3">{s.isDefault ? <StatusBadge status="Default" /> : ''}</td>
                    <td className="px-3">{s.supplierItemCode ?? '—'}</td><td className="px-3">{s.purchaseUom ?? '—'}</td><td className="px-3 num">{s.price == null ? '—' : `${fmt.money(s.price)} ${s.currency ?? ''}`}</td>
                    <td className="px-3 num">{fmt.qty(s.minOrderQty)}</td><td className="px-3 num">{fmt.qty(s.orderMultiple)}</td><td className="px-3 num">{s.leadTimeDays ?? '—'}</td>
                    {canEdit && <td className="px-3"><button className="btn-ghost !py-1 text-danger" onClick={() => void decisions.deleteSupplier(itemCode, s.supplierCode).then(() => insight.reload()).catch((e) => toast.show({ variant: 'error', title: 'Not removed', description: errorText(e) }))}>Remove</button></td>}</tr>)}
                  {d.suppliers.length === 0 && <tr><td colSpan={9} className="px-3 py-3 text-sm text-ink-tertiary">No supplier defaults. The MRP then uses Item Planning's preferred supplier or SAP's preferred vendor, without a price.</td></tr>}
                </tbody></table>
              {canEdit && (
                <div className="mt-2 flex flex-wrap items-end gap-2 text-sm" data-section="add-supplier">
                  <input className="ctl w-24" aria-label="Supplier code" placeholder="Supplier" value={f.supplier} onChange={(e) => setF({ ...f, supplier: e.target.value })} />
                  <input className="ctl w-28" aria-label="Supplier item code" placeholder="Supplier item" value={f.sic} onChange={(e) => setF({ ...f, sic: e.target.value })} />
                  <input className="ctl w-16" aria-label="Purchase UOM" placeholder="UOM" value={f.uom} onChange={(e) => setF({ ...f, uom: e.target.value })} />
                  <input className="ctl w-20" aria-label="Supplier price" placeholder="Price" type="number" min={0} step="any" value={f.price} onChange={(e) => setF({ ...f, price: e.target.value })} />
                  <input className="ctl w-14" aria-label="Supplier currency" placeholder="Cur" maxLength={3} value={f.currency} onChange={(e) => setF({ ...f, currency: e.target.value })} />
                  <input className="ctl w-16" aria-label="Supplier MOQ" placeholder="MOQ" type="number" min={0} step="any" value={f.moq} onChange={(e) => setF({ ...f, moq: e.target.value })} />
                  <input className="ctl w-16" aria-label="Supplier order multiple" placeholder="Multiple" type="number" min={0} step="any" value={f.mult} onChange={(e) => setF({ ...f, mult: e.target.value })} />
                  <input className="ctl w-16" aria-label="Supplier lead time" placeholder="Days" type="number" min={0} value={f.lead} onChange={(e) => setF({ ...f, lead: e.target.value })} />
                  <label className="flex items-center gap-1"><input type="checkbox" checked={f.isDefault} onChange={(e) => setF({ ...f, isDefault: e.target.checked })} />Default</label>
                  <button className="btn-secondary" disabled={busy || !f.supplier.trim()} onClick={() => void saveSupplier()}>Save supplier</button>
                </div>
              )}
            </div>
            <div>
              <h3 className="text-sm font-semibold mb-1">MRP decisions</h3>
              <table className="sheet" data-table="item-decision-history"><thead><tr><th>MRP</th><th>Status</th><th>Decision</th><th className="num">Net</th><th className="num">Make</th><th className="num">Buy</th><th>Supplier</th><th>SO</th><th>Warehouse</th><th>Required</th><th>By</th></tr></thead>
                <tbody>
                  {d.history.map((h, i) => <tr key={i}><td className="px-3 py-1"><DocLink value={h.mrpNumber} /> v{h.versionNo}</td><td className="px-3"><StatusBadge status={h.status} /></td><td className="px-3">{h.decision ?? '—'}</td>
                    <td className="px-3 num">{fmt.qty(h.netQty)}</td><td className="px-3 num">{fmt.qty(h.makeQty)}</td><td className="px-3 num">{fmt.qty(h.buyQty)}</td><td className="px-3">{h.supplierCode ?? '—'}</td>
                    <td className="px-3"><SalesOrderLink docNum={h.salesOrderNum} /></td><td className="px-3">{h.warehouse}</td><td className="px-3">{fmt.date(h.requiredDate)}</td><td className="px-3 text-xs">{h.updatedBy}</td></tr>)}
                  {d.history.length === 0 && <tr><td colSpan={11} className="px-3 py-3 text-sm text-ink-tertiary">This item has not been in an MRP decision yet.</td></tr>}
                </tbody></table>
            </div>
            {d.audit.length > 0 && (
              <div>
                <h3 className="text-sm font-semibold mb-1">Decision audit</h3>
                <table className="sheet" data-table="item-decision-audit"><thead><tr><th>When</th><th>Who</th><th>MRP</th><th>Action</th><th>Before</th><th>After</th><th>Reason</th></tr></thead>
                  <tbody>{d.audit.slice(0, 30).map((a, i) => <tr key={i}><td className="px-3 py-1 text-xs">{fmt.dateTime(a.changedAt)}</td><td className="px-3">{a.changedBy}</td><td className="px-3"><DocLink value={a.mrpNumber} /> v{a.versionNo}</td><td className="px-3">{a.action}</td>
                    <td className="px-3 text-xs">{a.oldDecision ? `${a.oldDecision} ${fmt.qty(a.oldMakeQty)}/${fmt.qty(a.oldBuyQty)} ${a.oldSupplier ?? ''}` : '—'}</td>
                    <td className="px-3 text-xs">{a.newDecision ?? '—'} {fmt.qty(a.newMakeQty)}/{fmt.qty(a.newBuyQty)} {a.newSupplier ?? ''}</td><td className="px-3 text-xs">{a.reason ?? ''}</td></tr>)}</tbody></table>
              </div>
            )}
          </>
        )}
      </div>
    </Section>
  );
}
