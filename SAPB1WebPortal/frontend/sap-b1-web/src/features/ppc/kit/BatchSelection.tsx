import { useEffect, useMemo, useRef, useState } from 'react';
import Modal from '../../../components/ui/Modal';
import { apiClient } from '../../../api/client';
import { errorText } from '../api';
import { day, qty } from '../shared';

/**
 * Batch selection, the same everywhere a batch-managed item moves (transfers, issue, consumption, return).
 * The list and its figures come from the server (SAP's batches read-only, less what portal documents already moved); the server checks every allocation again.
 */

export interface BatchAllocation { batchNo: string | null; quantity: number }
export interface BatchRow {
  batchNo: string | null; itemCode: string; itemName: string | null; warehouse: string; onHand: number; reserved: number; portalMoved: number; available: number;
  expiryDate: string | null; manufacturingDate: string | null; admissionDate: string | null; status: string; selectable: boolean; reason: string | null;
}
export interface BatchList { itemCode: string; itemName: string | null; warehouse: string; batchManaged: boolean; source: 'Store' | 'WIP'; batches: BatchRow[]; rule: string }

/** Store: the batches of a warehouse. WIP: what a work order (or one job card) holds of each batch for an issue, consumption or return. */
export type BatchSource =
  | { kind: 'store'; warehouse: string }
  | { kind: 'wip'; workOrderId: number; jobCardId?: number | null; movement: 'Issue' | 'Consumption' | 'Return' };

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;
export const batchApi = {
  list: (itemCode: string, source: BatchSource) => source.kind === 'store'
    ? unwrap<BatchList>(apiClient.get('/ppc/batches', { params: { itemCode, warehouse: source.warehouse } }))
    : unwrap<BatchList>(apiClient.get(`/ppc/work-orders/${source.workOrderId}/wip-batches`, { params: { itemCode, kind: source.movement, jobCardId: source.jobCardId ?? undefined } }))
};

const sourceKey = (s: BatchSource) => (s.kind === 'store' ? `store:${s.warehouse}` : `wip:${s.workOrderId}:${s.jobCardId ?? ''}:${s.movement}`);
const rowKey = (b: string | null) => b ?? '(none)';
const round6 = (n: number) => Math.round(n * 1e6) / 1e6;
export const allocated = (a: BatchAllocation[] | null | undefined) => round6((a ?? []).reduce((s, x) => s + x.quantity, 0));

/** Earliest expiry first (the server's order), from selectable batches only. */
export function autoAllocate(rows: BatchRow[], required: number): BatchAllocation[] {
  const out: BatchAllocation[] = [];
  let left = round6(required);
  for (const b of rows) {
    if (left <= 0) break;
    if (!b.selectable || b.available <= 0) continue;
    const take = round6(Math.min(b.available, left));
    out.push({ batchNo: b.batchNo, quantity: take });
    left = round6(left - take);
  }
  return out;
}

export function useBatchList(itemCode: string | null, source: BatchSource | null) {
  const [data, setData] = useState<BatchList | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [round, setRound] = useState(0);
  const key = itemCode && source ? `${itemCode}|${sourceKey(source)}|${round}` : null;
  useEffect(() => {
    if (!itemCode || !source) { setData(null); return; }
    let live = true;
    setLoading(true);
    setError(null);
    batchApi.list(itemCode, source)
      .then((d) => live && setData(d))
      .catch((e) => { if (live) { setData(null); setError(errorText(e)); } })
      .finally(() => live && setLoading(false));
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key]);
  return { data, error, loading, reload: () => setRound((r) => r + 1) };
}

/**
 * The batch selection list: search, warehouse, expiry and stock filters, sorting, several batches with a quantity each, the selected total and what is still
 * to allocate. Confirm needs exactly the required quantity, or less when the transaction allows a smaller quantity (<paramref name="allowPartial"/>).
 */
