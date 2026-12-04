import { useEffect, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { ArrowLeft, Trash2 } from 'lucide-react';
import Modal from '../../../components/ui/Modal';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc, type Plan, type PlanLine } from '../api';
import { Badge, day, Field, isoDay, Note, PageHeader, qty, useLoad } from '../shared';
import { SalesOrderMachines } from '../mrp/RecommendationSummary';
import { CategoryBadge, CategoryHeadingRow, groupByCategory } from '../kit/itemGroups';

const STEPS = ['Draft', 'Planning', 'Review', 'Approved'];
const MOVES: Record<string, { to: string; label: string; primary?: boolean; approval?: boolean; reason?: boolean }[]> = {
  Draft: [{ to: 'Cancelled', label: 'Cancel plan', reason: true }, { to: 'Planning', label: 'Start planning', primary: true }],
  Planning: [{ to: 'Cancelled', label: 'Cancel plan', reason: true }, { to: 'Draft', label: 'Back to draft' }, { to: 'Review', label: 'Send for review', primary: true }],
  Review: [{ to: 'Planning', label: 'Reject', reason: true }, { to: 'Approved', label: 'Approve', primary: true, approval: true }],
  Approved: [{ to: 'Planning', label: 'Reopen', approval: true }, { to: 'Closed', label: 'Close plan', approval: true }]
};

