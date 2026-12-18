// SPDX-License-Identifier: MPL-2.0

import Foundation

public final class MockSecretStore: SecretStoreProtocol, @unchecked Sendable {
    private let secrets = LockedValue<[UUID: String]>([:])

    public init(_ initial: [UUID: String] = [:]) { secrets.set(initial) }

    public var all: [UUID: String] { secrets.get() }

    public func setSecret(_ secret: String, for instanceId: UUID) throws { secrets.mutate { $0[instanceId] = secret } }
    public func secret(for instanceId: UUID) throws -> String? { secrets.get()[instanceId] }
    public func deleteSecret(for instanceId: UUID) throws { secrets.mutate { $0[instanceId] = nil } }
}

/// In-memory `InstanceStoreProtocol` backed by a `SecretStoreProtocol`.
public actor MockInstanceStore: InstanceStoreProtocol {
    public private(set) var stored: [InstanceConfig]
    public private(set) var activeId: UUID?
    public nonisolated let secrets: MockSecretStore

    public init(instances: [InstanceConfig] = [], activeId: UUID? = nil, tokens: [UUID: String] = [:]) {
        stored = instances
        self.activeId = activeId ?? instances.first?.id
        secrets = MockSecretStore(tokens)
    }

    /// A store with `MockFixtures.instance` active and its token saved.
    public static func signedIn() -> MockInstanceStore {
        MockInstanceStore(instances: [MockFixtures.instance], tokens: [MockFixtures.instance.id: MockFixtures.token])
    }

    public func instances() async -> [InstanceConfig] { stored }
    public func activeInstanceId() async -> UUID? { activeId }

    public func activeSession() async throws -> ActiveSession? {
        guard let activeId, let instance = stored.first(where: { $0.id == activeId }),
              let token = try secrets.secret(for: activeId) else { return nil }
        return ActiveSession(instance: instance, token: token)
    }

    public func add(_ instance: InstanceConfig, token: String) async throws {
        try secrets.setSecret(token, for: instance.id)
        if let index = stored.firstIndex(where: { $0.id == instance.id }) {
            stored[index] = instance
        } else {
            stored.append(instance)
        }
        activeId = instance.id
    }

    public func update(_ instance: InstanceConfig) async throws {
        guard let index = stored.firstIndex(where: { $0.id == instance.id }) else { return }
        stored[index] = instance
    }

    public func setActive(_ id: UUID) async throws {
        guard stored.contains(where: { $0.id == id }) else { return }
        activeId = id
    }

    public func remove(_ id: UUID) async throws {
        try secrets.deleteSecret(for: id)
        stored.removeAll { $0.id == id }
        if activeId == id { activeId = stored.first?.id }
    }

    public func token(for id: UUID) async throws -> String? { try secrets.secret(for: id) }
}

@MainActor
public final class MockBrowserPresenter: BrowserPresenterProtocol {
    public private(set) var presentedURLs: [URL] = []
    public private(set) var dismissCount = 0
    private var onDismiss: (@MainActor @Sendable () -> Void)?

    public init() {}

    public var isPresenting: Bool { onDismiss != nil }

    public func present(url: URL, onDismiss: (@MainActor @Sendable () -> Void)?) {
        presentedURLs.append(url)
        self.onDismiss = onDismiss ?? {}
    }

    public func dismiss() {
        dismissCount += 1
        finish()
    }

    /// Simulates the user closing the browser.
    public func simulateUserDismiss() { finish() }

    private func finish() {
        let callback = onDismiss
        onDismiss = nil
        callback?()
    }
}

/// Clock that returns from `sleep` immediately after advancing virtual time, recording each delay.
public final class MockPollingClock: PollingClock, @unchecked Sendable {
    private let state: LockedValue<(now: Date, sleeps: [TimeInterval])>

    public init(start: Date = MockFixtures.referenceDate) { state = LockedValue((start, [])) }

    public var sleeps: [TimeInterval] { state.get().sleeps }

    public func now() -> Date { state.get().now }

    public func advance(by seconds: TimeInterval) { state.mutate { $0.now.addTimeInterval(seconds) } }

