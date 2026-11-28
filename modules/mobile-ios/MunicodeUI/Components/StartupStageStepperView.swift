// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import UIKit

@MainActor
public final class StartupStageStepperView: UIView {
    private let statusLabel = UILabel()
    private let stagesStack = UIStackView()

    public override init(frame: CGRect) {
        super.init(frame: frame)
        setUp()
    }

    public convenience init(startup: VmStartup) {
        self.init(frame: .zero)
        configure(with: startup)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }

    public func configure(with startup: VmStartup) {
        stagesStack.arrangedSubviews.forEach {
            stagesStack.removeArrangedSubview($0)
            $0.removeFromSuperview()
        }

        if startup.failed {
            statusLabel.text = "VM startup failed"
            statusLabel.textColor = .systemRed
        } else if startup.ready {
            statusLabel.text = "Ready"
            statusLabel.textColor = .systemGreen
        } else if let current = startup.current, startup.stages.indices.contains(current) {
            statusLabel.text = "\(startup.stages[current].label)…"
            statusLabel.textColor = .label
        } else {
            statusLabel.text = "Starting VM…"
            statusLabel.textColor = .label
        }

        for (index, stage) in startup.stages.enumerated() {
            stagesStack.addArrangedSubview(makeStageView(stage: stage, index: index, startup: startup))
        }

        let stageDescription = startup.stages.enumerated().map { index, stage in
            let prefix: String
            if let current = startup.current {
                if index < current {
                    prefix = "Completed"
                } else if index == current {
                    prefix = startup.failed ? "Last reported" : "Current"
                } else {
                    prefix = "Upcoming"
                }
            } else {
                prefix = startup.ready ? "Completed" : "Upcoming"
            }
            return "\(prefix): \(stage.label)"
        }.joined(separator: ", ")
        accessibilityLabel = "\(statusLabel.text ?? ""). \(stageDescription)"
    }

    private func setUp() {
        isAccessibilityElement = true

        statusLabel.font = .preferredFont(forTextStyle: .headline)
        statusLabel.adjustsFontForContentSizeCategory = true
        statusLabel.numberOfLines = 0

        stagesStack.axis = .vertical
        stagesStack.alignment = .fill
        stagesStack.spacing = 8

        let stack = UIStackView(arrangedSubviews: [statusLabel, stagesStack])
        stack.axis = .vertical
        stack.alignment = .fill
        stack.spacing = 10
        stack.translatesAutoresizingMaskIntoConstraints = false
        addSubview(stack)
        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: trailingAnchor),
            stack.topAnchor.constraint(equalTo: topAnchor),
            stack.bottomAnchor.constraint(equalTo: bottomAnchor),
        ])
    }

    private func makeStageView(stage: StartupStage, index: Int, startup: VmStartup) -> UIView {
        let imageView = UIImageView()
        let label = UILabel()
        label.text = stage.label
        label.font = .preferredFont(forTextStyle: .subheadline)
        label.adjustsFontForContentSizeCategory = true
        label.numberOfLines = 0

        if let current = startup.current, index < current {
            imageView.image = UIImage(systemName: "checkmark.circle.fill")
            imageView.tintColor = .systemGreen
            label.textColor = .secondaryLabel
        } else if startup.current == index {
            imageView.image = UIImage(systemName: startup.failed ? "xmark.circle.fill" : "circle.fill")
            imageView.tintColor = startup.failed ? .systemRed : .systemBlue
            label.textColor = .label
        } else if startup.ready {
            imageView.image = UIImage(systemName: "checkmark.circle.fill")
            imageView.tintColor = .systemGreen
            label.textColor = .secondaryLabel
        } else {
            imageView.image = UIImage(systemName: "circle")
            imageView.tintColor = .tertiaryLabel
            label.textColor = .secondaryLabel
        }

        imageView.setContentCompressionResistancePriority(.required, for: .horizontal)
        let row = UIStackView(arrangedSubviews: [imageView, label])
        row.axis = .horizontal
        row.alignment = .center
        row.spacing = 8
        return row
    }
}
