import { useEffect, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc } from '../api';
import { Field, isoDay, Note, PageHeader, todayIso, useDebounced, useLoad } from '../shared';
import { masters, type Routing, type RoutingInput, type RoutingLine, type Row } from '../masters/api';
import { Confirm, History, StatusPill } from '../masters/parts';

/** Steps carry a screen-only key so that reordering keeps each row's inputs. */
type Step = RoutingLine & { key: number };
let nextKey = 1;

const empty: RoutingInput = { code: '', name: '', itemCode: null, bomCode: null, effectiveDate: null, expiryDate: null, remarks: null, version: 0, lines: [] };

const fromRouting = (r: Routing): RoutingInput => ({
  code: r.code, name: r.name, itemCode: r.itemCode, bomCode: r.bomCode, effectiveDate: isoDay(r.effectiveDate) || null, expiryDate: isoDay(r.expiryDate) || null,
  remarks: r.remarks, version: r.version, lines: r.lines
});

function Compare({ current }: { current: Routing }) {
  const others = useLoad(() => masters.routings({ pageSize: 500 }), `compare-list:${current.id}`);
  const [otherId, setOtherId] = useState('');
  const other = useLoad(() => (otherId ? masters.routing(+otherId) : Promise.resolve(null)), `compare:${otherId}`);
  const text = (l?: RoutingLine) => (l ? `${l.operationCode} @ ${l.workstationName ?? '—'} · ${l.setupMinutes}+${l.runMinutes} min · ${l.operatorCount} op${l.qualityCheck ? ' · QC' : ''}${l.mandatory ? '' : ' · optional'}` : '—');
  const steps = [...new Set([...current.lines, ...(other.data?.lines ?? [])].map((l) => l.sequence))].sort((a, b) => a - b);
  return (
    <div className="card space-y-3">
      <h2 className="font-semibold text-ink-primary">Compare</h2>
      <select className="ctl" aria-label="Compare with" value={otherId} onChange={(e) => setOtherId(e.target.value)}>
        <option value="">Compare with…</option>
        {(others.data?.items ?? []).filter((r) => r.id !== current.id).map((r) => <option key={r.id} value={r.id}>{r.code} v{r.versionNo} — {r.name}</option>)}
      </select>
      {(others.error || other.error) && <p className="text-danger text-sm">{others.error || other.error}</p>}
      {other.data && (
        <div className="overflow-x-auto">
          <table className="sheet">
            <thead><tr><th>Seq</th><th>{current.code} v{current.versionNo}</th><th>{other.data.code} v{other.data.versionNo}</th></tr></thead>
            <tbody>
              {steps.map((s) => {
                const a = text(current.lines.find((l) => l.sequence === s)), b = text(other.data!.lines.find((l) => l.sequence === s));
                return <tr key={s} className={`border-b border-border ${a === b ? '' : 'bg-warning-bg'}`}><td className="px-3 py-1">{s}</td><td className="px-3">{a}</td><td className="px-3">{b}</td></tr>;
              })}
            </tbody>
          </table>
        </div>
      )}
    </div>
  );
}

