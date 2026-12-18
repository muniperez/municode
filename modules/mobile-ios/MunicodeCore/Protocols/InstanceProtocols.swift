// SPDX-License-Identifier: MPL-2.0

import Foundation

/// Stores one secret (API key) per instance. Implemented by `KeychainSecretStore` with
/// `kSecClassGenericPassword` and `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`.
public protocol SecretStoreProtocol: Sendable {
    func setSecret(_ secret: String, for instanceId: UUID) throws
    func secret(for instanceId: UUID) throws -> String?
    func deleteSecret(for instanceId: UUID) throws
}

/// Persists instance metadata and the active selection. Secrets go through `SecretStoreProtocol`.
public protocol InstanceStoreProtocol: Sendable {
    func instances() async -> [InstanceConfig]
    func activeInstanceId() async -> UUID?
    /// Active instance with its token, or nil when none is configured or its secret is missing.
    func activeSession() async throws -> ActiveSession?
    /// Adds or replaces an instance and its token, then makes it active.
    func add(_ instance: InstanceConfig, token: String) async throws
    /// Updates non-secret metadata, e.g. `writeDenied` after a `403`.
    func update(_ instance: InstanceConfig) async throws
    func setActive(_ id: UUID) async throws
    /// Removes the instance and its Keychain secret. If it was active, the first remaining instance becomes
    /// active, or none.
    func remove(_ id: UUID) async throws
    func token(for id: UUID) async throws -> String?
}

/// Result of probing a Console or API URL.
public struct DiscoveredInstance: Sendable, Equatable, Hashable {
    /// Known when the user entered a Console URL, or after CLI login reveals it through `loginUrl`.
    public var consoleBaseURL: URL?
    public var apiBaseURL: URL
    public var capabilities: AccountCapabilities

    public init(consoleBaseURL: URL?, apiBaseURL: URL, capabilities: AccountCapabilities) {
        self.consoleBaseURL = consoleBaseURL
        self.apiBaseURL = apiBaseURL
        self.capabilities = capabilities
    }
}

public enum InstanceDiscoveryError: Error, Sendable, Equatable {
    case invalidURL
    /// Only `https` origins are accepted (plain `http` is allowed for `localhost` in debug builds only).
    case insecureScheme
    case unreachable(String)
    /// `/health/ready` returned `503` or a non-ready status.
    case notReady
    /// `bootstrapState != "ready"`: the operator must finish setup on the console.
    case bootstrapIncomplete(state: String)

    public var userMessage: String {
        switch self {
        case .invalidURL: return "Enter a valid Console or API URL, such as https://console.example.com."
        case .insecureScheme: return "Use an https:// URL."
        case let .unreachable(message): return "Couldn't reach this instance. \(message)"
        case .notReady: return "This instance isn't ready yet. Try again shortly."
        case let .bootstrapIncomplete(state):
            return "Setup isn't complete (\(state)). Finish setting up Municode on the console, then try again."
        }
    }
}

/// Accepts a Console URL (discovers the API through `/runtime-config.json`) or a direct API URL, then probes
/// `/health/ready` and `/api/account/capabilities`.
public protocol InstanceDiscoveryServiceProtocol: Sendable {
    func discover(_ input: String) async throws -> DiscoveredInstance
}

public enum CliLoginProgress: Sendable, Equatable {
    /// The login page is open in the browser; waiting for approval until `expiresAt`.
    case waitingForApproval(loginURL: URL, expiresAt: Date)
    case exchanging
}

public enum InstanceAuthError: Error, Sendable, Equatable {
    case sessionExpired
    case cancelled
    /// The approving user must be an organization Owner or Admin.
    case approvalForbidden
    case invalidToken
    case noOrganization
    case failed(String)

    public var userMessage: String {
        switch self {
        case .sessionExpired: return "The sign-in request expired. Start again."
        case .cancelled: return "Sign-in was cancelled."
        case .approvalForbidden:
            return "Only organization Owners and Admins can approve app sign-in. Ask an Owner or Admin, or use an API key."
        case .invalidToken: return "That API key wasn't accepted."
        case .noOrganization: return "This account has no organization."
        case let .failed(message): return message
        }
    }
}

/// Signs in to a discovered instance, saves it through `InstanceStoreProtocol`, and makes it active.
/// Cancel an in-flight browser login by cancelling the calling `Task`.
public protocol InstanceAuthCoordinatorProtocol: Sendable {
    /// CLI device login: create a session, open `loginUrl` through `browser`, poll `/exchange` every 2 s until
    /// approval, expiry, or cancellation, then dismiss the browser.
    func signInWithBrowser(
        _ instance: DiscoveredInstance, browser: any BrowserPresenterProtocol,
        progress: @escaping @Sendable (CliLoginProgress) -> Void
    ) async throws -> InstanceConfig
    /// Manual API key verified with `GET /api/me`.
    func signInWithAPIKey(_ instance: DiscoveredInstance, token: String) async throws -> InstanceConfig
}
