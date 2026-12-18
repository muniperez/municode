// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import UIKit

@MainActor
public enum MunicodeTheme {
    public struct PhaseStyle {
        public let color: UIColor
        public let symbolName: String

        public init(color: UIColor, symbolName: String) {
            self.color = color
            self.symbolName = symbolName
        }
    }

    public static let cardBackground = UIColor.secondarySystemGroupedBackground
    public static let groupedBackground = UIColor.systemGroupedBackground
    public static let separator = UIColor.separator

    public static func phaseStyle(for category: PhaseCategory) -> PhaseStyle {
        switch category {
        case .ready:
            PhaseStyle(color: .systemGreen, symbolName: "checkmark.circle.fill")
        case .stopped:
            PhaseStyle(color: .secondaryLabel, symbolName: "pause.circle.fill")
        case .starting:
            PhaseStyle(color: .systemBlue, symbolName: "arrow.triangle.2.circlepath")
        case .stopping:
            PhaseStyle(color: .systemPurple, symbolName: "stop.circle.fill")
        case .attention:
            PhaseStyle(color: .systemOrange, symbolName: "exclamationmark.triangle.fill")
        case .unavailable:
            PhaseStyle(color: .systemGray, symbolName: "questionmark.circle.fill")
        }
    }
}
