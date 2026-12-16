import { apiClient } from './client';
import type { ApiResponse } from '../types';

export interface SeriesDocType { code: string; label: string; group: string; source: 'SAP' | 'Portal'; sapObjectCode?: string | null; selectable: boolean; configurable: boolean; note?: string | null }
export interface SapSeries { objectCode: string; series: number; seriesName: string; prefix?: string | null; suffix?: string | null; initialNum: number; nextNumber: number; lastNum: number; numSize: number; locked: boolean; isManual: boolean; period?: string | null; isDefault: boolean; selectable: boolean; preview: string }
export interface SapSeriesList { docType: SeriesDocType; series: SapSeries[]; capability: string }
export interface PortalSeries {
  id: number; docType: string; seriesCode: string; seriesName: string; branchCode?: string | null; prefix: string; separator: string;
  startNumber: number; nextNumber: number; endNumber?: number | null; numberLength: number; financialYear?: string | null;
  isDefault: boolean; isActive: boolean; effectiveFrom?: string | null; effectiveTo?: string | null; remarks?: string | null;
  createdBy: string; createdAt: string; updatedBy?: string | null; updatedAt?: string | null; version: number; preview: string; inUse: boolean;
}
export interface PortalSeriesInput {
  docType: string; seriesCode: string; seriesName: string; branchCode?: string | null; prefix?: string | null; separator?: string | null;
  startNumber: number; nextNumber?: number | null; endNumber?: number | null; numberLength: number; financialYear?: string | null;
  isDefault: boolean; effectiveFrom?: string | null; effectiveTo?: string | null; remarks?: string | null; version: number;
}
export interface SeriesAudit { id: number; seriesId?: number | null; docType: string; action: string; detail?: string | null; succeeded: boolean; userName: string; at: string }
export interface DocumentSeries { docType: string; series: SapSeries[]; defaultSeries?: number | null; canChoose: boolean }

async function unwrap<T>(p: Promise<{ data: ApiResponse<T> }>, fail: string): Promise<T> {
  const { data } = await p;
  if (!data.success || data.data === null || data.data === undefined) throw new Error(data.message || fail);
  return data.data;
}

export const getSeriesDocTypes = () => unwrap<SeriesDocType[]>(apiClient.get('/admin/series/document-types'), 'Could not load document types.');
export const getSapSeries = (docType: string) => unwrap<SapSeriesList>(apiClient.get(`/admin/series/sap/${docType}`), 'Could not load the SAP series.');
export const listPortalSeries = (params: { docType?: string; active?: boolean; search?: string }) => unwrap<PortalSeries[]>(apiClient.get('/admin/series/portal', { params }), 'Could not load the series.');
export const createPortalSeries = (b: PortalSeriesInput) => unwrap<PortalSeries>(apiClient.post('/admin/series/portal', b), 'Could not create the series.');
export const updatePortalSeries = (id: number, b: PortalSeriesInput) => unwrap<PortalSeries>(apiClient.put(`/admin/series/portal/${id}`, b), 'Could not save the series.');
export const setPortalSeriesActive = (id: number, active: boolean, version: number) => unwrap<PortalSeries>(apiClient.post(`/admin/series/portal/${id}/active`, { active, version }), 'Could not change the series.');
export const setPortalSeriesDefault = (id: number, version: number) => unwrap<PortalSeries>(apiClient.post(`/admin/series/portal/${id}/default`, { version }), 'Could not set the default.');
export const previewPortalSeries = (b: PortalSeriesInput) => unwrap<{ preview: string; warning?: string | null }>(apiClient.post('/admin/series/portal/preview', b), 'Could not preview.');
export const getSeriesAudit = (seriesId?: number) => unwrap<SeriesAudit[]>(apiClient.get('/admin/series/portal/audit', { params: { seriesId } }), 'Could not load the audit.');
export const getDocumentSeries = (module: string, kind: string) => unwrap<DocumentSeries>(apiClient.get(`/series/for-document/${module}/${kind}`), 'Could not load series.');
