// SPDX-License-Identifier: MPL-2.0

import UIKit
import MunicodeCore

public enum T3ConnectAvailability: Sendable, Equatable {
    case available
    case noPrimaryVM
    case primaryVMNotReady
    case consoleURLMissing

    public var isAvailable: Bool {
        self == .available
    }

    public var reason: String? {
        switch self {
        case .available: return nil
        case .noPrimaryVM: return "A primary VM is required to manage T3 Connect."
        case .primaryVMNotReady: return "Start the primary VM before managing T3 Connect."
        case .consoleURLMissing: return "Add the Console URL in Instances to manage T3 Connect."
        }
    }

    public static func evaluate(session: ActiveSession, workspace: DevelopmentWorkspace) -> Self {
        guard let primary = WorkspaceStatus.primaryVm(workspace) else { return .noPrimaryVM }
        guard WorkspaceStatus.canOpenT3(primary) else { return .primaryVMNotReady }
        guard session.instance.consoleBaseURL != nil else { return .consoleURLMissing }
        return .available
    }
}

@MainActor
public final class T3ConnectHandoffService: T3ConnectModuleProtocol {
    private let browser: any BrowserPresenterProtocol

    public init(browser: any BrowserPresenterProtocol) {
        self.browser = browser
    }

    public func makeCardView(
        session: ActiveSession,
        workspace: DevelopmentWorkspace,
        onRefreshNeeded: @escaping @MainActor @Sendable () -> Void
    ) -> any T3ConnectCardViewProtocol {
        T3ConnectCardView(
            browser: browser,
            session: session,
            workspace: workspace,
            onRefreshNeeded: onRefreshNeeded
        )
    }
}

@MainActor
public final class T3ConnectCardView: UIView, T3ConnectCardViewProtocol {
    private let browser: any BrowserPresenterProtocol
    private let titleLabel = UILabel()
    private let explanationLabel = UILabel()
    private let reasonLabel = UILabel()
    private let manageButton = UIButton(type: .system)
    private let stack = UIStackView()
    private var session: ActiveSession?
    private var workspace: DevelopmentWorkspace?
    private var onRefreshNeeded: (@MainActor @Sendable () -> Void)?

    public init(
        browser: any BrowserPresenterProtocol,
        session: ActiveSession,
        workspace: DevelopmentWorkspace,
        onRefreshNeeded: @escaping @MainActor @Sendable () -> Void
    ) {
        self.browser = browser
        self.session = session
        self.workspace = workspace
        self.onRefreshNeeded = onRefreshNeeded
        super.init(frame: .zero)
        buildView()
        update(session: session, workspace: workspace)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    public func update(session: ActiveSession, workspace: DevelopmentWorkspace) {
        self.session = session
        self.workspace = workspace
        let availability = T3ConnectAvailability.evaluate(session: session, workspace: workspace)
        manageButton.isEnabled = availability.isAvailable
        reasonLabel.text = availability.reason
        reasonLabel.isHidden = availability.reason == nil
        reasonLabel.accessibilityLabel = availability.reason
        manageButton.accessibilityHint = availability.reason
    }

    private func buildView() {
        translatesAutoresizingMaskIntoConstraints = false
        isAccessibilityElement = false
        layer.cornerRadius = 16
        layer.masksToBounds = true
        backgroundColor = .secondarySystemBackground

        titleLabel.font = .preferredFont(forTextStyle: .headline)
        titleLabel.adjustsFontForContentSizeCategory = true
        titleLabel.text = "T3 Connect (Optional)"

        explanationLabel.font = .preferredFont(forTextStyle: .body)
        explanationLabel.adjustsFontForContentSizeCategory = true
        explanationLabel.numberOfLines = 0
        explanationLabel.text = "Link your account to use T3 Connect with this workspace."

        reasonLabel.font = .preferredFont(forTextStyle: .footnote)
        reasonLabel.adjustsFontForContentSizeCategory = true
        reasonLabel.numberOfLines = 0
        reasonLabel.textColor = .secondaryLabel

        manageButton.titleLabel?.font = .preferredFont(forTextStyle: .body)
        manageButton.titleLabel?.adjustsFontForContentSizeCategory = true
        manageButton.setTitle("Manage T3 Connect", for: .normal)
        manageButton.addTarget(self, action: #selector(manageT3Connect), for: .touchUpInside)

        stack.axis = .vertical
        stack.spacing = 10
        stack.translatesAutoresizingMaskIntoConstraints = false
        [titleLabel, explanationLabel, reasonLabel, manageButton].forEach(stack.addArrangedSubview)
        addSubview(stack)
        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 16),
            stack.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -16),
            stack.topAnchor.constraint(equalTo: topAnchor, constant: 16),
            stack.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -16),
        ])
    }

    @objc private func manageT3Connect() {
        guard let session, let workspace, let consoleBaseURL = session.instance.consoleBaseURL,
              T3ConnectAvailability.evaluate(session: session, workspace: workspace).isAvailable else { return }

        let url = consoleBaseURL.appendingPathComponent("workspaces").appendingPathComponent(workspace.id)
        browser.present(url: url) { [weak self] in
            self?.onRefreshNeeded?()
        }
    }
}
