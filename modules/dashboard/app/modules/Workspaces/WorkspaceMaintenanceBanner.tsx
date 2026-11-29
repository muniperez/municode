import { useEffect, useState } from "react";
import { useAuth } from "@/core/auth/AuthProvider";
import { subscribeMaintenanceFailures } from "@/api/apiClient";
import { getWorkspaceMaintenance } from "@/api/workspacesApi";
import { Button } from "@/components/ui/button";

export function WorkspaceMaintenanceBanner() {
  const { selectedOrganization } = useAuth();
  const organizationId = selectedOrganization?.id;
  const [enabled, setEnabled] = useState(false);
  const [unavailable, setUnavailable] = useState(false);
  const [retry, setRetry] = useState(0);

  useEffect(() => {
    setEnabled(false);
    setUnavailable(false);
  }, [organizationId]);

  useEffect(() => {
    if (!organizationId) return;
    const controller = new AbortController();
    let active = true;
    let observation = 0;

    const refresh = () => {
      const current = ++observation;
      getWorkspaceMaintenance(organizationId, controller.signal)
        .then(state => {
          if (active && current === observation) {
            setEnabled(state.enabled);
            setUnavailable(false);
          }
        })
        .catch(() => {
          if (active && current === observation && !controller.signal.aborted) setUnavailable(true);
        });
    };

    refresh();
    const interval = window.setInterval(refresh, 15_000);
    const unsubscribe = subscribeMaintenanceFailures(() => {
      if (active) {
        ++observation;
        setEnabled(true);
      }
    });
    return () => {
      active = false;
      controller.abort();
      window.clearInterval(interval);
      unsubscribe();
    };
  }, [organizationId, retry]);

  if (!enabled && !unavailable) return null;
  return (
    <div
      role={enabled ? "alert" : "status"}
      aria-live={enabled ? "assertive" : "polite"}
      className="mb-4 rounded-md border border-amber-300 bg-amber-50 px-4 py-3 text-sm text-amber-950 dark:border-amber-800 dark:bg-amber-950 dark:text-amber-100"
    >
      {enabled && <>
        <p className="font-medium">Workspace maintenance is in progress.</p>
        <p>Workspace changes are paused. Reads and existing connections continue.</p>
      </>}
      {unavailable && <div>
        <p>Maintenance status could not be refreshed.</p>
        <Button variant="outline" onClick={() => setRetry(value => value + 1)}>Retry maintenance status</Button>
      </div>}
    </div>
  );
}
