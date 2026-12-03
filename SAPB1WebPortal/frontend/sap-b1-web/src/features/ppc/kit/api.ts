import { apiClient } from '../../../api/client';
import type { WorkOrder } from '../execution/api';

export interface DocField { label: string; value: unknown; type: 'text' | 'doc' | 'date' | 'datetime' | 'number' | 'money' | 'status'; link: string | null; group: string }
export interface PpcDocument {
  kind: string; number: string; status: string; title: string | null; itemCode: string | null; itemName: string | null; createdBy: string | null; createdAt: string | null; workOrderId: number | null;
  summary: DocField[]; fields: DocField[]; lineColumns: { key: string; label: string; type: string }[]; lines: Record<string, unknown>[];
  related: { number: string; kind: string; link: string; status: string | null }[]; activity: { at: string; who: string; action: string; detail: string | null }[]; sapNote: string | null;
}
export interface Kpi { key: string; label: string; value: number; unit: string; link: string | null; tone: string; hint: string | null }
export interface ChartPoint { label: string; value: number; value2: number | null; link: string | null; key: string | null }
export interface AttentionRow { number: string; link: string; item: string | null; status: string | null; detail: string; date: string | null }
export interface MrpDashboard {
  kpis: Kpi[]; demandVsStock: ChartPoint[]; makeVsBuy: ChartPoint[]; shortageByItem: ChartPoint[]; statusDistribution: ChartPoint[]; productionByDate: ChartPoint[]; purchaseByDate: ChartPoint[];
  runsOverTime: ChartPoint[]; topShortages: ChartPoint[]; recent: AttentionRow[]; lastSyncAt: string | null; lastSyncOutcome: string | null; lastSyncMessage: string | null; lastCalculatedAt: string | null;
  planners: string[]; warehouses: string[]; customers: string[];
}
export interface ProductionDashboard {
  kpis: Kpi[]; plannedVsActual: ChartPoint[]; dailyTrend: ChartPoint[]; statusDistribution: ChartPoint[]; workstationUtilization: ChartPoint[]; machineUtilization: ChartPoint[];
  materialShortages: ChartPoint[]; scrapReworkTrend: ChartPoint[]; byItem: ChartPoint[]; byDepartment: ChartPoint[];
  needsAttention: AttentionRow[]; delayedOperations: AttentionRow[]; pendingJobCards: AttentionRow[]; pendingTransfers: AttentionRow[]; shortages: AttentionRow[]; qualityHolds: AttentionRow[];
  recentEntries: AttentionRow[]; recentActivity: AttentionRow[]; days: number;
}
export interface SemiFinishedMove { id: number; operationRowId: number; reportId: number; direction: 'Output' | 'Input'; itemCode: string; quantity: number; warehouse: string | null; unitCost: number; status: string; createdBy: string; createdAt: string }
export interface SettingsInput { transferAgainst: string; skipTransfer: boolean; backflush: string; fgPerOperation: boolean; outputItems: Record<number, string | null>; version: number }

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;
const clean = (q: Record<string, unknown>) => Object.fromEntries(Object.entries(q).filter(([, v]) => v !== '' && v !== undefined && v !== null));

export const ppcKit = {
  document: (kind: string, id: number) => unwrap<PpcDocument>(apiClient.get(`/ppc/documents/${kind}/${id}`)),
  mrpDashboard: (q: Record<string, unknown>) => unwrap<MrpDashboard>(apiClient.get('/ppc/mrp-dashboard', { params: clean(q) })),
  productionDashboard: (days: number) => unwrap<ProductionDashboard>(apiClient.get('/ppc/production-dashboard', { params: { days } })),
  saveSettings: (id: number, body: SettingsInput) => unwrap<WorkOrder>(apiClient.put(`/ppc/work-orders/${id}/manufacturing-settings`, body)),
  semiFinished: (id: number) => unwrap<SemiFinishedMove[]>(apiClient.get(`/ppc/work-orders/${id}/semi-finished`))
};
