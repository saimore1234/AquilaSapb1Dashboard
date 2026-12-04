import { useState } from 'react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { Note, PageHeader, useLoad } from '../shared';
import { Section } from '../kit/document';
import { execution } from '../execution/api';

/** Manufacturing Settings of the company (ERPNext "Manufacturing Settings"). Stored in the portal; nothing is sent to SAP. */
export default function PpcManufacturingSettings() {
  const toast = useToast();
  const { canEdit } = usePermissions();
  const [stamp, setStamp] = useState(0);
  const config = useLoad(() => execution.manufacturingConfig(), `manufacturing-settings:${stamp}`);
  const [busy, setBusy] = useState(false);

  async function toggle(on: boolean) {
    if (!config.data) return;
    setBusy(true);
    try {
      await execution.saveManufacturingConfig({ requireFgReceiptBeforeFinish: on, version: config.data.version });
      toast.show({ variant: 'success', title: 'Manufacturing settings saved' });
    } catch (err) {
      toast.show({ variant: 'error', title: 'Not saved', description: errorText(err) });
    } finally {
      setBusy(false);
      setStamp((s) => s + 1);
    }
  }

  if (config.error) return <div className="card"><ErrorState message={config.error} onRetry={config.reload} /></div>;
  if (!config.data) return <LoadingState />;
  const c = config.data;
  return (
    <div className="space-y-4">
      <PageHeader title="Manufacturing Settings" subtitle="Rules that apply to every work order of this company" />
      <Section title="Work order finish">
        <label className="flex items-start gap-3 text-sm" data-setting="require-fg-receipt">
          <input type="checkbox" className="mt-1" checked={c.requireFgReceiptBeforeFinish} disabled={!canEdit || busy}
            aria-label="Require finished goods receipt before work order finish" onChange={(e) => void toggle(e.target.checked)} />
          <span>
            <span className="font-medium">Require finished goods receipt before work order finish</span>
            <span className="block text-ink-tertiary">
              Off (default): a work order can be finished while good units are still to be received; Finish lists them as a note and they can be received afterwards.
              On: Finish and completion are refused until every good unit of the last step (and of completed rework) is received into the finished goods warehouse.
            </span>
          </span>
        </label>
        <p className="text-xs text-ink-tertiary mt-2" data-field="updated">{c.updatedBy ? `Last changed by ${c.updatedBy}` : 'Never changed: the defaults apply.'}</p>
      </Section>
      {!canEdit && <Note>You can view these settings; changing them needs the edit permission.</Note>}
    </div>
  );
}
