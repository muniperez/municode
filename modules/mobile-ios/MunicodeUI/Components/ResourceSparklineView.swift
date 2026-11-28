// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import UIKit

public enum ResourceSparklineMetric: String, Sendable, CaseIterable {
    case cpu
    case memory
    case disk
}

@MainActor
public final class ResourceSparklineView: UIView {
    private var history: DevelopmentWorkspaceVmResourceHistory?
    private var metric: ResourceSparklineMetric = .cpu
    private let shapeLayer = CAShapeLayer()

    public override init(frame: CGRect) {
        super.init(frame: frame)
        setUp()
    }

    public convenience init(history: DevelopmentWorkspaceVmResourceHistory, metric: ResourceSparklineMetric) {
        self.init(frame: .zero)
        configure(with: history, metric: metric)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }

    public func configure(with history: DevelopmentWorkspaceVmResourceHistory, metric: ResourceSparklineMetric) {
        self.history = history
        self.metric = metric
        updateAccessibility()
        setNeedsLayout()
    }

    public override func layoutSubviews() {
        super.layoutSubviews()
        shapeLayer.frame = bounds
        updatePath()
    }

    public override func tintColorDidChange() {
        super.tintColorDidChange()
        shapeLayer.strokeColor = tintColor.cgColor
    }

    private func setUp() {
        isAccessibilityElement = true
        accessibilityTraits = .image
        tintColor = .systemBlue
        shapeLayer.fillColor = UIColor.clear.cgColor
        shapeLayer.strokeColor = tintColor.cgColor
        shapeLayer.lineWidth = 2
        shapeLayer.lineCap = .round
        shapeLayer.lineJoin = .round
        layer.addSublayer(shapeLayer)
    }

    private func updatePath() {
        guard let history, !history.samples.isEmpty, bounds.width > 0, bounds.height > 0 else {
            shapeLayer.path = nil
            return
        }

        let values = history.samples.map { value($0) }
        let maximum: Double
        switch metric {
        case .cpu:
            maximum = 100
        case .memory:
            maximum = history.samples.compactMap { $0.memoryTotalBytes.map(Double.init) }.max() ?? 0
        case .disk:
            maximum = history.samples.compactMap { $0.workspaceDiskTotalBytes.map(Double.init) }.max() ?? 0
        }
        guard maximum > 0 else {
            shapeLayer.path = nil
            return
        }

        let path = CGMutablePath()
        let denominator = max(history.samples.count - 1, 1)
        var drawing = false
        for (index, value) in values.enumerated() {
            guard let value else {
                drawing = false
                continue
            }
            let x = bounds.minX + bounds.width * CGFloat(index) / CGFloat(denominator)
            let fraction = min(max(value / maximum, 0), 1)
            let y = bounds.maxY - bounds.height * CGFloat(fraction)
            let point = CGPoint(x: x, y: y)
            if drawing {
                path.addLine(to: point)
            } else {
                path.move(to: point)
                drawing = true
            }
        }
        shapeLayer.path = path
    }

    private func value(_ sample: DevelopmentWorkspaceVmResourceHistory.Sample) -> Double? {
        switch metric {
        case .cpu:
            sample.cpuUtilizationPercent
        case .memory:
            sample.memoryUsedBytes.map(Double.init)
        case .disk:
            sample.workspaceDiskUsedBytes.map(Double.init)
        }
    }

    private func updateAccessibility() {
        guard let history else {
            accessibilityLabel = "Resource history unavailable"
            return
        }
        let values = history.samples.compactMap { value($0) }
        let name: String
        let latest: String
        switch metric {
        case .cpu:
            name = "CPU"
            latest = values.last.map { "\(String(format: "%.0f", $0)) percent" } ?? "unavailable"
        case .memory:
            name = "Memory"
            latest = values.last.map { ByteSizeFormatter.string(from: Int64($0)) } ?? "unavailable"
        case .disk:
            name = "Workspace disk"
            latest = values.last.map { ByteSizeFormatter.string(from: Int64($0)) } ?? "unavailable"
        }
        accessibilityLabel = "\(name) over the last hour. \(values.count) of \(history.samples.count) readings available. Latest \(latest)."
    }
}
