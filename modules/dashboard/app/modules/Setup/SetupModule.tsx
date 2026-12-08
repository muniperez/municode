import { useEffect, useRef, useState, type FormEvent } from "react";
import { useLocation, useNavigate } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { startAccountFlow, submitAccountFlow } from "../../api/accountApi";
import { completeSetup, getSetupStatus, setupErrorMessage, type SetupStatus } from "../../api/setupApi";
import { useAuth } from "../../core/auth/AuthProvider";
import { RecoveryCodeNotice } from "../Auth/RecoveryCodeNotice";
import { ApiError } from "../../models/controlPlane";

type Draft = { email: string; displayName: string; organizationName: string };

function workspaceNameFromEmail(email: string) {
  return email.split("@")[0].trim().slice(0, 200);
}

function linkedSetupToken(hash: string) {
  const value = new URLSearchParams(hash.replace(/^#/, "")).get("token")?.trim();
  return value && value.length <= 1024 ? value : null;
}

async function signInAfterSetup(email: string, password: string) {
  try {
    const started = await startAccountFlow("login", "/getting-started");
    if (started.session) return true;
    const flow = started.flow!;
    const csrf = flow.ui.nodes.find((node) => node.name === "csrf_token")?.value ?? "";
    const result = await submitAccountFlow(flow, { csrf_token: csrf, identifier: email, password, method: "password" });
    return result.session !== null;
  } catch {
    return false;
  }
}

function diagnosticMessage(error: unknown, secrets: readonly string[] = []) {
  let message = error instanceof Error ? error.message : "No additional details are available.";
  for (const secret of secrets) {
    if (secret) message = message.replaceAll(secret, "[redacted]");
  }
  return message;
}

export function SetupModule() {
  const [status, setStatus] = useState<SetupStatus | null>(null);
  const [phase, setPhase] = useState<"initializing" | "loaded" | "unavailable">("initializing");
  const [draft, setDraft] = useState<Draft>({ email: "", displayName: "", organizationName: "" });
  const workspaceNameEdited = useRef(false);
  const [setupToken, setSetupToken] = useState("");
  const [password, setPassword] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [diagnostic, setDiagnostic] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [issued, setIssued] = useState<{ code: string; signedIn: boolean } | null>(null);
  const submitting = useRef(false);
  const linkedToken = useRef<string | null>(null);
  const { refreshSession } = useAuth();
  const navigate = useNavigate();
  const location = useLocation();

  async function load(signal?: AbortSignal) {
    setPhase("initializing");
    setError(null);
    setDiagnostic(null);
    setSetupToken("");
    setPassword("");
    try {
      const next = await getSetupStatus(signal);
      if (signal?.aborted) return;
      setStatus(next);
      setPhase("loaded");
      if (linkedToken.current && (next.state === "required" || next.state === "in_progress")) setSetupToken(linkedToken.current);
      linkedToken.current = null;
    } catch (failure) {
      if (!signal?.aborted) {
        setDiagnostic(diagnosticMessage(failure));
        setPhase("unavailable");
      }
    }
  }

  useEffect(() => {
    if (location.hash) {
      const token = linkedSetupToken(location.hash);
      if (token) linkedToken.current = token;
      navigate({ pathname: location.pathname, search: location.search }, { replace: true, state: location.state });
    }
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, []);

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (submitting.current) return;
    submitting.current = true;
    setBusy(true);
    setError(null);
    setDiagnostic(null);
    const request = { ...draft, organizationSlug: "", setupToken, password };
    setSetupToken("");
    setPassword("");
    try {
      const result = await completeSetup(request);
      const signedIn = await signInAfterSetup(request.email, request.password);
      // Keep the code on screen until the operator confirms it is saved; refreshing the session would navigate away.
      if (result.recoveryCode) {
        setIssued({ code: result.recoveryCode, signedIn });
        return;
      }
      await finishSetup(signedIn);
    } catch (failure) {
      if (failure instanceof ApiError && failure.code === "setup_already_completed") {
        setStatus({ state: "ready" });
      } else {
        setError(setupErrorMessage(failure));
        setDiagnostic(diagnosticMessage(failure, [request.setupToken, request.password]));
        if (!(failure instanceof ApiError) || failure.status === 503) {
          setPhase("unavailable");
        }
      }
    } finally {
      submitting.current = false;
      setBusy(false);
    }
  }

  async function finishSetup(signedIn: boolean) {
    setIssued(null);
    if (signedIn) {
      await refreshSession();
      navigate("/getting-started", { replace: true });
      return;
    }
    setStatus({ state: "ready" });
  }

  function updateDraft(key: keyof Draft, value: string) {
    if (key === "organizationName") workspaceNameEdited.current = value !== "";
    setDraft((current) => {
      const next = { ...current, [key]: value };
      if (key === "email" && !workspaceNameEdited.current) next.organizationName = workspaceNameFromEmail(value);
      return next;
    });
  }

  async function signIn() {
    await refreshSession();
    navigate("/sign-in", { state: { from: "/getting-started" } });
  }

  const tokenExpired = status?.expiresAt != null && Date.parse(status.expiresAt) <= Date.now();

  return (
    <main className="mx-auto flex min-h-screen max-w-lg flex-col justify-center gap-4 px-6 py-10">
      <h1 className="text-2xl font-semibold">First operator setup</h1>
      {issued ? (
        <RecoveryCodeNotice code={issued.code} continueLabel={issued.signedIn ? "Continue" : "Continue to sign in"}
          onContinue={() => void finishSetup(issued.signedIn)} />
      ) : null}
      {phase === "initializing" ? <p role="status">Checking setup status…</p> : null}
      {phase === "unavailable" ? <>
        <p role="status">Setup status is unavailable.</p>
        <Button onClick={() => void load()}>Retry status</Button>
      </> : null}
      {error ? <p role="alert">{error}</p> : null}
      {diagnostic && (error || phase === "unavailable") ? (
        <details className="text-sm">
          <summary className="cursor-pointer">Technical details</summary>
          <p className="mt-2 break-words">{diagnostic}</p>
        </details>
      ) : null}
      {phase === "loaded" && status?.state === "blocked" ? <>
        <p role="status">Setup is blocked. Contact the host administrator.</p>
        <Button onClick={() => void load()}>Check status</Button>
        <details className="text-sm">
          <summary className="cursor-pointer">Setup details</summary>
          <p className="mt-2">The host administrator must reconcile existing installation state. Do not delete installation data or create a replacement operator.</p>
        </details>
      </> : null}
      {!issued && phase === "loaded" && status?.state === "ready" ? <>
        <p role="status">Setup is complete.</p>
        <Button onClick={() => void signIn()}>Continue to sign in</Button>
      </> : null}
      {!issued && phase === "loaded" && (status?.state === "required" || status?.state === "in_progress") ? <>
        <p role="status">
          {status.state === "in_progress" ? "Setup is in progress." : "First operator setup is required."}
          {tokenExpired ? " The setup token has expired. Ask the host administrator for a replacement." : ""}
        </p>
        <form className="space-y-4" onSubmit={(event) => void submit(event)} autoComplete="off">
          <div>
            <Label htmlFor="setup-token">Setup token</Label>
            <Input id="setup-token" type="password" autoComplete="off" maxLength={1024} required
              disabled={busy} value={setupToken} onChange={(event) => setSetupToken(event.target.value)} />
          </div>
          <div>
            <Label htmlFor="setup-displayName">Your name (optional)</Label>
            <Input id="setup-displayName" type="text" autoComplete="name" maxLength={200} disabled={busy}
              value={draft.displayName} onChange={(event) => updateDraft("displayName", event.target.value)} />
          </div>
          <div className="grid gap-4 sm:grid-cols-2">
            <div>
              <Label htmlFor="setup-email">Email</Label>
              <Input id="setup-email" type="email" autoComplete="email" maxLength={254} required disabled={busy}
                value={draft.email} onChange={(event) => updateDraft("email", event.target.value)} />
            </div>
            <div>
              <Label htmlFor="setup-password">Password</Label>
              <Input id="setup-password" type="password" autoComplete="new-password" minLength={8} maxLength={1024} required
                disabled={busy} value={password} onChange={(event) => setPassword(event.target.value)} />
            </div>
          </div>
          <div>
            <Label htmlFor="setup-organizationName">Workspace name</Label>
            <Input id="setup-organizationName" type="text" maxLength={200} required disabled={busy}
              value={draft.organizationName} onChange={(event) => updateDraft("organizationName", event.target.value)} />
            <p className="mt-1 text-sm text-muted-foreground">Defaults to the start of your email. You can change it.</p>
          </div>
          <Button type="submit" disabled={busy}>{busy ? "Submitting…" : status.state === "in_progress" ? "Retry setup" : "Complete setup"}</Button>
        </form>
        <details className="text-sm">
          <summary className="cursor-pointer">Setup details</summary>
          <div className="mt-2 space-y-2">
            <p>Use the one-time token from protected host output or the HTTPS setup link. A link token is kept in the URL fragment and removed from the address bar when read.</p>
            <p>Tokens and passwords are cleared after submission or status checks and are never saved in browser storage. Draft fields stay only while this page is open.</p>
            <p>If setup is in progress, retry only the original operator details. Checking status never resubmits setup. Token preparation or rotation requires the host administrator; setup is not public registration.</p>
            {!status.expiresAt ? <p>The host administrator may need to prepare a setup token before this form can be completed.</p> : null}
            <Button type="button" variant="outline" disabled={busy} onClick={() => void load()}>Check status</Button>
          </div>
        </details>
      </> : null}
    </main>
  );
}
