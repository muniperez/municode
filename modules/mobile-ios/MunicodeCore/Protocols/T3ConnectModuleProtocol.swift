// SPDX-License-Identifier: MPL-2.0

#if canImport(UIKit)
import UIKit

/// Card that the Workspace Detail screen mounts in its T3 Connect slot without knowing its internals.
@MainActor
public protocol T3ConnectCardViewProtocol: UIView {
    func update(session: ActiveSession, workspace: DevelopmentWorkspace)
}

/// Builds the T3 Connect card. Implemented by `T3ConnectHandoffService`.
///
/// `service: "connect"` launches require a dashboard browser session (`CanManageConnectAsync` rejects API
/// keys), so the card opens `<consoleBaseURL>/workspaces/<workspaceId>` in the browser and calls
/// `onRefreshNeeded` after the browser is dismissed.
@MainActor
public protocol T3ConnectModuleProtocol: AnyObject {
    func makeCardView(
        session: ActiveSession, workspace: DevelopmentWorkspace,
        onRefreshNeeded: @escaping @MainActor @Sendable () -> Void
    ) -> any T3ConnectCardViewProtocol
}
#endif
