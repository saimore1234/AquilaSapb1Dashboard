import { useEffect, useState } from 'react';
import { Link, Navigate, useNavigate, useParams } from 'react-router-dom';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { getSalesOrders } from '../../../api/sales';
import { errorText } from '../api';
import { boms } from '../bom/api';
import { useLoad } from '../shared';
import { ppcKit, type DocField } from '../kit/api';
import { ActivityList, DocumentHeader, InfoGrid, KpiCard, KpiGrid, Notice, RelatedDocs, Section } from '../kit/document';
import { DocLink } from '../kit/links';
import { StatusBadge } from '../kit/status';
import { DocTable, fmt, type Column } from '../kit/table';

/** Where each document kind lives in the menu, for the breadcrumb. */
const TRAIL: Record<string, { label: string; to: string }> = {
  'material-request': { label: 'Material Requests', to: '/ppc/material-requests' },
  'material-transfer': { label: 'Material Transfers', to: '/ppc/material-transfers' },
  inspection: { label: 'Quality Inspection', to: '/ppc/quality/inspections' },
  rework: { label: 'Rework', to: '/ppc/quality/rework' },
  scrap: { label: 'Scrap', to: '/ppc/quality/scrap' },
  'production-entry': { label: 'Production Entry', to: '/ppc/production-entry' },
  receipt: { label: 'Finished Goods', to: '/ppc/finished-goods' }
};

function value(f: DocField): React.ReactNode {
  if (f.value === null || f.value === undefined || f.value === '') return null;
  switch (f.type) {
    case 'doc': return <DocLink value={String(f.value)} to={f.link} />;
    case 'date': return fmt.date(String(f.value));
    case 'datetime': return fmt.dateTime(String(f.value));
    case 'number': return fmt.qty(Number(f.value));
    case 'money': return fmt.money(Number(f.value));
    case 'status': return <StatusBadge status={String(f.value)} />;
    default: return String(f.value);
  }
}

/** The common read-only page of material requests, transfers, inspections, scrap, rework, production entries and finished goods receipts. */
export default function PpcDocumentPage({ kind }: { kind: string }) {
  const { id } = useParams();
  const { data: doc, error, loading, reload } = useLoad(() => ppcKit.document(kind, Number(id)), `${kind}-${id}`);
  if (loading && !doc) return <LoadingState />;
  if (error || !doc) return <div className="card"><ErrorState message={error ?? 'The document could not be loaded.'} onRetry={reload} /></div>;

  const groups = [...new Set(doc.fields.map((f) => f.group))];
  const columns: Column<Record<string, unknown>>[] = doc.lineColumns.map((c, i) => ({
    key: c.key, header: c.label, kind: c.type === 'number' ? 'qty' : c.type === 'status' ? 'status' : i === 0 ? 'id' : 'text',
    cell: (r) => (c.type === 'status' ? <StatusBadge status={String(r[c.key] ?? '')} /> : c.type === 'number' ? fmt.qty(r[c.key] as number) : String(r[c.key] ?? '—')),
    sort: (r) => r[c.key] as string | number,
    total: c.type === 'number' && !/target|min|max|actual/i.test(c.key) ? (rows) => fmt.qty(rows.reduce((s, r) => s + Number(r[c.key] ?? 0), 0)) : undefined
  }));
  const work = doc.related.find((r) => r.kind === 'Work order');

  return (
    <div className="space-y-4" data-page="document" data-kind={kind}>
      <DocumentHeader kind={doc.kind} number={doc.number} status={doc.status} itemCode={doc.itemCode} itemName={doc.itemName} createdBy={doc.createdBy} createdAt={doc.createdAt}
        trail={[TRAIL[kind] ?? { label: 'Documents', to: '/ppc' }]}
        facts={work ? [{ label: 'Work order', value: <DocLink value={work.number} to={work.link} /> }] : []}
        actions={work ? <Link className="btn-secondary btn-compact" to={work.link}>Open work order</Link> : undefined} />
      {doc.sapNote && <Notice>{doc.sapNote}</Notice>}
      {doc.summary.length > 0 && (
        <KpiGrid cols={doc.summary.length >= 6 ? 6 : 4}>
          {doc.summary.map((s) => <KpiCard key={s.label} label={s.label} value={value(s) ?? '—'} testKey={s.label} tone={/reject|fail|scrap/i.test(s.label) && Number(s.value) > 0 ? 'danger' : 'neutral'} />)}
        </KpiGrid>
      )}
      <div className="grid gap-4 lg:grid-cols-3">
        <div className="lg:col-span-2 space-y-4">
          {groups.map((g) => (
            <Section key={g} title={g === 'Details' ? 'Document information' : g}>
              <InfoGrid items={doc.fields.filter((f) => f.group === g).map((f) => ({ label: f.label, value: value(f) }))} />
            </Section>
          ))}
          {doc.lineColumns.length > 0 && (
            <Section title="Lines" flush>
              <DocTable rows={doc.lines} columns={columns} rowKey={(r) => JSON.stringify(r)} empty="This document has no lines." dense />
            </Section>
          )}
        </div>
        <div className="space-y-4">
          <Section title="Related documents"><RelatedDocs items={doc.related} /></Section>
          <Section title="Activity"><ActivityList items={doc.activity} /></Section>
        </div>
      </div>
    </div>
  );
}

/** A SAP sales order number opens the portal's read-only sales order page (looked up by number; SAP is only read). */
export function PpcSalesOrderRef() {
  const { docNum } = useParams();
  const navigate = useNavigate();
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    let live = true;
    getSalesOrders({ search: docNum, page: 1, pageSize: 25 })
      .then((r) => {
        const hit = r.items.find((o) => String(o.docNum) === docNum);
        if (!live) return;
        if (hit) navigate(`/sales/orders/${hit.docEntry}`, { replace: true });
        else setError(`Sales order ${docNum} was not found in SAP for this company.`);
      })
      .catch((e) => live && setError(errorText(e)));
    return () => { live = false; };
  }, [docNum, navigate]);
  if (error) return <div className="card space-y-3"><ErrorState message={error} /><p className="text-sm text-center"><Link className="text-brand-600 hover:underline" to="/ppc/mrp-runs">Back to MRP</Link></p></div>;
  return <LoadingState label={`Opening sales order ${docNum}…`} />;
}

/** A portal BOM code opens that BOM's current version in the editor. */
export function PpcBomByCode() {
  const { code } = useParams();
  const { data, error } = useLoad(() => boms.get('Portal' as never, code ?? ''), `bom-code-${code}`);
  if (error) return <div className="card"><ErrorState message={error} /></div>;
  if (data?.id) return <Navigate replace to={`/ppc/bom/portal/${data.id}`} />;
  return <LoadingState label={`Opening BOM ${code}…`} />;
}
