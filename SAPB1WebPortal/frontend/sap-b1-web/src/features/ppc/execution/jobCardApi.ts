import { apiClient } from '../../../api/client';
import type { MaterialMovement } from './api';
import type { BatchAllocation } from '../kit/BatchSelection';

export interface CardRequirement {
  itemCode: string; itemName: string | null; uom: string | null; sourceWarehouse: string | null; perUnit: number; required: number; scrapAllowance: number;
  requested: number; approved: number; outstanding: number; transferred: number; stillToRequest: number; availableAtSource: number; stocked: boolean; state: string;
}
export interface CardRequirements {
  jobCardId: number; number: string; workOrderId: number; workOrderNumber: string; wipWarehouse: string | null; sourceWarehouse: string | null; cardQuantity: number;
  operationSpecific: boolean; lines: CardRequirement[]; sapPosting: string;
}
export interface RequestLine { id: number; itemCode: string; itemName: string | null; uom: string | null; requestedQty: number; approvedQty: number | null; fromWarehouse: string | null; remarks: string | null; transferredQty: number; remainingQty: number }
export interface MaterialRequest {
  id: number; number: string; jobCardId: number; jobCardNumber: string; workOrderId: number; workOrderNumber: string; status: string; requiredBy: string | null; remarks: string | null;
  decisionReason: string | null; requestedBy: string; createdAt: string; submittedAt: string | null; decidedBy: string | null; decidedAt: string | null; version: number; lines: RequestLine[];
}
export interface CardTransferLine {
  movementId: number; itemCode: string; itemName: string | null; uom: string | null; quantity: number; fromWarehouse: string | null; toWarehouse: string | null; batchNo: string | null;
  serialNos: string | null; fromBin: string | null; toBin: string | null; status: string; sapStatus: string;
}
export interface CardTransfer {
  id: number; number: string; workOrderId: number; workOrderNumber: string; transferDate: string; toWarehouse: string; referenceNo: string | null; remarks: string | null; status: string;
  createdBy: string; createdAt: string; reversedAt: string | null; reversedBy: string | null; reversalReason: string | null; jobCardId: number | null; jobCardNumber: string | null;
  materialRequestId: number | null; materialRequestNumber: string | null; docSapStatus: string; sapDocEntry: number | null; sapDocNum: number | null; sapError: string | null; sapAttempts: number;
  sapReversalDocEntry: number | null; sapReversalDocNum: number | null; lines: CardTransferLine[];
}
export interface CardReport {
  id: number; goodQty: number; rejectedQty: number; scrapQty: number; rejectionReason: string | null; productionDate: string; shift: string | null; operatorName: string; remarks: string | null;
  reportedBy: string; reportedAt: string; reversedAt: string | null; reversalReason: string | null;
}
export interface JobCardDashboard { byStatus: Record<string, number>; overdue: number; pendingRequests: number; approvedAwaitingTransfer: number; goodQty: number; rejectedQty: number }
export interface TransferLineBody { itemCode: string; quantity: number; fromWarehouse: string | null; batchNo: string | null; serialNos: string[] | null; fromBin: string | null; toBin: string | null; batches?: BatchAllocation[] | null }
export interface CompleteBody {
  requestKey: string; version: number; completedQty: number; rejectedQty: number; scrapQty: number; startTime: string | null; endTime: string | null;
  operatorName: string | null; remarks: string | null; rejectionReason: string | null;
}

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;
const clean = (q: Record<string, unknown>) => Object.fromEntries(Object.entries(q).filter(([, v]) => v !== '' && v !== null && v !== undefined));

export const REQUEST_WORDS: Record<string, string> = { PendingApproval: 'Pending approval', PartiallyFulfilled: 'Partially fulfilled' };
export const REQUEST_TONES: Record<string, string> = {
  Draft: 'badge-neutral', PendingApproval: 'badge-warning', Approved: 'badge-info', PartiallyFulfilled: 'badge-info', Fulfilled: 'badge-success', Rejected: 'badge-danger', Cancelled: 'badge-neutral'
};
export const SAP_TONES: Record<string, string> = { NotPosted: 'badge-neutral', Pending: 'badge-warning', Posted: 'badge-success', Failed: 'badge-danger' };
export const SAP_WORDS: Record<string, string> = { NotPosted: 'Portal only', Pending: 'SAP pending', Posted: 'Posted to SAP', Failed: 'SAP refused' };

