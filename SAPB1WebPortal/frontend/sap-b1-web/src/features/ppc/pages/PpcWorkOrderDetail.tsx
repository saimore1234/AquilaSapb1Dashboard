import { useEffect, useRef, useState } from 'react';
import { Link, useNavigate, useParams, useSearchParams } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import WorkOrderPanels, { Materials, Readiness } from '../execution/panels';
import { ManufacturingSettings, METHODS, SemiFinishedMoves } from '../execution/ManufacturingSettings';
import { TransferHistory } from './PpcMaterialTransferDoc';
import { InfoGrid, Section } from '../kit/document';
import { BomLink, DocLink, SalesOrderLink } from '../kit/links';
import { usePermissions } from '../../../permissions/usePermissions';
import { useAuth } from '../../../context/AuthContext';
import { resolveRoute } from '../../../permissions/registry';
import { errorText } from '../api';
import { day, Field, isoDay, Note, PageHeader, qty, useLoad } from '../shared';
import { masters } from '../masters/api';
import { History } from '../masters/parts';
import { execution, type Step, type WorkOrder } from '../execution/api';
import { ExecStatus, JobCardTable, ReportDialog, useUsers, word } from '../execution/parts';
import { MachinePanel } from '../execution/MachinePanel';
import { SchedulePanel } from '../execution/SchedulePanel';
import { mrp } from '../mrp/api';
import { BomComponents, Connections, CostingPlannedActual } from '../execution/WorkOrderTabs';
import { WorkOrderOverview } from '../execution/WorkOrderOverview';
import { JobCardMaterialSummary, JobCardModeGuard, MaterialModeBadge, jobCardMode } from '../execution/JobCardMaterialMode';
import { CardConsumptionDialog, FinishDialog } from '../execution/WorkOrderFinish';
import { ClosureHistoryDialog, ClosureReviewDialog, ReopenDialog } from '../execution/WorkOrderClosure';
import DistillationSheetTab from '../sheets/DistillationSheet';
import BatchSheetTab from '../sheets/BatchSheet';
import { confirmLeaveSheet } from '../sheets/unsaved';

const TABS = ['Overview', 'BOM Components', 'Operations & Routing', 'Job Cards', 'Material Transfer', 'Material Consumption', 'Production Entries', 'Quality Inspection', 'Scrap & Rework', 'Costing', 'Connections', 'Distillation Sheet', 'Batch Sheet', 'Audit History'] as const;
type Tab = (typeof TABS)[number];

const ACTIONS: Record<string, [string, string][]> = {
  Draft: [['Release', 'Released'], ['Cancel order', 'Cancelled']],
  Released: [['Hold', 'OnHold'], ['Complete', 'Completed'], ['Cancel order', 'Cancelled']],
  InProgress: [['Hold', 'OnHold'], ['Complete', 'Completed'], ['Cancel order', 'Cancelled']],
  OnHold: [['Resume', 'Released'], ['Cancel order', 'Cancelled']],
  // Completed -> Closed only through the closure review (reconciliation, approval, snapshot)
};

