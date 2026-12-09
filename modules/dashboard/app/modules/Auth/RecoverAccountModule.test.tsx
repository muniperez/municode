import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { RecoverAccountModule } from "./RecoverAccountModule";
import { redeemRecoveryCode } from "../../api/recoveryApi";
import { ApiError } from "../../models/controlPlane";

vi.mock("../../api/recoveryApi", async (original) => ({
  ...await original<typeof import("../../api/recoveryApi")>(),
  redeemRecoveryCode: vi.fn()
}));
afterEach(() => { cleanup(); vi.clearAllMocks(); });

function mount() {
  render(<MemoryRouter initialEntries={["/recover"]}>
    <Routes>
      <Route path="/recover" element={<RecoverAccountModule />} />
      <Route path="/sign-in" element={<p>Sign in page</p>} />
    </Routes>
  </MemoryRouter>);
}

function fill(code = "abcde fghjk mnpqr stvwx") {
  fireEvent.change(screen.getByLabelText("Email"), { target: { value: "owner@example.test" } });
  fireEvent.change(screen.getByLabelText("Recovery code"), { target: { value: code } });
  fireEvent.change(screen.getByLabelText("New password"), { target: { value: "new-synthetic-password" } });
  fireEvent.click(screen.getByRole("button", { name: "Reset password" }));
}

describe("recover account", () => {
  it("resets the password and shows the replacement code before sign in", async () => {
    vi.mocked(redeemRecoveryCode).mockResolvedValue("ZZZZZ-YYYYY-XXXXX-WWWWW");
    mount();
    fill();
    expect(await screen.findByTestId("recovery-code")).toHaveTextContent("ZZZZZ-YYYYY-XXXXX-WWWWW");
    expect(redeemRecoveryCode).toHaveBeenCalledWith({
      email: "owner@example.test", recoveryCode: "abcde fghjk mnpqr stvwx", password: "new-synthetic-password"
    });
    expect(document.body.textContent).not.toContain("new-synthetic-password");
    fireEvent.click(screen.getByLabelText("I saved my recovery code"));
    fireEvent.click(screen.getByRole("button", { name: "Continue to sign in" }));
    expect(await screen.findByText("Sign in page")).toBeInTheDocument();
  });

  it("reports an invalid code without revealing which field was wrong", async () => {
    vi.mocked(redeemRecoveryCode).mockRejectedValue(new ApiError(400, { code: "recovery_code_invalid", message: "x", details: [] }));
    mount();
    fill();
    expect(await screen.findByRole("alert")).toHaveTextContent("The email or recovery code is not valid.");
    expect(screen.getByLabelText("Recovery code")).toHaveValue("abcde fghjk mnpqr stvwx");
  });
});
