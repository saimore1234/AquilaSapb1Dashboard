import { useEffect, useState, type FormEvent } from 'react';
import { RefreshCw } from 'lucide-react';
import { EmptyState, ErrorState, LoadingState } from '../../StateViews';
import Modal from '../../ui/Modal';
import { useToast } from '../../../context/ToastContext';
import { useAuth } from '../../../context/AuthContext';
import {
  activateRule, createRule, createTemplate, deleteRule, disableRule, getEvent, getRule, getRules, getTemplates, previewTemplate,
  type ConditionNode, type EventDetail, type RecipientInput, type RuleDetail, type Template
} from '../../../api/notifications';

const EVENTS = [
  { id: 'sales.order.created', label: 'Sales order created' },
  { id: 'sales.order.cancelled', label: 'Sales order cancelled' }
];
// a short, fixed list: no typed addresses here, and nothing that runs anything
const RECIPIENTS: { key: string; kind: RecipientInput['kind']; type: string; label: string }[] = [
  { key: 'sp', kind: 'To', type: 'AssignedSalesperson', label: 'To: the order’s salesperson' },
  { key: 'mgr', kind: 'To', type: 'SalespersonManager', label: 'To: the salesperson’s manager' },
  { key: 'admin', kind: 'Cc', type: 'PortalAdministrator', label: 'Cc: portal administrators' }
];
const RECIPIENT_NAMES: Record<string, string> = {
  AssignedSalesperson: 'Salesperson', SalespersonManager: 'Manager', PortalAdministrator: 'Administrators', Customer: 'Customer',
  UsersWithRole: 'Role', SelectedUser: 'User', Salesperson: 'Named salesperson', SelectedAddress: 'Typed address'
};
const STATUS: Record<string, string> = { Active: 'badge-success', Draft: 'badge-neutral', Disabled: 'badge-neutral', Error: 'badge-danger' };
const NEW_TEXT = 'standard';
const standardName = (event: EventDetail) => `${event.defaultTemplate?.name ?? event.name} (standard text)`;
/** Names are unique, also those of switched-off texts, so a second standard text is numbered. */
function freeName(base: string, templates: Template[]) {
  const taken = new Set(templates.map((t) => t.name.toLowerCase()));
  let name = base;
  for (let n = 2; taken.has(name.toLowerCase()); n++) name = `${base} ${n}`;
  return name;
}

