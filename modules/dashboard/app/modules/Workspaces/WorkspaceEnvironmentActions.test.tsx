import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { deleteWorkspace, workspaceOperation } from "@/api/workspacesApi";
import type { DevelopmentWorkspace, DevelopmentWorkspaceVm } from "@/models/controlPlane";
import { WorkspaceEnvironmentActions } from "./WorkspaceEnvironmentActions";
import { workspaceDeleteAvailable } from "./WorkspaceDeleteEnvironment";
import { permanentDeletion } from "./workspaceCollection";

vi.mock("@/api/workspacesApi", () => ({ workspaceOperation: vi.fn(), deleteWorkspace: vi.fn() }));

function vm(id: string, overrides: Partial<DevelopmentWorkspaceVm> = {}): DevelopmentWorkspaceVm {
  return {
    id, kind: "ephemeral", generation: 3, desiredState: "running", phase: "ready",
    imageId: "image", profile: "Standard", planId: "plan", providerAccountId: "account", region: "region", sku: "sku",
    pushAuthorized: true, ignoredDataAcknowledged: true, gitStatus: "pending", computeHourlyRate: 0.125,
    estimatedMonthlyCompute: 90, computeReserved: true, revision: 1, workBranch: `work/${id}`, ...overrides,
  };
}
function workspace(overrides: Partial<DevelopmentWorkspace> = {}): DevelopmentWorkspace {
  return {
    id: "workspace", organizationId: "org-a", name: "Coding", imageId: "image", profile: "Standard", planId: "plan",
    providerAccountId: "account", region: "region", sku: "sku", volumeSizeGb: 20, desiredState: "stopped", phase: "stopped",
    generation: 3, estimatedMonthlyCompute: 90, estimatedMonthlyStorage: 1.25, currency: "EUR", revision: 1,
    createdAt: "", updatedAt: "", volumeStatus: "retained", primaryVmId: "primary",
    vms: [vm("sibling-one"), vm("primary", { kind: "primary" }), vm("sibling-two", { desiredState: "stopped", phase: "stopped", computeReserved: false })],
    ...overrides,
  };
}
const refreshAfterMutation = vi.fn<(observation?: DevelopmentWorkspace) => Promise<void>>();
const onRefreshStatus = vi.fn();
function actions(item = workspace(), canManage = true, refreshing = false, canManageRole = canManage) {
  return <WorkspaceEnvironmentActions item={item} organizationId="org-a" refreshAfterMutation={refreshAfterMutation}
    canManage={canManage} canManageRole={canManageRole} onRefreshStatus={onRefreshStatus} refreshing={refreshing} />;
}
const stopped = { desiredState: "stopped", phase: "stopped", computeReserved: false } as const;
function stoppedWorkspace(overrides: Partial<DevelopmentWorkspace> = {}) {
  return workspace({ vms: [vm("primary", { kind: "primary", ...stopped }), vm("sibling-one", stopped)], ...overrides });
}
function openMenu() {
  fireEvent.pointerDown(screen.getByRole("button", { name: "Workspace actions" }), { button: 0, ctrlKey: false });
  return screen.getByRole("menu");
}
function openStopAll() {
  fireEvent.click(within(openMenu()).getByRole("menuitem", { name: "Stop all VMs" }));
  return screen.findByRole("dialog", { name: "Stop all VMs?" });
}

beforeEach(() => {
  vi.mocked(workspaceOperation).mockResolvedValue(workspace());
  refreshAfterMutation.mockResolvedValue(undefined);
});
afterEach(() => { cleanup(); vi.resetAllMocks(); });

it("offers Refresh status and Stop all VMs to managers and checks status on request", () => {
  render(actions());
  const menu = openMenu();
  expect(within(menu).getAllByRole("menuitem").map(item => item.textContent)).toEqual(["Refresh status", "Stop all VMs", "Delete workspace"]);
  fireEvent.click(within(menu).getByRole("menuitem", { name: "Refresh status" }));
  expect(onRefreshStatus).toHaveBeenCalledTimes(1);
  expect(screen.queryByRole("menu")).not.toBeInTheDocument();
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  expect(workspaceOperation).not.toHaveBeenCalled();
});

it("offers viewers only Refresh status and disables it while a check is running", () => {
  const view = render(actions(workspace(), false));
  let menu = openMenu();
  expect(within(menu).getAllByRole("menuitem").map(item => item.textContent)).toEqual(["Refresh status"]);
  expect(within(menu).queryByRole("separator")).not.toBeInTheDocument();
  fireEvent.keyDown(menu, { key: "Escape" });
  view.rerender(actions(workspace(), false, true));
  menu = openMenu();
  expect(within(menu).getByRole("menuitem", { name: "Refresh status" })).toHaveAttribute("aria-disabled", "true");
});

it("disables Stop all VMs when there are no VMs", () => {
  render(actions(workspace({ vms: [] })));
  expect(within(openMenu()).getByRole("menuitem", { name: "Stop all VMs" })).toHaveAttribute("aria-disabled", "true");
});

