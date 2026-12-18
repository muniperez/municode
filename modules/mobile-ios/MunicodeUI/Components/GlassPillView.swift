// SPDX-License-Identifier: MPL-2.0

import UIKit

@MainActor
public final class GlassPillView: UIControl {
    private let effectView = UIVisualEffectView(effect: UIGlassEffect(style: .regular))
    private let titleLabel = UILabel()
    private let chevronView = UIImageView(image: UIImage(systemName: "chevron.down"))

    public init(title: String) {
        super.init(frame: .zero)
        setUp()
        configure(title: title)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }

    public func configure(title: String) {
        titleLabel.text = title
        accessibilityLabel = "\(title), switch instance"
    }

    private func setUp() {
        isAccessibilityElement = true
        accessibilityTraits = .button

        effectView.isUserInteractionEnabled = false
        effectView.layer.cornerCurve = .continuous
        effectView.clipsToBounds = true
        effectView.translatesAutoresizingMaskIntoConstraints = false
        addSubview(effectView)

        titleLabel.font = .preferredFont(forTextStyle: .headline)
        titleLabel.adjustsFontForContentSizeCategory = true
        titleLabel.numberOfLines = 0
        titleLabel.textColor = .label
        titleLabel.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)

        chevronView.tintColor = .secondaryLabel
        chevronView.setContentCompressionResistancePriority(.required, for: .horizontal)

        let stack = UIStackView(arrangedSubviews: [titleLabel, chevronView])
        stack.axis = .horizontal
        stack.alignment = .center
        stack.spacing = 6
        stack.isUserInteractionEnabled = false
        stack.translatesAutoresizingMaskIntoConstraints = false
        effectView.contentView.addSubview(stack)

        NSLayoutConstraint.activate([
            effectView.leadingAnchor.constraint(equalTo: leadingAnchor),
            effectView.trailingAnchor.constraint(equalTo: trailingAnchor),
            effectView.topAnchor.constraint(equalTo: topAnchor),
            effectView.bottomAnchor.constraint(equalTo: bottomAnchor),
            stack.leadingAnchor.constraint(equalTo: effectView.contentView.leadingAnchor, constant: 14),
            stack.trailingAnchor.constraint(equalTo: effectView.contentView.trailingAnchor, constant: -14),
            stack.topAnchor.constraint(equalTo: effectView.contentView.topAnchor, constant: 9),
            stack.bottomAnchor.constraint(equalTo: effectView.contentView.bottomAnchor, constant: -9),
            heightAnchor.constraint(greaterThanOrEqualToConstant: 44),
        ])
    }

    public override func layoutSubviews() {
        super.layoutSubviews()
        effectView.layer.cornerRadius = bounds.height / 2
    }
}
