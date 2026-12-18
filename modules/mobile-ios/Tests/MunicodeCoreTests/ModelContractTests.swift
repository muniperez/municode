// SPDX-License-Identifier: MPL-2.0

import Foundation
import Testing
@testable import MunicodeCore

private func fixture(_ name: String) throws -> Data {
    let url = try #require(Bundle.module.url(forResource: name, withExtension: "json", subdirectory: "Fixtures"))
    return try Data(contentsOf: url)
}

private func decode<T: Decodable>(_ type: T.Type, _ name: String) throws -> T {
    try MunicodeJSON.makeDecoder().decode(type, from: fixture(name))
}

private func roundTrip<T: Codable & Equatable>(_ value: T) throws -> T {
    try MunicodeJSON.makeDecoder().decode(T.self, from: MunicodeJSON.makeEncoder().encode(value))
}

private func double(_ value: Decimal) -> Double { NSDecimalNumber(decimal: value).doubleValue }

@Suite("Model contracts")
struct ModelContractTests {
    @Test func decodesWorkspaceWireFormatAndRoundTrips() throws {
        let workspace = try decode(DevelopmentWorkspace.self, "workspace")

        #expect(workspace.id == "ws_01JDEMO")
        #expect(workspace.volumeSizeGb == 20)
        #expect(workspace.volumeStatus == "attaching")
        #expect(abs(double(workspace.estimatedMonthlyCompute) - 43.8) < 0.0001)
        #expect(workspace.vms?.count == 2)
        let primary = try #require(WorkspaceStatus.primaryVm(workspace))
        #expect(primary.startupStage == "preparing_storage")
        #expect(primary.startupOperationStatus == "running")
        let ephemeral = try #require(WorkspaceStatus.ephemeralVms(workspace).first)
        #expect(ephemeral.gitStatus == "awaiting_save")
        #expect(ephemeral.taskLeases?.first?.taskId == "task_1")
        #expect(ephemeral.resources?.unavailable["cpu"] == "vm_stopped")
        #expect(workspace.agents?.first?.name == "Codex")

        #expect(try roundTrip(workspace) == workspace)
    }

    @Test func parsesDotNetSevenDigitFractionalDates() throws {
        let workspace = try decode(DevelopmentWorkspace.self, "workspace")
        let expected = try #require(MunicodeJSON.parseDate("2026-11-28T19:58:01.123Z"))
        #expect(workspace.lastActivityAt == expected)
        #expect(MunicodeJSON.parseDate("2026-11-20T08:15:30.5+00:00") == MunicodeJSON.parseDate("2026-11-20T08:15:30.500Z"))
        #expect(MunicodeJSON.parseDate("2026-11-20T00:00:00Z") != nil)
        #expect(MunicodeJSON.parseDate("not a date") == nil)
    }

    @Test func decodesSelectionsAndRoundTrips() throws {
        let selections = try decode(WorkspaceSelections.self, "selections")

        #expect(selections.available)
        #expect(selections.options.count == 2)
        #expect(selections.options[0].isDefault)
        #expect(selections.options[1].agents == nil)
        #expect(abs(double(try #require(selections.volumeMonthlyRatePerGb)) - 0.1) < 0.0001)
        #expect(try roundTrip(selections) == selections)
    }

    @Test func decodesResourcesAndRoundTrips() throws {
        let resources = try decode(DevelopmentWorkspaceVmResources.self, "resources")

        #expect(resources.state == "current")
        #expect(resources.cpu?.utilizationPercent == 23.5)
        #expect(resources.memory?.totalBytes == 8_589_934_592)
        #expect(resources.filesystems.first?.paths == ["/workspace", "/home/municode"])
        #expect(try roundTrip(resources) == resources)
    }

    @Test func decodesResourceHistoryWithUnknownSamples() throws {
        let history = try decode(DevelopmentWorkspaceVmResourceHistory.self, "resource-history")

        #expect(history.samples.count == 2)
        #expect(history.samples[0].memoryUsedBytes == 3_221_225_472)
        #expect(history.samples[1].cpuUtilizationPercent == nil)
        #expect(try roundTrip(history) == history)
    }

