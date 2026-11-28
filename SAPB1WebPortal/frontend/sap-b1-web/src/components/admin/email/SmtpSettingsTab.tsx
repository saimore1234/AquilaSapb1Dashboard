import { useState } from 'react';
import { removeSmtpPassword, saveEmailSettings, setSmtpPassword, type EmailSettings, type SaveEmailSettings } from '../../../api/email';
import { useToast } from '../../../context/ToastContext';

const PRESETS = {
  m365: {
    label: 'Microsoft 365', host: 'smtp.office365.com', port: 587, encryption: 'StartTls' as const,
    note: 'The mailbox must have "Authenticated SMTP" allowed by your Microsoft 365 administrator, and accounts with multi-factor sign-in need an app password. Microsoft is retiring password sign-in for SMTP, and some tenants already require OAuth, which this version does not support.'
  },
  gmail: {
    label: 'Gmail / Google Workspace', host: 'smtp.gmail.com', port: 587, encryption: 'StartTls' as const,
    note: 'Google does not accept the normal account password. Turn on 2-Step Verification and use an App Password. A Workspace administrator can block app passwords.'
  },
  generic: { label: 'Other SMTP server', host: '', port: 587, encryption: 'StartTls' as const, note: 'Ask your mail administrator for the host, port, encryption mode and whether sign-in is required.' }
};

type PresetKey = keyof typeof PRESETS;

const toForm = (s: EmailSettings): SaveEmailSettings => ({
  smtpHost: s.smtpHost, smtpPort: s.smtpPort, encryption: s.encryption, useAuthentication: s.useAuthentication, username: s.username ?? '',
  senderEmail: s.senderEmail, senderName: s.senderName ?? '', defaultCc: s.defaultCc ?? '', defaultBcc: s.defaultBcc ?? ''
});

const dateTime = (v: string | null) => (v ? new Date(v).toLocaleString('en-IN', { dateStyle: 'medium', timeStyle: 'short' }) : '—');

function Field({ label, hint, children }: { label: string; hint?: string; children: React.ReactNode }) {
  return (
    <label className="block">
      <span className="block text-xs font-medium text-ink-secondary mb-1">{label}</span>
      {children}
      {hint && <span className="block text-xs text-ink-tertiary mt-1">{hint}</span>}
    </label>
  );
}