export function BatchSelectionDialog({ itemCode, itemName, source, required, value, allowPartial = false, warehouses, onConfirm, onClose }: {
  itemCode: string; itemName?: string | null; source: BatchSource; required: number; value: BatchAllocation[]; allowPartial?: boolean;
  /** Store source: other warehouses the user may take the batches from (the line's source warehouse changes with it). */
  warehouses?: string[];
  onConfirm: (allocations: BatchAllocation[], warehouse: string | null) => void; onClose: () => void;
}) {
  const [warehouse, setWarehouse] = useState(source.kind === 'store' ? source.warehouse : '');
  const effective: BatchSource = source.kind === 'store' ? { kind: 'store', warehouse } : source;
  const list = useBatchList(itemCode, effective);
  const [picks, setPicks] = useState<Record<string, string>>(() => Object.fromEntries(value.map((a) => [rowKey(a.batchNo), String(a.quantity)])));
  const [search, setSearch] = useState('');
  const [expiresBefore, setExpiresBefore] = useState('');
  const [availableOnly, setAvailableOnly] = useState(true);
  const [sort, setSort] = useState<'expiry' | 'batch'>('expiry');

  const rows = useMemo(() => {
    const q = search.trim().toLowerCase();
    const shown = (list.data?.batches ?? []).filter((b) =>
      (!q || (b.batchNo ?? '').toLowerCase().includes(q) || b.itemCode.toLowerCase().includes(q) || (b.itemName ?? '').toLowerCase().includes(q))
      && (!expiresBefore || (b.expiryDate != null && b.expiryDate.slice(0, 10) <= expiresBefore))
      && (!availableOnly || b.available > 0 || picks[rowKey(b.batchNo)] !== undefined));
    return sort === 'batch' ? [...shown].sort((a, b) => (a.batchNo ?? '').localeCompare(b.batchNo ?? '', undefined, { numeric: true })) : shown;
  }, [list.data, search, expiresBefore, availableOnly, sort, picks]);

  const byKey = new Map((list.data?.batches ?? []).map((b) => [rowKey(b.batchNo), b]));
  const chosen = Object.entries(picks).map(([k, v]) => ({ k, row: byKey.get(k), q: Number(v || 0) }));
  const total = round6(chosen.reduce((s, x) => s + (x.q > 0 ? x.q : 0), 0));
  const remaining = round6(required - total);
  const over = chosen.filter((x) => x.row && x.q > x.row.available);
  const unknown = chosen.filter((x) => !x.row && list.data);
  const eligible = round6((list.data?.batches ?? []).filter((b) => b.selectable).reduce((s, b) => s + b.available, 0));
  const shortage = round6(Math.max(0, required - eligible));
  const ok = total > 0 && over.length === 0 && unknown.length === 0 && chosen.every((x) => x.q >= 0) && remaining >= 0 && (remaining === 0 || allowPartial);

  const toggle = (b: BatchRow, on: boolean) => setPicks((p) => {
    const next = { ...p };
    if (!on) delete next[rowKey(b.batchNo)];
    else next[rowKey(b.batchNo)] = String(round6(Math.max(0, Math.min(b.available, required - total))));
    return next;
  });
  // opened over another dialog: Escape closes only this list (caught before the document listeners of both dialogs)
  const closeRef = useRef(onClose);
  closeRef.current = onClose;
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') { e.stopPropagation(); closeRef.current(); } };
    window.addEventListener('keydown', onKey, true);
    return () => window.removeEventListener('keydown', onKey, true);
  }, []);
  const confirm = () => onConfirm(chosen.filter((x) => x.q > 0).map((x) => ({ batchNo: x.row?.batchNo ?? (x.k === '(none)' ? null : x.k), quantity: x.q })), source.kind === 'store' ? warehouse : null);

  return (
    <Modal open onClose={onClose} variant="large" labelledBy="batch-select-title">
      <div className="p-5 space-y-3 overflow-y-auto" data-dialog="batch-selection" data-item={itemCode}>
        <div className="flex flex-wrap items-baseline gap-2">
          <h2 id="batch-select-title" className="font-semibold text-ink-primary">Select batches for {itemCode}</h2>
          <span className="text-sm text-ink-secondary">{itemName ?? list.data?.itemName}</span>
          <span className="flex-1" />
          <span className="badge-neutral">{source.kind === 'store' ? `Stock in ${warehouse}` : `Held in WIP for this ${source.movement.toLowerCase()}`}</span>
        </div>
        {list.data && <p className="text-xs text-ink-tertiary" data-batch-rule>{list.data.rule}</p>}

        <div className="flex flex-wrap items-end gap-3 text-sm">
          <label className="flex flex-col gap-1">Search batch or item<input className="ctl w-48" aria-label="Search batches" value={search} onChange={(e) => setSearch(e.target.value)} /></label>
          {source.kind === 'store' && (
            <label className="flex flex-col gap-1">Warehouse
              {warehouses && warehouses.length > 0
                ? <select className="ctl w-32" aria-label="Batch warehouse" value={warehouse} onChange={(e) => { setWarehouse(e.target.value); setPicks({}); }}>{Array.from(new Set([warehouse, ...warehouses])).map((w) => <option key={w}>{w}</option>)}</select>
                : <input className="ctl w-32" aria-label="Batch warehouse" value={warehouse} readOnly />}
            </label>
          )}
          <label className="flex flex-col gap-1">Expiring on or before<input className="ctl w-40" type="date" aria-label="Expiring on or before" value={expiresBefore} onChange={(e) => setExpiresBefore(e.target.value)} /></label>
          <label className="flex items-center gap-2"><input type="checkbox" aria-label="Only batches with stock" checked={availableOnly} onChange={(e) => setAvailableOnly(e.target.checked)} />Only batches with stock</label>
          <label className="flex flex-col gap-1">Sort by
            <select className="ctl w-36" aria-label="Sort batches" value={sort} onChange={(e) => setSort(e.target.value as 'expiry' | 'batch')}><option value="expiry">Expiry date</option><option value="batch">Batch number</option></select>
          </label>
          <span className="flex-1" />
          <button type="button" className="btn-ghost" onClick={list.reload}>Refresh availability</button>
          <button type="button" className="btn-secondary" disabled={!list.data} onClick={() => setPicks(Object.fromEntries(autoAllocate(list.data!.batches, required).map((a) => [rowKey(a.batchNo), String(a.quantity)])))}>Earliest expiry first</button>
          <button type="button" className="btn-ghost" onClick={() => setPicks({})}>Clear</button>
        </div>

        {list.error && <p role="alert" className="text-danger text-sm">{list.error}</p>}
        {list.loading && !list.data && <p className="text-sm text-ink-tertiary">Loading batches…</p>}
        {list.data && !list.data.batchManaged && <p className="text-sm text-ink-secondary">{itemCode} is not batch managed in SAP: no batch is needed.</p>}

        {list.data?.batchManaged && (
          <div className="overflow-x-auto">
            <table className="sheet text-sm" data-table="batches">
              <thead><tr><th>Select</th><th>Batch</th><th>Item</th><th>Description</th><th>Warehouse</th><th className="num">Available</th><th className="num">Reserved</th><th>Expiry</th><th>Manufactured</th><th>Admitted</th><th>Status</th><th className="num">Quantity</th></tr></thead>
              <tbody>
                {rows.map((b) => {
                  const k = rowKey(b.batchNo);
                  const picked = picks[k] !== undefined;
                  const q = Number(picks[k] || 0);
                  return (
                    <tr key={k} className={`border-b border-border ${b.selectable ? '' : 'text-ink-tertiary'}`} data-batch-row={k} data-selectable={b.selectable ? 'yes' : 'no'}>
                      <td className="px-3"><input type="checkbox" aria-label={`Select batch ${k}`} checked={picked} disabled={!b.selectable && !picked} onChange={(e) => toggle(b, e.target.checked)} /></td>
                      <td className="px-3 font-medium">{k}</td><td className="px-3">{b.itemCode}</td><td className="px-3 text-xs">{b.itemName}</td><td className="px-3">{b.warehouse}</td>
                      <td className="px-3 num tabular-nums" data-cell="available" title={source.kind === 'store' ? `SAP ${qty.format(b.onHand)} − reserved ${qty.format(b.reserved)} − moved in the portal ${qty.format(b.portalMoved)}` : undefined}>{qty.format(b.available)}</td>
                      <td className="px-3 num tabular-nums">{qty.format(b.reserved)}</td>
                      <td className="px-3">{day(b.expiryDate)}</td><td className="px-3">{day(b.manufacturingDate)}</td><td className="px-3">{day(b.admissionDate)}</td>
                      <td className="px-3"><span className={b.selectable ? 'badge-success' : 'badge-warning'} title={b.reason ?? undefined}>{b.status}</span>{b.reason && !b.selectable && <div className="text-[11px]">{b.reason}</div>}</td>
                      <td className="px-3 num">{picked
                        ? <input className={`ctl w-24 text-right ${q > b.available ? 'border-danger' : ''}`} type="number" min={0} step="any" max={b.available} aria-label={`Quantity from batch ${k}`} value={picks[k]} onChange={(e) => setPicks((p) => ({ ...p, [k]: e.target.value }))} />
                        : '—'}</td>
                    </tr>
                  );
                })}
                {rows.length === 0 && <tr><td colSpan={12} className="px-3 py-4 text-center text-sm text-ink-tertiary">{(list.data.batches.length ? 'No batch matches the filters.' : source.kind === 'store' ? `No batch of ${itemCode} has stock in ${warehouse}.` : 'This work order or job card holds no batch of it for this movement.')}</td></tr>}
              </tbody>
            </table>
          </div>
        )}

        <div className="flex flex-wrap items-center gap-4 text-sm border-t border-border pt-3" data-section="batch-totals">
          <span>Required <b className="tabular-nums" data-batch-required>{qty.format(required)}</b></span>
          <span>Selected <b className="tabular-nums" data-batch-total>{qty.format(total)}</b></span>
          <span className={remaining < 0 ? 'text-danger' : remaining > 0 ? 'text-warning' : 'text-success'}>{remaining < 0 ? 'Over by ' : 'Still to allocate '}<b className="tabular-nums" data-batch-remaining>{qty.format(Math.abs(remaining))}</b></span>
          {shortage > 0 && list.data?.batchManaged && <span role="alert" className="text-danger" data-batch-shortage>Short: only {qty.format(eligible)} is available in selectable batches.</span>}
          {over.length > 0 && <span role="alert" className="text-danger">{over.map((x) => `${x.k}: more than its ${qty.format(x.row!.available)}`).join('; ')}</span>}
          {remaining > 0 && total > 0 && allowPartial && <span className="text-xs text-ink-tertiary">Confirming moves only {qty.format(total)}.</span>}
          <span className="flex-1" />
          <button type="button" className="btn-secondary" onClick={onClose}>Cancel</button>
          <button type="button" className="btn-primary" disabled={!ok} onClick={confirm}>Confirm batches</button>
        </div>
      </div>
    </Modal>
  );
}

