import type { ServiceStatusKey } from '../kit/status';

/**
 * ILLUSTRATIVE SAMPLE DATA for the Service design preview. It lives only in this folder, is only shown when a person
 * switches "Preview with sample data" on, is never sent anywhere and never mixed with portal or SAP data.
 */
export interface SampleTicket {
  id: string; customer: string; site: string; equipment: string; issue: string; type: 'Breakdown' | 'Preventive' | 'Installation' | 'Complaint';
  priority: 'Critical' | 'High' | 'Normal'; status: ServiceStatusKey; technician: string | null; raised: string; slaDue: string; slaBreached?: boolean;
}

export const SAMPLE_TICKETS: SampleTicket[] = [
  { id: 'TKT-0412', customer: 'Sample Customer A', site: 'Plant 1', equipment: 'Chiller CH-02', issue: 'Not cooling below 12°C', type: 'Breakdown', priority: 'Critical', status: 'NewTicket', technician: null, raised: 'Today 08:10', slaDue: 'Today 12:10', slaBreached: false },
  { id: 'TKT-0411', customer: 'Sample Customer B', site: 'Warehouse', equipment: 'Compressor CP-07', issue: 'Abnormal vibration', type: 'Breakdown', priority: 'High', status: 'EnRoute', technician: 'Technician 1', raised: 'Today 07:30', slaDue: 'Today 11:30' },
  { id: 'TKT-0409', customer: 'Sample Customer C', site: 'Head office', equipment: 'AC Unit AC-11', issue: 'Quarterly service', type: 'Preventive', priority: 'Normal', status: 'Assigned', technician: 'Technician 2', raised: 'Yesterday', slaDue: 'Tomorrow' },
  { id: 'TKT-0405', customer: 'Sample Customer A', site: 'Plant 2', equipment: 'Pump PM-04', issue: 'Seal leakage', type: 'Breakdown', priority: 'High', status: 'WaitingSpares', technician: 'Technician 3', raised: '2 days ago', slaDue: 'Yesterday', slaBreached: true },
  { id: 'TKT-0402', customer: 'Sample Customer D', site: 'Branch 3', equipment: 'Chiller CH-09', issue: 'Installation commissioning', type: 'Installation', priority: 'Normal', status: 'InProgress', technician: 'Technician 1', raised: '2 days ago', slaDue: 'Tomorrow' },
  { id: 'TKT-0398', customer: 'Sample Customer E', site: 'Cold store', equipment: 'Condenser CD-03', issue: 'Fan noise', type: 'Complaint', priority: 'Normal', status: 'PendingOtp', technician: 'Technician 2', raised: '3 days ago', slaDue: 'Today 17:00' },
  { id: 'TKT-0391', customer: 'Sample Customer B', site: 'Warehouse', equipment: 'AC Unit AC-02', issue: 'Filter replacement', type: 'Preventive', priority: 'Normal', status: 'Closed', technician: 'Technician 3', raised: '5 days ago', slaDue: '—' }
];

export const SAMPLE_TECHNICIANS = [
  { name: 'Technician 1', skills: 'Chillers, Compressors', jobs: 2, state: 'On a job' },
  { name: 'Technician 2', skills: 'AC, Condensers', jobs: 1, state: 'Available' },
  { name: 'Technician 3', skills: 'Pumps, Electrical', jobs: 1, state: 'Waiting for parts' },
  { name: 'Technician 4', skills: 'Installation', jobs: 0, state: 'Available' }
];

export const SAMPLE_ATTENTION = {
  delayedTechnicians: 1, expiringAmc: 5, pendingQuotations: 2, complaints: 2, repeatFailures: 1
};

export function ticketCounts(rows: SampleTicket[]) {
  return {
    open: rows.filter(t => t.status !== 'Closed').length,
    slaBreached: rows.filter(t => t.slaBreached).length,
    unassigned: rows.filter(t => !t.technician).length,
    pendingOtp: rows.filter(t => t.status === 'PendingOtp').length,
    pendingSpares: rows.filter(t => t.status === 'WaitingSpares').length,
    criticalBreakdowns: rows.filter(t => t.type === 'Breakdown' && t.priority === 'Critical').length
  };
}

export interface VisitAsset {
  serial: string; model: string; address: string; result: 'Serviced' | 'Follow-up' | 'Pending'; note: string;
}