export default function SmtpSettingsTab({ settings, onChange, canEdit }: { settings: EmailSettings; onChange: (s: EmailSettings) => void; canEdit: boolean }) {
  const { show } = useToast();
  const [form, setForm] = useState<SaveEmailSettings>(() => toForm(settings));
  const [preset, setPreset] = useState<PresetKey>(() => (settings.smtpHost === PRESETS.m365.host ? 'm365' : settings.smtpHost === PRESETS.gmail.host ? 'gmail' : 'generic'));
  const [password, setPassword] = useState(''); // held only until it is sent
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const set = <K extends keyof SaveEmailSettings>(k: K, v: SaveEmailSettings[K]) => setForm((f) => ({ ...f, [k]: v }));

  function applyPreset(key: PresetKey) {
    setPreset(key);
    if (key !== 'generic') setForm((f) => ({ ...f, smtpHost: PRESETS[key].host, smtpPort: PRESETS[key].port, encryption: PRESETS[key].encryption, useAuthentication: true }));
  }

  const serverChanged = settings.hasPassword && (
    form.smtpHost.trim().toLowerCase() !== settings.smtpHost.toLowerCase() || form.smtpPort !== settings.smtpPort || form.encryption !== settings.encryption
    || form.useAuthentication !== settings.useAuthentication || (form.username ?? '').trim() !== (settings.username ?? ''));
  const dirty = JSON.stringify(form) !== JSON.stringify(toForm(settings));

  async function run(action: () => Promise<EmailSettings>, done: string) {
    setSaving(true);
    setError(null);
    try {
      const next = await action();
      onChange(next);
      setForm(toForm(next));
      show({ variant: 'success', title: done });
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setSaving(false);
    }
  }

  const status = settings.connectionStatus;

  return (
    <div className="grid gap-4 xl:grid-cols-3">
      <form
        className="card space-y-4 xl:col-span-2"
        onSubmit={(e) => { e.preventDefault(); run(() => saveEmailSettings(form), 'Email settings saved'); }}
      >
        <fieldset disabled={!canEdit || saving} className="space-y-4">
          <Field label="Provider preset" hint={PRESETS[preset].note}>
            <select className="input-field" value={preset} onChange={(e) => applyPreset(e.target.value as PresetKey)}>
              {Object.entries(PRESETS).map(([key, p]) => <option key={key} value={key}>{p.label}</option>)}
            </select>
          </Field>
          <div className="grid gap-4 sm:grid-cols-3">
            <Field label="SMTP host"><input className="input-field" required value={form.smtpHost} onChange={(e) => set('smtpHost', e.target.value)} placeholder="smtp.example.com" /></Field>
            <Field label="SMTP port"><input className="input-field" type="number" required min={1} max={65535} value={form.smtpPort || ''} onChange={(e) => set('smtpPort', Number(e.target.value))} /></Field>
            <Field label="Encryption">
              <select className="input-field" value={form.encryption} onChange={(e) => set('encryption', e.target.value as SaveEmailSettings['encryption'])}>
                <option value="StartTls">TLS / STARTTLS (usually port 587)</option>
                <option value="Ssl">SSL (usually port 465)</option>
                <option value="None">None</option>
              </select>
            </Field>
          </div>
          <label className="flex items-center gap-2 text-sm text-ink-primary">
            <input type="checkbox" className="h-4 w-4 accent-brand-600" checked={form.useAuthentication} onChange={(e) => set('useAuthentication', e.target.checked)} />
            SMTP authentication (sign in with username and password)
          </label>
          <div className="grid gap-4 sm:grid-cols-2">
            <Field label="SMTP username"><input className="input-field" autoComplete="off" disabled={!form.useAuthentication} value={form.username ?? ''} onChange={(e) => set('username', e.target.value)} /></Field>
            <Field label="Sender email"><input className="input-field" type="email" required value={form.senderEmail} onChange={(e) => set('senderEmail', e.target.value)} /></Field>
            <Field label="Sender display name"><input className="input-field" value={form.senderName ?? ''} onChange={(e) => set('senderName', e.target.value)} /></Field>
            <Field label="Default CC" hint="Separate several addresses with ; — used by notifications in a later stage."><input className="input-field" value={form.defaultCc ?? ''} onChange={(e) => set('defaultCc', e.target.value)} /></Field>
            <Field label="Default BCC"><input className="input-field" value={form.defaultBcc ?? ''} onChange={(e) => set('defaultBcc', e.target.value)} /></Field>
          </div>
        </fieldset>
        {serverChanged && <p className="text-sm text-warning">You changed the server or account. Saving removes the stored password, so you will need to enter it again.</p>}
        {error && <p role="alert" className="text-sm text-danger">{error}</p>}
        {canEdit ? (
          <button className="btn-primary" type="submit" disabled={saving || (!dirty && settings.configured)}>{saving ? 'Saving…' : 'Save settings'}</button>
        ) : (
          <p className="text-xs text-ink-tertiary">You can view these settings but not change them.</p>
        )}
      </form>

      <div className="space-y-4">
        <div className="card space-y-2 text-sm">
          <h2 className="font-semibold text-ink-primary">Connection status</h2>
          <span className={status === 'Connected' ? 'badge-success' : status === 'Failed' ? 'badge-danger' : 'badge-neutral'}>
            {status === 'NotTested' ? 'Not tested' : status === 'Failed' ? 'Last test failed' : 'Last test succeeded'}
          </span>
          <p className="text-ink-secondary">Last successful test: {dateTime(settings.lastSuccessAtUtc)}</p>
          <p className="text-ink-secondary">Last failed test: {dateTime(settings.lastFailureAtUtc)}</p>
          {settings.lastError && <p className="text-ink-secondary break-words">Last error: {settings.lastError}</p>}
          <p className="text-ink-secondary">Customer emails: <strong>Disabled</strong></p>
        </div>

        <form
          className="card space-y-3"
          onSubmit={(e) => {
            e.preventDefault();
            const value = password;
            setPassword('');
            run(() => setSmtpPassword(value), 'Password saved');
          }}
        >
          <h2 className="font-semibold text-ink-primary">SMTP password</h2>
          <p className="text-sm text-ink-secondary">{settings.hasPassword ? 'A password is stored (encrypted). It is never shown again.' : 'No password stored.'}</p>
          {canEdit && (!settings.configured ? (
            <p className="text-xs text-ink-tertiary">Save the SMTP settings first.</p>
          ) : !settings.useAuthentication ? (
            <p className="text-xs text-ink-tertiary">Authentication is off.</p>
          ) : (
            <>
              <input className="input-field" type="password" autoComplete="new-password" aria-label="New SMTP password" placeholder={settings.hasPassword ? 'Enter a new password to replace it' : 'Enter the password'} value={password} onChange={(e) => setPassword(e.target.value)} />
              <div className="flex flex-wrap gap-2">
                <button className="btn-primary" type="submit" disabled={saving || !password || dirty}>{settings.hasPassword ? 'Update password' : 'Set password'}</button>
                {settings.hasPassword && (
                  <button className="btn-secondary" type="button" disabled={saving || dirty} onClick={() => { if (window.confirm('Remove the stored password? The email service will be disabled.')) run(removeSmtpPassword, 'Password removed'); }}>Remove</button>
                )}
              </div>
              {dirty && <p className="text-xs text-ink-tertiary">Save the settings above before changing the password.</p>}
            </>
          ))}
        </form>
      </div>
    </div>
  );
}
