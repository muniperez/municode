import { useEffect, useId, useRef, useState, type FormEvent } from "react";
import { ChevronDown, ChevronRight, Plus } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Dialog, DialogClose, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, DialogTrigger } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { createDevelopmentWorkspace, getWorkspaceSelections, type WorkspaceSelectionOption, type WorkspaceSelections } from "@/api/workspacesApi";
import { ApiError, type DevelopmentWorkspace } from "@/models/controlPlane";
import { Disclosure } from "@/core/components/Disclosure";
import { formatPrice, WorkspaceCostEstimate } from "./WorkspaceCostEstimate";
import { UnavailableWorkspacePlans } from "./UnavailableWorkspacePlans";

type Props = { organizationId: string; onCreated: (workspace: DevelopmentWorkspace) => void; canManage: boolean };
type Catalog = { state: "loading" } | { state: "error"; message: string } | { state: "ready"; value: WorkspaceSelections };

const defaultStorageGb = "20";
const staleCodes = ["workspace_image_invalid", "workspace_profile_invalid", "workspace_plan_invalid", "workspace_placement_invalid"];
const optionKey = (option: WorkspaceSelectionOption) => JSON.stringify([option.imageId, option.profile, option.planId]);

function persistedCreateKey(storageKey: string) {
  try {
    const existing = sessionStorage.getItem(storageKey);
    if (existing) return existing;
    const key = crypto.randomUUID();
    sessionStorage.setItem(storageKey, key);
    return key;
  } catch {
    throw new Error("Couldn't save a safe retry for this request. Enable browser session storage and try again. No create request was sent.");
  }
}

function specsLabel(option: WorkspaceSelectionOption) {
  return [
    option.cpuCount ? `${option.cpuCount} vCPU` : null,
    option.memoryGiB ? `${option.memoryGiB} GB RAM` : null,
    option.diskGiB ? `${option.diskGiB} GB disk` : null
  ].filter(Boolean).join(" · ");
}

function optionLabel(option: WorkspaceSelectionOption) {
  return [option.profile, option.planName, option.region].join(" · ");
}

export function CreateWorkspaceDialog({ organizationId, onCreated, canManage }: Props) {
  if (!canManage) return null;
  return <AuthorizedCreateWorkspaceDialog key={organizationId} organizationId={organizationId} onCreated={onCreated} />;
}

