// SPDX-License-Identifier: MPL-2.0

#if canImport(UIKit)
import MunicodeCore
import UIKit

@MainActor
public final class WorkspaceDetailViewController: UITableViewController {
    private enum Section: Int, CaseIterable {
        case status
        case primary
        case connect
        case temporary
    }

    private let viewModel: WorkspaceDetailViewModel
    private weak var routing: (any WorkspaceDetailRouting)?
    private let t3ConnectModule: (any T3ConnectModuleProtocol)?
    private var t3ConnectCard: (any T3ConnectCardViewProtocol)?
    private var expandedHistoryVmIds: Set<String> = []
    private var countdownTimer: Timer?

    public init(
        viewModel: WorkspaceDetailViewModel, routing: any WorkspaceDetailRouting,
        t3ConnectModule: (any T3ConnectModuleProtocol)? = nil
    ) {
        self.viewModel = viewModel
        self.routing = routing
        self.t3ConnectModule = t3ConnectModule
        super.init(style: .insetGrouped)
        viewModel.routing = routing
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        nil
    }

    public override func viewDidLoad() {
        super.viewDidLoad()
        title = viewModel.workspace.name
        navigationItem.largeTitleDisplayMode = .never
        tableView.estimatedRowHeight = 180
        tableView.rowHeight = UITableView.automaticDimension
        tableView.register(UITableViewCell.self, forCellReuseIdentifier: "WorkspaceDetailCell")
        tableView.register(
            WorkspaceDetailPrimaryVmCell.self, forCellReuseIdentifier: WorkspaceDetailPrimaryVmCell.reuseIdentifier)
        tableView.register(
            WorkspaceDetailTemporaryVmCell.self,
            forCellReuseIdentifier: WorkspaceDetailTemporaryVmCell.reuseIdentifier)
        tableView.register(
            WorkspaceDetailEmbeddedViewCell.self,
            forCellReuseIdentifier: WorkspaceDetailEmbeddedViewCell.reuseIdentifier)
        viewModel.onChange = { [weak self] in self?.render() }
        render()
    }

    public override func viewWillAppear(_ animated: Bool) {
        super.viewWillAppear(animated)
        viewModel.startPolling()
        startCountdownTimer()
    }

    /// Resumes adaptive polling when the scene returns to the foreground.
    public func sceneDidBecomeActive() {
        viewModel.startPolling()
    }

    /// Pauses adaptive polling while the scene is in the background.
    public func sceneWillResignActive() {
        viewModel.stopPolling()
    }

    public override func viewDidDisappear(_ animated: Bool) {
        super.viewDidDisappear(animated)
        viewModel.stopPolling()
        countdownTimer?.invalidate()
        countdownTimer = nil
    }

    public override func numberOfSections(in tableView: UITableView) -> Int {
        Section.allCases.count
    }

    public override func tableView(_ tableView: UITableView, numberOfRowsInSection section: Int) -> Int {
        guard let section = Section(rawValue: section) else { return 0 }
        switch section {
        case .status:
            return (viewModel.errorMessage == nil ? 0 : 1) + (viewModel.canMutate ? 0 : 1)
                + (viewModel.pollingPaused ? 1 : 0)
        case .primary:
            return 1
        case .connect:
            return t3ConnectModule == nil ? 0 : 1
        case .temporary:
            return viewModel.ephemeralVms.count + (viewModel.canMutate ? 1 : 0)
        }
    }

    public override func tableView(_ tableView: UITableView, titleForHeaderInSection section: Int) -> String? {
        guard let section = Section(rawValue: section) else { return nil }
        switch section {
        case .status: return nil
        case .primary: return "Primary VM"
        case .connect: return "T3 Connect"
        case .temporary: return "Temporary VMs"
        }
    }

    public override func tableView(
        _ tableView: UITableView, cellForRowAt indexPath: IndexPath
    ) -> UITableViewCell {
        guard let section = Section(rawValue: indexPath.section) else {
            return UITableViewCell()
        }
        switch section {
        case .status:
            return statusCell(at: indexPath.row)
        case .primary:
            return primaryCell()
        case .connect:
            return connectCell()
        case .temporary:
            if indexPath.row < viewModel.ephemeralVms.count {
                return temporaryCell(vm: viewModel.ephemeralVms[indexPath.row])
            }
            return launchCell()
        }
    }

    public override func tableView(
        _ tableView: UITableView, didSelectRowAt indexPath: IndexPath
    ) {
        tableView.deselectRow(at: indexPath, animated: true)
        guard Section(rawValue: indexPath.section) == .temporary,
              indexPath.row == viewModel.ephemeralVms.count, viewModel.canMutate
        else { return }
        presentLaunchSheet()
    }

    private func render() {
        title = viewModel.workspace.name
        navigationItem.rightBarButtonItem = UIBarButtonItem(
            image: UIImage(systemName: "ellipsis"), menu: makeOverflowMenu())
        t3ConnectCard?.update(session: viewModel.session, workspace: viewModel.workspace)
        tableView.reloadData()
    }

    private func statusCell(at row: Int) -> UITableViewCell {
        let messages = [
            viewModel.errorMessage.map { ($0, UIColor.systemRed, "Error") },
            viewModel.canMutate ? nil : (
                "You can view this workspace but can't change it.", UIColor.secondaryLabel, "Read only"),
            viewModel.pollingPaused ? (
                "Automatic status checks paused. Use Refresh status to check again.",
                UIColor.secondaryLabel, "Polling paused") : nil,
        ].compactMap { $0 }
        let message = messages[row]
        let cell = UITableViewCell(style: .subtitle, reuseIdentifier: nil)
        cell.textLabel?.text = message.0
        cell.textLabel?.font = .preferredFont(forTextStyle: .footnote)
        cell.textLabel?.textColor = message.1
        cell.textLabel?.numberOfLines = 0
        cell.accessibilityLabel = "\(message.2). \(message.0)"
        cell.selectionStyle = .none
        return cell
    }

