import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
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
  vi.useRealTimers();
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

  it("reports failed status reads without claiming maintenance and allows retry", async () => {
    vi.mocked(getWorkspaceMaintenance)
      .mockRejectedValueOnce(new Error("synthetic transport failure"))
      .mockResolvedValueOnce({ enabled: false });
    render(<AuthContext.Provider value={auth}><WorkspaceMaintenanceBanner /></AuthContext.Provider>);
    expect(await screen.findByRole("status")).toHaveTextContent("Maintenance status could not be refreshed.");
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Retry maintenance status" }));
    await waitFor(() => expect(screen.queryByRole("status")).not.toBeInTheDocument());
  });

  it("retains confirmed maintenance through a failed status refresh", async () => {
    vi.useFakeTimers();
    vi.mocked(getWorkspaceMaintenance)
      .mockResolvedValueOnce({ enabled: true })
      .mockRejectedValueOnce(new Error("synthetic transport failure"));
    render(<AuthContext.Provider value={auth}><WorkspaceMaintenanceBanner /></AuthContext.Provider>);
    await act(async () => { await Promise.resolve(); });
    await act(async () => { await vi.advanceTimersByTimeAsync(15_000); });
    expect(screen.getByRole("alert")).toHaveTextContent("Workspace maintenance is in progress.");
    expect(screen.getByRole("alert")).toHaveTextContent("Maintenance status could not be refreshed.");
  });

  it("does not let an older read hide a newly reported maintenance failure", async () => {
    let resolveRead: ((state: { enabled: boolean }) => void) | undefined;
    vi.mocked(getWorkspaceMaintenance).mockReturnValueOnce(new Promise(resolve => { resolveRead = resolve; }));
    let listener: (() => void) | undefined;
    vi.mocked(subscribeMaintenanceFailures).mockImplementation(next => {
      listener = next;
      return () => {};
    });
    render(<AuthContext.Provider value={auth}><WorkspaceMaintenanceBanner /></AuthContext.Provider>);
    act(() => listener?.());
    await act(async () => { resolveRead?.({ enabled: false }); });
    expect(screen.getByRole("alert")).toHaveTextContent("Workspace maintenance is in progress.");
  });
});
