import { Fragment, useState } from 'react';
import { Link } from 'react-router-dom';
import { AlertTriangle, ChevronRight, Info } from 'lucide-react';
import { useAuth } from '../../../context/AuthContext';
import { DocLink, LinkedText } from './links';
import { StatusBadge } from './status';
import { fmt } from './table';

/** Breadcrumb trail: Manufacturing › section › document. */
export function Breadcrumbs({ trail }: { trail: { label: string; to?: string }[] }) {
  return (
    <nav aria-label="Breadcrumb" className="flex flex-wrap items-center gap-1 text-xs text-ink-tertiary">
      {[{ label: 'Manufacturing', to: '/ppc' }, ...trail].map((t, i, all) => (
        <Fragment key={`${t.label}-${i}`}>
          {i > 0 && <ChevronRight aria-hidden className="h-3 w-3" />}
          {t.to && i < all.length - 1 ? <Link to={t.to} className="hover:text-brand-600 hover:underline">{t.label}</Link> : <span className={i === all.length - 1 ? 'text-ink-secondary font-medium' : ''}>{t.label}</span>}
        </Fragment>
      ))}
    </nav>
  );
}

/** A list page title with breadcrumb and actions. */
export function ListHeader({ title, subtitle, section, sectionTo, children }: { title: string; subtitle?: React.ReactNode; section?: string; sectionTo?: string; children?: React.ReactNode }) {
  return (
    <div className="space-y-1">
      <Breadcrumbs trail={[...(section ? [{ label: section, to: sectionTo }] : []), { label: title }]} />
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div className="min-w-0">
          <h1 className="text-xl sm:text-2xl font-semibold text-ink-primary tracking-tight">{title}</h1>
          {subtitle && <p className="text-ink-secondary text-sm mt-0.5">{subtitle}</p>}
        </div>
        {children && <div className="flex flex-wrap items-center gap-2">{children}</div>}
      </div>
    </div>
  );
}

export interface HeaderFact { label: string; value: React.ReactNode }

/** The header of every document page: number, status, item, source documents, company, who made it and when, and the main actions. */
export function DocumentHeader({ kind, number, status, statusTitle, itemCode, itemName, facts = [], createdBy, createdAt, trail, actions, badges }: {
  kind: string; number: string; status: string | null | undefined; statusTitle?: string; itemCode?: string | null; itemName?: string | null; facts?: HeaderFact[];
  createdBy?: string | null; createdAt?: string | null; trail: { label: string; to?: string }[]; actions?: React.ReactNode; badges?: React.ReactNode;
}) {
  const auth = useAuth();
  const company = auth.user?.companyName || auth.user?.company;
  return (
    <header className="space-y-3">
      <Breadcrumbs trail={[...trail, { label: number }]} />
      <div className="panel p-4 sm:p-5 shadow-subtle">
        <div className="flex flex-wrap items-start justify-between gap-4">
          <div className="min-w-0 space-y-1.5">
            <div className="text-[11px] font-semibold uppercase tracking-wider text-ink-tertiary">{kind}</div>
            <div className="flex flex-wrap items-center gap-2.5">
              <h1 className="text-2xl font-semibold text-ink-primary tracking-tight" data-doc-number>{number}</h1>
              <StatusBadge status={status} title={statusTitle} />
              {badges}
            </div>
            {itemCode && (
              <p className="text-sm text-ink-secondary"><span className="font-medium text-ink-primary">{itemCode}</span>{itemName ? <span> · {itemName}</span> : null}</p>
            )}
          </div>
          {actions && <div className="flex flex-wrap items-center gap-2">{actions}</div>}
        </div>
        <dl className="mt-4 grid grid-cols-2 sm:grid-cols-3 lg:grid-cols-6 gap-x-6 gap-y-3 border-t border-border pt-3">
          {facts.map((f) => (
            <div key={f.label} className="min-w-0">
              <dt className="ctl-label !mb-0.5">{f.label}</dt>
              <dd className="text-sm text-ink-primary truncate">{f.value ?? '—'}</dd>
            </div>
          ))}
          {company && <div><dt className="ctl-label !mb-0.5">Company</dt><dd className="text-sm text-ink-primary truncate">{company}</dd></div>}
          {createdBy && <div><dt className="ctl-label !mb-0.5">Created by</dt><dd className="text-sm text-ink-primary truncate">{createdBy}</dd></div>}
          {createdAt && <div><dt className="ctl-label !mb-0.5">Created</dt><dd className="text-sm text-ink-primary">{fmt.dateTime(createdAt)}</dd></div>}
        </dl>
      </div>
    </header>
  );
}

