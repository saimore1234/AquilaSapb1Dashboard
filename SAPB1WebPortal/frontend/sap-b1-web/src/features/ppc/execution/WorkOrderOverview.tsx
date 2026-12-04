import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { day, qty, todayIso, useLoad } from '../shared';
import { execution, type WorkOrder } from './api';
import { ExecStatus } from './parts';

/** The tabs the overview links to (the names of the work order page's tabs). */
export type OverviewTarget = 'BOM Components' | 'Operations & Routing' | 'Job Cards' | 'Material Transfer' | 'Material Consumption' | 'Production Entries' | 'Quality Inspection' | 'Costing';

const n = (v: number | null | undefined) => (v == null ? 'N/A' : qty.format(v));
const stamp = (v: string | null | undefined) => (v ? new Date(v).toLocaleString([], { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : '—');

function Section({ title, id, children, onOpen, target }: { title: string; id: string; children: React.ReactNode; onOpen?: (t: OverviewTarget) => void; target?: OverviewTarget }) {
  return (
    <section className="card space-y-2" data-overview={id}>
      <div className="flex items-center justify-between gap-2">
        <h2 className="font-semibold text-ink-primary">{title}</h2>
        {target && onOpen && <button type="button" className="btn-ghost !py-1 text-sm text-brand-600" onClick={() => onOpen(target)}>Open {target} →</button>}
      </div>
      {children}
    </section>
  );
}

const Fact = ({ label, children, k }: { label: string; children: React.ReactNode; k?: string }) => (
  <div><div className="text-xs text-ink-tertiary">{label}</div><div className="text-sm text-ink-primary" data-fact={k}>{children}</div></div>
);

/**
 * Everything about one work order at a glance, from the same records the other tabs use. Each section loads on its own, so a slow or failing
 * source never leaves the whole tab empty; a figure that does not exist is shown as N/A.
 */
export function WorkOrderOverview({ order, onOpen }: { order: WorkOrder & { startedAt?: string | null; completedAt?: string | null }; onOpen: (t: OverviewTarget) => void }) {
  const readiness = useLoad(() => execution.readiness(order.id), `ov-ready:${order.id}:${order.version}`);
  const costing = useLoad(() => execution.costing(order.id), `ov-cost:${order.id}:${order.version}:${order.reports.length}`);
  const history = useLoad(() => execution.orderHistory(order.id), `ov-hist:${order.id}:${order.version}`);
  const movements = useLoad(() => execution.materials(order.id), `ov-mov:${order.id}:${order.version}`);

  const progress = order.quantity > 0 ? Math.min(100, Math.round((order.completedQty / order.quantity) * 100)) : 0;
  const today = todayIso();

  // operation states from the operations and their job cards
  const ops = order.operations.map((o) => {
    const cards = order.jobCards.filter((c) => c.operationRowId === o.id && c.status !== 'Cancelled');
    const processed = o.goodQty + o.rejectedQty;
    const done = o.availableQty > 0 && o.pendingQty <= 0 && processed > 0 && processed >= order.quantity - order.rejectedQty - 0.0001;
    const running = !done && (cards.some((c) => c.status === 'InProgress' || c.status === 'Paused') || processed > 0);
    const delayed = !done && !!o.plannedEnd && o.plannedEnd.slice(0, 10) < today;
    return { done, running, delayed };
  });

  // one activity list from the audit history, the material movements and the production reports
  const activity = [
    ...(history.data ?? []).map((h) => ({ at: h.changedAt, who: h.changedBy, what: h.action, detail: h.detail ?? '' })),
    ...(movements.data?.movements ?? []).map((m) => ({ at: m.movementDate, who: m.createdBy, what: `Material ${m.movementType.toLowerCase()}`, detail: `${qty.format(m.quantity)} ${m.itemCode}${m.status === 'Reversed' ? ' (reversed)' : ''}` })),
    ...order.reports.map((r) => ({ at: r.productionDate, who: r.reportedBy, what: 'Production reported', detail: `${qty.format(r.goodQty)} good, ${qty.format(r.rejectedQty)} rejected by ${r.operatorName}${r.reversedAt ? ' (reversed)' : ''}` }))
  ].sort((a, b) => (a.at < b.at ? 1 : -1)).slice(0, 15);

  const mat = readiness.data ?? [];
  const cost = costing.data;

  return (
    <div className="space-y-4" data-panel="overview">
      <section className="card" data-overview="header">
        <div className="flex flex-wrap items-center gap-3">
          <span className="text-lg font-semibold">{order.number}</span><ExecStatus status={order.status} />
          {order.partiallyCompleted && <span className="badge-warning" data-partial>Partially completed</span>}
          <span className="text-sm">{order.itemCode} — {order.itemName ?? ''}</span>
        </div>
        <div className="mt-3 grid gap-3 grid-cols-2 md:grid-cols-6">
          <Fact label="Planned" k="planned">{qty.format(order.quantity)}</Fact>
          <Fact label="Completed (accepted)" k="completed">{qty.format(order.completedQty)}</Fact>
          <Fact label="Rejected" k="rejected">{qty.format(order.rejectedQty)}</Fact>
          <Fact label="Remaining" k="remaining">{qty.format(order.remainingQty)}</Fact>
          <Fact label="Reworked back to good" k="reworked">{qty.format(order.reworkedQty)}</Fact>
          <Fact label="Progress" k="progress">{progress}%</Fact>
        </div>
        <div className="mt-3 h-2 rounded bg-surface-tertiary overflow-hidden" role="progressbar" aria-label="Production progress" aria-valuenow={progress} aria-valuemin={0} aria-valuemax={100}>
          <div className="h-full bg-brand-600" style={{ width: `${progress}%` }} />
        </div>
        <p className="mt-1 text-xs text-ink-tertiary">{qty.format(order.completedQty)} of {qty.format(order.quantity)} good units{order.rejectedQty ? `, ${qty.format(order.rejectedQty)} rejected` : ''}.</p>
      </section>

      <Section title="Production information" id="production">
        <div className="grid gap-3 grid-cols-2 md:grid-cols-4">
          <Fact label="Production plan" k="plan">{order.planNumber ?? 'None (made directly)'}</Fact>
          <Fact label="Sales order" k="so">{order.salesOrderNum ? <Link className="text-brand-600 hover:underline" to={`/ppc/sales-order/${order.salesOrderNum}`}>SO {order.salesOrderNum}{order.soLineNum != null ? ` line ${order.soLineNum + 1}` : ''}</Link> : 'None'}</Fact>
          <Fact label="Customer" k="customer">{order.customerCode ?? '—'}</Fact>
          <Fact label="MRP and approved version" k="mrp">{order.mrpNumber ? `${order.mrpNumber} v${order.mrpVersionNo}` : 'None (not from MRP)'}</Fact>
          <Fact label="BOM" k="bom">{order.bomSource === 'SAP' && order.bomRef
            ? <Link className="text-brand-600 hover:underline" to={`/ppc/bom/sap/${encodeURIComponent(order.bomRef)}`}>SAP {order.bomRef}</Link>
            : <>{order.bomSource ? `${order.bomSource} ` : ''}{order.bomRef ?? order.bomCode}{order.bomVersion ? ` v${order.bomVersion}` : ''}</>}{order.useMultiLevel ? ' · multi-level' : ''}</Fact>
          <Fact label="Warehouse" k="warehouse">{order.warehouse}{order.sourceWarehouse ? ` · source ${order.sourceWarehouse}` : ''}{order.wipWarehouse ? ` · WIP ${order.wipWarehouse}` : ''}</Fact>
          <Fact label="Planner" k="planner">{order.planner ?? '—'}</Fact>
          <Fact label="Priority" k="priority">{order.priority ?? 'Normal'}</Fact>
          <Fact label="Planned start" k="planned-start">{day(order.plannedStart)}</Fact>
          <Fact label="Planned completion" k="planned-end">{day(order.plannedEnd ?? order.dueDate)}</Fact>
          <Fact label="Actual start" k="actual-start">{stamp(order.startedAt)}</Fact>
          <Fact label="Actual completion" k="actual-end">{stamp(order.completedAt)}</Fact>
        </div>
      </Section>

      <div className="grid gap-4 lg:grid-cols-2">
        <Section title="Operations" id="operations" onOpen={onOpen} target={order.executionMode === 'JobCard' ? 'Job Cards' : 'Operations & Routing'}>
          {ops.length === 0 ? <p className="text-sm text-ink-tertiary">No operations: this work order is reported as a whole.</p> : (
            <div className="grid gap-3 grid-cols-3 md:grid-cols-5">
              <Fact label="Total" k="ops-total">{ops.length}</Fact>
              <Fact label="Pending" k="ops-pending">{ops.filter((o) => !o.done && !o.running).length}</Fact>
              <Fact label="In progress" k="ops-running">{ops.filter((o) => o.running).length}</Fact>
              <Fact label="Completed" k="ops-done">{ops.filter((o) => o.done).length}</Fact>
              <Fact label="Delayed" k="ops-delayed"><span className={ops.some((o) => o.delayed) ? 'text-danger font-semibold' : ''}>{ops.filter((o) => o.delayed).length}</span></Fact>
            </div>
          )}
          <p className="text-xs text-ink-tertiary">{order.jobCards.filter((c) => c.status !== 'Cancelled').length} job card(s). Delayed: past its planned end and not finished.</p>
        </Section>

        <Section title="Materials" id="materials" onOpen={onOpen} target="BOM Components">
          {readiness.error ? <ErrorState message={readiness.error} onRetry={readiness.reload} /> : readiness.loading && !readiness.data ? <LoadingState /> : mat.length === 0 ? <p className="text-sm text-ink-tertiary">This work order has no materials.</p> : (
            <div className="grid gap-3 grid-cols-3">
              <Fact label="Components" k="mat-total">{mat.length}</Fact>
              <Fact label="Available or transferred" k="mat-ready">{mat.filter((m) => m.readiness === 'Available' || m.readiness === 'Transferred').length}</Fact>
              <Fact label="Short" k="mat-short"><span className={mat.some((m) => m.shortage > 0) ? 'text-danger font-semibold' : ''}>{mat.filter((m) => m.shortage > 0).length}</span></Fact>
              <Fact label="Issued" k="mat-issued">{qty.format(mat.reduce((s, m) => s + m.issued, 0))}</Fact>
              <Fact label="Consumed" k="mat-consumed">{qty.format(mat.reduce((s, m) => s + m.consumed, 0))}</Fact>
              <Fact label="Still to consume" k="mat-remaining">{qty.format(mat.reduce((s, m) => s + Math.max(0, m.required - m.consumed), 0))}</Fact>
            </div>
          )}
          {mat.length > 0 && (() => {
            const stocked = mat.filter((m) => m.stocked !== false);
            const required = stocked.reduce((s, m) => s + m.required, 0);
            const moved = stocked.reduce((s, m) => s + Math.min(m.transferred, m.required), 0);
            const pct = required > 0 ? Math.round((moved / required) * 100) : 0;
            return (
              <div className="grid gap-3 grid-cols-2 md:grid-cols-4 border-t border-border pt-2" data-overview="transfer">
                <Fact label="Material readiness (in WIP)" k="transfer-pct">{pct}%</Fact>
                <Fact label="Fully transferred" k="transfer-full">{stocked.filter((m) => m.transferred >= m.required && m.required > 0).length}</Fact>
                <Fact label="Partly transferred" k="transfer-part">{stocked.filter((m) => m.transferred > 0 && m.transferred < m.required).length}</Fact>
                <Fact label="Pending transfer" k="transfer-none">{stocked.filter((m) => m.transferred <= 0 && m.required > 0).length}</Fact>
              </div>
            );
          })()}
          <div className="flex flex-wrap gap-3">
            <button type="button" className="btn-ghost !px-0 !py-0 text-sm text-brand-600" onClick={() => onOpen('Material Consumption')}>Material issue and consumption →</button>
            {(order.status === 'Released' || order.status === 'InProgress') && <Link className="text-sm text-brand-600 hover:underline" to={`/ppc/work-orders/${order.id}/transfer`}>Material Transfer →</Link>}
          </div>
        </Section>
      </div>

      <Section title="Cost" id="cost" onOpen={onOpen} target="Costing">
        {costing.error ? <ErrorState message={costing.error} onRetry={costing.reload} /> : !cost ? <LoadingState /> : (
          <div className="grid gap-3 grid-cols-2 md:grid-cols-5">
            <Fact label="Planned material" k="cost-pm">{n(cost.plannedMaterial)}</Fact>
            <Fact label="Actual material" k="cost-am">{n(cost.actualMaterial)}</Fact>
            <Fact label="Planned production cost" k="cost-pt">{n(cost.plannedTotal)}</Fact>
            <Fact label="Actual production cost" k="cost-at">{cost.actualMachine == null && order.executionMode === 'Direct' ? `${n(cost.actualTotal)} (machine time N/A)` : n(cost.actualTotal)}</Fact>
            <Fact label="Variance" k="cost-var"><span className={cost.variance > 0 ? 'text-danger' : ''}>{n(cost.variance)}</span></Fact>
          </div>
        )}
      </Section>

      <Section title="Recent activity" id="activity">
        {history.error ? <ErrorState message={history.error} onRetry={history.reload} /> : history.loading && !history.data ? <LoadingState /> : activity.length === 0 ? <p className="text-sm text-ink-tertiary">No activity yet.</p> : (
          <ul className="divide-y divide-border text-sm" data-table="activity">
            {activity.map((a, i) => <li key={i} className="py-1.5 flex flex-wrap gap-x-3"><span className="text-ink-tertiary w-40">{stamp(a.at)}</span><span className="w-32">{a.who}</span><span className="font-medium">{a.what}</span><span className="text-ink-secondary">{a.detail}</span></li>)}
          </ul>
        )}
        {movements.error && <p className="text-xs text-danger">Material movements could not be read: {movements.error}</p>}
      </Section>

      <nav className="flex flex-wrap gap-2" aria-label="Work order sections" data-overview="links">
        {(['BOM Components', 'Operations & Routing', 'Job Cards', 'Material Transfer', 'Material Consumption', 'Production Entries', 'Quality Inspection', 'Costing'] as const).map((t) =>
          <button key={t} type="button" className="btn-secondary btn-compact" onClick={() => onOpen(t)}>{t}</button>)}
      </nav>
    </div>
  );
}
