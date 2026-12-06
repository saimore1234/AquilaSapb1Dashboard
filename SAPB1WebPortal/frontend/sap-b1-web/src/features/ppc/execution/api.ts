import type { CalcStep } from '../kit/CalculationSteps';
import { apiClient } from '../../../api/client';
import type { Paged } from '../api';
import type { AuditEntry } from '../masters/api';
import type { BatchAllocation } from '../kit/BatchSelection';

export interface Material {
  itemCode: string; itemName: string | null; uom: string | null; warehouse: string | null; perUnit: number; requiredQty: number; availableQty?: number | null; shortageQty?: number | null; kind?: string | null;
  scrapPercent: number; scrapQty: number; rate: number; amount: number; onHandQty?: number | null; reservedQty?: number | null; operationSeq?: number | null
}
export interface Step {
  id: number; sequence: number; operationCode: string; operationName: string; workstationId: number; workstationName: string; mandatory: boolean; qualityCheck: boolean;
  plannedMinutes: number; availableQty: number; goodQty: number; rejectedQty: number; pendingQty: number; instructions: string | null; plannedStart?: string | null; plannedEnd?: string | null; setupMinutes?: number; runMinutes?: number; sequenceNo?: number; batchSize?: number; hourRate?: number; outputItemCode?: string | null; dependsOnSeq?: number | null; allowOverlap?: boolean;
}
export interface JobCard {
  id: number; number: string; workOrderId: number; workOrderNumber: string; operationRowId: number; sequence: number; operationName: string; itemCode: string; quantity: number;
  workstationId: number; workstationName: string | null; operatorName: string | null; supervisorName: string | null; status: string; workOrderStatus: string;
  goodQty: number; rejectedQty: number; remainingQty: number; version: number; plannedStart?: string | null; plannedEnd?: string | null; instructions?: string | null; actualMinutes?: number; downtimeMinutes?: number;
  startedAt?: string | null; completedAt?: string | null;
  itemName?: string | null; workOrderQuantity?: number; qualityCheck?: boolean; allowOverlap?: boolean; plannedMinutes?: number;
}
export interface SequenceCard { id: number; number: string; status: string; quantity: number; goodQty: number; rejectedQty: number }
export interface SequenceStep {
  operationRowId: number; sequence: number; operationName: string; workstationName: string | null; mandatory: boolean; allowOverlap: boolean;
  state: string; goodQty: number; rejectedQty: number; cards: SequenceCard[];
}
/** Where a job card stands in its operation sequence; canStart and startBlockedBy come from the server's own start rules. */
export interface JobCardSequence {
  jobCardId: number; number: string; workOrderId: number; workOrderNumber: string; workOrderStatus: string; previous: SequenceStep | null; next: SequenceStep | null;
  canStart: boolean; startBlockedBy: string | null; waitingFor: string | null; allowOverlap: boolean; qualityRequired: boolean; qualityStatus: string | null; materialMode: string;
}
export interface Report { id: number; operationRowId: number | null; jobCardId: number | null; goodQty: number; rejectedQty: number; productionDate: string; operatorName: string; remarks: string | null; reportedBy: string; reversedAt: string | null; reversedBy: string | null; reversalReason: string | null }
export interface WorkOrder {
  id: number; number: string; planId: number | null; planNumber: string | null; planLineId: number | null; sourceWarehouse: string | null; wipWarehouse: string | null; scrapWarehouse: string | null; plannedStart: string | null; plannedEnd: string | null; itemCode: string; itemName: string | null; warehouse: string; quantity: number;
  executionMode: 'JobCard' | 'Direct'; routingId: number | null; routingCode: string | null; routingVersion: number | null; bomCode: string; dueDate: string | null; status: string; remarks: string | null;
  version: number; completedQty: number; rejectedQty: number; reworkedQty: number; remainingQty: number; materials: Material[]; operations: Step[]; jobCards: JobCard[]; reports: Report[];
  mrpId: number | null; mrpNumber: string | null; mrpVersionNo: number | null; approvedQty: number | null; salesOrderNum: number | null; customerCode: string | null;
  priority: string | null; planner: string | null; partiallyCompleted: boolean; createdAt: string; createdBy: string; startedAt: string | null; completedAt: string | null;
  bomSource: 'SAP' | 'Portal' | null; bomRef: string | null; bomVersion: number | null;
  soDocEntry?: number | null; soLineNum?: number | null; useMultiLevel?: boolean | null;
  transferAgainst?: 'WorkOrder' | 'JobCard'; skipTransfer?: boolean; backflush?: 'Manual' | 'BOM' | 'Transferred'; fgPerOperation?: boolean; processLossQty?: number; manufacturingMethod?: 'A' | 'B' | 'C';
}
export interface PlanLineForOrder { planId: number; planLineId: number; planName: string; itemCode: string; itemName: string | null; warehouse: string; quantity: number; open: number }
export interface OrderInput {
  planId: number | null; planLineId: number | null; quantity: number; executionMode: string; routingId: number | null; remarks: string | null; version: number;
  itemCode: string; warehouse: string | null; sourceWarehouse: string | null; wipWarehouse: string | null; scrapWarehouse: string | null; plannedStart: string | null; dueDate: string | null;
  bomSource: string | null; bomRef: string | null; bomVersion: number | null; priority?: string | null; planner?: string | null;
  /** One key per Create click: a repeated submission returns the work order the first one made. */
  requestKey?: string | null;
  /** The SAP sales order line (DocEntry, LineNum) the order is planned against; both null = planned without a sales order. */
  salesOrderEntry?: number | null; salesOrderLine?: number | null;
  useMultiLevel?: boolean | null;
}
/** An open SAP sales order line of an item, with what is left after plans, MRPs and other work orders. */
export interface DemandOption {
  docEntry: number; docNum: number; lineNum: number; customerCode: string; customerName: string | null; requiredDate: string; warehouse: string | null; ordered: number; open: number;
  onWorkOrders: number; plannedByPlans: number; coveredByMrp: number; remaining: number; status: string; note: string | null; workOrders: string[];
}
export interface ConnectionItem { number: string; kind: string; link: string; status: string | null }
export interface WorkOrderConnection { group: string; kind: string; items: ConnectionItem[]; note: string | null }
export interface BomWorkOrderRow {
  id: number; number: string; status: string; itemCode: string; bomSource: string | null; bomRef: string | null; bomVersion: number | null; quantity: number; completedQty: number;
  rejectedQty: number; remainingQty: number; salesOrderNum: number | null; soLineNum: number | null; customerCode: string | null; planId: number | null; planNumber: string | null;
  mrpId: number | null; mrpNumber: string | null; plannedStart: string | null; dueDate: string | null; createdAt: string;
}
export interface BomDemandRow { kind: string; reference: string; link: string | null; demand: number | null; onWorkOrders: number; plannedElsewhere: number; remaining: number | null; note: string | null }
export interface BomUsage {
  bomSource: string; bomCode: string; plannedQty: number; completedQty: number; rejectedQty: number; openQty: number; workOrderCount: number; cancelledCount: number;
  workOrders: BomWorkOrderRow[]; demand: BomDemandRow[];
}
export interface Preview { itemCode: string; itemName: string | null; warehouse: string | null; materials: Material[]; operations: Step[]; plannedStart: string; plannedEnd: string | null; plannedMinutes: number; warnings: string[]; routingId: number | null; routingCode: string | null; routingSuggested: boolean;
  bomSource: string | null; bomRef: string | null; bomVersion: number | null; operationsFrom: 'BOM' | 'Routing' | 'None'; materialCost: number; operationCost: number }
