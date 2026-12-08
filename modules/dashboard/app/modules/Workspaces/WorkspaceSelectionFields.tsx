import { useEffect, useId, useLayoutEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Disclosure } from "@/core/components/Disclosure";
import { getWorkspaceSelections, type WorkspaceSelectionOption, type WorkspaceSelections } from "@/api/workspacesApi";
import { formatPrice } from "./WorkspaceCostEstimate";
import { UnavailableWorkspacePlans } from "./UnavailableWorkspacePlans";

export type WorkspaceSelection = { imageId: string; profile: string; planId: string };

type Props = {
  organizationId: string;
  workspaceId?: string;
  value: WorkspaceSelection;
  onChange: (value: WorkspaceSelection) => void;
  disabled?: boolean;
  onReadyChange?: (ready: boolean) => void;
};
type Catalog = WorkspaceSelections & { scope: string };
function compatible(value: WorkspaceSelection, options: WorkspaceSelectionOption[]): WorkspaceSelection {
  const images = options.filter(option => option.imageId === value.imageId);
  if (!images.length) return { imageId: "", profile: "", planId: "" };
  const profiles = images.filter(option => option.profile === value.profile);
  if (!profiles.length) return { ...value, profile: "", planId: "" };
  return profiles.some(option => option.planId === value.planId) ? value : { ...value, planId: "" };
}

