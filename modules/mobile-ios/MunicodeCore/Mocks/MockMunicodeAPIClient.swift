// SPDX-License-Identifier: MPL-2.0

import Foundation

/// Thread-safe mutable box used by the mocks.
public final class LockedValue<Value>: @unchecked Sendable {
    private let lock = NSLock()
    private var value: Value

    public init(_ value: Value) { self.value = value }

    public func get() -> Value { lock.withLock { value } }
    public func set(_ newValue: Value) { lock.withLock { value = newValue } }
    @discardableResult
    public func mutate<T>(_ body: (inout Value) throws -> T) rethrows -> T { try lock.withLock { try body(&value) } }
}

/// In-memory `MunicodeAPIClientProtocol` with recorded calls and overridable per-endpoint handlers.
///
/// By default it serves `MockFixtures`, applies workspace/VM actions to an in-memory workspace list, and
/// succeeds. Override a handler through `stub { $0.listWorkspaces = { _ in throw ... } }`.
public final class MockMunicodeAPIClient: MunicodeAPIClientProtocol, @unchecked Sendable {
    public enum Call: Sendable, Equatable, Hashable {
        case fetchRuntimeConfig(URL)
        case checkHealth(URL)
        case fetchCapabilities(URL)
        case createCliLoginSession(URL)
        case exchangeCliLoginSession(sessionId: String)
        case fetchMe(URL)
        case listWorkspaces
        case getWorkspace(id: String)
        case getSelections(workspaceId: String?)
        case createWorkspace(CreateDevelopmentWorkspaceRequest)
        case workspaceAction(id: String, action: String)
        case updateIdleTimeout(id: String, UpdateIdleTimeoutRequest)
        case deleteWorkspace(id: String)
        case launchEphemeralVm(workspaceId: String, LaunchEphemeralVmRequest)
        case vmAction(workspaceId: String, vmId: String, action: String, generation: Int64)
        case resizeVm(workspaceId: String, vmId: String, ResizeVmRequest)
        case discardVm(workspaceId: String, vmId: String, DiscardVmRequest)
        case resourceHistory(workspaceId: String, vmId: String)
        case launchGateway(workspaceId: String, vmId: String, GatewayLaunchRequest)
    }

    public struct Handlers: Sendable {
        public var fetchRuntimeConfig: @Sendable (URL) async throws -> RuntimeConfig = { _ in MockFixtures.runtimeConfig }
        public var checkHealth: @Sendable (URL) async throws -> HealthStatus = { _ in HealthStatus(status: "ready") }
        public var fetchCapabilities: @Sendable (URL) async throws -> AccountCapabilities = { _ in
            MockFixtures.capabilities
        }
        public var createCliLoginSession: @Sendable (URL) async throws -> CliLoginSessionCreateResponse = { _ in
            MockFixtures.cliLoginSession(now: Date())
        }
        public var exchangeCliLoginSession: @Sendable (String) async throws -> CliLoginExchangeResult = { _ in
            .approved(MockFixtures.cliExchange)
        }
        public var fetchMe: @Sendable (URL, String) async throws -> MeResponse = { _, _ in MockFixtures.me }
        public var getSelections: @Sendable (APIContext, String?) async throws -> WorkspaceSelections = { _, _ in
            MockFixtures.selections
        }
        public var resourceHistory: @Sendable (APIContext, String, String) async throws
            -> DevelopmentWorkspaceVmResourceHistory = { _, _, vmId in MockFixtures.resourceHistory(vmId: vmId) }
        public var launchGateway: @Sendable (APIContext, String, String, GatewayLaunchRequest) async throws
            -> GatewayLaunchResponse = { _, _, _, _ in MockFixtures.launchResponse() }
        /// When set, every workspace and VM endpoint throws this error instead of mutating the store.
        public var workspaceError: MunicodeApiError?

        public init() {}
    }

    private let handlers = LockedValue(Handlers())
    private let recorded = LockedValue<[Call]>([])
    private let store: LockedValue<[DevelopmentWorkspace]>

    public init(workspaces: [DevelopmentWorkspace] = MockFixtures.workspaces) {
        store = LockedValue(workspaces)
    }

    public var calls: [Call] { recorded.get() }
    public var workspaces: [DevelopmentWorkspace] {
        get { store.get() }
        set { store.set(newValue) }
    }

    public func stub(_ update: (inout Handlers) -> Void) { handlers.mutate(update) }
    public func resetCalls() { recorded.set([]) }

    private func record(_ call: Call) { recorded.mutate { $0.append(call) } }

    private func failIfStubbed() throws {
        if let error = handlers.get().workspaceError { throw error }
    }

    private func workspace(_ id: String) throws -> DevelopmentWorkspace {
        guard let item = store.get().first(where: { $0.id == id }) else {
            throw MunicodeApiError.http(
                status: 404, body: ErrorBody(code: "workspace_not_found", message: "Workspace was not found."),
                retryAfterSeconds: nil)
        }
        return item
    }

