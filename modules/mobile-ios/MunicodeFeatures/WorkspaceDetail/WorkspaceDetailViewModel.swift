// SPDX-License-Identifier: MPL-2.0

import Foundation
import MunicodeCore

public struct WorkspaceDetailEphemeralDraft: Sendable, Equatable, Hashable {
    public var imageId: String
    public var profile: String
    public var planId: String
    public var repository: String
    public var baseRef: String
    public var baseCommit: String
    public var pushAuthorized: Bool
    public var acknowledgeIgnoredDataLoss: Bool
    public var repositoryCredentialRef: String?

    public init(
        imageId: String, profile: String, planId: String, repository: String, baseRef: String, baseCommit: String,
        pushAuthorized: Bool, acknowledgeIgnoredDataLoss: Bool, repositoryCredentialRef: String? = nil
    ) {
        self.imageId = imageId
        self.profile = profile
        self.planId = planId
        self.repository = repository
        self.baseRef = baseRef
        self.baseCommit = baseCommit
        self.pushAuthorized = pushAuthorized
        self.acknowledgeIgnoredDataLoss = acknowledgeIgnoredDataLoss
        self.repositoryCredentialRef = repositoryCredentialRef
    }
}

@MainActor
public final class WorkspaceDetailViewModel {
    public let session: ActiveSession
    public private(set) var workspace: DevelopmentWorkspace
    public private(set) var selections: WorkspaceSelections?
    public private(set) var resourceHistory: [String: DevelopmentWorkspaceVmResourceHistory] = [:]
    public private(set) var errorMessage: String?
    public private(set) var pollingPaused = false
    public weak var routing: (any WorkspaceDetailRouting)?
    public var onChange: (@MainActor @Sendable () -> Void)?

    private let api: any MunicodeAPIClientProtocol
    private let t3Launcher: any T3LaunchServiceProtocol
    private let clock: any PollingClock
    private let policy: AdaptivePollingPolicy
    private var pollingTask: Task<Void, Never>?
    private var pollingGenerations: [String] = []
    private var pollingStartedAt: Date?
    private var ephemeralRequest: (payload: WorkspaceDetailEphemeralDraft, key: String)?

    public init(
        session: ActiveSession, workspace: DevelopmentWorkspace, api: any MunicodeAPIClientProtocol,
        t3Launcher: any T3LaunchServiceProtocol, clock: any PollingClock = SystemPollingClock(),
        policy: AdaptivePollingPolicy = .standard
    ) {
        self.session = session
        self.workspace = workspace
        self.api = api
        self.t3Launcher = t3Launcher
        self.clock = clock
        self.policy = policy
    }

    deinit {
        pollingTask?.cancel()
    }

    public var canMutate: Bool { session.canWriteWorkspaces }

    public var primaryVm: DevelopmentWorkspaceVm? {
        WorkspaceStatus.primaryVm(workspace)
    }

    public var ephemeralVms: [DevelopmentWorkspaceVm] {
        WorkspaceStatus.ephemeralVms(workspace)
    }

    public func vm(id: String) -> DevelopmentWorkspaceVm? {
        workspace.vms?.first { $0.id == id }
    }

    public func clearError() {
        errorMessage = nil
        notify()
    }

    public func refresh() async {
        do {
            replaceWorkspace(try await api.getWorkspace(session.context, id: workspace.id))
            errorMessage = nil
        } catch {
            report(error)
        }
        notify()
    }

    public func startWorkspace() async {
        await workspaceAction(.start, refreshDetailAfterward: true)
    }

    public func stopWorkspace() async {
        await workspaceAction(.stop)
    }

    public func stopAll() async {
        await workspaceAction(.stopAll)
    }

    public func cancelWorkspaceIdleStop() async {
        await workspaceAction(.cancelIdleStop)
    }

    public func startVm(id: String) async {
        await vmAction(id: id, action: .start, refreshDetailAfterward: true)
    }