    private func primaryCell() -> UITableViewCell {
        guard let cell = tableView.dequeueReusableCell(
            withIdentifier: WorkspaceDetailPrimaryVmCell.reuseIdentifier
        ) as? WorkspaceDetailPrimaryVmCell else {
            return UITableViewCell()
        }
        cell.configure(
            workspace: viewModel.workspace, vm: viewModel.primaryVm,
            history: viewModel.primaryVm.flatMap { viewModel.resourceHistory[$0.id] },
            historyExpanded: viewModel.primaryVm.map { expandedHistoryVmIds.contains($0.id) } ?? false,
            canMutate: viewModel.canMutate, now: Date(),
            onAction: { [weak self] action in self?.handlePrimaryAction(action) })
        return cell
    }

    private func connectCell() -> UITableViewCell {
        guard let module = t3ConnectModule,
              let cell = tableView.dequeueReusableCell(
                withIdentifier: WorkspaceDetailEmbeddedViewCell.reuseIdentifier
              ) as? WorkspaceDetailEmbeddedViewCell
        else { return UITableViewCell() }
        let card: any T3ConnectCardViewProtocol
        if let existing = t3ConnectCard {
            card = existing
        } else {
            card = module.makeCardView(
                session: viewModel.session, workspace: viewModel.workspace,
                onRefreshNeeded: { [weak self] in
                    guard let self else { return }
                    Task { await self.viewModel.refresh() }
                })
            t3ConnectCard = card
        }
        card.update(session: viewModel.session, workspace: viewModel.workspace)
        cell.mount(card)
        return cell
    }

    private func temporaryCell(vm: DevelopmentWorkspaceVm) -> UITableViewCell {
        guard let cell = tableView.dequeueReusableCell(
            withIdentifier: WorkspaceDetailTemporaryVmCell.reuseIdentifier
        ) as? WorkspaceDetailTemporaryVmCell else {
            return UITableViewCell()
        }
        cell.configure(vm: vm, canMutate: viewModel.canMutate) { [weak self] action in
            self?.handleTemporaryAction(action, vm: vm)
        }
        return cell
    }

    private func launchCell() -> UITableViewCell {
        let cell = UITableViewCell(style: .default, reuseIdentifier: nil)
        var content = cell.defaultContentConfiguration()
        content.text = "Launch temporary VM"
        content.image = UIImage(systemName: "plus.circle.fill")
        content.textProperties.font = .preferredFont(forTextStyle: .body)
        cell.contentConfiguration = content
        cell.accessoryType = .disclosureIndicator
        cell.accessibilityHint = "Opens the temporary VM launch form."
        return cell
    }

    private func handlePrimaryAction(_ action: WorkspaceDetailPrimaryVmCell.Action) {
        guard let vm = viewModel.primaryVm else { return }
        switch action {
        case .start:
            Task { await viewModel.startVm(id: vm.id) }
        case .stop:
            Task { await viewModel.stopVm(id: vm.id) }
        case .retry:
            Task { await viewModel.retryFailedStart(id: vm.id) }
        case .openT3:
            Task { await viewModel.openT3(vmId: vm.id) }
        case .cancelIdleStop:
            Task { await viewModel.cancelVmIdleStop(id: vm.id) }
        case .toggleHistory:
            if expandedHistoryVmIds.remove(vm.id) == nil {
                expandedHistoryVmIds.insert(vm.id)
                Task { await viewModel.loadResourceHistory(vmId: vm.id) }
            }
            tableView.reloadSections(IndexSet(integer: Section.primary.rawValue), with: .automatic)
        }
    }

    private func handleTemporaryAction(
        _ action: WorkspaceDetailTemporaryVmCell.Action, vm: DevelopmentWorkspaceVm
    ) {
        switch action {
        case .start:
            Task { await viewModel.startVm(id: vm.id) }
        case .stop:
            Task { await viewModel.stopVm(id: vm.id) }
        case .openT3:
            Task { await viewModel.openT3(vmId: vm.id) }
        case .discard:
            presentDiscardAlert(vm: vm)
        }
    }

    private func makeOverflowMenu() -> UIMenu {
        var actions: [UIMenuElement] = [
            UIAction(title: "Refresh status", image: UIImage(systemName: "arrow.clockwise")) { [weak self] _ in
                guard let self else { return }
                Task { await self.viewModel.refresh() }
            }
        ]
        if viewModel.canMutate {
            actions.append(
                UIAction(title: "Stop all VMs", image: UIImage(systemName: "stop.circle")) { [weak self] _ in
                    self?.presentStopAllAlert()
                })
            actions.append(
                UIAction(title: "Idle timeout / Keep running", image: UIImage(systemName: "timer")) {
                    [weak self] _ in self?.presentIdleTimeoutSheet()
                })
            actions.append(
                UIAction(title: "Resize next start", image: UIImage(systemName: "arrow.up.left.and.arrow.down.right")) {
                    [weak self] _ in self?.presentResizeSheet()
                })
            actions.append(
                UIAction(
                    title: "Delete workspace", image: UIImage(systemName: "trash"), attributes: [.destructive],
                    state: .off
                ) { [weak self] _ in self?.presentDeleteAlert() })
        }
        return UIMenu(children: actions)
    }

