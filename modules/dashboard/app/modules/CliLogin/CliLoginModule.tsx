import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { CheckCircle2, Loader2, Terminal } from "lucide-react";
import { useEffect, useState } from "react";
import { Navigate, useSearchParams } from "react-router-dom";
import { approveCliLoginSession, getCliLoginSession } from "../../api/cliLoginApi";
import { AuthenticatedArea } from "../../core/auth/AuthenticatedArea";
import { useAuth } from "../../core/auth/AuthProvider";
import type { CliLoginSessionResponse } from "../../models/controlPlane";

export function CliLoginModule() {
  return (
    <AuthenticatedArea>
      <CliLoginContent />
    </AuthenticatedArea>
  );
}

function CliLoginContent() {
  const [searchParams] = useSearchParams();
  const sessionId = searchParams.get("session");
  const { selectedOrganization } = useAuth();
  const [session, setSession] = useState<CliLoginSessionResponse | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [diagnostic, setDiagnostic] = useState<string | null>(null);
  const [isApproving, setIsApproving] = useState(false);
  const [loadAttempt, setLoadAttempt] = useState(0);

  useEffect(() => {
    if (!sessionId) {
      return;
    }

    let active = true;
    setSession(null);
    setError(null);
    setDiagnostic(null);
    getCliLoginSession(sessionId)
      .then((result) => { if (active) setSession(result); })
      .catch((loadError) => {
        if (!active) return;
        setError("Could not load the CLI login request.");
        setDiagnostic(loadError instanceof Error ? loadError.message : "No additional details are available.");
      });
    return () => { active = false; };
  }, [sessionId, loadAttempt]);

  if (!sessionId) {
    return <Navigate replace to="/workspaces" />;
  }

  async function approve() {
    if (!sessionId || session?.status !== "pending" || !selectedOrganization || !["owner", "admin"].includes(selectedOrganization.role)) {
      return;
    }

    setIsApproving(true);
    setError(null);
    setDiagnostic(null);
    try {
      setSession(await approveCliLoginSession(sessionId, selectedOrganization.id));
    } catch (approveError) {
      setError("Could not approve this CLI request.");
      setDiagnostic(approveError instanceof Error ? approveError.message : "No additional details are available.");
    } finally {
      setIsApproving(false);
    }
  }

  const isApproved = session?.status === "approved" || session?.status === "exchanged";
  const isExpired = session?.status === "expired";
  const canApprove = selectedOrganization?.role === "owner" || selectedOrganization?.role === "admin";
  const statusLabel = session?.status === "pending" ? canApprove ? "Pending approval." : "An organization owner or admin must approve this request."
    : isApproved ? "Approved. Return to your terminal."
      : isExpired ? "Request expired. Run municode login again."
        : error ? "CLI login request unavailable." : "Checking CLI login request…";

  return (
    <div className="flex min-h-screen items-center justify-center bg-background px-4 py-8">
      <Card className="w-full max-w-lg">
        <CardHeader>
          <div className="mb-2 flex h-10 w-10 items-center justify-center rounded-md bg-primary text-primary-foreground">
            {isApproved ? <CheckCircle2 className="h-5 w-5" /> : <Terminal className="h-5 w-5" />}
          </div>
          <CardTitle>Municode CLI login</CardTitle>
          <CardDescription>
            {session?.status === "pending" && canApprove && selectedOrganization
              ? `Approve CLI access for ${selectedOrganization.name}?`
              : "Review the CLI login request."}
          </CardDescription>
        </CardHeader>
        <CardContent className="space-y-4">
          {!session && !error ? (
            <div className="flex items-center text-sm text-muted-foreground" role="status">
              <Loader2 className="mr-2 h-4 w-4 animate-spin" />
              Checking CLI login request…
            </div>
          ) : null}
          {session ? <p role="status">{statusLabel}</p> : null}
          {error ? <p role="alert" className="text-sm text-destructive">{error}</p> : null}
          {diagnostic ? (
            <details className="text-sm">
              <summary className="cursor-pointer">Request details</summary>
              <p className="mt-2 break-words">{diagnostic}</p>
            </details>
          ) : null}
          {session?.status === "pending" && canApprove ? (
            <p className="text-sm">Requested access: {session.scopes.join(", ") || "no API-key scopes"}.</p>
          ) : null}
          {session ? (
            <details className="text-sm">
              <summary className="cursor-pointer">Session details</summary>
              <dl className="mt-2 space-y-1">
                <div><dt className="inline font-medium">Request state: </dt><dd className="inline">{session.status}</dd></div>
                <div><dt className="inline font-medium">Expires: </dt><dd className="inline">{formatDate(session.expiresAt)}</dd></div>
                <div><dt className="inline font-medium">Scopes: </dt><dd className="inline">{session.scopes.join(", ") || "None"}</dd></div>
                {session.approvedAt ? <div><dt className="inline font-medium">Approved: </dt><dd className="inline">{formatDate(session.approvedAt)}</dd></div> : null}
                {session.exchangedAt ? <div><dt className="inline font-medium">Exchanged: </dt><dd className="inline">{formatDate(session.exchangedAt)}</dd></div> : null}
              </dl>
            </details>
          ) : null}
          {session?.status === "pending" && canApprove ? (
            <Button className="w-full" disabled={isApproving} onClick={approve}>
              {isApproving ? <Loader2 className="h-4 w-4 animate-spin" /> : <Terminal className="h-4 w-4" />}
              {error ? "Retry approval" : "Approve CLI login"}
            </Button>
          ) : null}
          {error && !session ? (
            <Button className="w-full" onClick={() => setLoadAttempt(value => value + 1)}>Retry</Button>
          ) : null}
        </CardContent>
      </Card>
    </div>
  );
}

function formatDate(value: string) {
  return new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "short" }).format(new Date(value));
}
