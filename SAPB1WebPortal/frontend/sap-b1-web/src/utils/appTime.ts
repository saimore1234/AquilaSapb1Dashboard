/**
 * Time zone rules for the portal.
 *  - The server stores every system timestamp (created, saved, submitted, approved, checked, audit, stock movements) in UTC and sends it WITHOUT a zone mark.
 *  - The screens and printed records show those timestamps in the plant time zone, with its label, so a printed record reads the same on every machine.
 *  - Times a person typed into a form (a distillation start time, a scheduled start) are plant times already and are never converted.
 * The plant zone is VITE_PLANT_TIMEZONE (a plain setting, not a secret); Asia/Kolkata is the fallback.
 */
const FALLBACK_ZONE = 'Asia/Kolkata';

function valid(zone: string): boolean {
  try { new Intl.DateTimeFormat('en-GB', { timeZone: zone }); return true; } catch { return false; }
}
const configured = (import.meta.env.VITE_PLANT_TIMEZONE as string | undefined)?.trim();
export const plantTimeZone: string = configured && valid(configured) ? configured : FALLBACK_ZONE;

/** A server timestamp as a Date. A value with no zone mark is UTC (read once, never converted twice). */
export function parseUtc(iso: string | null | undefined): Date | null {
  if (!iso) return null;
  const hasZone = /(Z|[+-]\d{2}:?\d{2})$/i.test(iso);
  const d = new Date(hasZone ? iso : `${iso}Z`);
  return Number.isNaN(d.getTime()) ? null : d;
}

/** Short zone label such as "IST" (falls back to the zone name where the browser has no short name). */
export function zoneLabel(at: Date = new Date()): string {
  const part = new Intl.DateTimeFormat('en-GB', { timeZone: plantTimeZone, timeZoneName: 'short' }).formatToParts(at).find((p) => p.type === 'timeZoneName')?.value;
  if (!part) return plantTimeZone;
  return part === 'GMT+5:30' ? 'IST' : part;
}

/** "17-Dec-2026 11:48 IST". Pass label=false for a column whose header already names the zone. */
export function stampUtc(iso: string | null | undefined, label = true): string {
  const d = parseUtc(iso);
  if (!d) return iso ? String(iso) : '—';
  const text = new Intl.DateTimeFormat('en-GB', { timeZone: plantTimeZone, day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit', hour12: false }).format(d).replace(',', '');
  return label ? `${text} ${zoneLabel(d)}` : text;
}
