export type FieldType = 'text' | 'textarea' | 'number' | 'date' | 'time' | 'choice' | 'ref' | 'user';

export interface FieldConfig {
  key: string; label: string; type: FieldType; required?: boolean; max?: number;
  choices?: string[]; ref?: 'departments' | 'shifts' | 'workstations'; initial?: string; hint?: string;
}

export interface MasterConfig {
  entity: string; title: string; single: string; subtitle: string;
  statuses: string[]; canDelete: boolean; fields: FieldConfig[];
  /** Columns of the list: a record property and its heading. `sort` names the server column when it can be sorted. */
  columns: { key: string; label: string; sort?: string }[];
  filter?: { param: 'departmentId' | 'workstationId'; ref: 'departments' | 'workstations'; label: string };
}

const code: FieldConfig = { key: 'code', label: 'Code', type: 'text', required: true, max: 20, hint: 'Cannot be changed later' };
const name: FieldConfig = { key: 'name', label: 'Name', type: 'text', required: true, max: 100 };
const department: FieldConfig = { key: 'departmentId', label: 'Department', type: 'ref', ref: 'departments' };
const byDepartment = { param: 'departmentId', ref: 'departments', label: 'All departments' } as const;
const col = (key: string, label: string, sort?: string) => ({ key, label, sort });

