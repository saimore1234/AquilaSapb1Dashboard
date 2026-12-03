import { apiClient } from '../../../api/client';

export interface Segment { start: string; end: string }
export interface ScheduledOperation {
  operationRowId: number; sequence: number; operationName: string; workstationId: number; workstationName: string; minutes: number; afterSequence: number | null;
  start: string | null; end: string | null; segments: Segment[]; state: 'Planned' | 'Kept' | 'Unplaced'; originalStart: string | null; originalEnd: string | null;
  currentStart: string | null; currentEnd: string | null; actualStart: string | null; actualEnd: string | null; reserved: boolean;
}
export interface SchedulePlan { workOrderId: number; number: string; dueDate: string | null; completion: string | null; deliveryRisk: string; slackDays: number | null; operations: ScheduledOperation[]; warnings: string[]; note: string }
export interface ScheduleRevision { operationRowId: number; kind: string; workstationId: number | null; fromStart: string | null; fromEnd: string | null; toStart: string | null; toEnd: string | null; reason: string | null; changedBy: string; changedAt: string }
export interface CapacityConflict { workstationId: number; workstation: string; date: string; kind: string; minutes: number; workOrders: string[] }
export interface LaneBar { workOrderId: number; number: string; operationRowId: number; sequence: number; operation: string; start: string; end: string }
export interface LaneDay { date: string; capacityMinutes: number; reservedMinutes: number; note: string | null }
export interface CapacityLane { workstationId: number; code: string; name: string; parallel: number; days: LaneDay[]; bars: LaneBar[] }
export interface CapacityBoard { from: string; to: string; lanes: CapacityLane[]; conflicts: CapacityConflict[] }
export interface StationSettings { workstationId: number; code: string; name: string; parallel: number; shiftIds: number[]; operationIds: number[]; mainShiftId: number | null }

export interface SyncRun { id: number; runTrigger: string; startedAt: string; finishedAt: string | null; outcome: string; seen: number; created: number; amended: number; cancelled: number; failedCount: number; message: string | null; startedBy: string }
export interface SyncState { running: boolean; lastAttemptAt: string | null; lastSuccessAt: string | null; lastError: string | null; consecutiveFailures: number; nextAttemptAt: string | null }
export interface SyncStatus { enabled: boolean; intervalSeconds: number; lookbackDays: number; mode: string; state: SyncState | null; lastSuccessAt: string | null; recent: SyncRun[] }
export interface SystemStatus {
  health: 'Healthy' | 'Warning' | 'Error'; sync: SyncStatus; counts: { key: string; label: string; count: number; severity: string }[];
  failedHandoffs: { mrpId: number; number: string; salesOrderNum: number; message: string | null }[]; failedEvents: { salesOrderEntry: number; attempts: number; message: string | null; receivedAt: string }[];
  conflicts: CapacityConflict[]; checkedAt: string;
}

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;

export const capacity = {
  preview: (workOrderId: number) => unwrap<SchedulePlan>(apiClient.get(`/ppc/work-orders/${workOrderId}/schedule`)),
  confirm: (workOrderId: number, version: number, reason: string | null) => unwrap<SchedulePlan>(apiClient.post(`/ppc/work-orders/${workOrderId}/schedule`, { version, reason })),
  revisions: (workOrderId: number) => unwrap<ScheduleRevision[]>(apiClient.get(`/ppc/work-orders/${workOrderId}/schedule/revisions`)),
  board: (from?: string, to?: string) => unwrap<CapacityBoard>(apiClient.get('/ppc/capacity/board', { params: { from: from || undefined, to: to || undefined } })),
  stations: () => unwrap<StationSettings[]>(apiClient.get('/ppc/capacity/workstations')),
  saveStation: (id: number, body: { parallelCapacity: number; shiftIds: number[]; operationIds: number[] }) => unwrap<boolean>(apiClient.put(`/ppc/capacity/workstations/${id}`, body)),
  syncStatus: () => unwrap<SyncStatus>(apiClient.get('/ppc/mrp-runs/sync-status')),
  retryFailed: () => unwrap<unknown>(apiClient.post('/ppc/mrp-runs/sync/retry-failed', null)),
  systemStatus: () => unwrap<SystemStatus>(apiClient.get('/ppc/system-status'))
};

export const stamp = (v: string | null | undefined) => (v ? new Date(v).toLocaleString([], { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : '—');
