import { apiClient } from '../../../api/client';
import type { Paged } from '../api';
import type { AuditEntry } from '../masters/api';
import type { MrpPreview } from './api';

// ---------------------------------------------------------------- item-level Make / Buy / Both decisions inside an MRP version
export type MakeBuy = 'Make' | 'Buy' | 'Both';
export interface MrpHandoffDoc { id: number; number: string; status: string; supplierCode: string | null; supplierName: string | null; quantity: number }
export interface MrpItemDecision {
  id: number; requirementId: number; itemCode: string; itemName: string | null; uom: string | null; level: number; warehouse: string; requiredDate: string; soDocEntry: number | null; soLineNum: number | null;
  decision: MakeBuy | null; suggested: MakeBuy | null; netQty: number; makeQty: number; buyQty: number; calcDecision: string | null; calcMakeQty: number;
  supplierCode: string | null; supplierName: string | null; supplierItemCode: string | null; purchaseUom: string | null; price: number | null; currency: string | null;
  supplierMoq: number | null; supplierMultiple: number | null; supplierLeadDays: number | null; estMakeCost: number | null; estMakeCostNote: string | null; estBuyCost: number | null;
  status: 'Suggested' | 'Draft' | 'Submitted' | 'Approved' | 'Superseded'; reason: string | null; updatedBy: string; updatedAt: string;
  gross: number; available: number; committed: number; incoming: number; engineNet: number; bomSource: string | null; bomRef: string | null; bomVersion: number | null; action: string; excluded: boolean;
  needsRecalculation: boolean; problems: string[]; warnings: string[]; makeHandoff: string; buyHandoff: string;
  /** FG / SFG / RM from the BOM explosion. */
  category: 'FG' | 'SFG' | 'RM';
  /** Where the supplier came from: Item Planning, Item supplier, SAP preferred vendor or Chosen by planner. Null when none is known (Missing Supplier). */
  supplierSource: string | null;
  workOrders: MrpHandoffDoc[]; purchaseRequests: MrpHandoffDoc[]; purchaseOrders: MrpHandoffDoc[];
}
export interface MrpDecisionTotals {
  net: number; make: number; buy: number; makeItems: number; buyItems: number; splitItems: number; undecided: number; needRecalculation: number; missingSuppliers: number; suppliers: number;
  estMakeCost: number | null; estBuyCost: number | null; unknownCosts: number; draftRows: number; buyCurrency: string | null;
}
export interface MrpDecisionRow { requirementId: number; decision: MakeBuy; makeQty: number | null; supplierCode: string | null; reason: string | null }
export interface MrpSupplierOption {
  supplierCode: string; supplierName: string | null; supplierItemCode: string | null; purchaseUom: string | null; price: number | null; currency: string | null; minOrderQty: number | null;
  orderMultiple: number | null; leadTimeDays: number | null; isDefault: boolean; source: string;
}
export interface ItemSupplier {
  id: number; itemCode: string; supplierCode: string; supplierName: string | null; supplierItemCode: string | null; purchaseUom: string | null; price: number | null; currency: string | null;
  minOrderQty: number | null; orderMultiple: number | null; leadTimeDays: number | null; isDefault: boolean; updatedBy: string; updatedAt: string;
}
export interface ItemSupplierInput { supplierItemCode: string | null; purchaseUom: string | null; price: number | null; currency: string | null; minOrderQty: number | null; orderMultiple: number | null; leadTimeDays: number | null; isDefault: boolean }
export interface ItemDecisionHistoryRow {
  mrpId: number; mrpNumber: string; versionNo: number; versionStatus: string; salesOrderNum: number | null; decision: MakeBuy | null; netQty: number; makeQty: number; buyQty: number;
  supplierCode: string | null; status: string; warehouse: string; requiredDate: string; updatedBy: string; updatedAt: string;
}
export interface MrpDecisionAuditEntry {
  mrpId: number; mrpNumber: string; versionNo: number; itemCode: string; action: string; oldDecision: string | null; newDecision: string | null; oldMakeQty: number | null; newMakeQty: number | null;
  oldBuyQty: number | null; newBuyQty: number | null; oldSupplier: string | null; newSupplier: string | null; reason: string | null; changedBy: string; changedAt: string;
}
export interface ItemDecisionInsight {
  itemCode: string; defaultRecommendation: MakeBuy | null; latest: ItemDecisionHistoryRow | null; history: ItemDecisionHistoryRow[]; audit: MrpDecisionAuditEntry[]; suppliers: ItemSupplier[];
  sapPreferredSupplier: string | null; usableBoms: number; bomMessage: string | null; leadTimeDays: number | null; defaultWarehouse: string | null;
}

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;
const clean = (q: Record<string, unknown>) => Object.fromEntries(Object.entries(q).filter(([, v]) => v !== '' && v !== undefined && v !== null));

