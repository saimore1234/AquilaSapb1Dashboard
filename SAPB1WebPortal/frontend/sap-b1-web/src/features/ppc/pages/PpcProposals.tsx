import { useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { Download } from 'lucide-react';
import Modal from '../../../components/ui/Modal';
import { downloadCsv } from '../../../components/sales/salesUtils';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText, ppc, type MrpRun, type Proposal } from '../api';
import DataGrid from '../components/DataGrid';
import { Badge, day, Field, isoDay, Note, PageHeader, qty, todayIso, useDebounced, useLoad } from '../shared';
import PpcTabs from './PpcTabs';

type Dialog =
  | { kind: 'edit'; p: Proposal; quantity: string; date: string; warehouse: string }
  | { kind: 'decide'; p: Proposal; to: string; title: string; note: string; needsNote: boolean; duplicate?: string };

export default function PpcProposals() {
  const [params, setParams] = useSearchParams();
  const run = params.get('run') ?? '';
  const [tab, setTab] = useState<'proposals' | 'runs'>('proposals');
  const [filters, setFilters] = useState({ status: '', action: '', search: '' });
  const [page, setPage] = useState(1);
  const [runPage, setRunPage] = useState(1);
  const [dialog, setDialog] = useState<Dialog | null>(null);
  const [busy, setBusy] = useState(false);
  const toast = useToast();
  const { canEdit, canApprove, canExport } = usePermissions();

  const query = useDebounced({ ...filters, runId: run, page, pageSize: 50 });
  const list = useLoad(() => ppc.proposals(query), JSON.stringify(query));
  const runs = useLoad(() => ppc.runs({ page: runPage, pageSize: 25 }), String(runPage));
  const set = (patch: Partial<typeof filters>) => { setFilters((f) => ({ ...f, ...patch })); setPage(1); };

  async function submit() {
    if (!dialog) return;
    setBusy(true);
    try {
      if (dialog.kind === 'edit')
        await ppc.reviseProposal(dialog.p.id, { quantity: Number(dialog.quantity), requiredDate: dialog.date, warehouse: dialog.warehouse, version: dialog.p.version });
      else
        await ppc.decideProposal(dialog.p.id, { to: dialog.to, version: dialog.p.version, note: dialog.note.trim() || null, acceptDuplicate: !!dialog.duplicate });
      toast.show({ variant: 'success', title: 'Saved', description: 'This is a portal record. Nothing was created in SAP.' });
      setDialog(null);
      list.reload();
      runs.reload();
    } catch (err) {
      const message = errorText(err);
      if (dialog.kind === 'decide' && dialog.to === 'Approved' && message.includes('already approved')) setDialog({ ...dialog, duplicate: message });
      else {
        toast.show({ variant: 'error', title: 'Not saved', description: message });
        setDialog(null);
        list.reload();
      }
    } finally {
      setBusy(false);
    }
  }

  async function exportCsv() {
    try {
      const all = await ppc.proposals({ ...query, page: 1, pageSize: 500 });
      downloadCsv(`mrp-proposals-${todayIso()}.csv`,
        ['Run', 'Action', 'Item', 'Name', 'Warehouse', 'Calculated', 'Proposed quantity', 'UoM', 'Required', 'Order by', 'Vendor', 'Status', 'Note', 'Demand from'],
        all.items.map((p) => [p.runId, p.action, p.itemCode, p.itemName, p.warehouse, p.netRequirement, p.quantity, p.uom, isoDay(p.requiredDate), isoDay(p.orderDate), p.vendorName ?? p.vendorCode, p.status, p.decisionNote, p.sources]));
      if (all.totalCount > 500) toast.show({ variant: 'warning', title: 'Export shortened', description: `The first 500 of ${all.totalCount} were exported.` });
    } catch (err) {
      toast.show({ variant: 'error', title: 'Export failed', description: errorText(err) });
    }
  }

  const decide = (p: Proposal, to: string, title: string, needsNote = false) => setDialog({ kind: 'decide', p, to, title, note: '', needsNote });
  const link = 'text-brand-600 dark:text-brand-400 text-xs hover:underline';
  const actions = (p: Proposal) => (
    <div className="flex gap-2 whitespace-nowrap">
      {p.status === 'Proposed' && canEdit && <button className={link} onClick={() => setDialog({ kind: 'edit', p, quantity: String(p.quantity), date: isoDay(p.requiredDate), warehouse: p.warehouse })}>Edit</button>}
      {p.status === 'Proposed' && canApprove && <button className={link} onClick={() => decide(p, 'Approved', 'Approve this proposal?')}>Approve</button>}
      {p.status === 'Proposed' && canApprove && <button className="text-danger text-xs hover:underline" onClick={() => decide(p, 'Rejected', 'Reject this proposal', true)}>Reject</button>}
      {p.status === 'Approved' && canEdit && <button className={link} onClick={() => decide(p, 'Handled', 'Mark as handled (for example the document has been raised in SAP)')}>Mark handled</button>}
      {p.status === 'Approved' && canApprove && <button className={link} onClick={() => decide(p, 'Proposed', 'Withdraw this approval?')}>Withdraw</button>}
    </div>
  );

  return (
    <div className="space-y-4">
      <PageHeader title="MRP Proposals" subtitle="Saved material planning results for review and approval.">
        {tab === 'proposals' && canExport && <button className="btn-secondary" disabled={!list.data?.totalCount} onClick={exportCsv}><Download className="h-4 w-4" /> CSV</button>}
        <Link className="btn-secondary" to="/ppc/demand">New MRP run</Link>
      </PageHeader>
      <Note>Approving records a decision in the portal. No purchase request, purchase order or production order is created in SAP; raise those in SAP as usual, then mark the proposal handled.</Note>
      <PpcTabs value={tab} onChange={(t) => setTab(t as typeof tab)} tabs={[['proposals', 'Proposals'], ['runs', 'Run history']]} />

      {tab === 'proposals' ? (
        <>
          <div className="panel p-3 flex flex-wrap items-end gap-3">
            <Field label="Item"><input className="ctl w-56" value={filters.search} onChange={(e) => set({ search: e.target.value })} /></Field>
            <Field label="Status"><select className="ctl" value={filters.status} onChange={(e) => set({ status: e.target.value })}><option value="">All</option>{['Proposed', 'Approved', 'Rejected', 'Superseded', 'Handled'].map((s) => <option key={s}>{s}</option>)}</select></Field>
            <Field label="Action"><select className="ctl" value={filters.action} onChange={(e) => set({ action: e.target.value })}><option value="">All</option><option value="Buy">Purchase</option><option value="Make">Manufacture</option><option value="Review">Review required</option></select></Field>
            {run && <button className="ctl" onClick={() => { setParams({}, { replace: true }); setPage(1); }}>Run {run} ✕</button>}
          </div>
          <DataGrid<Proposal> data={list.data} error={list.error} loading={list.loading} retry={list.reload} onPage={setPage} rowKey={(p) => String(p.id)} empty="No proposals. Run MRP and choose Save as proposals."
            columns={[
              { header: 'Action', cell: (p) => <Badge text={p.action} /> },
              { header: 'Item', cell: (p) => <><div className="font-medium whitespace-nowrap">{p.itemCode}</div><div className="text-xs text-ink-tertiary">{p.itemName}</div></> },
              { header: 'Whs', cell: (p) => p.warehouse },
              { header: 'Calculated', right: true, cell: (p) => qty.format(p.netRequirement) },
              { header: 'Quantity', right: true, cell: (p) => <span className={p.quantity !== p.netRequirement ? 'font-semibold' : ''}>{qty.format(p.quantity)} {p.uom}</span> },
              { header: 'Required', cell: (p) => <span className="whitespace-nowrap">{day(p.requiredDate)}</span> },
              { header: 'Order by', cell: (p) => <span className="whitespace-nowrap">{day(p.orderDate)}</span> },
              { header: 'Vendor', cell: (p) => p.vendorName ?? p.vendorCode ?? '—' },
              { header: 'Demand from', cell: (p) => <span className="text-xs" title={p.usedIn ? `Used in ${p.usedIn}` : 'Direct demand'}>{p.sources}</span> },
              { header: 'Status', cell: (p) => <><Badge text={p.status} />{p.alreadyApproved > 0 && p.status === 'Proposed' && <div className="text-xs text-warning">{qty.format(p.alreadyApproved)} already approved</div>}{p.decisionNote && <div className="text-xs text-ink-tertiary">{p.decisionNote}</div>}</> },
              { header: 'Actions', cell: actions }
            ]} />
        </>
      ) : (
        <DataGrid<MrpRun> data={runs.data} error={runs.error} loading={runs.loading} retry={runs.reload} onPage={setRunPage} rowKey={(r) => String(r.id)} empty="No saved runs yet."
          columns={[
            { header: 'Run', cell: (r) => <button className="font-medium text-brand-600 dark:text-brand-400 hover:underline" onClick={() => { setParams({ run: String(r.id) }); setTab('proposals'); setPage(1); }}>{r.id}</button> },
            { header: 'What was planned', cell: (r) => (r.planId ? <Link className="hover:underline" to={`/ppc/plans/${r.planId}`}>{r.label}</Link> : r.label) },
            { header: 'Run on', cell: (r) => day(r.runAt) },
            { header: 'By', cell: (r) => r.runBy },
            { header: 'Material lines', right: true, cell: (r) => r.materialLines },
            { header: 'Short', right: true, cell: (r) => r.shortLines },
            { header: 'Awaiting decision', right: true, cell: (r) => r.awaiting },
            { header: 'Rules used', cell: (r) => <span className="text-xs text-ink-tertiary">{r.rulesText}</span> }
          ]} />
      )}

      <Modal open={!!dialog} onClose={() => setDialog(null)} labelledBy="proposal-dialog">
        {dialog && (
          <form className="p-4 space-y-3" onSubmit={(e) => { e.preventDefault(); void submit(); }}>
            <h2 id="proposal-dialog" className="font-semibold text-ink-primary">{dialog.kind === 'edit' ? 'Edit proposal' : dialog.title}</h2>
            <p className="text-sm text-ink-secondary">{dialog.p.itemCode} · {qty.format(dialog.p.quantity)} {dialog.p.uom} · {dialog.p.warehouse} · required {day(dialog.p.requiredDate)}</p>
            {dialog.kind === 'edit' ? (
              <>
                <Field label={`Quantity (calculated ${qty.format(dialog.p.netRequirement)})`}><input autoFocus required type="number" min="0.000001" step="any" className="ctl w-full" value={dialog.quantity} onChange={(e) => setDialog({ ...dialog, quantity: e.target.value })} /></Field>
                <Field label="Required date"><input required type="date" className="ctl w-full" value={dialog.date} onChange={(e) => setDialog({ ...dialog, date: e.target.value })} /></Field>
                <Field label="Warehouse"><input required className="ctl w-full" value={dialog.warehouse} onChange={(e) => setDialog({ ...dialog, warehouse: e.target.value })} /></Field>
              </>
            ) : (
              <>
                <Field label={dialog.needsNote ? 'Reason' : 'Note (optional)'}><input autoFocus required={dialog.needsNote} maxLength={500} className="ctl w-full" value={dialog.note} onChange={(e) => setDialog({ ...dialog, note: e.target.value })} /></Field>
                {dialog.duplicate && <Note tone="warning">{dialog.duplicate}</Note>}
              </>
            )}
            <div className="flex justify-end gap-2">
              <button type="button" className="btn-secondary" onClick={() => setDialog(null)}>Cancel</button>
              <button type="submit" className="btn-primary" disabled={busy}>{dialog.kind === 'decide' && dialog.duplicate ? 'Approve as additional' : 'Confirm'}</button>
            </div>
          </form>
        )}
      </Modal>
    </div>
  );
}
