import { useEffect, useState } from 'react';
import { AlertCircle, Loader2, ShieldAlert } from 'lucide-react';
import { getLookup, getWriteCapabilities, type LookupOption } from '../../api/sapCreate';

export function Field({ label, required, hint, error, children }: { label: string; required?: boolean; hint?: string; error?: string | null; children: React.ReactNode }) {
  return (
    <div>
      <label className="block text-sm font-medium text-ink-secondary mb-1.5">{label}{required && ' *'}</label>
      {children}
      {hint && !error && <p className="text-xs text-ink-tertiary mt-1">{hint}</p>}
      {error && <p className="text-xs text-danger mt-1" role="alert">{error}</p>}
    </div>
  );
}

export function ErrorBox({ message }: { message: string | null }) {
  if (!message) return null;
  return (
    <div role="alert" className="flex items-start gap-2 bg-danger-bg text-danger text-sm rounded-lg px-3.5 py-2.5">
      <AlertCircle className="h-4 w-4 shrink-0 mt-0.5" /> <span>{message}</span>
    </div>
  );
}

/** Loads a SAP lookup list once; an error is surfaced by the caller, never swallowed into an empty list. */
export function useLookup(name: string, enabled = true) {
  const [options, setOptions] = useState<LookupOption[]>([]);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    if (!enabled) return;
    let live = true;
    getLookup(name).then((o) => live && setOptions(o)).catch((e) => live && setError(e?.response?.data?.message || e.message));
    return () => { live = false; };
  }, [name, enabled]);
  return { options, error };
}

export function Select({ value, onChange, options, placeholder = 'Select…', id }: { value: string; onChange: (v: string) => void; options: LookupOption[]; placeholder?: string; id?: string }) {
  return (
    <select id={id} className="input-field" value={value} onChange={(e) => onChange(e.target.value)}>
      <option value="">{placeholder}</option>
      {options.map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}
    </select>
  );
}

/** True when the server has portal-to-SAP creation switched on. Shown as a banner so users know why Save is blocked. */
export function useSapWritesEnabled() {
  const [enabled, setEnabled] = useState<boolean | null>(null);
  useEffect(() => { getWriteCapabilities().then((c) => setEnabled(c.sapWritesEnabled)).catch(() => setEnabled(null)); }, []);
  return enabled;
}

export function SapWritesOffBanner() {
  return (
    <div role="status" data-testid="sap-writes-off" className="flex items-start gap-2 bg-warning-bg text-warning text-sm rounded-lg px-3.5 py-2.5">
      <ShieldAlert className="h-4 w-4 shrink-0 mt-0.5" />
      <span>Creating records in SAP from the portal is switched off on this server (<code>SapWrites:Enabled</code>). You can fill in the form, but it cannot be saved until an administrator enables it.</span>
    </div>
  );
}

export function SubmitButton({ busy, disabled, children }: { busy: boolean; disabled?: boolean; children: React.ReactNode }) {
  return (
    <button type="submit" className="btn-primary" disabled={busy || disabled}>
      {busy && <Loader2 className="h-4 w-4 animate-spin" />} {children}
    </button>
  );
}

export const cleanNum = (v: string) => (v.trim() === '' || Number.isNaN(Number(v)) ? undefined : Number(v));