export interface RoutingOption { id: number; code: string; versionNo: number; name: string | null; operations: number }
export interface RoutingOptions { options: RoutingOption[]; suggestedId: number | null; message: string | null }
export interface CardInput { workOrderId: number; operationRowId: number; quantity: number; workstationId: number | null; operatorName: string | null; supervisorName: string | null; version: number; plannedStart?: string | null; plannedEnd?: string | null; instructions?: string | null }
export interface ReportInput { requestKey: string; operationRowId: number | null; goodQty: number; rejectedQty: number; productionDate: string; operatorName: string | null; remarks: string | null }

export interface MaterialProgress {
  itemCode: string; itemName: string | null; uom: string | null; warehouse: string | null; operationSeq: number | null; rate: number; required: number; scrapAllowance: number;
  transferred: number; issued: number; consumed: number; returned: number; scrapped: number; cap: number; inWip: number; atOperation: number; remaining: number; pendingTransfer: number; variance: number;
}
export interface MaterialMovement {
  transferId?: number | null; transferNumber?: string | null; uom?: string | null; referenceNo?: string | null; sapDocRef?: string | null;
  id: number; workOrderId: number; workOrderNumber: string; jobCardId: number | null; operationSeq: number | null; movementType: string; itemCode: string; itemName: string | null; quantity: number;
  fromWarehouse: string | null; toWarehouse: string | null; batchNo: string | null; reason: string | null; movementDate: string; status: string; sapStatus: string; createdBy: string; reversalReason: string | null;
}
export interface MaterialView { materials: MaterialProgress[]; movements: MaterialMovement[]; notStocked?: string[] }
export interface MovementInput { requestKey: string; movementType: string; itemCode: string; quantity: number; fromWarehouse: string | null; toWarehouse: string | null; jobCardId: number | null; batchNo: string | null; reason: string | null; batches?: BatchAllocation[] | null }
export interface Receipt { id: number; workOrderNumber: string; reportId: number | null; reworkId: number | null; itemCode: string; quantity: number; warehouse: string; batchNo: string | null; qualityStatus: string; unitCost: number; totalCost: number; receiptDate: string; status: string; sapStatus: string; reversalReason: string | null; processLossQty?: number; batchManufacturingDate?: string | null; batchExpiryDate?: string | null; batchIsNew?: boolean | null }
export interface QualityParam { position: number; name: string; paramType: 'Numeric' | 'PassFail'; targetValue: number | null; minValue: number | null; maxValue: number | null; unit: string | null }
export interface QualityTemplate { id: number; code: string; name: string; inspectionType: 'Incoming' | 'InProcess' | 'Final'; status: string; version: number; parameters: number; params: QualityParam[] }
export interface Inspection { id: number; number: string; templateName: string; inspectionType: string; workOrderNumber: string; jobCardId: number | null; operationRowId: number | null; itemCode: string; sampleQty: number; status: string; inspectorName: string; inspectedAt: string; results: { paramName: string; actualValue: number | null; passed: boolean; unit: string | null }[] }
export interface ScrapEntry { batchNo?: string | null; batchAllocation?: string; id: number; kind: string; itemCode: string; quantity: number; reason: string; warehouse: string | null; amount: number; scrapDate: string; status: string; sapStatus: string; createdBy: string }
export interface ReworkOrder { batchNo?: string | null; resultBatchNo?: string | null; id: number; number: string; itemCode: string; quantity: number; reason: string; instructions: string | null; status: string; goodQty: number; scrapQty: number; version: number }
export interface QualityOverview { pool: { rejected: number; scrapped: number; inRework: number; open: number }; scrap: ScrapEntry[]; rework: ReworkOrder[] }
export interface MachineCandidate {
  workstationId: number; code: string; name: string; sources: string[]; hoursPerDay: number; utilization: number; start: string | null; end: string | null; costEstimate: number | null;
  deliveryRisk: string; slackDays: number | null; score: number | null; rank: number; explanation: string[];
}
export interface MachineRecommendation {
  workOrderId: number; number: string; dueDate: string | null; note: string;
  operations: { operationRowId: number; sequence: number; operationName: string; currentWorkstationId: number; currentWorkstation: string; minutes: number; recommendedId: number | null; recommended: string | null;
    candidates: MachineCandidate[]; excluded: { name: string; reason: string }[]; warnings: string[] }[];
}
export interface MaterialReadiness {
  itemCode: string; itemName: string | null; uom: string | null; warehouse: string | null; operationSeq: number | null; perUnit: number; required: number; transferred: number; issued: number; consumed: number;
  stillToTransfer: number; onHand: number; committed: number; portalHeld: number; available: number; incoming: number; shortage: number; readiness: string; rate: number; estimatedCost: number; stocked: boolean;
}
export interface MaterialAmendment { itemCode: string; fromQty: number | null; toQty: number; workOrderStatus: string; reason: string | null; changedBy: string; changedAt: string }
export interface CostLine { key: string; name: string; plannedQty: number; actualQty: number; rate: number; planned: number; actual: number | null }
export interface WorkOrderCosting {
  plannedMaterial: number; actualMaterial: number; plannedScrapAllowance: number; plannedLabour: number | null; actualLabour: number | null; plannedMachine: number; actualMachine: number | null;
  scrapCost: number; reworkCost: number | null; plannedTotal: number; actualTotal: number; variance: number; plannedPerUnit: number; actualPerUnit: number | null; notes: string[]; materials: CostLine[]; operations: CostLine[];
  plannedOverhead: number | null; actualOverhead: number | null; categories: { name: string; planned: number | null; actual: number | null; variance: number | null; missing: string[] }[] | null;
  plannedTotalComplete: number | null; actualTotalComplete: number | null; actualUnitCostComplete: number | null; calculation: CalcStep[] | null;
}
export interface TransferLineView {
  itemCode: string; itemName: string | null; uom: string | null; required: number; scrapAllowance: number; transferred: number; pending: number; excessRoom: number; sourceWarehouse: string;
  available: number; readiness: string; issued: number; consumed: number; inWip: number; stocked: boolean;
}
export interface TransferPlan { workOrderId: number; number: string; itemCode: string; itemName: string | null; quantity: number; status: string; sourceWarehouse: string | null; wipWarehouse: string | null; canTransfer: boolean; blocked: string | null; lines: TransferLineView[]; sapNote: string }
export interface TransferDocument {
  id: number; number: string; workOrderId: number; workOrderNumber: string; transferDate: string; toWarehouse: string; referenceNo: string | null; remarks: string | null; excessReason: string | null; status: string;
  createdBy: string; createdAt: string; reversedAt: string | null; reversedBy: string | null; reversalReason: string | null; postedToSap: boolean;
  skipped: { itemCode: string; wanted: number; available: number; warehouse: string }[];
  lines: { movementId: number; itemCode: string; itemName: string | null; uom: string | null; quantity: number; fromWarehouse: string | null; toWarehouse: string | null; batchNo: string | null; status: string; sapStatus: string }[];
}
export interface TimeLog { id: number; kind: string; operatorName: string | null; startedAt: string; endedAt: string | null; reason: string | null }

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;
const clean = (q: Record<string, unknown>) => Object.fromEntries(Object.entries(q).filter(([, v]) => v !== '' && v !== undefined && v !== null));

