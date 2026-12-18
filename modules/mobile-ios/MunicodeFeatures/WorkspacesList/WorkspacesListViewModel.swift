// SPDX-License-Identifier: MPL-2.0

import Foundation
import MunicodeCore

public enum WorkspacesListPrimaryFilter: String, Sendable, CaseIterable {
    case ready
    case stopped
    case starting
    case stopping
    case attention
    case unavailable

    public var label: String {
        switch self {
        case .ready: return "Running"
        case .stopped: return "Stopped"
        case .starting: return "Starting"
        case .stopping: return "Stopping"
        case .attention: return "Needs attention"
        case .unavailable: return "Unavailable"
        }
    }
}

public enum WorkspacesListEphemeralFilter: String, Sendable, CaseIterable {
    case attention
    case running
    case transitioning
    case stopped
    case none
    case unavailable

    public var label: String {
        switch self {
        case .attention: return "Needs attention"
        case .running: return "Running"
        case .transitioning: return "Starting or stopping"
        case .stopped: return "Stopped"
        case .none: return "None"
        case .unavailable: return "Unavailable"
        }
    }
}

public enum WorkspacesListSort: String, Sendable, CaseIterable {
    case name
    case activity

    public var label: String {
        switch self {
        case .name: return "Name"
        case .activity: return "Last activity"
        }
    }
}

public enum WorkspacesListSortDirection: String, Sendable, CaseIterable {
    case ascending
    case descending

    public var label: String {
        switch self {
        case .ascending: return "Ascending"
        case .descending: return "Descending"
        }
    }
}

@MainActor
public final class WorkspacesListViewModel {
    public let session: ActiveSession?

    public private(set) var workspaces: [DevelopmentWorkspace] = []
    public private(set) var isLoading = false
    public private(set) var errorMessage: String?
    public private(set) var searchText = ""
    public private(set) var primaryFilter: WorkspacesListPrimaryFilter?
    public private(set) var ephemeralFilter: WorkspacesListEphemeralFilter?
    public private(set) var sort: WorkspacesListSort = .name
    public private(set) var sortDirection: WorkspacesListSortDirection = .ascending
    public private(set) var isPollingPaused = false

    public var onChange: (@MainActor @Sendable () -> Void)?
    public var onWriteDenied: (@MainActor @Sendable () -> Void)?

    public var canWrite: Bool { session?.instance.canWriteWorkspaces == true }
    public var loading: Bool { isLoading }
    public var error: String? { errorMessage }

    public var filteredWorkspaces: [DevelopmentWorkspace] {
        let query = searchText.trimmingCharacters(in: .whitespacesAndNewlines)
        return workspaces.filter { workspace in
            let matchesSearch = query.isEmpty
                || workspace.name.localizedCaseInsensitiveContains(query)
            let matchesPrimary = primaryFilter == nil
                || WorkspaceStatus.primaryState(workspace).value.rawValue == primaryFilter?.rawValue
            let matchesEphemeral = ephemeralFilter == nil
                || WorkspaceStatus.ephemeralSummary(workspace).state.rawValue == ephemeralFilter?.rawValue
            return matchesSearch && matchesPrimary && matchesEphemeral
        }.sorted(by: compare)
    }

    private let api: any MunicodeAPIClientProtocol
    private let clock: any PollingClock
    private let policy: AdaptivePollingPolicy
    private var requestSequence = 0
    private var pollingTask: Task<Void, Never>?
    private var pollingTaskGeneration = 0
    private var pollingIsActive = false
    private var pollingWindowStart: Date?
    private var startingGenerations: Set<String> = []

    public init(
        session: ActiveSession?,
        api: any MunicodeAPIClientProtocol,
        clock: any PollingClock = SystemPollingClock(),
        policy: AdaptivePollingPolicy = .standard
    ) {
        self.session = session
        self.api = api
        self.clock = clock
        self.policy = policy
    }

    deinit {
        pollingTask?.cancel()
    }

    public func setSearchText(_ value: String) {
        guard searchText != value else { return }
        searchText = value
        notifyChange()
    }

    public func setPrimaryFilter(_ value: WorkspacesListPrimaryFilter?) {
        guard primaryFilter != value else { return }
        primaryFilter = value
        notifyChange()
    }

    public func setEphemeralFilter(_ value: WorkspacesListEphemeralFilter?) {
        guard ephemeralFilter != value else { return }
        ephemeralFilter = value
        notifyChange()
    }

    public func setSort(_ value: WorkspacesListSort) {
        guard sort != value else { return }
        sort = value
        notifyChange()
    }

    public func setSortDirection(_ value: WorkspacesListSortDirection) {
        guard sortDirection != value else { return }
        sortDirection = value
        notifyChange()
    }

    public func load() async {
        await refresh(restartPollingWindow: false)
    }

    public func refresh() async {
        await refresh(restartPollingWindow: true)
    }

    public func quickAction(for workspace: DevelopmentWorkspace) -> WorkspaceAction {
        let primary = WorkspaceStatus.primaryVm(workspace)
        return primary?.desiredState == "stopped" || primary?.phase == "stopped" ? .start : .stop
    }

