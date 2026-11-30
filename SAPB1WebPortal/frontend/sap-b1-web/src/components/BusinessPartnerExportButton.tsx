import { useRef, useState } from 'react';
import { Download, Loader2 } from 'lucide-react';
import { exportBusinessPartners, type BusinessPartnerExportQuery } from '../api/businessPartnerExport';
import { useToast } from '../context/ToastContext';
import { shareFile } from '../native/files';

interface Props {
  kind: 'customers' | 'suppliers';
  /** The filters the list is using now. */
  query: BusinessPartnerExportQuery;
  disabled?: boolean;
}

export default function BusinessPartnerExportButton({ kind, query, disabled }: Props) {
  const { show } = useToast();
  const [exporting, setExporting] = useState(false);
  const running = useRef(false); // state alone updates too late to stop a quick second click

  async function run() {
    if (running.current) return;
    running.current = true;
    setExporting(true);
    try {
      const { blob, count } = await exportBusinessPartners(kind, query);
      if (count === 0) {
        show({ variant: 'info', title: 'Nothing to export', description: `No ${kind} match your filters.` });
        return;
      }
      const filename = `${kind}.csv`;
      if (!(await shareFile(filename, blob, 'Export'))) download(filename, blob);
      show({ variant: 'success', title: 'Export ready', description: `${count.toLocaleString()} ${count === 1 ? kind.slice(0, -1) : kind} exported.` });
    } catch (error) {
      show({ variant: 'error', title: 'Export failed', description: (error as Error).message });
    } finally {
      running.current = false;
      setExporting(false);
    }
  }

  return (
    <button type="button" className="btn-secondary" onClick={run} disabled={disabled || exporting} aria-busy={exporting} aria-label={exporting ? 'Exporting' : 'Export'}>
      {exporting ? <Loader2 className="h-4 w-4 animate-spin" /> : <Download className="h-4 w-4" />}
      <span className="hidden sm:inline">{exporting ? 'Exporting…' : 'Export'}</span>
    </button>
  );
}

function download(filename: string, blob: Blob) {
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = filename;
  document.body.appendChild(link);
  link.click();
  link.remove();
  // some browsers start reading the file after click() returns
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000);
}