export const jobCards = {
  dashboard: (q: Record<string, unknown>) => unwrap<JobCardDashboard>(apiClient.get('/ppc/job-cards/dashboard', { params: clean(q) })),
  requirements: (id: number) => unwrap<CardRequirements>(apiClient.get(`/ppc/job-cards/${id}/material-requirements`)),
  requests: (id: number) => unwrap<MaterialRequest[]>(apiClient.get(`/ppc/job-cards/${id}/material-requests`)),
  allRequests: (status?: string) => unwrap<MaterialRequest[]>(apiClient.get('/ppc/material-requests', { params: clean({ status }) })),
  sapPosting: () => unwrap<{ enabled: boolean; reason: string | null }>(apiClient.get('/ppc/material-requests/sap-posting')),
  request: (id: number, body: { requestKey: string; lines: { itemCode: string; quantity: number; fromWarehouse: string | null; remarks: string | null }[]; requiredBy: string | null; remarks: string | null; submit: boolean }) =>
    unwrap<MaterialRequest>(apiClient.post(`/ppc/job-cards/${id}/material-requests`, body)),
  decide: (id: number, requestId: number, action: 'submit' | 'approve' | 'reject' | 'cancel', body: { version: number; reason: string | null; lines?: { itemCode: string; approvedQty: number }[] }) =>
    unwrap<MaterialRequest>(apiClient.post(`/ppc/job-cards/${id}/material-requests/${requestId}/${action}`, body)),
  transfers: (id: number) => unwrap<CardTransfer[]>(apiClient.get(`/ppc/job-cards/${id}/transfers`)),
  transfer: (id: number, requestId: number | null, body: { requestKey: string; transferDate: string | null; referenceNo: string | null; remarks: string | null; lines: TransferLineBody[] }) =>
    unwrap<CardTransfer>(apiClient.post(`/ppc/job-cards/${id}/transfers`, body, { params: clean({ requestId }) })),
  retrySap: (id: number, transferId: number) => unwrap<CardTransfer>(apiClient.post(`/ppc/job-cards/${id}/transfers/${transferId}/sap-retry`, {})),
  reverse: (id: number, transferId: number, reason: string) => unwrap<CardTransfer>(apiClient.post(`/ppc/job-cards/${id}/transfers/${transferId}/reverse`, { reason })),
  movements: (id: number) => unwrap<MaterialMovement[]>(apiClient.get(`/ppc/job-cards/${id}/materials`)),
  production: (id: number) => unwrap<CardReport[]>(apiClient.get(`/ppc/job-cards/${id}/production`)),
  complete: (id: number, body: CompleteBody) => unwrap<unknown>(apiClient.post(`/ppc/job-cards/${id}/complete`, body)),
  balance: (id: number) => unwrap<CardMaterialView>(apiClient.get(`/ppc/job-cards/${id}/material-balance`)),
  consume: (id: number, body: CardMoveBody) => unwrap<CardMaterialView>(apiClient.post(`/ppc/job-cards/${id}/consumption`, body)),
  returnMaterial: (id: number, body: CardMoveBody) => unwrap<CardMaterialView>(apiClient.post(`/ppc/job-cards/${id}/return`, body))
};

export interface CardMaterialBalance {
  itemCode: string; itemName: string | null; uom: string | null; stocked: boolean; required: number; scrapAllowance: number;
  transferred: number; issued: number; consumed: number; returned: number; inWip: number; consumable: number; returnable: number; pendingTransfer: number;
  availableAtSource: number; state: string;
  /** Required less consumed, never below zero (using less is allowed). */
  remaining: number;
}
export interface CardMaterialView {
  jobCardId: number; number: string; workOrderId: number; workOrderNumber: string; status: string; mode: 'JobCard' | 'WorkOrder' | 'SkipTransfer'; backflush: string;
  cardQuantity: number; reportedQty: number; sourceWarehouse: string | null; wipWarehouse: string | null; ready: boolean; blockers: string[];
  lines: CardMaterialBalance[]; movements: MaterialMovement[]; sapPosting: string;
}
export interface CardMoveBody { requestKey: string; lines: { itemCode: string; quantity: number; batches?: BatchAllocation[] | null }[]; reason?: string | null; movementDate?: string | null; toWarehouse?: string | null }
