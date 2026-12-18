// SPDX-License-Identifier: MPL-2.0

import Foundation
import MunicodeCore
import Testing
@testable import MunicodeUI

@Test func workspacePhaseFormatterMatchesDashboardForFixtures() {
    let expected: [(String, PhaseState)] = [
        ("ws_ready", PhaseState(value: .ready, label: "Running")),
        ("ws_stopped", PhaseState(value: .stopped, label: "Stopped")),
        ("ws_provisioning", PhaseState(value: .starting, label: "Starting")),
        ("ws_git_save", PhaseState(value: .attention, label: "Git save blocked")),
        ("ws_failed", PhaseState(value: .attention, label: "Needs attention")),
    ]

    for (id, phase) in expected {
        let workspace = MockFixtures.workspaces.first { $0.id == id }
        #expect(workspace != nil)
        if let workspace {
            #expect(WorkspacePhaseFormatter.primaryState(workspace) == phase)
        }
    }

    #expect(WorkspacePhaseFormatter.ephemeralSummary(MockFixtures.readyWorkspace).label == "1 running")
    #expect(WorkspacePhaseFormatter.ephemeralSummary(MockFixtures.stoppedWorkspace).label == "None")
    #expect(WorkspacePhaseFormatter.ephemeralSummary(MockFixtures.gitSaveBlockedWorkspace).label == "1 needs attention")
    #expect(WorkspacePhaseFormatter.ephemeralSummary(MockFixtures.failedWorkspace).label == "None")
}

@Test func workspacePhaseLabelMatchesDashboard() {
    let starting = MockFixtures.vm(
        id: "starting", desiredState: "running", phase: "provisioning", startupStage: "preparing_vm")
    let reconciling = MockFixtures.vm(
        id: "retrying", desiredState: "running", phase: "blocked",
        startupOperationStatus: "pending")
    let failed = MockFixtures.vm(id: "failed", desiredState: "running", phase: "failed")

    #expect(WorkspacePhaseFormatter.phaseLabel(starting) == "Starting VM…")
    #expect(WorkspacePhaseFormatter.phaseLabel(reconciling) == "Still starting…")
    #expect(WorkspacePhaseFormatter.phaseLabel(failed) == "VM startup failed")
}

@Test func gitStatusFormatterCoversDashboardValues() {
    #expect(GitStatusFormatter.string(for: "not_applicable") == "Not applicable")
    #expect(GitStatusFormatter.string(for: "base_verification_pending") == "Base verification pending")
    #expect(GitStatusFormatter.string(for: "awaiting_save") == "Awaiting save")
    #expect(GitStatusFormatter.string(for: "saved") == "Saved")
}

@Test func byteSizeFormatterMatchesDashboardBoundaries() {
    #expect(ByteSizeFormatter.string(from: nil) == "Unknown")
    #expect(ByteSizeFormatter.string(from: 0) == "0 B")
    #expect(ByteSizeFormatter.string(from: 1_023) == "1023 B")
    #expect(ByteSizeFormatter.string(from: 1_024) == "1.0 KiB")
    #expect(ByteSizeFormatter.string(from: 1_536) == "1.5 KiB")
    #expect(ByteSizeFormatter.string(from: 100 * 1_024) == "100 KiB")
    #expect(ByteSizeFormatter.string(from: 1_048_576) == "1.0 MiB")
    #expect(ByteSizeFormatter.string(from: 1_073_741_824) == "1.0 GiB")
    #expect(ByteSizeFormatter.string(from: 1_099_511_627_776) == "1.0 TiB")
}

@Test func currencyFormatterMatchesDashboardRatesAndNilHandling() {
    let formatter = CurrencyFormatter(locale: Locale(identifier: "en_US"))
    #expect(formatter.hourlyRate(Decimal(string: "0.125"), currencyCode: "USD") == "$0.125/hour while running")
    #expect(formatter.monthlyRate(Decimal(string: "1.25"), currencyCode: "USD") == "$1.25/month")
    #expect(formatter.string(from: Decimal(string: "91.25"), currencyCode: "USD") == "$91.25")
    #expect(formatter.string(from: nil, currencyCode: "USD") == nil)
}

@Test func relativeTimeFormatterMatchesDashboardWithInjectedNow() {
    let now = Date(timeIntervalSince1970: 100_000)
    let formatter = RelativeTimeFormatter(now: now)
    #expect(formatter.string(from: now.addingTimeInterval(30)) == "just now")
    #expect(formatter.string(from: now.addingTimeInterval(-59)) == "just now")
    #expect(formatter.string(from: now.addingTimeInterval(-60)) == "1m ago")
    #expect(formatter.string(from: now.addingTimeInterval(-3_599)) == "59m ago")
    #expect(formatter.string(from: now.addingTimeInterval(-3_600)) == "1h ago")
    #expect(formatter.string(from: now.addingTimeInterval(-86_400)) == "1d ago")
}