export default function SalesOrderRulesTab() {
  const { show } = useToast();
  const { hasPermission } = useAuth();
  const can = (action: string) => hasPermission('Notification', undefined, action);
  const [events, setEvents] = useState<EventDetail[] | null>(null);
  const [rules, setRules] = useState<RuleDetail[] | null>(null);
  const [templates, setTemplates] = useState<Template[]>([]);
  const [hidden, setHidden] = useState(0);
  const [error, setError] = useState<string | null>(null);
  const [reload, setReload] = useState(0);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [actionError, setActionError] = useState<string | null>(null);
  const [adding, setAdding] = useState(false);
  const [deleting, setDeleting] = useState<RuleDetail | null>(null);

  useEffect(() => {
    let live = true;
    setError(null);
    setLoading(true);
    (async () => {
      const found = await Promise.all(EVENTS.map((e) => getEvent(e.id)));
      const lists = await Promise.all(EVENTS.map((e) => getRules(e.id)));
      const details = await Promise.all(lists.flatMap((l) => l.items).map((r) => getRule(r.id)));
      const texts = (await Promise.all(EVENTS.map((e) => getTemplates(e.id)))).flat();
      const more = lists.reduce((n, l) => n + l.total - l.items.length, 0);
      if (live) { setEvents(found); setRules(details); setTemplates(texts); setHidden(more); setLoading(false); }
    })().catch((e: Error) => { if (live) setError(e.message); });
    return () => { live = false; };
  }, [reload]);

  if (error) return <div className="card"><ErrorState message={error} onRetry={() => setReload((n) => n + 1)} /></div>;
  if (!events || !rules) return <LoadingState />;

  async function act(work: () => Promise<unknown>, done: string) {
    setBusy(true);
    setActionError(null);
    try {
      await work();
      show({ variant: 'success', title: done });
      setDeleting(null);
    } catch (e) {
      setActionError((e as Error).message);
    } finally {
      setBusy(false);
      setReload((n) => n + 1);
    }
  }

  const unavailable = events.filter((e) => e.status !== 'Implemented');
  const waiting = busy || loading; // rows being reloaded are out of date: nothing may act on them

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <p className="text-sm text-ink-secondary">Rules for sales order emails. Production sending is not available in this version.{loading && <span role="status"> Refreshing…</span>}</p>
        <div className="flex gap-2">
          <button type="button" className="btn-secondary" aria-label="Refresh sales order rules" onClick={() => setReload((n) => n + 1)}><RefreshCw className="h-4 w-4" /></button>
          {can('Create') && <button type="button" className="btn-primary" onClick={() => { setActionError(null); setAdding(true); }}>New rule</button>}
        </div>
      </div>
      {unavailable.length > 0 && (
        <div className="card text-sm text-ink-secondary">
          {unavailable.map((e) => e.name).join(' and ')}: not connected to SAP yet. Rules can be saved as drafts, but cannot be activated.
        </div>
      )}
      {hidden > 0 && <div className="card text-sm text-ink-secondary">{hidden} more rule(s) are not shown here.</div>}
      {actionError && !adding && !deleting && <div role="alert" className="card text-sm text-danger">{actionError}</div>}

      <div className="card p-0 overflow-hidden">
        <div className="overflow-x-auto">
          <table className="w-full text-sm">
            <thead>
              <tr className="text-left text-xs uppercase tracking-wide text-ink-tertiary border-b border-border">
                {['Rule', 'Status', 'When', 'Recipients', ''].map((h) => <th key={h} className="px-3 py-2.5 font-medium">{h}</th>)}
              </tr>
            </thead>
            <tbody>
              {rules.length === 0 ? (
                <tr><td colSpan={5}><EmptyState message="No sales order rules yet." /></td></tr>
              ) : rules.map((r) => (
                <tr key={r.id} className="border-b border-border last:border-0 align-top">
                  <td className="px-3 py-2.5 min-w-[12rem] break-words">
                    <div className="text-ink-primary">{r.name}</div>
                    <div className="text-xs text-ink-tertiary">{EVENTS.find((e) => e.id === r.eventId)?.label ?? r.eventId}</div>
                  </td>
                  <td className="px-3 py-2.5"><span className={`${STATUS[r.status] ?? 'badge-neutral'} whitespace-nowrap`}>{r.status}</span></td>
                  <td className="px-3 py-2.5 min-w-[12rem] break-words">{r.conditionsText || 'Always'}</td>
                  <td className="px-3 py-2.5 min-w-[10rem]">{r.recipients.map((x) => `${x.kind}: ${RECIPIENT_NAMES[x.type] ?? x.type}`).join(', ') || 'None'}</td>
                  <td className="px-3 py-2.5 min-w-[14rem]">
                    <div className="flex flex-wrap gap-2 justify-end">
                      {can('Activate') && r.status !== 'Active' && (
                        <button type="button" className="btn-secondary" disabled={waiting || r.activationBlockers.length > 0} onClick={() => act(() => activateRule(r.id, r.versionTag), 'Rule activated')}>Activate</button>
                      )}
                      {can('Activate') && r.status === 'Active' && (
                        <button type="button" className="btn-secondary" disabled={waiting} onClick={() => act(() => disableRule(r.id, r.versionTag), 'Rule disabled')}>Disable</button>
                      )}
                      {can('Delete') && r.status !== 'Active' && (
                        <button type="button" className="btn-secondary" disabled={waiting} onClick={() => { setActionError(null); setDeleting(r); }}>Delete</button>
                      )}
                    </div>
                    {r.activationBlockers.length > 0 && (
                      <ul className="mt-1 text-xs text-ink-tertiary text-right">{r.activationBlockers.map((b) => <li key={b}>{b}</li>)}</ul>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>

      {adding && (
        <NewRule events={events} templates={templates} onClose={() => setAdding(false)}
          onSaved={() => { setAdding(false); show({ variant: 'success', title: 'Rule saved as a draft' }); setReload((n) => n + 1); }}
          onTemplate={(t) => setTemplates((all) => [...all, t])} />
      )}

      <Modal open={deleting !== null} onClose={() => setDeleting(null)} labelledBy="delete-rule">
        <div className="p-5 space-y-3">
          <h2 id="delete-rule" className="text-base font-semibold text-ink-primary">Delete “{deleting?.name}”?</h2>
          <p className="text-sm text-ink-secondary">Messages from this rule that are still waiting are cancelled. History stays.</p>
          {actionError && <div role="alert" className="text-sm text-danger">{actionError}</div>}
          <div className="flex justify-end gap-2">
            <button type="button" className="btn-secondary" onClick={() => setDeleting(null)}>Keep it</button>
            <button type="button" className="btn-primary" disabled={busy} onClick={() => deleting && act(() => deleteRule(deleting.id, deleting.versionTag), 'Rule deleted')}>Delete rule</button>
          </div>
        </div>
      </Modal>
    </div>
  );
}

function NewRule({ events, templates, onClose, onSaved, onTemplate }: {
  events: EventDetail[]; templates: Template[]; onClose: () => void; onSaved: () => void; onTemplate: (t: Template) => void;
}) {
  const [name, setName] = useState('');
  const [eventId, setEventId] = useState(EVENTS[0].id);
  const [minimum, setMinimum] = useState('');
  const [currency, setCurrency] = useState('');
  const [who, setWho] = useState<string[]>(['sp']);
  const [text, setText] = useState<string>('');
  const [preview, setPreview] = useState<string | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);

  const event = events.find((e) => e.id === eventId)!;
  const offered = templates.filter((t) => t.eventId === eventId && t.isEnabled);
  const standard = offered.find((t) => t.name === standardName(event) || t.name.startsWith(`${standardName(event)} `));
  const chosen = text && (text === NEW_TEXT ? !standard : offered.some((t) => String(t.id) === text)) ? text : standard ? String(standard.id) : NEW_TEXT;

  useEffect(() => {
    let live = true;
    setPreview(null);
    const source = chosen === NEW_TEXT ? event.defaultTemplate : offered.find((t) => String(t.id) === chosen);
    if (!source) return;
    previewTemplate({ name: 'preview', eventId, subject: source.subject, bodyHtml: source.bodyHtml })
      .then((p) => { if (live) setPreview(p.html); })
      .catch((e: Error) => { if (live) setProblem(e.message); });
    return () => { live = false; };
    // the preview follows the choice, not every re-render
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [eventId, chosen]);

  async function save(e: FormEvent) {
    e.preventDefault();
    setProblem(null);
    const tests: ConditionNode[] = [];
    if (minimum.trim()) {
      if (!/^\d+(\.\d+)?$/.test(minimum.trim())) return setProblem('Enter the smallest total as a number, without commas.');
      tests.push({ field: 'TotalAmount', operator: 'GreaterOrEqual', values: [minimum.trim()] });
    }
    if (currency.trim()) tests.push({ field: 'Currency', operator: 'Equals', values: [currency.trim().toUpperCase()] });
    if (!name.trim()) return setProblem('Enter a rule name.');
    if (!who.some((k) => RECIPIENTS.find((r) => r.key === k)?.kind === 'To')) return setProblem('Choose at least one To recipient.');

    setSaving(true);
    try {
      let templateId = Number(chosen);
      if (chosen === NEW_TEXT) {
        const d = event.defaultTemplate!;
        const created = await createTemplate({ name: freeName(standardName(event), templates), eventId, subject: d.subject, bodyHtml: d.bodyHtml });
        onTemplate(created); // kept if saving the rule fails, so a second try does not create it again
        setText(String(created.id));
        templateId = created.id;
      }
      await createRule({
        name: name.trim(), eventId, triggerType: 'Event', priority: 'Normal', templateId,
        conditions: tests.length ? { logic: 'And', items: tests } : null,
        recipients: RECIPIENTS.filter((r) => who.includes(r.key)).map((r) => ({ kind: r.kind, type: r.type }))
      });
      onSaved();
    } catch (err) {
      setProblem((err as Error).message);
    } finally {
      setSaving(false);
    }
  }

  return (
    <Modal open onClose={onClose} labelledBy="new-rule">
      <form onSubmit={save} className="p-5 space-y-3 overflow-y-auto">
        <h2 id="new-rule" className="text-base font-semibold text-ink-primary">New sales order rule</h2>
        <label className="block text-sm">Rule name
          <input className="input-field mt-1" aria-label="Rule name" maxLength={150} value={name} onChange={(e) => setName(e.target.value)} />
        </label>
        <label className="block text-sm">When
          <select className="input-field mt-1" aria-label="Sales order event" value={eventId} onChange={(e) => { setEventId(e.target.value); setText(''); setProblem(null); }}>
            {EVENTS.map((x) => <option key={x.id} value={x.id}>{x.label}</option>)}
          </select>
        </label>
        <div className="grid gap-3 sm:grid-cols-2">
          <label className="block text-sm">Smallest SAP total (optional)
            <input className="input-field mt-1" aria-label="Smallest total" inputMode="decimal" value={minimum} onChange={(e) => setMinimum(e.target.value)} />
          </label>
          <label className="block text-sm">Only this currency code, as SAP writes it (optional)
            <input className="input-field mt-1" aria-label="Currency" maxLength={3} value={currency} onChange={(e) => setCurrency(e.target.value)} />
          </label>
        </div>
        <fieldset className="text-sm space-y-1">
          <legend className="mb-1">Recipients</legend>
          {RECIPIENTS.map((r) => (
            <label key={r.key} className="flex items-center gap-2">
              <input type="checkbox" className="h-4 w-4 accent-brand-600" checked={who.includes(r.key)}
                onChange={(e) => setWho((w) => (e.target.checked ? [...w, r.key] : w.filter((k) => k !== r.key)))} />
              {r.label}
            </label>
          ))}
        </fieldset>
        <label className="block text-sm">Message
          <select className="input-field mt-1" aria-label="Message text" value={chosen} onChange={(e) => setText(e.target.value)}>
            {!standard && <option value={NEW_TEXT}>Standard text (saved with the rule)</option>}
            {offered.map((t) => <option key={t.id} value={String(t.id)}>{t.name}</option>)}
          </select>
        </label>
        {preview !== null && (
          /* shown in a sandbox: no scripts, forms or navigation. Values are invented */
          <iframe title="Rule message preview" sandbox="" srcDoc={preview} className="w-full h-48 bg-white rounded-lg border border-border" />
        )}
        {problem && <div role="alert" className="text-sm text-danger">{problem}</div>}
        <div className="flex justify-end gap-2">
          <button type="button" className="btn-secondary" onClick={onClose}>Cancel</button>
          <button type="submit" className="btn-primary" disabled={saving}>Save as draft</button>
        </div>
      </form>
    </Modal>
  );
}