    public func stopVm(id: String) async {
        await vmAction(id: id, action: .stop)
    }

    public func cancelVmIdleStop(id: String) async {
        await vmAction(id: id, action: .cancelIdleStop)
    }

    public func retryFailedStart(id: String) async {
        guard canMutate, let target = vm(id: id), VmStartup(vm: target).failed else { return }
        do {
            replaceWorkspace(
                try await api.performVmAction(
                    session.context, workspaceId: workspace.id, vmId: target.id, action: .stop,
                    generation: target.generation))
            replaceWorkspace(
                try await api.performVmAction(
                    session.context, workspaceId: workspace.id, vmId: target.id, action: .start,
                    generation: target.generation))
            errorMessage = nil
            await refreshAfterAcceptedStart()
        } catch {
            await handleMutationError(error)
        }
        notify()
    }

    public func loadResourceHistory(vmId: String) async {
        guard let target = vm(id: vmId) else { return }
        do {
            let history = try await api.resourceHistory(
                session.context, workspaceId: workspace.id, vmId: target.id)
            guard history.generation == target.generation else { return }
            resourceHistory[target.id] = history
            errorMessage = nil
        } catch {
            report(error)
        }
        notify()
    }

    public func loadSelections() async {
        do {
            selections = try await api.getSelections(session.context, workspaceId: workspace.id)
            errorMessage = nil
        } catch {
            report(error)
        }
        notify()
    }

    public func resizeVm(id: String, option: WorkspaceSelectionOption) async {
        guard canMutate, let target = vm(id: id) else { return }
        let request = ResizeVmRequest(
            generation: target.generation, imageId: option.imageId, profile: option.profile, planId: option.planId)
        await mutation {
            try await api.resizeVm(
                session.context, workspaceId: workspace.id, vmId: target.id, request: request)
        }
    }

    public func updateIdleTimeout(minutes: Int?, keepRunning: Bool) async {
        guard canMutate else { return }
        if let minutes, !UpdateIdleTimeoutRequest.minutesRange.contains(minutes) {
            report(MunicodeApiError.invalidInput("Enter a whole number from 1 to 10,080 minutes."))
            notify()
            return
        }
        let request = UpdateIdleTimeoutRequest(idleTimeoutMinutes: minutes, keepRunning: keepRunning)
        await mutation {
            try await api.updateIdleTimeout(session.context, id: workspace.id, request: request)
        }
    }

    public func launchEphemeral(_ draft: WorkspaceDetailEphemeralDraft) async {
        guard canMutate else { return }
        do {
            let payload = try validatedEphemeralDraft(draft)
            let key: String
            if let existing = ephemeralRequest, existing.payload == payload {
                key = existing.key
            } else {
                key = UUID().uuidString
                ephemeralRequest = (payload, key)
            }
            let request = LaunchEphemeralVmRequest(
                imageId: payload.imageId, profile: payload.profile, planId: payload.planId,
                repository: payload.repository, baseRef: payload.baseRef, baseCommit: payload.baseCommit,
                pushAuthorized: payload.pushAuthorized,
                acknowledgeIgnoredDataLoss: payload.acknowledgeIgnoredDataLoss, idempotencyKey: key,
                repositoryCredentialRef: payload.repositoryCredentialRef)
            replaceWorkspace(
                try await api.launchEphemeralVm(session.context, workspaceId: workspace.id, request: request))
            ephemeralRequest = nil
            errorMessage = nil
            await refreshAfterAcceptedStart()
        } catch {
            await handleMutationError(error)
        }
        notify()
    }

    public static func discardConfirmation(vmId: String, generation: Int64) -> String {
        "discard \(vmId) \(generation)"
    }

    public func discardVm(id: String, confirmation: String) async {
        guard canMutate, let target = vm(id: id), target.kind == "ephemeral" else { return }
        let expected = Self.discardConfirmation(vmId: target.id, generation: target.generation)
        guard confirmation == expected else {
            report(MunicodeApiError.invalidInput("Type \(expected) to confirm."))
            notify()
            return
        }
        await mutation {
            try await api.discardVm(
                session.context, workspaceId: workspace.id, vmId: target.id,
                request: DiscardVmRequest(generation: target.generation))
        }
    }

