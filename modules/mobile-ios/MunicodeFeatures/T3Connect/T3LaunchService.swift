// SPDX-License-Identifier: MPL-2.0

import Foundation
import MunicodeCore

@MainActor
public final class T3LaunchService: T3LaunchServiceProtocol {
    private let api: any MunicodeAPIClientProtocol
    private let browser: any BrowserPresenterProtocol
    private let now: @Sendable () -> Date

    public init(
        api: any MunicodeAPIClientProtocol,
        browser: any BrowserPresenterProtocol,
        now: @escaping @Sendable () -> Date = Date.init
    ) {
        self.api = api
        self.browser = browser
        self.now = now
    }

    public func openT3(
        session: ActiveSession,
        workspace: DevelopmentWorkspace,
        vm: DevelopmentWorkspaceVm
    ) async throws {
        guard WorkspaceStatus.canOpenT3(vm) else {
            throw MunicodeApiError.invalidInput("T3 is only available when the VM is running and ready.")
        }

        let response = try await api.launchGateway(
            session.context,
            workspaceId: workspace.id,
            vmId: vm.id,
            request: GatewayLaunchRequest(generation: vm.generation, service: .t3)
        )
        let url = try LaunchURLValidator.validate(response, now: now())
        browser.present(url: url, onDismiss: nil)
    }

    public static func message(for error: any Error) -> String {
        guard let error = error as? MunicodeApiError else {
            return "Couldn't open T3. Try again."
        }

        switch error {
        case let .http(status, body, _):
            if body?.code == MunicodeApiError.gatewayNotReadyCode {
                return "T3 isn't ready yet. Start the VM and try again."
            }
            if body?.code == MunicodeApiError.maintenanceCode {
                return "This instance is under maintenance. Try again later."
            }
            if status == 503, body == nil {
                return "The gateway isn't configured on this instance."
            }
            return error.userMessage
        case let .invalidLaunchURL(reason):
            switch reason {
            case .malformed: return "The server returned a malformed launch link."
            case .notHTTPS: return "The server returned an insecure launch link."
            case .missingHost: return "The server returned a launch link without a host."
            case .embeddedCredentials: return "The server returned a launch link with embedded credentials."
            case .expired: return "The launch link expired. Try again."
            }
        case let .transport(_, message):
            return message
        case let .invalidInput(message):
            return message
        case .decoding:
            return error.userMessage
        }
    }
}
