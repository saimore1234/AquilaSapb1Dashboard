import { apiClient } from './client';
import type { ApiResponse } from '../types';

export interface NotificationSettings {
  allowCustomerEmails: boolean;
  allowSupplierEmails: boolean;
  allowTypedExternal: boolean;
  allowTestSend: boolean;
  approvedDomains: string | null;
  testRecipients: string | null;
  administratorEmails: string | null;
  engineEnabled: boolean;
  productionSendingAvailable: boolean;
  senderEmail: string | null;
  smtpPasswordSet: boolean;
  senderIsPersonalMailbox: boolean;
  canChangeExternal: boolean;
}

export interface ManagerRow {
  slpCode: number;
  salespersonName: string;
  salespersonActive: boolean;
  managerName: string | null;
  managerEmail: string | null;
  managerUsername: string | null;
  mappingActive: boolean;
  updatedBy: string | null;
  updatedAtUtc: string | null;
}

export interface ManagerChange { slpCode: number; managerName: string; managerEmail: string; managerUsername: string | null; active: boolean }
export interface UserEmailRow { username: string; roleName: string | null; isActive: boolean; email: string | null }
export interface AuditEntry { atUtc: string; username: string; action: string; detail: string | null }

export interface SampleOptions {
  salespersons: { code: number; name: string }[];
  rules: { id: number; name: string; eventId: string; status: string }[];
  events: { id: string; name: string; category: string; recipientTypes: string[] }[];
  roles: string[];
  testSendOn: boolean;
  testRecipients: string[];
}

export interface RecipientInput { kind: 'To' | 'Cc' | 'Bcc'; type: string; value?: string | null }

export interface SampleRequest {
  ruleId?: number;
  eventId?: string;
  recipients?: RecipientInput[];
  salespersonCode?: number;
  customerEmail?: string;
  supplierEmail?: string;
}

export interface PreviewRecipient { kind: string; source: string; name: string | null; address: string | null; eligible: boolean; reason: string | null }

export interface Preview {
  eventName: string;
  conditionsText: string;
  conditionsMet: boolean;
  recipients: PreviewRecipient[];
  eligibleCount: number;
  addressesMasked: boolean;
  subject: string | null;
  html: string | null;
  text: string | null;
}

const ROOT = '/admin/notifications';

/** Unwraps the API envelope; on an HTTP error the server's own message is thrown. */
async function call<T>(request: Promise<{ data: ApiResponse<T> }>, failMessage: string): Promise<T> {
  try {
    const { data } = await request;
    if (!data.success || data.data === null || data.data === undefined) throw new Error(data.message || failMessage);
    return data.data;
  } catch (err) {
    const message = (err as { response?: { data?: { message?: string } } }).response?.data?.message;
    throw new Error(message || (err as Error).message || failMessage);
  }
}

export const getNotificationSettings = () => call<NotificationSettings>(apiClient.get(`${ROOT}/settings`), 'Failed to load the settings.');
export const saveNotificationSettings = (body: Partial<NotificationSettings> & { confirm: boolean }) =>
  call<NotificationSettings>(apiClient.put(`${ROOT}/settings`, body), 'Failed to save the settings.');
export const getManagers = () => call<ManagerRow[]>(apiClient.get(`${ROOT}/managers`), 'Failed to load the manager mapping.');
export const saveManagers = (items: ManagerChange[]) => call<ManagerRow[]>(apiClient.put(`${ROOT}/managers`, { items }), 'Failed to save the manager mapping.');
export const getManagerAudit = (slpCode: number) => call<AuditEntry[]>(apiClient.get(`${ROOT}/managers/audit`, { params: { slpCode } }), 'Failed to load the history.');
export const getUserEmails = () => call<UserEmailRow[]>(apiClient.get(`${ROOT}/user-emails`), 'Failed to load the users.');
export const saveUserEmails = (items: { username: string; email: string }[]) => call<UserEmailRow[]>(apiClient.put(`${ROOT}/user-emails`, { items }), 'Failed to save the addresses.');
export const getSampleOptions = () => call<SampleOptions>(apiClient.get(`${ROOT}/sample-options`), 'Failed to load the preview choices.');
export const previewNotification = (body: SampleRequest) => call<Preview>(apiClient.post(`${ROOT}/preview`, body), 'Preview failed.');
export const testSendNotification = (body: SampleRequest & { testRecipient: string; confirm: boolean }) =>
  call<{ success: boolean; message: string }>(apiClient.post(`${ROOT}/test-send`, body, { timeout: 60000 }), 'Test send failed.');
