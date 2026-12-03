import { apiClient } from '../../../api/client';
import type { CalcStep } from '../kit/CalculationSteps';

/**
 * Machine recommendations for proposed production (sales order → MRP preview). Advisory: nothing here reserves a machine,
 * creates a work order or writes to SAP. The server checks every manual choice again; the page only offers eligible machines.
 */
export type RecLineStatus = 'NotEvaluated' | 'RecommendationAvailable' | 'ManualSelectionRequired' | 'NoSuitableMachine' | 'CapacityConflict' | 'RecalculationRequired' | 'Scheduled';
export type RecState = 'NotEvaluated' | 'Current' | 'Stale' | 'Superseded';

export interface RecFactor { factor: string; weight: number; score: number | null; detail: string }
export interface RecCandidate {
  workstationId: number; code: string; name: string; department: string | null; compatibility: string; rank: number; score: number | null; requiredHours: number;
  availableHours: number; workloadHours: number; utilization: number; start: string; end: string; delivery: string; slackDays: number | null; estimatedCost: number | null;
  efficiencyPercent: number | null; factors: RecFactor[]; reasons: string[]; whyLower: string | null;
}
export interface RecExcluded { workstationId: number; code: string; name: string; result: string; reason: string }
export interface RecMaterial { itemCode: string; itemName: string | null; required: number; available: number | null; shortage: number | null; expected: string | null }
export interface RecDetail { candidates: RecCandidate[]; excluded: RecExcluded[]; steps: CalcStep[]; warnings: string[]; explanation: string[]; dependencies: string[]; materials: RecMaterial[] }
export interface RecLine {
  id: number; requirementId: number | null; itemCode: string; itemName: string | null; level: number; bomSource: string | null; bomRef: string | null; bomVersion: number | null; makeQty: number;
  requiredDate: string | null; operationSeq: number; operationId: number | null; operationName: string | null; requiredWorkstationId: number | null; requiredWorkstation: string | null;
  recommendedWorkstationId: number | null; recommended: string | null; selectedWorkstationId: number | null; selected: string | null; selectionMode: 'Recommended' | 'Manual';
  selectionReason: string | null; selectedBy: string | null; selectedAt: string | null; status: RecLineStatus; machineStatus: string | null; materialStatus: string | null;
  requiredHours: number | null; availableHours: number | null; plannedStart: string | null; plannedEnd: string | null; score: number | null; detail: RecDetail; version: number; scheduledOn: string | null;
}
export interface RecNotPlanned { itemCode: string; itemName: string | null; netQty: number; makeQty: number; buyQty: number; reason: string }
export interface RecCounts {
  recommended: number; alternatives: number; capacityConflicts: number; noSuitableMachine: number; materialIssues: number; manualSelectionRequired: number; scheduled: number; recalculationRequired: number;
}
export interface RecWeights { compatibility: number; capacity: number; delivery: number; workload: number; cost: number; version: number }
export interface RecSnapshot {
  id: number | null; mrpId: number; mrpNumber: string; versionNo: number; versionStatus: string; currentVersionNo: number; salesOrderNum: number | null; customer: string | null; company: string;
  calculatedAt: string | null; calculatedBy: string | null; trigger: string | null; state: RecState; staleReasons: string[]; horizonFrom: string | null; horizonTo: string | null;
  totalMakeQty: number; totalBuyQty: number; totalOperations: number; machinesEvaluated: number; unassigned: number; counts: RecCounts; weights: RecWeights;
  lines: RecLine[]; notPlanned: RecNotPlanned[]; note: string;
}
export interface RecHistoryRow { id: number; versionNo: number; trigger: string; status: string; calculatedAt: string; calculatedBy: string; lines: number; recommended: number; conflicts: number; noMachine: number; manual: number }
export interface RecWorkOrderCheck {
  operationRowId: number; sequence: number; operationName: string; currentWorkstationId: number; currentWorkstation: string; mrpWorkstationId: number | null; mrpWorkstation: string | null;
  selectionMode: string | null; score: number | null; result: 'InUse' | 'Valid' | 'Invalid' | 'NoRecommendation'; message: string; start: string | null; end: string | null;
}
export interface RecWorkOrderReview { workOrderId: number; number: string; mrpId: number | null; mrpVersionNo: number | null; recommendationId: number | null; operations: RecWorkOrderCheck[]; note: string }
export interface RecSummaryRow { mrpId: number; mrpNumber: string; versionNo: number; salesOrderNum: number | null; customer: string | null; state: RecState; lines: number; recommended: number; conflicts: number; noMachine: number; manual: number; calculatedAt: string | null }
export interface RecSummary { evaluated: number; notEvaluated: number; recalculationRequired: number; counts: RecCounts; runs: RecSummaryRow[] }

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;

export const recommendations = {
  forMrp: (mrpId: number, version?: number) => unwrap<RecSnapshot>(apiClient.get(`/ppc/mrp-runs/${mrpId}/machine-recommendations`, { params: version ? { version } : {} })),
  /** Returns the up-to-date calculation, or calculates it once; force recalculates. */
  calculate: (mrpId: number, force = false, versionNo?: number) => unwrap<RecSnapshot>(apiClient.post(`/ppc/mrp-runs/${mrpId}/machine-recommendations`, { force, versionNo: versionNo ?? null })),
  history: (mrpId: number) => unwrap<RecHistoryRow[]>(apiClient.get(`/ppc/mrp-runs/${mrpId}/machine-recommendations/history`)),
  get: (id: number) => unwrap<RecSnapshot>(apiClient.get(`/ppc/machine-recommendations/${id}`)),
  select: (lineId: number, workstationId: number, reason: string | null, version: number) =>
    unwrap<RecSnapshot>(apiClient.put(`/ppc/machine-recommendations/lines/${lineId}/selection`, { workstationId, reason, version })),
  summary: () => unwrap<RecSummary>(apiClient.get('/ppc/machine-recommendations/summary')),
  weights: () => unwrap<RecWeights>(apiClient.get('/ppc/machine-recommendations/settings')),
  saveWeights: (w: RecWeights) => unwrap<RecWeights>(apiClient.put('/ppc/machine-recommendations/settings', w)),
  workOrderCheck: (workOrderId: number) => unwrap<RecWorkOrderReview>(apiClient.get(`/ppc/work-orders/${workOrderId}/mrp-machine-check`))
};

/** The summary shared by list badges (one request for a page with many rows), kept for 30 seconds. */
let cachedSummary: { at: number; value: Promise<RecSummary> } | null = null;
export function sharedSummary(): Promise<RecSummary> {
  if (!cachedSummary || Date.now() - cachedSummary.at > 30_000) {
    const value = recommendations.summary();
    value.catch(() => { cachedSummary = null; });
    cachedSummary = { at: Date.now(), value };
  }
  return cachedSummary.value;
}

export const REC_STATE_TEXT: Record<RecState, string> = {
  NotEvaluated: 'Not evaluated', Current: 'Up to date', Stale: 'Recalculation required', Superseded: 'Superseded'
};
