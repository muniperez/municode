// SPDX-License-Identifier: MPL-2.0

import Foundation
import Testing
@testable import MunicodeCore

@Suite("Instance authentication")
struct InstanceAuthCoordinatorTests {
    @Test @MainActor func pollsEveryTwoSecondsUntilCLIExchangeSucceeds() async throws {
        let client = MockMunicodeAPIClient()
        let attempts = LockedValue(0)
        client.stub {
            $0.createCliLoginSession = { _ in MockFixtures.cliLoginSession(now: MockFixtures.referenceDate) }
            $0.exchangeCliLoginSession = { _ in
                let attempt = attempts.mutate {
                    $0 += 1
                    return $0
                }
                return attempt < 3 ? .pending(nil) : .approved(MockFixtures.cliExchange)
            }
        }
        let store = MockInstanceStore()
        let clock = MockPollingClock()
        let browser = MockBrowserPresenter()
        let progress = LockedValue<[CliLoginProgress]>([])
        let coordinator = InstanceAuthCoordinator(apiClient: client, store: store, clock: clock)

        let config = try await coordinator.signInWithBrowser(
            discovered(), browser: browser, progress: { value in progress.mutate { $0.append(value) } })

        #expect(clock.sleeps == [2, 2, 2])
        #expect(attempts.get() == 3)
        #expect(config.scopes == MockFixtures.cliExchange.scopes)
        #expect(await store.activeId == config.id)
        #expect(try await store.token(for: config.id) == MockFixtures.token)
        #expect(browser.dismissCount == 1)
        #expect(progress.get().contains(.exchanging))
    }

    @Test @MainActor func expiresAfterTheSessionDeadline() async {
        let client = MockMunicodeAPIClient()
        client.stub {
            $0.createCliLoginSession = { _ in
                MockFixtures.cliLoginSession(expiresIn: 4, now: MockFixtures.referenceDate)
            }
            $0.exchangeCliLoginSession = { _ in .pending(nil) }
        }
        let clock = MockPollingClock()
        let coordinator = InstanceAuthCoordinator(
            apiClient: client, store: MockInstanceStore(), clock: clock)

        do {
            _ = try await coordinator.signInWithBrowser(
                discovered(), browser: MockBrowserPresenter(), progress: { _ in })
            Issue.record("Expected session expiry")
        } catch {
            #expect(error as? InstanceAuthError == .sessionExpired)
        }
        #expect(clock.sleeps == [2, 2])
    }

    @Test @MainActor func taskCancellationCancelsBrowserLogin() async {
        let client = MockMunicodeAPIClient()
        client.stub {
            $0.createCliLoginSession = { _ in
                MockFixtures.cliLoginSession(expiresIn: 10_000, now: MockFixtures.referenceDate)
            }
            $0.exchangeCliLoginSession = { _ in .pending(nil) }
        }
        let browser = MockBrowserPresenter()
        let coordinator = InstanceAuthCoordinator(
            apiClient: client, store: MockInstanceStore(), clock: MockPollingClock())
        let task = Task {
            try await coordinator.signInWithBrowser(discovered(), browser: browser, progress: { _ in })
        }

        while !browser.isPresenting {
            await Task.yield()
        }
        task.cancel()

        do {
            _ = try await task.value
            Issue.record("Expected cancellation")
        } catch {
            #expect(error as? InstanceAuthError == .cancelled)
        }
    }

    @Test @MainActor func browserDismissalCancelsBrowserLogin() async {
        let client = MockMunicodeAPIClient()
        client.stub {
            $0.createCliLoginSession = { _ in
                MockFixtures.cliLoginSession(expiresIn: 10_000, now: MockFixtures.referenceDate)
            }
            $0.exchangeCliLoginSession = { _ in .pending(nil) }
        }
        let browser = MockBrowserPresenter()
        let coordinator = InstanceAuthCoordinator(
            apiClient: client, store: MockInstanceStore(), clock: MockPollingClock())
        let task = Task {
            try await coordinator.signInWithBrowser(discovered(), browser: browser, progress: { _ in })
        }

        while !browser.isPresenting {
            await Task.yield()
        }
        browser.simulateUserDismiss()

        do {
            _ = try await task.value
            Issue.record("Expected browser dismissal cancellation")
        } catch {
            #expect(error as? InstanceAuthError == .cancelled)
        }
    }

