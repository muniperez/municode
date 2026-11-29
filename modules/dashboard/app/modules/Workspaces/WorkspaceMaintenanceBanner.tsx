import { useEffect, useState } from "react";
import { useAuth } from "@/core/auth/AuthProvider";
import { subscribeMaintenanceFailures } from "@/api/apiClient";
import { getWorkspaceMaintenance } from "@/api/workspacesApi";

export function WorkspaceMaintenanceBanner() {
  const { selectedOrganization } = useAuth();
  const organizationId = selectedOrganization?.id;
  const [enabled, setEnabled] = useState(false);

  useEffect(() => {
    setEnabled(false);
    if (!organizationId) return;
    const controller = new AbortController();
    let active = true;

    const refresh = () => {
      getWorkspaceMaintenance(organizationId, controller.signal)
        .then(state => {
          if (active) setEnabled(state.enabled);
        })
        .catch(() => {});
    };

    refresh();
    const interval = window.setInterval(refresh, 15_000);
    const unsubscribe = subscribeMaintenanceFailures(() => {
      if (active) setEnabled(true);
    });
    return () => {
      active = false;
      controller.abort();
      window.clearInterval(interval);
      unsubscribe();
    };
  }, [organizationId]);

  if (!enabled) return null;
  return (
    <div
      role="alert"
      aria-live="assertive"
      className="mb-4 rounded-md border border-amber-300 bg-amber-50 px-4 py-3 text-sm text-amber-950 dark:border-amber-800 dark:bg-amber-950 dark:text-amber-100"
    >
      <p className="font-medium">Workspace maintenance is in progress.</p>
      <p>Workspace changes are paused. Reads and existing connections continue.</p>
    </div>
  );
}
