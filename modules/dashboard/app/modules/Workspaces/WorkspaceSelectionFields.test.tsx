import { useState } from "react";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { getWorkspaceSelections, type WorkspaceSelectionOption, type WorkspaceSelections } from "@/api/workspacesApi";
import { WorkspaceSelectionFields, type WorkspaceSelection } from "./WorkspaceSelectionFields";

vi.mock("@/api/workspacesApi", () => ({ getWorkspaceSelections: vi.fn() }));
const choices: WorkspaceSelectionOption[] = [
  { imageId: "image-one", imageName: "Ubuntu · Coding tools", profile: "Standard", planId: "plan-one", planName: "Dev small", providerAccountName: "Team Hetzner", region: "fsn1", sku: "cx23",
    agents: [{ id: "claude", name: "Claude Code", version: "2.1.328" }] },
  { imageId: "image-one", imageName: "Ubuntu · Coding tools", profile: "Heavy", planId: "plan-two", planName: "Dev large", providerAccountName: "Team Hetzner", region: "fsn1", sku: "cx43" },
  { imageId: "image-two", imageName: "Debian · Tools", profile: "Heavy", planId: "plan-two", planName: "Dev large", providerAccountName: "Team Hetzner", region: "fsn1", sku: "cx43" },
];
const selected = { imageId: "image-one", profile: "Standard", planId: "plan-one" };

function Fields({ organizationId = "org-one", workspaceId, initial = selected, disabled = false, onReadyChange }: {
  organizationId?: string; workspaceId?: string; initial?: WorkspaceSelection; disabled?: boolean; onReadyChange?: (ready: boolean) => void;
}) {
  const [value, onChange] = useState(initial);
  return <WorkspaceSelectionFields {...{ organizationId, workspaceId, value, onChange, disabled, onReadyChange }} />;
}

async function choose(label: string, optionName: string | RegExp) {
  fireEvent.click(screen.getByRole("combobox", { name: label }));
  fireEvent.click(await screen.findByRole("option", { name: optionName }));
}