    public func deleteWorkspace(confirmation: String) async {
        guard canMutate else { return }
        guard confirmation == workspace.name else {
            report(MunicodeApiError.invalidInput("Type \(workspace.name) to confirm."))
            notify()
            return
        }
        do {
            let deleted = try await api.deleteWorkspace(session.context, id: workspace.id)
            replaceWorkspace(deleted)
            errorMessage = nil
            routing?.workspaceDetailDidDelete(deleted)
        } catch {
            await handleMutationError(error)
        }
        notify()
    }

    public func openT3(vmId: String) async {
        guard let target = vm(id: vmId), WorkspaceStatus.canOpenT3(target) else { return }
        do {
            try await t3Launcher.openT3(session: session, workspace: workspace, vm: target)
            errorMessage = nil
        } catch {
            report(error)
        }
        notify()
    }

    public func startPolling() {
        stopPolling()
        pollingPaused = false
        pollingGenerations = []
        pollingStartedAt = nil
        pollingTask = Task { [weak self] in
            await self?.pollUntilPaused()
        }
        notify()
    }

    public func stopPolling() {
        pollingTask?.cancel()
        pollingTask = nil
    }

    func nextPollingDelay() -> TimeInterval? {
        synchronizePollingWindow()
        guard !pollingGenerations.isEmpty, let pollingStartedAt else { return nil }
        return policy.nextDelay(elapsed: max(0, clock.now().timeIntervalSince(pollingStartedAt)))
    }

    private func workspaceAction(_ action: WorkspaceAction, refreshDetailAfterward: Bool = false) async {
        guard canMutate else { return }
        do {
            replaceWorkspace(try await api.performWorkspaceAction(session.context, id: workspace.id, action: action))
            errorMessage = nil
            if refreshDetailAfterward { await refreshAfterAcceptedStart() }
        } catch {
            await handleMutationError(error)
        }
        notify()
    }

    private func vmAction(id: String, action: VmAction, refreshDetailAfterward: Bool = false) async {
        guard canMutate, let target = vm(id: id) else { return }
        do {
            replaceWorkspace(
                try await api.performVmAction(
                    session.context, workspaceId: workspace.id, vmId: target.id, action: action,
                    generation: target.generation))
            errorMessage = nil
            if refreshDetailAfterward { await refreshAfterAcceptedStart() }
        } catch {
            await handleMutationError(error)
        }
        notify()
    }

    private func mutation(_ operation: () async throws -> DevelopmentWorkspace) async {
        guard canMutate else { return }
        do {
            replaceWorkspace(try await operation())
            errorMessage = nil
        } catch {
            await handleMutationError(error)
        }
        notify()
    }

    private func refreshAfterAcceptedStart() async {
        do {
            replaceWorkspace(try await api.getWorkspace(session.context, id: workspace.id))
        } catch {
            report(MunicodeApiError.invalidInput("Operation accepted. Refresh failed: \(message(for: error))"))
        }
    }

    private func handleMutationError(_ error: any Error) async {
        if let apiError = error as? MunicodeApiError {
            if apiError.status == 403, apiError.code == "forbidden" || apiError.code == nil {
                routing?.workspaceDetailDidDetectWriteDenied()
            }
            if apiError.status == 409 {
                do {
                    replaceWorkspace(try await api.getWorkspace(session.context, id: workspace.id))
                } catch {
                    report(error)
                    return
                }
                errorMessage = "The workspace changed. Status was refreshed; review it and try again."
                return
            }
        }
        report(error)
    }

    private func replaceWorkspace(_ workspace: DevelopmentWorkspace) {
        self.workspace = workspace
        synchronizePollingWindow()
    }

