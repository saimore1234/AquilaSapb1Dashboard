import { apiClient } from '../../../api/client';
import type { Paged } from '../api';
import type { MaterialMovement, Receipt, ScrapEntry, ReworkOrder, Inspection } from '../execution/api';

export interface ReportColumn { key: string; label: string; type: string; link: string | null }
export interface ReportInfo { key: string; title: string; group: string; description: string }
export interface ReportResult { key: string; title: string; columns: ReportColumn[]; rows: Record<string, unknown>[]; totalCount: number; page: number; pageSize: number; totalPages: number }
export interface Tile { key: string; label: string; value: number; unit: string; link: string | null }
export interface Dashboard { tiles: Tile[]; productionByDay: { date: string; good: number }[]; utilization: { station: string; percent: number }[] }
export interface Availability { itemCode: string; itemName: string | null; uom: string | null; workOrders: number; required: number; pendingTransfer: number; inWip: number; onHand: number; committed: number; portalHeld: number; available: number; shortage: number }
export interface GanttOperation { id: number; sequence: number; name: string; workstationId: number; workstationName: string; start: string | null; end: string | null; plannedMinutes: number; state: string; editable: boolean }
export interface GanttOrder { id: number; number: string; itemCode: string; status: string; start: string | null; end: string | null; due: string | null; version: number; operations: GanttOperation[] }
export interface GanttStation { id: number; name: string; days: { date: string; hours: number; load: number; over: boolean }[] }
export interface Gantt { from: string; to: string; orders: GanttOrder[]; stations: GanttStation[]; conflicts: string[] }
export interface Readiness { operationRowId: number; sequence: number; operationName: string; state: string; reason: string | null; availableQty: number; pendingQty: number; openCards: number }

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;
const clean = (q: Record<string, unknown>) => Object.fromEntries(Object.entries(q).filter(([, v]) => v !== '' && v !== undefined && v !== null));

export const insight = {
  reports: () => unwrap<ReportInfo[]>(apiClient.get('/ppc/reports')),
  report: (key: string, q: Record<string, unknown>) => unwrap<ReportResult>(apiClient.get(`/ppc/reports/${key}`, { params: clean(q) })),
  dashboard: () => unwrap<Dashboard>(apiClient.get('/ppc/manufacturing/dashboard')),
  availability: () => unwrap<Availability[]>(apiClient.get('/ppc/materials/availability')),
  movements: (q: Record<string, unknown>) => unwrap<Paged<MaterialMovement>>(apiClient.get('/ppc/movements', { params: clean(q) })),
  receipts: (q: Record<string, unknown>) => unwrap<Paged<Receipt>>(apiClient.get('/ppc/receipts', { params: clean(q) })),
  scrap: (q: Record<string, unknown>) => unwrap<Paged<ScrapEntry>>(apiClient.get('/ppc/scrap', { params: clean(q) })),
  rework: (q: Record<string, unknown>) => unwrap<Paged<ReworkOrder>>(apiClient.get('/ppc/rework', { params: clean(q) })),
  inspections: (q: Record<string, unknown>) => unwrap<Paged<Inspection>>(apiClient.get('/ppc/quality/inspections', { params: clean(q) })),
  gantt: (from: string, to: string) => unwrap<Gantt>(apiClient.get('/ppc/schedule/gantt', { params: { from, to } })),
  reschedule: (workOrderId: number, operationId: number, body: { start: string; end: string; version: number }) => unwrap<GanttOrder>(apiClient.put(`/ppc/work-orders/${workOrderId}/operations/${operationId}/schedule`, body)),
  readiness: (workOrderId: number) => unwrap<Readiness[]>(apiClient.get(`/ppc/work-orders/${workOrderId}/readiness`))
};
