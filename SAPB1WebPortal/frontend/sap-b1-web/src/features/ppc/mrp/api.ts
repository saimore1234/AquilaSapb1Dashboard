import type { CalcStep } from '../kit/CalculationSteps';
import { apiClient } from '../../../api/client';
import type { BomNode, Paged } from '../api';
import type { AuditEntry } from '../masters/api';
import type { MrpDecisionTotals, MrpHandoffDoc, MrpItemDecision } from './decisions';

/** MRP's own status model. It is never mixed with work order or job card statuses. */
export type MrpStatus = 'Calculating' | 'Draft' | 'PendingReview' | 'NeedsCorrection' | 'Approved' | 'Rejected' | 'Superseded' | 'Cancelled' | 'Failed';

export interface MrpDoc {
  id: number; number: string; salesOrderEntry: number; salesOrderNum: number; customerCode: string | null; customerName: string | null; orderDate: string | null; deliveryDate: string | null;
  status: MrpStatus; currentVersionNo: number; approvedVersionNo: number | null; planner: string | null; createdAt: string; updatedBy: string; updatedAt: string; version: number;
  blocking: number; toManufacture: number; toPurchase: number;
}
export interface MrpVersionSummary {
  /** The basis this version was calculated with; null for a version made before the choice existed (the original behaviour). */
  calculationBasis?: 'SafetyStock' | 'SalesOrderOnly' | null;
  id: number; versionNo: number; status: MrpStatus; reason: string; calculatedBy: string; calculatedAt: string; sapReadAt: string | null; decidedBy: string | null; decidedRole: string | null;
  decidedAt: string | null; decisionComment: string | null; wasApproved: boolean;
}
export interface MrpDemandLine { lineNum: number; itemCode: string; itemName: string | null; uom: string | null; warehouse: string; ordered: number; openQty: number; requiredDate: string; lineStatus: string; planning: string }
export interface MrpRequirement {
  id: number; lineNumber: number; action: 'Manufacture' | 'Purchase' | 'Subcontract' | 'Sufficient' | 'NonPlanning' | 'Review'; itemCode: string; itemName: string | null; uom: string | null; itemType: string;
  level: number; warehouse: string; requiredDate: string; orderDate: string | null; leadTimeDays: number; gross: number; onHand: number; otherCommitted: number; safetyStock: number;
  openPurchase: number; openProduction: number; fromStock: number; fromSupply: number; net: number; proposed: number; bomSource: string | null; bomRef: string | null; bomVersion: number | null;
  vendorCode: string | null; vendorName: string | null; sources: string | null; usedIn: string | null; isLate: boolean; excluded: boolean; excludeReason: string | null; editedBy: string | null; available: number;
  lateSupply: number | null; calculation: CalcStep[];
  /** FG (level 0, what the customer ordered), SFG (made below it from its own BOM) or RM. From the BOM explosion, never the item code. */
  category: 'FG' | 'SFG' | 'RM';
}
export interface MrpException { id: number; severity: 'Blocking' | 'Warning'; code: string; itemCode: string | null; message: string }
export interface MrpSummary {
  totalDemand: number; manufacturedItems: number; purchaseItems: number; subassemblies: number; availableStock: number; productionShortage: number; purchaseShortage: number;
  materialShortages: number; deliveryRisks: number; blockingExceptions: number; warnings: number;
}
export interface MrpHandoff {
  planIds: number[]; workOrders: { id: number; number: string; itemCode: string; quantity: number; status: string; mrpVersionNo: number | null }[]; purchaseProposals: number;
  purchaseRequests?: MrpHandoffDoc[]; purchaseOrders?: MrpHandoffDoc[];
}
export interface MrpRevisionRequest { id: number; workOrderId: number | null; itemCode: string; currentQty: number; requestedQty: number; reason: string; status: string; appliedInVersion: number | null; requestedBy: string; requestedAt: string }
export interface MrpPreview {
  doc: MrpDoc; version: MrpVersionSummary; versions: MrpVersionSummary[]; demand: MrpDemandLine[]; requirements: MrpRequirement[]; exceptions: MrpException[]; tree: BomNode[]; warnings: string[];
  summary: MrpSummary; handoff: MrpHandoff; revisionRequests: MrpRevisionRequest[]; editable: boolean; approvalBlockers: string[];
  /** Production plan lines on this sales order's lines: the same demand planned twice. They block approval until resolved. */
  planOverlaps?: string[];
  decisions?: MrpItemDecision[]; decisionTotals?: MrpDecisionTotals;
}
export interface MrpCompareLine { itemCode: string; action: string; fromQty: number; toQty: number; change: number }
export interface MrpNotification { id: number; mrpId: number; versionNo: number; title: string; body: string; link: string; createdAt: string; readAt: string | null }
export interface MrpDashboard { byStatus: Record<string, number>; pendingApproval: number; withBlockers: number; openRevisionRequests: number; failedEvents: number; lastSync: string | null; pending: MrpDoc[] }
export interface MrpSyncResult { seen: number; created: number; amended: number; cancelled: number; unchanged: number; failed: number; messages: string[] }
export interface ItemPlanning {
  itemCode: string; itemName: string | null; uom: string | null; sapMethod: string | null; configured: boolean; method: string | null; planningEnabled: boolean; defaultBomRef: string | null;
  defaultWarehouse: string | null; leadTimeDays: number | null; safetyStock: number | null; minOrderQty: number | null; orderMultiple: number | null; maxOrderQty: number | null; processLossPercent: number | null; preferredSupplier: string | null;
  /** What SAP's item master holds (null = none); the form starts from it when the planner has set nothing. */
  sapMinOrderQty: number | null; sapOrderMultiple: number | null;
  updatedBy: string | null; updatedAt: string | null; version: number; effectiveMethod: string;
}
export interface ItemPlanningInput {
  method: string; planningEnabled: boolean; defaultBomRef: string | null; defaultWarehouse: string | null; leadTimeDays: number | null; safetyStock: number | null;
  minOrderQty: number | null; orderMultiple: number | null; maxOrderQty: number | null; processLossPercent: number | null; preferredSupplier: string | null; version: number;
}

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;
const clean = (q: Record<string, unknown>) => Object.fromEntries(Object.entries(q).filter(([, v]) => v !== '' && v !== undefined && v !== null));

