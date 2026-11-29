import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter, Route, Routes, useLocation } from "react-router-dom";
import { createOrganization } from "../../api/organizationsApi";
import { AuthContext, AuthProvider } from "../../core/auth/AuthProvider";
import { accountCapabilities, accountProfile, accountSession, authFixture, jsonResponse } from "../../test/accountFixtures";
import { OnboardingModule } from "./OnboardingModule";

vi.mock("../../api/organizationsApi", () => ({ createOrganization: vi.fn() }));
afterEach(() => { cleanup(); vi.clearAllMocks(); vi.unstubAllGlobals(); });

const organization = { id: "org-2", name: "New team", slug: "new-team", role: "owner" };

function Address() {
  const location = useLocation();
  return <p data-testid="address">{location.pathname + location.search}</p>;
}

function Pages() {
  return <><Routes>
    <Route path="/onboarding" element={<OnboardingModule />} />
    <Route path="/workspaces" element={<p>Workspace dashboard</p>} />
    <Route path="/sign-in" element={<SignInDestination />} />
  </Routes><Address /></>;
}

function SignInDestination() {
  const location = useLocation();
  return <p>Sign in to resume: {(location.state as { from?: string } | null)?.from}</p>;
}

function mountRealAuth(options: { existing?: boolean; outageAfterCreate?: boolean; expiredAfterCreate?: boolean; entry?: string; role?: string } = {}) {
  let created = Boolean(options.existing);
  let failRefresh = false;
  vi.mocked(createOrganization).mockImplementation(async () => {
    created = true;
    failRefresh = Boolean(options.outageAfterCreate || options.expiredAfterCreate);
    return { ...organization, createdAt: "2026-11-29T00:00:00Z" };
  });
  vi.stubGlobal("fetch", vi.fn(async (input: string) => {
    if (input.endsWith("/capabilities")) {
      if (failRefresh) {
        failRefresh = false;
        const code = options.expiredAfterCreate ? "unauthenticated" : "auth_unavailable";
        return jsonResponse({ error: { code, message: "Unavailable" } }, options.expiredAfterCreate ? 401 : 503);
      }
      return jsonResponse(accountCapabilities);
    }
    if (input.endsWith("/session")) return jsonResponse(accountSession);
    if (input.endsWith("/api/me")) return jsonResponse({ ...accountProfile, organizations: created ? [{ ...organization, role: options.role ?? "owner" }] : [] });
    if (input.includes("/api/github-apps?")) return jsonResponse({ organizationId: organization.id, status: "not_configured" });
    throw new Error(`Unexpected request: ${input}`);
  }));
  render(<MemoryRouter initialEntries={[options.entry ?? "/onboarding"]}>
    <AuthProvider><Pages /></AuthProvider>
  </MemoryRouter>);
}

async function submitForm() {
  fireEvent.change(await screen.findByLabelText("Name"), { target: { value: "New team" } });
  fireEvent.click(screen.getByRole("button", { name: "Create organization" }));
}

