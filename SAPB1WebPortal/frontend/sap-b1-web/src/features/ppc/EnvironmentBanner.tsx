import { useEffect, useState } from 'react';
import { apiClient } from '../../api/client';

export interface PpcEnvironment {
  mode: string; banner: string; portalDatabase: string | null; portalServer: string | null; companyCode: string; companyName: string | null; sapCompanyDatabase: string | null;
  sapReachable: boolean; sapError: string | null; portalReachable: boolean; missingMigrations: string[]; sapPosting: string; draftWorkOrders: number; releasedWorkOrders: number; inProgressWorkOrders: number;
}

export const loadEnvironment = async () => (await apiClient.get<{ data: PpcEnvironment }>('/ppc/environment')).data.data;

/** Visual only, for a client demonstration: hides the strip. Nothing about the environment, SAP posting or any server check changes. */
const PRESENTATION_MODE = import.meta.env.VITE_PRESENTATION_MODE === 'true';

/** Which data the screens show: real SAP read only on a local database, made-up data, or production. Shown on every page except in production. */
export function EnvironmentBanner() {
  const [env, setEnv] = useState<PpcEnvironment | null>(null);
  useEffect(() => { if (PRESENTATION_MODE) return; loadEnvironment().then(setEnv).catch(() => setEnv(null)); }, []);
  if (PRESENTATION_MODE || !env || env.mode === 'Production' || env.mode === 'Preview') return null;   // the preview host shows its own banner
  const local = env.mode === 'LocalDevelopment';
  return (
    <div role="status" data-environment={env.mode}
      className={`mb-3 rounded-lg px-3 py-1.5 text-xs font-semibold flex flex-wrap gap-x-4 gap-y-0.5 ${local ? 'bg-amber-600 text-white' : 'bg-danger-bg text-danger'}`}>
      <span>{env.banner}</span>
      <span className="font-normal">Company {env.companyCode}{env.sapCompanyDatabase ? ` · SAP database ${env.sapCompanyDatabase}` : ''}{env.sapReachable ? '' : ' (SAP not reachable)'}</span>
      <span className="font-normal">Portal database {env.portalDatabase ?? '—'}</span>
      <span className="font-normal">SAP posting disabled</span>
    </div>
  );
}
