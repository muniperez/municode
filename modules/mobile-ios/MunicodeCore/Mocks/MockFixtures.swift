// SPDX-License-Identifier: MPL-2.0

import Foundation

/// Deterministic sample data covering every primary-VM state the UI renders.
public enum MockFixtures {
    public static let referenceDate = Date(timeIntervalSince1970: 1_795_000_000)
    public static let organization = OrganizationSummary(id: "org_demo", name: "Demo Org", slug: "demo", role: "owner")
    public static let apiBaseURL = URL(string: "https://api.example.com")!
    public static let consoleBaseURL = URL(string: "https://console.example.com")!

    public static let instance = InstanceConfig(
        id: UUID(uuidString: "00000000-0000-4000-8000-000000000001")!, consoleBaseURL: consoleBaseURL,
        apiBaseURL: apiBaseURL, organization: organization, accountEmail: "owner@example.com",
        authMethod: .cliLogin, scopes: ApiKeyScope.cliLoginDefault, createdAt: referenceDate)

    public static let readOnlyInstance = InstanceConfig(
        id: UUID(uuidString: "00000000-0000-4000-8000-000000000002")!, consoleBaseURL: nil,
        apiBaseURL: URL(string: "https://api.other.example.com")!,
        organization: OrganizationSummary(id: "org_other", name: "Other Org", slug: "other", role: "api_key"),
        authMethod: .apiKey, scopes: [ApiKeyScope.workspacesRead], createdAt: referenceDate)

    public static let token = "mk_test_token_never_logged"
    public static let session = ActiveSession(instance: instance, token: token)

    public static let capabilities = AccountCapabilities(
        password: true, google: false, emailRecovery: true, bootstrapState: "ready", keepSignedIn: true,
        passkey: false)

    public static let runtimeConfig = RuntimeConfig(
        apiBaseUrl: apiBaseURL.absoluteString, sourceUrl: "https://github.com/muniperez/municode",
        auth: .init(origin: apiBaseURL.absoluteString, capabilitiesUrl: "\(apiBaseURL.absoluteString)/api/account/capabilities"))

    public static let me = MeResponse(
        id: "usr_owner", email: "owner@example.com", displayName: "Owner", organizations: [organization])

    public static let apiKeyMe = MeResponse(
        id: "key_manual", email: "api-key", displayName: "API key",
        organizations: [OrganizationSummary(id: organization.id, name: organization.name, slug: organization.slug,
                                            role: "api_key")])

    public static func cliLoginSession(expiresIn seconds: TimeInterval = 600, now: Date = referenceDate)
        -> CliLoginSessionCreateResponse {
        CliLoginSessionCreateResponse(
            sessionId: "cli_demo", loginUrl: "\(consoleBaseURL.absoluteString)/cli/login?session=cli_demo",
            status: "pending", expiresAt: now.addingTimeInterval(seconds))
    }

    public static let cliExchange = CliLoginSessionExchangeResponse(
        token: token, email: "owner@example.com", organization: organization, scopes: ApiKeyScope.cliLoginDefault)

    // MARK: Resources

    public static let currentResources = DevelopmentWorkspaceVmResources(
        state: "current", observedAt: referenceDate, receivedAt: referenceDate,
        cpu: .init(logicalCount: 4, utilizationPercent: 23.5, windowSeconds: 60),
        memory: .init(totalBytes: 8 * 1_073_741_824, availableBytes: 5 * 1_073_741_824),
        filesystems: [
            .init(paths: ["/workspace"], totalBytes: 20 * 1_073_741_824, freeBytes: 15 * 1_073_741_824,
                  availableBytes: 14 * 1_073_741_824, roles: ["workspace"])
        ],
        unavailable: [:], diskUsageSupported: true, directoryDeletionSupported: true)

    public static let historicalResources = DevelopmentWorkspaceVmResources(
        state: "historical", observedAt: referenceDate.addingTimeInterval(-3600), cpu: nil, memory: nil,
        filesystems: [], unavailable: ["cpu": "vm_stopped"])