/** One key per intended submission: a double click or a retry sends the same key and counts once. */
/** Material Consumption on the work order (job card transfer mode): each card's components, per batch. */
export interface CardBatchBalance { batchNo: string | null; transferred: number; consumed: number; returned: number; available: number }
export interface CardConsumptionLine {
  jobCardId: number; jobCard: string; cardStatus: string; sequence: number; operationName: string; itemCode: string; itemName: string | null; uom: string | null;
  batchManaged: boolean; warehouse: string | null; required: number; transferred: number; consumed: number; returned: number; available: number;
  canConsume: boolean; blocked: string | null; batches: CardBatchBalance[];
}
export interface WorkOrderConsumptionView {
  workOrderId: number; number: string; status: string; mode: 'JobCard' | 'WorkOrder' | 'SkipTransfer'; backflush: string; allowed: boolean; blocked: string | null;
  wipWarehouse: string | null; sourceWarehouse: string | null; lines: CardConsumptionLine[]; sapPosting: string; returns: CardReturnRecord[];
}
export interface CardReturnRecord {
  movementId: number; jobCardId: number; jobCard: string; operationSeq: number | null; itemCode: string; itemName: string | null; batchNo: string | null; quantity: number;
  fromWarehouse: string | null; toWarehouse: string | null; movementDate: string; status: string; reason: string | null; createdBy: string; createdAt: string;
}
export interface ClosureControls {
  requireZeroWipBeforeClose: boolean; allowProductionVariance: boolean; productionVarianceTolerancePct: number; allowMaterialVariance: boolean; materialVarianceTolerancePct: number;
  approveProductionVariance: boolean; approveMaterialVariance: boolean; approveCostVariance: boolean; costVarianceTolerancePct: number; allowReopen: boolean; approveReopen: boolean;
}
export interface ManufacturingConfig extends ClosureControls { requireFgReceiptBeforeFinish: boolean; version: number; updatedBy: string | null; updatedAt: string | null }
export type ManufacturingConfigInput = Partial<ClosureControls> & { requireFgReceiptBeforeFinish?: boolean; version: number };