export interface SampleVisit { assets?: VisitAsset[]; site?: string; id: string; date: Date; time: string; customer: string; equipment: string; kind: 'Preventive' | 'Repair' | 'Installation'; technician: string; status: ServiceStatusKey }

/** Illustrative visits placed around "today", so the calendar always has something to lay out. Not real data. */
export function sampleVisits(today: Date): SampleVisit[] {
  const day = (offset: number) => new Date(today.getFullYear(), today.getMonth(), today.getDate() + offset);
  const rows: [number, string, string, string, SampleVisit['kind'], string, ServiceStatusKey][] = [
    [-9, '09:00', 'Sample Customer A', 'Chiller CH-02', 'Preventive', 'Technician 1', 'Completed'],
    [-6, '11:00', 'Sample Customer B', 'AC Unit AC-02', 'Preventive', 'Technician 3', 'Completed'],
    [-3, '10:00', 'Sample Customer C', 'AC Unit AC-11', 'Preventive', 'Technician 2', 'PmOverdue'],
    [-2, '14:00', 'Sample Customer D', 'Compressor CP-01', 'Preventive', 'Technician 2', 'PmOverdue'],
    [-1, '09:30', 'Sample Customer A', 'Pump PM-04', 'Repair', 'Technician 3', 'PmOverdue'],
    [0, '09:00', 'Sample Customer B', 'Compressor CP-07', 'Repair', 'Technician 1', 'InProgress'],
    [0, '11:30', 'Sample Customer E', 'Condenser CD-03', 'Preventive', 'Technician 2', 'Assigned'],
    [0, '15:00', 'Sample Customer D', 'Chiller CH-09', 'Installation', 'Technician 4', 'Assigned'],
    [1, '10:00', 'Sample Customer C', 'AC Unit AC-11', 'Preventive', 'Technician 2', 'Assigned'],
    [1, '13:00', 'Sample Customer A', 'Chiller CH-02', 'Repair', 'Technician 1', 'Assigned'],
    [2, '09:00', 'Sample Customer B', 'AC Unit AC-02', 'Preventive', 'Technician 3', 'Assigned'],
    [3, '10:30', 'Sample Customer E', 'Condenser CD-05', 'Preventive', 'Technician 4', 'Assigned'],
    [3, '14:30', 'Sample Customer D', 'Pump PM-08', 'Preventive', 'Technician 1', 'Assigned'],
    [3, '16:00', 'Sample Customer A', 'Chiller CH-04', 'Preventive', 'Technician 2', 'Assigned'],
    [3, '16:30', 'Sample Customer C', 'AC Unit AC-12', 'Preventive', 'Technician 3', 'Assigned'],
    [6, '09:00', 'Sample Customer B', 'Compressor CP-02', 'Preventive', 'Technician 1', 'Assigned'],
    [9, '11:00', 'Sample Customer E', 'Chiller CH-11', 'Installation', 'Technician 4', 'Assigned'],
    [12, '10:00', 'Sample Customer A', 'Pump PM-04', 'Preventive', 'Technician 3', 'Assigned'],
    [16, '09:30', 'Sample Customer D', 'Condenser CD-03', 'Preventive', 'Technician 2', 'Assigned']
  ];
  const visits: SampleVisit[] = rows.map(([o, time, customer, equipment, kind, technician, status], i) => ({ id: `VIS-${String(i + 1).padStart(3, '0')}`, date: day(o), time, customer, equipment, kind, technician, status }));
  // One visit per date and site, with a separate outcome for each purifier.
  visits.push({
    id: 'SR-NER-0004', date: day(0), time: '13:00', customer: 'Sample Customer F',
    site: 'Nerul · Block A', equipment: 'Water purifiers', kind: 'Preventive',
    technician: 'Technician 3', status: 'InProgress',
    assets: [
      { serial: 'RO-001', model: 'Live Pure AG', address: 'Flat 305', result: 'Serviced', note: 'Filter changed' },
      { serial: 'RO-102', model: 'ZERO B', address: 'Flat 306', result: 'Follow-up', note: 'Leaking valve · replacement required' },
      { serial: 'RO-103', model: 'Elite RO', address: 'Flat 305', result: 'Pending', note: 'Inspection pending' }
    ]
  });
  return visits.sort((a, b) => a.date.getTime() - b.date.getTime() || a.time.localeCompare(b.time));
}

export function dayKey(date: Date) {
  return [date.getFullYear(), String(date.getMonth() + 1).padStart(2, '0'), String(date.getDate()).padStart(2, '0')].join('-');
}

