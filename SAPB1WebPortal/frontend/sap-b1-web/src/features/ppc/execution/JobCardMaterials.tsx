import { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import Modal from '../../../components/ui/Modal';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { day, Field, Note, qty, todayIso, useLoad } from '../shared';
import { stampUtc } from '../../../utils/appTime';
import { execution, newKey, type JobCard } from './api';
import { useUsers } from './parts';
import { BatchCell, type BatchAllocation } from '../kit/BatchSelection';
import {
  jobCards, REQUEST_TONES, REQUEST_WORDS, SAP_TONES, SAP_WORDS,
  type CardRequirement, type CardRequirements, type CardTransfer, type MaterialRequest
} from './jobCardApi';

const STATE_TONES: Record<string, string> = { Transferred: 'badge-success', 'Partly transferred': 'badge-info', Approved: 'badge-info', Requested: 'badge-warning', Pending: 'badge-neutral', 'Not stocked': 'badge-neutral' };
export const RequestStatus = ({ status }: { status: string }) => <span className={REQUEST_TONES[status] ?? 'badge-neutral'} data-request-status={status}>{REQUEST_WORDS[status] ?? status}</span>;
export const SapStatus = ({ status }: { status: string }) => <span className={SAP_TONES[status] ?? 'badge-neutral'} data-sap-status={status}>{SAP_WORDS[status] ?? status}</span>;
const stamp = (v: string | null) => (v ? stampUtc(v) : '—');   // created / reported times are system (UTC) timestamps

function Fail({ text }: { text: string | null }) {
  return text ? <p role="alert" className="text-danger text-sm whitespace-pre-wrap">{text}</p> : null;
}

/** What the card needs per component, how far requests and transfers have covered it, and the stock at the source. */
export function RequirementsPanel({ needs, canRequest, canTransfer, onRequest, onTransfer }: {
  needs: CardRequirements; canRequest: boolean; canTransfer: boolean; onRequest: () => void; onTransfer: () => void;
}) {
  const open = needs.lines.some((l) => l.stocked && l.stillToRequest > 0);
  return (
    <div className="space-y-3" data-panel="requirements">
      <Note>{needs.operationSpecific ? 'Components assigned to this operation' : 'The work order assigns no component to an operation, so this card may draw every component'}, for {qty.format(needs.cardQuantity)} units. Material goes from {needs.sourceWarehouse ?? 'the component warehouse'} to the WIP warehouse {needs.wipWarehouse ?? '(not set)'}.</Note>
      <div className="flex flex-wrap items-center gap-2">
        {canRequest && <button className="btn-primary" disabled={!open} title={open ? undefined : 'Everything is requested, approved or transferred.'} onClick={onRequest}>Request material</button>}
        {canTransfer && <button className="btn-secondary" onClick={onTransfer} disabled={!needs.wipWarehouse}>Transfer without request</button>}
        <span className="text-xs text-ink-tertiary" data-sap-posting>{needs.sapPosting}</span>
      </div>
      <div className="card p-0 overflow-x-auto">
        <table className="sheet" data-table="requirements">
          <thead><tr><th>Component</th><th>Source</th><th>Required</th><th>Awaiting approval</th><th>Approved</th><th>Transferred</th><th>Still to request</th><th>Free at source</th><th>State</th></tr></thead>
          <tbody>
            {needs.lines.map((l) => (
              <tr key={l.itemCode} className="border-b border-border" data-need={l.itemCode}>
                <td className="px-3 py-1.5">{l.itemCode}<div className="text-xs text-ink-tertiary">{l.itemName}</div></td>
                <td className="px-3">{l.sourceWarehouse ?? '—'}</td>
                <td className="px-3 tabular-nums">{qty.format(l.required)} {l.uom}{l.scrapAllowance > 0 && <div className="text-xs text-ink-tertiary">+{qty.format(l.scrapAllowance)} scrap allowance</div>}</td>
                <td className="px-3 tabular-nums">{qty.format(l.requested)}</td><td className="px-3 tabular-nums">{qty.format(l.approved)}</td>
                <td className="px-3 tabular-nums" data-transferred>{qty.format(l.transferred)}</td><td className="px-3 tabular-nums">{qty.format(l.stillToRequest)}</td>
                <td className={`px-3 tabular-nums ${l.stocked && l.availableAtSource < l.stillToRequest ? 'text-danger' : ''}`}>{l.stocked ? qty.format(l.availableAtSource) : '—'}</td>
                <td className="px-3"><span className={STATE_TONES[l.state] ?? 'badge-neutral'} data-state={l.state}>{l.state}</span></td>
              </tr>
            ))}
            {needs.lines.length === 0 && <tr><td colSpan={9} className="px-3 py-6 text-center text-sm text-ink-tertiary">This job card needs no material.</td></tr>}
          </tbody>
        </table>
      </div>
    </div>
  );
}

/** A request for the card's components, prefilled with what is still to request. Mounted only while open: one request key per opening. */
export function RequestDialog({ card, needs, onClose }: { card: JobCard; needs: CardRequirements; onClose: (saved: boolean) => void }) {
  const toast = useToast();
  const [key] = useState(newKey);
  const lines = needs.lines.filter((l) => l.stocked);
  const [rows, setRows] = useState<Record<string, string>>(() => Object.fromEntries(lines.map((l) => [l.itemCode, l.stillToRequest > 0 ? String(l.stillToRequest) : ''])));
  const [requiredBy, setRequiredBy] = useState(todayIso());
  const [remarks, setRemarks] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function save(submit: boolean) {
    setBusy(true);
    setError(null);
    try {
      const r = await jobCards.request(card.id, {
        requestKey: key, requiredBy: requiredBy || null, remarks: remarks || null, submit,
        lines: lines.filter((l) => Number(rows[l.itemCode] || 0) > 0).map((l) => ({ itemCode: l.itemCode, quantity: Number(rows[l.itemCode]), fromWarehouse: l.sourceWarehouse, remarks: null }))
      });
      toast.show({ variant: 'success', title: `${r.number} ${submit ? 'sent for approval' : 'saved as draft'}` });
      onClose(true);
    } catch (err) { setError(errorText(err)); setBusy(false); }
  }

  return (
    <Modal open onClose={() => onClose(false)} labelledBy="request-title">
      <form onSubmit={(e) => { e.preventDefault(); save(true); }} className="p-5 space-y-3 overflow-y-auto" data-dialog="request">
        <h2 id="request-title" className="font-semibold text-ink-primary">Request material for {card.number}</h2>
        <p className="text-sm text-ink-secondary">Stores approve the request, then transfer the material to the WIP warehouse {needs.wipWarehouse ?? ''}.</p>
        <table className="sheet"><thead><tr><th>Component</th><th>Still to request</th><th>Quantity</th></tr></thead>
          <tbody>{lines.map((l) => (
            <tr key={l.itemCode} className="border-b border-border">
              <td className="px-3 py-1.5">{l.itemCode}<div className="text-xs text-ink-tertiary">{l.itemName}</div></td>
              <td className="px-3 tabular-nums">{qty.format(l.stillToRequest)} {l.uom}</td>
              <td className="px-3"><input className="ctl w-28" type="number" min={0} step="any" aria-label={`Request ${l.itemCode}`} value={rows[l.itemCode] ?? ''} onChange={(e) => setRows((r) => ({ ...r, [l.itemCode]: e.target.value }))} /></td>
            </tr>))}
          </tbody>
        </table>
        <div className="grid grid-cols-2 gap-3">
          <Field label="Required by"><input className="ctl w-full" type="date" min={todayIso()} value={requiredBy} onChange={(e) => setRequiredBy(e.target.value)} /></Field>
          <Field label="Remarks"><input className="ctl w-full" maxLength={500} value={remarks} onChange={(e) => setRemarks(e.target.value)} /></Field>
        </div>
        <Fail text={error} />
        <div className="flex justify-end gap-2">
          <button type="button" className="btn-secondary" onClick={() => onClose(false)}>Close</button>
          <button type="button" className="btn-secondary" disabled={busy} onClick={() => save(false)}>Save draft</button>
          <button type="submit" className="btn-primary" disabled={busy}>Submit for approval</button>
        </div>
      </form>
    </Modal>
  );
}

/** Stores' decision: approve each line up to the requested quantity, or reject with a reason. */
function DecideDialog({ card, request, mode, onClose }: { card: JobCard; request: MaterialRequest; mode: 'approve' | 'reject' | 'cancel'; onClose: (saved: boolean) => void }) {
  const toast = useToast();
  const [rows, setRows] = useState<Record<string, string>>(() => Object.fromEntries(request.lines.map((l) => [l.itemCode, String(l.requestedQty)])));
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const title = mode === 'approve' ? `Approve ${request.number}` : mode === 'reject' ? `Reject ${request.number}` : `Cancel ${request.number}`;

  async function save(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const r = await jobCards.decide(card.id, request.id, mode, {
        version: request.version, reason: reason.trim() || null,
        lines: mode === 'approve' ? request.lines.map((l) => ({ itemCode: l.itemCode, approvedQty: Number(rows[l.itemCode] || 0) })) : undefined
      });
      toast.show({ variant: 'success', title: `${r.number}: ${REQUEST_WORDS[r.status] ?? r.status}` });
      onClose(true);
    } catch (err) { setError(errorText(err)); setBusy(false); }
  }

  return (
    <Modal open onClose={() => onClose(false)} labelledBy="decide-title">
      <form onSubmit={save} className="p-5 space-y-3 overflow-y-auto" data-dialog={mode}>
        <h2 id="decide-title" className="font-semibold text-ink-primary">{title}</h2>
        {mode === 'approve' && (
          <table className="sheet"><thead><tr><th>Component</th><th>Requested</th><th>Approve</th></tr></thead>
            <tbody>{request.lines.map((l) => (
              <tr key={l.itemCode} className="border-b border-border">
                <td className="px-3 py-1.5">{l.itemCode}</td><td className="px-3 tabular-nums">{qty.format(l.requestedQty)} {l.uom}</td>
                <td className="px-3"><input className="ctl w-28" type="number" min={0} max={l.requestedQty} step="any" aria-label={`Approve ${l.itemCode}`} value={rows[l.itemCode]} onChange={(e) => setRows((r) => ({ ...r, [l.itemCode]: e.target.value }))} /></td>
              </tr>))}
            </tbody>
          </table>
        )}
        <Field label={mode === 'approve' ? 'Note (optional)' : 'Reason'}>
          <input className="ctl w-full" maxLength={400} required={mode !== 'approve'} aria-label="Decision reason" value={reason} onChange={(e) => setReason(e.target.value)} autoFocus={mode !== 'approve'} />
        </Field>
        <Fail text={error} />
        <div className="flex justify-end gap-2">
          <button type="button" className="btn-secondary" onClick={() => onClose(false)}>Close</button>
          <button type="submit" className="btn-primary" disabled={busy}>{mode === 'approve' ? 'Approve' : mode === 'reject' ? 'Reject' : 'Cancel request'}</button>
        </div>
      </form>
    </Modal>
  );
}

