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
  hourlyLimit: number;
  maxHourlyLimit: number;
  bodyRetentionDays: number;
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

// ---- queue, history and delivery logs -----------------------------------------------------------

export type QueueView = 'queue' | 'history';
export interface QueueFilter { status: string; ruleId: string; from: string; to: string; search: string }
export interface QueueRow {
  id: number;
  ruleName: string | null;
  eventId: string;
  eventReference: string;
  documentNumber: string | null;
  status: string;
  attempts: number;
  subject: string | null;
  to: string | null;
  cc: string | null;
  bcc: string | null;
  failureReason: string | null;
  createdAtUtc: string;
  nextAttemptAtUtc: string | null;
  sentAtUtc: string | null;
  expiresAtUtc: string | null;
  cancelReason: string | null;
  canRetry: boolean;
  canCancel: boolean;
  canResolve: boolean;
}
export interface DeliveryState {
  engineEnabled: boolean;
  workerEnabled: boolean;
  productionSendingAvailable: boolean;
  pausedUntilUtc: string | null;
  pauseReason: string | null;
  hourlyLimit: number;
  remainingThisHour: number;
}
export interface QueueList {
  items: QueueRow[];
  total: number;
  page: number;
  pageSize: number;
  contentHidden: boolean;
  rules: { id: number; name: string }[];
  delivery: DeliveryState;
}
export interface QueueAttempt { startedAtUtc: string; outcome: string | null; detail: string | null; to: string | null; cc: string | null; bcc: string | null }
export interface QueueDetail extends QueueRow {
  contentHidden: boolean;
  bodyRemoved: boolean;
  html: string | null;
  recipients: { kind: string; source: string | null; address: string }[];
  history: QueueAttempt[];
  resolvedBy: string | null;
  resolvedAtUtc: string | null;
  resolutionNote: string | null;
}
export interface LogFilter { level: string; stage: string; queueId: string; from: string; to: string; search: string }
export interface LogEntry { atUtc: string; level: string; stage: string; ruleId: number | null; queueId: number | null; message: string }

/** Empty filters are left out of the address, and so is a date while its year is still being typed. */
const filled = (params: object) => Object.fromEntries(Object.entries(params)
  .filter(([k, v]) => v !== '' && v !== undefined && !((k === 'from' || k === 'to') && String(v) < '2000')));

export const getMessages = (view: QueueView, filter: QueueFilter & { page: number; pageSize: number }) =>
  call<QueueList>(apiClient.get(`${ROOT}/${view}`, { params: filled(filter) }), 'Failed to load the messages.');
export const getMessage = (view: QueueView, id: number) => call<QueueDetail>(apiClient.get(`${ROOT}/${view}/${id}`), 'Failed to load the message.');
export const retryMessage = (id: number) => call<{ id: number }>(apiClient.post(`${ROOT}/queue/${id}/retry`, {}), 'Retry failed.');
export const cancelMessage = (id: number) => call<{ id: number }>(apiClient.post(`${ROOT}/queue/${id}/cancel`, {}), 'Cancel failed.');
export const resolveMessage = (id: number, body: { resolution: string; note: string; confirm: boolean }) =>
  call<{ id: number }>(apiClient.post(`${ROOT}/queue/${id}/resolve`, body), 'Could not record it.');
export const getLogs = (filter: LogFilter & { skip: number; take: number }) =>
  call<LogEntry[]>(apiClient.get(`${ROOT}/logs`, { params: filled(filter) }), 'Failed to load the logs.');

// ---- detection status (read only) ---------------------------------------------------------------

export interface DetectorRow {
  ruleId: number;
  ruleName: string | null;
  ruleActive: boolean;
  eventId: string;
  detector: string;
  status: string;
  note: string | null;
  lastRunAtUtc: string | null;
  lastSuccessAtUtc: string | null;
  nextRunAtUtc: string | null;
  consecutiveFailures: number;
  queuedTotal: number;
  outcomes: Record<string, number>;
}
export interface DetectionStatus {
  companyCode: string;
  builtDetectors: { detector: string; label: string; events: string[]; connected: boolean }[];
  engineEnabled: boolean;
  engineActivatedAtUtc: string | null;
  detectionEnabled: boolean;
  configurationErrors: string[];
  pollSeconds: number;
  catchUpHours: number;
  readConnectionConfigured: boolean;
  deliveryAvailable: boolean;
  registeredEvents: { eventId: string }[];
  detectors: DetectorRow[];
  queue: Record<string, number>;
  expiredLast7Days: number;
  oldestWaitingUtc: string | null;
}

