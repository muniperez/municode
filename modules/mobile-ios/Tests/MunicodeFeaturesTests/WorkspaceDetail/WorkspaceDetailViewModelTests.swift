// SPDX-License-Identifier: MPL-2.0

import Foundation
import MunicodeCore
import Testing
@testable import MunicodeFeatures

@MainActor
private final class WorkspaceDetailTestRouter: WorkspaceDetailRouting {
    private(set) var deletedWorkspace: DevelopmentWorkspace?
    private(set) var writeDeniedCount = 0

    func workspaceDetailDidDelete(_ workspace: DevelopmentWorkspace) {
        deletedWorkspace = workspace
    }

    func workspaceDetailDidDetectWriteDenied() {
        writeDeniedCount += 1
    }
}

private final class WorkspaceDetailConflictAPI: MunicodeAPIClientProtocol, @unchecked Sendable {
    let base: MockMunicodeAPIClient
    var refreshedWorkspace: DevelopmentWorkspace
    private(set) var vmActionGenerations: [Int64] = []

    init(workspace: DevelopmentWorkspace, refreshedWorkspace: DevelopmentWorkspace) {
        base = MockMunicodeAPIClient(workspaces: [workspace])
        self.refreshedWorkspace = refreshedWorkspace
    }

    func fetchRuntimeConfig(consoleBaseURL: URL) async throws -> RuntimeConfig {
        try await base.fetchRuntimeConfig(consoleBaseURL: consoleBaseURL)
    }

    func checkHealth(apiBaseURL: URL) async throws -> HealthStatus {
        try await base.checkHealth(apiBaseURL: apiBaseURL)
    }

    func fetchCapabilities(apiBaseURL: URL) async throws -> AccountCapabilities {
        try await base.fetchCapabilities(apiBaseURL: apiBaseURL)
    }

    func createCliLoginSession(apiBaseURL: URL) async throws -> CliLoginSessionCreateResponse {
        try await base.createCliLoginSession(apiBaseURL: apiBaseURL)
    }

    func exchangeCliLoginSession(apiBaseURL: URL, sessionId: String) async throws -> CliLoginExchangeResult {
        try await base.exchangeCliLoginSession(apiBaseURL: apiBaseURL, sessionId: sessionId)
    }

    func fetchMe(apiBaseURL: URL, token: String) async throws -> MeResponse {
        try await base.fetchMe(apiBaseURL: apiBaseURL, token: token)
    }

    func listWorkspaces(_ context: APIContext) async throws -> [DevelopmentWorkspace] {
        try await base.listWorkspaces(context)
    }

    func getWorkspace(_ context: APIContext, id: String) async throws -> DevelopmentWorkspace {
        refreshedWorkspace
    }

    func getSelections(_ context: APIContext, workspaceId: String?) async throws -> WorkspaceSelections {
        try await base.getSelections(context, workspaceId: workspaceId)
    }

    func createWorkspace(
        _ context: APIContext, request: CreateDevelopmentWorkspaceRequest
    ) async throws -> DevelopmentWorkspace {
        try await base.createWorkspace(context, request: request)
    }

    func performWorkspaceAction(
        _ context: APIContext, id: String, action: WorkspaceAction
    ) async throws -> DevelopmentWorkspace {
        try await base.performWorkspaceAction(context, id: id, action: action)
    }

    func updateIdleTimeout(
        _ context: APIContext, id: String, request: UpdateIdleTimeoutRequest
    ) async throws -> DevelopmentWorkspace {
        try await base.updateIdleTimeout(context, id: id, request: request)
    }

    func deleteWorkspace(_ context: APIContext, id: String) async throws -> DevelopmentWorkspace {
        try await base.deleteWorkspace(context, id: id)
    }

    func launchEphemeralVm(
        _ context: APIContext, workspaceId: String, request: LaunchEphemeralVmRequest
    ) async throws -> DevelopmentWorkspace {
        try await base.launchEphemeralVm(context, workspaceId: workspaceId, request: request)
    }

    func performVmAction(
        _ context: APIContext, workspaceId: String, vmId: String, action: VmAction, generation: Int64
    ) async throws -> DevelopmentWorkspace {
        vmActionGenerations.append(generation)
        throw MunicodeApiError.http(
            status: 409, body: ErrorBody(code: "workspace_generation_conflict", message: "The VM changed."),
            retryAfterSeconds: nil)
    }

    func resizeVm(
        _ context: APIContext, workspaceId: String, vmId: String, request: ResizeVmRequest
    ) async throws -> DevelopmentWorkspace {
        try await base.resizeVm(context, workspaceId: workspaceId, vmId: vmId, request: request)
    }

