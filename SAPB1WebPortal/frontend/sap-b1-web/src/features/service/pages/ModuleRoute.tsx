import { Navigate, useParams } from 'react-router-dom';
import ModulePage from './ModulePage';
import { SERVICE_MODULES } from './modules';

/** Resolves /service/:page to its screen spec; an unknown page goes back to the Control Tower. */
export default function ModuleRoute() {
  const { page } = useParams();
  const spec = SERVICE_MODULES.find((m) => m.path === page);
  return spec ? <ModulePage spec={spec} /> : <Navigate to="/service" replace />;
}
