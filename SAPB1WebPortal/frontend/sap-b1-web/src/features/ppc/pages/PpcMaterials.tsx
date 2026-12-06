import { useState } from 'react';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import Pagination from '../../../components/Pagination';
import { EmptyState, ErrorState, LoadingState } from '../../../components/StateViews';
import { usePermissions } from '../../../permissions/usePermissions';
import { day, Note, PageHeader, qty, useDebounced, useLoad } from '../shared';
import { TableSkeletonRows } from '../ui';
import type { WorkOrder } from '../execution/api';
import { FinishedGoods, Materials } from '../execution/panels';
import WorkOrderPicker from '../execution/picker';
import { JobCardModeGuard, jobCardMode } from '../execution/JobCardMaterialMode';
import { insight } from '../insight/api';
import { StatusBadge } from '../kit/status';
import { docNumber } from '../kit/links';
import { fmt } from '../kit/table';

const KINDS: Record<string, { type: 'Transfer' | 'Issue' | 'Consumption' | 'Return' | null; title: string; blurb: string }> = {
  transfer: { type: 'Transfer', title: 'Material Transfer', blurb: 'Material moved from the source warehouse to the work order\'s WIP warehouse. It cannot exceed what the work order needs, or what is free in stock.' },
  issue: { type: 'Issue', title: 'Material Issue', blurb: 'Material handed from WIP to an operation or job card. Only what is in WIP can be issued.' },
  consumption: { type: 'Consumption', title: 'Material Consumption', blurb: 'Material actually used. Only issued material can be consumed, and only by an operation that is ready.' },
  return: { type: 'Return', title: 'Material Return', blurb: 'Unissued material sent back from WIP. A reason is required.' },
  movements: { type: null, title: 'Stock Movement', blurb: 'Every material movement of every work order, newest first.' }
};

