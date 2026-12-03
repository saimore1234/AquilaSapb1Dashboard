import { useState } from 'react';
import { Link } from 'react-router-dom';
import { Activity, RefreshCw } from 'lucide-react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { useAuth } from '../../../context/AuthContext';
import { resolveRoute } from '../../../permissions/registry';
import { errorText } from '../api';
import { day, PageHeader, qty, useLoad } from '../shared';
import { mrp } from '../mrp/api';
import { capacity, stamp } from '../capacity/api';
import { loadEnvironment } from '../EnvironmentBanner';

const TONE: Record<string, string> = { Healthy: 'badge-success', Warning: 'badge-warning', Error: 'badge-danger', ok: 'text-ink-primary', warning: 'text-warning', error: 'text-danger' };

/** Operational health: SAP synchronisation, MRP calculations and approvals, hand-offs to PPC and capacity conflicts, with the retry actions. */
export default function PpcSystemStatus() {
  const toast = useToast();
  const { hasPermission } = useAuth();
  const mrpPage = resolveRoute('/ppc/mrp-runs');
  const mayRetry = !!mrpPage && hasPermission(mrpPage.module.key, mrpPage.page?.key, 'Edit');
  const status = useLoad(() => capacity.systemStatus(), 'system-status');
  const env = useLoad(() => loadEnvironment(), 'system-env');
  const [busy, setBusy] = useState(false);

  async function act(label: string, work: () => Promise<unknown>) {
    setBusy(true);
    try { await work(); toast.show({ variant: 'success', title: label }); }
    catch (err) { toast.show({ variant: 'error', title: `${label}: not done`, description: errorText(err) }); }
    finally { setBusy(false); status.reload(); }
  }

  if (status.error) return <div className="card"><ErrorState message={status.error} onRetry={status.reload} /></div>;
  if (!status.data) return <LoadingState />;
  const s = status.data;
  const state = s.sync.state;
  return (
    <div className="space-y-4" data-page="system-status">
      <PageHeader title="System Status" subtitle={<span className="inline-flex items-center gap-2"><Activity className="h-4 w-4" /> Planning system health <span className={TONE[s.health]} data-health={s.health}>{s.health}</span> · checked {stamp(s.checkedAt)}</span>}>
        <button className="btn-secondary" onClick={status.reload}><RefreshCw className="h-4 w-4" /> Refresh</button>
      </PageHeader>

      <section className="card space-y-2" data-section="environment">
        <h2 className="font-semibold text-ink-primary">Environment</h2>
        {env.error ? <ErrorState message={env.error} onRetry={env.reload} /> : !env.data ? <LoadingState /> : (
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4 text-sm">
            <div><div className="text-xs text-ink-tertiary">Application mode</div><div data-env="mode">{env.data.mode}</div></div>
            <div><div className="text-xs text-ink-tertiary">SAP company</div><div data-env="sap">{env.data.companyCode} · {env.data.sapCompanyDatabase ?? '—'} · <span className={env.data.sapReachable ? 'text-success' : 'text-danger'}>{env.data.sapReachable ? 'connected (read only)' : `not reachable ${env.data.sapError ?? ''}`}</span></div></div>
            <div><div className="text-xs text-ink-tertiary">Portal database</div><div data-env="portal">{env.data.portalDatabase ?? '—'} on {env.data.portalServer ?? '—'} · <span className={env.data.portalReachable ? 'text-success' : 'text-danger'}>{env.data.portalReachable ? 'connected' : 'not reachable'}</span></div></div>
            <div><div className="text-xs text-ink-tertiary">Migrations</div><div data-env="migrations">{env.data.missingMigrations.length === 0 ? 'All PPC migrations present (015–025)' : <span className="text-danger">Missing: {env.data.missingMigrations.join(', ')}</span>}</div></div>
            <div><div className="text-xs text-ink-tertiary">SAP posting</div><div data-env="posting">{env.data.sapPosting}</div></div>
            <div><div className="text-xs text-ink-tertiary">Work orders</div><div>{env.data.draftWorkOrders} draft · {env.data.releasedWorkOrders} released · {env.data.inProgressWorkOrders} in progress</div></div>
          </div>
        )}
      </section>

      <section className="card space-y-2" data-section="sync">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <h2 className="font-semibold text-ink-primary">SAP sales order synchronisation</h2>
          {mayRetry && <div className="flex gap-2">
            <button className="btn-secondary" disabled={busy} onClick={() => act('Sales orders read', () => mrp.sync())}>Synchronise now</button>
            <button className="btn-secondary" disabled={busy} onClick={() => act('Failed events retried', () => capacity.retryFailed())}>Retry failed events</button>
          </div>}
        </div>
        <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4 text-sm">
          <div><div className="text-xs text-ink-tertiary">Mode</div><div data-sync-mode>{s.sync.mode}{s.sync.enabled ? ` · every ${s.sync.intervalSeconds} s` : ''}</div></div>
          <div><div className="text-xs text-ink-tertiary">Last successful sync</div><div data-last-success>{stamp(s.sync.lastSuccessAt)}</div></div>
          <div><div className="text-xs text-ink-tertiary">Service state</div><div>{state?.running ? 'Running now' : state ? `Idle · next ${stamp(state.nextAttemptAt)}` : 'Not run since start'}</div></div>
          <div><div className="text-xs text-ink-tertiary">Consecutive failures</div><div className={state?.consecutiveFailures ? 'text-danger' : ''}>{state?.consecutiveFailures ?? 0}{state?.lastError ? ` · ${state.lastError}` : ''}</div></div>
        </div>
        <div className="overflow-x-auto"><table className="sheet" data-table="sync-runs"><thead><tr><th>Started</th><th>Trigger</th><th>By</th><th>Outcome</th><th>Read</th><th>New</th><th>Amended</th><th>Cancelled</th><th>Failed</th><th>Message</th></tr></thead>
          <tbody>{s.sync.recent.map((r) => <tr key={r.id} className="border-b border-border" data-run={r.runTrigger}><td className="px-3 py-1.5">{stamp(r.startedAt)}</td><td className="px-3">{r.runTrigger}</td><td className="px-3">{r.startedBy}</td>
            <td className="px-3"><span className={r.outcome === 'Success' ? 'badge-success' : r.outcome === 'Running' ? 'badge-info' : r.outcome === 'Partial' ? 'badge-warning' : 'badge-danger'}>{r.outcome}</span></td>
            <td className="px-3 tabular-nums">{r.seen}</td><td className="px-3 tabular-nums">{r.created}</td><td className="px-3 tabular-nums">{r.amended}</td><td className="px-3 tabular-nums">{r.cancelled}</td><td className="px-3 tabular-nums">{r.failedCount}</td><td className="px-3 text-xs">{r.message}</td></tr>)}
            {s.sync.recent.length === 0 && <tr><td colSpan={10} className="px-3 py-4 text-center text-sm text-ink-tertiary">No synchronisation has run yet.</td></tr>}</tbody></table></div>
      </section>

      <div className="grid gap-3 grid-cols-2 md:grid-cols-4" data-section="status-counts">
        {s.counts.map((c) => <div key={c.key} className="panel p-3" data-count={c.key}><div className="text-xs text-ink-tertiary">{c.label}</div><div className={`text-2xl font-semibold tabular-nums ${c.count > 0 ? TONE[c.severity] : ''}`}>{c.count}</div></div>)}
      </div>
      <div className="flex flex-wrap gap-3 text-sm"><Link className="text-brand-600 hover:underline" to="/ppc/mrp-runs?status=PendingReview">Pending MRP approvals</Link><Link className="text-brand-600 hover:underline" to="/ppc/capacity">Capacity planning</Link></div>

      {s.failedHandoffs.length > 0 && (
        <section className="card p-0 overflow-x-auto" data-section="failed-handoffs">
          <h2 className="font-semibold text-ink-primary px-4 py-3">Approved MRPs with work orders missing</h2>
          <table className="sheet"><thead><tr><th>MRP</th><th>Sales order</th><th>Why</th><th /></tr></thead>
            <tbody>{s.failedHandoffs.map((h) => <tr key={h.mrpId} className="border-b border-border"><td className="px-3 py-1.5"><Link className="text-brand-600 hover:underline" to={`/ppc/mrp-runs/${h.mrpId}`}>{h.number}</Link></td><td className="px-3">SO {h.salesOrderNum}</td><td className="px-3 text-xs">{h.message ?? '—'}</td>
              <td className="px-3">{mayRetry && <button className="btn-ghost !py-1" disabled={busy} onClick={() => act('Hand-off retried', () => mrp.handoff(h.mrpId))}>Retry hand-off</button>}</td></tr>)}</tbody></table>
        </section>
      )}
      {s.failedEvents.length > 0 && (
        <section className="card p-0 overflow-x-auto" data-section="failed-events">
          <h2 className="font-semibold text-ink-primary px-4 py-3">Sales order events that failed</h2>
          <table className="sheet"><thead><tr><th>Sales order (DocEntry)</th><th>Attempts</th><th>Last error</th><th>When</th></tr></thead>
            <tbody>{s.failedEvents.map((e, i) => <tr key={i} className="border-b border-border"><td className="px-3 py-1.5">{e.salesOrderEntry}</td><td className="px-3">{e.attempts}{e.attempts >= 5 ? ' (stopped)' : ''}</td><td className="px-3 text-xs">{e.message}</td><td className="px-3">{stamp(e.receivedAt)}</td></tr>)}</tbody></table>
        </section>
      )}
      {s.conflicts.length > 0 && (
        <section className="card p-0 overflow-x-auto" data-section="status-conflicts">
          <h2 className="font-semibold text-ink-primary px-4 py-3">Scheduling conflicts (next 14 days)</h2>
          <table className="sheet"><thead><tr><th>Workstation</th><th>Day</th><th>Conflict</th><th>Minutes</th><th>Work orders</th></tr></thead>
            <tbody>{s.conflicts.map((c, i) => <tr key={i} className="border-b border-border"><td className="px-3 py-1.5">{c.workstation}</td><td className="px-3">{day(c.date)}</td><td className="px-3">{c.kind}</td><td className="px-3 tabular-nums">{qty.format(c.minutes)}</td><td className="px-3">{c.workOrders.join(', ')}</td></tr>)}</tbody></table>
        </section>
      )}
    </div>
  );
}
