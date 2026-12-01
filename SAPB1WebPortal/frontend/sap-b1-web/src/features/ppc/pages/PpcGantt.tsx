import { useMemo, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import Modal from '../../../components/ui/Modal';
import { EmptyState, ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc, type GanttBar } from '../api';
import { Badge, day, Field, fromDayNumber, isoDay, Note, PageHeader, qty, todayIso, toDayNumber, useDebounced, useLoad } from '../shared';

const ZOOM = { Day: 34, Week: 14, Month: 5 } as const;
const LABEL_WIDTH = 230;
const ROW = 30;
const GROUPS = {
  plan: { label: 'Plan / work orders', of: (b: GanttBar) => b.group },
  product: { label: 'Product', of: (b: GanttBar) => b.itemCode },
  unit: { label: 'Production unit', of: (b: GanttBar) => b.warehouse ?? 'No warehouse' },
  status: { label: 'Status', of: (b: GanttBar) => b.status }
};
const COLOURS: Record<string, string> = { Planned: '#3d60a5', Released: '#d08700', Draft: '#64748b', Planning: '#6d5bd0', Review: '#b45309', Approved: '#2e8b57' };
const PRIORITY: Record<string, string> = { Urgent: '#dc2626', High: '#f59e0b' };

type Change = { bar: GanttBar; start: string; end: string };

export default function PpcGantt() {
  const toast = useToast();
  const { canEdit } = usePermissions();
  const [range, setRange] = useState({ from: '', to: '' });
  const query = useDebounced(range);
  const { data, error, loading, reload } = useLoad(() => ppc.gantt(query), JSON.stringify(query));
  const [zoom, setZoom] = useState<keyof typeof ZOOM>('Week');
  const [groupBy, setGroupBy] = useState<keyof typeof GROUPS>('plan');
  const [search, setSearch] = useState('');
  const [show, setShow] = useState('');
  const [pending, setPending] = useState<Change | null>(null);
  const [undo, setUndo] = useState<{ planId: number; lineId: number; start: string; end: string; version: number; item: string } | null>(null);
  const [detail, setDetail] = useState<GanttBar | null>(null);
  const [saving, setSaving] = useState(false);
  const drag = useRef<{ bar: GanttBar; mode: 'move' | 'end'; x: number; moved: boolean } | null>(null);

  const px = ZOOM[zoom];
  const first = data ? toDayNumber(data.dateFrom) : 0;
  const days = data ? toDayNumber(data.dateTo) - first + 1 : 0;
  const width = days * px;
  const today = toDayNumber(todayIso()) - first;

  const groups = useMemo(() => {
    const term = search.trim().toLowerCase();
    const bars = (data?.bars ?? []).filter((b) => (!show || b.kind === show) && (!term || `${b.title} ${b.itemCode} ${b.itemName} ${b.salesOrder ?? ''}`.toLowerCase().includes(term)));
    const map = new Map<string, GanttBar[]>();
    for (const b of bars) map.set(GROUPS[groupBy].of(b), [...(map.get(GROUPS[groupBy].of(b)) ?? []), b]);
    return [...map];
  }, [data, groupBy, search, show]);

  const movable = (b: GanttBar) => canEdit && b.editable && !saving;
  const datesOf = (b: GanttBar) => (pending?.bar.id === b.id ? pending : { start: isoDay(b.start), end: isoDay(b.end) });

  /** Moves by whole days from where the bar was; resizing never lets the end pass before the start. */
  function propose(bar: GanttBar, mode: 'move' | 'end', delta: number) {
    const start = toDayNumber(bar.start) + (mode === 'move' ? delta : 0);
    const end = Math.max(start, toDayNumber(bar.end) + delta);
    if (start === toDayNumber(bar.start) && end === toDayNumber(bar.end)) setPending(null);
    else setPending({ bar, start: fromDayNumber(start), end: fromDayNumber(end) });
  }

  async function save(planId: number, lineId: number, start: string, end: string, version: number, previous: { start: string; end: string; item: string } | null) {
    setSaving(true);
    try {
      const result = await ppc.reschedule(planId, lineId, start, end, version);
      setUndo(previous ? { planId, lineId, start: previous.start, end: previous.end, version: result.version, item: previous.item } : null);
      toast.show({ variant: result.warnings.length ? 'warning' : 'success', title: 'Draft schedule saved', description: result.warnings.join(' ') || 'SAP was not changed.' });
    } catch (err) {
      setUndo(null);
      toast.show({ variant: 'error', title: 'Schedule not changed', description: errorText(err) });
    } finally {
      setPending(null);
      setSaving(false);
      reload();
    }
  }

  const months = useMemo(() => {
    const out: { label: string; left: number }[] = [];
    for (let i = 0; i < days; i++) {
      const iso = fromDayNumber(first + i);
      if (i === 0 || iso.endsWith('-01')) out.push({ label: new Date(`${iso}T00:00:00Z`).toLocaleDateString('en-GB', { month: 'short', year: '2-digit', timeZone: 'UTC' }), left: i * px });
    }
    return out;
  }, [first, days, px]);
  const ticks = useMemo(() => {
    const out: { label: string; left: number; weekend: boolean }[] = [];
    for (let i = 0; i < days; i++) {
      const weekday = new Date((first + i) * 86_400_000).getUTCDay();
      if (zoom === 'Day' || (zoom === 'Week' && weekday === 1)) out.push({ label: fromDayNumber(first + i).slice(8), left: i * px, weekend: weekday === 0 || weekday === 6 });
    }
    return out;
  }, [first, days, px, zoom]);

  return (
    <div className="space-y-3">
      <PageHeader title="Gantt Planning" subtitle="Draft plan bars can be moved or resized. SAP work orders are shown but locked. This is a plan, not a capacity-checked or optimised schedule." />
      <div className="panel p-3 flex flex-wrap items-end gap-3">
        <Field label="From"><input type="date" className="ctl" value={range.from} onChange={(e) => setRange((r) => ({ ...r, from: e.target.value }))} /></Field>
        <Field label="To"><input type="date" className="ctl" value={range.to} onChange={(e) => setRange((r) => ({ ...r, to: e.target.value }))} /></Field>
        <Field label="Group by"><select className="ctl" value={groupBy} onChange={(e) => setGroupBy(e.target.value as keyof typeof GROUPS)}>{Object.entries(GROUPS).map(([k, g]) => <option key={k} value={k}>{g.label}</option>)}</select></Field>
        <Field label="Show"><select className="ctl" value={show} onChange={(e) => setShow(e.target.value)}><option value="">Plans and SAP orders</option><option value="plan">Draft plans only</option><option value="sap">SAP work orders only</option></select></Field>
        <Field label="Search"><input className="ctl w-48" placeholder="Plan, item, sales order" value={search} onChange={(e) => setSearch(e.target.value)} /></Field>
        <div role="group" aria-label="Zoom" className="inline-flex rounded-md border border-border-strong overflow-hidden">
          {(Object.keys(ZOOM) as (keyof typeof ZOOM)[]).map((z) => <button key={z} aria-pressed={zoom === z} onClick={() => setZoom(z)} className={`h-9 px-3 text-sm ${zoom === z ? 'bg-brand-600 text-white' : 'bg-surface text-ink-secondary'}`}>{z}</button>)}
        </div>
      </div>

      {data?.plansNote && <Note tone="warning">{data.plansNote}</Note>}
      {data?.truncated && <Note tone="warning">Only 500 bars are shown. Narrow the dates.</Note>}
      {pending && (
        <div className="fixed bottom-4 left-1/2 -translate-x-1/2 z-50 w-[calc(100vw-2rem)] max-w-2xl bg-surface rounded-xl shadow-popover border border-border">
        <Note tone="warning">
          <div className="flex flex-wrap items-center justify-between gap-2" role="alertdialog" aria-label="Confirm schedule change">
            <span>{pending.bar.itemCode}: {day(pending.bar.start)} – {day(pending.bar.end)} → <strong>{day(pending.start)} – {day(pending.end)}</strong>
              {pending.bar.due && pending.end > isoDay(pending.bar.due) && <strong> · ends after the required date {day(pending.bar.due)}</strong>}</span>
            <span className="flex gap-2">
              <button className="btn-secondary btn-compact" onClick={() => setPending(null)}>Cancel</button>
              <button className="btn-primary btn-compact" disabled={saving} onClick={() => void save(pending.bar.planId!, pending.bar.lineId!, pending.start, pending.end, pending.bar.version!, { start: isoDay(pending.bar.start), end: isoDay(pending.bar.end), item: pending.bar.itemCode })}>Save change</button>
            </span>
          </div>
        </Note>
        </div>
      )}
      {undo && !pending && (
        <Note>
          <div className="flex flex-wrap items-center justify-between gap-2"><span>{undo.item} was rescheduled.</span>
            <button className="btn-secondary btn-compact" disabled={saving} onClick={() => void save(undo.planId, undo.lineId, undo.start, undo.end, undo.version, null)}>Undo</button></div>
        </Note>
      )}

      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : loading && !data ? <LoadingState /> : !groups.length ? <div className="card"><EmptyState message="Nothing is scheduled in this period." /></div> : (
        <div className="card p-0 overflow-auto max-h-[65vh]" data-testid="gantt">
          <div style={{ width: LABEL_WIDTH + width }} className="relative text-xs">
            <div className="sticky top-0 z-20 flex bg-surface border-b border-border h-10">
              <div className="sticky left-0 z-30 bg-surface border-r border-border px-3 flex items-center font-semibold" style={{ width: LABEL_WIDTH }}>{GROUPS[groupBy].label}</div>
              <div className="relative" style={{ width }}>
                {months.map((m) => <span key={m.left} className="absolute top-1 font-semibold text-ink-secondary whitespace-nowrap pl-1 border-l border-border-strong" style={{ left: m.left }}>{m.label}</span>)}
                {ticks.map((t) => <span key={t.left} className={`absolute bottom-0.5 pl-0.5 ${t.weekend ? 'text-ink-tertiary' : 'text-ink-secondary'}`} style={{ left: t.left }}>{t.label}</span>)}
              </div>
            </div>
            {today >= 0 && today < days && <div aria-hidden className="absolute z-10 top-10 bottom-0 w-px bg-danger pointer-events-none" style={{ left: LABEL_WIDTH + today * px + px / 2 }} title="Today" />}
            {groups.map(([group, bars]) => (
              <div key={group}>
                <div className="flex bg-surface-tertiary border-b border-border" style={{ height: 24 }}>
                  <div className="sticky left-0 z-[11] bg-surface-tertiary px-3 flex items-center font-semibold truncate" style={{ width: LABEL_WIDTH }} title={group}>{group} ({bars.length})</div>
                </div>
                {bars.map((b) => {
                  const dates = datesOf(b);
                  const left = (toDayNumber(dates.start) - first) * px;
                  const size = (toDayNumber(dates.end) - toDayNumber(dates.start) + 1) * px;
                  const due = b.due ? (toDayNumber(b.due) - first) * px + px : null;
                  const done = b.completed && b.quantity > 0 ? Math.min(100, (b.completed / b.quantity) * 100) : 0;
                  return (
                    <div key={b.id} className="flex border-b border-border" style={{ height: ROW }}>
                      <button className="sticky left-0 z-[11] bg-surface border-r border-border px-3 text-left truncate hover:underline" style={{ width: LABEL_WIDTH }} onClick={() => setDetail(b)} title={`${b.title} · ${b.itemName ?? b.itemCode}`}>
                        {b.warnings.length > 0 && <span className="text-danger" aria-label="Has warnings">⚠ </span>}{b.itemCode} <span className="text-ink-tertiary">{b.kind === 'sap' ? b.title : b.salesOrder ? `SO ${b.salesOrder}` : 'manual'}</span>
                      </button>
                      <div className="relative overflow-hidden" style={{ width }}>
                        <div
                          role="button" tabIndex={0} data-bar={b.id}
                          aria-label={`${b.itemCode}, ${b.status}, ${day(dates.start)} to ${day(dates.end)}${movable(b) ? '. Arrow keys move, shift with arrows changes the end, Enter saves.' : '. Locked.'}`}
                          title={`${b.title}\n${day(dates.start)} – ${day(dates.end)}\nRequired ${day(b.due)}${b.warnings.length ? `\n${b.warnings.join('\n')}` : ''}`}
                          className={`absolute top-1 rounded focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-brand-500 ${movable(b) ? 'cursor-grab touch-none' : 'cursor-pointer'} ${b.kind === 'sap' ? 'opacity-80' : ''} ${b.warnings.length ? 'ring-1 ring-danger' : ''}`}
                          style={{ left, width: Math.max(size, 4), height: ROW - 10, background: COLOURS[b.status] ?? '#64748b', borderLeft: PRIORITY[b.priority ?? ''] ? `4px solid ${PRIORITY[b.priority ?? '']}` : undefined }}
                          onPointerDown={(e) => {
                            if (!movable(b) || e.button !== 0) return;
                            const edge = e.currentTarget.getBoundingClientRect().right - e.clientX < 8;
                            drag.current = { bar: b, mode: edge ? 'end' : 'move', x: e.clientX, moved: false };
                            e.currentTarget.setPointerCapture(e.pointerId);
                          }}
                          onPointerMove={(e) => {
                            const d = drag.current;
                            if (!d || d.bar.id !== b.id) return;
                            const delta = Math.round((e.clientX - d.x) / px);
                            if (delta !== 0) d.moved = true;
                            if (d.moved) propose(d.bar, d.mode, delta);
                          }}
                          onPointerUp={() => { const d = drag.current; drag.current = null; if (!d?.moved) setDetail(b); }}
                          onPointerCancel={() => { drag.current = null; setPending(null); }}
                          onClick={() => { if (!movable(b)) setDetail(b); }}
                          onKeyDown={(e) => {
                            if (e.key === 'Escape') setPending(null);
                            else if (e.key === 'Enter') {
                              if (pending?.bar.id === b.id) void save(b.planId!, b.lineId!, pending.start, pending.end, b.version!, { start: isoDay(b.start), end: isoDay(b.end), item: b.itemCode });
                              else setDetail(b);
                            } else if (movable(b) && (e.key === 'ArrowLeft' || e.key === 'ArrowRight')) {
                              e.preventDefault();
                              const step = e.key === 'ArrowLeft' ? -1 : 1;
                              const now = datesOf(b);
                              const start = toDayNumber(now.start) + (e.shiftKey ? 0 : step);
                              const end = Math.max(start, toDayNumber(now.end) + step);
                              setPending({ bar: b, start: fromDayNumber(start), end: fromDayNumber(end) });
                            }
                          }}
                        >
                          {done > 0 && <div className="h-full bg-black/30 rounded-l" style={{ width: `${done}%` }} />}
                          {movable(b) && <span aria-hidden className="absolute right-0 top-0 bottom-0 w-2 cursor-ew-resize bg-white/40 rounded-r" />}
                        </div>
                        {due !== null && due >= 0 && due <= width && <span aria-hidden title={`Required ${day(b.due)}`} className="absolute top-2.5 h-2.5 w-2.5 rotate-45 bg-ink-primary pointer-events-none" style={{ left: due - 5 }} />}
                      </div>
                    </div>
                  );
                })}
              </div>
            ))}
          </div>
        </div>
      )}
      <p className="flex flex-wrap gap-3 text-xs text-ink-tertiary">
        {Object.entries(COLOURS).map(([k, c]) => <span key={k} className="inline-flex items-center gap-1"><span className="h-2.5 w-2.5 rounded-sm" style={{ background: c }} />{k}</span>)}
        <span>◆ required date</span><span className="text-danger">│ today</span><span>Left stripe: high or urgent priority</span>
      </p>

      <Modal open={!!detail} onClose={() => setDetail(null)} labelledBy="bar-detail">
        {detail && (
          <div className="p-4 space-y-2 text-sm overflow-y-auto">
            <h2 id="bar-detail" className="font-semibold text-ink-primary">{detail.itemCode} · {detail.itemName}</h2>
            <p><Badge text={detail.status} /> {detail.kind === 'sap' ? 'SAP work order (locked)' : detail.editable ? 'Draft plan line' : 'Plan line (locked in this status)'}</p>
            <dl className="grid grid-cols-2 gap-y-1">
              <dt className="text-ink-tertiary">Planned</dt><dd>{day(detail.start)} – {day(detail.end)}</dd>
              <dt className="text-ink-tertiary">Required</dt><dd>{day(detail.due)}</dd>
              <dt className="text-ink-tertiary">Quantity</dt><dd>{qty.format(detail.quantity)}{detail.completed !== null ? ` (completed ${qty.format(detail.completed)})` : ''}</dd>
              <dt className="text-ink-tertiary">Warehouse</dt><dd>{detail.warehouse ?? '—'}</dd>
              <dt className="text-ink-tertiary">Sales order</dt><dd>{detail.salesOrder ?? '—'}</dd>
              <dt className="text-ink-tertiary">Priority</dt><dd>{detail.priority ?? '—'}</dd>
            </dl>
            {detail.warnings.map((w) => <Note key={w} tone="warning">{w}</Note>)}
            <div className="flex justify-end gap-2 pt-2">
              <button className="btn-secondary" onClick={() => setDetail(null)}>Close</button>
              {detail.kind === 'sap'
                ? <Link className="btn-primary" to={`/production/orders/${detail.id.replace('sap-', '')}`}>Open work order</Link>
                : <Link className="btn-primary" to={`/ppc/plans/${detail.planId}`}>Open plan</Link>}
            </div>
          </div>
        )}
      </Modal>
    </div>
  );
}