export default function PpcPlanDetail() {
  const id = Number(useParams().id);
  const navigate = useNavigate();
  const toast = useToast();
  const { canEdit, canDelete, canApprove, canCreate } = usePermissions();
  const { data, error, loading, reload } = useLoad(() => ppc.plan(id), String(id));
  const [plan, setPlan] = useState<Plan | null>(null);
  const [dirty, setDirty] = useState(false);
  const [busy, setBusy] = useState(false);
  const [ask, setAsk] = useState<{ title: string; reason?: boolean; run: (reason: string) => Promise<void> } | null>(null);
  const [reason, setReason] = useState('');

  useEffect(() => { setPlan(data); setDirty(false); }, [data]);

  if (error) return <div className="card"><ErrorState message={error} onRetry={reload} /></div>;
  if (loading || !plan) return <LoadingState />;

  const editable = canEdit && (plan.status === 'Draft' || plan.status === 'Planning');
  const change = (patch: Partial<Plan>) => { setPlan({ ...plan, ...patch }); setDirty(true); };
  const changeLine = (index: number, patch: Partial<PlanLine>) => change({ lines: plan.lines.map((l, i) => (i === index ? { ...l, ...patch } : l)) });

  async function act(work: () => Promise<Plan | void>, done: string) {
    setBusy(true);
    try {
      const result = await work();
      if (result) { setPlan(result); setDirty(false); }
      toast.show({ variant: 'success', title: done });
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not done', description: errorText(err) });
    } finally {
      setBusy(false);
      setAsk(null);
    }
  }

  const save = () => act(() => ppc.updatePlan(plan.id, {
    name: plan.name, planDate: isoDay(plan.planDate), periodFrom: isoDay(plan.periodFrom), periodTo: isoDay(plan.periodTo), warehouse: plan.warehouse,
    priority: plan.priority, remarks: plan.remarks, version: plan.version,
    lines: plan.lines.map((l) => ({
      soDocEntry: l.soDocEntry, soLineNum: l.soLineNum, itemCode: l.itemCode, warehouse: l.warehouse, quantity: l.quantity,
      requiredDate: isoDay(l.requiredDate) || null, plannedStart: isoDay(l.plannedStart) || null, plannedEnd: isoDay(l.plannedEnd) || null
    }))
  }), 'Plan saved');

  const dateInput = (index: number, field: 'requiredDate' | 'plannedStart' | 'plannedEnd', label: string) => {
    const line = plan.lines[index];
    return editable
      ? <input type="date" aria-label={`${label} for ${line.itemCode}`} className="ctl w-36" value={isoDay(line[field])} onChange={(e) => changeLine(index, { [field]: e.target.value })} />
      : <span className="whitespace-nowrap">{day(line[field])}</span>;
  };

  return (
    <div className="space-y-4">
      <Link to="/ppc/plans" className="inline-flex items-center gap-1.5 text-sm text-brand-600 dark:text-brand-400 hover:underline"><ArrowLeft className="h-4 w-4" /> Production Plans</Link>
      <PageHeader title={plan.name} subtitle={<>{plan.number} · created by {plan.createdBy} on {day(plan.createdAt)} · <Badge text={plan.status} /></>}>
        {(plan as { options?: unknown }).options != null && <Link className="btn-primary" to={`/ppc/plans/${plan.id}/production`}>Open production plan</Link>}
        <button className="btn-secondary" disabled={!canCreate || dirty || plan.lines.length === 0} title={dirty ? 'Save first' : ''} onClick={() => navigate(`/ppc/mrp?plan=${plan.id}`)}>Run MRP</button>
        {MOVES[plan.status]?.filter((m) => canEdit && (!m.approval || canApprove)).map((m) => (
          <button key={m.to} className={m.primary ? 'btn-primary' : 'btn-secondary'} disabled={busy || dirty} title={dirty ? 'Save first' : ''}
            onClick={() => { setReason(''); setAsk({ title: `${m.label}: move this plan from ${plan.status} to ${m.to}?`, reason: m.reason, run: (why) => act(() => ppc.movePlan(plan.id, m.to, plan.version, why || undefined), `Plan is now ${m.to}`) }); }}>
            {m.label}
          </button>
        ))}
        {plan.status === 'Draft' && canDelete && (
          <button className="btn-secondary" disabled={busy} onClick={() => setAsk({ title: 'Delete this draft plan? This cannot be undone.', run: () => act(async () => { await ppc.deletePlan(plan.id, plan.version); navigate('/ppc/plans'); }, 'Draft deleted') })}>
            <Trash2 className="h-4 w-4" /> Delete
          </button>
        )}
      </PageHeader>

      <ol className="flex flex-wrap gap-2 text-sm" aria-label="Plan workflow">
        {(plan.status === 'Cancelled' || plan.status === 'Closed') && <li className="px-3 py-1 rounded-full border border-border-strong font-medium">{plan.status}</li>}
        {STEPS.map((s, i) => (
          <li key={s} aria-current={s === plan.status ? 'step' : undefined} className={`px-3 py-1 rounded-full border ${s === plan.status ? 'bg-brand-600 text-white border-brand-600' : i < STEPS.indexOf(plan.status) ? 'border-brand-400 text-ink-primary' : 'border-border text-ink-tertiary'}`}>{i + 1}. {s}</li>
        ))}
        <li className="px-3 py-1 rounded-full border border-dashed border-border text-ink-tertiary" title="Creating SAP production orders is not built">Work orders: not available</li>
      </ol>

      <div className="panel p-3 grid grid-cols-1 sm:grid-cols-3 lg:grid-cols-5 gap-3">
        <Field label="Name"><input className="ctl w-full" maxLength={100} disabled={!editable} value={plan.name} onChange={(e) => change({ name: e.target.value })} /></Field>
        <Field label="Period from"><input type="date" className="ctl w-full" disabled={!editable} value={isoDay(plan.periodFrom)} onChange={(e) => change({ periodFrom: e.target.value })} /></Field>
        <Field label="Period to"><input type="date" className="ctl w-full" disabled={!editable} value={isoDay(plan.periodTo)} onChange={(e) => change({ periodTo: e.target.value })} /></Field>
        <Field label="Production unit"><input className="ctl w-full" maxLength={8} placeholder="Warehouse code" disabled={!editable} value={plan.warehouse ?? ''} onChange={(e) => change({ warehouse: e.target.value || null })} /></Field>
        <Field label="Priority"><select className="ctl w-full" disabled={!editable} value={plan.priority} onChange={(e) => change({ priority: e.target.value })}>{['Low', 'Normal', 'High', 'Urgent'].map((p) => <option key={p}>{p}</option>)}</select></Field>
        <div className="sm:col-span-3 lg:col-span-5"><Field label="Remarks"><input className="ctl w-full" maxLength={1000} disabled={!editable} value={plan.remarks ?? ''} onChange={(e) => change({ remarks: e.target.value })} /></Field></div>
      </div>

      {editable && <ManualLine onAdd={(line) => change({ lines: [...plan.lines, line] })} />}

      <div className="card p-0 overflow-x-auto">
        <table className="sheet">
          <thead><tr className="text-left text-xs uppercase text-ink-tertiary border-b border-border">
            {['Source', 'Item', 'Whs', 'Quantity', 'Required', 'Planned start', 'Planned end', ''].map((h) => <th key={h} className="px-3 py-2">{h}</th>)}
          </tr></thead>
          <tbody>
            {groupByCategory(plan.lines.map((l, i) => ({ l, i })), ({ l }) => lineCategory(l)).map((g) => [
              <CategoryHeadingRow key={g.category} category={g.category} count={g.rows.length} colSpan={8} />,
              ...g.rows.map(({ l, i }) => (
              <tr key={l.id ?? `new-${i}`} className="border-b border-border" data-plan-line={l.itemCode}>
                <td className="px-3 py-1.5">{l.soDocEntry ? <>SO {l.soDocNum}<div className="text-xs text-ink-tertiary">{l.customerName}</div><SalesOrderMachines salesOrderNum={l.soDocNum} /></> : 'Manual'}</td>
                <td className="px-3"><div className="flex items-center gap-1.5 font-medium"><CategoryBadge category={lineCategory(l)} /> {l.itemCode}</div><div className="text-xs text-ink-tertiary">{l.itemName}{(l as LevelledLine).parentItemCode ? ` · for ${(l as LevelledLine).parentItemCode}` : ''}</div></td>
                <td className="px-3">{l.warehouse}</td>
                <td className="px-3">{editable ? <input type="number" min={0} step="any" aria-label={`Quantity for ${l.itemCode}`} className="ctl w-28 text-right" value={l.quantity} onChange={(e) => changeLine(i, { quantity: Number(e.target.value) })} /> : qty.format(l.quantity)}</td>
                <td className="px-3">{dateInput(i, 'requiredDate', 'Required date')}</td>
                <td className="px-3">{dateInput(i, 'plannedStart', 'Planned start')}</td>
                <td className="px-3">{dateInput(i, 'plannedEnd', 'Planned end')}</td>
                <td className="px-3">{editable && <button className="text-danger text-xs hover:underline" onClick={() => change({ lines: plan.lines.filter((_, x) => x !== i) })}>Remove</button>}</td>
              </tr>
            ))])}
            {plan.lines.length === 0 && <tr><td colSpan={8} className="px-3 py-6 text-center text-ink-tertiary">No lines.</td></tr>}
          </tbody>
        </table>
      </div>

      {dirty && (
        <Note tone="warning">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <span>Unsaved changes.</span>
            <span className="flex gap-2"><button className="btn-secondary" disabled={busy} onClick={() => { setPlan(data); setDirty(false); reload(); }}>Discard</button><button className="btn-primary" disabled={busy} onClick={save}>{busy ? 'Saving…' : 'Save'}</button></span>
          </div>
        </Note>
      )}

      <details className="card">
        <summary className="cursor-pointer font-medium text-ink-primary">History ({plan.history.length})</summary>
        <ul className="mt-2 space-y-1 text-sm">
          {plan.history.map((h, i) => <li key={i} className="text-ink-secondary">{day(h.changedAt)} · {h.changedBy} · {h.action}{h.detail ? ` — ${h.detail}` : ''}</li>)}
        </ul>
      </details>

      <Modal open={!!ask} onClose={() => setAsk(null)} labelledBy="plan-confirm">
        <div className="p-4 space-y-4">
          <p id="plan-confirm" className="text-ink-primary">{ask?.title}</p>
          {ask?.reason && <Field label="Reason"><input autoFocus maxLength={400} className="ctl w-full" value={reason} onChange={(e) => setReason(e.target.value)} /></Field>}
          <div className="flex justify-end gap-2">
            <button className="btn-secondary" onClick={() => setAsk(null)}>Cancel</button>
            <button className="btn-primary" autoFocus={!ask?.reason} disabled={busy || (!!ask?.reason && !reason.trim())} onClick={() => void ask?.run(reason.trim())}>Confirm</button>
          </div>
        </div>
      </Modal>
    </div>
  );
}