type Tone = 'neutral' | 'brand' | 'info' | 'success' | 'warning' | 'danger';
const TONE_BAR: Record<Tone, string> = { neutral: 'bg-border-strong', brand: 'bg-brand-600', info: 'bg-info', success: 'bg-success', warning: 'bg-warning', danger: 'bg-danger' };

/** A KPI or summary tile. A tone only marks state (attention, done); it is a thin accent, never a coloured card. */
export function KpiCard({ label, value, unit, hint, tone = 'neutral', to, testKey, progress }: {
  label: string; value: React.ReactNode; unit?: string; hint?: string | null; tone?: Tone | string; to?: string | null; testKey?: string; progress?: number | null;
}) {
  const body = (
    <div className="panel relative h-full overflow-hidden px-3.5 py-3 transition-colors hover:border-border-strong" data-tile={testKey} title={hint ?? undefined}>
      <span aria-hidden className={`absolute left-0 top-0 h-full w-0.5 ${TONE_BAR[(tone as Tone) in TONE_BAR ? (tone as Tone) : 'neutral']}`} />
      <div className="text-[11px] font-medium uppercase tracking-wide text-ink-tertiary truncate">{label}</div>
      <div className="mt-1 flex items-baseline gap-1">
        <span className="text-xl font-semibold tabular-nums text-ink-primary" data-value={testKey}>{value}</span>
        {unit && <span className="text-xs text-ink-tertiary">{unit}</span>}
      </div>
      {progress != null && (
        <div className="mt-2 h-1.5 rounded-full bg-surface-tertiary" role="progressbar" aria-valuenow={Math.round(progress)} aria-valuemin={0} aria-valuemax={100}>
          <div className="h-1.5 rounded-full bg-brand-600" style={{ width: `${Math.max(0, Math.min(100, progress))}%` }} />
        </div>
      )}
      {hint && progress == null && <div className="mt-0.5 text-[11px] text-ink-tertiary truncate">{hint}</div>}
    </div>
  );
  return to ? <Link to={to} className="block focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-brand-500 rounded-lg">{body}</Link> : body;
}

export function KpiGrid({ children, cols = 6 }: { children: React.ReactNode; cols?: 4 | 5 | 6 }) {
  const c = { 4: 'lg:grid-cols-4', 5: 'lg:grid-cols-5', 6: 'lg:grid-cols-6' }[cols];
  return <div className={`grid gap-3 grid-cols-2 sm:grid-cols-3 ${c}`}>{children}</div>;
}

/** A titled panel. */
export function Section({ title, subtitle, actions, children, className = '', flush }: { title: string; subtitle?: React.ReactNode; actions?: React.ReactNode; children: React.ReactNode; className?: string; flush?: boolean }) {
  return (
    <section className={`panel shadow-subtle ${className}`} aria-label={title}>
      <header className="flex flex-wrap items-center justify-between gap-2 border-b border-border px-4 py-2.5">
        <div className="min-w-0">
          <h2 className="text-sm font-semibold text-ink-primary">{title}</h2>
          {subtitle && <p className="text-xs text-ink-tertiary">{subtitle}</p>}
        </div>
        {actions && <div className="flex flex-wrap items-center gap-2">{actions}</div>}
      </header>
      <div className={flush ? '' : 'p-4'}>{children}</div>
    </section>
  );
}

