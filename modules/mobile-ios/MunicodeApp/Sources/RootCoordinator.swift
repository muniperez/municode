// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import UIKit

/// A screen that owns adaptive polling and must pause it while the app is in the background.
@MainActor
public protocol RootLifecycleObserving: AnyObject {
    func sceneDidBecomeActive()
    func sceneWillResignActive()
}

/// Builds feature screens. The live factory wires the real feature modules; tests inject stubs.
@MainActor
public protocol RootFeatureFactory: AnyObject {
    func makeWorkspacesList(session: ActiveSession?, router: any WorkspacesListRouting,
                            onWriteDenied: @escaping @MainActor () -> Void) -> UIViewController
    func makeInstancesSheet(startInAddMode: Bool, router: any InstancesSheetRouting) -> UIViewController
    func makeCreateWorkspace(session: ActiveSession, router: any CreateWorkspaceRouting,
                             onWriteDenied: @escaping @MainActor () -> Void) -> UIViewController
    func makeWorkspaceDetail(session: ActiveSession, workspace: DevelopmentWorkspace,
                             router: any WorkspaceDetailRouting) -> UIViewController
}

/// Owns the single navigation stack (large titles, no tab bar) and routes between features.
@MainActor
public final class RootCoordinator {
    public let navigationController: UINavigationController
    private let store: any InstanceStoreProtocol
    private let factory: any RootFeatureFactory
    private(set) var session: ActiveSession?
    private(set) var isActive = true
    private var loadTask: Task<Void, Never>?

    public init(store: any InstanceStoreProtocol, factory: any RootFeatureFactory,
                navigationController: UINavigationController = UINavigationController()) {
        self.store = store
        self.factory = factory
        self.navigationController = navigationController
        navigationController.navigationBar.prefersLargeTitles = true
    }

    /// Loads the active instance. With no instances, shows the list's empty state and opens Add Instance.
    public func start() async {
        session = try? await store.activeSession()
        showWorkspacesList()
        if session == nil { presentInstancesSheet(addMode: true) }
    }

    // MARK: Lifecycle

    /// Only the visible screen polls; screens below it stop polling in `viewWillDisappear`.
    public func sceneDidBecomeActive() {
        isActive = true
        visibleObserver()?.sceneDidBecomeActive()
    }

    public func sceneWillResignActive() {
        isActive = false
        visibleObserver()?.sceneWillResignActive()
    }

    private func visibleObserver() -> (any RootLifecycleObserving)? {
        navigationController.topViewController as? any RootLifecycleObserving
    }

    // MARK: Navigation

    private func showWorkspacesList() {
        let list = factory.makeWorkspacesList(session: session, router: self) { [weak self] in
            self?.markWriteDenied()
        }
        navigationController.setViewControllers([list], animated: false)
    }

    private func presentInstancesSheet(addMode: Bool) {
        let sheet = factory.makeInstancesSheet(startInAddMode: addMode, router: self)
        presentSheet(sheet, detents: [.medium(), .large()])
    }

    private func presentSheet(_ content: UIViewController, detents: [UISheetPresentationController.Detent]) {
        let host = content is UINavigationController ? content : UINavigationController(rootViewController: content)
        host.modalPresentationStyle = .pageSheet
        if let sheet = host.sheetPresentationController {
            sheet.detents = detents
            sheet.prefersGrabberVisible = true
        }
        topViewController().present(host, animated: true)
    }

    private func topViewController() -> UIViewController {
        var top: UIViewController = navigationController
        while let next = top.presentedViewController, !next.isBeingDismissed { top = next }
        return top
    }

    private func dismissPresented(completion: (@MainActor @Sendable () -> Void)? = nil) {
        guard navigationController.presentedViewController != nil else {
            completion?()
            return
        }
        navigationController.dismiss(animated: true, completion: completion)
    }

    /// Reloads the active session from the store and rebuilds the stack for it.
    private func reloadSession() {
        loadTask?.cancel()
        loadTask = Task { [weak self] in await self?.performReload() }
    }

    private func performReload() async {
        let next = try? await store.activeSession()
        guard !Task.isCancelled else { return }
        session = next
        showWorkspacesList()
    }

    /// A mutation returned `403 forbidden`: persist read-only mode for this instance and rebuild the screens.
    private func markWriteDenied() {
        guard var instance = session?.instance, !instance.writeDenied else { return }
        instance.writeDenied = true
        loadTask?.cancel()
        loadTask = Task { [weak self, store] in
            try? await store.update(instance)
            await self?.performReload()
        }
    }

    /// Awaits any in-flight session reload. Used by integration tests.
    func waitForPendingReload() async {
        await loadTask?.value
    }
}

extension RootCoordinator: WorkspacesListRouting {
    public func workspacesListDidRequestInstances() { presentInstancesSheet(addMode: false) }

    public func workspacesListDidRequestAddInstance() { presentInstancesSheet(addMode: true) }

    public func workspacesListDidRequestCreateWorkspace() {
        guard let session, session.instance.canWriteWorkspaces else { return }
        let create = factory.makeCreateWorkspace(session: session, router: self) { [weak self] in
            self?.markWriteDenied()
        }
        presentSheet(create, detents: [.large()])
    }

    public func workspacesListDidSelect(_ workspace: DevelopmentWorkspace) {
        guard let session else { return }
        let detail = factory.makeWorkspaceDetail(session: session, workspace: workspace, router: self)
        navigationController.pushViewController(detail, animated: true)
    }
}

extension RootCoordinator: InstancesSheetRouting {
    public func instancesSheetDidChangeActiveInstance(_ instance: InstanceConfig?) {
        guard instance != session?.instance else { return }
        reloadSession()
    }

    public func instancesSheetDidClose() { dismissPresented() }
}

extension RootCoordinator: CreateWorkspaceRouting {
    public func createWorkspaceDidCreate(_ workspace: DevelopmentWorkspace) {
        dismissPresented { [weak self] in
            guard let self else { return }
            self.showWorkspacesList()
            self.workspacesListDidSelect(workspace)
        }
    }

    public func createWorkspaceDidCancel() { dismissPresented() }
}

extension RootCoordinator: WorkspaceDetailRouting {
    public func workspaceDetailDidDelete(_ workspace: DevelopmentWorkspace) {
        showWorkspacesList()
    }

    public func workspaceDetailDidDetectWriteDenied() { markWriteDenied() }
}
