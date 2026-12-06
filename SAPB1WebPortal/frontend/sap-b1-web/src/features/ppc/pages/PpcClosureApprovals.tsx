import { useState } from 'react';
import { Link } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { useAuth } from '../../../context/AuthContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { day, Note, PageHeader, qty, useLoad } from '../shared';
import { StatusBadge } from '../kit/status';
import { execution, type ClosureRequest } from '../execution/api';

const pct = (v: number | null) => (v == null ? 'UNKNOWN' : `${v > 0 ? '+' : ''}${qty.format(v)}%`);
const STATUSES = ['PendingApproval', 'Approved', 'Rejected', 'Cancelled', 'Stale', 'Closed', 'Reopened', ''] as const;

/**
 * Work order closure and reopening requests: the approvers' list. Approving or rejecting needs the Approve permission on work orders, a comment,
 * and another person than the requester; a closure request whose reconciliation changed is refused and marked stale by the server.
 */
export default function PpcClosureApprovals() {
  const toast = useToast();
  const { user } = useAuth();
  const { canApprove } = usePermissions();
  const me = user?.username?.toLowerCase();
  const [status, setStatus] = useState<string>('PendingApproval');
  const [kind, setKind] = useState<string>('');
  const [n, setN] = useState(0);
  const list = useLoad(() => execution.closureApprovals(status || null, kind || null), `closure-approvals:${status}:${kind}:${n}`);
  const [comments, setComments] = useState<Record<number, string>>({});
  const [busy, setBusy] = useState(false);

  async function decide(r: ClosureRequest, action: 'approve' | 'reject') {
    const comment = (comments[r.id] ?? '').trim();
    setBusy(true);
    try {
      const done = await execution.decideClosure(r.workOrderId, r.id, action, { comment, version: r.version });
      toast.show({ variant: 'success', title: `${r.number} ${done.status === 'Reopened' ? 'approved: work order reopened' : done.status.toLowerCase()}` });
      setComments((c) => ({ ...c, [r.id]: '' }));
    } catch (err) {
      toast.show({ variant: 'error', title: action === 'approve' ? 'Not approved' : 'Not rejected', description: errorText(err) });
    } finally {
      setBusy(false);
      setN((x) => x + 1);
    }
  }

  return (
    <div className="space-y-4">
      <PageHeader title="Work Order Closure Approvals" subtitle="Closing with variances or carried WIP, and reopening closed work orders" />
      <div className="panel p-3 flex flex-wrap items-end gap-3">
        <label className="text-sm">Status
          <select className="ctl block" aria-label="Request status" value={status} onChange={(e) => setStatus(e.target.value)}>
            {STATUSES.map((s) => <option key={s} value={s}>{s === '' ? 'All' : s === 'PendingApproval' ? 'Pending approval' : s}</option>)}
          </select>
        </label>
        <label className="text-sm">Kind
          <select className="ctl block" aria-label="Request kind" value={kind} onChange={(e) => setKind(e.target.value)}>
            <option value="">All</option><option value="Close">Closure</option><option value="Reopen">Reopening</option>
          </select>
        </label>
      </div>
      {!canApprove && <Note>You can see the requests; deciding them needs the approve permission on work orders.</Note>}
      {list.error && <div className="card"><ErrorState message={list.error} onRetry={list.reload} /></div>}
      {!list.data && !list.error && <LoadingState />}
      {list.data && (
        <div className="card p-0 overflow-hidden">
          <div className="overflow-x-auto" data-scroll="closure-approvals">
            <table className="sheet w-full [&_th]:!whitespace-normal [&_th]:!px-2 [&_th]:align-bottom [&_td]:!px-2 [&_td:first-child]:!whitespace-normal" data-table="closure-approvals">
              <thead><tr><th>Request</th><th>Work order</th><th>Status</th><th>Variances</th><th>Why</th><th>Requested</th><th>Decision</th></tr></thead>
              <tbody>
                {list.data.map((r) => {
                  const own = !!me && r.requestedBy.toLowerCase() === me;
                  const pending = r.status === 'PendingApproval';
                  return (
                    <tr key={r.id} className="border-b border-border align-top" data-request={r.number} data-status={r.status}>
                      <td className="px-3 py-1.5 font-medium">{r.number}<span className="block text-xs font-normal text-ink-tertiary">{r.kind === 'Close' ? 'Closure' : 'Reopening'}</span></td>
                      <td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${r.workOrderId}`}>{r.workOrderNumber}</Link><span className="block text-xs text-ink-tertiary">{r.itemCode}</span></td>
                      <td className="px-3"><StatusBadge status={r.stale && pending ? 'Stale' : r.status} /></td>
                      <td className="px-3 text-xs tabular-nums whitespace-nowrap" data-cell="variances">
                        {r.kind === 'Close' ? (<>
                          <span className="block">Production {pct(r.productionVariancePct)}</span>
                          <span className="block">Material {pct(r.materialVariancePct)}</span>
                          <span className="block">Cost {pct(r.costVariancePct)}</span>
                          <span className="block">WIP {qty.format(r.wipQty)}</span>
                        </>) : '—'}
                      </td>
                      <td className="px-3 text-xs max-w-[16rem] whitespace-normal">{r.explanation}{r.approvalReasons && <span className="block text-ink-tertiary">{r.approvalReasons}</span>}</td>
                      <td className="px-3 text-xs">{day(r.requestedAt)}<span className="block">{r.requestedBy}</span></td>
                      <td className="px-3 text-xs min-w-[13rem]">
                        {pending && canApprove && !own ? (
                          <div className="space-y-1">
                            <input className="ctl w-full" aria-label={`Comment on ${r.number}`} placeholder="Comment (required)" maxLength={1000} value={comments[r.id] ?? ''} onChange={(e) => setComments((c) => ({ ...c, [r.id]: e.target.value }))} />
                            <div className="flex gap-1">
                              <button className="btn-primary !py-1" data-action="approve" disabled={busy || !(comments[r.id] ?? '').trim() || r.stale} onClick={() => void decide(r, 'approve')}>Approve</button>
                              <button className="btn-secondary !py-1 text-danger" data-action="reject" disabled={busy || !(comments[r.id] ?? '').trim()} onClick={() => void decide(r, 'reject')}>Reject</button>
                            </div>
                          </div>
                        ) : pending && own ? 'Your request: another approver decides.'
                          : r.decidedBy ? <>{r.decidedBy} · {day(r.decidedAt)}{r.decisionComment && <span className="block">{r.decisionComment}</span>}</> : '—'}
                      </td>
                    </tr>
                  );
                })}
                {list.data.length === 0 && <tr><td colSpan={7} className="px-3 py-3 text-sm text-ink-tertiary">No request.</td></tr>}
              </tbody>
            </table>
          </div>
        </div>
      )}
    </div>
  );
}
