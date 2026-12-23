import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { newKey, type WorkOrder } from '../execution/api';
import { Badge, day, Field, Note, qty, useLoad } from '../shared';
import { Section } from '../kit/document';
import { plantTimeZone, stampUtc, zoneLabel } from '../../../utils/appTime';
import { confirmLeaveSheet, useUnsavedGuard } from './unsaved';
import { sheets, type BalanceLine, type BalanceResult, type SheetKind, type SheetSummary, type SheetWorkOrder, KINDS } from './api';
import './sheets.css';

/** The server's reasons as well as its message (a blocked submit lists each missing item). */
export function reasons(err: unknown): string {
  const e = err as { response?: { data?: { message?: string; errors?: string[] } } };
  const list = e?.response?.data?.errors ?? [];
  return list.length ? `${errorText(err)} ${list.join(' ')}` : errorText(err);
}

export const fmtQty = (v: number | null | undefined) => (v === null || v === undefined ? '' : qty.format(v));
/** A date and time a person typed into the form: a plant time already, shown as entered (the sheet header says which zone). */
export const dt = (iso: string | null | undefined) => (iso ? `${day(iso)} ${iso.slice(11, 16)}` : '');
/** A system timestamp (checked, submitted, approved, history): UTC on the server, shown in the plant time zone with its label. */
export const dtSys = (iso: string | null | undefined) => (iso ? stampUtc(iso) : '');
export const minutesText = (m: number | null | undefined) => (m === null || m === undefined ? '—' : `${Math.floor(m / 60)} h ${Math.round(m % 60)} min`);

// ---------------------------------------------------------------- editable table

export type Col<R> = {
  key: string; label: string; w?: string; align?: 'right';
  type?: 'text' | 'number' | 'date' | 'time' | 'datetime-local' | 'select' | 'calc';
  options?: { value: string; label: string }[]; calc?: (row: R) => React.ReactNode; step?: string; max?: number;
  /** A number column whose value is worked out from the row (shown, not typed), for example a proportional quantity. */
  derive?: (row: R) => number | null | undefined;
  /** The cell cannot be edited for this row. */
  off?: (row: R) => boolean;
  /** Id of a <datalist> of suggestions (for example people). */
  list?: string;
};

