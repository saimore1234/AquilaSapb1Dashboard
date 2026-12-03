import { useState } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc } from '../api';
import { day, PageHeader, qty, useDebounced, useLoad } from '../shared';
import { execution, type WorkOrder } from '../execution/api';
import { ExecStatus, word } from '../execution/parts';
import { BomLink, DocLink, ItemCell, SalesOrderLink } from '../kit/links';
import { DocTable, fmt, RowActions, type Column } from '../kit/table';

const STATUSES = ['Draft', 'Released', 'InProgress', 'OnHold', 'Completed', 'Closed', 'Cancelled'];

/** All work orders: where each came from (MRP, plan, sales order), what it makes and how far it is. Every filter runs on the server. */
export default function PpcWorkOrders() {
  const { canCreate } = usePermissions();
  const toast = useToast();
  const navigate = useNavigate();
  const [params] = useSearchParams();
  const [f, setF] = useState({ search: '', status: params.get('status') ?? '', executionMode: '', salesOrder: '', item: params.get('item') ?? '', bom: '', warehouse: '', planner: '', from: '', to: '' });
  const [page, setPage] = useState(1);
  const set = (patch: Partial<typeof f>) => { setF((x) => ({ ...x, ...patch })); setPage(1); };
  const query = useDebounced({ ...f, page, pageSize: 25 });
  const { data, error, loading, reload } = useLoad(() => execution.orders(query), JSON.stringify(query));
  const warehouses = useLoad(() => ppc.warehouses(), 'wo-list-whs');

  async function exportCsv() {
    try {
      const all = await execution.orders({ ...f, page: 1, pageSize: 500 });
      const head = ['Work order', 'Status', 'Item', 'Description', 'Plan', 'MRP', 'MRP version', 'Sales order', 'BOM', 'BOM version', 'Planned', 'Completed', 'Rejected', 'Pending', 'Start', 'End', 'Warehouse', 'Priority', 'Planner', 'Created'];
      const rows = all.items.map((w) => [w.number, word(w.status), w.itemCode, w.itemName ?? '', w.planNumber ?? '', w.mrpNumber ?? '', w.mrpVersionNo ?? '', w.salesOrderNum ?? '', w.bomRef ?? w.bomCode, w.bomVersion ?? '',
        w.quantity, w.completedQty, w.rejectedQty, w.remainingQty, w.plannedStart?.slice(0, 10) ?? '', w.plannedEnd?.slice(0, 10) ?? '', w.warehouse, w.priority ?? '', w.planner ?? '', w.createdAt.slice(0, 10)]);
      const csv = [head, ...rows].map((r) => r.map((c) => `"${String(c).replace(/"/g, '""')}"`).join(',')).join('\n');
      const a = document.createElement('a');
      a.href = URL.createObjectURL(new Blob([csv], { type: 'text/csv' }));
      a.download = `work-orders-${new Date().toISOString().slice(0, 10)}.csv`;
      a.click();
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not exported', description: errorText(err) });
    }
  }

  async function duplicate(w: WorkOrder) {
    if (!window.confirm(`Make a new draft copied from ${w.number}?`)) return;
    try {
      const copy = await execution.duplicateOrder(w.id);
      navigate(`/ppc/work-orders/${copy.id}`);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not copied', description: errorText(err) });
    }
  }

  const columns: Column<WorkOrder>[] = [
    { key: 'number', header: 'Work order', kind: 'id', cell: (w) => <><DocLink value={w.number} to={`/ppc/work-orders/${w.id}`} /><div className="text-xs text-ink-tertiary">{word(w.executionMode)}</div></>, sort: (w) => w.id },
    { key: 'status', header: 'Status', kind: 'status', cell: (w) => <><ExecStatus status={w.status} />{w.partiallyCompleted && <div className="text-xs text-warning" data-partial>partially completed</div>}</>, sort: (w) => w.status },
    { key: 'item', header: 'Product', cell: (w) => <ItemCell code={w.itemCode} name={w.itemName} />, sort: (w) => w.itemCode },
    {
      key: 'source', header: 'Source', cell: (w) => (
        <div className="text-xs space-y-0.5">
          {w.mrpId ? <div><DocLink value={w.mrpNumber} to={`/ppc/mrp-runs/${w.mrpId}`} /> v{w.mrpVersionNo}</div> : null}
          {w.salesOrderNum ? <div><SalesOrderLink docNum={w.salesOrderNum} /></div> : null}
          {w.planNumber ? <div><DocLink value={w.planNumber} to={`/ppc/plans/${w.planId}`} /></div> : null}
          {!w.mrpId && !w.planNumber ? <span className="text-ink-tertiary">Manual</span> : null}
        </div>
      )
    },
    { key: 'bom', header: 'BOM', cell: (w) => <BomLink source={w.bomSource} code={w.bomRef ?? w.bomCode} version={w.bomVersion} />, optional: true },
    { key: 'planned', header: 'Planned', kind: 'qty', cell: (w) => fmt.qty(w.quantity), sort: (w) => w.quantity, total: (r) => fmt.qty(r.reduce((s, w) => s + w.quantity, 0)) },
    { key: 'done', header: 'Done', kind: 'qty', cell: (w) => fmt.qty(w.completedQty), sort: (w) => w.completedQty, total: (r) => fmt.qty(r.reduce((s, w) => s + w.completedQty, 0)) },
    { key: 'rejected', header: 'Rejected', kind: 'qty', cell: (w) => fmt.qty(w.rejectedQty), sort: (w) => w.rejectedQty, optional: true },
    { key: 'pending', header: 'Pending', kind: 'qty', cell: (w) => fmt.qty(w.remainingQty), sort: (w) => w.remainingQty, total: (r) => fmt.qty(r.reduce((s, w) => s + w.remainingQty, 0)) },
    { key: 'start', header: 'Start', kind: 'date', cell: (w) => fmt.date(w.plannedStart), sort: (w) => w.plannedStart },
    { key: 'end', header: 'End', kind: 'date', cell: (w) => fmt.date(w.plannedEnd ?? w.dueDate), sort: (w) => w.plannedEnd ?? w.dueDate },
    { key: 'warehouse', header: 'Warehouse', cell: (w) => w.warehouse, optional: true },
    { key: 'priority', header: 'Priority', cell: (w) => w.priority ?? 'Normal', optional: true },
    { key: 'planner', header: 'Planner', cell: (w) => w.planner ?? '—', optional: true },
    { key: 'created', header: 'Created', kind: 'date', cell: (w) => fmt.date(w.createdAt), sort: (w) => w.createdAt, optional: true },
    {
      key: 'actions', header: '', kind: 'actions', cell: (w) => <RowActions actions={[
        { label: 'Open', onClick: () => navigate(`/ppc/work-orders/${w.id}`) },
        { label: 'Duplicate', onClick: () => void duplicate(w), hidden: !canCreate || !!w.mrpId || !!w.planId },
        { label: 'Transfer material', onClick: () => navigate(`/ppc/work-orders/${w.id}/transfer`), hidden: !canCreate || !(w.status === 'Released' || w.status === 'InProgress') }
      ]} />
    }
  ];

  const input = (key: keyof typeof f, label: string, width = 'w-40', type = 'text') =>
    <input className={`ctl ${width}`} type={type} placeholder={label} aria-label={label} value={f[key]} onChange={(e) => set({ [key]: e.target.value })} />;

  return (
    <div className="space-y-4">
      <PageHeader title="Work Orders" subtitle="Portal work orders, made directly, from production plans or from approved MRP. No SAP production order, issue or receipt is created.">
        <button className="btn-secondary" onClick={exportCsv}>Export CSV</button>
        {canCreate && <Link className="btn-primary" to="/ppc/work-orders/new">New work order</Link>}
      </PageHeader>
      <div className="panel p-3 flex flex-wrap gap-2" data-section="wo-filters">
        {input('search', 'Search work order or item', 'w-56')}
        <select className="ctl" aria-label="Status" value={f.status} onChange={(e) => set({ status: e.target.value })}>
          <option value="">All statuses</option>{STATUSES.map((s) => <option key={s} value={s}>{word(s)}</option>)}
        </select>
        {input('salesOrder', 'Sales order', 'w-28', 'number')}
        {input('item', 'Product')}
        {input('bom', 'BOM', 'w-32')}
        <select className="ctl" aria-label="Warehouse" value={f.warehouse} onChange={(e) => set({ warehouse: e.target.value })}>
          <option value="">All warehouses</option>{(warehouses.data ?? []).map((w) => <option key={w.code} value={w.code}>{w.code}</option>)}
        </select>
        {input('planner', 'Planner', 'w-32')}
        <label className="text-xs text-ink-tertiary flex items-center gap-1">Start from<input className="ctl" type="date" aria-label="Start from" value={f.from} onChange={(e) => set({ from: e.target.value })} /></label>
        <label className="text-xs text-ink-tertiary flex items-center gap-1">to<input className="ctl" type="date" aria-label="Start to" value={f.to} onChange={(e) => set({ to: e.target.value })} /></label>
        <select className="ctl" aria-label="Execution mode" value={f.executionMode} onChange={(e) => set({ executionMode: e.target.value })}>
          <option value="">Both execution modes</option><option value="JobCard">Job card based</option><option value="Direct">Direct</option>
        </select>
      </div>
      <DocTable table="work-orders" rows={data?.items} columns={columns} rowKey={(w) => w.id} rowAttrs={(w) => ({ 'data-wo': w.number })} loading={loading} error={error} retry={reload}
        page={data?.page} totalPages={data?.totalPages} totalCount={data?.totalCount} onPage={setPage} empty="No work orders found."
        emptyHint={canCreate ? 'Create one from New work order, a production plan or an approved MRP.' : undefined} />
    </div>
  );
}
