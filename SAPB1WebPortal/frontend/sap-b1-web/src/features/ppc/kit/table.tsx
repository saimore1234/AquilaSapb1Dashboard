import { useMemo, useState } from 'react';
import { ArrowDown, ArrowUp, ArrowUpDown, MoreHorizontal, Search } from 'lucide-react';
import Pagination from '../../../components/Pagination';
import { EmptyState, ErrorState } from '../../../components/StateViews';
import { Skeleton } from '../../../components/ui/Skeleton';

/** One date format and one quantity format for the whole manufacturing module. */
export const fmt = {
  qty: (n: number | null | undefined, digits = 3) => (n == null ? '—' : new Intl.NumberFormat('en-IN', { maximumFractionDigits: digits }).format(n)),
  money: (n: number | null | undefined) => (n == null ? '—' : new Intl.NumberFormat('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(n)),
  pct: (n: number | null | undefined) => (n == null ? '—' : `${new Intl.NumberFormat('en-IN', { maximumFractionDigits: 1 }).format(n)}%`),
  date: (iso: string | null | undefined) => {
    if (!iso) return '—';
    const [y, m, d] = iso.slice(0, 10).split('-');
    return `${d}-${['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'][Number(m) - 1] ?? m}-${y}`;
  },
  dateTime: (iso: string | null | undefined) => {
    if (!iso) return '—';
    const d = new Date(iso.endsWith('Z') || iso.includes('+') ? iso : `${iso}Z`);
    return Number.isNaN(d.getTime()) ? iso : d.toLocaleString('en-IN', { day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' });
  }
};

export type ColumnKind = 'id' | 'status' | 'date' | 'qty' | 'money' | 'text' | 'actions';

export interface Column<T> {
  key: string;
  header: string;
  /** Drives alignment and width: quantities and money are right aligned, ids and statuses never wrap. */
  kind?: ColumnKind;
  cell: (row: T) => React.ReactNode;
  /** Present when the column can be sorted on the rows shown. */
  sort?: (row: T) => string | number | null | undefined;
  /** Hidden below the md breakpoint, to keep phones and tablets readable. */
  optional?: boolean;
  /** A total row value (quantities and money). */
  total?: (rows: T[]) => React.ReactNode;
  className?: string;
}

const ALIGN: Partial<Record<ColumnKind, string>> = { qty: 'text-right tabular-nums', money: 'text-right tabular-nums', actions: 'text-right' };

/**
 * The standard list table of the manufacturing module. Document number first, status second (callers order the columns that way),
 * sticky header, zebra rows, sortable columns, an optional quick filter over the rows shown, totals, server or client paging,
 * and the same loading, error and empty states everywhere.
 */
export function DocTable<T>({
  rows, columns, rowKey, loading, error, retry, empty = 'No records found.', emptyHint, page, totalPages, totalCount, onPage, pageSize = 25,
  search, onRowClick, dense, toolbar, testId, table = 'doc', rowAttrs
}: {
  rows: T[] | null | undefined;
  columns: Column<T>[];
  rowKey: (row: T) => string | number;
  loading?: boolean;
  error?: string | null;
  retry?: () => void;
  empty?: string;
  emptyHint?: string;
  /** Server paging; when absent, the table pages the rows itself. */
  page?: number;
  totalPages?: number;
  totalCount?: number;
  onPage?: (page: number) => void;
  pageSize?: number;
  /** Quick filter over the rows shown: give the text of a row to match. */
  search?: (row: T) => string;
  onRowClick?: (row: T) => void;
  dense?: boolean;
  toolbar?: React.ReactNode;
  testId?: string;
  /** The data-table name of the table element. */
  table?: string;
  /** Extra data- attributes of each row, e.g. { 'data-wo': row.number }. */
  rowAttrs?: (row: T) => Record<string, string | number | undefined>;
}) {
  const [sortKey, setSortKey] = useState<string | null>(null);
  const [desc, setDesc] = useState(false);
  const [filter, setFilter] = useState('');
  const [localPage, setLocalPage] = useState(1);

  const server = onPage !== undefined;
  const shown = useMemo(() => {
    let list = rows ?? [];
    if (search && filter.trim()) {
      const q = filter.trim().toLowerCase();
      list = list.filter((r) => search(r).toLowerCase().includes(q));
    }
    const col = columns.find((c) => c.key === sortKey);
    if (col?.sort) {
      const get = col.sort;
      list = [...list].sort((a, b) => {
        const x = get(a), y = get(b);
        if (x == null && y == null) return 0;
        if (x == null) return 1;
        if (y == null) return -1;
        const r = typeof x === 'number' && typeof y === 'number' ? x - y : String(x).localeCompare(String(y), undefined, { numeric: true });
        return desc ? -r : r;
      });
    }
    return list;
  }, [rows, filter, search, sortKey, desc, columns]);

  const pages = server ? totalPages ?? 1 : Math.max(1, Math.ceil(shown.length / pageSize));
  const current = server ? page ?? 1 : Math.min(localPage, pages);
  const visible = server ? shown : shown.slice((current - 1) * pageSize, current * pageSize);
  const count = server ? totalCount ?? shown.length : shown.length;
  const hasTotals = columns.some((c) => c.total) && visible.length > 0;

  const toggle = (c: Column<T>) => {
    if (!c.sort) return;
    if (sortKey === c.key) setDesc((d) => !d);
    else { setSortKey(c.key); setDesc(false); }
  };

  if (error) return <div className="card"><ErrorState message={error} onRetry={retry} /></div>;

  return (
    <div className="panel overflow-hidden shadow-subtle" data-testid={testId}>
      {(search || toolbar) && (
        <div className="flex flex-wrap items-center gap-2 px-3 py-2 border-b border-border bg-surface">
          {search && (
            <label className="relative flex-1 min-w-[12rem] max-w-sm">
              <Search aria-hidden className="absolute left-2.5 top-1/2 -translate-y-1/2 h-4 w-4 text-ink-tertiary" />
              <input className="ctl w-full pl-8" placeholder="Filter rows…" aria-label="Filter rows" value={filter} onChange={(e) => { setFilter(e.target.value); setLocalPage(1); }} />
            </label>
          )}
          {toolbar && <div className="flex flex-wrap items-center gap-2 ml-auto">{toolbar}</div>}
        </div>
      )}
      <div className="overflow-x-auto">
        <table className="sheet" data-table={table}>
          <thead>
            <tr>
              {columns.map((c) => (
                <th key={c.key} scope="col" aria-sort={sortKey === c.key ? (desc ? 'descending' : 'ascending') : undefined}
                  className={`${ALIGN[c.kind ?? 'text'] ?? ''} ${c.optional ? 'hidden md:table-cell' : ''} ${c.kind === 'id' ? 'sticky left-0 z-[2]' : ''}`} data-col={c.key}>
                  {c.sort ? (
                    <button type="button" onClick={() => toggle(c)} className={`inline-flex items-center gap-1 uppercase hover:text-ink-primary ${c.kind === 'qty' || c.kind === 'money' ? 'flex-row-reverse' : ''}`}>
                      {c.header}
                      {sortKey === c.key ? (desc ? <ArrowDown className="h-3 w-3" /> : <ArrowUp className="h-3 w-3" />) : <ArrowUpDown className="h-3 w-3 opacity-40" />}
                    </button>
                  ) : c.header}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {loading && !rows?.length ? (
              Array.from({ length: 6 }).map((_, i) => (
                <tr key={i}><td colSpan={columns.length}><Skeleton className="h-4 w-full" /></td></tr>
              ))
            ) : visible.length === 0 ? (
              <tr><td colSpan={columns.length}><EmptyState message={filter ? 'No rows match the filter.' : empty} description={filter ? undefined : emptyHint} /></td></tr>
            ) : visible.map((row) => (
              <tr key={rowKey(row)} {...(rowAttrs?.(row) ?? {})} className={onRowClick ? 'is-link cursor-pointer' : undefined} onClick={onRowClick ? (e) => { if (!(e.target as HTMLElement).closest('a,button,input,select')) onRowClick(row); } : undefined}>
                {columns.map((c) => (
                  <td key={c.key} className={`${ALIGN[c.kind ?? 'text'] ?? ''} ${dense ? '!py-1' : ''} ${c.optional ? 'hidden md:table-cell' : ''} ${c.kind === 'id' || c.kind === 'status' || c.kind === 'date' ? 'whitespace-nowrap' : ''} ${c.className ?? ''}`}>
                    {c.cell(row)}
                  </td>
                ))}
              </tr>
            ))}
          </tbody>
          {hasTotals && (
            <tfoot>
              <tr>
                {columns.map((c, i) => (
                  <td key={c.key} className={`${ALIGN[c.kind ?? 'text'] ?? ''} ${c.optional ? 'hidden md:table-cell' : ''}`}>{i === 0 ? 'Total' : c.total?.(shown) ?? ''}</td>
                ))}
              </tr>
            </tfoot>
          )}
        </table>
      </div>
      <div className="flex flex-wrap items-center justify-between gap-2 border-t border-border px-3 py-1.5">
        <p className="text-xs text-ink-tertiary">{loading ? 'Loading…' : `${count.toLocaleString('en-IN')} record${count === 1 ? '' : 's'}`}</p>
        {pages > 1 && <Pagination page={current} totalPages={pages} onPageChange={(p) => (server ? onPage!(p) : setLocalPage(p))} />}
      </div>
    </div>
  );
}

/** The row action menu: the first action is a button, the rest are behind "more". */
export function RowActions({ actions }: { actions: { label: string; onClick: () => void; disabled?: boolean; danger?: boolean; hidden?: boolean }[] }) {
  const [open, setOpen] = useState(false);
  const list = actions.filter((a) => !a.hidden);
  if (list.length === 0) return null;
  const [first, ...rest] = list;
  return (
    <div className="relative inline-flex items-center gap-1 justify-end">
      <button type="button" className={`btn-ghost !py-1 !px-2 text-xs ${first.danger ? 'text-danger' : ''}`} disabled={first.disabled} onClick={first.onClick}>{first.label}</button>
      {rest.length > 0 && (
        <>
          <button type="button" className="btn-ghost !p-1" aria-label="More actions" aria-expanded={open} onClick={() => setOpen((o) => !o)}><MoreHorizontal className="h-4 w-4" /></button>
          {open && (
            <div role="menu" className="absolute right-0 top-full z-20 mt-1 min-w-[10rem] rounded-md border border-border bg-surface shadow-popover py-1 text-left" onMouseLeave={() => setOpen(false)}>
              {rest.map((a) => (
                <button key={a.label} role="menuitem" type="button" disabled={a.disabled} onClick={() => { setOpen(false); a.onClick(); }}
                  className={`block w-full px-3 py-1.5 text-left text-sm hover:bg-surface-tertiary disabled:opacity-50 ${a.danger ? 'text-danger' : 'text-ink-primary'}`}>{a.label}</button>
              ))}
            </div>
          )}
        </>
      )}
    </div>
  );
}
