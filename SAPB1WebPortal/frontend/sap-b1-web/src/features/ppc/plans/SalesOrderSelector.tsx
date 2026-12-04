import { Fragment, useMemo, useState } from 'react';
import { ChevronDown, ChevronRight, Download, PackageSearch, Search, X } from 'lucide-react';
import { errorText } from '../api';
import { day, Field, qty } from '../shared';
import { Notice } from '../kit/document';
import { DocLink } from '../kit/links';
import { StatusBadge } from '../kit/status';
import { productionPlans, type PpSalesOrder, type SalesOrderQuery, type SalesOrderView } from './productionPlan';

const VIEWS: { value: SalesOrderView; label: string; hint: string }[] = [
  { value: 'Eligible', label: 'All Eligible Sales Orders', hint: 'Orders with quantity still to plan.' },
  { value: 'Mrp', label: 'MRP Processed', hint: 'Orders already calculated by an MRP (open or approved). Shown for reference: their lines are planned through the MRP.' },
  { value: 'Ppc', label: 'PPC / Production Plan Processed', hint: 'Orders already on a production plan, fully or partly.' },
  { value: 'All', label: 'All Sales Orders', hint: 'Every open sales order, whatever its planning state.' }
];

type Filters = Required<Pick<SalesOrderQuery, 'from' | 'to' | 'customer' | 'item' | 'warehouse'>> & { view: SalesOrderView; includeMrp: boolean; includePpc: boolean };
const EMPTY: Filters = { from: '', to: '', customer: '', item: '', warehouse: '', view: 'Eligible', includeMrp: false, includePpc: false };

/** Why an order cannot be chosen for new planning, or null when it can. */
function blockedReason(o: PpSalesOrder): string | null {
  if (o.leftToPlan > 0) return null;
  if (o.hasException) return 'Planned by a production plan and by an MRP: resolve the overlap first.';
  if (o.mrpProcessed) return `Processed by ${o.mrp ?? 'an MRP'}: its lines are planned through the MRP.`;
  return 'Nothing left to plan on this order.';
}

/**
 * Get Sales Orders for a production plan: the SAP open orders (read only) with what each route already planned, a search over SO number and
 * customer, and a multi-select. Get Finished Goods uses only the orders chosen here; the server checks every line again on save.
 */
