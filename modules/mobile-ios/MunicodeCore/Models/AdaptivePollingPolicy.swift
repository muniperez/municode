// SPDX-License-Identifier: MPL-2.0

import Foundation

/// Foreground polling cadence from `WorkspacesModule.tsx`: every 3 s for the first 45 s after a VM starts
/// transitioning, then every 10 s, and pause after 180 s until the user refreshes manually.
public struct AdaptivePollingPolicy: Sendable, Equatable {
    public var fastInterval: TimeInterval
    public var slowInterval: TimeInterval
    public var slowAfter: TimeInterval
    public var autoRefreshLimit: TimeInterval

    public static let standard = AdaptivePollingPolicy(
        fastInterval: 3, slowInterval: 10, slowAfter: 45, autoRefreshLimit: 180)

    public init(fastInterval: TimeInterval, slowInterval: TimeInterval, slowAfter: TimeInterval,
                autoRefreshLimit: TimeInterval) {
        self.fastInterval = fastInterval
        self.slowInterval = slowInterval
        self.slowAfter = slowAfter
        self.autoRefreshLimit = autoRefreshLimit
    }

    /// Delay before the next refresh, or nil when automatic refresh should pause.
    public func nextDelay(elapsed: TimeInterval) -> TimeInterval? {
        guard elapsed < autoRefreshLimit else { return nil }
        let interval = elapsed >= slowAfter ? slowInterval : fastInterval
        return min(interval, autoRefreshLimit - elapsed)
    }
}
