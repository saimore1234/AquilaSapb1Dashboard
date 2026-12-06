import { useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { Plus, Power } from 'lucide-react';
import { useAuth } from '../../context/AuthContext';
import { useToast } from '../../context/ToastContext';
import { apiError, setItemActive } from '../../api/sapCreate';
import { CreateBusinessPartnerModal, CreateItemModal, CreateWarehouseModal } from './MasterModals';

type Kind = 'item' | 'customer' | 'supplier' | 'warehouse';
const META: Record<Kind, { label: string; perm: string }> = {
  item: { label: 'New Item', perm: 'Items.Create' },
  customer: { label: 'New Customer', perm: 'Customers.Create' },
  supplier: { label: 'New Supplier', perm: 'Suppliers.Create' },
  warehouse: { label: 'New Warehouse', perm: 'Warehouses.Create' }
};

/** "New …" button + create form for a SAP master. After creation the new record is opened (item/customer/supplier) or the list is refreshed (warehouse). */
export function NewMasterButton({ kind, onCreated }: { kind: Kind; onCreated?: (code: string) => void }) {
  const { can } = useAuth();
  const navigate = useNavigate();
  const [open, setOpen] = useState(false);
  if (!can(META[kind].perm)) return null;
  const done = (code: string) => {
    onCreated?.(code);
    if (kind === 'item') navigate(`/inventory/items/${encodeURIComponent(code)}`);
    if (kind === 'customer') navigate(`/business-partners/customers/${encodeURIComponent(code)}`);
    if (kind === 'supplier') navigate(`/business-partners/suppliers/${encodeURIComponent(code)}`);
  };
  return (
    <>
      <button type="button" className="btn-primary text-sm py-2 px-3.5" onClick={() => setOpen(true)} data-testid={`new-${kind}`}><Plus className="h-4 w-4" /> {META[kind].label}</button>
      {kind === 'item' && <CreateItemModal open={open} onClose={() => setOpen(false)} onCreated={done} />}
      {(kind === 'customer' || kind === 'supplier') && <CreateBusinessPartnerModal open={open} supplier={kind === 'supplier'} onClose={() => setOpen(false)} onCreated={done} />}
      {kind === 'warehouse' && <CreateWarehouseModal open={open} onClose={() => setOpen(false)} onCreated={done} />}
    </>
  );
}

/** Activate / deactivate an item in SAP (Items.Edit). */
export function ItemStatusButton({ itemCode, active, onChanged }: { itemCode: string; active: boolean; onChanged: () => void }) {
  const { can } = useAuth();
  const toast = useToast();
  const [busy, setBusy] = useState(false);
  if (!can('Items.Edit')) return null;
  async function toggle() {
    if (busy) return;
    if (active && !window.confirm(`Deactivate item ${itemCode}? It will no longer be selectable on new documents.`)) return;
    setBusy(true);
    try {
      await setItemActive(itemCode, !active);
      toast.show({ variant: 'success', title: active ? 'Item deactivated' : 'Item activated', description: itemCode });
      onChanged();
    } catch (e) { toast.show({ variant: 'error', title: 'Status not changed', description: apiError(e, 'Could not change the item status.') }); } finally { setBusy(false); }
  }
  return <button type="button" className="btn-secondary text-sm" disabled={busy} onClick={toggle} data-testid="item-status"><Power className="h-4 w-4" /> {active ? 'Deactivate' : 'Activate'}</button>;
}
