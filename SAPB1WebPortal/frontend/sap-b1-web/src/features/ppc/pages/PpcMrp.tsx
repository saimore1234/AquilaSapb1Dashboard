import { useMemo, useState } from 'react';
import { Link, useLocation, useNavigate, useSearchParams } from 'react-router-dom';
import { useToast } from '../../../context/ToastContext';
import { Bar, BarChart, CartesianGrid, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import { ChevronDown, ChevronRight, Download } from 'lucide-react';
import StatCard from '../../../components/StatCard';
import Tabs from './PpcTabs';
import ChartCard from '../../../components/ui/ChartCard';
import { EmptyState, ErrorState, LoadingState } from '../../../components/StateViews';
import { useChartTheme } from '../../../components/sales/salesShared';
import { downloadCsv } from '../../../components/sales/salesUtils';
import { usePermissions } from '../../../permissions/usePermissions';
import { DEFAULT_RULES, errorText, ppc, type BomNode, type MrpLine, type MrpRequest, type MrpResult, type PlanningRules } from '../api';
import BomTreeTable from '../components/BomTreeTable';
import RulesBar from '../components/RulesBar';
import { Badge, day, isoDay, Note, PageHeader, qty, todayIso, useLoad } from '../shared';

const advice = (l: MrpLine) => (l.recommendation === 'Review' ? 'Review required' : l.recommendation);
const lineKey = (l: MrpLine) => `${l.itemCode}|${l.warehouse}|${l.requiredDate}`;

type View = 'materials' | 'shortages' | 'purchase' | 'bom';

export default function PpcMrp() {
  const [params] = useSearchParams();
  const state = useLocation().state as { lines?: { soDocEntry: number; soLineNum: number; quantity: number }[] } | null;
  const planId = Number(params.get('plan')) || null;
  const request: MrpRequest | null = planId ? { planId } : state?.lines?.length ? { lines: state.lines } : null;
  if (!request)
    return (
      <div className="space-y-4">
        <PageHeader title="Material Requirements Planning" />
        <div className="card">
          <EmptyState message="Choose what to plan" description="Select sales order lines, or open a production plan and run MRP." />
          <div className="flex justify-center gap-2 pb-4"><Link className="btn-primary" to="/ppc/demand">Sales order lines</Link><Link className="btn-secondary" to="/ppc/plans">Production plans</Link></div>
        </div>
      </div>
    );
  return <WithRules request={request} />;
}

function WithRules({ request }: { request: MrpRequest }) {
  const [rules, setRules] = useState<PlanningRules>(DEFAULT_RULES);
  return <Run request={{ ...request, rules }} rules={rules} setRules={setRules} />;
}

function Run({ request, rules, setRules }: { request: MrpRequest; rules: PlanningRules; setRules: (r: PlanningRules) => void }) {
  const { data, error, loading, reload } = useLoad<MrpResult>(() => ppc.mrp(request), JSON.stringify(request));
  const [view, setView] = useState<View>('materials');
  const [focus, setFocus] = useState('');
  const navigate = useNavigate();
  const toast = useToast();
  const { canCreate } = usePermissions();
  const [saving, setSaving] = useState(false);
  // one key per calculated result: pressing Save twice, or retrying after a lost answer, stores one run
  const saveKey = useMemo(() => `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`, [data]);

  async function save() {
    setSaving(true);
    try {
      const run = await ppc.saveRun(saveKey, request);
      toast.show({ variant: 'success', title: 'Saved as proposals', description: 'Nothing was created in SAP.' });
      navigate(`/ppc/proposals?run=${run}`);
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not saved', description: errorText(err) });
    } finally {
      setSaving(false);
    }
  }

  const header = (
    <PageHeader title="Material Requirements Planning" subtitle={'planId' in request ? `Production plan ${request.planId}` : `${request.lines.length} sales order line(s)`}>
      {'planId' in request && <Link className="btn-secondary" to={`/ppc/plans/${request.planId}`}>Back to plan</Link>}
      <button className="btn-secondary" onClick={reload} disabled={loading}>Run again</button>
      {canCreate && <button className="btn-primary" onClick={save} disabled={loading || saving || !data?.lines.some((l) => l.netRequirement > 0)}>{saving ? 'Saving…' : 'Save as proposals'}</button>}
    </PageHeader>
  );
  const bar = <RulesBar rules={rules} onApply={setRules} busy={loading} />;
  if (loading) return <div className="space-y-4">{header}{bar}<LoadingState label="Calculating requirements…" /></div>;
  if (error || !data) return <div className="space-y-4">{header}{bar}<div className="card"><ErrorState message={error ?? 'No result.'} onRetry={reload} /></div></div>;

  const short = data.lines.filter((l) => l.netRequirement > 0);
  return (
    <div className="space-y-4">
      {header}
      {bar}
      <Note>A calculation from SAP data as it is now. Nothing is ordered or sent. Save as proposals to review and approve it.</Note>
      {data.warnings.map((w) => <Note key={w} tone="warning">{w}</Note>)}
      <div className="grid grid-cols-2 md:grid-cols-5 gap-3">
        <StatCard variant="compact" label="Material lines" value={data.lines.length} />
        <StatCard variant="compact" label="Short" value={short.length} />
        <StatCard variant="compact" label="To buy" value={short.filter((l) => l.recommendation === 'Buy').length} />
        <StatCard variant="compact" label="To make" value={short.filter((l) => l.recommendation === 'Make').length} />
        <StatCard variant="compact" label="Late to order" value={short.filter((l) => l.isLate).length} hint="Order date already passed" />
      </div>
      <Tabs
        value={view}
        onChange={(v) => setView(v as View)}
        tabs={[['materials', 'All materials'], ['shortages', `Shortages (${short.length})`], ['purchase', 'Purchase recommendations'], ['bom', 'BOM explosion']]}
      />
      {view === 'materials' && <Grid lines={data.lines} focus={focus} setFocus={setFocus} />}
      {view === 'shortages' && <Shortages lines={short} open={(item) => { setFocus(item); setView('materials'); }} />}
      {view === 'purchase' && <Purchase lines={short.filter((l) => l.recommendation === 'Buy')} />}
      {view === 'bom' && <BomTreeTable roots={data.trees} lines={data.lines} />}
      <details className="card text-sm text-ink-secondary">
        <summary className="cursor-pointer font-medium text-ink-primary">How the figures are calculated</summary>
        <ul className="list-disc pl-5 mt-2 space-y-1">
          <li>Other committed = SAP committed − the sales order quantity being planned (so it is not counted twice).</li>
          <li>Free stock = on hand − other committed − minimum stock. Shortfalls are first made up from open supply.</li>
          <li>Net requirement = gross demand − from stock − from open purchase and production orders. Only the net quantity of a made item is exploded into its BOM.</li>
          <li>Order date = required date − the item's lead time. Suggested quantity = net requirement; minimum order and multiple quantities are not applied.</li>
          <li>Open supply counts whatever its expected date; a late one is marked. Capacity, scrap, alternative items and stock in other warehouses are not considered.</li>
        </ul>
      </details>
    </div>
  );
}

const COLUMNS: { label: string; get: (l: MrpLine) => string | number; number?: boolean }[] = [
  { label: 'Item', get: (l) => l.itemCode }, { label: 'Name', get: (l) => l.itemName }, { label: 'Type', get: (l) => l.itemType }, { label: 'Whs', get: (l) => l.warehouse },
  { label: 'Level', get: (l) => l.level, number: true }, { label: 'Gross', get: (l) => l.grossDemand, number: true }, { label: 'On hand', get: (l) => l.onHand, number: true },
  { label: 'Committed', get: (l) => l.otherCommitted, number: true }, { label: 'Min stock', get: (l) => l.safetyStock, number: true },
  { label: 'Open PO', get: (l) => l.openPurchase, number: true }, { label: 'Open prod.', get: (l) => l.openProduction, number: true },
  { label: 'Not counted', get: (l) => l.ignoredSupply, number: true }, { label: 'Net / suggested', get: (l) => l.netRequirement, number: true }, { label: 'Required', get: (l) => isoDay(l.requiredDate) },
  { label: 'Lead days', get: (l) => l.leadTimeDays, number: true }, { label: 'Order by', get: (l) => isoDay(l.orderDate) }, { label: 'Advice', get: advice }
];

function exportLines(name: string, lines: MrpLine[]) {
  downloadCsv(`${name}-${todayIso()}.csv`, [...COLUMNS.map((c) => c.label), 'Vendor', 'Demand from', 'Used in', 'Note'],
    lines.map((l) => [...COLUMNS.map((c) => c.get(l)), l.vendorName ?? l.vendorCode, l.sources.join('; '), l.usedIn.join('; '), l.note]));
}

function Grid({ lines, focus, setFocus }: { lines: MrpLine[]; focus: string; setFocus: (v: string) => void }) {
  const { canExport } = usePermissions();
  const [filter, setFilter] = useState('');
  const [group, setGroup] = useState<'' | 'itemType' | 'warehouse' | 'recommendation'>('');
  const [sort, setSort] = useState<{ column: number; down: boolean } | null>(null);
  const [open, setOpen] = useState<string | null>(null);

  const shown = useMemo(() => {
    const term = focus.toLowerCase();
    const rows = lines.filter((l) => (!term || `${l.itemCode} ${l.itemName}`.toLowerCase().includes(term)) && (!filter || advice(l) === filter));
    if (sort) {
      const get = COLUMNS[sort.column].get;
      rows.sort((a, b) => (get(a) < get(b) ? -1 : get(a) > get(b) ? 1 : 0) * (sort.down ? -1 : 1));
    }
    if (group) rows.sort((a, b) => a[group].localeCompare(b[group]));
    return rows;
  }, [lines, focus, filter, group, sort]);

  return (
    <div className="card p-0 overflow-hidden">
      <div className="p-3 flex flex-wrap gap-3 border-b border-border">
        <input className="ctl w-56" placeholder="Search item" aria-label="Search item" value={focus} onChange={(e) => setFocus(e.target.value)} />
        <select className="ctl" aria-label="Advice" value={filter} onChange={(e) => setFilter(e.target.value)}><option value="">All advice</option>{['Sufficient', 'Make', 'Buy', 'Review required'].map((a) => <option key={a}>{a}</option>)}</select>
        <select className="ctl" aria-label="Group by" value={group} onChange={(e) => setGroup(e.target.value as typeof group)}><option value="">No grouping</option><option value="itemType">Group by type</option><option value="warehouse">Group by warehouse</option><option value="recommendation">Group by advice</option></select>
        {canExport && <button className="btn-secondary btn-compact ml-auto" disabled={!shown.length} onClick={() => exportLines('mrp', shown)}><Download className="h-4 w-4" /> CSV</button>}
      </div>
      <div className="overflow-x-auto">
        <table className="sheet">
          <thead><tr className="text-xs uppercase text-ink-tertiary border-b border-border">
            <th className="w-8"><span className="sr-only">Details</span></th>
            {COLUMNS.map((c, i) => (
              <th key={c.label} className={`px-2 py-2 whitespace-nowrap ${c.number ? 'text-right' : 'text-left'}`}>
                <button className="uppercase hover:text-ink-primary" onClick={() => setSort((s) => ({ column: i, down: s?.column === i ? !s.down : false }))}>{c.label}{sort?.column === i ? (sort.down ? ' ▼' : ' ▲') : ''}</button>
              </th>
            ))}
          </tr></thead>
          <tbody>
            {shown.length === 0 && <tr><td colSpan={COLUMNS.length + 1}><EmptyState message="No material lines match." /></td></tr>}
            {shown.map((l, i) => (
              <Row key={lineKey(l)} line={l} expanded={open === lineKey(l)} toggle={() => setOpen(open === lineKey(l) ? null : lineKey(l))}
                groupTitle={group && l[group] !== shown[i - 1]?.[group] ? l[group] : null} />
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}

function Row({ line: l, expanded, toggle, groupTitle }: { line: MrpLine; expanded: boolean; toggle: () => void; groupTitle: string | null }) {
  const cell = (c: (typeof COLUMNS)[number], i: number) => {
    const v = c.get(l);
    const label = c.label;
    return (
      <td key={i} className={`px-2 py-1.5 whitespace-nowrap ${c.number ? 'text-right tabular-nums' : ''} ${label === 'Net / suggested' && l.netRequirement > 0 ? 'font-semibold text-danger' : ''}`}>
        {label === 'Advice' ? <Badge text={String(v)} /> : label === 'Required' ? day(l.requiredDate) : label === 'Order by' ? <span className={l.isLate ? 'text-danger' : ''}>{day(l.orderDate)}{l.isLate ? ' (late)' : ''}</span>
          : label === 'Name' ? <span className="block max-w-[14rem] truncate" title={l.itemName}>{l.itemName}</span> : typeof v === 'number' ? qty.format(v) : v}
      </td>
    );
  };
  return (
    <>
      {groupTitle && <tr className="bg-surface-tertiary"><td colSpan={COLUMNS.length + 1} className="px-3 py-1 text-xs font-semibold uppercase">{groupTitle}</td></tr>}
      <tr className="border-b border-border">
        <td className="px-1"><button aria-expanded={expanded} aria-label={`Details for ${l.itemCode}`} onClick={toggle}>{expanded ? <ChevronDown className="h-4 w-4" /> : <ChevronRight className="h-4 w-4" />}</button></td>
        {COLUMNS.map(cell)}
      </tr>
      {expanded && (
        <tr className="border-b border-border bg-surface-tertiary/50">
          <td />
          <td colSpan={COLUMNS.length} className="px-2 py-2 text-xs text-ink-secondary">
            Demand from: {l.sources.join(', ') || '—'} · Used in: {l.usedIn.join(', ') || 'direct demand'} · From stock {qty.format(l.fromStock)} · From open supply {qty.format(l.fromSupply)}
            {l.supplyIsLate && <span className="text-warning"> · some of that supply is expected after the required date</span>}
            {l.vendorName && <> · Preferred vendor: {l.vendorName}</>}
            {l.ignoredSupply > 0 && <span className="text-warning"> · {qty.format(l.ignoredSupply)} of open supply not counted (too old or planned)</span>}
            {l.staleCommitted > 0 && <span className="text-warning"> · {qty.format(l.staleCommitted)} committed to long-overdue production orders</span>}
            {l.note && <> · {l.note}</>}
          </td>
        </tr>
      )}
    </>
  );
}

function Shortages({ lines, open }: { lines: MrpLine[]; open: (item: string) => void }) {
  const { gridColor, axisColor, tooltipStyle } = useChartTheme();
  if (!lines.length) return <div className="card"><EmptyState message="No shortages. Existing stock and supply cover this demand." /></div>;
  const byItem = new Map<string, number>();
  for (const l of lines) byItem.set(l.itemCode, (byItem.get(l.itemCode) ?? 0) + l.netRequirement);
  const top = [...byItem].map(([item, short]) => ({ item, short })).sort((a, b) => b.short - a.short).slice(0, 12);
  const dates = [...new Set(lines.map((l) => isoDay(l.requiredDate)))].sort();
  return (
    <div className="grid grid-cols-1 xl:grid-cols-2 gap-3">
      <ChartCard title="Largest shortages" subtitle="Net quantity per item, each in its own unit">
        <ResponsiveContainer width="100%" height={Math.max(180, top.length * 28)}>
          <BarChart data={top} layout="vertical">
            <CartesianGrid strokeDasharray="3 3" horizontal={false} stroke={gridColor} />
            <XAxis type="number" tick={{ fontSize: 11, fill: axisColor }} /><YAxis type="category" dataKey="item" width={120} tick={{ fontSize: 11, fill: axisColor }} />
            <Tooltip contentStyle={tooltipStyle} formatter={(v: number) => qty.format(v)} />
            <Bar dataKey="short" name="Short" fill="#c2410c" radius={[0, 3, 3, 0]} />
          </BarChart>
        </ResponsiveContainer>
      </ChartCard>
      <ChartCard title="Shortage timeline" subtitle="By the date the material is needed; red = order date already passed">
        <ol className="space-y-2 max-h-96 overflow-auto">
          {dates.map((date) => (
            <li key={date} className="border-l-2 border-border-strong pl-3">
              <p className="text-xs font-semibold text-ink-secondary">{day(date)}</p>
              <div className="flex flex-wrap gap-1.5 mt-1">
                {lines.filter((l) => isoDay(l.requiredDate) === date).map((l) => (
                  <button key={lineKey(l)} onClick={() => open(l.itemCode)} title={`${l.itemName} — for ${l.sources.join(', ')}`}
                    className={`${l.isLate ? 'badge-danger' : 'badge-warning'} hover:underline`}>{l.itemCode}: {qty.format(l.netRequirement)}</button>
                ))}
              </div>
            </li>
          ))}
        </ol>
      </ChartCard>
    </div>
  );
}

function Purchase({ lines }: { lines: MrpLine[] }) {
  const { canExport } = usePermissions();
  if (!lines.length) return <div className="card"><EmptyState message="Nothing to buy for this demand." /></div>;
  return (
    <div className="card p-0 overflow-hidden">
      <div className="p-3 flex flex-wrap items-center justify-between gap-2 border-b border-border">
        <p className="text-sm text-ink-secondary">For review. No purchase request or order is created, and vendors are not contacted.</p>
        {canExport && <button className="btn-secondary btn-compact" onClick={() => exportLines('purchase-recommendations', lines)}><Download className="h-4 w-4" /> CSV</button>}
      </div>
      <div className="overflow-x-auto">
        <table className="sheet">
          <thead><tr className="text-left text-xs uppercase text-ink-tertiary border-b border-border">{['Item', 'Whs', 'Suggested', 'On hand', 'Open PO', 'Required', 'Order by', 'Lead days', 'Preferred vendor', 'Status'].map((h) => <th key={h} className="px-3 py-2">{h}</th>)}</tr></thead>
          <tbody>
            {lines.map((l) => (
              <tr key={lineKey(l)} className="border-b border-border">
                <td className="px-3 py-1.5"><div className="font-medium">{l.itemCode}</div><div className="text-xs text-ink-tertiary">{l.itemName}</div></td>
                <td className="px-3">{l.warehouse}</td><td className="px-3 tabular-nums font-semibold">{qty.format(l.netRequirement)} {l.uom}</td><td className="px-3 tabular-nums">{qty.format(l.onHand)}</td>
                <td className="px-3 tabular-nums">{qty.format(l.openPurchase)}</td><td className="px-3 whitespace-nowrap">{day(l.requiredDate)}</td><td className="px-3 whitespace-nowrap">{day(l.orderDate)}</td>
                <td className="px-3 tabular-nums">{l.leadTimeDays}</td><td className="px-3">{l.vendorName ?? l.vendorCode ?? 'None in SAP'}</td>
                <td className="px-3">{l.isLate ? <span className="badge-danger">Order now</span> : <span className="badge-neutral">To review</span>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}