/** The card's requests with the actions each role may take on them. */
export function RequestsPanel({ card, requests, canRequest, canApprove, canTransfer, onTransfer, onChanged }: {
  card: JobCard; requests: MaterialRequest[]; canRequest: boolean; canApprove: boolean; canTransfer: boolean; onTransfer: (r: MaterialRequest) => void; onChanged: () => void;
}) {
  const toast = useToast();
  const [deciding, setDeciding] = useState<{ r: MaterialRequest; mode: 'approve' | 'reject' | 'cancel' } | null>(null);
  async function submit(r: MaterialRequest) {
    try { await jobCards.decide(card.id, r.id, 'submit', { version: r.version, reason: null }); onChanged(); }
    catch (err) { toast.show({ variant: 'error', title: 'Not submitted', description: errorText(err) }); }
  }
  return (
    <div className="space-y-3" data-panel="requests">
      {requests.length === 0 && <div className="card text-sm text-ink-tertiary">No material has been requested for this job card.</div>}
      {requests.map((r) => (
        <div key={r.id} className="card space-y-2" data-request={r.number}>
          <div className="flex flex-wrap items-center gap-2">
            <h3 className="font-semibold text-ink-primary">{r.number}</h3><RequestStatus status={r.status} />
            <span className="text-xs text-ink-tertiary">by {r.requestedBy} · {stamp(r.createdAt)}{r.requiredBy ? ` · needed by ${day(r.requiredBy)}` : ''}</span>
            <span className="ml-auto flex flex-wrap gap-2">
              {canRequest && r.status === 'Draft' && <button className="btn-primary" onClick={() => submit(r)}>Submit</button>}
              {canApprove && r.status === 'PendingApproval' && <><button className="btn-primary" onClick={() => setDeciding({ r, mode: 'approve' })}>Approve</button><button className="btn-secondary" onClick={() => setDeciding({ r, mode: 'reject' })}>Reject</button></>}
              {canTransfer && (r.status === 'Approved' || r.status === 'PartiallyFulfilled') && <button className="btn-primary" onClick={() => onTransfer(r)}>Transfer material</button>}
              {canRequest && (r.status === 'Draft' || r.status === 'PendingApproval' || (r.status === 'Approved' && r.lines.every((l) => l.transferredQty === 0))) &&
                <button className="btn-secondary" onClick={() => setDeciding({ r, mode: 'cancel' })}>Cancel</button>}
            </span>
          </div>
          {(r.remarks || r.decisionReason) && <p className="text-sm text-ink-secondary">{r.remarks}{r.decisionReason ? <span> · {r.status === 'Rejected' ? 'Rejected' : r.status === 'Cancelled' ? 'Cancelled' : 'Note'}: {r.decisionReason}{r.decidedBy ? ` (${r.decidedBy})` : ''}</span> : null}</p>}
          <table className="sheet"><thead><tr><th>Component</th><th>From</th><th>Requested</th><th>Approved</th><th>Transferred</th><th>Remaining</th></tr></thead>
            <tbody>{r.lines.map((l) => (
              <tr key={l.id} className="border-b border-border">
                <td className="px-3 py-1.5">{l.itemCode}<div className="text-xs text-ink-tertiary">{l.itemName}</div></td><td className="px-3">{l.fromWarehouse ?? '—'}</td>
                <td className="px-3 tabular-nums">{qty.format(l.requestedQty)} {l.uom}</td><td className="px-3 tabular-nums">{l.approvedQty == null ? '—' : qty.format(l.approvedQty)}</td>
                <td className="px-3 tabular-nums">{qty.format(l.transferredQty)}</td><td className="px-3 tabular-nums">{qty.format(l.remainingQty)}</td>
              </tr>))}
            </tbody>
          </table>
        </div>
      ))}
      {deciding && <DecideDialog card={card} request={deciding.r} mode={deciding.mode} onClose={(saved) => { setDeciding(null); if (saved) onChanged(); }} />}
    </div>
  );
}

