import { Link, useSearchParams } from 'react-router-dom';
import { getItemOpenOrders, getItemSales } from '../../api/sales';
import type { ItemOpenOrderReport, ItemOpenOrderRow, ItemSalesReport, ItemSalesRow } from '../../types';
import DetailReport, { type Col } from './DetailReport';
import { formatDate } from './salesShared';
import { formatAmount, formatQty } from './formatters';
import { useSalesFilters } from './salesFilters';
import { salesReportLink } from '../../data/salesReports';

const rupees = { format: (v: number | null | undefined) => formatAmount(v, { zero: true }) };
const qty = { format: (v: number | null | undefined) => formatQty(v) };
const dash = (v: string | null | undefined) => v || '—';
const foot = 'px-3 py-2.5 font-semibold bg-surface-tertiary/60 border-t border-border-strong';
const link = 'font-medium text-brand-600 dark:text-brand-400 hover:underline';

/** Link from a summary row to its line report, carrying this report's own filters so the lines add up to the row. */
function useItemDrill(reportId: string) {
  const [search] = useSearchParams();
  return (itemCode: string, label: React.ReactNode) => {
    if (!itemCode) return label; // service lines have no item code to drill into
    const params = Object.fromEntries([...search.entries()].filter(([k]) => k !== 'page' && k !== 'item'));
    return <Link className={link} title="Show the lines behind this row" to={salesReportLink(reportId, { ...params, itemCode })}>{label}</Link>;
  };
}

// ---------------------------------------------------------------- Item-wise Open Order Summary
export function ItemOpenOrderSummarySection() {
  const drill = useItemDrill('open-sales-order-lines');
  const cols: Col<ItemOpenOrderRow>[] = [
    { key: 'ic', header: 'Item Code', render: (r) => drill(r.itemCode, r.itemCode || '(no item code)'), csv: (r) => r.itemCode, nowrap: true },
    { key: 'aroma', header: 'Aroma Code', render: (r) => dash(r.aromaCode), csv: (r) => r.aromaCode, nowrap: true },
    { key: 'id', header: 'Item Description', render: (r) => dash(r.itemDescription), csv: (r) => r.itemDescription },
    { key: 'uom', header: 'UoM', render: (r) => dash(r.uom), csv: (r) => r.uom, nowrap: true },
    { key: 'ord', header: 'Orders', align: 'right', render: (r) => r.orders, csv: (r) => r.orders },
    { key: 'cus', header: 'Customers', align: 'right', render: (r) => r.customers, csv: (r) => r.customers },
    { key: 'ln', header: 'Open Lines', align: 'right', render: (r) => r.openLines, csv: (r) => r.openLines },
    { key: 'oq', header: 'Ordered Qty', align: 'right', render: (r) => qty.format(r.orderedQuantity), csv: (r) => r.orderedQuantity },
    { key: 'bq', header: 'Open Qty', align: 'right', render: (r) => qty.format(r.openQuantity), csv: (r) => r.openQuantity },
    { key: 'val', header: 'Line Total', align: 'right', render: (r) => rupees.format(r.lineTotal), csv: (r) => r.lineTotal },
    { key: 'ov', header: 'Open Value', align: 'right', render: (r) => rupees.format(r.openValue), csv: (r) => r.openValue },
    { key: 'old', header: 'Oldest Order', render: (r) => formatDate(r.oldestOrderDate), csv: (r) => r.oldestOrderDate.slice(0, 10), nowrap: true }
  ];
  return (
    <DetailReport<ItemOpenOrderRow, ItemOpenOrderReport>
      id="ios"
      title="Item-wise Open Order Summary"
      definition="One row per item, added up from the open sales order lines (line status Open, order not cancelled). Line total is the full value of each open line, as in the line-level report; Open value is only the part not yet delivered (line total × open quantity ÷ ordered quantity). Both exclude tax. Click an item code to see its lines."
      fetcher={getItemOpenOrders}
      columns={cols}
      filters={['unit', 'warehouse', 'branch', 'salesperson', 'customerGroup', 'customer', 'category', 'item', 'allDates']}
      rowKey={(r) => r.itemCode}
      csvName="item-wise-open-orders"
      footer={(rep, ctx) => (
        <tr>
          <td className={foot} colSpan={ctx.aroma ? 4 : 3}>Total · {rupees.format(rep.totals.items)} items (all pages)</td>
          <td className={`${foot} text-right tabular-nums`}>{rupees.format(rep.totals.distinctOrders)}</td>
          <td className={foot} />
          <td className={`${foot} text-right tabular-nums`}>{rupees.format(rep.totals.openLines)}</td>
          <td className={`${foot} text-right tabular-nums`}>{qty.format(rep.totals.orderedQuantity)}</td>
          <td className={`${foot} text-right tabular-nums`}>{qty.format(rep.totals.openQuantity)}</td>
          <td className={`${foot} text-right tabular-nums`}>{rupees.format(rep.totals.lineTotal)}</td>
          <td className={`${foot} text-right tabular-nums`}>{rupees.format(rep.totals.openValue)}</td>
          <td className={foot} />
        </tr>
      )}
      footerCsv={(rep) => ['TOTAL', '', `${rep.totals.items} items`, '', rep.totals.distinctOrders, '', rep.totals.openLines, rep.totals.orderedQuantity, rep.totals.openQuantity, rep.totals.lineTotal, rep.totals.openValue, '']}
    />
  );
}

