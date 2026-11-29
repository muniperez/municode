import { LoaderCircle } from "lucide-react";
import type { DevelopmentWorkspaceVm } from "@/models/controlPlane";
import { Disclosure } from "@/core/components/Disclosure";

const stages = [
  { id: "preparing_vm", label: "Preparing VM" },
  { id: "preparing_storage", label: "Preparing storage" },
  { id: "setting_up", label: "Setting up VM" },
  { id: "checking_readiness", label: "Checking readiness" },
  { id: "ready", label: "Ready" },
];

export function vmStartup(vm: DevelopmentWorkspaceVm) {
  const ready = vm.phase === "ready" && vm.desiredState === "running" && !vm.errorCode;
  const stopping = ["draining", "detaching", "deleting", "awaiting_git_save", "stopping"].includes(vm.phase);
  const unsettled = vm.desiredState === "running" && ["blocked", "failed"].includes(vm.phase);
  // The worker requeues a start whose step couldn't be confirmed, so it can still reach Ready without another start.
  const reconciling = unsettled && (vm.startupOperationStatus === "pending" || vm.startupOperationStatus === "running");
  const failed = unsettled && !reconciling;
  const starting = reconciling
    || (vm.desiredState === "running" && !vm.errorCode && !ready && !failed && !stopping && vm.phase !== "stopped");
  const applicable = stages.filter(stage => vm.kind === "primary" || stage.id !== "preparing_storage");
  const current = applicable.findIndex(stage => stage.id !== "ready" && stage.id === vm.startupStage);
  return { ready, failed, starting, reconciling, stages: applicable, current };
}

export function WorkspaceVmStartup({ vm, pending = false }: { vm: DevelopmentWorkspaceVm; pending?: boolean }) {
  const { ready, starting, reconciling, failed, stages, current } = vmStartup(vm);
  const stage = stages[current];
  const status = pending || starting
    ? reconciling ? "Reconciling VM startup…" : "Starting VM…"
    : failed ? "VM startup failed" : ready ? "Ready" : "";

  return <div className={pending || starting || failed ? "space-y-2 border-t px-5 py-3 text-sm" : undefined}>
    <p role="status" className={ready ? "sr-only" : failed ? "font-medium text-destructive" : "flex items-center gap-2 font-medium"}>
      {(pending || starting) && <LoaderCircle aria-hidden="true" className="size-4 motion-safe:animate-spin" />}
      {status}
    </p>
    {reconciling && !pending && <p className="text-muted-foreground">
      Resources remain reserved and billed while provider state is reconciled.
    </p>}
    {(starting || failed) && <Disclosure label="Details" className="rounded-md border text-sm" contentClassName="space-y-3 text-muted-foreground">
        {stage && <ol aria-label="VM startup stages" className="flex flex-wrap gap-2">
          {stages.map(({ id, label }, index) => <li key={id} aria-current={index === current ? "step" : undefined}
            className={`rounded-md border px-2 py-1 text-xs ${index < current ? "bg-success-surface text-success"
              : index === current ? "border-current font-medium" : "text-muted-foreground"}`}>
            <span className="sr-only">{index < current ? "Completed: " : index > current ? "Upcoming: " : failed ? "Last reported: " : "Current: "}</span>
            {label}
          </li>)}
        </ol>}
        {reconciling
          ? <p>The worker automatically retries unconfirmed provider steps. Refresh status checks provider state but does not start another VM.</p>
          : failed
            ? <p>Refresh status checks provider state without starting another VM. Retry start stops this failed attempt and starts this VM generation once.</p>
            : <p>Automatic startup is in progress. Refresh status checks provider state without starting another VM.</p>}
        <p>Check provider account access, region/capacity, runtime health and provider console state. Contact your operator if the problem persists.</p>
        {vm.errorCode && <div className="break-words">
          <p>Reported code: <code>{vm.errorCode}</code></p>
          <p>{vm.errorMessage ?? "No additional details reported."}</p>
        </div>}
    </Disclosure>}
  </div>;
}
