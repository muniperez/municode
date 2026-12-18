// SPDX-License-Identifier: MPL-2.0

import UIKit

public enum InlineBannerStyle: String, Sendable, CaseIterable {
    case error
    case warning
    case info
    case success
}

@MainActor
public final class InlineBannerView: UIView {
    private let imageView = UIImageView()
    private let messageLabel = UILabel()
    private let actionButton = UIButton(type: .system)
    private var action: (@MainActor @Sendable () -> Void)?

    public override init(frame: CGRect) {
        super.init(frame: frame)
        setUp()
    }

    public convenience init(
        style: InlineBannerStyle,
        message: String,
        actionTitle: String? = nil,
        action: (@MainActor @Sendable () -> Void)? = nil
    ) {
        self.init(frame: .zero)
        configure(style: style, message: message, actionTitle: actionTitle, action: action)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }

    public func configure(
        style: InlineBannerStyle,
        message: String,
        actionTitle: String? = nil,
        action: (@MainActor @Sendable () -> Void)? = nil
    ) {
        let appearance = Self.appearance(for: style)
        imageView.image = UIImage(systemName: appearance.symbolName)
        imageView.tintColor = appearance.color
        messageLabel.text = message
        messageLabel.accessibilityLabel = "\(style.rawValue.capitalized): \(message)"
        backgroundColor = appearance.color.withAlphaComponent(0.12)
        self.action = action
        actionButton.setTitle(actionTitle, for: .normal)
        actionButton.tintColor = appearance.color
        actionButton.isHidden = actionTitle == nil || action == nil
        accessibilityLabel = message
        accessibilityValue = actionButton.isHidden ? nil : actionTitle
    }

    private func setUp() {
        isAccessibilityElement = false
        layer.cornerRadius = 14
        layer.cornerCurve = .continuous

        imageView.isAccessibilityElement = false
        imageView.setContentCompressionResistancePriority(.required, for: .horizontal)

        messageLabel.font = .preferredFont(forTextStyle: .body)
        messageLabel.adjustsFontForContentSizeCategory = true
        messageLabel.numberOfLines = 0
        messageLabel.isAccessibilityElement = true

        actionButton.titleLabel?.font = .preferredFont(forTextStyle: .headline)
        actionButton.titleLabel?.adjustsFontForContentSizeCategory = true
        actionButton.titleLabel?.numberOfLines = 0
        actionButton.addAction(UIAction { [weak self] _ in self?.action?() }, for: .touchUpInside)

        let content = UIStackView(arrangedSubviews: [imageView, messageLabel])
        content.axis = .horizontal
        content.alignment = .top
        content.spacing = 10

        let stack = UIStackView(arrangedSubviews: [content, actionButton])
        stack.axis = .vertical
        stack.alignment = .leading
        stack.spacing = 8
        stack.translatesAutoresizingMaskIntoConstraints = false
        addSubview(stack)

        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 14),
            stack.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -14),
            stack.topAnchor.constraint(equalTo: topAnchor, constant: 12),
            stack.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -12),
        ])
    }

    private static func appearance(for style: InlineBannerStyle) -> (color: UIColor, symbolName: String) {
        switch style {
        case .error: (.systemRed, "xmark.octagon.fill")
        case .warning: (.systemOrange, "exclamationmark.triangle.fill")
        case .info: (.systemBlue, "info.circle.fill")
        case .success: (.systemGreen, "checkmark.circle.fill")
        }
    }
}