    private func presentStopAllAlert() {
        let descriptions = (viewModel.workspace.vms ?? []).map {
            let name = $0.kind == "primary" ? "Primary VM" : ($0.workBranch ?? "Temporary VM")
            return "\(name) — \(WorkspaceStatus.vmState($0).label), generation \($0.generation)"
        }
        let message = """
        Each VM stops separately. Primary storage is kept and storage charges continue.

        \(descriptions.joined(separator: "\n"))
        """
        let alert = UIAlertController(title: "Stop all VMs?", message: message, preferredStyle: .alert)
        alert.addAction(UIAlertAction(title: "Cancel", style: .cancel))
        alert.addAction(UIAlertAction(title: "Confirm stop all", style: .destructive) { [weak self] _ in
            guard let self else { return }
            Task { await self.viewModel.stopAll() }
        })
        present(alert, animated: true)
    }

    private func presentIdleTimeoutSheet() {
        let sheet = WorkspaceDetailIdleTimeoutViewController(
            minutes: viewModel.workspace.idleTimeoutMinutes, keepRunning: viewModel.workspace.keepRunning == true
        ) { [weak self] minutes, keepRunning in
            guard let self else { return }
            Task { await self.viewModel.updateIdleTimeout(minutes: minutes, keepRunning: keepRunning) }
        }
        presentSheet(sheet, detent: .medium())
    }

    private func presentResizeSheet() {
        guard let vm = viewModel.primaryVm else { return }
        Task {
            if viewModel.selections == nil { await viewModel.loadSelections() }
            guard let selections = viewModel.selections, selections.available, !selections.options.isEmpty else {
                presentMessage(title: "Resize unavailable", message: viewModel.errorMessage
                    ?? selectionsMessage(viewModel.selections))
                return
            }
            let sheet = WorkspaceDetailSelectionViewController(
                title: "Resize next start", options: selections.options,
                selectedKey: "\(vm.nextImageId ?? vm.imageId)|\(vm.nextProfile ?? vm.profile)|\(vm.nextPlanId ?? vm.planId)"
            ) { [weak self] option in
                guard let self else { return }
                Task { await self.viewModel.resizeVm(id: vm.id, option: option) }
            }
            presentSheet(sheet, detent: .large())
        }
    }

    private func presentDeleteAlert() {
        let workspace = viewModel.workspace
        let alert = UIAlertController(
            title: "Delete \(workspace.name) permanently?",
            message: "This deletes the workspace and its primary volume. Files not pushed to Git are lost for good. Type \(workspace.name) to confirm.",
            preferredStyle: .alert)
        alert.addTextField {
            $0.placeholder = workspace.name
            $0.autocorrectionType = .no
            $0.autocapitalizationType = .none
            $0.accessibilityLabel = "Workspace name confirmation"
        }
        alert.addAction(UIAlertAction(title: "Cancel", style: .cancel))
        let delete = UIAlertAction(title: "Delete permanently", style: .destructive) { [weak self, weak alert] _ in
            guard let self, let confirmation = alert?.textFields?.first?.text else { return }
            Task { await self.viewModel.deleteWorkspace(confirmation: confirmation) }
        }
        delete.isEnabled = false
        alert.addAction(delete)
        alert.textFields?.first?.addAction(UIAction { [weak alert, weak delete] _ in
            delete?.isEnabled = alert?.textFields?.first?.text == workspace.name
        }, for: .editingChanged)
        present(alert, animated: true)
    }

    private func presentDiscardAlert(vm: DevelopmentWorkspaceVm) {
        let expected = WorkspaceDetailViewModel.discardConfirmation(vmId: vm.id, generation: vm.generation)
        let alert = UIAlertController(
            title: "Discard VM \(vm.id) generation \(vm.generation)?",
            message: "Ignored, untracked, and unpushed data can be lost permanently. Type \(expected) to confirm.",
            preferredStyle: .alert)
        alert.addTextField {
            $0.placeholder = expected
            $0.autocorrectionType = .no
            $0.autocapitalizationType = .none
            $0.accessibilityLabel = "Discard confirmation"
        }
        alert.addAction(UIAlertAction(title: "Cancel", style: .cancel))
        let discard = UIAlertAction(title: "Confirm irreversible discard", style: .destructive) {
            [weak self, weak alert] _ in
            guard let self, let confirmation = alert?.textFields?.first?.text else { return }
            Task { await self.viewModel.discardVm(id: vm.id, confirmation: confirmation) }
        }
        discard.isEnabled = false
        alert.addAction(discard)
        alert.textFields?.first?.addAction(UIAction { [weak alert, weak discard] _ in
            discard?.isEnabled = alert?.textFields?.first?.text == expected
        }, for: .editingChanged)
        present(alert, animated: true)
    }

    private func presentLaunchSheet() {
        Task {
            if viewModel.selections == nil { await viewModel.loadSelections() }
            guard let selections = viewModel.selections, selections.available, !selections.options.isEmpty else {
                presentMessage(
                    title: "Launch unavailable", message: viewModel.errorMessage ?? selectionsMessage(selections))
                return
            }
            let sheet = WorkspaceDetailLaunchViewController(options: selections.options) { [weak self] draft in
                guard let self else { return }
                Task { await self.viewModel.launchEphemeral(draft) }
            }
            presentSheet(sheet, detent: .large())
        }
    }

    private func selectionsMessage(_ selections: WorkspaceSelections?) -> String {
        selections?.unavailableReason ?? selections?.missingConfiguration
            ?? "No eligible image, size, and plan options are available."
    }