describe("organization onboarding", () => {
  it("creates an organization, survives the profile update, and skips to workspaces", async () => {
    mountRealAuth();
    await submitForm();
    expect(await screen.findByText("Connect GitHub")).toBeInTheDocument();
    expect(await screen.findByRole("button", { name: "Set up GitHub" })).toBeInTheDocument();
    expect(createOrganization).toHaveBeenCalledWith({ name: "New team" });
    expect(screen.getByTestId("address")).toHaveTextContent("/onboarding?github=callback&organizationId=org-2");
    fireEvent.click(screen.getByRole("button", { name: "Skip for now" }));
    expect(await screen.findByText("Workspace dashboard")).toBeInTheDocument();
  });

  it("resumes the created organization after a real account refresh outage and unmount", async () => {
    mountRealAuth({ outageAfterCreate: true });
    await submitForm();
    expect(await screen.findByRole("button", { name: "Retry account status" })).toBeInTheDocument();
    expect(screen.getByTestId("address")).toHaveTextContent("/onboarding?github=callback&organizationId=org-2");
    fireEvent.click(screen.getByRole("button", { name: "Retry account status" }));
    expect(await screen.findByText("Connect GitHub")).toBeInTheDocument();
    expect(await screen.findByRole("button", { name: "Set up GitHub" })).toBeInTheDocument();
    expect(createOrganization).toHaveBeenCalledOnce();
  });

  it("sends existing users to workspaces without creating an organization", async () => {
    mountRealAuth({ existing: true });
    expect(await screen.findByText("Workspace dashboard")).toBeInTheDocument();
    expect(createOrganization).not.toHaveBeenCalled();
  });

  it("preserves the onboarding continuation when refresh confirms a signed-out session", async () => {
    mountRealAuth({ expiredAfterCreate: true });
    await submitForm();
    expect(await screen.findByText("Sign in to resume: /onboarding?github=callback&organizationId=org-2")).toBeInTheDocument();
    expect(createOrganization).toHaveBeenCalledOnce();
  });

  it.each([
    "/onboarding?github=callback",
    "/onboarding?github=callback&organizationId=foreign",
  ])("rejects unverified onboarding context: %s", async entry => {
    mountRealAuth({ existing: true, entry });
    expect(await screen.findByRole("alert")).toHaveTextContent("not available for GitHub setup");
    expect(screen.queryByLabelText("Name")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Set up GitHub" })).not.toBeInTheDocument();
    expect(createOrganization).not.toHaveBeenCalled();
  });

  it("rejects an onboarding destination for a non-admin member", async () => {
    mountRealAuth({ existing: true, role: "member", entry: "/onboarding?github=callback&organizationId=org-2" });
    expect(await screen.findByRole("alert")).toHaveTextContent("not available for GitHub setup");
    expect(screen.queryByLabelText("Name")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Set up GitHub" })).not.toBeInTheDocument();
  });

  it("keeps upstream create diagnostics behind details and retries only explicitly", async () => {
    mountRealAuth();
    vi.mocked(createOrganization).mockRejectedValue(new Error("synthetic private upstream diagnostic"));
    await submitForm();
    expect(await screen.findByRole("alert")).toHaveTextContent("Organization could not be created");
    expect(screen.getByText("Technical details").closest("details")).not.toHaveAttribute("open");
    expect(screen.queryByText("synthetic private upstream diagnostic")).not.toBeVisible();
    fireEvent.click(screen.getByRole("button", { name: "Try again" }));
    await waitFor(() => expect(createOrganization).toHaveBeenCalledTimes(2));
  });

  it("refreshes rather than recreating after a rejected refresh", async () => {
    vi.mocked(createOrganization).mockResolvedValue({ ...organization, createdAt: "2026-11-29T00:00:00Z" });
    function AuthHarness() {
      const [profile, setProfile] = useState({ ...accountProfile, organizations: [] as typeof accountProfile.organizations });
      const [attempt, setAttempt] = useState(0);
      const auth = authFixture({
        profile,
        selectedOrganization: profile.organizations[0] ?? null,
        refreshProfile: async () => {
          if (attempt === 0) { setAttempt(1); throw new Error("synthetic profile diagnostic"); }
          setProfile({ ...accountProfile, organizations: [organization] });
        },
        selectOrganization: () => true
      });
      return <AuthContext.Provider value={auth}><Pages /></AuthContext.Provider>;
    }
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(jsonResponse({ organizationId: "org-2", status: "not_configured" })));
    render(<MemoryRouter initialEntries={["/onboarding"]}><AuthHarness /></MemoryRouter>);
    await submitForm();
    expect(await screen.findByRole("alert")).toHaveTextContent("Organization was created");
    fireEvent.click(screen.getByRole("button", { name: "Refresh account" }));
    expect(await screen.findByText("Connect GitHub")).toBeInTheDocument();
    expect(createOrganization).toHaveBeenCalledOnce();
  });
});
