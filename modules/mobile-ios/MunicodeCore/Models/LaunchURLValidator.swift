// SPDX-License-Identifier: MPL-2.0

import Foundation

/// Validates gateway launch URLs before they are opened: `https`, a non-empty host, no embedded user or
/// password, and an unexpired `expiresAt`. Never log the URL; its `code` query value is a credential.
public enum LaunchURLValidator {
    public static func validate(_ response: GatewayLaunchResponse, now: Date = Date()) throws -> URL {
        guard let components = URLComponents(string: response.url), let url = components.url else {
            throw MunicodeApiError.invalidLaunchURL(.malformed)
        }
        guard components.scheme?.lowercased() == "https" else { throw MunicodeApiError.invalidLaunchURL(.notHTTPS) }
        guard let host = components.host, !host.isEmpty else { throw MunicodeApiError.invalidLaunchURL(.missingHost) }
        guard components.user == nil, components.password == nil else {
            throw MunicodeApiError.invalidLaunchURL(.embeddedCredentials)
        }
        guard response.expiresAt > now else { throw MunicodeApiError.invalidLaunchURL(.expired) }
        return url
    }
}