export const mrp = {
  dashboard: () => unwrap<MrpDashboard>(apiClient.get('/ppc/mrp-runs/dashboard')),
  list: (q: Record<string, unknown>) => unwrap<Paged<MrpDoc>>(apiClient.get('/ppc/mrp-runs', { params: clean(q) })),
  get: (id: number, version?: number) => unwrap<MrpPreview>(apiClient.get(`/ppc/mrp-runs/${id}`, { params: clean({ version }) })),
  history: (id: number) => unwrap<AuditEntry[]>(apiClient.get(`/ppc/mrp-runs/${id}/history`)),
  compare: (id: number, from: number, to: number) => unwrap<MrpCompareLine[]>(apiClient.get(`/ppc/mrp-runs/${id}/compare`, { params: { from, to } })),
  sync: () => unwrap<MrpSyncResult>(apiClient.post('/ppc/mrp-runs/sync', null)),
  editRequirement: (id: number, requirementId: number, body: { proposed?: number | null; warehouse?: string | null; excluded?: boolean | null; reason?: string | null; version: number }) =>
    unwrap<MrpPreview>(apiClient.put(`/ppc/mrp-runs/${id}/requirements/${requirementId}`, body)),
  recalculate: (id: number, version: number, reason?: string | null, calculationBasis?: 'SafetyStock' | 'SalesOrderOnly' | null) =>
    unwrap<MrpPreview>(apiClient.post(`/ppc/mrp-runs/${id}/recalculate`, { version, reason: reason ?? null, calculationBasis: calculationBasis ?? null })),
  decide: (id: number, to: MrpStatus, version: number, comment?: string | null) => unwrap<MrpPreview>(apiClient.put(`/ppc/mrp-runs/${id}/status`, { version, comment: comment ?? null }, { params: { to } })),
  handoff: (id: number) => unwrap<MrpPreview>(apiClient.post(`/ppc/mrp-runs/${id}/handoff`, null)),
  requestRevision: (id: number, body: { workOrderId: number | null; itemCode: string | null; requestedQty: number; reason: string }) =>
    unwrap<MrpRevisionRequest>(apiClient.post(`/ppc/mrp-runs/${id}/revision-requests`, body)),
  notifications: () => unwrap<{ unread: number; items: MrpNotification[] }>(apiClient.get('/ppc/mrp-runs/notifications')),
  markRead: (id: number) => unwrap<boolean>(apiClient.put(`/ppc/mrp-runs/notifications/${id}/read`, null)),
  itemPlanning: (q: Record<string, unknown>) => unwrap<Paged<ItemPlanning>>(apiClient.get('/ppc/item-planning', { params: clean(q) })),
  saveItemPlanning: (itemCode: string, body: ItemPlanningInput) => unwrap<ItemPlanning>(apiClient.put(`/ppc/item-planning/${encodeURIComponent(itemCode)}`, body))
};

export const MRP_WORDS: Record<string, string> = { PendingReview: 'Pending review', NeedsCorrection: 'Needs correction', NonPlanning: 'Non-planning' };
export const mrpWord = (s: string) => MRP_WORDS[s] ?? s;
const MRP_TONES: Record<string, string> = {
  Draft: 'badge-neutral', Calculating: 'badge-neutral', PendingReview: 'badge-warning', NeedsCorrection: 'badge-warning', Approved: 'badge-success', Rejected: 'badge-danger',
  Superseded: 'badge-neutral', Cancelled: 'badge-danger', Failed: 'badge-danger'
};
export const mrpTone = (s: string) => MRP_TONES[s] ?? 'badge-neutral';