/** A table of editable rows with Add row and Remove row. Rows are plain objects; `rowNo` is renumbered by the server on save. */
export function Grid<R extends { rowNo: number }>({ label, rows, onChange, cols, blank, readOnly, locked, hint }: {
  label: string; rows: R[]; onChange: (rows: R[]) => void; cols: Col<R>[]; blank: () => R; readOnly: boolean; locked?: (row: R) => boolean; hint?: string;
}) {
  const set = (i: number, key: string, value: unknown) => onChange(rows.map((r, n) => (n === i ? { ...r, [key]: value } : r)));
  const cell = (r: R, i: number, c: Col<R>) => {
    const value = (r as Record<string, unknown>)[c.key];
    if (c.type === 'calc') return <span className={c.align === 'right' ? 'block text-right tabular-nums' : ''}>{c.calc?.(r)}</span>;
    const off = readOnly || (locked?.(r) ?? false) || (c.off?.(r) ?? false);
    const derived = c.derive?.(r);
    const aria = `${label} row ${i + 1} ${c.label}`;
    if (c.type === 'select')
      return (
        <select className="ctl w-full" aria-label={aria} disabled={off} value={(value as string | null) ?? ''} onChange={(e) => set(i, c.key, e.target.value || null)}>
          {c.options?.map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}
        </select>
      );
    if (c.type === 'number' && derived !== undefined && derived !== null) return <input className="ctl w-full text-right bg-surface-tertiary" aria-label={aria} disabled readOnly value={String(derived)} />;
    if (c.type === 'number')
      return <input className="ctl w-full text-right" aria-label={aria} disabled={off} type="number" step={c.step ?? 'any'} value={value === null || value === undefined ? '' : String(value)} onChange={(e) => set(i, c.key, e.target.value === '' ? null : Number(e.target.value))} />;
    if (c.type === 'date') return <input className="ctl w-full" aria-label={aria} disabled={off} type="date" value={typeof value === 'string' ? value.slice(0, 10) : ''} onChange={(e) => set(i, c.key, e.target.value || null)} />;
    if (c.type === 'time') return <input className="ctl w-full" aria-label={aria} disabled={off} type="time" value={typeof value === 'string' ? value.slice(0, 5) : ''} onChange={(e) => set(i, c.key, e.target.value || null)} />;
    if (c.type === 'datetime-local') return <input className="ctl w-full" aria-label={aria} disabled={off} type="datetime-local" value={typeof value === 'string' ? value.slice(0, 16) : ''} onChange={(e) => set(i, c.key, e.target.value || null)} />;
    return <input className="ctl w-full" aria-label={aria} disabled={off} list={c.list} maxLength={c.max ?? 500} value={(value as string | null) ?? ''} onChange={(e) => set(i, c.key, e.target.value || null)} />;
  };
  return (
    <div className="overflow-x-auto" data-grid={label}>
      {hint && <p className="text-xs text-ink-tertiary mb-1">{hint}</p>}
      <table className="sheet min-w-full">
        <thead>
          <tr>
            <th className="w-8">#</th>
            {cols.map((c) => <th key={c.key} className={c.align === 'right' ? 'text-right' : ''} style={c.w ? { minWidth: c.w } : undefined}>{c.label}</th>)}
            {!readOnly && <th className="w-16"><span className="sr-only">Remove</span></th>}
          </tr>
        </thead>
        <tbody>
          {rows.length === 0 && <tr><td colSpan={cols.length + 2} className="px-3 py-3 text-sm text-ink-tertiary">No rows yet.</td></tr>}
          {rows.map((r, i) => (
            <tr key={i} className="border-b border-border align-top">
              <td className="px-2 py-1 text-ink-tertiary tabular-nums">{i + 1}</td>
              {cols.map((c) => <td key={c.key} className="px-1 py-1">{cell(r, i, c)}</td>)}
              {!readOnly && (
                <td className="px-1 py-1">
                  {!(locked?.(r) ?? false) && <button type="button" className="btn-secondary !px-2 !py-1 text-xs" aria-label={`Remove ${label} row ${i + 1}`} onClick={() => onChange(rows.filter((_, n) => n !== i))}>Remove</button>}
                </td>
              )}
            </tr>
          ))}
        </tbody>
      </table>
      {!readOnly && <button type="button" className="btn-secondary mt-2" onClick={() => onChange([...rows, blank()])}>Add row</button>}
    </div>
  );
}

// ---------------------------------------------------------------- inherited work order facts

export function WorkOrderFacts({ order, sheet }: { order: WorkOrder; sheet: SheetWorkOrder | null }) {
  const items: [string, React.ReactNode][] = [
    ['Work order', order.number], ['Product code', order.itemCode], ['Product name', order.itemName ?? '—'],
    ['Planned production quantity', `${qty.format(order.quantity)} ${sheet?.uom ?? ''}`.trim()], ['Production status', order.status],
    ['Posting date', day(order.createdAt)], ['Warehouse', order.warehouse || '—'], ['BOM', order.bomRef ?? order.bomCode ?? '—']
  ];
  return (
    <Section title="Work order" subtitle="Inherited from the work order. Change these on the work order, not here.">
      <dl className="grid gap-x-6 gap-y-2 sm:grid-cols-2 lg:grid-cols-4" data-section="work-order-facts">
        {items.map(([k, v]) => <div key={k}><dt className="ctl-label">{k}</dt><dd className="text-sm text-ink-primary">{v}</dd></div>)}
      </dl>
    </Section>
  );
}

// ---------------------------------------------------------------- material balance

export const balanceBlank = (uom: string | null) => (): BalanceLine => ({ rowNo: 0, categoryCode: null, categoryName: '', kind: 'Output', quantity: null, uom, remarks: null });

