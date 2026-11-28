// SPDX-License-Identifier: MPL-2.0

import Foundation

/// Control-plane client. Implemented by `MunicodeAPIClient` (Network) and `MockMunicodeAPIClient` (Mocks).
///
/// Every method throws `MunicodeApiError`. Workspace endpoints add `organizationId` from `context` to the
/// query string, except `createWorkspace`, which carries it in the body. Implementations must never log the
/// bearer token or a launch URL's `code` query value.
public protocol MunicodeAPIClientProtocol: Sendable {
    // MARK: Discovery & health (unauthenticated)

    /// `GET <consoleBaseURL>/runtime-config.json`.
    func fetchRuntimeConfig(consoleBaseURL: URL) async throws -> RuntimeConfig
    /// `GET <apiBaseURL>/health/ready`. A `503` throws `.http(status: 503, ...)`.
    func checkHealth(apiBaseURL: URL) async throws -> HealthStatus
    /// `GET <apiBaseURL>/api/account/capabilities`.
    func fetchCapabilities(apiBaseURL: URL) async throws -> AccountCapabilities

    // MARK: Authentication

    /// `POST /api/cli-login-sessions` (anonymous; `201 Created`).
    func createCliLoginSession(apiBaseURL: URL) async throws -> CliLoginSessionCreateResponse
    /// `POST /api/cli-login-sessions/{sessionId}/exchange`: `202` → `.pending`, `200` → `.approved`.
    /// Expired or already-exchanged sessions throw `.http(400, code: cli_login_session_expired|_exchanged)`.
    func exchangeCliLoginSession(apiBaseURL: URL, sessionId: String) async throws -> CliLoginExchangeResult
    /// `GET /api/me` with `Authorization: Bearer <token>`.
    func fetchMe(apiBaseURL: URL, token: String) async throws -> MeResponse

    // MARK: Workspaces

    /// `GET /api/development-workspaces`.
    func listWorkspaces(_ context: APIContext) async throws -> [DevelopmentWorkspace]
    /// `GET /api/development-workspaces/{id}` (populates `vms[].startupStage`).
    func getWorkspace(_ context: APIContext, id: String) async throws -> DevelopmentWorkspace
    /// `GET /api/development-workspaces/selections[?workspaceId=]`.
    func getSelections(_ context: APIContext, workspaceId: String?) async throws -> WorkspaceSelections
    /// `POST /api/development-workspaces` (`201 Created`).
    func createWorkspace(_ context: APIContext, request: CreateDevelopmentWorkspaceRequest) async throws
        -> DevelopmentWorkspace
    /// `POST /api/development-workspaces/{id}/{start|stop|stop-all|cancel-idle-stop}` with an empty body.
    func performWorkspaceAction(_ context: APIContext, id: String, action: WorkspaceAction) async throws
        -> DevelopmentWorkspace
    /// `PUT /api/development-workspaces/{id}/idle-timeout`.
    func updateIdleTimeout(_ context: APIContext, id: String, request: UpdateIdleTimeoutRequest) async throws
        -> DevelopmentWorkspace
    /// `DELETE /api/development-workspaces/{id}?confirmPermanentDeletion=true` (`200` deleted, `202` deleting).
    func deleteWorkspace(_ context: APIContext, id: String) async throws -> DevelopmentWorkspace

    // MARK: VMs

    /// `POST /api/development-workspaces/{id}/vms/ephemeral`.
    func launchEphemeralVm(_ context: APIContext, workspaceId: String, request: LaunchEphemeralVmRequest)
        async throws -> DevelopmentWorkspace
    /// `POST /api/development-workspaces/{id}/vms/{vmId}/{start|stop|cancel-idle-stop}` with `{ generation }`.
    func performVmAction(_ context: APIContext, workspaceId: String, vmId: String, action: VmAction,
                         generation: Int64) async throws -> DevelopmentWorkspace
    /// `POST /api/development-workspaces/{id}/vms/{vmId}/resize`.
    func resizeVm(_ context: APIContext, workspaceId: String, vmId: String, request: ResizeVmRequest) async throws
        -> DevelopmentWorkspace
    /// `POST /api/development-workspaces/{id}/vms/{vmId}/discard` (ephemeral VMs only).
    func discardVm(_ context: APIContext, workspaceId: String, vmId: String, request: DiscardVmRequest)
        async throws -> DevelopmentWorkspace
    /// `GET /api/development-workspaces/{id}/vms/{vmId}/resource-history`.
    func resourceHistory(_ context: APIContext, workspaceId: String, vmId: String) async throws
        -> DevelopmentWorkspaceVmResourceHistory
    /// `POST /api/development-workspaces/{id}/vms/{vmId}/launch`. Returns the raw response; callers validate
    /// it with `LaunchURLValidator` before opening. Never starts a stopped VM.
    func launchGateway(_ context: APIContext, workspaceId: String, vmId: String, request: GatewayLaunchRequest)
        async throws -> GatewayLaunchResponse
}