export const getDetectionStatus = () => call<DetectionStatus>(apiClient.get(`${ROOT}/detection`), 'Failed to load the detection status.');

// ---- rules, templates and dashboard --------------------------------------------------------------

export interface ConditionNode { logic?: 'And' | 'Or'; items?: ConditionNode[]; field?: string; operator?: string; values?: string[] }
export interface EventSummary { id: string; name: string; category: string; triggerType: string; status: string; statusNote: string | null }
export interface EventDetail extends EventSummary {
  fields: { name: string; label: string; type: 'Text' | 'Number' | 'Date'; operators: string[] }[];
  recipientTypes: string[];
  defaultTemplate: { name: string; subject: string; bodyHtml: string } | null;
}
export interface RuleSchedule { frequency: string; timeOfDay?: string | null; timeZoneId: string; startDate: string; intervalMinutes?: number | null }
export interface RuleSummary { id: number; name: string; eventId: string; status: string }
/** versionTag, not the numeric version: that one is too large for a JavaScript number to hold exactly. */
export interface RuleDetail extends RuleSummary { description: string | null; schedule: RuleSchedule | null; conditionsText: string; recipients: RecipientInput[]; versionTag: string; activationBlockers: string[] }
export interface Template { id: number; name: string; eventId: string; subject: string; bodyHtml: string; isEnabled: boolean }
export interface TemplateInput { name: string; eventId: string; subject: string; bodyHtml: string }
export interface RuleInput {
  name: string; description?: string; eventId: string; triggerType: 'Event' | 'Scheduled'; priority: 'Normal'; templateId: number;
  conditions: ConditionNode | null; recipients: RecipientInput[]; schedule?: RuleSchedule;
}

export const getEvent = (id: string) => call<EventDetail>(apiClient.get(`${ROOT}/events/${encodeURIComponent(id)}`), 'Failed to load the event.');
export const getEvents = () => call<EventSummary[]>(apiClient.get(`${ROOT}/events`), 'Failed to load the events.');
export const getRules = () => call<{ items: RuleSummary[]; total: number }>(apiClient.get(`${ROOT}/rules`, { params: { pageSize: 100 } }), 'Failed to load the rules.');
export const checkConditions = (eventId: string, conditions: ConditionNode | null) =>
  call<{ valid: boolean; errors: string[]; description: string | null }>(apiClient.post(`${ROOT}/rules/validate-conditions`, { eventId, conditions }), 'Could not check the conditions.');
export const getRule = (id: number) => call<RuleDetail>(apiClient.get(`${ROOT}/rules/${id}`), 'Failed to load the rule.');
export const createRule = (body: RuleInput) => call<RuleDetail>(apiClient.post(`${ROOT}/rules`, body), 'Failed to save the rule.');
export const activateRule = (id: number, version: string) => call<RuleDetail>(apiClient.post(`${ROOT}/rules/${id}/activate`, { version }), 'Activation failed.');
export const disableRule = (id: number, version: string) => call<RuleDetail>(apiClient.post(`${ROOT}/rules/${id}/disable`, { version }), 'Failed to disable the rule.');
export const deleteRule = (id: number, version: string) => call<object>(apiClient.delete(`${ROOT}/rules/${id}`, { params: { version } }), 'Failed to delete the rule.');
export const getTemplates = (eventId: string) => call<Template[]>(apiClient.get(`${ROOT}/templates`, { params: { eventId } }), 'Failed to load the message texts.');
export const createTemplate = (body: TemplateInput) => call<Template>(apiClient.post(`${ROOT}/templates`, body), 'Failed to save the message text.');
export const previewTemplate = (body: TemplateInput) => call<{ subject: string; html: string }>(apiClient.post(`${ROOT}/templates/preview`, body), 'Preview failed.');

export interface Dashboard {
  companyCode: string;
  days: number;
  sendingAvailable: boolean;
  counts: { eventId: string; ruleId: number | null; ruleName: string | null; status: string; expired: number; held: number; total: number }[];
  recent: { id: number; eventId: string; ruleName: string | null; eventReference: string; documentNumber: string | null; status: string; cancelReason: string | null; createdAtUtc: string }[];
  recentTotal: number;
  problems: { level: string; stage: string; total: number; lastAtUtc: string }[];
}
export const getDashboard = (filter: { days: number; eventId: string; search: string; page: number }) =>
  call<Dashboard>(apiClient.get(`${ROOT}/dashboard`, { params: filled(filter) }), 'Failed to load the dashboard.');