    private func presentSheet(_ controller: UIViewController, detent: UISheetPresentationController.Detent) {
        let navigation = UINavigationController(rootViewController: controller)
        navigation.modalPresentationStyle = .pageSheet
        if let sheet = navigation.sheetPresentationController {
            sheet.detents = [detent]
            sheet.prefersGrabberVisible = true
        }
        present(navigation, animated: true)
    }

    private func presentMessage(title: String, message: String) {
        let alert = UIAlertController(title: title, message: message, preferredStyle: .alert)
        alert.addAction(UIAlertAction(title: "OK", style: .default))
        present(alert, animated: true)
    }

    private func startCountdownTimer() {
        countdownTimer?.invalidate()
        countdownTimer = Timer.scheduledTimer(
            timeInterval: 1, target: self, selector: #selector(updateCountdown), userInfo: nil, repeats: true)
    }

    @objc private func updateCountdown() {
        guard viewIfLoaded?.window != nil else { return }
        tableView.reloadSections(IndexSet(integer: Section.primary.rawValue), with: .none)
    }
}

@MainActor
private final class WorkspaceDetailPrimaryVmCell: UITableViewCell {
    enum Action {
        case start
        case stop
        case retry
        case openT3
        case cancelIdleStop
        case toggleHistory
    }

    static let reuseIdentifier = "WorkspaceDetailPrimaryVmCell"

    private let stack = UIStackView()
    private var onAction: ((Action) -> Void)?

    override init(style: UITableViewCell.CellStyle, reuseIdentifier: String?) {
        super.init(style: style, reuseIdentifier: reuseIdentifier)
        selectionStyle = .none
        stack.axis = .vertical
        stack.spacing = 10
        stack.translatesAutoresizingMaskIntoConstraints = false
        contentView.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: contentView.layoutMarginsGuide.leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: contentView.layoutMarginsGuide.trailingAnchor),
            stack.topAnchor.constraint(equalTo: contentView.layoutMarginsGuide.topAnchor),
            stack.bottomAnchor.constraint(equalTo: contentView.layoutMarginsGuide.bottomAnchor),
        ])
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        nil
    }

    func configure(
        workspace: DevelopmentWorkspace, vm: DevelopmentWorkspaceVm?,
        history: DevelopmentWorkspaceVmResourceHistory?, historyExpanded: Bool, canMutate: Bool, now: Date,
        onAction: @escaping (Action) -> Void
    ) {
        self.onAction = onAction
        stack.arrangedSubviews.forEach { $0.removeFromSuperview() }
        guard let vm else {
            stack.addArrangedSubview(label("No primary VM reported. Refresh status to load it.", style: .body))
            stack.addArrangedSubview(
                label(
                    "\(workspace.volumeSizeGb) GB · \(workspace.volumeStatus ?? "status unavailable")",
                    style: .footnote, color: .secondaryLabel))
            return
        }

        let status = workspaceDetailPhaseState(vm)
        let titleRow = UIStackView(arrangedSubviews: [
            label("Generation \(vm.generation)", style: .headline),
            WorkspaceDetailPhaseBadge(text: status.label, category: status.value),
        ])
        titleRow.axis = .horizontal
        titleRow.alignment = .center
        titleRow.distribution = .equalSpacing
        titleRow.spacing = 8
        stack.addArrangedSubview(titleRow)
        stack.addArrangedSubview(label("\(vm.profile) · \(vm.sku)", style: .subheadline))
        stack.addArrangedSubview(
            label(
                "\(vm.region) · \(workspace.volumeSizeGb) GB · \(workspace.volumeStatus ?? "status unavailable")",
                style: .footnote, color: .secondaryLabel))

        let startup = VmStartup(vm: vm)
        if startup.starting || startup.failed {
            stack.addArrangedSubview(WorkspaceDetailStartupView(startup: startup))
        }
        if let errorCode = vm.errorCode, !startup.reconciling {
            stack.addArrangedSubview(
                label(
                    "\(errorCode): \(vm.errorMessage ?? "No additional details reported.")", style: .footnote,
                    color: .systemRed))
        }
        stack.addArrangedSubview(WorkspaceDetailMetricsView(resources: vm.resources))

        let historyButton = button(
            historyExpanded ? "Hide 60-minute history" : "Show 60-minute history",
            image: historyExpanded ? "chevron.up" : "chart.xyaxis.line", action: .toggleHistory)
        historyButton.accessibilityHint = "Loads resource history when expanded."
        stack.addArrangedSubview(historyButton)
        if historyExpanded {
            if let history {
                stack.addArrangedSubview(WorkspaceDetailHistoryView(history: history))
            } else {
                stack.addArrangedSubview(label("Loading last-hour usage…", style: .footnote, color: .secondaryLabel))
            }
        }

        if let deadline = vm.shutdownDeadline {
            let remaining = max(0, Int(deadline.timeIntervalSince(now)))
            let countdown = label(
                "Idle stop in \(remaining / 60)m \(remaining % 60)s", style: .subheadline,
                color: remaining == 0 ? .systemRed : .systemOrange)
            countdown.accessibilityLabel = "Idle stop countdown, \(remaining) seconds remaining"
            stack.addArrangedSubview(countdown)
            if canMutate {
                stack.addArrangedSubview(button("Cancel idle stop", image: "timer", action: .cancelIdleStop))
            }
        }

        let buttons = UIStackView()
        buttons.axis = .horizontal
        buttons.spacing = 8
        buttons.distribution = .fillProportionally
        if canMutate {
            if startup.failed {
                buttons.addArrangedSubview(button("Retry failed start", image: "arrow.clockwise", action: .retry))
            } else if vm.desiredState == "stopped" {
                buttons.addArrangedSubview(button("Start", image: "play.fill", action: .start))
            } else {
                buttons.addArrangedSubview(button("Stop", image: "stop.fill", action: .stop))
            }
        }
        let open = button("Open T3", image: "terminal", action: .openT3)
        open.isEnabled = WorkspaceStatus.canOpenT3(vm)
        open.accessibilityHint = open.isEnabled ? "Opens T3 without starting the VM." : "Available when the VM is running and ready."
        buttons.addArrangedSubview(open)
        stack.addArrangedSubview(buttons)
    }

    private func button(_ title: String, image: String, action: Action) -> UIButton {
        var configuration = UIButton.Configuration.bordered()
        configuration.title = title
        configuration.image = UIImage(systemName: image)
        configuration.imagePadding = 6
        let button = UIButton(configuration: configuration)
        button.titleLabel?.adjustsFontForContentSizeCategory = true
        button.addAction(UIAction { [weak self] _ in self?.onAction?(action) }, for: .touchUpInside)
        return button
    }
}

