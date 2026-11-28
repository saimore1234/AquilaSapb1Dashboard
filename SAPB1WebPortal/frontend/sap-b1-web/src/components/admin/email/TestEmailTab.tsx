import { useState } from 'react';
import { sendTestEmail, testSmtpConnection, type EmailSettings, type EmailTestResult } from '../../../api/email';

export default function TestEmailTab({ settings, onTested, canTest }: { settings: EmailSettings; onTested: () => void; canTest: boolean }) {
  const [recipient, setRecipient] = useState('');
  const [busy, setBusy] = useState<'connection' | 'send' | null>(null);
  const [result, setResult] = useState<EmailTestResult | null>(null);

  if (!canTest) return <div className="card text-sm text-ink-secondary">You do not have permission to send test emails.</div>;
  const ready = settings.configured && (!settings.useAuthentication || settings.hasPassword);

  async function run(kind: 'connection' | 'send', action: () => Promise<EmailTestResult>) {
    setBusy(kind);
    setResult(null);
    try {
      setResult(await action());
    } catch (e) {
      setResult({ success: false, message: (e as Error).message });
    } finally {
      setBusy(null);
      onTested();
    }
  }

  return (
    <div className="card space-y-4 max-w-2xl">
      {!ready && <p className="text-sm text-warning">{settings.configured ? 'Set the SMTP password first.' : 'Save the SMTP settings first.'}</p>}
      <p className="text-sm text-ink-secondary">Tests use the saved settings. A test email goes only to the address entered here (default CC and BCC are not added). Customer addresses are refused.</p>
      <button className="btn-secondary" disabled={!ready || busy !== null} onClick={() => run('connection', testSmtpConnection)}>
        {busy === 'connection' ? 'Connecting…' : 'Test SMTP connection'}
      </button>
      <form className="flex flex-wrap gap-2" onSubmit={(e) => { e.preventDefault(); run('send', () => sendTestEmail(recipient.trim())); }}>
        <input className="input-field sm:max-w-sm" type="email" required aria-label="Recipient email" placeholder="Recipient email" value={recipient} onChange={(e) => setRecipient(e.target.value)} />
        <button className="btn-primary" type="submit" disabled={!ready || busy !== null || !recipient.trim()}>{busy === 'send' ? 'Sending…' : 'Send test email'}</button>
      </form>
      {result && (
        <div role="status" className={`rounded-lg px-3.5 py-3 text-sm ${result.success ? 'bg-success-bg text-success' : 'bg-danger-bg text-danger'}`}>
          <strong>{result.success ? 'Success. ' : 'Failed. '}</strong>{result.message}
        </div>
      )}
    </div>
  );
}