export const MASTERS: Record<string, MasterConfig> = {
  operations: {
    entity: 'operations', title: 'Operation Master', single: 'operation', subtitle: 'Manufacturing operations used by routings.', statuses: ['Active', 'Inactive'], canDelete: true,
    fields: [code, name, { key: 'description', label: 'Description', type: 'textarea', max: 500 }, { key: 'operationType', label: 'Operation type', type: 'text', max: 50 },
      { key: 'defaultWorkstationId', label: 'Default workstation', type: 'ref', ref: 'workstations' }, department,
      { key: 'setupTime', label: 'Standard setup time', type: 'number' }, { key: 'runTime', label: 'Standard run time', type: 'number' },
      { key: 'timeUnit', label: 'Time unit', type: 'choice', choices: ['Minutes', 'Hours'], required: true, initial: 'Minutes' }, { key: 'sequenceNo', label: 'Sequence', type: 'number' }],
    columns: [col('code', 'Code', 'Code'), col('name', 'Name', 'Name'), col('operationType', 'Type', 'OperationType'), col('defaultWorkstationCode', 'Workstation'), col('departmentName', 'Department'),
      col('totalTime', 'Total time', 'TotalTime'), col('timeUnit', 'Unit')],
    filter: byDepartment
  },
  workstations: {
    entity: 'workstations', title: 'Workstation Master', single: 'workstation', subtitle: 'Machines and work places. Only Active workstations can be assigned to new work.',
    statuses: ['Active', 'Inactive', 'Maintenance', 'Blocked'], canDelete: true,
    fields: [code, name, { key: 'workstationType', label: 'Type', type: 'text', max: 50 }, department, { key: 'location', label: 'Location', type: 'text' },
      { key: 'machineCode', label: 'Machine code', type: 'text', max: 50 }, { key: 'machineName', label: 'Machine name', type: 'text' },
      { key: 'capacity', label: 'Capacity', type: 'number' }, { key: 'capacityUom', label: 'Capacity UOM', type: 'text', max: 20 }, { key: 'capacityPerHour', label: 'Capacity per hour', type: 'number' },
      { key: 'operatorCount', label: 'Number of operators', type: 'number' }, { key: 'shiftId', label: 'Shift', type: 'ref', ref: 'shifts' },
      { key: 'workingHours', label: 'Working hours per day', type: 'number', hint: 'Empty = hours of the shift' }, { key: 'setupMinutes', label: 'Setup time (minutes)', type: 'number' },
      { key: 'costRatePerHour', label: 'Machine cost rate per hour', type: 'number' },
      { key: 'labourRatePerHour', label: 'Labour rate per hour', type: 'number', hint: 'Empty = labour cost is not calculated' }, { key: 'overheadRatePerHour', label: 'Overhead rate per hour', type: 'number', hint: 'Electricity, consumables, rent per machine hour' },
      { key: 'workCenter', label: 'Work center', type: 'text', max: 50 }, { key: 'machineCategory', label: 'Machine category', type: 'text', max: 50 },
      { key: 'capabilities', label: 'Supported operations', type: 'text', max: 500, hint: 'Operation codes, comma separated. Empty = same type as the operation\'s machine' },
      { key: 'efficiencyPercent', label: 'Efficiency %', type: 'number', hint: '100 = standard time' },
      { key: 'minBatchQty', label: 'Minimum batch quantity', type: 'number' }, { key: 'maxBatchQty', label: 'Maximum batch quantity', type: 'number' },
      { key: 'shiftCount', label: 'Number of shifts', type: 'number' },
      { key: 'maintenanceStatus', label: 'Maintenance status', type: 'choice', choices: ['OK', 'Due', 'Under maintenance'], initial: 'OK' },
      { key: 'remarks', label: 'Remarks', type: 'textarea', max: 500 }],
    columns: [col('code', 'Code', 'Code'), col('name', 'Name', 'Name'), col('workstationType', 'Type', 'WorkstationType'), col('departmentName', 'Department'), col('machineName', 'Machine', 'MachineName'),
      col('capacityPerHour', 'Per hour', 'CapacityPerHour'), col('shiftCode', 'Shift'), col('maintenanceStatus', 'Maintenance', 'MaintenanceStatus')],
    filter: byDepartment
  },
  departments: {
    entity: 'departments', title: 'Department Master', single: 'department', subtitle: 'Production departments.', statuses: ['Active', 'Inactive'], canDelete: true,
    fields: [code, name, { key: 'description', label: 'Description', type: 'textarea', max: 500 }, { key: 'supervisor', label: 'Manager / supervisor', type: 'user' }],
    columns: [col('code', 'Code', 'Code'), col('name', 'Name', 'Name'), col('supervisor', 'Supervisor', 'Supervisor'), col('description', 'Description')]
  },
  shifts: {
    entity: 'shifts', title: 'Shift Master', single: 'shift', subtitle: 'An end time before the start time means the shift crosses midnight. Active shifts of one department cannot overlap.',
    statuses: ['Active', 'Inactive'], canDelete: true,
    fields: [code, name, { key: 'startTime', label: 'Start time', type: 'time', required: true }, { key: 'endTime', label: 'End time', type: 'time', required: true },
      { key: 'breakMinutes', label: 'Break (minutes)', type: 'number' }, department],
    columns: [col('code', 'Code', 'Code'), col('name', 'Name', 'Name'), col('startTime', 'Start', 'StartTime'), col('endTime', 'End', 'EndTime'), col('breakMinutes', 'Break min'),
      col('workingHours', 'Working hours', 'WorkingHours'), col('departmentName', 'Department')],
    filter: byDepartment
  },
  operators: {
    entity: 'operators', title: 'Operator Assignment', single: 'assignment', subtitle: 'Existing portal users assigned as operators or supervisors. Ended assignments stay as history.',
    statuses: ['Active', 'Inactive'], canDelete: false,
    fields: [{ key: 'userName', label: 'Portal user', type: 'user', required: true }, { key: 'assignmentRole', label: 'Role', type: 'choice', choices: ['Operator', 'Supervisor'], required: true, initial: 'Operator' },
      department, { key: 'workstationId', label: 'Workstation', type: 'ref', ref: 'workstations' }, { key: 'fromDate', label: 'From date', type: 'date', required: true },
      { key: 'toDate', label: 'To date', type: 'date' }, { key: 'remarks', label: 'Remarks', type: 'textarea', max: 500 }],
    columns: [col('userName', 'User', 'UserName'), col('assignmentRole', 'Role', 'AssignmentRole'), col('departmentName', 'Department'), col('workstationCode', 'Workstation'),
      col('fromDate', 'From', 'FromDate'), col('toDate', 'To', 'ToDate')],
    filter: { param: 'workstationId', ref: 'workstations', label: 'All workstations' }
  },
  calendar: {
    entity: 'calendar', title: 'Holidays, shutdowns and maintenance', single: 'calendar entry', subtitle: 'Holidays and extra working days apply to the whole plant.', statuses: ['Active', 'Inactive'], canDelete: true,
    fields: [name, { key: 'exceptionType', label: 'Type', type: 'choice', choices: ['Holiday', 'Shutdown', 'Maintenance', 'ExtraWorkingDay'], required: true, initial: 'Holiday' },
      { key: 'dateFrom', label: 'From date', type: 'date', required: true }, { key: 'dateTo', label: 'To date', type: 'date', required: true },
      { key: 'workstationId', label: 'Workstation', type: 'ref', ref: 'workstations', hint: 'Needed for maintenance' }, { key: 'remarks', label: 'Remarks', type: 'textarea', max: 500 }],
    columns: [col('name', 'Name', 'Name'), col('exceptionType', 'Type', 'ExceptionType'), col('dateFrom', 'From', 'DateFrom'), col('dateTo', 'To', 'DateTo'), col('workstationCode', 'Workstation')],
    filter: { param: 'workstationId', ref: 'workstations', label: 'All workstations' }
  }
};
