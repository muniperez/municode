// SPDX-License-Identifier: MPL-2.0

import Foundation

/// Shared JSON coding for the Municode control plane.
///
/// The API serializes with `JsonNamingPolicy.CamelCase`, so Swift property names map directly. Dates are
/// ISO-8601 `DateTimeOffset` values that may or may not carry fractional seconds.
public enum MunicodeJSON {
    public static func makeDecoder() -> JSONDecoder {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .custom { decoder in
            let container = try decoder.singleValueContainer()
            let value = try container.decode(String.self)
            guard let date = parseDate(value) else {
                throw DecodingError.dataCorruptedError(
                    in: container, debugDescription: "Expected an ISO-8601 date but found \(value).")
            }
            return date
        }
        return decoder
    }

    public static func makeEncoder() -> JSONEncoder {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .custom { date, encoder in
            var container = encoder.singleValueContainer()
            try container.encode(formatDate(date))
        }
        encoder.outputFormatting = [.sortedKeys]
        return encoder
    }

    /// Parses `DateTimeOffset` values such as `2026-11-28T20:13:23Z`, `2026-11-28T20:13:23.293+00:00`, and
    /// .NET's seven-digit `2026-11-28T20:13:23.2934567+00:00` by normalizing fractions to milliseconds.
    public static func parseDate(_ value: String) -> Date? {
        let normalized = normalizeFraction(value)
        return fractionalFormatter.date(from: normalized) ?? wholeSecondFormatter.date(from: normalized)
    }

    private static func normalizeFraction(_ value: String) -> String {
        guard let dot = value.firstIndex(of: "."), value[..<dot].contains("T") else { return value }
        let afterDot = value.index(after: dot)
        let digitsEnd = value[afterDot...].firstIndex(where: { !$0.isASCII || !$0.isNumber }) ?? value.endIndex
        let digits = value[afterDot..<digitsEnd]
        guard !digits.isEmpty else { return value }
        let millis = String((digits + "000").prefix(3))
        return String(value[..<dot]) + "." + millis + String(value[digitsEnd...])
    }

    /// Formats with millisecond precision. Milliseconds are rounded explicitly because the formatter truncates
    /// binary floating-point values such as `.123` to `.122`.
    public static func formatDate(_ date: Date) -> String {
        let totalMillis = (date.timeIntervalSince1970 * 1000).rounded()
        let seconds = (totalMillis / 1000).rounded(.down)
        let millis = Int(totalMillis - seconds * 1000)
        let whole = wholeSecondFormatter.string(from: Date(timeIntervalSince1970: seconds))
        guard whole.hasSuffix("Z") else { return whole }
        return String(whole.dropLast()) + "." + String(format: "%03d", millis) + "Z"
    }

    // ISO8601DateFormatter is documented as thread-safe; it is never mutated after initialization.
    nonisolated(unsafe) private static let fractionalFormatter: ISO8601DateFormatter = {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return formatter
    }()

    nonisolated(unsafe) private static let wholeSecondFormatter: ISO8601DateFormatter = {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime]
        return formatter
    }()
}
