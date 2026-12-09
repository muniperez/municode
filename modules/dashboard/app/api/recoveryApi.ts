import { apiRequest } from "./apiClient";
import { ApiError } from "../models/controlPlane";

export type RecoveryCodeStatus = { configured: boolean; createdAt?: string | null };
type RecoveryCodeResponse = { recoveryCode: string };

export const getRecoveryCodeStatus = (signal?: AbortSignal) =>
  apiRequest<RecoveryCodeStatus>("/api/account/recovery-code", { signal });

export async function regenerateRecoveryCode() {
  const result = await apiRequest<RecoveryCodeResponse>("/api/account/recovery-code", { method: "POST", notifyAuth: false });
  return result.recoveryCode;
}

export async function redeemRecoveryCode(request: { email: string; recoveryCode: string; password: string }) {
  const result = await apiRequest<RecoveryCodeResponse>("/api/account/recovery-code/redeem", {
    method: "POST", body: request, browserFlow: true, notifyAuth: false
  });
  return result.recoveryCode;
}

export function recoveryErrorMessage(error: unknown) {
  if (error instanceof ApiError) {
    switch (error.code) {
      case "recovery_code_invalid": return "The email or recovery code is not valid.";
      case "recovery_password_invalid": return "Choose a password with at least 8 characters.";
      case "recovery_rate_limited": return "Too many attempts. Wait a minute before trying again.";
      case "reauthentication_required": return "Confirm it's you before generating a new recovery code.";
      case "recovery_request_invalid": return "Check your details and try again.";
      case "csrf_invalid":
      case "setup_https_required": return "Open the configured HTTPS dashboard.";
    }
  }
  return "Account recovery is unavailable. Try again later.";
}
