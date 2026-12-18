// SPDX-License-Identifier: MPL-2.0

#if canImport(UIKit)
import MunicodeCore
import UIKit

@MainActor
public final class WorkspacesListViewController: UIViewController, UISearchResultsUpdating {
    private enum Section: Hashable {
        case main
    }

    private final class WorkspaceCell: UICollectionViewListCell {
        private let titleLabel = UILabel()
        private let badgeLabel = UILabel()
        private let metadataLabel = UILabel()
        private let ephemeralLabel = UILabel()
        private let storageLabel = UILabel()

        override init(frame: CGRect) {
            super.init(frame: frame)
            build()
        }

        required init?(coder: NSCoder) {
            super.init(coder: coder)
            build()
        }

        func configure(with workspace: DevelopmentWorkspace) {
            titleLabel.text = workspace.name
            let state = WorkspaceStatus.primaryState(workspace)
            badgeLabel.text = state.label
            applyBadgeColor(state.value)
            metadataLabel.text = [
                workspace.profile,
                workspace.sku,
                workspace.region,
                "\(workspace.volumeSizeGb) GB",
            ].joined(separator: " · ")

            let ephemeral = WorkspaceStatus.ephemeralVms(workspace)
            ephemeralLabel.isHidden = ephemeral.isEmpty
            ephemeralLabel.text = ephemeral.isEmpty ? nil : WorkspaceStatus.ephemeralSummary(workspace).label

            var storageParts: [String] = []
            if let volumeStatus = workspace.volumeStatus {
                storageParts.append("Storage: \(Self.display(volumeStatus))")
            }
            if workspace.estimatedMonthlyStorage > 0,
               let price = Self.currency(workspace.estimatedMonthlyStorage, code: workspace.currency) {
                storageParts.append("\(price)/month")
            }
            storageLabel.isHidden = storageParts.isEmpty
            storageLabel.text = storageParts.joined(separator: " · ")
            accessibilityLabel = [workspace.name, state.label, metadataLabel.text, ephemeralLabel.text, storageLabel.text]
                .compactMap { $0 }.joined(separator: ", ")
        }

        private func build() {
            titleLabel.font = .preferredFont(forTextStyle: .headline)
            titleLabel.adjustsFontForContentSizeCategory = true
            titleLabel.numberOfLines = 0

            badgeLabel.font = .preferredFont(forTextStyle: .caption1)
            badgeLabel.adjustsFontForContentSizeCategory = true
            badgeLabel.layer.cornerRadius = 7
            badgeLabel.layer.masksToBounds = true
            badgeLabel.textAlignment = .center
            badgeLabel.setContentCompressionResistancePriority(.required, for: .horizontal)

            [metadataLabel, ephemeralLabel, storageLabel].forEach {
                $0.font = .preferredFont(forTextStyle: .subheadline)
                $0.adjustsFontForContentSizeCategory = true
                $0.textColor = .secondaryLabel
                $0.numberOfLines = 0
            }

            let heading = UIStackView(arrangedSubviews: [titleLabel, badgeLabel])
            heading.axis = .horizontal
            heading.alignment = .center
            heading.spacing = 12

            let stack = UIStackView(arrangedSubviews: [heading, metadataLabel, ephemeralLabel, storageLabel])
            stack.axis = .vertical
            stack.spacing = 5
            stack.translatesAutoresizingMaskIntoConstraints = false
            contentView.addSubview(stack)
            NSLayoutConstraint.activate([
                stack.leadingAnchor.constraint(equalTo: contentView.layoutMarginsGuide.leadingAnchor),
                stack.trailingAnchor.constraint(equalTo: contentView.layoutMarginsGuide.trailingAnchor),
                stack.topAnchor.constraint(equalTo: contentView.layoutMarginsGuide.topAnchor),
                stack.bottomAnchor.constraint(equalTo: contentView.layoutMarginsGuide.bottomAnchor),
            ])
            accessories = [.disclosureIndicator()]
        }

        private func applyBadgeColor(_ state: PhaseCategory) {
            switch state {
            case .ready:
                badgeLabel.textColor = .systemGreen
                badgeLabel.backgroundColor = .systemGreen.withAlphaComponent(0.14)
            case .attention:
                badgeLabel.textColor = .systemOrange
                badgeLabel.backgroundColor = .systemOrange.withAlphaComponent(0.14)
            case .starting, .stopping:
                badgeLabel.textColor = .systemBlue
                badgeLabel.backgroundColor = .systemBlue.withAlphaComponent(0.14)
            case .stopped, .unavailable:
                badgeLabel.textColor = .secondaryLabel
                badgeLabel.backgroundColor = .tertiarySystemFill
            }
        }

