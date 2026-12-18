// SPDX-License-Identifier: MPL-2.0

import Foundation

// MARK: - Selections

public struct WorkspaceSelectionOption: Codable, Sendable, Equatable, Hashable {
    public var imageId: String
    public var imageName: String
    public var profile: String
    public var planId: String
    public var planName: String
    public var providerAccountName: String
    public var region: String
    public var sku: String
    public var cpuCount: Int
    public var memoryGiB: Int
    public var computeHourlyRate: Decimal
    public var isDefault: Bool
    public var agents: [DevelopmentWorkspaceAgent]?

    public init(
        imageId: String, imageName: String, profile: String, planId: String, planName: String,
        providerAccountName: String, region: String, sku: String, cpuCount: Int, memoryGiB: Int,
        computeHourlyRate: Decimal, isDefault: Bool, agents: [DevelopmentWorkspaceAgent]? = nil
    ) {
        self.imageId = imageId
        self.imageName = imageName
        self.profile = profile
        self.planId = planId
        self.planName = planName
        self.providerAccountName = providerAccountName
        self.region = region
        self.sku = sku
        self.cpuCount = cpuCount
        self.memoryGiB = memoryGiB
        self.computeHourlyRate = computeHourlyRate
        self.isDefault = isDefault
        self.agents = agents
    }

    /// Stable identity of one admitted image/profile/plan choice.
    public var selectionKey: String { "\(imageId)|\(profile)|\(planId)" }
}

public struct WorkspaceSelections: Codable, Sendable, Equatable, Hashable {
    public var available: Bool
    public var unavailableReason: String?
    public var options: [WorkspaceSelectionOption]
    public var currency: String?
    /// Retained-volume monthly price per GB. Nil when the operator has no storage pricing.
    public var volumeMonthlyRatePerGb: Decimal?
    public var missingConfiguration: String?

    public init(
        available: Bool, unavailableReason: String? = nil, options: [WorkspaceSelectionOption],
        currency: String? = nil, volumeMonthlyRatePerGb: Decimal? = nil, missingConfiguration: String? = nil
    ) {
        self.available = available
        self.unavailableReason = unavailableReason
        self.options = options
        self.currency = currency
        self.volumeMonthlyRatePerGb = volumeMonthlyRatePerGb
        self.missingConfiguration = missingConfiguration
    }
}

// MARK: - Requests

public struct CreateDevelopmentWorkspaceRequest: Codable, Sendable, Equatable, Hashable {
    public static let volumeSizeRange = 10...10_000
    public static let defaultVolumeSizeGb = 20
    public static let nameMaxLength = 128

    public var organizationId: String
    public var name: String
    public var imageId: String
    public var profile: String
    public var planId: String
    public var volumeSizeGb: Int
    public var idempotencyKey: String
    public var startPrimaryVm: Bool

    public init(
        organizationId: String, name: String, imageId: String, profile: String, planId: String,
        volumeSizeGb: Int, idempotencyKey: String, startPrimaryVm: Bool = true
    ) {
        self.organizationId = organizationId
        self.name = name
        self.imageId = imageId
        self.profile = profile
        self.planId = planId
        self.volumeSizeGb = volumeSizeGb
        self.idempotencyKey = idempotencyKey
        self.startPrimaryVm = startPrimaryVm
    }
}

public struct UpdateIdleTimeoutRequest: Codable, Sendable, Equatable, Hashable {
    public static let minutesRange = 1...10_080

    /// Nil uses the organization default. The key is always sent because the API marks it `JsonRequired`.
    public var idleTimeoutMinutes: Int?
    public var keepRunning: Bool

    public init(idleTimeoutMinutes: Int?, keepRunning: Bool) {
        self.idleTimeoutMinutes = idleTimeoutMinutes
        self.keepRunning = keepRunning
    }

    private enum CodingKeys: String, CodingKey { case idleTimeoutMinutes, keepRunning }

    public func encode(to encoder: any Encoder) throws {
        var container = encoder.container(keyedBy: CodingKeys.self)
        try container.encode(idleTimeoutMinutes, forKey: .idleTimeoutMinutes)
        try container.encode(keepRunning, forKey: .keepRunning)
    }
}

public struct VmGenerationRequest: Codable, Sendable, Equatable, Hashable {
    public var generation: Int64

    public init(generation: Int64) { self.generation = generation }
}

/// Schedules a new size for the VM's next start. Never resizes live compute.
public struct ResizeVmRequest: Codable, Sendable, Equatable, Hashable {
    public var generation: Int64
    public var imageId: String
    public var profile: String
    public var planId: String

    public init(generation: Int64, imageId: String, profile: String, planId: String) {
        self.generation = generation
        self.imageId = imageId
        self.profile = profile
        self.planId = planId
    }
}

public struct LaunchEphemeralVmRequest: Codable, Sendable, Equatable, Hashable {
    public var imageId: String
    public var profile: String
    public var planId: String
    public var repository: String
    public var baseRef: String
    public var baseCommit: String
    public var pushAuthorized: Bool
    public var acknowledgeIgnoredDataLoss: Bool
    public var idempotencyKey: String
    public var repositoryCredentialRef: String?

    public init(
        imageId: String, profile: String, planId: String, repository: String, baseRef: String, baseCommit: String,
        pushAuthorized: Bool, acknowledgeIgnoredDataLoss: Bool, idempotencyKey: String,
        repositoryCredentialRef: String? = nil
    ) {
        self.imageId = imageId
        self.profile = profile
        self.planId = planId
        self.repository = repository
        self.baseRef = baseRef
        self.baseCommit = baseCommit
        self.pushAuthorized = pushAuthorized
        self.acknowledgeIgnoredDataLoss = acknowledgeIgnoredDataLoss
        self.idempotencyKey = idempotencyKey
        self.repositoryCredentialRef = repositoryCredentialRef
    }
}

public struct DiscardVmRequest: Codable, Sendable, Equatable, Hashable {
    public var generation: Int64
    public var discardLocalData: Bool
    public var acknowledgeIgnoredDataLoss: Bool

    public init(generation: Int64, discardLocalData: Bool = true, acknowledgeIgnoredDataLoss: Bool = true) {
        self.generation = generation
        self.discardLocalData = discardLocalData
        self.acknowledgeIgnoredDataLoss = acknowledgeIgnoredDataLoss
    }
}

// MARK: - Actions

public enum WorkspaceAction: String, Sendable, CaseIterable {
    case start
    case stop
    case stopAll = "stop-all"
    case cancelIdleStop = "cancel-idle-stop"
}

public enum VmAction: String, Sendable, CaseIterable {
    case start
    case stop
    case cancelIdleStop = "cancel-idle-stop"
}

// MARK: - Gateway

public enum GatewayService: String, Codable, Sendable {
    case t3
    /// Requires a dashboard browser session; API keys are rejected by `CanManageConnectAsync`.
    case connect
}

public struct GatewayLaunchRequest: Codable, Sendable, Equatable, Hashable {
    public var generation: Int64
    public var service: GatewayService

    public init(generation: Int64, service: GatewayService) {
        self.generation = generation
        self.service = service
    }
}

public struct GatewayLaunchResponse: Codable, Sendable, Equatable, Hashable {
    /// One-time launch URL. Its `?code=` value is a credential and must never be logged.
    public var url: String
    public var expiresAt: Date

    public init(url: String, expiresAt: Date) {
        self.url = url
        self.expiresAt = expiresAt
    }
}