interface Row { quantity: string; from: string; batches: BatchAllocation[]; serials: string; fromBin: string; toBin: string }

/**
 * A transfer from the card to the work order's WIP warehouse: against an approved request (never more than it left open) or, for stores, without one.
 * Batch, serial numbers and bins are checked against SAP's settings by the server.
 */
export function TransferDialog({ card, needs, request, onClose }: { card: JobCard; needs: CardRequirements; request: MaterialRequest | null; onClose: (saved: boolean) => void }) {
  const toast = useToast();
  const [key] = useState(newKey);
  const lines = useMemo(() => request
    ? request.lines.filter((l) => l.remainingQty > 0).map((l) => ({ itemCode: l.itemCode, itemName: l.itemName, uom: l.uom, open: l.remainingQty, from: l.fromWarehouse ?? needs.sourceWarehouse ?? '' }))
    : needs.lines.filter((l: CardRequirement) => l.stocked).map((l) => ({ itemCode: l.itemCode, itemName: l.itemName, uom: l.uom, open: Math.max(0, l.required - l.transferred), from: l.sourceWarehouse ?? '' })), [needs, request]);
  const [rows, setRows] = useState<Record<string, Row>>(() => Object.fromEntries(lines.map((l) => [l.itemCode, { quantity: l.open > 0 ? String(l.open) : '', from: l.from, batches: [], serials: '', fromBin: '', toBin: '' }])));
  const [date, setDate] = useState(todayIso());
  const [reference, setReference] = useState('');
  const [remarks, setRemarks] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const set = (item: string, patch: Partial<Row>) => setRows((r) => ({ ...r, [item]: { ...r[item], ...patch } }));
  const same = lines.filter((l) => Number(rows[l.itemCode]?.quantity || 0) > 0 && rows[l.itemCode].from.toUpperCase() === (needs.wipWarehouse ?? '').toUpperCase());

  async function save(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const doc = await jobCards.transfer(card.id, request?.id ?? null, {
        requestKey: key, transferDate: date || null, referenceNo: reference || null, remarks: remarks || null,
        lines: lines.filter((l) => Number(rows[l.itemCode].quantity || 0) > 0).map((l) => {
          const r = rows[l.itemCode];
          const serials = r.serials.split(/[\s,]+/).map((s) => s.trim()).filter(Boolean);
          return { itemCode: l.itemCode, quantity: Number(r.quantity), fromWarehouse: r.from || null, batchNo: null, batches: r.batches.length ? r.batches : null, serialNos: serials.length ? serials : null, fromBin: r.fromBin.trim() || null, toBin: r.toBin.trim() || null };
        })
      });
      toast.show({
        variant: doc.docSapStatus === 'Failed' ? 'error' : 'success', title: `${doc.number} saved`,
        description: doc.docSapStatus === 'Posted' ? `SAP Inventory Transfer ${doc.sapDocNum}.` : doc.docSapStatus === 'NotPosted' ? 'Portal only – not posted to SAP.' : doc.sapError ?? SAP_WORDS[doc.docSapStatus]
      });
      onClose(true);
    } catch (err) { setError(errorText(err)); setBusy(false); }
  }

  return (
    <Modal open onClose={() => onClose(false)} labelledBy="card-transfer-title">
      <form onSubmit={save} className="p-5 space-y-3 overflow-y-auto" data-dialog="card-transfer">
        <h2 id="card-transfer-title" className="font-semibold text-ink-primary">Transfer material to {card.number}{request ? ` for ${request.number}` : ''}</h2>
        <p className="text-sm text-ink-secondary">To the work order's WIP warehouse <b>{needs.wipWarehouse ?? '(not set)'}</b>. {needs.sapPosting}</p>
        <div className="overflow-x-auto">
          <table className="sheet"><thead><tr><th>Component</th><th>Open</th><th>Quantity</th><th>From</th><th>Batch</th><th>Serial numbers</th><th>From bin</th><th>To bin</th></tr></thead>
            <tbody>{lines.map((l) => {
              const r = rows[l.itemCode];
              return (
                <tr key={l.itemCode} className="border-b border-border" data-transfer-line={l.itemCode}>
                  <td className="px-3 py-1.5">{l.itemCode}<div className="text-xs text-ink-tertiary">{l.itemName}</div></td>
                  <td className="px-3 tabular-nums">{qty.format(l.open)} {l.uom}</td>
                  <td className="px-3"><input className="ctl w-24" type="number" min={0} step="any" aria-label={`Transfer ${l.itemCode}`} value={r.quantity} onChange={(e) => set(l.itemCode, { quantity: e.target.value })} /></td>
                  <td className="px-3"><input className="ctl w-20" aria-label={`From ${l.itemCode}`} maxLength={20} value={r.from} disabled={!!request} onChange={(e) => set(l.itemCode, { from: e.target.value })} /></td>
                  <td className="px-3"><BatchCell itemCode={l.itemCode} itemName={l.itemName} source={r.from ? { kind: 'store', warehouse: r.from } : null} quantity={Number(r.quantity) || 0} value={r.batches}
                    onChange={(batches) => set(l.itemCode, { batches })} onQuantity={(q) => set(l.itemCode, { quantity: String(q) })} /></td>
                  <td className="px-3"><input className="ctl w-32" aria-label={`Serials ${l.itemCode}`} placeholder="S1, S2" value={r.serials} onChange={(e) => set(l.itemCode, { serials: e.target.value })} /></td>
                  <td className="px-3"><input className="ctl w-20" aria-label={`From bin ${l.itemCode}`} maxLength={228} value={r.fromBin} onChange={(e) => set(l.itemCode, { fromBin: e.target.value })} /></td>
                  <td className="px-3"><input className="ctl w-20" aria-label={`To bin ${l.itemCode}`} maxLength={228} value={r.toBin} onChange={(e) => set(l.itemCode, { toBin: e.target.value })} /></td>
                </tr>
              );
            })}</tbody>
          </table>
        </div>
        <p className="text-xs text-ink-tertiary">Batches are chosen from SAP's stock of the source warehouse (earliest expiry proposed); serial numbers and bins are needed only where SAP manages the item or warehouse that way. The server checks them all against SAP.</p>
        <div className="grid grid-cols-3 gap-3">
          <Field label="Posting date"><input className="ctl w-full" type="date" max={todayIso()} value={date} onChange={(e) => setDate(e.target.value)} /></Field>
          <Field label="Reference"><input className="ctl w-full" maxLength={100} value={reference} onChange={(e) => setReference(e.target.value)} /></Field>
          <Field label="Remarks"><input className="ctl w-full" maxLength={500} value={remarks} onChange={(e) => setRemarks(e.target.value)} /></Field>
        </div>
        {same.length > 0 && <p role="alert" className="text-danger text-sm">The source and the WIP warehouse must differ ({same.map((l) => l.itemCode).join(', ')}).</p>}
        <Fail text={error} />
        <div className="flex justify-end gap-2">
          <button type="button" className="btn-secondary" onClick={() => onClose(false)}>Close</button>
          <button type="submit" className="btn-primary" disabled={busy || same.length > 0 || !needs.wipWarehouse}>Transfer</button>
        </div>
      </form>
    </Modal>
  );
}

