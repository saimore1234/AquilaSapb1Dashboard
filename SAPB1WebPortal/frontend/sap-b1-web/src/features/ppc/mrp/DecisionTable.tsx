import { Fragment, useMemo, useState } from 'react';
import { ChevronDown, ChevronRight } from 'lucide-react';
import { BomLink, DocLink, SalesOrderLink } from '../kit/links';
import { StatusBadge } from '../kit/status';
import { fmt } from '../kit/table';
import { KpiCard, KpiGrid, Notice } from '../kit/document';
import type { MrpPreview } from './api';
import { decisions, type MakeBuy, type MrpItemDecision } from './decisions';
import { CategoryBadge, CategoryHeadingRow, groupByCategory } from '../kit/itemGroups';
import { SupplierPicker } from './SupplierPicker';

const qty = (n: number | null | undefined) => (n === null || n === undefined ? '—' : fmt.qty(n));
const money = (n: number | null | undefined, cur?: string | null) => (n === null || n === undefined ? '—' : `${fmt.money(n)}${cur ? ` ${cur}` : ''}`);

interface Edit { decision: MakeBuy | null; make: string; supplier: string; supplierName: string | null; reason: string }

/**
 * The planner's Make / Buy / Both choice per requirement line, after the MRP has calculated what is needed. Make + Buy always equals the
 * net quantity to cover; the reconciliation is shown live and checked again by the server. The item master is only the suggestion.
 */
