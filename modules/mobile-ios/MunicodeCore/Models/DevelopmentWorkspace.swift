// SPDX-License-Identifier: MPL-2.0

import Foundation

// Mirrors `Municode.Common.Contracts.DevelopmentWorkspaceContracts` and `DevelopmentWorkspaceResourceContracts`.
// Optional properties are either nullable on the wire or carry server defaults that older control planes omit.

/// A coding agent installed in a dev environment image, available through T3.
public struct DevelopmentWorkspaceAgent: Codable, Sendable, Equatable, Hashable {
    public var id: String
    public var name: String
    public var version: String

    public init(id: String, name: String, version: String) {
        self.id = id
        self.name = name
        self.version = version
    }
}

public struct DevelopmentWorkspaceTaskLease: Codable, Sendable, Equatable, Hashable {
    public var vmId: String
    public var taskId: String
    public var generation: Int64
    public var status: String
    public var expiresAt: Date

    public init(vmId: String, taskId: String, generation: Int64, status: String, expiresAt: Date) {
        self.vmId = vmId
        self.taskId = taskId
        self.generation = generation
        self.status = status
        self.expiresAt = expiresAt
    }
}

public struct DevelopmentWorkspace: Codable, Sendable, Equatable, Hashable, Identifiable {
    public var id: String
    public var organizationId: String
    public var name: String
    public var imageId: String
    public var profile: String
    public var planId: String
    public var providerAccountId: String
    public var region: String
    public var sku: String
    /// Retained volume size. Volume-backed workspaces use 10–10,000 GB; see #217 for local-disk workspaces.
    public var volumeSizeGb: Int
    public var desiredState: String
    public var phase: String
    public var generation: Int64
    public var providerServerId: String?
    public var providerVolumeId: String?
    public var errorCode: String?
    public var errorMessage: String?
    public var lastActivityAt: Date?
    public var shutdownDeadline: Date?
    public var lastReadyAt: Date?
    public var estimatedMonthlyCompute: Decimal
    public var estimatedMonthlyStorage: Decimal
    public var currency: String
    public var pricingUpdatedAt: Date?
    public var revision: Int64
    public var createdAt: Date
    public var updatedAt: Date
    public var vms: [DevelopmentWorkspaceVm]?
    public var primaryVmId: String?
    /// `pending`, `creating`, `retained`, `attaching`, `mounted`, `deleting`, `deleted`, or `unavailable`.
    public var volumeStatus: String?
    public var createdBy: String?
    public var idleTimeoutMinutes: Int?
    public var effectiveIdleTimeoutMinutes: Int?
    public var keepRunning: Bool?
    public var agents: [DevelopmentWorkspaceAgent]?
    public var storageLayout: Int?
    public var lastCheckpointAt: Date?
    public var checkpointStatus: String?
    public var lastBackupAt: Date?
    public var backupStatus: String?

    public init(
        id: String, organizationId: String, name: String, imageId: String, profile: String, planId: String,
        providerAccountId: String, region: String, sku: String, volumeSizeGb: Int, desiredState: String,
        phase: String, generation: Int64, providerServerId: String? = nil, providerVolumeId: String? = nil,
        errorCode: String? = nil, errorMessage: String? = nil, lastActivityAt: Date? = nil,
        shutdownDeadline: Date? = nil, lastReadyAt: Date? = nil, estimatedMonthlyCompute: Decimal,
        estimatedMonthlyStorage: Decimal, currency: String, pricingUpdatedAt: Date? = nil, revision: Int64,
        createdAt: Date, updatedAt: Date, vms: [DevelopmentWorkspaceVm]? = nil, primaryVmId: String? = nil,
        volumeStatus: String? = nil, createdBy: String? = nil, idleTimeoutMinutes: Int? = nil,
        effectiveIdleTimeoutMinutes: Int? = nil, keepRunning: Bool? = nil,
        agents: [DevelopmentWorkspaceAgent]? = nil, storageLayout: Int? = nil, lastCheckpointAt: Date? = nil,
        checkpointStatus: String? = nil, lastBackupAt: Date? = nil, backupStatus: String? = nil
    ) {
        self.id = id
        self.organizationId = organizationId
        self.name = name
        self.imageId = imageId
        self.profile = profile
        self.planId = planId
        self.providerAccountId = providerAccountId
        self.region = region
        self.sku = sku
        self.volumeSizeGb = volumeSizeGb
        self.desiredState = desiredState
        self.phase = phase
        self.generation = generation
        self.providerServerId = providerServerId
        self.providerVolumeId = providerVolumeId
        self.errorCode = errorCode
        self.errorMessage = errorMessage
        self.lastActivityAt = lastActivityAt
        self.shutdownDeadline = shutdownDeadline
        self.lastReadyAt = lastReadyAt
        self.estimatedMonthlyCompute = estimatedMonthlyCompute
        self.estimatedMonthlyStorage = estimatedMonthlyStorage
        self.currency = currency
        self.pricingUpdatedAt = pricingUpdatedAt
        self.revision = revision
        self.createdAt = createdAt
        self.updatedAt = updatedAt
        self.vms = vms
        self.primaryVmId = primaryVmId
        self.volumeStatus = volumeStatus
        self.createdBy = createdBy
        self.idleTimeoutMinutes = idleTimeoutMinutes
        self.effectiveIdleTimeoutMinutes = effectiveIdleTimeoutMinutes
        self.keepRunning = keepRunning
        self.agents = agents
        self.storageLayout = storageLayout
        self.lastCheckpointAt = lastCheckpointAt
        self.checkpointStatus = checkpointStatus
        self.lastBackupAt = lastBackupAt
        self.backupStatus = backupStatus
    }
}