/** The card's transfer documents with their SAP state: document number, the error SAP gave, retry and reversal. */
export function TransfersPanel({ card, transfers, canTransfer, onChanged }: { card: JobCard; transfers: CardTransfer[]; canTransfer: boolean; onChanged: () => void }) {
  const toast = useToast();
  const [busy, setBusy] = useState(false);
  async function act(work: () => Promise<CardTransfer>, done: string) {
    setBusy(true);
    try { const d = await work(); toast.show({ variant: d.docSapStatus === 'Failed' ? 'error' : 'success', title: done, description: d.sapError ?? undefined }); onChanged(); }
    catch (err) { toast.show({ variant: 'error', title: 'Not done', description: errorText(err) }); }
    finally { setBusy(false); }
  }
  return (
    <div className="space-y-3" data-panel="transfers">
      {transfers.length === 0 && <div className="card text-sm text-ink-tertiary">No material has been transferred to this job card.</div>}
      {transfers.map((t) => (
        <div key={t.id} className="card space-y-2" data-transfer={t.number}>
          <div className="flex flex-wrap items-center gap-2">
            <h3 className="font-semibold text-ink-primary">{t.number}</h3>
            <Link className="text-xs text-brand-600 hover:underline" to={`/ppc/work-orders/${t.workOrderId}/transfer`}>{t.workOrderNumber} transfers</Link>
            <span className={t.status === 'Reversed' ? 'badge-neutral' : 'badge-success'}>{t.status}</span>
            <SapStatus status={t.docSapStatus} />
            {t.sapDocNum != null && <span className="text-sm" data-sap-doc>SAP Inventory Transfer {t.sapDocNum} (DocEntry {t.sapDocEntry})</span>}
            {t.sapReversalDocNum != null && <span className="text-sm">reversed in SAP by {t.sapReversalDocNum}</span>}
            <span className="text-xs text-ink-tertiary">{day(t.transferDate)} · to {t.toWarehouse} · by {t.createdBy}{t.materialRequestNumber ? ` · for ${t.materialRequestNumber}` : ''}</span>
            <span className="ml-auto flex gap-2">
              {canTransfer && t.status === 'Posted' && (t.docSapStatus === 'Pending' || t.docSapStatus === 'Failed') &&
                <button className="btn-primary" disabled={busy} onClick={() => act(() => jobCards.retrySap(card.id, t.id), `${t.number}: SAP posting retried`)}>Retry SAP posting</button>}
              {canTransfer && t.status === 'Posted' && t.docSapStatus !== 'Pending' &&
                <button className="btn-secondary" disabled={busy} onClick={() => { const why = window.prompt(`Why is ${t.number} reversed?`); if (why?.trim()) act(() => jobCards.reverse(card.id, t.id, why.trim()), `${t.number} reversed`); }}>Reverse</button>}
            </span>
          </div>
          {t.sapError && <p className="text-sm text-danger" data-sap-error>SAP: {t.sapError}</p>}
          {t.reversalReason && <p className="text-sm text-ink-secondary">Reversed by {t.reversedBy}: {t.reversalReason}</p>}
          <table className="sheet"><thead><tr><th>Component</th><th>Quantity</th><th>From</th><th>To</th><th>Batch</th><th>Serials</th><th>Bins</th></tr></thead>
            <tbody>{t.lines.map((l) => (
              <tr key={l.movementId} className="border-b border-border">
                <td className="px-3 py-1.5">{l.itemCode}</td><td className="px-3 tabular-nums">{qty.format(l.quantity)} {l.uom}</td><td className="px-3">{l.fromWarehouse}</td><td className="px-3">{l.toWarehouse}</td>
                <td className="px-3">{l.batchNo ?? '—'}</td><td className="px-3 text-xs">{l.serialNos ?? '—'}</td><td className="px-3 text-xs">{l.fromBin || l.toBin ? `${l.fromBin ?? '—'} → ${l.toBin ?? '—'}` : '—'}</td>
              </tr>))}
            </tbody>
          </table>
        </div>
      ))}
    </div>
  );
}

