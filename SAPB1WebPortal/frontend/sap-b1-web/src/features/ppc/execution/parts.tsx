import { useState } from 'react';
import { Link } from 'react-router-dom';
import Modal from '../../../components/ui/Modal';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { Field, qty, todayIso, useLoad } from '../shared';
import { masters } from '../masters/api';
import { execution, newKey, type JobCard, type ReportInput } from './api';
import { StatusBadge } from '../kit/status';

const TONES: Record<string, string> = { Draft: 'badge-neutral', Released: 'badge-info', InProgress: 'badge-warning', Paused: 'badge-neutral', OnHold: 'badge-danger', Completed: 'badge-success', Cancelled: 'badge-neutral' };
const WORDS: Record<string, string> = { InProgress: 'In progress', OnHold: 'On hold', JobCard: 'Job cards', Direct: 'Direct' };
export const word = (s: string) => WORDS[s] ?? s;
export const ExecStatus = ({ status }: { status: string }) => <StatusBadge status={status} />;
void TONES;

export const useUsers = () => useLoad(() => masters.users(), 'exec-users');

/** Good and rejected quantity with date, operator and remarks. Mounted only while open, so each opening has its own request key. */
export function ReportDialog({ title, available, operator, submit, onClose }: {
  title: string; available: number; operator: string | null; submit: (body: Omit<ReportInput, 'operationRowId'>) => Promise<unknown>; onClose: () => void;
}) {
  const users = useUsers();
  const toast = useToast();
  const [key] = useState(newKey);
  const [good, setGood] = useState('');
  const [rejected, setRejected] = useState('');
  const [date, setDate] = useState(todayIso());
  const [who, setWho] = useState(operator ?? '');
  const [remarks, setRemarks] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function save(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await submit({ requestKey: key, goodQty: Number(good || 0), rejectedQty: Number(rejected || 0), productionDate: date, operatorName: who || null, remarks: remarks || null });
      toast.show({ variant: 'success', title: 'Production reported' });
      onClose();
    } catch (err) {
      setError(errorText(err));
      setBusy(false);
    }
  }

  return (
    <Modal open onClose={onClose} labelledBy="report-title">
      <form onSubmit={save} className="p-5 space-y-3 overflow-y-auto">
        <h2 id="report-title" className="font-semibold text-ink-primary">{title}</h2>
        <p className="text-sm text-ink-secondary">{qty.format(available)} units can be reported.</p>
        <div className="grid grid-cols-2 gap-3">
          <Field label="Good quantity"><input className="ctl w-full" type="number" min={0} step="any" value={good} onChange={(e) => setGood(e.target.value)} autoFocus /></Field>
          <Field label="Rejected quantity"><input className="ctl w-full" type="number" min={0} step="any" value={rejected} onChange={(e) => setRejected(e.target.value)} /></Field>
          <Field label="Production date"><input className="ctl w-full" type="date" max={todayIso()} value={date} onChange={(e) => setDate(e.target.value)} /></Field>
          <Field label="Operator">
            <select className="ctl w-full" required value={who} onChange={(e) => setWho(e.target.value)}>
              <option value="">Choose…</option>{(users.data ?? []).map((u) => <option key={u.code} value={u.code}>{u.name ?? u.code}</option>)}
            </select>
          </Field>
        </div>
        <Field label="Remarks"><input className="ctl w-full" maxLength={500} value={remarks} onChange={(e) => setRemarks(e.target.value)} /></Field>
        {(error || users.error) && <p role="alert" className="text-danger text-sm">{error || users.error}</p>}
        <div className="flex justify-end gap-2">
          <button type="button" className="btn-secondary" onClick={onClose}>Cancel</button>
          <button type="submit" className="btn-primary" disabled={busy}>{busy ? 'Saving…' : 'Report'}</button>
        </div>
      </form>
    </Modal>
  );
}

/** Assign or change operator, supervisor and quantity before a job card starts. */
export function EditCard({ card, onClose }: { card: JobCard; onClose: () => void }) {
  const users = useUsers();
  const [quantity, setQuantity] = useState(String(card.quantity));
  const [operatorName, setOperator] = useState(card.operatorName ?? '');
  const [supervisor, setSupervisor] = useState(card.supervisorName ?? '');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function save(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    try {
      await execution.updateCard(card.id, { workOrderId: card.workOrderId, operationRowId: card.operationRowId, quantity: Number(quantity), workstationId: card.workstationId, operatorName: operatorName || null, supervisorName: supervisor || null, version: card.version });
      onClose();
    } catch (err) {
      setError(errorText(err));
      setBusy(false);
    }
  }

  const person = (label: string, value: string, set: (v: string) => void) => (
    <Field label={label}>
      <select className="ctl w-full" aria-label={`Edit ${label.toLowerCase()}`} value={value} onChange={(e) => set(e.target.value)}>
        <option value="">—</option>{(users.data ?? []).map((u) => <option key={u.code} value={u.code}>{u.name ?? u.code}</option>)}
      </select>
    </Field>
  );

  return (
    <Modal open onClose={onClose} labelledBy="edit-card">
      <form onSubmit={save} className="p-5 space-y-3">
        <h2 id="edit-card" className="font-semibold text-ink-primary">Edit {card.number}</h2>
        <Field label="Quantity"><input className="ctl w-full" type="number" min={0} step="any" required value={quantity} onChange={(e) => setQuantity(e.target.value)} /></Field>
        {person('Operator', operatorName, setOperator)}
        {person('Supervisor', supervisor, setSupervisor)}
        {error && <p role="alert" className="text-danger text-sm">{error}</p>}
        <div className="flex justify-end gap-2">
          <button type="button" className="btn-secondary" onClick={onClose}>Cancel</button>
          <button type="submit" className="btn-primary" disabled={busy}>Save</button>
        </div>
      </form>
    </Modal>
  );
}

