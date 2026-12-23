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
  },
  'batch-safety-instructions': {
    entity: 'batch-safety-instructions', title: 'Batch Safety Instructions', single: 'safety instruction', subtitle: 'The safety checklist a Batch Sheet loads, in sequence. A sheet keeps the text it was made with: changing one here does not change sheets already made. Leave the product empty to apply to every product.',
    statuses: ['Active', 'Inactive'], canDelete: true,
    fields: [code, { key: 'description', label: 'Instruction', type: 'textarea', required: true, max: 500 }, { key: 'sequenceNo', label: 'Sequence', type: 'number' }, { key: 'revisionNo', label: 'Revision', type: 'number' },
      { key: 'applicableItemCode', label: 'Applies to product (item code)', type: 'text', max: 50, hint: 'Empty = all products' }, { key: 'applicableItemGroup', label: 'Applies to product group (SAP item group code or name)', type: 'text', max: 50 }],
    columns: [col('sequenceNo', 'Seq', 'SequenceNo'), col('code', 'Code', 'Code'), col('description', 'Instruction', 'Description'), col('revisionNo', 'Rev', 'RevisionNo'), col('applicableItemCode', 'Product', 'ApplicableItemCode'), col('applicableItemGroup', 'Group', 'ApplicableItemGroup')]
  },
  'batch-parameters': {
    entity: 'batch-parameters', title: 'Batch Parameters', single: 'batch parameter', subtitle: 'The batch summary lines a Batch Sheet loads (for example addition temperature, addition time, GC conversion). The operator records the actual value.',
    statuses: ['Active', 'Inactive'], canDelete: true,
    fields: [code, name, { key: 'uom', label: 'Unit', type: 'text', max: 20 }, { key: 'normValue', label: 'Standard / norm value', type: 'number' }, { key: 'minValue', label: 'Minimum value', type: 'number' }, { key: 'maxValue', label: 'Maximum value', type: 'number' },
      { key: 'sequenceNo', label: 'Sequence', type: 'number' }, { key: 'applicableItemCode', label: 'Applies to product (item code)', type: 'text', max: 50, hint: 'Empty = all products' }, { key: 'applicableItemGroup', label: 'Applies to product group', type: 'text', max: 50 }],
    columns: [col('sequenceNo', 'Seq', 'SequenceNo'), col('code', 'Code', 'Code'), col('name', 'Parameter', 'Name'), col('uom', 'Unit', 'Uom'), col('normValue', 'Norm', 'NormValue'), col('minValue', 'Min', 'MinValue'), col('maxValue', 'Max', 'MaxValue'), col('applicableItemCode', 'Product', 'ApplicableItemCode')]
  },
  'batch-process-steps': {
    entity: 'batch-process-steps', title: 'Batch Process Instructions', single: 'process step', subtitle: 'The process steps a Batch Sheet loads, in sequence. "Per unit" scales the standard quantity by the batch quantity; "Per batch" uses it as written.',
    statuses: ['Active', 'Inactive'], canDelete: true,
    fields: [code, { key: 'description', label: 'Process step', type: 'textarea', required: true, max: 500 }, { key: 'sequenceNo', label: 'Sequence', type: 'number' }, { key: 'stdQty', label: 'Standard quantity / norm', type: 'number' }, { key: 'uom', label: 'Unit', type: 'text', max: 20 },
      { key: 'qtyBasis', label: 'Quantity basis', type: 'choice', choices: ['PerBatch', 'PerUnit'] }, { key: 'stdTemperature', label: 'Standard temperature', type: 'number' }, { key: 'stdDurationMinutes', label: 'Standard duration (minutes)', type: 'number' },
      { key: 'applicableItemCode', label: 'Applies to product (item code)', type: 'text', max: 50, hint: 'Empty = all products' }, { key: 'applicableItemGroup', label: 'Applies to product group', type: 'text', max: 50 }],
    columns: [col('sequenceNo', 'Seq', 'SequenceNo'), col('code', 'Code', 'Code'), col('description', 'Process step', 'Description'), col('stdQty', 'Std qty', 'StdQty'), col('uom', 'Unit', 'Uom'), col('qtyBasis', 'Basis', 'QtyBasis'), col('stdTemperature', 'Temp', 'StdTemperature'), col('applicableItemCode', 'Product', 'ApplicableItemCode')]
  },
  'batch-material-categories': {
    entity: 'batch-material-categories', title: 'Batch Material Categories', single: 'category', subtitle: 'The material balance lines of a Batch Sheet. The kind decides how a line counts: Input, or Output / Residue / Vapour loss / Other loss against the input.',
    statuses: ['Active', 'Inactive'], canDelete: true,
    fields: [code, name, { key: 'kind', label: 'Kind', type: 'choice', choices: ['Input', 'Output', 'Residue', 'VapourLoss', 'OtherLoss'], required: true, initial: 'Output' }, { key: 'sequenceNo', label: 'Sequence', type: 'number' }],
    columns: [col('sequenceNo', 'Seq', 'SequenceNo'), col('code', 'Code', 'Code'), col('name', 'Category', 'Name'), col('kind', 'Kind', 'Kind')]
  },
  'distillation-categories': {
    entity: 'distillation-categories', title: 'Distillation Output Categories', single: 'category', subtitle: 'The material balance lines of a Distillation Sheet (input, fractions, pure product, residue, losses). The kind decides how a line counts.',
    statuses: ['Active', 'Inactive'], canDelete: true,
    fields: [code, name, { key: 'kind', label: 'Kind', type: 'choice', choices: ['Input', 'Output', 'Residue', 'VapourLoss', 'OtherLoss'], required: true, initial: 'Output' }, { key: 'sequenceNo', label: 'Sequence', type: 'number' }],
    columns: [col('sequenceNo', 'Seq', 'SequenceNo'), col('code', 'Code', 'Code'), col('name', 'Category', 'Name'), col('kind', 'Kind', 'Kind')]
  },
  'distillation-vessels': {
    entity: 'distillation-vessels', title: 'Distillation Vessels', single: 'vessel', subtitle: 'The vessels a Distillation Sheet can use.',
    statuses: ['Active', 'Inactive'], canDelete: true,
    fields: [code, name, { key: 'capacity', label: 'Capacity', type: 'number' }, { key: 'capacityUom', label: 'Capacity unit', type: 'text', max: 20 }, { key: 'location', label: 'Location', type: 'text', max: 100 }],
    columns: [col('code', 'Code', 'Code'), col('name', 'Vessel', 'Name'), col('capacity', 'Capacity', 'Capacity'), col('capacityUom', 'Unit', 'CapacityUom'), col('location', 'Location', 'Location')]
  }
};
