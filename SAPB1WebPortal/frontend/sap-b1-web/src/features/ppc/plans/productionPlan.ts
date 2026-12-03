import { apiClient } from '../../../api/client';
import type { Plan, PlanLine } from '../api';

/**
 * The production plan screen (ERPNext-style): open sales orders → finished goods → sub-assemblies → raw materials. The get-* calls only
 * calculate; approval hands the plan over as draft portal work orders and purchase requests. Nothing is written to SAP.
 */
export interface PlanOptions {
  consolidateSubAssemblies: boolean; skipAvailableSubAssemblies: boolean; subAssemblyWarehouse: string | null;
  includeNonStockItems: boolean; includeSubcontractedItems: boolean; considerMinimumOrderQty: boolean; includeSafetyStock: boolean; ignoreAvailableStock: boolean;
  rawMaterialsWarehouse: string | null;
}
export const DEFAULT_OPTIONS: PlanOptions = {
  consolidateSubAssemblies: false, skipAvailableSubAssemblies: true, subAssemblyWarehouse: null, includeNonStockItems: false, includeSubcontractedItems: false,
  considerMinimumOrderQty: true, includeSafetyStock: true, ignoreAvailableStock: false, rawMaterialsWarehouse: null
};

export interface PpSalesOrder {
  docEntry: number; docNum: number; orderDate: string; deliveryDate: string; customerCode: string; customerName: string | null; openLines: number; openQty: number; plannedQty: number; leftToPlan: number; items: string[];
}
export interface AssemblyRow {
  soDocEntry: number | null; soDocNum: number | null; soLineNum: number | null; customerCode: string | null; customerName: string | null; itemCode: string; itemName: string | null; uom: string | null;
  bomSource: string | null; bomRef: string | null; bomVersion: number | null; bomReference: string | null; openQty: number | null; alreadyPlanned: number | null; plannedQty: number;
  warehouse: string; requiredDate: string; plannedStart: string;
}
export interface Skipped { soDocNum: number | null; itemCode: string; reason: string }
export interface SubAssemblyRow {
  itemCode: string; itemName: string | null; uom: string | null; parentItemCode: string | null; bomLevel: number; targetWarehouse: string; scheduleDate: string; plannedStart: string;
  grossQty: number | null; fromStock: number | null; requiredQty: number; bomSource: string | null; bomRef: string | null; bomVersion: number | null; bomReference: string | null;
  manufacturingType: 'In House' | 'Subcontract'; calculation: string;
}
export interface MaterialRow {
  id?: number; itemCode: string; itemName: string | null; uom: string | null; warehouse: string; materialType: 'Purchase' | 'Transfer'; bomQty: number; availableQty: number | null;
  safetyStock: number; minOrderQty: number | null; planQty: number; requiredBy: string; supplierCode: string | null; supplierName: string | null; calculation: string | null;
  purchaseRequestId?: number | null; purchaseRequestNumber?: string | null;
}
export interface ProductionLine extends PlanLine {
  lineType: 'Assembly' | 'SubAssembly'; bomLevel: number; parentItemCode: string | null; manufacturingType: string | null; bomSource: string | null; bomRef: string | null; bomVersion: number | null; uom: string | null;
}
export interface ProductionPlan extends Omit<Plan, 'lines'> { getItemsFrom: string | null; options: PlanOptions | null; lines: ProductionLine[]; materials: MaterialRow[] }
export interface HandoffDoc { id: number; number: string; itemCode: string; quantity: number; status: string }
export interface Handoff { workOrders: HandoffDoc[]; purchaseRequests: HandoffDoc[]; problems: { itemCode: string; message: string }[] }
export interface PlanView { plan: ProductionPlan; handoff: Handoff }

export interface LineInput {
  soDocEntry?: number | null; soLineNum?: number | null; itemCode?: string; warehouse?: string; quantity: number; requiredDate?: string | null; plannedStart?: string | null; plannedEnd?: string | null;
  lineType: 'Assembly' | 'SubAssembly'; bomLevel?: number; parentItemCode?: string | null; manufacturingType?: string | null; bomSource?: string | null; bomRef?: string | null; bomVersion?: number | null;
}
export interface PlanSave {
  name: string; planDate: string; priority: string; remarks: string | null; version: number; getItemsFrom: string | null; options: PlanOptions; lines: LineInput[]; materials: MaterialRow[];
}

interface Envelope<T> { success: boolean; data?: T; message?: string }
async function unwrap<T>(call: Promise<{ data: Envelope<T> }>): Promise<T> {
  const { data } = await call;
  if (!data.success || data.data === undefined) throw new Error(data.message || 'The request failed.');
  return data.data;
}
const clean = (q: Record<string, unknown>) => Object.fromEntries(Object.entries(q).filter(([, v]) => v !== '' && v !== undefined && v !== null));
const BASE = '/ppc/production-plans';
const LONG = { timeout: 180_000 };

export const productionPlans = {
  salesOrders: (q: { from?: string; to?: string; customer?: string; item?: string; warehouse?: string; search?: string }) =>
    unwrap<PpSalesOrder[]>(apiClient.get(`${BASE}/sales-orders`, { params: clean(q), ...LONG })),
  finishedGoods: (salesOrders: number[], planId?: number | null) =>
    unwrap<{ items: AssemblyRow[]; skipped: Skipped[] }>(apiClient.post(`${BASE}/finished-goods`, { salesOrders, planId }, LONG)),
  subAssemblies: (assemblies: LineInput[], options: PlanOptions) =>
    unwrap<{ rows: SubAssemblyRow[]; warnings: string[] }>(apiClient.post(`${BASE}/sub-assemblies`, { assemblies, options }, LONG)),
  rawMaterials: (assemblies: LineInput[], subAssemblies: LineInput[], options: PlanOptions, materialType: 'Purchase' | 'Transfer') =>
    unwrap<{ rows: MaterialRow[]; warnings: string[] }>(apiClient.post(`${BASE}/raw-materials`, { assemblies, subAssemblies, options, materialType }, LONG)),
  get: (id: number) => unwrap<PlanView>(apiClient.get(`${BASE}/${id}`)),
  create: (input: PlanSave) => unwrap<PlanView>(apiClient.post(BASE, input, LONG)),
  update: (id: number, input: PlanSave) => unwrap<PlanView>(apiClient.put(`${BASE}/${id}`, input, LONG)),
  submit: (id: number, version: number) => unwrap<PlanView>(apiClient.post(`${BASE}/${id}/submit`, { version })),
  approve: (id: number, version: number) => unwrap<PlanView>(apiClient.post(`${BASE}/${id}/approve`, { version }, LONG)),
  handoff: (id: number) => unwrap<Handoff>(apiClient.post(`${BASE}/${id}/handoff`, {}, LONG))
};