/**
 * The batch column of a transaction line. Items that are not batch managed show a dash and need nothing. For batch-managed items the earliest-expiring
 * batches are proposed as soon as a quantity is entered; the user can change them in the selection list.
 */
export function BatchCell({ itemCode, itemName, source, quantity, value, onChange, onQuantity, disabled, warehouses, allowPartial = true }: {
  itemCode: string; itemName?: string | null; source: BatchSource | null; quantity: number; value: BatchAllocation[];
  onChange: (allocations: BatchAllocation[], warehouse?: string | null) => void;
  /** A partial allocation confirmed in the list lowers the line quantity to it. */
  onQuantity?: (quantity: number) => void;
  disabled?: boolean; warehouses?: string[]; allowPartial?: boolean;
}) {
  const list = useBatchList(itemCode, source);
  const [open, setOpen] = useState(false);
  const proposed = useRef(true);
  // a different warehouse or work order: propose again (unless the user picked that warehouse in the list together with its batches)
  const seen = useRef(source ? sourceKey(source) : '');
  const current = source ? sourceKey(source) : '';
  if (seen.current !== current) { seen.current = current; proposed.current = true; }
  const managed = list.data?.batchManaged ?? false;

  // propose the earliest-expiring batches while the user has not chosen any (again when the quantity or the warehouse changes)
  useEffect(() => {
    if (!list.data || !managed || !proposed.current) return;
    const next = quantity > 0 ? autoAllocate(list.data.batches, quantity) : [];
    if (JSON.stringify(next) !== JSON.stringify(value)) onChange(next);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [list.data, managed, quantity]);
  // not batch managed: never send a batch
  useEffect(() => { if (list.data && !managed && value.length) onChange([]); /* eslint-disable-next-line react-hooks/exhaustive-deps */ }, [list.data, managed]);

  if (!source) return <span className="text-xs text-ink-tertiary">—</span>;
  if (list.error) return <span className="text-xs text-danger" title={list.error}>batches unavailable</span>;
  if (!list.data) return <span className="text-xs text-ink-tertiary">…</span>;
  if (!managed) return <span className="text-xs text-ink-tertiary" data-batch-cell={itemCode} data-batch-managed="no" title="Not batch managed in SAP">—</span>;
  const total = allocated(value);
  const mismatch = quantity > 0 && total !== round6(quantity);
  return (
    <div className="flex flex-col gap-0.5" data-batch-cell={itemCode} data-batch-managed="yes">
      <button type="button" className={`btn-secondary !py-0.5 text-xs whitespace-nowrap ${mismatch ? 'border-warning' : ''}`} disabled={disabled || quantity <= 0} aria-label={`Batches for ${itemCode}`} onClick={() => setOpen(true)}>
        {value.length === 0 ? 'Select batches' : value.length === 1 ? value[0].batchNo ?? '(no batch)' : `${value.length} batches`}
      </button>
      {value.length > 0 && <span className="text-[11px] text-ink-tertiary" data-batch-summary>{value.map((a) => `${a.batchNo ?? '(none)'} ${qty.format(a.quantity)}`).join(' · ')}</span>}
      {mismatch && <span className="text-[11px] text-warning" data-batch-mismatch>{total < quantity ? `${qty.format(quantity - total)} without a batch` : `${qty.format(total - quantity)} too much`}</span>}
      {open && source && (
        <BatchSelectionDialog itemCode={itemCode} itemName={itemName} source={source} required={quantity} value={value} allowPartial={allowPartial} warehouses={warehouses}
          onClose={() => setOpen(false)}
          onConfirm={(a, w) => {
            proposed.current = false;
            if (w && source.kind === 'store') seen.current = sourceKey({ kind: 'store', warehouse: w });
            setOpen(false);
            onChange(a, w);
            const sum = allocated(a);
            if (sum !== round6(quantity) && onQuantity) onQuantity(sum);
          }} />
      )}
    </div>
  );
}

/** The batch a receipt goes into: a new batch (number and dates) or an existing one. Null while the item is not batch managed. */
export interface ReceiptBatchValue { batchNo: string | null; batchMode: 'New' | 'Existing' | null; batchManufacturingDate: string | null; batchExpiryDate: string | null }
export const NO_RECEIPT_BATCH: ReceiptBatchValue = { batchNo: null, batchMode: null, batchManufacturingDate: null, batchExpiryDate: null };

/**
 * Batch fields of a receipt into stock (finished goods). New: a number that SAP does not have for the item yet, with manufacturing and expiry dates.
 * Existing: a batch SAP already has in the warehouse, or one this work order opened earlier; its dates stay as they are. The server checks duplicates
 * and dates again and never creates the batch in SAP itself.
 */
export function ReceiptBatchFields({ itemCode, warehouse, value, onChange, receiptDate }: {
  itemCode: string; warehouse: string; value: ReceiptBatchValue; onChange: (v: ReceiptBatchValue) => void; receiptDate?: string;
}) {
  const list = useBatchList(itemCode, { kind: 'store', warehouse });
  const managed = list.data?.batchManaged ?? false;
  useEffect(() => {
    if (list.data && !managed && value.batchNo) onChange(NO_RECEIPT_BATCH);
    if (list.data && managed && !value.batchMode) onChange({ ...value, batchMode: 'New' });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [list.data, managed]);
  if (list.error) return <p className="text-xs text-danger">Batches unavailable: {list.error}</p>;
  if (!list.data || !managed) return null;
  const existing = list.data.batches.filter((b) => b.batchNo);
  const mode = value.batchMode ?? 'New';
  const dup = mode === 'New' && !!value.batchNo && existing.some((b) => (b.batchNo ?? '').toUpperCase() === value.batchNo!.trim().toUpperCase());
  const today = receiptDate ?? new Date().toISOString().slice(0, 10);
  const badDates = mode === 'New' && ((value.batchManufacturingDate ?? '') > today || (!!value.batchExpiryDate && (value.batchExpiryDate <= today || (!!value.batchManufacturingDate && value.batchExpiryDate <= value.batchManufacturingDate))));
  return (
    <div className="flex flex-wrap items-end gap-3 text-sm" data-section="receipt-batch" data-item={itemCode}>
      <span className="text-xs text-ink-secondary self-center">{itemCode} is batch managed in SAP:</span>
      <label className="flex flex-col gap-1">Batch
        <select className="ctl w-32" aria-label="Receipt batch mode" value={mode} onChange={(e) => onChange({ ...NO_RECEIPT_BATCH, batchMode: e.target.value as 'New' | 'Existing' })}><option value="New">New batch</option><option value="Existing">Existing batch</option></select>
      </label>
      {mode === 'New' ? <>
        <label className="flex flex-col gap-1">New batch number<input className={`ctl w-40 ${dup ? 'border-danger' : ''}`} aria-label="New batch number" maxLength={36} value={value.batchNo ?? ''} onChange={(e) => onChange({ ...value, batchNo: e.target.value || null })} /></label>
        <label className="flex flex-col gap-1">Manufactured<input className="ctl w-40" type="date" aria-label="Batch manufacturing date" max={today} value={value.batchManufacturingDate ?? ''} onChange={(e) => onChange({ ...value, batchManufacturingDate: e.target.value || null })} /></label>
        <label className="flex flex-col gap-1">Expires<input className="ctl w-40" type="date" aria-label="Batch expiry date" min={today} value={value.batchExpiryDate ?? ''} onChange={(e) => onChange({ ...value, batchExpiryDate: e.target.value || null })} /></label>
      </> : (
        <label className="flex flex-col gap-1">Existing batch
          <input className="ctl w-48" list={`receipt-batches-${itemCode}`} aria-label="Existing batch number" maxLength={36} value={value.batchNo ?? ''} onChange={(e) => onChange({ ...value, batchNo: e.target.value || null })} />
          <datalist id={`receipt-batches-${itemCode}`}>{existing.map((b) => <option key={b.batchNo!} value={b.batchNo!}>{`${qty.format(b.onHand)} in ${b.warehouse}${b.expiryDate ? `, expires ${day(b.expiryDate)}` : ''}`}</option>)}</datalist>
        </label>
      )}
      {dup && <span role="alert" className="text-xs text-danger" data-batch-duplicate>Batch {value.batchNo} already exists in {warehouse}: choose it as an existing batch or give a new number.</span>}
      {badDates && <span role="alert" className="text-xs text-danger">Manufactured on or before today; expiry after today and after manufacture.</span>}
      {!value.batchNo && <span className="text-xs text-warning">Give the batch number.</span>}
      <span className="text-[11px] text-ink-tertiary basis-full">Recorded in the portal only: the batch is created in SAP by the authorised posting workflow, never directly.</span>
    </div>
  );
}

/** Whether a receipt can be sent with these batch fields (the server checks again). */
export const receiptBatchReady = (v: ReceiptBatchValue, managed: boolean) => !managed || !!v.batchNo?.trim();
