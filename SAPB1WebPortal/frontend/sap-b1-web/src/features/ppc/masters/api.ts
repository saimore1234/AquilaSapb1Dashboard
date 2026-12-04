import { apiClient } from '../../../api/client';
import type { Paged } from '../api';

export type Row = Record<string, unknown> & { id: number; status: string; version: number };
export interface AuditEntry { action: string; detail: string | null; changedBy: string; changedAt: string }
export interface Named { code: string; name: string | null }
export interface AvailabilityDay { date: string; hours: number; reason: string }
export interface Availability { assignable: boolean; notAssignableReason: string | null; days: AvailabilityDay[]; totalHours: number }
export interface WorkstationSummary {
  defaultFor: Named[];
  routings: { routingId: number; code: string; versionNo: number; status: string; sequence: number; operationCode: string; operationName: string; setupMinutes: number; runMinutes: number }[];
  people: Named[]; next14Days: Availability; productionNote: string;
}
export interface RoutingLine {
  sequence: number; operationId: number; operationCode?: string; operationName?: string; workstationId: number | null; workstationName?: string | null;
  setupMinutes: number; runMinutes: number; operatorCount: number; mandatory: boolean; qualityCheck: boolean; instructions: string | null; remarks: string | null; allowOverlap?: boolean;
}
export interface Routing {
  id: number; code: string; versionNo: number; name: string; itemCode: string | null; itemName: string | null; bomCode: string | null; effectiveDate: string | null; expiryDate: string | null;
  status: string; remarks: string | null; createdBy: string; createdAt: string; updatedBy: string; updatedAt: string; version: number; operationCount: number; editable: boolean;
  lines: RoutingLine[]; warnings: string[];
}
export interface RoutingInput {
  code: string; name: string; itemCode: string | null; bomCode: string | null; effectiveDate: string | null; expiryDate: string | null; remarks: string | null; version: number; lines: RoutingLine[];
}

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;
const clean = (q: Record<string, unknown>) => Object.fromEntries(Object.entries(q).filter(([, v]) => v !== '' && v !== undefined && v !== null));

export const masters = {
  list: (entity: string, q: Record<string, unknown> = {}) => unwrap<Paged<Row>>(apiClient.get(`/ppc/${entity}`, { params: clean(q) })),
  get: (entity: string, id: number) => unwrap<Row>(apiClient.get(`/ppc/${entity}/${id}`)),
  history: (entity: string, id: number) => unwrap<AuditEntry[]>(apiClient.get(`/ppc/${entity}/${id}/history`)),
  create: (entity: string, body: unknown) => unwrap<Row>(apiClient.post(`/ppc/${entity}`, body)),
  update: (entity: string, id: number, body: unknown) => unwrap<Row>(apiClient.put(`/ppc/${entity}/${id}`, body)),
  setStatus: (entity: string, id: number, to: string, version: number) => unwrap<Row>(apiClient.put(`/ppc/${entity}/${id}/status`, { to, version })),
  remove: (entity: string, id: number, version: number) => unwrap<boolean>(apiClient.delete(`/ppc/${entity}/${id}`, { params: { version } })),
  users: () => unwrap<Named[]>(apiClient.get('/ppc/operators/users')),
  week: () => unwrap<number[]>(apiClient.get('/ppc/calendar/week')),
  saveWeek: (days: number[]) => unwrap<number[]>(apiClient.put('/ppc/calendar/week', { days })),
  availability: (id: number, from: string, to: string) => unwrap<Availability>(apiClient.get(`/ppc/workstations/${id}/availability`, { params: { from, to } })),
  summary: (id: number) => unwrap<WorkstationSummary>(apiClient.get(`/ppc/workstations/${id}/summary`)),
  routings: (q: Record<string, unknown>) => unwrap<Paged<Routing>>(apiClient.get('/ppc/routings', { params: clean(q) })),
  routing: (id: number) => unwrap<Routing>(apiClient.get(`/ppc/routings/${id}`)),
  createRouting: (body: RoutingInput) => unwrap<Routing>(apiClient.post('/ppc/routings', body)),
  updateRouting: (id: number, body: RoutingInput) => unwrap<Routing>(apiClient.put(`/ppc/routings/${id}`, body)),
  copyRouting: (id: number, code: string | null) => unwrap<Routing>(apiClient.post(`/ppc/routings/${id}/copy`, { code })),
  routingStatus: (id: number, to: string, version: number) => unwrap<Routing>(apiClient.put(`/ppc/routings/${id}/status`, { to, version })),
  removeRouting: (id: number, version: number) => unwrap<boolean>(apiClient.delete(`/ppc/routings/${id}`, { params: { version } }))
};
