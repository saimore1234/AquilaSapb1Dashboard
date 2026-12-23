import { useAuth } from '../../../context/AuthContext';
import { resolveRoute } from '../../../permissions/registry';
import { Section } from '../kit/document';
import { Field, Note, qty } from '../shared';
import type { WorkOrder } from '../execution/api';
import { useUsers } from '../execution/parts';
import type { BatchMaterialLine, BatchParameterLine, BatchProcessLine, BatchSheet as Sheet, SafetyLine } from './api';
import { BalanceTable, dt, dtSys, fmtQty, Grid, PrintBalance, PrintHeader, PrintSignatures, PrintTable, SheetWorkspace } from './parts';

const stamp = (v: string | null) => (v ? v.slice(0, 16) : '');
const STATES: { value: SafetyLine['state']; label: string }[] = [{ value: 'Pending', label: 'Pending' }, { value: 'Checked', label: 'Checked' }, { value: 'NotApplicable', label: 'Not applicable' }];
const prop = (m: BatchMaterialLine, batch: number) => (m.perUnit !== null ? Math.round(m.perUnit * batch * 1e6) / 1e6 : m.bomQty);
const stepQty = (s: BatchProcessLine, batch: number) => (s.stdQty === null ? s.proportionalQty : s.qtyBasis === 'PerUnit' ? Math.round(s.stdQty * batch * 1e6) / 1e6 : s.stdQty);
const outOfRange = (p: BatchParameterLine) => {
  const v = Number(p.actualValue);
  return p.actualValue !== null && p.actualValue.trim() !== '' && Number.isFinite(v) && ((p.minValue !== null && v < p.minValue) || (p.maxValue !== null && v > p.maxValue));
};
const norm = (p: BatchParameterLine) => [p.normValue !== null ? fmtQty(p.normValue) : '', p.minValue !== null || p.maxValue !== null ? `(${fmtQty(p.minValue) || '…'} – ${fmtQty(p.maxValue) || '…'})` : ''].filter(Boolean).join(' ');