/** Demand that does not come from a sales order. The server checks the item and warehouse against SAP when the plan is saved. */
function ManualLine({ onAdd }: { onAdd: (line: PlanLine) => void }) {
  const [item, setItem] = useState('');
  const [warehouse, setWarehouse] = useState('');
  const [quantity, setQuantity] = useState('');
  const [required, setRequired] = useState('');
  return (
    <form className="panel p-3 flex flex-wrap items-end gap-3" onSubmit={(e) => {
      e.preventDefault();
      onAdd({ soDocEntry: null, soLineNum: null, itemCode: item.trim(), warehouse: warehouse.trim(), quantity: Number(quantity), requiredDate: required, plannedStart: null, plannedEnd: null });
      setItem(''); setQuantity('');
    }}>
      <span className="text-sm font-medium text-ink-primary self-center">Add manual demand</span>
      <Field label="Item code"><input required className="ctl w-40" value={item} onChange={(e) => setItem(e.target.value)} /></Field>
      <Field label="Warehouse"><input required className="ctl w-28" maxLength={8} value={warehouse} onChange={(e) => setWarehouse(e.target.value)} /></Field>
      <Field label="Quantity"><input required type="number" min="0.000001" step="any" className="ctl w-28" value={quantity} onChange={(e) => setQuantity(e.target.value)} /></Field>
      <Field label="Required"><input required type="date" className="ctl w-36" value={required} onChange={(e) => setRequired(e.target.value)} /></Field>
      <button className="btn-secondary">Add line</button>
    </form>
  );
}

/** Plan lines of a production plan carry their BOM position; a plain plan line is a finished good. */
type LevelledLine = { lineType?: string; bomLevel?: number; parentItemCode?: string | null };
const lineCategory = (l: object) => {
  const x = l as LevelledLine;
  return x.lineType === 'SubAssembly' || (x.bomLevel ?? 0) > 0 ? 'SFG' : 'FG';
};