describe("WorkspaceSelectionFields", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    vi.mocked(getWorkspaceSelections).mockResolvedValue({ available: true, options: choices });
  });
  afterEach(cleanup);

  it("keeps plan choices concise, puts catalog specifics in Details, and clears incompatible selections", async () => {
    render(<Fields />);
    expect(await screen.findByRole("combobox", { name: "Image" })).toHaveTextContent("Ubuntu · Coding tools");
    expect(screen.getByRole("combobox", { name: "Plan" })).toHaveTextContent("Dev small · fsn1");
    expect(screen.queryByText("Agents: Claude Code 2.1.328")).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    expect(screen.getByText("Team Hetzner")).toBeInTheDocument();
    expect(screen.getByText("image-one · plan-one")).toBeInTheDocument();
    expect(screen.getByText("Unavailable")).toBeInTheDocument();
    expect(screen.getByText("cx23")).toBeInTheDocument();
    expect(screen.getByText("Claude Code 2.1.328")).toBeInTheDocument();
    await choose("Size", "Heavy");
    expect(screen.getByRole("combobox", { name: "Plan" })).toHaveTextContent("Select plan");
    await choose("Plan", "Dev large · fsn1");
    await choose("Image", "Debian · Tools");
    expect(screen.getByRole("combobox", { name: "Size" })).toHaveTextContent("Heavy");
    expect(screen.getByRole("combobox", { name: "Plan" })).toHaveTextContent("Dev large · fsn1");
    await choose("Image", "Ubuntu · Coding tools");
    await choose("Size", "Standard");
    await choose("Plan", "Dev small · fsn1");
    await choose("Image", "Debian · Tools");
    expect(screen.getByRole("combobox", { name: "Size" })).toHaveTextContent("Select size");
    expect(screen.getByRole("combobox", { name: "Plan" })).toHaveTextContent("Select plan");
  });

  it("keeps selection controls labeled, required, and keyboard-operable", async () => {
    let resolveCatalog!: (result: WorkspaceSelections) => void;
    vi.mocked(getWorkspaceSelections).mockImplementationOnce(() => new Promise(resolve => { resolveCatalog = resolve; }));
    render(<Fields initial={{ imageId: "", profile: "Standard", planId: "" }} />);
    const image = screen.getByRole("combobox", { name: "Image" });
    expect(image).toHaveAttribute("aria-required", "true");
    expect(image).toBeDisabled();
    resolveCatalog({ available: true, options: choices });
    await waitFor(() => expect(image).toBeEnabled());
    image.focus();
    fireEvent.keyDown(image, { key: "ArrowDown" });
    const choice = await screen.findByRole("option", { name: "Ubuntu · Coding tools" });
    fireEvent.keyDown(choice, { key: "Enter" });
    await waitFor(() => expect(image).toHaveTextContent("Ubuntu · Coding tools"));
  });

  it("reports loading, retries failures, and clears stale eligibility after a refresh", async () => {
    const onReadyChange = vi.fn();
    render(<Fields onReadyChange={onReadyChange} />);
    expect(screen.getByRole("status")).toHaveTextContent("Loading");
    await waitFor(() => expect(onReadyChange).toHaveBeenLastCalledWith(true));
    vi.mocked(getWorkspaceSelections).mockRejectedValueOnce(new Error("Service unavailable"));
    fireEvent.click(screen.getByRole("button", { name: "Reload options" }));
    expect(onReadyChange).toHaveBeenLastCalledWith(false);
    expect(await screen.findByRole("alert")).toHaveTextContent("Service unavailable");
    vi.mocked(getWorkspaceSelections).mockResolvedValueOnce({ available: true, options: [choices[1]] });
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));
    await waitFor(() => expect(screen.getByRole("combobox", { name: "Size" })).toHaveTextContent("Select size"));
    expect(screen.getByRole("combobox", { name: "Plan" })).toHaveTextContent("Select plan");
    expect(onReadyChange).toHaveBeenLastCalledWith(false);
  });

  it("distinguishes disabled provisioning from no compatible choices", async () => {
    vi.mocked(getWorkspaceSelections).mockResolvedValueOnce({ available: false, unavailableReason: "Ask an operator to enable workspaces.", options: [] });
    render(<Fields />);
    expect(await screen.findByText("Ask an operator to enable workspaces.")).toBeInTheDocument();
    expect(screen.getByLabelText("Image")).toBeDisabled();
    vi.mocked(getWorkspaceSelections).mockResolvedValueOnce({ available: true, options: [] });
    fireEvent.click(screen.getByRole("button", { name: "Reload options" }));
    expect(await screen.findByText(/No matching options/)).toBeInTheDocument();
    vi.mocked(getWorkspaceSelections).mockResolvedValueOnce({ available: true, options: [], missingConfiguration: "Add a provider account." });
    fireEvent.click(screen.getByRole("button", { name: "Reload options" }));
    expect(await screen.findByText("Add a provider account.")).toBeInTheDocument();
  });

  it("explains enabled plans excluded by the current workspace policy", async () => {
    vi.mocked(getWorkspaceSelections).mockResolvedValueOnce({
      available: true,
      options: choices,
      unavailablePlans: [{
        planId: "plan-three", planName: "Helsinki CPX32", providerAccountName: "Team Hetzner",
        region: "fsn1", sku: "cpx32", reason: "Add this plan to an allowed profile.",
      }],
    });
    render(<Fields />);
    fireEvent.click(await screen.findByRole("button", { name: "Unavailable plans (1)" }));
    expect(screen.getByText("Helsinki CPX32 · Team Hetzner · fsn1 · cpx32")).toBeInTheDocument();
    expect(screen.getByText("Add this plan to an allowed profile.")).toBeInTheDocument();
  });

  it("ignores an old organization's response and scopes workspace eligibility", async () => {
    let resolveOld!: (result: WorkspaceSelections) => void;
    vi.mocked(getWorkspaceSelections).mockImplementationOnce(() => new Promise(resolve => { resolveOld = resolve; }));
    const view = render(<Fields organizationId="old-org" workspaceId="workspace-one" />);
    view.rerender(<Fields organizationId="new-org" workspaceId="workspace-two" />);
    await screen.findByRole("combobox", { name: "Image" });
    expect(getWorkspaceSelections).toHaveBeenLastCalledWith("new-org", "workspace-two", expect.any(AbortSignal));
    resolveOld({ available: false, unavailableReason: "Old disabled state", options: [] });
    await waitFor(() => expect(screen.queryByText("Old disabled state")).not.toBeInTheDocument());
    expect(screen.getByRole("combobox", { name: "Image" })).toHaveTextContent("Ubuntu · Coding tools");
  });

  it("locks all controls while an operation is pending", async () => {
    render(<Fields disabled />);
    await screen.findByRole("combobox", { name: "Image" });
    for (const control of screen.getAllByRole("combobox")) expect(control).toBeDisabled();
    expect(screen.getByRole("button", { name: "Reload options" })).toBeDisabled();
  });
});
