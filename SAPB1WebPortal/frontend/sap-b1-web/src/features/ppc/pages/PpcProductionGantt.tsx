import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { CalendarClock, ChevronLeft, ChevronRight, GripVertical, Loader2, RefreshCw, Wand2, Wrench } from 'lucide-react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { PageHeader, useLoad } from '../shared';
import { AutoScheduleDialog } from '../scheduling/AutoScheduleDialog';
import { OperationDrawer } from '../scheduling/OperationDrawer';
import { label, ScheduleDialog } from '../scheduling/ScheduleDialog';
import { hours, local, parse, scheduling, STATE_TONE, when, type BoardOperation, type BoardStation, type Change, type Preview } from '../scheduling/api';

type Scale = 'day' | 'week' | 'month';
type View = 'stations' | 'orders';
const PX_PER_HOUR: Record<Scale, number> = { day: 64, week: 14, month: 3 };
const LABEL_W = 248;
const BAR_H = 40;
const ROW_GAP = 4;
const STATUS_BG: Record<string, string> = {
  Ready: 'bg-brand-600', Waiting: 'bg-amber-500', 'In Progress': 'bg-sky-600', Paused: 'bg-violet-500', Completed: 'bg-emerald-600',
  Draft: 'bg-slate-500', 'On Hold': 'bg-slate-400', Blocked: 'bg-slate-400'
};
const STATUSES = Object.keys(STATUS_BG);
const DAY = 86_400_000;
const SNAP = 15 * 60_000;

const startOfDay = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate());
const addDays = (d: Date, n: number) => new Date(d.getFullYear(), d.getMonth(), d.getDate() + n);
const isoOf = (d: Date) => local(d).slice(0, 10);
const snap = (t: number) => new Date(Math.round(t / SNAP) * SNAP);
const hhmm = (s: string | null) => (s ? local(parse(s)).slice(11, 16) : '');

function range(scale: Scale, anchor: Date) {
  if (scale === 'day') return { from: startOfDay(anchor), to: addDays(startOfDay(anchor), 1) };
  if (scale === 'week') { const monday = addDays(startOfDay(anchor), -((anchor.getDay() + 6) % 7)); return { from: monday, to: addDays(monday, 7) }; }
  const first = new Date(anchor.getFullYear(), anchor.getMonth(), 1);
  return { from: first, to: new Date(anchor.getFullYear(), anchor.getMonth() + 1, 1) };
}

interface Drag { kind: 'move' | 'start' | 'end' | 'place'; op: BoardOperation; x0: number; y0: number; dx: number; cx: number; cy: number; moved: boolean; station: number | null; time: Date | null }

/** Stacks overlapping bars of one lane into sub-rows. */
function stack(ops: BoardOperation[]) {
  const ends: number[] = [];
  const at = new Map<number, number>();
  for (const o of [...ops].sort((a, b) => parse(a.start!).getTime() - parse(b.start!).getTime())) {
    const s = parse(o.start!).getTime();
    let i = ends.findIndex((e) => e <= s);
    if (i < 0) { i = ends.length; ends.push(0); }
    ends[i] = parse(o.end!).getTime();
    at.set(o.operationRowId, i);
  }
  return { at, rows: Math.max(1, ends.length) };
}

/**
 * Production Gantt: work orders and workstations on one timeline. Bars are dragged between machines and times, resized at either end,
 * and unscheduled operations are dropped onto a machine. Every drop is previewed by the server (compatibility, availability, capacity, maintenance,
 * shifts, dependencies, status) and saved only when the planner confirms; the server checks it again.
 */
