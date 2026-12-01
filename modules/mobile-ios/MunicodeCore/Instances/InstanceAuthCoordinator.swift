// SPDX-License-Identifier: MPL-2.0

import Foundation

private final class BrowserDismissalState: @unchecked Sendable {
    private let lock = NSLock()
    private var dismissed = false

    var isDismissed: Bool {
        lock.withLock { dismissed }
    }

    func markDismissed() {
        lock.withLock { dismissed = true }
    }
}

public final class InstanceAuthCoordinator: InstanceAuthCoordinatorProtocol, Sendable {
    private let apiClient: any MunicodeAPIClientProtocol
    private let store: any InstanceStoreProtocol
    private let clock: any PollingClock

    public init(
        apiClient: any MunicodeAPIClientProtocol,
        store: any InstanceStoreProtocol,
        clock: any PollingClock = SystemPollingClock()
    ) {
        self.apiClient = apiClient
        self.store = store
        self.clock = clock
    }

    public func signInWithBrowser(
        _ instance: DiscoveredInstance,
        browser: any BrowserPresenterProtocol,
        progress: @escaping @Sendable (CliLoginProgress) -> Void
    ) async throws -> InstanceConfig {
        let session: CliLoginSessionCreateResponse
        do {
            session = try await apiClient.createCliLoginSession(apiBaseURL: instance.apiBaseURL)
        } catch {
            throw mapGeneralError(error)
        }

        guard let loginURL = safeHTTPSURL(session.loginUrl) else {
            throw InstanceAuthError.failed("The server returned an invalid sign-in URL.")
        }

        let dismissal = BrowserDismissalState()
        await browser.present(url: loginURL) {
            dismissal.markDismissed()
        }
        progress(.waitingForApproval(loginURL: loginURL, expiresAt: session.expiresAt))

        do {
            let exchange = try await pollExchange(
                apiBaseURL: instance.apiBaseURL,
                sessionId: session.sessionId,
                loginURL: loginURL,
                expiresAt: session.expiresAt,
                dismissal: dismissal,
                progress: progress)
            let config = InstanceConfig(
                consoleBaseURL: instance.consoleBaseURL ?? origin(of: loginURL),
                apiBaseURL: instance.apiBaseURL,
                organization: exchange.organization,
                accountEmail: exchange.email,
                authMethod: .cliLogin,
                scopes: exchange.scopes)
            try await store.add(config, token: exchange.token)
            await browser.dismiss()
            return config
        } catch is CancellationError {
            await browser.dismiss()
            throw InstanceAuthError.cancelled
        } catch let error as InstanceAuthError {
            await browser.dismiss()
            throw error
        } catch {
            await browser.dismiss()
            throw mapGeneralError(error)
        }
    }

    public func signInWithAPIKey(_ instance: DiscoveredInstance, token: String) async throws -> InstanceConfig {
        guard !token.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw InstanceAuthError.invalidToken
        }

        let me: MeResponse
        do {
            me = try await apiClient.fetchMe(apiBaseURL: instance.apiBaseURL, token: token)
        } catch let error as MunicodeApiError where error.status == 401 || error.status == 403 {
            throw InstanceAuthError.invalidToken
        } catch {
            throw mapGeneralError(error)
        }
        guard let organization = me.organizations.first else {
            throw InstanceAuthError.noOrganization
        }

        let config = InstanceConfig(
            consoleBaseURL: instance.consoleBaseURL,
            apiBaseURL: instance.apiBaseURL,
            organization: organization,
            authMethod: .apiKey,
            scopes: nil)
        try await store.add(config, token: token)
        return config
    }

    private func pollExchange(
        apiBaseURL: URL,
        sessionId: String,
        loginURL: URL,
        expiresAt: Date,
        dismissal: BrowserDismissalState,
        progress: @escaping @Sendable (CliLoginProgress) -> Void
    ) async throws -> CliLoginSessionExchangeResponse {
        while clock.now() < expiresAt {
            try checkCancellation(dismissal)
            try await clock.sleep(for: 2)
            try checkCancellation(dismissal)
            guard clock.now() < expiresAt else {
                throw InstanceAuthError.sessionExpired
            }

            progress(.exchanging)
            do {
                switch try await apiClient.exchangeCliLoginSession(
                    apiBaseURL: apiBaseURL, sessionId: sessionId)
                {
                case .approved(let response):
                    return response
                case .pending:
                    progress(.waitingForApproval(loginURL: loginURL, expiresAt: expiresAt))
                }
            } catch let error as MunicodeApiError {
                if error.status == 403 {
                    throw InstanceAuthError.approvalForbidden
                }
                if error.code == "cli_login_session_expired" {
                    throw InstanceAuthError.sessionExpired
                }
                if isTransient(error) {
                    progress(.waitingForApproval(loginURL: loginURL, expiresAt: expiresAt))
                    continue
                }
                throw mapGeneralError(error)
            }
        }
        throw InstanceAuthError.sessionExpired
    }

    private func checkCancellation(_ dismissal: BrowserDismissalState) throws {
        if Task.isCancelled || dismissal.isDismissed {
            throw InstanceAuthError.cancelled
        }
    }

    private func isTransient(_ error: MunicodeApiError) -> Bool {
        switch error {
        case .transport:
            return true
        case .http(let status, _, _):
            return [408, 429, 500, 502, 503, 504].contains(status)
        default:
            return false
        }
    }

    private func mapGeneralError(_ error: any Error) -> InstanceAuthError {
        if error is CancellationError || Task.isCancelled {
            return .cancelled
        }
        if let error = error as? InstanceAuthError {
            return error
        }
        if let error = error as? MunicodeApiError {
            return .failed(error.userMessage)
        }
        return .failed("Sign-in failed. Try again.")
    }

    private func safeHTTPSURL(_ value: String) -> URL? {
        guard
            let components = URLComponents(string: value),
            components.scheme?.lowercased() == "https",
            components.user == nil,
            components.password == nil,
            components.host?.isEmpty == false
        else {
            return nil
        }
        return components.url
    }

    private func origin(of url: URL) -> URL? {
        guard var components = URLComponents(url: url, resolvingAgainstBaseURL: false) else {
            return nil
        }
        components.path = ""
        components.query = nil
        components.fragment = nil
        return components.url
    }
}
