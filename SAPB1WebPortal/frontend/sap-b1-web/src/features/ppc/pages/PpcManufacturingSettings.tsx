import { useState } from 'react';
import { ErrorState, LoadingState } from '../../../components/StateViews';
import { useToast } from '../../../context/ToastContext';
import { usePermissions } from '../../../permissions/usePermissions';
import { errorText } from '../api';
import { Note, PageHeader, useLoad } from '../shared';
import { Section } from '../kit/document';
import { execution, type ClosureControls, type ManufacturingConfig, type ManufacturingConfigInput } from '../execution/api';

type Flag = { [K in keyof ManufacturingConfig]: ManufacturingConfig[K] extends boolean ? K : never }[keyof ManufacturingConfig];
type Tolerance = 'productionVarianceTolerancePct' | 'materialVarianceTolerancePct' | 'costVarianceTolerancePct';

const FLAGS: { key: Flag & keyof ClosureControls; label: string; help: string }[] = [
  { key: 'requireZeroWipBeforeClose', label: 'Require zero WIP before closing', help: 'On (default): material still in WIP blocks closing until it is returned, consumed or scrapped. Off: WIP can only be carried with an approval; it is never dropped silently.' },
  { key: 'allowProductionVariance', label: 'Allow closure with production quantity variance', help: 'Off (default): a difference between good and planned quantity needs an approval (or blocks, if approval is off). On: a variance within the tolerance below is accepted, with remarks.' },
  { key: 'approveProductionVariance', label: 'Approval for production quantity variance', help: 'On (default): a variance that is not accepted goes to an approver. Off: such a variance blocks closing.' },
  { key: 'allowMaterialVariance', label: 'Allow closure with material variance', help: 'Off (default): any difference between actual use (consumed + scrapped) and the planned requirement needs an approval. On: accepted within the tolerance, with remarks.' },
  { key: 'approveMaterialVariance', label: 'Approval for material variance', help: 'On (default): a variance beyond the rules goes to an approver. Off: it blocks closing.' },
  { key: 'approveCostVariance', label: 'Approval for cost variance', help: 'On (default): a cost variance beyond the tolerance, or a cost that cannot be calculated, needs an approval. Off: it is recorded as a note and needs remarks.' },
  { key: 'allowReopen', label: 'Allow reopening closed work orders', help: 'On (default): a closed work order can be reopened with a reason; its closure snapshot is kept. Off: closing is final.' },
  { key: 'approveReopen', label: 'Approval for reopening', help: 'On (default): reopening is a request an approver decides. Off: an authorised user reopens at once (still audited).' }
];
const TOLERANCES: { key: Tolerance; label: string }[] = [
  { key: 'productionVarianceTolerancePct', label: 'Production variance tolerance %' },
  { key: 'materialVarianceTolerancePct', label: 'Material variance tolerance %' },
  { key: 'costVarianceTolerancePct', label: 'Cost variance tolerance %' }
];

/** Manufacturing Settings of the company (ERPNext "Manufacturing Settings"). Stored in the portal; nothing is sent to SAP. Every change is audited. */
export default function PpcManufacturingSettings() {
  const toast = useToast();
  const { canEdit } = usePermissions();
  const [stamp, setStamp] = useState(0);
  const config = useLoad(() => execution.manufacturingConfig(), `manufacturing-settings:${stamp}`);
  const [busy, setBusy] = useState(false);
  const [draft, setDraft] = useState<Partial<Record<Tolerance, string>>>({});

  async function save(change: Omit<ManufacturingConfigInput, 'version'>) {
    if (!config.data) return;
    setBusy(true);
    try {
      await execution.saveManufacturingConfig({ ...change, version: config.data.version });
      toast.show({ variant: 'success', title: 'Manufacturing settings saved' });
      setDraft({});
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
  const changed = TOLERANCES.filter((t) => draft[t.key] !== undefined && Number(draft[t.key]) !== c[t.key]);
  const invalid = changed.filter((t) => { const v = draft[t.key] ?? ''; return v.trim() === '' || !(Number(v) >= 0 && Number(v) <= 100); });
  const toggle = (key: Flag, label: string, help: string) => (
    <label key={key} className="flex items-start gap-3 text-sm" data-setting={key}>
      <input type="checkbox" className="mt-1" checked={c[key]} disabled={!canEdit || busy} aria-label={label} onChange={(e) => void save({ [key]: e.target.checked })} />
      <span><span className="font-medium">{label}</span><span className="block text-ink-tertiary">{help}</span></span>
    </label>
  );
  return (
    <div className="space-y-4">
      <PageHeader title="Manufacturing Settings" subtitle="Rules that apply to every work order of this company" />
      <Section title="Work order finish">
        {toggle('requireFgReceiptBeforeFinish', 'Require finished goods receipt before work order finish',
          'Off (default): a work order can be finished while good units are still to be received; Finish lists them as a note and they can be received afterwards. On: Finish and completion are refused until every good unit of the last step (and of completed rework) is received into the finished goods warehouse.')}
      </Section>
      <Section title="Work order closure" subtitle="Closing is checked on the server: production, finished goods, material, WIP, quality and cost. A tolerance never hides a variance: it is shown, and closing within it needs remarks. No approval is ever automatic.">
        <div className="space-y-3">{FLAGS.map((f) => toggle(f.key, f.label, f.help))}</div>
        <div className="mt-4 flex flex-wrap items-end gap-4" data-section="tolerances">
          {TOLERANCES.map((t) => (
            <label key={t.key} className="text-sm" data-setting={t.key}>{t.label}
              <input className={`ctl block w-32 text-right ${invalid.includes(t) ? 'border-danger' : ''}`} type="number" min={0} max={100} step="0.0001" aria-label={t.label} disabled={!canEdit || busy}
                value={draft[t.key] ?? String(c[t.key])} onChange={(e) => setDraft({ ...draft, [t.key]: e.target.value })} />
            </label>
          ))}
          {canEdit && <button className="btn-primary" data-action="save-tolerances" disabled={busy || changed.length === 0 || invalid.length > 0}
            onClick={() => void save(Object.fromEntries(changed.map((t) => [t.key, Number(draft[t.key])])))}>Save tolerances</button>}
          {invalid.length > 0 && <span className="text-sm text-danger">A tolerance is a percentage from 0 to 100.</span>}
        </div>
        <p className="text-xs text-ink-tertiary mt-2">The production tolerance applies only when production variance is allowed, the material tolerance only when material variance is allowed; the cost tolerance always applies.</p>
      </Section>
      <p className="text-xs text-ink-tertiary" data-field="updated">{c.updatedBy ? `Last changed by ${c.updatedBy}` : 'Never changed: the defaults apply.'}</p>
      {!canEdit && <Note>You can view these settings; changing them needs the edit permission.</Note>}
    </div>
  );
}
