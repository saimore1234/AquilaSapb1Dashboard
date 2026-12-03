import { Fragment, useMemo, useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { CalendarDays, ChevronDown, ChevronRight, RefreshCw, Settings2 } from 'lucide-react';
import { EmptyState, ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { day, qty, useLoad } from '../shared';
import { DocumentHeader, KpiCard, KpiGrid, Section } from '../kit/document';
import { StatusBadge } from '../kit/status';
import { CalculationSteps } from '../kit/CalculationSteps';
import { REC_STATE_TEXT, recommendations, type RecLine, type RecSnapshot, type RecWeights } from '../mrp/recommendations';

const when = (iso: string | null | undefined) => (iso ? `${day(iso)} ${iso.slice(11, 16)}` : '—');
const hours = (h: number | null | undefined) => (h == null ? '—' : `${qty.format(h)} h`);
const score = (s: number | null | undefined) => (s == null ? 'unknown' : qty.format(s));
const calendarLink = (workstationId: number) => `/ppc/workstation-calendar?workstation=${workstationId}`;

/**
 * Machine recommendations of one MRP version: for every item it makes (the Make quantity only), each operation ranked over the machines that can do it.
 * Advisory: nothing on this page reserves a machine, creates a work order or writes to SAP. A manual choice is checked again by the server.
 */
export default function PpcMachineRecommendations() {
  const mrpId = Number(useParams().id);
  const toast = useToast();
  const { canEdit } = usePermissions();
  const loaded = useLoad(() => recommendations.forMrp(mrpId), `recs:${mrpId}`);
  const [fresh, setFresh] = useState<RecSnapshot | null>(null);
  const s = fresh && fresh.mrpId === mrpId ? fresh : loaded.data;
  const [busy, setBusy] = useState(false);
  const [open, setOpen] = useState<Set<number>>(new Set());
  const [filters, setFilters] = useState({ item: '', machine: '', workstation: '', status: '' });
  const [showHistory, setShowHistory] = useState(false);
  const [showWeights, setShowWeights] = useState(false);
  const history = useLoad(() => (showHistory ? recommendations.history(mrpId) : Promise.resolve(null)), `recs-history:${mrpId}:${showHistory}:${s?.id}`);

  async function run(label: string, work: () => Promise<RecSnapshot>) {
    setBusy(true);
    try {
      setFresh(await work());
      toast.show({ variant: 'success', title: label });
    } catch (err) {
      toast.show({ variant: 'error', title: `${label}: not done`, description: errorText(err) });
    } finally {
      setBusy(false);
    }
  }

  const lines = s?.lines ?? [];
  const machines = useMemo(() => [...new Set(lines.flatMap((l) => [l.recommended, l.selected, ...l.detail.candidates.map((c) => c.name)]).filter(Boolean) as string[])].sort(), [lines]);
  const workstations = useMemo(() => [...new Set(lines.map((l) => l.requiredWorkstation).filter(Boolean) as string[])].sort(), [lines]);
  const statuses = useMemo(() => [...new Set(lines.map((l) => l.status))], [lines]);
  const shown = lines.filter((l) =>
    (!filters.item || `${l.itemCode} ${l.itemName ?? ''}`.toLowerCase().includes(filters.item.toLowerCase()))
    && (!filters.machine || l.recommended === filters.machine || l.selected === filters.machine || l.detail.candidates.some((c) => c.name === filters.machine))
    && (!filters.workstation || l.requiredWorkstation === filters.workstation)
    && (!filters.status || l.status === filters.status));

  if (loaded.loading && !s) return <LoadingState />;
  if (loaded.error || !s) return <div className="card"><ErrorState message={loaded.error ?? 'MRP not found.'} onRetry={loaded.reload} /></div>;

  const toggle = (id: number) => setOpen((o) => { const n = new Set(o); if (n.has(id)) n.delete(id); else n.add(id); return n; });
  const current = s.versionNo === s.currentVersionNo;
  const evaluated = s.state !== 'NotEvaluated';

  return (
    <div className="space-y-4" data-page="machine-recommendations" data-state={s.state}>
      <DocumentHeader kind="Machine recommendations · MRP preview" number={`${s.mrpNumber} v${s.versionNo}`} status={s.state} statusTitle={REC_STATE_TEXT[s.state]}
        trail={[{ label: 'MRP Runs', to: '/ppc/mrp-runs' }, { label: s.mrpNumber, to: `/ppc/mrp-runs/${mrpId}` }]}
        badges={<StatusBadge status={s.versionStatus} />}
        actions={<>
          <Link className="btn-secondary" to={`/ppc/mrp-runs/${mrpId}`}>Back to MRP</Link>
          {canEdit && current && <button className="btn-primary inline-flex items-center gap-1.5" disabled={busy} data-action="recalculate"
            onClick={() => void run(evaluated ? 'Recommendations recalculated' : 'Recommendations calculated', () => recommendations.calculate(mrpId, evaluated))}>
            <RefreshCw className={`h-4 w-4 ${busy ? 'animate-spin' : ''}`} />{evaluated ? 'Recalculate' : 'Calculate recommendations'}</button>}
        </>}
        facts={[
          { label: 'MRP run ID', value: s.mrpNumber },
          { label: 'Sales order', value: s.salesOrderNum ? `SO ${s.salesOrderNum}` : '—' },
          { label: 'Customer', value: s.customer },
          { label: 'Calculated', value: s.calculatedAt ? `${when(s.calculatedAt)} · ${s.calculatedBy}` : 'not yet' },
          { label: 'Trigger', value: s.trigger === 'SalesOrder' ? 'Sales order (preliminary)' : s.trigger ?? '—' },
          { label: 'Planning horizon', value: s.horizonFrom ? `${day(s.horizonFrom)} → ${day(s.horizonTo)}` : '—' },
          { label: 'Total make qty', value: <span data-fact="make">{qty.format(s.totalMakeQty)}</span> },
          { label: 'Total buy qty', value: <span data-fact="buy">{qty.format(s.totalBuyQty)}</span> },
          { label: 'Operations', value: <span data-fact="operations">{s.totalOperations}</span> },
          { label: 'Machines evaluated', value: <span data-fact="machines">{s.machinesEvaluated}</span> },
          { label: 'Unassigned operations', value: <span data-fact="unassigned">{s.unassigned}</span> }
        ]} />

      <p className="text-xs text-ink-tertiary" data-note>{s.note}</p>

      {!current && <div role="status" className="rounded-lg px-3 py-2 text-sm bg-warning-bg text-warning">This is version {s.versionNo}; the MRP is now at version {s.currentVersionNo}. Open the current version to recalculate.</div>}
      {s.state === 'Stale' && (
        <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-warning-bg text-warning" data-section="stale">
          <b>Recalculation required.</b> What this calculation was based on has changed:
          <ul className="list-disc pl-5">{s.staleReasons.map((r) => <li key={r}>{r}</li>)}</ul>
        </div>
      )}

      {!evaluated ? (
        <div className="panel p-6"><EmptyState message="Machine recommendations have not been calculated for this MRP version yet." description={canEdit ? 'Calculate them to see the recommended and alternative machines. Nothing is reserved.' : 'A planner can calculate them.'} /></div>
      ) : <>
        <KpiGrid cols={6}>
          <KpiCard label="Recommended machines" value={s.counts.recommended} tone="success" testKey="recommended" hint="Operations with a recommended machine" />
          <KpiCard label="Alternative machines" value={s.counts.alternatives} tone="info" testKey="alternatives" hint="Eligible machines ranked lower" />
          <KpiCard label="Capacity conflicts" value={s.counts.capacityConflicts} tone={s.counts.capacityConflicts ? 'danger' : 'neutral'} testKey="conflicts" hint="No free time before the due date or in the horizon" />
          <KpiCard label="No suitable machine" value={s.counts.noSuitableMachine} tone={s.counts.noSuitableMachine ? 'danger' : 'neutral'} testKey="nomachine" hint="Every compatible machine is excluded" />
          <KpiCard label="Material readiness issues" value={s.counts.materialIssues} tone={s.counts.materialIssues ? 'warning' : 'neutral'} testKey="material" hint="Shown beside the machine; never a reason to reject it" />
          <KpiCard label="Manual selection required" value={s.counts.manualSelectionRequired} tone={s.counts.manualSelectionRequired ? 'warning' : 'neutral'} testKey="manual" hint="No BOM operations or routing, or a manual choice no longer valid" />
        </KpiGrid>

        <Section title="Operations and machines" subtitle="Each operation of every item to make, ranked over the machines that can do it. Expand a row for the alternatives and the calculation." flush
          actions={<span className="text-xs text-ink-tertiary">{shown.length} of {lines.length}</span>}>
          <div className="flex flex-wrap items-end gap-2 border-b border-border px-4 py-3" data-section="filters">
            <label className="text-xs text-ink-secondary">Item<input className="ctl block w-44" placeholder="Code or name" value={filters.item} onChange={(e) => setFilters({ ...filters, item: e.target.value })} aria-label="Filter by item" /></label>
            <label className="text-xs text-ink-secondary">Machine<select className="ctl block w-44" value={filters.machine} onChange={(e) => setFilters({ ...filters, machine: e.target.value })} aria-label="Filter by machine"><option value="">All</option>{machines.map((m) => <option key={m}>{m}</option>)}</select></label>
            <label className="text-xs text-ink-secondary">Workstation<select className="ctl block w-44" value={filters.workstation} onChange={(e) => setFilters({ ...filters, workstation: e.target.value })} aria-label="Filter by workstation"><option value="">All</option>{workstations.map((m) => <option key={m}>{m}</option>)}</select></label>
            <label className="text-xs text-ink-secondary">Status<select className="ctl block w-52" value={filters.status} onChange={(e) => setFilters({ ...filters, status: e.target.value })} aria-label="Filter by status"><option value="">All</option>{statuses.map((m) => <option key={m} value={m}>{m.replace(/([a-z])([A-Z])/g, '$1 $2')}</option>)}</select></label>
            {Object.values(filters).some(Boolean) && <button className="btn-ghost" onClick={() => setFilters({ item: '', machine: '', workstation: '', status: '' })}>Clear filters</button>}
          </div>
          {shown.length === 0 ? <div className="p-6"><EmptyState message={lines.length ? 'No operation matches the filters.' : 'Nothing to make in this MRP version.'} /></div> : (
            <div className="overflow-x-auto">
              <table className="sheet min-w-[1700px]" data-table="recommendations">
                <thead><tr>
                  <th className="w-8" /><th>Item</th><th>BOM</th><th className="text-right">WO qty</th><th>Operation</th><th className="text-right">Seq</th><th>Required workstation</th>
                  <th>Recommended machine</th><th>Alternatives</th><th className="text-right">Required</th><th className="text-right">Available</th><th>Planned start</th><th>Planned end</th>
                  <th>Material</th><th>Machine</th><th className="text-right">Score</th><th>Status</th><th className="min-w-[260px]">Explanation</th>
                </tr></thead>
                <tbody>
                  {shown.map((l) => (
                    <Fragment key={l.id}>
                      <tr className="border-b border-border align-top" data-line={`${l.itemCode}:${l.operationSeq}`} data-status={l.status}>
                        <td><button className="btn-ghost !p-1" aria-label={open.has(l.id) ? 'Hide details' : 'Show details'} aria-expanded={open.has(l.id)} onClick={() => toggle(l.id)}>
                          {open.has(l.id) ? <ChevronDown className="h-4 w-4" /> : <ChevronRight className="h-4 w-4" />}</button></td>
                        <td><span className="font-medium">{l.itemCode}</span><div className="text-xs text-ink-tertiary">{l.itemName}{l.level > 0 ? ` · level ${l.level}` : ''}</div></td>
                        <td className="text-xs">{l.bomRef ? `${l.bomSource} ${l.bomRef}${l.bomVersion ? ` v${l.bomVersion}` : ''}` : '—'}</td>
                        <td className="text-right tabular-nums">{qty.format(l.makeQty)}</td>
                        <td>{l.operationName ?? '—'}</td>
                        <td className="text-right tabular-nums">{l.operationSeq || '—'}</td>
                        <td>{l.requiredWorkstation ?? '—'}</td>
                        <td data-cell="machine">
                          {l.selectionMode === 'Manual' && l.selected
                            ? <><span className="font-medium">{l.selected}</span> <StatusBadge status="Manual" title={`Chosen by ${l.selectedBy}: ${l.selectionReason ?? ''}`} /><div className="text-xs text-ink-tertiary">recommended: {l.recommended ?? '—'}</div></>
                            : <span className="font-medium">{l.recommended ?? '—'}</span>}
                        </td>
                        <td className="text-xs" data-cell="alternatives">{l.detail.candidates.filter((c) => c.workstationId !== (l.selectedWorkstationId ?? l.recommendedWorkstationId)).map((c) => c.name).join(', ') || '—'}</td>
                        <td className="text-right tabular-nums">{hours(l.requiredHours)}</td>
                        <td className="text-right tabular-nums">{hours(l.availableHours)}</td>
                        <td className="whitespace-nowrap">{when(l.plannedStart)}</td>
                        <td className="whitespace-nowrap">{when(l.plannedEnd)}</td>
                        <td><StatusBadge status={l.materialStatus} /></td>
                        <td><StatusBadge status={l.machineStatus} /></td>
                        <td className="text-right tabular-nums" data-cell="score">{score(l.score)}</td>
                        <td><StatusBadge status={l.status} title={l.scheduledOn} /></td>
                        <td className="text-xs text-ink-secondary">{l.detail.explanation[0] ?? l.detail.warnings[0] ?? '—'}</td>
                      </tr>
                      {open.has(l.id) && <tr className="border-b border-border bg-surface-secondary/40"><td colSpan={18} className="p-0"><LineDetail line={l} snapshot={s} canEdit={canEdit && current && s.state !== 'Superseded'} busy={busy}
                        onSelect={(ws, reason) => run('Machine choice saved', () => recommendations.select(l.id, ws, reason, l.version))} /></td></tr>}
                    </Fragment>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </Section>

        {s.notPlanned.length > 0 && (
          <Section title="Not recommended" subtitle="Bought, excluded or subcontracted items, and items whose BOM or routing must be set up first. No machine is recommended for them." flush>
            <div className="overflow-x-auto"><table className="sheet" data-table="not-planned">
              <thead><tr><th>Item</th><th className="text-right">Net</th><th className="text-right">Make</th><th className="text-right">Buy</th><th>Reason</th></tr></thead>
              <tbody>{s.notPlanned.map((n) => <tr key={`${n.itemCode}-${n.reason}`} className="border-b border-border" data-not-planned={n.itemCode}><td><span className="font-medium">{n.itemCode}</span><div className="text-xs text-ink-tertiary">{n.itemName}</div></td>
                <td className="text-right tabular-nums">{qty.format(n.netQty)}</td><td className="text-right tabular-nums">{qty.format(n.makeQty)}</td><td className="text-right tabular-nums">{qty.format(n.buyQty)}</td><td className="text-sm">{n.reason}</td></tr>)}</tbody>
            </table></div>
          </Section>
        )}
      </>}

      <div className="grid gap-4 lg:grid-cols-2">
        <Section title="Calculation history" subtitle="Every calculation is kept; a newer one supersedes the older one."
          actions={<button className="btn-ghost" onClick={() => setShowHistory((v) => !v)} data-action="history">{showHistory ? 'Hide' : 'Show'}</button>}>
          {!showHistory ? <p className="text-sm text-ink-tertiary">Show the earlier calculations of this MRP.</p>
            : history.loading ? <LoadingState /> : history.error ? <ErrorState message={history.error} onRetry={history.reload} />
            : !history.data?.length ? <EmptyState message="No calculation yet." />
            : <div className="overflow-x-auto"><table className="sheet" data-table="history"><thead><tr><th>#</th><th>Version</th><th>Trigger</th><th>Status</th><th>When</th><th>By</th><th className="text-right">Lines</th><th className="text-right">Recommended</th><th className="text-right">Conflicts</th></tr></thead>
              <tbody>{history.data.map((h) => <tr key={h.id} className="border-b border-border"><td>{h.id}</td><td>v{h.versionNo}</td><td>{h.trigger}</td><td><StatusBadge status={h.status} /></td><td className="whitespace-nowrap">{when(h.calculatedAt)}</td><td>{h.calculatedBy}</td>
                <td className="text-right">{h.lines}</td><td className="text-right">{h.recommended}</td><td className="text-right">{h.conflicts + h.noMachine}</td></tr>)}</tbody></table></div>}
        </Section>
        <Section title="Scoring weights" subtitle={`Compatibility ${s.weights.compatibility} · capacity ${s.weights.capacity} · delivery ${s.weights.delivery} · workload ${s.weights.workload} · efficiency / cost ${s.weights.cost}`}
          actions={<button className="btn-ghost inline-flex items-center gap-1" onClick={() => setShowWeights((v) => !v)} data-action="weights"><Settings2 className="h-4 w-4" />{showWeights ? 'Hide' : 'Show'}</button>}>
          {showWeights ? <WeightsForm canEdit={canEdit} onSaved={() => toast.show({ variant: 'success', title: 'Weights saved', description: 'Recalculate to apply them.' })} />
            : <p className="text-sm text-ink-tertiary">Hard rules (compatibility, maintenance, batch size, free time on the shift calendar) are applied before scoring. A factor without data is shown as unknown and does not count.</p>}
        </Section>
      </div>
    </div>
  );
}

/** The detail of one operation: why the first machine ranks first, every alternative and why it ranks lower, excluded machines, the calculation, dependencies and materials. */
function LineDetail({ line, snapshot, canEdit, busy, onSelect }: { line: RecLine; snapshot: RecSnapshot; canEdit: boolean; busy: boolean; onSelect: (workstationId: number, reason: string | null) => void }) {
  const d = line.detail;
  const chosen = line.selectedWorkstationId ?? line.recommendedWorkstationId;
  const [pick, setPick] = useState<number | ''>(chosen ?? '');
  const [reason, setReason] = useState('');
  const manual = pick !== '' && pick !== line.recommendedWorkstationId;
  return (
    <div className="grid gap-4 p-4 xl:grid-cols-[2fr_1fr]" data-detail={`${line.itemCode}:${line.operationSeq}`}>
      <div className="space-y-4 min-w-0">
        {(d.explanation.length > 0 || d.warnings.length > 0) && (
          <div className="space-y-1 text-sm">
            {d.explanation.map((e) => <p key={e} data-explanation>{e}</p>)}
            {d.warnings.map((w) => <p key={w} className="text-warning" data-warning>{w}</p>)}
          </div>
        )}
        {d.candidates.length > 0 && (
          <div className="overflow-x-auto">
            <table className="sheet" data-table="candidates">
              <thead><tr><th>#</th><th>Machine</th><th>Compatibility</th><th className="text-right">Score</th><th>Factors (weight · score)</th><th className="text-right">Free</th><th className="text-right">Load</th><th>Start → end</th><th>Delivery</th><th className="text-right">Cost</th><th>Why lower</th><th /></tr></thead>
              <tbody>{d.candidates.map((c) => (
                <tr key={c.workstationId} className={`border-b border-border align-top ${c.workstationId === chosen ? 'bg-brand-50/50 dark:bg-brand-900/20' : ''}`} data-candidate={c.name}>
                  <td>{c.rank}</td>
                  <td><span className="font-medium">{c.name}</span><div className="text-xs text-ink-tertiary">{c.code}{c.department ? ` · ${c.department}` : ''}</div></td>
                  <td className="text-xs">{c.compatibility}</td>
                  <td className="text-right tabular-nums font-semibold">{score(c.score)}</td>
                  <td className="text-xs"><ul className="space-y-0.5">{c.factors.map((f) => <li key={f.factor} title={f.detail}><span className="text-ink-secondary">{f.factor}</span> {qty.format(f.weight)} · {f.score == null ? <i>unknown</i> : qty.format(f.score)} <span className="text-ink-tertiary">— {f.detail}</span></li>)}</ul></td>
                  <td className="text-right tabular-nums">{hours(c.availableHours)}</td>
                  <td className="text-right tabular-nums">{qty.format(c.utilization)}%</td>
                  <td className="text-xs whitespace-nowrap">{when(c.start)}<br />{when(c.end)}</td>
                  <td className="text-xs">{c.delivery}{c.slackDays != null ? ` (${qty.format(c.slackDays)} d slack)` : ''}</td>
                  <td className="text-right tabular-nums">{c.estimatedCost == null ? <i className="text-ink-tertiary">unknown</i> : qty.format(c.estimatedCost)}</td>
                  <td className="text-xs text-ink-secondary">{c.whyLower ?? (c.rank === 1 ? 'Ranks first' : '—')}</td>
                  <td><Link className="btn-ghost !p-1 inline-flex" to={calendarLink(c.workstationId)} title="Machine calendar, shifts and maintenance" aria-label={`Calendar of ${c.name}`}><CalendarDays className="h-4 w-4" /></Link></td>
                </tr>))}</tbody>
            </table>
          </div>
        )}
        {d.excluded.length > 0 && (
          <div>
            <h4 className="text-xs font-semibold uppercase tracking-wide text-ink-tertiary mb-1">Not eligible</h4>
            <ul className="text-sm space-y-0.5" data-list="excluded">{d.excluded.map((x) => <li key={x.workstationId} data-excluded={x.name}><span className="font-medium">{x.name}</span> <StatusBadge status={x.result === 'Under maintenance' ? 'Maintenance' : 'Blocked'} title={x.result} /> <span className="text-ink-secondary">{x.result}: {x.reason}</span> <Link className="text-xs text-brand-600 hover:underline" to={calendarLink(x.workstationId)}>calendar</Link></li>)}</ul>
          </div>
        )}
        <CalculationSteps name="machine recommendation" steps={d.steps} />
      </div>
      <div className="space-y-4 min-w-0">
        {canEdit && d.candidates.length > 0 && (
          <div className="panel p-3 space-y-2" data-section="manual-select">
            <h4 className="text-sm font-semibold">Choose the machine</h4>
            <p className="text-xs text-ink-tertiary">Only eligible machines are offered; the server checks the choice again. Nothing is reserved.</p>
            <select className="ctl w-full" aria-label="Machine" value={pick} onChange={(e) => setPick(e.target.value ? Number(e.target.value) : '')}>
              {d.candidates.map((c) => <option key={c.workstationId} value={c.workstationId}>{c.rank}. {c.name} — score {score(c.score)}{c.workstationId === line.recommendedWorkstationId ? ' (recommended)' : ''}</option>)}
            </select>
            {manual && <input className="ctl w-full" placeholder="Reason for the manual choice" aria-label="Reason" value={reason} onChange={(e) => setReason(e.target.value)} />}
            <button className="btn-primary w-full" disabled={busy || pick === '' || pick === chosen || (manual && !reason.trim())} data-action="select"
              onClick={() => pick !== '' && onSelect(pick, manual ? reason.trim() : null)}>{manual ? 'Use this machine' : 'Back to the recommendation'}</button>
          </div>
        )}
        {line.selectionMode === 'Manual' && <p className="text-xs text-ink-secondary">Manual choice by {line.selectedBy} on {when(line.selectedAt)}: {line.selectionReason}</p>}
        {line.scheduledOn && <p className="text-xs text-info">Scheduled: {line.scheduledOn}</p>}
        <div>
          <h4 className="text-xs font-semibold uppercase tracking-wide text-ink-tertiary mb-1">Dependencies</h4>
          {d.dependencies.length ? <ul className="text-sm list-disc pl-5" data-list="dependencies">{d.dependencies.map((x) => <li key={x}>{x}</li>)}</ul> : <p className="text-sm text-ink-tertiary">None.</p>}
        </div>
        <div>
          <h4 className="text-xs font-semibold uppercase tracking-wide text-ink-tertiary mb-1">Material readiness <StatusBadge status={line.materialStatus} /></h4>
          {d.materials.length ? <table className="sheet text-xs" data-table="materials"><thead><tr><th>Item</th><th className="text-right">Required</th><th className="text-right">Available</th><th className="text-right">Short</th></tr></thead>
            <tbody>{d.materials.map((m) => <tr key={m.itemCode} className="border-b border-border"><td>{m.itemCode}{m.expected && <div className="text-ink-tertiary">{m.expected}</div>}</td><td className="text-right">{qty.format(m.required)}</td>
              <td className="text-right">{m.available == null ? 'unknown' : qty.format(m.available)}</td><td className={`text-right ${m.shortage ? 'text-danger font-medium' : ''}`}>{m.shortage == null ? '—' : qty.format(m.shortage)}</td></tr>)}</tbody></table>
            : <p className="text-sm text-ink-tertiary">No materials.</p>}
          <p className="mt-1 text-xs text-ink-tertiary">Material readiness never rejects a machine; it is shown so the planner can plan the issue.</p>
        </div>
        <p className="text-xs text-ink-tertiary">MRP {snapshot.mrpNumber} v{snapshot.versionNo} · line version {line.version}</p>
      </div>
    </div>
  );
}

function WeightsForm({ canEdit, onSaved }: { canEdit: boolean; onSaved: () => void }) {
  const toast = useToast();
  const loaded = useLoad(() => recommendations.weights(), 'rec-weights');
  const [w, setW] = useState<RecWeights | null>(null);
  const v = w ?? loaded.data;
  if (loaded.loading && !v) return <LoadingState />;
  if (loaded.error || !v) return <ErrorState message={loaded.error ?? 'Not loaded.'} onRetry={loaded.reload} />;
  const keys: [keyof RecWeights, string][] = [['compatibility', 'Compatibility'], ['capacity', 'Capacity'], ['delivery', 'Delivery'], ['workload', 'Workload'], ['cost', 'Efficiency / cost']];
  const total = keys.reduce((a, [k]) => a + Number(v[k]), 0);
  return (
    <form className="space-y-2" data-section="weights" onSubmit={async (e) => {
      e.preventDefault();
      try { setW(await recommendations.saveWeights(v)); loaded.reload(); onSaved(); } catch (err) { toast.show({ variant: 'error', title: 'Weights not saved', description: errorText(err) }); }
    }}>
      <div className="grid grid-cols-2 sm:grid-cols-5 gap-2">
        {keys.map(([k, label]) => <label key={k} className="text-xs text-ink-secondary">{label}
          <input type="number" min={0} max={100} step={1} className="ctl block w-full" disabled={!canEdit} value={Number(v[k])} onChange={(e) => setW({ ...v, [k]: Number(e.target.value) })} /></label>)}
      </div>
      <p className="text-xs text-ink-tertiary">Total {total}. Scores are weighted averages of the known factors, so the total need not be 100.</p>
      {canEdit && <button className="btn-secondary" type="submit">Save weights</button>}
    </form>
  );
}
