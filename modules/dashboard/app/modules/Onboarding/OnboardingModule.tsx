import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Loader2 } from "lucide-react";
import { FormEvent, useEffect, useRef, useState } from "react";
import { Navigate, useLocation, useNavigate } from "react-router-dom";
import { createOrganization } from "../../api/organizationsApi";
import { AuthenticatedArea } from "../../core/auth/AuthenticatedArea";
import { useAuth } from "../../core/auth/AuthProvider";
import { GitHubSettingsModule } from "../Settings/GitHubSettingsModule";

export function OnboardingModule() {
  return (
    <AuthenticatedArea>
      <OnboardingForm />
    </AuthenticatedArea>
  );
}

function OnboardingForm() {
  const { profile, refreshProfile } = useAuth();
  const [name, setName] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [diagnostic, setDiagnostic] = useState<string | null>(null);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [needsProfileRefresh, setNeedsProfileRefresh] = useState(false);
  const [createdOrganizationId, setCreatedOrganizationId] = useState<string | null>(null);
  const refreshStarted = useRef(false);
  const navigate = useNavigate();
  const location = useLocation();
  const parameters = new URLSearchParams(location.search);
  const onboardingCallback = parameters.get("github") === "callback";
  const callbackOrganizationId = parameters.get("organizationId");
  const githubOrganizationId = createdOrganizationId ?? callbackOrganizationId;
  const githubStep = onboardingCallback || createdOrganizationId !== null;
  const organization = profile?.organizations.find(item => item.id === githubOrganizationId);
  const canManageGitHub = organization && ["owner", "admin"].includes(organization.role.toLowerCase());

  useEffect(() => {
    if (createdOrganizationId && onboardingCallback &&
        callbackOrganizationId === createdOrganizationId && !refreshStarted.current) {
      refreshStarted.current = true;
      void refreshAccount(true);
    }
  }, [createdOrganizationId, onboardingCallback, callbackOrganizationId]);

  if (profile && profile.organizations.length > 0 && !githubStep) {
    return <Navigate replace to="/workspaces" />;
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    setError(null);
    setDiagnostic(null);
    setIsSubmitting(true);
    try {
      const organization = await createOrganization({ name });
      setCreatedOrganizationId(organization.id);
      navigate(`/onboarding?${new URLSearchParams({ github: "callback", organizationId: organization.id })}`, { replace: true });
    } catch (submitError) {
      setError("Organization could not be created. Check the details and try again.");
      setDiagnostic(submitError instanceof Error ? submitError.message : "No additional details are available.");
      setIsSubmitting(false);
    }
  }

  async function refreshAccount(afterCreation = false) {
    setError(null);
    setDiagnostic(null);
    setIsSubmitting(true);
    try {
      await refreshProfile();
      setNeedsProfileRefresh(false);
    } catch (refreshError) {
      setError(afterCreation
        ? "Organization was created, but account details could not be refreshed."
        : "Account details could not be refreshed. Try again.");
      setDiagnostic(refreshError instanceof Error ? refreshError.message : "No additional details are available.");
      setNeedsProfileRefresh(true);
    } finally {
      setIsSubmitting(false);
    }
  }

  return (
    <main className="flex min-h-screen items-center justify-center bg-background px-4">
      {githubStep && isSubmitting ? (
        <p role="status">Refreshing account details...</p>
      ) : githubStep && (needsProfileRefresh || !canManageGitHub) ? (
        <Card className="w-full max-w-lg">
          <CardHeader>
            <CardTitle>Check your organization</CardTitle>
          </CardHeader>
          <CardContent className="space-y-4">
            <p role="alert">{error ?? "This organization is not available for GitHub setup with your account."}</p>
            {diagnostic && <details className="text-sm">
              <summary className="cursor-pointer">Technical details</summary>
              <p className="mt-2 break-words">{diagnostic}</p>
            </details>}
            {createdOrganizationId && <Button disabled={isSubmitting} onClick={() => void refreshAccount()}>Refresh account</Button>}
            <Button variant="outline" onClick={() => navigate("/workspaces", { replace: true })}>Open workspaces</Button>
          </CardContent>
        </Card>
      ) : githubStep && githubOrganizationId ? (
        <Card className="w-full max-w-2xl">
          <CardHeader>
            <CardTitle>Connect GitHub</CardTitle>
            <CardDescription>Optional: connect selected repositories for this organization.</CardDescription>
          </CardHeader>
          <CardContent>
            <GitHubSettingsModule
              embedded
              onboarding
              requestedOrganizationId={githubOrganizationId}
              onSkip={() => navigate("/workspaces", { replace: true })}
              onContinue={() => navigate("/workspaces", { replace: true })}
            />
          </CardContent>
        </Card>
      ) : (
        <Card className="w-full max-w-lg">
          <CardHeader>
            <CardTitle>Create organization</CardTitle>
            <CardDescription>Your organization owns workspaces, provider plans, and API keys.</CardDescription>
          </CardHeader>
          <CardContent>
          {error ? <p className="mb-4 text-sm text-destructive" role="alert">{error}</p> : null}
          {diagnostic ? (
            <details className="mb-4 text-sm">
              <summary className="cursor-pointer">Technical details</summary>
              <p className="mt-2 break-words">{diagnostic}</p>
            </details>
          ) : null}
          <form className="space-y-4" onSubmit={submit}>
            <div className="space-y-2">
              <Label htmlFor="organization-name">Name</Label>
              <Input id="organization-name" onChange={(event) => setName(event.target.value)} required value={name} />
            </div>
            <Button className="w-full" disabled={isSubmitting} type="submit">
              {isSubmitting ? <Loader2 className="h-4 w-4 animate-spin" /> : null}
              {error ? "Try again" : "Create organization"}
            </Button>
          </form>
          </CardContent>
        </Card>
      )}
    </main>
  );
}
