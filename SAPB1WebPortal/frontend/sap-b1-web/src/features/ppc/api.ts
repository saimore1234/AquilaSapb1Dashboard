import { apiClient } from '../../api/client';

export interface Paged<T> { items: T[]; page: number; pageSize: number; totalCount: number; totalPages: number }

export interface SalesLine {
  docEntry: number; docNum: number; lineNum: number; orderDate: string; requiredDate: string; customerCode: string; customerName: string | null;
  itemCode: string; itemName: string | null; warehouse: string; uom: string | null; orderedQuantity: number; openQuantity: number;
  onHand: number; committed: number; inProduction: number; plannedInPortal: number;
}

export interface Order {
  docEntry: number; docNum: number; itemCode: string; itemName: string | null; warehouse: string | null; plannedQuantity: number; completedQuantity: number;
  status: string; startDate: string | null; dueDate: string | null; priority: number | null; salesOrder: number | null; customerCode: string | null; isDelayed: boolean;
}

export interface Shortage { itemCode: string; itemName: string | null; warehouse: string; required: number; onHand: number; shortage: number; earliestDue: string | null; orders: number }
export interface NamedCount { name: string; count: number }

export interface Dashboard {
  dateFrom: string; dateTo: string; orders: number; truncated: boolean; planned: number; released: number; inProgress: number; completed: number;
  delayed: number; startingToday: number; dueSoon: number; shortageItems: number; byStatus: NamedCount[]; byPriority: NamedCount[]; byDueDate: NamedCount[];
  monthly: { month: string; due: number; completed: number; delayed: number }[]; delayedOrders: Order[]; shortages: Shortage[];
  plans: Record<string, number> | null; plansNote: string | null;
}

export interface PlanLine {
  id?: number; soDocEntry: number | null; soDocNum?: number | null; soLineNum: number | null; customerCode?: string | null; customerName?: string | null;
  itemCode: string; itemName?: string | null; warehouse: string; quantity: number; requiredDate: string | null; plannedStart: string | null; plannedEnd: string | null; leadTimeDays?: number;
}

export interface MrpRun {
  calculationBasis?: CalculationBasisValue | null;
  id: number; planId: number | null; label: string; rulesText: string; materialLines: number; shortLines: number; runBy: string; runAt: string; proposals: number; awaiting: number;
}
export interface Proposal {
  id: number; runId: number; runLabel: string; action: string; itemCode: string; itemName: string | null; uom: string | null; warehouse: string; requiredDate: string; orderDate: string | null;
  netRequirement: number; quantity: number; vendorCode: string | null; vendorName: string | null; sources: string | null; usedIn: string | null; status: string; decisionNote: string | null;
  version: number; alreadyApproved: number;
}

export interface Plan {
  id: number; number: string; name: string; planDate: string; periodFrom: string; periodTo: string; warehouse: string | null; priority: string; status: string; remarks: string | null;
  createdBy: string; createdAt: string; updatedBy: string; updatedAt: string; version: number; lineCount: number; lines: PlanLine[];
  history: { action: string; detail: string | null; changedBy: string; changedAt: string }[];
}

export interface PlanInput { name: string; planDate?: string; periodFrom?: string; periodTo?: string; warehouse?: string | null; priority?: string; remarks?: string | null; version?: number; lines: Partial<PlanLine>[] }

export interface MrpLine {
  itemCode: string; itemName: string; uom: string | null; warehouse: string; level: number; itemType: string; requiredDate: string; grossDemand: number; onHand: number;
  otherCommitted: number; safetyStock: number; openPurchase: number; openProduction: number; ignoredSupply: number; staleCommitted: number; fromStock: number; fromSupply: number; netRequirement: number;
  recommendation: 'Sufficient' | 'Make' | 'Buy' | 'Review'; leadTimeDays: number; orderDate: string | null; isLate: boolean; supplyIsLate: boolean;
  vendorCode: string | null; vendorName: string | null; sources: string[]; usedIn: string[]; note: string | null;
  itemGroup?: string | null; manageByWarehouse?: boolean | null; minInventory?: number; maxInventory?: number; requiredLevel?: number;
  demandNet?: number; replenishQty?: number; planningTarget?: string | null; sapMinOrderQty?: number; sapOrderMultiple?: number; suggestedQty?: number;
  adjustmentReason?: string | null; levelsNote?: string | null; calculation?: { label: string; formula: string; result: number }[];
}

