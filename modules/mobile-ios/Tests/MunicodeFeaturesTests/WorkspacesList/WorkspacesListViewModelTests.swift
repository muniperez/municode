// SPDX-License-Identifier: MPL-2.0

import Foundation
import MunicodeCore
import Testing
@testable import MunicodeFeatures

@MainActor
@Test func WorkspacesListLoadsFixtureWorkspaces() async {
    let api = MockMunicodeAPIClient()
    let model = WorkspacesListViewModel(session: MockFixtures.session, api: api)

    await model.load()

    #expect(model.workspaces == MockFixtures.workspaces)
    #expect(model.filteredWorkspaces.map(\.name) == [
        "api-service", "billing-worker", "docs-site", "ml-pipeline", "mobile-client",
    ])
    #expect(model.errorMessage == nil)
    #expect(api.calls == [.listWorkspaces])
}

@MainActor
@Test func WorkspacesListSearchFilterAndSortMatchDashboardParity() async {
    let model = WorkspacesListViewModel(session: MockFixtures.session, api: MockMunicodeAPIClient())
    await model.load()

    model.setSearchText("MOBILE")
    #expect(model.filteredWorkspaces.map(\.id) == ["ws_git_save"])

    model.setSearchText("")
    model.setPrimaryFilter(.starting)
    #expect(model.filteredWorkspaces.map(\.id) == ["ws_provisioning"])

    model.setPrimaryFilter(nil)
    model.setEphemeralFilter(.running)
    #expect(model.filteredWorkspaces.map(\.id) == ["ws_ready"])

    model.setEphemeralFilter(nil)
    model.setSort(.activity)
    model.setSortDirection(.ascending)
    #expect(model.filteredWorkspaces.first?.id == "ws_stopped")
    #expect(model.filteredWorkspaces.last?.id == "ws_provisioning")
}

@MainActor
@Test func WorkspacesListStartAndStopReplaceWorkspaceAndRecordMutations() async {
    let api = MockMunicodeAPIClient()
    let model = WorkspacesListViewModel(session: MockFixtures.session, api: api)
    await model.load()
    api.resetCalls()

    await model.performQuickAction(on: MockFixtures.stoppedWorkspace)
    let started = model.workspaces.first { $0.id == MockFixtures.stoppedWorkspace.id }
    #expect(started.flatMap { WorkspaceStatus.primaryVm($0) }?.phase == "provisioning")

    if let started {
        await model.performQuickAction(on: started)
    }
    let stopped = model.workspaces.first { $0.id == MockFixtures.stoppedWorkspace.id }
    #expect(stopped.flatMap { WorkspaceStatus.primaryVm($0) }?.phase == "stopping")
    #expect(api.calls == [
        .workspaceAction(id: "ws_stopped", action: "start"),
        .workspaceAction(id: "ws_stopped", action: "stop"),
    ])
}

@MainActor
@Test func WorkspacesListReadOnlySessionDoesNotMutate() async {
    let session = ActiveSession(instance: MockFixtures.readOnlyInstance, token: MockFixtures.token)
    let api = MockMunicodeAPIClient()
    let model = WorkspacesListViewModel(session: session, api: api)

    #expect(model.canWrite == false)
    await model.performQuickAction(on: MockFixtures.stoppedWorkspace)
    #expect(api.calls.isEmpty)
}

@MainActor
@Test func WorkspacesListForbiddenMutationSignalsWriteDenied() async {
    let api = MockMunicodeAPIClient()
    api.stub {
        $0.workspaceError = .http(
            status: 403,
            body: ErrorBody(code: "forbidden", message: "Writes are not allowed."),
            retryAfterSeconds: nil
        )
    }
    let model = WorkspacesListViewModel(session: MockFixtures.session, api: api)
    var writeDenied = false
    model.onWriteDenied = {
        writeDenied = true
    }

    await model.performQuickAction(on: MockFixtures.stoppedWorkspace)

    #expect(writeDenied)
    #expect(model.errorMessage == "Writes are not allowed.")
    #expect(api.calls == [.workspaceAction(id: "ws_stopped", action: "start")])
}

@MainActor
@Test func WorkspacesListPollingUsesAdaptiveCadenceAndPausesAtLimit() async {
    let clock = MockPollingClock()
    let api = MockMunicodeAPIClient()
    let model = WorkspacesListViewModel(session: MockFixtures.session, api: api, clock: clock)
    await model.load()

    model.startPolling()
    await waitUntil { model.isPollingPaused }

    #expect(clock.sleeps == Array(repeating: 3, count: 15)
        + Array(repeating: 10, count: 13)
        + [5])
    #expect(api.calls.filter { $0 == .listWorkspaces }.count == 30)
}

@MainActor
@Test func WorkspacesListPollingStopsResumesAndManualRefreshRestartsWindow() async {
    let clock = MockPollingClock()
    let api = MockMunicodeAPIClient()
    let model = WorkspacesListViewModel(session: MockFixtures.session, api: api, clock: clock)
    await model.load()

    model.startPolling()
    model.stopPolling()
    await Task.yield()
    #expect(clock.sleeps.isEmpty)

    model.startPolling()
    await waitUntil { model.isPollingPaused }
    let firstWindowSleepCount = clock.sleeps.count
    #expect(firstWindowSleepCount == 29)

    await model.refresh()
    await waitUntil { clock.sleeps.count == firstWindowSleepCount * 2 }
    #expect(model.isPollingPaused)
    model.stopPolling()
}

@MainActor
private func waitUntil(
    attempts: Int = 2_000,
    _ condition: @MainActor () -> Bool
) async {
    for _ in 0..<attempts {
        if condition() { return }
        await Task.yield()
    }
    Issue.record("Condition was not satisfied")
}
