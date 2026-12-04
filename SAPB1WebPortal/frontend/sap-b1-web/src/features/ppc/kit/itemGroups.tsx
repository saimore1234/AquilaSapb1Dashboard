/**
 * Finished goods, sub-assemblies and raw materials: the three groups every planning table shows, in this order. The group comes from the
 * BOM explosion on the server (level 0 = what the customer ordered, made below it = sub-assembly, the rest = raw material), never from an
 * item code prefix.
 */
export type ItemCategory = 'FG' | 'SFG' | 'RM';

export const CATEGORY_ORDER: ItemCategory[] = ['FG', 'SFG', 'RM'];
export const CATEGORY_TITLE: Record<ItemCategory, string> = { FG: 'Finished goods', SFG: 'Sub-assemblies', RM: 'Raw materials' };
const CATEGORY_HINT: Record<ItemCategory, string> = {
  FG: 'Ordered by the customer (top of the BOM)',
  SFG: 'Made below a finished good from its own BOM',
  RM: 'Bought or taken from stock and consumed'
};
const CATEGORY_CLASS: Record<ItemCategory, string> = {
  FG: 'bg-brand-50 text-brand-700 ring-brand-200 dark:bg-brand-900/40 dark:text-brand-200 dark:ring-brand-800',
  SFG: 'bg-sky-50 text-sky-700 ring-sky-200 dark:bg-sky-900/30 dark:text-sky-200 dark:ring-sky-800',
  RM: 'bg-slate-100 text-slate-700 ring-slate-200 dark:bg-slate-800 dark:text-slate-200 dark:ring-slate-700'
};

export const asCategory = (c: string | null | undefined): ItemCategory => (c === 'FG' || c === 'SFG' ? c : 'RM');

/** The FG / SFG / RM badge, always with its text (never colour alone). */
export function CategoryBadge({ category }: { category: string | null | undefined }) {
  const c = asCategory(category);
  return (
    <span className={`inline-flex items-center rounded px-1.5 py-0.5 text-[10px] font-semibold tracking-wide ring-1 ring-inset ${CATEGORY_CLASS[c]}`} title={`${CATEGORY_TITLE[c]}: ${CATEGORY_HINT[c]}`} data-category={c}>
      {c}
    </span>
  );
}

/** Rows split into the three groups, in FG → SFG → RM order; empty groups are left out. */
export function groupByCategory<T>(rows: T[], category: (row: T) => string | null | undefined): { category: ItemCategory; rows: T[] }[] {
  return CATEGORY_ORDER.map((c) => ({ category: c, rows: rows.filter((r) => asCategory(category(r)) === c) })).filter((g) => g.rows.length > 0);
}

/** A group heading inside a table body: FINISHED GOODS (3). */
export function CategoryHeadingRow({ category, count, colSpan }: { category: ItemCategory; count: number; colSpan: number }) {
  return (
    <tr className="bg-surface-tertiary border-b border-border" data-group={category}>
      <td colSpan={colSpan} className="px-3 py-1.5 text-[11px] font-semibold uppercase tracking-wider text-ink-secondary">
        <span className="inline-flex items-center gap-2"><CategoryBadge category={category} /> {CATEGORY_TITLE[category]} <span className="font-normal text-ink-tertiary">({count})</span></span>
      </td>
    </tr>
  );
}

/** A group heading outside a table (for lists and trees). */
export function CategoryHeading({ category, count }: { category: ItemCategory; count: number }) {
  return (
    <div className="flex items-center gap-2 text-[11px] font-semibold uppercase tracking-wider text-ink-secondary" data-group={category}>
      <CategoryBadge category={category} /> {CATEGORY_TITLE[category]} <span className="font-normal text-ink-tertiary">({count})</span>
    </div>
  );
}
