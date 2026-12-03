import { useState } from 'react';
import { Settings2 } from 'lucide-react';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { useLoad } from '../shared';
import { ppcKit } from '../kit/api';
import { InfoGrid, Notice, Section } from '../kit/document';
import { DocLink, docNumber } from '../kit/links';
import { StatusBadge } from '../kit/status';
import { DocTable, fmt } from '../kit/table';
import type { WorkOrder } from './api';

/** The three ways a work order can be manufactured. The method follows from the settings; the server enforces each one. */
export const METHODS: Record<'A' | 'B' | 'C', { title: string; text: string }> = {
  A: { title: 'A · Without job cards', text: 'Production is reported on the work order. Material is transferred to WIP (or taken straight from stock when transfer is skipped) and consumed manually or by backflush. Finished goods are received from the work order.' },
  B: { title: 'B · Job cards, finished goods at the work order', text: 'Each operation is worked on a job card. Completing a job card never receives finished goods: the good output of the last operation is received on the work order.' },
  C: { title: 'C · Semi-finished goods at each operation', text: 'Each operation except the last produces its own semi-finished item into WIP; the next operation consumes it. Only the last operation produces the finished item, received on the work order.' }
};

const BACKFLUSH: Record<string, string> = {
  Manual: 'Manual: issue and consume material yourself',
  BOM: 'BOM: on the final report, consume what the BOM needs for the good quantity',
  Transferred: 'Transferred: on the final report, consume from what was transferred to WIP'
};

