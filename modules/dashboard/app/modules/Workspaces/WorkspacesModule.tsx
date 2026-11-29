import { useCallback, useEffect, useRef, useState } from "react";
import { Link, useNavigate, useParams } from "react-router-dom";
import { ChevronRight, MoreHorizontal, Terminal } from "lucide-react";
import { Button } from "@/components/ui/button";
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from "@/components/ui/dropdown-menu";
import { useSettings } from "@/modules/Settings/SettingsProvider";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { PageScaffold } from "@/core/components/PageScaffold";
import { CollectionToolbar } from "@/core/components/CollectionToolbar";
import { EmptyState } from "@/core/components/EmptyState";
import { compareRecords, useCollectionQuery } from "@/core/components/collectionQuery";
import { useAuth } from "@/core/auth/AuthProvider";
import { getWorkspace, listDevelopmentWorkspaces } from "@/api/workspacesApi";
import { ApiError, type DevelopmentWorkspace } from "@/models/controlPlane";
import { CreateWorkspaceDialog } from "./CreateWorkspaceDialog";
import { WorkspaceDetail } from "./WorkspaceDetail";
import { WorkspaceEnvironmentActions } from "./WorkspaceEnvironmentActions";
import { ephemeralSummary, lastActivity, permanentDeletion, primaryState, primaryVm } from "./workspaceCollection";
import { vmStartup } from "./WorkspaceVmStartup";
import { message } from "./workspaceVmLabels";

const fastPollMs = 3_000;
const slowPollMs = 10_000;
const slowPollAfterMs = 45_000;
const autoRefreshLimitMs = 180_000;
const statusRequestTimeoutMs = 15_000;

type LoadError = {
  kind: "timeout" | "missing" | "unavailable";
  summary: string;
  status?: number;
  code?: string;
  rawMessage?: string;
  details?: string[];
};

function createLoadError(reason: unknown, workspaceDetail: boolean): LoadError {
  if (reason instanceof ApiError) {
    if (reason.status === 404) return {
      kind: "missing",
      summary: "This workspace could not be found.",
      status: reason.status,
      code: reason.code,
      rawMessage: reason.message,
      details: reason.details.map(detail => `${detail.field}: ${detail.message}`),
    };
    if (reason.status === 401) return {
      kind: "unavailable",
      summary: "Sign in is required before workspaces can be loaded.",
      status: reason.status,
      code: reason.code,
      rawMessage: reason.message,
      details: reason.details.map(detail => `${detail.field}: ${detail.message}`),
    };
    if (reason.status === 403) return {
      kind: "unavailable",
      summary: "You do not have permission to view this workspace collection.",
      status: reason.status,
      code: reason.code,
      rawMessage: reason.message,
      details: reason.details.map(detail => `${detail.field}: ${detail.message}`),
    };
    return {
      kind: "unavailable",
      summary: workspaceDetail ? "Workspace status is unavailable." : "Workspaces are unavailable.",
      status: reason.status,
      code: reason.code,
      rawMessage: reason.message,
      details: reason.details.map(detail => `${detail.field}: ${detail.message}`),
    };
  }
  return {
    kind: "unavailable",
    summary: workspaceDetail ? "Workspace status is unavailable." : "Workspaces are unavailable.",
    rawMessage: reason instanceof Error ? reason.message : "The request could not be completed.",
  };
}

function RequestDetails({ error, timeout }: { error: LoadError; timeout?: boolean }) {
  const technical = [
    timeout ? "Transport: request timed out" : error.status ? `Transport: HTTP ${error.status}` : "Transport: network or browser request",
    error.code ? `API code: ${error.code}` : null,
    error.rawMessage ? `API message: ${error.rawMessage}` : null,
    ...(error.details ?? []).map(detail => `API detail: ${detail}`),
  ].filter((value): value is string => Boolean(value));
  return <details className="max-w-xl text-left">
    <summary className="cursor-pointer text-sm font-medium">Details</summary>
    <ul className="mt-2 list-disc space-y-1 pl-5 text-xs text-muted-foreground">
      {technical.map((value, index) => <li key={index}>{value}</li>)}
    </ul>
  </details>;
}

export function WorkspacesModule() {
  const { selectedOrganization } = useAuth();
  const { workspaceId } = useParams();
  if (!selectedOrganization) return <PageScaffold title="Workspaces"><p>Select an organization.</p></PageScaffold>;
  const canManage = ["owner", "admin", "developer"].includes(selectedOrganization.role?.toLowerCase() ?? "");
  return <OrganizationWorkspaces key={`${selectedOrganization.id}:${workspaceId ?? ""}`}
    organizationId={selectedOrganization.id} workspaceId={workspaceId} canManage={canManage} />;
}