@MainActor
private final class WorkspaceDetailTemporaryVmCell: UITableViewCell {
    enum Action {
        case start
        case stop
        case openT3
        case discard
    }

    static let reuseIdentifier = "WorkspaceDetailTemporaryVmCell"
    private let stack = UIStackView()
    private var onAction: ((Action) -> Void)?

    override init(style: UITableViewCell.CellStyle, reuseIdentifier: String?) {
        super.init(style: style, reuseIdentifier: reuseIdentifier)
        selectionStyle = .none
        stack.axis = .vertical
        stack.spacing = 8
        stack.translatesAutoresizingMaskIntoConstraints = false
        contentView.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: contentView.layoutMarginsGuide.leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: contentView.layoutMarginsGuide.trailingAnchor),
            stack.topAnchor.constraint(equalTo: contentView.layoutMarginsGuide.topAnchor),
            stack.bottomAnchor.constraint(equalTo: contentView.layoutMarginsGuide.bottomAnchor),
        ])
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        nil
    }

    func configure(vm: DevelopmentWorkspaceVm, canMutate: Bool, onAction: @escaping (Action) -> Void) {
        self.onAction = onAction
        stack.arrangedSubviews.forEach { $0.removeFromSuperview() }
        let status = workspaceDetailPhaseState(vm)
        let title = UIStackView(arrangedSubviews: [
            label(vm.workBranch ?? "Work branch pending", style: .headline),
            WorkspaceDetailPhaseBadge(text: status.label, category: status.value),
        ])
        title.axis = .horizontal
        title.alignment = .center
        title.distribution = .equalSpacing
        title.spacing = 8
        stack.addArrangedSubview(title)
        stack.addArrangedSubview(
            label(
                "Git save: \(gitStatus(vm.gitStatus)) · Generation \(vm.generation)", style: .footnote,
                color: .secondaryLabel))
        let buttons = UIStackView()
        buttons.axis = .horizontal
        buttons.spacing = 8
        buttons.distribution = .fillProportionally
        if canMutate {
            buttons.addArrangedSubview(
                button(
                    vm.desiredState == "stopped" ? "Start" : "Stop",
                    action: vm.desiredState == "stopped" ? .start : .stop))
        }
        let open = button("Open T3", action: .openT3)
        open.isEnabled = WorkspaceStatus.canOpenT3(vm)
        buttons.addArrangedSubview(open)
        if canMutate {
            let discard = button("Discard", action: .discard)
            discard.tintColor = .systemRed
            buttons.addArrangedSubview(discard)
        }
        stack.addArrangedSubview(buttons)
        accessibilityLabel = [
            vm.workBranch ?? "Temporary VM", "Git save \(gitStatus(vm.gitStatus))",
            "generation \(vm.generation)", status.label,
        ].joined(separator: ", ")
    }

    private func button(_ title: String, action: Action) -> UIButton {
        var configuration = UIButton.Configuration.bordered()
        configuration.title = title
        let button = UIButton(configuration: configuration)
        button.addAction(UIAction { [weak self] _ in self?.onAction?(action) }, for: .touchUpInside)
        return button
    }
}

@MainActor
private final class WorkspaceDetailEmbeddedViewCell: UITableViewCell {
    static let reuseIdentifier = "WorkspaceDetailEmbeddedViewCell"
    private weak var mountedView: UIView?

    func mount(_ view: UIView) {
        selectionStyle = .none
        guard mountedView !== view else { return }
        mountedView?.removeFromSuperview()
        mountedView = view
        view.translatesAutoresizingMaskIntoConstraints = false
        contentView.addSubview(view)
        NSLayoutConstraint.activate([
            view.leadingAnchor.constraint(equalTo: contentView.layoutMarginsGuide.leadingAnchor),
            view.trailingAnchor.constraint(equalTo: contentView.layoutMarginsGuide.trailingAnchor),
            view.topAnchor.constraint(equalTo: contentView.layoutMarginsGuide.topAnchor),
            view.bottomAnchor.constraint(equalTo: contentView.layoutMarginsGuide.bottomAnchor),
        ])
    }
}