export interface BomNode { itemCode: string; itemName: string; uom: string | null; warehouse: string; level: number; supplyType: string; required: number; quantityPerParent: number; circular?: boolean; formula?: string | null; children: BomNode[] }
export type CalculationBasisValue = 'SafetyStock' | 'SalesOrderOnly';
export interface PlanningRules {
  /** Safety Stock / Minimum Stock, Sales Order Demand Only, or null for the original behaviour. The server validates it. */
  calculationBasis?: CalculationBasisValue | null;
  warehouses: string[]; overdueDays: number; includePlanned: boolean; ignoreStaleCommitments: boolean;
  /** What stock below the minimum is replenished to. */
  replenishTarget: 'Minimum' | 'Maximum' | 'Required';
  /** Add the open SAP forecast, less what sales orders have already used of it. Off by default. */
  includeForecast: boolean; forecastFrom?: string | null; forecastTo?: string | null;
}
export const DEFAULT_RULES: PlanningRules = { warehouses: [], overdueDays: 30, includePlanned: true, ignoreStaleCommitments: false, replenishTarget: 'Minimum', includeForecast: false };
export interface ForecastLine { code: string; itemCode: string; warehouse: string; date: string; periodEnd: string; forecast: number; consumed: number; remaining: number }
export interface ForecastSummary {
  included: boolean; source: string; from: string; to: string; rows: number; salesOrderDemand: number; forecastDemand: number; consumedForecast: number;
  remainingForecast: number; totalPlanningDemand: number; message: string | null; lines: ForecastLine[];
}
export interface ItemRow {
  itemCode: string; itemName: string | null; uom: string | null; groupName: string | null; inventory: boolean; sales: boolean; purchase: boolean; method: string | null; phantom: boolean;
  leadTimeDays: number; minLevel: number; preferredVendor: string | null; inactive: boolean; hasBom: boolean; onHand: number; committed: number; ordered: number;
}
export interface Code { code: string; name: string | null; inactive: boolean; nettable: boolean }
export interface BomHeader { itemCode: string; itemName: string | null; quantity: number; warehouse: string | null; components: number; updatedOn: string | null }
export interface InventoryRow { itemCode: string; itemName: string | null; uom: string | null; warehouse: string | null; onHand: number; committed: number; ordered: number; minStock: number; free: number; available: number }
export interface Inventory extends Paged<InventoryRow> { itemsWithStock: number; itemsShort: number }
export interface SupplyRow {
  docEntry: number; docNum: number; itemCode: string; itemName: string | null; warehouse: string | null; partnerCode: string | null; partnerName: string | null; documentDate: string | null;
  startDate: string | null; expectedDate: string | null; ordered: number; received: number; open: number; status: string; counted: boolean;
}
export interface MrpResult { lines: MrpLine[]; trees: BomNode[]; warnings: string[]; forecast?: ForecastSummary | null }
export type MrpRequest = ({ planId: number } | { lines: { soDocEntry: number; soLineNum: number; quantity: number }[] }) & { rules?: PlanningRules };

export interface GanttBar {
  id: string; kind: 'sap' | 'plan'; title: string; itemCode: string; itemName: string | null; group: string; warehouse: string | null; status: string; priority: string | null;
  start: string; end: string; due: string | null; quantity: number; completed: number | null; salesOrder: number | null; editable: boolean;
  planId: number | null; lineId: number | null; version: number | null; warnings: string[];
}
export interface Gantt { dateFrom: string; dateTo: string; bars: GanttBar[]; truncated: boolean; plansNote: string | null }

export type Query = Record<string, string | number | boolean | undefined | null>;

interface Envelope<T> { success: boolean; data?: T; message?: string }

async function unwrap<T>(call: Promise<{ data: Envelope<T> }>): Promise<T> {
  const { data } = await call;
  if (!data.success || data.data === undefined) throw new Error(data.message || 'The request failed.');
  return data.data;
}

