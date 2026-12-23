import { useEffect, useState } from 'react';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useAuth } from '../../../context/AuthContext';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { day, Field, Note, PageHeader, qty, useLoad } from '../shared';
import { stampUtc } from '../../../utils/appTime';
import { execution, type SequenceStep } from '../execution/api';
import { ConnectionList } from '../execution/WorkOrderTabs';
import { Breadcrumbs, CostSummary, type CostRow } from '../kit/document';
import { SalesOrderLink, BomLink } from '../kit/links';
import { ACTIONS, EditCard, ExecStatus, ReportDialog } from '../execution/parts';
import { jobCards, type MaterialRequest } from '../execution/jobCardApi';
import {
  CompleteDialog, MaterialHistory, PauseDialog, ProductionHistory, RequestDialog, RequestsPanel, RequirementsPanel, TransferDialog, TransfersPanel
} from '../execution/JobCardMaterials';
import { CardMaterialPanel, jobCardMode } from '../execution/JobCardMaterialMode';

const TABS = ['Overview', 'Material Balance', 'Material Requirements', 'Material Requests', 'Material Transfers', 'Material History', 'Time Logs', 'Operation Details', 'Costing', 'Production History', 'Connections', 'Audit Trail'] as const;
type Tab = (typeof TABS)[number];

const clock = (ms: number) => {
  const t = Math.max(0, Math.floor(ms / 1000));
  return [Math.floor(t / 3600), Math.floor((t % 3600) / 60), t % 60].map((n) => String(n).padStart(2, '0')).join(':');
};
const at = (v: string) => new Date(v).getTime();
const stamp = (v: string | null | undefined) => (v ? new Date(v).toLocaleString() : '—');   // scheduled times are plant times already
const stampSys = (v: string | null | undefined) => (v ? stampUtc(v) : '—');   // started / completed / time logs are system (UTC) timestamps
const same = (a: string | null | undefined, b: string | null | undefined) => !!a && !!b && a.toLowerCase() === b.toLowerCase();

/** One neighbouring operation in the sequence panel: its state and its job cards (each opens). */
function StepBox({ label, step, side }: { label: string; step: SequenceStep | null; side: 'previous' | 'next' }) {
  return (
    <div className="panel p-3 text-sm" data-step={side}>
      <div className="ctl-label">{label}</div>
      {!step ? <div className="text-ink-tertiary">{side === 'previous' ? 'None — this is the first operation.' : 'None — this is the last operation.'}</div> : (
        <>
          <div className="font-medium">{step.sequence} {step.operationName}{!step.mandatory && <span className="text-ink-tertiary"> (optional)</span>}</div>
          <div className="text-xs text-ink-tertiary">{step.workstationName ?? '—'} · <span data-step-state>{step.state}</span> · {qty.format(step.goodQty)} good{step.rejectedQty > 0 ? `, ${qty.format(step.rejectedQty)} rejected` : ''}</div>
          <div className="flex flex-wrap gap-2 mt-1">{step.cards.map((k) => <Link key={k.id} className="text-brand-600 hover:underline text-xs" to={`/ppc/job-cards/${k.id}`}>{k.number} <span className="text-ink-tertiary">{k.status}</span></Link>)}</div>
        </>
      )}
    </div>
  );
}

/**
 * One job card as the place where its whole execution happens: material requested, approved and transferred from here, start, pause (with a reason),
 * resume and completion through the completion form, with its time logs, production and audit trail.
 */