/** Every movement of the card's material, oldest first. */
export function MaterialHistory({ cardId, version }: { cardId: number; version: number }) {
  const rows = useLoad(() => jobCards.movements(cardId), `card-moves:${cardId}:${version}`);
  if (rows.loading && !rows.data) return <LoadingState />;
  if (rows.error) return <ErrorState message={rows.error} onRetry={rows.reload} />;
  return (
    <div className="card p-0 overflow-x-auto">
      <table className="sheet" data-table="material-history">
        <thead><tr><th>Date</th><th>Type</th><th>Component</th><th>Quantity</th><th>From</th><th>To</th><th>Batch</th><th>Document</th><th>Status</th><th>By</th></tr></thead>
        <tbody>
          {(rows.data ?? []).map((m) => (
            <tr key={m.id} className="border-b border-border">
              <td className="px-3 py-1.5">{day(m.movementDate)}</td><td className="px-3">{m.movementType}</td><td className="px-3">{m.itemCode}</td><td className="px-3 tabular-nums">{qty.format(m.quantity)} {m.uom}</td>
              <td className="px-3">{m.fromWarehouse ?? '—'}</td><td className="px-3">{m.toWarehouse ?? '—'}</td><td className="px-3">{m.batchNo ?? '—'}</td>
              <td className="px-3">{m.transferNumber ?? m.referenceNo ?? '—'}{m.sapDocRef ? <div className="text-xs text-ink-tertiary">{m.sapDocRef}</div> : null}</td>
              <td className="px-3">{m.status}{m.reversalReason ? <div className="text-xs text-ink-tertiary">{m.reversalReason}</div> : null}</td><td className="px-3">{m.createdBy}</td>
            </tr>
          ))}
          {(rows.data ?? []).length === 0 && <tr><td colSpan={10} className="px-3 py-6 text-center text-sm text-ink-tertiary">No material movement on this job card yet.</td></tr>}
        </tbody>
      </table>
    </div>
  );
}