const list = (url: string, q: Query, warehouses: string[] = []) => {
  const params = new URLSearchParams(Object.entries(clean(q)).map(([k, v]) => [k, String(v)]));
  warehouses.forEach((w) => params.append('warehouses', w));
  return apiClient.get(url, { params, timeout: 120_000 });
};

const clean = (q: Query) => Object.fromEntries(Object.entries(q).filter(([, v]) => v !== '' && v !== undefined && v !== null));

export const ppc = {
  items: (q: Query) => unwrap<Paged<ItemRow>>(list('/ppc/items', q)),
  itemGroups: () => unwrap<Code[]>(apiClient.get('/ppc/item-groups')),
  warehouses: () => unwrap<Code[]>(apiClient.get('/ppc/warehouses')),
  boms: (q: Query) => unwrap<Paged<BomHeader>>(list('/ppc/boms', q)),
  bomTree: (code: string, quantity: number) => unwrap<BomNode>(apiClient.get('/ppc/boms/tree', { params: { code, quantity } })),
  inventory: (q: Query, warehouses: string[]) => unwrap<Inventory>(list('/ppc/inventory', q, warehouses)),
  purchaseSupply: (q: Query) => unwrap<Paged<SupplyRow>>(list('/ppc/supply/purchase', q)),
  productionSupply: (q: Query) => unwrap<Paged<SupplyRow>>(list('/ppc/supply/production', q)),
  dashboard: (q: Query) => unwrap<Dashboard>(apiClient.get('/ppc/dashboard', { params: clean(q) })),
  orders: (q: Query) => unwrap<Paged<Order>>(apiClient.get('/ppc/orders', { params: clean(q) })),
  demand: (q: Query) => unwrap<Paged<SalesLine>>(apiClient.get('/ppc/demand', { params: clean(q) })),
  plans: (q: Query) => unwrap<Paged<Plan>>(apiClient.get('/ppc/plans', { params: clean(q) })),
  plan: (id: number) => unwrap<Plan>(apiClient.get(`/ppc/plans/${id}`)),
  createPlan: (input: PlanInput) => unwrap<Plan>(apiClient.post('/ppc/plans', input)),
  updatePlan: (id: number, input: PlanInput) => unwrap<Plan>(apiClient.put(`/ppc/plans/${id}`, input)),
  movePlan: (id: number, to: string, version: number, reason?: string) => unwrap<Plan>(apiClient.put(`/ppc/plans/${id}/status`, { to, version, reason })),
  saveRun: (requestKey: string, mrp: MrpRequest) => unwrap<number>(apiClient.post('/ppc/runs', { requestKey, mrp }, { timeout: 180_000 })),
  runs: (q: Query) => unwrap<Paged<MrpRun>>(list('/ppc/runs', q)),
  proposals: (q: Query) => unwrap<Paged<Proposal>>(list('/ppc/proposals', q)),
  reviseProposal: (id: number, body: { quantity: number; requiredDate: string; warehouse: string; version: number }) => unwrap<Proposal>(apiClient.put(`/ppc/proposals/${id}`, body)),
  decideProposal: (id: number, body: { to: string; version: number; note: string | null; acceptDuplicate: boolean }) => unwrap<Proposal>(apiClient.put(`/ppc/proposals/${id}/status`, body)),
  deletePlan: (id: number, version: number) => unwrap<boolean>(apiClient.delete(`/ppc/plans/${id}`, { params: { version } })),
  mrp: (request: MrpRequest) => unwrap<MrpResult>(apiClient.post('/ppc/mrp/run', request, { timeout: 180_000 })),
  gantt: (q: Query) => unwrap<Gantt>(apiClient.get('/ppc/gantt', { params: clean(q) })),
  reschedule: (planId: number, lineId: number, start: string, end: string, version: number) =>
    unwrap<{ version: number; warnings: string[] }>(apiClient.put(`/ppc/gantt/${planId}/lines/${lineId}`, { start, end, version }))
};

/** The server's reason when there is one (its error middleware writes PascalCase). */
export function errorText(err: unknown, fallback = 'Something went wrong. Please try again.'): string {
  const e = err as { response?: { data?: { message?: string; Message?: string } }; message?: string };
  return e?.response?.data?.message || e?.response?.data?.Message || e?.message || fallback;
}