public struct DevelopmentWorkspaceVm: Codable, Sendable, Equatable, Hashable, Identifiable {
    public var id: String
    /// `primary` or `ephemeral`.
    public var kind: String
    public var generation: Int64
    public var desiredState: String
    public var phase: String
    public var imageId: String
    public var profile: String
    public var planId: String
    public var providerAccountId: String
    public var region: String
    public var sku: String
    public var providerServerId: String?
    public var errorCode: String?
    public var errorMessage: String?
    public var lastActivityAt: Date?
    public var shutdownDeadline: Date?
    public var lastReadyAt: Date?
    public var repository: String?
    public var baseRef: String?
    public var baseCommit: String?
    public var workBranch: String?
    public var pushAuthorized: Bool
    public var ignoredDataAcknowledged: Bool
    /// `not_applicable`, `base_verification_pending`, `awaiting_save`, or `saved`.
    public var gitStatus: String
    public var finalHead: String?
    public var verifiedRemoteRef: String?
    public var verifiedRemoteCommit: String?
    public var nextImageId: String?
    public var nextProfile: String?
    public var nextPlanId: String?
    public var computeHourlyRate: Decimal
    public var estimatedMonthlyCompute: Decimal
    public var computeReserved: Bool
    public var revision: Int64
    public var taskLeases: [DevelopmentWorkspaceTaskLease]?
    public var startAfterStop: Bool?
    /// `preparing_vm`, `preparing_storage`, `setting_up`, `checking_readiness`, or `ready` while starting.
    public var startupStage: String?
    public var resources: DevelopmentWorkspaceVmResources?
    /// Status of the current start operation (`pending`, `running`, ...) used to detect reconciling starts.
    public var startupOperationStatus: String?

    public init(
        id: String, kind: String, generation: Int64, desiredState: String, phase: String, imageId: String,
        profile: String, planId: String, providerAccountId: String, region: String, sku: String,
        providerServerId: String? = nil, errorCode: String? = nil, errorMessage: String? = nil,
        lastActivityAt: Date? = nil, shutdownDeadline: Date? = nil, lastReadyAt: Date? = nil,
        repository: String? = nil, baseRef: String? = nil, baseCommit: String? = nil, workBranch: String? = nil,
        pushAuthorized: Bool = false, ignoredDataAcknowledged: Bool = false, gitStatus: String = "not_applicable",
        finalHead: String? = nil, verifiedRemoteRef: String? = nil, verifiedRemoteCommit: String? = nil,
        nextImageId: String? = nil, nextProfile: String? = nil, nextPlanId: String? = nil,
        computeHourlyRate: Decimal, estimatedMonthlyCompute: Decimal, computeReserved: Bool = false,
        revision: Int64, taskLeases: [DevelopmentWorkspaceTaskLease]? = nil, startAfterStop: Bool? = nil,
        startupStage: String? = nil, resources: DevelopmentWorkspaceVmResources? = nil,
        startupOperationStatus: String? = nil
    ) {
        self.id = id
        self.kind = kind
        self.generation = generation
        self.desiredState = desiredState
        self.phase = phase
        self.imageId = imageId
        self.profile = profile
        self.planId = planId
        self.providerAccountId = providerAccountId
        self.region = region
        self.sku = sku
        self.providerServerId = providerServerId
        self.errorCode = errorCode
        self.errorMessage = errorMessage
        self.lastActivityAt = lastActivityAt
        self.shutdownDeadline = shutdownDeadline
        self.lastReadyAt = lastReadyAt
        self.repository = repository
        self.baseRef = baseRef
        self.baseCommit = baseCommit
        self.workBranch = workBranch
        self.pushAuthorized = pushAuthorized
        self.ignoredDataAcknowledged = ignoredDataAcknowledged
        self.gitStatus = gitStatus
        self.finalHead = finalHead
        self.verifiedRemoteRef = verifiedRemoteRef
        self.verifiedRemoteCommit = verifiedRemoteCommit
        self.nextImageId = nextImageId
        self.nextProfile = nextProfile
        self.nextPlanId = nextPlanId
        self.computeHourlyRate = computeHourlyRate
        self.estimatedMonthlyCompute = estimatedMonthlyCompute
        self.computeReserved = computeReserved
        self.revision = revision
        self.taskLeases = taskLeases
        self.startAfterStop = startAfterStop
        self.startupStage = startupStage
        self.resources = resources
        self.startupOperationStatus = startupOperationStatus
    }
}

