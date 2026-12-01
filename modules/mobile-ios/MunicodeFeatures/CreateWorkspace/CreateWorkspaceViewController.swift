// SPDX-License-Identifier: MPL-2.0

import UIKit
import MunicodeCore

@MainActor
public final class CreateWorkspaceViewController: UITableViewController {
    private enum Section: Int, CaseIterable {
        case name
        case option
        case storage
        case summary
    }

    private let viewModel: CreateWorkspaceViewModel
    private weak var routing: (any CreateWorkspaceRouting)?
    private let writeDenied: (@MainActor () -> Void)?
    private let nameField = UITextField(frame: .zero)
    private let storageField = UITextField(frame: .zero)
    private var activityIndicator = UIActivityIndicatorView(style: .medium)

    public init(
        session: ActiveSession,
        api: any MunicodeAPIClientProtocol,
        routing: (any CreateWorkspaceRouting)? = nil,
        onWriteDenied: (@MainActor () -> Void)? = nil,
        makeIdempotencyKey: @escaping @Sendable () -> String = { UUID().uuidString }
    ) {
        viewModel = CreateWorkspaceViewModel(session: session, api: api, makeIdempotencyKey: makeIdempotencyKey)
        self.routing = routing
        self.writeDenied = onWriteDenied
        super.init(style: .insetGrouped)
        viewModel.onChange = { [weak self] in self?.render() }
        viewModel.onWriteDenied = { [weak self] in self?.writeDenied?() }
        viewModel.onCreated = { [weak self] workspace in
            self?.routing?.createWorkspaceDidCreate(workspace)
        }
        viewModel.onCancelled = { [weak self] in
            self?.routing?.createWorkspaceDidCancel()
        }
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { nil }

    public override func viewDidLoad() {
        super.viewDidLoad()
        configureTextFields()
        title = "Create workspace"
        navigationItem.leftBarButtonItem = UIBarButtonItem(systemItem: .close, primaryAction: UIAction { [weak self] _ in
            self?.cancel()
        })
        let createItem = UIBarButtonItem(systemItem: .done, primaryAction: UIAction { [weak self] _ in
            Task { await self?.submit() }
        })
        createItem.style = .done
        navigationItem.rightBarButtonItem = createItem
        navigationItem.rightBarButtonItem?.tintColor = view.tintColor
        tableView.register(UITableViewCell.self, forCellReuseIdentifier: "cell")
        tableView.keyboardDismissMode = .interactive
        tableView.accessibilityViewIsModal = true
        render()
        Task { await viewModel.loadSelections() }
    }

    public override func viewDidAppear(_ animated: Bool) {
        super.viewDidAppear(animated)
        sheetPresentationController?.detents = [.large()]
        sheetPresentationController?.selectedDetentIdentifier = .large
    }

    public override func numberOfSections(in tableView: UITableView) -> Int { Section.allCases.count }

    public override func tableView(_ tableView: UITableView, numberOfRowsInSection section: Int) -> Int {
        guard let section = Section(rawValue: section) else { return 0 }
        switch section {
        case .name, .option, .storage: return 1
        case .summary: return viewModel.selectedOption == nil ? 0 : 1
        }
    }

    public override func tableView(
        _ tableView: UITableView, titleForHeaderInSection section: Int
    ) -> String? {
        switch Section(rawValue: section) {
        case .name: return "Name"
        case .option: return "Size and location"
        case .storage: return "Storage (GB)"
        case .summary: return "Summary"
        default: return nil
        }
    }

    public override func tableView(
        _ tableView: UITableView, cellForRowAt indexPath: IndexPath
    ) -> UITableViewCell {
        let cell = tableView.dequeueReusableCell(withIdentifier: "cell", for: indexPath)
        cell.selectionStyle = .none
        cell.accessoryType = .none
        cell.textLabel?.numberOfLines = 0
        cell.detailTextLabel?.numberOfLines = 0
        switch Section(rawValue: indexPath.section) {
        case .name:
            configureNameCell(cell)
        case .option:
            cell.selectionStyle = .default
            cell.accessoryType = .disclosureIndicator
            cell.textLabel?.text = viewModel.selectedOption.map(optionLabel) ?? "Choose an option"
            cell.textLabel?.textColor = viewModel.selectedOption == nil ? .secondaryLabel : .label
            cell.accessibilityHint = "Double tap to choose a size and location."
        case .storage:
            configureStorageCell(cell)
        case .summary:
            configureSummaryCell(cell)
        default:
            break
        }
        return cell
    }

    public override func tableView(_ tableView: UITableView, didSelectRowAt indexPath: IndexPath) {
        guard Section(rawValue: indexPath.section) == .option, !viewModel.isSubmitting else { return }
        let alert = UIAlertController(title: "Size and location", message: nil, preferredStyle: .actionSheet)
        for option in viewModel.options {
            alert.addAction(UIAlertAction(title: optionLabel(option), style: .default) { [weak self] _ in
                self?.viewModel.selectOption(selectionKey: option.selectionKey)
            })
        }
        alert.addAction(UIAlertAction(title: "Cancel", style: .cancel))
        if let popover = alert.popoverPresentationController {
            popover.sourceView = tableView.cellForRow(at: indexPath)
            popover.sourceRect = tableView.cellForRow(at: indexPath)?.bounds ?? .zero
        }
        present(alert, animated: true)
    }

    /// The text fields are created once and moved into their cells, so reloads never end editing.
    private func configureTextFields() {
        nameField.translatesAutoresizingMaskIntoConstraints = false
        nameField.placeholder = "Workspace name"
        nameField.textContentType = .name
        nameField.clearButtonMode = .whileEditing
        nameField.accessibilityLabel = "Name"
        nameField.addTarget(self, action: #selector(nameChanged), for: .editingChanged)
        storageField.translatesAutoresizingMaskIntoConstraints = false
        storageField.keyboardType = .numberPad
        storageField.accessibilityLabel = "Storage in GB"
        storageField.addTarget(self, action: #selector(storageChanged), for: .editingChanged)
    }

    private func configureNameCell(_ cell: UITableViewCell) {
        syncTextFields()
        embed(nameField, in: cell)
    }

    private func configureStorageCell(_ cell: UITableViewCell) {
        syncTextFields()
        embed(storageField, in: cell)
    }

    private func syncTextFields() {
        if !nameField.isFirstResponder, nameField.text != viewModel.name { nameField.text = viewModel.name }
        if !storageField.isFirstResponder, storageField.text != viewModel.volumeSizeText {
            storageField.text = viewModel.volumeSizeText
        }
        nameField.isEnabled = !viewModel.isSubmitting
        storageField.isEnabled = !viewModel.isSubmitting
    }

    private func embed(_ field: UITextField, in cell: UITableViewCell) {
        cell.contentView.subviews.filter { $0 !== field }.forEach { $0.removeFromSuperview() }
        guard field.superview !== cell.contentView else { return }
        field.removeFromSuperview()
        cell.contentView.addSubview(field)
        NSLayoutConstraint.activate([
            field.leadingAnchor.constraint(equalTo: cell.contentView.layoutMarginsGuide.leadingAnchor),
            field.trailingAnchor.constraint(equalTo: cell.contentView.layoutMarginsGuide.trailingAnchor),
            field.topAnchor.constraint(equalTo: cell.contentView.layoutMarginsGuide.topAnchor),
            field.bottomAnchor.constraint(equalTo: cell.contentView.layoutMarginsGuide.bottomAnchor),
        ])
    }

    private func configureSummaryCell(_ cell: UITableViewCell) {
        guard let option = viewModel.selectedOption else { return }
        let hourly = Self.price(option.computeHourlyRate, currency: viewModel.selections?.currency)
        let storage = viewModel.monthlyStorageCost.map { Self.price($0, currency: viewModel.selections?.currency) }
        let storageText = storage.map { "\($0)/month for retained storage" } ?? "Storage pricing unavailable"
        cell.textLabel?.text = "\(option.planName) · \(option.region)\n\(hourly)/hour while running · \(storageText)\nThe primary VM starts automatically after creation."
        cell.textLabel?.font = UIFont.preferredFont(forTextStyle: .subheadline)
        cell.textLabel?.adjustsFontForContentSizeCategory = true
        cell.accessibilityLabel = "Summary. \(cell.textLabel?.text ?? "")"
    }

    private func render() {
        guard isViewLoaded else { return }
        let createItem = navigationItem.rightBarButtonItem
        createItem?.isEnabled = viewModel.isFormValid
        if viewModel.isSubmitting {
            activityIndicator.startAnimating()
            createItem?.customView = activityIndicator
        } else {
            activityIndicator.stopAnimating()
            createItem?.customView = nil
        }
        syncTextFields()
        // Reload only the sections without text fields so typing keeps the keyboard up.
        tableView.reloadSections(IndexSet([Section.option.rawValue, Section.summary.rawValue]), with: .none)
        configureFooter()
        if let error = viewModel.errorMessage ?? viewModel.fieldErrorMessage ?? viewModel.nameErrorMessage ?? viewModel.volumeErrorMessage {
            navigationItem.prompt = error
        } else if case .loading = viewModel.catalogState {
            navigationItem.prompt = "Loading options…"
        } else if case let .error(message) = viewModel.catalogState {
            navigationItem.prompt = "Couldn't load the available options. \(message)"
        } else if let selections = viewModel.selections, !selections.available {
            navigationItem.prompt = selections.unavailableReason ?? "You can't create workspaces right now."
        } else if let notice = viewModel.noticeMessage {
            navigationItem.prompt = notice
        } else {
            navigationItem.prompt = nil
        }
    }

    private func configureFooter() {
        let showsRetry: Bool
        let message: String?
        switch viewModel.catalogState {
        case .loading:
            showsRetry = false
            message = "Loading options…"
        case let .error(error):
            showsRetry = true
            message = "Couldn't load the available options. \(error)"
        case let .ready(selections):
            showsRetry = selections.available && selections.options.isEmpty
            if !selections.available {
                message = selections.unavailableReason ?? "You can't create workspaces right now."
            } else if selections.options.isEmpty {
                message = selections.missingConfiguration
                    ?? "No approved setup is available for new workspaces."
            } else {
                message = nil
            }
        }
        guard let message else {
            tableView.tableFooterView = UIView(frame: .zero)
            return
        }
        let footer = UIView()
        footer.translatesAutoresizingMaskIntoConstraints = false
        let stack = UIStackView()
        stack.axis = .vertical
        stack.spacing = 8
        stack.alignment = .leading
        stack.translatesAutoresizingMaskIntoConstraints = false
        let label = UILabel()
        label.text = message
        label.numberOfLines = 0
        label.adjustsFontForContentSizeCategory = true
        label.font = UIFont.preferredFont(forTextStyle: .footnote)
        label.textColor = .secondaryLabel
        stack.addArrangedSubview(label)
        if showsRetry {
            let retry = UIButton(type: .system)
            retry.setTitle("Retry", for: .normal)
            retry.addAction(UIAction { [weak self] _ in
                Task { await self?.viewModel.loadSelections() }
            }, for: .touchUpInside)
            stack.addArrangedSubview(retry)
        }
        footer.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: footer.layoutMarginsGuide.leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: footer.layoutMarginsGuide.trailingAnchor),
            stack.topAnchor.constraint(equalTo: footer.layoutMarginsGuide.topAnchor, constant: 12),
            stack.bottomAnchor.constraint(equalTo: footer.layoutMarginsGuide.bottomAnchor, constant: 12),
        ])
        let width = tableView.bounds.width
        footer.frame = CGRect(x: 0, y: 0, width: width, height: 1)
        footer.setNeedsLayout()
        footer.layoutIfNeeded()
        footer.frame.size.height = stack.systemLayoutSizeFitting(
            CGSize(width: max(0, width - 32), height: UIView.layoutFittingCompressedSize.height),
            withHorizontalFittingPriority: .required,
            verticalFittingPriority: .fittingSizeLevel).height + 24
        tableView.tableFooterView = footer
    }

    private func submit() async {
        _ = await viewModel.create()
    }

    private func cancel() {
        viewModel.cancel()
    }

    @objc private func nameChanged() { viewModel.setName(nameField.text ?? "") }
    @objc private func storageChanged() { viewModel.setVolumeSizeText(storageField.text ?? "") }

    private func optionLabel(_ option: WorkspaceSelectionOption) -> String {
        let size = "\(option.profile) · \(option.cpuCount) vCPU · \(option.memoryGiB) GB RAM"
        let hourly = "\(Self.price(option.computeHourlyRate, currency: viewModel.selections?.currency))/hour while running"
        return "\(size) · \(option.planName) (\(option.region)) · \(hourly) · \(option.imageName)"
    }

    private static func price(_ value: Decimal, currency: String?) -> String {
        let formatter = NumberFormatter()
        formatter.numberStyle = .currency
        formatter.currencyCode = currency ?? "USD"
        formatter.maximumFractionDigits = 2
        formatter.minimumFractionDigits = 2
        return formatter.string(from: value as NSDecimalNumber) ?? "\(value)"
    }
}
