import { useAuth } from '../../../context/AuthContext';
import { Section } from '../kit/document';
import { Field, Note, qty, useLoad } from '../shared';
import { masters } from '../masters/api';
import type { WorkOrder } from '../execution/api';
import { useUsers } from '../execution/parts';
import type { DistillationFraction, DistillationReading, DistillationSheet as Sheet } from './api';
import { BalanceTable, dt, dtSys, fmtQty, Grid, minutesText, PrintBalance, PrintHeader, PrintSignatures, PrintTable, SheetWorkspace } from './parts';

const stamp = (v: string | null) => (v ? v.slice(0, 16) : '');
const minutesBetween = (a: string | null, b: string | null) => {
  if (!a || !b) return null;
  const m = (new Date(b).getTime() - new Date(a).getTime()) / 60000;
  return m >= 0 ? m : null;
};

function Form({ draft, set, readOnly }: { draft: Sheet; set: (p: Partial<Sheet>) => void; readOnly: boolean }) {
  const users = useUsers();
  const vessels = useLoad(() => masters.list('distillation-vessels', { status: 'Active', pageSize: 500 }), 'distillation-vessels');
  const cycle = minutesBetween(draft.distillationStartedAt, draft.distillationCompletedAt);
  const time = (label: string, key: keyof Sheet) => (
    <Field label={label}><input className="ctl w-full" type="datetime-local" aria-label={label} disabled={readOnly} value={stamp(draft[key] as string | null)} onChange={(e) => set({ [key]: e.target.value || null } as Partial<Sheet>)} /></Field>
  );
  const text = (label: string, key: keyof Sheet, max = 100) => (
    <Field label={label}><input className="ctl w-full" aria-label={label} disabled={readOnly} maxLength={max} value={(draft[key] as string | null) ?? ''} onChange={(e) => set({ [key]: e.target.value || null } as Partial<Sheet>)} /></Field>
  );
  const person = (label: string, key: keyof Sheet) => (
    <Field label={label}><input className="ctl w-full" list="sheet-people" aria-label={label} disabled={readOnly} maxLength={100} value={(draft[key] as string | null) ?? ''} onChange={(e) => set({ [key]: e.target.value || null } as Partial<Sheet>)} /></Field>
  );
  const vesselList = vessels.data?.items ?? [];
  return (
    <div className="space-y-4">
      <datalist id="sheet-people">{(users.data ?? []).map((u) => <option key={u.code} value={u.name ?? u.code} />)}</datalist>

      <Section title="Distillation details" subtitle="Batch quantity starts from the work order quantity. If this work order is distilled in several batches, set this batch's own quantity.">
        <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
          {text('Charge material', 'chargeMaterial', 200)}
          {person('Charge by', 'chargeBy')}
          {text('Batch number', 'batchNo', 50)}
          <Field label="Batch quantity"><input className="ctl w-full text-right" type="number" min={0} step="any" aria-label="Batch quantity" disabled={readOnly} value={draft.batchQty} onChange={(e) => set({ batchQty: Number(e.target.value) })} /></Field>
          <Field label="Distillation date"><input className="ctl w-full" type="date" aria-label="Distillation date" disabled={readOnly} value={draft.distillationDate?.slice(0, 10) ?? ''} onChange={(e) => set({ distillationDate: e.target.value || null })} /></Field>
          <Field label="Distillation vessel number">
            <select className="ctl w-full" aria-label="Distillation vessel number" disabled={readOnly} value={draft.vesselCode ?? ''} onChange={(e) => set({ vesselCode: e.target.value || null })}>
              <option value="">—</option>
              {draft.vesselCode && !vesselList.some((v) => v.code === draft.vesselCode) && <option value={draft.vesselCode}>{draft.vesselCode}</option>}
              {vesselList.map((v) => <option key={v.id} value={String(v.code)}>{String(v.code)} — {String(v.name)}</option>)}
            </select>
          </Field>
          {person('Distilled by', 'distilledBy')}
          {text('Vacuum pump no.', 'vacuumPumpNo', 50)}
          {text('Boiler setting', 'boilerSetting', 50)}
          {time('Charge started', 'chargeStartedAt')}
          {time('Charge ended', 'chargeEndedAt')}
          {time('Heating given time', 'heatingGivenAt')}
          {time('Heating stopped time', 'heatingStoppedAt')}
          {time('Distillation started time', 'distillationStartedAt')}
          {time('Distillation completed time', 'distillationCompletedAt')}
          <Field label="Total time cycle"><output className="ctl w-full flex items-center bg-surface-tertiary" aria-label="Total time cycle" data-cycle>{minutesText(cycle)}</output></Field>
        </div>
        <div className="mt-3 grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <label className="flex items-center gap-2 text-sm"><input type="checkbox" disabled={readOnly} checked={draft.vacuumApplied} onChange={(e) => set({ vacuumApplied: e.target.checked })} /> Vacuum applied</label>
          {draft.vacuumApplied && text('Vacuum unit', 'vacuumUnit', 20)}
          {draft.vacuumApplied && time('Vacuum given time', 'vacuumGivenAt')}
          {draft.vacuumApplied && time('Vacuum started time', 'vacuumStartedAt')}
          {draft.vacuumApplied && time('Vacuum locked time', 'vacuumLockedAt')}
          {draft.vacuumApplied && time('Vacuum stopped time', 'vacuumStoppedAt')}
        </div>
        <div className="mt-3 grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <Field label="Vacuum drop checked">
            <select className="ctl w-full" aria-label="Vacuum drop checked" disabled={readOnly} value={draft.dropChecked ?? ''} onChange={(e) => set({ dropChecked: (e.target.value || null) as Sheet['dropChecked'] })}>
              <option value="">—</option><option value="OK">OK</option><option value="NotOK">Not OK</option>
            </select>
          </Field>
          {time('Residue unloading completed', 'residueUnloadedAt')}
        </div>
        <div className="mt-3"><Field label="Remarks"><textarea className="ctl w-full !h-20 py-2" aria-label="Remarks" disabled={readOnly} maxLength={2000} value={draft.remarks ?? ''} onChange={(e) => set({ remarks: e.target.value || null })} /></Field></div>
      </Section>

      <Section title="Distillation readings" subtitle="One row for each reading during the distillation.">
        <Grid<DistillationReading> label="Readings" rows={draft.readings} onChange={(readings) => set({ readings })} readOnly={readOnly}
          blank={() => ({ rowNo: 0, fractionNo: null, readingDate: draft.distillationDate?.slice(0, 10) ?? null, readingTime: null, topTemp: null, bottomTemp: null, vacuumReading: null, netWeight: null, remarks: null, recordedBy: null })}
          cols={[
            { key: 'fractionNo', label: 'Fraction no.', w: '6rem', max: 20 }, { key: 'readingDate', label: 'Date', type: 'date', w: '9rem' }, { key: 'readingTime', label: 'Time', type: 'time', w: '7rem' },
            { key: 'topTemp', label: 'Top temp', type: 'number', align: 'right', w: '6rem' }, { key: 'bottomTemp', label: 'Bottom temp', type: 'number', align: 'right', w: '6rem' },
            { key: 'vacuumReading', label: 'Vacuum reading', type: 'number', align: 'right', w: '6rem' }, { key: 'netWeight', label: 'Actual qty (net weight)', type: 'number', align: 'right', w: '7rem' },
            { key: 'remarks', label: 'Remarks', w: '10rem' }, { key: 'recordedBy', label: 'Recorded by', w: '8rem', list: 'sheet-people' }
          ]} />
      </Section>

      <Section title="Fractions and output" subtitle="Quantity and quality of each fraction.">
        <Grid<DistillationFraction> label="Fractions" rows={draft.fractions} onChange={(fractions) => set({ fractions })} readOnly={readOnly}
          blank={() => ({ rowNo: 0, fractionNo: null, fractionName: null, quantity: null, uom: draft.uom, gcResult: null, remarks: null })}
          cols={[
            { key: 'fractionNo', label: 'Fraction no.', w: '6rem', max: 20 }, { key: 'fractionName', label: 'Fraction name', w: '10rem' }, { key: 'quantity', label: 'Quantity', type: 'number', align: 'right', w: '7rem' },
            { key: 'uom', label: 'UOM', w: '5rem' }, { key: 'gcResult', label: 'GC % / quality result', w: '9rem' }, { key: 'remarks', label: 'Remarks', w: '12rem' }
          ]} />
      </Section>

      <Section title="Material balance">
        <BalanceTable lines={draft.balance} onChange={(balance) => set({ balance })} readOnly={readOnly} uom={draft.uom} result={draft.balanceResult} />
      </Section>

      <Section title="Approval" subtitle="Approving needs the Approve right on work orders and a different person from the one who submitted.">
        <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
          {person('Prepared by', 'preparedBy')}
          {person('Checked by', 'checkedBy')}
          <Field label="Approved by"><output className="ctl w-full flex items-center bg-surface-tertiary" aria-label="Approved by">{draft.approvedBy ?? '—'}</output></Field>
          <Field label="Status / date and time"><output className="ctl w-full flex items-center bg-surface-tertiary" aria-label="Sheet status">{draft.status}{draft.approvedAt ? ` · ${dtSys(draft.approvedAt)}` : draft.submittedAt ? ` · submitted ${dt(draft.submittedAt)}` : ''}</output></Field>
        </div>
      </Section>
      {draft.status === 'Draft' && <Note>Save draft keeps what you have typed. Submit locks the sheet as a production record; nothing on this sheet posts to SAP or changes stock.</Note>}
    </div>
  );
}

