import { Link } from 'react-router-dom';
import { ArrowUpRight } from 'lucide-react';
import { EmptyState } from '../../../components/StateViews';
import { NeedsBackend, PreviewBar, ServicePage, useSamplePreview } from '../kit/parts';
import { ServiceStatusBadge } from '../kit/status';
import type { ServiceModuleSpec } from './modules';

/**
 * A Service screen that has no backend yet: states what it will do, links to the existing portal screens that already
 * cover part of it (so nothing is duplicated), and shows an honest empty table. No made-up rows.
 */
export default function ModulePage({ spec }: { spec: ServiceModuleSpec }) {
  const sample=false;
  return (
    <ServicePage title={spec.title} subtitle={spec.subtitle}>
      <p className="svc-preview">This section is awaiting integration. Use Service Calls for current visit records.</p>
      <div className="grid gap-4 lg:grid-cols-[minmax(0,1.6fr)_minmax(0,1fr)]">
        <section className="panel" aria-label={`${spec.title} list`}>
          <div className="overflow-x-auto">
            <table className="sheet" aria-label={`${spec.title} columns`}>
              <thead><tr>{spec.columns.map((c) => <th key={c}>{c}</th>)}</tr></thead>
              <tbody>
                {sample && spec.statuses.length > 0 && spec.statuses.slice(0, 3).map((s, i) => (
                  <tr key={s}>{spec.columns.map((c, ci) => <td key={c} className="text-ink-tertiary">{ci === spec.columns.length - 1 ? <ServiceStatusBadge status={s} compact /> : ci === 0 ? `Sample ${i + 1}` : '—'}</td>)}</tr>
                ))}
              </tbody>
            </table>
          </div>
          {!(sample && spec.statuses.length > 0) && <EmptyState message="Nothing to show yet" description="Records will appear here once the Service backend is connected." />}
        </section>
        <div className="space-y-4">
          <section className="panel p-4 space-y-2">
            <h2 className="text-sm font-semibold text-ink-primary">What this screen will do</h2>
            <ul className="list-disc pl-5 text-sm text-ink-secondary space-y-1">{spec.purpose.map((p) => <li key={p}>{p}</li>)}</ul>
          </section>
          {spec.existing.length > 0 && (
            <section className="panel p-4 space-y-2" aria-label="Already in the portal">
              <h2 className="text-sm font-semibold text-ink-primary">Already in the portal</h2>
              <ul className="divide-y divide-border">
                {spec.existing.map((e) => (
                  <li key={e.to} className="py-2">
                    <Link to={e.to} className="inline-flex items-center gap-1 text-sm font-medium text-brand-600 dark:text-brand-400 hover:underline">{e.label}<ArrowUpRight className="h-3.5 w-3.5" aria-hidden="true" /></Link>
                    <p className="text-xs text-ink-tertiary">{e.note}</p>
                  </li>
                ))}
              </ul>
            </section>
          )}
          <NeedsBackend><strong className="text-ink-primary">Backend still needed:</strong> {spec.needs.join(' · ')}.</NeedsBackend>
        </div>
      </div>
    </ServicePage>
  );
}

