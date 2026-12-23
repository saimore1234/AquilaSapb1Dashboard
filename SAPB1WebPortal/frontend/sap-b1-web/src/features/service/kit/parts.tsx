import { useEffect, useRef, useState, type ReactNode } from 'react';
import { Link } from 'react-router-dom';
import { ArrowUpRight, ChevronRight, FlaskConical, Info, X, type LucideIcon } from 'lucide-react';
import './service.css';
import { PageHeader } from '../../ppc/shared';

/** Keyboard focus ring shared by every clickable Service element (rows, chips, cards). */
export const FOCUS_RING = 'focus:outline-none focus-visible:ring-2 focus-visible:ring-brand-500 focus-visible:ring-offset-1 focus-visible:ring-offset-surface';

/** Sample data is OFF until a person switches it on, and the choice is kept for this browser tab only. */
export function useSamplePreview(): [boolean, (v: boolean) => void] {
  const [on, setOn] = useState(() => { try { return sessionStorage.getItem('service_sample_preview') === '1'; } catch { return false; } });
  const set = (v: boolean) => { setOn(v); try { sessionStorage.setItem('service_sample_preview', v ? '1' : '0'); } catch { /* storage unavailable: the choice just is not kept */ } };
  return [on, set];
}

export function Breadcrumbs({ trail }: { trail: { label: string; to?: string }[] }) {
  return (
    <nav aria-label="Breadcrumb" className="flex items-center gap-1 text-xs text-ink-secondary">
      <Link to="/" className="hover:text-ink-primary">Home</Link>
      {trail.map((t) => (
        <span key={t.label} className="flex items-center gap-1">
          <ChevronRight className="h-3 w-3" aria-hidden="true" />
          {t.to ? <Link to={t.to} className="hover:text-ink-primary">{t.label}</Link> : <span className="text-ink-secondary" aria-current="page">{t.label}</span>}
        </span>
      ))}
    </nav>
  );
}

/** Says plainly that a screen is a design preview and offers the sample-data switch. */
export function PreviewBar({ sample, onSample, backend }: { sample: boolean; onSample: (v: boolean) => void; backend: string }) {
  return (
    <div className="svc-preview" role="note">
      <div className="flex items-center gap-2" title={backend}>
        <FlaskConical className="h-4 w-4 shrink-0" aria-hidden="true" />
        <span><strong>Design preview.</strong> No live data. Changes aren't saved or sent.</span>
      </div>
      <label className="inline-flex items-center gap-2 cursor-pointer select-none font-medium">
        <input type="checkbox" className="h-4 w-4 accent-brand-600" checked={sample} onChange={(e) => onSample(e.target.checked)} />
        <span>Preview with sample data</span>
      </label>
    </div>
  );
}

export function ServicePage({ title, subtitle, trail, actions, children }: { title: string; subtitle?: ReactNode; trail?: string[]; actions?: ReactNode; children: ReactNode }) {
  return (
    <div className="service-ui space-y-4">
      <div className="space-y-1.5">
        <Breadcrumbs trail={[{ label: 'Service', to: '/service' }, ...(trail ?? []).map((t) => ({ label: t })), { label: title }]} />
        <PageHeader title={title} subtitle={subtitle}>{actions}</PageHeader>
      </div>
      {children}
    </div>
  );
}

const tones = {
  blue: 'bg-blue-50 text-blue-700 dark:bg-blue-950 dark:text-blue-300',
  red: 'bg-red-50 text-red-700 dark:bg-red-950 dark:text-red-300',
  amber: 'bg-amber-50 text-amber-800 dark:bg-amber-950 dark:text-amber-300',
  purple: 'bg-violet-50 text-violet-700 dark:bg-violet-950 dark:text-violet-300',
  green: 'bg-emerald-50 text-emerald-700 dark:bg-emerald-950 dark:text-emerald-300',
  slate: 'bg-slate-100 text-slate-700 dark:bg-slate-800 dark:text-slate-300'
};

export function KpiTile({ label, value, tone, icon: Icon, to }: {
  label: string; value: ReactNode; tone: keyof typeof tones; icon: LucideIcon; to?: string;
}) {
  const body = <>
    <div className="flex items-center gap-3">
      <span className={`rounded-lg p-2 ${tones[tone]}`}><Icon size={18} aria-hidden /></span>
      <span className="text-2xl font-semibold tabular-nums tracking-tight">{value}</span>
      {to && <ArrowUpRight size={14} className="ml-auto text-ink-secondary" aria-hidden />}
    </div>
    <p className="mt-2 text-[13px] font-medium text-ink-secondary">{label}</p>
  </>;
  return to ? <Link to={to} className="panel svc-metric">{body}</Link> : <div className="panel svc-metric">{body}</div>;
}

export interface AttentionItem { key: string; label: string; count: number; action: string; to?: string; icon: LucideIcon; severity: 'red' | 'amber' | 'orange'; hint: string }