/** Label / value pairs in columns. Empty values are left out, so a document never shows fields that do not apply to it. */
export function InfoGrid({ items, cols = 3 }: { items: { label: string; value: React.ReactNode; hideEmpty?: boolean }[]; cols?: 2 | 3 | 4 }) {
  const shown = items.filter((i) => !(i.hideEmpty !== false && (i.value === null || i.value === undefined || i.value === '' || i.value === '—')));
  const c = { 2: 'sm:grid-cols-2', 3: 'sm:grid-cols-2 lg:grid-cols-3', 4: 'sm:grid-cols-2 lg:grid-cols-4' }[cols];
  if (shown.length === 0) return <p className="text-sm text-ink-tertiary">Nothing recorded.</p>;
  return (
    <dl className={`grid grid-cols-1 ${c} gap-x-8 gap-y-3`}>
      {shown.map((i) => (
        <div key={i.label} className="min-w-0 border-b border-border/60 pb-2">
          <dt className="text-xs text-ink-tertiary">{i.label}</dt>
          <dd className="text-sm text-ink-primary mt-0.5 break-words">{i.value}</dd>
        </div>
      ))}
    </dl>
  );
}

/** Tabs with the same look everywhere; the open tab can be kept in the URL by the caller. */
export function DocTabs({ tabs, active, onChange }: { tabs: { key: string; label: string; count?: number | null }[]; active: string; onChange: (key: string) => void }) {
  return (
    <div role="tablist" className="flex gap-0.5 border-b border-border overflow-x-auto no-scrollbar">
      {tabs.map((t) => (
        <button key={t.key} role="tab" type="button" aria-selected={t.key === active} onClick={() => onChange(t.key)} data-tab={t.key}
          className={`relative px-3 py-2.5 text-sm font-medium whitespace-nowrap transition-colors rounded-t-md focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-brand-500 ${t.key === active ? 'text-brand-700 dark:text-brand-300' : 'text-ink-secondary hover:text-ink-primary'}`}>
          {t.label}
          {t.count != null && <span className="ml-1.5 rounded-full bg-surface-tertiary px-1.5 py-0.5 text-[10px] tabular-nums text-ink-secondary">{t.count}</span>}
          {t.key === active && <span className="absolute inset-x-2 -bottom-px h-0.5 rounded-full bg-brand-600" />}
        </button>
      ))}
    </div>
  );
}

/** Related documents as link chips. */
export function RelatedDocs({ items }: { items: { number: string; kind: string; link?: string | null; status?: string | null }[] }) {
  if (items.length === 0) return <p className="text-sm text-ink-tertiary">No related documents.</p>;
  return (
    <ul className="divide-y divide-border">
      {items.map((r) => (
        <li key={`${r.kind}-${r.number}`} className="flex items-center justify-between gap-3 py-2">
          <div className="min-w-0">
            <div className="text-xs text-ink-tertiary">{r.kind}</div>
            <DocLink value={r.number} to={r.link ?? undefined} />
          </div>
          {r.status && <StatusBadge status={r.status} />}
        </li>
      ))}
    </ul>
  );
}

/** Activity / audit trail; document numbers in the text are links. */
export function ActivityList({ items, empty = 'No activity recorded.' }: { items: { at: string; who: string; action: string; detail?: string | null }[]; empty?: string }) {
  if (items.length === 0) return <p className="text-sm text-ink-tertiary">{empty}</p>;
  return (
    <ol className="relative space-y-3 border-l border-border pl-4">
      {items.map((a, i) => (
        <li key={i} className="relative">
          <span aria-hidden className="absolute -left-[1.3rem] top-1.5 h-2 w-2 rounded-full bg-brand-600 ring-2 ring-surface" />
          <div className="text-sm text-ink-primary"><span className="font-medium">{a.action.replace(/([a-z])([A-Z])/g, '$1 $2')}</span>{a.detail ? <span className="text-ink-secondary"> — <LinkedText text={a.detail} /></span> : null}</div>
          <div className="text-xs text-ink-tertiary">{a.who} · {fmt.dateTime(a.at)}</div>
        </li>
      ))}
    </ol>
  );
}

/** A plain-language warning or note bar. */
export function Notice({ tone = 'info', children }: { tone?: 'info' | 'warning' | 'danger'; children: React.ReactNode }) {
  const cls = tone === 'warning' ? 'bg-warning-bg text-warning border-warning/30' : tone === 'danger' ? 'bg-danger-bg text-danger border-danger/30' : 'bg-info-bg text-info border-info/30';
  const Icon = tone === 'info' ? Info : AlertTriangle;
  return <div role="note" className={`flex items-start gap-2 rounded-lg border px-3 py-2 text-sm ${cls}`}><Icon aria-hidden className="mt-0.5 h-4 w-4 shrink-0" /><div>{children}</div></div>;
}

