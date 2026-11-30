import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  createDevelopmentWorkspace,
  getWorkspaceSelections,
  mutateDevelopmentWorkspace,
  workspaceOperation,
  type WorkspaceSelectionOption,
} from "@/api/workspacesApi";
import { ApiError, type DevelopmentWorkspace } from "@/models/controlPlane";
import { CreateWorkspaceDialog } from "./CreateWorkspaceDialog";

vi.mock("@/api/workspacesApi", () => ({
  createDevelopmentWorkspace: vi.fn(),
  getWorkspaceSelections: vi.fn(),
  mutateDevelopmentWorkspace: vi.fn(),
  workspaceOperation: vi.fn(),
}));
const workspace = { id: "created-workspace", name: "API sandbox", desiredState: "stopped" } as DevelopmentWorkspace;
const props = { organizationId: "org-one", onCreated: vi.fn(), canManage: true };
const standard: WorkspaceSelectionOption = {
  imageId: "connect-one", imageName: "Muni T3 with Connect", profile: "standard", planId: "plan-one", planName: "Dev small",
  providerAccountName: "Team Hetzner", region: "fsn1", sku: "cx23", cpuCount: 2, memoryGiB: 8, computeHourlyRate: 0.05,
};
const large: WorkspaceSelectionOption = { ...standard, profile: "large", planId: "plan-two", planName: "Dev large", cpuCount: 4, memoryGiB: 16, computeHourlyRate: 0.1 };
const catalog = (options: WorkspaceSelectionOption[]) => ({ available: true, options, currency: "USD", volumeMonthlyRatePerGb: 0.05 });
const submitButton = () => screen.getByRole("button", { name: "Create workspace" });

async function chooseOption(optionName: string | RegExp) {
  fireEvent.click(screen.getByRole("combobox", { name: "Size and location" }));
  fireEvent.click(await screen.findByRole("option", { name: optionName }));
}

async function open() {
  fireEvent.click(screen.getByRole("button", { name: "Create workspace" }));
  await waitFor(() => expect(screen.queryByText("Loading options…")).not.toBeInTheDocument());
}