    public func sleep(for seconds: TimeInterval) async throws {
        try Task.checkCancellation()
        state.mutate {
            $0.sleeps.append(seconds)
            $0.now.addTimeInterval(seconds)
        }
        await Task.yield()
        try Task.checkCancellation()
    }
}

@MainActor
public final class MockT3LaunchService: T3LaunchServiceProtocol {
    public private(set) var opened: [(workspaceId: String, vmId: String, generation: Int64)] = []
    public var error: MunicodeApiError?

    public init() {}

    public func openT3(session: ActiveSession, workspace: DevelopmentWorkspace, vm: DevelopmentWorkspaceVm) async throws {
        if let error { throw error }
        opened.append((workspace.id, vm.id, vm.generation))
    }
}

public final class MockInstanceDiscoveryService: InstanceDiscoveryServiceProtocol, @unchecked Sendable {
    private let handler: LockedValue<@Sendable (String) async throws -> DiscoveredInstance>
    private let inputs = LockedValue<[String]>([])

    public init(result: @escaping @Sendable (String) async throws -> DiscoveredInstance = { _ in
        DiscoveredInstance(consoleBaseURL: MockFixtures.consoleBaseURL, apiBaseURL: MockFixtures.apiBaseURL,
                           capabilities: MockFixtures.capabilities)
    }) {
        handler = LockedValue(result)
    }

    public var discoveredInputs: [String] { inputs.get() }
    public func setHandler(_ result: @escaping @Sendable (String) async throws -> DiscoveredInstance) { handler.set(result) }

    public func discover(_ input: String) async throws -> DiscoveredInstance {
        inputs.mutate { $0.append(input) }
        return try await handler.get()(input)
    }
}

/// Auth coordinator that saves a fixture-derived instance into `store`. Browser sign-in presents the login URL,
/// reports progress, and waits `browserDelay` seconds (cancellable) before succeeding.
public final class MockInstanceAuthCoordinator: InstanceAuthCoordinatorProtocol, @unchecked Sendable {
    private let store: any InstanceStoreProtocol
    private let failure = LockedValue<InstanceAuthError?>(nil)
    private let delay: TimeInterval

    public init(store: any InstanceStoreProtocol, browserDelay: TimeInterval = 0) {
        self.store = store
        delay = browserDelay
    }

    public func fail(with error: InstanceAuthError?) { failure.set(error) }

    public func signInWithBrowser(
        _ instance: DiscoveredInstance, browser: any BrowserPresenterProtocol,
        progress: @escaping @Sendable (CliLoginProgress) -> Void
    ) async throws -> InstanceConfig {
        let session = MockFixtures.cliLoginSession(now: Date())
        let loginURL = URL(string: session.loginUrl)!
        await browser.present(url: loginURL, onDismiss: nil)
        progress(.waitingForApproval(loginURL: loginURL, expiresAt: session.expiresAt))
        do {
            if delay > 0 { try await Task.sleep(for: .seconds(delay)) }
            try Task.checkCancellation()
        } catch {
            await browser.dismiss()
            throw InstanceAuthError.cancelled
        }
        await browser.dismiss()
        if let error = failure.get() { throw error }
        progress(.exchanging)
        let config = InstanceConfig(
            consoleBaseURL: instance.consoleBaseURL ?? MockFixtures.consoleBaseURL, apiBaseURL: instance.apiBaseURL,
            organization: MockFixtures.organization, accountEmail: MockFixtures.cliExchange.email,
            authMethod: .cliLogin, scopes: MockFixtures.cliExchange.scopes)
        try await store.add(config, token: MockFixtures.token)
        return config
    }

    public func signInWithAPIKey(_ instance: DiscoveredInstance, token: String) async throws -> InstanceConfig {
        if let error = failure.get() { throw error }
        guard !token.isEmpty else { throw InstanceAuthError.invalidToken }
        let config = InstanceConfig(
            consoleBaseURL: instance.consoleBaseURL, apiBaseURL: instance.apiBaseURL,
            organization: MockFixtures.apiKeyMe.organizations[0], authMethod: .apiKey, scopes: nil)
        try await store.add(config, token: token)
        return config
    }
}
