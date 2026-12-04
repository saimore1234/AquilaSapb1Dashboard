/**
 * One status badge for the whole manufacturing module. Every list and detail page renders statuses through
 * this component, so the same word always has the same colour and label everywhere.
 *
 * Tones: neutral = not started / inactive, info = planned / released / waiting, warning = in progress / needs attention,
 * success = done / approved / passed, danger = blocked / rejected / failed / short.
 */
type Tone = 'neutral' | 'info' | 'warning' | 'success' | 'danger' | 'brand';

const STATUS: Record<string, [Tone, string?]> = {
  // documents in general
  Draft: ['neutral'], Open: ['info'], Submitted: ['info'], Planned: ['info'], Planning: ['info'], Released: ['info'], Proposed: ['info'],
  NotStarted: ['neutral', 'Not started'], Pending: ['warning'], PendingApproval: ['warning', 'Pending approval'], 'Pending Approval': ['warning'],
  Review: ['warning', 'In review'], PendingReview: ['warning', 'Pending approval'], NeedsCorrection: ['warning', 'Needs correction'], Calculating: ['info'], InReview: ['warning', 'In review'], ReturnedForCorrection: ['warning', 'Returned'], Returned: ['warning'],
  InProgress: ['warning', 'In progress'], 'In Progress': ['warning'], Running: ['warning'], Paused: ['neutral'], OnHold: ['danger', 'On hold'], 'On Hold': ['danger'],
  PartiallyCompleted: ['warning', 'Partially completed'], PartiallyFulfilled: ['warning', 'Partially fulfilled'], 'Partially Fulfilled': ['warning'], Partial: ['warning'],
  Completed: ['success'], Fulfilled: ['success'], Approved: ['success'], Closed: ['neutral'], Done: ['success'], Handled: ['success'], Received: ['success'],
  Posted: ['success'], Counted: ['success'], Active: ['success'], Default: ['brand'], Inactive: ['neutral'], Archived: ['neutral'],
  Cancelled: ['neutral'], Canceled: ['neutral', 'Cancelled'], Superseded: ['neutral'], Reversed: ['neutral'], Expired: ['neutral'],
  Rejected: ['danger'], Failed: ['danger'], Blocked: ['danger'], Error: ['danger'], Overdue: ['danger'], Delayed: ['danger'], Late: ['danger'],
  // quality
  Passed: ['success'], Accepted: ['success'], QualityHold: ['danger', 'Quality hold'], NotInspected: ['neutral', 'Not inspected'],
  // readiness and stock
  Ready: ['success'], Waiting: ['info'], Sufficient: ['success'], Available: ['success'], Short: ['danger'], Shortage: ['danger'], Unavailable: ['danger'],
  FullyTransferred: ['success', 'Fully transferred'], PartlyTransferred: ['warning', 'Partly transferred'], NotTransferred: ['neutral', 'Not transferred'],
  'Review required': ['danger'], Unclassified: ['danger'],
  // SAP posting
  NotPosted: ['neutral', 'Not posted'], 'Not posted': ['neutral'], PortalOnly: ['neutral', 'Portal only'],
  // planning words
  Make: ['info'], Buy: ['warning'], Manufacture: ['info'], Purchase: ['warning'], Subcontract: ['brand'], NonPlanning: ['neutral', 'Non-planning'],
  Urgent: ['danger'], High: ['warning'], Normal: ['neutral'], Low: ['neutral'],
  // sales order planning state (production plan and MRP routes, counted once)
  'Not Planned': ['neutral'], 'Partially Planned': ['warning'], 'MRP Processed': ['brand'], 'PPC / Production Plan Processed': ['info'], 'Fully Planned': ['success'],
  'Work Order Created': ['info'], 'In Production': ['warning'], 'Cancelled / Closed': ['neutral'], 'Planning Exception': ['danger'], 'Missing Supplier': ['danger'],
  // sources
  SAP: ['info'], Portal: ['brand'], MRP: ['brand'], Manual: ['neutral'],
  // execution modes
  JobCard: ['brand', 'Job cards'], Direct: ['neutral', 'Direct'],
  // machine recommendations (advisory: never a reservation)
  NotEvaluated: ['neutral', 'Not evaluated'], RecommendationAvailable: ['success', 'Recommendation available'], ManualSelectionRequired: ['warning', 'Manual selection required'],
  NoSuitableMachine: ['danger', 'No suitable machine'], CapacityConflict: ['danger', 'Capacity conflict'], RecalculationRequired: ['warning', 'Recalculation required'],
  Scheduled: ['info'], Stale: ['warning', 'Recalculation required'], Current: ['success', 'Up to date'], Conflict: ['danger'], Maintenance: ['danger', 'Under maintenance'], Unknown: ['neutral'],
  Valid: ['success'], Invalid: ['danger'], InUse: ['success', 'In use'], NoRecommendation: ['neutral', 'No recommendation']
};

const TONE_CLASS: Record<Tone, string> = {
  neutral: 'badge-neutral', info: 'badge-info', warning: 'badge-warning', success: 'badge-success', danger: 'badge-danger',
  brand: 'badge bg-brand-50 text-brand-700 dark:bg-brand-900/40 dark:text-brand-200'
};
const DOT_CLASS: Record<Tone, string> = {
  neutral: 'bg-ink-tertiary', info: 'bg-info', warning: 'bg-warning', success: 'bg-success', danger: 'bg-danger', brand: 'bg-brand-600'
};

/** Splits "PartiallyCompleted" into "Partially completed" when the status is not in the table. */
const humanize = (s: string) => s.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/^./, (c) => c.toUpperCase()).replace(/ ([A-Z])(?=[a-z])/g, (m) => m.toLowerCase());

export function statusTone(status: string | null | undefined): Tone {
  if (!status) return 'neutral';
  return STATUS[status]?.[0] ?? 'neutral';
}
export function statusLabel(status: string | null | undefined): string {
  if (!status) return '—';
  return STATUS[status]?.[1] ?? (STATUS[status] ? status : humanize(status));
}

/** The one status badge. `title` is shown on hover, e.g. the reason a step is waiting. */
export function StatusBadge({ status, title, dot = true }: { status: string | null | undefined; title?: string | null; dot?: boolean }) {
  if (!status) return <span className="text-ink-tertiary">—</span>;
  const tone = statusTone(status);
  return (
    <span className={`${TONE_CLASS[tone]} whitespace-nowrap`} title={title ?? undefined} data-status={status}>
      {dot && <span aria-hidden className={`h-1.5 w-1.5 rounded-full ${DOT_CLASS[tone]}`} />}
      {statusLabel(status)}
    </span>
  );
}

/** Chart colours that follow the same tones, for status distributions. */
export const TONE_COLOR: Record<Tone, string> = {
  neutral: '#94a3b8', info: '#3b82f6', warning: '#f59e0b', success: '#16a34a', danger: '#dc2626', brand: '#4f46e5'
};
export const statusColor = (status: string) => TONE_COLOR[statusTone(status)];
