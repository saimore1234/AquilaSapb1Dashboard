import type { CalcStep } from '../kit/CalculationSteps';
import { apiClient } from '../../../api/client';

export interface Segment { start: string; end: string }
export interface Conflict {
  code: string; severity: 'error' | 'warning'; message: string; resolution: string | null; suggestedStart: string | null; suggestedWorkstationId: number | null;
  workstationId: number | null; operationRowId: number | null; workOrderNumber: string | null;
}
export interface Slot { workstationId: number; workstation: string; start: string | null; end: string | null; minutes: number; exact: boolean }
export interface Downstream { operationRowId: number; sequence: number; operationName: string; workstationId: number; workstation: string; currentStart: string | null; currentEnd: string | null; proposedStart: string | null; proposedEnd: string | null }
export interface MaterialLine { itemCode: string; itemName: string | null; uom: string | null; required: number; available: number; reserved: number; transferred: number; consumed: number; pending: number; shortage: number; readiness: string }
export interface MaterialSummary { state: string; transferAgainst: string; note: string; lines: MaterialLine[] }
export interface Availability {
  workstationId: number; code: string; name: string; department: string | null; state: string; capacityHours: number; scheduledHours: number; availableHours: number; maintenanceHours: number;
  utilization: number; earliestSlot: string | null; estimatedCompletion: string | null; runningOperations: number; note: string | null;
  efficiencyPercent: number; effectiveCapacityHours: number; calculation: CalcStep[] | null;
}
export interface Preview {
  operationRowId: number; workOrderId: number; workOrderNumber: string; version: number; sequence: number; operationName: string; itemCode: string; action: string;
  before: Slot; after: Slot; segments: Segment[]; conflicts: Conflict[]; downstream: Downstream[]; availability: Availability | null; material: MaterialSummary | null; canSave: boolean; note: string;
}
export interface Change { operationRowId: number; version: number; workstationId?: number | null; start?: string | null; end?: string | null; minutes?: number | null; mode?: 'exact' | 'next'; shiftDownstream?: boolean; reason?: string | null }

export interface BoardOperation {
  operationRowId: number; workOrderId: number; workOrderNumber: string; workOrderVersion: number; workOrderStatus: string; itemCode: string; itemName: string | null; priority: string | null;
  dueDate: string | null; operationId: number; operationName: string; sequence: number; workstationId: number; workstation: string; departmentId: number | null; department: string | null;
  start: string | null; end: string | null; exact: boolean; minutes: number; standardMinutes: number; progress: number; status: string; editable: boolean; compatibleStationIds: number[];
  jobCardId: number | null; jobCardNumber: string | null; quantity: number; completedQty: number; transferAgainst: string | null;
}
export interface MaintenanceWindow { id: number; workstationId: number; workstation: string; kind: string; startAt: string; endAt: string; reason: string; status: string; version: number; createdBy: string; createdAt: string }
export interface BoardStation {
  id: number; code: string; name: string; departmentId: number | null; department: string | null; workstationType: string | null; machineCategory: string | null; status: string; maintenanceStatus: string | null;
  parallel: number; efficiencyPercent: number | null; costRatePerHour: number | null; availability: Availability; working: Segment[]; maintenance: MaintenanceWindow[];
}
export interface Board { from: string; to: string; now: string; stations: BoardStation[]; operations: BoardOperation[]; unscheduled: BoardOperation[]; conflicts: Conflict[]; departments: { code: string; name: string | null }[]; orders: { id: number; number: string; itemCode: string; itemName: string | null; priority: string | null; dueDate: string | null; status: string }[] }

