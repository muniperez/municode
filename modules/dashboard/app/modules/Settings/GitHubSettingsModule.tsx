import { useEffect, useRef, useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { apiRequest } from "@/api/apiClient";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { useAuth } from "@/core/auth/AuthProvider";
import { Disclosure } from "@/core/components/Disclosure";
import { PageScaffold } from "@/core/components/PageScaffold";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";

type Connection = {
  organizationId: string; status: string; connectionId?: string; ownerLogin?: string; ownerType?: string;
  appSlug?: string; installationId?: number; failureCode?: string; lastVerifiedAt?: string;
};
type Repository = { id: number; fullName: string; private: boolean };
type Manifest = { connectionId: string; postUrl: string; manifest: unknown };

function message(error: unknown) {
  return error instanceof Error ? error.message : "GitHub connection could not be updated.";
}

function githubDestination(value: string) {
  const url = new URL(value);
  if (url.origin !== "https://github.com" || url.username || url.password)
    throw new Error("Untrusted GitHub destination.");
  return url.href;
}

export function GitHubSettingsModule({
  notice,
  requestedOrganizationId,
  embedded = false,
  onboarding = false,
  onSkip,
  onContinue,
}: {
  notice?: ReactNode;
  requestedOrganizationId?: string;
  embedded?: boolean;
  onboarding?: boolean;
  onSkip?: () => void;
  onContinue?: () => void;
} = {}) {
  const { selectedOrganization, selectOrganization } = useAuth();
  const [storedConnection, setConnection] = useState<Connection | null>(null);
  const [repositories, setRepositories] = useState<Repository[] | null>(null);
  const [owner, setOwner] = useState("");
  const [ownerType, setOwnerType] = useState("User");
  const [error, setError] = useState("");
  const [mutating, setMutating] = useState(false);
  const [checkingRepositories, setCheckingRepositories] = useState(false);
  const busy = mutating || checkingRepositories;
  const organizationId = selectedOrganization?.id;
  const activeOrganization = useRef(organizationId);
  activeOrganization.current = organizationId;
  const requestedOrg = requestedOrganizationId ?? new URLSearchParams(window.location.search).get("organizationId");
  const connection = storedConnection?.organizationId === organizationId &&
    (!requestedOrg || requestedOrg === organizationId) ? storedConnection : null;
  const admin = ["owner", "admin"].includes(selectedOrganization?.role.toLowerCase() ?? "");

  async function refresh() {
    if (!organizationId) return;
    const result = await apiRequest<Connection>(`/api/github-apps?organizationId=${encodeURIComponent(organizationId)}`);
    if (activeOrganization.current === organizationId) setConnection(result);
  }
  useEffect(() => {
    if (requestedOrg && requestedOrg !== organizationId) {
      if (!selectOrganization(requestedOrg)) setError("The requested organization is not available to your account.");
      return;
    }
    let active = true;
    setConnection(null); setRepositories(null); setError("");
    if (organizationId) {
      void apiRequest<Connection>(`/api/github-apps?organizationId=${encodeURIComponent(organizationId)}`)
        .then(value => { if (active) setConnection(value); })
        .catch(reason => { if (active) setError(message(reason)); });
    }
    return () => { active = false; };
  }, [organizationId, requestedOrg, selectOrganization]);

  async function verifyRepositories(signal?: AbortSignal) {
    if (!connection?.connectionId || !organizationId || connection.organizationId !== organizationId) return;
    setRepositories(null);
    let result: Repository[] | null = null;
    try {
      result = await apiRequest<Repository[]>(`/api/github-apps/${connection.connectionId}/repositories`, { signal });
    } finally {
      const current = await apiRequest<Connection>(`/api/github-apps?organizationId=${encodeURIComponent(organizationId)}`, { signal });
      if (!signal?.aborted && activeOrganization.current === organizationId) {
        setConnection(current);
        setRepositories(current.status === "connected" && current.connectionId === connection.connectionId ? result : null);
      }
    }
  }
  useEffect(() => {
    if (connection?.status !== "connected" || connection.organizationId !== organizationId) {
      setRepositories(null); setCheckingRepositories(false); return;
    }
    const controller = new AbortController();
    setCheckingRepositories(true);
    void verifyRepositories(controller.signal)
      .catch(reason => { if (!controller.signal.aborted) setError(message(reason)); })
      .finally(() => { if (!controller.signal.aborted) setCheckingRepositories(false); });
    return () => controller.abort();
  }, [connection?.connectionId, connection?.status, organizationId]);

  async function run(action: () => Promise<void>) {
    setMutating(true); setError("");
    try { await action(); } catch (reason) { setError(message(reason)); }
    finally { setMutating(false); }
  }
  async function begin() {
    const result = await apiRequest<Manifest>("/api/github-apps/setup", {
      method: "POST", body: { organizationId, ownerLogin: owner, ownerType, onboarding },
    });
    const form = document.createElement("form");
    form.method = "POST"; form.action = githubDestination(result.postUrl);
    const manifest = document.createElement("input");
    manifest.type = "hidden"; manifest.name = "manifest"; manifest.value = JSON.stringify(result.manifest);
    form.append(manifest); document.body.append(form); form.submit();
  }
  async function mutate(action: string) {
    await apiRequest(`/api/github-apps/${connection!.connectionId}/${action}`, { method: "POST" });
    setRepositories(null); await refresh();
  }

  const content = <>
    {notice}
    {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
    {!connection && !error && <p role="status">Loading GitHub connection...</p>}
    {connection && <Card>
      <CardHeader>
        <CardTitle>{connection.status === "connected" ? "GitHub connected" : "GitHub connection"}</CardTitle>
        <CardDescription role="status">{connection.status}{connection.ownerLogin ? ` - ${connection.ownerLogin}` : ""}</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3 text-sm">
        {connection.status === "connected" && <p>Repository access is connected and checked independently with GitHub.</p>}
        {checkingRepositories && <p>Checking current repository access with GitHub...</p>}
        {connection.status === "app_created" && <p>App registered. Install it to finish connecting repositories.</p>}
        {connection.status === "setup_pending" && <p>Setup is pending. Municode has not verified repository access yet.</p>}
        {connection.status === "converting" && <p>Setup needs recovery. Do not create another App.</p>}
        {connection.status === "disconnected" && <p>The stored App is disconnected. Reconnect it to restore repository access.</p>}
        {["revoked", "suspended", "repositories_unverified"].includes(connection.status) &&
          <p>GitHub access is unavailable or unverified. Reinstall or reconcile before relying on it.</p>}
        {connection.status === "connected" && repositories !== null && <div>
          <p>{repositories.length} {repositories.length === 1 ? "repository" : "repositories"} accessible.</p>
          {repositories.length > 0 ? <ul aria-label="Accessible repositories" className="list-inside list-disc">{repositories.map(repo =>
            <li key={repo.id}>{repo.fullName}{repo.private ? " (private)" : ""}</li>)}</ul> :
            <p>No repositories are currently accessible. Recheck repository selection on GitHub.</p>}
        </div>}
        <Disclosure label="Details" contentClassName="space-y-2 text-xs text-muted-foreground">
          {connection.status === "setup_pending" && <>
            <p>If GitHub reports an expired or missing App Manifest, check GitHub App settings for a newly created App.</p>
            {connection.ownerLogin && <p>GitHub owner: {connection.ownerLogin}</p>}
          </>}
          {connection.status === "converting" && <p>Registration conversion is uncertain. Inspect the existing setup rather than starting a duplicate.</p>}
          {connection.appSlug && <p>GitHub App: {connection.appSlug}</p>}
          {connection.installationId !== undefined && <p>Installation ID: {connection.installationId}</p>}
          {connection.connectionId && <p>Connection ID: {connection.connectionId}</p>}
          {connection.lastVerifiedAt && <p>Last verified: {new Date(connection.lastVerifiedAt).toLocaleString()}</p>}
          {connection.failureCode && <p>Failure code: {connection.failureCode}</p>}
        </Disclosure>
      </CardContent>
    </Card>}
    {admin && connection?.status === "not_configured" && <form className="space-y-3" onSubmit={event => { event.preventDefault(); void run(begin); }}>
      <label htmlFor="github-owner">GitHub owner login</label>
      <Input id="github-owner" value={owner} onChange={event => setOwner(event.target.value)} required maxLength={39} />
      <label htmlFor="github-owner-type">App owner type</label>
      <Select value={ownerType} onValueChange={setOwnerType}>
        <SelectTrigger id="github-owner-type" aria-label="App owner type">
          <SelectValue />
        </SelectTrigger>
        <SelectContent>
          <SelectItem value="User">Personal account</SelectItem>
          <SelectItem value="Organization">Organization</SelectItem>
        </SelectContent>
      </Select>
      <Button disabled={busy || Boolean(requestedOrg && requestedOrg !== organizationId)} type="submit">Set up GitHub</Button>
      <Disclosure label="Setup details" contentClassName="space-y-2 text-xs text-muted-foreground">
        <p>Create an App, then install it and choose which repositories Municode can access.</p>
        <p>Municode needs read/write access to repository contents and pull requests, plus metadata access.</p>
        <p>Organization setup may need owner approval. If setup expires, check GitHub for an existing App before retrying.</p>
      </Disclosure>
    </form>}
    {admin && connection?.connectionId && <div className="flex flex-wrap gap-3">
      {connection.status === "setup_pending" && <Button disabled={busy} variant="outline" onClick={() => {
        if (window.confirm("Only discard this attempt if no App was created on GitHub. This clears the pending registration so you can submit a fresh form; it does not delete a GitHub App. Continue?"))
          void run(async () => {
            try {
              await apiRequest(`/api/github-apps/${connection.connectionId}/disconnect`, { method: "POST" });
              await apiRequest(`/api/github-apps/${connection.connectionId}`, { method: "DELETE" });
            } finally { await refresh(); }
          });
      }}>Discard pending attempt</Button>}
      {["app_created", "revoked", "suspended", "repositories_unverified"].includes(connection.status) &&
        <Button disabled={busy} onClick={() => void run(async () => {
          const result = await apiRequest<{ url: string }>(`/api/github-apps/${connection.connectionId}/installation-url`, { method: "POST" });
          window.location.assign(githubDestination(result.url));
        })}>Install App / select repositories</Button>}
      {connection.installationId && connection.status !== "disconnected" &&
        <Button disabled={busy} onClick={() => void run(() => mutate("reconcile"))}>Reconcile with GitHub</Button>}
      {connection.status === "disconnected" ?
        <Button disabled={busy} onClick={() => void run(() => mutate("reconnect"))}>Reconnect existing App</Button> :
        <Button disabled={busy} variant="outline" onClick={() => void run(() => mutate("disconnect"))}>Disconnect</Button>}
      {["disconnected", "removing"].includes(connection.status) && <Button disabled={busy} variant="outline" onClick={() => {
        if (window.confirm("Remove stored App credentials? The user-owned GitHub App will NOT be deleted. Delete an unused App separately on GitHub before registering a replacement."))
          void run(async () => { await apiRequest(`/api/github-apps/${connection.connectionId}`, { method: "DELETE" }); await refresh(); });
      }}>Remove stored credentials / replace App</Button>}
    </div>}
    {!admin && <p>Only organization owners and administrators can configure this integration.</p>}
    {connection && <div className="flex flex-wrap gap-3">
      {connection.status === "connected" && <Button disabled={busy} onClick={() => void run(verifyRepositories)}>Verify repository access</Button>}
      <Button variant="outline" disabled={busy} onClick={() => void run(refresh)}>Refresh connection status</Button>
    </div>}
    <p>This connects the control plane only. Workspace Git credentials and Codex/Claude authentication are separate;
      this does not enable automatic workspace clone, push or pull-request authentication.</p>
    {onboarding && <div className="flex flex-wrap gap-3">
      {connection?.status === "connected" && onContinue &&
        <Button onClick={onContinue}>Continue to workspaces</Button>}
      {onSkip && <Button variant="outline" onClick={onSkip}>Skip for now</Button>}
    </div>}
  </>;
  return embedded ? <div className="space-y-4">{content}</div> :
    <PageScaffold breadcrumbs={[{ label: "Settings" }, { label: "GitHub" }]} title="GitHub">{content}</PageScaffold>;
}

const callback = typeof window !== "undefined" && /^\/settings\/github\/(callback|installed)$/.test(window.location.pathname)
  ? { path: window.location.pathname, parameters: new URLSearchParams(window.location.search) } : null;
if (callback) window.history.replaceState(null, "", callback.path);

export function GitHubCallbackModule() {
  const { status, profile } = useAuth();
  const started = useRef(false);
  const [result, setResult] = useState<Connection | null>(null);
  const [error, setError] = useState("");
  const [missingContext, setMissingContext] = useState(false);
  const [connectionOrganizationId, setConnectionOrganizationId] = useState<string>();
  const [lookupFailed, setLookupFailed] = useState(false);
  useEffect(() => {
    if (status !== "authenticated" || started.current) return;
    started.current = true;
    const parameters = callback?.parameters;
    const connectionId = parameters?.get("connectionId");
    const state = parameters?.get("state");
    const onboarding = parameters?.get("continuation") === "onboarding";
    const organizations = profile?.organizations ?? [];
    async function findConnection() {
      if (!connectionId) return;
      const candidates = onboarding
        ? organizations.filter(organization => ["owner", "admin"].includes(organization.role.toLowerCase()))
        : organizations;
      const values = await Promise.allSettled(candidates.map(organization =>
        apiRequest<Connection>(`/api/github-apps?organizationId=${encodeURIComponent(organization.id)}`)
          .then(value => value.organizationId === organization.id && value.connectionId === connectionId ? organization.id : undefined)));
      const match = values.find(value => value.status === "fulfilled" && value.value !== undefined);
      if (match?.status === "fulfilled") setConnectionOrganizationId(match.value);
      if (values.some(value => value.status === "rejected")) setLookupFailed(true);
    }
    const installation = callback?.path.endsWith("/installed");
    const callbackValue = installation ? parameters?.get("installation_id") : parameters?.get("code");
    if (!parameters || !connectionId || !state || !callbackValue) {
      // GitHub's installation-update redirect has no setup state; find which organization owns the connection.
      if (!connectionId || (!onboarding && organizations.length < 2)) { setMissingContext(true); return; }
      void findConnection().finally(() => setMissingContext(true));
      return;
    }
    void (async () => {
      try {
        const value = await apiRequest<Connection>(installation ? "/api/github-apps/installation" : "/api/github-apps/complete", {
          method: "POST", body: installation
            ? { connectionId, state, installationId: Number(callbackValue) }
            : { connectionId, state, code: callbackValue },
        });
        setResult(value);
      } catch (reason) {
        if (onboarding) await findConnection();
        setError(message(reason));
      }
    })();
  }, [status, profile]);
  const onboardingContinuation = callback?.parameters.get("continuation") === "onboarding";
  const candidateOrganizationId = result?.organizationId ?? connectionOrganizationId;
  const verifiedOrganizationId = onboardingContinuation
    ? profile?.organizations.find(organization => organization.id === candidateOrganizationId &&
      ["owner", "admin"].includes(organization.role.toLowerCase()))?.id
    : candidateOrganizationId;
  const canResumeOnboarding = onboardingContinuation && Boolean(verifiedOrganizationId);
  const settingsUrl = canResumeOnboarding
    ? `/onboarding?${new URLSearchParams({ github: "callback", organizationId: verifiedOrganizationId! })}`
    : `/workspaces?${new URLSearchParams({ settings: "github", ...(verifiedOrganizationId ? { organizationId: verifiedOrganizationId } : {}) })}`;
  const installationUpdated = missingContext && callback?.parameters.get("setup_action") === "update";
  const title = error ? "GitHub callback could not be verified"
    : installationUpdated ? "GitHub installation updated"
      : missingContext ? "Check your GitHub connection"
        : result?.status === "app_created" ? "GitHub App registered" : "GitHub callback processed";
  const notice = <Card>
    <CardHeader><CardTitle>{title}</CardTitle></CardHeader>
    <CardContent className="space-y-3 text-sm">
      {error ? <>
        <p role="alert" className="text-destructive">{error}</p>
        <p>Check the current connection below before retrying. Continue an existing App instead of registering another.</p>
        <Disclosure label="Recovery details" contentClassName="space-y-2 text-xs text-muted-foreground">
          <p>If GitHub asked you to sign in again, you cancelled, or the attempt expired, remove only a pending attempt that created no App. Submit a fresh setup only after the old attempt is cleared.</p>
          <p>Do not reload or resubmit an expired callback URL. Use the current connection state to choose whether to install, reconnect, or reconcile.</p>
        </Disclosure>
      </> : installationUpdated ?
        <p>GitHub saved your installation changes. Municode re-checked the connection and current repository access below.
          You do not need to set up GitHub again.</p> :
        missingContext ?
          <p>No setup callback context was provided. The current connection is shown below. You do not need to register
            a new App just because this callback has no setup context.</p> :
          result?.status === "connected" ?
            <p>Municode recorded the installation. The connection and repository access below are checked independently with GitHub.</p> :
            result?.status === "app_created" ?
              <p>Step 1 of 2 is complete. Next, install the App and choose <strong>Only select repositories</strong> to grant access.</p> :
              <p>The callback was processed. Check the current connection and repository access below.</p>}
      {lookupFailed && <p role="status">Some organization connections could not be checked. Open GitHub settings to recover.</p>}
      {onboardingContinuation && !verifiedOrganizationId && <p>The organization could not be verified. Open GitHub settings to recover.</p>}
      <Button asChild><Link to={settingsUrl}>{canResumeOnboarding ? "Continue onboarding" :
        result?.status === "connected" || installationUpdated ? "View or manage connection" : "Open GitHub settings"}</Link></Button>
    </CardContent>
  </Card>;
  if (status === "authenticated" && (result || error || missingContext) && onboardingContinuation && !verifiedOrganizationId)
    return <PageScaffold breadcrumbs={[{ label: "Settings" }, { label: "GitHub" }]} title="GitHub connection">{notice}</PageScaffold>;
  if (status === "authenticated" && (result || error || missingContext))
    return <GitHubSettingsModule requestedOrganizationId={verifiedOrganizationId} notice={notice} />;
  return <PageScaffold breadcrumbs={[{ label: "Settings" }, { label: "GitHub" }]} title="GitHub connection">
    <p role="status">{status === "authenticated" ? "Verifying GitHub callback..." : status === "initializing" ? "Checking your Municode session..." : "Sign in to Municode, then check your GitHub connection. No callback credentials have been saved in browser storage."}</p>
    <Button asChild><Link to={settingsUrl}>Open GitHub settings</Link></Button>
  </PageScaffold>;
}
