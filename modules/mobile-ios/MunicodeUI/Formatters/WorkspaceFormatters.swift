// SPDX-License-Identifier: MPL-2.0

import Foundation
import MunicodeCore

public enum WorkspacePhaseFormatter {
    public static func phase(_ phase: String?) -> PhaseState {
        WorkspaceStatus.phase(phase)
    }

    public static func primaryState(_ workspace: DevelopmentWorkspace) -> PhaseState {
        WorkspaceStatus.primaryState(workspace)
    }

    public static func ephemeralSummary(_ workspace: DevelopmentWorkspace) -> EphemeralSummary {
        WorkspaceStatus.ephemeralSummary(workspace)
    }

    public static func phaseLabel(_ vm: DevelopmentWorkspaceVm) -> String {
        let startup = VmStartup(vm: vm)
        if vm.phase == "awaiting_git_save" { return "Git save blocked" }
        if startup.failed { return "VM startup failed" }
        if startup.reconciling { return "Still starting…" }
        if startup.starting { return "Starting VM…" }
        if vm.errorCode != nil { return "Needs attention" }
        if startup.ready { return "Running" }
        if vm.phase == "stopped" { return "Stopped" }
        return vm.phase.replacingOccurrences(of: "_", with: " ")
    }
}

public enum GitStatusFormatter {
    public static func string(for status: String) -> String {
        let words = status.replacingOccurrences(of: "_", with: " ")
        guard let first = words.first else { return words }
        return first.uppercased() + String(words.dropFirst())
    }
}

public enum ByteSizeFormatter {
    private static let units = ["B", "KiB", "MiB", "GiB", "TiB"]

    public static func string(from bytes: Int64?) -> String {
        guard let bytes else { return "Unknown" }
        var value = Double(bytes)
        var unit = 0
        while value >= 1_024, unit < units.count - 1 {
            value /= 1_024
            unit += 1
        }
        let number = unit == 0 ? String(format: "%.0f", value)
            : String(format: value >= 100 ? "%.0f" : "%.1f", value)
        return "\(number) \(units[unit])"
    }
}

public struct CurrencyFormatter {
    public static let hoursPerMonth = Decimal(720)

    public var locale: Locale

    public init(locale: Locale = .current) {
        self.locale = locale
    }

    public func string(from amount: Decimal?, currencyCode: String?) -> String? {
        guard let amount else { return nil }
        let number = NSDecimalNumber(decimal: amount)
        let formatter = NumberFormatter()
        formatter.locale = locale
        formatter.numberStyle = .currency
        formatter.currencyCode = currencyCode ?? "USD"
        formatter.minimumFractionDigits = 2
        formatter.maximumFractionDigits = number.compare(NSDecimalNumber.zero) == .orderedDescending
            && number.compare(NSDecimalNumber(value: 1)) == .orderedAscending ? 4 : 2
        if let formatted = formatter.string(from: number) {
            return formatted
        }
        let code = currencyCode.map { " \($0)" } ?? ""
        return "\(String(format: "%.2f", number.doubleValue))\(code)"
    }

    public func hourlyRate(_ rate: Decimal?, currencyCode: String?) -> String? {
        string(from: rate, currencyCode: currencyCode).map { "\($0)/hour while running" }
    }

    public func monthlyRate(_ rate: Decimal?, currencyCode: String?) -> String? {
        string(from: rate, currencyCode: currencyCode).map { "\($0)/month" }
    }
}

public struct RelativeTimeFormatter {
    public var now: Date

    public init(now: Date) {
        self.now = now
    }

    public func string(from value: Date) -> String {
        let minutes = Int(max(0, now.timeIntervalSince(value)) / 60)
        if minutes < 1 { return "just now" }
        if minutes < 60 { return "\(minutes)m ago" }
        let hours = minutes / 60
        return hours < 24 ? "\(hours)h ago" : "\(hours / 24)d ago"
    }
}