export default function PpcRoutingDetail() {
  const { id } = useParams();
  const isNew = id === 'new';
  const routingId = isNew ? 0 : Number(id);
  const navigate = useNavigate();
  const toast = useToast();
  const { canCreate, canEdit, canDelete } = usePermissions();

  const loaded = useLoad(() => (isNew ? Promise.resolve(null) : masters.routing(routingId)), `routing:${id}`);
  const routing = isNew ? null : loaded.data;
  const editable = isNew ? canCreate : !!routing?.editable && canEdit;

  const [form, setForm] = useState<RoutingInput>(empty);
  const [steps, setSteps] = useState<Step[]>([]);
  const [dirty, setDirty] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [drag, setDrag] = useState<number | null>(null);
  const [ask, setAsk] = useState<'Active' | 'Inactive' | 'delete' | null>(null);

  useEffect(() => {
    const next = routing ? fromRouting(routing) : empty;
    setForm(next);
    setSteps(next.lines.map((l) => ({ ...l, key: nextKey++ })));
    setDirty(false);
    setError(null);
  }, [routing]);

  const operations = useLoad(() => masters.list('operations', { pageSize: 500 }), 'routing-operations');
  const stations = useLoad(() => masters.list('workstations', { pageSize: 500 }), 'routing-stations');
  const history = useLoad(() => (routingId ? masters.history('routings', routingId) : Promise.resolve([])), `routing-history:${id}:${routing?.version ?? 0}`);
  const itemSearch = useDebounced(form.itemCode ?? '');
  const items = useLoad(() => (editable && itemSearch.length >= 2 ? ppc.items({ search: itemSearch, pageSize: 20 }) : Promise.resolve(null)), `routing-item:${itemSearch}:${editable}`);

  const set = (patch: Partial<RoutingInput>) => { setForm((f) => ({ ...f, ...patch })); setDirty(true); };
  const setStep = (key: number, patch: Partial<Step>) => { setSteps((s) => s.map((l) => (l.key === key ? { ...l, ...patch } : l))); setDirty(true); };
  /** Moving a step renumbers all of them 10, 20, 30… */
  const move = (from: number, to: number) => {
    if (to < 0 || to >= steps.length || from === to) return;
    const next = [...steps];
    next.splice(to, 0, ...next.splice(from, 1));
    setSteps(next.map((l, i) => ({ ...l, sequence: (i + 1) * 10 })));
    setDirty(true);
  };
  const addStep = () => {
    setSteps((s) => [...s, { key: nextKey++, sequence: Math.max(0, ...s.map((l) => l.sequence)) + 10, operationId: 0, workstationId: null, setupMinutes: 0, runMinutes: 0, operatorCount: 1, mandatory: true, qualityCheck: false, allowOverlap: false, instructions: null, remarks: null }]);
    setDirty(true);
  };
  const chooseOperation = (step: Step, op: Row | undefined) => {
    if (!op) return setStep(step.key, { operationId: 0 });
    const factor = op.timeUnit === 'Hours' ? 60 : 1;
    const station = (stations.data?.items ?? []).find((s) => s.id === op.defaultWorkstationId && s.status === 'Active');
    setStep(step.key, { operationId: op.id, setupMinutes: Number(op.setupTime) * factor, runMinutes: Number(op.runTime) * factor, workstationId: step.workstationId ?? station?.id ?? null });
  };

  async function run(work: () => Promise<Routing | boolean>, done: string) {
    setBusy(true);
    setError(null);
    try {
      const result = await work();
      toast.show({ variant: 'success', title: done });
      if (typeof result === 'boolean') navigate('/ppc/routings');
      else if (result.id !== routingId) navigate(`/ppc/routings/${result.id}`, { replace: isNew });
      else loaded.reload();
    } catch (err) {
      setError(errorText(err));
    } finally {
      setBusy(false);
      setAsk(null);
    }
  }

  const save = () => {
    const body: RoutingInput = { ...form, lines: steps.map(({ key: _key, ...line }) => line) };
    void run(() => (isNew ? masters.createRouting(body) : masters.updateRouting(routingId, body)), 'Routing saved');
  };

  function copy() {
    const code = window.prompt('Code for the new routing:');
    if (code?.trim()) void run(() => masters.copyRouting(routingId, code.trim()), 'Routing copied');
  }

  if (!isNew && loaded.loading) return <LoadingState />;
  if (!isNew && (loaded.error || !routing)) return <div className="card"><ErrorState message={loaded.error ?? 'Routing not found.'} onRetry={loaded.reload} /></div>;

  const total = steps.reduce((sum, l) => sum + Number(l.setupMinutes) + Number(l.runMinutes), 0);
  const num = (key: number, field: 'sequence' | 'setupMinutes' | 'runMinutes' | 'operatorCount', value: number) => (
    <input type="number" min={0} className="ctl w-20" aria-label={field} disabled={!editable} value={value} onChange={(e) => setStep(key, { [field]: Number(e.target.value) })} />
  );
  const options = (list: Row[], current: number | null) => list.filter((r) => r.status === 'Active' || r.id === current)
    .map((r) => <option key={r.id} value={r.id}>{String(r.code)} — {String(r.name)}{r.status === 'Active' ? '' : ` (${r.status})`}</option>);

  return (
    <div className="space-y-4">
      <PageHeader title={isNew ? 'New routing' : `${routing!.code} v${routing!.versionNo}`} subtitle={isNew ? 'Saved as a draft.' : routing!.name}>
        {routing && <StatusPill status={routing.status} />}
        <Link className="btn-secondary" to="/ppc/routings">Back</Link>
        {routing && canCreate && <button className="btn-secondary" disabled={busy} onClick={copy}>Copy</button>}
        {routing && canCreate && routing.status !== 'Draft' && <button className="btn-secondary" disabled={busy} onClick={() => run(() => masters.copyRouting(routingId, null), 'New draft version created')}>New version</button>}
        {routing && canEdit && routing.status !== 'Active' && <button className="btn-secondary" disabled={busy || dirty} title={dirty ? 'Save first' : undefined} onClick={() => setAsk('Active')}>Activate</button>}
        {routing && canEdit && routing.status === 'Active' && <button className="btn-secondary" disabled={busy} onClick={() => setAsk('Inactive')}>Deactivate</button>}
        {routing?.editable && canDelete && <button className="btn-secondary text-danger" disabled={busy} onClick={() => setAsk('delete')}>Delete</button>}
        {editable && <button className="btn-primary" disabled={busy || (!isNew && !dirty)} onClick={save}>{busy ? 'Saving…' : 'Save'}</button>}
      </PageHeader>

      {error && <div role="alert" className="rounded-lg px-3 py-2 text-sm bg-danger-bg text-danger">{error}</div>}
      {routing && !routing.editable && <Note>This version has been activated and is kept as it was. Use “New version” to change it.</Note>}
      {routing?.warnings.length ? <Note tone="warning">{routing.warnings.join(' ')}</Note> : null}

      <div className="card grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
        <Field label="Routing code *"><input className="ctl w-full" maxLength={20} disabled={!isNew} value={form.code} onChange={(e) => set({ code: e.target.value })} /></Field>
        <Field label="Routing name *"><input className="ctl w-full" maxLength={100} disabled={!editable} value={form.name} onChange={(e) => set({ name: e.target.value })} /></Field>
        <Field label="Item code (from SAP)">
          <input className="ctl w-full" list="routing-items" disabled={!editable} value={form.itemCode ?? ''} onChange={(e) => set({ itemCode: e.target.value || null, bomCode: null })} />
          <datalist id="routing-items">{(items.data?.items ?? []).map((i) => <option key={i.itemCode} value={i.itemCode}>{i.itemName}</option>)}</datalist>
          <span className="text-[11px] text-ink-tertiary">{items.error ?? routing?.itemName ?? ''}</span>
        </Field>
        <Field label="SAP production BOM">
          <label className="flex items-center gap-2 h-9 text-sm">
            <input type="checkbox" disabled={!editable || !form.itemCode} checked={!!form.bomCode} onChange={(e) => set({ bomCode: e.target.checked ? form.itemCode : null })} /> Link the item’s BOM
          </label>
        </Field>
        <Field label="Effective date"><input type="date" className="ctl w-full" disabled={!editable} value={form.effectiveDate ?? ''} onChange={(e) => set({ effectiveDate: e.target.value || null })} /></Field>
        <Field label="Expiry date"><input type="date" className="ctl w-full" min={form.effectiveDate ?? todayIso()} disabled={!editable} value={form.expiryDate ?? ''} onChange={(e) => set({ expiryDate: e.target.value || null })} /></Field>
        <div className="sm:col-span-2"><Field label="Remarks"><input className="ctl w-full" maxLength={500} disabled={!editable} value={form.remarks ?? ''} onChange={(e) => set({ remarks: e.target.value || null })} /></Field></div>
      </div>

      <div className="card p-0 overflow-hidden">
        <div className="flex flex-wrap items-center justify-between gap-2 px-4 py-3">
          <h2 className="font-semibold text-ink-primary">Operations <span className="text-sm font-normal text-ink-tertiary">({steps.length} steps · {total} planned minutes)</span></h2>
          {editable && <button className="btn-secondary" onClick={addStep}>Add operation</button>}
        </div>
        {(operations.error || stations.error) && <p className="text-danger text-sm px-4">{operations.error || stations.error}</p>}
        <div className="overflow-x-auto">
          <table className="sheet">
            <thead><tr><th>Seq</th><th>Operation</th><th>Workstation</th><th>Setup min</th><th>Run min</th><th>Planned</th><th>Operators</th><th>Mandatory</th><th>QC</th><th title="Allow overlap: this operation may start on the units the previous operation has already handed over, before that operation is completed">Overlap</th><th>Instructions</th><th>Remarks</th>{editable && <th>Order</th>}</tr></thead>
            <tbody>
              {steps.length === 0 && <tr><td colSpan={13} className="px-3 py-6 text-center text-sm text-ink-tertiary">No operations yet.</td></tr>}
              {steps.map((l, i) => (
                <tr key={l.key} className="border-b border-border align-top" draggable={editable} onDragStart={() => setDrag(i)} onDragOver={(e) => editable && e.preventDefault()} onDrop={() => { if (drag !== null) move(drag, i); setDrag(null); }}>
                  <td className="px-2 py-1">{num(l.key, 'sequence', l.sequence)}</td>
                  <td className="px-2 py-1">
                    {editable
                      ? <select className="ctl w-52" aria-label="Operation" value={l.operationId || ''} onChange={(e) => chooseOperation(l, operations.data?.items.find((o) => o.id === +e.target.value))}>
                          <option value="">Choose…</option>{options(operations.data?.items ?? [], l.operationId)}
                        </select>
                      : <>{l.operationCode} — {l.operationName}</>}
                  </td>
                  <td className="px-2 py-1">
                    {editable
                      ? <select className="ctl w-52" aria-label="Workstation" value={l.workstationId ?? ''} onChange={(e) => setStep(l.key, { workstationId: e.target.value ? +e.target.value : null })}>
                          <option value="">—</option>{options(stations.data?.items ?? [], l.workstationId)}
                        </select>
                      : l.workstationName ?? '—'}
                  </td>
                  <td className="px-2 py-1">{num(l.key, 'setupMinutes', l.setupMinutes)}</td>
                  <td className="px-2 py-1">{num(l.key, 'runMinutes', l.runMinutes)}</td>
                  <td className="px-3 py-2 tabular-nums">{Number(l.setupMinutes) + Number(l.runMinutes)}</td>
                  <td className="px-2 py-1">{num(l.key, 'operatorCount', l.operatorCount)}</td>
                  <td className="px-3 py-2"><input type="checkbox" aria-label="Mandatory" disabled={!editable} checked={l.mandatory} onChange={(e) => setStep(l.key, { mandatory: e.target.checked })} /></td>
                  <td className="px-3 py-2"><input type="checkbox" aria-label="Quality check required" disabled={!editable} checked={l.qualityCheck} onChange={(e) => setStep(l.key, { qualityCheck: e.target.checked })} /></td>
                  <td className="px-3 py-2"><input type="checkbox" aria-label="Allow overlap" title={'Allow overlap: this operation may start on the units the previous operation has already handed over, before that operation is completed'} disabled={!editable} checked={!!l.allowOverlap} onChange={(e) => setStep(l.key, { allowOverlap: e.target.checked })} /></td>
                  <td className="px-2 py-1"><input className="ctl w-56" aria-label="Instructions" maxLength={2000} disabled={!editable} value={l.instructions ?? ''} onChange={(e) => setStep(l.key, { instructions: e.target.value || null })} /></td>
                  <td className="px-2 py-1"><input className="ctl w-40" aria-label="Step remarks" maxLength={500} disabled={!editable} value={l.remarks ?? ''} onChange={(e) => setStep(l.key, { remarks: e.target.value || null })} /></td>
                  {editable && (
                    <td className="px-2 py-1 whitespace-nowrap">
                      <button className="btn-ghost !px-2 !py-1" aria-label="Move up" disabled={i === 0} onClick={() => move(i, i - 1)}>↑</button>
                      <button className="btn-ghost !px-2 !py-1" aria-label="Move down" disabled={i === steps.length - 1} onClick={() => move(i, i + 1)}>↓</button>
                      <button className="btn-ghost !px-2 !py-1 text-danger" aria-label="Remove step" onClick={() => { setSteps((s) => s.filter((x) => x.key !== l.key)); setDirty(true); }}>✕</button>
                    </td>
                  )}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>

      {routing && <Compare current={routing} />}
      {routing && <div className="card"><h2 className="ctl-label">History</h2>{history.error ? <p className="text-danger text-sm">{history.error}</p> : <History entries={history.data ?? []} />}</div>}

      <Confirm open={!!ask} busy={busy} onNo={() => setAsk(null)}
        title={ask === 'delete' ? 'Delete this draft?' : ask === 'Active' ? 'Activate this routing?' : 'Deactivate this routing?'}
        message={ask === 'Active' ? 'After activation this version can no longer be edited. Any other active version of this code becomes inactive.' : ask === 'delete' ? 'This cannot be undone.' : 'The version is kept for history.'}
        action={ask === 'delete' ? 'Delete' : ask === 'Active' ? 'Activate' : 'Deactivate'}
        onYes={() => run(() => (ask === 'delete' ? masters.removeRouting(routingId, routing!.version) : masters.routingStatus(routingId, ask!, routing!.version)), ask === 'delete' ? 'Deleted' : 'Status changed')} />
    </div>
  );
}
