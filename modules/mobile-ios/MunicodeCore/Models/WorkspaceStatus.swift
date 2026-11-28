// SPDX-License-Identifier: MPL-2.0

import Foundation

// Port of `modules/dashboard/app/modules/Workspaces/workspaceCollection.ts` and `vmStartup` in
// `WorkspaceVmStartup.tsx`. Keep values and labels identical to the web dashboard.

public enum PhaseCategory: String, Sendable, CaseIterable {
    case ready
    case stopped
    case starting
    case stopping
    case attention
    case unavailable
}

public struct PhaseState: Sendable, Equatable, Hashable {
    public var value: PhaseCategory
    public var label: String

    public init(value: PhaseCategory, label: String) {
        self.value = value
        self.label = label
    }
}

public enum EphemeralSummaryState: String, Sendable, CaseIterable {
    case unavailable
    case none
    case attention
    case running
    case transitioning
    case stopped
}

public struct EphemeralSummary: Sendable, Equatable, Hashable {
    public var state: EphemeralSummaryState
    public var label: String

    public init(state: EphemeralSummaryState, label: String) {
        self.state = state
        self.label = label
    }
}

public enum PermanentDeletionState: String, Sendable {
    case deleting
    case deleted
    case failed
}

public struct StartupStage: Sendable, Equatable, Hashable {
    public var id: String
    public var label: String

    public init(id: String, label: String) {
        self.id = id
        self.label = label
    }

    public static let all: [StartupStage] = [
        StartupStage(id: "preparing_vm", label: "Preparing VM"),
        StartupStage(id: "preparing_storage", label: "Preparing storage"),
        StartupStage(id: "setting_up", label: "Setting up VM"),
        StartupStage(id: "checking_readiness", label: "Checking readiness"),
        StartupStage(id: "ready", label: "Ready"),
    ]
}

public struct VmStartup: Sendable, Equatable, Hashable {
    public var ready: Bool
    public var failed: Bool
    public var starting: Bool
    /// A blocked/failed start that the worker is still retrying; shown as starting, not failed.
    public var reconciling: Bool
    /// Applicable stages; `preparing_storage` applies to primary VMs only.
    public var stages: [StartupStage]
    /// Index of the current stage in `stages`, or nil when unknown or already ready.
    public var current: Int?

    public init(vm: DevelopmentWorkspaceVm) {
        ready = vm.phase == "ready" && vm.desiredState == "running" && vm.errorCode == nil
        let stopping = ["draining", "detaching", "deleting", "awaiting_git_save", "stopping"].contains(vm.phase)
        let unsettled = vm.desiredState == "running" && ["blocked", "failed"].contains(vm.phase)
        reconciling = unsettled && (vm.startupOperationStatus == "pending" || vm.startupOperationStatus == "running")
        failed = unsettled && !reconciling
        starting = reconciling
            || (vm.desiredState == "running" && vm.errorCode == nil && !ready && !failed && !stopping
                && vm.phase != "stopped")
        stages = StartupStage.all.filter { vm.kind == "primary" || $0.id != "preparing_storage" }
        current = stages.firstIndex { $0.id != "ready" && $0.id == vm.startupStage }
    }
}

public enum WorkspaceStatus {
    public static func phase(_ phase: String?) -> PhaseState {
        switch phase {
        case "ready": return PhaseState(value: .ready, label: "Running")
        case "stopped": return PhaseState(value: .stopped, label: "Stopped")
        case "provisioning", "attaching", "bootstrapping", "enrolling", "starting":
            return PhaseState(value: .starting, label: "Starting")
        case "draining", "deleting", "stopping": return PhaseState(value: .stopping, label: "Stopping")
        case "awaiting_git_save": return PhaseState(value: .attention, label: "Git save blocked")
        case "blocked", "failed", "recovering": return PhaseState(value: .attention, label: "Needs attention")
        default: return PhaseState(value: .unavailable, label: "Unavailable")
        }
    }

    public static func vmState(_ vm: DevelopmentWorkspaceVm) -> PhaseState {
        VmStartup(vm: vm).reconciling ? PhaseState(value: .starting, label: "Starting") : phase(vm.phase)
    }

