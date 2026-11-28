// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import UIKit

@MainActor
public final class PhaseBadgeView: UIView {
    private let imageView = UIImageView()
    private let label = UILabel()

    public override init(frame: CGRect) {
        super.init(frame: frame)
        setUp()
    }

    public convenience init(state: PhaseState) {
        self.init(frame: .zero)
        configure(with: state)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }

    public func configure(with state: PhaseState) {
        let style = MunicodeTheme.phaseStyle(for: state.value)
        imageView.image = UIImage(systemName: style.symbolName)
        imageView.tintColor = style.color
        label.text = state.label
        label.textColor = style.color
        backgroundColor = style.color.withAlphaComponent(0.12)
        accessibilityLabel = state.label
    }

    private func setUp() {
        isAccessibilityElement = true
        layer.cornerCurve = .continuous

        label.font = .preferredFont(forTextStyle: .caption1)
        label.adjustsFontForContentSizeCategory = true
        label.numberOfLines = 0

        imageView.setContentCompressionResistancePriority(.required, for: .horizontal)
        let stack = UIStackView(arrangedSubviews: [imageView, label])
        stack.axis = .horizontal
        stack.alignment = .center
        stack.spacing = 5
        stack.translatesAutoresizingMaskIntoConstraints = false
        addSubview(stack)

        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 9),
            stack.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -9),
            stack.topAnchor.constraint(equalTo: topAnchor, constant: 5),
            stack.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -5),
        ])
    }

    public override func layoutSubviews() {
        super.layoutSubviews()
        layer.cornerRadius = min(bounds.height / 2, 14)
    }
}