    @Test func decodesErrorResponseAndRoundTrips() throws {
        let response = try decode(ErrorResponse.self, "error")

        #expect(response.error.code == "workspace_volume_size_invalid")
        #expect(response.error.details == [ErrorDetail(field: "volumeSizeGb", message: "Must be between 10 and 10000.")])
        #expect(try roundTrip(response) == response)

        let minimal = try MunicodeJSON.makeDecoder().decode(ErrorResponse.self, from: Data(#"{"error":{"code":"forbidden"}}"#.utf8))
        #expect(minimal.error.message == "")
        #expect(minimal.error.details.isEmpty)
    }

    @Test func encodesRequestsWithServerFieldNames() throws {
        let create = CreateDevelopmentWorkspaceRequest(
            organizationId: "org_demo", name: "api", imageId: "img", profile: "standard", planId: "plan",
            volumeSizeGb: 20, idempotencyKey: "key")
        let createJSON = try #require(String(data: MunicodeJSON.makeEncoder().encode(create), encoding: .utf8))
        #expect(createJSON == #"{"idempotencyKey":"key","imageId":"img","name":"api","organizationId":"org_demo","planId":"plan","profile":"standard","startPrimaryVm":true,"volumeSizeGb":20}"#)

        let idle = UpdateIdleTimeoutRequest(idleTimeoutMinutes: nil, keepRunning: true)
        let idleJSON = try #require(String(data: MunicodeJSON.makeEncoder().encode(idle), encoding: .utf8))
        #expect(idleJSON == #"{"idleTimeoutMinutes":null,"keepRunning":true}"#)

        let launch = GatewayLaunchRequest(generation: 3, service: .t3)
        let launchJSON = try #require(String(data: MunicodeJSON.makeEncoder().encode(launch), encoding: .utf8))
        #expect(launchJSON == #"{"generation":3,"service":"t3"}"#)
    }

    @Test func classifiesFixtureStatesLikeTheDashboard() {
        #expect(WorkspaceStatus.primaryState(MockFixtures.readyWorkspace) == PhaseState(value: .ready, label: "Running"))
        #expect(WorkspaceStatus.primaryState(MockFixtures.stoppedWorkspace).label == "Stopped")
        #expect(WorkspaceStatus.primaryState(MockFixtures.provisioningWorkspace).value == .starting)
        #expect(WorkspaceStatus.primaryState(MockFixtures.gitSaveBlockedWorkspace).label == "Git save blocked")
        #expect(WorkspaceStatus.primaryState(MockFixtures.failedWorkspace).label == "Needs attention")
        #expect(WorkspaceStatus.ephemeralSummary(MockFixtures.readyWorkspace).label == "1 running")
        #expect(WorkspaceStatus.ephemeralSummary(MockFixtures.stoppedWorkspace).state == EphemeralSummaryState.none)

        let failed = VmStartup(vm: MockFixtures.failedWorkspace.vms![0])
        #expect(failed.failed && !failed.starting)
        let starting = VmStartup(vm: MockFixtures.provisioningWorkspace.vms![0])
        #expect(starting.starting)
        #expect(starting.stages.map(\.id).contains("preparing_storage"))
        #expect(starting.current == 1)
        let ephemeral = VmStartup(vm: MockFixtures.readyWorkspace.vms![1])
        #expect(!ephemeral.stages.map(\.id).contains("preparing_storage"))
    }

    @Test func adaptivePollingMatchesDashboardCadence() {
        let policy = AdaptivePollingPolicy.standard
        #expect(policy.nextDelay(elapsed: 0) == 3)
        #expect(policy.nextDelay(elapsed: 44) == 3)
        #expect(policy.nextDelay(elapsed: 45) == 10)
        #expect(policy.nextDelay(elapsed: 175) == 5)
        #expect(policy.nextDelay(elapsed: 180) == nil)
    }

    @Test func instanceWriteScopeGating() {
        #expect(MockFixtures.instance.canWriteWorkspaces)
        #expect(!MockFixtures.readOnlyInstance.canWriteWorkspaces)
        var unknown = MockFixtures.readOnlyInstance
        unknown.scopes = nil
        #expect(unknown.canWriteWorkspaces)
        unknown.writeDenied = true
        #expect(!unknown.canWriteWorkspaces)
        #expect(!MockFixtures.session.context.description.contains(MockFixtures.token))
    }

    @Test func launchURLValidatorRejectsUnsafeURLs() throws {
        let now = MockFixtures.referenceDate
        let ok = GatewayLaunchResponse(url: "https://t3.example.com/__municode/launch?code=x", expiresAt: now + 60)
        #expect(try LaunchURLValidator.validate(ok, now: now).host() == "t3.example.com")

        let cases: [(String, Date, LaunchURLRejection)] = [
            ("http://t3.example.com/launch", now + 60, .notHTTPS),
            ("https://user:pass@t3.example.com/launch", now + 60, .embeddedCredentials),
            ("https:///launch", now + 60, .missingHost),
            ("https://t3.example.com/launch", now - 1, .expired),
        ]
        for (url, expiresAt, reason) in cases {
            #expect(throws: MunicodeApiError.invalidLaunchURL(reason)) {
                try LaunchURLValidator.validate(GatewayLaunchResponse(url: url, expiresAt: expiresAt), now: now)
            }
        }
    }
}
