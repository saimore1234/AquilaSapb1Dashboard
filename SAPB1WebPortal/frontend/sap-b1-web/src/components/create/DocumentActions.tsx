import { Link } from 'react-router-dom';
import { Copy, Plus } from 'lucide-react';
import { useAuth } from '../../context/AuthContext';
import { documentsCopyableFrom, findDocType } from '../../api/sapCreate';

/** "New <document>" on a list page, derived from the list's route (e.g. /sales/orders). Hidden without the module's Create permission and for types that have no create form. */
export function NewDocumentButton({ routeBase }: { routeBase: string }) {
  const { can } = useAuth();
  const [, module, kind] = routeBase.split('/');
  const type = module && kind ? findDocType(module, kind) : undefined;
  if (!type || !can(`${module === 'purchase' ? 'Purchase' : 'Sales'}.Create`)) return null;
  return (
    <Link to={`${routeBase}/new`} className="btn-primary text-sm py-2 px-3.5" data-testid="new-document">
      <Plus className="h-4 w-4" /> New {type.label}
    </Link>
  );
}

/** "Copy to" on a document's detail page: only open documents, only types SAP allows to follow this one, only with Create permission. */
export function CopyToMenu({ backRoute, docEntry, status }: { backRoute: string; docEntry: number; status: string }) {
  const { can } = useAuth();
  const [, module, kind] = backRoute.split('/');
  if (!module || !kind || status !== 'Open' || !can(`${module === 'purchase' ? 'Purchase' : 'Sales'}.Create`)) return null;
  const targets = documentsCopyableFrom(module, kind);
  if (targets.length === 0) return null;
  return (
    <div className="flex gap-2 flex-wrap" data-testid="copy-to">
      {targets.map((t) => (
        <Link key={t.kind} to={`/${module}/${t.kind}/new?copyFrom=${kind}:${docEntry}`} className="btn-secondary text-sm py-1.5 px-3">
          <Copy className="h-4 w-4" /> Copy to {t.label}
        </Link>
      ))}
    </div>
  );
}