function Form({ draft, set, readOnly, mayAddInstructions }: { draft: Sheet; set: (p: Partial<Sheet>) => void; readOnly: boolean; mayAddInstructions: boolean }) {
  const users = useUsers();
  const text = (label: string, key: keyof Sheet, max = 100) => (
    <Field label={label}><input className="ctl w-full" aria-label={label} disabled={readOnly} maxLength={max} value={(draft[key] as string | null) ?? ''} onChange={(e) => set({ [key]: e.target.value || null } as Partial<Sheet>)} /></Field>
  );
  const person = (label: string, key: keyof Sheet) => (
    <Field label={label}><input className="ctl w-full" list="sheet-people" aria-label={label} disabled={readOnly} maxLength={100} value={(draft[key] as string | null) ?? ''} onChange={(e) => set({ [key]: e.target.value || null } as Partial<Sheet>)} /></Field>
  );
  const setSafety = (i: number, patch: Partial<SafetyLine>) => set({ safety: draft.safety.map((s, n) => (n === i ? { ...s, ...patch } : s)) });
  const pending = draft.safety.filter((s) => s.state === 'Pending').length;
  return (
    <div className="space-y-4">
      <datalist id="sheet-people">{(users.data ?? []).map((u) => <option key={u.code} value={u.name ?? u.code} />)}</datalist>

      <Section title="Batch details" subtitle="Production quantity starts from the work order quantity; the proportional quantities below follow it.">
        <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <Field label="Batch sheet number"><output className="ctl w-full flex items-center bg-surface-tertiary" aria-label="Batch sheet number">{draft.batchSheetNumber}</output></Field>
          <Field label="Revision number"><output className="ctl w-full flex items-center bg-surface-tertiary" aria-label="Revision number">{draft.revisionNo}</output></Field>
          {text('Batch number', 'batchNo', 50)}
          <Field label="Batch date"><input className="ctl w-full" type="date" aria-label="Batch date" disabled={readOnly} value={draft.batchDate?.slice(0, 10) ?? ''} onChange={(e) => set({ batchDate: e.target.value || null })} /></Field>
          {text('Reactor number', 'reactorNo', 50)}
          {text('SAP document reference', 'sapReference', 50)}
          {text('Form revision no.', 'formRevisionNo', 20)}
          <Field label="Form revision date"><input className="ctl w-full" type="date" aria-label="Form revision date" disabled={readOnly} value={draft.formRevisionDate?.slice(0, 10) ?? ''} onChange={(e) => set({ formRevisionDate: e.target.value || null })} /></Field>
          <Field label="Production quantity"><input className="ctl w-full text-right" type="number" min={0} step="any" aria-label="Production quantity" disabled={readOnly} value={draft.batchQty} onChange={(e) => set({ batchQty: Number(e.target.value) })} /></Field>
          {person('Prepared by', 'preparedBy')}
          {person('Checked by', 'checkedBy')}
          <Field label="Approved by"><output className="ctl w-full flex items-center bg-surface-tertiary" aria-label="Approved by">{draft.approvedBy ?? '—'}</output></Field>
        </div>
      </Section>

      <Section title="Safety instructions" subtitle={`Loaded in sequence from the Batch Safety Instructions master. ${pending > 0 ? `${pending} still to be checked.` : 'All checked or marked not applicable.'}`}>
        <div className="overflow-x-auto" data-grid="Safety instructions">
          <table className="sheet min-w-full">
            <thead><tr><th className="w-10">#</th><th style={{ minWidth: '18rem' }}>Instruction</th><th style={{ minWidth: '9rem' }}>Status</th><th style={{ minWidth: '12rem' }}>Remarks</th><th>Checked by</th><th>Check date and time</th>{!readOnly && mayAddInstructions && <th />}</tr></thead>
            <tbody>
              {draft.safety.length === 0 && <tr><td colSpan={7} className="px-3 py-3 text-sm text-ink-tertiary">No safety instructions apply to this product. An administrator adds them under Batch Safety Instructions.</td></tr>}
              {draft.safety.map((s, i) => (
                <tr key={i} className="border-b border-border align-top">
                  <td className="px-2 py-1 tabular-nums text-ink-tertiary">{i + 1}</td>
                  <td className="px-1 py-1">
                    {s.instructionCode === null && !readOnly
                      ? <textarea className="ctl w-full !h-16 py-2" aria-label={`Safety instruction ${i + 1} text`} maxLength={500} value={s.description} onChange={(e) => setSafety(i, { description: e.target.value })} />
                      : <span className="text-sm">{s.instructionCode && <span className="text-ink-tertiary">{s.instructionCode} · </span>}{s.description}</span>}
                  </td>
                  <td className="px-1 py-1">
                    <select className="ctl w-full" aria-label={`Safety instruction ${i + 1} status`} disabled={readOnly} value={s.state} onChange={(e) => setSafety(i, { state: e.target.value as SafetyLine['state'] })}>
                      {STATES.map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}
                    </select>
                  </td>
                  <td className="px-1 py-1"><input className="ctl w-full" aria-label={`Safety instruction ${i + 1} remarks`} disabled={readOnly} maxLength={500} value={s.remarks ?? ''} onChange={(e) => setSafety(i, { remarks: e.target.value || null })} /></td>
                  <td className="px-2 py-1 text-sm">{s.checkedBy ?? ''}</td>
                  <td className="px-2 py-1 text-sm tabular-nums">{dtSys(s.checkedAt)}</td>
                  {!readOnly && mayAddInstructions && <td className="px-1 py-1">{s.instructionCode === null && <button type="button" className="btn-secondary !px-2 !py-1 text-xs" onClick={() => set({ safety: draft.safety.filter((_, n) => n !== i) })}>Remove</button>}</td>}
                </tr>
              ))}
            </tbody>
          </table>
          {!readOnly && mayAddInstructions && <button type="button" className="btn-secondary mt-2" onClick={() => set({ safety: [...draft.safety, { rowNo: 0, instructionCode: null, description: '', sequenceNo: null, revisionNo: null, state: 'Pending', remarks: null, checkedBy: null, checkedAt: null }] })}>Add instruction</button>}
          {!readOnly && !mayAddInstructions && <p className="mt-2 text-xs text-ink-tertiary">Adding an instruction needs the Create right on Batch Safety Instructions. Ask an administrator to add it to the master.</p>}
          {!readOnly && mayAddInstructions && <p className="mt-1 text-xs text-ink-tertiary">An instruction added here belongs to this sheet only. To make it standard, add it to the Batch Safety Instructions master.</p>}
        </div>
      </Section>

      <Section title="Raw material details" subtitle="From the work order BOM, scaled to the production quantity. Enter the actual consumption; the difference is calculated. This does not post any stock movement.">
        <Grid<BatchMaterialLine> label="Raw materials" rows={draft.materials} onChange={(materials) => set({ materials })} readOnly={readOnly}
          blank={() => ({ rowNo: 0, itemCode: null, itemName: '', uom: null, perUnit: null, bomQty: null, toleranceQty: null, actualQty: null, difference: null, outOfTolerance: false, remarks: null })}
          cols={[
            { key: 'itemCode', label: 'Raw material code', w: '9rem', max: 50, off: (r) => r.perUnit !== null }, { key: 'itemName', label: 'Raw material name', w: '14rem', max: 200, off: (r) => r.perUnit !== null },
            { key: 'uom', label: 'UOM', w: '5rem', max: 20, off: (r) => r.perUnit !== null },
            { key: 'bomQty', label: 'BOM / proportional qty', type: 'number', align: 'right', w: '8rem', derive: (r) => prop(r, draft.batchQty) ?? undefined },
            { key: 'toleranceQty', label: '± Tolerance', type: 'number', align: 'right', w: '6rem' },
            { key: 'actualQty', label: 'Actual qty', type: 'number', align: 'right', w: '8rem' },
            { key: 'difference', label: 'Difference', type: 'calc', align: 'right', w: '7rem', calc: (r) => {
              const p = prop(r, draft.batchQty);
              if (r.actualQty === null || p === null) return <span className="text-ink-tertiary">—</span>;
              const d = Math.round((r.actualQty - p) * 1e6) / 1e6;
              const beyond = r.toleranceQty !== null && Math.abs(d) > r.toleranceQty;
              return <span className={beyond ? 'font-semibold text-danger' : d === 0 ? '' : 'font-semibold text-warning'} data-variance={d} data-out-of-tolerance={beyond || undefined}>{d > 0 ? '+' : ''}{qty.format(d)}{beyond ? ' (beyond tolerance)' : ''}</span>;
            } },
            { key: 'remarks', label: 'Remarks', w: '10rem' }
          ]} />
      </Section>

      <Section title="Batch summary / parameters" subtitle="Loaded from the Batch Parameters master. Enter the actual value; a number outside the minimum or maximum is flagged.">
        <Grid<BatchParameterLine> label="Parameters" rows={draft.parameters} onChange={(parameters) => set({ parameters })} readOnly={readOnly}
          blank={() => ({ rowNo: 0, parameterCode: null, parameterName: '', uom: null, normValue: null, minValue: null, maxValue: null, actualValue: null, outOfRange: false, remarks: null, recordedBy: null })}
          cols={[
            { key: 'parameterName', label: 'Parameter', w: '12rem', max: 100, off: (r) => r.parameterCode !== null }, { key: 'normValue', label: 'Proportional norm / standard', type: 'calc', w: '9rem', calc: (r) => <span className="text-sm">{norm(r) || '—'}</span> },
            { key: 'actualValue', label: 'Actual value', w: '8rem', max: 100 }, { key: 'uom', label: 'UOM', w: '5rem', max: 20, off: (r) => r.parameterCode !== null },
            { key: 'outOfRange', label: 'Check', type: 'calc', w: '7rem', calc: (r) => (outOfRange(r) ? <span className="font-semibold text-danger" data-out-of-range>Out of range</span> : <span className="text-ink-tertiary">{r.actualValue ? 'OK' : ''}</span>) },
            { key: 'remarks', label: 'Remarks', w: '10rem' }, { key: 'recordedBy', label: 'Recorded by', w: '8rem', list: 'sheet-people' }
          ]} />
      </Section>

      <Section title="Process monitoring" subtitle="Steps load in sequence from the Batch Process Instructions master. Proportional quantity follows the production quantity where the step is set per unit.">
        <Grid<BatchProcessLine> label="Process steps" rows={draft.process} onChange={(process) => set({ process })} readOnly={readOnly}
          blank={() => ({ rowNo: 0, stepCode: null, description: '', stdQty: null, qtyBasis: null, proportionalQty: null, actualQty: null, uom: null, startAt: null, endAt: null, initialTemp: null, finalTemp: null, operatorName: null, checkedBy: null, remarks: null })}
          cols={[
            { key: 'description', label: 'Process description', w: '16rem', max: 500, off: (r) => r.stepCode !== null },
            { key: 'proportionalQty', label: 'Proportional qty', type: 'number', align: 'right', w: '7rem', derive: (r) => stepQty(r, draft.batchQty) ?? undefined },
            { key: 'actualQty', label: 'Actual qty', type: 'number', align: 'right', w: '7rem' }, { key: 'uom', label: 'UOM', w: '5rem', max: 20 },
            { key: 'startAt', label: 'Start time', type: 'datetime-local', w: '11rem' }, { key: 'endAt', label: 'End time', type: 'datetime-local', w: '11rem' },
            { key: 'initialTemp', label: 'Initial temp', type: 'number', align: 'right', w: '6rem' }, { key: 'finalTemp', label: 'Final temp', type: 'number', align: 'right', w: '6rem' },
            { key: 'operatorName', label: 'Operator', w: '8rem', list: 'sheet-people' }, { key: 'checkedBy', label: 'Checked by', w: '8rem', list: 'sheet-people' }, { key: 'remarks', label: 'Remarks', w: '10rem' }
          ]} />
      </Section>

      <Section title="Batch material balance" subtitle="Categories come from the Batch Material Categories master.">
        <BalanceTable lines={draft.balance} onChange={(balance) => set({ balance })} readOnly={readOnly} uom={draft.uom} result={draft.balanceResult} />
        <div className="mt-3"><Field label="Remarks"><textarea className="ctl w-full !h-20 py-2" aria-label="Remarks" disabled={readOnly} maxLength={2000} value={draft.remarks ?? ''} onChange={(e) => set({ remarks: e.target.value || null })} /></Field></div>
      </Section>
      {draft.status === 'Draft' && <Note>Save draft keeps what you have typed. Submit needs the batch number, the batch date and every safety instruction checked or marked not applicable. Nothing on this sheet posts to SAP or changes stock.</Note>}
    </div>
  );
}