function NewCard({ order, onSaved }: { order: WorkOrder; onSaved: () => void }) {
  const toast = useToast();
  const users = useUsers();
  const stations = useLoad(() => masters.list('workstations', { status: 'Active', pageSize: 500 }), 'card-stations');
  const [step, setStep] = useState('');
  const [quantity, setQuantity] = useState('');
  const [station, setStation] = useState('');
  const [operatorName, setOperator] = useState('');
  const [supervisor, setSupervisor] = useState('');
  const [plannedStart, setPlannedStart] = useState('');
  const [plannedEnd, setPlannedEnd] = useState('');
  const [instructions, setInstructions] = useState('');
  const [busy, setBusy] = useState(false);

  const left = (s: Step) => order.quantity - order.jobCards.filter((c) => c.operationRowId === s.id && c.status !== 'Cancelled')
    .reduce((sum, c) => sum + (c.status === 'Completed' ? c.goodQty + c.rejectedQty : c.quantity), 0);

  function choose(id: string) {
    setStep(id);
    const s = order.operations.find((o) => String(o.id) === id);
    setQuantity(s ? String(Math.max(0, left(s))) : '');
    setStation(s ? String(s.workstationId) : '');
    setPlannedStart(isoDay(s?.plannedStart));
    setPlannedEnd(isoDay(s?.plannedEnd));
    setInstructions(s?.instructions ?? '');
  }

  async function save(release: boolean) {
    setBusy(true);
    try {
      const card = await execution.createCard({
        workOrderId: order.id, operationRowId: +step, quantity: Number(quantity), workstationId: station ? +station : null, operatorName: operatorName || null, supervisorName: supervisor || null, version: 0,
        plannedStart: plannedStart || null, plannedEnd: plannedEnd || null, instructions: instructions || null
      });
      if (release) await execution.moveCard(card.id, 'Released', card.version);
      toast.show({ variant: 'success', title: release ? `${card.number} created and released` : `${card.number} created as a draft` });
      setStep(''); setQuantity(''); setStation(''); setPlannedStart(''); setPlannedEnd(''); setInstructions('');
      onSaved();
    } catch (err) {
      toast.show({ variant: 'error', title: release ? 'Job card not created or not released' : 'Job card not created', description: errorText(err) });
      onSaved();
    } finally {
      setBusy(false);
    }
  }

  const people = (value: string, set: (v: string) => void, label: string) => (
    <Field label={label}>
      <select className="ctl" aria-label={label} value={value} onChange={(e) => set(e.target.value)}>
        <option value="">—</option>{(users.data ?? []).map((u) => <option key={u.code} value={u.code}>{u.name ?? u.code}</option>)}
      </select>
    </Field>
  );

  return (
    <form onSubmit={(e) => { e.preventDefault(); void save(false); }} className="flex flex-wrap items-end gap-3 px-4 pb-3" aria-label="New job card">
      <Field label="Operation">
        <select className="ctl" aria-label="Operation" required value={step} onChange={(e) => choose(e.target.value)}>
          <option value="">Choose…</option>{order.operations.map((o) => <option key={o.id} value={o.id}>{o.sequence} {o.operationName} ({qty.format(Math.max(0, left(o)))} left)</option>)}
        </select>
      </Field>
      <Field label="Quantity"><input className="ctl w-24" aria-label="Job card quantity" type="number" min={0} step="any" required value={quantity} onChange={(e) => setQuantity(e.target.value)} /></Field>
      <Field label="Workstation">
        <select className="ctl" aria-label="Job card workstation" value={station} onChange={(e) => setStation(e.target.value)}>
          <option value="">As in the operation</option>{(stations.data?.items ?? []).map((s) => <option key={String(s.id)} value={String(s.id)}>{String(s.code)}</option>)}
        </select>
      </Field>
      {people(operatorName, setOperator, 'Operator')}
      {people(supervisor, setSupervisor, 'Supervisor')}
      <Field label="Planned start"><input className="ctl" aria-label="Job card planned start" type="date" value={plannedStart} onChange={(e) => setPlannedStart(e.target.value)} /></Field>
      <Field label="Planned end"><input className="ctl" aria-label="Job card planned end" type="date" value={plannedEnd} onChange={(e) => setPlannedEnd(e.target.value)} /></Field>
      <div className="basis-full max-w-3xl"><Field label="Instructions"><input className="ctl w-full" aria-label="Job card instructions" maxLength={2000} value={instructions} onChange={(e) => setInstructions(e.target.value)} /></Field></div>
      <button className="btn-secondary" disabled={busy || !step}>Add job card</button>
      <button type="button" className="btn-primary" disabled={busy || !step || !operatorName} title={operatorName ? undefined : 'Choose an operator to release'} onClick={() => void save(true)}>Add and release</button>
    </form>
  );
}