it("enumerates all stop-all impacts, cancels without mutation and confirms only explicitly", async () => {
  render(actions());
  let dialog = await openStopAll();
  const affected = within(dialog).getAllByRole("listitem");
  expect(affected).toHaveLength(3);
  expect(affected[0]).toHaveTextContent(/sibling-one · Running · Git save: pending.*sibling-one · generation 3/);
  expect(affected[1]).toHaveTextContent(/Primary VM · Running .*primary · generation 3/);
  expect(affected[2]).toHaveTextContent(/Stopped .*sibling-two · generation 3/);
  expect(dialog).toHaveTextContent(/a VM that can't stop keeps its server and may keep charging/);
  expect(workspaceOperation).not.toHaveBeenCalled();
  fireEvent.click(within(dialog).getByRole("button", { name: "Cancel stop all" }));
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  await waitFor(() => expect(screen.getByRole("button", { name: "Workspace actions" })).toHaveFocus());
  expect(workspaceOperation).not.toHaveBeenCalled();
  dialog = await openStopAll();
  fireEvent.click(within(dialog).getByRole("button", { name: "Confirm stop all" }));
  await waitFor(() => expect(workspaceOperation).toHaveBeenCalledExactlyOnceWith("workspace", "org-a", "stop-all"));
  await waitFor(() => expect(refreshAfterMutation).toHaveBeenCalledExactlyOnceWith(workspace()));
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
});

it("keeps the confirmation open with the error when stop all is rejected", async () => {
  vi.mocked(workspaceOperation).mockRejectedValueOnce(new Error("Provider unavailable"));
  render(actions());
  const dialog = await openStopAll();
  fireEvent.click(within(dialog).getByRole("button", { name: "Confirm stop all" }));
  expect(await within(dialog).findByRole("alert")).toHaveTextContent("Provider unavailable");
  expect(refreshAfterMutation).not.toHaveBeenCalled();
});

it("closes a stop-all confirmation when a VM generation changes and when management access is revoked", async () => {
  const view = render(actions());
  await openStopAll();
  const changed = workspace({ vms: [vm("primary", { kind: "primary", generation: 4 })] });
  view.rerender(actions(changed));
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  expect(workspaceOperation).not.toHaveBeenCalled();
  const dialog = await openStopAll();
  expect(dialog).toHaveTextContent("generation 4");
  view.rerender(actions(changed, false));
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  expect(within(openMenu()).queryByRole("menuitem", { name: "Stop all VMs" })).not.toBeInTheDocument();
  expect(workspaceOperation).not.toHaveBeenCalled();
});

it("places a destructive Delete workspace last, below a separator after Stop all VMs, and disables it while VMs run", () => {
  render(actions());
  const menu = openMenu();
  const remove = within(menu).getByRole("menuitem", { name: "Delete workspace" });
  const separator = within(menu).getByRole("separator");
  expect(separator.previousElementSibling).toBe(within(menu).getByRole("menuitem", { name: "Stop all VMs" }));
  expect(separator.nextElementSibling).toBe(remove);
  expect(remove.nextElementSibling).toBeNull();
  expect(remove).toHaveClass("text-destructive");
  expect(remove).toHaveAttribute("aria-disabled", "true");
  fireEvent.click(remove);
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
});

it("opens the existing delete confirmation once every VM is stopped and deletes only after the name is typed", async () => {
  vi.mocked(deleteWorkspace).mockResolvedValue(stoppedWorkspace({ volumeStatus: "deleting" }));
  render(actions(stoppedWorkspace()));
  const remove = within(openMenu()).getByRole("menuitem", { name: "Delete workspace" });
  expect(remove).not.toHaveAttribute("aria-disabled");
  fireEvent.click(remove);
  const dialog = await screen.findByRole("dialog", { name: "Delete Coding permanently?" });
  const confirm = within(dialog).getByRole("button", { name: "Delete permanently" });
  expect(confirm).toBeDisabled();
  fireEvent.change(within(dialog).getByLabelText(/Type Coding to confirm/), { target: { value: "Coding" } });
  fireEvent.click(confirm);
  await waitFor(() => expect(deleteWorkspace).toHaveBeenCalledExactlyOnceWith("workspace", "org-a"));
  await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
  expect(refreshAfterMutation).toHaveBeenCalledTimes(1);
  expect(workspaceOperation).not.toHaveBeenCalled();
  await waitFor(() => expect(screen.getByRole("button", { name: "Workspace actions" })).toHaveFocus());
});

it("cancels the delete confirmation without deleting", async () => {
  render(actions(stoppedWorkspace()));
  fireEvent.click(within(openMenu()).getByRole("menuitem", { name: "Delete workspace" }));
  const dialog = await screen.findByRole("dialog", { name: "Delete Coding permanently?" });
  fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
  await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
  expect(deleteWorkspace).not.toHaveBeenCalled();
});

it("allows deletion of a stopped retained local primary only after separate name confirmation", async () => {
  const item = stoppedWorkspace({ storageLayout: 3, volumeSizeGb: 0, estimatedMonthlyStorage: 0,
    vms: [vm("primary", { kind: "primary", ...stopped, computeReserved: true }), vm("sibling-one", stopped)] });
  vi.mocked(deleteWorkspace).mockResolvedValue({ ...item, phase: "deleting" });
  render(actions(item));
  const remove = within(openMenu()).getByRole("menuitem", { name: "Delete workspace" });
  expect(remove).not.toHaveAttribute("aria-disabled");
  fireEvent.click(remove);
  const dialog = await screen.findByRole("dialog", { name: "Delete Coding permanently?" });
  expect(dialog).toHaveTextContent("destroys the retained VPS and its local disk, the only copy");
  const confirm = within(dialog).getByRole("button", { name: "Delete permanently" });
  expect(confirm).toBeDisabled();
  expect(deleteWorkspace).not.toHaveBeenCalled();
  fireEvent.change(within(dialog).getByLabelText(/Type Coding to confirm/), { target: { value: "wrong name" } });
  expect(confirm).toBeDisabled();
  fireEvent.change(within(dialog).getByLabelText(/Type Coding to confirm/), { target: { value: "Coding" } });
  fireEvent.click(confirm);
  await waitFor(() => expect(deleteWorkspace).toHaveBeenCalledExactlyOnceWith("workspace", "org-a"));
  expect(workspaceOperation).not.toHaveBeenCalled();
});

it("preserves running, draining, ephemeral compute and volume-backed deletion guards", () => {
  const primary = vm("primary", { kind: "primary", ...stopped, computeReserved: true });
  expect(workspaceDeleteAvailable([primary], false, false, 3)).toBe(true);
  expect(workspaceDeleteAvailable([primary], false, true, 3)).toBe(false);
  expect(workspaceDeleteAvailable([primary], false, false, 1)).toBe(false);
  expect(workspaceDeleteAvailable([primary], false, false, 2)).toBe(false);
  expect(workspaceDeleteAvailable([{ ...primary, phase: "draining" }], false, false, 3)).toBe(false);
  expect(workspaceDeleteAvailable([{ ...primary, desiredState: "running" }], false, false, 3)).toBe(false);
  expect(workspaceDeleteAvailable([primary, vm("sibling", { ...stopped, computeReserved: true })], false, false, 3)).toBe(false);
  expect(workspaceDeleteAvailable([primary, vm("sibling", { ...stopped, phase: "awaiting_git_save" })], false, false, 3)).toBe(false);
});

it("recognizes local-only permanent deletion phases without a volume status", () => {
  const item = stoppedWorkspace({ storageLayout: 3, volumeStatus: null });
  expect(permanentDeletion(item)).toBeNull();
  expect(permanentDeletion({ ...item, phase: "deleting" })).toBe("deleting");
  expect(permanentDeletion({ ...item, phase: "delete_failed" })).toBe("failed");
  expect(permanentDeletion({ ...item, phase: "deleted" })).toBe("deleted");
  expect(permanentDeletion({ ...item, storageLayout: 1, phase: "deleting" })).toBeNull();
});

it("discloses stopped local compute billing before stop-all without deleting anything", async () => {
  render(actions(workspace({ storageLayout: 3 })));
  const dialog = await openStopAll();
  expect(dialog).toHaveTextContent("compute billing continues while stopped");
  expect(dialog).toHaveTextContent("Only separately confirmed Delete destroys the VPS and disk");
  fireEvent.click(within(dialog).getByRole("button", { name: "Confirm stop all" }));
  await waitFor(() => expect(workspaceOperation).toHaveBeenCalledExactlyOnceWith("workspace", "org-a", "stop-all"));
  expect(deleteWorkspace).not.toHaveBeenCalled();
});

it("follows the existing deletion rules for failed, in-progress and completed deletions", () => {
  const failed = stoppedWorkspace({ volumeStatus: "deleting", vms: [vm("primary", { kind: "primary", ...stopped, phase: "delete_failed" })] });
  const view = render(actions(failed, false, false, true));
  let menu = openMenu();
  expect(within(menu).getAllByRole("menuitem").map(item => item.textContent)).toEqual(["Refresh status", "Delete workspace"]);
  expect(within(menu).getByRole("menuitem", { name: "Delete workspace" })).not.toHaveAttribute("aria-disabled");
  fireEvent.keyDown(menu, { key: "Escape" });
  view.rerender(actions(stoppedWorkspace({ volumeStatus: "deleting" }), false, false, true));
  menu = openMenu();
  expect(within(menu).getByRole("menuitem", { name: "Delete workspace" })).toHaveAttribute("aria-disabled", "true");
  fireEvent.keyDown(menu, { key: "Escape" });
  view.rerender(actions(stoppedWorkspace({ volumeStatus: "deleted" }), false, false, true));
  menu = openMenu();
  expect(within(menu).getAllByRole("menuitem").map(item => item.textContent)).toEqual(["Refresh status"]);
});