export interface MachineOption {
  workstationId: number; code: string; name: string; department: string | null; result: string; rank: number | null; score: number | null; availableFrom: string | null; start: string | null; end: string | null;
  minutes: number | null; utilization: number; efficiencyPercent: number | null; setupMinutes: number | null; cost: number | null; state: string; reasons: string[];
}
export interface Advice { operationRowId: number; workOrderNumber: string; sequence: number; operationName: string; currentWorkstationId: number; currentWorkstation: string; recommendedId: number | null; recommended: string | null; options: MachineOption[]; note: string }
export interface HistoryRow {
  id: number; revisionNo: number | null; action: string; workOrderNumber: string; workOrderId: number; operationRowId: number; sequence: number | null; operationName: string | null; jobCardNumber: string | null;
  fromWorkstation: string | null; toWorkstation: string | null; fromStart: string | null; fromEnd: string | null; toStart: string | null; toEnd: string | null; fromMinutes: number | null; toMinutes: number | null;
  reason: string | null; changedBy: string; changedAt: string;
}
export interface Detail {
  operation: BoardOperation; bomCode: string | null; requiredQty: number; completedQty: number; rejectedQty: number; pendingQty: number; actualStart: string | null; actualEnd: string | null; actualMinutes: number | null;
  operator: string | null; material: MaterialSummary; availability: Availability | null; previous: BoardOperation | null; next: BoardOperation | null; history: HistoryRow[]; jobCards: { code: string; name: string | null }[];
  executionMode: string; transferAgainst: string | null; calculation: CalcStep[] | null;
}

export type Strategy = 'Forward' | 'Backward' | 'EarliestAvailable' | 'HighestCapacity' | 'LowestCost' | 'EarliestCompletion' | 'Manual';
export interface AutoRequest { workOrderIds?: number[]; planId?: number | null; departmentId?: number | null; operationRowIds?: number[]; from?: string | null; priority?: string | null; strategy: Strategy; includeScheduled?: boolean }
export interface AutoRow {
  operationRowId: number; workOrderId: number; workOrderNumber: string; sequence: number; operationName: string; currentWorkstationId: number; currentWorkstation: string; workstationId: number | null; workstation: string | null;
  currentStart: string | null; currentEnd: string | null; start: string | null; end: string | null; minutes: number; utilization: number | null; material: string; dependency: string; state: string; notes: string[];
}
export interface AutoOrder { workOrderId: number; number: string; itemCode: string; priority: string | null; dueDate: string | null; completion: string | null; deliveryRisk: string; version: number }
export interface AutoPlan { strategy: string; from: string; rows: AutoRow[]; orders: AutoOrder[]; conflicts: Conflict[]; unscheduled: AutoRow[]; note: string }

export interface MaintenanceInput { workstationId: number; kind: 'Planned' | 'Unplanned'; startAt: string; endAt: string; reason: string; confirm?: boolean; moveAffected?: boolean; version?: number | null }
export interface Affected { operationRowId: number; workOrderId: number; workOrderNumber: string; sequence: number; operationName: string; start: string | null; end: string | null; running: boolean; nextSlot: string | null; alternativeId: number | null; alternative: string | null; alternativeStart: string | null; movedTo: string | null }
export interface MaintenanceResult { window: MaintenanceWindow | null; affected: Affected[]; saved: boolean; note: string }
export interface CalendarDay { date: string; dayName: string; workingHours: number; bookedHours: number; maintenanceHours: number; freeHours: number; utilization: number; note: string | null; working: Segment[] }
export interface StationCalendar {
  workstationId: number; code: string; name: string; status: string; maintenanceStatus: string | null; parallel: number; efficiencyPercent: number | null;
  shifts: { code: string; name: string; startTime: string; endTime: string; breakMinutes: number; capacity: { grossHours: number; netHours: number; effectiveHours: number; efficiencyPercent: number; calculation: CalcStep[] } | null }[]; workingDays: string[]; days: CalendarDay[]; maintenance: MaintenanceWindow[]; availability: Availability;
}
export interface TowerKpi { key: string; label: string; value: number; unit: string; link: string; note: string | null }
export interface TowerChart { key: string; title: string; unit: string; secondLabel: string | null; points: { label: string; value: number; second: number | null; link: string | null }[]; link: string }
export interface ControlTower { from: string; to: string; checkedAt: string; kpis: TowerKpi[]; charts: TowerChart[]; notes: string[] }

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;