/** Shows the manufacturing configuration of a work order and lets an editor change it while nothing has been moved or reported. */
export function ManufacturingSettings({ order, canEdit, onSaved }: { order: WorkOrder; canEdit: boolean; onSaved: (o: WorkOrder) => void }) {
  const toast = useToast();
  const [editing, setEditing] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [form, setForm] = useState(() => initial(order));
  const method = (order.manufacturingMethod ?? (order.executionMode === 'Direct' ? 'A' : 'B')) as 'A' | 'B' | 'C';
  // the server is the judge (it also refuses once material has moved); the button is hidden once production is reported
  const moved = order.reports.length > 0;
  const editable = canEdit && (order.status === 'Draft' || (order.status === 'Released' && !moved));
  const direct = order.executionMode === 'Direct';
  const formMethod = !direct && form.fgPerOperation ? 'C' : direct ? 'A' : 'B';

  function initial(o: WorkOrder) {
    return {
      transferAgainst: (o.transferAgainst ?? 'WorkOrder') as string, skipTransfer: !!o.skipTransfer, backflush: (o.backflush ?? 'Manual') as string, fgPerOperation: !!o.fgPerOperation,
      outputItems: Object.fromEntries(o.operations.map((s) => [s.id, s.outputItemCode ?? ''])) as Record<number, string>
    };
  }

  async function save() {
    setBusy(true);
    setError(null);
    try {
      const saved = await ppcKit.saveSettings(order.id, {
        ...form, outputItems: Object.fromEntries(Object.entries(form.outputItems).map(([k, v]) => [Number(k), form.fgPerOperation && v.trim() ? v.trim() : null])), version: order.version
      });
      toast.show({ variant: 'success', title: 'Manufacturing settings saved', description: METHODS[(saved.manufacturingMethod ?? 'A') as 'A' | 'B' | 'C'].title });
      setEditing(false);
      onSaved(saved);
    } catch (err) {
      setError(errorText(err));
    } finally {
      setBusy(false);
    }
  }

  const last = order.operations[order.operations.length - 1];
  return (
    <Section title="Manufacturing configuration" subtitle={METHODS[method].title}
      actions={editable && !editing ? <button className="btn-secondary btn-compact" onClick={() => { setForm(initial(order)); setEditing(true); }}><Settings2 className="h-4 w-4" /> Configure</button> : undefined}>
      <div data-section="manufacturing-settings" data-method={method}>
        {!editing ? (
          <>
            <p className="text-sm text-ink-secondary mb-3">{METHODS[method].text}</p>
            <InfoGrid cols={4} items={[
              { label: 'Method', value: <span data-value="method">{method}</span> },
              { label: 'Execution', value: direct ? 'Work order (no job cards)' : 'Job cards' },
              { label: 'Transfer material against', value: order.skipTransfer ? '—' : order.transferAgainst === 'JobCard' ? 'Job card' : 'Work order' },
              { label: 'Skip material transfer', value: order.skipTransfer ? 'Yes: issued straight from the source warehouse' : 'No' },
              { label: 'Backflush', value: BACKFLUSH[order.backflush ?? 'Manual'] },
              { label: 'Semi-finished per operation', value: order.fgPerOperation ? 'Yes' : 'No' },
              { label: 'Source warehouse', value: order.sourceWarehouse ?? 'As in BOM' },
              { label: 'WIP warehouse', value: order.wipWarehouse },
              { label: 'Finished goods warehouse', value: order.warehouse },
              { label: 'Scrap warehouse', value: order.scrapWarehouse },
              { label: 'Process loss received', value: order.processLossQty ? fmt.qty(order.processLossQty) : null, hideEmpty: true }
            ]} />
            {!editable && canEdit && <p className="mt-2 text-xs text-ink-tertiary">Settings are fixed once material has moved or production has been reported.</p>}
          </>
        ) : (
          <form className="space-y-3" aria-label="Manufacturing settings" onSubmit={(e) => { e.preventDefault(); void save(); }}>
            <p className="text-sm text-ink-secondary"><b>Result: {METHODS[formMethod].title}.</b> {direct ? 'This work order is executed without job cards; choose Job card execution in the work order to use methods B or C.' : ''}</p>
            <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
              <label><span className="ctl-label">Transfer material against</span>
                <select className="ctl w-full" aria-label="Transfer material against" value={form.transferAgainst} disabled={form.skipTransfer} onChange={(e) => setForm({ ...form, transferAgainst: e.target.value })}>
                  <option value="WorkOrder">Work order</option>{!direct && <option value="JobCard">Job card</option>}
                </select>
              </label>
              <label><span className="ctl-label">Backflush</span>
                <select className="ctl w-full" aria-label="Backflush" value={form.backflush} onChange={(e) => setForm({ ...form, backflush: e.target.value })}>
                  {Object.keys(BACKFLUSH).map((k) => <option key={k} value={k} disabled={k === 'Transferred' && form.skipTransfer}>{k === 'Transferred' ? 'Transferred material' : k}</option>)}
                </select>
              </label>
              <label className="flex items-center gap-2 text-sm pt-5"><input type="checkbox" checked={form.skipTransfer} aria-label="Skip material transfer"
                onChange={(e) => setForm({ ...form, skipTransfer: e.target.checked, transferAgainst: e.target.checked ? 'WorkOrder' : form.transferAgainst, backflush: e.target.checked && form.backflush === 'Transferred' ? 'BOM' : form.backflush })} /> Skip material transfer to WIP</label>
              {!direct && <label className="flex items-center gap-2 text-sm pt-5"><input type="checkbox" checked={form.fgPerOperation} aria-label="Semi-finished goods per operation" onChange={(e) => setForm({ ...form, fgPerOperation: e.target.checked })} /> Semi-finished goods per operation</label>}
            </div>
            <p className="text-xs text-ink-tertiary">{BACKFLUSH[form.backflush]}</p>
            {form.fgPerOperation && !direct && (
              <div className="panel p-3 space-y-2">
                <p className="text-sm font-medium text-ink-primary">Output item of each operation</p>
                {order.operations.map((s) => (
                  <label key={s.id} className="flex flex-wrap items-center gap-2 text-sm">
                    <span className="w-56 truncate">{s.sequence} {s.operationName}</span>
                    {s.id === last?.id ? <span className="text-ink-tertiary">{order.itemCode} (the finished item)</span>
                      : <input className="ctl w-56" aria-label={`Output item of ${s.sequence}`} placeholder="SAP item code" value={form.outputItems[s.id] ?? ''} onChange={(e) => setForm({ ...form, outputItems: { ...form.outputItems, [s.id]: e.target.value } })} />}
                  </label>
                ))}
              </div>
            )}
            {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
            <div className="flex gap-2">
              <button className="btn-primary" disabled={busy}>{busy ? 'Saving…' : 'Save settings'}</button>
              <button type="button" className="btn-secondary" onClick={() => { setEditing(false); setError(null); }}>Cancel</button>
            </div>
          </form>
        )}
      </div>
    </Section>
  );
}

/** Semi-finished items produced and consumed between operations (method C). Portal records only; nothing is posted to SAP. */
export function SemiFinishedMoves({ order }: { order: WorkOrder }) {
  const moves = useLoad(() => ppcKit.semiFinished(order.id), `sfg:${order.id}:${order.version}:${order.reports.length}`);
  const step = (id: number) => order.operations.find((o) => o.id === id);
  return (
    <Section title="Semi-finished goods" subtitle="Each operation's output goes to WIP; the next operation consumes it" flush>
      <DocTable testId="semi-finished" rows={moves.data} loading={moves.loading} error={moves.error} retry={moves.reload} rowKey={(m) => m.id} dense
        empty="No semi-finished goods yet. They appear when an operation other than the last reports good output."
        columns={[
          { key: 'report', header: 'Production entry', kind: 'id', cell: (m) => <DocLink value={docNumber('PE', m.reportId)} /> },
          { key: 'status', header: 'Status', kind: 'status', cell: (m) => <StatusBadge status={m.status} /> },
          { key: 'direction', header: 'Movement', cell: (m) => (m.direction === 'Output' ? 'Produced into WIP' : 'Consumed by next step') },
          { key: 'step', header: 'Operation', cell: (m) => { const s = step(m.operationRowId); return s ? `${s.sequence} ${s.operationName}` : '—'; } },
          { key: 'item', header: 'Item', cell: (m) => m.itemCode },
          { key: 'qty', header: 'Quantity', kind: 'qty', cell: (m) => fmt.qty(m.quantity) },
          { key: 'wh', header: 'Warehouse', cell: (m) => m.warehouse ?? '—', optional: true },
          { key: 'cost', header: 'Unit cost', kind: 'money', cell: (m) => fmt.money(m.unitCost), optional: true },
          { key: 'at', header: 'Date', kind: 'date', cell: (m) => fmt.dateTime(m.createdAt) }
        ]} />
      <div className="p-3"><Notice>Semi-finished quantities are portal records used to control the next operation. They are not posted to SAP.</Notice></div>
    </Section>
  );
}