export function BalanceTable({ lines, onChange, readOnly, uom, result }: { lines: BalanceLine[]; onChange: (l: BalanceLine[]) => void; readOnly: boolean; uom: string | null; result: BalanceResult | null }) {
  // the same arithmetic as the server (SheetMath), so the figures move while typing; a saved sheet reloads with the server's own result
  const shown = useMemo(() => liveBalance(lines), [lines]);
  return (
    <div className="space-y-3" data-section="material-balance">
      <Grid label="Material balance" rows={lines} onChange={onChange} readOnly={readOnly} blank={balanceBlank(uom)}
        hint="Categories come from the master. Output, residue and losses are set against the input; nothing here changes a quantity you typed."
        cols={[
          { key: 'categoryName', label: 'Category', w: '12rem' },
          { key: 'kind', label: 'Counts as', type: 'select', options: KINDS, w: '8rem' },
          { key: 'quantity', label: 'Quantity', type: 'number', align: 'right', w: '7rem' },
          { key: 'uom', label: 'UOM', w: '5rem' },
          { key: 'remarks', label: 'Remarks', w: '12rem' }
        ]} />
      <dl className="grid grid-cols-2 gap-2 sm:grid-cols-4 lg:grid-cols-7 text-sm" aria-label="Material balance totals">
        {([['Total input', shown.totalInput], ['Total output', shown.totalOutput], ['Residue', shown.residue], ['Vapour loss', shown.vapourLoss], ['Other loss', shown.otherLoss], ['Difference', shown.difference]] as const).map(([k, v]) => (
          <div key={k} className="rounded-lg bg-surface-tertiary px-3 py-2"><dt className="ctl-label">{k}</dt><dd className="tabular-nums font-medium" data-balance={k}>{qty.format(v)}</dd></div>
        ))}
        <div className="rounded-lg bg-surface-tertiary px-3 py-2"><dt className="ctl-label">Difference %</dt><dd className="tabular-nums font-medium">{shown.differencePct === null ? '—' : `${qty.format(shown.differencePct)} %`}</dd></div>
      </dl>
      {!shown.reconciled && shown.warning && <Note tone="warning"><span data-balance-warning>{shown.warning}</span></Note>}
    </div>
  );
}

/** The same arithmetic as the server, so the figures move while typing. The saved sheet always shows the server's own result. */
export function liveBalance(lines: BalanceLine[]): BalanceResult {
  const rows = lines.filter((l) => l.quantity !== null);
  const sum = (k: string) => rows.filter((l) => l.kind === k).reduce((s, l) => s + (l.quantity ?? 0), 0);
  const r6 = (v: number) => Math.round(v * 1e6) / 1e6;
  const totalInput = sum('Input'), totalOutput = sum('Output'), residue = sum('Residue'), vapourLoss = sum('VapourLoss'), otherLoss = sum('OtherLoss');
  const difference = r6(totalInput - (totalOutput + residue + vapourLoss + otherLoss));
  const reconciled = rows.length === 0 || Math.abs(difference) <= 0.0005;
  const warning = reconciled ? null : difference > 0
    ? `Input is more than output, residue and losses by ${qty.format(difference)}. Check the quantities or record the missing loss. Nothing has been changed.`
    : `Output, residue and losses are more than input by ${qty.format(Math.abs(difference))}. Check the quantities. Nothing has been changed.`;
  return { totalInput, totalOutput, residue, vapourLoss, otherLoss, difference, differencePct: totalInput > 0 ? Math.round((difference / totalInput) * 1e6) / 1e4 : null, reconciled, hasFigures: rows.length > 0, warning };
}

// ---------------------------------------------------------------- the sheet workspace (list, new, save, submit, approve, revise, print)

export interface SheetBase { id: number; version: number; status: string; revisionNo: number; sheetNo: number; workOrder: SheetWorkOrder | null; balanceResult: BalanceResult | null }