function AuthorizedCreateWorkspaceDialog({ organizationId, onCreated }: Omit<Props, "canManage">) {
  const id = useId();
  const [open, setOpen] = useState(false);
  const [name, setName] = useState("");
  const [choice, setChoice] = useState("");
  const [volumeSize, setVolumeSize] = useState(defaultStorageGb);
  const [externalStorage, setExternalStorage] = useState(false);
  const [customizing, setCustomizing] = useState(false);
  const [catalog, setCatalog] = useState<Catalog>({ state: "loading" });
  const [revision, setRevision] = useState(0);
  const [notice, setNotice] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const submission = useRef(false);
  const mounted = useRef(true);
  const chosen = useRef("");
  chosen.current = choice;
  useEffect(() => { mounted.current = true; return () => { mounted.current = false; }; }, []);

  useEffect(() => {
    if (!open) return;
    const controller = new AbortController();
    setCatalog({ state: "loading" });
    void getWorkspaceSelections(organizationId, undefined, controller.signal).then(value => {
      if (controller.signal.aborted) return;
      const options = value.available ? value.options : [];
      const current = chosen.current;
      const defaults = options.filter(option => option.isDefault);
      const preferred = defaults.length === 1 ? defaults[0] : options.length === 1 ? options[0] : undefined;
      if (current && options.some(option => optionKey(option) === current)) {
        setNotice(null);
      } else if (current) {
        setChoice("");
        setCustomizing(true);
        setNotice(options.length ? "The size and location you picked is no longer available. Choose another option." : null);
      } else {
        setChoice(preferred ? optionKey(preferred) : "");
      }
      setCatalog({ state: "ready", value });
    }).catch(reason => {
      if (!controller.signal.aborted) setCatalog({ state: "error", message: reason instanceof Error ? reason.message : "" });
    });
    return () => controller.abort();
  }, [open, organizationId, revision]);

  const validName = !!name.trim() && name.length <= 128 && !/[\u0000-\u001f\u007f-\u009f]/.test(name);
  const volumeSizeGb = Number(volumeSize);
  const validVolume = !externalStorage || (!!volumeSize.trim() && Number.isInteger(volumeSizeGb) && volumeSizeGb >= 10 && volumeSizeGb <= 10000);
  const ready = catalog.state === "ready" ? catalog.value : null;
  const options = ready?.available ? ready.options : [];
  const selected = options.find(option => optionKey(option) === choice);
  const currency = ready?.currency;
  const externalStorageAvailable = typeof ready?.volumeMonthlyRatePerGb === "number"
    && Number.isFinite(ready.volumeMonthlyRatePerGb) && ready.volumeMonthlyRatePerGb > 0;
  const choiceRequired = !!ready?.available && options.length > 0 && !selected;
  const canSubmit = !busy && validName && validVolume && !!selected && (!externalStorage || externalStorageAvailable);
  const storageMonthly = !externalStorage ? 0 : validVolume && externalStorageAvailable
    ? ready!.volumeMonthlyRatePerGb! * volumeSizeGb : null;
  const storagePrice = formatPrice(storageMonthly, currency);

  const reset = () => {
    setName(""); setChoice(""); setVolumeSize(defaultStorageGb); setExternalStorage(false);
    setCustomizing(false); setNotice(null); setError(null);
    setCatalog({ state: "loading" });
  };
  const changeOpen = (next: boolean) => {
    if (submission.current) return;
    setOpen(next);
    if (!next) reset();
  };
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (submission.current) return;
    if (externalStorage && !externalStorageAvailable) {
      setError("External storage pricing is unavailable. Turn off external storage or ask your operator to configure volume pricing.");
      return;
    }
    if (!validName || !validVolume || !selected) {
      setError("Enter a name of 1–128 characters, choose an available option, and use 10–10,000 GB of storage.");
      return;
    }
    const request = { organizationId, name: name.trim(), imageId: selected.imageId, profile: selected.profile, planId: selected.planId,
      volumeSizeGb: externalStorage ? volumeSizeGb : 0, startPrimaryVm: true, ...(externalStorage ? { externalStorage: true } : {}) };
    const storageKey = `municode:workspace-create:${JSON.stringify(request)}`;
    submission.current = true;
    setBusy(true);
    setError(null);
    let workspace: DevelopmentWorkspace;
    try {
      workspace = await createDevelopmentWorkspace({ ...request, idempotencyKey: persistedCreateKey(storageKey) });
    } catch (reason) {
      if (mounted.current) {
        setError(reason instanceof Error && reason.message ? reason.message
          : "Couldn't create the workspace. Your entries are kept; try again.");
        if (reason instanceof ApiError && staleCodes.includes(reason.code)) setRevision(value => value + 1);
      }
      return;
    } finally {
      submission.current = false;
      if (mounted.current) setBusy(false);
    }
    if (!mounted.current) return;
    try { sessionStorage.removeItem(storageKey); }
    catch { /* Keeping a successful key is safer than losing an uncertain create. */ }
    setOpen(false);
    reset();
    onCreated(workspace);
  }

  const choiceField = <div className="space-y-2">
    <Label htmlFor={`${id}-option`}>Size and location</Label>
    <Select required disabled={busy} value={choice} onValueChange={value => { setChoice(value); setNotice(null); }}>
      <SelectTrigger id={`${id}-option`} className="h-10 w-full" aria-describedby={choiceRequired ? `${id}-option-help` : undefined}>
        <SelectValue placeholder="Choose an option" />
      </SelectTrigger>
      <SelectContent>
        {options.map(option => <SelectItem key={optionKey(option)} value={optionKey(option)}>{optionLabel(option)}</SelectItem>)}
      </SelectContent>
    </Select>
    {choiceRequired && <p id={`${id}-option-help`} className="text-xs text-muted-foreground">
      {notice ?? "There's no default for your organization. Choose the size and location to use; prices differ."}
    </p>}
  </div>;

  return <Dialog open={open} onOpenChange={changeOpen}>
    <DialogTrigger asChild><Button><Plus className="mr-2 h-4 w-4" aria-hidden="true" />Create workspace</Button></DialogTrigger>
    <DialogContent className="flex h-[34rem] flex-col gap-0 overflow-hidden p-0 sm:max-w-lg">
      <DialogHeader className="shrink-0 px-6 pb-4 pt-6 text-left">
        <DialogTitle>Create workspace</DialogTitle>
        <DialogDescription>Its primary VM starts automatically after you create it.</DialogDescription>
      </DialogHeader>
      <form className="flex min-h-0 flex-1 flex-col" aria-label="Create workspace" onSubmit={event => void submit(event)}>
        <div className="min-h-0 flex-1 space-y-4 overflow-y-auto overscroll-contain px-6 pb-6">
          {error && <p role="alert" className="break-words text-sm text-destructive">{error}</p>}
          <div className="space-y-2">
            <Label htmlFor={`${id}-name`}>Name</Label>
            <Input id={`${id}-name`} required maxLength={128} value={name} disabled={busy} autoComplete="off"
              placeholder="api-sandbox" aria-invalid={!!name && !validName}
              onChange={event => setName(event.target.value)} />
          </div>
          {catalog.state === "loading" && <p role="status" className="text-sm text-muted-foreground">Loading options…</p>}
          {catalog.state === "error" && <div role="alert" className="space-y-2 text-sm text-destructive">
            <p>Couldn't load the available options, so you can't create a workspace yet. {catalog.message}</p>
            <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => setRevision(value => value + 1)}>Retry</Button>
          </div>}
          {ready && !ready.available && <p role="status" className="text-sm text-muted-foreground">
            You can't create workspaces right now. {ready.unavailableReason || "Ask an administrator to check workspace provisioning settings."}
          </p>}
          {ready?.available && <UnavailableWorkspacePlans plans={ready.unavailablePlans} />}
          {ready?.available && !options.length && <div role="status" className="space-y-2 text-sm text-muted-foreground">
            <p>{ready.missingConfiguration
              || "No approved setup is available for new workspaces. Ask an administrator to approve a T3 Connect image and a matching plan."}</p>
            <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => setRevision(value => value + 1)}>Retry</Button>
          </div>}
          {choiceRequired && !customizing && choiceField}
          {selected && <>
            <section aria-label="Summary" className="space-y-2 rounded-md border bg-muted/20 p-4 text-sm">
              <p className="break-words font-medium">{selected.profile} · {selected.planName} · {selected.region}</p>
              {specsLabel(selected) && <p className="font-medium">{specsLabel(selected)}</p>}
              <p>{!externalStorage ? "Local VM disk included in the compute price." : `External storage · ${validVolume ? `${volumeSizeGb} GB` : "size required"} · ${storagePrice ?? "price unavailable"}/month.`}</p>
              <p className="text-muted-foreground">{!externalStorage
                ? "Compute stays billed while stopped; provider deletion or replacement loses local data."
                : "Stopping releases compute billing; external storage stays billed and is not a backup."}</p>
              <Disclosure label="Setup details" contentClassName="px-0">
                <dl className="grid gap-x-4 gap-y-1 sm:grid-cols-[auto_minmax(0,1fr)]">
                  <dt className="text-muted-foreground">Size</dt><dd className="break-words">{selected.profile}</dd>
                  <dt className="text-muted-foreground">Image</dt><dd className="break-words">{selected.imageName}</dd>
                  <dt className="text-muted-foreground">Catalog reference</dt><dd className="break-words">{selected.imageId} · {selected.planId}</dd>
                  <dt className="text-muted-foreground">Provider</dt><dd className="break-words">{selected.providerAccountName}</dd>
                  <dt className="text-muted-foreground">Server type</dt><dd>{selected.sku}</dd>
                  {selected.agents?.length ? <><dt className="text-muted-foreground">Agents</dt>
                    <dd className="break-words">{selected.agents.map(agent => `${agent.name} ${agent.version}`).join(", ")}</dd></> : null}
                  <dt className="text-muted-foreground">Storage layout</dt><dd>{externalStorage
                    ? "Retained provider volume"
                    : "Local-only primary VM disk"}</dd>
                  {externalStorage && <><dt className="text-muted-foreground">Storage size</dt>
                    <dd>{validVolume ? `${volumeSizeGb} GB` : "Enter 10–10,000 GB"}</dd></>}
                </dl>
              </Disclosure>
            </section>
            <WorkspaceCostEstimate computeHourlyRate={selected.computeHourlyRate} monthlyStorage={storageMonthly} currency={currency}
              localOnly={!externalStorage} className="space-y-2 rounded-md border p-4 text-sm" />
          </>}
          {ready?.available && options.length > 0 && <div className="space-y-4">
            <Button type="button" variant="ghost" size="sm" className="-ml-2" aria-expanded={customizing}
              aria-controls={`${id}-customize`} onClick={() => setCustomizing(value => !value)}>
              {customizing ? <ChevronDown aria-hidden="true" className="mr-1 h-4 w-4" /> : <ChevronRight aria-hidden="true" className="mr-1 h-4 w-4" />}
              Customize
            </Button>
            {customizing && <div id={`${id}-customize`} className="space-y-4">
              {choiceField}
              <div className="space-y-2">
                <label className="flex items-center gap-2" htmlFor={`${id}-external`}>
                  <input id={`${id}-external`} type="checkbox" checked={externalStorage} disabled={busy || (!externalStorageAvailable && !externalStorage)}
                    onChange={event => setExternalStorage(event.target.checked)} />
                  Use external storage
                </label>
                <p className="text-xs text-muted-foreground">Optional retained volume with a separate monthly charge.</p>
                {!externalStorageAvailable && <p role="status" className="text-xs text-muted-foreground">
                  External storage is unavailable because volume pricing is missing or zero. Local-only creation remains available; ask your operator to configure volume pricing.
                </p>}
              </div>
              {externalStorage && <div className="space-y-2">
                <Label htmlFor={`${id}-volume`}>Storage (GB)</Label>
                <Input id={`${id}-volume`} type="number" required min={10} max={10000} step={1} value={volumeSize}
                  disabled={busy} aria-describedby={`${id}-storage-help`} aria-invalid={!validVolume}
                  onChange={event => setVolumeSize(event.target.value)} />
                <p id={`${id}-storage-help`} className="text-xs text-muted-foreground">10–10,000 GB. Files here are kept when the VM stops.</p>
              </div>}
            </div>}
          </div>}
        </div>
        <DialogFooter className="shrink-0 gap-2 border-t px-6 py-4 sm:gap-0">
          <DialogClose asChild><Button type="button" variant="outline" disabled={busy}>Cancel</Button></DialogClose>
          <Button type="submit" disabled={!canSubmit}>{busy ? "Creating…" : "Create workspace"}</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>;
}