export interface CostRow { label: string; planned?: number | null; actual?: number | null; note?: string }

/**
 * A cost summary with planned, actual and variance columns and a total row. A missing rate is shown as "—" with a warning, never as zero,
 * and the panel states that the figures are portal estimates, not SAP valuation.
 */
export function CostSummary({ title = 'Cost summary', rows, total, perUnit, warnings = [], showActual = true }: {
  title?: string; rows: CostRow[]; total?: CostRow; perUnit?: CostRow; warnings?: string[]; showActual?: boolean;
}) {
  const variance = (r: CostRow) => (r.planned != null && r.actual != null ? r.actual - r.planned : null);
  const line = (r: CostRow, strong = false) => (
    <tr key={r.label} className={strong ? 'is-total' : undefined}>
      <td>{r.label}{r.note && <div className="text-[11px] text-ink-tertiary font-normal">{r.note}</div>}</td>
      <td className="num">{fmt.money(r.planned)}</td>
      {showActual && <td className="num">{fmt.money(r.actual)}</td>}
      {showActual && <td className={`num ${(variance(r) ?? 0) > 0.005 ? 'text-danger' : (variance(r) ?? 0) < -0.005 ? 'text-success' : ''}`}>{variance(r) == null ? '—' : `${variance(r)! > 0 ? '+' : ''}${fmt.money(variance(r))}`}</td>}
    </tr>
  );
  return (
    <Section title={title} subtitle="Portal estimate from the saved BOM and workstation rates – not a SAP valuation or accounting posting." flush>
      {warnings.length > 0 && <div className="p-3 space-y-1.5">{warnings.map((w) => <Notice key={w} tone="warning">{w}</Notice>)}</div>}
      <div className="overflow-x-auto">
        <table className="sheet" data-table="cost">
          <thead><tr><th>Cost element</th><th className="num">Planned</th>{showActual && <><th className="num">Actual</th><th className="num">Variance</th></>}</tr></thead>
          <tbody>{rows.map((r) => line(r))}</tbody>
          {(total || perUnit) && <tfoot>{total && line(total, true)}{perUnit && line(perUnit, true)}</tfoot>}
        </table>
      </div>
    </Section>
  );
}

/** Confirmation dialog with an optional required reason. */
export function useConfirm() {
  const [state, setState] = useState<{ title: string; body?: string; reason?: boolean; danger?: boolean; resolve: (v: string | null) => void } | null>(null);
  const [text, setText] = useState('');
  const ask = (title: string, opts: { body?: string; reason?: boolean; danger?: boolean } = {}) =>
    new Promise<string | null>((resolve) => { setText(''); setState({ title, ...opts, resolve }); });
  const close = (v: string | null) => { state?.resolve(v); setState(null); };
  const dialog = state && (
    <div role="dialog" aria-modal="true" aria-labelledby="confirm-title" className="fixed inset-0 z-50 grid place-items-center bg-black/40 p-4" onKeyDown={(e) => e.key === 'Escape' && close(null)}>
      <form className="w-full max-w-md rounded-xl border border-border bg-surface p-5 shadow-popover space-y-3" onSubmit={(e) => { e.preventDefault(); if (!state.reason || text.trim()) close(text.trim() || ''); }}>
        <h2 id="confirm-title" className="font-semibold text-ink-primary">{state.title}</h2>
        {state.body && <p className="text-sm text-ink-secondary">{state.body}</p>}
        {state.reason && <label className="block"><span className="ctl-label">Reason (required)</span><textarea className="ctl w-full h-20 py-2" autoFocus maxLength={400} value={text} onChange={(e) => setText(e.target.value)} /></label>}
        <div className="flex justify-end gap-2">
          <button type="button" className="btn-secondary" onClick={() => close(null)}>Cancel</button>
          <button type="submit" className={state.danger ? 'btn-primary !bg-danger hover:!bg-danger/90' : 'btn-primary'} disabled={state.reason && !text.trim()} autoFocus={!state.reason}>Confirm</button>
        </div>
      </form>
    </div>
  );
  return { ask, dialog };
}