    @discardableResult
    private func mutateWorkspace(_ id: String, _ body: (inout DevelopmentWorkspace) throws -> Void) throws
        -> DevelopmentWorkspace {
        try store.mutate { items in
            guard let index = items.firstIndex(where: { $0.id == id }) else {
                throw MunicodeApiError.http(
                    status: 404, body: ErrorBody(code: "workspace_not_found", message: "Workspace was not found."),
                    retryAfterSeconds: nil)
            }
            try body(&items[index])
            items[index].revision += 1
            return items[index]
        }
    }

    private static func apply(_ action: VmAction, to vm: inout DevelopmentWorkspaceVm) {
        switch action {
        case .start:
            vm.desiredState = "running"
            vm.phase = "provisioning"
            vm.errorCode = nil
            vm.errorMessage = nil
            vm.startupStage = "preparing_vm"
        case .stop:
            vm.desiredState = "stopped"
            vm.phase = "stopping"
            vm.startupStage = nil
        case .cancelIdleStop:
            vm.shutdownDeadline = nil
        }
    }

    private static func generationConflict() -> MunicodeApiError {
        .http(status: 409, body: ErrorBody(code: "workspace_generation_conflict", message: "The VM changed."),
              retryAfterSeconds: nil)
    }

    // MARK: Discovery & auth

    public func fetchRuntimeConfig(consoleBaseURL: URL) async throws -> RuntimeConfig {
        record(.fetchRuntimeConfig(consoleBaseURL))
        return try await handlers.get().fetchRuntimeConfig(consoleBaseURL)
    }

    public func checkHealth(apiBaseURL: URL) async throws -> HealthStatus {
        record(.checkHealth(apiBaseURL))
        return try await handlers.get().checkHealth(apiBaseURL)
    }

    public func fetchCapabilities(apiBaseURL: URL) async throws -> AccountCapabilities {
        record(.fetchCapabilities(apiBaseURL))
        return try await handlers.get().fetchCapabilities(apiBaseURL)
    }

    public func createCliLoginSession(apiBaseURL: URL) async throws -> CliLoginSessionCreateResponse {
        record(.createCliLoginSession(apiBaseURL))
        return try await handlers.get().createCliLoginSession(apiBaseURL)
    }

    public func exchangeCliLoginSession(apiBaseURL: URL, sessionId: String) async throws -> CliLoginExchangeResult {
        record(.exchangeCliLoginSession(sessionId: sessionId))
        return try await handlers.get().exchangeCliLoginSession(sessionId)
    }

    public func fetchMe(apiBaseURL: URL, token: String) async throws -> MeResponse {
        record(.fetchMe(apiBaseURL))
        return try await handlers.get().fetchMe(apiBaseURL, token)
    }

    // MARK: Workspaces

    public func listWorkspaces(_ context: APIContext) async throws -> [DevelopmentWorkspace] {
        record(.listWorkspaces)
        try failIfStubbed()
        // List responses mirror the server: startup stages are included for starting VMs.
        return store.get().filter { $0.organizationId == context.organizationId && $0.volumeStatus != "deleted" }
    }

    public func getWorkspace(_ context: APIContext, id: String) async throws -> DevelopmentWorkspace {
        record(.getWorkspace(id: id))
        try failIfStubbed()
        return try workspace(id)
    }

    public func getSelections(_ context: APIContext, workspaceId: String?) async throws -> WorkspaceSelections {
        record(.getSelections(workspaceId: workspaceId))
        return try await handlers.get().getSelections(context, workspaceId)
    }

    public func createWorkspace(_ context: APIContext, request: CreateDevelopmentWorkspaceRequest) async throws
        -> DevelopmentWorkspace {
        record(.createWorkspace(request))
        try failIfStubbed()
        return store.mutate { items in
            if let existing = items.first(where: { $0.id == "ws_\(request.idempotencyKey.prefix(8))" }) {
                return existing
            }
            var created = MockFixtures.workspace(
                id: "ws_\(request.idempotencyKey.prefix(8))", name: request.name,
                primary: MockFixtures.vm(id: "vm_\(request.idempotencyKey.prefix(8))", desiredState: "running",
                                         phase: "provisioning", startupStage: "preparing_vm"),
                volumeStatus: "creating", createdAt: Date())
            created.organizationId = request.organizationId
            created.volumeSizeGb = request.volumeSizeGb
            created.profile = request.profile
            created.imageId = request.imageId
            created.planId = request.planId
            items.append(created)
            return created
        }
    }

    public func performWorkspaceAction(_ context: APIContext, id: String, action: WorkspaceAction) async throws
        -> DevelopmentWorkspace {
        record(.workspaceAction(id: id, action: action.rawValue))
        try failIfStubbed()
        return try mutateWorkspace(id) { workspace in
            guard var vms = workspace.vms else { return }
            for index in vms.indices {
                switch action {
                case .start where vms[index].kind == "primary": Self.apply(.start, to: &vms[index])
                case .stop where vms[index].kind == "primary": Self.apply(.stop, to: &vms[index])
                case .stopAll: Self.apply(.stop, to: &vms[index])
                case .cancelIdleStop where vms[index].kind == "primary": Self.apply(.cancelIdleStop, to: &vms[index])
                default: break
                }
            }
            workspace.vms = vms
            if let primary = WorkspaceStatus.primaryVm(workspace) {
                workspace.phase = primary.phase
                workspace.desiredState = primary.desiredState
            }
        }
    }