function Print({ sheet, order, company }: { sheet: Sheet; order: WorkOrder; company: string }) {
  const cycle = minutesBetween(sheet.distillationStartedAt, sheet.distillationCompletedAt);
  return (
    <>
      <PrintHeader company={company} title="DISTILLATION SHEET" number={sheet.number} order={order} sheetStatus={sheet.status} revision={sheet.revisionNo} />
      <h2>Batch details</h2>
      <table className="kv">
        <tbody>
          <tr><th>Batch number</th><td>{sheet.batchNo ?? ''}</td><th>Batch quantity</th><td>{fmtQty(sheet.batchQty)} {sheet.uom ?? ''}</td><th>Distillation date</th><td>{sheet.distillationDate?.slice(0, 10).split('-').reverse().join('-') ?? ''}</td></tr>
          <tr><th>Vessel</th><td>{sheet.vesselCode ?? ''} {sheet.vesselName ?? ''}</td><th>Distilled by</th><td>{sheet.distilledBy ?? ''}</td><th>Total time cycle</th><td>{minutesText(cycle)}</td></tr>
          <tr><th>Heating given</th><td>{dt(sheet.heatingGivenAt)}</td><th>Heating stopped</th><td>{dt(sheet.heatingStoppedAt)}</td><th>Vacuum</th><td>{sheet.vacuumApplied ? `Yes (${sheet.vacuumUnit ?? ''})` : 'No'}</td></tr>
          <tr><th>Distillation started</th><td>{dt(sheet.distillationStartedAt)}</td><th>Distillation completed</th><td>{dt(sheet.distillationCompletedAt)}</td><th>Vacuum started / stopped</th><td>{dt(sheet.vacuumStartedAt)} / {dt(sheet.vacuumStoppedAt)}</td></tr>
          <tr><th>Charge material</th><td>{sheet.chargeMaterial ?? ''}</td><th>Charge by</th><td>{sheet.chargeBy ?? ''}</td><th>Charge time</th><td>{dt(sheet.chargeStartedAt)} – {dt(sheet.chargeEndedAt)}</td></tr>
          <tr><th>Vacuum pump no.</th><td>{sheet.vacuumPumpNo ?? ''}</td><th>Boiler setting</th><td>{sheet.boilerSetting ?? ''}</td><th>Vacuum given / locked</th><td>{dt(sheet.vacuumGivenAt)} / {dt(sheet.vacuumLockedAt)}</td></tr>
          <tr><th>Drop checked</th><td>{sheet.dropChecked === 'OK' ? 'OK' : sheet.dropChecked === 'NotOK' ? 'Not OK' : ''}</td><th>Residue unloading completed</th><td colSpan={3}>{dt(sheet.residueUnloadedAt)}</td></tr>
          <tr className="long"><th>Remarks</th><td colSpan={5}>{sheet.remarks ?? ''}</td></tr>
        </tbody>
      </table>
      <h2>Distillation readings</h2>
      <PrintTable head={['Fraction', 'Date', 'Time', 'Top temp', 'Bottom temp', 'Vacuum', 'Net weight', 'Remarks', 'Recorded by']} num={[3, 4, 5, 6]}
        rows={sheet.readings.map((r) => [r.fractionNo ?? '', r.readingDate?.slice(0, 10).split('-').reverse().join('-') ?? '', r.readingTime ?? '', qtyOrBlank(r.topTemp), qtyOrBlank(r.bottomTemp), qtyOrBlank(r.vacuumReading), qtyOrBlank(r.netWeight), r.remarks ?? '', r.recordedBy ?? ''])} />
      <h2>Fractions and output</h2>
      <PrintTable head={['Fraction', 'Name', 'Quantity', 'UOM', 'GC % / quality', 'Remarks']} num={[2]} rows={sheet.fractions.map((f) => [f.fractionNo ?? '', f.fractionName ?? '', fmtQty(f.quantity), f.uom ?? '', f.gcResult ?? '', f.remarks ?? ''])} />
      <h2>Material balance</h2>
      <PrintBalance lines={sheet.balance} result={sheet.balanceResult} />
      <PrintSignatures prepared={sheet.preparedBy} checked={sheet.checkedBy} approved={sheet.approvedBy} approvedAt={sheet.approvedAt} submittedBy={sheet.submittedBy} submittedAt={sheet.submittedAt} />
    </>
  );
}
const qtyOrBlank = (v: number | null) => (v === null ? '' : qty.format(v));

export default function DistillationSheetTab({ order }: { order: WorkOrder }) {
  const { user } = useAuth();
  return (
    <SheetWorkspace<Sheet> order={order} kind="distillation-sheets" title="Distillation sheet" numberOf={(s) => s.number}
      toBody={(d) => d}
      form={(draft, set, readOnly) => <Form draft={draft} set={set} readOnly={readOnly} />}
      print={(sheet, o) => <Print sheet={sheet} order={o} company={user?.companyName ?? ''} />} />
  );
}