// ---- work order closure (server-calculated; nothing sent from the screen is trusted)
export type ClosureStateName = 'Ready' | 'Blocked' | 'ApprovalRequired' | 'PendingApproval' | 'ApprovedWithVariance' | 'Closed';
export interface ClosureHeader {
  workOrderId: number; number: string; itemCode: string; itemName: string | null; bomCode: string; bomSource: string | null; bomRef: string | null; bomVersion: number | null;
  plannedQty: number; completedQty: number; executionMode: string; transferMode: string; backflush: string; status: string; warehouse: string; sourceWarehouse: string | null; wipWarehouse: string | null;
  createdBy: string; createdAt: string; releasedAt: string | null; startedAt: string | null; finishedAt: string | null; closedAt: string | null; closedBy: string | null;
}
export interface ProductionRecon {
  planned: number; good: number; recoveredByRework: number; grossRejected: number; rejected: number; productScrapped: number; reworkScrapped: number; inRework: number; openRejected: number;
  remaining: number; overProduced: number; received: number; processLoss: number; pendingReceipt: number; accepted: number; varianceQty: number; variancePct: number; reportsCounted: number; reportsReversed: number;
  formula: string; receiptFormula: string; acceptedFormula: string;
}
export interface MaterialReconLine {
  itemCode: string; itemName: string | null; uom: string | null; sourceWarehouse: string | null; bomRequired: number; plannedRequired: number; amended: boolean; scrapAllowance: number;
  transferred: number; issued: number; consumed: number; returned: number; scrapped: number; wip: number; actualUse: number; varianceQty: number; variancePct: number | null; rate: number;
}
export interface MaterialBatchLine {
  jobCardId: number | null; jobCard: string | null; operationSeq: number | null; itemCode: string; batchNo: string | null; fromWarehouse: string | null; wipWarehouse: string | null;
  transferred: number; issued: number; consumed: number; returned: number; wip: number;
}
export interface WipLine { itemCode: string; jobCardId: number | null; jobCard: string | null; batchNo: string | null; warehouse: string | null; quantity: number; origin: string; link: string }
export interface QualityRecon {
  inspections: number; passed: number; failed: number; qcSteps: number; qcStepsPassed: number; latestFinal: string | null; rejectedQty: number; openRejected: number; openRework: number;
  qualityHolds: number; pending: FinishItem[];
}
export interface CostCategory { name: string; planned: number | null; actual: number | null; variance: number | null; missing: string[] }
export interface CostRecon {
  categories: CostCategory[]; plannedTotal: number | null; actualTotal: number | null; variance: number | null; variancePct: number | null; plannedUnitCost: number | null; actualUnitCost: number | null;
  complete: boolean; unknown: string[]; scrapCost: number; reworkCost: number | null; notes: string[];
}
export type VarianceOutcome = 'None' | 'WithinTolerance' | 'NeedsApproval' | 'Blocked' | 'Noted';
export interface VarianceCheck { kind: 'Production' | 'Material' | 'Cost'; label: string; pct: number | null; tolerancePct: number; outcome: VarianceOutcome; message: string }
export interface ClosureRequest {
  id: number; number: string; workOrderId: number; workOrderNumber: string; kind: 'Close' | 'Reopen'; status: string; stale: boolean; fingerprint: string | null; closureId: number | null;
  productionVariancePct: number | null; materialVariancePct: number | null; costVariancePct: number | null; wipQty: number; approvalReasons: string | null; explanation: string;
  requestedBy: string; requestedAt: string; decidedBy: string | null; decidedAt: string | null; decisionComment: string | null; version: number; itemCode: string | null;
}
export interface ClosureReview {
  calculationVersion: string; state: ClosureStateName; canClose: boolean; canRequestApproval: boolean; needsApproval: boolean; remarksRequired: boolean; fingerprint: string; version: number;
  header: ClosureHeader; production: ProductionRecon; materials: MaterialReconLine[]; batches: MaterialBatchLine[]; wip: WipLine[]; wipQty: number; quality: QualityRecon; cost: CostRecon;
  variances: VarianceCheck[]; blocking: FinishItem[]; approvalReasons: string[]; notes: FinishItem[]; request: ClosureRequest | null; settings: ManufacturingConfig;
  sources: Record<string, number[]>;
}
export interface ClosureRecord {
  id: number; workOrderId: number; closureNo: number; status: 'Active' | 'Reopened'; readiness: string; calculationVersion: string; productionVariancePct: number | null; materialVariancePct: number | null;
  costVariancePct: number | null; remarks: string | null; closedBy: string; closedAt: string; closeRequestId: number | null; reopenedFromRequestId: number | null; reopenRequestId: number | null;
  reopenedBy: string | null; reopenedAt: string | null; reopenReason: string | null; approvalStatus: string;
}
export interface ClosureHistory { workOrderId: number; number: string; status: string; closures: ClosureRecord[]; requests: ClosureRequest[] }
export interface ClosureSnapshot {
  closureNo: number; readiness: string; calculationVersion: string; fingerprint: string; closedBy: string; closedAt: string; remarks: string | null; closeRequestId: number | null;
  reopenedFromRequestId: number | null; reconciliation: ClosureReview; approvals: ClosureRequest[];
}
export interface ClosureSnapshotView { closure: ClosureRecord; snapshot: ClosureSnapshot; intact: boolean }
export interface ReopenResult { outcome: 'PendingApproval' | 'Reopened'; request: ClosureRequest; order: WorkOrder }
export interface WorkOrderMoveBody { requestKey: string; lines: { jobCardId: number; itemCode: string; batchNo: string | null; quantity: number }[]; reason: string | null }
export interface FinishItem { kind: string; message: string; link: string | null; linkLabel: string | null }
export interface WorkOrderFinishCheck {
  workOrderId: number; number: string; status: string; mode: string; version: number; canFinish: boolean; remainingQty: number;
  blocking: FinishItem[]; needReason: FinishItem[]; notes: FinishItem[]; requireFgReceipt: boolean; pendingReceiptQty: number;
}

