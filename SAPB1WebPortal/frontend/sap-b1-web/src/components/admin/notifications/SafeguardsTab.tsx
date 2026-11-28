import { useEffect, useState } from 'react';
import { ErrorState, LoadingState } from '../../StateViews';
import Modal from '../../ui/Modal';
import { useToast } from '../../../context/ToastContext';
import { getNotificationSettings, saveNotificationSettings, type NotificationSettings } from '../../../api/notifications';

type Flag = 'allowCustomerEmails' | 'allowSupplierEmails' | 'allowTypedExternal' | 'allowTestSend';

const SWITCHES: { key: Flag; label: string; help: string; external: boolean }[] = [
  { key: 'allowCustomerEmails', label: 'Allow customer notifications', help: 'Addresses held on a SAP customer, whatever their domain.', external: true },
  { key: 'allowSupplierEmails', label: 'Allow supplier notifications', help: 'Addresses held on a SAP supplier, whatever their domain.', external: true },
  { key: 'allowTypedExternal', label: 'Allow manually typed external recipients', help: 'Addresses that are not in any portal directory.', external: true },
  { key: 'allowTestSend', label: 'Allow test sending', help: 'Sends one real message, only to an address on the test list below.', external: false }
];

export default function SafeguardsTab() {
  const { show } = useToast();
  const [saved, setSaved] = useState<NotificationSettings | null>(null);
  const [form, setForm] = useState<NotificationSettings | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [confirming, setConfirming] = useState(false);
  const [saving, setSaving] = useState(false);
  const [reload, setReload] = useState(0);

  useEffect(() => {
    let live = true;
    setError(null);
    getNotificationSettings().then((s) => { if (live) { setSaved(s); setForm(s); } }).catch((e: Error) => { if (live) setError(e.message); });
    return () => { live = false; };
  }, [reload]);

  if (error) return <div className="card"><ErrorState message={error} onRetry={() => setReload((n) => n + 1)} /></div>;
  if (!form || !saved) return <LoadingState />;

  const opening = SWITCHES.filter((s) => form[s.key] && !saved[s.key]);
  const set = <K extends keyof NotificationSettings>(key: K, v: NotificationSettings[K]) => setForm((f) => (f ? { ...f, [key]: v } : f));

  async function save(confirm: boolean) {
    if (!form) return;
    setSaving(true);
    setSaveError(null);
    try {
      const next = await saveNotificationSettings({ ...form, confirm });
      setSaved(next);
      setForm(next);
      show({ variant: 'success', title: 'Safeguard settings saved' });
    } catch (e) {
      setSaveError((e as Error).message);
    } finally {
      setSaving(false);
      setConfirming(false);
    }
  }

  return (
    <div className="space-y-3 max-w-3xl">
      <div className="card text-sm space-y-1">
        <p className="text-ink-primary font-medium">Production sending is not available in this version.</p>
        <p className="text-ink-secondary">Inactive salespersons never receive anything. No setting or rule can change that.</p>
        <p className="text-ink-secondary">
          Sender: {saved.senderEmail ?? 'not set up'}{saved.senderEmail && !saved.smtpPasswordSet ? ' (password not set)' : ''}. Set it under Email Configuration.
        </p>
        {saved.senderIsPersonalMailbox && <p className="text-warning">This is a personal mailbox. Use a dedicated company mailbox before real notifications are sent.</p>}
      </div>

      <div className="card space-y-4">
        {SWITCHES.map((s) => (
          <label key={s.key} className="flex items-start gap-3 cursor-pointer">
            <input type="checkbox" className="h-4 w-4 mt-0.5 accent-brand-600" aria-label={s.label} checked={form[s.key]}
              disabled={s.external && !saved.canChangeExternal && !saved[s.key]} onChange={(e) => set(s.key, e.target.checked)} />
            <span className="text-sm">
              <span className="block text-ink-primary">{s.label}</span>
              <span className="block text-ink-tertiary text-xs">{s.help}</span>
            </span>
          </label>
        ))}
        {([
          ['approvedDomains', 'Approved external domains (optional)', 'Only narrows what is switched on above; it never allows anything by itself. Separate with ;'],
          ['testRecipients', 'Test recipient addresses', 'Your own staff only, at most 10.'],
          ['administratorEmails', 'Portal administrator addresses', 'Used by the "Portal administrator" recipient.']
        ] as const).map(([key, label, help]) => (
          <div key={key}>
            <label className="block text-sm font-medium text-ink-secondary mb-1.5" htmlFor={`ns-${key}`}>{label}</label>
            <input id={`ns-${key}`} className="input-field" value={form[key] ?? ''} disabled={key === 'approvedDomains' && !saved.canChangeExternal} onChange={(e) => set(key, e.target.value)} />
            <p className="text-xs text-ink-tertiary mt-1">{help}</p>
          </div>
        ))}
        <div>
          <label className="block text-sm font-medium text-ink-secondary mb-1.5" htmlFor="ns-hourlyLimit">Emails per hour</label>
          <input id="ns-hourlyLimit" type="number" min={1} max={saved.maxHourlyLimit} className="input-field sm:max-w-[10rem]" value={form.hourlyLimit || ''}
            onChange={(e) => set('hourlyLimit', Number(e.target.value))} />
          <p className="text-xs text-ink-tertiary mt-1">At most {saved.maxHourlyLimit}, queued and test messages together. Message bodies are kept for {saved.bodyRetentionDays} days.</p>
        </div>
        {saveError && <p role="alert" className="text-sm text-danger">{saveError}</p>}
        <button className="btn-primary" disabled={saving} onClick={() => (opening.length ? setConfirming(true) : save(false))}>{saving ? 'Saving…' : 'Save settings'}</button>
      </div>

      <Modal open={confirming} onClose={() => setConfirming(false)} labelledBy="safeguard-confirm-title">
        <div className="p-5 space-y-3">
          <h2 id="safeguard-confirm-title" className="font-semibold text-ink-primary">Switch this on?</h2>
          <ul className="text-sm text-ink-secondary list-disc pl-5">{opening.map((s) => <li key={s.key}>{s.label}</li>)}</ul>
          <div className="flex justify-end gap-2">
            <button className="btn-secondary" onClick={() => setConfirming(false)}>Cancel</button>
            <button className="btn-primary" disabled={saving} onClick={() => save(true)}>Yes, switch on</button>
          </div>
        </div>
      </Modal>
    </div>
  );
}
