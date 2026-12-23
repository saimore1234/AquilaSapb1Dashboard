import {
  AlertOctagon, AlertTriangle, BadgeCheck, CalendarClock, CheckCircle2, CircleDot, Clock, KeyRound, Lock, PackageSearch,
  ShieldCheck, Siren, Truck, UserCheck, UserPlus, Wrench, XCircle, type LucideIcon
} from 'lucide-react';

/**
 * Service status highlighters. One definition per status so the same word always has the same colour, icon and label
 * in every Service screen. Colour is never the only signal: each badge carries an icon and its text.
 */
export type ServiceStatusKey =
  | 'NewTicket' | 'Assigned' | 'Accepted' | 'EnRoute' | 'InProgress' | 'WaitingSpares' | 'PendingApproval' | 'PendingOtp'
  | 'Completed' | 'Closed' | 'Cancelled' | 'SlaBreached' | 'PmOverdue' | 'AmcExpiring' | 'AmcActive' | 'WarrantyActive' | 'EquipmentBreakdown';

type Colour = 'orange' | 'purple' | 'teal' | 'blue' | 'amber' | 'green' | 'grey' | 'red';

/** Light and dark pairs. Literal class names so Tailwind can see them. */
const COLOUR: Record<Colour, { badge: string; dot: string; bar: string }> = {
  orange: { badge: 'bg-orange-100 text-orange-800 dark:bg-orange-950/60 dark:text-orange-300', dot: 'bg-orange-500', bar: 'border-l-orange-500' },
  purple: { badge: 'bg-purple-100 text-purple-800 dark:bg-purple-950/60 dark:text-purple-300', dot: 'bg-purple-500', bar: 'border-l-purple-500' },
  teal: { badge: 'bg-teal-100 text-teal-800 dark:bg-teal-950/60 dark:text-teal-300', dot: 'bg-teal-500', bar: 'border-l-teal-500' },
  blue: { badge: 'bg-blue-100 text-blue-800 dark:bg-blue-950/60 dark:text-blue-300', dot: 'bg-blue-500', bar: 'border-l-blue-500' },
  amber: { badge: 'bg-amber-100 text-amber-900 dark:bg-amber-950/60 dark:text-amber-300', dot: 'bg-amber-500', bar: 'border-l-amber-500' },
  green: { badge: 'bg-green-100 text-green-800 dark:bg-green-950/60 dark:text-green-300', dot: 'bg-green-500', bar: 'border-l-green-600' },
  grey: { badge: 'bg-slate-200 text-slate-700 dark:bg-slate-800 dark:text-slate-300', dot: 'bg-slate-400', bar: 'border-l-slate-400' },
  red: { badge: 'bg-red-100 text-red-800 dark:bg-red-950/60 dark:text-red-300', dot: 'bg-red-500', bar: 'border-l-red-500' }
};

export const SERVICE_STATUS: Record<ServiceStatusKey, { label: string; colour: Colour; icon: LucideIcon; meaning: string }> = {
  NewTicket: { label: 'New ticket', colour: 'orange', icon: CircleDot, meaning: 'Raised and not yet assigned.' },
  Assigned: { label: 'Assigned', colour: 'purple', icon: UserPlus, meaning: 'A technician has been chosen.' },
  Accepted: { label: 'Accepted', colour: 'teal', icon: UserCheck, meaning: 'The technician accepted the job.' },
  EnRoute: { label: 'En route', colour: 'blue', icon: Truck, meaning: 'The technician is travelling to the customer.' },
  InProgress: { label: 'In progress', colour: 'blue', icon: Wrench, meaning: 'Work is being carried out.' },
  WaitingSpares: { label: 'Waiting for spare parts', colour: 'purple', icon: PackageSearch, meaning: 'Work is paused until parts arrive.' },
  PendingApproval: { label: 'Pending customer approval', colour: 'amber', icon: Clock, meaning: 'The customer must approve a quotation or visit.' },
  PendingOtp: { label: 'Pending OTP', colour: 'orange', icon: KeyRound, meaning: 'Work is done; the customer OTP is needed to close the ticket.' },
  Completed: { label: 'Completed', colour: 'green', icon: CheckCircle2, meaning: 'Work is finished.' },
  Closed: { label: 'Closed', colour: 'green', icon: Lock, meaning: 'Closed with the customer OTP.' },
  Cancelled: { label: 'Cancelled', colour: 'grey', icon: XCircle, meaning: 'Cancelled before completion.' },
  SlaBreached: { label: 'SLA breached', colour: 'red', icon: Siren, meaning: 'The response or resolution time has been missed.' },
  PmOverdue: { label: 'PM overdue', colour: 'red', icon: CalendarClock, meaning: 'Preventive maintenance is past its due date.' },
  AmcExpiring: { label: 'AMC expiring', colour: 'amber', icon: AlertTriangle, meaning: 'The contract ends soon and needs renewal.' },
  AmcActive: { label: 'AMC active', colour: 'green', icon: BadgeCheck, meaning: 'Covered by a running contract.' },
  WarrantyActive: { label: 'Warranty active', colour: 'green', icon: ShieldCheck, meaning: 'Covered by warranty.' },
  EquipmentBreakdown: { label: 'Equipment breakdown', colour: 'red', icon: AlertOctagon, meaning: 'The equipment is down.' }
};

export const accentBar = (key: ServiceStatusKey) => COLOUR[SERVICE_STATUS[key].colour].bar;

/** The one Service status badge: dot colour, icon and text together. */
export function ServiceStatusBadge({ status, compact = false }: { status: ServiceStatusKey; compact?: boolean }) {
  const s = SERVICE_STATUS[status];
  const c = COLOUR[s.colour];
  const Icon = s.icon;
  return (
    <span className={`inline-flex items-center gap-1 rounded-full font-medium whitespace-nowrap ${compact ? 'px-2 py-0.5 text-[11px]' : 'px-2.5 py-1 text-xs'} ${c.badge}`} title={s.meaning} data-status={status}>
      <Icon className={compact ? 'h-3 w-3' : 'h-3.5 w-3.5'} aria-hidden="true" />
      {s.label}
    </span>
  );
}

export function StatusLegend({ keys }: { keys?: ServiceStatusKey[] }) {
  return (
    <ul className="flex flex-wrap gap-1.5" aria-label="Status colours">
      {(keys ?? (Object.keys(SERVICE_STATUS) as ServiceStatusKey[])).map((k) => <li key={k}><ServiceStatusBadge status={k} compact /></li>)}
    </ul>
  );
}
