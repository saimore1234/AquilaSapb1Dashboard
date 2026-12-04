import { apiClient } from '../../../api/client';
import type { Paged } from '../api';
import type { AuditEntry } from '../masters/api';

/** "SAP": read from SAP Business One, never changed here. "Portal": created and versioned in the portal, never written to SAP. */
export type BomSource = 'SAP' | 'Portal';

export interface BomLine {
  lineNo: number; itemCode: string; itemName: string | null; uom: string | null; quantity: number; scrapPercent: number; warehouse: string | null; rate: number;
  operationSeq: number | null; remarks: string | null; kind: string; amount: number;
}
export interface BomOperation {
  sequence: number; operationId: number; operationCode: string; operationName: string; workstationId: number; workstationName: string; setupMinutes: number; runMinutes: number;
  batchSize: number; fixedTime?: boolean; hourRate: number; mandatory: boolean; qualityCheck: boolean; dependsOnSeq: number | null; instructions: string | null; allowOverlap?: boolean;
}
export interface BomDocument {
  source: BomSource; id: number | null; code: string; versionNo: number; itemCode: string; itemName: string | null; uom: string | null; quantity: number; status: string; isDefault: boolean;
  multiLevel: boolean; effectiveFrom: string | null; effectiveTo: string | null; instructions: string | null; remarks: string | null; warehouse: string | null; createdBy: string | null;
  createdAt: string | null; updatedBy: string | null; updatedAt: string | null; version: number; editable: boolean; reference: string; lines: BomLine[]; operations: BomOperation[];
}
export interface BomSummary {
  source: BomSource; id: number | null; code: string; versionNo: number; itemCode: string; itemName: string | null; uom: string | null; quantity: number; status: string; isDefault: boolean;
  multiLevel: boolean; components: number; operations: number; warehouse: string | null; effectiveFrom: string | null; effectiveTo: string | null; updatedOn: string | null;
}
export interface BomChoices { options: BomSummary[]; suggestedSource: BomSource | null; suggestedCode: string | null; suggestedVersion: number | null; message: string | null }
export interface BomCosting {
  quantity: number; materialCost: number; scrapCost: number; operationCost: number; totalCost: number; unitCost: number; plannedMinutes: number; warnings: string[];
  materials: { itemCode: string; itemName: string | null; quantity: number; scrapQty: number; rate: number; amount: number }[];
  operations: { sequence: number; operationName: string; workstationName: string; minutes: number; hourRate: number; cost: number }[];
}
export interface BomLineInput { lineNo: number | null; itemCode: string; quantity: number; scrapPercent: number; warehouse: string | null; rate: number | null; operationSeq: number | null; remarks: string | null }
export interface BomOperationInput {
  sequence: number; operationId: number; workstationId: number | null; setupMinutes: number; runMinutes: number; batchSize: number | null; hourRate: number | null;
  mandatory: boolean; qualityCheck: boolean; dependsOnSeq: number | null; instructions: string | null; fixedTime?: boolean; allowOverlap?: boolean;
}
export interface BomInput {
  itemCode: string; quantity: number; effectiveFrom: string | null; effectiveTo: string | null; multiLevel: boolean; instructions: string | null; remarks: string | null;
  lines: BomLineInput[]; operations: BomOperationInput[]; version: number;
}

const unwrap = async <T,>(call: Promise<{ data: { data: T } }>): Promise<T> => (await call).data.data;
const clean = (q: Record<string, unknown>) => Object.fromEntries(Object.entries(q).filter(([, v]) => v !== '' && v !== undefined && v !== null));

export const boms = {
  list: (q: Record<string, unknown>) => unwrap<Paged<BomSummary>>(apiClient.get('/ppc/bom', { params: clean(q) })),
  forItem: (itemCode: string) => unwrap<BomChoices>(apiClient.get('/ppc/bom/for-item', { params: { itemCode } })),
  get: (source: BomSource, code: string, version?: number) => unwrap<BomDocument>(apiClient.get(`/ppc/bom/${source}/${encodeURIComponent(code)}`, { params: clean({ version }) })),
  byId: (id: number) => unwrap<BomDocument>(apiClient.get(`/ppc/bom/portal/${id}`)),
  versions: (code: string) => unwrap<BomSummary[]>(apiClient.get(`/ppc/bom/portal/${encodeURIComponent(code)}/versions`)),
  history: (id: number) => unwrap<AuditEntry[]>(apiClient.get(`/ppc/bom/portal/${id}/history`)),
  costing: (source: BomSource, code: string, version: number | undefined, quantity: number | undefined) =>
    unwrap<BomCosting>(apiClient.get(`/ppc/bom/${source}/${encodeURIComponent(code)}/costing`, { params: clean({ version, quantity }) })),
  create: (body: BomInput) => unwrap<BomDocument>(apiClient.post('/ppc/bom', body)),
  update: (id: number, body: BomInput) => unwrap<BomDocument>(apiClient.put(`/ppc/bom/portal/${id}`, body)),
  setStatus: (id: number, to: string, version: number) => unwrap<BomDocument>(apiClient.put(`/ppc/bom/portal/${id}/status`, { to, version })),
  setDefault: (id: number, version: number) => unwrap<BomDocument>(apiClient.put(`/ppc/bom/portal/${id}/default`, { to: null, version })),
  newVersion: (code: string) => unwrap<BomDocument>(apiClient.post(`/ppc/bom/portal/${encodeURIComponent(code)}/new-version`, {})),
  duplicate: (source: BomSource, code: string, versionNo?: number) => unwrap<BomDocument>(apiClient.post(`/ppc/bom/${source}/${encodeURIComponent(code)}/duplicate`, { itemCode: null, versionNo: versionNo ?? null })),
  remove: (id: number, version: number) => unwrap<boolean>(apiClient.delete(`/ppc/bom/portal/${id}`, { params: { version } }))
};
