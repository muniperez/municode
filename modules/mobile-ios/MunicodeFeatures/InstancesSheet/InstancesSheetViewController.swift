// SPDX-License-Identifier: MPL-2.0

#if canImport(UIKit)
import MunicodeCore
import SafariServices
import UIKit

@MainActor
public final class InstancesSheetViewController: UIViewController {
    private enum Section: Hashable {
        case saved
        case add
    }

    private enum Item: Hashable {
        case instance(UUID)
        case empty
        case add
    }

    private let viewModel: InstancesSheetViewModel
    private weak var router: (any InstancesSheetRouting)?
    private var collectionView: UICollectionView!
    private var dataSource: UICollectionViewDiffableDataSource<Section, Item>!
    private var safariViewController: SFSafariViewController?
    private var browserDismissHandler: (@MainActor @Sendable () -> Void)?
    private var didNotifyClose = false

    public init(
        store: any InstanceStoreProtocol,
        discoveryService: any InstanceDiscoveryServiceProtocol,
        authCoordinator: any InstanceAuthCoordinatorProtocol,
        router: any InstancesSheetRouting
    ) {
        viewModel = InstancesSheetViewModel(
            store: store, discoveryService: discoveryService, authCoordinator: authCoordinator)
        self.router = router
        super.init(nibName: nil, bundle: nil)
        modalPresentationStyle = .pageSheet
    }

    public init(viewModel: InstancesSheetViewModel, router: any InstancesSheetRouting) {
        self.viewModel = viewModel
        self.router = router
        super.init(nibName: nil, bundle: nil)
        modalPresentationStyle = .pageSheet
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }

    public override func viewDidLoad() {
        super.viewDidLoad()
        title = "Instances"
        view.backgroundColor = .systemGroupedBackground
        navigationItem.rightBarButtonItem = UIBarButtonItem(
            barButtonSystemItem: .close, target: self, action: #selector(closeTapped))
        configureSheet()
        configureCollectionView()
        bindViewModel()
        Task { [weak self] in
            await self?.viewModel.load()
        }
    }

    public override func viewDidAppear(_ animated: Bool) {
        super.viewDidAppear(animated)
        presentationController?.delegate = self
    }

    private func configureSheet() {
        guard let sheet = sheetPresentationController else { return }
        sheet.detents = [.medium(), .large()]
        sheet.selectedDetentIdentifier = .medium
        sheet.prefersGrabberVisible = true
        sheet.prefersScrollingExpandsWhenScrolledToEdge = true
    }

    private func configureCollectionView() {
        var configuration = UICollectionLayoutListConfiguration(appearance: .insetGrouped)
        configuration.headerMode = .supplementary
        collectionView = UICollectionView(
            frame: .zero, collectionViewLayout: UICollectionViewCompositionalLayout.list(using: configuration))
        collectionView.translatesAutoresizingMaskIntoConstraints = false
        collectionView.backgroundColor = .systemGroupedBackground
        collectionView.delegate = self
        view.addSubview(collectionView)
        NSLayoutConstraint.activate([
            collectionView.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            collectionView.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            collectionView.topAnchor.constraint(equalTo: view.topAnchor),
            collectionView.bottomAnchor.constraint(equalTo: view.bottomAnchor),
        ])

        let savedRegistration = UICollectionView.CellRegistration<UICollectionViewListCell, UUID> {
            [weak self] cell, _, id in
            guard let self, let instance = viewModel.instances.first(where: { $0.id == id }) else { return }
            var content = UIListContentConfiguration.subtitleCell()
            content.text = instance.displayHost
            let apiHost = instance.apiBaseURL.host() ?? instance.apiBaseURL.absoluteString
            content.secondaryText = "API: \(apiHost)\nOrganization: \(instance.organization.name)"
            content.textProperties.font = .preferredFont(forTextStyle: .headline)
            content.secondaryTextProperties.font = .preferredFont(forTextStyle: .subheadline)
            content.secondaryTextProperties.numberOfLines = 2
            cell.contentConfiguration = content
            cell.accessories = id == viewModel.activeInstanceId ? [.checkmark()] : []
            cell.accessibilityLabel =
                "\(instance.displayHost), API \(apiHost), organization \(instance.organization.name)"
            cell.accessibilityValue = id == viewModel.activeInstanceId ? "Active instance" : nil
        }
        let emptyRegistration = UICollectionView.CellRegistration<UICollectionViewListCell, Void> {
            cell, _, _ in
            var content = UIListContentConfiguration.cell()
            content.text = "No saved instances"
            content.textProperties.color = .secondaryLabel
            content.textProperties.font = .preferredFont(forTextStyle: .body)
            cell.contentConfiguration = content
            cell.accessibilityTraits.insert(.staticText)
        }
        let addRegistration = UICollectionView.CellRegistration<InstancesSheetAddCell, Void> {
            [weak self] cell, _, _ in
            guard let self else { return }
            cell.configure(
                viewModel: viewModel,
                onURLChanged: { [weak self] text in self?.viewModel.updateURLText(text) },
                onContinue: { [weak self] in
                    Task { await self?.viewModel.discover() }
                },
                onBrowser: { [weak self] in
                    guard let self else { return }
                    if viewModel.isBrowserSigningIn {
                        viewModel.cancelBrowserSignIn()
                    } else {
                        Task { await viewModel.signInWithBrowser(browser: self) }
                    }
                },
                onAPIKeyMode: { [weak self] in self?.viewModel.selectAddMode(.apiKey) },
                onVerify: { [weak self] token in
                    Task { await self?.viewModel.signInWithAPIKey(token) }
                })
        }

        dataSource = UICollectionViewDiffableDataSource<Section, Item>(collectionView: collectionView) {
            collectionView, indexPath, item in
            switch item {
            case let .instance(id):
                return collectionView.dequeueConfiguredReusableCell(
                    using: savedRegistration, for: indexPath, item: id)
            case .empty:
                return collectionView.dequeueConfiguredReusableCell(
                    using: emptyRegistration, for: indexPath, item: ())
            case .add:
                return collectionView.dequeueConfiguredReusableCell(
                    using: addRegistration, for: indexPath, item: ())
            }
        }
        dataSource.supplementaryViewProvider = { [weak self] collectionView, kind, indexPath in
            let header = collectionView.dequeueReusableSupplementaryView(
                ofKind: kind, withReuseIdentifier: InstancesSheetHeaderView.reuseIdentifier, for: indexPath)
            guard let self, let header = header as? InstancesSheetHeaderView else { return header }
            let section = dataSource.snapshot().sectionIdentifiers[indexPath.section]
            header.title = section == .saved ? "Saved Instances" : "Add Instance"
            return header
        }
        collectionView.register(
            InstancesSheetHeaderView.self,
            forSupplementaryViewOfKind: UICollectionView.elementKindSectionHeader,
            withReuseIdentifier: InstancesSheetHeaderView.reuseIdentifier)
        applySnapshot(animated: false)
    }

    private func bindViewModel() {
        viewModel.onChange = { [weak self] in
            self?.applySnapshot(animated: true)
        }
        viewModel.onActiveInstanceChange = { [weak self] instance in
            self?.router?.instancesSheetDidChangeActiveInstance(instance)
        }
    }

    private func applySnapshot(animated: Bool) {
        var snapshot = NSDiffableDataSourceSnapshot<Section, Item>()
        snapshot.appendSections([.saved, .add])
        if viewModel.instances.isEmpty {
            snapshot.appendItems([.empty], toSection: .saved)
        } else {
            snapshot.appendItems(viewModel.instances.map { .instance($0.id) }, toSection: .saved)
        }
        snapshot.appendItems([.add], toSection: .add)
        dataSource.apply(snapshot, animatingDifferences: animated)
    }

    private func close() {
        viewModel.cancelBrowserSignIn()
        notifyClose()
        dismiss(animated: true)
    }

    @objc private func closeTapped() {
        close()
    }

    private func notifyClose() {
        guard !didNotifyClose else { return }
        didNotifyClose = true
        router?.instancesSheetDidClose()
    }

    private func confirmDelete(_ id: UUID) {
        guard let instance = viewModel.instances.first(where: { $0.id == id }) else { return }
        let alert = UIAlertController(
            title: "Remove \(instance.displayHost)?",
            message: "This removes the saved credentials for this instance from this device.",
            preferredStyle: .alert)
        alert.addAction(UIAlertAction(title: "Cancel", style: .cancel))
        alert.addAction(UIAlertAction(title: "Remove", style: .destructive) { [weak self] _ in
            Task { await self?.viewModel.delete(id) }
        })
        present(alert, animated: true)
    }
}

extension InstancesSheetViewController: UICollectionViewDelegate {
    public func collectionView(_ collectionView: UICollectionView, didSelectItemAt indexPath: IndexPath) {
        collectionView.deselectItem(at: indexPath, animated: true)
        guard case let .instance(id) = dataSource.itemIdentifier(for: indexPath) else { return }
        Task { await viewModel.setActive(id) }
    }

