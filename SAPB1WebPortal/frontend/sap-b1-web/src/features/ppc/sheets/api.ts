import { apiClient } from '../../../api/client';
import type { AuditEntry } from '../masters/api';

export type SheetKind = 'distillation-sheets' | 'batch-sheets';
export type Kind = 'Input' | 'Output' | 'Residue' | 'VapourLoss' | 'OtherLoss';
export const KINDS: { value: Kind; label: string }[] = [
  { value: 'Input', label: 'Input' }, { value: 'Output', label: 'Output' }, { value: 'Residue', label: 'Residue' }, { value: 'VapourLoss', label: 'Vapour loss' }, { value: 'OtherLoss', label: 'Other loss' }
];

export interface SheetSummary {
  id: number; workOrderId: number; sheetNo: number; revisionNo: number; number: string; batchNo: string | null; batchQty: number; sheetDate: string | null; status: string; createdBy: string; createdAt: string; updatedAt: string | null;
}
/** What a sheet inherits from its work order. Read-only. */
export interface SheetWorkOrder {
  id: number; number: string; itemCode: string; itemName: string | null; quantity: number; uom: string | null; status: string; postingDate: string | null; warehouse: string | null; bomCode: string | null; bomRef: string | null; batchNo: string | null;
}
export interface BalanceLine { rowNo: number; categoryCode: string | null; categoryName: string; kind: Kind; quantity: number | null; uom: string | null; remarks: string | null }
export interface BalanceResult { totalInput: number; totalOutput: number; residue: number; vapourLoss: number; otherLoss: number; difference: number; differencePct: number | null; reconciled: boolean; hasFigures: boolean; warning: string | null }

export interface DistillationReading { rowNo: number; fractionNo: string | null; readingDate: string | null; readingTime: string | null; topTemp: number | null; bottomTemp: number | null; vacuumReading: number | null; netWeight: number | null; remarks: string | null; recordedBy: string | null }
export interface DistillationFraction { rowNo: number; fractionNo: string | null; fractionName: string | null; quantity: number | null; uom: string | null; gcResult: string | null; remarks: string | null }
interface Common {
  id: number; workOrderId: number; sheetNo: number; revisionNo: number; batchNo: string | null; batchQty: number; uom: string | null; remarks: string | null; preparedBy: string | null; checkedBy: string | null; approvedBy: string | null;
  status: string; submittedBy: string | null; submittedAt: string | null; approvedAt: string | null; createdBy: string; createdAt: string; updatedBy: string | null; updatedAt: string | null; version: number;
  balance: BalanceLine[]; balanceResult: BalanceResult | null; workOrder: SheetWorkOrder | null;
}
export interface DistillationSheet extends Common {
  number: string; distillationDate: string | null; vesselCode: string | null; vesselName: string | null; distilledBy: string | null;
  heatingGivenAt: string | null; heatingStoppedAt: string | null; distillationStartedAt: string | null; distillationCompletedAt: string | null;
  vacuumApplied: boolean; vacuumUnit: string | null; vacuumStartedAt: string | null; vacuumStoppedAt: string | null; totalCycleMinutes: number | null;
  chargeMaterial: string | null; chargeBy: string | null; vacuumPumpNo: string | null; boilerSetting: string | null; vacuumGivenAt: string | null; vacuumLockedAt: string | null;
  chargeStartedAt: string | null; chargeEndedAt: string | null; dropChecked: 'OK' | 'NotOK' | null; residueUnloadedAt: string | null;
  readings: DistillationReading[]; fractions: DistillationFraction[];
}
export interface SafetyLine { rowNo: number; instructionCode: string | null; description: string; sequenceNo: number | null; revisionNo: number | null; state: 'Pending' | 'Checked' | 'NotApplicable'; remarks: string | null; checkedBy: string | null; checkedAt: string | null }
export interface BatchMaterialLine { rowNo: number; itemCode: string | null; itemName: string; uom: string | null; perUnit: number | null; bomQty: number | null; toleranceQty: number | null; actualQty: number | null; difference: number | null; outOfTolerance: boolean; remarks: string | null }
export interface BatchParameterLine { rowNo: number; parameterCode: string | null; parameterName: string; uom: string | null; normValue: number | null; minValue: number | null; maxValue: number | null; actualValue: string | null; outOfRange: boolean; remarks: string | null; recordedBy: string | null }
export interface BatchProcessLine {
  rowNo: number; stepCode: string | null; description: string; stdQty: number | null; qtyBasis: string | null; proportionalQty: number | null; actualQty: number | null; uom: string | null;
  startAt: string | null; endAt: string | null; initialTemp: number | null; finalTemp: number | null; operatorName: string | null; checkedBy: string | null; remarks: string | null;
}
export interface BatchSheet extends Common {
  batchSheetNumber: string; batchDate: string | null; reactorNo: string | null; sapReference: string | null; formRevisionNo: string | null; formRevisionDate: string | null;
  safety: SafetyLine[]; materials: BatchMaterialLine[]; parameters: BatchParameterLine[]; process: BatchProcessLine[];
}

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;
const base = (workOrderId: number, kind: SheetKind) => `/ppc/work-orders/${workOrderId}/${kind}`;

export const sheets = {
  list: (workOrderId: number, kind: SheetKind) => unwrap<SheetSummary[]>(apiClient.get(base(workOrderId, kind))),
  get: <T,>(workOrderId: number, kind: SheetKind, id: number) => unwrap<T>(apiClient.get(`${base(workOrderId, kind)}/${id}`)),
  create: <T,>(workOrderId: number, kind: SheetKind, clientKey: string) => unwrap<T>(apiClient.post(base(workOrderId, kind), { clientKey })),
  save: <T,>(workOrderId: number, kind: SheetKind, id: number, body: unknown) => unwrap<T>(apiClient.put(`${base(workOrderId, kind)}/${id}`, body)),
  move: <T,>(workOrderId: number, kind: SheetKind, id: number, action: 'submit' | 'approve' | 'revise' | 'cancel', version: number) => unwrap<T>(apiClient.post(`${base(workOrderId, kind)}/${id}/${action}`, { version })),
  history: (workOrderId: number, kind: SheetKind, id: number) => unwrap<AuditEntry[]>(apiClient.get(`${base(workOrderId, kind)}/${id}/history`))
};