    public static func primaryVm(_ workspace: DevelopmentWorkspace) -> DevelopmentWorkspaceVm? {
        workspace.vms?.first { $0.id == workspace.primaryVmId && $0.kind == "primary" }
            ?? workspace.vms?.first { $0.kind == "primary" }
    }

    public static func ephemeralVms(_ workspace: DevelopmentWorkspace) -> [DevelopmentWorkspaceVm] {
        workspace.vms?.filter { $0.kind == "ephemeral" } ?? []
    }

    /// Ordinary compute deletion also reports a `deleting` VM phase; only volume status marks permanent deletion.
    public static func permanentDeletion(_ workspace: DevelopmentWorkspace) -> PermanentDeletionState? {
        if workspace.volumeStatus == "deleted" { return .deleted }
        guard workspace.volumeStatus == "deleting" else { return nil }
        return primaryVm(workspace)?.phase == "delete_failed" || workspace.phase == "delete_failed"
            ? .failed : .deleting
    }

    public static func primaryState(_ workspace: DevelopmentWorkspace) -> PhaseState {
        switch permanentDeletion(workspace) {
        case .deleting: return PhaseState(value: .stopping, label: "Deleting environment")
        case .failed: return PhaseState(value: .attention, label: "Deletion failed")
        default: break
        }
        return primaryVm(workspace).map(vmState) ?? phase(nil)
    }

    public static func ephemeralSummary(_ workspace: DevelopmentWorkspace) -> EphemeralSummary {
        guard let vms = workspace.vms else { return EphemeralSummary(state: .unavailable, label: "Unavailable") }
        let siblings = vms.filter { $0.kind == "ephemeral" }
        if siblings.isEmpty { return EphemeralSummary(state: .none, label: "None") }
        let unavailable = siblings.filter { vmState($0).value == .unavailable }.count
        let unknown = unavailable > 0 ? " · \(unavailable) unavailable" : ""
        let attention = siblings.filter {
            vmState($0).value == .attention || ($0.errorCode != nil && !VmStartup(vm: $0).reconciling)
        }.count
        if attention > 0 {
            return EphemeralSummary(state: .attention, label: "\(attention) needs attention\(unknown)")
        }
        let running = siblings.filter { $0.phase == "ready" }.count
        if running > 0 {
            let total = siblings.count > running ? " · \(siblings.count) total" : ""
            return EphemeralSummary(state: .running, label: "\(running) running\(unknown)\(total)")
        }
        let transitioning = siblings.filter { [PhaseCategory.starting, .stopping].contains(vmState($0).value) }.count
        if transitioning > 0 {
            return EphemeralSummary(state: .transitioning, label: "\(transitioning) starting or stopping\(unknown)")
        }
        if unavailable > 0 { return EphemeralSummary(state: .unavailable, label: "Unavailable") }
        return EphemeralSummary(state: .stopped, label: "\(siblings.count) stopped")
    }

    /// Latest workspace or VM activity, falling back to the creation time.
    public static func lastActivity(_ workspace: DevelopmentWorkspace) -> (at: Date, source: LastActivitySource) {
        let dates = ([workspace.lastActivityAt] + (workspace.vms ?? []).map(\.lastActivityAt)).compactMap { $0 }
        if let latest = dates.max() { return (latest, .activity) }
        return (workspace.createdAt, .created)
    }

    /// VMs that drive adaptive polling (`startAfterStop || starting`), keyed as `vmId:generation`.
    public static func startingGenerations(_ workspace: DevelopmentWorkspace) -> [String] {
        (workspace.vms ?? []).filter { $0.startAfterStop == true || VmStartup(vm: $0).starting }
            .map { "\($0.id):\($0.generation)" }.sorted()
    }

    /// Whether T3 can be opened on this VM: running, ready, and without an error.
    public static func canOpenT3(_ vm: DevelopmentWorkspaceVm) -> Bool {
        vm.phase == "ready" && vm.desiredState == "running" && vm.errorCode == nil
    }
}

public enum LastActivitySource: String, Sendable {
    case activity
    case created
}
