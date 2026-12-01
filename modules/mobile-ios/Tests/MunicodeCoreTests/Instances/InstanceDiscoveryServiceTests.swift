// SPDX-License-Identifier: MPL-2.0

import Foundation
import Testing
@testable import MunicodeCore

@Suite("Instance discovery")
struct InstanceDiscoveryServiceTests {
    @Test func discoversConsoleAndNormalizesItsOrigin() async throws {
        let client = MockMunicodeAPIClient()
        let service = InstanceDiscoveryService(apiClient: client)

        let discovered = try await service.discover("  console.example.com/some/path?ignored=true#fragment  ")

        #expect(discovered.consoleBaseURL == MockFixtures.consoleBaseURL)
        #expect(discovered.apiBaseURL == MockFixtures.apiBaseURL)
        #expect(client.calls == [
            .fetchRuntimeConfig(MockFixtures.consoleBaseURL),
            .checkHealth(MockFixtures.apiBaseURL),
            .fetchCapabilities(MockFixtures.apiBaseURL),
        ])
    }

    @Test func fallsBackToDirectAPIWhenRuntimeConfigIsAbsent() async throws {
        let client = MockMunicodeAPIClient()
        client.stub {
            $0.fetchRuntimeConfig = { _ in
                throw MunicodeApiError.http(status: 404, body: nil, retryAfterSeconds: nil)
            }
        }
        let service = InstanceDiscoveryService(apiClient: client)

        let discovered = try await service.discover("https://api.example.com/runtime-config.json")

        #expect(discovered.consoleBaseURL == nil)
        #expect(discovered.apiBaseURL == MockFixtures.apiBaseURL)
    }

    @Test func blocksInstancesWhoseBootstrapIsIncomplete() async {
        let client = MockMunicodeAPIClient()
        client.stub {
            $0.fetchCapabilities = { _ in
                AccountCapabilities(
                    password: true, google: false, emailRecovery: true, bootstrapState: "first_owner")
            }
        }
        let service = InstanceDiscoveryService(apiClient: client)

        do {
            _ = try await service.discover("console.example.com")
            Issue.record("Expected bootstrap discovery to fail")
        } catch {
            #expect(error as? InstanceDiscoveryError == .bootstrapIncomplete(state: "first_owner"))
        }
    }

    @Test func rejectsInsecureAndCredentialedURLs() async {
        let service = InstanceDiscoveryService(apiClient: MockMunicodeAPIClient())

        do {
            _ = try await service.discover("http://console.example.com")
            Issue.record("Expected insecure URL rejection")
        } catch {
            #expect(error as? InstanceDiscoveryError == .insecureScheme)
        }

        do {
            _ = try await service.discover("https://user:password@console.example.com")
            Issue.record("Expected embedded credential rejection")
        } catch {
            #expect(error as? InstanceDiscoveryError == .invalidURL)
        }
    }

    @Test func mapsUnavailableAuthenticationToActionableDiscoveryError() async {
        let client = MockMunicodeAPIClient()
        client.stub {
            $0.fetchCapabilities = { _ in
                throw MunicodeApiError.http(
                    status: 503,
                    body: ErrorBody(code: "auth_unavailable", message: "Auth unavailable."),
                    retryAfterSeconds: nil)
            }
        }
        let service = InstanceDiscoveryService(apiClient: client)

        do {
            _ = try await service.discover("console.example.com")
            Issue.record("Expected auth-unavailable discovery to fail")
        } catch let error as InstanceDiscoveryError {
            guard case .unreachable(let message) = error else {
                Issue.record("Expected unreachable error")
                return
            }
            #expect(message.contains("Authentication is unavailable"))
        } catch {
            Issue.record("Unexpected error: \(error)")
        }
    }
}