/** Production reported on the card, with scrap and the rejection reason from the completion form. */
export function ProductionHistory({ cardId, version }: { cardId: number; version: number }) {
  const rows = useLoad(() => jobCards.production(cardId), `card-prod:${cardId}:${version}`);
  if (rows.loading && !rows.data) return <LoadingState />;
  if (rows.error) return <ErrorState message={rows.error} onRetry={rows.reload} />;
  return (
    <div className="card p-0 overflow-x-auto">
      <table className="sheet" data-table="production-history">
        <thead><tr><th>Date</th><th>Completed</th><th>Rejected</th><th>Scrap</th><th>Rejection reason</th><th>Operator</th><th>Shift</th><th>Remarks</th><th>Reported by</th><th>Status</th></tr></thead>
        <tbody>
          {(rows.data ?? []).map((r) => (
            <tr key={r.id} className="border-b border-border" data-report={r.id}>
              <td className="px-3 py-1.5">{day(r.productionDate)}</td><td className="px-3 tabular-nums">{qty.format(r.goodQty)}</td><td className="px-3 tabular-nums">{qty.format(r.rejectedQty)}</td>
              <td className="px-3 tabular-nums">{qty.format(r.scrapQty)}</td><td className="px-3">{r.rejectionReason ?? '—'}</td><td className="px-3">{r.operatorName}</td><td className="px-3">{r.shift ?? '—'}</td>
              <td className="px-3">{r.remarks ?? '—'}</td><td className="px-3">{r.reportedBy} · {stamp(r.reportedAt)}</td><td className="px-3">{r.reversedAt ? `Reversed: ${r.reversalReason ?? ''}` : 'Posted'}</td>
            </tr>
          ))}
          {(rows.data ?? []).length === 0 && <tr><td colSpan={10} className="px-3 py-6 text-center text-sm text-ink-tertiary">Nothing reported on this job card yet.</td></tr>}
        </tbody>
      </table>
    </div>
  );
}

