import Modal from '../../../components/ui/Modal';
import { day, qty } from '../shared';
import type { AuditEntry } from './api';

const TONES: Record<string, string> = { Active: 'badge-success', Inactive: 'badge-neutral', Maintenance: 'badge-warning', Blocked: 'badge-danger', Draft: 'badge-info' };
export const StatusPill = ({ status }: { status: string }) => <span className={TONES[status] ?? 'badge-neutral'}>{status}</span>;

export function cell(value: unknown): string {
  if (value === null || value === undefined || value === '') return '—';
  if (typeof value === 'number') return qty.format(value);
  const text = String(value);
  return /^\d{4}-\d{2}-\d{2}/.test(text) ? day(text) : text;
}

export function Confirm({ open, title, message, action, busy, onYes, onNo }: { open: boolean; title: string; message: string; action: string; busy?: boolean; onYes: () => void; onNo: () => void }) {
  return (
    <Modal open={open} onClose={onNo} labelledBy="confirm-title">
      <div className="p-5 space-y-4">
        <h2 id="confirm-title" className="font-semibold text-ink-primary">{title}</h2>
        <p className="text-sm text-ink-secondary">{message}</p>
        <div className="flex justify-end gap-2">
          <button className="btn-secondary" onClick={onNo}>Cancel</button>
          <button className="btn-primary" disabled={busy} onClick={onYes}>{action}</button>
        </div>
      </div>
    </Modal>
  );
}

export function History({ entries }: { entries: AuditEntry[] }) {
  if (entries.length === 0) return <p className="text-sm text-ink-tertiary">No history.</p>;
  return (
    <ul className="space-y-1.5 text-xs">
      {entries.map((h, i) => (
        <li key={i} className="border-b border-border pb-1.5">
          <span className="font-medium text-ink-primary">{h.action}</span> by {h.changedBy} · {new Date(h.changedAt.endsWith('Z') ? h.changedAt : `${h.changedAt}Z`).toLocaleString('en-IN')}
          {h.detail && <div className="text-ink-tertiary break-words">{h.detail}</div>}
        </li>
      ))}
    </ul>
  );
}