export const ACTIONS: Record<string, [string, string][]> = {
  Draft: [['Release', 'Released'], ['Cancel', 'Cancelled']],
  Released: [['Start', 'InProgress'], ['Cancel', 'Cancelled']],
  InProgress: [['Pause', 'Paused'], ['Complete', 'Completed'], ['Cancel', 'Cancelled']],
  Paused: [['Resume', 'InProgress'], ['Complete', 'Completed'], ['Cancel', 'Cancelled']]
};

export function JobCardTable({ cards, showOrder, canEdit, canCreate, onChanged }: { cards: JobCard[]; showOrder?: boolean; canEdit: boolean; canCreate: boolean; onChanged: () => void }) {
  const toast = useToast();
  const [busy, setBusy] = useState(false);
  const [reporting, setReporting] = useState<JobCard | null>(null);
  const [editing, setEditing] = useState<JobCard | null>(null);

  async function move(card: JobCard, to: string) {
    if (to === 'Cancelled' && !window.confirm(`Cancel ${card.number}?`)) return;
    // the reason for a pause is kept as the downtime reason
    const reason = to === 'Paused' ? window.prompt('Why is it paused? (kept as the downtime reason)') : null;
    if (to === 'Paused' && reason === null) return;
    setBusy(true);
    try {
      await execution.moveCard(card.id, to, card.version, reason?.trim() || null);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not done', description: errorText(err) });
    } finally {
      setBusy(false);
      onChanged();
    }
  }

  return (
    <div className="overflow-x-auto">
      <table className="sheet">
        <thead><tr><th>Job card</th><th>Status</th>{showOrder && <th>Work order</th>}<th>Operation</th><th>Workstation</th><th>Operator</th><th>Supervisor</th><th className="num">Quantity</th><th className="num">Good</th><th className="num">Rejected</th><th className="num">Remaining</th><th>Actions</th></tr></thead>
        <tbody>
          {cards.map((c) => (
            <tr key={c.id} className="border-b border-border" data-card={c.number}>
              <td className="px-3 py-1.5 font-medium"><Link className="text-brand-600 hover:underline" to={`/ppc/job-cards/${c.id}`}>{c.number}</Link></td>
              <td className="px-3 whitespace-nowrap"><ExecStatus status={c.status} /></td>
              {showOrder && <td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${c.workOrderId}`}>{c.workOrderNumber}</Link><div className="text-xs text-ink-tertiary">{c.itemCode}</div></td>}
              <td className="px-3">{c.sequence} {c.operationName}</td><td className="px-3">{c.workstationName}</td><td className="px-3">{c.operatorName ?? '—'}</td><td className="px-3">{c.supervisorName ?? '—'}</td>
              <td className="px-3 num tabular-nums">{qty.format(c.quantity)}</td><td className="px-3 num tabular-nums">{qty.format(c.goodQty)}</td><td className="px-3 num tabular-nums">{qty.format(c.rejectedQty)}</td>
              <td className="px-3 num tabular-nums">{qty.format(c.remainingQty)}</td>
              <td className="px-3 whitespace-nowrap">
                {canCreate && c.status === 'InProgress' && c.remainingQty > 0 && <button className="btn-ghost !py-1" onClick={() => setReporting(c)}>Report</button>}
                {canEdit && (c.status === 'Draft' || c.status === 'Released') && <button className="btn-ghost !py-1" onClick={() => setEditing(c)}>Edit</button>}
                {canEdit && (ACTIONS[c.status] ?? [])
                  .filter(([, to]) => !(to === 'Cancelled' && c.goodQty + c.rejectedQty > 0))
                  .map(([label, to]) => <button key={to} className="btn-ghost !py-1" disabled={busy} onClick={() => move(c, to)}>{label}</button>)}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      {editing && <EditCard card={editing} onClose={() => { setEditing(null); onChanged(); }} />}
      {reporting && (
        <ReportDialog title={`Report ${reporting.number}`} available={reporting.remainingQty} operator={reporting.operatorName} onClose={() => { setReporting(null); onChanged(); }}
          submit={(body) => execution.reportCard(reporting.id, { ...body, operationRowId: null })} />
      )}
    </div>
  );
}