// ---------------------------------------------------------------- Item-wise Sales Summary
export function ItemSalesSummarySection() {
  const drill = useItemDrill('sales-register');
  const { applied } = useSalesFilters();
  const inclTax = applied.includeTax;
  const cols: Col<ItemSalesRow>[] = [
    { key: 'ic', header: 'Item Code', render: (r) => drill(r.itemCode, r.itemCode || '(no item code)'), csv: (r) => r.itemCode, nowrap: true },
    { key: 'aroma', header: 'Aroma Code', render: (r) => dash(r.aromaCode), csv: (r) => r.aromaCode, nowrap: true },
    { key: 'id', header: 'Item Description', render: (r) => dash(r.itemDescription), csv: (r) => r.itemDescription },
    { key: 'uom', header: 'UoM', render: (r) => dash(r.uom), csv: (r) => r.uom, nowrap: true },
    { key: 'doc', header: 'Documents', align: 'right', render: (r) => r.documents, csv: (r) => r.documents },
    { key: 'cus', header: 'Customers', align: 'right', render: (r) => r.customers, csv: (r) => r.customers },
    { key: 'qty', header: 'Quantity', align: 'right', render: (r) => qty.format(r.quantity), csv: (r) => r.quantity },
    { key: 'rate', header: 'Avg Rate (excl. tax)', align: 'right', render: (r) => (r.averageRate === null ? '—' : rupees.format(r.averageRate)), csv: (r) => r.averageRate },
    { key: 'net', header: 'Net Sales (excl. tax)', align: 'right', render: (r) => rupees.format(r.netSales), csv: (r) => r.netSales },
    { key: 'netinc', header: 'Net Sales (incl. tax)', align: 'right', render: (r) => rupees.format(r.netSalesInclTax), csv: (r) => r.netSalesInclTax }
  ];
  return (
    <DetailReport<ItemSalesRow, ItemSalesReport>
      id="isl"
      title="Item-wise Sales Summary"
      definition={`One row per item, added up from the Sales Register: A/R invoice lines${applied.netOfCreditNotes ? ' less credit-memo lines' : ''}, cancelled documents excluded, header discount spread over the lines. Sorted by net sales ${inclTax ? 'including' : 'excluding'} tax. Click an item code to see its lines.`}
      fetcher={getItemSales}
      columns={cols}
      filters={['unit', 'warehouse', 'branch', 'salesperson', 'customerGroup', 'customer', 'category', 'item']}
      rowKey={(r) => r.itemCode}
      csvName="item-wise-sales"
      footer={(rep, ctx) => (
        <tr>
          <td className={foot} colSpan={ctx.aroma ? 6 : 5}>Total · {rupees.format(rep.totals.items)} items (all pages)</td>
          <td className={`${foot} text-right tabular-nums`}>{qty.format(rep.totals.quantity)}</td>
          <td className={foot} />
          <td className={`${foot} text-right tabular-nums`}>{rupees.format(rep.totals.netSales)}</td>
          <td className={`${foot} text-right tabular-nums`}>{rupees.format(rep.totals.netSalesInclTax)}</td>
        </tr>
      )}
      footerCsv={(rep) => ['TOTAL', '', `${rep.totals.items} items`, '', '', '', rep.totals.quantity, '', rep.totals.netSales, rep.totals.netSalesInclTax]}
    />
  );
}
