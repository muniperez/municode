import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { getRecoveryCodeStatus, recoveryErrorMessage, regenerateRecoveryCode, type RecoveryCodeStatus } from "../../api/recoveryApi";
import { ApiError } from "../../models/controlPlane";
import { AccountFlowForm } from "./AccountFlowForm";
import { RecoveryCodeNotice } from "./RecoveryCodeNotice";

const formatter = new Intl.DateTimeFormat(undefined, { dateStyle: "medium" });

export function RecoveryCodeCard() {
  const [status, setStatus] = useState<RecoveryCodeStatus | null>(null);
  const [code, setCode] = useState<string | null>(null);
  const [confirmIdentity, setConfirmIdentity] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function load(signal?: AbortSignal) {
    try {
      const next = await getRecoveryCodeStatus(signal);
      if (!signal?.aborted) setStatus(next);
    } catch {
      if (!signal?.aborted) setError("Recovery code status is unavailable.");
    }
  }

  useEffect(() => {
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, []);

  async function generate() {
    setBusy(true);
    setError(null);
    try {
      setCode(await regenerateRecoveryCode());
    } catch (failure) {
      if (failure instanceof ApiError && failure.code === "reauthentication_required") setConfirmIdentity(true);
      else setError(recoveryErrorMessage(failure));
    } finally {
      setBusy(false);
    }
  }

  function done() {
    setCode(null);
    void load();
  }

  return (
    <Card className="w-full max-w-md">
      <CardHeader>
        <CardTitle>Recovery code</CardTitle>
        <CardDescription>
          {status?.configured
            ? `Set up${status.createdAt ? ` on ${formatter.format(new Date(status.createdAt))}` : ""}. Use it to reset your password if you forget it.`
            : "No recovery code yet. Generate one so you can reset your password if you forget it."}
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        {error ? <p role="alert" className="text-sm text-destructive">{error}</p> : null}
        {code ? <RecoveryCodeNotice code={code} continueLabel="Done" onContinue={done} /> : null}
        {confirmIdentity ? (
          <AccountFlowForm kind="login" returnTo="/settings/account" reauthenticate
            onComplete={() => { setConfirmIdentity(false); void generate(); }} />
        ) : null}
        {!code && !confirmIdentity && status ? (
          <>
            <Button type="button" variant="outline" disabled={busy} onClick={() => void generate()}>
              {status.configured ? "Generate new code" : "Generate recovery code"}
            </Button>
            {status.configured ? <p className="text-sm text-muted-foreground">Generating a new code replaces the old one.</p> : null}
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}
