import type { Paged } from '../api';
import { DocTable, type Column, type ColumnKind } from '../kit/table';

export interface GridColumn<T> { header: string; right?: boolean; cell: (row: T) => React.ReactNode; kind?: ColumnKind; sort?: (row: T) => string | number | null | undefined; optional?: boolean }

/** A server-paged table; now the standard DocTable, so every list of the module looks and behaves the same. */
export default function DataGrid<T>({ data, error, loading, retry, columns, rowKey, onPage, empty, search }: {
  data: Paged<T> | null; error: string | null; loading: boolean; retry: () => void; columns: GridColumn<T>[]; rowKey: (row: T) => string; onPage: (page: number) => void; empty: string; search?: (row: T) => string;
}) {
  const cols: Column<T>[] = columns.map((c, i) => ({ key: `${i}-${c.header}`, header: c.header, cell: c.cell, kind: c.kind ?? (c.right ? 'qty' : i === 0 ? 'id' : 'text'), sort: c.sort, optional: c.optional }));
  return (
    <DocTable rows={data?.items} columns={cols} rowKey={rowKey} loading={loading} error={error} retry={retry} empty={empty} search={search}
      page={data?.page ?? 1} totalPages={data?.totalPages ?? 1} totalCount={data?.totalCount} onPage={onPage} />
  );
}