    @Test @MainActor func toleratesTransientTransportAndServerErrors() async throws {
        let client = MockMunicodeAPIClient()
        let attempts = LockedValue(0)
        client.stub {
            $0.createCliLoginSession = { _ in MockFixtures.cliLoginSession(now: MockFixtures.referenceDate) }
            $0.exchangeCliLoginSession = { _ in
                switch attempts.mutate({ $0 += 1; return $0 }) {
                case 1:
                    throw MunicodeApiError.transport(code: -1001, message: "Timed out.")
                case 2:
                    throw MunicodeApiError.http(status: 503, body: nil, retryAfterSeconds: nil)
                default:
                    return .approved(MockFixtures.cliExchange)
                }
            }
        }
        let clock = MockPollingClock()
        let coordinator = InstanceAuthCoordinator(
            apiClient: client, store: MockInstanceStore(), clock: clock)

        _ = try await coordinator.signInWithBrowser(
            discovered(), browser: MockBrowserPresenter(), progress: { _ in })

        #expect(clock.sleeps == [2, 2, 2])
        #expect(attempts.get() == 3)
    }

    @Test @MainActor func mapsForbiddenApprovalToRoleRequiredError() async {
        let client = MockMunicodeAPIClient()
        client.stub {
            $0.createCliLoginSession = { _ in MockFixtures.cliLoginSession(now: MockFixtures.referenceDate) }
            $0.exchangeCliLoginSession = { _ in
                throw MunicodeApiError.http(
                    status: 403,
                    body: ErrorBody(code: "forbidden", message: "Owner or Admin required."),
                    retryAfterSeconds: nil)
            }
        }
        let coordinator = InstanceAuthCoordinator(
            apiClient: client, store: MockInstanceStore(), clock: MockPollingClock())

        do {
            _ = try await coordinator.signInWithBrowser(
                discovered(), browser: MockBrowserPresenter(), progress: { _ in })
            Issue.record("Expected forbidden approval")
        } catch {
            #expect(error as? InstanceAuthError == .approvalForbidden)
        }
    }

    @Test @MainActor func derivesConsoleOriginFromLoginURL() async throws {
        let store = MockInstanceStore()
        let coordinator = InstanceAuthCoordinator(
            apiClient: MockMunicodeAPIClient(), store: store, clock: MockPollingClock())
        let directAPI = DiscoveredInstance(
            consoleBaseURL: nil,
            apiBaseURL: MockFixtures.apiBaseURL,
            capabilities: MockFixtures.capabilities)

        let config = try await coordinator.signInWithBrowser(
            directAPI, browser: MockBrowserPresenter(), progress: { _ in })

        #expect(config.consoleBaseURL == MockFixtures.consoleBaseURL)
    }

    @Test func verifiesAndSavesManualAPIKeyWithUnknownScopes() async throws {
        let store = MockInstanceStore()
        let client = MockMunicodeAPIClient()
        client.stub { $0.fetchMe = { _, _ in MockFixtures.apiKeyMe } }
        let coordinator = InstanceAuthCoordinator(
            apiClient: client, store: store, clock: MockPollingClock())

        let config = try await coordinator.signInWithAPIKey(discovered(), token: "manual-secret")

        #expect(config.organization == MockFixtures.apiKeyMe.organizations.first)
        #expect(config.authMethod == .apiKey)
        #expect(config.scopes == nil)
        #expect(config.accountEmail == nil)
        #expect(config.canWriteWorkspaces)
        #expect(await store.activeId == config.id)
        #expect(try await store.token(for: config.id) == "manual-secret")
    }

    @Test func rejectsUnauthorizedManualAPIKey() async {
        let client = MockMunicodeAPIClient()
        client.stub {
            $0.fetchMe = { _, _ in
                throw MunicodeApiError.http(status: 401, body: nil, retryAfterSeconds: nil)
            }
        }
        let coordinator = InstanceAuthCoordinator(
            apiClient: client, store: MockInstanceStore(), clock: MockPollingClock())

        do {
            _ = try await coordinator.signInWithAPIKey(discovered(), token: "invalid-secret")
            Issue.record("Expected invalid token rejection")
        } catch {
            #expect(error as? InstanceAuthError == .invalidToken)
        }
    }

    private func discovered() -> DiscoveredInstance {
        DiscoveredInstance(
            consoleBaseURL: MockFixtures.consoleBaseURL,
            apiBaseURL: MockFixtures.apiBaseURL,
            capabilities: MockFixtures.capabilities)
    }
}