    public func collectionView(
        _ collectionView: UICollectionView,
        trailingSwipeActionsConfigurationForItemAt indexPath: IndexPath
    ) -> UISwipeActionsConfiguration? {
        guard case let .instance(id) = dataSource.itemIdentifier(for: indexPath) else { return nil }
        let remove = UIContextualAction(style: .destructive, title: "Remove") { [weak self] _, _, completion in
            self?.confirmDelete(id)
            completion(true)
        }
        remove.image = UIImage(systemName: "trash")
        let configuration = UISwipeActionsConfiguration(actions: [remove])
        configuration.performsFirstActionWithFullSwipe = false
        return configuration
    }
}

extension InstancesSheetViewController: BrowserPresenterProtocol, SFSafariViewControllerDelegate {
    public func present(url: URL, onDismiss: (@MainActor @Sendable () -> Void)?) {
        guard safariViewController == nil else { return }
        let safari = SFSafariViewController(url: url)
        safari.delegate = self
        safariViewController = safari
        browserDismissHandler = onDismiss
        present(safari, animated: true)
    }

    public func dismiss() {
        guard let safariViewController else { return }
        safariViewController.dismiss(animated: true)
        finishBrowserPresentation()
    }

    public func safariViewControllerDidFinish(_ controller: SFSafariViewController) {
        finishBrowserPresentation()
    }

    private func finishBrowserPresentation() {
        safariViewController = nil
        let handler = browserDismissHandler
        browserDismissHandler = nil
        handler?()
    }
}

extension InstancesSheetViewController: UIAdaptivePresentationControllerDelegate {
    public func presentationControllerDidDismiss(_ presentationController: UIPresentationController) {
        viewModel.cancelBrowserSignIn()
        notifyClose()
    }
}

private final class InstancesSheetHeaderView: UICollectionReusableView {
    static let reuseIdentifier = "InstancesSheetHeaderView"

    var title: String? {
        didSet { label.text = title }
    }

    private let label: UILabel = {
        let label = UILabel()
        label.translatesAutoresizingMaskIntoConstraints = false
        label.font = .preferredFont(forTextStyle: .headline)
        label.adjustsFontForContentSizeCategory = true
        label.textColor = .secondaryLabel
        return label
    }()

    override init(frame: CGRect) {
        super.init(frame: frame)
        addSubview(label)
        NSLayoutConstraint.activate([
            label.leadingAnchor.constraint(equalTo: readableContentGuide.leadingAnchor),
            label.trailingAnchor.constraint(lessThanOrEqualTo: readableContentGuide.trailingAnchor),
            label.topAnchor.constraint(equalTo: topAnchor, constant: 8),
            label.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -4),
        ])
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }
}

private final class InstancesSheetAddCell: UICollectionViewListCell {
    private let urlField = UITextField()
    private let continueButton = UIButton(type: .system)
    private let discoveredLabel = UILabel()
    private let browserButton = UIButton(type: .system)
    private let apiKeyButton = UIButton(type: .system)
    private let tokenField = UITextField()
    private let verifyButton = UIButton(type: .system)
    private let roleLabel = UILabel()
    private let progressLabel = UILabel()
    private let errorLabel = UILabel()
    private let stack = UIStackView()