    public func performQuickAction(on workspace: DevelopmentWorkspace) async {
        await performWorkspaceAction(quickAction(for: workspace), workspaceID: workspace.id)
    }

    public func performWorkspaceAction(_ action: WorkspaceAction, workspaceID: String) async {
        guard canWrite, let session else { return }
        errorMessage = nil
        notifyChange()
        do {
            let workspace = try await api.performWorkspaceAction(session.context, id: workspaceID, action: action)
            replace(workspace)
        } catch {
            handleMutationError(error)
        }
    }

    public func startPolling() {
        pollingIsActive = true
        schedulePollingIfNeeded()
    }

    public func stopPolling() {
        pollingIsActive = false
        pollingTaskGeneration += 1
        pollingTask?.cancel()
        pollingTask = nil
    }

    private func refresh(restartPollingWindow: Bool) async {
        guard let session else {
            workspaces = []
            isLoading = false
            errorMessage = nil
            reconcilePollingWindow(forceRestart: restartPollingWindow)
            notifyChange()
            return
        }

        if restartPollingWindow {
            restartPollingWindowIfNeeded()
        }
        requestSequence += 1
        let request = requestSequence
        isLoading = true
        notifyChange()
        do {
            let loaded = try await api.listWorkspaces(session.context)
            guard request == requestSequence else { return }
            workspaces = loaded
            errorMessage = nil
            reconcilePollingWindow(forceRestart: false)
        } catch {
            guard request == requestSequence else { return }
            errorMessage = message(for: error)
        }
        guard request == requestSequence else { return }
        isLoading = false
        notifyChange()
    }

    private func replace(_ workspace: DevelopmentWorkspace) {
        if let index = workspaces.firstIndex(where: { $0.id == workspace.id }) {
            workspaces[index] = workspace
        } else {
            workspaces.append(workspace)
        }
        reconcilePollingWindow(forceRestart: false)
        notifyChange()
    }

    private func handleMutationError(_ error: any Error) {
        if let apiError = error as? MunicodeApiError,
           apiError.isForbidden,
           apiError.code == "forbidden" {
            onWriteDenied?()
        }
        errorMessage = message(for: error)
        notifyChange()
    }

    private func message(for error: any Error) -> String {
        if let apiError = error as? MunicodeApiError {
            return apiError.userMessage
        }
        return "Couldn't load workspaces."
    }

    private func compare(_ lhs: DevelopmentWorkspace, _ rhs: DevelopmentWorkspace) -> Bool {
        let order: ComparisonResult
        switch sort {
        case .name:
            order = lhs.name.localizedCompare(rhs.name)
        case .activity:
            order = WorkspaceStatus.lastActivity(lhs).at.compare(WorkspaceStatus.lastActivity(rhs).at)
        }
        if order == .orderedSame {
            return lhs.id.localizedCompare(rhs.id) == .orderedAscending
        }
        return sortDirection == .ascending ? order == .orderedAscending : order == .orderedDescending
    }

    private func restartPollingWindowIfNeeded() {
        let current = currentStartingGenerations()
        guard !current.isEmpty else { return }
        startingGenerations = current
        pollingWindowStart = clock.now()
        isPollingPaused = false
        schedulePollingIfNeeded()
    }

    private func reconcilePollingWindow(forceRestart: Bool) {
        let current = currentStartingGenerations()
        if forceRestart || current != startingGenerations {
            startingGenerations = current
            pollingWindowStart = current.isEmpty ? nil : clock.now()
            isPollingPaused = false
        }
        if current.isEmpty {
            pollingTaskGeneration += 1
            pollingTask?.cancel()
            pollingTask = nil
        } else {
            schedulePollingIfNeeded()
        }
    }

    private func currentStartingGenerations() -> Set<String> {
        Set(workspaces.flatMap(WorkspaceStatus.startingGenerations))
    }

    private func schedulePollingIfNeeded() {
        guard pollingIsActive, pollingTask == nil, !startingGenerations.isEmpty else { return }
        if pollingWindowStart == nil {
            pollingWindowStart = clock.now()
        }
        guard nextPollingDelay() != nil else { return }
        pollingTaskGeneration += 1
        let generation = pollingTaskGeneration
        pollingTask = Task { [weak self] in
            guard let self else { return }
            while !Task.isCancelled {
                guard let delay = self.nextPollingDelay() else { break }
                do {
                    try await self.clock.sleep(for: delay)
                } catch {
                    break
                }
                guard !Task.isCancelled else { break }
                await self.refresh(restartPollingWindow: false)
            }
            if self.pollingTaskGeneration == generation {
                self.pollingTask = nil
            }
        }
    }

    private func nextPollingDelay() -> TimeInterval? {
        guard pollingIsActive, !startingGenerations.isEmpty, let pollingWindowStart else { return nil }
        let elapsed = max(0, clock.now().timeIntervalSince(pollingWindowStart))
        guard let delay = policy.nextDelay(elapsed: elapsed) else {
            if !isPollingPaused {
                isPollingPaused = true
                notifyChange()
            }
            return nil
        }
        return delay
    }

    private func notifyChange() {
        onChange?()
    }
}