export function SheetWorkspace<T extends SheetBase>({ order, kind, title, numberOf, form, print, toBody, mayAddInstructions = false }: {
  order: WorkOrder; kind: SheetKind; title: string; numberOf: (s: T) => string;
  form: (draft: T, set: (patch: Partial<T>) => void, readOnly: boolean, ctx: { mayAddInstructions: boolean }) => React.ReactNode;
  print: (sheet: T, order: WorkOrder) => React.ReactNode; toBody: (draft: T) => unknown; mayAddInstructions?: boolean;
}) {
  const toast = useToast();
  const perms = usePermissions();
  // a Closed or Cancelled work order is a finished record: sheets can be viewed, printed and their history read, nothing else (the server refuses it as well)
  const frozen = order.status === 'Closed' || order.status === 'Cancelled';
  const canCreate = perms.canCreate && !frozen, canEdit = perms.canEdit && !frozen, canApprove = perms.canApprove && !frozen;
  const [round, setRound] = useState(0);
  const list = useLoad(() => sheets.list(order.id, kind), `${kind}:${order.id}:${round}`);
  const [selected, setSelected] = useState<number | null>(null);
  const [sheet, setSheet] = useState<T | null>(null);
  const [draft, setDraft] = useState<T | null>(null);
  const [dirty, setDirty] = useState(false);
  const [busy, setBusy] = useState(false);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [showHistory, setShowHistory] = useState(false);
  const createKey = useRef<string | null>(null);

  // which sheet is open: the newest one that is still in use
  useEffect(() => {
    if (!list.data || selected !== null) return;
    const open = list.data.find((s) => s.status !== 'Superseded' && s.status !== 'Cancelled') ?? list.data[0];
    if (open) setSelected(open.id);
  }, [list.data, selected]);

  const load = useCallback(async (id: number) => {
    setLoadError(null);
    try {
      const s = await sheets.get<T>(order.id, kind, id);
      shown.current = s.id; setSheet(s); setDraft(s); setDirty(false);
    } catch (err) { setLoadError(reasons(err)); }
  }, [order.id, kind]);
  // open the chosen sheet from the server, but not one that was just made or saved here (that would overwrite what is being typed)
  const shown = useRef<number | null>(null);
  useEffect(() => { if (selected !== null && shown.current !== selected) void load(selected); }, [selected, load]);

  const adopt = (s: T) => { shown.current = s.id; setSheet(s); setDraft(s); setDirty(false); setSelected(s.id); setRound((n) => n + 1); };
  const set = (patch: Partial<T>) => { setDraft((d) => (d ? { ...d, ...patch } : d)); setDirty(true); };
  const readOnly = !canEdit || !draft || draft.status !== 'Draft' || busy;
  useUnsavedGuard(dirty && !readOnly);

  async function run<R>(what: string, work: () => Promise<R>, done?: (r: R) => void, ok?: string) {
    if (busy) return;                                    // a second click while the first is running does nothing
    setBusy(true);
    try {
      const r = await work();
      done?.(r);
      if (ok) toast.show({ variant: 'success', title: ok });
    } catch (err) {
      toast.show({ variant: 'error', title: `${what} failed`, description: reasons(err) });
    } finally { setBusy(false); }
  }

  const choose = (id: number) => {
    if (dirty && !window.confirm('You have unsaved changes on this sheet. Leave without saving?')) return;
    setSelected(id);
  };
  const create = () => run(`New ${title}`, () => sheets.create<T>(order.id, kind, (createKey.current ??= newKey())), (s) => { createKey.current = null; adopt(s); }, `New ${title.toLowerCase()} created`);
  const save = () => run('Save', () => sheets.save<T>(order.id, kind, draft!.id, toBody(draft!)), adopt, 'Draft saved');
  const move = (action: 'submit' | 'approve' | 'revise' | 'cancel', ask: string, ok: string) => {
    if (!window.confirm(ask)) return;
    void run(action[0]!.toUpperCase() + action.slice(1), async () => {
      let version = draft!.version;
      if (action === 'submit' && dirty) version = (await sheets.save<T>(order.id, kind, draft!.id, toBody(draft!))).version;   // submit exactly what is on screen
      return sheets.move<T>(order.id, kind, draft!.id, action, version);
    }, adopt, ok);
  };

  if (list.loading && !list.data) return <LoadingState />;
  if (list.error) return <ErrorState message={list.error} onRetry={list.reload} />;
  const items = list.data ?? [];

  return (
    <div className="space-y-4" data-sheet={kind}>
      <div className="card flex flex-wrap items-end gap-3">
        <Field label={`${title}s of this work order`}>
          <select className="ctl min-w-[16rem]" aria-label={`Choose ${title.toLowerCase()}`} value={selected ?? ''} onChange={(e) => choose(Number(e.target.value))} disabled={items.length === 0}>
            {items.length === 0 && <option value="">None yet</option>}
            {items.map((s: SheetSummary) => <option key={s.id} value={s.id}>{s.number}{s.batchNo ? ` · batch ${s.batchNo}` : ''} · {s.status}</option>)}
          </select>
        </Field>
        {canCreate && <button type="button" className="btn-secondary" disabled={busy} onClick={() => void create()}>New {title.toLowerCase()}</button>}
        <div className="ml-auto flex flex-wrap items-center gap-2">
          {draft && <Badge text={draft.status} />}
          {draft && <span className="text-xs text-ink-tertiary">Revision {draft.revisionNo}</span>}
          {dirty && <span className="text-xs text-warning" data-unsaved>Unsaved changes</span>}
        </div>
      </div>

      {frozen && <Note><span data-sheet-frozen>Work order {order.number} is {order.status}. Its sheets are kept as a record: you can view them, print them and read their history, but a sheet cannot be created, edited, submitted, approved, revised or cancelled.</span></Note>}
      {items.length === 0 && <Note>No {title.toLowerCase()} has been made for this work order yet.{canCreate ? ` Use "New ${title.toLowerCase()}".` : ''} The product, quantity and BOM come from the work order.</Note>}
      {loadError && <ErrorState message={loadError} onRetry={() => selected !== null && void load(selected)} />}

      {draft && (
        <>
          {draft.status !== 'Draft' && <Note>This sheet is {draft.status}. A submitted sheet is a production record and cannot be changed: use Revise to make a new revision (the earlier one is kept).</Note>}
          <div className="flex flex-wrap items-center gap-2" role="toolbar" aria-label={`${title} actions`}>
            {canEdit && draft.status === 'Draft' && <button type="button" className="btn-secondary" disabled={busy || !dirty} onClick={() => void save()}>Save draft</button>}
            {canEdit && draft.status === 'Draft' && <button type="button" className="btn-primary" disabled={busy} onClick={() => move('submit', `Submit ${numberOf(draft)}? After this it can no longer be edited (it can be revised).`, 'Submitted')}>Submit</button>}
            {canApprove && draft.status === 'Submitted' && <button type="button" className="btn-primary" disabled={busy} onClick={() => move('approve', `Approve ${numberOf(draft)}?`, 'Approved')}>Approve</button>}
            {canEdit && (draft.status === 'Submitted' || draft.status === 'Approved') && <button type="button" className="btn-secondary" disabled={busy} onClick={() => move('revise', `Make a new revision of ${numberOf(draft)}? The current one is kept as Superseded.`, 'New revision made')}>Revise</button>}
            {canEdit && draft.status === 'Draft' && <button type="button" className="btn-secondary" disabled={busy} onClick={() => move('cancel', `Cancel ${numberOf(draft)}? It is kept, marked Cancelled.`, 'Sheet cancelled')}>Cancel sheet</button>}
            <button type="button" className="btn-secondary" onClick={() => window.print()}>Print / Save as PDF</button>
            <button type="button" className="btn-secondary" onClick={() => setShowHistory((v) => !v)} aria-expanded={showHistory}>{showHistory ? 'Hide history' : 'History'}</button>
          </div>
          {showHistory && <SheetHistory workOrderId={order.id} kind={kind} id={draft.id} version={draft.version} />}
          <WorkOrderFacts order={order} sheet={draft.workOrder ?? sheet?.workOrder ?? null} />
          {form(draft, set, readOnly, { mayAddInstructions })}
          <div id="sheet-print" className="sheet-print">{print(draft, order)}</div>
        </>
      )}
    </div>
  );
}