// MARK: - Resources

/// Latest resource sample. `state` is `current`, `stale`, `historical`, or `unsupported`.
public struct DevelopmentWorkspaceVmResources: Codable, Sendable, Equatable, Hashable {
    public var state: String
    public var observedAt: Date?
    public var receivedAt: Date?
    public var cpu: Cpu?
    public var memory: Memory?
    public var filesystems: [Filesystem]
    public var unavailable: [String: String]
    public var diskUsageSupported: Bool
    public var directoryDeletionSupported: Bool

    public struct Cpu: Codable, Sendable, Equatable, Hashable {
        public var logicalCount: Int
        public var utilizationPercent: Double?
        public var windowSeconds: Double?

        public init(logicalCount: Int, utilizationPercent: Double?, windowSeconds: Double?) {
            self.logicalCount = logicalCount
            self.utilizationPercent = utilizationPercent
            self.windowSeconds = windowSeconds
        }
    }

    public struct Memory: Codable, Sendable, Equatable, Hashable {
        public var totalBytes: Int64
        public var availableBytes: Int64

        public init(totalBytes: Int64, availableBytes: Int64) {
            self.totalBytes = totalBytes
            self.availableBytes = availableBytes
        }
    }

    public struct Filesystem: Codable, Sendable, Equatable, Hashable {
        public var paths: [String]
        public var totalBytes: Int64
        public var freeBytes: Int64
        public var availableBytes: Int64
        public var inodesTotal: Int64?
        public var inodesAvailable: Int64?
        public var nestedMountsExcluded: Int?
        public var roles: [String]?
        public var scratchBindMounts: Int?

        public init(
            paths: [String], totalBytes: Int64, freeBytes: Int64, availableBytes: Int64,
            inodesTotal: Int64? = nil, inodesAvailable: Int64? = nil, nestedMountsExcluded: Int? = nil,
            roles: [String]? = nil, scratchBindMounts: Int? = nil
        ) {
            self.paths = paths
            self.totalBytes = totalBytes
            self.freeBytes = freeBytes
            self.availableBytes = availableBytes
            self.inodesTotal = inodesTotal
            self.inodesAvailable = inodesAvailable
            self.nestedMountsExcluded = nestedMountsExcluded
            self.roles = roles
            self.scratchBindMounts = scratchBindMounts
        }
    }

    public init(
        state: String, observedAt: Date? = nil, receivedAt: Date? = nil, cpu: Cpu? = nil, memory: Memory? = nil,
        filesystems: [Filesystem] = [], unavailable: [String: String] = [:], diskUsageSupported: Bool = false,
        directoryDeletionSupported: Bool = false
    ) {
        self.state = state
        self.observedAt = observedAt
        self.receivedAt = receivedAt
        self.cpu = cpu
        self.memory = memory
        self.filesystems = filesystems
        self.unavailable = unavailable
        self.diskUsageSupported = diskUsageSupported
        self.directoryDeletionSupported = directoryDeletionSupported
    }
}

/// Last-hour history for the VM's current generation: ascending, one sample per UTC minute, at most 60.
public struct DevelopmentWorkspaceVmResourceHistory: Codable, Sendable, Equatable, Hashable {
    public var vmId: String
    public var generation: Int64
    public var windowStart: Date
    public var windowEnd: Date
    public var samples: [Sample]

    /// Null metrics were unknown when sampled.
    public struct Sample: Codable, Sendable, Equatable, Hashable {
        public var minute: Date
        public var observedAt: Date
        public var cpuUtilizationPercent: Double?
        public var memoryUsedBytes: Int64?
        public var memoryTotalBytes: Int64?
        public var workspaceDiskUsedBytes: Int64?
        public var workspaceDiskTotalBytes: Int64?

        public init(
            minute: Date, observedAt: Date, cpuUtilizationPercent: Double? = nil, memoryUsedBytes: Int64? = nil,
            memoryTotalBytes: Int64? = nil, workspaceDiskUsedBytes: Int64? = nil,
            workspaceDiskTotalBytes: Int64? = nil
        ) {
            self.minute = minute
            self.observedAt = observedAt
            self.cpuUtilizationPercent = cpuUtilizationPercent
            self.memoryUsedBytes = memoryUsedBytes
            self.memoryTotalBytes = memoryTotalBytes
            self.workspaceDiskUsedBytes = workspaceDiskUsedBytes
            self.workspaceDiskTotalBytes = workspaceDiskTotalBytes
        }
    }

    public init(vmId: String, generation: Int64, windowStart: Date, windowEnd: Date, samples: [Sample]) {
        self.vmId = vmId
        self.generation = generation
        self.windowStart = windowStart
        self.windowEnd = windowEnd
        self.samples = samples
    }
}
