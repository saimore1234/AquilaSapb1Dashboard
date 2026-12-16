import { useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { ChevronDown, ChevronRight, ShieldCheck } from 'lucide-react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc, type BomNode } from '../api';
import { day, Note, PageHeader, qty, useLoad } from '../shared';
import { mrp, mrpWord, type MrpPreview, type MrpRequirement, type MrpStatus } from '../mrp/api';
import { MrpStatusPill } from './PpcMrpWorkspace';
import { DecisionTable } from '../mrp/DecisionTable';
import { DocLink } from '../kit/links';
import { StatusBadge } from '../kit/status';
import { CalculationSteps } from '../kit/CalculationSteps';
import CalculationBasis, { basisLabel } from '../components/CalculationBasis';
import { recommendations } from '../mrp/recommendations';
import { Breadcrumbs } from '../kit/document';
import { CategoryBadge, CategoryHeading, CategoryHeadingRow, groupByCategory, type ItemCategory } from '../kit/itemGroups';
import { Cpu } from 'lucide-react';

const TABS = ['Overview', 'Make / Buy Decisions', 'Sales Order Demand', 'Production Requirements', 'Purchase Requirements', 'Material Requirements', 'BOM Explosion', 'Stock Availability', 'Calculation Details', 'Exceptions', 'Versions', 'Audit History'] as const;
type Tab = (typeof TABS)[number];

/** From the BOM relationship: the ordered item is the finished good, a node with its own BOM below it a sub-assembly, a leaf a raw material. */
const nodeCategory = (n: BomNode): ItemCategory => (n.level === 0 ? 'FG' : n.children.length > 0 ? 'SFG' : 'RM');

function Tree({ node }: { node: BomNode }) {
  const [open, setOpen] = useState(node.level < 1);
  return (
    <li data-tree-item={node.itemCode}>
      <div className="flex items-center gap-2 py-1 text-sm" style={{ paddingLeft: `${node.level * 1.25}rem` }}>
        {node.children.length ? <button type="button" aria-label={`${open ? 'Collapse' : 'Expand'} ${node.itemCode}`} className="btn-ghost !p-0.5" onClick={() => setOpen(!open)}>{open ? <ChevronDown className="h-4 w-4" /> : <ChevronRight className="h-4 w-4" />}</button> : <span className="w-5" />}
        <CategoryBadge category={nodeCategory(node)} />
        <span className="font-medium">{node.itemCode}</span><span className="text-ink-tertiary">{node.itemName}</span>
        <span className="badge-neutral">{node.supplyType}</span>
        <span className="tabular-nums">{qty.format(node.required)} {node.uom}</span>
        {node.level > 0 && <span className="text-xs text-ink-tertiary">({qty.format(node.quantityPerParent)} per parent)</span>}
        {node.formula && <span className="font-mono text-[11px] text-ink-tertiary" data-tree-formula>{node.formula}</span>}
        {node.circular && <span className="badge-danger">circular</span>}
      </div>
      {open && node.children.length > 0 && <ul>{node.children.map((c, i) => <Tree key={`${c.itemCode}-${i}`} node={c} />)}</ul>}
    </li>
  );
}

/** One MRP version for the planner: demand, supply, shortages and the decision. Approval is the MRP's own action and starts no production. */
export default function PpcMrpPreview() {
  const id = Number(useParams().id);
  const toast = useToast();
  const { canEdit, can } = usePermissions();
  const mayApprove = can('Approve');
  const [versionNo, setVersionNo] = useState<number | undefined>(undefined);
  const loaded = useLoad(() => mrp.get(id, versionNo), `mrp:${id}:${versionNo}`);
  const [data, setData] = useState<MrpPreview | null>(null);
  const p = data && data.version.versionNo === (versionNo ?? data.doc.currentVersionNo) ? data : loaded.data;
  const [tab, setTab] = useState<Tab>('Overview');
  const [busy, setBusy] = useState(false);
  const [recalcOpen, setRecalcOpen] = useState(false);
  const [recalcBasis, setRecalcBasis] = useState<'SafetyStock' | 'SalesOrderOnly' | null>(null);
  const [recalcReason, setRecalcReason] = useState('');
  const [editing, setEditing] = useState<MrpRequirement | null>(null);
  const [compareFrom, setCompareFrom] = useState<number | null>(null);
  const history = useLoad(() => (tab === 'Audit History' ? mrp.history(id) : Promise.resolve(null)), `mrp-history:${id}:${tab}:${p?.doc.version}`);
  const compare = useLoad(() => (tab === 'Versions' && compareFrom && p ? mrp.compare(id, compareFrom, p.version.versionNo) : Promise.resolve(null)), `mrp-compare:${id}:${compareFrom}:${p?.version.versionNo}`);
  const warehouses = useLoad(() => ppc.warehouses(), 'mrp-warehouses');
  // the machine recommendation state of the version shown (advisory; the preview page has the details)
  const recs = useLoad(() => recommendations.forMrp(id, versionNo), `mrp-recs:${id}:${versionNo}:${p?.doc.version}`);

  async function act(label: string, work: () => Promise<MrpPreview>) {
    setBusy(true);
    try {
      const r = await work();
      setVersionNo(undefined);
      setData(r);
      loaded.reload();
      toast.show({ variant: 'success', title: label });
    } catch (err) {
      toast.show({ variant: 'error', title: `${label}: not done`, description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }
  const decide = (to: MrpStatus, label: string, needsReason: boolean) => {
    const comment = needsReason ? window.prompt(`${label}: give the reason`) : window.prompt(`${label}: comment (optional)`, '');
    if (comment === null || (needsReason && !comment.trim())) return;
    void act(label, () => mrp.decide(id, to, p!.doc.version, comment.trim() || null));
  };

  if (loaded.loading && !p) return <LoadingState />;
  if (loaded.error || !p) return <div className="card"><ErrorState message={loaded.error ?? 'MRP not found.'} onRetry={loaded.reload} /></div>;
  const { doc, version, summary } = p;
  const current = version.versionNo === doc.currentVersionNo;
  // covered items are listed too (action Sufficient), so the planner sees every made and bought item was checked
  const make = p.requirements.filter((r) => r.action === 'Manufacture' || r.action === 'Subcontract' || (r.action === 'Sufficient' && r.itemType === 'Manufactured'));
  const buy = p.requirements.filter((r) => r.action === 'Purchase' || (r.action === 'Sufficient' && r.itemType === 'Purchased'));
  const material = p.requirements.filter((r) => r.level > 0);
  const editableReq = p.editable && canEdit;

  const reqRow = (r: MrpRequirement, cols: React.ReactNode) => (
    <tr key={r.id} className={`border-b border-border ${r.excluded ? 'opacity-50' : ''}`} data-req={r.itemCode} data-action={r.action} data-level={r.level} data-direct={r.usedIn ? 'no' : 'yes'}>
      <td className="px-3 py-1.5"><span className="inline-flex items-center gap-1.5"><CategoryBadge category={r.category} /><span className="font-medium">{r.itemCode}</span></span><div className="text-xs text-ink-tertiary">{r.itemName}</div>{r.usedIn && <div className="text-[11px] text-ink-tertiary">for {r.usedIn}</div>}</td>
      {cols}
      <td className="px-3 tabular-nums font-semibold" data-cell="proposed">{qty.format(r.proposed)}{r.excluded && <div className="text-xs text-danger">Excluded: {r.excludeReason}</div>}{r.editedBy && <div className="text-xs text-ink-tertiary">edited by {r.editedBy}</div>}</td>
      {editableReq && <td className="px-3">{(r.action !== 'Sufficient') && <button className="btn-ghost !py-1" onClick={() => setEditing(r)}>Edit</button>}</td>}
    </tr>
  );

  return (
    <div className="space-y-4" data-page="mrp-preview">
      <Breadcrumbs trail={[{ label: 'MRP', to: '/ppc/mrp-workspace' }, { label: 'MRP Runs', to: '/ppc/mrp-runs' }, { label: doc.number }]} />
      <PageHeader title={`${doc.number} · SO ${doc.salesOrderNum}`} subtitle={<span className="inline-flex flex-wrap items-center gap-2"><MrpStatusPill status={doc.status} /><span>{doc.customerName} ({doc.customerCode})</span><span>· ordered {day(doc.orderDate)} · delivery {day(doc.deliveryDate)}</span></span>}>
        <label className="text-sm flex items-center gap-2">Version
          <select className="ctl" aria-label="MRP version" value={version.versionNo} onChange={(e) => { setData(null); setVersionNo(Number(e.target.value)); }}>
            {p.versions.map((v) => <option key={v.versionNo} value={v.versionNo}>v{v.versionNo} — {mrpWord(v.status)}{v.versionNo === doc.currentVersionNo ? ' (current)' : ''}</option>)}
          </select>
        </label>
        {recs.data && <StatusBadge status={recs.data.state === 'Stale' ? 'RecalculationRequired' : recs.data.state === 'Current' ? (recs.data.counts.capacityConflicts + recs.data.counts.noSuitableMachine > 0 ? 'CapacityConflict' : 'RecommendationAvailable') : 'NotEvaluated'}
          title={recs.data.state === 'Current' ? `${recs.data.counts.recommended} operation(s) with a recommended machine` : recs.data.staleReasons[0] ?? 'Machine recommendations not calculated yet'} />}
        <Link className="btn-secondary inline-flex items-center gap-1.5" to={`/ppc/mrp-runs/${id}/machine-recommendations`} data-action="preview-machines"><Cpu className="h-4 w-4" />Preview Machine Recommendations</Link>
      </PageHeader>

      {/* ---- the MRP decision: separate from anything that executes production ---- */}
      <section className="rounded-xl border-2 border-dashed border-brand-600/40 p-4 space-y-3" aria-label="MRP decision" data-section="mrp-decision">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <div className="text-sm">
            <div className="flex items-center gap-2 font-semibold text-ink-primary"><ShieldCheck className="h-4 w-4" /> MRP decision · version {version.versionNo} <span data-version-status><MrpStatusPill status={version.status} /></span></div>
            <div className="text-ink-secondary" data-calculation-basis={version.calculationBasis ?? 'default'}>Calculation basis: <b>{basisLabel(version.calculationBasis)}</b></div>
            <div className="text-ink-secondary">{version.reason} · calculated {new Date(version.calculatedAt).toLocaleString()} by {version.calculatedBy}{version.sapReadAt ? ` · SAP read ${new Date(version.sapReadAt).toLocaleString()}` : ''}</div>
            {version.decidedBy && <div className="text-ink-secondary" data-decision>{mrpWord(version.wasApproved ? 'Approved' : version.status)} by {version.decidedBy} ({version.decidedRole}) on {new Date(version.decidedAt!).toLocaleString()}{version.decisionComment ? `: ${version.decisionComment}` : ''}</div>}
          </div>
          <div className="flex flex-wrap gap-2">
            {current && canEdit && doc.status !== 'Cancelled' && <button className="btn-secondary" disabled={busy} onClick={() => { setRecalcBasis(version.calculationBasis ?? null); setRecalcReason('Recalculated by the planner'); setRecalcOpen((o) => !o); }}>Recalculate</button>}
            {current && canEdit && version.status === 'NeedsCorrection' && <button className="btn-secondary" disabled={busy} onClick={() => decide('PendingReview', 'Sent for review', false)}>Send for review</button>}
            {current && mayApprove && version.status === 'PendingReview' && <>
              <button className="btn-secondary" disabled={busy} onClick={() => decide('NeedsCorrection', 'Returned for correction', true)}>Return for correction</button>
              <button className="btn-secondary text-danger" disabled={busy} onClick={() => decide('Rejected', 'Rejected', true)}>Reject</button>
              <button className="btn-primary" disabled={busy || p.approvalBlockers.length > 0} title={p.approvalBlockers[0]} onClick={() => decide('Approved', 'MRP approved', false)}>Approve MRP</button>
            </>}
          </div>
        </div>
        {current && version.status === 'PendingReview' && p.approvalBlockers.length > 0 && (
          <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger" data-section="blockers">
            <b>{p.approvalBlockers.length} blocking exception(s) stop the approval.</b> Correct them (Item Planning, BOM) and recalculate, or exclude the item with a reason.
            <ul className="list-disc pl-5">{p.approvalBlockers.slice(0, 5).map((m) => <li key={m}>{m}</li>)}</ul>
          </div>
        )}
        {(p.planOverlaps?.length ?? 0) > 0 && (
          <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-warning-bg text-warning" data-section="plan-overlaps">
            <b>Already on a production plan.</b> The same sales order demand must not be planned twice: cancel the production plan line or exclude the item here before approval.
            <ul className="list-disc pl-5">{p.planOverlaps!.map((m) => <li key={m}>{m}</li>)}</ul>
          </div>
        )}
        {recalcOpen && current && canEdit && (
          <div className="rounded-lg border border-border p-3 space-y-2" data-section="recalculate-panel">
            <p className="text-sm">Recalculate from the sales order as SAP has it now. This makes a new version; the earlier versions are kept as they were.</p>
            <CalculationBasis value={recalcBasis} onChange={setRecalcBasis} />
            <p className="text-xs text-ink-tertiary">
              {recalcBasis === (version.calculationBasis ?? null) || recalcBasis === null ? `The basis stays ${basisLabel(version.calculationBasis)}.` : `Changes the basis from ${basisLabel(version.calculationBasis)} to ${basisLabel(recalcBasis)}.`}
            </p>
            <label className="text-sm block">Reason <input className="ctl w-full" aria-label="Recalculation reason" value={recalcReason} onChange={(e) => setRecalcReason(e.target.value)} /></label>
            <div className="flex gap-2">
              <button className="btn-primary" disabled={busy} onClick={() => { setRecalcOpen(false); void act('Recalculated', () => mrp.recalculate(id, doc.version, recalcReason || null, recalcBasis)); }}>Recalculate now</button>
              <button className="btn-secondary" onClick={() => setRecalcOpen(false)}>Cancel</button>
            </div>
          </div>
        )}
        {current && version.status === 'PendingReview' && !mayApprove && <p className="text-xs text-ink-tertiary">Only users with the MRP approve permission can approve, return or reject. They have been notified.</p>}
        <p className="text-xs text-ink-tertiary">Approving authorises these production and purchase requirements. It releases no work order, starts no job card, issues no material, reserves no machine and creates no SAP purchase order.</p>
      </section>

      <div className="grid gap-3 grid-cols-2 md:grid-cols-4 lg:grid-cols-6" data-section="mrp-summary">
        {([['Sales demand', qty.format(summary.totalDemand), 'demand'], ['Items to make', summary.manufacturedItems, 'make'], ['Items to buy', summary.purchaseItems, 'buy'], ['Sub-assemblies', summary.subassemblies, 'subs'],
          ['From stock', qty.format(summary.availableStock), 'stock'], ['Production shortage', qty.format(summary.productionShortage), 'prod-short'], ['Purchase shortage', qty.format(summary.purchaseShortage), 'buy-short'],
          ['Material shortages', summary.materialShortages, 'mat-short'], ['Delivery risks', summary.deliveryRisks, 'risk'], ['Blocking exceptions', summary.blockingExceptions, 'blocking'], ['Warnings', summary.warnings, 'warnings']] as const)
          .map(([k, v, key]) => <div key={key} className="panel p-3" data-summary={key}><div className="text-xs text-ink-tertiary">{k}</div><div className={`text-xl font-semibold tabular-nums ${key === 'blocking' && summary.blockingExceptions ? 'text-danger' : ''}`}>{v}</div></div>)}
      </div>

      {/* ---- what approval handed to PPC and purchasing ---- */}
      {(p.handoff.planIds.length > 0 || p.handoff.workOrders.length > 0 || p.handoff.purchaseProposals > 0 || (p.handoff.purchaseRequests?.length ?? 0) > 0) && (
        <section className="card space-y-2" data-section="handoff" aria-label="Handed to PPC">
          <h2 className="font-semibold text-ink-primary">Handed to PPC and purchasing</h2>
          <div className="text-sm flex flex-wrap gap-x-6 gap-y-1">
            <span>Production plans: {p.handoff.planIds.length === 0 ? 'none' : null}{p.handoff.planIds.map((pid) => <Link key={pid} className="text-brand-600 hover:underline mr-2" to={`/ppc/plans/${pid}`}>PP-{String(pid).padStart(6, '0')}</Link>)}</span>
            <span>Purchase proposals: <Link className="text-brand-600 hover:underline" to="/ppc/proposals">{p.handoff.purchaseProposals} approved</Link> (no SAP purchase order is created)</span>
          </div>
          {(p.handoff.purchaseRequests?.length ?? 0) > 0 && (
            <table className="sheet" data-table="handoff-purchase"><thead><tr><th>Document</th><th>Status</th><th>Supplier</th><th className="num">Quantity</th></tr></thead>
              <tbody>
                {p.handoff.purchaseRequests!.map((r) => <tr key={`r${r.id}`} className="border-b border-border" data-prq={r.number}><td className="px-3 py-1.5"><DocLink value={r.number} /></td><td className="px-3"><StatusBadge status={r.status} /></td><td className="px-3">{r.supplierName ?? r.supplierCode ?? 'No supplier yet'}</td><td className="px-3 num tabular-nums">{qty.format(r.quantity)}</td></tr>)}
                {(p.handoff.purchaseOrders ?? []).map((o) => <tr key={`o${o.id}`} className="border-b border-border" data-ppo={o.number}><td className="px-3 py-1.5"><DocLink value={o.number} /></td><td className="px-3"><StatusBadge status={o.status} /></td><td className="px-3">{o.supplierName ?? o.supplierCode}</td><td className="px-3 num tabular-nums">{qty.format(o.quantity)}</td></tr>)}
              </tbody></table>
          )}
          {(p.handoff.purchaseRequests?.length ?? 0) > 0 && <p className="text-xs text-ink-tertiary">Buy quantities become draft purchase requests in Purchase. A purchase manager approves them; only an approved request becomes a draft purchase order. Nothing is sent to SAP.</p>}
          {p.handoff.planIds.length === 0 && p.handoff.workOrders.length === 0 && (
            <p className="text-sm text-ink-secondary" data-section="nothing-to-make">Nothing to manufacture in this version, so no production plan or work order was made: every requirement is a purchase (or is covered by stock).
              If an item is made in your plant, set it to Manufacture in <Link className="text-brand-600 hover:underline" to="/ppc/item-planning">Item Planning</Link> and recalculate.</p>
          )}
          {p.handoff.workOrders.length > 0 && <table className="sheet" data-table="handoff-orders"><thead><tr><th>Work order</th><th>Item</th><th>Approved quantity</th><th>From version</th><th>PPC status</th></tr></thead>
            <tbody>{p.handoff.workOrders.map((w) => <tr key={w.id} className="border-b border-border" data-wo={w.itemCode}><td className="px-3 py-1.5"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${w.id}`}>{w.number}</Link></td><td className="px-3">{w.itemCode}</td><td className="px-3 tabular-nums">{qty.format(w.quantity)}</td><td className="px-3">v{w.mrpVersionNo}</td><td className="px-3">{w.status}</td></tr>)}</tbody></table>}
          {doc.approvedVersionNo && canEdit && p.handoff.planIds.length > 0 && <button className="btn-ghost !px-0 text-sm" disabled={busy} onClick={() => act('Work orders checked', () => mrp.handoff(id))}>Make any missing draft work orders</button>}
        </section>
      )}
      {p.revisionRequests.length > 0 && (
        <div className="card p-0 overflow-x-auto" data-section="revisions">
          <h2 className="font-semibold text-ink-primary px-4 py-3">Revision requests from PPC</h2>
          <table className="sheet"><thead><tr><th>Item</th><th>Approved</th><th>Requested</th><th>Reason</th><th>By</th><th>Status</th></tr></thead>
            <tbody>{p.revisionRequests.map((r) => <tr key={r.id} className="border-b border-border"><td className="px-3 py-1.5">{r.itemCode}</td><td className="px-3 tabular-nums">{qty.format(r.currentQty)}</td><td className="px-3 tabular-nums">{qty.format(r.requestedQty)}</td><td className="px-3">{r.reason}</td><td className="px-3">{r.requestedBy}</td><td className="px-3">{r.status}{r.appliedInVersion ? ` in v${r.appliedInVersion}` : ''}</td></tr>)}</tbody></table>
          {p.revisionRequests.some((r) => r.status === 'Open') && <p className="px-4 py-2 text-xs text-ink-tertiary">Open requests are applied when the planner recalculates; the new version then needs approval.</p>}
        </div>
      )}

      <div role="tablist" aria-label="MRP sections" className="panel p-1 flex flex-wrap gap-1">
        {TABS.map((t) => <button key={t} role="tab" aria-selected={tab === t} type="button" onClick={() => setTab(t)} className={`rounded-lg px-3 py-1.5 text-sm ${tab === t ? 'bg-brand-600 text-white' : 'text-ink-primary hover:bg-surface-tertiary'}`}>
          {t}{t === 'Make / Buy Decisions' && p.decisions?.length ? ` (${p.decisions.length})` : t === 'Exceptions' && p.exceptions.length ? ` (${p.exceptions.length})` : t === 'Production Requirements' ? ` (${make.length})` : t === 'Purchase Requirements' ? ` (${buy.length})` : ''}</button>)}
      </div>

      {editing && (
        <EditRequirement req={editing} warehouses={(warehouses.data ?? []).map((w) => w.code)} busy={busy} onCancel={() => setEditing(null)}
          onSave={(body) => act('Requirement saved', () => mrp.editRequirement(id, editing.id, { ...body, version: doc.version })).then(() => setEditing(null))} />
      )}

      {tab === 'Overview' && (
        <div className="grid gap-4 lg:grid-cols-2">
          <div className="card text-sm space-y-1">
            <h2 className="font-semibold text-ink-primary mb-1">Sales order</h2>
            <div>SO {doc.salesOrderNum} · {doc.customerName} ({doc.customerCode})</div>
            <div>Ordered {day(doc.orderDate)} · delivery {day(doc.deliveryDate)}</div>
            <div>MRP status <MrpStatusPill status={doc.status} /> · current v{doc.currentVersionNo}{doc.approvedVersionNo ? ` · approved v${doc.approvedVersionNo}` : ''}</div>
            <div>Planner {doc.planner ?? '—'} · last changed by {doc.updatedBy}</div>
          </div>
          <div className="card text-sm space-y-3 lg:col-span-2" data-section="item-groups">
            <h2 className="font-semibold text-ink-primary">Items by group</h2>
            <div className="grid gap-4 md:grid-cols-3">
              {groupByCategory(p.requirements, (r) => r.category).map((g) => (
                <div key={g.category} className="space-y-1">
                  <CategoryHeading category={g.category} count={g.rows.length} />
                  <ul className="space-y-0.5">{g.rows.map((r) => (
                    <li key={r.id} className="flex justify-between gap-2" data-group-item={r.itemCode}>
                      <span><span className="font-medium">{r.itemCode}</span>{r.usedIn && <span className="text-xs text-ink-tertiary"> · for {r.usedIn}</span>}</span>
                      <span className="tabular-nums text-ink-secondary">{qty.format(r.proposed)} {r.uom ?? ''} <span className="text-xs text-ink-tertiary">{mrpWord(r.action)}</span></span>
                    </li>))}</ul>
                </div>
              ))}
            </div>
          </div>
          <div className="card text-sm">
            <h2 className="font-semibold text-ink-primary mb-1">Exceptions</h2>
            {p.exceptions.length === 0 ? 'None.' : <ul className="space-y-1">{p.exceptions.slice(0, 6).map((e) => <li key={e.id}><span className={e.severity === 'Blocking' ? 'badge-danger' : 'badge-warning'}>{e.severity}</span> {e.message}</li>)}</ul>}
          </div>
        </div>
      )}

      {tab === 'Make / Buy Decisions' && <DecisionTable p={p} canEdit={canEdit} busy={busy} act={act} />}

      {tab === 'Sales Order Demand' && (
        <div className="card p-0 overflow-x-auto"><table className="sheet" data-table="demand"><thead><tr><th>Line</th><th>Item</th><th>Warehouse</th><th>Ordered</th><th>Open</th><th>UOM</th><th>Required by</th><th>Planning</th></tr></thead>
          <tbody>{p.demand.map((d) => <tr key={d.lineNum} className="border-b border-border" data-demand={d.itemCode}><td className="px-3 py-1.5">{d.lineNum}</td><td className="px-3">{d.itemCode}<div className="text-xs text-ink-tertiary">{d.itemName}</div></td><td className="px-3">{d.warehouse}</td><td className="px-3 tabular-nums">{qty.format(d.ordered)}</td><td className="px-3 tabular-nums">{qty.format(d.openQty)}</td><td className="px-3">{d.uom}</td><td className="px-3">{day(d.requiredDate)}</td><td className="px-3">{mrpWord(d.planning)}</td></tr>)}</tbody></table></div>
      )}

      {tab === 'Production Requirements' && (
        <div className="card p-0 overflow-x-auto"><table className="sheet" data-table="production"><thead><tr><th>Item</th><th>Action</th><th>Level</th><th>Required</th><th>Available stock</th><th>Committed elsewhere</th><th>Existing production</th><th>Net</th><th>BOM</th><th>Required by</th><th>Start by</th><th>Proposed</th>{editableReq && <th />}</tr></thead>
          <tbody>{groupByCategory(make, (r) => r.category).map((g) => [<CategoryHeadingRow key={g.category} category={g.category} count={g.rows.length} colSpan={editableReq ? 13 : 12} />, ...g.rows.map((r) => reqRow(r, <>
            <td className="px-3">{mrpWord(r.action)}</td><td className="px-3">{r.level}</td><td className="px-3 tabular-nums">{qty.format(r.gross)}</td><td className="px-3 tabular-nums">{qty.format(r.fromStock)}</td>
            <td className="px-3 tabular-nums">{qty.format(r.otherCommitted)}</td><td className="px-3 tabular-nums">{qty.format(r.openProduction)}</td><td className="px-3 tabular-nums" data-cell="net">{qty.format(r.net)}</td>
            <td className="px-3 text-xs">{r.bomSource} {r.bomRef}{r.bomVersion ? ` v${r.bomVersion}` : ''}</td><td className="px-3">{day(r.requiredDate)}</td><td className={`px-3 ${r.isLate ? 'text-danger' : ''}`}>{day(r.orderDate)}</td></>))])}
            {make.length === 0 && <tr><td colSpan={13} className="px-3 py-6 text-center text-sm text-ink-tertiary">Nothing to manufacture.</td></tr>}</tbody></table></div>
      )}

      {tab === 'Purchase Requirements' && (
        <div className="card p-0 overflow-x-auto"><table className="sheet" data-table="purchase"><thead><tr><th>Item</th><th>Gross</th><th>Available stock</th><th>Open purchase orders</th><th>Incoming used</th><th>Net</th><th>Supplier</th><th>Lead time</th><th>Required by</th><th>Order by</th><th>Proposed</th>{editableReq && <th />}</tr></thead>
          <tbody>{groupByCategory(buy, (r) => r.category).map((g) => [<CategoryHeadingRow key={g.category} category={g.category} count={g.rows.length} colSpan={editableReq ? 12 : 11} />, ...g.rows.map((r) => reqRow(r, <>
            <td className="px-3 tabular-nums">{qty.format(r.gross)}</td><td className="px-3 tabular-nums">{qty.format(r.fromStock)}</td><td className="px-3 tabular-nums">{qty.format(r.openPurchase)}</td><td className="px-3 tabular-nums">{qty.format(r.fromSupply)}</td>
            <td className="px-3 tabular-nums" data-cell="net">{qty.format(r.net)}</td><td className="px-3">{r.vendorName ?? r.vendorCode ?? '—'}</td><td className="px-3">{r.leadTimeDays} d</td><td className="px-3">{day(r.requiredDate)}</td><td className={`px-3 ${r.isLate ? 'text-danger' : ''}`}>{day(r.orderDate)}</td></>))])}
            {buy.length === 0 && <tr><td colSpan={12} className="px-3 py-6 text-center text-sm text-ink-tertiary">Nothing to purchase.</td></tr>}</tbody></table></div>
      )}

      {tab === 'Material Requirements' && (
        <div className="card p-0 overflow-x-auto"><table className="sheet" data-table="materials"><thead><tr><th>Component</th><th>Parent</th><th>Type</th><th>Gross</th><th>On hand</th><th>Committed elsewhere</th><th>Incoming</th><th>Net</th><th>Warehouse</th><th>Required by</th><th>Shortage</th></tr></thead>
          <tbody>{groupByCategory(material, (r) => r.category).map((g) => [<CategoryHeadingRow key={g.category} category={g.category} count={g.rows.length} colSpan={11} />, ...g.rows.map((r) => <tr key={r.id} className="border-b border-border" data-material={r.itemCode}><td className="px-3 py-1.5"><span className="inline-flex items-center gap-1.5"><CategoryBadge category={r.category} />{r.itemCode}</span><div className="text-xs text-ink-tertiary">{r.itemName}</div></td><td className="px-3 text-xs">{r.usedIn}</td><td className="px-3">{r.itemType}</td>
            <td className="px-3 tabular-nums">{qty.format(r.gross)}</td><td className="px-3 tabular-nums">{qty.format(r.onHand)}</td><td className="px-3 tabular-nums">{qty.format(r.otherCommitted)}</td><td className="px-3 tabular-nums">{qty.format(r.openPurchase + r.openProduction)}</td>
            <td className="px-3 tabular-nums">{qty.format(r.net)}</td><td className="px-3">{r.warehouse}</td><td className="px-3">{day(r.requiredDate)}</td><td className="px-3">{r.net > 0 ? <span className="badge-danger">Short</span> : <span className="badge-success">Covered</span>}</td></tr>)])}
            {material.length === 0 && <tr><td colSpan={11} className="px-3 py-6 text-center text-sm text-ink-tertiary">No components: the sales order items have no BOM below them.</td></tr>}</tbody></table></div>
      )}

      {tab === 'BOM Explosion' && (
        <div className="card" data-section="tree">
          <p className="text-xs text-ink-tertiary mb-2">Each sales order item, and why every component is needed. Quantities are before stock is considered.
            <span className="ml-2 inline-flex items-center gap-1.5"><CategoryBadge category="FG" /> finished good <CategoryBadge category="SFG" /> sub-assembly (own BOM) <CategoryBadge category="RM" /> raw material</span></p>
          <ul>{p.tree.map((n, i) => <Tree key={`${n.itemCode}-${i}`} node={n} />)}</ul>
        </div>
      )}

      {tab === 'Calculation Details' && (
        <div className="space-y-2" data-section="calculation">
          <p className="text-xs text-ink-tertiary">How each requirement was calculated in this version, with the figures the calculation used:
            free stock = on hand − other commitments − safety stock; open supply counts only when it is due by the required date; net = max(0, gross − from stock − from supply);
            components = parent × quantity × (1 + scrap) ÷ (BOM quantity × (1 − process loss)); then minimum order, multiple and maximum order quantity.</p>
          {p.requirements.map((r) => (
            <details key={r.id} className="card !p-3" data-calc-requirement={`${r.itemCode}-${r.lineNumber}`}>
              <summary className="cursor-pointer text-sm">
                <b>{r.itemCode}</b> <span className="text-ink-tertiary">{r.itemName}</span> · {r.warehouse} · needed {day(r.requiredDate)} · gross {qty.format(r.gross)} → net <b>{qty.format(r.net)}</b>
                {r.proposed > 0 ? <> · proposed <b>{qty.format(r.proposed)}</b></> : null}{r.lateSupply ? <span className="text-amber-700"> · {qty.format(r.lateSupply)} due later not counted</span> : null}
              </summary>
              <div className="mt-2"><CalculationSteps name="requirement" steps={r.calculation} empty="This version was calculated before calculation details were recorded. Recalculate to see them." /></div>
            </details>
          ))}
        </div>
      )}

      {tab === 'Stock Availability' && (
        <div className="card p-0 overflow-x-auto"><table className="sheet" data-table="stock"><thead><tr><th>Item</th><th>Warehouse</th><th>On hand</th><th>Committed elsewhere</th><th>Safety stock</th><th>Available</th><th>Open purchase</th><th>Open production</th><th>Taken from stock</th><th>Taken from supply</th></tr></thead>
          <tbody>{p.requirements.map((r) => <tr key={r.id} className="border-b border-border"><td className="px-3 py-1.5">{r.itemCode}</td><td className="px-3">{r.warehouse}</td><td className="px-3 tabular-nums">{qty.format(r.onHand)}</td><td className="px-3 tabular-nums">{qty.format(r.otherCommitted)}</td><td className="px-3 tabular-nums">{qty.format(r.safetyStock)}</td><td className="px-3 tabular-nums">{qty.format(r.available)}</td><td className="px-3 tabular-nums">{qty.format(r.openPurchase)}</td><td className="px-3 tabular-nums">{qty.format(r.openProduction)}</td><td className="px-3 tabular-nums">{qty.format(r.fromStock)}</td><td className="px-3 tabular-nums">{qty.format(r.fromSupply)}</td></tr>)}</tbody></table>
          <p className="px-4 py-2 text-xs text-ink-tertiary">Stock committed to other sales orders in SAP is not available to this one. Open portal work orders of other MRPs count as production supply.</p></div>
      )}

      {tab === 'Exceptions' && (
        <div className="card p-0 overflow-x-auto"><table className="sheet" data-table="exceptions"><thead><tr><th>Severity</th><th>Code</th><th>Item</th><th>Message</th></tr></thead>
          <tbody>{p.exceptions.map((e) => <tr key={e.id} className="border-b border-border" data-exception={e.code}><td className="px-3 py-1.5"><span className={e.severity === 'Blocking' ? 'badge-danger' : 'badge-warning'}>{e.severity}</span></td><td className="px-3">{e.code}</td><td className="px-3">{e.itemCode ?? '—'}</td><td className="px-3">{e.message}</td></tr>)}
            {p.exceptions.length === 0 && <tr><td colSpan={4} className="px-3 py-6 text-center text-sm text-ink-tertiary">No exceptions.</td></tr>}</tbody></table></div>
      )}

      {tab === 'Versions' && (
        <div className="card p-0 overflow-x-auto space-y-3">
          <table className="sheet" data-table="versions"><thead><tr><th>Version</th><th>Status</th><th>Why</th><th>Basis</th><th>Calculated</th><th>Decision</th><th /></tr></thead>
            <tbody>{p.versions.map((v) => <tr key={v.versionNo} className="border-b border-border"><td className="px-3 py-1.5">v{v.versionNo}</td><td className="px-3"><MrpStatusPill status={v.status} />{v.wasApproved && v.status !== 'Approved' && <span className="text-xs text-ink-tertiary"> (was approved)</span>}</td><td className="px-3 text-xs">{v.reason}</td>
              <td className="px-3 text-xs" data-basis={v.calculationBasis ?? 'default'}>{basisLabel(v.calculationBasis)}</td>
              <td className="px-3 text-xs">{new Date(v.calculatedAt).toLocaleString()} · {v.calculatedBy}</td><td className="px-3 text-xs">{v.decidedBy ? `${v.decidedBy} (${v.decidedRole})${v.decisionComment ? `: ${v.decisionComment}` : ''}` : '—'}</td>
              <td className="px-3">{v.versionNo !== version.versionNo && <button className="btn-ghost !py-1" onClick={() => setCompareFrom(v.versionNo)}>Compare with v{version.versionNo}</button>}</td></tr>)}</tbody></table>
          {compareFrom && compare.data && (
            <table className="sheet" data-table="compare"><thead><tr><th>Item</th><th>Action</th><th>v{compareFrom}</th><th>v{version.versionNo}</th><th>Change</th></tr></thead>
              <tbody>{compare.data.map((c) => <tr key={c.itemCode + c.action} className="border-b border-border"><td className="px-3 py-1.5">{c.itemCode}</td><td className="px-3">{c.action}</td><td className="px-3 tabular-nums">{qty.format(c.fromQty)}</td><td className="px-3 tabular-nums">{qty.format(c.toQty)}</td><td className={`px-3 tabular-nums ${c.change ? 'font-semibold' : ''}`}>{c.change > 0 ? '+' : ''}{qty.format(c.change)}</td></tr>)}</tbody></table>
          )}
        </div>
      )}

      {tab === 'Audit History' && (
        <div className="card p-0 overflow-x-auto">{history.loading ? <LoadingState /> : (
          <table className="sheet" data-table="mrp-history"><thead><tr><th>When</th><th>Who</th><th>Action</th><th>Detail</th></tr></thead>
            <tbody>{(history.data ?? []).map((h, i) => <tr key={i} className="border-b border-border"><td className="px-3 py-1.5">{new Date(h.changedAt).toLocaleString()}</td><td className="px-3">{h.changedBy}</td><td className="px-3">{h.action}</td><td className="px-3 text-xs">{h.detail}</td></tr>)}</tbody></table>)}</div>
      )}
      {!current && <Note>This is an older version, kept as it was. Only the current version can be edited or decided.</Note>}
    </div>
  );
}

function EditRequirement({ req, warehouses, busy, onSave, onCancel }: { req: MrpRequirement; warehouses: string[]; busy: boolean; onSave: (b: { proposed: number | null; warehouse: string | null; excluded: boolean; reason: string | null }) => void; onCancel: () => void }) {
  const [proposed, setProposed] = useState(String(req.proposed));
  const [warehouse, setWarehouse] = useState(req.warehouse);
  const [excluded, setExcluded] = useState(req.excluded);
  const [reason, setReason] = useState(req.excludeReason ?? '');
  const proposes = req.action === 'Manufacture' || req.action === 'Purchase' || req.action === 'Subcontract';
  const needReason = (excluded && !req.excluded) || (proposes && Number(proposed) < req.net);
  return (
    <div className="card space-y-3" data-section="edit-requirement">
      <h2 className="font-semibold text-ink-primary">Edit {req.itemCode} ({mrpWord(req.action)}, net {qty.format(req.net)})</h2>
      <div className="grid gap-3 sm:grid-cols-4">
        {proposes && <label className="text-sm">Proposed quantity<input className="ctl w-full" aria-label="Proposed quantity" type="number" min={0} step="any" value={proposed} onChange={(e) => setProposed(e.target.value)} /></label>}
        <label className="text-sm">Warehouse<select className="ctl w-full" aria-label="Requirement warehouse" value={warehouse} onChange={(e) => setWarehouse(e.target.value)}>{[req.warehouse, ...warehouses.filter((w) => w !== req.warehouse)].map((w) => <option key={w}>{w}</option>)}</select></label>
        <label className="text-sm flex items-center gap-2 pt-5"><input type="checkbox" aria-label="Exclude requirement" checked={excluded} onChange={(e) => setExcluded(e.target.checked)} />Exclude from this MRP</label>
        <label className="text-sm">Reason{needReason ? ' (required)' : ''}<input className="ctl w-full" aria-label="Edit reason" maxLength={300} value={reason} onChange={(e) => setReason(e.target.value)} /></label>
      </div>
      <div className="flex gap-2 justify-end">
        <button className="btn-secondary" onClick={onCancel}>Cancel</button>
        <button className="btn-primary" disabled={busy || (needReason && !reason.trim()) || (proposes && !(Number(proposed) >= 0))}
          onClick={() => onSave({ proposed: proposes ? Number(proposed) : null, warehouse: warehouse !== req.warehouse ? warehouse : null, excluded, reason: reason.trim() || null })}>Save requirement</button>
      </div>
    </div>
  );
}