function SheetHistory({ workOrderId, kind, id, version }: { workOrderId: number; kind: SheetKind; id: number; version: number }) {
  const h = useLoad(() => sheets.history(workOrderId, kind, id), `${kind}:history:${id}:${version}`);
  if (h.loading) return <LoadingState />;
  if (h.error) return <ErrorState message={h.error} onRetry={h.reload} />;
  return (
    <div className="card overflow-x-auto" data-section="sheet-history">
      <table className="sheet min-w-full"><thead><tr><th>When</th><th>Action</th><th>By</th></tr></thead>
        <tbody>{(h.data ?? []).map((a, i) => <tr key={i} className="border-b border-border"><td className="px-3 py-1">{dtSys(a.changedAt)}</td><td className="px-3">{a.action}</td><td className="px-3">{a.changedBy}</td></tr>)}</tbody>
      </table>
    </div>
  );
}

// ---------------------------------------------------------------- print helpers

export function PrintHeader({ company, title, number, order, sheetStatus, revision }: { company: string; title: string; number: string; order: WorkOrder; sheetStatus: string; revision: number }) {
  return (
    <div className="no-break">
      <h1>{company}</h1>
      <h1 style={{ fontSize: 13, marginTop: 2 }}>{title}</h1>
      <table className="kv" style={{ marginTop: 6 }}>
        <tbody>
          <tr><th>Sheet number</th><td>{number}</td><th>Revision</th><td>{revision}</td><th>Status</th><td>{sheetStatus}</td></tr>
          <tr><th>Work order</th><td>{order.number}</td><th>Product code</th><td>{order.itemCode}</td><th>Product</th><td>{order.itemName ?? ''}</td></tr>
          <tr><th>Time zone</th><td colSpan={5}>All times on this record are in {plantTimeZone} ({zoneLabel()}). Printed {stampUtc(new Date().toISOString())}.</td></tr>
        </tbody>
      </table>
    </div>
  );
}

