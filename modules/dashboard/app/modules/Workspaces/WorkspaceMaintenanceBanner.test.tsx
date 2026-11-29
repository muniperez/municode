import { act, cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { AuthContext } from "@/core/auth/AuthProvider";
import { WorkspaceMaintenanceBanner } from "./WorkspaceMaintenanceBanner";
import { getWorkspaceMaintenance } from "@/api/workspacesApi";
import { subscribeMaintenanceFailures } from "@/api/apiClient";

vi.mock("@/api/workspacesApi", () => ({ getWorkspaceMaintenance: vi.fn() }));
vi.mock("@/api/apiClient", () => ({ subscribeMaintenanceFailures: vi.fn(() => () => {}) }));

const auth = {
  status: "authenticated",
  capabilities: null,
  session: null,
  selectedOrganization: { id: "org-1", name: "MuniVentures" },
  selectOrganization: () => false,
  profile: null,
  profileError: null,
  refreshSession: async () => {},
  refreshProfile: async () => {},
  logout: async () => {},
} as never;

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe("WorkspaceMaintenanceBanner", () => {
  it("appears when maintenance is enabled and clears when the state changes", async () => {
    vi.useFakeTimers();
    vi.mocked(getWorkspaceMaintenance)
      .mockResolvedValueOnce({ enabled: true })
      .mockResolvedValueOnce({ enabled: false });
    render(
      <AuthContext.Provider value={auth}><WorkspaceMaintenanceBanner /></AuthContext.Provider>,
    );
    await act(async () => { await Promise.resolve(); });
    expect(screen.getByRole("alert")).toHaveTextContent("Workspace maintenance is in progress.");
    await act(async () => { await vi.advanceTimersByTimeAsync(15_000); });
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    vi.useRealTimers();
  });

  it("reacts only to the maintenance failure listener", () => {
    vi.mocked(getWorkspaceMaintenance).mockResolvedValue({ enabled: false });
    let listener: (() => void) | undefined;
    vi.mocked(subscribeMaintenanceFailures).mockImplementation(next => {
      listener = next;
      return () => {};
    });
    render(<AuthContext.Provider value={auth}><WorkspaceMaintenanceBanner /></AuthContext.Provider>);
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    act(() => listener?.());
    expect(screen.getByRole("alert")).toBeInTheDocument();
  });
});