    public func updateIdleTimeout(_ context: APIContext, id: String, request: UpdateIdleTimeoutRequest) async throws
        -> DevelopmentWorkspace {
        record(.updateIdleTimeout(id: id, request))
        try failIfStubbed()
        return try mutateWorkspace(id) {
            $0.idleTimeoutMinutes = request.idleTimeoutMinutes
            $0.effectiveIdleTimeoutMinutes = request.idleTimeoutMinutes ?? 60
            $0.keepRunning = request.keepRunning
        }
    }

    public func deleteWorkspace(_ context: APIContext, id: String) async throws -> DevelopmentWorkspace {
        record(.deleteWorkspace(id: id))
        try failIfStubbed()
        return try mutateWorkspace(id) {
            $0.volumeStatus = "deleting"
            $0.desiredState = "deleted"
        }
    }

    // MARK: VMs

    public func launchEphemeralVm(_ context: APIContext, workspaceId: String, request: LaunchEphemeralVmRequest)
        async throws -> DevelopmentWorkspace {
        record(.launchEphemeralVm(workspaceId: workspaceId, request))
        try failIfStubbed()
        return try mutateWorkspace(workspaceId) { workspace in
            let vmId = "vm_eph_\(request.idempotencyKey.prefix(8))"
            guard !(workspace.vms ?? []).contains(where: { $0.id == vmId }) else { return }
            var vm = MockFixtures.vm(id: vmId, kind: "ephemeral", desiredState: "running", phase: "provisioning",
                                     startupStage: "preparing_vm", gitStatus: "base_verification_pending",
                                     workBranch: "municode/\(request.baseRef)")
            vm.repository = request.repository
            vm.baseRef = request.baseRef
            vm.baseCommit = request.baseCommit
            workspace.vms = (workspace.vms ?? []) + [vm]
        }
    }

    public func performVmAction(_ context: APIContext, workspaceId: String, vmId: String, action: VmAction,
                                generation: Int64) async throws -> DevelopmentWorkspace {
        record(.vmAction(workspaceId: workspaceId, vmId: vmId, action: action.rawValue, generation: generation))
        try failIfStubbed()
        return try mutateWorkspace(workspaceId) { workspace in
            guard let index = workspace.vms?.firstIndex(where: { $0.id == vmId }) else {
                throw MunicodeApiError.http(
                    status: 404, body: ErrorBody(code: "workspace_vm_not_found", message: "VM was not found."),
                    retryAfterSeconds: nil)
            }
            guard workspace.vms?[index].generation == generation else { throw Self.generationConflict() }
            Self.apply(action, to: &workspace.vms![index])
        }
    }

    public func resizeVm(_ context: APIContext, workspaceId: String, vmId: String, request: ResizeVmRequest)
        async throws -> DevelopmentWorkspace {
        record(.resizeVm(workspaceId: workspaceId, vmId: vmId, request))
        try failIfStubbed()
        return try mutateWorkspace(workspaceId) { workspace in
            guard let index = workspace.vms?.firstIndex(where: { $0.id == vmId }) else { return }
            guard workspace.vms?[index].generation == request.generation else { throw Self.generationConflict() }
            workspace.vms?[index].nextImageId = request.imageId
            workspace.vms?[index].nextProfile = request.profile
            workspace.vms?[index].nextPlanId = request.planId
        }
    }

    public func discardVm(_ context: APIContext, workspaceId: String, vmId: String, request: DiscardVmRequest)
        async throws -> DevelopmentWorkspace {
        record(.discardVm(workspaceId: workspaceId, vmId: vmId, request))
        try failIfStubbed()
        return try mutateWorkspace(workspaceId) { workspace in
            guard let vm = workspace.vms?.first(where: { $0.id == vmId }), vm.kind == "ephemeral" else {
                throw MunicodeApiError.http(
                    status: 400, body: ErrorBody(code: "workspace_vm_not_ephemeral", message: "Only temporary VMs can be discarded."),
                    retryAfterSeconds: nil)
            }
            guard vm.generation == request.generation else { throw Self.generationConflict() }
            workspace.vms?.removeAll { $0.id == vmId }
        }
    }

    public func resourceHistory(_ context: APIContext, workspaceId: String, vmId: String) async throws
        -> DevelopmentWorkspaceVmResourceHistory {
        record(.resourceHistory(workspaceId: workspaceId, vmId: vmId))
        return try await handlers.get().resourceHistory(context, workspaceId, vmId)
    }

    public func launchGateway(_ context: APIContext, workspaceId: String, vmId: String, request: GatewayLaunchRequest)
        async throws -> GatewayLaunchResponse {
        record(.launchGateway(workspaceId: workspaceId, vmId: vmId, request))
        return try await handlers.get().launchGateway(context, workspaceId, vmId, request)
    }
}