    func discardVm(
        _ context: APIContext, workspaceId: String, vmId: String, request: DiscardVmRequest
    ) async throws -> DevelopmentWorkspace {
        try await base.discardVm(context, workspaceId: workspaceId, vmId: vmId, request: request)
    }

    func resourceHistory(
        _ context: APIContext, workspaceId: String, vmId: String
    ) async throws -> DevelopmentWorkspaceVmResourceHistory {
        try await base.resourceHistory(context, workspaceId: workspaceId, vmId: vmId)
    }

    func launchGateway(
        _ context: APIContext, workspaceId: String, vmId: String, request: GatewayLaunchRequest
    ) async throws -> GatewayLaunchResponse {
        try await base.launchGateway(context, workspaceId: workspaceId, vmId: vmId, request: request)
    }
}

@Suite("Workspace Detail")
@MainActor
struct WorkspaceDetailViewModelTests {
    private func viewModel(
        workspace: DevelopmentWorkspace, api: any MunicodeAPIClientProtocol,
        launcher: MockT3LaunchService = MockT3LaunchService(),
        clock: any PollingClock = MockPollingClock()
    ) -> WorkspaceDetailViewModel {
        WorkspaceDetailViewModel(
            session: MockFixtures.session, workspace: workspace, api: api, t3Launcher: launcher, clock: clock)
    }

