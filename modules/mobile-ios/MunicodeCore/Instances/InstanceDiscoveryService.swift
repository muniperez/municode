// SPDX-License-Identifier: MPL-2.0

import Foundation

public struct InstanceDiscoveryService: InstanceDiscoveryServiceProtocol, Sendable {
    private let apiClient: any MunicodeAPIClientProtocol

    public init(apiClient: any MunicodeAPIClientProtocol) {
        self.apiClient = apiClient
    }

    public func discover(_ input: String) async throws -> DiscoveredInstance {
        let enteredURL = try normalizedOrigin(input)
        let resolved = await resolveAPIBaseURL(from: enteredURL)

        let health: HealthStatus
        do {
            health = try await apiClient.checkHealth(apiBaseURL: resolved.apiBaseURL)
        } catch let error as MunicodeApiError {
            if error.status == 503 {
                throw InstanceDiscoveryError.notReady
            }
            throw InstanceDiscoveryError.unreachable(error.userMessage)
        } catch {
            throw InstanceDiscoveryError.unreachable("Check the URL and your network connection.")
        }
        guard health.isReady else {
            throw InstanceDiscoveryError.notReady
        }

        let capabilities: AccountCapabilities
        do {
            capabilities = try await apiClient.fetchCapabilities(apiBaseURL: resolved.apiBaseURL)
        } catch let error as MunicodeApiError {
            if error.status == 503, error.code == "auth_unavailable" {
                throw InstanceDiscoveryError.unreachable(
                    "Authentication is unavailable. Ask the operator to finish configuring sign-in.")
            }
            throw InstanceDiscoveryError.unreachable(error.userMessage)
        } catch {
            throw InstanceDiscoveryError.unreachable("Check the URL and your network connection.")
        }
        guard capabilities.isReady else {
            throw InstanceDiscoveryError.bootstrapIncomplete(state: capabilities.bootstrapState)
        }

        return DiscoveredInstance(
            consoleBaseURL: resolved.consoleBaseURL,
            apiBaseURL: resolved.apiBaseURL,
            capabilities: capabilities)
    }

    private func resolveAPIBaseURL(from enteredURL: URL) async -> (consoleBaseURL: URL?, apiBaseURL: URL) {
        do {
            let runtimeConfig = try await apiClient.fetchRuntimeConfig(consoleBaseURL: enteredURL)
            return (enteredURL, try normalizedOrigin(runtimeConfig.apiBaseUrl))
        } catch {
            return (nil, enteredURL)
        }
    }

    private func normalizedOrigin(_ input: String) throws -> URL {
        let trimmed = input.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            throw InstanceDiscoveryError.invalidURL
        }

        let candidate = trimmed.contains("://") ? trimmed : "https://\(trimmed)"
        guard var components = URLComponents(string: candidate) else {
            throw InstanceDiscoveryError.invalidURL
        }
        guard components.scheme?.lowercased() == "https" else {
            throw InstanceDiscoveryError.insecureScheme
        }
        guard components.user == nil, components.password == nil else {
            throw InstanceDiscoveryError.invalidURL
        }
        guard let host = components.host, !host.isEmpty else {
            throw InstanceDiscoveryError.invalidURL
        }

        components.scheme = "https"
        components.path = ""
        components.query = nil
        components.fragment = nil
        guard let url = components.url else {
            throw InstanceDiscoveryError.invalidURL
        }
        return url
    }
}