const local = (d: Date) => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);

/** The completion form: the last quantities, scrap and the reason for rejections, the actual times, operator and remarks; then the card is completed. */
export function CompleteDialog({ card, startedAt, onClose }: { card: JobCard; startedAt: string | null; onClose: (saved: boolean) => void }) {
  const toast = useToast();
  const users = useUsers();
  const [key] = useState(newKey);
  const [good, setGood] = useState(card.remainingQty > 0 ? String(card.remainingQty) : '0');
  const [rejected, setRejected] = useState('0');
  const [scrap, setScrap] = useState('0');
  const [why, setWhy] = useState('');
  const [start, setStart] = useState(startedAt ? local(new Date(startedAt)) : '');
  const [end, setEnd] = useState(local(new Date()));
  const [who, setWho] = useState(card.operatorName ?? '');
  const [remarks, setRemarks] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const total = Number(good || 0) + Number(rejected || 0);
  const problem = Number(scrap || 0) > Number(rejected || 0) ? 'Scrap is part of the rejected units: it cannot be more than the rejected quantity.'
    : total > card.remainingQty ? `Only ${qty.format(card.remainingQty)} units are left on this card.`
    : Number(rejected || 0) > 0 && !why.trim() ? 'Give the reason for the rejected units.'
    : total <= 0 && card.goodQty + card.rejectedQty <= 0 ? 'Enter the completed or rejected quantity.' : null;

  async function save(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await jobCards.complete(card.id, {
        requestKey: key, version: card.version, completedQty: Number(good || 0), rejectedQty: Number(rejected || 0), scrapQty: Number(scrap || 0),
        startTime: start ? new Date(start).toISOString() : null, endTime: end ? new Date(end).toISOString() : null, operatorName: who || null, remarks: remarks || null, rejectionReason: why.trim() || null
      });
      toast.show({ variant: 'success', title: `${card.number} completed` });
      onClose(true);
    } catch (err) { setError(errorText(err)); setBusy(false); }
  }

  return (
    <Modal open onClose={() => onClose(false)} labelledBy="complete-title">
      <form onSubmit={save} className="p-5 space-y-3 overflow-y-auto" data-dialog="complete">
        <h2 id="complete-title" className="font-semibold text-ink-primary">Complete {card.number}</h2>
        <p className="text-sm text-ink-secondary">{qty.format(card.remainingQty)} of {qty.format(card.quantity)} units still to report. Already reported: {qty.format(card.goodQty)} completed, {qty.format(card.rejectedQty)} rejected.</p>
        <div className="grid grid-cols-3 gap-3">
          <Field label="Completed quantity"><input className="ctl w-full" type="number" min={0} step="any" value={good} onChange={(e) => setGood(e.target.value)} autoFocus /></Field>
          <Field label="Rejected quantity"><input className="ctl w-full" type="number" min={0} step="any" value={rejected} onChange={(e) => setRejected(e.target.value)} /></Field>
          <Field label="Scrap quantity"><input className="ctl w-full" type="number" min={0} step="any" value={scrap} onChange={(e) => setScrap(e.target.value)} /></Field>
        </div>
        <Field label="Rejection reason"><input className="ctl w-full" maxLength={400} value={why} onChange={(e) => setWhy(e.target.value)} disabled={Number(rejected || 0) <= 0} /></Field>
        <div className="grid grid-cols-3 gap-3">
          <Field label="Actual start"><input className="ctl w-full" type="datetime-local" value={start} onChange={(e) => setStart(e.target.value)} /></Field>
          <Field label="Actual end"><input className="ctl w-full" type="datetime-local" value={end} onChange={(e) => setEnd(e.target.value)} /></Field>
          <Field label="Operator">
            <select className="ctl w-full" required value={who} onChange={(e) => setWho(e.target.value)}>
              <option value="">Choose…</option>{(users.data ?? []).map((u) => <option key={u.code} value={u.code}>{u.name ?? u.code}</option>)}
            </select>
          </Field>
        </div>
        <Field label="Remarks"><input className="ctl w-full" maxLength={500} value={remarks} onChange={(e) => setRemarks(e.target.value)} /></Field>
        {problem && <p className="text-sm text-warning" data-complete-problem>{problem}</p>}
        <Fail text={error} />
        <div className="flex justify-end gap-2">
          <button type="button" className="btn-secondary" onClick={() => onClose(false)}>Close</button>
          <button type="submit" className="btn-primary" disabled={busy || !!problem}>Complete job card</button>
        </div>
      </form>
    </Modal>
  );
}