/** One register per movement kind, with the form to make a new one against a chosen work order. */
export function PpcMaterialRegister() {
  const kind = KINDS[useParams().kind ?? ''] ?? KINDS.movements;
  const perms = usePermissions();
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(1);
  const [order, setOrder] = useState<WorkOrder | null>(null);
  const [round, setRound] = useState(0);
  const query = useDebounced({ type: kind.type ?? '', search, page, pageSize: 25 });
  const { data, error, loading, reload } = useLoad(() => insight.movements(query), `mat-register:${JSON.stringify(query)}:${round}`);
  const changed = () => { setRound((r) => r + 1); reload(); };

  return (
    <div className="space-y-4" key={kind.title}>
      <PageHeader title={kind.title} subtitle={kind.blurb}>
        <Link className="btn-secondary" to="/ppc/materials/availability">Availability</Link>
      </PageHeader>
      {kind.type && perms.canCreate && (
        <div className="card space-y-3" data-section="new-movement">
          <h2 className="font-semibold text-ink-primary">New {kind.title.toLowerCase()}</h2>
          <WorkOrderPicker onPick={setOrder} refreshKey={round} />
          {order && jobCardMode(order) && <JobCardModeGuard order={order} />}
          {order && <Materials key={`${order.id}:${kind.type}`} order={order} live={!jobCardMode(order) && (order.status === 'Released' || order.status === 'InProgress' || (kind.type === 'Return' && order.status === 'OnHold'))} initialType={kind.type}
            perms={{ canCreate: perms.canCreate, canEdit: perms.canEdit, canApprove: perms.canApprove }} onChanged={changed} />}
        </div>
      )}
      <div className="panel p-3 flex flex-wrap gap-3">
        <input className="ctl w-64" placeholder="Search material, reference or batch" aria-label="Search movements" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
      </div>
      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <div className="overflow-x-auto">
            <table className="sheet" data-table="movement-register">
              <thead><tr><th>Date</th><th>Work order</th><th>Type</th><th>Material</th><th>Quantity</th><th>From</th><th>To</th><th>Job card</th><th>Status</th><th>SAP</th><th>By</th></tr></thead>
              <tbody>
                {loading && !data ? <TableSkeletonRows columns={11} /> : !data?.items.length ? <tr><td colSpan={11}><EmptyState message="No movements yet." /></td></tr> : data.items.map((m) => (
                  <tr key={m.id} className={`border-b border-border ${m.status === 'Reversed' ? 'line-through text-ink-tertiary' : ''}`} data-movement={m.id}>
                    <td className="px-3 py-1.5">{day(m.movementDate)}</td>
                    <td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${m.workOrderId}`}>{m.workOrderNumber}</Link></td>
                    <td className="px-3">{m.movementType}</td><td className="px-3">{m.itemCode}<div className="text-xs text-ink-tertiary">{m.itemName}</div></td>
                    <td className="px-3 tabular-nums">{qty.format(m.quantity)}</td><td className="px-3">{m.fromWarehouse ?? '—'}</td><td className="px-3">{m.toWarehouse ?? '—'}</td>
                    <td className="px-3">{m.jobCardId ? `JC-${String(m.jobCardId).padStart(6, '0')}` : '—'}{m.operationSeq ? ` · step ${m.operationSeq}` : ''}</td>
                    <td className="px-3">{m.status}</td><td className="px-3">{m.movementType === 'Issue' ? 'internal' : m.sapStatus === 'Posted' ? 'Posted' : 'Not posted'}</td><td className="px-3">{m.createdBy}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {data && <Pagination page={data.page} totalPages={data.totalPages} onPageChange={setPage} />}
        </div>
      )}
    </div>
  );
}

/** What the open work orders still need against SAP stock, net of what the portal already holds. */
export function PpcMaterialAvailability() {
  const { data, error, loading, reload } = useLoad(() => insight.availability(), 'mat-availability');
  if (loading) return <LoadingState />;
  if (error || !data) return <div className="card"><ErrorState message={error ?? 'Could not load availability.'} onRetry={reload} /></div>;
  return (
    <div className="space-y-4">
      <PageHeader title="Material Availability" subtitle="Needs of released and running work orders against SAP stock. Free stock = on hand − committed − what the portal has already moved and SAP has not booked.">
        <button className="btn-secondary" onClick={reload}>Refresh</button>
        <Link className="btn-secondary" to="/ppc/reports?report=material-shortage">Shortage report</Link>
      </PageHeader>
      {data.some((r) => r.shortage > 0) && <Note tone="warning">{data.filter((r) => r.shortage > 0).length} material(s) are short for the work orders that are open.</Note>}
      <div className="card p-0 overflow-x-auto">
        <table className="sheet" data-table="availability">
          <thead><tr><th>Material</th><th>Work orders</th><th>Required</th><th>Still to transfer</th><th>In WIP</th><th>SAP on hand</th><th>SAP committed</th><th>Held by portal</th><th>Available</th><th>Shortage</th></tr></thead>
          <tbody>
            {data.length === 0 && <tr><td colSpan={10}><EmptyState message="No released work order needs material." /></td></tr>}
            {data.map((r) => (
              <tr key={r.itemCode} className="border-b border-border" data-material={r.itemCode}>
                <td className="px-3 py-1.5">{r.itemCode}<div className="text-xs text-ink-tertiary">{r.itemName}</div></td><td className="px-3 tabular-nums">{r.workOrders}</td>
                <td className="px-3 tabular-nums">{qty.format(r.required)}</td><td className="px-3 tabular-nums">{qty.format(r.pendingTransfer)}</td><td className="px-3 tabular-nums">{qty.format(r.inWip)}</td>
                <td className="px-3 tabular-nums">{qty.format(r.onHand)}</td><td className="px-3 tabular-nums">{qty.format(r.committed)}</td><td className="px-3 tabular-nums">{qty.format(r.portalHeld)}</td>
                <td className="px-3 tabular-nums">{qty.format(r.available)}</td><td className="px-3 tabular-nums">{r.shortage > 0 ? <span className="badge-danger">{qty.format(r.shortage)}</span> : <span className="badge-success">None</span>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}

/** Finished goods receipts of every work order, and the form to receive production against a chosen one. */
export function PpcFinishedGoods() {
  const perms = usePermissions();
  // /ppc/finished-goods?workOrder=1093 (the closure review's "Receive finished goods" link) opens with that work order already chosen
  const [params] = useSearchParams();
  const linked = Number(params.get('workOrder'));
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(1);
  const [order, setOrder] = useState<WorkOrder | null>(null);
  const [round, setRound] = useState(0);
  const query = useDebounced({ search, page, pageSize: 25 });
  const { data, error, loading, reload } = useLoad(() => insight.receipts(query), `fg-register:${JSON.stringify(query)}:${round}`);
  return (
    <div className="space-y-4">
      <PageHeader title="Finished Goods Receipt" subtitle="Good quantity of the last operation, received once per production report (or recovered rework). A failed final inspection stops the receipt." />
      {perms.canCreate && (
        <div className="card space-y-3" data-section="new-receipt">
          <h2 className="font-semibold text-ink-primary">Receive production</h2>
          <WorkOrderPicker onPick={setOrder} statuses={['Released', 'InProgress', 'Completed']} refreshKey={round} initialId={Number.isInteger(linked) && linked > 0 ? linked : null} />
          {order && <FinishedGoods key={order.id} order={order} live perms={{ canCreate: perms.canCreate, canEdit: perms.canEdit, canApprove: perms.canApprove }} onChanged={() => { setRound((r) => r + 1); reload(); }} />}
        </div>
      )}
      <div className="panel p-3"><input className="ctl w-64" placeholder="Search item or batch" aria-label="Search receipts" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} /></div>
      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <div className="overflow-x-auto">
            <table className="sheet" data-table="receipt-register">
              <thead><tr><th>Receipt</th><th>Status</th><th>Date</th><th>Work order</th><th>Item</th><th className="num">Quantity</th><th className="num">Process loss</th><th>Warehouse</th><th className="num">Unit cost</th><th className="num">Total cost</th><th>Quality</th><th>SAP</th></tr></thead>
              <tbody>
                {loading && !data ? <TableSkeletonRows columns={12} /> : !data?.items.length ? <tr><td colSpan={12}><EmptyState message="Nothing has been received yet." /></td></tr> : data.items.map((r) => (
                  <tr key={r.id} className={`border-b border-border ${r.status === 'Reversed' ? 'line-through text-ink-tertiary' : ''}`}>
                    <td className="px-3 py-1.5 whitespace-nowrap"><Link className="font-medium text-brand-600 hover:underline" to={`/ppc/finished-goods/${r.id}`}>{docNumber('FG', r.id)}</Link></td><td className="px-3 whitespace-nowrap"><StatusBadge status={r.status} /></td>
                    <td className="px-3">{day(r.receiptDate)}</td><td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${r.workOrderNumber.slice(3).replace(/^0+/, '')}`}>{r.workOrderNumber}</Link></td>
                    <td className="px-3">{r.itemCode}</td><td className="px-3 num tabular-nums">{qty.format(r.quantity)}</td><td className="px-3 num tabular-nums">{qty.format(r.processLossQty ?? 0)}</td><td className="px-3">{r.warehouse}</td><td className="px-3 num tabular-nums">{fmt.money(r.unitCost)}</td>
                    <td className="px-3 num tabular-nums">{fmt.money(r.totalCost)}</td><td className="px-3"><StatusBadge status={r.qualityStatus} /></td><td className="px-3">{r.sapStatus === 'Posted' ? 'Posted' : 'Not posted'}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {data && <Pagination page={data.page} totalPages={data.totalPages} onPageChange={setPage} />}
        </div>
      )}
    </div>
  );
}
