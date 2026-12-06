import { apiClient } from '../../../api/client';

const unwrap = async <T,>(p: Promise<{ data: { data: T } }>): Promise<T> => (await p).data.data;
const clean = (q: Record<string, unknown>) => Object.fromEntries(Object.entries(q).filter(([, v]) => v !== undefined && v !== null && v !== ''));

export type BatchQualityStatus = 'NotInspected' | 'Passed' | 'Failed' | 'OnHold' | 'Released' | 'Rejected';
export interface BatchQuality { itemCode: string; batchNo: string; status: BatchQualityStatus; reason: string | null; source: string | null; sourceId: number | null; at: string | null }
export interface BatchQualityEvent { id: number; eventType: string; reason: string; createdBy: string; createdAt: string }

export interface GenealogyLink {
  id: number; eventType: string; workOrderId: number; workOrderNumber: string; jobCardId: number | null; jobCardNumber: string | null; operation: string | null; reportId: number | null; entryNumber: string | null;
  receiptId: number | null; receiptNumber: string | null; reworkId: number | null; reworkNumber: string | null; inputItem: string; inputBatch: string; outputItem: string; outputBatch: string; quantity: number; uom: string | null;
  status: string; reversalOfId: number | null; reason: string | null; createdBy: string; createdAt: string; reversedAt: string | null; reversedBy: string | null; reversalReason: string | null;
}
export interface GenealogyCandidate { itemCode: string; batchNo: string; consumed: number; allocated: number; available: number }
export interface GenealogyView { workOrderId: number; workOrderNumber: string; receiptId: number; receiptNumber: string; outputItem: string; outputBatch: string | null; quantity: number; receiptStatus: string; links: GenealogyLink[]; candidates: GenealogyCandidate[]; rule: string }

export interface GenealogyNode { key: string; itemCode: string; itemName: string | null; batchNo: string; quality: string; qualityReason: string | null; level: number; root: boolean; hasMore: boolean }
export interface GenealogyEdge {
  id: number; from: string; to: string; eventType: string; workOrderId: number; workOrderNumber: string; jobCardId: number | null; jobCardNumber: string | null; operation: string | null; reportId: number | null; entryNumber: string | null;
  receiptId: number | null; receiptNumber: string | null; reworkId: number | null; reworkNumber: string | null; quantity: number; uom: string | null; reversed: boolean;
}
export interface GenealogyGraph { direction: string; rootKey: string; nodes: GenealogyNode[]; edges: GenealogyEdge[]; warnings: string[]; truncated: boolean; maxDepth: number; maxNodes: number }

export interface RegisterRow {
  at: string; batchNo: string; itemCode: string; itemName: string | null; movementType: string; fromWarehouse: string | null; toWarehouse: string | null; quantity: number; uom: string | null;
  workOrderId: number | null; workOrderNumber: string | null; jobCardId: number | null; jobCardNumber: string | null; operation: string | null; sourceDocument: string; sourceLink: string | null; reference: string | null; user: string; status: string; origin: string;
}
export interface RegisterPage { items: RegisterRow[]; page: number; pageSize: number; totalCount: number; sapIncluded: boolean; note: string }

export const genealogy = {
  ofReceipt: (wo: number, receipt: number) => unwrap<GenealogyView>(apiClient.get(`/ppc/work-orders/${wo}/receipts/${receipt}/genealogy`)),
  allocate: (wo: number, receipt: number, body: { requestKey: string; lines: { itemCode: string; batchNo: string; quantity: number }[] }) => unwrap<GenealogyView>(apiClient.post(`/ppc/work-orders/${wo}/receipts/${receipt}/genealogy`, body)),
  reverse: (wo: number, linkId: number, reason: string) => unwrap<GenealogyView>(apiClient.post(`/ppc/work-orders/${wo}/genealogy/${linkId}/reverse`, { reason })),
  graph: (q: { batchNo: string; itemCode?: string; direction: 'Forward' | 'Backward'; depth?: number; maxNodes?: number }) => unwrap<GenealogyGraph>(apiClient.get('/ppc/batch-genealogy', { params: clean(q) })),
  register: (q: Record<string, unknown>) => unwrap<RegisterPage>(apiClient.get('/ppc/batch-movements', { params: clean(q) })),
  quality: (itemCode: string, batchNo: string) => unwrap<BatchQuality>(apiClient.get('/ppc/batch-quality', { params: { itemCode, batchNo } })),
  setQuality: (body: { requestKey: string; itemCode: string; batchNo: string; event: 'Hold' | 'Release' | 'Reject'; reason: string }) => unwrap<BatchQuality>(apiClient.post('/ppc/batch-quality', body))
};
