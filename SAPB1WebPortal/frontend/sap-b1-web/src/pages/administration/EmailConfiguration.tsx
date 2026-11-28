import { useEffect, useState } from 'react';
import { ErrorState, LoadingState } from '../../components/StateViews';
import Tabs from '../../components/ui/Tabs';
import Modal from '../../components/ui/Modal';
import SmtpSettingsTab from '../../components/admin/email/SmtpSettingsTab';
import SalespersonEmailTab from '../../components/admin/email/SalespersonEmailTab';
import TestEmailTab from '../../components/admin/email/TestEmailTab';
import { getEmailSettings, setEmailEnabled, type EmailSettings } from '../../api/email';
import { useAuth } from '../../context/AuthContext';
import { useToast } from '../../context/ToastContext';

export default function EmailConfigurationPage() {
  const { hasPermission } = useAuth();
  const { show } = useToast();
  const can = (action: string) => hasPermission('EmailConfiguration', undefined, action);
  const [settings, setSettings] = useState<EmailSettings | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [reload, setReload] = useState(0);
  const [confirmDisable, setConfirmDisable] = useState(false);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    let live = true;
    setError(null);
    getEmailSettings()
      .then((s) => { if (live) setSettings(s); })
      .catch((e: Error) => { if (live) setError(e.message); });
    return () => { live = false; };
  }, [reload]);

  async function toggle(enabled: boolean) {
    setBusy(true);
    try {
      setSettings(await setEmailEnabled(enabled));
      show({ variant: 'success', title: enabled ? 'Email service enabled' : 'Email service disabled' });
    } catch (e) {
      show({ variant: 'error', title: 'Could not change the email service', description: (e as Error).message });
    } finally {
      setBusy(false);
      setConfirmDisable(false);
    }
  }

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h1 className="text-xl sm:text-2xl font-semibold text-ink-primary">Email Configuration</h1>
          <p className="text-sm text-ink-secondary mt-0.5">Outgoing SMTP settings and salesperson email addresses. No automatic emails are sent yet, and customer emails are disabled.</p>
        </div>
        {settings?.configured && (
          <div className="flex items-center gap-2">
            <span className={settings.isEnabled ? 'badge-success' : 'badge-neutral'}>{settings.isEnabled ? 'Service enabled' : 'Service disabled'}</span>
            {can('Edit') && (
              <button className="btn-secondary" disabled={busy} onClick={() => (settings.isEnabled ? setConfirmDisable(true) : toggle(true))}>
                {settings.isEnabled ? 'Disable service' : 'Enable service'}
              </button>
            )}
          </div>
        )}
      </div>

      {error ? (
        <div className="card"><ErrorState message={error} onRetry={() => setReload((n) => n + 1)} /></div>
      ) : !settings ? (
        <LoadingState />
      ) : (
        <Tabs
          tabs={[
            { key: 'smtp', label: 'SMTP Settings', content: <SmtpSettingsTab settings={settings} onChange={setSettings} canEdit={can('Edit')} /> },
            { key: 'map', label: 'Salesperson Email Mapping', content: <SalespersonEmailTab canManage={can('ManageMappings')} /> },
            { key: 'test', label: 'Test Email', content: <TestEmailTab settings={settings} onTested={() => getEmailSettings().then(setSettings).catch(() => undefined)} canTest={can('SendTest')} /> }
          ]}
        />
      )}

      <Modal open={confirmDisable} onClose={() => setConfirmDisable(false)} labelledBy="disable-email-title">
        <div className="p-5 space-y-3">
          <h2 id="disable-email-title" className="font-semibold text-ink-primary">Disable the email service?</h2>
          <p className="text-sm text-ink-secondary">The saved settings are kept. Portal emails will not be sent while the service is disabled; connection tests and test emails still work.</p>
          <div className="flex justify-end gap-2">
            <button className="btn-secondary" onClick={() => setConfirmDisable(false)}>Cancel</button>
            <button className="btn-primary" disabled={busy} onClick={() => toggle(false)}>Disable</button>
          </div>
        </div>
      </Modal>
    </div>
  );
}
