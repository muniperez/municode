import { useEffect, useRef, useState } from "react";
import { ChevronDown } from "lucide-react";
import { workspaceOperation } from "@/api/workspacesApi";
import { Button } from "@/components/ui/button";
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from "@/components/ui/dialog";
import {
  DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuSeparator, DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import type { DevelopmentWorkspace } from "@/models/controlPlane";
import { WorkspaceDeleteDialog, workspaceDeleteAvailable } from "./WorkspaceDeleteEnvironment";
import { permanentDeletion } from "./workspaceCollection";
import { message, phaseLabel, type WorkspaceRefresh } from "./workspaceVmLabels";

type Props = {
  item: DevelopmentWorkspace;
  organizationId: string;
  // Reports refresh failures after an accepted mutation instead of throwing.
  refreshAfterMutation: WorkspaceRefresh;
  // False once permanent deletion is requested.
  canManage: boolean;
  // The member's role allows management; deletion stays retryable after a failed attempt.
  canManageRole: boolean;
  onRefreshStatus: () => void;
  refreshing: boolean;
};

export function WorkspaceEnvironmentActions({
  item, organizationId, refreshAfterMutation, canManage, canManageRole, onRefreshStatus, refreshing,
}: Props) {
  const vms = item.vms ?? [];
  const deletion = permanentDeletion(item);
  const canDelete = canManageRole && deletion !== "deleted";
  const deleteAvailable = workspaceDeleteAvailable(vms, deletion === "failed", deletion === "deleting", item.storageLayout);
  const [deleteOpen, setDeleteOpen] = useState(false);
  const deleteRequested = useRef(false);
  const [stopConfirmation, setStopConfirmation] = useState<string | null>(null);
  const [stopping, setStopping] = useState(false);
  const [stopError, setStopError] = useState<string | null>(null);
  const stopPending = useRef(false);
  const mounted = useRef(true);
  const trigger = useRef<HTMLButtonElement>(null);
  // Opened only after the menu has closed so the menu and dialog don't fight over focus and pointer events.
  const stopRequested = useRef(false);
  const stopSnapshot = JSON.stringify(vms.map(vm => [vm.id, vm.generation, vm.phase, vm.gitStatus]).sort());
  const stopOpen = canManage && stopConfirmation === stopSnapshot;
  // Radix reports menu close focus asynchronously, so read the latest state rather than a stale closure.
  const latest = useRef({ canManage, stopSnapshot, hasVms: vms.length > 0, canDelete, deleteAvailable });
  latest.current = { canManage, stopSnapshot, hasVms: vms.length > 0, canDelete, deleteAvailable };
  useEffect(() => { mounted.current = true; return () => { mounted.current = false; }; }, []);
  useEffect(() => { setStopConfirmation(null); setStopError(null); }, [stopSnapshot, canManage]);

  const stopAll = async () => {
    if (!canManage || !stopOpen || stopPending.current || !vms.length) return;
    stopPending.current = true;
    setStopping(true);
    setStopError(null);
    try {
      const observation = await workspaceOperation(item.id, organizationId, "stop-all");
      if (!mounted.current) return;
      setStopConfirmation(null);
      await refreshAfterMutation(observation);
    } catch (reason) { if (mounted.current) setStopError(message(reason)); }
    finally { stopPending.current = false; if (mounted.current) setStopping(false); }
  };
  return <>
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <Button ref={trigger} variant="outline">Workspace actions<ChevronDown aria-hidden="true" className="ml-1 h-4 w-4" /></Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end" onCloseAutoFocus={() => {
        if (deleteRequested.current) {
          deleteRequested.current = false;
          if (latest.current.canDelete && latest.current.deleteAvailable) setDeleteOpen(true);
        }
        if (!stopRequested.current) return;
        stopRequested.current = false;
        setStopError(null);
        if (latest.current.canManage && latest.current.hasVms) setStopConfirmation(latest.current.stopSnapshot);
      }}>
        <DropdownMenuItem disabled={refreshing} onSelect={onRefreshStatus}>Refresh status</DropdownMenuItem>
        {canManage && <DropdownMenuItem disabled={!vms.length || stopping} onSelect={() => { stopRequested.current = true; }}>
          Stop all VMs</DropdownMenuItem>}
        {canDelete && <>
          <DropdownMenuSeparator />
          <DropdownMenuItem disabled={!deleteAvailable} className="text-destructive focus:text-destructive"
            onSelect={() => { deleteRequested.current = true; }}>Delete workspace</DropdownMenuItem>
        </>}
      </DropdownMenuContent>
    </DropdownMenu>
    {canDelete && <WorkspaceDeleteDialog item={item} organizationId={organizationId} available={deleteAvailable}
      open={deleteOpen} onOpenChange={setDeleteOpen} refresh={() => refreshAfterMutation()}
      onCloseAutoFocus={event => { event.preventDefault(); trigger.current?.focus(); }} />}
    <Dialog open={stopOpen} onOpenChange={open => {
      if (stopping || open) return;
      setStopError(null);
      setStopConfirmation(null);
    }}>
      <DialogContent className="flex max-h-[90dvh] max-w-2xl flex-col overflow-hidden p-0" onCloseAutoFocus={event => { event.preventDefault(); trigger.current?.focus(); }}
        onEscapeKeyDown={event => { if (stopping) event.preventDefault(); }}
        onInteractOutside={event => { if (stopping) event.preventDefault(); }}>
        <DialogHeader className="shrink-0 px-6 pt-6">
          <DialogTitle>Stop all VMs?</DialogTitle>
          <DialogDescription>{item.storageLayout === 3
            ? "Stop retains the VPS and local disk and compute billing continues while stopped. Only separately confirmed Delete destroys the VPS and disk."
            : "Stopping keeps each VM's saved files."} Temporary VMs stop after Git work is saved.</DialogDescription>
        </DialogHeader>
        <div className="min-h-0 flex-1 space-y-3 overflow-y-auto px-6 py-4">
          <ul className="space-y-2 text-sm">
            {vms.map(vm => <li key={vm.id} className="break-words rounded-md border p-3">
              <strong>{vm.kind === "primary" ? "Primary VM" : vm.workBranch ?? "Temporary VM"}</strong> · {phaseLabel(vm)}
            </li>)}
          </ul>
          <p className="text-sm text-muted-foreground">Stopping does not delete the workspace or affect other workspaces.</p>
          <details className="rounded-md border p-3 text-xs">
            <summary className="cursor-pointer font-medium">Technical Details</summary>
            <div className="mt-2 space-y-2">
              {vms.map(vm => <p key={vm.id}>{vm.id} · generation {vm.generation} · phase {vm.phase} · Git save {vm.gitStatus}</p>)}
            </div>
          </details>
          {stopError && <p role="alert" className="text-sm text-destructive">{stopError}</p>}
        </div>
        <DialogFooter className="shrink-0 gap-2 border-t px-6 py-4">
          <Button variant="outline" disabled={stopping} onClick={() => setStopConfirmation(null)}>Cancel stop all</Button>
          <Button disabled={stopping || !canManage} onClick={() => void stopAll()}>{stopping ? "Stopping…" : "Confirm stop all"}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </>;
}
