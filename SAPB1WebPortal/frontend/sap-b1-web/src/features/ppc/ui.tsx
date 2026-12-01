import { Skeleton } from '../../components/ui/Skeleton';

export function TableSkeletonRows({ columns, rows = 6 }: { columns: number; rows?: number }) {
  return (
    <>
      {Array.from({ length: rows }).map((_, i) => (
        <tr key={i} className="border-b border-border"><td colSpan={columns} className="px-3 py-2.5"><Skeleton className="h-4 w-full" /></td></tr>
      ))}
    </>
  );
}