export default function PpcWorkOrderDetail() {
  const id = Number(useParams().id);
  const navigate = useNavigate();
  const toast = useToast();
  const { canCreate, canEdit, canDelete, canApprove } = usePermissions();
  const { hasPermission } = useAuth();
  const mrpRoute = resolveRoute('/ppc/mrp-runs');
  const mayRequestRevision = !!mrpRoute && hasPermission(mrpRoute.module.key, mrpRoute.page?.key, 'Create');
  // stores return unused job card material under their own page (the server checks the same page)
  const storesRoute = resolveRoute('/ppc/material-transfers');
  const mayReturn = !!storesRoute && hasPermission(storesRoute.module.key, storesRoute.page?.key, 'Create');
  const loaded = useLoad(() => execution.order(id), `wo:${id}`);
  const [order, setOrder] = useState<WorkOrder | null>(null);
  const [busy, setBusy] = useState(false);
  const [reporting, setReporting] = useState<{ step: Step | null } | null>(null);
  const [params, setParams] = useSearchParams();
  const raw = params.get('tab') ?? '';
  const asked = raw === 'Material Issue & Consumption' ? 'Material Consumption' : raw === 'Documents' ? 'Connections' : raw;   // older links
  const tab: Tab = (TABS as readonly string[]).includes(asked) ? (asked as Tab) : 'Overview';
  const setTab = (t: Tab) => setParams((p) => { p.set('tab', t); return p; }, { replace: true });
  // job card transfer mode: Material Consumption (also opened by ?consume=1 links from the Finish check) and Finish, on the work order itself
  const consuming = params.get('consume') === '1';
  const setConsuming = (on: boolean) => setParams((p) => { if (on) p.set('consume', '1'); else p.delete('consume'); return p; }, { replace: true });
  const [finishing, setFinishing] = useState(false);
  const [closure, setClosure] = useState<'review' | 'history' | 'reopen' | null>(params.get('closure') === '1' ? 'review' : null);
  // a blocker link of the closure review opens a tab of this page: the dialog steps aside
  const search = params.toString();
  const seen = useRef(search);
  useEffect(() => { if (seen.current !== search) { seen.current = search; setClosure(null); } }, [search]);
  const current = order?.id === id && loaded.data && order.version >= loaded.data.version ? order : loaded.data;
  const history = useLoad(() => execution.orderHistory(id), `wo-history:${id}:${current?.version ?? 0}:${current?.reports.length ?? 0}:${current?.jobCards.length ?? 0}`);

  /** Reload quietly, without the page flashing back to a spinner. */
  const refresh = async () => {
    try { setOrder(await execution.order(id)); } catch (err) { toast.show({ variant: 'error', title: 'Could not reload', description: errorText(err) }); }
  };

  async function duplicate() {
    if (!current || !window.confirm(`Make a new draft work order copied from ${current.number}?`)) return;
    try {
      const copy = await execution.duplicateOrder(current.id);
      toast.show({ variant: 'success', title: `${copy.number} created as a draft` });
      navigate(`/ppc/work-orders/${copy.id}`);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not copied', description: errorText(err) });
    }
  }

  /** Release makes one job card per operation, in sequence, in the same transaction (the server checks the BOM, warehouses and demand first). */
  async function releaseWithCards() {
    if (!current || !window.confirm(`Release ${current.number}? One job card is made for each of its ${current.operations.length} operations, in sequence.`)) return;
    setBusy(true);
    try {
      const released = await execution.moveOrder(id, 'Released', current.version, null, true);
      setOrder(released);
      toast.show({ variant: 'success', title: `Released; ${released.jobCards.filter((c) => c.status !== 'Cancelled').length} job cards made` });
      setTab('Job Cards');
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not released', description: errorText(err) });
      await refresh();
    } finally {
      setBusy(false);
    }
  }

  /** For a planner who splits operations into several job cards by hand. */
  async function releaseWithoutCards() {
    if (!current || !window.confirm(`Release ${current.number} without job cards? Make them on the Job Cards tab afterwards.`)) return;
    setBusy(true);
    try { setOrder(await execution.moveOrder(id, 'Released', current.version, null, false)); setTab('Job Cards'); }
    catch (err) { toast.show({ variant: 'error', title: 'Not released', description: errorText(err) }); await refresh(); }
    finally { setBusy(false); }
  }

  async function move(label: string, to: string) {
    if (!current) return;
    let reason: string | null = null;
    const needsReason = to === 'Cancelled' || (to === 'Completed' && (current.remainingQty > 0 || current.operations.some((o) => o.mandatory && o.pendingQty > 0)));
    if (needsReason) {
      reason = window.prompt(to === 'Cancelled' ? 'Why is this work order cancelled?' : 'Not every unit is accounted for. Why is it closed short?');
      if (!reason?.trim()) return;
    } else if (!window.confirm(`${label} ${current.number}?`)) return;
    setBusy(true);
    try {
      setOrder(await execution.moveOrder(id, to, current.version, reason));
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not done', description: errorText(err) });
      await refresh();
    } finally {
      setBusy(false);
    }
  }

  /** Server-side and all-or-nothing: one draft card for every operation that has none; the assigned operator is suggested. */
  async function generate() {
    if (!current) return;
    setBusy(true);
    try {
      setOrder(await execution.generateCards(current.id, current.version));
    } catch (err) {
      toast.show({ variant: 'error', title: 'No job cards were created', description: errorText(err) });
      await refresh();
    } finally {
      setBusy(false);
    }
  }

  async function reverse(reportId: number) {
    const reason = window.prompt('Why is this production report wrong? It will stop counting but stays in the history.');
    if (!reason?.trim()) return;
    try {
      setOrder(await execution.reverse(id, reportId, reason));
      toast.show({ variant: 'success', title: 'Report reversed' });
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not reversed', description: errorText(err) });
    }
  }

  async function requestRevision() {
    if (!current?.mrpId) return;
    const wanted = window.prompt(`New quantity of ${current.itemCode} wanted (approved: ${current.approvedQty ?? current.quantity})`);
    if (wanted === null || !(Number(wanted) >= 0)) return;
    const reason = window.prompt('Why must the approved demand change?');
    if (!reason?.trim()) return;
    try {
      await mrp.requestRevision(current.mrpId, { workOrderId: current.id, itemCode: null, requestedQty: Number(wanted), reason: reason.trim() });
      toast.show({ variant: 'success', title: 'MRP revision requested', description: 'The planner recalculates and the MRP approver decides. Nothing changes until then.' });
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not requested', description: errorText(err) });
    }
  }

  async function remove() {
    if (!current || !window.confirm(`Delete draft ${current.number}?`)) return;
    try {
      await execution.deleteOrder(id, current.version);
      navigate('/ppc/work-orders');
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not deleted', description: errorText(err) });
    }
  }

  if (loaded.loading) return <LoadingState />;
  if (loaded.error || !current) return <div className="card"><ErrorState message={loaded.error ?? 'Work order not found.'} onRetry={loaded.reload} /></div>;

  const direct = current.executionMode === 'Direct';
  const cardRelease = current.status === 'Draft' && !direct && current.operations.length > 0 && current.jobCards.length === 0;
  const executable = current.status === 'Released' || current.status === 'InProgress';
  const progress = current.quantity ? Math.round((current.completedQty / current.quantity) * 100) : 0;
  const tile = (label: string, value: React.ReactNode, key?: string) => <div className="panel p-3"><div className="ctl-label">{label}</div><div className="text-lg font-semibold tabular-nums" data-total={key}>{value}</div></div>;

  return (
    <div className="space-y-4">
      <PageHeader title={current.number} subtitle={`${current.itemCode} — ${current.itemName ?? ''}`}>
        <ExecStatus status={current.status} />
        <MaterialModeBadge order={current} />
        <Link className="btn-secondary" to="/ppc/work-orders">Back</Link>
        {canEdit && current.status === 'Draft' && current.jobCards.length === 0 && <Link className="btn-secondary" to={`/ppc/work-orders/${current.id}/edit`}>Edit</Link>}
        {canEdit && cardRelease && <button className="btn-primary" data-action="release" disabled={busy} title={`Makes one job card for each of the ${current.operations.length} operations`} onClick={releaseWithCards}>Release</button>}
        {canEdit && cardRelease && <button className="btn-secondary" disabled={busy} onClick={releaseWithoutCards}>Release without job cards</button>}
        {jobCardMode(current) && ((executable && (canCreate || mayReturn)) || (mayReturn && (current.status === 'OnHold' || current.status === 'Completed'))) &&
          <button className="btn-primary" data-action="material-consumption" onClick={() => setConsuming(true)}>Material Consumption</button>}
        {jobCardMode(current) && executable && canEdit && <button className="btn-primary" data-action="finish" disabled={busy} onClick={() => setFinishing(true)}>Finish</button>}
        {canEdit && (ACTIONS[current.status] ?? []).filter(([, to]) => !(cardRelease && to === 'Released') && !(jobCardMode(current) && to === 'Completed')).map(([label, to]) => <button key={to} className="btn-secondary" disabled={busy} onClick={() => move(label, to)}>{label}</button>)}
        {current.status === 'Completed' && <button className="btn-primary" data-action="closure-review" onClick={() => setClosure('review')}>{canEdit ? 'Closure Review / Close' : 'Closure Review'}</button>}
        {(current.status === 'Closed' || current.status === 'Completed') && <button className="btn-secondary" data-action="closure-history" onClick={() => setClosure('history')}>Closure History</button>}
        {canEdit && current.status === 'Closed' && <button className="btn-secondary" data-action="reopen" onClick={() => setClosure('reopen')}>Reopen</button>}
        {canCreate && !jobCardMode(current) && (current.status === 'Released' || current.status === 'InProgress') && current.materials.length > 0 && <Link className="btn-primary" to={`/ppc/work-orders/${current.id}/transfer`}>Material Transfer</Link>}
        {canCreate && !current.mrpId && !current.planId && <button className="btn-secondary" onClick={duplicate}>Duplicate</button>}
        {canDelete && current.status === 'Draft' && current.jobCards.length === 0 && <button className="btn-secondary text-danger" onClick={remove}>Delete</button>}
      </PageHeader>

      {consuming && jobCardMode(current) && <CardConsumptionDialog order={current} canConsume={canCreate && executable} canReturn={mayReturn} onClose={() => setConsuming(false)} onChanged={() => void refresh()} />}
      {closure === 'review' && <ClosureReviewDialog order={current} canEdit={canEdit} canApprove={canApprove} onClose={() => setClosure(null)} onClosed={(o) => { setOrder(o); setClosure(null); }} />}
      {closure === 'history' && <ClosureHistoryDialog order={current} onClose={() => setClosure(null)} />}
      {closure === 'reopen' && <ReopenDialog order={current} onClose={() => setClosure(null)} onDone={(o) => { if (o) setOrder(o); else void refresh(); setClosure(null); }} />}
      {current.status === 'Closed' && <Note>Closed: the reconciliation is frozen (Closure History). Consumption, transfers, job card work, production entries and receipt changes are refused until the work order is reopened.</Note>}
      {finishing && <FinishDialog order={current} canApprove={canApprove} onClose={() => setFinishing(false)} onFinished={(o) => { setOrder(o); setFinishing(false); }} />}

      <Note>{direct ? 'Direct execution: production is reported against this work order. It has no job cards.' : 'Job card execution: production is reported only on job cards.'} Nothing is written to SAP.</Note>

      {current.mrpId && (
        <div className="rounded-lg border border-brand-600/40 bg-brand-50/40 dark:bg-brand-900/20 px-3 py-2 text-sm flex flex-wrap items-center justify-between gap-2" data-section="mrp-link">
          <span>From approved MRP <Link className="font-medium text-brand-600 hover:underline" to={`/ppc/mrp-runs/${current.mrpId}`}>{current.mrpNumber} v{current.mrpVersionNo}</Link>
            {current.salesOrderNum && <> · sales order <b>SO {current.salesOrderNum}</b> ({current.customerCode})</>} · approved quantity <b data-approved>{qty.format(current.approvedQty ?? current.quantity)}</b>.
            <span className="text-ink-tertiary"> The quantity is approved demand: PPC changes it only through an MRP revision.</span></span>
          {mayRequestRevision && current.status !== 'Cancelled' && <button className="btn-secondary" onClick={requestRevision}>Request MRP revision</button>}
        </div>
      )}

      {current.partiallyCompleted && <Note>Partially completed: {qty.format(current.completedQty)} of {qty.format(current.quantity)} good units reported.</Note>}
      <div className="grid gap-3 grid-cols-2 md:grid-cols-5">
        {tile('Planned', qty.format(current.quantity), 'planned')}
        {tile('Completed good', qty.format(current.completedQty), 'completed')}
        {tile('Rejected', qty.format(current.rejectedQty), 'rejected')}
        {tile('Remaining', qty.format(current.remainingQty), 'remaining')}
        {tile('Progress', `${progress}%`)}
      </div>
      <Section title="Work order information">
        <InfoGrid cols={4} items={[
          { label: 'Production item', value: <>{current.itemCode}<div className="text-xs text-ink-tertiary">{current.itemName}</div></> },
          { label: 'Quantity to manufacture', value: qty.format(current.quantity) },
          { label: 'BOM', value: <BomLink source={current.bomSource} code={current.bomRef ?? current.bomCode} version={current.bomVersion} /> },
          { label: 'Routing', value: current.routingCode ? <Link className="text-brand-600 hover:underline" to={`/ppc/routings/${current.routingId}`}>{current.routingCode} v{current.routingVersion}</Link> : 'None' },
          { label: 'Sales order', value: current.salesOrderNum ? <SalesOrderLink docNum={current.salesOrderNum} /> : null, hideEmpty: true },
          { label: 'Customer', value: current.customerCode, hideEmpty: true },
          { label: 'MRP', value: current.mrpId ? <DocLink value={current.mrpNumber} to={`/ppc/mrp-runs/${current.mrpId}`} /> : null, hideEmpty: true },
          { label: 'Production plan', value: current.planId ? <DocLink value={current.planNumber} to={`/ppc/plans/${current.planId}`} /> : 'None' },
          { label: 'Manufacturing method', value: METHODS[(current.manufacturingMethod ?? (direct ? 'A' : 'B')) as 'A' | 'B' | 'C'].title },
          { label: 'Planned start', value: day(current.plannedStart) },
          { label: 'Planned end', value: day(current.plannedEnd) },
          { label: 'Expected delivery', value: day(current.dueDate) },
          { label: 'Actual start', value: current.startedAt ? day(current.startedAt) : null, hideEmpty: true },
          { label: 'Actual end', value: current.completedAt ? day(current.completedAt) : null, hideEmpty: true },
          { label: 'Source warehouse', value: current.sourceWarehouse ?? 'As in BOM' },
          { label: 'WIP warehouse', value: current.wipWarehouse ?? '—' },
          { label: 'Target warehouse', value: current.warehouse },
          { label: 'Scrap warehouse', value: current.scrapWarehouse ?? '—' },
          { label: 'Priority', value: current.priority ?? 'Normal' },
          { label: 'Planner', value: current.planner ?? '—' },
          { label: 'Created', value: `${day(current.createdAt)} by ${current.createdBy}` },
          { label: 'Remarks', value: current.remarks, hideEmpty: true }
        ]} />
      </Section>

      <div role="tablist" aria-label="Work order tabs" className="panel p-1 flex flex-wrap gap-1" data-tabs="work-order">
        {TABS.map((t) => <button key={t} role="tab" aria-selected={tab === t} type="button" onClick={() => { if (t !== tab && !confirmLeaveSheet()) return; setTab(t); }} className={`rounded-lg px-3 py-1.5 text-sm ${tab === t ? 'bg-brand-600 text-white' : 'text-ink-primary hover:bg-surface-tertiary'}`}>{t}</button>)}
      </div>

      {tab === 'Overview' && <WorkOrderOverview order={current} onOpen={setTab} />}
      {tab === 'Distillation Sheet' && <DistillationSheetTab key={current.id} order={current} />}
      {tab === 'Batch Sheet' && <BatchSheetTab key={current.id} order={current} />}
      {tab === 'Overview' && <Readiness order={current} />}
      {tab === 'Overview' && <ManufacturingSettings order={current} canEdit={canEdit} onSaved={setOrder} />}
      {tab === 'BOM Components' && <div className="card"><BomComponents order={current} canEdit={canEdit} canApprove={canApprove} onChanged={setOrder} /></div>}

      {tab === 'Operations & Routing' && current.operations.length > 0 && (
        <div className="card p-0 overflow-hidden">
          <h2 className="font-semibold text-ink-primary px-4 py-3">Operations <span className="text-xs font-normal text-ink-tertiary">(as the routing was when the work order was made)</span></h2>
          <div className="overflow-x-auto">
            <table className="sheet">
              <thead><tr><th>Seq</th><th>Operation</th><th>Workstation</th><th>Planned dates</th><th>Planned min</th><th>Available</th><th>Good</th><th>Rejected</th><th>Waiting</th><th>QC</th>{direct && <th />}</tr></thead>
              <tbody>
                {current.operations.map((o) => (
                  <tr key={o.id} className="border-b border-border" data-step={o.sequence}>
                    <td className="px-3 py-1.5">{o.sequence}</td><td className="px-3">{o.operationName}{o.mandatory ? '' : ' (optional)'}<div className="text-xs text-ink-tertiary">{o.instructions}</div></td><td className="px-3">{o.workstationName}</td><td className="px-3 whitespace-nowrap">{day(o.plannedStart)} – {day(o.plannedEnd)}</td>
                    <td className="px-3 tabular-nums">{qty.format(o.plannedMinutes)}</td><td className="px-3 tabular-nums">{qty.format(o.availableQty)}</td><td className="px-3 tabular-nums">{qty.format(o.goodQty)}</td>
                    <td className="px-3 tabular-nums">{qty.format(o.rejectedQty)}</td><td className="px-3 tabular-nums">{qty.format(o.pendingQty)}</td><td className="px-3">{o.qualityCheck ? 'Required' : '—'}</td>
                    {direct && <td className="px-3">{canCreate && executable && o.pendingQty > 0 && <button className="btn-ghost !py-1" onClick={() => setReporting({ step: o })}>Report</button>}</td>}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      )}

      {tab === 'Operations & Routing' && current.operations.length === 0 && <Note>This work order has no operations: it is reported as a whole (direct).</Note>}
      {tab === 'Operations & Routing' && current.fgPerOperation && <SemiFinishedMoves order={current} />}
      {tab === 'Operations & Routing' && <SchedulePanel order={current} canEdit={canEdit} onChanged={refresh} />}
      {tab === 'Operations & Routing' && <MachinePanel order={current} canEdit={canEdit} onChanged={refresh} />}

      {tab === 'Production Entries' && direct && current.operations.length === 0 && canCreate && executable && current.remainingQty > 0 && (
        <button className="btn-primary" onClick={() => setReporting({ step: null })}>Report production</button>
      )}

      {tab === 'Job Cards' && direct && <Note>Direct execution: production is reported on the work order (Operations & Routing, Production Entries). There are no job cards.</Note>}
      {tab === 'Job Cards' && !direct && <Readiness order={current} />}
      {tab === 'Job Cards' && !direct && (
        <div className="card p-0 overflow-hidden">
          <div className="flex flex-wrap items-center justify-between gap-2 px-4 py-3">
            <h2 className="font-semibold text-ink-primary">Job cards</h2>
            {canCreate && current.status !== 'Completed' && current.status !== 'Cancelled' && current.status !== 'Closed' && current.operations.some((o) => !current.jobCards.some((c) => c.operationRowId === o.id && c.status !== 'Cancelled'))
              && <button className="btn-secondary" disabled={busy} onClick={generate}>Generate job cards for all operations</button>}
          </div>
          {canCreate && current.status !== 'Completed' && current.status !== 'Cancelled' && current.status !== 'Closed' && <NewCard order={current} onSaved={refresh} />}
          {current.jobCards.length ? <JobCardTable cards={current.jobCards} canEdit={canEdit} canCreate={canCreate} onChanged={refresh} /> : <p className="px-4 pb-4 text-sm text-ink-tertiary">No job cards yet.</p>}
        </div>
      )}

      {tab === 'Production Entries' && current.reports.length === 0 && <Note>No production has been reported yet.{direct ? '' : ' Production is reported on the job cards.'}</Note>}
      {tab === 'Production Entries' && current.reports.length > 0 && (
        <div className="card p-0 overflow-hidden">
          <h2 className="font-semibold text-ink-primary px-4 py-3">Production reports</h2>
          <div className="overflow-x-auto">
            <table className="sheet">
              <thead><tr><th>Date</th><th>Step</th><th>Job card</th><th>Good</th><th>Rejected</th><th>Operator</th><th>Remarks</th><th>Entered by</th><th>Correction</th></tr></thead>
              <tbody>{current.reports.map((r) => (
                <tr key={r.id} data-report={r.id} className={`border-b border-border ${r.reversedAt ? 'line-through text-ink-tertiary' : ''}`}>
                  <td className="px-3 py-1.5">{day(r.productionDate)}</td><td className="px-3">{current.operations.find((o) => o.id === r.operationRowId)?.operationName ?? '—'}</td>
                  <td className="px-3">{current.jobCards.find((c) => c.id === r.jobCardId)?.number ?? '—'}</td><td className="px-3 tabular-nums">{qty.format(r.goodQty)}</td><td className="px-3 tabular-nums">{qty.format(r.rejectedQty)}</td>
                  <td className="px-3">{r.operatorName}</td><td className="px-3">{r.remarks ?? '—'}</td><td className="px-3">{r.reportedBy}</td>
                  <td className="px-3">{r.reversedAt ? `Reversed by ${r.reversedBy}: ${r.reversalReason}` : canApprove && current.status !== 'Completed' && current.status !== 'Cancelled' && current.status !== 'Closed'
                    ? <button className="btn-ghost !py-1 text-danger" onClick={() => reverse(r.id)}>Reverse</button> : '—'}</td>
                </tr>
              ))}</tbody>
            </table>
          </div>
        </div>
      )}

      {tab === 'Production Entries' && <WorkOrderPanels order={current} only="Finished goods" perms={{ canCreate, canEdit, canApprove }} onChanged={() => void refresh()} />}
      {tab === 'Material Transfer' && current.skipTransfer && <Note>Material transfer is skipped for this work order: components are issued straight from the source warehouse (Material Consumption tab).</Note>}
      {tab === 'Material Transfer' && jobCardMode(current) && <JobCardModeGuard order={current} />}
      {(tab === 'Material Transfer' || tab === 'Material Consumption' || tab === 'Job Cards') && jobCardMode(current) && <div className="card"><h2 className="ctl-label">Job card material</h2><JobCardMaterialSummary order={current} /></div>}
      {tab === 'Material Transfer' && !current.skipTransfer && current.transferAgainst !== 'JobCard' && (current.status === 'Released' || current.status === 'InProgress') && canCreate && (
        <div className="panel p-3 flex flex-wrap items-center justify-between gap-2 text-sm" data-section="transfer-actions">
          <span>Move components from the source warehouse to WIP ({current.wipWarehouse ?? 'not set'}) in one document, with a summary first. A transfer is not an issue: material in WIP is still unused.</span>
          <span className="flex gap-2"><Link className="btn-primary" to={`/ppc/work-orders/${current.id}/transfer`}>Transfer All</Link><Link className="btn-secondary" to={`/ppc/work-orders/${current.id}/transfer`}>Partial Transfer</Link></span>
        </div>
      )}
      {tab === 'Material Transfer' && <div className="card"><TransferHistory workOrderId={current.id} onChanged={() => void refresh()} /></div>}
      {tab === 'Material Consumption' && jobCardMode(current) && <JobCardModeGuard order={current} />}
      {tab === 'Material Consumption' && !jobCardMode(current) && <Note>Issue moves material from WIP to production; consumption records what production used and can never exceed what was issued.{current.backflush && current.backflush !== 'Manual' ? ` Backflush (${current.backflush}) consumes automatically on the final production report.` : ''}</Note>}
      {tab === 'Material Consumption' && <div className="card"><Materials order={current} live={!jobCardMode(current) && current.status !== 'Draft' && current.status !== 'Cancelled'} perms={{ canCreate, canEdit, canApprove }} onChanged={() => void refresh()} initialType="Issue" /></div>}
      {tab === 'Quality Inspection' && <WorkOrderPanels order={current} only="Quality" perms={{ canCreate, canEdit, canApprove }} onChanged={() => void refresh()} />}
      {tab === 'Scrap & Rework' && <WorkOrderPanels order={current} only="Scrap & rework" perms={{ canCreate, canEdit, canApprove }} onChanged={() => void refresh()} />}
      {tab === 'Costing' && <div className="card"><CostingPlannedActual order={current} /></div>}
      {tab === 'Connections' && <div className="card"><Connections order={current} /></div>}
      {tab === 'Audit History' && <div className="card"><h2 className="ctl-label">History ({word(current.executionMode)})</h2>{history.error ? <p className="text-danger text-sm">{history.error}</p> : <History entries={history.data ?? []} />}</div>}

      {reporting && (
        <ReportDialog title={reporting.step ? `Report ${reporting.step.sequence} ${reporting.step.operationName}` : `Report ${current.number}`}
          available={reporting.step ? reporting.step.pendingQty : current.remainingQty} operator={null} onClose={() => { setReporting(null); void refresh(); }}
          submit={(body) => execution.reportOrder(id, { ...body, operationRowId: reporting.step?.id ?? null })} />
      )}
    </div>
  );
}
