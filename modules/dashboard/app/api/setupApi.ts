import { apiRequest, apiUrl } from "./apiClient";
import { ApiError } from "../models/controlPlane";

export type SetupStatus = {
  state: "required" | "in_progress" | "ready" | "blocked";
  expiresAt?: string | null;
};

export type CompleteSetupRequest = {
  setupToken: string;
  email: string;
  password: string;
  displayName: string;
  organizationName: string;
  organizationSlug: string;
};

export type BootstrapResult = {
  installationId: string;
  operationId: string;
  state: string;
  userId?: string | null;
  organizationId?: string | null;
  completedAt?: string | null;
  recoveryCode?: string | null;
};

export async function getSetupStatus(signal?: AbortSignal) {
  const status = await apiRequest<SetupStatus>("/api/account/setup", { signal, notifyAuth: false });
  if (!["required", "in_progress", "ready", "blocked"].includes(status.state)) {
    throw new Error("Invalid setup state.");
  }
  return status;
}

export function completeSetup(request: CompleteSetupRequest) {
  if (new URL(apiUrl("/api/account/setup")).protocol !== "https:" || window.location.protocol !== "https:") {
    throw new Error("Setup requires HTTPS.");
  }
  return apiRequest<BootstrapResult>("/api/account/setup", {
    method: "POST", body: request, browserFlow: true, notifyAuth: false
  });
}

export function setupErrorMessage(error: unknown) {
  if (error instanceof ApiError) {
    switch (error.code) {
      case "setup_token_invalid": return "The setup token is invalid. Check it with your host administrator.";
      case "setup_token_expired": return "The setup token expired. Ask the host administrator for a replacement.";
      case "setup_already_completed": return "Setup is complete. Sign in.";
      case "setup_in_progress": return "Setup is in progress. Check status before trying again.";
      case "setup_state_conflict": return "Setup is blocked. Contact the host administrator.";
      case "setup_rate_limited": return "Too many attempts. Wait a minute before trying again.";
      case "csrf_invalid": return "Open the configured HTTPS dashboard.";
      case "setup_https_required": return "Setup requires the configured HTTPS dashboard.";
      case "setup_request_invalid": return "Check your setup details.";
    }
  }
  return "Setup could not be confirmed. Check status before trying again.";
}