    public static func resourceHistory(vmId: String = "vm_ready_primary", generation: Int64 = 3)
        -> DevelopmentWorkspaceVmResourceHistory {
        let start = referenceDate.addingTimeInterval(-3600)
        let samples = (0..<60).map { minute -> DevelopmentWorkspaceVmResourceHistory.Sample in
            let at = start.addingTimeInterval(TimeInterval(minute * 60))
            return .init(
                minute: at, observedAt: at.addingTimeInterval(5), cpuUtilizationPercent: Double(10 + minute % 30),
                memoryUsedBytes: Int64(3 * 1_073_741_824 + minute * 1_048_576), memoryTotalBytes: 8 * 1_073_741_824,
                workspaceDiskUsedBytes: 6 * 1_073_741_824, workspaceDiskTotalBytes: 20 * 1_073_741_824)
        }
        return .init(vmId: vmId, generation: generation, windowStart: start, windowEnd: referenceDate, samples: samples)
    }

    // MARK: VMs

    public static func vm(
        id: String, kind: String = "primary", generation: Int64 = 1, desiredState: String, phase: String,
        errorCode: String? = nil, errorMessage: String? = nil, startupStage: String? = nil,
        startupOperationStatus: String? = nil, startAfterStop: Bool = false, gitStatus: String = "not_applicable",
        workBranch: String? = nil, resources: DevelopmentWorkspaceVmResources? = nil,
        shutdownDeadline: Date? = nil, lastActivityAt: Date? = nil
    ) -> DevelopmentWorkspaceVm {
        DevelopmentWorkspaceVm(
            id: id, kind: kind, generation: generation, desiredState: desiredState, phase: phase,
            imageId: "img_ubuntu", profile: "standard", planId: "plan_vc2_4c_8gb", providerAccountId: "pa_demo",
            region: "ewr", sku: "vc2-4c-8gb", errorCode: errorCode, errorMessage: errorMessage,
            lastActivityAt: lastActivityAt, shutdownDeadline: shutdownDeadline,
            repository: kind == "ephemeral" ? "https://github.com/example/app.git" : nil,
            baseRef: kind == "ephemeral" ? "main" : nil,
            baseCommit: kind == "ephemeral" ? String(repeating: "a", count: 40) : nil, workBranch: workBranch,
            pushAuthorized: kind == "ephemeral", ignoredDataAcknowledged: kind == "ephemeral", gitStatus: gitStatus,
            computeHourlyRate: Decimal(string: "0.06")!, estimatedMonthlyCompute: Decimal(string: "43.80")!,
            computeReserved: desiredState == "running", revision: generation, startAfterStop: startAfterStop,
            startupStage: startupStage, resources: resources, startupOperationStatus: startupOperationStatus)
    }

    public static func workspace(
        id: String, name: String, primary: DevelopmentWorkspaceVm, ephemeral: [DevelopmentWorkspaceVm] = [],
        volumeStatus: String = "mounted", createdAt: Date = referenceDate, lastActivityAt: Date? = nil,
        idleTimeoutMinutes: Int? = nil, keepRunning: Bool = false
    ) -> DevelopmentWorkspace {
        DevelopmentWorkspace(
            id: id, organizationId: organization.id, name: name, imageId: primary.imageId, profile: primary.profile,
            planId: primary.planId, providerAccountId: primary.providerAccountId, region: primary.region,
            sku: primary.sku, volumeSizeGb: 20, desiredState: primary.desiredState, phase: primary.phase,
            generation: primary.generation, errorCode: primary.errorCode, errorMessage: primary.errorMessage,
            lastActivityAt: lastActivityAt, shutdownDeadline: primary.shutdownDeadline,
            estimatedMonthlyCompute: primary.estimatedMonthlyCompute,
            estimatedMonthlyStorage: Decimal(string: "2.00")!, currency: "USD", revision: primary.revision,
            createdAt: createdAt, updatedAt: createdAt, vms: [primary] + ephemeral, primaryVmId: primary.id,
            volumeStatus: volumeStatus, createdBy: "usr_owner", idleTimeoutMinutes: idleTimeoutMinutes,
            effectiveIdleTimeoutMinutes: idleTimeoutMinutes ?? 60, keepRunning: keepRunning,
            agents: [DevelopmentWorkspaceAgent(id: "codex", name: "Codex", version: "1.0.0")], storageLayout: 2)
    }

