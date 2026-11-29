import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Loader2 } from "lucide-react";
import { FormEvent, useState } from "react";
import { Navigate, useNavigate } from "react-router-dom";
import { createOrganization } from "../../api/organizationsApi";
import { AuthenticatedArea } from "../../core/auth/AuthenticatedArea";
import { useAuth } from "../../core/auth/AuthProvider";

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
  const [slug, setSlug] = useState("");
  const [isSlugEdited, setIsSlugEdited] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [diagnostic, setDiagnostic] = useState<string | null>(null);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [needsProfileRefresh, setNeedsProfileRefresh] = useState(false);
  const navigate = useNavigate();

  if (profile && profile.organizations.length > 0) {
    return <Navigate replace to="/workspaces" />;
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    setError(null);
    setDiagnostic(null);
    setIsSubmitting(true);
    let organizationCreated = false;
    try {
      await createOrganization({ name, slug: slug || slugify(name) });
      organizationCreated = true;
      await refreshProfile();
      navigate("/workspaces", { replace: true });
    } catch (submitError) {
      setError(organizationCreated
        ? "Organization was created, but account details could not be refreshed."
        : "Organization could not be created. Check the details and try again.");
      setDiagnostic(submitError instanceof Error ? submitError.message : "No additional details are available.");
      setNeedsProfileRefresh(organizationCreated);
    } finally {
      setIsSubmitting(false);
    }
  }

  async function refreshAccount() {
    setError(null);
    setDiagnostic(null);
    setIsSubmitting(true);
    try {
      await refreshProfile();
      navigate("/workspaces", { replace: true });
    } catch (refreshError) {
      setError("Account details could not be refreshed. Try again.");
      setDiagnostic(refreshError instanceof Error ? refreshError.message : "No additional details are available.");
    } finally {
      setIsSubmitting(false);
    }
  }

  function updateName(nextName: string) {
    setName(nextName);
    if (!isSlugEdited) {
      setSlug(slugify(nextName));
    }
  }

  function updateSlug(nextSlug: string) {
    setIsSlugEdited(true);
    setSlug(slugify(nextSlug));
  }

  return (
    <main className="flex min-h-screen items-center justify-center bg-background px-4">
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
          {needsProfileRefresh ? (
            <Button className="w-full" disabled={isSubmitting} onClick={() => void refreshAccount()}>
              {isSubmitting ? <Loader2 className="h-4 w-4 animate-spin" /> : null}
              Refresh account
            </Button>
          ) : <form className="space-y-4" onSubmit={submit}>
            <div className="space-y-2">
              <Label htmlFor="organization-name">Name</Label>
              <Input id="organization-name" onChange={(event) => updateName(event.target.value)} required value={name} />
            </div>
            <div className="space-y-2">
              <Label htmlFor="organization-slug">Slug</Label>
              <Input
                id="organization-slug"
                onChange={(event) => updateSlug(event.target.value)}
                required
                value={slug}
              />
            </div>
            <Button className="w-full" disabled={isSubmitting} type="submit">
              {isSubmitting ? <Loader2 className="h-4 w-4 animate-spin" /> : null}
              {error ? "Try again" : "Create organization"}
            </Button>
          </form>}
        </CardContent>
      </Card>
    </main>
  );
}

function slugify(value: string) {
  return value
    .toLowerCase()
    .trim()
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-+|-+$/g, "");
}
