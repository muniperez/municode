// SPDX-License-Identifier: MPL-2.0

import UIKit

@MainActor
public enum GlassButtonFactory {
    public static func capsuleButton(
        title: String,
        image: UIImage? = nil,
        prominent: Bool = false,
        action: @escaping @MainActor @Sendable () -> Void
    ) -> UIButton {
        var configuration: UIButton.Configuration
        if UIAccessibility.isReduceTransparencyEnabled {
            configuration = prominent ? .filled() : .tinted()
        } else {
            configuration = prominent ? .prominentGlass() : .glass()
        }
        configuration.title = title
        configuration.image = image
        configuration.imagePadding = 6
        configuration.cornerStyle = .capsule
        if prominent {
            configuration.baseBackgroundColor = .systemBlue
            configuration.baseForegroundColor = .white
        }

        let button = UIButton(configuration: configuration)
        button.titleLabel?.font = .preferredFont(forTextStyle: .headline)
        button.titleLabel?.adjustsFontForContentSizeCategory = true
        button.titleLabel?.numberOfLines = 0
        button.addAction(UIAction { _ in action() }, for: .touchUpInside)
        return button
    }

    public static func closeBarButtonItem(
        action: @escaping @MainActor @Sendable () -> Void
    ) -> UIBarButtonItem {
        let button = circularButton(
            image: UIImage(systemName: "xmark"),
            accessibilityLabel: "Close",
            prominent: false,
            action: action)
        return UIBarButtonItem(customView: button)
    }

    public static func confirmBarButtonItem(
        action: @escaping @MainActor @Sendable () -> Void
    ) -> UIBarButtonItem {
        let button = circularButton(
            image: UIImage(systemName: "checkmark"),
            accessibilityLabel: "Confirm",
            prominent: true,
            action: action)
        return UIBarButtonItem(customView: button)
    }

    private static func circularButton(
        image: UIImage?,
        accessibilityLabel: String,
        prominent: Bool,
        action: @escaping @MainActor @Sendable () -> Void
    ) -> UIButton {
        var configuration: UIButton.Configuration
        if UIAccessibility.isReduceTransparencyEnabled {
            configuration = prominent ? .filled() : .tinted()
        } else {
            configuration = prominent ? .prominentGlass() : .glass()
        }
        configuration.image = image
        configuration.cornerStyle = .capsule
        configuration.contentInsets = NSDirectionalEdgeInsets(top: 10, leading: 10, bottom: 10, trailing: 10)
        if prominent {
            configuration.baseBackgroundColor = .systemBlue
            configuration.baseForegroundColor = .white
        }

        let button = UIButton(configuration: configuration)
        button.accessibilityLabel = accessibilityLabel
        button.addAction(UIAction { _ in action() }, for: .touchUpInside)
        NSLayoutConstraint.activate([
            button.widthAnchor.constraint(greaterThanOrEqualToConstant: 44),
            button.heightAnchor.constraint(greaterThanOrEqualToConstant: 44),
        ])
        return button
    }
}