export const scheduling = {
  board: (from: string, to: string) => unwrap<Board>(apiClient.get('/ppc/scheduling/board', { params: { from, to } })),
  availability: (from: string, to: string, workstationId?: number, minutes?: number) =>
    unwrap<Availability[]>(apiClient.get('/ppc/scheduling/availability', { params: { from, to, workstationId, minutes } })),
  preview: (change: Change) => unwrap<Preview>(apiClient.post('/ppc/scheduling/preview', change)),
  apply: (change: Change) => unwrap<Preview>(apiClient.post('/ppc/scheduling/apply', change)),
  detail: (operationRowId: number) => unwrap<Detail>(apiClient.get(`/ppc/scheduling/operations/${operationRowId}`)),
  recommend: (operationRowId: number, from?: string) => unwrap<Advice>(apiClient.get(`/ppc/scheduling/operations/${operationRowId}/recommend`, { params: { from } })),
  unschedule: (operationRowId: number, version: number, reason: string | null) => unwrap<number>(apiClient.post(`/ppc/scheduling/operations/${operationRowId}/unschedule`, { version, reason })),
  history: (q: { workOrderId?: number; operationRowId?: number }) => unwrap<HistoryRow[]>(apiClient.get('/ppc/scheduling/history', { params: q })),
  autoPreview: (request: AutoRequest) => unwrap<AutoPlan>(apiClient.post('/ppc/scheduling/auto/preview', request)),
  autoConfirm: (request: AutoRequest, plan: AutoPlan, reason: string | null) => unwrap<{ saved: number; skipped: number; orders: AutoOrder[] }>(apiClient.post('/ppc/scheduling/auto/confirm', {
    request,
    rows: plan.rows.filter((r) => r.state === 'Planned').map((r) => ({ operationRowId: r.operationRowId, workstationId: r.workstationId, start: r.start, end: r.end })),
    versions: plan.orders.map((o) => ({ workOrderId: o.workOrderId, version: o.version })),
    reason
  })),
  calendar: (workstationId: number, from: string, days = 14) => unwrap<StationCalendar>(apiClient.get(`/ppc/scheduling/calendar/${workstationId}`, { params: { from, days } })),
  maintenance: (q: { workstationId?: number; from?: string; to?: string }) => unwrap<MaintenanceWindow[]>(apiClient.get('/ppc/scheduling/maintenance', { params: q })),
  maintenanceHistory: (id: number) => unwrap<{ action: string; detail: string | null; changedBy: string; changedAt: string }[]>(apiClient.get(`/ppc/scheduling/maintenance/${id}/history`)),
  saveMaintenance: (id: number | null, input: MaintenanceInput) =>
    unwrap<MaintenanceResult>(id === null ? apiClient.post('/ppc/scheduling/maintenance', input) : apiClient.put(`/ppc/scheduling/maintenance/${id}`, input)),
  cancelMaintenance: (id: number, version: number, reason: string | null) => unwrap<MaintenanceWindow>(apiClient.post(`/ppc/scheduling/maintenance/${id}/cancel`, { version, reason })),
  controlTower: () => unwrap<ControlTower>(apiClient.get('/ppc/control-tower'))
};

/** Local wall-clock time as the server reads it (no time zone): yyyy-MM-ddTHH:mm:00. */
export const local = (d: Date) =>
  `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}T${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}:00`;
export const parse = (s: string) => new Date(s.length === 10 ? `${s}T00:00:00` : s.replace(/Z$/, ''));
export const when = (s: string | null | undefined) =>
  s ? parse(s).toLocaleString('en-GB', { day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit', hour12: false }) : '—';
export const hours = (minutes: number) => (minutes >= 60 ? `${Math.round((minutes / 60) * 100) / 100} h` : `${Math.round(minutes)} min`);

export const STATE_TONE: Record<string, string> = {
  Available: 'bg-emerald-100 text-emerald-800 dark:bg-emerald-900/40 dark:text-emerald-200',
  'Partially Available': 'bg-sky-100 text-sky-800 dark:bg-sky-900/40 dark:text-sky-200',
  Occupied: 'bg-amber-100 text-amber-800 dark:bg-amber-900/40 dark:text-amber-200',
  Overloaded: 'bg-red-100 text-red-800 dark:bg-red-900/40 dark:text-red-200',
  'Under Maintenance': 'bg-orange-100 text-orange-800 dark:bg-orange-900/40 dark:text-orange-200',
  Inactive: 'bg-slate-200 text-slate-700 dark:bg-slate-800 dark:text-slate-300'
};
