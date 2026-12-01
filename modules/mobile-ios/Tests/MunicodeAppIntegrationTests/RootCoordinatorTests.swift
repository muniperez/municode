// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import Testing
import UIKit
@testable import MunicodeApp

@MainActor
private final class StubScreen: UIViewController, RootLifecycleObserving {
    let kind: String
    let session: ActiveSession?
    var activeEvents: [Bool] = []

    init(kind: String, session: ActiveSession?) {
        self.kind = kind
        self.session = session
        super.init(nibName: nil, bundle: nil)
    }

    required init?(coder: NSCoder) { nil }

    func sceneDidBecomeActive() { activeEvents.append(true) }
    func sceneWillResignActive() { activeEvents.append(false) }
}

@MainActor
private final class StubFactory: RootFeatureFactory {
    var made: [String] = []
    var addModeRequests: [Bool] = []
    var onWriteDenied: (@MainActor () -> Void)?

    func makeWorkspacesList(session: ActiveSession?, router: any WorkspacesListRouting,
                            onWriteDenied: @escaping @MainActor () -> Void) -> UIViewController {
        made.append("list")
        self.onWriteDenied = onWriteDenied
        return StubScreen(kind: "list", session: session)
    }

    func makeInstancesSheet(startInAddMode: Bool, router: any InstancesSheetRouting) -> UIViewController {
        made.append("instances")
        addModeRequests.append(startInAddMode)
        return StubScreen(kind: "instances", session: nil)
    }

    func makeCreateWorkspace(session: ActiveSession, router: any CreateWorkspaceRouting,
                             onWriteDenied: @escaping @MainActor () -> Void) -> UIViewController {
        made.append("create")
        return StubScreen(kind: "create", session: session)
    }

    func makeWorkspaceDetail(session: ActiveSession, workspace: DevelopmentWorkspace,
                             router: any WorkspaceDetailRouting) -> UIViewController {
        made.append("detail:\(workspace.id)")
        return StubScreen(kind: "detail", session: session)
    }
}

@MainActor
@Suite("Root coordinator")
struct RootCoordinatorTests {
    private func rootScreen(_ coordinator: RootCoordinator) throws -> StubScreen {
        try #require(coordinator.navigationController.viewControllers.first as? StubScreen)
    }

    @Test func coldLaunchWithoutInstancesOpensAddInstance() async throws {
        let factory = StubFactory()
        let coordinator = RootCoordinator(store: MockInstanceStore(), factory: factory)
        await coordinator.start()

        #expect(factory.made == ["list", "instances"])
        #expect(factory.addModeRequests == [true])
        #expect(try rootScreen(coordinator).session == nil)
        #expect(coordinator.navigationController.navigationBar.prefersLargeTitles)
    }

    @Test func coldLaunchWithSavedInstanceLoadsWorkspaces() async throws {
        let factory = StubFactory()
        let coordinator = RootCoordinator(store: MockInstanceStore.signedIn(), factory: factory)
        await coordinator.start()

        #expect(factory.made == ["list"])
        #expect(try rootScreen(coordinator).session?.instance.id == MockFixtures.instance.id)
    }

    @Test func selectingWorkspacePushesDetailAndCreateIsGatedByWriteAccess() async throws {
        let factory = StubFactory()
        let coordinator = RootCoordinator(store: MockInstanceStore.signedIn(), factory: factory)
        await coordinator.start()

        coordinator.workspacesListDidSelect(MockFixtures.readyWorkspace)
        coordinator.workspacesListDidRequestCreateWorkspace()
        #expect(factory.made == ["list", "detail:ws_ready", "create"])
        #expect(coordinator.navigationController.viewControllers.count == 2)

        let readOnly = MockInstanceStore(
            instances: [MockFixtures.readOnlyInstance],
            tokens: [MockFixtures.readOnlyInstance.id: MockFixtures.token])
        let readOnlyFactory = StubFactory()
        let readOnlyCoordinator = RootCoordinator(store: readOnly, factory: readOnlyFactory)
        await readOnlyCoordinator.start()
        readOnlyCoordinator.workspacesListDidRequestCreateWorkspace()
        #expect(!readOnlyFactory.made.contains("create"))
    }

    @Test func writeDeniedPersistsReadOnlyAndRebuildsList() async throws {
        let store = MockInstanceStore.signedIn()
        let factory = StubFactory()
        let coordinator = RootCoordinator(store: store, factory: factory)
        await coordinator.start()

        coordinator.workspaceDetailDidDetectWriteDenied()
        await coordinator.waitForPendingReload()

        #expect(await store.stored.first?.writeDenied == true)
        #expect(try rootScreen(coordinator).session?.instance.canWriteWorkspaces == false)
        #expect(factory.made == ["list", "list"])

        factory.onWriteDenied?()
        await coordinator.waitForPendingReload()
        #expect(factory.made == ["list", "list"], "Already read-only; no second rebuild")
    }

    @Test func switchingInstanceReloadsSessionAndRemovingLastShowsEmptyState() async throws {
        let second = InstanceConfig(
            consoleBaseURL: URL(string: "https://console.other.example"),
            apiBaseURL: URL(string: "https://api.other.example")!, organization: MockFixtures.organization,
            authMethod: .cliLogin, scopes: [ApiKeyScope.workspacesWrite])
        let store = MockInstanceStore(
            instances: [MockFixtures.instance, second],
            tokens: [MockFixtures.instance.id: MockFixtures.token, second.id: "second-token"])
        let factory = StubFactory()
        let coordinator = RootCoordinator(store: store, factory: factory)
        await coordinator.start()

        try await store.setActive(second.id)
        coordinator.instancesSheetDidChangeActiveInstance(second)
        await coordinator.waitForPendingReload()
        #expect(try rootScreen(coordinator).session?.instance.id == second.id)

        coordinator.instancesSheetDidChangeActiveInstance(second)
        await coordinator.waitForPendingReload()
        #expect(factory.made.filter { $0 == "list" }.count == 2, "Unchanged instance does not rebuild")

        try await store.remove(second.id)
        try await store.remove(MockFixtures.instance.id)
        coordinator.instancesSheetDidChangeActiveInstance(nil)
        await coordinator.waitForPendingReload()
        #expect(try rootScreen(coordinator).session == nil)
    }

    @Test func lifecycleTransitionsReachPollingScreens() async throws {
        let factory = StubFactory()
        let coordinator = RootCoordinator(store: MockInstanceStore.signedIn(), factory: factory)
        await coordinator.start()
        coordinator.workspacesListDidSelect(MockFixtures.readyWorkspace)

        coordinator.sceneWillResignActive()
        coordinator.sceneDidBecomeActive()

        let screens = coordinator.navigationController.viewControllers.compactMap { $0 as? StubScreen }
        #expect(screens.count == 2)
        #expect(screens[0].activeEvents.isEmpty, "The hidden list must not resume polling")
        #expect(screens[1].activeEvents == [false, true])
        #expect(coordinator.isActive)
    }

    @Test func deleteReturnsToList() async throws {
        let factory = StubFactory()
        let coordinator = RootCoordinator(store: MockInstanceStore.signedIn(), factory: factory)
        await coordinator.start()
        coordinator.workspacesListDidSelect(MockFixtures.readyWorkspace)

        coordinator.workspaceDetailDidDelete(MockFixtures.readyWorkspace)
        #expect(coordinator.navigationController.viewControllers.count == 1)
        #expect(try rootScreen(coordinator).kind == "list")
    }
}
