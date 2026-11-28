// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import Testing
import UIKit
@testable import MunicodeFeatures

@MainActor
struct T3ConnectTests {
    @Test
    func launchPresentsValidatedURLAndUsesT3Generation() async throws {
        let api = MockMunicodeAPIClient()
        let browser = MockBrowserPresenter()
        let service = T3LaunchService(api: api, browser: browser, now: { MockFixtures.referenceDate })
        let workspace = MockFixtures.readyWorkspace
        let vm = try #require(WorkspaceStatus.primaryVm(workspace))

        try await service.openT3(session: MockFixtures.session, workspace: workspace, vm: vm)

        #expect(browser.presentedURLs.count == 1)
        #expect(api.calls.contains(
            .launchGateway(
                workspaceId: workspace.id,
                vmId: vm.id,
                GatewayLaunchRequest(generation: vm.generation, service: .t3)
            )
        ))
    }

    @Test
    func launchRejectsUnsafeOrExpiredURLs() async {
        let api = MockMunicodeAPIClient()
        let browser = MockBrowserPresenter()
        let now = MockFixtures.referenceDate
        let service = T3LaunchService(api: api, browser: browser, now: { now })

        for (url, expected) in [
            ("http://gateway.example.com/launch", LaunchURLRejection.notHTTPS),
            ("https://user:password@gateway.example.com/launch", LaunchURLRejection.embeddedCredentials),
        ] {
            api.stub { handlers in
                handlers.launchGateway = { _, _, _, _ in
                    GatewayLaunchResponse(url: url, expiresAt: now.addingTimeInterval(60))
                }
            }
            do {
                try await service.openT3(
                    session: MockFixtures.session,
                    workspace: MockFixtures.readyWorkspace,
                    vm: try #require(WorkspaceStatus.primaryVm(MockFixtures.readyWorkspace))
                )
                Issue.record("Expected launch URL validation to fail.")
            } catch let error as MunicodeApiError {
                #expect(error == .invalidLaunchURL(expected))
            } catch {
                Issue.record("Unexpected error: \(error)")
            }
        }

        api.stub { handlers in
            handlers.launchGateway = { _, _, _, _ in
                GatewayLaunchResponse(url: "https://gateway.example.com/launch", expiresAt: now)
            }
        }
        do {
            try await service.openT3(
                session: MockFixtures.session,
                workspace: MockFixtures.readyWorkspace,
                vm: try #require(WorkspaceStatus.primaryVm(MockFixtures.readyWorkspace))
            )
            Issue.record("Expected expired launch URL validation to fail.")
        } catch let error as MunicodeApiError {
            #expect(error == .invalidLaunchURL(.expired))
        } catch {
            Issue.record("Unexpected error: \(error)")
        }
    }

    @Test
    func stoppedVMDoesNotCallGateway() async throws {
        let api = MockMunicodeAPIClient()
        let browser = MockBrowserPresenter()
        let service = T3LaunchService(api: api, browser: browser)
        let workspace = MockFixtures.stoppedWorkspace
        let vm = try #require(WorkspaceStatus.primaryVm(workspace))

        do {
            try await service.openT3(session: MockFixtures.session, workspace: workspace, vm: vm)
            Issue.record("Expected stopped VM to be rejected.")
        } catch let error as MunicodeApiError {
            #expect(error == .invalidInput("T3 is only available when the VM is running and ready."))
        } catch {
            Issue.record("Unexpected error: \(error)")
        }
        #expect(api.calls.isEmpty)
    }

    @Test
    func launchMessagesCoverGatewayErrors() {
        #expect(
            T3LaunchService.message(
                for: MunicodeApiError.http(
                    status: 409,
                    body: ErrorBody(code: MunicodeApiError.gatewayNotReadyCode, message: ""),
                    retryAfterSeconds: nil
                )
            ) == "T3 isn't ready yet. Start the VM and try again."
        )
        #expect(
            T3LaunchService.message(
                for: MunicodeApiError.http(status: 503, body: nil, retryAfterSeconds: nil)
            ) == "The gateway isn't configured on this instance."
        )
    }

    @Test
    func connectAvailabilityRequiresPrimaryReadyVMAndConsoleURL() {
        let ready = MockFixtures.readyWorkspace
        #expect(T3ConnectAvailability.evaluate(session: MockFixtures.session, workspace: ready) == .available)

        let noConsole = sessionWithoutConsole()
        #expect(T3ConnectAvailability.evaluate(session: noConsole, workspace: ready) == .consoleURLMissing)

        let stopped = MockFixtures.stoppedWorkspace
        #expect(T3ConnectAvailability.evaluate(session: MockFixtures.session, workspace: stopped) == .primaryVMNotReady)

        var noPrimary = ready
        noPrimary.vms = ready.vms?.filter { $0.kind != "primary" }
        noPrimary.primaryVmId = nil
        #expect(T3ConnectAvailability.evaluate(session: MockFixtures.session, workspace: noPrimary) == .noPrimaryVM)
    }

    @Test
    func connectHandoffUsesWorkspaceURLAndRefreshesAfterDismissal() throws {
        let browser = MockBrowserPresenter()
        let service = T3ConnectHandoffService(browser: browser)
        let workspace = MockFixtures.readyWorkspace
        let refreshed = LockedValue(false)
        let card = service.makeCardView(
            session: MockFixtures.session,
            workspace: workspace,
            onRefreshNeeded: { refreshed.set(true) }
        )

        let button = try #require(findButton(in: card))
        button.sendActions(for: .touchUpInside)

        #expect(browser.presentedURLs == [
            MockFixtures.consoleBaseURL.appendingPathComponent("workspaces").appendingPathComponent(workspace.id)
        ])
        browser.simulateUserDismiss()
        #expect(refreshed.get())
    }

    private func sessionWithoutConsole() -> ActiveSession {
        var instance = MockFixtures.instance
        instance.consoleBaseURL = nil
        return ActiveSession(instance: instance, token: MockFixtures.token)
    }

    private func findButton(in view: UIView) -> UIButton? {
        if let button = view as? UIButton { return button }
        for subview in view.subviews {
            if let button = findButton(in: subview) { return button }
        }
        return nil
    }
}
