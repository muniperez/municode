// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import MunicodeUI
import UIKit

/// Application entry point. The scene delegate builds the live environment and the root coordinator.
@MainActor
public final class AppDelegate: UIResponder, UIApplicationDelegate {
    public func application(
        _ application: UIApplication,
        configurationForConnecting connectingSceneSession: UISceneSession,
        options: UIScene.ConnectionOptions
    ) -> UISceneConfiguration {
        let configuration = UISceneConfiguration(name: "Default", sessionRole: connectingSceneSession.role)
        configuration.delegateClass = SceneDelegate.self
        return configuration
    }
}

@MainActor
public final class SceneDelegate: UIResponder, UIWindowSceneDelegate {
    public var window: UIWindow?
    private var coordinator: RootCoordinator?

    public func scene(_ scene: UIScene, willConnectTo session: UISceneSession,
                      options connectionOptions: UIScene.ConnectionOptions) {
        guard let windowScene = scene as? UIWindowScene else { return }
        let window = UIWindow(windowScene: windowScene)
        self.window = window
        let browser = SafariBrowserPresenter { [weak window] in window?.rootViewController }
        do {
            let environment = try AppEnvironment.live(browser: browser)
            let coordinator = RootCoordinator(
                store: environment.store, factory: LiveFeatureFactory(environment: environment))
            MunicodeNavigationStyle.apply(to: coordinator.navigationController)
            window.rootViewController = coordinator.navigationController
            self.coordinator = coordinator
            Task { await coordinator.start() }
        } catch {
            window.rootViewController = StartupFailureViewController(error: error)
        }
        window.makeKeyAndVisible()
    }

    public func sceneDidBecomeActive(_ scene: UIScene) {
        coordinator?.sceneDidBecomeActive()
    }

    public func sceneWillResignActive(_ scene: UIScene) {
        coordinator?.sceneWillResignActive()
    }
}

/// Shown when saved instance state cannot be read. Secrets stay in the Keychain.
@MainActor
final class StartupFailureViewController: UIViewController {
    private let error: any Error

    init(error: any Error) {
        self.error = error
        super.init(nibName: nil, bundle: nil)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { nil }

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .systemBackground
        var content = UIContentUnavailableConfiguration.empty()
        content.image = UIImage(systemName: "exclamationmark.triangle")
        content.text = "Municode couldn't load saved instances"
        content.secondaryText = String(describing: error)
        contentUnavailableConfiguration = content
    }
}
