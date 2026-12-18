// SPDX-License-Identifier: MPL-2.0

import Foundation

public enum InstanceAuthMethod: String, Codable, Sendable, Equatable, Hashable {
    /// API key minted by `POST /api/cli-login-sessions/{id}/exchange` after browser approval.
    case cliLogin
    /// API key pasted by the user and verified with `GET /api/me`.
    case apiKey
}

/// Non-secret metadata for one self-hosted Municode installation. The API key lives in the Keychain under `id`.
public struct InstanceConfig: Codable, Sendable, Equatable, Hashable, Identifiable {
    public var id: UUID
    /// Console origin, e.g. `https://console.example.com`. Required for T3 Connect browser handoff.
    public var consoleBaseURL: URL?
    /// API origin, e.g. `https://api.example.com`.
    public var apiBaseURL: URL
    public var organization: OrganizationSummary
    /// Approving user's email for CLI login; nil for manual API keys.
    public var accountEmail: String?
    public var authMethod: InstanceAuthMethod
    /// Scopes reported by the CLI exchange. Nil when unknown, because `/api/me` does not report API key scopes.
    public var scopes: [String]?
    /// Set after the API answers a mutation with `403 forbidden`, so unknown-scope keys become read-only.
    public var writeDenied: Bool
    public var createdAt: Date

    public init(
        id: UUID = UUID(), consoleBaseURL: URL?, apiBaseURL: URL, organization: OrganizationSummary,
        accountEmail: String? = nil, authMethod: InstanceAuthMethod, scopes: [String]? = nil,
        writeDenied: Bool = false, createdAt: Date = Date()
    ) {
        self.id = id
        self.consoleBaseURL = consoleBaseURL
        self.apiBaseURL = apiBaseURL
        self.organization = organization
        self.accountEmail = accountEmail
        self.authMethod = authMethod
        self.scopes = scopes
        self.writeDenied = writeDenied
        self.createdAt = createdAt
    }

    /// Whether to offer workspace mutations. Unknown scopes are optimistic until the API denies a write.
    public var canWriteWorkspaces: Bool {
        if writeDenied { return false }
        guard let scopes else { return true }
        return scopes.contains(ApiKeyScope.workspacesWrite)
    }

    /// Host shown in the instance switcher pill, preferring the console host.
    public var displayHost: String {
        consoleBaseURL?.host() ?? apiBaseURL.host() ?? apiBaseURL.absoluteString
    }
}

/// Everything an authenticated workspace request needs. `description` never reveals the token.
public struct APIContext: Sendable, Equatable, Hashable, CustomStringConvertible, CustomDebugStringConvertible {
    public var apiBaseURL: URL
    public var token: String
    public var organizationId: String

    public init(apiBaseURL: URL, token: String, organizationId: String) {
        self.apiBaseURL = apiBaseURL
        self.token = token
        self.organizationId = organizationId
    }

    public var description: String { "APIContext(\(apiBaseURL.absoluteString), org: \(organizationId), token: <redacted>)" }
    public var debugDescription: String { description }
}

/// The active instance with its loaded credential, injected into every workspace feature.
public struct ActiveSession: Sendable, Equatable, Hashable {
    public var instance: InstanceConfig
    public var context: APIContext

    public init(instance: InstanceConfig, token: String) {
        self.instance = instance
        self.context = APIContext(
            apiBaseURL: instance.apiBaseURL, token: token, organizationId: instance.organization.id)
    }

    public var canWriteWorkspaces: Bool { instance.canWriteWorkspaces }
}