export default function PpcProductionGantt() {
  const { canEdit } = usePermissions();
  const toast = useToast();
  const [params, setParams] = useSearchParams();
  const [scale, setScale] = useState<Scale>((params.get('scale') as Scale) || 'week');
  const [view, setView] = useState<View>((params.get('view') as View) || 'stations');
  const [anchor, setAnchor] = useState(() => (params.get('from') ? parse(params.get('from')!) : new Date()));
  const [round, setRound] = useState(0);
  const { from, to } = useMemo(() => range(scale, anchor), [scale, anchor]);
  const { data, error, loading, reload } = useLoad(() => scheduling.board(isoOf(from), isoOf(to)), `board:${isoOf(from)}:${isoOf(to)}:${round}`);
  const px = PX_PER_HOUR[scale];
  const width = ((to.getTime() - from.getTime()) / 3_600_000) * px;
  const x = useCallback((s: string | Date) => (((typeof s === 'string' ? parse(s) : s).getTime() - from.getTime()) / 3_600_000) * px, [from, px]);

  // filters
  const [search, setSearch] = useState('');
  const [workOrder, setWorkOrder] = useState('');
  const [item, setItem] = useState('');
  const [operation, setOperation] = useState('');
  const [station, setStation] = useState(params.get('workstation') ?? '');
  const [department, setDepartment] = useState(params.get('department') ?? '');
  const [status, setStatus] = useState(params.get('status') ?? '');
  const [priority, setPriority] = useState('');
  const [availability, setAvailability] = useState(params.get('availability') ?? '');
  const [conflictCode, setConflictCode] = useState(params.get('conflict') ?? '');
  const [showUnscheduled, setShowUnscheduled] = useState<boolean>(params.get('panel') !== 'hidden');
  const [showAvailability, setShowAvailability] = useState(false);
  const [showConflicts, setShowConflicts] = useState(false);
  const clear = () => { setSearch(''); setWorkOrder(''); setItem(''); setOperation(''); setStation(''); setDepartment(''); setStatus(''); setPriority(''); setAvailability(''); setConflictCode(''); setParams({}); };

  // interaction
  const [drag, setDrag] = useState<Drag | null>(null);
  const dragRef = useRef<Drag | null>(null);
  const [hover, setHover] = useState<{ op: BoardOperation; x: number; y: number } | null>(null);
  const [dialog, setDialog] = useState<{ change: Change; preview: Preview } | null>(null);
  const [drawer, setDrawer] = useState<number | null>(null);
  const [auto, setAuto] = useState(false);
  const [checking, setChecking] = useState(false);

  useEffect(() => {
    const next = new URLSearchParams(params);
    next.set('view', view); next.set('scale', scale); next.set('from', isoOf(anchor));
    setParams(next, { replace: true });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [view, scale, anchor]);

  const conflictOps = useMemo(() => new Set((data?.conflicts ?? []).filter((c) => c.severity === 'error' && c.operationRowId).map((c) => c.operationRowId!)), [data]);
  const conflictFor = useMemo(() => new Set((data?.conflicts ?? []).filter((c) => !conflictCode || c.code === conflictCode).map((c) => c.operationRowId)), [data, conflictCode]);

  const match = useCallback((o: BoardOperation) => {
    const q = search.trim().toLowerCase();
    if (q && !`${o.workOrderNumber} ${o.itemCode} ${o.itemName ?? ''} ${o.operationName} ${o.workstation}`.toLowerCase().includes(q)) return false;
    if (workOrder && o.workOrderNumber !== workOrder) return false;
    if (item && o.itemCode !== item) return false;
    if (operation && o.operationName !== operation) return false;
    if (station && String(o.workstationId) !== station) return false;
    if (department && String(o.departmentId ?? '') !== department) return false;
    if (status && o.status !== status) return false;
    if (priority && (o.priority ?? 'Normal') !== priority) return false;
    if (conflictCode && !conflictFor.has(o.operationRowId)) return false;
    return true;
  }, [search, workOrder, item, operation, station, department, status, priority, conflictCode, conflictFor]);

  const ops = useMemo(() => (data?.operations ?? []).filter(match), [data, match]);
  const unscheduled = useMemo(() => (data?.unscheduled ?? []).filter(match), [data, match]);
  const stations = useMemo(() => (data?.stations ?? []).filter((s) =>
    (!station || String(s.id) === station) && (!department || String(s.departmentId ?? '') === department)
    && (!availability || s.availability.state.toLowerCase().startsWith(availability.toLowerCase()) || (availability === 'available' && s.availability.state === 'Partially Available') || (availability === 'occupied' && s.availability.state === 'Overloaded'))), [data, station, department, availability]);
  const options = useMemo(() => {
    const all = [...(data?.operations ?? []), ...(data?.unscheduled ?? [])];
    const uniq = (f: (o: BoardOperation) => string) => [...new Set(all.map(f))].sort();
    return { orders: uniq((o) => o.workOrderNumber), items: uniq((o) => o.itemCode), operations: uniq((o) => o.operationName) };
  }, [data]);

  // ------------------------------------------------------------ drag and drop
  const laneAt = (cx: number, cy: number) => {
    const el = document.elementFromPoint(cx, cy)?.closest('[data-timeline]') as HTMLElement | null;
    if (!el) return { station: null as number | null, time: null as Date | null };
    const rect = el.getBoundingClientRect();
    const time = new Date(from.getTime() + ((cx - rect.left) / px) * 3_600_000);
    return { station: el.dataset.laneStation ? Number(el.dataset.laneStation) : el.dataset.rowStation ? Number(el.dataset.rowStation) : null, time };
  };

  const preview = async (change: Change) => {
    setChecking(true);
    try { setDialog({ change, preview: await scheduling.preview(change) }); } catch (err) { toast.show({ variant: 'error', title: 'Could not check the change', description: errorText(err) }); } finally { setChecking(false); }
  };

  const onMove = useCallback((e: PointerEvent) => {
    const d = dragRef.current;
    if (!d) return;
    const dx = e.clientX - d.x0;
    const moved = d.moved || Math.abs(dx) > 4 || Math.abs(e.clientY - d.y0) > 4;
    const lane = laneAt(e.clientX, e.clientY);
    const next = { ...d, dx, cx: e.clientX, cy: e.clientY, moved, station: lane.station, time: lane.time };
    dragRef.current = next;
    setDrag(next);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [from, px]);

  const onUp = useCallback(() => {
    window.removeEventListener('pointermove', onMove);
    const d = dragRef.current;
    dragRef.current = null;
    setDrag(null);
    if (!d) return;
    if (!d.moved) { setDrawer(d.op.operationRowId); return; }
    if (!canEdit || !d.op.editable) return;
    const op = d.op;
    const delta = (d.dx / px) * 3_600_000;
    const base = { operationRowId: op.operationRowId, version: op.workOrderVersion };
    if (d.kind === 'place') {
      if (d.station === null || !d.time) return;
      void preview({ ...base, workstationId: d.station, start: local(snap(d.time.getTime())), mode: 'exact' });
      return;
    }
    if (!op.start || !op.end) return;
    const s = parse(op.start).getTime();
    const e = parse(op.end).getTime();
    if (d.kind === 'move') {
      if (view === 'stations' && d.station === null) return;   // dropped outside the machine rows
      void preview({ ...base, workstationId: view === 'stations' ? d.station : op.workstationId, start: local(snap(s + delta)), mode: 'exact' });
    } else if (d.kind === 'start') {
      const ns = snap(s + delta);
      if (ns.getTime() >= e) return;
      void preview({ ...base, start: local(ns), end: local(new Date(e)), mode: 'exact' });
    } else {
      const ne = snap(e + delta);
      if (ne.getTime() <= s) return;
      void preview({ ...base, start: local(new Date(s)), end: local(ne), mode: 'exact' });
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [onMove, canEdit, px, view]);

  const begin = (e: React.PointerEvent, op: BoardOperation, kind: Drag['kind']) => {
    if (e.button !== 0) return;
    e.preventDefault();
    e.stopPropagation();
    setHover(null);
    const d: Drag = { kind, op, x0: e.clientX, y0: e.clientY, dx: 0, cx: e.clientX, cy: e.clientY, moved: false, station: op.workstationId, time: null };
    dragRef.current = d;
    setDrag(d);
    window.addEventListener('pointermove', onMove);
    window.addEventListener('pointerup', onUp, { once: true });
  };

  useEffect(() => () => window.removeEventListener('pointermove', onMove), [onMove]);

  const ghost = (op: BoardOperation) => {
    if (!drag || drag.op.operationRowId !== op.operationRowId || !drag.moved) return null;
    const delta = (drag.dx / px) * 3_600_000;
    if (drag.kind === 'place') {
      if (!drag.time) return null;
      const s = snap(drag.time.getTime());
      return { start: s, end: new Date(s.getTime() + op.minutes * 60_000), station: drag.station };
    }
    if (!op.start || !op.end) return null;
    const s = parse(op.start).getTime();
    const e = parse(op.end).getTime();
    if (drag.kind === 'move') return { start: snap(s + delta), end: snap(e + delta), station: view === 'stations' ? drag.station : op.workstationId };
    if (drag.kind === 'start') return { start: snap(s + delta), end: new Date(e), station: op.workstationId };
    return { start: new Date(s), end: snap(e + delta), station: op.workstationId };
  };
  const g = drag ? ghost(drag.op) : null;
  const validOn = (s: BoardStation, op: BoardOperation) => op.compatibleStationIds.includes(s.id) && s.status === 'Active' && s.maintenanceStatus !== 'Under maintenance';

  const saved = (p: Preview) => {
    setDialog(null);
    toast.show({ variant: 'success', title: `${p.workOrderNumber} step ${p.sequence} saved`, description: `${p.after.workstation} · ${when(p.after.start)} – ${when(p.after.end)}` });
    setRound((r) => r + 1);
  };

  if (loading && !data) return <LoadingState />;
  if (error || !data) return <div className="card"><ErrorState message={error ?? 'Could not load the schedule.'} onRetry={reload} /></div>;

  const days = Array.from({ length: Math.round((to.getTime() - from.getTime()) / DAY) }, (_, i) => addDays(from, i));
  const now = parse(data.now);
  const tick = scale === 'day' ? 1 : scale === 'week' ? 6 : 0;

  // ------------------------------------------------------------ rendering
  const bar = (op: BoardOperation, top: number, lane: 'station' | 'order') => {
    const left = Math.max(0, x(op.start!));
    const right = Math.min(width, x(op.end!));
    const w = Math.max(6, right - left);
    const dragging = drag?.moved && drag.op.operationRowId === op.operationRowId;
    const editable = canEdit && op.editable;
    return (
      <div key={`${lane}-${op.operationRowId}`} data-op={op.operationRowId} data-wo={op.workOrderNumber} data-seq={op.sequence} data-station={op.workstationId}
        role="button" tabIndex={0} aria-label={`${op.workOrderNumber} step ${op.sequence} ${op.operationName} on ${op.workstation}, ${when(op.start)} to ${when(op.end)}`}
        className={`absolute rounded-md text-white shadow-sm select-none overflow-hidden ${STATUS_BG[op.status] ?? 'bg-slate-500'} ${op.exact ? '' : 'border-2 border-dashed border-white/70'}
          ${conflictOps.has(op.operationRowId) ? 'ring-2 ring-red-500 ring-offset-1' : ''} ${editable ? 'cursor-grab active:cursor-grabbing' : 'cursor-pointer opacity-90'} ${dragging ? 'opacity-40' : ''}`}
        style={{ left, width: w, top, height: BAR_H, touchAction: 'none' }}
        onPointerDown={(e) => begin(e, op, 'move')}
        onKeyDown={(e) => { if (e.key === 'Enter') setDrawer(op.operationRowId); }}
        onMouseEnter={(e) => !drag && setHover({ op, x: e.clientX, y: e.clientY })} onMouseMove={(e) => !drag && setHover({ op, x: e.clientX, y: e.clientY })} onMouseLeave={() => setHover(null)}>
        {editable && <span data-handle="start" aria-hidden className="absolute left-0 top-0 bottom-0 w-2 cursor-ew-resize bg-white/0 hover:bg-white/40 z-10" onPointerDown={(e) => begin(e, op, 'start')} />}
        <div className="flex items-center gap-1 px-2 pt-0.5 text-[11px] font-semibold leading-4 whitespace-nowrap">
          {editable && w > 60 && <GripVertical className="h-3 w-3 shrink-0 opacity-70" />}
          <span className="truncate">{op.workOrderNumber} · {op.sequence} {op.operationName}</span>
        </div>
        <div className="px-2 text-[10px] leading-4 opacity-90 whitespace-nowrap truncate">
          {op.itemCode} · {lane === 'order' ? `${op.workstation} · ` : ''}{hhmm(op.start)}–{hhmm(op.end)} · {hours(op.minutes)} · {op.progress}% · {op.status}
        </div>
        <div className="absolute left-0 bottom-0 h-1 bg-white/70" style={{ width: `${Math.min(100, op.progress)}%` }} />
        {editable && <span data-handle="end" aria-hidden className="absolute right-0 top-0 bottom-0 w-2 cursor-ew-resize bg-white/0 hover:bg-white/40 z-10" onPointerDown={(e) => begin(e, op, 'end')} />}
      </div>
    );
  };

  const ghostBar = (top: number) => g && drag && (
    <div className={`absolute rounded-md border-2 border-dashed pointer-events-none ${drag.station !== null && (view === 'orders' || stations.some((s) => s.id === drag.station && validOn(s, drag.op))) ? 'border-emerald-500 bg-emerald-400/25' : 'border-red-500 bg-red-400/25'}`}
      style={{ left: x(g.start), width: Math.max(6, x(g.end) - x(g.start)), top, height: BAR_H }} data-ghost>
      <span className="px-1 text-[10px] font-semibold text-ink-primary">{local(g.start).slice(11, 16)}–{local(g.end).slice(11, 16)}</span>
    </div>
  );

  const background = (s: BoardStation | null, height: number) => (
    <>
      {s?.working.map((w, i) => <div key={i} className="absolute top-0 bg-surface" style={{ left: Math.max(0, x(w.start)), width: Math.max(0, Math.min(width, x(w.end)) - Math.max(0, x(w.start))), height }} />)}
      {days.map((d) => <div key={d.getTime()} className="absolute top-0 border-l border-border/70" style={{ left: x(d), height }} />)}
      {s?.maintenance.map((m) => (
        <div key={m.id} title={`${m.kind} maintenance ${when(m.startAt)} – ${when(m.endAt)}: ${m.reason}`} data-maintenance={m.id}
          className="absolute top-0 bg-[repeating-linear-gradient(45deg,rgba(249,115,22,0.35)_0,rgba(249,115,22,0.35)_4px,transparent_4px,transparent_8px)]"
          style={{ left: Math.max(0, x(m.startAt)), width: Math.max(2, Math.min(width, x(m.endAt)) - Math.max(0, x(m.startAt))), height }} />
      ))}
      {now >= from && now < to && <div className="absolute top-0 w-0.5 bg-red-500/80 z-[5]" style={{ left: x(now), height }} />}
    </>
  );

  const filters = (
    <div className="panel p-3 grid gap-2 text-xs sm:grid-cols-3 lg:grid-cols-6 xl:grid-cols-11 items-end" role="search" aria-label="Gantt filters">
      <label className="xl:col-span-2 text-ink-tertiary">Search<input className="ctl w-full block" aria-label="Search operations" placeholder="WO, item, operation, machine…" value={search} onChange={(e) => setSearch(e.target.value)} /></label>
      {([
        ['Work order', workOrder, setWorkOrder, options.orders.map((v) => [v, v])],
        ['Item', item, setItem, options.items.map((v) => [v, v])],
        ['Operation', operation, setOperation, options.operations.map((v) => [v, v])],
        ['Workstation', station, setStation, data.stations.map((s) => [String(s.id), s.name])],
        ['Department', department, setDepartment, data.departments.map((d) => [d.code, d.name ?? d.code])],
        ['Status', status, setStatus, STATUSES.map((v) => [v, v])],
        ['Priority', priority, setPriority, ['Urgent', 'High', 'Normal', 'Low'].map((v) => [v, v])],
        ['Availability', availability, setAvailability, ['Available', 'Partially Available', 'Occupied', 'Overloaded', 'Under Maintenance'].map((v) => [v, v])]
      ] as [string, string, (v: string) => void, string[][]][]).map(([name, value, set, list]) => (
        <label key={name} className="text-ink-tertiary">{name}
          <select className="ctl w-full block" aria-label={`Filter by ${name.toLowerCase()}`} value={value} onChange={(e) => set(e.target.value)}>
            <option value="">All</option>{list.map(([v, t]) => <option key={v} value={v}>{t}</option>)}
          </select>
        </label>
      ))}
      <button type="button" className="btn-secondary !py-1.5" onClick={clear}>Clear filters</button>
    </div>
  );

  const header = (
    <div className="flex sticky top-0 z-20 bg-surface-secondary border-b border-border" style={{ width: LABEL_W + width }}>
      <div className="sticky left-0 z-30 bg-surface-secondary shrink-0 px-3 py-1 text-xs font-medium text-ink-secondary flex items-end" style={{ width: LABEL_W }}>{view === 'stations' ? 'Workstation' : 'Work order / operation'}</div>
      <div className="relative h-11" style={{ width }}>
        {days.map((d) => (
          <div key={d.getTime()} className={`absolute top-0 h-5 border-l border-border px-1 text-[11px] font-medium truncate ${isoOf(d) === isoOf(now) ? 'text-brand-600' : 'text-ink-secondary'}`} style={{ left: x(d), width: 24 * px }}>
            {scale === 'month' ? d.getDate() : d.toLocaleDateString('en-GB', { weekday: 'short', day: '2-digit', month: 'short' })}
          </div>
        ))}
        {tick > 0 && days.flatMap((d) => Array.from({ length: 24 / tick }, (_, i) => new Date(d.getTime() + i * tick * 3_600_000))).map((t) => (
          <div key={t.getTime()} className="absolute top-5 h-6 border-l border-border/60 pl-0.5 text-[10px] text-ink-tertiary" style={{ left: x(t) }}>{String(t.getHours()).padStart(2, '0')}</div>
        ))}
      </div>
    </div>
  );

  const stationRows = stations.map((s) => {
    const mine = ops.filter((o) => o.workstationId === s.id);
    const { at, rows } = stack(mine);
    const height = rows * (BAR_H + ROW_GAP) + ROW_GAP;   // fixed while dragging, so the rows never shift under the pointer
    const target = drag?.moved && drag.station === s.id;
    const valid = target && validOn(s, drag!.op);
    return (
      <div key={s.id} className="flex border-b border-border" style={{ width: LABEL_W + width }} data-station-row={s.code}>
        <div className="sticky left-0 z-10 shrink-0 bg-surface px-3 py-1.5 border-r border-border" style={{ width: LABEL_W }}>
          <div className="flex items-center justify-between gap-1">
            <button type="button" className="text-sm font-medium text-ink-primary truncate hover:underline text-left" onClick={() => setStation(String(s.id))} title={`${s.code} · ${s.workstationType ?? ''}`}>{s.name}</button>
            <span className={`rounded px-1.5 text-[10px] whitespace-nowrap ${STATE_TONE[s.availability.state] ?? ''}`} data-station-state>{s.availability.state}</span>
          </div>
          <div className="text-[10px] text-ink-tertiary truncate">{s.code}{s.department ? ` · ${s.department}` : ''} · {s.availability.scheduledHours}/{s.availability.capacityHours} h · {s.availability.utilization}%</div>
          <div className="mt-0.5 h-1 rounded bg-surface-tertiary overflow-hidden"><div className={`h-full ${s.availability.utilization > 95 ? 'bg-red-500' : s.availability.utilization > 70 ? 'bg-amber-500' : 'bg-emerald-500'}`} style={{ width: `${Math.min(100, s.availability.utilization)}%` }} /></div>
        </div>
        <div data-timeline data-lane-station={s.id} data-station-code={s.code}
          className={`relative bg-surface-tertiary/70 ${target ? (valid ? 'outline outline-2 outline-emerald-500 -outline-offset-2' : 'outline outline-2 outline-red-500 -outline-offset-2') : ''}`}
          style={{ width, height }} aria-label={`${s.name} timeline`} data-drop={target ? (valid ? 'valid' : 'invalid') : undefined}>
          {background(s, height)}
          {mine.map((o) => bar(o, ROW_GAP + (at.get(o.operationRowId) ?? 0) * (BAR_H + ROW_GAP), 'station'))}
          {g && drag?.station === s.id && ghostBar(drag.op.workstationId === s.id && drag.kind !== 'place' ? ROW_GAP + (at.get(drag.op.operationRowId) ?? 0) * (BAR_H + ROW_GAP) : ROW_GAP)}
        </div>
      </div>
    );
  });

  const byOrder = new Map<number, BoardOperation[]>();
  for (const o of ops) byOrder.set(o.workOrderId, [...(byOrder.get(o.workOrderId) ?? []), o]);
  const orderRows = [...byOrder.values()].map((list) => {
    const head = list[0];
    return (
      <div key={head.workOrderId} className="border-b border-border" data-gantt-order={head.workOrderNumber}>
        <div className="flex bg-surface-secondary/60" style={{ width: LABEL_W + width }}>
          <div className="sticky left-0 z-10 shrink-0 bg-surface-secondary px-3 py-1 text-sm" style={{ width: LABEL_W }}>
            <Link className="font-medium text-brand-600 hover:underline" to={`/ppc/work-orders/${head.workOrderId}`}>{head.workOrderNumber}</Link>
            <span className="text-xs text-ink-tertiary"> · {head.itemCode} · {head.workOrderStatus}{head.dueDate ? ` · due ${when(head.dueDate).slice(0, 6)}` : ''}</span>
          </div>
        </div>
        {list.sort((a, b) => a.sequence - b.sequence).map((o) => (
          <div key={o.operationRowId} className="flex" style={{ width: LABEL_W + width }}>
            <div className="sticky left-0 z-10 shrink-0 bg-surface px-3 py-1 text-xs truncate border-r border-border" style={{ width: LABEL_W }} title={`${o.operationName} on ${o.workstation}`}>
              {o.sequence} {o.operationName} <span className="text-ink-tertiary">· {o.workstation}</span>
            </div>
            <div data-timeline data-row-station={o.workstationId} className="relative bg-surface-tertiary/50" style={{ width, height: BAR_H + 2 * ROW_GAP }}>
              {background(data.stations.find((s) => s.id === o.workstationId) ?? null, BAR_H + 2 * ROW_GAP)}
              {bar(o, ROW_GAP, 'order')}
              {g && drag?.op.operationRowId === o.operationRowId && drag.kind !== 'place' && ghostBar(ROW_GAP)}
            </div>
          </div>
        ))}
      </div>
    );
  });

  const errorsCount = data.conflicts.filter((c) => c.severity === 'error').length;

  return (
    <div className="space-y-3">
      <PageHeader title="Production Gantt" subtitle="Drag an operation to another machine or time, drag its edges to change the duration, or drop an unscheduled operation onto a machine. Every change is checked and confirmed before it is saved.">
        <div role="tablist" aria-label="Gantt view" className="panel p-1 flex">
          {(['stations', 'orders'] as const).map((v) => <button key={v} role="tab" aria-selected={view === v} className={`rounded-lg px-3 py-1 text-sm ${view === v ? 'bg-brand-600 text-white' : ''}`} onClick={() => setView(v)}>{v === 'orders' ? 'Work Orders' : 'Workstations'}</button>)}
        </div>
        <div role="tablist" aria-label="Time scale" className="panel p-1 flex">
          {(['day', 'week', 'month'] as const).map((v) => <button key={v} role="tab" aria-selected={scale === v} className={`rounded-lg px-3 py-1 text-sm capitalize ${scale === v ? 'bg-brand-600 text-white' : ''}`} onClick={() => setScale(v)}>{v}</button>)}
        </div>
        {canEdit && <button type="button" className="btn-primary inline-flex items-center gap-1" onClick={() => setAuto(true)}><Wand2 className="h-4 w-4" />Auto Schedule</button>}
        <button type="button" className={`btn-secondary inline-flex items-center gap-1 ${showAvailability ? 'ring-2 ring-brand-500' : ''}`} onClick={() => setShowAvailability((v) => !v)}><CalendarClock className="h-4 w-4" />View Availability</button>
        <Link className="btn-secondary inline-flex items-center gap-1" to="/ppc/workstation-calendar"><Wrench className="h-4 w-4" />Calendar & Maintenance</Link>
      </PageHeader>

      <div className="flex flex-wrap items-center gap-2">
        <button type="button" className="btn-secondary !px-2" aria-label="Previous period" onClick={() => setAnchor(scale === 'month' ? new Date(anchor.getFullYear(), anchor.getMonth() - 1, 1) : addDays(anchor, scale === 'day' ? -1 : -7))}><ChevronLeft className="h-4 w-4" /></button>
        <button type="button" className="btn-secondary" onClick={() => setAnchor(new Date())}>Today</button>
        <button type="button" className="btn-secondary !px-2" aria-label="Next period" onClick={() => setAnchor(scale === 'month' ? new Date(anchor.getFullYear(), anchor.getMonth() + 1, 1) : addDays(anchor, scale === 'day' ? 1 : 7))}><ChevronRight className="h-4 w-4" /></button>
        <input type="date" className="ctl" aria-label="Go to date" value={isoOf(anchor)} onChange={(e) => e.target.value && setAnchor(parse(e.target.value))} />
        <span className="text-sm font-medium text-ink-primary" data-period>{from.toLocaleDateString('en-GB', { day: '2-digit', month: 'short', year: 'numeric' })} – {addDays(to, -1).toLocaleDateString('en-GB', { day: '2-digit', month: 'short', year: 'numeric' })}</span>
        <button type="button" className="btn-ghost !px-2" aria-label="Refresh" onClick={() => setRound((r) => r + 1)}><RefreshCw className={`h-4 w-4 ${loading ? 'animate-spin' : ''}`} /></button>
        {(checking || loading) && <span className="inline-flex items-center gap-1 text-xs text-ink-tertiary" data-busy><Loader2 className="h-3.5 w-3.5 animate-spin" />{checking ? 'Checking the change…' : 'Loading…'}</span>}
        <span className="ml-auto flex flex-wrap gap-2 text-[11px] text-ink-secondary">
          {STATUSES.slice(0, 6).map((k) => <span key={k} className="inline-flex items-center gap-1"><span className={`inline-block h-2.5 w-2.5 rounded ${STATUS_BG[k]}`} />{k}</span>)}
          <span className="inline-flex items-center gap-1"><span className="inline-block h-2.5 w-4 rounded border-2 border-dashed border-slate-400" />Day plan only</span>
          <span className="inline-flex items-center gap-1"><span className="inline-block h-2.5 w-4 rounded bg-[repeating-linear-gradient(45deg,rgba(249,115,22,0.5)_0,rgba(249,115,22,0.5)_2px,transparent_2px,transparent_4px)]" />Maintenance</span>
        </span>
      </div>

      {filters}

      {data.conflicts.length > 0 && (
        <div role="alert" className={`rounded-lg px-3 py-2 text-sm ${errorsCount ? 'bg-danger-bg text-danger' : 'bg-amber-50 text-amber-900 dark:bg-amber-900/20 dark:text-amber-100'}`} data-section="conflicts">
          <button type="button" className="font-semibold" onClick={() => setShowConflicts((v) => !v)}>
            {data.conflicts.length} scheduling conflict{data.conflicts.length === 1 ? '' : 's'} ({errorsCount} to resolve) — {showConflicts ? 'hide' : 'show'}
          </button>
          <select className="ctl ml-2 !py-0.5 text-xs" aria-label="Filter by conflict" value={conflictCode} onChange={(e) => setConflictCode(e.target.value)}>
            <option value="">All operations</option>{[...new Set(data.conflicts.map((c) => c.code))].map((c) => <option key={c} value={c}>Only {label(c)}</option>)}
          </select>
          {showConflicts && <ul className="mt-1 list-disc pl-5 text-xs space-y-0.5">{data.conflicts.map((c, i) => (
            <li key={i}><b>{label(c.code)}:</b> {c.message} {c.resolution && <span className="opacity-80">{c.resolution}</span>} {c.operationRowId && <button type="button" className="underline" onClick={() => setDrawer(c.operationRowId)}>Open</button>}</li>
          ))}</ul>}
        </div>
      )}

      {showAvailability && (
        <section className="panel p-3" data-section="availability" aria-label="Machine availability">
          <h2 className="text-sm font-semibold text-ink-primary mb-2">Machine availability · {from.toLocaleDateString('en-GB')} – {addDays(to, -1).toLocaleDateString('en-GB')}</h2>
          <div className="sheet-wrap">
            <table className="sheet text-xs">
              <thead><tr><th>Machine</th><th>Department</th><th>State</th><th className="num">Shift capacity</th><th className="num">Scheduled</th><th className="num">Available</th><th className="num">Maintenance</th><th className="num">Utilization</th><th>Earliest free slot</th><th className="num">Running</th><th>Note</th></tr></thead>
              <tbody>{stations.map((s) => (
                <tr key={s.id} data-availability-row={s.code}>
                  <td>{s.name}</td><td>{s.department ?? '—'}</td><td><span className={`rounded px-1.5 py-0.5 ${STATE_TONE[s.availability.state] ?? ''}`}>{s.availability.state}</span></td>
                  <td className="num">{s.availability.capacityHours} h</td><td className="num">{s.availability.scheduledHours} h</td><td className="num">{s.availability.availableHours} h</td>
                  <td className="num">{s.availability.maintenanceHours} h</td><td className="num">{s.availability.utilization}%</td><td>{when(s.availability.earliestSlot)}</td><td className="num">{s.availability.runningOperations}</td><td>{s.availability.note ?? ''}</td>
                </tr>
              ))}</tbody>
            </table>
          </div>
        </section>
      )}

      {showUnscheduled && (
        <section className="panel p-3" data-section="unscheduled" aria-label="Unscheduled operations">
          <div className="flex items-center justify-between">
            <h2 className="text-sm font-semibold text-ink-primary">Unscheduled operations ({unscheduled.length})</h2>
            <button type="button" className="btn-ghost !py-0.5 text-xs" onClick={() => setShowUnscheduled(false)}>Hide</button>
          </div>
          <p className="text-xs text-ink-tertiary mb-2">{canEdit ? 'Drag an operation onto a machine row at the time it should start.' : 'Operations without planned dates.'}</p>
          {unscheduled.length === 0 ? <p className="text-xs text-ink-tertiary">Every operation in view has a schedule.</p> : (
            <div className="flex flex-wrap gap-2 max-h-40 overflow-y-auto">
              {unscheduled.map((o) => (
                <div key={o.operationRowId} data-unscheduled={o.operationRowId} data-wo={o.workOrderNumber} data-seq={o.sequence} role="button" tabIndex={0}
                  className={`rounded-md border border-border bg-surface px-2 py-1 text-xs select-none ${canEdit && o.editable ? 'cursor-grab' : 'cursor-pointer'} ${drag?.op.operationRowId === o.operationRowId && drag.moved ? 'opacity-40' : ''}`}
                  style={{ touchAction: 'none' }} onPointerDown={(e) => begin(e, o, 'place')} onKeyDown={(e) => e.key === 'Enter' && setDrawer(o.operationRowId)}
                  title={`${o.workOrderNumber} step ${o.sequence} ${o.operationName} · ${o.itemCode} · ${hours(o.minutes)} · default ${o.workstation}`}>
                  <b>{o.workOrderNumber}</b> · {o.sequence} {o.operationName}<div className="text-ink-tertiary">{o.itemCode} · {hours(o.minutes)} · {o.workstation}</div>
                </div>
              ))}
            </div>
          )}
        </section>
      )}
      {!showUnscheduled && <button type="button" className="btn-ghost text-xs" onClick={() => setShowUnscheduled(true)}>Show unscheduled operations ({unscheduled.length})</button>}

      <div className="card p-0 overflow-auto max-h-[72vh]" data-gantt={view}>
        <div style={{ width: LABEL_W + width }}>
          {header}
          {view === 'stations'
            ? (stationRows.length ? stationRows : <p className="p-6 text-sm text-ink-tertiary">No workstation matches the filters.</p>)
            : (orderRows.length ? orderRows : <p className="p-6 text-sm text-ink-tertiary">No scheduled operation in this period matches the filters.</p>)}
        </div>
      </div>
      <p className="text-xs text-ink-tertiary">White is working time from the shift calendar; grey is outside shifts, breaks and holidays. Bars with a red ring have a conflict. A dashed bar is planned by day only; moving it books exact machine time.</p>

      {drag?.kind === 'place' && drag.moved && (
        <div className="fixed z-50 pointer-events-none rounded-md bg-brand-600 px-2 py-1 text-xs text-white shadow-lg" style={{ left: drag.cx + 12, top: drag.cy + 12 }}>
          {drag.op.workOrderNumber} · {drag.op.sequence} {drag.op.operationName}{drag.time ? ` · ${local(snap(drag.time.getTime())).slice(11, 16)}` : ''}
        </div>
      )}
      {hover && !drag && (
        <div role="tooltip" className="fixed z-50 pointer-events-none w-72 rounded-lg border border-border bg-surface p-3 text-xs shadow-xl" style={{ left: Math.min(hover.x + 14, window.innerWidth - 300), top: hover.y + 14 }} data-tooltip>
          <div className="font-semibold text-ink-primary">{hover.op.workOrderNumber} · step {hover.op.sequence} {hover.op.operationName}</div>
          <dl className="mt-1 grid grid-cols-[6rem_1fr] gap-x-2 gap-y-0.5 text-ink-secondary">
            <dt>Item</dt><dd>{hover.op.itemCode}{hover.op.itemName ? ` · ${hover.op.itemName}` : ''}</dd>
            <dt>Workstation</dt><dd>{hover.op.workstation}</dd>
            <dt>Start</dt><dd>{when(hover.op.start)}</dd>
            <dt>End</dt><dd>{when(hover.op.end)}</dd>
            <dt>Duration</dt><dd>{hours(hover.op.minutes)} (routing {hours(hover.op.standardMinutes)})</dd>
            <dt>Progress</dt><dd>{hover.op.progress}% · {hover.op.completedQty} of {hover.op.quantity}</dd>
            <dt>Status</dt><dd>{hover.op.status}{hover.op.exact ? '' : ' · day plan'}</dd>
            <dt>Priority / due</dt><dd>{hover.op.priority ?? 'Normal'} · {when(hover.op.dueDate).slice(0, 6)}</dd>
            {hover.op.jobCardNumber && <><dt>Job card</dt><dd>{hover.op.jobCardNumber}</dd></>}
          </dl>
          {conflictOps.has(hover.op.operationRowId) && <div className="mt-1 text-danger">{data.conflicts.filter((c) => c.operationRowId === hover.op.operationRowId).map((c) => c.message).join(' ')}</div>}
        </div>
      )}

      {dialog && (
        <ScheduleDialog change={dialog.change} preview={dialog.preview} onClose={() => setDialog(null)} onSaved={saved}
          onPreview={async (change) => setDialog({ change, preview: await scheduling.preview(change) })}
          onRecommend={() => { const id = dialog.change.operationRowId; setDialog(null); setDrawer(id); }} />
      )}
      {drawer !== null && (
        <OperationDrawer operationRowId={drawer} stations={data.stations} canEdit={canEdit} round={round} onClose={() => setDrawer(null)}
          onChange={(change) => void preview(change)} onUnscheduled={() => { setDrawer(null); setRound((r) => r + 1); toast.show({ variant: 'success', title: 'Operation taken off the schedule' }); }} />
      )}
      {auto && <AutoScheduleDialog board={data} canEdit={canEdit} onClose={() => setAuto(false)} onSaved={(text) => { setAuto(false); setRound((r) => r + 1); toast.show({ variant: 'success', title: 'Schedule saved', description: text }); }} />}
    </div>
  );
}
