import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import { createOrganization } from "../../api/organizationsApi";
import { AuthContext } from "../../core/auth/AuthProvider";
import { authFixture } from "../../test/accountFixtures";
import { OnboardingModule } from "./OnboardingModule";

vi.mock("../../api/organizationsApi", () => ({ createOrganization: vi.fn() }));
afterEach(() => { cleanup(); vi.clearAllMocks(); });

function mount(refreshProfile = vi.fn().mockResolvedValue(undefined)) {
  const auth = authFixture({
    profile: { ...authFixture().profile!, organizations: [] },
    selectedOrganization: null,
    refreshProfile
  });
  render(<AuthContext.Provider value={auth}><MemoryRouter><OnboardingModule /></MemoryRouter></AuthContext.Provider>);
  return auth;
}

async function fillForm() {
  fireEvent.change(screen.getByLabelText("Name"), { target: { value: "New team" } });
  fireEvent.change(screen.getByLabelText("Slug"), { target: { value: "new-team" } });
}

describe("organization onboarding", () => {
  it("keeps upstream diagnostics behind details and retries only after an explicit action", async () => {
    vi.mocked(createOrganization).mockRejectedValue(new Error("synthetic private upstream diagnostic"));
    mount();
    await fillForm();
    fireEvent.click(screen.getByRole("button", { name: "Create organization" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Organization could not be created");
    const details = screen.getByText("Technical details").closest("details");
    expect(details).not.toHaveAttribute("open");
    expect(createOrganization).toHaveBeenCalledOnce();
    expect(screen.queryByText("synthetic private upstream diagnostic")).not.toBeVisible();

    fireEvent.click(screen.getByRole("button", { name: "Try again" }));
    await waitFor(() => expect(createOrganization).toHaveBeenCalledTimes(2));
  });

  it("does not repeat organization creation when the account refresh fails after success", async () => {
    vi.mocked(createOrganization).mockResolvedValue({
      id: "org-2", name: "New team", slug: "new-team", createdAt: "2026-11-29T00:00:00Z"
    });
    const refreshProfile = vi.fn().mockRejectedValueOnce(new Error("synthetic profile diagnostic"));
    mount(refreshProfile);
    await fillForm();
    fireEvent.click(screen.getByRole("button", { name: "Create organization" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Organization was created");
    expect(createOrganization).toHaveBeenCalledOnce();
    fireEvent.click(screen.getByRole("button", { name: "Refresh account" }));
    await waitFor(() => expect(refreshProfile).toHaveBeenCalledTimes(2));
    expect(createOrganization).toHaveBeenCalledOnce();
  });
});