    @Test func generationFencedVmActionsUseCurrentGeneration() async throws {
        let api = MockMunicodeAPIClient(workspaces: [MockFixtures.stoppedWorkspace])
        let model = viewModel(workspace: MockFixtures.stoppedWorkspace, api: api)
        let vm = try #require(model.primaryVm)

        await model.startVm(id: vm.id)

        #expect(api.calls.contains(.vmAction(
            workspaceId: MockFixtures.stoppedWorkspace.id, vmId: vm.id, action: "start",
            generation: vm.generation)))
    }

    @Test func stopCancelResizeAndDiscardStayGenerationFenced() async throws {
        let api = MockMunicodeAPIClient(workspaces: [MockFixtures.readyWorkspace])
        let model = viewModel(workspace: MockFixtures.readyWorkspace, api: api)
        let primary = try #require(model.primaryVm)
        let ephemeral = try #require(model.ephemeralVms.first)

        await model.stopVm(id: primary.id)
        await model.cancelVmIdleStop(id: primary.id)
        await model.resizeVm(id: primary.id, option: MockFixtures.largeOption)
        await model.discardVm(
            id: ephemeral.id,
            confirmation: WorkspaceDetailViewModel.discardConfirmation(
                vmId: ephemeral.id, generation: ephemeral.generation))

        #expect(api.calls.contains(.vmAction(
            workspaceId: model.workspace.id, vmId: primary.id, action: "stop", generation: primary.generation)))
        #expect(api.calls.contains(.vmAction(
            workspaceId: model.workspace.id, vmId: primary.id, action: "cancel-idle-stop",
            generation: primary.generation)))
        #expect(api.calls.contains(.resizeVm(
            workspaceId: model.workspace.id, vmId: primary.id,
            ResizeVmRequest(
                generation: primary.generation, imageId: MockFixtures.largeOption.imageId,
                profile: MockFixtures.largeOption.profile, planId: MockFixtures.largeOption.planId))))
        #expect(api.calls.contains(.discardVm(
            workspaceId: model.workspace.id, vmId: ephemeral.id,
            DiscardVmRequest(generation: ephemeral.generation))))
    }

    @Test func failedStartRetryStopsThenStartsSameGeneration() async throws {
        let api = MockMunicodeAPIClient(workspaces: [MockFixtures.failedWorkspace])
        let model = viewModel(workspace: MockFixtures.failedWorkspace, api: api)
        let vm = try #require(model.primaryVm)

        await model.retryFailedStart(id: vm.id)

        let actions = api.calls.compactMap { call -> (String, Int64)? in
            guard case let .vmAction(_, id, action, generation) = call, id == vm.id else { return nil }
            return (action, generation)
        }
        #expect(actions.map(\.0) == ["stop", "start"])
        #expect(actions.map(\.1) == [vm.generation, vm.generation])
    }

    @Test func generationConflictRefreshesAndForbiddenNotifiesRouting() async throws {
        var refreshed = MockFixtures.readyWorkspace
        refreshed.revision += 10
        if var primary = refreshed.vms?.first(where: { $0.kind == "primary" }) {
            primary.generation += 1
            refreshed.vms = (refreshed.vms ?? []).map { $0.id == primary.id ? primary : $0 }
        }
        let conflictAPI = WorkspaceDetailConflictAPI(
            workspace: MockFixtures.readyWorkspace, refreshedWorkspace: refreshed)
        let conflictModel = viewModel(workspace: MockFixtures.readyWorkspace, api: conflictAPI)
        let vm = try #require(conflictModel.primaryVm)

        await conflictModel.stopVm(id: vm.id)

        #expect(conflictAPI.vmActionGenerations == [vm.generation])
        #expect(conflictModel.workspace == refreshed)
        #expect(conflictModel.errorMessage?.contains("Status was refreshed") == true)

        let forbiddenAPI = MockMunicodeAPIClient(workspaces: [MockFixtures.readyWorkspace])
        forbiddenAPI.stub {
            $0.workspaceError = .http(
                status: 403, body: ErrorBody(code: "forbidden", message: "Write access denied."),
                retryAfterSeconds: nil)
        }
        let forbiddenModel = viewModel(workspace: MockFixtures.readyWorkspace, api: forbiddenAPI)
        let router = WorkspaceDetailTestRouter()
        forbiddenModel.routing = router

        await forbiddenModel.stopVm(id: vm.id)

        #expect(router.writeDeniedCount == 1)
        #expect(forbiddenModel.errorMessage == "Write access denied.")
    }

    @Test func ephemeralValidationRejectsUnsafePayloads() async {
        let cases = [
            ("http://github.com/example/repo.git", String(repeating: "a", count: 40), true, true),
            ("https://user@github.com/example/repo.git", String(repeating: "a", count: 40), true, true),
            ("https://localhost/example/repo.git", String(repeating: "a", count: 40), true, true),
            ("https://github.com/example/repo.git", String(repeating: "a", count: 39), true, true),
            ("https://github.com/example/repo.git", String(repeating: "z", count: 40), true, true),
            ("https://github.com/example/repo.git", String(repeating: "a", count: 40), false, true),
            ("https://github.com/example/repo.git", String(repeating: "a", count: 40), true, false),
        ]

        for (repository, commit, pushAuthorized, acknowledgeLoss) in cases {
            let api = MockMunicodeAPIClient(workspaces: [MockFixtures.readyWorkspace])
            let model = viewModel(workspace: MockFixtures.readyWorkspace, api: api)

            await model.launchEphemeral(
                draft(
                    repository: repository, commit: commit, pushAuthorized: pushAuthorized,
                    acknowledgeLoss: acknowledgeLoss))

            #expect(!api.calls.contains { if case .launchEphemeralVm = $0 { true } else { false } })
            #expect(model.errorMessage != nil)
        }
    }

    @Test func ephemeralRetriesReuseIdempotencyUntilPayloadChanges() async throws {
        let api = MockMunicodeAPIClient(workspaces: [MockFixtures.readyWorkspace])
        api.stub { $0.workspaceError = .transport(code: -1001, message: "Timed out.") }
        let model = viewModel(workspace: MockFixtures.readyWorkspace, api: api)
        let original = draft()

        await model.launchEphemeral(original)
        await model.launchEphemeral(original)
        var changed = original
        changed.baseRef = "feature"
        await model.launchEphemeral(changed)

        let requests = api.calls.compactMap { call -> LaunchEphemeralVmRequest? in
            if case let .launchEphemeralVm(_, request) = call { return request }
            return nil
        }
        #expect(requests.count == 3)
        _ = try #require(requests.count == 3)
        #expect(requests[0].idempotencyKey == requests[1].idempotencyKey)
        #expect(requests[2].idempotencyKey != requests[0].idempotencyKey)
        #expect(requests[0].repositoryCredentialRef == "credential/reference")
    }

    @Test func discardAndDeleteRequireExactTypedConfirmations() async throws {
        let api = MockMunicodeAPIClient(workspaces: [MockFixtures.readyWorkspace])
        let model = viewModel(workspace: MockFixtures.readyWorkspace, api: api)
        let ephemeral = try #require(model.ephemeralVms.first)

        await model.discardVm(id: ephemeral.id, confirmation: "discard \(ephemeral.id)")
        await model.deleteWorkspace(confirmation: " \(model.workspace.name) ")
        #expect(!api.calls.contains { if case .discardVm = $0 { true } else { false } })
        #expect(!api.calls.contains { if case .deleteWorkspace = $0 { true } else { false } })

        await model.discardVm(
            id: ephemeral.id,
            confirmation: WorkspaceDetailViewModel.discardConfirmation(
                vmId: ephemeral.id, generation: ephemeral.generation))
        #expect(api.calls.contains { if case .discardVm = $0 { true } else { false } })

        let deleteAPI = MockMunicodeAPIClient(workspaces: [MockFixtures.stoppedWorkspace])
        let deleteModel = viewModel(workspace: MockFixtures.stoppedWorkspace, api: deleteAPI)
        let router = WorkspaceDetailTestRouter()
        deleteModel.routing = router
        await deleteModel.deleteWorkspace(confirmation: deleteModel.workspace.name)
        #expect(router.deletedWorkspace?.id == deleteModel.workspace.id)
    }

    @Test func idleTimeoutSendsExplicitNilAndKeepRunning() async throws {
        let api = MockMunicodeAPIClient(workspaces: [MockFixtures.readyWorkspace])
        let model = viewModel(workspace: MockFixtures.readyWorkspace, api: api)

        await model.updateIdleTimeout(minutes: nil, keepRunning: true)

        let request = try #require(api.calls.compactMap { call -> UpdateIdleTimeoutRequest? in
            if case let .updateIdleTimeout(_, request) = call { return request }
            return nil
        }.last)
        #expect(request.idleTimeoutMinutes == nil)
        #expect(request.keepRunning)
        let encoded = try #require(String(data: MunicodeJSON.makeEncoder().encode(request), encoding: .utf8))
        #expect(encoded == #"{"idleTimeoutMinutes":null,"keepRunning":true}"#)
    }

    @Test func openT3RequiresRunningReadyVmAndNeverStartsStoppedVm() async throws {
        let launcher = MockT3LaunchService()
        let readyAPI = MockMunicodeAPIClient(workspaces: [MockFixtures.readyWorkspace])
        let readyModel = viewModel(
            workspace: MockFixtures.readyWorkspace, api: readyAPI, launcher: launcher)
        let readyVm = try #require(readyModel.primaryVm)
        await readyModel.openT3(vmId: readyVm.id)
        #expect(launcher.opened.count == 1)

        let stoppedAPI = MockMunicodeAPIClient(workspaces: [MockFixtures.stoppedWorkspace])
        let stoppedModel = viewModel(
            workspace: MockFixtures.stoppedWorkspace, api: stoppedAPI, launcher: launcher)
        let stoppedVm = try #require(stoppedModel.primaryVm)
        await stoppedModel.openT3(vmId: stoppedVm.id)

        #expect(launcher.opened.count == 1)
        #expect(!stoppedAPI.calls.contains { if case .vmAction = $0 { true } else { false } })
    }

    @Test func pollingUsesFastThenSlowWindowAndPausesAtLimit() async {
        let clock = MockPollingClock()
        let api = MockMunicodeAPIClient(workspaces: [MockFixtures.provisioningWorkspace])
        let model = viewModel(workspace: MockFixtures.provisioningWorkspace, api: api, clock: clock)

        model.startPolling()
        for _ in 0..<100 where !model.pollingPaused {
            await Task.yield()
        }

        #expect(model.pollingPaused)
        #expect(clock.sleeps.count == 29)
        #expect(Array(clock.sleeps.prefix(15)) == Array(repeating: 3, count: 15))
        #expect(Array(clock.sleeps.dropFirst(15).prefix(13)) == Array(repeating: 10, count: 13))
        #expect(clock.sleeps.last == 5)
        model.stopPolling()
    }

    @Test func pollingWindowRestartsWhenStartingGenerationChanges() async throws {
        let clock = MockPollingClock()
        let api = MockMunicodeAPIClient(workspaces: [MockFixtures.provisioningWorkspace])
        let model = viewModel(workspace: MockFixtures.provisioningWorkspace, api: api, clock: clock)

        #expect(model.nextPollingDelay() == 3)
        clock.advance(by: 50)
        #expect(model.nextPollingDelay() == 10)

        var changed = MockFixtures.provisioningWorkspace
        var primary = try #require(changed.vms?.first)
        primary.generation += 1
        changed.vms = [primary]
        api.workspaces = [changed]
        await model.refresh()

        #expect(model.nextPollingDelay() == 3)
    }

    private func draft(
        repository: String = "https://github.com/example/repo.git",
        commit: String = String(repeating: "a", count: 40), pushAuthorized: Bool = true,
        acknowledgeLoss: Bool = true
    ) -> WorkspaceDetailEphemeralDraft {
        WorkspaceDetailEphemeralDraft(
            imageId: MockFixtures.defaultOption.imageId, profile: MockFixtures.defaultOption.profile,
            planId: MockFixtures.defaultOption.planId, repository: repository, baseRef: "main",
            baseCommit: commit, pushAuthorized: pushAuthorized, acknowledgeIgnoredDataLoss: acknowledgeLoss,
            repositoryCredentialRef: " credential/reference ")
    }
}
