import { useEffect, useMemo, useState, type FormEvent } from 'react';
import { Plus, RefreshCw, Trash2 } from 'lucide-react';
import { EmptyState, ErrorState, LoadingState } from '../../StateViews';
import Modal from '../../ui/Modal';
import { useToast } from '../../../context/ToastContext';
import { useAuth } from '../../../context/AuthContext';
import {
  activateRule, checkConditions, createRule, createTemplate, deleteRule, disableRule, getEvent, getEvents, getRule, getRules, getTemplates, previewTemplate,
  type ConditionNode, type EventDetail, type EventSummary, type RecipientInput, type RuleDetail, type Template
} from '../../../api/notifications';

const RECIPIENT_NAMES: Record<string, string> = {
  AssignedSalesperson: 'The document’s salesperson', SalespersonManager: 'The salesperson’s manager', PortalAdministrator: 'Portal administrators',
  Customer: 'The customer', UsersWithRole: 'Users with a role', SelectedUser: 'A named user', Salesperson: 'A named salesperson', SelectedAddress: 'A typed address'
};
// only recipients that need nothing typed: values such as addresses are not entered here
const SIMPLE_RECIPIENTS = ['AssignedSalesperson', 'SalespersonManager', 'PortalAdministrator', 'Customer'];
const OPERATOR_NAMES: Record<string, string> = {
  Equals: 'is', NotEquals: 'is not', Contains: 'contains', NotContains: 'does not contain', StartsWith: 'starts with', EndsWith: 'ends with',
  In: 'is one of', NotIn: 'is none of', GreaterThan: 'is more than', GreaterOrEqual: 'is at least', LessThan: 'is less than', LessOrEqual: 'is at most',
  Between: 'is between', IsEmpty: 'is empty', IsNotEmpty: 'is filled in', DateEquals: 'is on', DateBefore: 'is before', DateAfter: 'is after',
  DaysBefore: 'is within days before today', DaysAfter: 'is within days after today'
};
const STATUS: Record<string, string> = { Active: 'badge-success', Draft: 'badge-neutral', Disabled: 'badge-neutral', Error: 'badge-danger' };
const NEW_TEXT = 'standard';

type Row = { field: string; operator: string; value: string; second: string };

const standardName = (event: EventDetail) => `${event.defaultTemplate?.name ?? event.name} (standard text)`;
/** Names are unique, also those of switched-off texts, so a second standard text is numbered. */
function freeName(base: string, templates: Template[]) {
  const taken = new Set(templates.map((t) => t.name.toLowerCase()));
  let name = base;
  for (let n = 2; taken.has(name.toLowerCase()); n++) name = `${base} ${n}`;
  return name;
}

function toConditions(rows: Row[], logic: 'And' | 'Or'): ConditionNode | null {
  const items = rows.filter((r) => r.field && r.operator).map((r) => ({
    field: r.field,
    operator: r.operator,
    values: r.operator === 'IsEmpty' || r.operator === 'IsNotEmpty' ? []
      : r.operator === 'Between' ? [r.value.trim(), r.second.trim()]
        : r.operator === 'In' || r.operator === 'NotIn' ? r.value.split(',').map((v) => v.trim()).filter(Boolean)
          : [r.value.trim()]
  }));
  return items.length ? { logic, items } : null;
}