const SEV = {
  red: 'border-l-red-500 text-red-700 dark:text-red-300',
  amber: 'border-l-amber-500 text-amber-700 dark:text-amber-300',
  orange: 'border-l-orange-500 text-orange-700 dark:text-orange-300'
};

/** "Needs your attention": every row says what is wrong, how many, and the next action. Rows with nothing to do are hidden. */
export function AttentionPanel({ items, sample }: { items: AttentionItem[]; sample: boolean }) {
  const [expanded, setExpanded] = useState(false);
  const shown = items.filter((i) => i.count > 0).sort((a, b) => Number(b.severity === 'red') - Number(a.severity === 'red'));
  return (
    <section className="panel" aria-label="Needs your attention">
      <div className="flex items-center justify-between px-4 py-2.5 border-b border-border">
        <h2 className="text-sm font-semibold text-ink-primary">Needs your attention</h2>
        {shown.length > 0 && <span className="text-xs text-ink-tertiary">{shown.length} item{shown.length === 1 ? '' : 's'}{sample ? ' · sample data' : ''}</span>}
      </div>
      {shown.length === 0 ? (
        <p className="px-4 py-8 text-center text-sm text-ink-secondary">
          {sample ? 'Nothing needs attention.' : 'Turn on sample data to explore alerts and follow-up actions.'}
        </p>
      ) : (
        <ul>
          {(expanded ? shown : shown.slice(0, 5)).map((i) => {
            const Icon = i.icon;
            return (
              <li key={i.key} className={`flex items-center gap-3 px-4 py-2.5 border-l-4 border-b border-b-border last:border-b-0 ${SEV[i.severity].split(' ')[0]}`}>
                <Icon className={`h-4 w-4 shrink-0 ${SEV[i.severity].split(' ').slice(1).join(' ')}`} aria-hidden="true" />
                <div className="min-w-0 flex-1">
                  <p className="text-sm text-ink-primary"><span className="font-semibold tabular-nums">{i.count}</span> {i.label}</p>
                  <p className="text-xs text-ink-secondary hidden sm:block">{i.hint}</p>
                </div>
                {i.to ? <Link to={i.to} className="btn-secondary !py-1 !px-2.5 text-xs whitespace-nowrap">{i.action}</Link> : <span className="text-xs text-ink-tertiary whitespace-nowrap" title="This action needs the Service backend">{i.action}</span>}
              </li>
            );
          })}
        </ul>
      )}
      {shown.length > 5 && <button type="button" className="svc-more" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}>
        {expanded ? 'Show fewer alerts' : `View all ${shown.length} alerts`}
      </button>}
    </section>
  );
}

/** Right-hand detail drawer. Closes with Escape, the close button or a click on the backdrop; full-width on a phone. */
export function SideDrawer({ open, title, onClose, children }: { open: boolean; title: string; onClose: () => void; children: ReactNode }) {
  const panel = useRef<HTMLElement>(null);
  useEffect(() => {
    if (!open) return;
    const opener = document.activeElement as HTMLElement | null;
    panel.current?.querySelector<HTMLElement>('button')?.focus();
    const h = (e: KeyboardEvent) => {
      if (e.key === 'Escape') { onClose(); return; }
      if (e.key !== 'Tab' || !panel.current) return;
      // keep Tab inside the open drawer
      const f = Array.from(panel.current.querySelectorAll<HTMLElement>('button:not([disabled]), a[href], input, [tabindex="0"]'));
      if (f.length === 0) return;
      const first = f[0], last = f[f.length - 1];
      if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
      else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
    };
    document.addEventListener('keydown', h);
    return () => { document.removeEventListener('keydown', h); opener?.focus?.(); };
  }, [open, onClose]);
  if (!open) return null;
  return (
    <div className="fixed inset-0 z-[80]">
      <div className="absolute inset-0 bg-slate-950/30" onClick={onClose} aria-hidden="true" />
      <aside ref={panel} role="dialog" aria-modal="true" aria-label={title} className="absolute right-0 top-0 h-full w-full sm:w-[26rem] bg-surface border-l border-border shadow-popover flex flex-col animate-fade-in">
        <header className="flex items-center justify-between gap-2 px-4 py-3 border-b border-border">
          <h2 className="text-sm font-semibold text-ink-primary truncate">{title}</h2>
          <button type="button" className={`btn-ghost !p-1.5 ${FOCUS_RING}`} aria-label="Close" onClick={onClose}><X className="h-4 w-4" /></button>
        </header>
        <div className="flex-1 overflow-y-auto p-4 pb-16 space-y-4">{children}</div>
      </aside>
    </div>
  );
}

export function NeedsBackend({ children }: { children: ReactNode }) {
  return (
    <div className="flex items-start gap-2 rounded-lg border border-dashed border-border-strong bg-surface-secondary px-3 py-2.5 text-xs text-ink-secondary">
      <Info className="h-4 w-4 shrink-0 mt-0.5 text-ink-tertiary" aria-hidden="true" />
      <div>{children}</div>
    </div>
  );
}