        private static func display(_ value: String) -> String {
            value.replacingOccurrences(of: "_", with: " ").capitalized
        }

        private static func currency(_ value: Decimal, code: String) -> String? {
            let formatter = NumberFormatter()
            formatter.numberStyle = .currency
            formatter.currencyCode = code
            return formatter.string(from: NSDecimalNumber(decimal: value))
        }
    }

    private let viewModel: WorkspacesListViewModel
    private weak var routing: (any WorkspacesListRouting)?
    private var dataSource: UICollectionViewDiffableDataSource<Section, String>?

    private lazy var collectionView: UICollectionView = {
        var configuration = UICollectionLayoutListConfiguration(appearance: .insetGrouped)
        configuration.trailingSwipeActionsConfigurationProvider = { [weak self] indexPath in
            self?.swipeActions(at: indexPath)
        }
        let layout = UICollectionViewCompositionalLayout.list(using: configuration)
        let view = UICollectionView(frame: .zero, collectionViewLayout: layout)
        view.translatesAutoresizingMaskIntoConstraints = false
        view.delegate = self
        view.register(WorkspaceCell.self, forCellWithReuseIdentifier: "workspace")
        view.refreshControl = refreshControl
        return view
    }()

    private lazy var refreshControl: UIRefreshControl = {
        let control = UIRefreshControl()
        control.addTarget(self, action: #selector(refreshRequested), for: .valueChanged)
        return control
    }()

    private let searchController = UISearchController(searchResultsController: nil)
    private lazy var instanceButton: UIButton = {
        var configuration = UIButton.Configuration.glass()
        configuration.cornerStyle = .capsule
        configuration.title = "\(viewModel.session?.instance.displayHost ?? "Instances") ▾"
        let button = UIButton(configuration: configuration)
        button.addTarget(self, action: #selector(instancesRequested), for: .touchUpInside)
        return button
    }()

    private lazy var createButton: UIButton = {
        var configuration = UIButton.Configuration.glass()
        configuration.cornerStyle = .capsule
        configuration.image = UIImage(systemName: "plus")
        let button = UIButton(configuration: configuration)
        button.accessibilityLabel = "Create workspace"
        button.addTarget(self, action: #selector(createRequested), for: .touchUpInside)
        NSLayoutConstraint.activate([
            button.widthAnchor.constraint(equalToConstant: 44),
            button.heightAnchor.constraint(equalToConstant: 44),
        ])
        return button
    }()

    private lazy var filterButton = UIBarButtonItem(
        image: UIImage(systemName: "line.3.horizontal.decrease.circle"),
        primaryAction: nil,
        menu: filterMenu()
    )

    private let errorContainer = UIStackView()
    private let errorLabel = UILabel()
    private lazy var retryButton: UIButton = {
        var configuration = UIButton.Configuration.bordered()
        configuration.title = "Retry"
        let button = UIButton(configuration: configuration)
        button.addTarget(self, action: #selector(retryRequested), for: .touchUpInside)
        return button
    }()

    public init(viewModel: WorkspacesListViewModel, routing: any WorkspacesListRouting) {
        self.viewModel = viewModel
        self.routing = routing
        super.init(nibName: nil, bundle: nil)
        hidesBottomBarWhenPushed = true
    }

    public static func makeNavigationController(
        viewModel: WorkspacesListViewModel,
        routing: any WorkspacesListRouting
    ) -> UINavigationController {
        let controller = WorkspacesListViewController(viewModel: viewModel, routing: routing)
        let navigationController = UINavigationController(rootViewController: controller)
        navigationController.navigationBar.prefersLargeTitles = true
        return navigationController
    }

    required init?(coder: NSCoder) {
        nil
    }

    public override func viewDidLoad() {
        super.viewDidLoad()
        title = "Workspaces"
        view.backgroundColor = .systemGroupedBackground
        navigationItem.largeTitleDisplayMode = .always
        navigationController?.navigationBar.prefersLargeTitles = true
        configureNavigation()
        configureError()
        configureCollection()
        bind()
        render()
        Task { [weak self] in
            await self?.viewModel.load()
        }
    }

    public override func viewDidAppear(_ animated: Bool) {
        super.viewDidAppear(animated)
        viewModel.startPolling()
    }

    public override func viewWillDisappear(_ animated: Bool) {
        super.viewWillDisappear(animated)
        viewModel.stopPolling()
    }

    public func sceneDidBecomeActive() {
        viewModel.startPolling()
    }

    public func sceneWillResignActive() {
        viewModel.stopPolling()
    }

    public func updateSearchResults(for searchController: UISearchController) {
        viewModel.setSearchText(searchController.searchBar.text ?? "")
    }

    private func configureNavigation() {
        navigationItem.leftBarButtonItem = UIBarButtonItem(customView: instanceButton)
        createButton.isHidden = !viewModel.canWrite
        navigationItem.rightBarButtonItems = [UIBarButtonItem(customView: createButton), filterButton]

        searchController.obscuresBackgroundDuringPresentation = false
        searchController.searchResultsUpdater = self
        searchController.searchBar.placeholder = "Search workspaces"
        navigationItem.searchController = searchController
        navigationItem.hidesSearchBarWhenScrolling = true
        definesPresentationContext = true
    }

    private func configureError() {
        errorContainer.axis = .horizontal
        errorContainer.alignment = .center
        errorContainer.spacing = 12
        errorContainer.isLayoutMarginsRelativeArrangement = true
        errorContainer.directionalLayoutMargins = NSDirectionalEdgeInsets(top: 10, leading: 20, bottom: 10, trailing: 20)
        errorContainer.translatesAutoresizingMaskIntoConstraints = false
        errorContainer.backgroundColor = .systemRed.withAlphaComponent(0.08)
        errorContainer.addArrangedSubview(errorLabel)
        errorContainer.addArrangedSubview(retryButton)

        errorLabel.font = .preferredFont(forTextStyle: .subheadline)
        errorLabel.adjustsFontForContentSizeCategory = true
        errorLabel.textColor = .systemRed
        errorLabel.numberOfLines = 0
        errorLabel.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
    }

    private func configureCollection() {
        let stack = UIStackView(arrangedSubviews: [errorContainer, collectionView])
        stack.axis = .vertical
        stack.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            stack.topAnchor.constraint(equalTo: view.topAnchor),
            stack.bottomAnchor.constraint(equalTo: view.bottomAnchor),
        ])

        dataSource = UICollectionViewDiffableDataSource<Section, String>(collectionView: collectionView) {
            [weak self] collectionView, indexPath, id in
            let dequeued = collectionView.dequeueReusableCell(withReuseIdentifier: "workspace", for: indexPath)
            guard let self,
                  let workspace = self.viewModel.filteredWorkspaces.first(where: { $0.id == id }),
                  let cell = dequeued as? WorkspaceCell else {
                return dequeued
            }
            cell.configure(with: workspace)
            return cell
        }
    }

    private func bind() {
        viewModel.onChange = { [weak self] in
            self?.render()
        }
    }

    private func render() {
        errorContainer.isHidden = viewModel.errorMessage == nil
        errorLabel.text = viewModel.errorMessage
        if !viewModel.isLoading {
            refreshControl.endRefreshing()
        }
        createButton.isHidden = !viewModel.canWrite
        filterButton.menu = filterMenu()

        var snapshot = NSDiffableDataSourceSnapshot<Section, String>()
        snapshot.appendSections([.main])
        snapshot.appendItems(viewModel.filteredWorkspaces.map(\.id))
        dataSource?.apply(snapshot, animatingDifferences: view.window != nil)
        applyUnavailableConfiguration()
    }

    private func applyUnavailableConfiguration() {
        guard viewModel.errorMessage == nil else {
            contentUnavailableConfiguration = nil
            return
        }
        guard !viewModel.isLoading else {
            var configuration = UIContentUnavailableConfiguration.loading()
            configuration.text = "Loading workspaces"
            contentUnavailableConfiguration = configuration
            return
        }
        guard viewModel.filteredWorkspaces.isEmpty else {
            contentUnavailableConfiguration = nil
            return
        }

        if viewModel.session == nil {
            var configuration = UIContentUnavailableConfiguration.empty()
            configuration.image = UIImage(systemName: "server.rack")
            configuration.text = "Add a Municode instance"
            configuration.secondaryText = "Connect an instance to view its workspaces."
            configuration.button = .filled()
            configuration.button.title = "Add instance"
            configuration.buttonProperties.primaryAction = UIAction { [weak self] _ in
                self?.routing?.workspacesListDidRequestAddInstance()
            }
            contentUnavailableConfiguration = configuration
        } else if !viewModel.searchText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                    || viewModel.primaryFilter != nil
                    || viewModel.ephemeralFilter != nil {
            var configuration = UIContentUnavailableConfiguration.search()
            configuration.text = "No matching workspaces"
            configuration.secondaryText = "Adjust search or Filter & Sort to find a workspace."
            contentUnavailableConfiguration = configuration
        } else {
            var configuration = UIContentUnavailableConfiguration.empty()
            configuration.image = UIImage(systemName: "terminal")
            configuration.text = "No workspaces yet"
            configuration.secondaryText = viewModel.canWrite
                ? "Create a workspace to get started."
                : "Ask an organization administrator to create one."
            if viewModel.canWrite {
                configuration.button = .filled()
                configuration.button.title = "Create workspace"
                configuration.buttonProperties.primaryAction = UIAction { [weak self] _ in
                    self?.routing?.workspacesListDidRequestCreateWorkspace()
                }
            }
            contentUnavailableConfiguration = configuration
        }
    }

    private func filterMenu() -> UIMenu {
        var primaryActions = [
            UIAction(title: "All", state: viewModel.primaryFilter == nil ? .on : .off) { [weak self] _ in
                self?.viewModel.setPrimaryFilter(nil)
            }
        ]
        primaryActions.append(contentsOf: WorkspacesListPrimaryFilter.allCases.map { value in
            UIAction(title: value.label, state: viewModel.primaryFilter == value ? .on : .off) { [weak self] _ in
                self?.viewModel.setPrimaryFilter(value)
            }
        })

        var ephemeralActions = [
            UIAction(title: "All", state: viewModel.ephemeralFilter == nil ? .on : .off) { [weak self] _ in
                self?.viewModel.setEphemeralFilter(nil)
            }
        ]
        ephemeralActions.append(contentsOf: WorkspacesListEphemeralFilter.allCases.map { value in
            UIAction(title: value.label, state: viewModel.ephemeralFilter == value ? .on : .off) { [weak self] _ in
                self?.viewModel.setEphemeralFilter(value)
            }
        })

        let sorts = WorkspacesListSort.allCases.map { value in
            UIAction(title: value.label, state: viewModel.sort == value ? .on : .off) { [weak self] _ in
                self?.viewModel.setSort(value)
            }
        }
        let directions = WorkspacesListSortDirection.allCases.map { value in
            UIAction(title: value.label, state: viewModel.sortDirection == value ? .on : .off) { [weak self] _ in
                self?.viewModel.setSortDirection(value)
            }
        }
        return UIMenu(children: [
            UIMenu(title: "Primary VM state", children: primaryActions),
            UIMenu(title: "Temporary VMs", children: ephemeralActions),
            UIMenu(title: "Sort by", options: .displayInline, children: sorts),
            UIMenu(title: "Direction", options: .displayInline, children: directions),
        ])
    }

    private func swipeActions(at indexPath: IndexPath) -> UISwipeActionsConfiguration? {
        guard viewModel.canWrite,
              let id = dataSource?.itemIdentifier(for: indexPath),
              let workspace = viewModel.workspaces.first(where: { $0.id == id }) else {
            return nil
        }
        let action = viewModel.quickAction(for: workspace)
        let contextual = UIContextualAction(style: .normal, title: action == .start ? "Start" : "Stop") {
            [weak self] _, _, completion in
            completion(true)
            Task { [weak self] in
                await self?.viewModel.performWorkspaceAction(action, workspaceID: workspace.id)
            }
        }
        contextual.backgroundColor = action == .start ? .systemGreen : .systemOrange
        return UISwipeActionsConfiguration(actions: [contextual])
    }

    @objc private func refreshRequested() {
        Task { [weak self] in
            await self?.viewModel.refresh()
        }
    }

    @objc private func retryRequested() {
        Task { [weak self] in
            await self?.viewModel.refresh()
        }
    }

    @objc private func instancesRequested() {
        routing?.workspacesListDidRequestInstances()
    }

    @objc private func createRequested() {
        routing?.workspacesListDidRequestCreateWorkspace()
    }
}

extension WorkspacesListViewController: UICollectionViewDelegate {
    public func collectionView(_ collectionView: UICollectionView, didSelectItemAt indexPath: IndexPath) {
        collectionView.deselectItem(at: indexPath, animated: true)
        guard let id = dataSource?.itemIdentifier(for: indexPath),
              let workspace = viewModel.workspaces.first(where: { $0.id == id }) else {
            return
        }
        routing?.workspacesListDidSelect(workspace)
    }
}
#endif