export default function RuleBuilderTab() {
  const { show } = useToast();
  const { hasPermission, user } = useAuth();
  const can = (action: string) => hasPermission('Notification', undefined, action);
  const [events, setEvents] = useState<EventSummary[] | null>(null);
  const [rules, setRules] = useState<RuleDetail[] | null>(null);
  const [total, setTotal] = useState(0);
  const [eventFilter, setEventFilter] = useState('');
  const [search, setSearch] = useState('');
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
      const [catalog, list] = await Promise.all([getEvents(), getRules()]);
      const details = await Promise.all(list.items.map((r) => getRule(r.id)));
      if (live) { setEvents(catalog); setRules(details); setTotal(list.total); setLoading(false); }
    })().catch((e: Error) => { if (live) setError(e.message); });
    return () => { live = false; };
  }, [reload]);

  const nameOf = useMemo(() => new Map((events ?? []).map((e) => [e.id, e.name])), [events]);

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

  const available = events.filter((e) => e.status === 'Implemented');
  const waiting = busy || loading; // rows being reloaded are out of date: nothing may act on them
  const shown = rules.filter((r) => (!eventFilter || r.eventId === eventFilter) && (!search.trim() || r.name.toLowerCase().includes(search.trim().toLowerCase())));

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <p className="text-sm text-ink-secondary">
          Who is told about what, for {user?.companyName ?? 'this company'}. Production sending is not available in this version.{loading && <span role="status"> Refreshing…</span>}
        </p>
        <div className="flex gap-2">
          <button type="button" className="btn-secondary" aria-label="Refresh rules" onClick={() => setReload((n) => n + 1)}><RefreshCw className="h-4 w-4" /></button>
          {can('Create') && <button type="button" className="btn-primary" onClick={() => { setActionError(null); setAdding(true); }}>New rule</button>}
        </div>
      </div>
      {available.length === 0 && (
        <div className="card text-sm text-ink-secondary">No event is connected to SAP yet. Rules can be saved as drafts, but cannot be activated.</div>
      )}
      <div className="flex flex-wrap gap-2">
        <select className="input-field w-full sm:w-64" aria-label="Filter by event" value={eventFilter} onChange={(e) => setEventFilter(e.target.value)}>
          <option value="">All events</option>
          {events.filter((e) => rules.some((r) => r.eventId === e.id)).map((e) => <option key={e.id} value={e.id}>{e.name}</option>)}
        </select>
        <input className="input-field w-full sm:w-64" aria-label="Search rules" placeholder="Search by rule name" value={search} onChange={(e) => setSearch(e.target.value)} />
      </div>
      {total > rules.length && <div className="card text-sm text-ink-secondary">{total - rules.length} more rule(s) are not shown here.</div>}
      {actionError && !adding && !deleting && <div role="alert" className="card text-sm text-danger">{actionError}</div>}

      <div className="card p-0 overflow-hidden">
        <div className="overflow-x-auto">
          <table className="w-full text-sm">
            <thead>
              <tr className="text-left text-xs uppercase tracking-wide text-ink-tertiary border-b border-border">
                {['Rule', 'Status', 'Only when', 'Recipients', ''].map((h) => <th key={h} className="px-3 py-2.5 font-medium">{h}</th>)}
              </tr>
            </thead>
            <tbody>
              {shown.length === 0 ? (
                <tr><td colSpan={5}><EmptyState message={rules.length === 0 ? 'No rules yet. Choose “New rule” to create one.' : 'No rule matches the filter.'} /></td></tr>
              ) : shown.map((r) => (
                <tr key={r.id} className="border-b border-border last:border-0 align-top">
                  <td className="px-3 py-2.5 min-w-[12rem] break-words">
                    <div className="text-ink-primary">{r.name}</div>
                    <div className="text-xs text-ink-tertiary">{nameOf.get(r.eventId) ?? r.eventId}</div>
                    {r.description && <div className="text-xs text-ink-tertiary">{r.description}</div>}
                    {r.schedule && <div className="text-xs text-ink-tertiary">{r.schedule.frequency} at {r.schedule.timeOfDay}, repeat per invoice every {Math.round((r.schedule.intervalMinutes ?? 7 * 1440) / 1440)} day(s)</div>}
                  </td>
                  <td className="px-3 py-2.5"><span className={`${STATUS[r.status] ?? 'badge-neutral'} whitespace-nowrap`}>{r.status}</span></td>
                  <td className="px-3 py-2.5 min-w-[12rem] break-words">{r.conditionsText || 'Always'}</td>
                  <td className="px-3 py-2.5 min-w-[12rem]">{r.recipients.map((x) => <div key={`${x.kind}-${x.type}`}>{x.kind}: {RECIPIENT_NAMES[x.type] ?? x.type}</div>)}</td>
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
        <NewRule events={events} existing={rules} onClose={() => setAdding(false)}
          onSaved={() => { setAdding(false); show({ variant: 'success', title: 'Rule saved as a draft' }); setReload((n) => n + 1); }} />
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

function NewRule({ events, existing, onClose, onSaved }: { events: EventSummary[]; existing: RuleDetail[]; onClose: () => void; onSaved: () => void }) {
  // when something is connected, only that is offered; while nothing is, drafts can still be prepared
  const connected = events.filter((e) => e.status === 'Implemented');
  const choices = connected.length ? connected : events.filter((e) => e.status !== 'Unsupported');
  const [eventId, setEventId] = useState(choices[0]?.id ?? '');
  const [event, setEvent] = useState<EventDetail | null>(null);
  const [templates, setTemplates] = useState<Template[]>([]);
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [logic, setLogic] = useState<'And' | 'Or'>('And');
  const [rows, setRows] = useState<Row[]>([]);
  const [who, setWho] = useState<Record<string, string>>({ AssignedSalesperson: 'To' });
  const [text, setText] = useState('');
  const [time, setTime] = useState('09:00');
  const [repeat, setRepeat] = useState('7');
  const [preview, setPreview] = useState<{ subject: string; html: string } | null>(null);
  const [checked, setChecked] = useState<string | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);

  useEffect(() => {
    let live = true;
    setEvent(null); setRows([]); setText(''); setChecked(null); setProblem(null); setPreview(null);
    Promise.all([getEvent(eventId), getTemplates(eventId)])
      .then(([e, t]) => { if (live) { setEvent(e); setTemplates(t); } })
      .catch((e: Error) => { if (live) setProblem(e.message); });
    return () => { live = false; };
  }, [eventId]);

  const offered = templates.filter((t) => t.isEnabled);
  const standard = event ? offered.find((t) => t.name === standardName(event) || t.name.startsWith(`${standardName(event)} `)) : undefined;
  const canStandard = !!event?.defaultTemplate && !standard;
  const chosen = text && (text === NEW_TEXT ? canStandard : offered.some((t) => String(t.id) === text)) ? text
    : standard ? String(standard.id) : canStandard ? NEW_TEXT : offered[0] ? String(offered[0].id) : '';
  const scheduled = event?.triggerType === 'Scheduled';
  const recipientTypes = SIMPLE_RECIPIENTS.filter((t) => event?.recipientTypes.includes(t));

  useEffect(() => {
    let live = true;
    setPreview(null);
    if (!event) return;
    const source = chosen === NEW_TEXT ? event.defaultTemplate : offered.find((t) => String(t.id) === chosen);
    if (!source) return;
    previewTemplate({ name: 'preview', eventId: event.id, subject: source.subject, bodyHtml: source.bodyHtml })
      .then((p) => { if (live) setPreview(p); })
      .catch((e: Error) => { if (live) setProblem(e.message); });
    return () => { live = false; };
    // the preview follows the choice, not every re-render
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [event, chosen]);

  const setRow = (index: number, change: Partial<Row>) => { setChecked(null); setRows((all) => all.map((r, i) => (i === index ? { ...r, ...change } : r))); };

  async function check() {
    setProblem(null);
    setChecked(null);
    try {
      const result = await checkConditions(eventId, toConditions(rows, logic));
      if (result.valid) setChecked(result.description || 'No conditions: every matching event.');
      else setProblem(result.errors.join(' '));
    } catch (e) { setProblem((e as Error).message); }
  }

  async function save(e: FormEvent) {
    e.preventDefault();
    if (!event) return;
    setProblem(null);
    const recipients: RecipientInput[] = recipientTypes.filter((t) => who[t]).map((t) => ({ type: t, kind: who[t] as RecipientInput['kind'] }));
    if (!name.trim()) return setProblem('Enter a rule name.');
    if (existing.some((r) => r.name.trim().toLowerCase() === name.trim().toLowerCase())) return setProblem('A rule with this name already exists. Choose another name.');
    if (!recipients.some((r) => r.kind === 'To')) return setProblem('Choose at least one To recipient.');
    if (!chosen) return setProblem('This event has no message text yet.');

    setSaving(true);
    try {
      const conditions = toConditions(rows, logic);
      const result = await checkConditions(eventId, conditions);
      if (!result.valid) { setProblem(result.errors.join(' ')); return; }
      let templateId = Number(chosen);
      if (chosen === NEW_TEXT) {
        const d = event.defaultTemplate!;
        const created = await createTemplate({ name: freeName(standardName(event), templates), eventId, subject: d.subject, bodyHtml: d.bodyHtml });
        setTemplates((all) => [...all, created]); // kept if saving the rule fails, so a second try does not create it again
        setText(String(created.id));
        templateId = created.id;
      }
      const today = new Date().toLocaleDateString('en-CA', { timeZone: 'Asia/Kolkata' });
      await createRule({
        name: name.trim(), description: description.trim() || undefined, eventId, triggerType: scheduled ? 'Scheduled' : 'Event', priority: 'Normal', templateId, conditions, recipients,
        schedule: scheduled ? { frequency: 'Daily', timeOfDay: time, timeZoneId: 'India Standard Time', startDate: today, intervalMinutes: Number(repeat) * 1440 } : undefined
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
        <h2 id="new-rule" className="text-base font-semibold text-ink-primary">New notification rule</h2>
        <label className="block text-sm">When this happens
          <select className="input-field mt-1" aria-label="Event" value={eventId} onChange={(e) => setEventId(e.target.value)}>
            {choices.map((x) => <option key={x.id} value={x.id}>{x.name}{x.status === 'Implemented' ? '' : ' (not available yet: draft only)'}</option>)}
          </select>
        </label>
        <div className="grid gap-3 sm:grid-cols-2">
          <label className="block text-sm">Rule name
            <input className="input-field mt-1" aria-label="Rule name" maxLength={150} value={name} onChange={(e) => setName(e.target.value)} />
          </label>
          <label className="block text-sm">Description (optional)
            <input className="input-field mt-1" aria-label="Description" maxLength={1000} value={description} onChange={(e) => setDescription(e.target.value)} />
          </label>
        </div>

        {!event ? <LoadingState /> : (
          <>
            <fieldset className="text-sm space-y-2">
              <legend className="mb-1 font-medium">Only when (optional)</legend>
              {rows.length > 1 && (
                <select className="input-field w-full sm:w-64" aria-label="Match" value={logic} onChange={(e) => { setLogic(e.target.value as 'And' | 'Or'); setChecked(null); }}>
                  <option value="And">All of these are true</option>
                  <option value="Or">Any of these is true</option>
                </select>
              )}
              {rows.map((row, i) => {
                const field = event.fields.find((f) => f.name === row.field)!;
                const noValue = row.operator === 'IsEmpty' || row.operator === 'IsNotEmpty';
                const type = field.type === 'Date' && !row.operator.startsWith('Days') ? 'date' : 'text';
                return (
                  <div key={i} className="grid gap-2 sm:grid-cols-2 items-center border border-border rounded-lg p-2">
                    <select className="input-field" aria-label={`Condition ${i + 1} field`} value={row.field}
                      onChange={(e) => setRow(i, { field: e.target.value, operator: event.fields.find((f) => f.name === e.target.value)!.operators[0], value: '', second: '' })}>
                      {event.fields.map((f) => <option key={f.name} value={f.name}>{f.label}</option>)}
                    </select>
                    <select className="input-field" aria-label={`Condition ${i + 1} operator`} value={row.operator} onChange={(e) => setRow(i, { operator: e.target.value })}>
                      {field.operators.map((o) => <option key={o} value={o}>{OPERATOR_NAMES[o] ?? o}</option>)}
                    </select>
                    {noValue ? <span /> : (
                      <div className="flex gap-2">
                        <input className="input-field min-w-0" type={type} inputMode={field.type === 'Number' ? 'decimal' : undefined} aria-label={`Condition ${i + 1} value`}
                          placeholder={row.operator === 'In' || row.operator === 'NotIn' ? 'a, b, c' : ''} value={row.value} onChange={(e) => setRow(i, { value: e.target.value })} />
                        {row.operator === 'Between' && (
                          <input className="input-field min-w-0" type={type} aria-label={`Condition ${i + 1} second value`} value={row.second} onChange={(e) => setRow(i, { second: e.target.value })} />
                        )}
                      </div>
                    )}
                    <button type="button" className="btn-secondary justify-self-end" aria-label={`Remove condition ${i + 1}`} onClick={() => { setRows((all) => all.filter((_, j) => j !== i)); setChecked(null); }}>
                      <Trash2 className="h-4 w-4" />
                    </button>
                  </div>
                );
              })}
              <div className="flex flex-wrap gap-2">
                <button type="button" className="btn-secondary" onClick={() => { const f = event.fields.find((x) => x.name === 'TotalAmount') ?? event.fields[0]; setRows((all) => [...all, { field: f.name, operator: f.type === 'Number' ? 'GreaterOrEqual' : f.operators[0], value: '', second: '' }]); setChecked(null); }}>
                  <Plus className="h-4 w-4" /> Add condition
                </button>
                {rows.length > 0 && <button type="button" className="btn-secondary" onClick={check}>Check conditions</button>}
              </div>
              {checked && <div role="status" className="text-sm text-ink-secondary">Valid: {checked}</div>}
            </fieldset>

            <fieldset className="text-sm space-y-1">
              <legend className="mb-1 font-medium">Recipients</legend>
              {recipientTypes.map((t) => (
                <label key={t} className="flex items-center gap-2 justify-between">
                  <span>{RECIPIENT_NAMES[t]}</span>
                  <select className="input-field w-28" aria-label={`${RECIPIENT_NAMES[t]} as`} value={who[t] ?? ''} onChange={(e) => setWho((w) => ({ ...w, [t]: e.target.value }))}>
                    <option value="">Not sent</option><option>To</option><option>Cc</option><option>Bcc</option>
                  </select>
                </label>
              ))}
              <p className="text-xs text-ink-tertiary">Inactive salespersons never receive anything. Customers receive nothing unless that is switched on in Safeguard Settings.</p>
            </fieldset>

            {scheduled && (
              <div className="grid gap-3 sm:grid-cols-2">
                <label className="block text-sm">Run every day at (India time)
                  <input className="input-field mt-1" type="time" aria-label="Run time" value={time} onChange={(e) => setTime(e.target.value)} />
                </label>
                <label className="block text-sm">Remind about the same invoice again after
                  <select className="input-field mt-1" aria-label="Repeat after" value={repeat} onChange={(e) => setRepeat(e.target.value)}>
                    {[1, 2, 3, 5, 7].map((d) => <option key={d} value={d}>{d} day{d > 1 ? 's' : ''}</option>)}
                  </select>
                </label>
              </div>
            )}

            <label className="block text-sm">Message
              <select className="input-field mt-1" aria-label="Message text" value={chosen} onChange={(e) => setText(e.target.value)}>
                {canStandard && <option value={NEW_TEXT}>Standard text (saved with the rule)</option>}
                {offered.map((t) => <option key={t.id} value={String(t.id)}>{t.name}</option>)}
                {!canStandard && offered.length === 0 && <option value="">No text available</option>}
              </select>
            </label>
            {preview && (
              <div>
                <p className="text-xs text-ink-tertiary mb-1">Preview with invented values — Subject: {preview.subject}</p>
                {/* shown in a sandbox: no scripts, forms or navigation */}
                <iframe title="Rule message preview" sandbox="" srcDoc={preview.html} className="w-full h-48 bg-white rounded-lg border border-border" />
              </div>
            )}
          </>
        )}

        {problem && <div role="alert" className="text-sm text-danger">{problem}</div>}
        <div className="flex justify-end gap-2">
          <button type="button" className="btn-secondary" onClick={onClose}>Cancel</button>
          <button type="submit" className="btn-primary" disabled={saving || !event}>Save as draft</button>
        </div>
      </form>
    </Modal>
  );
}
