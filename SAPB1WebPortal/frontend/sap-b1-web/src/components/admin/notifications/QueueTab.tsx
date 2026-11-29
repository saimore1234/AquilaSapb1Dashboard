import { useEffect, useState, type FormEvent } from 'react';
import { RefreshCw } from 'lucide-react';
import { EmptyState, ErrorState, LoadingState } from '../../StateViews';
import Pagination from '../../Pagination';
import Modal from '../../ui/Modal';
import { useToast } from '../../../context/ToastContext';
import { useAuth } from '../../../context/AuthContext';
import {
  cancelMessage, getMessage, getMessages, resolveMessage, retryMessage,
  type QueueDetail, type QueueFilter, type QueueList, type QueueRow, type QueueView
} from '../../../api/notifications';
import { formatWhen } from './format';

const STATUS: Record<string, { label: string; badge: string }> = {
  Pending: { label: 'Waiting', badge: 'badge-info' },
  Processing: { label: 'Processing', badge: 'badge-info' },
  RetryPending: { label: 'Will retry', badge: 'badge-warning' },
  CheckNeeded: { label: 'Delivery outcome unknown', badge: 'badge-danger' },
  Failed: { label: 'Failed', badge: 'badge-danger' },
  Sent: { label: 'Sent', badge: 'badge-success' },
  Cancelled: { label: 'Cancelled', badge: 'badge-neutral' }
};
const OFFERED: Record<QueueView, string[]> = {
  queue: ['Pending', 'Processing', 'RetryPending', 'CheckNeeded', 'Failed'],
  history: ['Sent', 'Failed', 'Cancelled']
};
const PAGE_SIZE = 10;

function StatusBadge({ status }: { status: string }) {
  const s = STATUS[status] ?? { label: status, badge: 'badge-neutral' };
  return <span className={`${s.badge} whitespace-nowrap`}>{s.label}</span>;
}

