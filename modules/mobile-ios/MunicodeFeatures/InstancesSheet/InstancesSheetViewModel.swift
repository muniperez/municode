// SPDX-License-Identifier: MPL-2.0

import Foundation
import MunicodeCore

@MainActor
public final class InstancesSheetViewModel {
    public enum AddMode: Sendable, Equatable {
        case browser
        case apiKey
    }

    public private(set) var instances: [InstanceConfig] = []
    public private(set) var activeInstanceId: UUID?
    public private(set) var urlText = ""
    public private(set) var discoveredInstance: DiscoveredInstance?
    public private(set) var addMode: AddMode = .browser
    public private(set) var isDiscovering = false
    public private(set) var isSigningIn = false
    public private(set) var cliLoginProgress: CliLoginProgress?
    public private(set) var errorMessage: String?

    public var onChange: (@MainActor () -> Void)?
    public var onActiveInstanceChange: (@MainActor (InstanceConfig?) -> Void)?

    private let store: any InstanceStoreProtocol
    private let discoveryService: any InstanceDiscoveryServiceProtocol
    private let authCoordinator: any InstanceAuthCoordinatorProtocol
    private var browserSignInTask: Task<InstanceConfig, any Error>?
    private var browserSignInId: UUID?

    public init(
        store: any InstanceStoreProtocol,
        discoveryService: any InstanceDiscoveryServiceProtocol,
        authCoordinator: any InstanceAuthCoordinatorProtocol
    ) {
        self.store = store
        self.discoveryService = discoveryService
        self.authCoordinator = authCoordinator
    }

    deinit {
        browserSignInTask?.cancel()
    }

    public var activeInstance: InstanceConfig? {
        guard let activeInstanceId else { return nil }
        return instances.first { $0.id == activeInstanceId }
    }

    public var isBrowserSigningIn: Bool {
        browserSignInTask != nil
    }

    public func load() async {
        await reload(notifyActiveChange: false)
    }

    public func updateURLText(_ value: String) {
        urlText = value
        if discoveredInstance != nil {
            discoveredInstance = nil
            addMode = .browser
            cliLoginProgress = nil
            errorMessage = nil
            notifyChange()
        }
    }

    public func selectAddMode(_ mode: AddMode) {
        addMode = mode
        errorMessage = nil
        notifyChange()
    }

    public func discover() async {
        await discover(urlText)
    }

    public func discover(_ input: String) async {
        guard !isDiscovering, !isSigningIn else { return }
        urlText = input.trimmingCharacters(in: .whitespacesAndNewlines)
        discoveredInstance = nil
        errorMessage = nil
        isDiscovering = true
        notifyChange()

        do {
            discoveredInstance = try await discoveryService.discover(urlText)
            addMode = .browser
        } catch {
            errorMessage = Self.message(for: error)
        }

        isDiscovering = false
        notifyChange()
    }

    public func signInWithBrowser(browser: any BrowserPresenterProtocol) async {
        guard let discoveredInstance, browserSignInTask == nil else { return }
        let signInId = UUID()
        browserSignInId = signInId
        isSigningIn = true
        cliLoginProgress = nil
        errorMessage = nil
        notifyChange()

        let authCoordinator = self.authCoordinator
        let task = Task {
            try await authCoordinator.signInWithBrowser(
                discoveredInstance,
                browser: browser,
                progress: { [weak self] progress in
                    Task { @MainActor [weak self] in
                        guard self?.browserSignInId == signInId else { return }
                        self?.cliLoginProgress = progress
                        self?.notifyChange()
                    }
                })
        }
        browserSignInTask = task

        do {
            _ = try await task.value
            finishSignIn(resetForm: true)
            await reload(notifyActiveChange: true)
        } catch {
            let shouldShowError = !Self.isCancellation(error)
            finishSignIn(resetForm: false)
            if shouldShowError {
                errorMessage = Self.message(for: error)
            }
            notifyChange()
        }
    }

    public func cancelBrowserSignIn() {
        browserSignInTask?.cancel()
    }

    public func signInWithAPIKey(_ token: String) async {
        guard let discoveredInstance, !isSigningIn else { return }
        let trimmedToken = token.trimmingCharacters(in: .whitespacesAndNewlines)
        isSigningIn = true
        errorMessage = nil
        notifyChange()

        do {
            _ = try await authCoordinator.signInWithAPIKey(discoveredInstance, token: trimmedToken)
            finishSignIn(resetForm: true)
            await reload(notifyActiveChange: true)
        } catch {
            finishSignIn(resetForm: false)
            errorMessage = Self.message(for: error)
            notifyChange()
        }
    }

    public func setActive(_ id: UUID) async {
        guard id != activeInstanceId else { return }
        do {
            try await store.setActive(id)
            await reload(notifyActiveChange: true)
        } catch {
            errorMessage = Self.message(for: error)
            notifyChange()
        }
    }

    public func delete(_ id: UUID) async {
        do {
            let activeChanged = id == activeInstanceId
            try await store.remove(id)
            await reload(notifyActiveChange: activeChanged)
        } catch {
            errorMessage = Self.message(for: error)
            notifyChange()
        }
    }

    private func reload(notifyActiveChange: Bool) async {
        async let loadedInstances = store.instances()
        async let loadedActiveId = store.activeInstanceId()
        instances = await loadedInstances
        activeInstanceId = await loadedActiveId
        notifyChange()
        if notifyActiveChange {
            onActiveInstanceChange?(activeInstance)
        }
    }

    private func finishSignIn(resetForm: Bool) {
        browserSignInTask = nil
        browserSignInId = nil
        isSigningIn = false
        cliLoginProgress = nil
        if resetForm {
            urlText = ""
            discoveredInstance = nil
            addMode = .browser
        }
    }

    private func notifyChange() {
        onChange?()
    }

    private static func isCancellation(_ error: any Error) -> Bool {
        if error is CancellationError { return true }
        return (error as? InstanceAuthError) == .cancelled
    }

    static func message(for error: any Error) -> String {
        if let error = error as? InstanceDiscoveryError { return error.userMessage }
        if let error = error as? InstanceAuthError { return error.userMessage }
        if let error = error as? MunicodeApiError { return error.userMessage }
        return "Something went wrong. Try again."
    }
}
