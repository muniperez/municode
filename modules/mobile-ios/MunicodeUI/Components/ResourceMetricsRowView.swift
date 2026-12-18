// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import UIKit

@MainActor
public final class ResourceMetricsRowView: UIView {
    private let stateLabel = UILabel()
    private let messageLabel = UILabel()
    private let metricsStack = UIStackView()

    public override init(frame: CGRect) {
        super.init(frame: frame)
        setUp()
    }

    public convenience init(resources: DevelopmentWorkspaceVmResources?) {
        self.init(frame: .zero)
        configure(with: resources)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }

    public func configure(with resources: DevelopmentWorkspaceVmResources?) {
        metricsStack.arrangedSubviews.forEach {
            metricsStack.removeArrangedSubview($0)
            $0.removeFromSuperview()
        }

        guard let resources else {
            stateLabel.text = "Resource usage"
            messageLabel.text = "Waiting for the first sample from this workspace."
            accessibilityLabel = "\(stateLabel.text ?? ""). \(messageLabel.text ?? "")"
            return
        }

        switch resources.state {
        case "current":
            stateLabel.text = "Current"
            messageLabel.text = "Latest reading"
        case "stale":
            stateLabel.text = "Stale"
            messageLabel.text = "No fresh sample for over 2 minutes."
        case "historical":
            stateLabel.text = "Last known"
            messageLabel.text = "The workspace is not running. Values are from the last sample."
        case "unsupported":
            stateLabel.text = "Not supported"
            messageLabel.text = "This workspace image does not report CPU, memory or disk usage."
            accessibilityLabel = "\(stateLabel.text ?? ""). \(messageLabel.text ?? "")"
            return
        default:
            stateLabel.text = "Unavailable"
            messageLabel.text = "Resource usage is unavailable."
        }

        let cpuValue: String
        if let cpu = resources.cpu {
            if let utilization = cpu.utilizationPercent {
                cpuValue = "\(String(format: "%.0f", utilization))%"
            } else {
                cpuValue = "\(cpu.logicalCount) cores · utilization not yet measured"
            }
        } else {
            cpuValue = "Unavailable"
        }
        metricsStack.addArrangedSubview(makeMetric(title: "CPU", value: cpuValue))

        let memoryValue = resources.memory.map {
            "\(ByteSizeFormatter.string(from: $0.availableBytes)) available of \(ByteSizeFormatter.string(from: $0.totalBytes))"
        } ?? "Unavailable"
        metricsStack.addArrangedSubview(makeMetric(title: "Memory", value: memoryValue))

        let workspaceDisk = resources.filesystems.first {
            $0.paths.contains("/workspace") || $0.roles?.contains("workspace") == true
        }
        let diskValue = workspaceDisk.map {
            "\(ByteSizeFormatter.string(from: $0.availableBytes)) available of \(ByteSizeFormatter.string(from: $0.totalBytes))"
        } ?? "Unavailable"
        metricsStack.addArrangedSubview(makeMetric(title: "Disk", value: diskValue))

        accessibilityLabel = [
            stateLabel.text, messageLabel.text, "CPU: \(cpuValue)", "Memory: \(memoryValue)", "Disk: \(diskValue)",
        ].compactMap { $0 }.joined(separator: ". ")
    }

    private func setUp() {
        isAccessibilityElement = true
        backgroundColor = MunicodeTheme.cardBackground
        layer.cornerRadius = 14
        layer.cornerCurve = .continuous

        stateLabel.font = .preferredFont(forTextStyle: .headline)
        stateLabel.adjustsFontForContentSizeCategory = true
        stateLabel.numberOfLines = 0

        messageLabel.font = .preferredFont(forTextStyle: .caption1)
        messageLabel.adjustsFontForContentSizeCategory = true
        messageLabel.numberOfLines = 0
        messageLabel.textColor = .secondaryLabel

        metricsStack.axis = .horizontal
        metricsStack.alignment = .top
        metricsStack.distribution = .fillEqually
        metricsStack.spacing = 12

        let stack = UIStackView(arrangedSubviews: [stateLabel, messageLabel, metricsStack])
        stack.axis = .vertical
        stack.alignment = .fill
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

    private func makeMetric(title: String, value: String) -> UIView {
        let titleLabel = UILabel()
        titleLabel.text = title
        titleLabel.font = .preferredFont(forTextStyle: .caption1)
        titleLabel.adjustsFontForContentSizeCategory = true
        titleLabel.numberOfLines = 0
        titleLabel.textColor = .secondaryLabel

        let valueLabel = UILabel()
        valueLabel.text = value
        valueLabel.font = .preferredFont(forTextStyle: .subheadline)
        valueLabel.adjustsFontForContentSizeCategory = true
        valueLabel.numberOfLines = 0

        let stack = UIStackView(arrangedSubviews: [titleLabel, valueLabel])
        stack.axis = .vertical
        stack.alignment = .leading
        stack.spacing = 2
        return stack
    }
}
