import { useId, useState, type FormEvent } from "react";
import { updateWorkspaceIdleTimeout } from "@/api/workspacesApi";
import { AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle, AlertDialogTrigger } from "@/components/ui/alert-dialog";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Disclosure } from "@/core/components/Disclosure";
import type { DevelopmentWorkspace } from "@/models/controlPlane";

const minMinutes = 1;
const maxMinutes = 10_080;

function duration(minutes: number) {
  const hours = Math.floor(minutes / 60);
  const remainder = minutes % 60;
  const hourLabel = `${hours} ${hours === 1 ? "hour" : "hours"}`;
  const minuteLabel = `${remainder} ${remainder === 1 ? "minute" : "minutes"}`;
  return hours === 0 ? minuteLabel : remainder === 0 ? hourLabel : `${hourLabel} ${minuteLabel}`;
}

function keepRunningCost(item: DevelopmentWorkspace) {
  const primary = item.vms?.find(vm => vm.kind === "primary");
  if (!primary) return "";
  return ` The primary machine at its current size is estimated at ${(primary.computeHourlyRate * 720).toFixed(2)} ${item.currency}/month.`;
}

export function WorkspaceIdleTimeoutSettings({ item, organizationId, canManage, refresh }: {
  item: DevelopmentWorkspace;
  organizationId: string;
  canManage: boolean;
  refresh: () => Promise<void>;
}) {
  const inputId = useId();
  const [draft, setDraft] = useState<string | null>(null);
  const [saved, setSaved] = useState<DevelopmentWorkspace | null>(null);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [confirmed, setConfirmed] = useState<string | null>(null);
  const current = saved && saved.revision > item.revision ? saved : item;
  const effective = current.effectiveIdleTimeoutMinutes;
  const explicit = current.idleTimeoutMinutes;
  const value = draft ?? (explicit?.toString() ?? "");
  const keepRunning = current.keepRunning === true;
  const canEdit = canManage && item.organizationId === organizationId && (effective != null || keepRunning);

  const save = async (minutes: number | null, keep = false) => {
    if (!canEdit || saving) return;
    setSaving(true);
    setConfirmed(null);
    setError(null);
    try {
      setSaved(await updateWorkspaceIdleTimeout(item.id, organizationId, minutes, keep));
      setDraft(null);
      setConfirmed(keep ? "Keep running is on." : "Idle timeout saved.");
      await refresh();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "Unable to update idle stop setting.");
    } finally {
      setSaving(false);
    }
  };

  const submit = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const minutes = Number(value);
    if (!/^\d+$/.test(value) || minutes < minMinutes || minutes > maxMinutes) {
      setError(`Enter a whole number from ${minMinutes} to ${maxMinutes.toLocaleString()} minutes.`);
      setConfirmed(null);
      return;
    }
    void save(minutes);
  };

  return <Card>
    <CardHeader><CardTitle>Idle timeout</CardTitle></CardHeader>
    <CardContent className="space-y-4 text-sm">
      {keepRunning
        ? <p>Automatic idle stop: <strong>Off (Keep running)</strong>. Compute is billed while machines run until you stop them.{keepRunningCost(current)}</p>
        : <p>Idle stop after: <strong>{effective == null ? "Unavailable" : duration(effective)}</strong>
          {effective != null && <> ({explicit == null ? "server default" : "workspace setting"})</>}. {current.storageLayout === 3
            ? "The primary keeps its VPS and disk, so compute remains billed; provider deletion or replacement loses local data."
            : "Compute stops billing after shutdown; retained storage stays billed and is not a backup."}</p>}
      <Disclosure label="Timeout details">
        <p>Each primary and ephemeral VM uses this timeout independently. It is the idle period before shutdown starts, not a maximum VM lifetime; the shutdown countdown and gateway drain are separate.</p>
      </Disclosure>
      {canEdit && <form onSubmit={submit} className="space-y-3">
        <Label htmlFor={inputId}>Idle timeout (minutes)</Label>
        <Input id={inputId} inputMode="numeric" value={value} placeholder={effective?.toString() ?? ""}
          aria-describedby={`${inputId}-range`} className="max-w-40" disabled={saving}
          onChange={event => { setDraft(event.target.value); setError(null); setConfirmed(null); }} />
        <p id={`${inputId}-range`} className="text-muted-foreground">Enter 1 to 10,080 whole minutes (up to 7 days).</p>
        <div className="flex flex-wrap gap-2">
          <Button type="submit" disabled={saving}>{saving ? "Saving..." : "Save idle timeout"}</Button>
          {(explicit != null || keepRunning) && <Button type="button" variant="outline" disabled={saving}
            onClick={() => void save(null)}>Use server default</Button>}
        </div>
      </form>}
      {canEdit && (keepRunning
        ? <div className="space-y-2">
          <p className="text-muted-foreground">Saving an idle timeout or turning off Keep running lets idle machines stop
            automatically again.</p>
          <Button type="button" variant="outline" disabled={saving}
            onClick={() => void save(explicit ?? null)}>Turn off Keep running</Button>
        </div>
        : <div className="space-y-2">
          <p className="text-muted-foreground">Keep running turns automatic idle stop off so agents and T3 stay available
            when no client is connected. You can still stop machines yourself at any time.</p>
          <AlertDialog>
            <AlertDialogTrigger asChild>
              <Button type="button" variant="outline" disabled={saving}>Keep running</Button>
            </AlertDialogTrigger>
            <AlertDialogContent>
              <AlertDialogHeader>
                <AlertDialogTitle>Keep this workspace running?</AlertDialogTitle>
                <AlertDialogDescription>
                  Automatic idle stop will be disabled. Compute is billed for every running machine until you stop it.
                  {keepRunningCost(current)}
                </AlertDialogDescription>
              </AlertDialogHeader>
              <AlertDialogFooter>
                <AlertDialogCancel>Cancel</AlertDialogCancel>
                <AlertDialogAction onClick={() => void save(explicit ?? null, true)}>Keep running</AlertDialogAction>
              </AlertDialogFooter>
            </AlertDialogContent>
          </AlertDialog>
        </div>)}
      {error && <p role="alert" className="text-destructive">{error}</p>}
      {confirmed && <p role="status">{confirmed}</p>}
    </CardContent>
  </Card>;
}