describe("CreateWorkspaceDialog", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    sessionStorage.clear();
    vi.mocked(getWorkspaceSelections).mockResolvedValue(catalog([standard]));
    vi.mocked(createDevelopmentWorkspace).mockResolvedValue(workspace);
  });
  afterEach(() => { cleanup(); vi.restoreAllMocks(); });

  it("does not offer creation or request eligibility to read-only users", () => {
    render(<CreateWorkspaceDialog {...props} canManage={false} />);
    expect(screen.queryByRole("button")).not.toBeInTheDocument();
    expect(getWorkspaceSelections).not.toHaveBeenCalled();
  });

  it("defaults to a local-only disk and keeps the billing and data-loss consequence visible", async () => {
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    expect(getWorkspaceSelections).toHaveBeenCalledWith("org-one", undefined, expect.any(AbortSignal));
    expect(screen.getByText("Its primary VM starts automatically after you create it.")).toBeInTheDocument();
    expect(screen.queryByRole("combobox")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Refresh/ })).not.toBeInTheDocument();
    const summary = screen.getByRole("region", { name: "Summary" });
    expect(summary).toHaveTextContent("standard · Dev small · fsn1");
    expect(summary).toHaveTextContent("Local VM disk included in the compute price");
    expect(summary).toHaveTextContent("Compute stays billed while stopped; provider deletion or replacement loses local data.");
    expect(screen.getByRole("group", { name: "Projected monthly cost" })).toHaveTextContent("$36.00");
    expect(screen.getByRole("button", { name: "Cancel" })).toBeVisible();
    expect(submitButton()).toBeVisible();
    expect(submitButton()).toBeDisabled();
    fireEvent.click(screen.getByRole("button", { name: "Setup details" }));
    expect(summary).toHaveTextContent("standard · 2 vCPU, 8 GB RAM");
    expect(summary).toHaveTextContent("Muni T3 with Connect");
    const estimate = screen.getByRole("group", { name: "Projected monthly cost" });
    expect(estimate).toHaveTextContent("Estimated monthly total: $36.00 if the VM is allocated for a full month");
    fireEvent.click(within(estimate).getByRole("button", { name: "Cost details" }));
    expect(estimate).toHaveTextContent("VM rate$0.05/hour");
    expect(estimate).toHaveTextContent("StorageIncluded in VM price · no separate storage charge");
    expect(estimate).toHaveTextContent("never blocks creating or starting a VM");
    expect(screen.queryByLabelText("Storage (GB)")).not.toBeInTheDocument();
    expect(createDevelopmentWorkspace).not.toHaveBeenCalled();
    expect(submitButton()).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    fireEvent.click(submitButton());
    await waitFor(() => expect(props.onCreated).toHaveBeenCalledWith(workspace));
    expect(createDevelopmentWorkspace).toHaveBeenCalledWith({ organizationId: "org-one", name: "API sandbox", imageId: "connect-one",
      profile: "standard", planId: "plan-one", volumeSizeGb: 0, startPrimaryVm: true, idempotencyKey: expect.any(String) });
    expect(createDevelopmentWorkspace).toHaveBeenCalledTimes(1);
    expect(mutateDevelopmentWorkspace).not.toHaveBeenCalled();
    expect(workspaceOperation).not.toHaveBeenCalled();
  });

  it("preselects the single configured default among several options", async () => {
    vi.mocked(getWorkspaceSelections).mockResolvedValue(catalog([standard, { ...large, isDefault: true }]));
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    expect(screen.queryByRole("combobox")).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Setup details" }));
    expect(screen.getByRole("region", { name: "Summary" })).toHaveTextContent("large · 4 vCPU, 16 GB RAM");
  });

  it("explains why enabled plans are unavailable while other plans remain selectable", async () => {
    vi.mocked(getWorkspaceSelections).mockResolvedValue({
      ...catalog([standard]),
      unavailablePlans: [{
        planId: "hetzner-plan", planName: "Helsinki CPX32", providerAccountName: "Team Hetzner",
        region: "fsn1", sku: "cpx32", reason: "Stock Ubuntu needs a positive numeric provider image ID.",
      }],
    });
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.click(screen.getByRole("button", { name: "Unavailable plans (1)" }));
    expect(screen.getByText("Helsinki CPX32 · Team Hetzner · fsn1 · cpx32")).toBeInTheDocument();
    expect(screen.getByText("Stock Ubuntu needs a positive numeric provider image ID.")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Summary" })).toHaveTextContent("standard · Dev small · fsn1");
  });

  it.each([
    { hourly: 0, storageRate: 0.05, storage: "$1.00", total: "$1.00" },
    { hourly: 1000, storageRate: 50, storage: "$1,000.00", total: "$721,000.00" },
  ])("keeps a $total monthly projection informational and allows automatic startup", async ({ hourly, storageRate, storage, total }) => {
    vi.mocked(getWorkspaceSelections).mockResolvedValue({
      ...catalog([{ ...standard, computeHourlyRate: hourly }]), volumeMonthlyRatePerGb: storageRate,
    });
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.click(screen.getByRole("button", { name: "Customize" }));
    fireEvent.click(screen.getByRole("checkbox", { name: "Use external storage" }));
    fireEvent.click(screen.getByRole("button", { name: "Cost details" }));
    const estimate = screen.getByRole("group", { name: "Projected monthly cost" });
    expect(estimate).toHaveTextContent(`Storage${storage}/month`);
    expect(estimate).toHaveTextContent(`Monthly projection${total} for 720 hours`);
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    expect(submitButton()).toBeEnabled();
    fireEvent.click(submitButton());
    await waitFor(() => expect(props.onCreated).toHaveBeenCalledWith(workspace));
    expect(createDevelopmentWorkspace).toHaveBeenCalledWith(expect.objectContaining({ startPrimaryVm: true }));
  });

  it("asks for a choice inline when several options have no default, and allows customization", async () => {
    vi.mocked(getWorkspaceSelections).mockResolvedValue(catalog([standard, large]));
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    expect(screen.getByText(/There's no default/)).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Summary" })).not.toBeInTheDocument();
    expect(submitButton()).toBeDisabled();
    await chooseOption(/large/);
    fireEvent.click(screen.getByRole("button", { name: "Customize" }));
    expect(screen.getByRole("button", { name: "Customize" })).toHaveAttribute("aria-expanded", "true");
    fireEvent.click(screen.getByRole("checkbox", { name: "Use external storage" }));
    for (const size of ["", "9", "10001", "10.5"]) {
      fireEvent.change(screen.getByLabelText("Storage (GB)"), { target: { value: size } });
      expect(submitButton()).toBeDisabled();
    }
    fireEvent.change(screen.getByLabelText("Storage (GB)"), { target: { value: "40" } });
    fireEvent.click(screen.getByRole("button", { name: "Cost details" }));
    const estimate = screen.getByRole("group", { name: "Projected monthly cost" });
    expect(estimate).toHaveTextContent("Storage$2.00/month");
    expect(estimate).toHaveTextContent("Monthly projection$74.00 for 720 hours");
    fireEvent.click(submitButton());
    await waitFor(() => expect(createDevelopmentWorkspace).toHaveBeenCalledWith(expect.objectContaining({ planId: "plan-two", volumeSizeGb: 40, externalStorage: true })));
  });

  it("ignores an invalid external size after opting out", async () => {
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    fireEvent.click(screen.getByRole("button", { name: "Cost details" }));
    expect(screen.getByRole("group", { name: "Projected monthly cost" })).toHaveTextContent("$36.00");
    fireEvent.click(screen.getByRole("button", { name: "Customize" }));
    const optIn = screen.getByRole("checkbox", { name: "Use external storage" });
    fireEvent.click(optIn);
    fireEvent.change(screen.getByLabelText("Storage (GB)"), { target: { value: "" } });
    expect(submitButton()).toBeDisabled();
    fireEvent.click(optIn);
    expect(submitButton()).toBeEnabled();
    fireEvent.click(submitButton());
    await waitFor(() => expect(createDevelopmentWorkspace).toHaveBeenCalledWith(expect.objectContaining({ volumeSizeGb: 0 })));
    expect(vi.mocked(createDevelopmentWorkspace).mock.calls[0][0]).not.toHaveProperty("externalStorage");
  });

  it.each([undefined, 0])("allows local compute estimates but disables external opt-in when its price is %s", async rate => {
    vi.mocked(getWorkspaceSelections).mockResolvedValue({
      available: true, options: [standard], currency: "USD", volumeMonthlyRatePerGb: rate,
    });
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    fireEvent.click(screen.getByRole("button", { name: "Cost details" }));
    expect(screen.getByRole("group", { name: "Projected monthly cost" })).toHaveTextContent("$36.00");
    fireEvent.click(screen.getByRole("button", { name: "Customize" }));
    expect(screen.getByRole("checkbox", { name: "Use external storage" })).toBeDisabled();
    expect(screen.getByText(/External storage is unavailable because volume pricing is missing or zero/)).toBeInTheDocument();
    expect(submitButton()).toBeEnabled();
    fireEvent.click(submitButton());
    await waitFor(() => expect(createDevelopmentWorkspace).toHaveBeenCalledWith(expect.objectContaining({ volumeSizeGb: 0 })));
    expect(vi.mocked(createDevelopmentWorkspace).mock.calls[0][0]).not.toHaveProperty("externalStorage");
  });

  it("validates names and resets entries on cancel", async () => {
    render(<CreateWorkspaceDialog {...props} />);
    const trigger = screen.getByRole("button", { name: "Create workspace" });
    await open();
    for (const name of ["   ", "a".repeat(129), "bad\u0007name"]) {
      fireEvent.change(screen.getByLabelText("Name"), { target: { value: name } });
      expect(submitButton()).toBeDisabled();
      fireEvent.submit(screen.getByRole("form", { name: "Create workspace" }));
    }
    expect(createDevelopmentWorkspace).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
    fireEvent.click(trigger);
    expect(screen.getByLabelText("Name")).toHaveValue("");
  });

  it("explains load failures, keeps the name, and retries", async () => {
    vi.mocked(getWorkspaceSelections).mockRejectedValueOnce(new Error("Network down."));
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    expect(screen.getByRole("alert")).toHaveTextContent("Couldn't load the available options");
    expect(submitButton()).toBeDisabled();
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));
    await screen.findByRole("region", { name: "Summary" });
    expect(screen.getByLabelText("Name")).toHaveValue("API sandbox");
    expect(submitButton()).toBeEnabled();
  });

  it("explains when creation is unavailable or nothing is approved", async () => {
    vi.mocked(getWorkspaceSelections).mockResolvedValueOnce({ available: false, unavailableReason: "Pricing is stale.", options: [] });
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    expect(screen.getByText(/You can't create workspaces right now. Pricing is stale./)).toBeInTheDocument();
    cleanup();
    vi.mocked(getWorkspaceSelections).mockResolvedValueOnce(catalog([]));
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    expect(screen.getByText(/No approved setup is available/)).toBeInTheDocument();
    expect(submitButton()).toBeDisabled();
    cleanup();
    vi.mocked(getWorkspaceSelections).mockResolvedValueOnce({ ...catalog([]), missingConfiguration: "Add a provider account." });
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    expect(screen.getByText("Add a provider account.")).toBeInTheDocument();
    expect(screen.queryByText(/No approved setup is available/)).not.toBeInTheDocument();
  });

  it("keeps entries and the idempotency key after an ambiguous failure and prevents duplicate submission", async () => {
    let reject!: (reason: Error) => void;
    vi.mocked(createDevelopmentWorkspace).mockImplementationOnce(() => new Promise((_, fail) => { reject = fail; }));
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    const form = screen.getByRole("form", { name: "Create workspace" });
    fireEvent.submit(form);
    fireEvent.submit(form);
    expect(createDevelopmentWorkspace).toHaveBeenCalledTimes(1);
    expect(screen.getByRole("button", { name: "Creating…" })).toBeDisabled();
    reject(new Error("Connection interrupted; result unknown."));
    expect(await screen.findByRole("alert")).toHaveTextContent("result unknown");
    expect(screen.getByLabelText("Name")).toHaveValue("API sandbox");
    fireEvent.submit(form);
    await waitFor(() => expect(props.onCreated).toHaveBeenCalledWith(workspace));
    const calls = vi.mocked(createDevelopmentWorkspace).mock.calls;
    expect(calls[0][0]).toEqual(calls[1][0]);
  });

  it("reuses an uncertain create after cancel, remount or refresh instead of creating and starting another environment", async () => {
    vi.mocked(createDevelopmentWorkspace).mockRejectedValueOnce(new Error("Connection interrupted; result unknown."));
    const first = render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    fireEvent.click(submitButton());
    await screen.findByRole("alert");
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    first.unmount();

    render(<CreateWorkspaceDialog {...props} />);
    await open();
    expect(createDevelopmentWorkspace).toHaveBeenCalledTimes(1);
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    fireEvent.click(submitButton());
    await waitFor(() => expect(props.onCreated).toHaveBeenCalledWith(workspace));
    const calls = vi.mocked(createDevelopmentWorkspace).mock.calls;
    expect(calls[1][0]).toEqual(calls[0][0]);
  });

  it("keeps an in-flight create's key after unmount, even if its response arrives before the retry", async () => {
    let resolve!: (value: DevelopmentWorkspace) => void;
    vi.mocked(createDevelopmentWorkspace).mockImplementationOnce(() => new Promise(done => { resolve = done; }));
    const first = render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    fireEvent.click(submitButton());
    first.unmount();
    resolve(workspace);
    await waitFor(() => expect(props.onCreated).not.toHaveBeenCalled());

    render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    fireEvent.click(submitButton());
    await waitFor(() => expect(props.onCreated).toHaveBeenCalledWith(workspace));
    const calls = vi.mocked(createDevelopmentWorkspace).mock.calls;
    expect(calls[1][0]).toEqual(calls[0][0]);
  });

  it("does not send a create when browser storage cannot preserve a safe retry", async () => {
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => { throw new DOMException("Quota exceeded", "QuotaExceededError"); });
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    fireEvent.click(submitButton());
    expect(await screen.findByRole("alert")).toHaveTextContent("No create request was sent.");
    expect(createDevelopmentWorkspace).not.toHaveBeenCalled();
    expect(submitButton()).toBeEnabled();
  });

  it("separates changed requests while retaining uncertain retries and clears an acknowledged success", async () => {
    vi.mocked(createDevelopmentWorkspace)
      .mockRejectedValueOnce(new Error("Result unknown."))
      .mockRejectedValueOnce(new Error("Result unknown."));
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    const name = screen.getByLabelText("Name");
    fireEvent.change(name, { target: { value: "API sandbox" } });
    fireEvent.click(submitButton());
    await screen.findByRole("alert");
    fireEvent.change(name, { target: { value: "Different environment" } });
    fireEvent.click(submitButton());
    await screen.findByRole("alert");
    fireEvent.change(name, { target: { value: "API sandbox" } });
    fireEvent.click(submitButton());
    await waitFor(() => expect(props.onCreated).toHaveBeenCalledTimes(1));

    await open();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    fireEvent.click(submitButton());
    await waitFor(() => expect(props.onCreated).toHaveBeenCalledTimes(2));
    const calls = vi.mocked(createDevelopmentWorkspace).mock.calls;
    expect(calls[0][0].idempotencyKey).not.toEqual(calls[1][0].idempotencyKey);
    expect(calls[2][0]).toEqual(calls[0][0]);
    expect(calls[3][0].idempotencyKey).not.toEqual(calls[0][0].idempotencyKey);
  });

  it("reloads options after a stale-selection rejection and asks only for the stale choice", async () => {
    vi.mocked(getWorkspaceSelections).mockResolvedValueOnce(catalog([standard])).mockResolvedValueOnce(catalog([large, { ...large, planId: "plan-three", planName: "Dev other" }]));
    vi.mocked(createDevelopmentWorkspace).mockRejectedValueOnce(new ApiError(400, { code: "workspace_plan_invalid", message: "Plan is no longer approved.", details: [] }));
    render(<CreateWorkspaceDialog {...props} />);
    await open();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "API sandbox" } });
    fireEvent.click(submitButton());
    expect(await screen.findByText("Plan is no longer approved.")).toBeInTheDocument();
    expect(await screen.findByText(/no longer available. Choose another option/)).toBeInTheDocument();
    expect(getWorkspaceSelections).toHaveBeenCalledTimes(2);
    expect(screen.getByLabelText("Name")).toHaveValue("API sandbox");
    expect(screen.queryByLabelText("Storage (GB)")).not.toBeInTheDocument();
    expect(screen.getByRole("checkbox", { name: "Use external storage" })).not.toBeChecked();
    expect(submitButton()).toBeDisabled();
  });
});
