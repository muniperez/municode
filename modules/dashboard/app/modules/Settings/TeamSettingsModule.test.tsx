import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { TeamSettingsModule } from "./TeamSettingsModule";

const refreshProfile = vi.fn();
const auth = {
  profile: {
    organizations: [
      { id: "org-1", name: "Fixture Org", slug: "fixture", role: "owner" },
      { id: "org-2", name: "Member Org", slug: "member", role: "member" },
    ],
  },
  selectedOrganization: { id: "org-1", name: "Fixture Org", slug: "fixture", role: "owner" },
  refreshProfile,
  status: "ready",
  profileError: null as string | null,
};

vi.mock("@/core/auth/AuthProvider", () => ({ useAuth: () => auth }));

beforeEach(() => {
  vi.clearAllMocks();
  auth.status = "ready";
  auth.profileError = null;
});
afterEach(cleanup);

it("keeps team filtering and profile errors singular", async () => {
  render(<TeamSettingsModule />);
  expect(screen.getAllByText("Fixture Org").length).toBeGreaterThan(0);
  fireEvent.change(screen.getByRole("textbox", { name: "Search memberships" }), { target: { value: "no match" } });
  expect(await screen.findByRole("heading", { name: "No matching memberships" })).toBeInTheDocument();
  expect(screen.getAllByText(/No matching memberships/)).toHaveLength(1);
});

it("shows one profile error with one retry action", () => {
  auth.profileError = "Unable to load account";
  render(<TeamSettingsModule />);
  const error = screen.getByRole("alert");
  expect(error).toHaveTextContent("Team could not be loaded");
  expect(error).toHaveTextContent("Unable to load account");
  expect(within(error).getByRole("button", { name: "Retry" })).toBeInTheDocument();
  fireEvent.click(within(error).getByRole("button", { name: "Retry" }));
  expect(refreshProfile).toHaveBeenCalledTimes(1);
});
