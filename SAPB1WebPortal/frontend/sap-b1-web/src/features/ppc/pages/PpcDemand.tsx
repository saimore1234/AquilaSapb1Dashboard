import { useState } from 'react';
import { useNavigate } from 'react-router-dom';
import Pagination from '../../../components/Pagination';
import Modal from '../../../components/ui/Modal';
import { TableSkeletonRows } from '../ui';
import { EmptyState, ErrorState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc, type CalculationBasisValue, type Query, type SalesLine } from '../api';
import CalculationBasis from '../components/CalculationBasis';
import { day, Field, PageHeader, qty, todayIso, useDebounced, useLoad } from '../shared';
import { SalesOrderMachines } from '../mrp/RecommendationSummary';

const key = (l: SalesLine) => `${l.docEntry}:${l.lineNum}`;
const EMPTY = { search: '', customer: '', item: '', warehouse: '', dueFrom: '', dueTo: '', manufacturedOnly: true };
/** What is still open, less what production orders and portal plans already cover. A suggestion the planner can change. */
const suggested = (l: SalesLine) => Math.max(0, +(l.openQuantity - l.inProduction - l.plannedInPortal).toFixed(6));

export default function PpcDemand() {
  const navigate = useNavigate();
  const toast = useToast();
  const { canCreate } = usePermissions();
  const [filters, setFilters] = useState(EMPTY);
  const [page, setPage] = useState(1);
  const query = useDebounced<Query>({ ...filters, page, pageSize: 50 });
  const { data, error, loading, reload } = useLoad(() => ppc.demand(query), JSON.stringify(query));
  // selection survives paging and filtering; each entry keeps the line it was made from
  const [picked, setPicked] = useState<Map<string, { line: SalesLine; quantity: number }>>(new Map());
  // MRP (Material Planning): include SAP forecast demand in the calculation. Off unless ticked; the delivery dates below are its horizon.
  const [includeForecast, setIncludeForecast] = useState(false);
  const [calculationBasis, setCalculationBasis] = useState<CalculationBasisValue | null>(null);
  const [naming, setNaming] = useState(false);
  const [name, setName] = useState('');
  const [priority, setPriority] = useState('Normal');
  const [saving, setSaving] = useState(false);

  const set = (patch: Partial<typeof EMPTY>) => { setFilters((f) => ({ ...f, ...patch })); setPage(1); };
  const choose = (line: SalesLine, quantity: number | null) =>
    setPicked((current) => {
      const next = new Map(current);
      if (quantity === null) next.delete(key(line)); else next.set(key(line), { line, quantity });
      return next;
    });
  const selected = [...picked.values()];
  const invalid = selected.filter((s) => !(s.quantity > 0 && s.quantity <= s.line.openQuantity));
  const lines = selected.map((s) => ({ soDocEntry: s.line.docEntry, soLineNum: s.line.lineNum, quantity: s.quantity }));

  async function createPlan() {
    setSaving(true);
    try {
      const dates = selected.map((s) => s.line.requiredDate.slice(0, 10)).sort();
      const plan = await ppc.createPlan({ name, priority, periodFrom: todayIso() < dates[0] ? todayIso() : dates[0], periodTo: dates[dates.length - 1], lines });
      toast.show({ variant: 'success', title: 'Draft plan created', description: plan.name });
      navigate(`/ppc/plans/${plan.id}`);
    } catch (err) {
      toast.show({ variant: 'error', title: 'The plan was not created', description: errorText(err) });
    } finally {
      setSaving(false);
    }
  }

  const rows = data?.items ?? [];
  const allOnPage = rows.length > 0 && rows.every((r) => picked.has(key(r)));

  return (
    <div className="space-y-4">
      <PageHeader title="MRP (Material Planning)" subtitle="Open sales order lines in inventory units. Choose what to plan.">
        <button className="btn-secondary" disabled={!selected.length || invalid.length > 0 || !canCreate} onClick={() => navigate('/ppc/mrp', { state: { lines, includeForecast: includeForecast && calculationBasis !== 'SalesOrderOnly', calculationBasis, forecastFrom: filters.dueFrom || null, forecastTo: filters.dueTo || null } })}>Run MRP on selection</button>
        <button className="btn-primary" disabled={!selected.length || invalid.length > 0 || !canCreate} onClick={() => setNaming(true)}>Create plan ({selected.length})</button>
      </PageHeader>

      <div className="panel p-3 grid grid-cols-2 md:grid-cols-4 xl:grid-cols-7 gap-3">
        <Field label="Search"><input className="ctl w-full" placeholder="Order, customer, item" value={filters.search} onChange={(e) => set({ search: e.target.value })} /></Field>
        <Field label="Customer"><input className="ctl w-full" placeholder="Code" value={filters.customer} onChange={(e) => set({ customer: e.target.value })} /></Field>
        <Field label="Item"><input className="ctl w-full" placeholder="Code" value={filters.item} onChange={(e) => set({ item: e.target.value })} /></Field>
        <Field label="Warehouse"><input className="ctl w-full" placeholder="Code" value={filters.warehouse} onChange={(e) => set({ warehouse: e.target.value })} /></Field>
        <Field label="Delivery from"><input type="date" className="ctl w-full" value={filters.dueFrom} onChange={(e) => set({ dueFrom: e.target.value })} /></Field>
        <Field label="Delivery to"><input type="date" className="ctl w-full" value={filters.dueTo} onChange={(e) => set({ dueTo: e.target.value })} /></Field>
        <label className="ctl inline-flex items-center gap-2 cursor-pointer self-end" title="Adds SAP forecast demand, less what sales orders have already used of it. The delivery dates are the period."><input type="checkbox" aria-label="Include Forecast" disabled={calculationBasis === 'SalesOrderOnly'} checked={includeForecast && calculationBasis !== 'SalesOrderOnly'} onChange={(e) => setIncludeForecast(e.target.checked)} /> Include Forecast</label>
        <label className="ctl inline-flex items-center gap-2 self-end cursor-pointer">
          <input type="checkbox" checked={filters.manufacturedOnly} onChange={(e) => set({ manufacturedOnly: e.target.checked })} /> With a BOM only
        </label>
      </div>

      <CalculationBasis variant="cards" value={calculationBasis} onChange={(b) => { setCalculationBasis(b); if (b === 'SalesOrderOnly') setIncludeForecast(false); }} />

      <p className="text-xs text-ink-tertiary">
        Suggested quantity = open quantity − open production orders raised from the sales order − quantity already on portal plans. Stock is netted later, by MRP.
        {invalid.length > 0 && <span className="text-danger"> {invalid.length} selected line(s) need a quantity above zero and not more than what is open.</span>}
      </p>

      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <div className="overflow-x-auto">
            <table className="sheet">
              <thead>
                <tr className="text-left text-xs uppercase text-ink-tertiary border-b border-border">
                  <th className="px-3 py-2"><input type="checkbox" aria-label="Select all lines on this page" checked={allOnPage} onChange={(e) => rows.forEach((r) => choose(r, e.target.checked ? suggested(r) : null))} /></th>
                  {['Sales order', 'Delivery', 'Customer', 'Item', 'Whs'].map((h) => <th key={h} className="px-2 py-2">{h}</th>)}
                  {['Open', 'On hand', 'Committed', 'In production', 'On plans', 'Plan quantity'].map((h) => <th key={h} className="px-2 py-2 text-right">{h}</th>)}
                </tr>
              </thead>
              <tbody>
                {loading ? <TableSkeletonRows columns={12} /> : rows.length === 0 ? (
                  <tr><td colSpan={12}><EmptyState message="No open sales order lines match." /></td></tr>
                ) : rows.map((l) => {
                  const chosen = picked.get(key(l));
                  return (
                    <tr key={key(l)} className={`border-b border-border ${chosen ? 'bg-info-bg/40' : ''}`}>
                      <td className="px-3 py-1.5"><input type="checkbox" aria-label={`Select order ${l.docNum} line ${l.lineNum + 1}`} checked={!!chosen} onChange={(e) => choose(l, e.target.checked ? suggested(l) : null)} /></td>
                      <td className="px-2">{l.docNum}<SalesOrderMachines salesOrderNum={l.docNum} /></td>
                      <td className="px-2 whitespace-nowrap">{day(l.requiredDate)}</td>
                      <td className="px-2" title={l.customerCode}>{l.customerName ?? l.customerCode}</td>
                      <td className="px-2"><div className="font-medium">{l.itemCode}</div><div className="text-xs text-ink-tertiary">{l.itemName}</div></td>
                      <td className="px-2">{l.warehouse}</td>
                      {[l.openQuantity, l.onHand, l.committed, l.inProduction, l.plannedInPortal].map((v, i) => <td key={i} className="px-2 text-right tabular-nums">{qty.format(v)}</td>)}
                      <td className="px-2 text-right">
                        {chosen ? (
                          <input type="number" min={0} max={l.openQuantity} step="any" aria-label={`Quantity to plan for ${l.itemCode}`} className="ctl w-28 text-right" value={chosen.quantity}
                            onChange={(e) => choose(l, Number(e.target.value))} />
                        ) : <span className="tabular-nums text-ink-tertiary">{qty.format(suggested(l))}</span>}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
          {data && <Pagination page={data.page} totalPages={data.totalPages} onPageChange={setPage} />}
        </div>
      )}

      <Modal open={naming} onClose={() => setNaming(false)} labelledBy="new-plan">
        <form className="p-4 space-y-3" onSubmit={(e) => { e.preventDefault(); void createPlan(); }}>
          <h2 id="new-plan" className="font-semibold text-ink-primary">New draft plan · {selected.length} line(s)</h2>
          <Field label="Plan name"><input autoFocus required maxLength={100} className="ctl w-full" value={name} onChange={(e) => setName(e.target.value)} /></Field>
          <Field label="Priority"><select className="ctl w-full" value={priority} onChange={(e) => setPriority(e.target.value)}>{['Low', 'Normal', 'High', 'Urgent'].map((p) => <option key={p}>{p}</option>)}</select></Field>
          <p className="text-xs text-ink-tertiary">The plan is stored in the portal. Nothing is created or changed in SAP.</p>
          <div className="flex justify-end gap-2">
            <button type="button" className="btn-secondary" onClick={() => setNaming(false)}>Cancel</button>
            <button type="submit" className="btn-primary" disabled={saving || !name.trim()}>{saving ? 'Saving…' : 'Create draft'}</button>
          </div>
        </form>
      </Modal>
    </div>
  );
}