@MainActor
private final class WorkspaceDetailPhaseBadge: UILabel {
    init(text: String, category: PhaseCategory) {
        super.init(frame: .zero)
        self.text = text
        font = .preferredFont(forTextStyle: .caption1)
        adjustsFontForContentSizeCategory = true
        textAlignment = .center
        layer.cornerRadius = 7
        layer.masksToBounds = true
        let color: UIColor
        switch category {
        case .ready: color = .systemGreen
        case .attention: color = .systemRed
        case .starting, .stopping: color = .systemBlue
        case .stopped, .unavailable: color = .secondaryLabel
        }
        textColor = color
        backgroundColor = color.withAlphaComponent(0.12)
        setContentHuggingPriority(.required, for: .horizontal)
        directionalLayoutMargins = NSDirectionalEdgeInsets(top: 4, leading: 8, bottom: 4, trailing: 8)
        isAccessibilityElement = true
        accessibilityLabel = "VM status, \(text)"
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        nil
    }

    override func drawText(in rect: CGRect) {
        super.drawText(in: rect.inset(by: UIEdgeInsets(top: -4, left: -8, bottom: -4, right: -8)))
    }

    override var intrinsicContentSize: CGSize {
        let size = super.intrinsicContentSize
        return CGSize(width: size.width + 16, height: size.height + 8)
    }
}

@MainActor
private final class WorkspaceDetailStartupView: UIStackView {
    init(startup: VmStartup) {
        super.init(frame: .zero)
        axis = .vertical
        spacing = 6
        let status: String
        if startup.failed {
            status = "VM startup failed"
        } else if startup.reconciling {
            status = "Still starting: reconciling…"
        } else if let current = startup.current {
            status = "\(startup.stages[current].label)…"
        } else {
            status = "Starting VM…"
        }
        addArrangedSubview(label(status, style: .subheadline, color: startup.failed ? .systemRed : .label))
        let stages = startup.stages.enumerated().map { index, stage -> String in
            if index < (startup.current ?? 0) { return "Completed: \(stage.label)" }
            if index == startup.current { return "\(startup.failed ? "Last reported" : "Current"): \(stage.label)" }
            return "Upcoming: \(stage.label)"
        }
        addArrangedSubview(label(stages.joined(separator: "  ·  "), style: .caption1, color: .secondaryLabel))
        accessibilityLabel = ([status] + stages).joined(separator: ". ")
    }

    @available(*, unavailable)
    required init(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }
}

@MainActor
private final class WorkspaceDetailMetricsView: UIStackView {
    init(resources: DevelopmentWorkspaceVmResources?) {
        super.init(frame: .zero)
        axis = .vertical
        spacing = 4
        addArrangedSubview(label("Resource usage", style: .subheadline))
        guard let resources else {
            addArrangedSubview(label("Waiting for the first sample.", style: .footnote, color: .secondaryLabel))
            return
        }
        if resources.state == "unsupported" {
            addArrangedSubview(label("Not supported by this workspace image.", style: .footnote, color: .secondaryLabel))
            return
        }
        let cpu = resources.cpu?.utilizationPercent.map { "\(Int($0.rounded()))%" } ?? "Unavailable"
        let memory = resources.memory.map {
            "\(formatBytes($0.availableBytes)) available of \(formatBytes($0.totalBytes))"
        } ?? "Unavailable"
        let filesystem = resources.filesystems.first
        let disk = filesystem.map {
            "\(formatBytes($0.availableBytes)) available of \(formatBytes($0.totalBytes))"
        } ?? "Unavailable"
        addArrangedSubview(
            label("CPU \(cpu)  ·  Memory \(memory)  ·  Disk \(disk)", style: .footnote, color: .secondaryLabel))
    }

    @available(*, unavailable)
    required init(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }
}

@MainActor
private final class WorkspaceDetailHistoryView: UIStackView {
    init(history: DevelopmentWorkspaceVmResourceHistory) {
        super.init(frame: .zero)
        axis = .vertical
        spacing = 6
        let sparkline = WorkspaceDetailSparklineView()
        sparkline.samples = history.samples.compactMap(\.cpuUtilizationPercent)
        sparkline.heightAnchor.constraint(equalToConstant: 80).isActive = true
        addArrangedSubview(sparkline)
        let available = history.samples.filter { $0.cpuUtilizationPercent != nil }
        addArrangedSubview(
            label(
                "CPU over the last 60 minutes: \(available.count) of \(history.samples.count) readings available.",
                style: .caption1, color: .secondaryLabel))
        accessibilityLabel = "Resource history. \(available.count) of \(history.samples.count) CPU readings available."
    }

    @available(*, unavailable)
    required init(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }
}

@MainActor
private final class WorkspaceDetailSparklineView: UIView {
    var samples: [Double] = [] {
        didSet { setNeedsDisplay() }
    }

    override func draw(_ rect: CGRect) {
        guard samples.count > 1, let context = UIGraphicsGetCurrentContext() else { return }
        context.setStrokeColor(UIColor.systemBlue.cgColor)
        context.setLineWidth(2)
        context.setLineJoin(.round)
        let step = rect.width / CGFloat(samples.count - 1)
        for (index, sample) in samples.enumerated() {
            let point = CGPoint(
                x: CGFloat(index) * step,
                y: rect.height * CGFloat(1 - min(100, max(0, sample)) / 100))
            index == 0 ? context.move(to: point) : context.addLine(to: point)
        }
        context.strokePath()
    }
}

@MainActor
private final class WorkspaceDetailIdleTimeoutViewController: UIViewController {
    private let minutesField = UITextField()
    private let keepRunningSwitch = UISwitch()
    private let onSave: (Int?, Bool) -> Void

    init(minutes: Int?, keepRunning: Bool, onSave: @escaping (Int?, Bool) -> Void) {
        self.onSave = onSave
        super.init(nibName: nil, bundle: nil)
        minutesField.text = minutes.map(String.init)
        keepRunningSwitch.isOn = keepRunning
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        nil
    }