export const decisions = {
  save: (id: number, version: number, rows: MrpDecisionRow[]) => unwrap<MrpPreview>(apiClient.put(`/ppc/mrp-runs/${id}/decisions`, { version, rows })),
  submit: (id: number, version: number) => unwrap<MrpPreview>(apiClient.post(`/ppc/mrp-runs/${id}/decisions/submit`, { version })),
  suppliers: (itemCode: string) => unwrap<MrpSupplierOption[]>(apiClient.get('/ppc/mrp-runs/suppliers', { params: { itemCode } })),
  /** SAP's supplier master (business partners of type supplier, read only), searched by code or name. */
  supplierMaster: (search: string) => unwrap<MrpSupplierOption[]>(apiClient.get('/ppc/mrp-runs/supplier-master', { params: clean({ search: search.trim() }) })),
  insight: (itemCode: string) => unwrap<ItemDecisionInsight>(apiClient.get(`/ppc/item-planning/${encodeURIComponent(itemCode)}/decisions`)),
  saveSupplier: (itemCode: string, supplierCode: string, body: ItemSupplierInput) =>
    unwrap<ItemSupplier>(apiClient.put(`/ppc/item-planning/${encodeURIComponent(itemCode)}/suppliers/${encodeURIComponent(supplierCode)}`, body)),
  deleteSupplier: (itemCode: string, supplierCode: string) => unwrap<boolean>(apiClient.delete(`/ppc/item-planning/${encodeURIComponent(itemCode)}/suppliers/${encodeURIComponent(supplierCode)}`))
};

// ---------------------------------------------------------------- portal purchase requests and orders (never SAP documents)
export interface PortalPurchaseLine {
  id: number; lineNumber: number; sourceRef: string | null; itemCode: string; itemName: string | null; uom: string | null; quantity: number; supplierCode: string | null; supplierName: string | null;
  supplierItemCode: string | null; purchaseUom: string | null; price: number | null; currency: string | null; warehouse: string; requiredDate: string; mrpId: number | null; mrpVersionNo: number | null;
  requirementId: number | null; soDocEntry: number | null; soDocNum: number | null; soLineNum: number | null; requestId: number | null; orderId: number | null; amount: number | null;
}
export interface PortalPurchaseOrder {
  id: number; number: string; status: string; requestId: number; requestNumber: string; supplierCode: string; supplierName: string | null; currency: string | null; warehouse: string | null;
  requiredDate: string; mrpId: number | null; mrpVersionNo: number | null; soDocEntry: number | null; soDocNum: number | null; createdBy: string; createdAt: string; version: number;
  lineCount: number; totalQty: number; totalValue: number | null; lines: PortalPurchaseLine[]; history: AuditEntry[];
}
export interface PortalPurchaseRequest {
  id: number; number: string; status: 'Draft' | 'Approved' | 'Rejected' | 'Converted' | 'Cancelled'; source: string; supplierCode: string | null; supplierName: string | null; currency: string | null;
  warehouse: string | null; requiredDate: string; mrpId: number | null; mrpVersionNo: number | null; soDocEntry: number | null; soDocNum: number | null; customerName: string | null; remarks: string | null;
  createdBy: string; createdAt: string; decidedBy: string | null; decidedAt: string | null; decisionComment: string | null; updatedBy: string; updatedAt: string; version: number;
  lineCount: number; totalQty: number; totalValue: number | null; missingSuppliers: number; lines: PortalPurchaseLine[]; orders: PortalPurchaseOrder[]; history: AuditEntry[];
}
export interface PurchaseGrouping { groupByRequiredDate: boolean; groupByWarehouse: boolean }

export const portalPurchase = {
  requests: (q: Record<string, unknown>) => unwrap<Paged<PortalPurchaseRequest>>(apiClient.get('/purchase/portal/requests', { params: clean(q) })),
  request: (id: number) => unwrap<PortalPurchaseRequest>(apiClient.get(`/purchase/portal/requests/${id}`)),
  setSupplier: (id: number, lineId: number, body: { supplierCode: string; price: number | null; currency: string | null; version: number }) =>
    unwrap<PortalPurchaseRequest>(apiClient.put(`/purchase/portal/requests/${id}/lines/${lineId}/supplier`, body)),
  decide: (id: number, to: 'Approved' | 'Rejected', version: number, comment: string | null) =>
    unwrap<PortalPurchaseRequest>(apiClient.put(`/purchase/portal/requests/${id}/status`, { version, comment }, { params: { to } })),
  convert: (id: number, version: number) => unwrap<PortalPurchaseRequest>(apiClient.post(`/purchase/portal/requests/${id}/convert`, { version, comment: null })),
  orders: (q: Record<string, unknown>) => unwrap<Paged<PortalPurchaseOrder>>(apiClient.get('/purchase/portal/orders', { params: clean(q) })),
  order: (id: number) => unwrap<PortalPurchaseOrder>(apiClient.get(`/purchase/portal/orders/${id}`)),
  settings: () => unwrap<PurchaseGrouping>(apiClient.get('/purchase/portal/settings')),
  saveSettings: (body: PurchaseGrouping) => unwrap<PurchaseGrouping>(apiClient.put('/purchase/portal/settings', body))
};