export default function PpcJobCardDetail() {
  const id = Number(useParams().id);
  const toast = useToast();
  const { user, hasPermission } = useAuth();
  const { canEdit, canCreate, can, moduleKey } = usePermissions();
  const operate = can('Operate');
  const [params, setParams] = useSearchParams();
  const tab = (TABS as readonly string[]).includes(params.get('tab') ?? '') ? (params.get('tab') as Tab) : 'Overview';
  const setTab = (t: Tab) => setParams((p) => { p.set('tab', t); return p; }, { replace: true });
  const [tick, setTick] = useState(0);
  const card = useLoad(() => execution.card(id), `card:${id}:${tick}`);
  const v = `${card.data?.version}:${tick}`;
  const logs = useLoad(() => execution.timeLogs(id), `card-logs:${id}:${v}`);
  const order = useLoad(() => (card.data ? execution.order(card.data.workOrderId) : Promise.resolve(null)), `card-order:${card.data?.workOrderId}:${v}`);
  const needs = useLoad(() => jobCards.requirements(id), `card-needs:${id}:${v}`);
  const requests = useLoad(() => jobCards.requests(id), `card-requests:${id}:${v}`);
  const transfers = useLoad(() => jobCards.transfers(id), `card-transfers:${id}:${v}`);
  const history = useLoad(() => execution.cardHistory(id), `card-hist:${id}:${v}`);
  const balance = useLoad(() => jobCards.balance(id), `card-balance-head:${id}:${v}`);
  const seq = useLoad(() => execution.cardSequence(id), `card-seq:${id}:${v}`);
  const [busy, setBusy] = useState(false);
  const [dialog, setDialog] = useState<null | 'report' | 'edit' | 'request' | 'pause' | 'complete' | { transfer: MaterialRequest | null }>(null);
  const [now, setNow] = useState(Date.now());
  useEffect(() => { const t = window.setInterval(() => setNow(Date.now()), 1000); return () => window.clearInterval(t); }, []);
  const refresh = () => setTick((t) => t + 1);

  if (card.loading && !card.data) return <LoadingState />;
  if (card.error || !card.data) return <div className="card"><ErrorState message={card.error ?? 'Job card not found.'} onRetry={card.reload} /></div>;
  const c = card.data;
  const own = same(c.operatorName, user?.username) || same(c.supervisorName, user?.username);
  const may = canEdit || (operate && own);
  const canRequest = (canCreate || (operate && own)) && c.status !== 'Completed' && c.status !== 'Cancelled';
  const mod = moduleKey ?? 'ppc';
  const canApprove = hasPermission(mod, 'material-requests', 'Approve');
  const mayTransfer = hasPermission(mod, 'material-transfers', 'Create');
  const canTransfer = mayTransfer && (c.status === 'Released' || c.status === 'InProgress' || c.status === 'Paused');
  const steps = order.data?.operations ?? [];
  const step = steps.find((o) => o.id === c.operationRowId);
  // the server's own start rules (sequence, hand-over, work order state): the button and the server never disagree
  const waiting = c.status === 'Released' && seq.data && !seq.data.canStart ? seq.data.startBlockedBy ?? '' : (seq.data?.waitingFor ?? '');
  const all = logs.data ?? [];
  const worked = all.filter((l) => l.kind === 'Work').reduce((a, l) => a + ((l.endedAt ? at(l.endedAt) : now) - at(l.startedAt)), 0);
  const down = all.filter((l) => l.kind !== 'Work');
  const actions = (ACTIONS[c.status] ?? []).filter(([, to]) => to !== 'Cancelled');
  const needsOperator = c.status === 'Draft' && !c.operatorName;
  const openRequests = (requests.data ?? []).filter((r) => r.status === 'PendingApproval').length;
  const short = (needs.data?.lines ?? []).filter((l) => l.stocked && l.transferred < l.required);
  const counts: Partial<Record<Tab, number>> = { 'Material Requests': requests.data?.length, 'Material Transfers': transfers.data?.length, 'Time Logs': all.length };

  async function move(to: string) {
    if (to === 'Paused') { setDialog('pause'); return; }
    if (to === 'Completed') { setDialog('complete'); return; }
    setBusy(true);
    try { await execution.moveCard(c.id, to, c.version, null); refresh(); }
    catch (err) { toast.show({ variant: 'error', title: 'Not done', description: errorText(err) }); }
    finally { setBusy(false); }
  }
  const closed = (saved: boolean) => { setDialog(null); if (saved) refresh(); };

  return (
    <div className="space-y-4" data-page="job-card">
      <Breadcrumbs trail={[{ label: 'Job Cards', to: '/ppc/job-cards' }, { label: c.workOrderNumber, to: `/ppc/work-orders/${c.workOrderId}` }, { label: c.number }]} />
      <PageHeader title={c.number} subtitle={<span className="inline-flex flex-wrap items-center gap-2"><ExecStatus status={c.status} /><span>Step {c.sequence} {c.operationName}</span><span>· {c.itemCode}</span><span>· {c.workstationName}</span></span>}>
        <span className="rounded-lg border border-border px-3 py-1.5 font-mono text-lg tabular-nums" data-timer title="Time worked">{clock(worked)}</span>
        {canEdit && (c.status === 'Draft' || c.status === 'Released') && <button className="btn-secondary !px-4 !py-2.5" onClick={() => setDialog('edit')}>{needsOperator ? 'Assign operator' : 'Edit'}</button>}
        {canRequest && <button className="btn-secondary !px-4 !py-2.5" disabled={!needs.data} onClick={() => setDialog('request')}>Request material</button>}
        {may && actions.map(([label, to]) => (
          <button key={to} className={`${to === 'Completed' || to === 'Paused' ? 'btn-secondary' : 'btn-primary'} !px-5 !py-2.5 text-base`} disabled={busy || (to === 'InProgress' && !!waiting) || (to === 'Released' && needsOperator)} title={to === 'InProgress' ? waiting || undefined : to === 'Released' && needsOperator ? 'Assign an operator first.' : undefined} onClick={() => move(to)}>{label}</button>
        ))}
        {(canCreate || (operate && own)) && c.status === 'InProgress' && c.remainingQty > 0 && <button className="btn-primary !px-5 !py-2.5 text-base" onClick={() => setDialog('report')}>Report production</button>}
      </PageHeader>

      {needsOperator && <Note tone="warning">Assign an operator before releasing this job card.</Note>}
      {jobCardMode(order.data) && (c.status === 'Released' || c.status === 'Draft') && balance.data && !balance.data.ready && (
        <div data-section="card-not-ready" className="rounded-lg px-3 py-2 text-sm bg-warning-bg text-warning">Material is Job Card-based: this card starts only when all its components are transferred to it. {balance.data.blockers.join(' ')} <button type="button" className="underline" onClick={() => setTab('Material Balance')}>Material balance</button></div>
      )}
      {waiting && <div data-section="blocked" className="rounded-lg px-3 py-2 text-sm bg-warning-bg text-warning">{waiting}</div>}
      {c.status === 'Paused' && down.length > 0 && <Note tone="warning">Paused: {down[down.length - 1].reason ?? 'no reason given'}.</Note>}
      {openRequests > 0 && <Note>{openRequests} material request{openRequests > 1 ? 's are' : ' is'} waiting for stores' approval.</Note>}

      <div className="grid gap-3 grid-cols-2 lg:grid-cols-5" data-section="quantities">
        {([['To make', c.quantity], ['Completed', c.goodQty], ['Rejected', c.rejectedQty], ['Pending', c.remainingQty]] as const).map(([k, val]) => (
          <div key={k} className="panel p-3"><div className="text-xs text-ink-tertiary">{k}</div><div className="text-2xl font-semibold tabular-nums" data-qty={k}>{qty.format(val)}</div></div>
        ))}
        <div className="panel p-3"><div className="text-xs text-ink-tertiary">Material</div>
          <div className="text-sm font-semibold" data-material-state>{!needs.data ? '…' : needs.data.lines.every((l) => !l.stocked) ? 'None needed' : short.length === 0 ? 'All transferred' : `${short.length} component${short.length > 1 ? 's' : ''} short`}</div></div>
      </div>

      {seq.data && (
        <div className="grid gap-3 sm:grid-cols-3" data-section="sequence">
          <StepBox label="Previous operation" step={seq.data.previous} side="previous" />
          <div className="panel p-3 text-sm border-brand-600/50" data-step="this">
            <div className="ctl-label">This operation</div>
            <div className="font-medium">{c.sequence} {c.operationName}</div>
            <div className="text-xs text-ink-tertiary">{c.workstationName ?? '—'}{seq.data.allowOverlap ? ' · may overlap the previous operation' : ''}</div>
            <div className={`text-xs mt-1 ${seq.data.canStart ? 'text-success' : 'text-ink-secondary'}`} data-eligibility>{seq.data.canStart ? 'Ready to start' : seq.data.startBlockedBy}</div>
          </div>
          <StepBox label="Next operation" step={seq.data.next} side="next" />
        </div>
      )}

      <div role="tablist" aria-label="Job card sections" className="panel p-1 flex flex-wrap gap-1">
        {TABS.map((t) => <button key={t} role="tab" aria-selected={tab === t} type="button" onClick={() => setTab(t)} className={`rounded-lg px-3 py-1.5 text-sm ${tab === t ? 'bg-brand-600 text-white' : 'text-ink-primary hover:bg-surface-tertiary'}`}>{t}{counts[t] ? <span className="ml-1 opacity-70">({counts[t]})</span> : null}</button>)}
      </div>

      {tab === 'Overview' && (
        <div className="space-y-3">
          <div className="card grid gap-3 sm:grid-cols-2 lg:grid-cols-4 text-sm" data-panel="overview">
            <Field label="Work order"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${c.workOrderId}`}>{c.workOrderNumber}</Link></Field>
            <Field label="Sales order"><span>{order.data?.salesOrderNum ? <SalesOrderLink docNum={order.data.salesOrderNum} /> : '—'}</span></Field>
            <Field label="Production item"><span>{c.itemCode}{order.data?.itemName ? ` — ${order.data.itemName}` : ''}</span></Field>
            <Field label="BOM"><span>{order.data?.bomRef ? <BomLink source={order.data.bomSource} code={order.data.bomRef} version={order.data.bomVersion} /> : '—'}</span></Field>
            <Field label="Operation"><span>{c.sequence} {c.operationName}</span></Field>
            <Field label="Transfer material against"><span>{order.data?.skipTransfer ? 'Skipped (issued from stock)' : order.data?.transferAgainst === 'JobCard' ? 'Job card' : 'Work order'}</span></Field>
            <Field label="Completed / pending"><span>{qty.format(c.goodQty)} / {qty.format(c.remainingQty)}</span></Field>
            <Field label="Rejected"><span>{qty.format(c.rejectedQty)}</span></Field>
            <Field label="Quantity to manufacture"><span>{qty.format(c.quantity)}</span></Field>
            <Field label="Work order quantity"><span data-field="wo-quantity">{c.workOrderQuantity != null ? qty.format(c.workOrderQuantity) : '—'}</span></Field>
            <Field label="Planned duration"><span data-field="planned-duration">{c.plannedMinutes != null ? `${qty.format(c.plannedMinutes)} min` : '—'}</span></Field>
            <Field label="Quality inspection"><span data-field="qc">{!seq.data ? '…' : seq.data.qualityRequired ? `Required — ${seq.data.qualityStatus}` : 'Not required'}</span></Field>
            <Field label="Material"><span data-field="material-mode">{seq.data?.materialMode ?? '…'}</span></Field>
            <Field label="Operator"><span>{c.operatorName ?? '—'}</span></Field>
            <Field label="Supervisor"><span>{c.supervisorName ?? '—'}</span></Field>
            <Field label="Workstation"><span>{c.workstationName ?? '—'}</span></Field>
            <Field label="Planned start"><span>{stamp(c.plannedStart)}</span></Field>
            <Field label="Planned end"><span>{stamp(c.plannedEnd)}</span></Field>
            <Field label="Started"><span>{stampSys(c.startedAt)}</span></Field>
            <Field label="Completed"><span>{stampSys(c.completedAt)}</span></Field>
            <Field label="Expected time"><span>{step ? `${qty.format(step.plannedMinutes)} min` : '—'}</span></Field>
            <Field label="Actual time"><span data-field="actual">{clock(worked)}</span></Field>
            <Field label="Downtime"><span>{qty.format(c.downtimeMinutes ?? 0)} min</span></Field>
            <Field label="WIP warehouse"><span>{order.data?.wipWarehouse ?? '—'}</span></Field>
          </div>
          <div className="card text-sm space-y-1"><h2 className="font-semibold text-ink-primary">Instructions</h2><p className="whitespace-pre-wrap">{c.instructions || step?.instructions || 'No instructions.'}</p></div>
        </div>
      )}

      {tab === 'Material Requirements' && (needs.error ? <ErrorState message={needs.error} onRetry={needs.reload} /> : !needs.data ? <LoadingState /> :
        <RequirementsPanel needs={needs.data} canRequest={canRequest} canTransfer={canTransfer} onRequest={() => setDialog('request')} onTransfer={() => setDialog({ transfer: null })} />)}

      {tab === 'Material Requests' && (requests.error ? <ErrorState message={requests.error} onRetry={requests.reload} /> : !requests.data ? <LoadingState /> :
        <RequestsPanel card={c} requests={requests.data} canRequest={canRequest} canApprove={canApprove} canTransfer={canTransfer && !!needs.data} onTransfer={(r) => setDialog({ transfer: r })} onChanged={refresh} />)}

      {tab === 'Material Transfers' && (transfers.error ? <ErrorState message={transfers.error} onRetry={transfers.reload} /> : !transfers.data ? <LoadingState /> :
        <div className="space-y-3">
          {canTransfer && needs.data && <button className="btn-secondary" onClick={() => setDialog({ transfer: null })}>New transfer</button>}
          <TransfersPanel card={c} transfers={transfers.data} canTransfer={mayTransfer} onChanged={refresh} />
        </div>)}

      {tab === 'Material Balance' && <div className="card"><CardMaterialPanel cardId={c.id} version={v} canConsume={canCreate || (operate && own)} canReturn={mayTransfer} onChanged={refresh} /></div>}
      {tab === 'Material History' && <MaterialHistory cardId={c.id} version={c.version + tick} />}

      {tab === 'Time Logs' && (
        <div className="card p-0 overflow-x-auto">
          <table className="sheet" data-table="time-logs">
            <thead><tr><th>Type</th><th>From</th><th>To</th><th>Minutes</th><th>Operator</th><th>Reason</th></tr></thead>
            <tbody>
              {all.map((l) => (
                <tr key={l.id} className="border-b border-border" data-log={l.kind}>
                  <td className="px-3 py-1.5">{l.kind}</td><td className="px-3">{stampSys(l.startedAt)}</td><td className="px-3">{l.endedAt ? stampSys(l.endedAt) : 'running'}</td>
                  <td className="px-3 tabular-nums">{qty.format(((l.endedAt ? at(l.endedAt) : now) - at(l.startedAt)) / 60000)}</td><td className="px-3">{l.operatorName ?? '—'}</td><td className="px-3">{l.reason ?? '—'}</td>
                </tr>
              ))}
              {all.length === 0 && <tr><td colSpan={6} className="px-3 py-6 text-center text-sm text-ink-tertiary">No time recorded yet. Start the job to begin.</td></tr>}
            </tbody>
          </table>
        </div>
      )}

      {tab === 'Operation Details' && (
        <div className="card grid gap-3 sm:grid-cols-2 lg:grid-cols-4 text-sm" data-panel="operation">
          <Field label="Operation"><span>{c.sequence} {c.operationName}</span></Field>
          <Field label="Workstation"><span>{c.workstationName ?? '—'}</span></Field>
          <Field label="Quality inspection"><span>{step?.qualityCheck ? 'Required before completion' : 'Not required'}</span></Field>
          <Field label="Mandatory step"><span>{step ? (step.mandatory ? 'Yes' : 'No') : '—'}</span></Field>
          <Field label="Setup / run per batch"><span>{step ? `${qty.format(step.setupMinutes ?? 0)} / ${qty.format(step.runMinutes ?? 0)} min` : '—'}</span></Field>
          <Field label="Batch size"><span>{step?.batchSize ? qty.format(step.batchSize) : '—'}</span></Field>
          <Field label="Hour rate"><span>{step?.hourRate ? qty.format(step.hourRate) : '—'}</span></Field>
          <Field label="Units handed over by the step before"><span>{step ? qty.format(step.availableQty) : '—'}</span></Field>
          <Field label="Step completed / rejected"><span>{step ? `${qty.format(step.goodQty)} / ${qty.format(step.rejectedQty)}` : '—'}</span></Field>
          <Field label="Step pending"><span>{step ? qty.format(step.pendingQty) : '—'}</span></Field>
        </div>
      )}

      {tab === 'Costing' && (() => {
        const o = order.data;
        const share = o && o.quantity > 0 ? c.quantity / o.quantity : 0;
        const rateOf = (code: string) => o?.materials.find((m) => m.itemCode === code)?.rate ?? 0;
        const warnings: string[] = [];
        const rows: CostRow[] = (needs.data?.lines ?? []).filter((l) => l.stocked).map((l) => {
          const rate = rateOf(l.itemCode);
          if (!(rate > 0)) warnings.push(`No rate for ${l.itemCode}: its material cost is not shown.`);
          return { label: `Material ${l.itemCode}`, note: `${qty.format(l.required)} required · ${qty.format(l.transferred)} transferred${rate > 0 ? ` · rate ${qty.format(rate)}` : ''}`, planned: rate > 0 ? l.required * rate : null, actual: rate > 0 ? l.transferred * rate : null };
        });
        const hourRate = step?.hourRate ?? 0;
        if (!(hourRate > 0)) warnings.push(`No hour rate on workstation ${c.workstationName ?? ''}: operating cost is not shown.`);
        const plannedMin = step ? step.plannedMinutes * share : null;
        rows.push({ label: 'Operating cost', note: `${plannedMin == null ? '—' : qty.format(plannedMin)} min planned · ${qty.format(worked / 60000)} min worked${hourRate > 0 ? ` · ${qty.format(hourRate)}/hour` : ''}`,
          planned: hourRate > 0 && plannedMin != null ? (plannedMin / 60) * hourRate : null, actual: hourRate > 0 ? (worked / 3600000) * hourRate : null });
        const sum = (k: 'planned' | 'actual') => (rows.every((r) => r[k] == null) ? null : rows.reduce((s, r) => s + (r[k] ?? 0), 0));
        const total = { label: 'Total', planned: sum('planned'), actual: sum('actual') };
        const perUnit = { label: 'Per good unit', planned: total.planned != null && c.quantity > 0 ? total.planned / c.quantity : null, actual: total.actual != null && c.goodQty > 0 ? total.actual / c.goodQty : null };
        return <div data-panel="card-costing"><CostSummary title="Job card cost" rows={rows} total={total} perUnit={perUnit} warnings={warnings} /></div>;
      })()}

      {tab === 'Production History' && <ProductionHistory cardId={c.id} version={c.version + tick} />}

      {tab === 'Connections' && <div className="card"><ConnectionList load={() => execution.cardConnections(c.id)} loadKey={`card-links:${c.id}:${v}`} /></div>}

      {tab === 'Audit Trail' && (
        <div className="card p-0 overflow-x-auto">
          <table className="sheet" data-table="audit"><thead><tr><th>When</th><th>Who</th><th>Action</th><th>Detail</th></tr></thead>
            <tbody>
              {(history.data ?? []).map((h, i) => <tr key={i} className="border-b border-border"><td className="px-3 py-1.5">{day(h.changedAt)}</td><td className="px-3">{h.changedBy}</td><td className="px-3">{h.action}</td><td className="px-3 text-xs">{h.detail}</td></tr>)}
              {(history.data ?? []).length === 0 && <tr><td colSpan={4} className="px-3 py-6 text-center text-sm text-ink-tertiary">No changes recorded yet.</td></tr>}
            </tbody></table>
        </div>
      )}

      {dialog === 'edit' && <EditCard card={c} onClose={() => closed(true)} />}
      {dialog === 'report' && <ReportDialog title={`Report ${c.number}`} available={c.remainingQty} operator={c.operatorName} onClose={() => closed(true)} submit={(body) => execution.reportCard(c.id, { ...body, operationRowId: null })} />}
      {dialog === 'request' && needs.data && <RequestDialog card={c} needs={needs.data} onClose={closed} />}
      {dialog === 'pause' && <PauseDialog card={c} onClose={closed} />}
      {dialog === 'complete' && <CompleteDialog card={c} startedAt={c.startedAt ?? null} onClose={closed} />}
      {dialog && typeof dialog === 'object' && needs.data && <TransferDialog card={c} needs={needs.data} request={dialog.transfer} onClose={closed} />}
    </div>
  );
}
