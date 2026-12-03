import { useState } from 'react';
import { Link } from 'react-router-dom';
import { EmptyState, ErrorState, LoadingState } from '../../../components/StateViews';
import { day, Note, PageHeader, qty, useLoad } from '../shared';
import { jobCards, REQUEST_WORDS } from '../execution/jobCardApi';
import { RequestStatus } from '../execution/JobCardMaterials';

const STATUSES = ['PendingApproval', 'Approved', 'PartiallyFulfilled', 'Fulfilled', 'Draft', 'Rejected', 'Cancelled'];

/** The stores queue: material requests raised from job cards. Each opens on its job card, where it is approved and the material transferred. */
export default function PpcMaterialRequests() {
  const [status, setStatus] = useState('PendingApproval');
  const list = useLoad(() => jobCards.allRequests(status || undefined), `requests:${status}`);
  const posting = useLoad(() => jobCards.sapPosting(), 'sap-posting');
  return (
    <div className="space-y-4">
      <PageHeader title="Material Requests" subtitle="Requests from job cards. Open one to approve it and transfer the material to the work order's WIP warehouse.">
        <button className="btn-secondary" onClick={list.reload}>Refresh</button>
      </PageHeader>
      {posting.data && <Note tone={posting.data.enabled ? 'info' : 'warning'}>{posting.data.enabled ? 'Transfers are posted to SAP Business One as Inventory Transfers.' : `Portal only – transfers are not posted to SAP. ${posting.data.reason ?? ''}`}</Note>}
      <div className="panel p-3 flex flex-wrap gap-3">
        <select className="ctl" aria-label="Request status" value={status} onChange={(e) => setStatus(e.target.value)}>
          <option value="">All statuses</option>{STATUSES.map((s) => <option key={s} value={s}>{REQUEST_WORDS[s] ?? s}</option>)}
        </select>
      </div>
      <div className="card p-0 overflow-x-auto">
        {list.error ? <ErrorState message={list.error} onRetry={list.reload} /> : list.loading && !list.data ? <LoadingState /> : !list.data?.length ? <EmptyState message="No material request in this status." /> : (
          <table className="sheet" data-table="material-requests">
            <thead><tr><th>Request</th><th>Status</th><th>Job card</th><th>Work order</th><th>Components</th><th>Needed by</th><th>Requested by</th></tr></thead>
            <tbody>{list.data.map((r) => (
              <tr key={r.id} className="border-b border-border" data-request-row={r.number}>
                <td className="px-3 py-1.5 whitespace-nowrap"><Link className="font-medium text-brand-600 hover:underline" to={`/ppc/material-requests/${r.id}`}>{r.number}</Link>
                  <div className="text-xs"><Link className="text-ink-tertiary hover:underline" to={`/ppc/job-cards/${r.jobCardId}?tab=${encodeURIComponent('Material Requests')}`}>Act on job card</Link></div></td>
                <td className="px-3 whitespace-nowrap"><RequestStatus status={r.status} /></td>
                <td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/job-cards/${r.jobCardId}`}>{r.jobCardNumber}</Link></td>
                <td className="px-3"><Link className="text-brand-600 hover:underline" to={`/ppc/work-orders/${r.workOrderId}`}>{r.workOrderNumber}</Link></td>
                <td className="px-3 text-xs">{r.lines.map((l) => `${qty.format(l.approvedQty ?? l.requestedQty)} ${l.uom ?? ''} ${l.itemCode}`).join(', ')}</td>
                <td className="px-3">{day(r.requiredBy)}</td><td className="px-3">{r.requestedBy}</td>
              </tr>))}
            </tbody>
          </table>
        )}
      </div>
    </div>
  );
}
