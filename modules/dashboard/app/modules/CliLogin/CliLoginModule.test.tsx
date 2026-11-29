import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import { AuthContext } from "../../core/auth/AuthProvider";
import { authFixture } from "../../test/accountFixtures";
import { approveCliLoginSession, getCliLoginSession } from "../../api/cliLoginApi";
import { CliLoginModule } from "./CliLoginModule";

vi.mock("../../api/cliLoginApi", () => ({
  approveCliLoginSession: vi.fn(),
  getCliLoginSession: vi.fn()
}));
afterEach(() => { cleanup(); vi.clearAllMocks(); });
const session = { sessionId: "request-1", status: "pending" as const, scopes: ["api_keys:write" as const], expiresAt: "2099-01-01T00:00:00Z" };
function mount(role = "owner") {
  const auth = authFixture();
  render(<AuthContext.Provider value={{ ...auth, selectedOrganization: { ...auth.selectedOrganization!, role } }}>
    <MemoryRouter initialEntries={["/cli/login?session=request-1"]}><CliLoginModule /></MemoryRouter>
  </AuthContext.Provider>);
}
it("preserves explicit human consent instead of automatically approving after login", async () => {
  vi.mocked(getCliLoginSession).mockResolvedValue(session);
  vi.mocked(approveCliLoginSession).mockResolvedValue({ ...session, status: "approved" });
  mount();
  expect(await screen.findByText("Requested access: api_keys:write.")).toBeInTheDocument();
  expect(screen.getByRole("status")).toHaveTextContent("Pending approval");
  expect(screen.getByText("Session details").closest("details")).not.toHaveAttribute("open");
  expect(approveCliLoginSession).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole("button", { name: "Approve CLI login" }));
  await waitFor(() => expect(approveCliLoginSession).toHaveBeenCalledWith("request-1", "org-1"));
  expect(await screen.findByRole("status")).toHaveTextContent("Approved. Return to your terminal.");
  expect(screen.queryByRole("button", { name: "Approve CLI login" })).not.toBeInTheDocument();
});
it("does not approve when the membership cannot write API keys", async () => {
  vi.mocked(getCliLoginSession).mockResolvedValue(session);
  mount("developer");
  await screen.findByText("Session details");
  expect(screen.getByRole("status")).toHaveTextContent("An organization owner or admin must approve");
  expect(screen.queryByRole("button", { name: "Approve CLI login" })).not.toBeInTheDocument();
  expect(approveCliLoginSession).not.toHaveBeenCalled();
});

it.each([
  ["approved", "Approved. Return to your terminal."],
  ["exchanged", "Approved. Return to your terminal."],
  ["expired", "Request expired. Run municode login again."]
] as const)("preserves the %s request state without offering approval", async (status, message) => {
  vi.mocked(getCliLoginSession).mockResolvedValue({ ...session, status });
  mount();
  await screen.findByText("Session details");
  expect(screen.getByRole("status")).toHaveTextContent(message);
  expect(screen.queryByRole("button", { name: "Approve CLI login" })).not.toBeInTheDocument();
  expect(screen.getByText("Session details").closest("details")).not.toHaveAttribute("open");
  expect(screen.queryByText("Requested access: api_keys:write.")).not.toBeInTheDocument();
});

it("offers one explicit approval retry and keeps diagnostics closed by default", async () => {
  vi.mocked(getCliLoginSession).mockResolvedValue(session);
  vi.mocked(approveCliLoginSession).mockRejectedValueOnce(new Error("synthetic private diagnostic"))
    .mockResolvedValueOnce({ ...session, status: "approved" });
  mount();
  fireEvent.click(await screen.findByRole("button", { name: "Approve CLI login" }));

  expect(await screen.findByRole("alert")).toHaveTextContent("Could not approve this CLI request");
  expect(screen.queryByText("synthetic private diagnostic")).not.toBeVisible();
  expect(screen.getByText("Request details").closest("details")).not.toHaveAttribute("open");
  expect(approveCliLoginSession).toHaveBeenCalledOnce();

  fireEvent.click(screen.getByRole("button", { name: "Retry approval" }));
  expect(await screen.findByRole("status")).toHaveTextContent("Approved. Return to your terminal.");
  expect(approveCliLoginSession).toHaveBeenCalledTimes(2);
});
