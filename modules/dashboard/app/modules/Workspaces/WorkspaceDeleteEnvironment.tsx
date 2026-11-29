import { useEffect, useId, useRef, useState, type ComponentProps, type ReactNode } from "react";
import { deleteWorkspace } from "@/api/workspacesApi";
import { Button } from "@/components/ui/button";
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, DialogTrigger,
} from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import type { DevelopmentWorkspace, DevelopmentWorkspaceVm } from "@/models/controlPlane";
import { message } from "./workspaceVmLabels";

// Local-only primary compute is intentionally retained after stop; temporary VMs must still release it.
export function workspaceDeleteAvailable(vms: DevelopmentWorkspaceVm[], failed: boolean, deleting: boolean, storageLayout = 1) {
  return failed || (!deleting && vms.every(vm => vm.phase === "stopped" && vm.desiredState === "stopped"
    && (!vm.computeReserved || (storageLayout === 3 && vm.kind === "primary"))));
}

export function WorkspaceDeleteDialog({ item, organizationId, available, open, onOpenChange, refresh, trigger, onCloseAutoFocus }: {
  item: DevelopmentWorkspace; organizationId: string; available: boolean;
  open: boolean; onOpenChange: (open: boolean) => void;
  // Called after deletion is accepted; failures are ignored so the page keeps its last state.
  refresh: () => Promise<void>;
  trigger?: ReactNode;
  onCloseAutoFocus?: ComponentProps<typeof DialogContent>["onCloseAutoFocus"];
}) {
  const [typedName, setTypedName] = useState("");
  const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [errorCode, setErrorCode] = useState<string | null>(null);
  const mounted = useRef(true);
  const nameId = useId();
  useEffect(() => { mounted.current = true; return () => { mounted.current = false; }; }, []);
  useEffect(() => { if (!open) { setTypedName(""); setError(null); setErrorCode(null); } }, [open]);
  const confirmed = typedName.trim() === item.name;
  const remove = async () => {
    if (!available || !confirmed || pending) return;
    setPending(true);
    setError(null);
    setErrorCode(null);
    try {
      await deleteWorkspace(item.id, organizationId);
      if (!mounted.current) return;
      onOpenChange(false);
      try { await refresh(); } catch { /* The page keeps its last state; the user can refresh manually. */ }
    } catch (reason) {
      if (mounted.current) {
        setError(message(reason));
        const code = (reason as { code?: unknown })?.code;
        setErrorCode(typeof code === "string" ? code : null);
      }
    }
    finally { if (mounted.current) setPending(false); }
  };
  return <Dialog open={open} onOpenChange={next => {
    if (pending) return;
    setTypedName(""); setError(null);
    onOpenChange(next && available);
  }}>
    {trigger && <DialogTrigger asChild>{trigger}</DialogTrigger>}
    <DialogContent className="flex max-h-[90dvh] max-w-lg flex-col overflow-hidden p-0" onCloseAutoFocus={onCloseAutoFocus}
      onEscapeKeyDown={event => { if (pending) event.preventDefault(); }}
      onInteractOutside={event => { if (pending) event.preventDefault(); }}>
      <DialogHeader className="shrink-0 px-6 pt-6">
        <DialogTitle>Delete {item.name} permanently?</DialogTitle>
        <DialogDescription>{item.storageLayout === 3
          ? "This destroys the retained VPS and its local disk, the only copy of your workspace data, and ends its compute billing."
          : "This permanently deletes the workspace and its saved data."} Stopping VMs keeps your files; deleting the workspace does not. This cannot be undone.</DialogDescription>
      </DialogHeader>
      <div className="min-h-0 flex-1 space-y-4 overflow-y-auto px-6 py-4">
        <p className="text-sm font-medium text-destructive">Data loss warning: any files not backed up or pushed to Git are lost permanently.</p>
        <div className="space-y-2 text-sm">
          <label htmlFor={nameId} className="block">Type <strong className="break-all">{item.name}</strong> to confirm permanent deletion</label>
          <Input id={nameId} autoComplete="off" value={typedName} disabled={pending} onChange={event => setTypedName(event.target.value)} />
        </div>
        {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
        {errorCode && <details className="rounded-md border p-3 text-xs"><summary className="cursor-pointer font-medium">Technical Details</summary><p className="mt-2 break-words text-muted-foreground">Lifecycle code: {errorCode}</p></details>}
      </div>
      <DialogFooter className="shrink-0 gap-2 border-t px-6 py-4">
        <Button variant="outline" disabled={pending} onClick={() => onOpenChange(false)}>Cancel</Button>
        <Button variant="destructive" disabled={!confirmed || pending} onClick={() => void remove()}>
          {pending ? "Deleting…" : "Delete permanently"}</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}

export function WorkspaceDeleteEnvironment({ item, organizationId, vms, failed, deleting, refresh }: {
  item: DevelopmentWorkspace; organizationId: string; vms: DevelopmentWorkspaceVm[];
  failed: boolean; deleting: boolean; refresh: () => Promise<void>;
}) {
  const [open, setOpen] = useState(false);
  const available = workspaceDeleteAvailable(vms, failed, deleting, item.storageLayout);
  return <section aria-labelledby="delete-environment-heading" className="space-y-3 rounded-lg border border-destructive/50 p-4">
    <div className="flex flex-wrap items-start justify-between gap-3">
      <div className="min-w-0 max-w-prose space-y-1">
        <h2 id="delete-environment-heading" className="text-lg font-semibold">Delete workspace</h2>
        <p className="text-sm text-muted-foreground">{item.storageLayout === 3
          ? "Permanently destroy the VPS and local disk, end compute billing, and lose its only copy of workspace data."
          : "Permanently delete this workspace and its saved data. Stopping VMs keeps your files; deleting the workspace does not."} Separate confirmation is required.</p>
        {!available && !deleting && <p className="text-sm text-muted-foreground">Stop all VMs and wait until they finish stopping before deleting.</p>}
      </div>
      <WorkspaceDeleteDialog item={item} organizationId={organizationId} available={available} open={open} onOpenChange={setOpen}
        refresh={refresh} trigger={<Button variant="destructive" disabled={!available}>{failed ? "Retry delete workspace" : "Delete workspace"}</Button>} />
    </div>
  </section>;
}
