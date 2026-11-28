// SPDX-License-Identifier: MPL-2.0

import Foundation
import MunicodeCore
import Testing
@testable import MunicodeFeatures

@MainActor
struct InstancesSheetViewModelTests {
    @Test func discoversConsoleURL() async {
        let fixture = DiscoveredInstance(
            consoleBaseURL: MockFixtures.consoleBaseURL,
            apiBaseURL: MockFixtures.apiBaseURL,
            capabilities: MockFixtures.capabilities)
        let discovery = MockInstanceDiscoveryService { _ in fixture }
        let store = MockInstanceStore()
        let viewModel = makeViewModel(store: store, discovery: discovery)

        await viewModel.discover("https://console.example.com")

        #expect(discovery.discoveredInputs == ["https://console.example.com"])
        #expect(viewModel.discoveredInstance == fixture)
        #expect(viewModel.errorMessage == nil)
    }

    @Test func discoversDirectAPIURL() async throws {
        let apiURL = try #require(URL(string: "https://api.direct.example.com"))
        let fixture = DiscoveredInstance(
            consoleBaseURL: nil, apiBaseURL: apiURL, capabilities: MockFixtures.capabilities)
        let discovery = MockInstanceDiscoveryService { _ in fixture }
        let store = MockInstanceStore()
        let viewModel = makeViewModel(store: store, discovery: discovery)

        await viewModel.discover(apiURL.absoluteString)

        #expect(viewModel.discoveredInstance?.consoleBaseURL == nil)
        #expect(viewModel.discoveredInstance?.apiBaseURL == apiURL)
    }

    @Test func browserSignInAddsAndActivatesInstance() async {
        let store = MockInstanceStore()
        let discovery = MockInstanceDiscoveryService()
        let auth = MockInstanceAuthCoordinator(store: store)
        let viewModel = InstancesSheetViewModel(
            store: store, discoveryService: discovery, authCoordinator: auth)
        let browser = MockBrowserPresenter()
        var activeChanges: [InstanceConfig?] = []
        viewModel.onActiveInstanceChange = { activeChanges.append($0) }

        await viewModel.discover(MockFixtures.consoleBaseURL.absoluteString)
        await viewModel.signInWithBrowser(browser: browser)

        #expect(viewModel.instances.count == 1)
        #expect(viewModel.activeInstance?.authMethod == .cliLogin)
        #expect(activeChanges.count == 1)
        #expect(activeChanges[0]?.id == viewModel.activeInstanceId)
        #expect(browser.presentedURLs.count == 1)
        #expect(browser.dismissCount == 1)
    }

    @Test func cancellingBrowserSignInStopsInFlightTask() async {
        let store = MockInstanceStore()
        let discovery = MockInstanceDiscoveryService()
        let auth = MockInstanceAuthCoordinator(store: store, browserDelay: 60)
        let viewModel = InstancesSheetViewModel(
            store: store, discoveryService: discovery, authCoordinator: auth)
        let browser = MockBrowserPresenter()

        await viewModel.discover(MockFixtures.consoleBaseURL.absoluteString)
        let signIn = Task { await viewModel.signInWithBrowser(browser: browser) }
        await instancesSheetWaitUntil { viewModel.cliLoginProgress != nil }
        #expect(viewModel.cliLoginProgress != nil)
        viewModel.cancelBrowserSignIn()
        await signIn.value

        #expect(viewModel.instances.isEmpty)
        #expect(viewModel.isSigningIn == false)
        #expect(viewModel.cliLoginProgress == nil)
        #expect(viewModel.errorMessage == nil)
        #expect(browser.dismissCount == 1)
    }

    @Test func apiKeySignInAddsAndActivatesInstance() async throws {
        let store = MockInstanceStore()
        let discovery = MockInstanceDiscoveryService { _ in
            DiscoveredInstance(
                consoleBaseURL: nil,
                apiBaseURL: MockFixtures.apiBaseURL,
                capabilities: MockFixtures.capabilities)
        }
        let auth = MockInstanceAuthCoordinator(store: store)
        let viewModel = InstancesSheetViewModel(
            store: store, discoveryService: discovery, authCoordinator: auth)

        await viewModel.discover(MockFixtures.apiBaseURL.absoluteString)
        viewModel.selectAddMode(.apiKey)
        await viewModel.signInWithAPIKey("manual-token")

        #expect(viewModel.activeInstance?.authMethod == .apiKey)
        #expect(viewModel.activeInstance?.consoleBaseURL == nil)
        let activeId = try #require(viewModel.activeInstanceId)
        #expect(try await store.token(for: activeId) == "manual-token")
    }

    @Test func invalidAPIKeyShowsClearError() async {
        let store = MockInstanceStore()
        let discovery = MockInstanceDiscoveryService()
        let auth = MockInstanceAuthCoordinator(store: store)
        auth.fail(with: .invalidToken)
        let viewModel = InstancesSheetViewModel(
            store: store, discoveryService: discovery, authCoordinator: auth)

        await viewModel.discover(MockFixtures.apiBaseURL.absoluteString)
        await viewModel.signInWithAPIKey("bad-token")

        #expect(viewModel.instances.isEmpty)
        #expect(viewModel.discoveredInstance != nil)
        #expect(viewModel.errorMessage == "That API key wasn't accepted.")
    }

