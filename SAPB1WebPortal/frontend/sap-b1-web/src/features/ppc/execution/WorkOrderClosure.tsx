import { useState } from 'react';
import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { useAuth } from '../../../context/AuthContext';
import { errorText } from '../api';
import { day, qty, useLoad } from '../shared';
import { StatusBadge } from '../kit/status';
import { KpiCard } from '../kit/document';
import {
  execution, newKey, type ClosureRequest, type ClosureReview, type ClosureStateName, type FinishItem, type VarianceCheck, type WorkOrder
} from './api';

/** Unknown is shown as UNKNOWN, never as zero. */
const money = (v: number | null | undefined) => (v == null ? 'UNKNOWN' : v.toLocaleString('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 }));
const pct = (v: number | null | undefined) => (v == null ? 'UNKNOWN' : `${v > 0 ? '+' : ''}${qty.format(v)}%`);
const stamp = (iso: string | null | undefined) => (iso ? `${day(iso)} ${iso.slice(11, 16)}` : '—');

const STATE_TEXT: Record<ClosureStateName, [string, 'success' | 'danger' | 'warning' | 'info' | 'neutral']> = {
  Ready: ['Ready to close', 'success'],
  Blocked: ['Blocked', 'danger'],
  ApprovalRequired: ['Approval required', 'warning'],
  PendingApproval: ['Pending approval', 'warning'],
  ApprovedWithVariance: ['Approved with variance', 'info'],
  Closed: ['Closed', 'neutral']
};
const OUTCOME_TEXT: Record<string, string> = { None: 'No variance', WithinTolerance: 'Within tolerance', NeedsApproval: 'Needs approval', Blocked: 'Blocked', Noted: 'Noted' };
const OUTCOME_TONE: Record<string, string> = { None: 'success', WithinTolerance: 'info', NeedsApproval: 'warning', Blocked: 'danger', Noted: 'neutral' };
const TONE_BOX: Record<string, string> = {
  success: 'bg-success-bg text-success border-success/30', danger: 'bg-danger-bg text-danger border-danger/30', warning: 'bg-warning-bg text-warning border-warning/30',
  info: 'bg-info-bg text-info border-info/30', neutral: 'bg-surface-tertiary text-ink-primary border-border'
};

const SECTIONS = ['Readiness', 'Production', 'Material', 'WIP', 'Quality', 'Cost', 'Approval', 'Notes'] as const;
type SectionName = (typeof SECTIONS)[number];

/** Where an item's link goes. Receiving finished goods opens the Finished Goods Receipt screen with the work order chosen; every other link is the one the server gave. */
export function itemTarget(i: FinishItem, orderId: number | null | undefined): string | null {
  if (i.kind === 'FinishedGoods' && orderId) return `/ppc/finished-goods?workOrder=${orderId}`;
  return i.link;
}

function Items({ items, kind, orderId }: { items: FinishItem[]; kind: string; orderId?: number }) {
  return (
    <ul className="space-y-1" data-section={`closure-${kind}`}>
      {items.map((i, n) => (
        <li key={n} className="text-sm flex flex-wrap items-baseline gap-2" data-kind={i.kind}>
          <span>{i.message}</span>
          {itemTarget(i, orderId) && <Link className="text-brand-600 hover:underline text-xs font-medium" to={itemTarget(i, orderId)!} data-link={i.kind}>{i.linkLabel ?? 'Open'}</Link>}
        </li>
      ))}
    </ul>
  );
}

function Table({ name, head, children, empty, cols }: { name: string; head: string[]; children: React.ReactNode; empty?: string | null; cols: number }) {
  return (
    <div className="overflow-x-auto" data-scroll={name}>
      <table className="sheet w-full [&_th]:!whitespace-normal [&_th]:!px-2 [&_th]:align-bottom [&_td]:!px-2 [&_td:first-child]:!whitespace-normal" data-table={name}>
        <thead><tr>{head.map((h) => <th key={h} className={/^(Planned|BOM|Transferred|Issued|Consumed|Returned|Scrapped|WIP|Variance|Quantity|Actual|Rate|%)/.test(h) ? 'num' : ''}>{h}</th>)}</tr></thead>
        <tbody>
          {children}
          {empty && <tr><td colSpan={cols} className="px-3 py-2 text-sm text-ink-tertiary">{empty}</td></tr>}
        </tbody>
      </table>
    </div>
  );
}

const N = ({ v, cell }: { v: number; cell?: string }) => <td className="px-3 num tabular-nums" data-cell={cell}>{qty.format(v)}</td>;

function VarianceRow({ v }: { v: VarianceCheck }) {
  return (
    <tr className="border-b border-border" data-variance={v.kind} data-outcome={v.outcome}>
      <td className="px-3 py-1.5 font-medium">{v.label}</td>
      <td className="px-3 num tabular-nums" data-cell="pct">{pct(v.pct)}</td>
      <td className="px-3 num tabular-nums">{qty.format(v.tolerancePct)}%</td>
      <td className="px-3 whitespace-nowrap"><span className={`inline-block rounded-full border px-2 py-0.5 text-xs font-medium ${TONE_BOX[OUTCOME_TONE[v.outcome] ?? 'neutral']}`} data-cell="outcome">{OUTCOME_TEXT[v.outcome] ?? v.outcome}</span></td>
      <td className="px-3 text-xs max-w-[28rem] whitespace-normal">{v.message}</td>
    </tr>
  );
}

function RequestTimeline({ requests }: { requests: ClosureRequest[] }) {
  if (requests.length === 0) return <p className="text-sm text-ink-tertiary">No approval has been requested.</p>;
  return (
    <ol className="space-y-2" data-section="approval-timeline">
      {requests.map((r) => (
        <li key={r.id} className="panel px-3 py-2 text-sm" data-request={r.number} data-status={r.status}>
          <div className="flex flex-wrap items-center gap-2">
            <span className="font-medium">{r.number}</span><span className="text-xs text-ink-tertiary">{r.kind === 'Close' ? 'Closure' : 'Reopening'}</span>
            <StatusBadge status={r.stale && r.status === 'PendingApproval' ? 'Stale' : r.status} />
          </div>
          <div className="text-xs text-ink-secondary mt-1">Requested by <b>{r.requestedBy}</b> on {stamp(r.requestedAt)}: {r.explanation}</div>
          {r.approvalReasons && <div className="text-xs text-ink-tertiary">{r.approvalReasons}</div>}
          {r.decidedBy && <div className="text-xs mt-1">{r.status === 'Cancelled' ? 'Cancelled' : r.status === 'Stale' ? 'Made stale' : 'Decided'} by <b>{r.decidedBy}</b> on {stamp(r.decidedAt)}{r.decisionComment ? `: ${r.decisionComment}` : ''}</div>}
        </li>
      ))}
    </ol>
  );
}

/** The reconciliation, read only. Used live in the review dialog and frozen in a closure snapshot. */
export function ClosureReconciliation({ review, section, requests }: { review: ClosureReview; section: SectionName | 'All'; requests?: ClosureRequest[] }) {
  const show = (s: SectionName) => section === 'All' || section === s;
  const p = review.production;
  const h = review.header;
  const [stateText, tone] = STATE_TEXT[review.state] ?? [review.state, 'neutral'];
  const cost = review.cost;
  return (
    <div className="space-y-4" data-reconciliation={review.state}>
      {show('Readiness') && (
        <div className="space-y-3" data-section="closure-readiness">
          <div className={`rounded-lg border px-4 py-2 text-sm font-medium ${TONE_BOX[tone]}`} data-closure-state={review.state}>
            {stateText}{review.state === 'Blocked' ? `: ${review.blocking.length} blocking item${review.blocking.length === 1 ? '' : 's'}` : ''}
          </div>
          <div className="grid gap-3 grid-cols-2 lg:grid-cols-4">
            <KpiCard label="Planned" value={qty.format(p.planned)} testKey="cl-planned" />
            <KpiCard label="Good" value={qty.format(p.good)} testKey="cl-good" tone={p.good >= p.planned ? 'success' : 'warning'} />
            <KpiCard label="Received" value={qty.format(p.received)} testKey="cl-received" tone={p.pendingReceipt > 0 ? 'warning' : 'success'} />
            <KpiCard label="WIP remaining" value={qty.format(review.wipQty)} testKey="cl-wip" tone={review.wipQty > 0 ? 'danger' : 'success'} />
          </div>
          <dl className="grid gap-x-6 gap-y-1 text-sm grid-cols-2 lg:grid-cols-4" data-section="closure-header">
            {[
              ['Work order', h.number], ['Item', `${h.itemCode} ${h.itemName ?? ''}`], ['BOM', `${h.bomRef ?? h.bomCode}${h.bomVersion ? ` v${h.bomVersion}` : ''}`], ['Status', h.status],
              ['Execution', h.executionMode], ['Material mode', h.transferMode], ['Backflush', h.backflush], ['Warehouses', `${h.sourceWarehouse ?? '—'} → ${h.wipWarehouse ?? '—'} → ${h.warehouse}`],
              ['Created', `${day(h.createdAt)} by ${h.createdBy}`], ['Released', day(h.releasedAt)], ['Started', day(h.startedAt)], ['Finished', day(h.finishedAt)],
              ['Closed', h.closedAt ? `${day(h.closedAt)} by ${h.closedBy}` : '—'], ['Calculation', `version ${review.calculationVersion}`]
            ].map(([k, v]) => <div key={k} className="flex gap-2 min-w-0"><dt className="text-ink-tertiary shrink-0">{k}</dt><dd className="truncate" title={v}>{v}</dd></div>)}
          </dl>
          {review.blocking.length > 0 && (
            <div className="rounded-lg border border-danger/40 bg-danger-bg px-4 py-3 space-y-2" role="alert">
              <p className="font-medium text-danger">Resolve before closing</p>
              <Items items={review.blocking} kind="blocking" orderId={h.workOrderId} />
            </div>
          )}
          <Table name="closure-variances" head={['Check', 'Variance', 'Tolerance', 'Outcome', 'Explanation']} cols={5}>
            {review.variances.map((v) => <VarianceRow key={v.kind} v={v} />)}
          </Table>
          {review.approvalReasons.length > 0 && <div className="text-sm" data-section="approval-reasons"><p className="font-medium">Approval needed for</p><ul className="list-disc pl-5">{review.approvalReasons.map((r) => <li key={r}>{r}</li>)}</ul></div>}
        </div>
      )}

      {show('Production') && (
        <div className="space-y-2" data-section="closure-production">
          <p className="text-sm font-mono" data-formula="production">{p.formula}</p>
          <p className="text-sm font-mono" data-formula="receipt">{p.receiptFormula}</p>
          <p className="text-sm font-mono" data-formula="accepted">{p.acceptedFormula}</p>
          <Table name="closure-production" head={['Measure', 'Quantity']} cols={2}>
            {([
              ['Planned', p.planned], ['Good (incl. recovered by rework)', p.good], ['Recovered by rework', p.recoveredByRework], ['Rejected (gross, as reported)', p.grossRejected],
              ['Rejected (net, after rework)', p.rejected], ['Product scrapped', p.productScrapped], ['Scrapped in rework', p.reworkScrapped], ['In rework', p.inRework],
              ['Rejected without disposition', p.openRejected], ['Remaining', p.remaining], ['Over-produced', p.overProduced], ['Received into finished goods', p.received],
              ['Process loss (good, not received)', p.processLoss], ['Pending receipt', p.pendingReceipt], ['Accepted (good − process loss)', p.accepted], ['Variance (accepted − planned)', p.varianceQty]
            ] as [string, number][]).map(([k, v]) => <tr key={k} className="border-b border-border" data-measure={k}><td className="px-3 py-1">{k}</td><N v={v} cell="qty" /></tr>)}
            <tr className="border-b border-border font-medium"><td className="px-3 py-1">Variance %</td><td className="px-3 num tabular-nums" data-cell="production-pct">{pct(p.variancePct)}</td></tr>
          </Table>
          <p className="text-xs text-ink-tertiary">{p.reportsCounted} production report{p.reportsCounted === 1 ? '' : 's'} counted; {p.reportsReversed} reversed report{p.reportsReversed === 1 ? '' : 's'} excluded.</p>
        </div>
      )}

      {show('Material') && (
        <div className="space-y-3" data-section="closure-material">
          <p className="text-xs text-ink-tertiary">Variance = (consumed + scrapped) − planned required. WIP = {h.transferMode === 'NoTransfer' ? 'issued − consumed − scrapped' : 'transferred − returned − consumed − scrapped'}.</p>
          <Table name="closure-materials" head={['Item', 'Source', 'BOM required', 'Planned required', 'Transferred', 'Issued', 'Consumed', 'Returned', 'Scrapped', 'WIP', 'Variance', 'Variance %']} cols={12}
            empty={review.materials.length === 0 ? 'The work order has no stocked components.' : null}>
            {review.materials.map((m) => (
              <tr key={m.itemCode} className="border-b border-border" data-material={m.itemCode}>
                <td className="px-3 py-1">{m.itemCode} <span className="text-xs text-ink-tertiary">{m.itemName}</span>{m.amended && <span className="text-xs text-warning"> (amended)</span>}</td>
                <td className="px-3">{m.sourceWarehouse ?? '—'}</td>
                <N v={m.bomRequired} /><N v={m.plannedRequired} cell="required" /><N v={m.transferred} cell="transferred" /><N v={m.issued} cell="issued" /><N v={m.consumed} cell="consumed" />
                <N v={m.returned} cell="returned" /><N v={m.scrapped} cell="scrapped" /><N v={m.wip} cell="wip" /><N v={m.varianceQty} cell="variance" />
                <td className="px-3 num tabular-nums" data-cell="variance-pct">{pct(m.variancePct)}</td>
              </tr>
            ))}
          </Table>
          <h3 className="text-sm font-semibold">By job card, batch and warehouse</h3>
          <Table name="closure-batches" head={['Job card', 'Step', 'Item', 'Batch', 'From', 'WIP warehouse', 'Transferred', 'Issued', 'Consumed', 'Returned', 'WIP']} cols={11}
            empty={review.batches.length === 0 ? 'No material movement.' : null}>
            {review.batches.map((b, i) => (
              <tr key={i} className="border-b border-border" data-batch={`${b.jobCard ?? ''}:${b.itemCode}:${b.batchNo ?? ''}`}>
                <td className="px-3 py-1">{b.jobCardId ? <Link className="text-brand-600 hover:underline" to={`/ppc/job-cards/${b.jobCardId}`}>{b.jobCard}</Link> : '—'}</td>
                <td className="px-3">{b.operationSeq ?? '—'}</td><td className="px-3">{b.itemCode}</td><td className="px-3">{b.batchNo ?? '—'}</td>
                <td className="px-3">{b.fromWarehouse ?? '—'}</td><td className="px-3">{b.wipWarehouse ?? '—'}</td>
                <N v={b.transferred} /><N v={b.issued} /><N v={b.consumed} /><N v={b.returned} /><N v={b.wip} cell="wip" />
              </tr>
            ))}
          </Table>
        </div>
      )}

      {show('WIP') && (
        <div className="space-y-2" data-section="closure-wip">
          <p className="text-sm">{review.wipQty > 0
            ? <>Material still held by the work order: <b data-cell="wip-total">{qty.format(review.wipQty)}</b>. {review.settings.requireZeroWipBeforeClose ? 'Zero WIP is required: return, consume or scrap it before closing.' : 'Zero WIP is not required, but carrying WIP still needs an approval.'}</>
            : <span data-cell="wip-total">No WIP remains.</span>}</p>
          <Table name="closure-wip" head={['Item', 'Job card', 'Batch', 'Warehouse', 'Quantity', 'Origin', '']} cols={7} empty={review.wip.length === 0 ? 'Nothing in WIP.' : null}>
            {review.wip.map((w, i) => (
              <tr key={i} className="border-b border-border" data-wip={`${w.itemCode}:${w.batchNo ?? ''}`}>
                <td className="px-3 py-1">{w.itemCode}</td><td className="px-3">{w.jobCard ?? '—'}</td><td className="px-3">{w.batchNo ?? '—'}</td><td className="px-3">{w.warehouse ?? '—'}</td>
                <N v={w.quantity} cell="qty" /><td className="px-3 text-xs">{w.origin}</td>
                <td className="px-3"><Link className="text-brand-600 hover:underline text-xs" to={w.link}>Return or consume</Link></td>
              </tr>
            ))}
          </Table>
        </div>
      )}

      {show('Quality') && (
        <div className="space-y-2" data-section="closure-quality">
          <div className="grid gap-3 grid-cols-2 lg:grid-cols-4">
            <KpiCard label="Inspections" value={`${review.quality.passed} passed / ${review.quality.failed} failed`} testKey="cl-inspections" />
            <KpiCard label="QC steps passed" value={`${review.quality.qcStepsPassed} of ${review.quality.qcSteps}`} testKey="cl-qc" tone={review.quality.qcStepsPassed < review.quality.qcSteps ? 'danger' : 'success'} />
            <KpiCard label="Final inspection" value={review.quality.latestFinal ?? 'None'} testKey="cl-final" tone={review.quality.latestFinal === 'Failed' ? 'danger' : 'neutral'} />
            <KpiCard label="Open rejected / rework" value={`${qty.format(review.quality.openRejected)} / ${review.quality.openRework}`} testKey="cl-open-rejected" tone={review.quality.openRejected > 0 || review.quality.openRework > 0 ? 'danger' : 'success'} />
          </div>
          {review.quality.qualityHolds > 0 && <p className="text-sm text-danger">{review.quality.qualityHolds} receipt(s) on quality hold.</p>}
          {review.quality.pending.length > 0 ? <Items items={review.quality.pending} kind="quality" /> : <p className="text-sm text-ink-tertiary">No open quality item.</p>}
        </div>
      )}

      {show('Cost') && (
        <div className="space-y-2" data-section="closure-cost">
          {!cost.complete && <p className="text-sm text-warning" data-cost="unknown">Cost is incomplete: {cost.unknown.join(', ')} unknown. Unknown figures are shown as UNKNOWN, never as zero.</p>}
          <Table name="closure-cost" head={['Category', 'Planned', 'Actual', 'Variance', 'Missing']} cols={5}>
            {cost.categories.map((c) => (
              <tr key={c.name} className="border-b border-border" data-cost-category={c.name}>
                <td className="px-3 py-1">{c.name}</td><td className="px-3 num tabular-nums">{money(c.planned)}</td><td className="px-3 num tabular-nums">{money(c.actual)}</td>
                <td className="px-3 num tabular-nums">{money(c.variance)}</td><td className="px-3 text-xs">{c.missing.join('; ') || '—'}</td>
              </tr>
            ))}
            <tr className="border-b border-border font-semibold"><td className="px-3 py-1">Total</td><td className="px-3 num tabular-nums" data-cell="planned-total">{money(cost.plannedTotal)}</td>
              <td className="px-3 num tabular-nums" data-cell="actual-total">{money(cost.actualTotal)}</td><td className="px-3 num tabular-nums">{money(cost.variance)} ({pct(cost.variancePct)})</td><td /></tr>
          </Table>
          <p className="text-sm">Unit cost: planned {money(cost.plannedUnitCost)}, actual <span data-cell="actual-unit">{money(cost.actualUnitCost)}</span>. Scrap cost {money(cost.scrapCost)}; rework cost {money(cost.reworkCost)}.</p>
          {cost.notes.map((n) => <p key={n} className="text-xs text-ink-tertiary">{n}</p>)}
          <p className="text-xs text-ink-tertiary">Portal estimates from the costing engine, not SAP valuation.</p>
        </div>
      )}

      {show('Approval') && <div data-section="closure-approval"><RequestTimeline requests={requests ?? (review.request ? [review.request] : [])} /></div>}

      {show('Notes') && (
        <div data-section="closure-notes">
          {review.notes.length > 0 ? <Items items={review.notes} kind="notes" orderId={h.workOrderId} /> : <p className="text-sm text-ink-tertiary">No notes.</p>}
        </div>
      )}
    </div>
  );
}

/**
 * Closure review: the server's reconciliation in eight sections, the approval request / decision, and Close. Everything is re-checked on the server
 * when an action is confirmed; a reconciliation that changed after the review was opened is refused and reloaded.
 */
export function ClosureReviewDialog({ order, canEdit, canApprove, onClose, onClosed }: { order: WorkOrder; canEdit: boolean; canApprove: boolean; onClose: () => void; onClosed: (o: WorkOrder) => void }) {
  const toast = useToast();
  const { user } = useAuth();
  const me = user?.username?.toLowerCase();
  const [n, setN] = useState(0);
  const review = useLoad(() => execution.closureReview(order.id), `wo-closure:${order.id}:${order.version}:${n}`);
  const history = useLoad(() => execution.closureHistory(order.id), `wo-closure-history:${order.id}:${order.version}:${n}`);
  const [section, setSection] = useState<SectionName>('Readiness');
  const [remarks, setRemarks] = useState('');
  const [explanation, setExplanation] = useState('');
  const [comment, setComment] = useState('');
  const [busy, setBusy] = useState(false);
  const [closeKey] = useState(newKey);
  const r = review.data;
  const open = r?.request && (r.request.status === 'PendingApproval' || r.request.status === 'Approved') ? r.request : null;
  const reload = () => setN((x) => x + 1);

  async function act(label: string, run: () => Promise<unknown>, done: string) {
    setBusy(true);
    try {
      await run();
      toast.show({ variant: 'success', title: done });
      setComment('');
      reload();
    } catch (err) {
      toast.show({ variant: 'error', title: label, description: errorText(err) });
      reload();
    } finally {
      setBusy(false);
    }
  }

  async function close() {
    if (!r) return;
    setBusy(true);
    try {
      const closed = await execution.close(order.id, { requestKey: closeKey, fingerprint: r.fingerprint, remarks: remarks.trim() || null, version: order.version });
      toast.show({ variant: 'success', title: `${closed.number} closed`, description: 'The reconciliation is frozen as a closure snapshot.' });
      onClosed(closed);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not closed', description: errorText(err) });
      reload();
    } finally {
      setBusy(false);
    }
  }

  const own = !!open && !!me && open.requestedBy.toLowerCase() === me;
  return (
    <div role="dialog" aria-modal="true" aria-label="Closure review" className="fixed inset-0 z-50 flex items-start justify-center overflow-y-auto bg-black/40 p-2 sm:p-4" onClick={onClose}>
      <div className="card w-full max-w-7xl space-y-3 my-4 min-w-0" onClick={(e) => e.stopPropagation()} data-dialog="closure-review">
        <header className="flex items-start justify-between gap-3">
          <div className="min-w-0">
            <h2 className="text-lg font-semibold">Closure review — {order.number}</h2>
            <p className="text-xs text-ink-tertiary">Calculated on the server from posted documents only (reversed documents excluded). Closing freezes this reconciliation; nothing is written to SAP.</p>
          </div>
          <button className="btn-ghost" onClick={onClose} aria-label="Close dialog">✕</button>
        </header>
        {review.error && <ErrorState message={review.error} onRetry={review.reload} />}
        {!r && !review.error && <LoadingState />}
        {r && (
          <>
            <div role="tablist" aria-label="Closure review sections" className="flex gap-1 overflow-x-auto pb-1" data-tabs="closure">
              {SECTIONS.map((s) => (
                <button key={s} role="tab" aria-selected={section === s} className={`whitespace-nowrap ${section === s ? 'btn-primary !py-1' : 'btn-secondary !py-1'}`} onClick={() => setSection(s)} data-tab={s}>
                  {s}{s === 'Readiness' && r.blocking.length > 0 ? ` (${r.blocking.length})` : ''}{s === 'WIP' && r.wipQty > 0 ? ` (${qty.format(r.wipQty)})` : ''}
                </button>
              ))}
            </div>
            <ClosureReconciliation review={r} section={section} requests={section === 'Approval' ? (history.data?.requests.filter((q) => q.kind === 'Close') ?? []) : undefined} />

            <div className="border-t border-border pt-3 space-y-3" data-section="closure-actions">
              {r.state === 'ApprovalRequired' && canEdit && (
                <div className="rounded-lg border border-warning/40 bg-warning-bg/50 px-4 py-3 space-y-2">
                  <p className="text-sm font-medium">Request approval to close with these variances</p>
                  <label className="block text-sm">Explanation (required)<textarea className="ctl w-full" rows={2} aria-label="Approval explanation" maxLength={2000} value={explanation} onChange={(e) => setExplanation(e.target.value)} /></label>
                  <button className="btn-primary" data-action="request-approval" disabled={busy || !explanation.trim()}
                    onClick={() => void act('Approval not requested', () => execution.requestClosure(order.id, { requestKey: newKey(), fingerprint: r.fingerprint, explanation: explanation.trim() }), 'Approval requested')}>Request approval</button>
                </div>
              )}
              {open && (
                <div className="rounded-lg border border-border px-4 py-3 space-y-2" data-section="open-request" data-request-status={open.status}>
                  <p className="text-sm"><b>{open.number}</b> <StatusBadge status={open.stale ? 'Stale' : open.status} /> requested by {open.requestedBy} on {stamp(open.requestedAt)}: {open.explanation}</p>
                  {open.stale && <p className="text-sm text-warning">The documents changed after this request: it can no longer be approved or used. Request approval again.</p>}
                  {open.status === 'PendingApproval' && (canApprove || own) && (
                    <>
                      <label className="block text-sm">Comment (required)<input className="ctl w-full" aria-label="Decision comment" maxLength={1000} value={comment} onChange={(e) => setComment(e.target.value)} /></label>
                      <div className="flex flex-wrap gap-2">
                        {canApprove && !own && !open.stale && <button className="btn-primary" data-action="approve-closure" disabled={busy || !comment.trim()}
                          onClick={() => void act('Not approved', () => execution.decideClosure(order.id, open.id, 'approve', { comment: comment.trim(), version: open.version }), 'Closure approved')}>Approve</button>}
                        {canApprove && !own && <button className="btn-secondary text-danger" data-action="reject-closure" disabled={busy || !comment.trim()}
                          onClick={() => void act('Not rejected', () => execution.decideClosure(order.id, open.id, 'reject', { comment: comment.trim(), version: open.version }), 'Closure request rejected')}>Reject</button>}
                        <button className="btn-ghost" data-action="cancel-request" disabled={busy || !comment.trim()}
                          onClick={() => void act('Not cancelled', () => execution.decideClosure(order.id, open.id, 'cancel', { comment: comment.trim(), version: open.version }), 'Request cancelled')}>Cancel request</button>
                      </div>
                      {own && <p className="text-xs text-ink-tertiary">You made this request: another approver must decide it.</p>}
                    </>
                  )}
                </div>
              )}
              {canEdit && (
                <>
                  <label className="block text-sm">Closure remarks{r.remarksRequired ? ' (required: there is a variance or unknown figure)' : ''}
                    <textarea className="ctl w-full" rows={2} aria-label="Closure remarks" maxLength={2000} value={remarks} onChange={(e) => setRemarks(e.target.value)} />
                  </label>
                  <div className="flex flex-wrap items-center gap-2">
                    <button className="btn-primary" data-action="confirm-close" disabled={busy || !r.canClose || (r.remarksRequired && !remarks.trim())} onClick={() => void close()}>Close work order</button>
                    <button className="btn-ghost" onClick={reload} disabled={busy}>Recalculate</button>
                    <button className="btn-ghost" onClick={onClose}>Cancel</button>
                    {!r.canClose && <span className="text-xs text-ink-tertiary" data-cannot-close>{r.state === 'Blocked' ? 'Resolve the blocking items first.' : r.state === 'ApprovalRequired' ? 'Request approval first.' : r.state === 'PendingApproval' ? 'Waiting for an approver.' : ''}</span>}
                  </div>
                </>
              )}
              {!canEdit && <p className="text-sm text-ink-tertiary">You can view the reconciliation; closing needs the edit permission on work orders.</p>}
            </div>
          </>
        )}
      </div>
    </div>
  );
}

/** Every closure version (read only) and every closure / reopening request. */
export function ClosureHistoryDialog({ order, onClose }: { order: WorkOrder; onClose: () => void }) {
  const history = useLoad(() => execution.closureHistory(order.id), `wo-closures:${order.id}:${order.version}`);
  const [viewing, setViewing] = useState<number | null>(null);
  const snap = useLoad(() => (viewing ? execution.closureSnapshot(order.id, viewing) : Promise.resolve(null)), `wo-closure-snap:${order.id}:${viewing ?? 0}`);
  const [section, setSection] = useState<SectionName | 'All'>('Readiness');
  const h = history.data;
  return (
    <div role="dialog" aria-modal="true" aria-label="Closure history" className="fixed inset-0 z-50 flex items-start justify-center overflow-y-auto bg-black/40 p-2 sm:p-4" onClick={onClose}>
      <div className="card w-full max-w-7xl space-y-3 my-4 min-w-0" onClick={(e) => e.stopPropagation()} data-dialog="closure-history">
        <header className="flex items-start justify-between gap-3">
          <div>
            <h2 className="text-lg font-semibold">Closure history — {order.number}</h2>
            <p className="text-xs text-ink-tertiary">Each closing freezes the reconciliation. A reopened closure keeps its snapshot; the next closing is a new version.</p>
          </div>
          <button className="btn-ghost" onClick={onClose} aria-label="Close dialog">✕</button>
        </header>
        {history.error && <ErrorState message={history.error} onRetry={history.reload} />}
        {!h && !history.error && <LoadingState />}
        {h && (
          <>
            <Table name="closures" head={['Closure', 'Status', 'Readiness', 'Approval', 'Production %', 'Material %', 'Cost %', 'Closed', 'Remarks', 'Reopened', '']} cols={11}
              empty={h.closures.length === 0 ? 'This work order has not been closed.' : null}>
              {h.closures.map((c) => (
                <tr key={c.id} className="border-b border-border" data-closure={c.closureNo} data-status={c.status}>
                  <td className="px-3 py-1 font-medium">#{c.closureNo}{c.reopenedFromRequestId ? <span className="block text-xs text-ink-tertiary">after reopening WOC-{String(c.reopenedFromRequestId).padStart(6, '0')}</span> : null}</td>
                  <td className="px-3"><StatusBadge status={c.status === 'Active' ? 'Closed' : 'Reopened'} /></td>
                  <td className="px-3 text-xs">{c.readiness === 'Ready' ? 'Ready' : 'Approved with variance'}</td><td className="px-3 text-xs">{c.approvalStatus}</td>
                  <td className="px-3 num tabular-nums">{pct(c.productionVariancePct)}</td><td className="px-3 num tabular-nums">{pct(c.materialVariancePct)}</td><td className="px-3 num tabular-nums">{pct(c.costVariancePct)}</td>
                  <td className="px-3 text-xs whitespace-nowrap">{stamp(c.closedAt)}<span className="block">{c.closedBy}</span></td>
                  <td className="px-3 text-xs max-w-[16rem] whitespace-normal">{c.remarks ?? '—'}</td>
                  <td className="px-3 text-xs max-w-[16rem] whitespace-normal">{c.reopenedAt ? `${stamp(c.reopenedAt)} by ${c.reopenedBy}: ${c.reopenReason}` : '—'}</td>
                  <td className="px-3"><button className="btn-ghost !py-1 text-brand-600" data-action="view-snapshot" onClick={() => setViewing(c.closureNo)}>View snapshot</button></td>
                </tr>
              ))}
            </Table>
            <h3 className="text-sm font-semibold">Requests</h3>
            <RequestTimeline requests={h.requests} />
          </>
        )}
        {viewing && (
          <div className="border-t border-border pt-3 space-y-3" data-section="closure-snapshot">
            {snap.error && <ErrorState message={snap.error} onRetry={snap.reload} />}
            {!snap.data && !snap.error && <LoadingState />}
            {snap.data && (
              <>
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <h3 className="font-semibold">Snapshot of closure #{snap.data.snapshot.closureNo} <span className="text-xs font-normal text-ink-tertiary">read only · calculation v{snap.data.snapshot.calculationVersion} · closed {stamp(snap.data.snapshot.closedAt)} by {snap.data.snapshot.closedBy}</span></h3>
                  <button className="btn-ghost !py-1" onClick={() => setViewing(null)}>Hide snapshot</button>
                </div>
                {snap.data.intact
                  ? <p className="text-xs text-success" data-snapshot="intact">Integrity verified: the stored snapshot matches its hash.</p>
                  : <p className="text-sm text-danger font-medium" role="alert" data-snapshot="tampered">This snapshot no longer matches its hash: it was changed outside the application and must not be trusted.</p>}
                {snap.data.snapshot.remarks && <p className="text-sm">Remarks: {snap.data.snapshot.remarks}</p>}
                <div role="tablist" aria-label="Snapshot sections" className="flex gap-1 overflow-x-auto pb-1">
                  {(['All', ...SECTIONS] as const).map((s) => <button key={s} role="tab" aria-selected={section === s} className={`whitespace-nowrap ${section === s ? 'btn-primary !py-1' : 'btn-secondary !py-1'}`} onClick={() => setSection(s)}>{s}</button>)}
                </div>
                <ClosureReconciliation review={snap.data.snapshot.reconciliation} section={section} requests={snap.data.snapshot.approvals} />
              </>
            )}
          </div>
        )}
      </div>
    </div>
  );
}

/** Reopening: a reason and an explanation; an approver decides when the settings require it. */
export function ReopenDialog({ order, onClose, onDone }: { order: WorkOrder; onClose: () => void; onDone: (o: WorkOrder | null) => void }) {
  const toast = useToast();
  const [reason, setReason] = useState('');
  const [explanation, setExplanation] = useState('');
  const [busy, setBusy] = useState(false);
  const [key] = useState(newKey);
  async function submit() {
    setBusy(true);
    try {
      const done = await execution.reopen(order.id, { requestKey: key, reason: reason.trim(), explanation: explanation.trim() });
      toast.show(done.outcome === 'Reopened'
        ? { variant: 'success', title: `${order.number} reopened`, description: 'It is Completed again; the earlier closure snapshot is kept.' }
        : { variant: 'success', title: `Reopening requested (${done.request.number})`, description: 'An approver decides; the work order stays Closed until then.' });
      onDone(done.outcome === 'Reopened' ? done.order : null);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not reopened', description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }
  return (
    <div role="dialog" aria-modal="true" aria-label="Reopen work order" className="fixed inset-0 z-50 flex items-start justify-center overflow-y-auto bg-black/40 p-4" onClick={onClose}>
      <div className="card w-full max-w-xl space-y-3 my-6" onClick={(e) => e.stopPropagation()} data-dialog="reopen">
        <header className="flex items-start justify-between gap-3">
          <div>
            <h2 className="text-lg font-semibold">Reopen {order.number}</h2>
            <p className="text-xs text-ink-tertiary">The closure snapshot is kept. The work order returns to Completed for corrections; closing it again makes a new closure version. A document already posted to SAP stops a reopening.</p>
          </div>
          <button className="btn-ghost" onClick={onClose} aria-label="Close dialog">✕</button>
        </header>
        <label className="block text-sm">Reason (required)<input className="ctl w-full" aria-label="Reopen reason" maxLength={1000} value={reason} onChange={(e) => setReason(e.target.value)} /></label>
        <label className="block text-sm">Explanation (required)<textarea className="ctl w-full" rows={3} aria-label="Reopen explanation" maxLength={2000} value={explanation} onChange={(e) => setExplanation(e.target.value)} /></label>
        <div className="flex gap-2">
          <button className="btn-primary" data-action="confirm-reopen" disabled={busy || !reason.trim() || !explanation.trim()} onClick={() => void submit()}>Reopen</button>
          <button className="btn-ghost" onClick={onClose}>Cancel</button>
        </div>
      </div>
    </div>
  );
}
