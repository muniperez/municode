// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import MunicodeFeatures
import UIKit

/// Live services shared by every screen.
@MainActor
public final class AppEnvironment {
    public let api: any MunicodeAPIClientProtocol
    public let store: any InstanceStoreProtocol
    public let discovery: any InstanceDiscoveryServiceProtocol
    public let auth: any InstanceAuthCoordinatorProtocol
    public let browser: any BrowserPresenterProtocol
    public let t3Launcher: any T3LaunchServiceProtocol
    public let t3Connect: any T3ConnectModuleProtocol

    public init(api: any MunicodeAPIClientProtocol, store: any InstanceStoreProtocol,
                browser: any BrowserPresenterProtocol) {
        self.api = api
        self.store = store
        self.browser = browser
        discovery = InstanceDiscoveryService(apiClient: api)
        auth = InstanceAuthCoordinator(apiClient: api, store: store)
        t3Launcher = T3LaunchService(api: api, browser: browser)
        t3Connect = T3ConnectHandoffService(browser: browser)
    }

    /// Production wiring: `URLSession`, Keychain secrets, and instance metadata in `UserDefaults`.
    public static func live(browser: any BrowserPresenterProtocol) throws -> AppEnvironment {
        let store = try InstanceStore(secretStore: KeychainSecretStore())
        return AppEnvironment(api: MunicodeAPIClient(), store: store, browser: browser)
    }
}

/// Builds the real feature screens.
@MainActor
public final class LiveFeatureFactory: RootFeatureFactory {
    private let environment: AppEnvironment

    public init(environment: AppEnvironment) {
        self.environment = environment
    }

    public func makeWorkspacesList(session: ActiveSession?, router: any WorkspacesListRouting,
                                   onWriteDenied: @escaping @MainActor () -> Void) -> UIViewController {
        let viewModel = WorkspacesListViewModel(session: session, api: environment.api)
        viewModel.onWriteDenied = { onWriteDenied() }
        return WorkspacesListViewController(viewModel: viewModel, routing: router)
    }

    public func makeInstancesSheet(startInAddMode: Bool, router: any InstancesSheetRouting) -> UIViewController {
        InstancesSheetViewController(
            store: environment.store, discoveryService: environment.discovery,
            authCoordinator: environment.auth, router: router)
    }

    public func makeCreateWorkspace(session: ActiveSession, router: any CreateWorkspaceRouting,
                                    onWriteDenied: @escaping @MainActor () -> Void) -> UIViewController {
        CreateWorkspaceViewController(session: session, api: environment.api, routing: router, onWriteDenied: onWriteDenied)
    }

    public func makeWorkspaceDetail(session: ActiveSession, workspace: DevelopmentWorkspace,
                                    router: any WorkspaceDetailRouting) -> UIViewController {
        let viewModel = WorkspaceDetailViewModel(
            session: session, workspace: workspace, api: environment.api, t3Launcher: environment.t3Launcher)
        return WorkspaceDetailViewController(viewModel: viewModel, routing: router, t3ConnectModule: environment.t3Connect)
    }
}

extension WorkspacesListViewController: RootLifecycleObserving {}
extension WorkspaceDetailViewController: RootLifecycleObserving {}
