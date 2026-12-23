import type { ServiceStatusKey } from '../kit/status';

export interface ServiceModuleSpec {
  path: string; title: string; subtitle: string; purpose: string[];
  /** Screens that already exist in the portal and should be used instead of building a duplicate. */
  existing: { label: string; to: string; note: string }[];
  statuses: ServiceStatusKey[];
  columns: string[];
  needs: string[];
}

export const SERVICE_MODULES: ServiceModuleSpec[] = [
  {
    path: 'work-orders', title: 'Service Work Orders', subtitle: 'The job a technician carries out for a ticket.',
    purpose: ['Checklist, time, parts used and photos for each visit.', 'Customer OTP is required before a work order can close.'],
    existing: [{ label: 'Manufacturing Work Orders', to: '/ppc/work-orders', note: 'These are production work orders. Service work orders are separate and must not reuse them.' }],
    statuses: ['Assigned', 'Accepted', 'EnRoute', 'InProgress', 'WaitingSpares', 'PendingOtp', 'Completed', 'Closed'],
    columns: ['Work order', 'Ticket', 'Technician', 'Planned', 'Started', 'Parts used', 'Status'], needs: ['Service work order table and API', 'OTP generation and verification', 'Technician app endpoints']
  },
  {
    path: 'amc', title: 'AMC Management', subtitle: 'Annual maintenance contracts, coverage and renewals.',
    purpose: ['Contract list with coverage, visits included and expiry.', 'Renewal quotations from expiring contracts.'],
    existing: [{ label: 'Sales Quotations', to: '/sales/quotations', note: 'Renewal quotations can be raised here today (SAP).' }, { label: 'A/R Invoices', to: '/sales/invoices', note: 'Contract billing stays in the existing invoice flow.' }, { label: 'Customers', to: '/customers', note: 'Existing customer master (SAP business partners).' }],
    statuses: ['AmcActive', 'AmcExpiring'], columns: ['Contract', 'Customer', 'Equipment covered', 'Start', 'End', 'Visits used', 'Status'], needs: ['AMC contract tables and API', 'Visit entitlement tracking', 'Expiry reminders']
  },
  {
    path: 'preventive', title: 'Preventive Maintenance', subtitle: 'Planned visits generated from contracts and equipment schedules.',
    purpose: ['Schedules by equipment and interval.', 'Overdue visits surface in Needs your attention.'],
    existing: [{ label: 'Workstation Master', to: '/ppc/workstations', note: 'Has a maintenance status for factory machines only.' }, { label: 'Production Calendar', to: '/ppc/calendar', note: 'Machine maintenance windows for manufacturing.' }],
    statuses: ['PmOverdue', 'Assigned', 'Completed'], columns: ['Visit', 'Equipment', 'Customer', 'Due', 'Technician', 'Status'], needs: ['Maintenance schedule tables and API', 'Visit generation job']
  },
  {
    path: 'corrective', title: 'Corrective Maintenance', subtitle: 'Repairs raised from complaints and failures.',
    purpose: ['Root cause, parts and labour for each repair.', 'Links to the ticket and equipment history.'],
    existing: [], statuses: ['NewTicket', 'InProgress', 'WaitingSpares', 'Completed'], columns: ['Repair', 'Ticket', 'Equipment', 'Cause', 'Technician', 'Status'], needs: ['Repair records and API']
  },
  {
    path: 'breakdowns', title: 'Breakdown Management', subtitle: 'Equipment that is down, ranked by impact.',
    purpose: ['Critical breakdowns first, with SLA clock.', 'Repeated failures flagged for root-cause review.'],
    existing: [], statuses: ['EquipmentBreakdown', 'SlaBreached', 'InProgress'], columns: ['Equipment', 'Customer', 'Down since', 'SLA', 'Technician', 'Status'], needs: ['Breakdown flag on equipment', 'SLA timers']
  },
  {
    path: 'installation', title: 'Installation & Warranty', subtitle: 'Commissioning and warranty cover for installed equipment.',
    purpose: ['Installation checklist and handover.', 'Warranty start and end from the installation date.'],
    existing: [{ label: 'Deliveries', to: '/sales/deliveries', note: 'Delivery of the equipment is already tracked (SAP).' }, { label: 'Items', to: '/items', note: 'Product master (SAP items).' }],
    statuses: ['InProgress', 'WarrantyActive', 'Completed'], columns: ['Installation', 'Customer', 'Equipment', 'Serial no.', 'Installed', 'Warranty ends', 'Status'], needs: ['Installed equipment register with serial numbers', 'Warranty rules']
  },
  {
    path: 'equipment', title: 'Equipment 360° View', subtitle: 'Everything about one installed machine.',
    purpose: ['Details, serial number, location, contract and warranty.', 'Full service history, parts replaced and failure count.'],
    existing: [{ label: 'Items', to: '/items', note: 'Product master to pick the model from (SAP).' }, { label: 'Workstation Master', to: '/ppc/workstations', note: 'Factory machines for manufacturing. Customer equipment needs its own register.' }],
    statuses: ['AmcActive', 'WarrantyActive', 'EquipmentBreakdown'], columns: ['Equipment', 'Model', 'Serial no.', 'Customer / site', 'Contract', 'Warranty', 'Status'], needs: ['Customer equipment register', 'Serial number management']
  },
  {
    path: 'customers', title: 'Customer 360° View', subtitle: 'One page per customer: sites, equipment, contracts, tickets and invoices.',
    purpose: ['Sites and contacts, equipment and contracts.', 'Ticket history, feedback and outstanding invoices.'],
    existing: [{ label: 'Customers', to: '/customers', note: 'Existing customer master and detail page. Service tabs should be added to it, not a new master.' }, { label: 'Receivables', to: '/finance/receivables', note: 'Outstanding amounts already exist.' }],
    statuses: ['AmcActive', 'WarrantyActive', 'AmcExpiring'], columns: ['Customer', 'Sites', 'Equipment', 'Open tickets', 'Contract', 'Outstanding'], needs: ['Service sites and contacts', 'Joins from customers to equipment and tickets']
  },
  {
    path: 'technicians', title: 'Technician Management', subtitle: 'Internal company technicians only.',
    purpose: ['Skills, service areas, availability and workload.', 'Performance: jobs closed, first-time fix and time to resolve.'],
    existing: [{ label: 'Users', to: '/administration/users', note: 'Technicians are portal users. Do not create a separate login.' }, { label: 'Roles', to: '/administration/roles', note: 'A Technician role can be granted here.' }, { label: 'Operator Assignment', to: '/ppc/operators', note: 'The same pattern assigns users to manufacturing work.' }],
    statuses: ['Assigned', 'EnRoute', 'InProgress'], columns: ['Technician', 'Skills', 'Area', 'Open jobs', 'Today', 'Status'], needs: ['Technician profile (skills, areas)', 'Availability and location']
  },
  {
    path: 'calendar', title: 'Maintenance Calendar', subtitle: 'Visits by day, week and technician.',
    purpose: ['Planned preventive visits and booked repairs.', 'Drag a visit to another day or technician.'],
    existing: [{ label: 'Workstation Calendar', to: '/ppc/workstation-calendar', note: 'The calendar pattern already exists for factory machines.' }],
    statuses: ['Assigned', 'PmOverdue', 'Completed'], columns: ['Day', 'Visit', 'Customer', 'Technician', 'Status'], needs: ['Scheduled visit data']
  },
  {
    path: 'spares', title: 'Spare Parts Requests', subtitle: 'Parts a technician needs to finish a job.',
    purpose: ['Request, approve and issue parts against a ticket.', 'Jobs waiting for parts surface in Needs your attention.'],
    existing: [{ label: 'Items', to: '/items', note: 'Existing item master (SAP).' }, { label: 'Inventory', to: '/inventory', note: 'Existing stock by warehouse (SAP).' }, { label: 'Material Requests', to: '/ppc/material-requests', note: 'Manufacturing request pattern to reuse.' }],
    statuses: ['WaitingSpares', 'PendingApproval', 'Completed'], columns: ['Request', 'Ticket', 'Item', 'Qty', 'Warehouse', 'Status'], needs: ['Spare part request tables and API', 'Stock issue without SAP dependency']
  },
  {
    path: 'pending-otp', title: 'Pending Customer OTP', subtitle: 'Finished jobs waiting for the customer to confirm.',
    purpose: ['A ticket closes only when the customer gives the OTP.', 'Resend and escalate if the customer does not respond.'],
    existing: [], statuses: ['PendingOtp', 'Closed'], columns: ['Ticket', 'Customer', 'Technician', 'Finished', 'OTP sent', 'Status'], needs: ['OTP generation, expiry and verification', 'SMS / WhatsApp delivery (a later phase)']
  },
  {
    path: 'sla', title: 'SLA & Escalations', subtitle: 'Response and resolution targets, and who is told when they are missed.',
    purpose: ['Targets by priority and contract.', 'Escalation levels and notifications.'],
    existing: [{ label: 'Email Notifications', to: '/administration/email-notifications', note: 'Existing rules, queue and recipients engine to reuse for escalations.' }],
    statuses: ['SlaBreached', 'PendingApproval'], columns: ['Ticket', 'Priority', 'Target', 'Elapsed', 'Escalated to', 'Status'], needs: ['SLA policy tables', 'Timer and escalation job']
  },
  {
    path: 'feedback', title: 'Customer Feedback', subtitle: 'Ratings and complaints after each visit.',
    purpose: ['Rating and comment per closed ticket.', 'Complaints raise a follow-up task.'],
    existing: [], statuses: ['Closed', 'NewTicket'], columns: ['Ticket', 'Customer', 'Technician', 'Rating', 'Comment', 'Status'], needs: ['Feedback capture in the customer app', 'Feedback tables and API']
  },
  {
    path: 'reports', title: 'Service Reports & Analytics', subtitle: 'Operational and contract reporting for Service.',
    purpose: ['Tickets by status, SLA compliance, first-time fix.', 'AMC renewals, technician productivity, repeat failures.'],
    existing: [{ label: 'Reports Center', to: '/reports', note: 'The existing report catalogue and export tools; Service reports should be added there.' }],
    statuses: [], columns: ['Report', 'Description', 'Period'], needs: ['Service data to report on']
  }
];
