// SPDX-License-Identifier: MPL-2.0

import Foundation

// MARK: - Discovery

/// `GET <console>/runtime-config.json` served by the bundle Caddyfile.
public struct RuntimeConfig: Codable, Sendable, Equatable, Hashable {
    public var apiBaseUrl: String
    public var sourceUrl: String?
    public var auth: Auth?

    public struct Auth: Codable, Sendable, Equatable, Hashable {
        public var origin: String?
        public var capabilitiesUrl: String?

        public init(origin: String? = nil, capabilitiesUrl: String? = nil) {
            self.origin = origin
            self.capabilitiesUrl = capabilitiesUrl
        }
    }

    public init(apiBaseUrl: String, sourceUrl: String? = nil, auth: Auth? = nil) {
        self.apiBaseUrl = apiBaseUrl
        self.sourceUrl = sourceUrl
        self.auth = auth
    }
}

/// `GET /health/ready`: `200 { status: "ready" }` or `503`.
public struct HealthStatus: Codable, Sendable, Equatable, Hashable {
    public var status: String

    public init(status: String) { self.status = status }

    public var isReady: Bool { status == "ready" }
}

/// `GET /api/account/capabilities`. Sign-in is blocked until `bootstrapState == "ready"`.
public struct AccountCapabilities: Codable, Sendable, Equatable, Hashable {
    public var password: Bool
    public var google: Bool
    public var emailRecovery: Bool
    public var bootstrapState: String
    public var keepSignedIn: Bool?
    public var passkey: Bool?

    public init(
        password: Bool, google: Bool, emailRecovery: Bool, bootstrapState: String, keepSignedIn: Bool? = nil,
        passkey: Bool? = nil
    ) {
        self.password = password
        self.google = google
        self.emailRecovery = emailRecovery
        self.bootstrapState = bootstrapState
        self.keepSignedIn = keepSignedIn
        self.passkey = passkey
    }

    public var isReady: Bool { bootstrapState == "ready" }
}

// MARK: - Identity

public struct OrganizationSummary: Codable, Sendable, Equatable, Hashable, Identifiable {
    public var id: String
    public var name: String
    public var slug: String
    /// `owner`, `admin`, `member`, ... for users; `api_key` when the caller is an API key.
    public var role: String

    public init(id: String, name: String, slug: String, role: String) {
        self.id = id
        self.name = name
        self.slug = slug
        self.role = role
    }
}

/// `GET /api/me`. For API keys the server returns `email == "api-key"` and one organization with
/// role `api_key`; it does not report the key's scopes.
public struct MeResponse: Codable, Sendable, Equatable, Hashable {
    public var id: String
    public var email: String
    public var displayName: String?
    public var organizations: [OrganizationSummary]

    public init(id: String, email: String, displayName: String?, organizations: [OrganizationSummary]) {
        self.id = id
        self.email = email
        self.displayName = displayName
        self.organizations = organizations
    }
}

// MARK: - CLI device login

public struct CliLoginSessionCreateResponse: Codable, Sendable, Equatable, Hashable {
    public var sessionId: String
    /// `<consoleBaseUrl>/cli/login?session=<id>`. Its origin is the instance's console URL.
    public var loginUrl: String
    public var status: String
    public var expiresAt: Date

    public init(sessionId: String, loginUrl: String, status: String, expiresAt: Date) {
        self.sessionId = sessionId
        self.loginUrl = loginUrl
        self.status = status
        self.expiresAt = expiresAt
    }
}

/// Body of `202 Accepted` while the exchange is still pending.
public struct CliLoginSessionStatus: Codable, Sendable, Equatable, Hashable {
    public var sessionId: String
    public var status: String
    public var scopes: [String]
    public var expiresAt: Date
    public var approvedAt: Date?
    public var exchangedAt: Date?

    public init(
        sessionId: String, status: String, scopes: [String], expiresAt: Date, approvedAt: Date? = nil,
        exchangedAt: Date? = nil
    ) {
        self.sessionId = sessionId
        self.status = status
        self.scopes = scopes
        self.expiresAt = expiresAt
        self.approvedAt = approvedAt
        self.exchangedAt = exchangedAt
    }
}

public struct CliLoginSessionExchangeResponse: Codable, Sendable, Equatable, Hashable {
    /// Single-organization API key. Store only in the Keychain.
    public var token: String
    public var email: String
    public var organization: OrganizationSummary
    public var scopes: [String]

    public init(token: String, email: String, organization: OrganizationSummary, scopes: [String]) {
        self.token = token
        self.email = email
        self.organization = organization
        self.scopes = scopes
    }
}

public enum CliLoginExchangeResult: Sendable, Equatable {
    /// `202 Accepted`: the user has not approved the session yet.
    case pending(CliLoginSessionStatus?)
    /// `200 OK`: approved and exchanged for an API key.
    case approved(CliLoginSessionExchangeResponse)
}

public enum ApiKeyScope {
    public static let githubRead = "github:read"
    public static let workspacesRead = "workspaces:read"
    public static let workspacesWrite = "workspaces:write"
    public static let plansRead = "plans:read"
    /// Scopes minted by CLI device login (`ApiKeyScopes.CliLoginDefault`).
    public static let cliLoginDefault = [githubRead, workspacesRead, workspacesWrite, plansRead]
}