function Print({ sheet, order, company }: { sheet: Sheet; order: WorkOrder; company: string }) {
  const q = sheet.batchQty;
  return (
    <>
      <PrintHeader company={company} title="BATCH SHEET" number={sheet.batchSheetNumber} order={order} sheetStatus={sheet.status} revision={sheet.revisionNo} />
      <table className="kv" style={{ marginTop: 4 }}>
        <tbody>
          <tr><th>Batch number</th><td>{sheet.batchNo ?? ''}</td><th>Batch date</th><td>{sheet.batchDate?.slice(0, 10).split('-').reverse().join('-') ?? ''}</td><th>Reactor</th><td>{sheet.reactorNo ?? ''}</td></tr>
          <tr><th>SAP document</th><td>{sheet.sapReference ?? ''}</td><th>Form revision no.</th><td>{sheet.formRevisionNo ?? ''}</td><th>Form revision date</th><td>{sheet.formRevisionDate?.slice(0, 10).split('-').reverse().join('-') ?? ''}</td></tr>
          <tr><th>Production quantity</th><td>{fmtQty(q)} {sheet.uom ?? ''}</td><th>Prepared by</th><td>{sheet.preparedBy ?? ''}</td><th>Approved by</th><td>{sheet.approvedBy ?? ''}</td></tr>
        </tbody>
      </table>
      <h2>Safety instructions</h2>
      <PrintTable head={['Sr.', 'Instruction', 'Status', 'Remarks', 'Checked by', 'Date and time']}
        rows={sheet.safety.map((s, i) => [i + 1, s.description, STATES.find((o) => o.value === s.state)?.label ?? s.state, s.remarks ?? '', s.checkedBy ?? '', dtSys(s.checkedAt)])} />
      <h2>Raw material details</h2>
      <PrintTable head={['Sr.', 'Code', 'Raw material', 'UOM', 'BOM / proportional', '± Tol.', 'Actual', 'Difference', 'Remarks']} num={[4, 5, 6, 7]}
        rows={sheet.materials.map((m, i) => {
          const p = prop(m, q);
          const d = m.actualQty === null || p === null ? null : Math.round((m.actualQty - p) * 1e6) / 1e6;
          return [i + 1, m.itemCode ?? '', m.itemName, m.uom ?? '', fmtQty(p), fmtQty(m.toleranceQty), fmtQty(m.actualQty), d === null ? '' : `${fmtQty(d)}${m.toleranceQty !== null && Math.abs(d) > m.toleranceQty ? ' (beyond tolerance)' : ''}`, m.remarks ?? ''];
        })} />
      <h2>Batch summary / parameters</h2>
      <PrintTable head={['Parameter', 'Proportional norm / standard', 'Actual', 'UOM', 'Remarks', 'Recorded by']}
        rows={sheet.parameters.map((p) => [p.parameterName, norm(p), `${p.actualValue ?? ''}${outOfRange(p) ? '  (OUT OF RANGE)' : ''}`, p.uom ?? '', p.remarks ?? '', p.recordedBy ?? ''])} />
      <h2>Process monitoring</h2>
      <PrintTable head={['Step', 'Process description', 'Proportional qty', 'Actual qty', 'Start', 'End', 'Initial temp', 'Final temp', 'Operator', 'Checked by', 'Remarks']} num={[2, 3, 6, 7]}
        rows={sheet.process.map((s, i) => [i + 1, s.description, fmtQty(stepQty(s, q)), fmtQty(s.actualQty), dt(s.startAt), dt(s.endAt), fmtQty(s.initialTemp), fmtQty(s.finalTemp), s.operatorName ?? '', s.checkedBy ?? '', s.remarks ?? ''])} />
      <h2>Material balance</h2>
      <PrintBalance lines={sheet.balance} result={sheet.balanceResult} />
      {sheet.remarks && <p><b>Remarks:</b> {sheet.remarks}</p>}
      <PrintSignatures prepared={sheet.preparedBy} checked={sheet.checkedBy} approved={sheet.approvedBy} approvedAt={sheet.approvedAt} submittedBy={sheet.submittedBy} submittedAt={sheet.submittedAt} />
    </>
  );
}

export default function BatchSheetTab({ order }: { order: WorkOrder }) {
  const { user, hasPermission } = useAuth();
  // typing an instruction onto a sheet needs the same right as adding one to the master (the server checks it too)
  const route = resolveRoute('/ppc/batch-safety-instructions');
  const mayAddInstructions = !!route && hasPermission(route.module.key, route.page?.key, 'Create');
  return (
    <SheetWorkspace<Sheet> order={order} kind="batch-sheets" title="Batch sheet" numberOf={(s) => s.batchSheetNumber} mayAddInstructions={mayAddInstructions}
      toBody={(d) => d}
      form={(draft, set, readOnly, ctx) => <Form draft={draft} set={set} readOnly={readOnly} mayAddInstructions={ctx.mayAddInstructions} />}
      print={(sheet, o) => <Print sheet={sheet} order={o} company={user?.companyName ?? ''} />} />
  );
}
