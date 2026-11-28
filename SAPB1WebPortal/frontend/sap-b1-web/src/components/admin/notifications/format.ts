/** Server times are UTC; shown in the viewer's local time, India format. */
export function formatWhen(utc: string | null | undefined): string {
  if (!utc) return '—';
  return new Date(utc.endsWith('Z') ? utc : `${utc}Z`).toLocaleString('en-IN');
}