    override func viewDidLoad() {
        super.viewDidLoad()
        title = "Idle timeout"
        view.backgroundColor = .systemGroupedBackground
        navigationItem.leftBarButtonItem = UIBarButtonItem(
            systemItem: .cancel, primaryAction: UIAction { [weak self] _ in self?.dismiss(animated: true) })
        navigationItem.rightBarButtonItem = UIBarButtonItem(
            systemItem: .save, primaryAction: UIAction { [weak self] _ in self?.save() })
        minutesField.borderStyle = .roundedRect
        minutesField.keyboardType = .numberPad
        minutesField.placeholder = "Server default"
        minutesField.adjustsFontForContentSizeCategory = true
        minutesField.font = .preferredFont(forTextStyle: .body)
        minutesField.accessibilityLabel = "Idle timeout in minutes"
        let keepRow = UIStackView(arrangedSubviews: [
            label("Keep running", style: .body), keepRunningSwitch,
        ])
        keepRow.axis = .horizontal
        keepRow.distribution = .equalSpacing
        let stack = UIStackView(arrangedSubviews: [
            label(
                "Enter 1 to 10,080 whole minutes, or leave blank to use the server default.",
                style: .footnote, color: .secondaryLabel),
            minutesField, keepRow,
            label(
                "Keep running turns automatic idle stop off. Compute remains billed until each VM is stopped.",
                style: .footnote, color: .secondaryLabel),
        ])
        stack.axis = .vertical
        stack.spacing = 16
        stack.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: view.layoutMarginsGuide.leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: view.layoutMarginsGuide.trailingAnchor),
            stack.topAnchor.constraint(equalTo: view.safeAreaLayoutGuide.topAnchor, constant: 24),
        ])
    }

    private func save() {
        let text = minutesField.text?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let minutes = text.isEmpty ? nil : Int(text)
        if !text.isEmpty, minutes == nil || !UpdateIdleTimeoutRequest.minutesRange.contains(minutes ?? 0) {
            let alert = UIAlertController(
                title: "Invalid idle timeout",
                message: "Enter a whole number from 1 to 10,080 minutes.", preferredStyle: .alert)
            alert.addAction(UIAlertAction(title: "OK", style: .default))
            present(alert, animated: true)
            return
        }
        onSave(minutes, keepRunningSwitch.isOn)
        dismiss(animated: true)
    }
}

@MainActor
private final class WorkspaceDetailSelectionViewController: UITableViewController {
    private let options: [WorkspaceSelectionOption]
    private let selectedKey: String
    private let onSelect: (WorkspaceSelectionOption) -> Void

    init(
        title: String, options: [WorkspaceSelectionOption], selectedKey: String,
        onSelect: @escaping (WorkspaceSelectionOption) -> Void
    ) {
        self.options = options
        self.selectedKey = selectedKey
        self.onSelect = onSelect
        super.init(style: .insetGrouped)
        self.title = title
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        nil
    }

    override func viewDidLoad() {
        super.viewDidLoad()
        navigationItem.leftBarButtonItem = UIBarButtonItem(
            systemItem: .cancel, primaryAction: UIAction { [weak self] _ in self?.dismiss(animated: true) })
    }

    override func tableView(_ tableView: UITableView, numberOfRowsInSection section: Int) -> Int {
        options.count
    }

    override func tableView(
        _ tableView: UITableView, cellForRowAt indexPath: IndexPath
    ) -> UITableViewCell {
        let option = options[indexPath.row]
        let cell = UITableViewCell(style: .subtitle, reuseIdentifier: nil)
        cell.textLabel?.text = "\(option.profile) · \(option.planName)"
        cell.detailTextLabel?.text = "\(option.imageName) · \(option.providerAccountName) · \(option.region) · \(option.sku)"
        cell.detailTextLabel?.numberOfLines = 0
        cell.accessoryType = option.selectionKey == selectedKey ? .checkmark : .none
        return cell
    }

    override func tableView(_ tableView: UITableView, didSelectRowAt indexPath: IndexPath) {
        onSelect(options[indexPath.row])
        dismiss(animated: true)
    }
}

@MainActor
private final class WorkspaceDetailLaunchViewController: UIViewController {
    private let options: [WorkspaceSelectionOption]
    private let onLaunch: (WorkspaceDetailEphemeralDraft) -> Void
    private var selectedOption: WorkspaceSelectionOption?
    private let selectionButton = UIButton(configuration: .bordered())
    private let repositoryField = UITextField()
    private let baseRefField = UITextField()
    private let baseCommitField = UITextField()
    private let credentialField = UITextField()
    private let pushSwitch = UISwitch()
    private let lossSwitch = UISwitch()

    init(options: [WorkspaceSelectionOption], onLaunch: @escaping (WorkspaceDetailEphemeralDraft) -> Void) {
        self.options = options
        self.onLaunch = onLaunch
        selectedOption = options.first(where: \.isDefault) ?? options.first
        super.init(nibName: nil, bundle: nil)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        nil
    }