    /// Running and ready, with an `awaiting_save` ephemeral VM.
    public static let readyWorkspace = workspace(
        id: "ws_ready", name: "api-service",
        primary: vm(id: "vm_ready_primary", generation: 3, desiredState: "running", phase: "ready",
                    resources: currentResources,
                    shutdownDeadline: referenceDate.addingTimeInterval(1800),
                    lastActivityAt: referenceDate.addingTimeInterval(-120)),
        ephemeral: [
            vm(id: "vm_ready_eph", kind: "ephemeral", generation: 2, desiredState: "running", phase: "ready",
               gitStatus: "awaiting_save", workBranch: "municode/fix-login", resources: currentResources)
        ],
        lastActivityAt: referenceDate.addingTimeInterval(-120))

    public static let stoppedWorkspace = workspace(
        id: "ws_stopped", name: "billing-worker",
        primary: vm(id: "vm_stopped_primary", generation: 5, desiredState: "stopped", phase: "stopped",
                    resources: historicalResources),
        volumeStatus: "retained", createdAt: referenceDate.addingTimeInterval(-86_400))

    /// Starting, with a reported startup stage (detail responses only).
    public static let provisioningWorkspace = workspace(
        id: "ws_provisioning", name: "docs-site",
        primary: vm(id: "vm_provisioning_primary", desiredState: "running", phase: "provisioning",
                    startupStage: "preparing_storage", startupOperationStatus: "running"),
        volumeStatus: "attaching")

    /// Primary stopped while an ephemeral VM waits for its Git save.
    public static let gitSaveBlockedWorkspace = workspace(
        id: "ws_git_save", name: "mobile-client",
        primary: vm(id: "vm_git_primary", generation: 2, desiredState: "running", phase: "awaiting_git_save"),
        ephemeral: [
            vm(id: "vm_git_eph", kind: "ephemeral", generation: 4, desiredState: "stopped",
               phase: "awaiting_git_save", gitStatus: "awaiting_save", workBranch: "municode/experiment")
        ])

    public static let failedWorkspace = workspace(
        id: "ws_failed", name: "ml-pipeline",
        primary: vm(id: "vm_failed_primary", generation: 7, desiredState: "running", phase: "failed",
                    errorCode: "provider_capacity", errorMessage: "The provider has no capacity in this region.",
                    startupStage: "setting_up", startupOperationStatus: "failed"),
        volumeStatus: "unavailable")

    public static let workspaces = [readyWorkspace, stoppedWorkspace, provisioningWorkspace,
                                    gitSaveBlockedWorkspace, failedWorkspace]

    // MARK: Selections

    public static let defaultOption = WorkspaceSelectionOption(
        imageId: "img_ubuntu", imageName: "Ubuntu 24.04 + T3", profile: "standard", planId: "plan_vc2_4c_8gb",
        planName: "Vultr 4 vCPU / 8 GB", providerAccountName: "Vultr", region: "ewr", sku: "vc2-4c-8gb", cpuCount: 4,
        memoryGiB: 8, computeHourlyRate: Decimal(string: "0.06")!, isDefault: true,
        agents: [DevelopmentWorkspaceAgent(id: "codex", name: "Codex", version: "1.0.0")])

    public static let largeOption = WorkspaceSelectionOption(
        imageId: "img_ubuntu", imageName: "Ubuntu 24.04 + T3", profile: "large", planId: "plan_cx33",
        planName: "Hetzner CX33", providerAccountName: "Hetzner", region: "fsn1", sku: "cx33", cpuCount: 8,
        memoryGiB: 16, computeHourlyRate: Decimal(string: "0.12")!, isDefault: false)

    public static let selections = WorkspaceSelections(
        available: true, options: [defaultOption, largeOption], currency: "USD",
        volumeMonthlyRatePerGb: Decimal(string: "0.10")!)

    public static let unavailableSelections = WorkspaceSelections(
        available: false, unavailableReason: "No provider account is configured.", options: [], currency: "USD",
        missingConfiguration: "provider_account")

    public static func launchResponse(expiresIn seconds: TimeInterval = 60, now: Date = Date()) -> GatewayLaunchResponse {
        GatewayLaunchResponse(url: "https://t3-ws-ready.gateway.example.com/__municode/launch?code=one-time",
                              expiresAt: now.addingTimeInterval(seconds))
    }
}
