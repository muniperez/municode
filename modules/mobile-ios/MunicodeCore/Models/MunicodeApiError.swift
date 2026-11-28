// SPDX-License-Identifier: MPL-2.0

import Foundation

/// Wire shape `{ "error": { "code", "message", "details": [{ "field", "message" }] } }`.
public struct ErrorResponse: Codable, Sendable, Equatable, Hashable {
    public var error: ErrorBody

    public init(error: ErrorBody) { self.error = error }
}

public struct ErrorBody: Codable, Sendable, Equatable, Hashable {
    public var code: String
    public var message: String
    public var details: [ErrorDetail]

    public init(code: String, message: String, details: [ErrorDetail] = []) {
        self.code = code
        self.message = message
        self.details = details
    }

    private enum CodingKeys: String, CodingKey { case code, message, details }

    public init(from decoder: any Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        code = try container.decode(String.self, forKey: .code)
        message = try container.decodeIfPresent(String.self, forKey: .message) ?? ""
        details = try container.decodeIfPresent([ErrorDetail].self, forKey: .details) ?? []
    }
}

public struct ErrorDetail: Codable, Sendable, Equatable, Hashable {
    public var field: String
    public var message: String

    public init(field: String, message: String) {
        self.field = field
        self.message = message
    }
}

public enum LaunchURLRejection: String, Sendable, Equatable, Hashable {
    case malformed
    case notHTTPS
    case missingHost
    case embeddedCredentials
    case expired
}

/// Typed failure surfaced by `MunicodeAPIClientProtocol` and the services built on it.
public enum MunicodeApiError: Error, Sendable, Equatable, Hashable {
    /// Non-2xx response. `body` is parsed from the standard error envelope when present. The gateway launch
    /// `409 { "error": "workspace_gateway_not_ready_or_authorized" }` is normalized into `body.code`.
    case http(status: Int, body: ErrorBody?, retryAfterSeconds: Int?)
    /// Connectivity failure (`URLError`), with a safe description.
    case transport(code: Int, message: String)
    case decoding(String)
    case invalidLaunchURL(LaunchURLRejection)
    case invalidInput(String)

    public static let staleSelectionCodes: Set<String> = [
        "workspace_image_invalid", "workspace_profile_invalid", "workspace_plan_invalid",
        "workspace_placement_invalid",
    ]
    public static let maintenanceCode = "workspace_maintenance"
    public static let gatewayNotReadyCode = "workspace_gateway_not_ready_or_authorized"

    public var status: Int? {
        if case let .http(status, _, _) = self { return status }
        return nil
    }

    public var code: String? {
        if case let .http(_, body, _) = self { return body?.code }
        return nil
    }

    public var isUnauthorized: Bool { status == 401 }
    public var isForbidden: Bool { status == 403 }
    public var isStaleSelection: Bool { code.map(Self.staleSelectionCodes.contains) ?? false }

    /// Human-readable message suitable for an inline banner. Never includes credentials.
    public var userMessage: String {
        switch self {
        case let .http(status, body, _):
            if let message = body?.message, !message.isEmpty { return message }
            switch status {
            case 401: return "Your sign-in is no longer valid. Sign in to this instance again."
            case 403: return "This API key isn't allowed to do that."
            case 404: return "This item no longer exists."
            case 409:
                if body?.code == Self.gatewayNotReadyCode {
                    return "This VM isn't ready to open yet, or you aren't allowed to open it."
                }
                return "The workspace changed. Refresh and try again."
            case 503: return "The service is temporarily unavailable. Try again shortly."
            default: return "The request failed (HTTP \(status))."
            }
        case let .transport(_, message): return message
        case .decoding: return "The server sent a response this app doesn't understand."
        case let .invalidLaunchURL(reason):
            switch reason {
            case .expired: return "The launch link expired. Try again."
            default: return "The server returned an unsafe launch link, so it wasn't opened."
            }
        case let .invalidInput(message): return message
        }
    }
}
