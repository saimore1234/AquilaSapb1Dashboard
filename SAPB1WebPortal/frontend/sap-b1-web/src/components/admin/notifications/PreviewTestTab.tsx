import { useEffect, useState } from 'react';
import { ErrorState, LoadingState } from '../../StateViews';
import { getSampleOptions, previewNotification, testSendNotification, type Preview, type SampleOptions, type SampleRequest } from '../../../api/notifications';

/** Recipient types that need no extra value; these can be tried without writing a rule. */
const QUICK_TYPES: Record<string, string> = {
  AssignedSalesperson: 'Assigned salesperson',
  SalespersonManager: "Salesperson's manager",
  PortalAdministrator: 'Portal administrator',
  Customer: 'Customer',
  Supplier: 'Supplier'
};

export default function PreviewTestTab() {
  const [options, setOptions] = useState<SampleOptions | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [reload, setReload] = useState(0);
  const [ruleId, setRuleId] = useState('');
  const [eventId, setEventId] = useState('sales.invoice.created');
  const [types, setTypes] = useState<string[]>(['AssignedSalesperson', 'SalespersonManager']);
  const [role, setRole] = useState('');
  const [salesperson, setSalesperson] = useState('');
  const [partnerEmail, setPartnerEmail] = useState('');
  const [preview, setPreview] = useState<Preview | null>(null);
  const [previewError, setPreviewError] = useState<string | null>(null);
  const [testTo, setTestTo] = useState('');
  const [confirm, setConfirm] = useState(false);
  const [testResult, setTestResult] = useState<{ success: boolean; message: string } | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    let live = true;
    setError(null);
    getSampleOptions().then((o) => { if (live) { setOptions(o); setTestTo(o.testRecipients[0] ?? ''); } }).catch((e: Error) => { if (live) setError(e.message); });
    return () => { live = false; };
  }, [reload]);

  if (error) return <div className="card"><ErrorState message={error} onRetry={() => setReload((n) => n + 1)} /></div>;
  if (!options) return <LoadingState />;

  const event = options.events.find((e) => e.id === eventId);
  const available = Object.keys(QUICK_TYPES).filter((t) => event?.recipientTypes.includes(t));

  function request(): SampleRequest {
    const base: SampleRequest = { salespersonCode: salesperson ? Number(salesperson) : undefined, customerEmail: partnerEmail || undefined, supplierEmail: partnerEmail || undefined };
    if (ruleId) return { ...base, ruleId: Number(ruleId) };
    const recipients: SampleRequest['recipients'] = types.filter((t) => available.includes(t)).map((t) => ({ kind: 'To', type: t }));
    if (role) recipients.push({ kind: 'Cc', type: 'UsersWithRole', value: role });
    return { ...base, eventId, recipients };
  }

  /** Any change to the choices makes an earlier preview and result out of date. */
  const choose = <T,>(setter: (v: T) => void) => (v: T) => { setter(v); setPreview(null); setTestResult(null); setConfirm(false); };

  async function runPreview() {
    setBusy(true);
    setPreviewError(null);
    setTestResult(null);
    try {
      setPreview(await previewNotification(request()));
    } catch (e) {
      setPreview(null);
      setPreviewError((e as Error).message);
    } finally {
      setBusy(false);
    }
  }

  async function runTest() {
    setBusy(true);
    setTestResult(null);
    try {
      setTestResult(await testSendNotification({ ...request(), testRecipient: testTo, confirm }));
    } catch (e) {
      setTestResult({ success: false, message: (e as Error).message });
    } finally {
      setBusy(false);
      setConfirm(false);
    }
  }

  return (
    <div className="space-y-3">
      <div className="card space-y-3">
        <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
          <label className="text-sm text-ink-secondary">Rule
            <select className="input-field mt-1" aria-label="Rule" value={ruleId} onChange={(e) => choose(setRuleId)(e.target.value)}>
              <option value="">No rule: choose recipients below</option>
              {options.rules.map((r) => <option key={r.id} value={r.id}>{r.name} ({r.status})</option>)}
            </select>
          </label>
          {!ruleId && (
            <label className="text-sm text-ink-secondary">Event
              <select className="input-field mt-1" aria-label="Event" value={eventId} onChange={(e) => choose(setEventId)(e.target.value)}>
                {options.events.map((e) => <option key={e.id} value={e.id}>{e.category}: {e.name}</option>)}
              </select>
            </label>
          )}
          <label className="text-sm text-ink-secondary">Sample salesperson
            <select className="input-field mt-1" aria-label="Sample salesperson" value={salesperson} onChange={(e) => choose(setSalesperson)(e.target.value)}>
              <option value="">None</option>
              {options.salespersons.map((s) => <option key={s.code} value={s.code}>{s.name}</option>)}
            </select>
          </label>
          <label className="text-sm text-ink-secondary">Customer or supplier address (optional)
            <input className="input-field mt-1" aria-label="Customer or supplier address" value={partnerEmail} onChange={(e) => choose(setPartnerEmail)(e.target.value)} />
          </label>
          {!ruleId && (
            <label className="text-sm text-ink-secondary">Also copy users with role
              <select className="input-field mt-1" aria-label="Role" value={role} onChange={(e) => choose(setRole)(e.target.value)}>
                <option value="">None</option>
                {options.roles.map((r) => <option key={r} value={r}>{r}</option>)}
              </select>
            </label>
          )}
        </div>
        {!ruleId && (
          <div className="flex flex-wrap gap-3">
            {available.map((t) => (
              <label key={t} className="flex items-center gap-2 text-sm text-ink-primary">
                <input type="checkbox" className="h-4 w-4 accent-brand-600" checked={types.includes(t)} onChange={(e) => choose(setTypes)(e.target.checked ? [...types, t] : types.filter((x) => x !== t))} />
                {QUICK_TYPES[t]}
              </label>
            ))}
          </div>
        )}
        <button className="btn-primary" disabled={busy} onClick={runPreview}>Preview recipients and message</button>
        <p className="text-xs text-ink-tertiary">Preview sends nothing. Values that are not chosen here are made-up samples.</p>
        {previewError && <p role="alert" className="text-sm text-danger">{previewError}</p>}
      </div>

      {preview && (
        <>
          <div className="card p-0 overflow-x-auto">
            <div className="px-4 py-3 text-sm text-ink-secondary border-b border-border">
              {preview.eventName} · conditions: {preview.conditionsText} {preview.conditionsMet ? '(met)' : '(NOT met: nothing would be sent)'} · {preview.eligibleCount} recipient(s)
              {preview.addressesMasked && ' · addresses are partly hidden for your login'}
            </div>
            <table className="w-full text-sm">
              <thead>
                <tr className="text-left text-xs uppercase tracking-wide text-ink-tertiary border-b border-border">
                  {['Type', 'Source', 'Name', 'Address', 'Eligible', 'Why excluded'].map((h) => <th key={h} className="px-3 py-2.5 font-medium whitespace-nowrap">{h}</th>)}
                </tr>
              </thead>
              <tbody>
                {preview.recipients.length === 0 && <tr><td className="px-3 py-3 text-ink-secondary" colSpan={6}>No recipient entries.</td></tr>}
                {preview.recipients.map((r, i) => (
                  <tr key={i} className="border-b border-border last:border-0 align-top">
                    <td className="px-3 py-2">{r.kind.toUpperCase()}</td>
                    <td className="px-3 py-2">{QUICK_TYPES[r.source] ?? r.source.replace(/([a-z])([A-Z])/g, '$1 $2')}</td>
                    <td className="px-3 py-2">{r.name ?? '—'}</td>
                    <td className="px-3 py-2">{r.address ?? '—'}</td>
                    <td className="px-3 py-2"><span className={r.eligible ? 'badge-success' : 'badge-neutral'}>{r.eligible ? 'Yes' : 'No'}</span></td>
                    <td className="px-3 py-2 text-ink-secondary min-w-[16rem]">{r.reason ?? ''}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          <div className="card space-y-2">
            <div className="text-sm"><span className="text-ink-tertiary">Subject:</span> <span className="text-ink-primary">{preview.subject}</span></div>
            {/* the message is shown in a sandbox: no scripts, forms or navigation */}
            <iframe title="Message preview" sandbox="" srcDoc={preview.html ?? ''} className="w-full h-64 bg-white rounded-lg border border-border" />
          </div>
        </>
      )}

      <div className="card space-y-3 border-2 border-warning">
        <div className="flex items-center gap-2"><span className="badge-warning">TEST MODE</span><span className="text-sm text-ink-secondary">One message to one test address. The recipients above never receive it.</span></div>
        {!options.testSendOn ? (
          <p className="text-sm text-ink-secondary">Test sending is switched off. It can be switched on under Safeguard settings.</p>
        ) : (
          <>
            <label className="block text-sm text-ink-secondary sm:max-w-sm">Test recipient
              <select className="input-field mt-1" aria-label="Test recipient" value={testTo} onChange={(e) => setTestTo(e.target.value)}>
                {options.testRecipients.map((a) => <option key={a} value={a}>{a}</option>)}
              </select>
            </label>
            <label className="flex items-center gap-2 text-sm text-ink-primary">
              <input type="checkbox" className="h-4 w-4 accent-brand-600" aria-label="Confirm test send" checked={confirm} onChange={(e) => setConfirm(e.target.checked)} />
              Send a real test message to {testTo || '…'}
            </label>
            <button className="btn-secondary" disabled={busy || !confirm || !testTo} onClick={runTest}>Send test message</button>
          </>
        )}
        {testResult && <p role="status" className={`text-sm ${testResult.success ? 'text-success' : 'text-danger'}`}>{testResult.success ? 'Sent. ' : 'Not sent. '}{testResult.message}</p>}
      </div>
    </div>
  );
}
