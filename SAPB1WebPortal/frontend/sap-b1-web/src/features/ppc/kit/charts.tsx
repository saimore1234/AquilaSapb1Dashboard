import { useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { Table2, BarChart3 } from 'lucide-react';
import { Bar, BarChart, CartesianGrid, Cell, Legend, Line, LineChart, Pie, PieChart, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import { statusColor, statusLabel } from './status';
import { fmt } from './table';

/**
 * Charts of the manufacturing dashboards. Colours are the validated reference categorical palette (checked with the dataviz validator:
 * lightness, chroma, CVD and normal-vision separation pass; contrast warns, so every chart has a legend and a table view).
 * One value axis per chart, thin marks with rounded ends, recessive grid, a tooltip on every mark; a click opens the filtered list behind it.
 */
export const SERIES = ['#257de0', '#f47230', '#00b894', '#f2a600'];
const GRID = 'rgb(var(--border))';
const INK = 'rgb(var(--text-tertiary))';

export interface Point { label: string; value: number; value2?: number | null; link?: string | null; key?: string | null }

const axisDate = (v: string) => (/^\d{4}-\d{2}-\d{2}$/.test(v) ? fmt.date(v).slice(0, 6) : v.length > 12 ? `${v.slice(0, 11)}…` : v);

/** A chart panel: title, what it counts, a table view, and an empty state that says why there is nothing. */
export function ChartPanel({ title, subtitle, points, columns, empty, children, className = '' }: {
  title: string; subtitle?: string; points: Point[]; columns: [string, string?]; empty: string; children: React.ReactNode; className?: string;
}) {
  const [table, setTable] = useState(false);
  const navigate = useNavigate();
  const hasData = points.some((p) => p.value !== 0 || (p.value2 ?? 0) !== 0);
  return (
    <section className={`panel p-4 flex flex-col min-w-0 ${className}`} aria-label={title}>
      <header className="flex items-start justify-between gap-2 mb-3">
        <div className="min-w-0">
          <h2 className="text-sm font-semibold text-ink-primary">{title}</h2>
          {subtitle && <p className="text-xs text-ink-tertiary mt-0.5">{subtitle}</p>}
        </div>
        {hasData && (
          <button type="button" className="btn-ghost !p-1.5" onClick={() => setTable((t) => !t)} aria-label={table ? 'Show chart' : 'Show as table'} title={table ? 'Show chart' : 'Show as table'}>
            {table ? <BarChart3 className="h-4 w-4" /> : <Table2 className="h-4 w-4" />}
          </button>
        )}
      </header>
      {!hasData ? (
        <div className="flex-1 grid place-items-center min-h-[12rem] text-sm text-ink-tertiary text-center px-6">{empty}</div>
      ) : table ? (
        <div className="sheet-wrap max-h-64">
          <table className="sheet">
            <thead><tr><th>Label</th><th className="num">{columns[0]}</th>{columns[1] && <th className="num">{columns[1]}</th>}</tr></thead>
            <tbody>
              {points.map((p) => (
                <tr key={p.label} className={p.link ? 'is-link cursor-pointer' : undefined} onClick={() => p.link && navigate(p.link)}>
                  <td>{/^\d{4}-\d{2}-\d{2}$/.test(p.label) ? fmt.date(p.label) : statusLabel(p.label)}</td>
                  <td className="num">{fmt.qty(p.value)}</td>
                  {columns[1] && <td className="num">{fmt.qty(p.value2 ?? 0)}</td>}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <div className="h-60 min-w-0">{children}</div>
      )}
    </section>
  );
}

const tooltip = { contentStyle: { background: 'rgb(var(--surface))', border: '1px solid rgb(var(--border))', borderRadius: 8, fontSize: 12, color: 'rgb(var(--text-primary))' }, cursor: { fill: 'rgb(var(--surface-tertiary))', opacity: 0.6 } };

/** Bars, one series or two side by side (or stacked). Click a bar to open its list. */
export function BarsChart({ points, names, stacked, horizontal, unit = '', colors }: { points: Point[]; names: [string, string?]; stacked?: boolean; horizontal?: boolean; unit?: string; colors?: (p: Point) => string }) {
  const navigate = useNavigate();
  const two = names[1] !== undefined;
  const data = points.map((p) => ({ ...p, v1: p.value, v2: p.value2 ?? 0 }));
  const open = (d: { payload?: Point }) => d?.payload?.link && navigate(d.payload.link);
  const fmtValue = (v: number) => `${fmt.qty(v)}${unit}`;
  return (
    <ResponsiveContainer width="100%" height="100%">
      <BarChart data={data} layout={horizontal ? 'vertical' : 'horizontal'} margin={{ top: 4, right: 8, bottom: 0, left: horizontal ? 8 : -8 }} barGap={2} barCategoryGap={horizontal ? 6 : '22%'}>
        <CartesianGrid stroke={GRID} strokeDasharray="0" vertical={horizontal} horizontal={!horizontal} />
        {horizontal ? (
          <>
            <XAxis type="number" tick={{ fill: INK, fontSize: 11 }} axisLine={false} tickLine={false} tickFormatter={(v) => fmt.qty(v, 1)} />
            <YAxis type="category" dataKey="label" width={96} tick={{ fill: INK, fontSize: 11 }} axisLine={false} tickLine={false} tickFormatter={axisDate} />
          </>
        ) : (
          <>
            <XAxis dataKey="label" tick={{ fill: INK, fontSize: 11 }} axisLine={{ stroke: GRID }} tickLine={false} tickFormatter={axisDate} interval="preserveStartEnd" />
            <YAxis tick={{ fill: INK, fontSize: 11 }} axisLine={false} tickLine={false} tickFormatter={(v) => fmt.qty(v, 1)} width={48} />
          </>
        )}
        <Tooltip {...tooltip} formatter={(v: number, n: string) => [fmtValue(v), n]} labelFormatter={(l: string) => (/^\d{4}-\d{2}-\d{2}$/.test(l) ? fmt.date(l) : statusLabel(l))} />
        {two && <Legend iconType="circle" iconSize={8} wrapperStyle={{ fontSize: 12, color: 'rgb(var(--text-secondary))' }} />}
        <Bar dataKey="v1" name={names[0]} stackId={stacked ? 's' : undefined} fill={SERIES[0]} radius={stacked && two ? 0 : horizontal ? [0, 4, 4, 0] : [4, 4, 0, 0]} maxBarSize={28} cursor="pointer" onClick={open}
          stroke="rgb(var(--surface))" strokeWidth={stacked ? 1 : 0}>
          {colors && data.map((p) => <Cell key={p.label} fill={colors(p)} />)}
        </Bar>
        {two && <Bar dataKey="v2" name={names[1]} stackId={stacked ? 's' : undefined} fill={SERIES[1]} radius={horizontal ? [0, 4, 4, 0] : [4, 4, 0, 0]} maxBarSize={28} cursor="pointer" onClick={open} stroke="rgb(var(--surface))" strokeWidth={stacked ? 1 : 0} />}
      </BarChart>
    </ResponsiveContainer>
  );
}

/** Lines over days, one or two series on one axis. */
export function LinesChart({ points, names }: { points: Point[]; names: [string, string?] }) {
  const navigate = useNavigate();
  const data = points.map((p) => ({ ...p, v1: p.value, v2: p.value2 ?? 0 }));
  return (
    <ResponsiveContainer width="100%" height="100%">
      <LineChart data={data} margin={{ top: 6, right: 12, bottom: 0, left: -8 }} onClick={(e: { activePayload?: { payload: Point }[] }) => { const p = e?.activePayload?.[0]?.payload; if (p?.link) navigate(p.link); }}>
        <CartesianGrid stroke={GRID} vertical={false} />
        <XAxis dataKey="label" tick={{ fill: INK, fontSize: 11 }} axisLine={{ stroke: GRID }} tickLine={false} tickFormatter={axisDate} interval="preserveStartEnd" minTickGap={16} />
        <YAxis tick={{ fill: INK, fontSize: 11 }} axisLine={false} tickLine={false} width={48} tickFormatter={(v) => fmt.qty(v, 1)} />
        <Tooltip {...tooltip} cursor={{ stroke: INK, strokeDasharray: '3 3' }} formatter={(v: number, n: string) => [fmt.qty(v), n]} labelFormatter={(l: string) => fmt.date(l)} />
        {names[1] && <Legend iconType="plainline" wrapperStyle={{ fontSize: 12, color: 'rgb(var(--text-secondary))' }} />}
        <Line type="monotone" dataKey="v1" name={names[0]} stroke={SERIES[0]} strokeWidth={2} dot={false} activeDot={{ r: 4, stroke: 'rgb(var(--surface))', strokeWidth: 2 }} />
        {names[1] && <Line type="monotone" dataKey="v2" name={names[1]} stroke={SERIES[1]} strokeWidth={2} dot={false} activeDot={{ r: 4, stroke: 'rgb(var(--surface))', strokeWidth: 2 }} />}
      </LineChart>
    </ResponsiveContainer>
  );
}

/** Status share as a doughnut; slices use the status tones, with a legend and the total in the middle. */
export function StatusDonut({ points }: { points: Point[] }) {
  const navigate = useNavigate();
  const total = points.reduce((s, p) => s + p.value, 0);
  return (
    <div className="flex h-full items-center gap-4">
      <div className="relative h-full flex-1 min-w-0">
        <ResponsiveContainer width="100%" height="100%">
          <PieChart>
            <Pie data={points} dataKey="value" nameKey="label" innerRadius="58%" outerRadius="88%" paddingAngle={1} stroke="rgb(var(--surface))" strokeWidth={2} cursor="pointer"
              onClick={(d: { payload?: Point }) => d?.payload?.link && navigate(d.payload.link)}>
              {points.map((p) => <Cell key={p.label} fill={statusColor(p.key ?? p.label)} />)}
            </Pie>
            <Tooltip {...tooltip} formatter={(v: number, n: string) => [fmt.qty(v), statusLabel(n)]} />
          </PieChart>
        </ResponsiveContainer>
        <div className="pointer-events-none absolute inset-0 grid place-items-center text-center">
          <div><div className="text-2xl font-semibold tabular-nums text-ink-primary">{fmt.qty(total)}</div><div className="text-[11px] uppercase tracking-wide text-ink-tertiary">Total</div></div>
        </div>
      </div>
      <ul className="w-40 shrink-0 space-y-1.5 text-xs">
        {points.map((p) => (
          <li key={p.label}>
            <button type="button" className="flex w-full items-center gap-2 rounded px-1 py-0.5 hover:bg-surface-tertiary text-left" onClick={() => p.link && navigate(p.link)}>
              <span aria-hidden className="h-2.5 w-2.5 rounded-full shrink-0" style={{ background: statusColor(p.key ?? p.label) }} />
              <span className="flex-1 truncate text-ink-secondary">{statusLabel(p.label)}</span>
              <span className="tabular-nums text-ink-primary font-medium">{fmt.qty(p.value)}</span>
            </button>
          </li>
        ))}
      </ul>
    </div>
  );
}
