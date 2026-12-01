import Pagination from '../../../components/Pagination';
import { EmptyState, ErrorState } from '../../../components/StateViews';
import type { Paged } from '../api';
import { TableSkeletonRows } from '../ui';

export interface GridColumn<T> { header: string; right?: boolean; cell: (row: T) => React.ReactNode }

/** A server-paged table with loading, error and empty states. */
export default function DataGrid<T>({ data, error, loading, retry, columns, rowKey, onPage, empty }: {
  data: Paged<T> | null; error: string | null; loading: boolean; retry: () => void; columns: GridColumn<T>[]; rowKey: (row: T) => string; onPage: (page: number) => void; empty: string;
}) {
  if (error) return <div className="card"><ErrorState message={error} onRetry={retry} /></div>;
  return (
    <div className="card p-0 overflow-hidden">
      <div className="overflow-x-auto">
        <table className="sheet">
          <thead><tr className="text-xs uppercase text-ink-tertiary border-b border-border">
            {columns.map((c) => <th key={c.header} className={`px-3 py-2 whitespace-nowrap ${c.right ? 'text-right' : 'text-left'}`}>{c.header}</th>)}
          </tr></thead>
          <tbody>
            {loading || !data ? <TableSkeletonRows columns={columns.length} /> : data.items.length === 0 ? (
              <tr><td colSpan={columns.length}><EmptyState message={empty} /></td></tr>
            ) : data.items.map((row) => (
              <tr key={rowKey(row)} className="border-b border-border hover:bg-surface-tertiary/60">
                {columns.map((c) => <td key={c.header} className={`px-3 py-1.5 ${c.right ? 'text-right tabular-nums' : ''}`}>{c.cell(row)}</td>)}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {data && (
        <>
          <p className="px-3 py-1.5 text-xs text-ink-tertiary border-t border-border">{data.totalCount.toLocaleString('en-IN')} record(s)</p>
          <Pagination page={data.page} totalPages={data.totalPages} onPageChange={onPage} />
        </>
      )}
    </div>
  );
}