    private func synchronizePollingWindow() {
        let generations = WorkspaceStatus.startingGenerations(workspace)
        guard generations != pollingGenerations else { return }
        pollingGenerations = generations
        pollingStartedAt = generations.isEmpty ? nil : clock.now()
        pollingPaused = false
    }

    private func pollUntilPaused() async {
        while !Task.isCancelled {
            guard let delay = nextPollingDelay() else {
                pollingPaused = !pollingGenerations.isEmpty
                notify()
                return
            }
            do {
                try await clock.sleep(for: delay)
                try Task.checkCancellation()
                let refreshed = try await api.getWorkspace(session.context, id: workspace.id)
                replaceWorkspace(refreshed)
                errorMessage = nil
                notify()
            } catch is CancellationError {
                return
            } catch {
                report(error)
                notify()
            }
        }
    }

    private func validatedEphemeralDraft(_ draft: WorkspaceDetailEphemeralDraft) throws
        -> WorkspaceDetailEphemeralDraft {
        let imageId = draft.imageId.trimmingCharacters(in: .whitespacesAndNewlines)
        let profile = draft.profile.trimmingCharacters(in: .whitespacesAndNewlines)
        let planId = draft.planId.trimmingCharacters(in: .whitespacesAndNewlines)
        let repository = draft.repository.trimmingCharacters(in: .whitespacesAndNewlines)
        let baseRef = draft.baseRef.trimmingCharacters(in: .whitespacesAndNewlines)
        let baseCommit = draft.baseCommit.trimmingCharacters(in: .whitespacesAndNewlines)
        let credential = draft.repositoryCredentialRef?.trimmingCharacters(in: .whitespacesAndNewlines)

        guard !imageId.isEmpty, !profile.isEmpty, !planId.isEmpty else {
            throw MunicodeApiError.invalidInput("Select an available image, size, and plan.")
        }
        guard isSafeRepository(repository) else {
            throw MunicodeApiError.invalidInput(
                "Repository must be a public HTTPS URL without credentials, query, fragment, or a local host.")
        }
        guard !baseRef.isEmpty else {
            throw MunicodeApiError.invalidInput("Base ref is required.")
        }
        guard baseCommit.count == 40, baseCommit.allSatisfy(\.isHexDigit) else {
            throw MunicodeApiError.invalidInput("Base commit must be exactly 40 hexadecimal characters.")
        }
        guard draft.pushAuthorized else {
            throw MunicodeApiError.invalidInput("Authorize task-scoped pushes to launch a temporary VM.")
        }
        guard draft.acknowledgeIgnoredDataLoss else {
            throw MunicodeApiError.invalidInput("Acknowledge ignored and untracked data loss to continue.")
        }
        return WorkspaceDetailEphemeralDraft(
            imageId: imageId, profile: profile, planId: planId, repository: repository, baseRef: baseRef,
            baseCommit: baseCommit, pushAuthorized: true, acknowledgeIgnoredDataLoss: true,
            repositoryCredentialRef: credential?.isEmpty == false ? credential : nil)
    }

    private func isSafeRepository(_ value: String) -> Bool {
        guard let components = URLComponents(string: value), components.scheme?.lowercased() == "https",
              components.user == nil, components.password == nil, components.query == nil,
              components.fragment == nil, let host = components.host?.lowercased(), !host.isEmpty
        else { return false }
        if host == "localhost" || host.hasSuffix(".localhost") || host == "::1" { return false }
        let octets = host.split(separator: ".", omittingEmptySubsequences: false).compactMap { Int($0) }
        if octets.count == 4, octets[0] == 127, octets.allSatisfy({ (0...255).contains($0) }) { return false }
        return true
    }

    private func report(_ error: any Error) {
        errorMessage = message(for: error)
    }

    private func message(for error: any Error) -> String {
        (error as? MunicodeApiError)?.userMessage ?? "Something went wrong. Refresh status and try again."
    }

    private func notify() {
        onChange?()
    }
}