export function SalesOrderSelector({ busy, onGetFinishedGoods }: { busy: string | null; onGetFinishedGoods: (docEntries: number[]) => void }) {
  const [filters, setFilters] = useState<Filters>(EMPTY);
  const [orders, setOrders] = useState<PpSalesOrder[] | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [search, setSearch] = useState('');
  const [picked, setPicked] = useState<number[]>([]);
  const [open, setOpen] = useState<number[]>([]);

  const set = <K extends keyof Filters>(k: K, v: Filters[K]) => setFilters((f) => ({ ...f, [k]: v }));

  async function load() {
    setLoading(true);
    setError(null);
    try {
      const found = await productionPlans.salesOrders({
        ...filters, includeMrp: filters.view === 'Eligible' && filters.includeMrp ? true : undefined, includePpc: filters.view === 'Eligible' && filters.includePpc ? true : undefined
      });
      setOrders(found);
      // keep only choices still on the list and still plannable
      setPicked((p) => p.filter((e) => found.some((o) => o.docEntry === e && o.leftToPlan > 0)));
    } catch (e) {
      setError(errorText(e));
    } finally {
      setLoading(false);
    }
  }

  const shown = useMemo(() => {
    if (!orders) return [];
    const q = search.trim().toLowerCase();
    if (!q) return orders;
    return orders.filter((o) => String(o.docNum).includes(q) || o.customerCode.toLowerCase().includes(q) || (o.customerName ?? '').toLowerCase().includes(q));
  }, [orders, search]);
  const choosable = shown.filter((o) => o.leftToPlan > 0);
  const allShownPicked = choosable.length > 0 && choosable.every((o) => picked.includes(o.docEntry));
  const hiddenPicked = picked.filter((e) => !shown.some((o) => o.docEntry === e)).length;
  const toggle = (e: number, on: boolean) => setPicked((p) => (on ? (p.includes(e) ? p : [...p, e]) : p.filter((x) => x !== e)));
  const pickedQty = (orders ?? []).filter((o) => picked.includes(o.docEntry)).reduce((s, o) => s + o.leftToPlan, 0);

  return (
    <div className="space-y-3" data-section="sales-order-selector">
      <div className="grid gap-3 sm:grid-cols-3 lg:grid-cols-6">
        <Field label="Show">
          <select className="ctl w-full" aria-label="Sales order filter" value={filters.view} onChange={(e) => set('view', e.target.value as SalesOrderView)} title={VIEWS.find((v) => v.value === filters.view)?.hint}>
            {VIEWS.map((v) => <option key={v.value} value={v.value}>{v.label}</option>)}
          </select>
        </Field>
        <Field label="Delivery from"><input type="date" className="ctl w-full" aria-label="Delivery from" value={filters.from} onChange={(e) => set('from', e.target.value)} /></Field>
        <Field label="Delivery to"><input type="date" className="ctl w-full" aria-label="Delivery to" value={filters.to} onChange={(e) => set('to', e.target.value)} /></Field>
        <Field label="Customer"><input className="ctl w-full" placeholder="Customer code" value={filters.customer} onChange={(e) => set('customer', e.target.value)} /></Field>
        <Field label="Item"><input className="ctl w-full" placeholder="Item code" value={filters.item} onChange={(e) => set('item', e.target.value)} /></Field>
        <Field label="Warehouse"><input className="ctl w-full" maxLength={8} value={filters.warehouse} onChange={(e) => set('warehouse', e.target.value)} /></Field>
      </div>
      <div className="flex flex-wrap items-center gap-x-6 gap-y-2">
        <label className={`flex items-center gap-2 text-sm ${filters.view !== 'Eligible' ? 'text-ink-tertiary' : 'text-ink-primary'}`} title="Off by default: an order the MRP already calculated is planned through the MRP.">
          <input type="checkbox" aria-label="Include Sales Orders already processed through MRP" disabled={filters.view !== 'Eligible'} checked={filters.includeMrp} onChange={(e) => set('includeMrp', e.target.checked)} />
          Include Sales Orders already processed through MRP
        </label>
        <label className={`flex items-center gap-2 text-sm ${filters.view !== 'Eligible' ? 'text-ink-tertiary' : 'text-ink-primary'}`} title="Off by default: an order fully planned on a production plan has nothing left.">
          <input type="checkbox" aria-label="Include Sales Orders already processed through PPC / Production Plan" disabled={filters.view !== 'Eligible'} checked={filters.includePpc} onChange={(e) => set('includePpc', e.target.checked)} />
          Include Sales Orders already processed through PPC / Production Plan
        </label>
        <button className="btn-secondary ml-auto" disabled={loading || !!busy} onClick={() => void load()}><PackageSearch className="h-4 w-4" /> {loading ? 'Loading…' : 'Get Sales Orders'}</button>
      </div>

      {error && <Notice tone="danger">Could not load the sales orders: {error} <button className="underline ml-1" onClick={() => void load()}>Try again</button></Notice>}
      {loading && !orders && <div className="py-6 text-center text-sm text-ink-tertiary" data-state="loading">Reading the open sales orders from SAP…</div>}
      {!orders && !loading && !error && <div className="py-4 text-center text-sm text-ink-tertiary" data-state="idle">Choose the filters, then press Get Sales Orders.</div>}

      {orders && (
        <>
          <div className="flex flex-wrap items-center gap-2">
            <div className="relative">
              <Search className="absolute left-2 top-1/2 -translate-y-1/2 h-3.5 w-3.5 text-ink-tertiary" aria-hidden />
              <input className="ctl w-72 pl-7" placeholder="Search SO number or customer" aria-label="Search sales orders" value={search} onChange={(e) => setSearch(e.target.value)} />
              {search && <button className="absolute right-2 top-1/2 -translate-y-1/2 text-ink-tertiary" aria-label="Clear search" onClick={() => setSearch('')}><X className="h-3.5 w-3.5" /></button>}
            </div>
            <button className="btn-secondary" disabled={choosable.length === 0 || allShownPicked} onClick={() => setPicked((p) => [...new Set([...p, ...choosable.map((o) => o.docEntry)])])}>Select All</button>
            <button className="btn-secondary" disabled={picked.length === 0} onClick={() => setPicked([])}>Clear Selection</button>
            <span className="text-sm text-ink-secondary" data-selected-count={picked.length}>
              <span className="font-semibold text-ink-primary">{picked.length}</span> selected{picked.length > 0 && <> · {qty.format(pickedQty)} left to plan</>}
              {hiddenPicked > 0 && <span className="text-ink-tertiary"> ({hiddenPicked} hidden by the search)</span>}
              <span className="text-ink-tertiary"> · {shown.length} of {orders.length} shown</span>
            </span>
          </div>

          <div className="overflow-x-auto max-h-[28rem] overflow-y-auto border border-border rounded">
            <table className="sheet" data-table="sales-orders">
              <thead className="sticky top-0 bg-surface z-10"><tr className="text-left text-xs uppercase text-ink-tertiary border-b border-border">
                <th className="px-3 py-2"><input type="checkbox" aria-label="Choose all shown sales orders" disabled={choosable.length === 0} checked={allShownPicked}
                  onChange={(e) => setPicked((p) => e.target.checked ? [...new Set([...p, ...choosable.map((o) => o.docEntry)])] : p.filter((x) => !choosable.some((o) => o.docEntry === x)))} /></th>
                <th className="px-1 py-2" aria-label="Lines" />
                {['Sales order', 'Customer', 'Posting date', 'Delivery', 'Lines', 'Ordered', 'Delivered', 'Open qty', 'Planned', 'Left to plan', 'Planning status'].map((h) => <th key={h} className="px-3 py-2 whitespace-nowrap">{h}</th>)}
              </tr></thead>
              <tbody>
                {shown.map((o) => {
                  const blocked = blockedReason(o);
                  const expanded = open.includes(o.docEntry);
                  return (
                    <Fragment key={o.docEntry}>
                      <tr className={`border-b border-border ${picked.includes(o.docEntry) ? 'bg-brand-50/50 dark:bg-brand-900/20' : ''}`} data-so={o.docNum} data-so-status={o.status}>
                        <td className="px-3 py-1.5"><input type="checkbox" aria-label={`Choose sales order ${o.docNum}`} disabled={!!blocked} title={blocked ?? undefined} checked={picked.includes(o.docEntry)} onChange={(e) => toggle(o.docEntry, e.target.checked)} /></td>
                        <td className="px-1"><button className="text-ink-tertiary hover:text-ink-primary" aria-label={`${expanded ? 'Hide' : 'Show'} lines of sales order ${o.docNum}`} aria-expanded={expanded}
                          onClick={() => setOpen((x) => (expanded ? x.filter((e) => e !== o.docEntry) : [...x, o.docEntry]))}>{expanded ? <ChevronDown className="h-4 w-4" /> : <ChevronRight className="h-4 w-4" />}</button></td>
                        <td className="px-3 whitespace-nowrap"><DocLink value={`SO ${o.docNum}`} to={`/ppc/sales-order/${o.docNum}`} /></td>
                        <td className="px-3"><div className="font-medium">{o.customerName ?? '—'}</div><div className="text-xs text-ink-tertiary">{o.customerCode}</div></td>
                        <td className="px-3 whitespace-nowrap">{day(o.orderDate)}</td>
                        <td className="px-3 whitespace-nowrap">{day(o.deliveryDate)}</td>
                        <td className="px-3 text-right">{o.lines.length}</td>
                        <td className="px-3 text-right tabular-nums">{qty.format(o.orderedQty)}</td>
                        <td className="px-3 text-right tabular-nums">{qty.format(o.deliveredQty)}</td>
                        <td className="px-3 text-right tabular-nums">{qty.format(o.openQty)}</td>
                        <td className="px-3 text-right tabular-nums">{qty.format(o.plannedQty)}</td>
                        <td className="px-3 text-right tabular-nums font-medium">{qty.format(o.leftToPlan)}</td>
                        <td className="px-3">
                          <StatusBadge status={o.status} title={blocked} />
                          {(o.mrp || o.plans.length > 0) && <div className="mt-0.5 text-[11px] text-ink-tertiary">{[o.mrp, ...o.plans].filter(Boolean).join(', ')}</div>}
                        </td>
                      </tr>
                      {expanded && (
                        <tr className="border-b border-border bg-surface-secondary" data-so-lines={o.docNum}>
                          <td colSpan={13} className="px-3 py-2">
                            <table className="w-full text-xs">
                              <thead><tr className="text-left uppercase text-ink-tertiary">
                                {['Line', 'Item', 'Warehouse', 'Ordered', 'Delivered / closed', 'Open', 'On production plans', 'Covered by MRP', 'On work orders', 'Remaining', 'Status'].map((h) => <th key={h} className="px-2 py-1 font-medium">{h}</th>)}
                              </tr></thead>
                              <tbody>
                                {o.lines.map((l) => (
                                  <tr key={l.lineNum} className="border-t border-border/60 align-top" data-line={l.lineNum}>
                                    <td className="px-2 py-1">{l.lineNum + 1}</td>
                                    <td className="px-2 py-1"><span className="font-medium">{l.itemCode}</span> <span className="text-ink-tertiary">{l.itemName}</span></td>
                                    <td className="px-2 py-1">{l.warehouse}</td>
                                    <td className="px-2 py-1 text-right tabular-nums">{qty.format(l.ordered)}</td>
                                    <td className="px-2 py-1 text-right tabular-nums">{qty.format(l.delivered)}</td>
                                    <td className="px-2 py-1 text-right tabular-nums">{qty.format(l.open)}</td>
                                    <td className="px-2 py-1 text-right tabular-nums" title={l.plans.join(', ') || undefined}>{qty.format(l.plannedByPlans)}</td>
                                    <td className="px-2 py-1 text-right tabular-nums" title={l.mrp ? `${l.mrp} (${l.mrpStatus})` : undefined}>{qty.format(l.coveredByMrp)}</td>
                                    <td className="px-2 py-1 text-right tabular-nums">{qty.format(l.onWorkOrders)}</td>
                                    <td className="px-2 py-1 text-right tabular-nums font-semibold">{qty.format(l.remaining)}</td>
                                    <td className="px-2 py-1"><StatusBadge status={l.status} />
                                      {l.exception && <div className="mt-0.5 max-w-xs text-danger">{l.exception}</div>}
                                      {l.note && <div className="mt-0.5 max-w-xs text-ink-tertiary">{l.note}</div>}</td>
                                  </tr>
                                ))}
                              </tbody>
                            </table>
                          </td>
                        </tr>
                      )}
                    </Fragment>
                  );
                })}
                {shown.length === 0 && (
                  <tr><td colSpan={13} className="px-3 py-6 text-center text-ink-tertiary" data-state="empty">
                    {orders.length === 0 ? 'No open sales order matches the filters.' : 'No sales order matches the search.'}
                  </td></tr>
                )}
              </tbody>
            </table>
          </div>
          <div className="flex flex-wrap items-center gap-3">
            <button className="btn-primary" disabled={!!busy || picked.length === 0} onClick={() => onGetFinishedGoods(picked)}>
              <Download className="h-4 w-4" /> {busy === 'Get Finished Goods' ? 'Working…' : `Get Finished Goods for Manufacture${picked.length ? ` (${picked.length})` : ''}`}
            </button>
            <span className="text-xs text-ink-tertiary">Only the selected sales orders are used. Each line is checked again on save, so nothing is planned twice.</span>
          </div>
        </>
      )}
    </div>
  );
}
