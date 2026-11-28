import { useEffect, useState } from 'react';
import { ErrorState, LoadingState } from '../../StateViews';
import { useToast } from '../../../context/ToastContext';
import { getUserEmails, saveUserEmails, type UserEmailRow } from '../../../api/notifications';

const EMAIL = /^[^\s@;,<>]+@[^\s@;,<>]+\.[^\s@;,<>]+$/;

/** The portal's user accounts have no email address; role and user recipients use the ones entered here. */
export default function UserEmailsTab() {
  const { show } = useToast();
  const [rows, setRows] = useState<UserEmailRow[] | null>(null);
  const [drafts, setDrafts] = useState<Record<string, string>>({});
  const [search, setSearch] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [reload, setReload] = useState(0);

  useEffect(() => {
    let live = true;
    setError(null);
    getUserEmails().then((r) => { if (live) setRows(r); }).catch((e: Error) => { if (live) setError(e.message); });
    return () => { live = false; };
  }, [reload]);

  if (error) return <div className="card"><ErrorState message={error} onRetry={() => setReload((n) => n + 1)} /></div>;
  if (!rows) return <LoadingState />;

  const value = (r: UserEmailRow) => drafts[r.username] ?? r.email ?? '';
  const changed = rows.filter((r) => value(r).trim() !== (r.email ?? ''));
  const invalid = (r: UserEmailRow) => value(r).trim() !== '' && !EMAIL.test(value(r).trim());
  const term = search.trim().toLowerCase();
  const visible = rows.filter((r) => !term || [r.username, r.roleName ?? '', value(r)].some((t) => t.toLowerCase().includes(term)));

  async function save() {
    setSaving(true);
    setSaveError(null);
    try {
      setRows(await saveUserEmails(changed.map((r) => ({ username: r.username, email: value(r).trim() }))));
      setDrafts({});
      show({ variant: 'success', title: 'Email addresses saved' });
    } catch (e) {
      setSaveError((e as Error).message);
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="space-y-3">
      <div className="card flex flex-wrap items-center gap-3">
        <input className="input-field sm:max-w-xs" aria-label="Search users" placeholder="Search user, role or email" value={search} onChange={(e) => setSearch(e.target.value)} />
        <button className="btn-primary ml-auto" disabled={saving || changed.length === 0 || changed.some(invalid)} onClick={save}>
          {saving ? 'Saving…' : `Save changes${changed.length ? ` (${changed.length})` : ''}`}
        </button>
      </div>
      {saveError && <p role="alert" className="text-sm text-danger">{saveError}</p>}
      <div className="card p-0 overflow-x-auto">
        <table className="w-full text-sm">
          <thead>
            <tr className="text-left text-xs uppercase tracking-wide text-ink-tertiary border-b border-border">
              {['User', 'Role', 'Email address'].map((h) => <th key={h} className="px-3 py-2.5 font-medium">{h}</th>)}
            </tr>
          </thead>
          <tbody>
            {visible.map((r) => (
              <tr key={r.username} className="border-b border-border last:border-0 align-top">
                <td className="px-3 py-2.5 text-ink-primary">{r.username}{!r.isActive && <span className="badge-neutral ml-2">Disabled</span>}</td>
                <td className="px-3 py-2.5 text-ink-secondary">{r.roleName ?? '—'}</td>
                <td className="px-3 py-2 min-w-[15rem]">
                  <input className="input-field" type="email" aria-label={`Email for ${r.username}`} value={value(r)} onChange={(e) => setDrafts((d) => ({ ...d, [r.username]: e.target.value }))} />
                  {invalid(r) && <span className="block text-xs text-danger mt-1">Not a valid email address</span>}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}