/** Pause needs a reason; it is kept on the downtime log. */
export function PauseDialog({ card, onClose }: { card: JobCard; onClose: (saved: boolean) => void }) {
  const toast = useToast();
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const REASONS = ['Waiting for material', 'Machine breakdown', 'Quality hold', 'Tool change', 'Shift end', 'Power failure'];
  async function save(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    try { await execution.moveCard(card.id, 'Paused', card.version, reason.trim()); toast.show({ variant: 'success', title: `${card.number} paused` }); onClose(true); }
    catch (err) { setError(errorText(err)); setBusy(false); }
  }
  return (
    <Modal open onClose={() => onClose(false)} labelledBy="pause-title">
      <form onSubmit={save} className="p-5 space-y-3" data-dialog="pause">
        <h2 id="pause-title" className="font-semibold text-ink-primary">Pause {card.number}</h2>
        <div className="flex flex-wrap gap-2">{REASONS.map((r) => <button key={r} type="button" className={`rounded-full border px-3 py-1 text-sm ${reason === r ? 'border-brand-600 text-brand-600' : 'border-border'}`} onClick={() => setReason(r)}>{r}</button>)}</div>
        <Field label="Pause reason"><input className="ctl w-full" required maxLength={200} value={reason} onChange={(e) => setReason(e.target.value)} autoFocus /></Field>
        <Fail text={error} />
        <div className="flex justify-end gap-2">
          <button type="button" className="btn-secondary" onClick={() => onClose(false)}>Close</button>
          <button type="submit" className="btn-primary" disabled={busy || !reason.trim()}>Pause</button>
        </div>
      </form>
    </Modal>
  );
}