    override func viewDidLoad() {
        super.viewDidLoad()
        title = "Launch temporary VM"
        view.backgroundColor = .systemGroupedBackground
        navigationItem.leftBarButtonItem = UIBarButtonItem(
            systemItem: .cancel, primaryAction: UIAction { [weak self] _ in self?.dismiss(animated: true) })
        navigationItem.rightBarButtonItem = UIBarButtonItem(
            title: "Launch", style: .done, target: self, action: #selector(launch))
        configureSelectionMenu()
        configureField(repositoryField, placeholder: "https://github.com/org/repository.git", label: "Repository URL")
        configureField(baseRefField, placeholder: "main", label: "Base ref")
        configureField(baseCommitField, placeholder: "40-character commit SHA", label: "Resolved base commit")
        configureField(credentialField, placeholder: "Optional reference, not a token", label: "Repository credential reference")
        repositoryField.keyboardType = .URL
        repositoryField.textContentType = .URL
        repositoryField.autocapitalizationType = .none
        baseCommitField.autocapitalizationType = .none

        let content = UIStackView(arrangedSubviews: [
            label(
                "A temporary VM has its own Git-only disk and cannot see primary storage. Ignored, untracked, and unpushed work can be lost permanently.",
                style: .footnote, color: .secondaryLabel),
            selectionButton, repositoryField, baseRefField, baseCommitField, credentialField,
            switchRow(
                title: "Authorize task-scoped pushes to the isolated work branch", control: pushSwitch),
            switchRow(
                title: "Acknowledge ignored and untracked data loss", control: lossSwitch),
        ])
        content.axis = .vertical
        content.spacing = 14
        let scroll = UIScrollView()
        scroll.translatesAutoresizingMaskIntoConstraints = false
        content.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(scroll)
        scroll.addSubview(content)
        NSLayoutConstraint.activate([
            scroll.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            scroll.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            scroll.topAnchor.constraint(equalTo: view.safeAreaLayoutGuide.topAnchor),
            scroll.bottomAnchor.constraint(equalTo: view.bottomAnchor),
            content.leadingAnchor.constraint(equalTo: scroll.frameLayoutGuide.leadingAnchor, constant: 20),
            content.trailingAnchor.constraint(equalTo: scroll.frameLayoutGuide.trailingAnchor, constant: -20),
            content.topAnchor.constraint(equalTo: scroll.contentLayoutGuide.topAnchor, constant: 20),
            content.bottomAnchor.constraint(equalTo: scroll.contentLayoutGuide.bottomAnchor, constant: -20),
        ])
    }

    private func configureSelectionMenu() {
        var configuration = selectionButton.configuration ?? .bordered()
        configuration.title = selectionTitle(selectedOption)
        selectionButton.configuration = configuration
        selectionButton.contentHorizontalAlignment = .leading
        selectionButton.showsMenuAsPrimaryAction = true
        selectionButton.menu = UIMenu(children: options.map { option in
            UIAction(title: selectionTitle(option), state: option.selectionKey == selectedOption?.selectionKey ? .on : .off) {
                [weak self] _ in
                self?.selectedOption = option
                self?.configureSelectionMenu()
            }
        })
        selectionButton.accessibilityLabel = "Image, size, and plan"
    }

    private func selectionTitle(_ option: WorkspaceSelectionOption?) -> String {
        guard let option else { return "Select image, size, and plan" }
        return "\(option.imageName) · \(option.profile) · \(option.planName)"
    }

    @objc private func launch() {
        guard let option = selectedOption else { return }
        let draft = WorkspaceDetailEphemeralDraft(
            imageId: option.imageId, profile: option.profile, planId: option.planId,
            repository: repositoryField.text ?? "", baseRef: baseRefField.text ?? "",
            baseCommit: baseCommitField.text ?? "", pushAuthorized: pushSwitch.isOn,
            acknowledgeIgnoredDataLoss: lossSwitch.isOn, repositoryCredentialRef: credentialField.text)
        onLaunch(draft)
        dismiss(animated: true)
    }
}

@MainActor
private func label(
    _ text: String, style: UIFont.TextStyle, color: UIColor = .label
) -> UILabel {
    let label = UILabel()
    label.text = text
    label.font = .preferredFont(forTextStyle: style)
    label.adjustsFontForContentSizeCategory = true
    label.textColor = color
    label.numberOfLines = 0
    return label
}

@MainActor
private func configureField(_ field: UITextField, placeholder: String, label: String) {
    field.borderStyle = .roundedRect
    field.placeholder = placeholder
    field.font = .preferredFont(forTextStyle: .body)
    field.adjustsFontForContentSizeCategory = true
    field.accessibilityLabel = label
    field.autocorrectionType = .no
}

@MainActor
private func switchRow(title: String, control: UISwitch) -> UIStackView {
    let row = UIStackView(arrangedSubviews: [label(title, style: .body), control])
    row.axis = .horizontal
    row.alignment = .center
    row.spacing = 12
    control.setContentHuggingPriority(.required, for: .horizontal)
    control.accessibilityLabel = title
    return row
}

private func gitStatus(_ value: String) -> String {
    let spaced = value.replacingOccurrences(of: "_", with: " ")
    guard let first = spaced.first else { return spaced }
    return first.uppercased() + String(spaced.dropFirst())
}

private func workspaceDetailPhaseState(_ vm: DevelopmentWorkspaceVm) -> PhaseState {
    let startup = VmStartup(vm: vm)
    if startup.failed { return PhaseState(value: .attention, label: "VM startup failed") }
    return WorkspaceStatus.vmState(vm)
}

private func formatBytes(_ bytes: Int64) -> String {
    let units = ["B", "KiB", "MiB", "GiB", "TiB"]
    var value = Double(bytes)
    var index = 0
    while value >= 1024, index < units.count - 1 {
        value /= 1024
        index += 1
    }
    let number = index == 0 ? String(Int(value)) : String(format: value >= 100 ? "%.0f" : "%.1f", value)
    return "\(number) \(units[index])"
}
#endif
