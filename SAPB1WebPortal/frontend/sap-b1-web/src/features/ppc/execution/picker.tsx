import { useEffect, useState } from 'react';
import { useToast } from '../../../context/ToastContext';
import { errorText } from '../api';
import { Field, useLoad } from '../shared';
import { execution, type WorkOrder } from './api';

/** Chooses a work order (live ones by default) and hands back its full, current record. The register pages use it to start a transaction from the right work order. */
export default function WorkOrderPicker({ onPick, statuses = ['Released', 'InProgress', 'OnHold'], label = 'Work order', refreshKey = 0, initialId }: {
  onPick: (order: WorkOrder | null) => void; statuses?: string[]; label?: string; refreshKey?: number;
  /** Work order to select when the picker first appears (e.g. arriving from a link). It is loaded from the server, so it need not be in the list. */
  initialId?: number | null;
}) {
  const toast = useToast();
  const list = useLoad(async () => (await Promise.all(statuses.map((s) => execution.orders({ status: s, pageSize: 100 })))).flatMap((r) => r.items).sort((a, b) => b.id - a.id), `picker:${statuses.join()}:${refreshKey}`);
  const [id, setId] = useState(initialId && initialId > 0 ? String(initialId) : '');
  useEffect(() => {
    if (!id) { onPick(null); return; }
    let live = true;
    execution.order(Number(id)).then((o) => live && onPick(o)).catch((err) => toast.show({ variant: 'error', title: 'Could not open the work order', description: errorText(err) }));
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [id, refreshKey]);
  return (
    <Field label={label}>
      <select className="ctl w-full max-w-md" aria-label={label} value={id} onChange={(e) => setId(e.target.value)}>
        <option value="">{list.loading ? 'Loading…' : (list.data ?? []).length ? 'Choose a work order…' : 'No live work order'}</option>
        {(list.data ?? []).map((o) => <option key={o.id} value={o.id}>{o.number} · {o.itemCode} · {o.status}</option>)}
        {id && !(list.data ?? []).some((o) => String(o.id) === id) && <option value={id}>{`WO-${id.padStart(6, '0')}`}</option>}
      </select>
    </Field>
  );
}