    private var onURLChanged: ((String) -> Void)?
    private var onContinue: (() -> Void)?
    private var onBrowser: (() -> Void)?
    private var onAPIKeyMode: (() -> Void)?
    private var onVerify: ((String) -> Void)?

    override init(frame: CGRect) {
        super.init(frame: frame)
        configureViews()
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is unavailable")
    }

    func configure(
        viewModel: InstancesSheetViewModel,
        onURLChanged: @escaping (String) -> Void,
        onContinue: @escaping () -> Void,
        onBrowser: @escaping () -> Void,
        onAPIKeyMode: @escaping () -> Void,
        onVerify: @escaping (String) -> Void
    ) {
        self.onURLChanged = onURLChanged
        self.onContinue = onContinue
        self.onBrowser = onBrowser
        self.onAPIKeyMode = onAPIKeyMode
        self.onVerify = onVerify

        if urlField.text != viewModel.urlText {
            urlField.text = viewModel.urlText
        }
        continueButton.isEnabled = !viewModel.urlText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
            && !viewModel.isDiscovering && !viewModel.isSigningIn
        continueButton.configuration?.showsActivityIndicator = viewModel.isDiscovering
        continueButton.configuration?.title = viewModel.isDiscovering ? "Checking..." : "Continue"

        let discovered = viewModel.discoveredInstance
        if discovered == nil {
            tokenField.text = nil
        }
        discoveredLabel.isHidden = discovered == nil
        browserButton.isHidden = discovered == nil
        apiKeyButton.isHidden = discovered == nil
        roleLabel.isHidden = discovered == nil
        tokenField.isHidden = discovered == nil || viewModel.addMode != .apiKey
        verifyButton.isHidden = tokenField.isHidden
        progressLabel.isHidden = viewModel.cliLoginProgress == nil

        if let discovered {
            let host = discovered.apiBaseURL.host() ?? discovered.apiBaseURL.absoluteString
            discoveredLabel.text = "Ready to sign in to \(host)"
        }
        if viewModel.isBrowserSigningIn {
            browserButton.configuration?.title = "Cancel"
            browserButton.configuration?.image = UIImage(systemName: "xmark")
        } else {
            browserButton.configuration?.title = "Sign in via Browser"
            browserButton.configuration?.image = UIImage(systemName: "safari")
        }
        browserButton.isEnabled = !viewModel.isSigningIn || viewModel.isBrowserSigningIn
        apiKeyButton.isEnabled = !viewModel.isSigningIn
        tokenField.isEnabled = !viewModel.isSigningIn
        verifyButton.isEnabled = !viewModel.isSigningIn && !(tokenField.text ?? "").isEmpty
        verifyButton.configuration?.showsActivityIndicator =
            viewModel.isSigningIn && viewModel.addMode == .apiKey

        switch viewModel.cliLoginProgress {
        case .waitingForApproval:
            progressLabel.text = "Waiting for approval in the browser..."
        case .exchanging:
            progressLabel.text = "Finishing sign-in..."
        case nil:
            progressLabel.text = nil
        }
        errorLabel.text = viewModel.errorMessage
        errorLabel.isHidden = viewModel.errorMessage == nil
    }