export default function QueueTab({ view }: { view: QueueView }) {
  const { show } = useToast();
  const { hasPermission } = useAuth();
  const mayAct = hasPermission('Notification', undefined, 'QueueRetry');
  const maySeeFinished = hasPermission('Notification', undefined, 'HistoryView');
  const [filter, setFilter] = useState<QueueFilter>({ status: '', ruleId: '', from: '', to: '', search: '' });
  const [typed, setTyped] = useState('');
  const [page, setPage] = useState(1);
  const [data, setData] = useState<QueueList | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [reload, setReload] = useState(0);
  const [openId, setOpenId] = useState<number | null>(null);
  const [detail, setDetail] = useState<QueueDetail | null>(null);
  const [detailError, setDetailError] = useState<string | null>(null);
  const [asking, setAsking] = useState<{ row: QueueRow; action: 'retry' | 'cancel' } | null>(null);
  const [resolution, setResolution] = useState('');
  const [note, setNote] = useState('');
  const [confirmed, setConfirmed] = useState(false);
  const [busy, setBusy] = useState(false);
  const [actionError, setActionError] = useState<string | null>(null);

  useEffect(() => {
    let live = true;
    setError(null);
    getMessages(view, { ...filter, page, pageSize: PAGE_SIZE })
      .then((d) => { if (live) setData(d); })
      .catch((e: Error) => { if (live) setError(e.message); });
    return () => { live = false; };
  }, [view, filter, page, reload]);

  useEffect(() => {
    if (openId === null) return;
    let live = true;
    setDetail(null);
    setDetailError(null);
    getMessage(view, openId).then((d) => { if (live) setDetail(d); }).catch((e: Error) => { if (live) setDetailError(e.message); });
    return () => { live = false; };
  }, [view, openId, reload]);

  const change = (next: Partial<QueueFilter>) => { setFilter((f) => ({ ...f, ...next })); setPage(1); };
  const search = (e: FormEvent) => { e.preventDefault(); change({ search: typed.trim() }); };

  function open(id: number) {
    setOpenId(id);
    setResolution('');
    setNote('');
    setConfirmed(false);
    setActionError(null);
  }

  async function act(work: () => Promise<unknown>, done: string) {
    setBusy(true);
    setActionError(null);
    try {
      await work();
      show({ variant: 'success', title: done });
      setAsking(null);
      setResolution('');
      setNote('');
      setConfirmed(false);
      // without HistoryView a finished message can no longer be opened
      if (!maySeeFinished) setOpenId(null);
      setReload((n) => n + 1);
    } catch (e) {
      setActionError((e as Error).message);
    } finally {
      setBusy(false);
    }
  }

  if (error) return <div className="card"><ErrorState message={error} onRetry={() => setReload((n) => n + 1)} /></div>;
  if (!data) return <LoadingState />;

  const state = data.delivery;
  const stopped = [
    !state.productionSendingAvailable && 'Production sending is not available in this version.',
    !state.engineEnabled && 'The notification engine is off.',
    !state.workerEnabled && 'The background sender is off on this server.',
    state.pausedUntilUtc && `Paused until ${formatWhen(state.pausedUntilUtc)}: ${state.pauseReason ?? ''}`
  ].filter(Boolean) as string[];

  const actions = (row: QueueRow) => (
    <div className="flex flex-wrap gap-1 justify-end">
      <button className="btn-secondary btn-compact" aria-label={`Details of message ${row.id}`} onClick={() => open(row.id)}>{row.canResolve && mayAct ? 'Review' : 'Details'}</button>
      {mayAct && row.canRetry && <button className="btn-secondary btn-compact" aria-label={`Retry message ${row.id}`} onClick={() => { setActionError(null); setAsking({ row, action: 'retry' }); }}>Retry</button>}
      {mayAct && row.canCancel && <button className="btn-secondary btn-compact" aria-label={`Cancel message ${row.id}`} onClick={() => { setActionError(null); setAsking({ row, action: 'cancel' }); }}>Cancel</button>}
    </div>
  );

  return (
    <div className="space-y-3">
      {view === 'queue' && (
        <div className="card text-sm text-ink-secondary space-y-1">
          {stopped.map((s) => <p key={s} className="text-ink-primary">{s}</p>)}
          <p>Hourly limit {state.hourlyLimit}; {state.remainingThisHour} still available this hour.</p>
        </div>
      )}
      <form className="card flex flex-wrap items-end gap-3" onSubmit={search}>
        <label className="text-sm text-ink-secondary">Status
          <select className="input-field mt-1" aria-label="Status filter" value={filter.status} onChange={(e) => change({ status: e.target.value })}>
            <option value="">All</option>
            {OFFERED[view].map((s) => <option key={s} value={s}>{STATUS[s].label}</option>)}
          </select>
        </label>
        <label className="text-sm text-ink-secondary">Rule
          <select className="input-field mt-1" aria-label="Rule filter" value={filter.ruleId} onChange={(e) => change({ ruleId: e.target.value })}>
            <option value="">All rules</option>
            {data.rules.map((r) => <option key={r.id} value={r.id}>{r.name}</option>)}
          </select>
        </label>
        <label className="text-sm text-ink-secondary">From
          <input type="date" className="input-field mt-1" aria-label="From date" value={filter.from} onChange={(e) => change({ from: e.target.value })} />
        </label>
        <label className="text-sm text-ink-secondary">To
          <input type="date" className="input-field mt-1" aria-label="To date" value={filter.to} onChange={(e) => change({ to: e.target.value })} />
        </label>
        <label className="text-sm text-ink-secondary flex-1 min-w-[12rem]">Search
          <input className="input-field mt-1" aria-label="Search messages" maxLength={100} value={typed} onChange={(e) => setTyped(e.target.value)}
            placeholder={data.contentHidden ? 'Document, rule or event' : 'Document, rule, subject or address'} />
        </label>
        <button type="submit" className="btn-primary">Search</button>
        <button type="button" className="btn-secondary" aria-label="Refresh" onClick={() => setReload((n) => n + 1)}><RefreshCw className="h-4 w-4" /></button>
      </form>
      {data.contentHidden && <p className="text-xs text-ink-tertiary">Subjects are hidden and addresses partly hidden for your login.</p>}

      <div className="card p-0 overflow-hidden">
        <div className="overflow-x-auto">
          <table className="w-full text-sm">
            <thead>
              <tr className="text-left text-xs uppercase tracking-wide text-ink-tertiary border-b border-border">
                {['Message', 'To', 'Status', view === 'queue' ? 'Next attempt' : 'Sent', 'Failure reason', ''].map((h) => <th key={h} className="px-3 py-2.5 font-medium whitespace-nowrap">{h}</th>)}
              </tr>
            </thead>
            <tbody>
              {data.items.length === 0 ? (
                <tr><td colSpan={6}><EmptyState message={view === 'queue' ? 'Nothing is waiting.' : 'No finished messages.'} /></td></tr>
              ) : data.items.map((m) => (
                <tr key={m.id} className="border-b border-border last:border-0 align-top">
                  <td className="px-3 py-2.5 min-w-[13rem]">
                    <div className="text-ink-primary">{m.subject ?? m.ruleName ?? m.eventId}</div>
                    <div className="text-xs text-ink-tertiary">#{m.id} · {m.ruleName ?? 'No rule'}{m.documentNumber ? ` · ${m.documentNumber}` : ''}</div>
                    <div className="text-xs text-ink-tertiary">Created {formatWhen(m.createdAtUtc)}</div>
                  </td>
                  <td className="px-3 py-2.5 min-w-[12rem] break-all">
                    {m.to}
                    {(m.cc || m.bcc) && <div className="text-xs text-ink-tertiary">{m.cc ? 'with Cc' : ''}{m.cc && m.bcc ? ' and ' : ''}{m.bcc ? (m.cc ? 'Bcc' : 'with Bcc') : ''}</div>}
                  </td>
                  <td className="px-3 py-2.5"><StatusBadge status={m.status} /><div className="text-xs text-ink-tertiary mt-1">{m.attempts} attempt(s)</div></td>
                  <td className="px-3 py-2.5 whitespace-nowrap">
                    {formatWhen(view === 'queue' ? m.nextAttemptAtUtc : m.sentAtUtc)}
                    {view === 'queue' && m.nextAttemptAtUtc && <div className="text-xs text-ink-tertiary">Expires {formatWhen(m.expiresAtUtc)}</div>}
                    {m.cancelReason === 'Expired' && <div className="text-xs text-ink-tertiary">Expired</div>}
                  </td>
                  <td className="px-3 py-2.5 text-ink-secondary min-w-[14rem] break-words">{m.failureReason ?? ''}</td>
                  <td className="px-3 py-2">{actions(m)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        <Pagination page={data.page} totalPages={Math.max(1, Math.ceil(data.total / data.pageSize))} onPageChange={setPage} />
      </div>

      <Modal open={asking !== null} onClose={() => setAsking(null)} labelledBy="queue-action-title">
        <div className="p-5 space-y-3">
          <h2 id="queue-action-title" className="font-semibold text-ink-primary">{asking?.action === 'retry' ? 'Try this message again?' : 'Cancel this message?'}</h2>
          <p className="text-sm text-ink-secondary">
            {asking?.action === 'retry'
              ? 'It goes back to the queue. Every recipient is checked again before anything is sent.'
              : 'It will not be sent.'}
          </p>
          {actionError && <p role="alert" className="text-sm text-danger">{actionError}</p>}
          <div className="flex justify-end gap-2">
            <button className="btn-secondary" onClick={() => setAsking(null)}>Keep as it is</button>
            <button className="btn-primary" disabled={busy}
              onClick={() => asking && act(() => (asking.action === 'retry' ? retryMessage : cancelMessage)(asking.row.id), asking.action === 'retry' ? 'Queued again' : 'Message cancelled')}>
              {asking?.action === 'retry' ? 'Yes, retry' : 'Yes, cancel it'}
            </button>
          </div>
        </div>
      </Modal>

      <Modal open={openId !== null} onClose={() => setOpenId(null)} labelledBy="queue-detail-title">
        <div className="p-5 space-y-3 max-h-[80vh] overflow-y-auto">
          <h2 id="queue-detail-title" className="font-semibold text-ink-primary">Message #{openId}</h2>
          {detailError ? <p role="alert" className="text-sm text-danger">{detailError}</p> : !detail ? <LoadingState /> : (
            <>
              <div className="text-sm space-y-1">
                <p><StatusBadge status={detail.status} /> <span className="text-ink-secondary">{detail.attempts} attempt(s)</span></p>
                <p className="text-ink-secondary">{detail.ruleName ?? 'No rule'} · {detail.eventReference}</p>
                <p className="text-ink-primary">{detail.subject ?? 'Subject hidden for your login'}</p>
                {detail.failureReason && <p className="text-danger break-words">{detail.failureReason}</p>}
                {detail.resolvedBy && <p className="text-ink-secondary break-words">Changed by {detail.resolvedBy} on {formatWhen(detail.resolvedAtUtc)}{detail.resolutionNote ? `: ${detail.resolutionNote}` : ''}</p>}
              </div>
              <ul className="text-sm space-y-1">
                {detail.recipients.map((r, i) => (
                  <li key={i} className="break-all"><span className="badge-neutral mr-2">{r.kind}</span>{r.address}<span className="text-xs text-ink-tertiary"> {r.source?.replace(/([a-z])([A-Z])/g, '$1 $2')}</span></li>
                ))}
              </ul>
              <div>
                <h3 className="text-sm font-medium text-ink-primary mb-1">Attempts</h3>
                {detail.history.length === 0 ? <p className="text-sm text-ink-secondary">None yet.</p> : (
                  <ul className="text-sm space-y-2">
                    {detail.history.map((a, i) => (
                      <li key={i} className="border-b border-border pb-2 break-all">
                        <span className="text-ink-primary">{formatWhen(a.startedAtUtc)} · {a.outcome ?? 'In progress'}</span>
                        <span className="block text-xs text-ink-tertiary">To {a.to}{a.cc ? ` · Cc ${a.cc}` : ''}{a.bcc ? ` · Bcc ${a.bcc}` : ''}</span>
                        {a.detail && <span className="block text-xs text-ink-secondary">{a.detail}</span>}
                      </li>
                    ))}
                  </ul>
                )}
                {detail.status === 'Sent' && <p className="text-xs text-ink-tertiary mt-1">"Sent" means the mail server accepted it. It does not prove it reached the inbox.</p>}
              </div>
              {detail.bodyRemoved ? <p className="text-sm text-ink-secondary">The message body has been removed (kept for 90 days).</p>
                : detail.html ? <iframe title="Message body" sandbox="" srcDoc={detail.html} className="w-full h-48 bg-white rounded-lg border border-border" />
                  : <p className="text-sm text-ink-secondary">The message body is hidden for your login.</p>}

              {detail.canResolve && mayAct && (
                <div className="border-2 border-warning rounded-lg p-3 space-y-2">
                  <p className="text-sm text-ink-primary">The connection was lost while sending, so this message may or may not have arrived. It is never resent by itself. Check the mailbox first.</p>
                  <label className="block text-sm text-ink-secondary">What did you find?
                    <select className="input-field mt-1" aria-label="Resolution" value={resolution} onChange={(e) => { setResolution(e.target.value); setConfirmed(false); }}>
                      <option value="">Choose…</option>
                      <option value="Delivered">It arrived: record it as sent</option>
                      <option value="Abandon">Do not send it</option>
                      {!detail.bodyRemoved && <option value="Resend">It did not arrive: send it again</option>}
                    </select>
                  </label>
                  <label className="block text-sm text-ink-secondary">What you checked
                    <textarea className="input-field mt-1" aria-label="What you checked" rows={2} maxLength={500} value={note} onChange={(e) => setNote(e.target.value)} />
                  </label>
                  <label className="flex items-start gap-2 text-sm text-ink-primary">
                    <input type="checkbox" className="h-4 w-4 mt-0.5 accent-brand-600" aria-label="Confirm resolution" checked={confirmed} onChange={(e) => setConfirmed(e.target.checked)} />
                    {resolution === 'Resend' ? 'I checked that it did not arrive. If it did, the recipient will get it twice.' : 'I have checked.'}
                  </label>
                  <button className="btn-primary" disabled={busy || !resolution || note.trim().length < 5 || !confirmed}
                    onClick={() => act(() => resolveMessage(detail.id, { resolution, note: note.trim(), confirm: confirmed }), 'Recorded')}>
                    Record
                  </button>
                </div>
              )}
              {actionError && asking === null && <p role="alert" className="text-sm text-danger">{actionError}</p>}
            </>
          )}
          <div className="flex justify-end"><button className="btn-secondary" onClick={() => setOpenId(null)}>Close</button></div>
        </div>
      </Modal>
    </div>
  );
}
