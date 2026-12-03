import { useCallback, useEffect, useState } from 'react';
import { errorText } from './api';
import { StatusBadge } from './kit/status';

export const qty = new Intl.NumberFormat('en-IN', { maximumFractionDigits: 3 });
export const day = (iso: string | null | undefined) => (iso ? iso.slice(0, 10).split('-').reverse().join('-') : '—');
export const isoDay = (iso: string | null | undefined) => (iso ? iso.slice(0, 10) : '');

/** Date-only arithmetic in UTC so a browser time zone or daylight saving can never shift a day. */
export const toDayNumber = (iso: string) => Math.round(Date.UTC(+iso.slice(0, 4), +iso.slice(5, 7) - 1, +iso.slice(8, 10)) / 86_400_000);
export const fromDayNumber = (n: number) => new Date(n * 86_400_000).toISOString().slice(0, 10);
export const todayIso = () => {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
};

/** Loads on mount and whenever `key` changes; a slower, older answer never replaces a newer one. */
export function useLoad<T>(load: () => Promise<T>, key: string) {
  const [data, setData] = useState<T | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [round, setRound] = useState(0);

  useEffect(() => {
    let live = true;
    setLoading(true);
    setError(null);
    load()
      .then((d) => live && setData(d))
      .catch((err) => { if (live) { setData(null); setError(errorText(err)); } })
      .finally(() => live && setLoading(false));
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, round]);

  const reload = useCallback(() => setRound((n) => n + 1), []);
  return { data, error, loading, reload };
}

export function useDebounced<T>(value: T, ms = 350): T {
  const [settled, setSettled] = useState(value);
  useEffect(() => {
    const t = setTimeout(() => setSettled(value), ms);
    return () => clearTimeout(t);
  }, [value, ms]);
  return settled;
}

export function PageHeader({ title, subtitle, children }: { title: string; subtitle?: React.ReactNode; children?: React.ReactNode }) {
  return (
    <div className="flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 className="text-xl sm:text-2xl font-semibold text-ink-primary">{title}</h1>
        {subtitle && <p className="text-ink-secondary text-sm mt-0.5">{subtitle}</p>}
      </div>
      {children && <div className="flex flex-wrap items-center gap-2">{children}</div>}
    </div>
  );
}

export function Field({ label, children }: { label: string; children: React.ReactNode }) {
  return (
    <label className="block">
      <span className="ctl-label">{label}</span>
      {children}
    </label>
  );
}

const TONES: Record<string, string> = {
  Planned: 'badge-info', Released: 'badge-warning', Closed: 'badge-success', Cancelled: 'badge-neutral',
  Draft: 'badge-neutral', Planning: 'badge-info', Review: 'badge-warning', Approved: 'badge-success',
  Sufficient: 'badge-success', Make: 'badge-info', Buy: 'badge-warning',
  Proposed: 'badge-info', Rejected: 'badge-danger', Superseded: 'badge-neutral', Handled: 'badge-success',
  Urgent: 'badge-danger', High: 'badge-warning', Normal: 'badge-neutral', Low: 'badge-neutral'
};
/** Kept for existing callers; every status now renders through the one StatusBadge. */
export const Badge = ({ text }: { text: string }) => <StatusBadge status={text} />;
void TONES;

export function Note({ children, tone = 'info' }: { children: React.ReactNode; tone?: 'info' | 'warning' }) {
  return <div role="note" className={`rounded-lg px-3 py-2 text-sm ${tone === 'warning' ? 'bg-warning-bg text-warning' : 'bg-info-bg text-info'}`}>{children}</div>;
}