/** A short value (a date, a time, a number, a code) is kept on one line; only long text wraps, inside its own cell. */
const shortText = (c: React.ReactNode) => (typeof c === 'string' || typeof c === 'number') && String(c).length <= 18;

export function PrintTable({ head, rows, num = [] }: { head: string[]; rows: React.ReactNode[][]; num?: number[] }) {
  return (
    <table>
      <thead><tr>{head.map((h) => <th key={h} className={/\s/.test(h) ? undefined : 'nw'}>{h}</th>)}</tr></thead>
      <tbody>{rows.length === 0 ? <tr><td colSpan={head.length}>—</td></tr> : rows.map((r, i) => <tr key={i}>{r.map((c, j) => <td key={j} className={[num.includes(j) ? 'num' : '', shortText(c) ? 'nw' : ''].filter(Boolean).join(' ') || undefined}>{c}</td>)}</tr>)}</tbody>
    </table>
  );
}

export function PrintBalance({ lines, result }: { lines: BalanceLine[]; result: BalanceResult | null }) {
  const r = result ?? liveBalance(lines);
  return (
    <div className="no-break">
      <PrintTable head={['Category', 'Counts as', 'Quantity', 'UOM', 'Remarks']} num={[2]} rows={lines.map((l) => [l.categoryName, KINDS.find((k) => k.value === l.kind)?.label ?? l.kind, fmtQty(l.quantity), l.uom ?? '', l.remarks ?? ''])} />
      <table>
        <tbody>
          <tr><th>Total input</th><td className="num">{fmtQty(r.totalInput)}</td><th>Total output</th><td className="num">{fmtQty(r.totalOutput)}</td><th>Residue</th><td className="num">{fmtQty(r.residue)}</td></tr>
          <tr><th>Vapour loss</th><td className="num">{fmtQty(r.vapourLoss)}</td><th>Other loss</th><td className="num">{fmtQty(r.otherLoss)}</td><th>Difference</th><td className="num">{fmtQty(r.difference)}</td></tr>
        </tbody>
      </table>
      {!r.reconciled && r.warning && <div className="warn">WARNING: {r.warning}</div>}
    </div>
  );
}

export function PrintSignatures({ prepared, checked, approved, approvedAt, submittedBy, submittedAt }: { prepared: string | null; checked: string | null; approved: string | null; approvedAt: string | null; submittedBy?: string | null; submittedAt?: string | null }) {
  return (
    <table className="sign no-break" style={{ marginTop: 10 }}>
      <thead><tr><th>Prepared by</th><th>Submitted by</th><th>Checked by</th><th>Approved by</th></tr></thead>
      <tbody><tr><td>{prepared ?? ''}</td><td>{submittedBy ?? ''}{submittedAt ? ` · ${dtSys(submittedAt)}` : ''}</td><td>{checked ?? ''}</td><td>{approved ?? ''}{approvedAt ? ` · ${dtSys(approvedAt)}` : ''}</td></tr></tbody>
    </table>
  );
}
