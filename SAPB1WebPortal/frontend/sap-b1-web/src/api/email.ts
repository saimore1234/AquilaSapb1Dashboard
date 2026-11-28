import { apiClient } from './client';
import type { ApiResponse } from '../types';

export interface EmailSettings {
  configured: boolean;
  smtpHost: string;
  smtpPort: number;
  encryption: 'None' | 'Ssl' | 'StartTls';
  useAuthentication: boolean;
  username: string | null;
  hasPassword: boolean;
  senderEmail: string;
  senderName: string | null;
  defaultCc: string | null;
  defaultBcc: string | null;
  isEnabled: boolean;
  customerEmailsEnabled: boolean;
  connectionStatus: 'NotTested' | 'Connected' | 'Failed';
  lastSuccessAtUtc: string | null;
  lastFailureAtUtc: string | null;
  lastError: string | null;
}

export type SaveEmailSettings = Pick<EmailSettings, 'smtpHost' | 'smtpPort' | 'encryption' | 'useAuthentication' | 'username' | 'senderEmail' | 'senderName' | 'defaultCc' | 'defaultBcc'>;

export interface EmailTestResult { success: boolean; message: string }

export interface SalespersonEmail {
  slpCode: number;
  name: string;
  activeInSap: boolean;
  sapEmail: string | null;
  notificationEmail: string | null;
  enabled: boolean;
}

const ROOT = '/admin/email-configuration';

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

export const getEmailSettings = () => call<EmailSettings>(apiClient.get(ROOT), 'Failed to load the email settings.');
export const saveEmailSettings = (body: SaveEmailSettings) => call<EmailSettings>(apiClient.put(ROOT, body), 'Failed to save the email settings.');
export const setSmtpPassword = (password: string) => call<EmailSettings>(apiClient.put(`${ROOT}/password`, { password }), 'Failed to save the password.');
export const removeSmtpPassword = () => call<EmailSettings>(apiClient.delete(`${ROOT}/password`), 'Failed to remove the password.');
export const setEmailEnabled = (enabled: boolean) => call<EmailSettings>(apiClient.put(`${ROOT}/enabled`, { enabled }), 'Failed to change the email service.');
// SMTP servers can be slow: allow longer than the server's own limit.
export const testSmtpConnection = () => call<EmailTestResult>(apiClient.post(`${ROOT}/test-connection`, {}, { timeout: 60000 }), 'Connection test failed.');
export const sendTestEmail = (recipient: string) => call<EmailTestResult>(apiClient.post(`${ROOT}/test-email`, { recipient }, { timeout: 60000 }), 'Test email failed.');
/** The server returns only salespersons active in SAP unless includeInactive is true. */
export const getSalespersonEmails = (includeInactive = false) =>
  call<SalespersonEmail[]>(apiClient.get(`${ROOT}/salespersons`, { params: { includeInactive } }), 'Failed to load salespersons.');
export const saveSalespersonEmails = (items: { slpCode: number; email: string; enabled: boolean }[], includeInactive = false) =>
  call<SalespersonEmail[]>(apiClient.put(`${ROOT}/salespersons`, { items }, { params: { includeInactive } }), 'Failed to save salesperson emails.');
