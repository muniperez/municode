// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import Testing
import UIKit
@testable import MunicodeUI

@Test func startupStagesDifferForPrimaryAndEphemeralVms() throws {
    let primaryVm = try #require(MockFixtures.provisioningWorkspace.vms?.first)
    let primary = VmStartup(vm: primaryVm)
    let ephemeral = VmStartup(vm: MockFixtures.vm(
        id: "ephemeral", kind: "ephemeral", desiredState: "running", phase: "provisioning",
        startupStage: "setting_up"))

    #expect(primary.stages.map(\.id) == [
        "preparing_vm", "preparing_storage", "setting_up", "checking_readiness", "ready",
    ])
    #expect(primary.current == 1)
    #expect(ephemeral.stages.map(\.id) == ["preparing_vm", "setting_up", "checking_readiness", "ready"])
    #expect(ephemeral.current == 1)
}

@Test
@MainActor
func viewsInstantiateAndConfigureWithFixtures() throws {
    let phaseBadge = PhaseBadgeView()
    phaseBadge.configure(with: WorkspacePhaseFormatter.primaryState(MockFixtures.readyWorkspace))
    #expect(phaseBadge.accessibilityLabel == "Running")

    let stepper = StartupStageStepperView()
    let primaryVm = try #require(MockFixtures.provisioningWorkspace.vms?.first)
    stepper.configure(with: VmStartup(vm: primaryVm))
    #expect(stepper.accessibilityLabel?.contains("Preparing storage") == true)

    let metrics = ResourceMetricsRowView()
    metrics.configure(with: MockFixtures.currentResources)
    #expect(metrics.accessibilityLabel?.contains("CPU: 24%") == true)
    #expect(metrics.accessibilityLabel?.contains("Disk: 14.0 GiB available of 20.0 GiB") == true)
    metrics.configure(with: nil)
    #expect(metrics.accessibilityLabel?.contains("Waiting for the first sample") == true)
    metrics.configure(with: DevelopmentWorkspaceVmResources(state: "stale"))
    #expect(metrics.accessibilityLabel?.contains("Stale") == true)
    metrics.configure(with: MockFixtures.historicalResources)
    #expect(metrics.accessibilityLabel?.contains("Last known") == true)
    metrics.configure(with: DevelopmentWorkspaceVmResources(state: "unsupported"))
    #expect(metrics.accessibilityLabel?.contains("Not supported") == true)

    let history = MockFixtures.resourceHistory()
    let sparkline = ResourceSparklineView()
    sparkline.configure(with: history, metric: .cpu)
    sparkline.frame = CGRect(x: 0, y: 0, width: 200, height: 40)
    sparkline.layoutIfNeeded()
    #expect(sparkline.accessibilityLabel?.contains("60 of 60 readings available") == true)
    sparkline.configure(with: history, metric: .memory)
    sparkline.configure(with: history, metric: .disk)

    let banner = InlineBannerView()
    for style in InlineBannerStyle.allCases {
        banner.configure(style: style, message: "Synthetic message", actionTitle: "Retry", action: {})
        #expect(banner.accessibilityLabel == "Synthetic message")
    }

    let pill = GlassPillView(title: MockFixtures.instance.displayHost)
    pill.configure(title: "api.example.com")
    #expect(pill.accessibilityLabel == "api.example.com, switch instance")

    let navigationController = UINavigationController()
    MunicodeNavigationStyle.apply(to: navigationController)
    #expect(navigationController.navigationBar.prefersLargeTitles)

    let button = GlassButtonFactory.capsuleButton(title: "Start", action: {})
    #expect(button.configuration?.title == "Start")
    #expect(GlassButtonFactory.closeBarButtonItem(action: {}).customView != nil)
    #expect(GlassButtonFactory.confirmBarButtonItem(action: {}).customView != nil)
}
