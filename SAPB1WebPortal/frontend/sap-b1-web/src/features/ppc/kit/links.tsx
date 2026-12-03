import { Link } from 'react-router-dom';

/**
 * Central routes for every manufacturing document. A document number such as "WO-000012" carries its own id,
 * so any screen that shows a number can link it without knowing where the record lives.
 */
const PREFIX: Record<string, { path: (id: number) => string; label: string }> = {
  MRP: { path: (id) => `/ppc/mrp-runs/${id}`, label: 'MRP' },
  PP: { path: (id) => `/ppc/plans/${id}`, label: 'Production plan' },
  WO: { path: (id) => `/ppc/work-orders/${id}`, label: 'Work order' },
  JC: { path: (id) => `/ppc/job-cards/${id}`, label: 'Job card' },
  MR: { path: (id) => `/ppc/material-requests/${id}`, label: 'Material request' },
  MT: { path: (id) => `/ppc/material-transfers/${id}`, label: 'Material transfer' },
  QI: { path: (id) => `/ppc/quality/inspections/${id}`, label: 'Quality inspection' },
  RW: { path: (id) => `/ppc/quality/rework/${id}`, label: 'Rework order' },
  SE: { path: (id) => `/ppc/quality/scrap/${id}`, label: 'Scrap entry' },
  PE: { path: (id) => `/ppc/production-entries/${id}`, label: 'Production entry' },
  FG: { path: (id) => `/ppc/finished-goods/${id}`, label: 'Finished goods receipt' },
  PRQ: { path: (id) => `/purchase/mrp-requests/${id}`, label: 'Purchase request (portal)' },
  PPO: { path: (id) => `/purchase/mrp-orders/${id}`, label: 'Purchase order (portal)' }
};

const NUMBER = /^([A-Z]{2,3})-0*(\d+)$/;

export const docNumber = (prefix: keyof typeof PREFIX | string, id: number) => `${prefix}-${String(id).padStart(6, '0')}`;

/** The route of a document number, or null when it is not a manufacturing document number. */
export function docHref(ref: string | null | undefined): string | null {
  if (!ref) return null;
  const m = NUMBER.exec(ref.trim());
  if (!m) return null;
  const p = PREFIX[m[1]];
  return p ? p.path(Number(m[2])) : null;
}
export const docKind = (ref: string) => PREFIX[NUMBER.exec(ref.trim())?.[1] ?? '']?.label ?? 'Document';

export const salesOrderHref = (docNum: number | string) => `/ppc/sales-order/${docNum}`;
export const bomHref = (source: string | null | undefined, ref: string | null | undefined, portalId?: number | null) =>
  portalId ? `/ppc/bom/portal/${portalId}` : ref ? (source === 'Portal' ? `/ppc/bom/code/${encodeURIComponent(ref)}` : `/ppc/bom/sap/${encodeURIComponent(ref)}`) : null;
export const itemHref = (code: string) => `/ppc/items?search=${encodeURIComponent(code)}`;

const LINK = 'font-medium text-brand-600 dark:text-brand-300 hover:text-brand-700 hover:underline underline-offset-2 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-brand-500 rounded-sm';

/** A document number as a link. Falls back to plain text when the number has no route. */
export function DocLink({ value, to, title, className = '' }: { value: string | null | undefined; to?: string | null; title?: string; className?: string }) {
  if (!value) return <span className="text-ink-tertiary">—</span>;
  const href = to ?? docHref(value);
  if (!href) return <span className={`font-medium ${className}`}>{value}</span>;
  return <Link to={href} className={`${LINK} whitespace-nowrap ${className}`} title={title ?? `Open ${docKind(value).toLowerCase()} ${value}`} data-doc={value}>{value}</Link>;
}

/** A SAP sales order number; opens the read-only sales order. */
export function SalesOrderLink({ docNum, line }: { docNum: number | null | undefined; line?: number | null }) {
  if (docNum == null) return <span className="text-ink-tertiary">—</span>;
  return <Link to={salesOrderHref(docNum)} className={`${LINK} whitespace-nowrap`} title={`Open SAP sales order ${docNum} (read only)`} data-doc={`SO-${docNum}`}>SO {docNum}{line != null ? ` / ${line}` : ''}</Link>;
}

/** A BOM reference; SAP BOMs open read-only, portal BOMs in the editor. */
export function BomLink({ source, code, version, portalId }: { source: string | null | undefined; code: string | null | undefined; version?: number | null; portalId?: number | null }) {
  const href = bomHref(source, code, portalId);
  if (!code || !href) return <span className="text-ink-tertiary">—</span>;
  return <Link to={href} className={`${LINK} whitespace-nowrap`} title={`Open ${source ?? ''} BOM ${code}`.replace('  ', ' ')} data-doc={`BOM:${code}`}>{code}{version ? ` v${version}` : ''}</Link>;
}

/** Item code with its name underneath. */
export function ItemCell({ code, name }: { code: string | null | undefined; name?: string | null }) {
  if (!code) return <span className="text-ink-tertiary">—</span>;
  return (
    <div className="min-w-0">
      <div className="font-medium text-ink-primary whitespace-nowrap">{code}</div>
      {name && <div className="text-xs text-ink-tertiary truncate max-w-[16rem]" title={name}>{name}</div>}
    </div>
  );
}

/** Replaces every document number inside free text (audit history, notes) with a link. */
export function LinkedText({ text }: { text: string | null | undefined }) {
  if (!text) return null;
  const parts = text.split(/\b((?:MRP|PP|WO|JC|MR|MT|QI|RW|SE|PE|FG)-\d{6})\b/g);
  return <>{parts.map((p, i) => (i % 2 === 1 ? <DocLink key={i} value={p} /> : <span key={i}>{p}</span>))}</>;
}
