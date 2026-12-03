import { useState } from 'react';
import Pagination from '../../../components/Pagination';
import Modal from '../../../components/ui/Modal';
import { EmptyState, ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { Field, PageHeader, todayIso, useDebounced, useLoad } from '../shared';
import { TableSkeletonRows } from '../ui';
import { masters, type Row } from './api';
import type { FieldConfig, MasterConfig } from './config';
import { cell, Confirm, History, StatusPill } from './parts';

type Form = Record<string, string>;
type Option = { value: string; label: string; active: boolean };

/** Choices for the reference and user fields this master uses. */
function useOptions(config: MasterConfig) {
  const needed = [...new Set([...config.fields.map((f) => (f.type === 'user' ? 'users' : f.ref)), config.filter?.ref].filter(Boolean) as string[])];
  return useLoad(async () => {
    const out: Record<string, Option[]> = {};
    await Promise.all(needed.map(async (key) => {
      out[key] = key === 'users'
        ? (await masters.users()).map((u) => ({ value: u.code, label: u.name ? `${u.name} (${u.code})` : u.code, active: true }))
        : (await masters.list(key, { pageSize: 500 })).items.map((r) => ({ value: String(r.id), label: `${r.code} — ${r.name}`, active: r.status === 'Active' }));
    }));
    return out;
  }, config.entity);
}

function toForm(config: MasterConfig, row: Row | null): Form {
  return Object.fromEntries(config.fields.map((f) => {
    const value = row ? row[f.key] : f.initial ?? (f.type === 'date' && f.required ? todayIso() : '');
    return [f.key, value === null || value === undefined ? '' : String(value)];
  }));
}

function Input({ field, value, options, disabled, onChange }: { field: FieldConfig; value: string; options: Option[]; disabled: boolean; onChange: (v: string) => void }) {
  const common = { className: 'ctl w-full', value, disabled, required: field.required, onChange: (e: { target: { value: string } }) => onChange(e.target.value) };
  if (field.type === 'textarea') return <textarea {...common} className="ctl w-full !h-20 py-2" maxLength={field.max} />;
  if (field.type === 'choice') return <select {...common}>{!field.required && <option value="">—</option>}{field.choices!.map((c) => <option key={c}>{c}</option>)}</select>;
  if (field.type === 'ref' || field.type === 'user') {
    // only active records can be picked; the one already stored stays visible
    const shown = options.filter((o) => o.active || o.value === value);
    return (
      <select {...common}>
        <option value="">—</option>
        {value && !shown.some((o) => o.value === value) && <option value={value}>{value}</option>}
        {shown.map((o) => <option key={o.value} value={o.value}>{o.label}{o.active ? '' : ' (not active)'}</option>)}
      </select>
    );
  }
  return <input {...common} type={field.type} min={field.type === 'number' ? 0 : undefined} step={field.type === 'number' ? 'any' : undefined} maxLength={field.max} />;
}

export default function MasterList({ config, embedded, detailExtra, onChanged }: { config: MasterConfig; embedded?: boolean; detailExtra?: (row: Row) => React.ReactNode; onChanged?: () => void }) {
  const toast = useToast();
  const { canCreate, canEdit, canDelete } = usePermissions();
  const [search, setSearch] = useState('');
  const [status, setStatus] = useState('');
  const [related, setRelated] = useState('');
  const [page, setPage] = useState(1);
  const [sort, setSort] = useState<{ key: string; desc: boolean }>({ key: '', desc: false });
  const query = useDebounced({ search, status, page, pageSize: 25, sort: sort.key, desc: sort.desc, ...(config.filter ? { [config.filter.param]: related } : {}) });
  const { data, error, loading, reload } = useLoad(() => masters.list(config.entity, query), `${config.entity}:${JSON.stringify(query)}`);
  const options = useOptions(config);

  const [open, setOpen] = useState<{ mode: 'create' | 'edit' | 'view'; row: Row | null } | null>(null);
  const [form, setForm] = useState<Form>({});
  const [formError, setFormError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [ask, setAsk] = useState<{ row: Row; to: string | null } | null>(null);
  const history = useLoad(() => (open?.row ? masters.history(config.entity, open.row.id) : Promise.resolve([])), `${config.entity}:${open?.row?.id ?? 0}:${open?.row?.version ?? 0}`);

  function show(mode: 'create' | 'edit' | 'view', row: Row | null) {
    setForm(toForm(config, row));
    setFormError(null);
    setOpen({ mode, row });
  }

  const changed = () => { reload(); options.reload(); onChanged?.(); };

  async function save(e: React.FormEvent) {
    e.preventDefault();
    if (!open) return;
    setBusy(true);
    setFormError(null);
    try {
      if (open.mode === 'create') await masters.create(config.entity, form);
      else await masters.update(config.entity, open.row!.id, { ...form, version: open.row!.version });
      toast.show({ variant: 'success', title: 'Saved' });
      setOpen(null);
      changed();
    } catch (err) {
      setFormError(errorText(err));
    } finally {
      setBusy(false);
    }
  }

  async function confirmed() {
    if (!ask) return;
    setBusy(true);
    try {
      if (ask.to) await masters.setStatus(config.entity, ask.row.id, ask.to, ask.row.version);
      else await masters.remove(config.entity, ask.row.id, ask.row.version);
      toast.show({ variant: 'success', title: ask.to ? `Status changed to ${ask.to}` : 'Deleted' });
      setOpen(null);
      changed();
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not done', description: errorText(err) });
    } finally {
      setAsk(null);
      setBusy(false);
    }
  }

  const columns = config.columns.length + 2;
  const title = (row: Row) => String(row.code ?? row.name ?? row.userName ?? row.id);
  const newButton = canCreate && <button className="btn-primary" onClick={() => show('create', null)}>New {config.single}</button>;

  return (
    <div className="space-y-4">
      {embedded
        ? <div className="flex flex-wrap items-center justify-between gap-2"><div><h2 className="font-semibold text-ink-primary">{config.title}</h2><p className="text-sm text-ink-secondary">{config.subtitle}</p></div>{newButton}</div>
        : <PageHeader title={config.title} subtitle={config.subtitle}>{newButton}</PageHeader>}

      <div className="panel p-3 flex flex-wrap gap-3">
        <input className="ctl w-64" placeholder="Search" aria-label="Search" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
        <select className="ctl" aria-label="Status" value={status} onChange={(e) => { setStatus(e.target.value); setPage(1); }}>
          <option value="">All statuses</option>{config.statuses.map((s) => <option key={s}>{s}</option>)}
        </select>
        {config.filter && (
          <select className="ctl" aria-label={config.filter.label} value={related} onChange={(e) => { setRelated(e.target.value); setPage(1); }}>
            <option value="">{config.filter.label}</option>
            {(options.data?.[config.filter.ref] ?? []).map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}
          </select>
        )}
      </div>

      {error ? <div className="card"><ErrorState message={error} onRetry={reload} /></div> : (
        <div className="card p-0 overflow-hidden">
          <div className="overflow-x-auto">
            <table className="sheet">
              <thead>
                <tr>
                  {config.columns.map((c) => (
                    <th key={c.key} aria-sort={c.sort && sort.key === c.sort ? (sort.desc ? 'descending' : 'ascending') : 'none'}>
                      {c.sort
                        ? <button className="uppercase" onClick={() => setSort((s) => ({ key: c.sort!, desc: s.key === c.sort ? !s.desc : false }))}>{c.label}{sort.key === c.sort ? (sort.desc ? ' ▼' : ' ▲') : ''}</button>
                        : c.label}
                    </th>
                  ))}
                  <th>Status</th><th>Actions</th>
                </tr>
              </thead>
              <tbody>
                {loading ? <TableSkeletonRows columns={columns} /> : !data?.items.length
                  ? <tr><td colSpan={columns}><EmptyState message={`No ${config.single} records found.`} /></td></tr>
                  : data.items.map((row) => (
                    <tr key={row.id} className="border-b border-border hover:bg-surface-tertiary/60">
                      {config.columns.map((c) => <td key={c.key} className="px-3 py-2 max-w-xs truncate">{cell(row[c.key])}</td>)}
                      <td className="px-3"><StatusPill status={row.status} /></td>
                      <td className="px-3 whitespace-nowrap">
                        <button className="btn-ghost !py-1" onClick={() => show('view', row)}>View</button>
                        {canEdit && <button className="btn-ghost !py-1" onClick={() => show('edit', row)}>Edit</button>}
                      </td>
                    </tr>
                  ))}
              </tbody>
            </table>
          </div>
          {data && <Pagination page={data.page} totalPages={data.totalPages} onPageChange={setPage} />}
        </div>
      )}

      <Modal open={!!open} onClose={() => setOpen(null)} variant="large" labelledBy="master-title">
        {open && (
          <form onSubmit={save} className="flex flex-col min-h-0 h-full">
            <div className="flex flex-wrap items-center justify-between gap-2 border-b border-border px-5 py-3">
              <h2 id="master-title" className="font-semibold text-ink-primary">
                {open.mode === 'create' ? `New ${config.single}` : `${open.mode === 'edit' ? 'Edit' : 'View'} ${config.single} ${title(open.row!)}`}
              </h2>
              {open.row && <StatusPill status={open.row.status} />}
            </div>
            <div className="flex-1 overflow-y-auto p-5 space-y-5">
              {options.loading ? <LoadingState /> : (
                <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
                  {options.error && <p className="text-danger text-sm col-span-full">{options.error}</p>}
                  {config.fields.map((f) => (
                    <div key={f.key} className={f.type === 'textarea' ? 'col-span-full' : ''}>
                      <Field label={`${f.label}${f.required ? ' *' : ''}`}>
                        <Input field={f} value={form[f.key] ?? ''} options={options.data?.[f.type === 'user' ? 'users' : f.ref ?? ''] ?? []}
                          disabled={open.mode === 'view' || (f.key === 'code' && open.mode === 'edit')} onChange={(v) => setForm((s) => ({ ...s, [f.key]: v }))} />
                      </Field>
                      {f.hint && open.mode !== 'view' && <span className="text-[11px] text-ink-tertiary">{f.hint}</span>}
                    </div>
                  ))}
                </div>
              )}
              {open.row && (
                <p className="text-xs text-ink-tertiary">Created by {String(open.row.createdBy)} on {cell(open.row.createdAt)} · last changed by {String(open.row.updatedBy)} on {cell(open.row.updatedAt)}</p>
              )}
              {open.mode === 'view' && open.row && detailExtra?.(open.row)}
              {open.mode === 'view' && open.row && (
                <section><h3 className="ctl-label">History</h3>{history.loading ? <LoadingState /> : history.error ? <p className="text-danger text-sm">{history.error}</p> : <History entries={history.data ?? []} />}</section>
              )}
              {formError && <p role="alert" className="text-danger text-sm">{formError}</p>}
            </div>
            <div className="flex flex-wrap justify-between gap-2 border-t border-border px-5 py-3">
              <div className="flex flex-wrap gap-2">
                {open.mode === 'view' && open.row && canEdit && config.statuses.filter((s) => s !== open.row!.status).map((s) => (
                  <button type="button" key={s} className="btn-secondary" onClick={() => setAsk({ row: open.row!, to: s })}>
                    {s === 'Active' ? (open.row!.status === 'Blocked' ? 'Unblock' : 'Activate') : s === 'Inactive' ? 'Deactivate' : s === 'Blocked' ? 'Block' : `Set ${s.toLowerCase()}`}
                  </button>
                ))}
                {open.mode === 'view' && open.row && canDelete && config.canDelete && <button type="button" className="btn-secondary text-danger" onClick={() => setAsk({ row: open.row!, to: null })}>Delete</button>}
              </div>
              <div className="flex gap-2">
                <button type="button" className="btn-secondary" onClick={() => setOpen(null)}>{open.mode === 'view' ? 'Close' : 'Cancel'}</button>
                {open.mode === 'view' && canEdit && <button type="button" className="btn-primary" onClick={() => show('edit', open.row)}>Edit</button>}
                {open.mode !== 'view' && <button type="submit" className="btn-primary" disabled={busy || options.loading}>{busy ? 'Saving…' : 'Save'}</button>}
              </div>
            </div>
          </form>
        )}
      </Modal>

      <Confirm open={!!ask} busy={busy} onNo={() => setAsk(null)} onYes={confirmed}
        title={ask?.to ? `Change status to ${ask.to}?` : 'Delete this record?'}
        message={ask?.to ? `${title(ask.row)} will be ${ask.to}. Existing records are not changed.` : 'This cannot be undone. A record that is in use cannot be deleted.'}
        action={ask?.to ? 'Change status' : 'Delete'} />
    </div>
  );
}
