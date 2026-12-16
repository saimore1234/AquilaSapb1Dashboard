import { apiClient } from './client';
import type { ApiResponse } from '../types';

// Every call here goes to the portal API, which validates and then writes to SAP Business One through the Service Layer.
// The company comes from the JWT on the server — nothing here sends a database/company. A success message is only shown
// when SAP really created the record (the API never fakes one).

export interface WriteResult { kind: string; key: string; docEntry: number; docNum: number; status: string; company: string }
export interface LookupOption { value: string; label: string; rate?: number | null }

export interface CreateItemPayload {
  itemCode: string; itemName: string; foreignName?: string; itemGroupCode?: number;
  inventoryItem: boolean; salesItem: boolean; purchaseItem: boolean;
  inventoryUom?: string; salesUom?: string; purchaseUom?: string; uomGroupEntry?: number;
  hsn?: string; gstTaxCategory?: string; manageBatches: boolean; manageSerials: boolean;
  barcode?: string; defaultWarehouse?: string; manufacturerCode?: number;
}
export interface BpAddress { name?: string; street?: string; city?: string; state?: string; zipCode?: string; country?: string; gstin?: string }
export interface CreateBusinessPartnerPayload {
  cardCode: string; cardName: string; groupCode?: number; phone?: string; email?: string; contactPerson?: string;
  gstin?: string; pan?: string; paymentTermsCode?: number; creditLimit?: number; billTo?: BpAddress; shipTo?: BpAddress;
}
export interface CreateWarehousePayload { warehouseCode: string; warehouseName: string; street?: string; city?: string; state?: string; zipCode?: string; country?: string }

export interface DocumentLinePayload {
  itemCode?: string; description?: string; quantity: number; warehouseCode?: string; unitPrice?: number; discountPercent?: number;
  taxCode?: string; baseKind?: string; baseEntry?: number; baseLine?: number;
}
export interface CreateDocumentPayload {
  cardCode: string; docDate: string; dueDate?: string; taxDate?: string; partnerReference?: string; remarks?: string;
  freightExpenseCode?: number; freightAmount?: number; series?: number; lines: DocumentLinePayload[];
}
export interface CopyLine { baseLine: number; itemCode: string; description: string | null; warehouseCode: string | null; openQuantity: number; price: number; discountPercent: number; taxCode: string | null }
export interface CopyFrom { baseKind: string; baseEntry: number; baseDocNum: number; cardCode: string; cardName: string | null; lines: CopyLine[] }

/** One key per form instance: a double click or a retried request is recognised by the server and creates only one SAP record. */
export const newIdempotencyKey = () =>
  (typeof crypto !== 'undefined' && 'randomUUID' in crypto ? crypto.randomUUID() : `${Date.now()}-${Math.random().toString(16).slice(2)}`);

async function unwrap<T>(p: Promise<{ data: ApiResponse<T> }>, fallback: string): Promise<T> {
  const { data } = await p;
  if (!data.success || data.data === null || data.data === undefined) throw new Error(data.message || fallback);
  return data.data;
}
const withKey = (key?: string) => (key ? { headers: { 'Idempotency-Key': key } } : undefined);

export const createItem = (p: CreateItemPayload, key?: string) => unwrap<WriteResult>(apiClient.post('/items', p, withKey(key)), 'Failed to create the item.');
export const createCustomer = (p: CreateBusinessPartnerPayload, key?: string) => unwrap<WriteResult>(apiClient.post('/customers', p, withKey(key)), 'Failed to create the customer.');
export const createSupplier = (p: CreateBusinessPartnerPayload, key?: string) => unwrap<WriteResult>(apiClient.post('/suppliers', p, withKey(key)), 'Failed to create the supplier.');
export const createWarehouse = (p: CreateWarehousePayload, key?: string) => unwrap<WriteResult>(apiClient.post('/warehouses', p, withKey(key)), 'Failed to create the warehouse.');
export const setItemActive = (itemCode: string, active: boolean) =>
  unwrap<boolean>(apiClient.put(`/items/${encodeURIComponent(itemCode)}/active`, { active }), 'Failed to change the item status.');

export const createDocument = (module: 'purchase' | 'sales', kind: string, p: CreateDocumentPayload, key?: string) =>
  unwrap<WriteResult>(apiClient.post(`/${module}/${kind}`, p, withKey(key)), 'Failed to create the document.');
export const getCopyFrom = (module: 'purchase' | 'sales', kind: string, baseKind: string, baseEntry: number) =>
  unwrap<CopyFrom>(apiClient.get(`/${module}/${kind}/copy-from/${baseKind}/${baseEntry}`), 'Failed to load the base document.');

export const getLookup = (name: string) => unwrap<LookupOption[]>(apiClient.get(`/lookups/${name}`), `Failed to load ${name}.`);
export const getWriteCapabilities = () => unwrap<{ sapWritesEnabled: boolean }>(apiClient.get('/lookups/capabilities'), 'Failed to load capabilities.');
export const getItemPrice = (item: string, priceList: number) =>
  apiClient.get<ApiResponse<number | null>>('/lookups/item-price', { params: { item, priceList } }).then((r) => r.data.data ?? null);

export const apiError = (e: any, fallback: string): string => e?.response?.data?.message || e?.message || fallback;

/** Document types — mirrors the server's DocumentCatalog. `from` = the documents it can be copied from. */
export interface DocType { module: 'purchase' | 'sales'; kind: string; label: string; from: string[]; needsDue: boolean; dueLabel: string }
export const DOC_TYPES: DocType[] = [
  { module: 'purchase', kind: 'quotations',   label: 'Purchase Quotation', from: ['requests'],            needsDue: true,  dueLabel: 'Valid until' },
  { module: 'purchase', kind: 'orders',       label: 'Purchase Order',     from: ['quotations'],          needsDue: true,  dueLabel: 'Delivery date' },
  { module: 'purchase', kind: 'grpo',         label: 'Goods Receipt PO',   from: ['orders'],              needsDue: true,  dueLabel: 'Due date' },
  { module: 'purchase', kind: 'invoices',     label: 'A/P Invoice',        from: ['orders', 'grpo'],      needsDue: true,  dueLabel: 'Due date' },
  { module: 'purchase', kind: 'credit-memos', label: 'A/P Credit Memo',    from: ['invoices', 'grpo'],    needsDue: false, dueLabel: 'Due date' },
  { module: 'sales',    kind: 'quotations',   label: 'Sales Quotation',    from: [],                      needsDue: true,  dueLabel: 'Valid until' },
  { module: 'sales',    kind: 'orders',       label: 'Sales Order',        from: ['quotations'],          needsDue: true,  dueLabel: 'Delivery date' },
  { module: 'sales',    kind: 'deliveries',   label: 'Delivery',           from: ['orders'],              needsDue: true,  dueLabel: 'Due date' },
  { module: 'sales',    kind: 'invoices',     label: 'A/R Invoice',        from: ['orders', 'deliveries'], needsDue: true, dueLabel: 'Due date' },
  { module: 'sales',    kind: 'credit-memos', label: 'A/R Credit Memo',    from: ['invoices', 'deliveries'], needsDue: false, dueLabel: 'Due date' }
];
export const findDocType = (module: string, kind: string) => DOC_TYPES.find((d) => d.module === module && d.kind === kind);
export const documentsCopyableFrom = (module: string, kind: string) => DOC_TYPES.filter((d) => d.module === module && d.from.includes(kind));