export const newKey = () => `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 12)}`;

export const execution = {
  orders: (q: Record<string, unknown>) => unwrap<Paged<WorkOrder>>(apiClient.get('/ppc/work-orders', { params: clean(q) })),
  order: (id: number) => unwrap<WorkOrder>(apiClient.get(`/ppc/work-orders/${id}`)),
  orderHistory: (id: number) => unwrap<AuditEntry[]>(apiClient.get(`/ppc/work-orders/${id}/history`)),
  routingOptions: (itemCode: string) => unwrap<RoutingOptions>(apiClient.get('/ppc/work-orders/routing-options', { params: { itemCode } })),
  generateCards: (id: number, version: number) => unwrap<WorkOrder>(apiClient.post(`/ppc/work-orders/${id}/job-cards/generate`, { version })),
  planLines: () => unwrap<PlanLineForOrder[]>(apiClient.get('/ppc/work-orders/plan-lines')),
  createOrder: (body: OrderInput) => unwrap<WorkOrder>(apiClient.post('/ppc/work-orders', body)),
  demandFor: (itemCode: string) => unwrap<DemandOption[]>(apiClient.get('/ppc/work-orders/demand', { params: { itemCode } })),
  connections: (id: number) => unwrap<WorkOrderConnection[]>(apiClient.get(`/ppc/work-orders/${id}/connections`)),
  byBom: (source: string, code: string) => unwrap<BomUsage>(apiClient.get('/ppc/work-orders/by-bom', { params: { source, code } })),
  previewDraft: (id: number, body: OrderInput) => unwrap<Preview>(apiClient.post(`/ppc/work-orders/${id}/preview`, body, { timeout: 120_000 })),
  savedBom: (id: number) => unwrap<import('../bom/api').BomDocument>(apiClient.get(`/ppc/work-orders/${id}/bom`)),
  preview: (body: OrderInput) => unwrap<Preview>(apiClient.post('/ppc/work-orders/preview', body, { timeout: 120_000 })),
  updateOrder: (id: number, body: OrderInput) => unwrap<WorkOrder>(apiClient.put(`/ppc/work-orders/${id}`, body)),
  reverse: (id: number, reportId: number, reason: string) => unwrap<WorkOrder>(apiClient.post(`/ppc/work-orders/${id}/reports/${reportId}/reverse`, { reason })),
  updateCard: (id: number, body: CardInput) => unwrap<JobCard>(apiClient.put(`/ppc/job-cards/${id}`, body)),
  /** generateCards: omitted = the server's default (release makes the job cards); false = release without job cards. */
  moveOrder: (id: number, to: string, version: number, reason: string | null, generateCards?: boolean) => unwrap<WorkOrder>(apiClient.put(`/ppc/work-orders/${id}/status`, { to, version, reason, generateCards })),
  setWarehouses: (id: number, body: { sourceWarehouse: string | null; wipWarehouse: string | null; scrapWarehouse: string | null; version: number }) => unwrap<WorkOrder>(apiClient.put(`/ppc/work-orders/${id}/warehouses`, body)),
  duplicateOrder: (id: number) => unwrap<WorkOrder>(apiClient.post(`/ppc/work-orders/${id}/duplicate`, null)),
  readiness: (id: number) => unwrap<MaterialReadiness[]>(apiClient.get(`/ppc/work-orders/${id}/material-readiness`)),
  amendments: (id: number) => unwrap<MaterialAmendment[]>(apiClient.get(`/ppc/work-orders/${id}/material-amendments`)),
  amendMaterial: (id: number, body: { itemCode: string; requiredQty: number; reason: string | null; version: number }) => unwrap<WorkOrder>(apiClient.post(`/ppc/work-orders/${id}/material-amendments`, body)),
  bulkMove: (id: number, body: { requestKey: string; movementType: 'Issue' | 'Consumption' | 'Return'; lines: { itemCode: string; quantity: number }[]; reason: string | null }) =>
    unwrap<{ saved: { itemCode: string; quantity: number }[]; failed: { itemCode: string; message: string }[]; view: MaterialView }>(apiClient.post(`/ppc/work-orders/${id}/movements/bulk`, body)),
  transferPlan: (id: number) => unwrap<TransferPlan>(apiClient.get(`/ppc/work-orders/${id}/transfer-plan`)),
  transfers: (id: number) => unwrap<TransferDocument[]>(apiClient.get(`/ppc/work-orders/${id}/transfers`)),
  allTransfers: () => unwrap<TransferDocument[]>(apiClient.get('/ppc/material-transfers')),
  transfer: (id: number, body: { requestKey: string; toWarehouse: string | null; transferDate: string | null; referenceNo: string | null; remarks: string | null; excessReason: string | null; skipShort: boolean; lines: { itemCode: string; quantity: number; fromWarehouse: string | null; batchNo: string | null; batches?: BatchAllocation[] | null }[] }) =>
    unwrap<TransferDocument>(apiClient.post(`/ppc/work-orders/${id}/transfers`, body)),
  reverseTransfer: (id: number, transferId: number, reason: string) => unwrap<TransferDocument>(apiClient.post(`/ppc/work-orders/${id}/transfers/${transferId}/reverse`, { reason })),
  cardConsumption: (id: number) => unwrap<WorkOrderConsumptionView>(apiClient.get(`/ppc/work-orders/${id}/card-consumption`)),
  consumeCards: (id: number, body: WorkOrderMoveBody) => unwrap<WorkOrderConsumptionView>(apiClient.post(`/ppc/work-orders/${id}/card-consumption`, body)),
  /** Under the stores' page (material-transfers): store managers may return unused job card material without any work order permission. */
  returnCards: (id: number, body: WorkOrderMoveBody) => unwrap<WorkOrderConsumptionView>(apiClient.post(`/ppc/material-transfers/work-orders/${id}/card-returns`, body)),
  manufacturingConfig: () => unwrap<ManufacturingConfig>(apiClient.get('/ppc/manufacturing-settings')),
  saveManufacturingConfig: (body: ManufacturingConfigInput) => unwrap<ManufacturingConfig>(apiClient.put('/ppc/manufacturing-settings', body)),
  closureReview: (id: number) => unwrap<ClosureReview>(apiClient.get(`/ppc/work-orders/${id}/closure`)),
  requestClosure: (id: number, body: { requestKey: string; fingerprint: string; explanation: string }) => unwrap<ClosureRequest>(apiClient.post(`/ppc/work-orders/${id}/closure/requests`, body)),
  decideClosure: (id: number, requestId: number, action: 'approve' | 'reject' | 'cancel', body: { comment: string; version: number }) =>
    unwrap<ClosureRequest>(apiClient.post(`/ppc/work-orders/${id}/closure/requests/${requestId}/${action}`, body)),
  close: (id: number, body: { requestKey: string; fingerprint: string; remarks: string | null; version: number }) => unwrap<WorkOrder>(apiClient.post(`/ppc/work-orders/${id}/close`, body)),
  closureHistory: (id: number) => unwrap<ClosureHistory>(apiClient.get(`/ppc/work-orders/${id}/closures`)),
  closureSnapshot: (id: number, closureNo: number) => unwrap<ClosureSnapshotView>(apiClient.get(`/ppc/work-orders/${id}/closures/${closureNo}`)),
  reopen: (id: number, body: { requestKey: string; reason: string; explanation: string }) => unwrap<ReopenResult>(apiClient.post(`/ppc/work-orders/${id}/reopen`, body)),
  closureApprovals: (status: string | null, kind: string | null) => unwrap<ClosureRequest[]>(apiClient.get('/ppc/work-orders/closure-approvals', { params: clean({ status, kind }) })),
  finishCheck: (id: number) => unwrap<WorkOrderFinishCheck>(apiClient.get(`/ppc/work-orders/${id}/finish-check`)),
  finish: (id: number, version: number, reason: string | null) => unwrap<WorkOrder>(apiClient.post(`/ppc/work-orders/${id}/finish`, { version, reason })),
  costing: (id: number) => unwrap<WorkOrderCosting>(apiClient.get(`/ppc/work-orders/${id}/costing`)),
  deleteOrder: (id: number, version: number) => unwrap<boolean>(apiClient.delete(`/ppc/work-orders/${id}`, { params: { version } })),
  reportOrder: (id: number, body: ReportInput) => unwrap<WorkOrder>(apiClient.post(`/ppc/work-orders/${id}/reports`, body)),
  cards: (q: Record<string, unknown>) => unwrap<Paged<JobCard>>(apiClient.get('/ppc/job-cards', { params: clean(q) })),
  createCard: (body: CardInput) => unwrap<JobCard>(apiClient.post('/ppc/job-cards', body)),
  moveCard: (id: number, to: string, version: number, reason?: string | null) => unwrap<JobCard>(apiClient.put(`/ppc/job-cards/${id}/status`, { to, version, reason: reason ?? null })),
  reportCard: (id: number, body: ReportInput) => unwrap<JobCard>(apiClient.post(`/ppc/job-cards/${id}/reports`, body)),
  machines: (id: number) => unwrap<MachineRecommendation>(apiClient.get(`/ppc/work-orders/${id}/machine-recommendations`)),
  assignMachine: (id: number, operationRowId: number, body: { workstationId: number; reason: string; version: number }) =>
    unwrap<WorkOrder>(apiClient.put(`/ppc/work-orders/${id}/operations/${operationRowId}/workstation`, body)),
  card: (id: number) => unwrap<JobCard>(apiClient.get(`/ppc/job-cards/${id}`)),
  cardSequence: (id: number) => unwrap<JobCardSequence>(apiClient.get(`/ppc/job-cards/${id}/sequence`)),
  cardConnections: (id: number) => unwrap<WorkOrderConnection[]>(apiClient.get(`/ppc/job-cards/${id}/connections`)),
  cardHistory: (id: number) => unwrap<AuditEntry[]>(apiClient.get(`/ppc/job-cards/${id}/history`)),
  timeLogs: (cardId: number) => unwrap<TimeLog[]>(apiClient.get(`/ppc/job-cards/${cardId}/time-logs`)),
  materials: (id: number) => unwrap<MaterialView>(apiClient.get(`/ppc/work-orders/${id}/materials`)),
  move: (id: number, body: MovementInput) => unwrap<MaterialView>(apiClient.post(`/ppc/work-orders/${id}/movements`, body)),
  reverseMove: (id: number, movementId: number, reason: string) => unwrap<MaterialView>(apiClient.post(`/ppc/work-orders/${id}/movements/${movementId}/reverse`, { reason })),
  receipts: (id: number) => unwrap<Receipt[]>(apiClient.get(`/ppc/work-orders/${id}/receipts`)),
  receive: (id: number, body: { requestKey: string; reportId: number | null; reworkId: number | null; warehouse: string | null; batchNo: string | null; processLossQty?: number; batchMode?: 'New' | 'Existing' | null; batchManufacturingDate?: string | null; batchExpiryDate?: string | null }) => unwrap<Receipt[]>(apiClient.post(`/ppc/work-orders/${id}/receipts`, body)),
  reverseReceipt: (id: number, receiptId: number, reason: string) => unwrap<Receipt[]>(apiClient.post(`/ppc/work-orders/${id}/receipts/${receiptId}/reverse`, { reason })),
  quality: (id: number) => unwrap<QualityOverview>(apiClient.get(`/ppc/work-orders/${id}/quality`)),
  scrap: (id: number, body: { requestKey: string; kind: string; itemCode: string | null; quantity: number; reason: string; batchNo?: string | null }) => unwrap<QualityOverview>(apiClient.post(`/ppc/work-orders/${id}/scrap`, body)),
  reverseScrap: (id: number, scrapId: number, reason: string) => unwrap<QualityOverview>(apiClient.post(`/ppc/work-orders/${id}/scrap/${scrapId}/reverse`, { reason })),
  rework: (id: number, body: { quantity: number; reason: string; instructions: string | null; batchNo?: string | null }) => unwrap<QualityOverview>(apiClient.post(`/ppc/work-orders/${id}/rework`, body)),
  moveRework: (id: number, reworkId: number, body: { to: string; version: number; goodQty: number; scrapQty: number; reason: string | null }) => unwrap<QualityOverview>(apiClient.put(`/ppc/work-orders/${id}/rework/${reworkId}/status`, body)),
  templates: (q: Record<string, unknown>) => unwrap<Paged<QualityTemplate>>(apiClient.get('/ppc/quality/templates', { params: clean(q) })),
  template: (id: number) => unwrap<QualityTemplate>(apiClient.get(`/ppc/quality/templates/${id}`)),
  inspections: (q: Record<string, unknown>) => unwrap<Paged<Inspection>>(apiClient.get('/ppc/quality/inspections', { params: clean(q) })),
  inspect: (id: number, body: { requestKey: string; templateId: number; jobCardId: number | null; operationRowId: number | null; itemCode: string | null; sampleQty: number; remarks: string | null; results: { position: number; actualValue: number | null; passed: boolean | null }[] }) =>
    unwrap<Inspection>(apiClient.post(`/ppc/work-orders/${id}/inspections`, body))
};