export function DecisionTable({ p, canEdit, busy, act }: {
  p: MrpPreview; canEdit: boolean; busy: boolean; act: (label: string, work: () => Promise<MrpPreview>) => Promise<void>;
}) {
  const rows = p.decisions ?? [];
  const t = p.decisionTotals;
  const editable = p.editable && canEdit;
  const [edits, setEdits] = useState<Record<number, Edit>>({});
  const [open, setOpen] = useState<Record<number, boolean>>({});
  const id = p.doc.id;

  const current = (d: MrpItemDecision): Edit => edits[d.requirementId] ?? { decision: d.decision, make: String(d.makeQty), supplier: d.supplierCode ?? '', supplierName: d.supplierName, reason: '' };
  const split = (d: MrpItemDecision, e: Edit) => {
    if (e.decision === 'Make') return { make: d.netQty, buy: 0, ok: true };
    if (e.decision === 'Buy') return { make: 0, buy: d.netQty, ok: true };
    if (e.decision === 'Both') {
      const m = Number(e.make);
      const ok = e.make.trim() !== '' && Number.isFinite(m) && m >= 0 && m <= d.netQty;
      return { make: ok ? m : NaN, buy: ok ? +(d.netQty - m).toFixed(6) : NaN, ok };
    }
    return { make: 0, buy: 0, ok: false };
  };
  const changed = rows.filter((d) => {
    const e = edits[d.requirementId];
    if (!e) return false;
    return e.decision !== d.decision || (e.decision === 'Both' && Number(e.make) !== d.makeQty) || (e.supplier.trim() && e.supplier.trim() !== (d.supplierCode ?? '')) || e.reason.trim() !== '';
  });
  const invalid = changed.filter((d) => !split(d, current(d)).ok);
  const set = (d: MrpItemDecision, patch: Partial<Edit>) => setEdits((all) => ({ ...all, [d.requirementId]: { ...current(d), ...patch } }));
  const groups = useMemo(() => groupByCategory(rows, (d) => d.category), [rows]);
  const components = useMemo(() => (code: string) => p.requirements.filter((r) => r.level > 0 && (r.usedIn ?? '').split(', ').includes(code)), [p.requirements]);

  async function save() {
    const body = changed.map((d) => {
      const e = current(d);
      return { requirementId: d.requirementId, decision: e.decision as MakeBuy, makeQty: e.decision === 'Both' ? Number(e.make) : null, supplierCode: e.supplier.trim() || null, reason: e.reason.trim() || null };
    });
    await act('Decisions saved as draft', () => decisions.save(id, p.doc.version, body));
    setEdits({});
  }

  if (rows.length === 0) return <div className="card text-sm text-ink-secondary" data-section="decisions-empty">Nothing needs a make or buy decision in this version: every requirement is covered by stock or supply.</div>;

  return (
    <div className="space-y-3" data-section="make-buy">
      {t && (
        <KpiGrid cols={6}>
          <KpiCard label="Net to cover" value={qty(t.net)} testKey="dec-net" />
          <KpiCard label="Make" value={qty(t.make)} hint={`${t.makeItems} item(s)`} testKey="dec-make" />
          <KpiCard label="Buy" value={qty(t.buy)} hint={`${t.buyItems} item(s), ${t.suppliers} supplier(s)`} testKey="dec-buy" />
          <KpiCard label="Split (Both)" value={t.splitItems} testKey="dec-split" />
          <KpiCard label="Est. make cost" value={money(t.estMakeCost)} hint="Portal estimate, not a SAP valuation" testKey="dec-make-cost" />
          <KpiCard label="Est. buy cost" value={money(t.estBuyCost, t.buyCurrency)} hint={t.unknownCosts ? `${t.unknownCosts} line(s) without a rate or price` : null} testKey="dec-buy-cost" />
          <KpiCard label="Undecided" value={t.undecided} tone={t.undecided ? 'danger' : 'neutral'} testKey="dec-undecided" />
          <KpiCard label="Need recalculation" value={t.needRecalculation} tone={t.needRecalculation ? 'warning' : 'neutral'} testKey="dec-stale" />
          <KpiCard label="Missing suppliers" value={t.missingSuppliers} tone={t.missingSuppliers ? 'warning' : 'neutral'} testKey="dec-nosupplier" />
          <KpiCard label="Draft decisions" value={t.draftRows} tone={t.draftRows ? 'warning' : 'neutral'} testKey="dec-drafts" />
        </KpiGrid>
      )}
      {editable && (
        <div className="flex flex-wrap items-center gap-2" data-section="decision-actions">
          <button className="btn-primary" disabled={busy || changed.length === 0 || invalid.length > 0} onClick={() => void save()}>Save decisions ({changed.length})</button>
          {changed.length > 0 && <button className="btn-ghost" disabled={busy} onClick={() => setEdits({})}>Discard changes</button>}
          <button className="btn-secondary" disabled={busy || changed.length > 0} title={changed.length ? 'Save the changes first' : undefined}
            onClick={() => void act('Decisions submitted', () => decisions.submit(id, p.doc.version))}>Submit decisions</button>
          <span className="text-xs text-ink-tertiary">A changed make quantity needs <b>Recalculate</b> so only the make quantity is exploded into components. Item Planning is never changed here.</span>
        </div>
      )}
      {invalid.length > 0 && <Notice tone="danger">The split of {invalid.map((d) => d.itemCode).join(', ')} does not add up: the make quantity must be between 0 and the net quantity.</Notice>}

      <div className="card p-0 overflow-x-auto">
        <table className="sheet" data-table="decisions">
          <thead><tr>
            <th>Item</th><th>Status</th><th className="num">Gross</th><th className="num">Available</th><th className="num">Committed</th><th className="num">Incoming</th><th className="num">Net</th>
            <th>Decision</th><th className="num">Make</th><th className="num">Buy</th><th>BOM</th><th>Supplier</th><th>Warehouse</th><th>Required</th><th className="num">Est. make</th><th className="num">Est. buy</th><th>Hand-off</th>
          </tr></thead>
          <tbody>
            {groups.map((g) => (
              <Fragment key={g.category}>
              <CategoryHeadingRow category={g.category} count={g.rows.length} colSpan={17} />
            {g.rows.map((d) => {
              const e = current(d);
              const s = split(d, e);
              const dirty = changed.includes(d);
              const isOpen = !!open[d.requirementId];
              return (
                <Fragment key={d.requirementId}>
                  <tr className={`border-b border-border align-top ${d.excluded ? 'opacity-50' : ''} ${dirty ? 'bg-warning-bg/40' : ''}`} data-decision-row={d.itemCode} data-level={d.level}>
                    <td className="px-3 py-1.5 whitespace-nowrap">
                      <button type="button" className="btn-ghost !p-0.5 mr-1" aria-label={`${isOpen ? 'Collapse' : 'Expand'} ${d.itemCode}`} onClick={() => setOpen((o) => ({ ...o, [d.requirementId]: !isOpen }))}>
                        {isOpen ? <ChevronDown className="h-4 w-4" /> : <ChevronRight className="h-4 w-4" />}
                      </button>
                      <CategoryBadge category={d.category} /> <span className="font-medium">{d.itemCode}</span>{d.level > 0 && <span className="ml-1 text-xs text-ink-tertiary">L{d.level}</span>}
                      <div className="text-xs text-ink-tertiary max-w-[14rem] truncate">{d.itemName}</div>
                    </td>
                    <td className="px-3"><StatusBadge status={d.status} />{d.needsRecalculation && <div className="text-xs text-warning">recalculate</div>}{d.problems.length > 0 && <div className="text-xs text-danger" data-problem>{d.problems.length} blocking</div>}</td>
                    <td className="px-3 num tabular-nums">{qty(d.gross)}</td>
                    <td className="px-3 num tabular-nums">{qty(d.available)}</td>
                    <td className="px-3 num tabular-nums">{qty(d.committed)}</td>
                    <td className="px-3 num tabular-nums">{qty(d.incoming)}</td>
                    <td className="px-3 num tabular-nums font-semibold" data-cell="net">{qty(d.netQty)}</td>
                    <td className="px-3">
                      {editable && !d.excluded ? (
                        <select className="ctl" aria-label={`Decision for ${d.itemCode}`} value={e.decision ?? ''} onChange={(ev) => set(d, { decision: (ev.target.value || null) as MakeBuy | null, make: ev.target.value === 'Both' ? String(Math.min(d.makeQty || d.netQty / 2, d.netQty)) : e.make })}>
                          {!e.decision && <option value="">Choose…</option>}
                          <option value="Make">Make</option><option value="Buy">Buy</option><option value="Both">Both</option>
                        </select>
                      ) : <span data-cell="decision">{d.decision ?? '—'}</span>}
                      {d.suggested && <div className="text-xs text-ink-tertiary">suggested {d.suggested}</div>}
                    </td>
                    <td className="px-3 num tabular-nums" data-cell="make">
                      {editable && e.decision === 'Both' ? (
                        <input className={`ctl w-24 text-right ${s.ok ? '' : 'border-danger'}`} type="number" min={0} max={d.netQty} step="any" aria-label={`Make quantity for ${d.itemCode}`} value={e.make} onChange={(ev) => set(d, { make: ev.target.value })} />
                      ) : qty(s.ok || !dirty ? (dirty ? s.make : d.makeQty) : null)}
                    </td>
                    <td className="px-3 num tabular-nums" data-cell="buy">{s.ok ? qty(dirty ? s.buy : d.buyQty) : '—'}</td>
                    <td className="px-3 text-xs whitespace-nowrap">{d.bomRef ? <BomLink source={d.bomSource} code={d.bomRef} version={d.bomVersion} /> : <span className="text-ink-tertiary">none</span>}</td>
                    <td className="px-3 text-xs" data-cell="supplier">
                      <SupplierCell d={d} e={e} buys={s.ok ? (dirty ? s.buy : d.buyQty) > 0 : e.decision === 'Buy' || e.decision === 'Both'} />
                      {editable && !d.excluded && (e.decision === 'Buy' || e.decision === 'Both') && (
                        <SupplierPicker itemCode={d.itemCode} current={e.supplier || null} disabled={busy} onPick={(code, name) => set(d, { supplier: code, supplierName: name })} />
                      )}
                    </td>
                    <td className="px-3">{d.warehouse}</td>
                    <td className="px-3 whitespace-nowrap">{fmt.date(d.requiredDate)}</td>
                    <td className="px-3 num tabular-nums" title={d.estMakeCostNote ?? undefined}>{d.makeQty > 0 ? money(d.estMakeCost) : '—'}</td>
                    <td className="px-3 num tabular-nums">{d.buyQty > 0 ? money(d.estBuyCost, d.currency) : '—'}</td>
                    <td className="px-3 text-xs whitespace-nowrap" data-cell="handoff">
                      {d.makeQty > 0 && <div>Make: <StatusBadge status={d.makeHandoff} dot={false} /> {d.workOrders.map((w) => <DocLink key={w.id} value={w.number} className="ml-1" />)}</div>}
                      {d.buyQty > 0 && <div>Buy: <StatusBadge status={d.buyHandoff} dot={false} /> {d.purchaseRequests.map((r) => <DocLink key={r.id} value={r.number} className="ml-1" />)}{d.purchaseOrders.map((o) => <DocLink key={o.id} value={o.number} className="ml-1" />)}</div>}
                    </td>
                  </tr>
                  {(isOpen || dirty) && (
                    <tr className="border-b border-border bg-surface-secondary/50" data-decision-detail={d.itemCode}>
                      <td colSpan={17} className="px-4 py-2 text-xs space-y-2">
                        <div data-cell="reconcile" className={s.ok ? 'text-ink-secondary' : 'text-danger font-semibold'}>
                          Reconciliation: gross {qty(d.gross)} − covered by stock and supply {qty(Math.max(0, d.gross - d.engineNet))} = net {qty(d.engineNet)}
                          {d.netQty !== d.engineNet ? ` → planned ${qty(d.netQty)} (lot size / planner)` : ''} = make {s.ok ? qty(dirty ? s.make : d.makeQty) : '?'} + buy {s.ok ? qty(dirty ? s.buy : d.buyQty) : '?'}
                        </div>
                        {d.soLineNum !== null && <div>Sales order <SalesOrderLink docNum={p.doc.salesOrderNum} line={d.soLineNum} /></div>}
                        {editable && dirty && <label className="flex items-center gap-2">Reason<input className="ctl w-80" maxLength={300} aria-label={`Reason for ${d.itemCode}`} value={e.reason} onChange={(ev) => set(d, { reason: ev.target.value })} /></label>}
                        {d.problems.map((m) => <div key={m} className="text-danger">{m}</div>)}
                        {d.warnings.map((m) => <div key={m} className="text-warning">{m}</div>)}
                        {d.estMakeCostNote && d.makeQty > 0 && <div className="text-ink-tertiary">Make cost: {d.estMakeCostNote}</div>}
                        {d.buyQty > 0 && <div className="text-ink-tertiary">Supplier: {d.supplierCode ?? 'none'} · item code {d.supplierItemCode ?? '—'} · UOM {d.purchaseUom ?? '—'} · price {d.price !== null ? `${d.price} ${d.currency ?? ''}` : '—'} · MOQ {qty(d.supplierMoq)} · multiple {qty(d.supplierMultiple)} · lead time {d.supplierLeadDays ?? '—'} d</div>}
                        {d.makeQty > 0 && components(d.itemCode).length > 0 && (
                          <table className="sheet" data-table="make-components"><thead><tr><th>Component (for the make quantity)</th><th className="num">Gross</th><th className="num">Available</th><th className="num">Net</th><th>Shortage</th></tr></thead>
                            <tbody>{components(d.itemCode).map((c) => <tr key={c.id}><td className="px-2">{c.itemCode} <span className="text-ink-tertiary">{c.itemName}</span></td><td className="px-2 num">{qty(c.gross)}</td><td className="px-2 num">{qty(c.available)}</td><td className="px-2 num">{qty(c.net)}</td><td className="px-2">{c.net > 0 ? <StatusBadge status="Short" /> : <StatusBadge status="Covered" />}</td></tr>)}</tbody></table>
                        )}
                        {d.reason && <div>Reason: {d.reason} ({d.updatedBy})</div>}
                      </td>
                    </tr>
                  )}
                </Fragment>
              );
            })}
              </Fragment>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}

/** The supplier of a line, read only: resolved by the server (Item Planning, item supplier, SAP preferred vendor) or chosen by the planner. */
function SupplierCell({ d, e, buys }: { d: MrpItemDecision; e: Edit; buys: boolean }) {
  const chosen = e.supplier.trim() && e.supplier.trim() !== (d.supplierCode ?? '');
  if (chosen) return <div data-supplier-code={e.supplier}><span className="font-medium">{e.supplier}</span> <span className="text-ink-tertiary">{e.supplierName ?? ''}</span><div className="text-[11px] text-warning">chosen, not saved</div></div>;
  if (d.supplierCode) return (
    <div data-supplier-code={d.supplierCode} title={d.supplierSource ? `Source: ${d.supplierSource}` : undefined}>
      <span className="font-medium">{d.supplierCode}</span> <span className="text-ink-secondary truncate max-w-[9rem] inline-block align-bottom">{d.supplierName ?? ''}</span>
      {d.supplierSource && <div className="text-[11px] text-ink-tertiary">{d.supplierSource}</div>}
    </div>
  );
  if (buys) return <div data-supplier-code=""><StatusBadge status="Missing Supplier" title="Set the preferred supplier in Item Planning or the item's supplier, or choose one from the supplier master. Buying needs a supplier before the purchase request is made." /></div>;
  return <span className="text-ink-tertiary" title="A made item needs no supplier">not needed</span>;
}
