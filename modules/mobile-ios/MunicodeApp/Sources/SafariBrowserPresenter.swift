// SPDX-License-Identifier: MPL-2.0

import MunicodeCore
import SafariServices
import UIKit

/// Live `BrowserPresenterProtocol` backed by `SFSafariViewController`, presented from the top-most view controller.
@MainActor
public final class SafariBrowserPresenter: NSObject, BrowserPresenterProtocol, SFSafariViewControllerDelegate,
    UIAdaptivePresentationControllerDelegate {
    private let rootProvider: @MainActor () -> UIViewController?
    private weak var presented: SFSafariViewController?
    private var onDismiss: (@MainActor @Sendable () -> Void)?

    public init(rootProvider: @escaping @MainActor () -> UIViewController?) {
        self.rootProvider = rootProvider
    }

    public func present(url: URL, onDismiss: (@MainActor @Sendable () -> Void)?) {
        finish()
        guard var top = rootProvider() else {
            onDismiss?()
            return
        }
        while let next = top.presentedViewController, !next.isBeingDismissed { top = next }
        let safari = SFSafariViewController(url: url)
        safari.delegate = self
        safari.dismissButtonStyle = .close
        safari.modalPresentationStyle = .pageSheet
        self.onDismiss = onDismiss
        presented = safari
        top.present(safari, animated: true)
        safari.presentationController?.delegate = self
    }

    public func dismiss() {
        guard let safari = presented else {
            finish()
            return
        }
        safari.dismiss(animated: true) { [weak self] in
            MainActor.assumeIsolated { self?.finish() }
        }
    }

    public nonisolated func safariViewControllerDidFinish(_ controller: SFSafariViewController) {
        MainActor.assumeIsolated { finish() }
    }

    /// Swipe-to-dismiss of the page sheet does not call `safariViewControllerDidFinish`.
    public nonisolated func presentationControllerDidDismiss(_ presentationController: UIPresentationController) {
        MainActor.assumeIsolated { finish() }
    }

    /// Runs the dismissal callback exactly once.
    private func finish() {
        presented = nil
        let callback = onDismiss
        onDismiss = nil
        callback?()
    }
}