function OrganizationWorkspaces({ organizationId, workspaceId, canManage }: {
  organizationId: string; workspaceId?: string; canManage: boolean;
}) {
  const [items, setItems] = useState<DevelopmentWorkspace[]>([]);
  const [loadError, setLoadError] = useState<LoadError | null>(null);
  const [timedOut, setTimedOut] = useState(false);
  const [loading, setLoading] = useState(true);
  const [paused, setPaused] = useState(false);
  const [pollCycle, setPollCycle] = useState(0);
  const [actionError, setActionError] = useState<string | null>(null);
  const [query, setQuery] = useCollectionQuery(`${organizationId}:workspaces`, "name", "asc");
  const navigate = useNavigate();
  const { openSettings } = useSettings();
  const moreButton = useRef<HTMLButtonElement>(null);
  const openingSettings = useRef(false);
  const active = useRef(true);
  const request = useRef<{ controller: AbortController; done: Promise<void> } | null>(null);
  const refresh = useCallback((observation?: DevelopmentWorkspace) => {
    if (!active.current) return Promise.resolve();
    if (observation && observation.id === workspaceId && observation.organizationId === organizationId) {
      setItems(items => !items[0] || items[0].revision < observation.revision ? [observation] : items);
      request.current?.controller.abort();
    } else if (request.current) return request.current.done;
    const controller = new AbortController();
    const { signal } = controller;
    const timeout = window.setTimeout(() => controller.abort("status timeout"), statusRequestTimeoutMs);
    setLoading(true);
    setTimedOut(false);
    setLoadError(null);
    const done = Promise.resolve().then(async () => {
      try {
        if (signal.aborted) return;
        const result = workspaceId ? [await getWorkspace(workspaceId, organizationId, signal)]
          : await listDevelopmentWorkspaces(organizationId, signal);
        if (active.current && request.current?.controller === controller && !signal.aborted) {
          setItems(result);
          setLoadError(null);
          setTimedOut(false);
        }
      } catch (reason) {
        if (active.current && request.current?.controller === controller && !signal.aborted) {
          if (workspaceId && reason instanceof ApiError && [401, 403, 404].includes(reason.status)) setItems([]);
          setLoadError(createLoadError(reason, Boolean(workspaceId)));
        }
      } finally {
        window.clearTimeout(timeout);
        if (active.current && request.current?.controller === controller) {
          if (signal.reason === "status timeout") {
            setTimedOut(true);
            setLoadError({
              kind: "timeout",
              summary: workspaceId ? "Workspace status is taking longer than expected." : "Loading workspaces is taking longer than expected.",
            });
          }
          request.current = null;
          setLoading(false);
        }
      }
    });
    request.current = { controller, done };
    return done;
  }, [organizationId, workspaceId]);
  useEffect(() => {
    active.current = true;
    void refresh();
    return () => {
      active.current = false;
      request.current?.controller.abort();
      request.current = null;
    };
  }, [refresh]);

  const item = items[0];
  const startingGenerations = workspaceId ? (item?.vms ?? [])
    .filter(vm => vm.startAfterStop || vmStartup(vm).starting)
    .map(vm => `${vm.id}:${vm.generation}`).sort().join(",") : "";
  useEffect(() => {
    setPaused(false);
    if (!startingGenerations) return;
    let active = true;
    let timer: number | undefined;
    const started = Date.now();
    const schedule = () => {
      if (!active) return;
      const elapsed = Date.now() - started;
      if (elapsed >= autoRefreshLimitMs) { setPaused(true); return; }
      timer = window.setTimeout(async () => {
        if (Date.now() - started < autoRefreshLimitMs) await refresh();
        schedule();
      }, Math.min(elapsed >= slowPollAfterMs ? slowPollMs : fastPollMs, autoRefreshLimitMs - elapsed));
    };
    schedule();
    return () => { active = false; window.clearTimeout(timer); };
  }, [startingGenerations, pollCycle, refresh]);
  const checkStatus = () => {
    if (paused) setPollCycle(cycle => cycle + 1);
    void refresh();
  };
  const refreshAfterMutation = async (observation?: DevelopmentWorkspace) => {
    setActionError(null);
    try { await refresh(observation); }
    catch (reason) { if (active.current) setActionError(`Operation accepted. Refresh failed: ${message(reason)}`); }
  };
  const filtered = items.filter(workspace => workspace.name.toLocaleLowerCase().includes(query.search.trim().toLocaleLowerCase())
    && (!query.filters.primary || primaryState(workspace).value === query.filters.primary)
    && (!query.filters.ephemeral || ephemeralSummary(workspace).state === query.filters.ephemeral))
    .sort((a, b) => compareRecords(query.sort === "activity" ? lastActivity(a)?.at ?? null : a.name,
      query.sort === "activity" ? lastActivity(b)?.at ?? null : b.name, query.direction, a.id, b.id));
  return <PageScaffold title={workspaceId ? item?.name ?? "Workspace" : "Workspaces"}
    breadcrumbs={workspaceId ? [{ label: "Workspaces", to: "/workspaces" }, { label: item?.name ?? "Workspace" }] : undefined}
    actions={workspaceId && item ? <WorkspaceEnvironmentActions key={item.id} item={item} organizationId={organizationId}
      refreshAfterMutation={refreshAfterMutation} canManage={canManage && !permanentDeletion(item)} canManageRole={canManage}
      onRefreshStatus={checkStatus} refreshing={loading} /> : undefined}>
    {!workspaceId && <>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="min-w-0 flex-1 basis-64"><CollectionToolbar label="workspaces" query={query}
          onChange={next => setQuery({ ...next, view: "table" })} onRefresh={() => refresh()} loading={loading}
          showNoMatchesStatus={false}
          count={filtered.length} filters={[
            { id: "primary", label: "Primary VM state", options: [
              { value: "ready", label: "Running" }, { value: "stopped", label: "Stopped" },
              { value: "starting", label: "Starting" }, { value: "stopping", label: "Stopping" },
              { value: "attention", label: "Needs attention" }, { value: "unavailable", label: "Unavailable" },
            ] },
            { id: "ephemeral", label: "Temporary VMs", options: [
              { value: "attention", label: "Needs attention" }, { value: "running", label: "Running" },
              { value: "transitioning", label: "Starting or stopping" }, { value: "stopped", label: "Stopped" },
              { value: "none", label: "None" }, { value: "unavailable", label: "Unavailable" },
            ] },
          ]} sorts={[{ value: "name", label: "Name" }, { value: "activity", label: "Last activity" }]} /></div>
        <CreateWorkspaceDialog organizationId={organizationId} canManage={canManage}
          onCreated={workspace => navigate(`/workspaces/${encodeURIComponent(workspace.id)}`)} />
        <DropdownMenu>
          <DropdownMenuTrigger asChild>
            <Button ref={moreButton} variant="outline" aria-label="More">
              <MoreHorizontal className="h-4 w-4" aria-hidden="true" />More
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end" onCloseAutoFocus={event => {
            if (openingSettings.current) { event.preventDefault(); openingSettings.current = false; }
          }}>
            <DropdownMenuItem onSelect={() => {
              openingSettings.current = true;
              openSettings("plans", moreButton.current ?? undefined);
            }}>Plans</DropdownMenuItem>
          </DropdownMenuContent>
        </DropdownMenu>
      </div>
      <p className="text-sm text-muted-foreground">{filtered.length} of {items.length} workspaces</p>
    </>}
    {loadError && <div role="alert" className="space-y-3">
      {items.length > 0 ? <div className="space-y-2 text-sm">
        <p className="font-medium">{workspaceId ? "Status refresh delayed." : "Refresh delayed."}</p>
        <p className="text-muted-foreground">{workspaceId
          ? "Showing the last reported status."
          : "Showing previously loaded workspaces."}</p>
        <Button variant="outline" size="sm" onClick={checkStatus} disabled={loading}>Retry</Button>
        <RequestDetails error={loadError} timeout={timedOut} />
      </div> : <EmptyState
        title={loadError.kind === "timeout" ? "Loading timed out"
          : loadError.kind === "missing" ? "Workspace not found"
            : workspaceId ? "Workspace unavailable" : "Workspaces unavailable"}
        action={<div className="flex flex-col items-center gap-3">
          {workspaceId && loadError.kind === "missing"
            ? <Link className="text-sm font-medium text-primary hover:underline" to="/workspaces">Back to workspaces</Link>
            : <Button variant="outline" onClick={checkStatus} disabled={loading}>Retry</Button>}
          <RequestDetails error={loadError} timeout={timedOut} />
        </div>}
      >
        {loadError.kind === "missing"
          ? "It may have been deleted or moved, or you may not have access."
          : loadError.summary}
      </EmptyState>}
    </div>}
    {actionError && <p role="alert" className="text-sm text-destructive">{actionError}</p>}
    {workspaceId && startingGenerations && paused && <p role="status" className="text-sm text-muted-foreground">
      Automatic status checks paused. Select Refresh status to check again.
    </p>}
    {loading && !items.length && !loadError && <p role="status" className="text-sm text-muted-foreground">
      {workspaceId ? "Loading workspace…" : "Loading workspaces…"}
    </p>}
    {loading && items.length > 0 && <p role="status" className="text-sm text-muted-foreground">
      {workspaceId ? "Refreshing status…" : "Refreshing workspaces…"}
    </p>}
    {!loading && !loadError && !items.length && !workspaceId && <EmptyState
      title="No workspaces yet"
      action={canManage
        ? <span className="text-sm">Use Create workspace above to start one.</span>
        : <span className="text-sm">Ask an organization administrator to create one.</span>}
    >
      This organization does not have a workspace.
    </EmptyState>}
    {!loading && !loadError && !items.length && workspaceId && <EmptyState
      title="Workspace not found"
      action={<Link className="text-sm font-medium text-primary hover:underline" to="/workspaces">Back to workspaces</Link>}
    >
      It may have been deleted or moved, or you may not have access.
    </EmptyState>}
    {workspaceId && item && <WorkspaceDetail item={item} organizationId={organizationId} refresh={refresh} canManage={canManage} />}
    {!workspaceId && items.length > 0 && <>
      {!filtered.length && <EmptyState
        title="No matching workspaces"
        action={<Button variant="outline" size="sm" onClick={() => setQuery({ ...query, search: "", filters: {} })}>
          Clear search and filters
        </Button>}
      >
        Adjust search or filter settings to find a workspace.
      </EmptyState>}
      {filtered.length > 0 && <div className="rounded-lg border">
        <Table aria-label="Workspaces">
          <TableHeader><TableRow><TableHead>Workspace</TableHead><TableHead>Primary VM</TableHead>
            <TableHead>Temporary VMs</TableHead><TableHead>Storage</TableHead><TableHead>Last activity</TableHead></TableRow></TableHeader>
          <TableBody>{filtered.map(workspace => {
            const primary = primaryVm(workspace);
            const phase = primaryState(workspace);
            const ephemeral = ephemeralSummary(workspace);
            const activity = lastActivity(workspace);
            const phaseStyle = phase.value === "ready" ? "bg-success-surface text-success"
              : phase.value === "attention" ? "bg-warning-surface text-warning"
                : ["starting", "stopping"].includes(phase.value) ? "bg-info-surface text-info"
                  : "bg-muted text-muted-foreground";
            return <TableRow key={workspace.id}>
              <TableCell data-label="Workspace"><div className="flex items-center gap-3">
                <Terminal aria-hidden="true" className="hidden h-9 w-9 rounded-md border p-2 text-muted-foreground sm:block" />
                <div className="min-w-0"><Link className="break-words font-medium text-primary hover:underline"
                  to={`/workspaces/${encodeURIComponent(workspace.id)}`}>{workspace.name}<ChevronRight aria-hidden="true" className="ml-1 inline h-4 w-4" /></Link>
                  <p className="text-xs text-muted-foreground">{primary?.profile ?? "Size unavailable"}</p></div>
              </div></TableCell>
              <TableCell data-label="Primary VM"><span className={`inline-flex rounded-md border px-2 py-1 text-xs font-medium ${phaseStyle}`}>{phase.label}</span></TableCell>
              <TableCell data-label="Temporary VMs"><span className={ephemeral.state === "attention" ? "text-warning" : ""}>{ephemeral.label}</span></TableCell>
              <TableCell data-label="Storage">{workspace.storageLayout === 3 ? "Local VM disk" : Number.isFinite(workspace.volumeSizeGb) ? `${workspace.volumeSizeGb} GB` : "Unavailable"}</TableCell>
              <TableCell data-label="Last activity">{activity === null ? "Unavailable" : <>
                {activity.source === "created" && "Created "}
                <time dateTime={new Date(activity.at).toISOString()}>{new Date(activity.at).toLocaleString()}</time></>}</TableCell>
            </TableRow>;
          })}</TableBody>
        </Table>
      </div>}
    </>}
  </PageScaffold>;
}