    private func configureViews() {
        backgroundConfiguration = UIBackgroundConfiguration.listGroupedCell()

        urlField.borderStyle = .roundedRect
        urlField.placeholder = "https://console.example.com"
        urlField.keyboardType = .URL
        urlField.textContentType = .URL
        urlField.autocapitalizationType = .none
        urlField.autocorrectionType = .no
        urlField.clearButtonMode = .whileEditing
        urlField.returnKeyType = .continue
        urlField.accessibilityLabel = "Console or API URL"
        urlField.addTarget(self, action: #selector(urlDidChange), for: .editingChanged)

        var continueConfiguration = UIButton.Configuration.filled()
        continueConfiguration.title = "Continue"
        continueConfiguration.cornerStyle = .capsule
        continueButton.configuration = continueConfiguration
        continueButton.addTarget(self, action: #selector(continueTapped), for: .touchUpInside)

        discoveredLabel.font = .preferredFont(forTextStyle: .subheadline)
        discoveredLabel.adjustsFontForContentSizeCategory = true
        discoveredLabel.textColor = .secondaryLabel
        discoveredLabel.numberOfLines = 0

        var browserConfiguration = UIButton.Configuration.prominentGlass()
        browserConfiguration.title = "Sign in via Browser"
        browserConfiguration.image = UIImage(systemName: "safari")
        browserConfiguration.imagePadding = 8
        browserButton.configuration = browserConfiguration
        browserButton.addTarget(self, action: #selector(browserTapped), for: .touchUpInside)

        var apiKeyConfiguration = UIButton.Configuration.glass()
        apiKeyConfiguration.title = "Use API Key"
        apiKeyConfiguration.image = UIImage(systemName: "key")
        apiKeyConfiguration.imagePadding = 8
        apiKeyButton.configuration = apiKeyConfiguration
        apiKeyButton.addTarget(self, action: #selector(apiKeyTapped), for: .touchUpInside)

        tokenField.borderStyle = .roundedRect
        tokenField.placeholder = "API key"
        tokenField.isSecureTextEntry = true
        tokenField.textContentType = .password
        tokenField.autocapitalizationType = .none
        tokenField.autocorrectionType = .no
        tokenField.clearButtonMode = .whileEditing
        tokenField.accessibilityLabel = "API key"
        tokenField.addTarget(self, action: #selector(tokenDidChange), for: .editingChanged)

        var verifyConfiguration = UIButton.Configuration.filled()
        verifyConfiguration.title = "Verify"
        verifyConfiguration.cornerStyle = .capsule
        verifyButton.configuration = verifyConfiguration
        verifyButton.addTarget(self, action: #selector(verifyTapped), for: .touchUpInside)

        roleLabel.text = "Browser approval requires an organization Owner or Admin."
        roleLabel.font = .preferredFont(forTextStyle: .footnote)
        roleLabel.adjustsFontForContentSizeCategory = true
        roleLabel.textColor = .secondaryLabel
        roleLabel.numberOfLines = 0

        progressLabel.font = .preferredFont(forTextStyle: .footnote)
        progressLabel.adjustsFontForContentSizeCategory = true
        progressLabel.textColor = .secondaryLabel
        progressLabel.numberOfLines = 0
        progressLabel.accessibilityTraits.insert(.updatesFrequently)

        errorLabel.font = .preferredFont(forTextStyle: .footnote)
        errorLabel.adjustsFontForContentSizeCategory = true
        errorLabel.textColor = .systemRed
        errorLabel.numberOfLines = 0
        errorLabel.accessibilityTraits.insert(.staticText)

        stack.axis = .vertical
        stack.spacing = 12
        stack.translatesAutoresizingMaskIntoConstraints = false
        [
            urlField, continueButton, discoveredLabel, browserButton, apiKeyButton, tokenField, verifyButton,
            roleLabel, progressLabel, errorLabel,
        ].forEach(stack.addArrangedSubview)
        contentView.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: contentView.layoutMarginsGuide.leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: contentView.layoutMarginsGuide.trailingAnchor),
            stack.topAnchor.constraint(equalTo: contentView.topAnchor, constant: 16),
            stack.bottomAnchor.constraint(equalTo: contentView.bottomAnchor, constant: -16),
        ])
    }

    @objc private func urlDidChange() {
        onURLChanged?(urlField.text ?? "")
        continueButton.isEnabled = !(urlField.text ?? "").trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    @objc private func continueTapped() {
        onContinue?()
    }

    @objc private func browserTapped() {
        onBrowser?()
    }

    @objc private func apiKeyTapped() {
        onAPIKeyMode?()
    }

    @objc private func tokenDidChange() {
        verifyButton.isEnabled = !(tokenField.text ?? "").isEmpty
    }

    @objc private func verifyTapped() {
        onVerify?(tokenField.text ?? "")
    }
}
#endif
