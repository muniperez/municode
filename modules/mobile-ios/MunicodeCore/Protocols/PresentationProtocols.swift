// SPDX-License-Identifier: MPL-2.0

import Foundation

/// Opens browser content in-app (`SFSafariViewController`) for CLI sign-in, T3 launch, and T3 Connect handoff.
@MainActor
public protocol BrowserPresenterProtocol: AnyObject, Sendable {
    /// Presents `url`. `onDismiss` runs once when the user closes the browser or `dismiss()` is called.
    func present(url: URL, onDismiss: (@MainActor @Sendable () -> Void)?)
    /// Dismisses the browser if presented; no-op otherwise.
    func dismiss()
}

/// Opens T3 (`service: "t3"`) for a running, ready VM. Implemented by `T3LaunchService` in the T3Connect feature.
@MainActor
public protocol T3LaunchServiceProtocol: AnyObject, Sendable {
    /// Requests a launch URL, validates it with `LaunchURLValidator`, and presents it. Throws `MunicodeApiError`.
    /// Never starts a stopped VM.
    func openT3(session: ActiveSession, workspace: DevelopmentWorkspace, vm: DevelopmentWorkspaceVm) async throws
}

/// Abstracts time for adaptive polling so view models are testable.
public protocol PollingClock: Sendable {
    func now() -> Date
    /// Suspends for `seconds`; throws `CancellationError` when the task is cancelled.
    func sleep(for seconds: TimeInterval) async throws
}

public struct SystemPollingClock: PollingClock {
    public init() {}

    public func now() -> Date { Date() }

    public func sleep(for seconds: TimeInterval) async throws {
        try await Task.sleep(for: .seconds(seconds))
    }
}

// MARK: - Feature routing (implemented by `RootCoordinator`)

@MainActor
public protocol WorkspacesListRouting: AnyObject {
    func workspacesListDidRequestInstances()
    func workspacesListDidRequestAddInstance()
    func workspacesListDidRequestCreateWorkspace()
    func workspacesListDidSelect(_ workspace: DevelopmentWorkspace)
}

@MainActor
public protocol InstancesSheetRouting: AnyObject {
    /// The active instance changed (added, switched, or removed). Nil when no instances remain.
    func instancesSheetDidChangeActiveInstance(_ instance: InstanceConfig?)
    func instancesSheetDidClose()
}

@MainActor
public protocol CreateWorkspaceRouting: AnyObject {
    func createWorkspaceDidCreate(_ workspace: DevelopmentWorkspace)
    func createWorkspaceDidCancel()
}

@MainActor
public protocol WorkspaceDetailRouting: AnyObject {
    /// Permanent deletion was accepted (`200` deleted or `202` deleting).
    func workspaceDetailDidDelete(_ workspace: DevelopmentWorkspace)
    /// A mutation returned `403`; the coordinator marks the instance read-only.
    func workspaceDetailDidDetectWriteDenied()
}