    @Test func switchesActiveInstance() async {
        let store = MockInstanceStore(
            instances: [MockFixtures.instance, MockFixtures.readOnlyInstance],
            activeId: MockFixtures.instance.id,
            tokens: [
                MockFixtures.instance.id: MockFixtures.token,
                MockFixtures.readOnlyInstance.id: "other-token",
            ])
        let viewModel = makeViewModel(store: store)
        var changed: InstanceConfig?
        viewModel.onActiveInstanceChange = { changed = $0 }
        await viewModel.load()

        await viewModel.setActive(MockFixtures.readOnlyInstance.id)

        #expect(viewModel.activeInstanceId == MockFixtures.readOnlyInstance.id)
        #expect(changed?.id == MockFixtures.readOnlyInstance.id)
    }

    @Test func deletingActiveInstanceFallsBackToNext() async {
        let store = MockInstanceStore(
            instances: [MockFixtures.instance, MockFixtures.readOnlyInstance],
            activeId: MockFixtures.instance.id,
            tokens: [
                MockFixtures.instance.id: MockFixtures.token,
                MockFixtures.readOnlyInstance.id: "other-token",
            ])
        let viewModel = makeViewModel(store: store)
        var changed: InstanceConfig?
        viewModel.onActiveInstanceChange = { changed = $0 }
        await viewModel.load()

        await viewModel.delete(MockFixtures.instance.id)

        #expect(viewModel.instances == [MockFixtures.readOnlyInstance])
        #expect(viewModel.activeInstanceId == MockFixtures.readOnlyInstance.id)
        #expect(changed?.id == MockFixtures.readOnlyInstance.id)
    }

    @Test func deletingOnlyActiveInstanceProducesEmptyState() async {
        let store = MockInstanceStore.signedIn()
        let viewModel = makeViewModel(store: store)
        var changes: [InstanceConfig?] = []
        viewModel.onActiveInstanceChange = { changes.append($0) }
        await viewModel.load()

        await viewModel.delete(MockFixtures.instance.id)

        #expect(viewModel.instances.isEmpty)
        #expect(viewModel.activeInstanceId == nil)
        #expect(changes.count == 1)
        #expect(changes[0] == nil)
    }

    @Test func discoveryErrorsHaveClearMessages() async {
        let cases: [(InstanceDiscoveryError, String)] = [
            (
                .unreachable("The host could not be found."),
                "Couldn't reach this instance. The host could not be found."
            ),
            (
                .bootstrapIncomplete(state: "pending"),
                "Setup isn't complete (pending). Finish setting up Municode on the console, then try again."
            ),
        ]

        for (error, expected) in cases {
            let store = MockInstanceStore()
            let discovery = MockInstanceDiscoveryService { _ in throw error }
            let viewModel = makeViewModel(store: store, discovery: discovery)

            await viewModel.discover("https://unavailable.example.com")

            #expect(viewModel.errorMessage == expected)
        }
    }

    @Test func authErrorsHaveClearMessages() async {
        let cases: [(InstanceAuthError, String)] = [
            (InstanceAuthError.sessionExpired, "The sign-in request expired. Start again."),
            (
                InstanceAuthError.approvalForbidden,
                "Only organization Owners and Admins can approve app sign-in. Ask an Owner or Admin, or use an API key."
            ),
            (InstanceAuthError.invalidToken, "That API key wasn't accepted."),
        ]

        for (error, expected) in cases {
            let store = MockInstanceStore()
            let discovery = MockInstanceDiscoveryService()
            let auth = MockInstanceAuthCoordinator(store: store)
            auth.fail(with: error)
            let viewModel = InstancesSheetViewModel(
                store: store, discoveryService: discovery, authCoordinator: auth)
            let browser = MockBrowserPresenter()
            await viewModel.discover(MockFixtures.consoleBaseURL.absoluteString)

            if error == .invalidToken {
                await viewModel.signInWithAPIKey("bad-token")
            } else {
                await viewModel.signInWithBrowser(browser: browser)
            }

            #expect(viewModel.errorMessage == expected)
        }
    }

    private func makeViewModel(
        store: MockInstanceStore,
        discovery: MockInstanceDiscoveryService = MockInstanceDiscoveryService()
    ) -> InstancesSheetViewModel {
        InstancesSheetViewModel(
            store: store,
            discoveryService: discovery,
            authCoordinator: MockInstanceAuthCoordinator(store: store))
    }
}

@MainActor
private func instancesSheetWaitUntil(
    _ condition: @escaping @MainActor () -> Bool,
    iterations: Int = 100
) async {
    for _ in 0..<iterations {
        if condition() { return }
        await Task.yield()
    }
}
