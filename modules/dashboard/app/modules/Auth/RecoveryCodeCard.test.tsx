import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import { RecoveryCodeCard } from "./RecoveryCodeCard";
import { getRecoveryCodeStatus, regenerateRecoveryCode } from "../../api/recoveryApi";
import { ApiError } from "../../models/controlPlane";

vi.mock("../../api/recoveryApi", async (original) => ({
  ...await original<typeof import("../../api/recoveryApi")>(),
  getRecoveryCodeStatus: vi.fn(),
  regenerateRecoveryCode: vi.fn()
}));
vi.mock("./AccountFlowForm", () => ({
  AccountFlowForm: ({ onComplete }: { onComplete: () => void }) => <button onClick={onComplete}>Confirm identity</button>
}));
afterEach(() => { cleanup(); vi.clearAllMocks(); });

describe("recovery code settings", () => {
  it("asks for a fresh sign-in before generating a replacement code", async () => {
    vi.mocked(getRecoveryCodeStatus).mockResolvedValue({ configured: true, createdAt: "2026-12-08T10:00:00Z" });
    vi.mocked(regenerateRecoveryCode)
      .mockRejectedValueOnce(new ApiError(403, { code: "reauthentication_required", message: "x", details: [] }))
      .mockResolvedValueOnce("ABCDE-FGHJK-MNPQR-STVWX");
    render(<MemoryRouter><RecoveryCodeCard /></MemoryRouter>);
    fireEvent.click(await screen.findByRole("button", { name: "Generate new code" }));
    fireEvent.click(await screen.findByRole("button", { name: "Confirm identity" }));
    expect(await screen.findByTestId("recovery-code")).toHaveTextContent("ABCDE-FGHJK-MNPQR-STVWX");
    expect(regenerateRecoveryCode).toHaveBeenCalledTimes(2);
    fireEvent.click(screen.getByLabelText("I saved my recovery code"));
    fireEvent.click(screen.getByRole("button", { name: "Done" }));
    expect(screen.queryByTestId("recovery-code")).not.toBeInTheDocument();
    expect(getRecoveryCodeStatus).toHaveBeenCalledTimes(2);
  });

  it("offers a first code when none is configured", async () => {
    vi.mocked(getRecoveryCodeStatus).mockResolvedValue({ configured: false });
    render(<MemoryRouter><RecoveryCodeCard /></MemoryRouter>);
    expect(await screen.findByRole("button", { name: "Generate recovery code" })).toBeEnabled();
    expect(screen.getByText(/No recovery code yet/)).toBeInTheDocument();
  });
});