export function WorkspaceSelectionFields({ organizationId, workspaceId, value, onChange, disabled = false, onReadyChange }: Props) {
  const id = useId();
  const scope = JSON.stringify([organizationId, workspaceId]);
  const [catalog, setCatalog] = useState<Catalog | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [revision, setRevision] = useState(0);
  const callbacks = useRef({ onChange, onReadyChange });
  callbacks.current = { onChange, onReadyChange };

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setError(null);
    callbacks.current.onReadyChange?.(false);
    void getWorkspaceSelections(organizationId, workspaceId, controller.signal).then(result => {
      if (!controller.signal.aborted) setCatalog({ ...result, scope });
    }).catch(reason => {
      if (!controller.signal.aborted) {
        setCatalog(null);
        setError(reason instanceof Error ? reason.message : "Couldn't load options.");
      }
    }).finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => controller.abort();
  }, [organizationId, workspaceId, scope, revision]);

  const current = catalog?.scope === scope ? catalog : null;
  const pending = loading || !current && !error;
  const options = !pending && !error && current?.available ? current.options : [];
  const normalized = compatible(value, options);
  const ready = !pending && !error && !!current?.available && !!value.imageId && !!value.profile && !!value.planId &&
    normalized.imageId === value.imageId && normalized.profile === value.profile && normalized.planId === value.planId;

  useEffect(() => {
    callbacks.current.onReadyChange?.(ready);
  }, [ready]);
  useLayoutEffect(() => {
    if (!pending && !error && current && (
      normalized.imageId !== value.imageId || normalized.profile !== value.profile || normalized.planId !== value.planId
    )) callbacks.current.onChange(normalized);
  }, [pending, error, current, normalized.imageId, normalized.profile, normalized.planId, value.imageId, value.profile, value.planId]);

  const images = [...new Map(options.map(option => [option.imageId, option])).values()];
  const profiles = [...new Set(options.filter(option => option.imageId === value.imageId).map(option => option.profile))];
  const plans = [...new Map(options.filter(option => option.imageId === value.imageId && option.profile === value.profile)
    .map(option => [option.planId, option])).values()];
  const unavailable = !pending && !error && current && !current.available;
  const selected = options.find(option => option.imageId === value.imageId && option.profile === value.profile && option.planId === value.planId);
  const selectedRate = selected ? formatPrice(selected.computeHourlyRate, current?.currency) : null;
  return <div className="space-y-4">
    <div className="space-y-2">
      <Label htmlFor={`${id}-image`}>Image</Label>
      <Select required disabled={disabled || pending || !images.length} value={value.imageId} onValueChange={imageId =>
        onChange(compatible({ ...value, imageId }, options))}>
        <SelectTrigger id={`${id}-image`} className="h-10 w-full"><SelectValue placeholder="Select image" /></SelectTrigger>
        <SelectContent>
          {images.map(option => <SelectItem key={option.imageId} value={option.imageId}>{option.imageName}</SelectItem>)}
        </SelectContent>
      </Select>
    </div>
    <div className="grid gap-4 sm:grid-cols-[minmax(0,1fr)_minmax(0,1.6fr)]">
      <div className="space-y-2">
        <Label htmlFor={`${id}-profile`}>Size</Label>
        <Select required disabled={disabled || pending || !profiles.length} value={value.profile} onValueChange={profile =>
          onChange(compatible({ ...value, profile }, options))}>
          <SelectTrigger id={`${id}-profile`} className="h-10 w-full"><SelectValue placeholder="Select size" /></SelectTrigger>
          <SelectContent>
            {profiles.map(profile => <SelectItem key={profile} value={profile}>{profile}</SelectItem>)}
          </SelectContent>
        </Select>
      </div>
      <div className="space-y-2">
        <Label htmlFor={`${id}-plan`}>Plan</Label>
        <Select required disabled={disabled || pending || !plans.length} value={value.planId} onValueChange={planId =>
          onChange({ ...value, planId })}>
          <SelectTrigger id={`${id}-plan`} className="h-10 w-full"><SelectValue placeholder="Select plan" /></SelectTrigger>
          <SelectContent>
            {plans.map(option => <SelectItem key={option.planId} value={option.planId}>
              {option.planName} · {option.region}
            </SelectItem>)}
          </SelectContent>
        </Select>
      </div>
    </div>
    {pending && <p role="status" className="text-sm text-muted-foreground">Loading options…</p>}
    {error && <p role="alert" className="text-sm text-destructive">Couldn't load options. {error}</p>}
    {unavailable && <p role="status" className="text-sm text-muted-foreground">
      {current.unavailableReason || "Workspace provisioning is unavailable. Ask an administrator to check its settings."}
    </p>}
    {!pending && !error && current?.available && !options.length && <p role="status" className="text-sm text-muted-foreground">
      {current.missingConfiguration || "No matching options. Ask an administrator to approve an image and a matching plan, then reload."}
    </p>}
    {!pending && !error && current?.available && <UnavailableWorkspacePlans plans={current.unavailablePlans} />}
    {selected && <Disclosure label="Details">
      <dl className="grid gap-x-4 gap-y-1 text-sm sm:grid-cols-[auto_minmax(0,1fr)]">
        <dt className="text-muted-foreground">Image</dt><dd className="break-words">{selected.imageName}</dd>
        <dt className="text-muted-foreground">Catalog reference</dt><dd className="break-words">{selected.imageId} · {selected.planId}</dd>
        <dt className="text-muted-foreground">Provider</dt><dd className="break-words">{selected.providerAccountName}</dd>
        <dt className="text-muted-foreground">Server type</dt><dd>{selected.sku}</dd>
        <dt className="text-muted-foreground">Compute rate</dt><dd>{selectedRate ? `${selectedRate}/hour` : "Unavailable"}</dd>
        {selected.cpuCount != null && <><dt className="text-muted-foreground">CPU</dt><dd>{selected.cpuCount} vCPU</dd></>}
        {selected.memoryGiB != null && <><dt className="text-muted-foreground">Memory</dt><dd>{selected.memoryGiB} GB RAM</dd></>}
        {selected.diskGiB != null && <><dt className="text-muted-foreground">Disk</dt><dd>{selected.diskGiB} GB</dd></>}
        {!!selected.agents?.length && <><dt className="text-muted-foreground">Agents</dt>
          <dd className="break-words">{selected.agents.map(agent => `${agent.name} ${agent.version}`).join(", ")}</dd></>}
      </dl>
    </Disclosure>}
    <Button type="button" size="sm" variant="outline" disabled={disabled || pending} onClick={() => {
      setLoading(true);
      callbacks.current.onReadyChange?.(false);
      setRevision(previous => previous + 1);
    }}>{error ? "Retry" : "Reload options"}</Button>
  </div>;
}
