// SPDX-License-Identifier: MPL-2.0

import UIKit

@MainActor
public enum MunicodeNavigationStyle {
    public static func apply(to navigationController: UINavigationController) {
        navigationController.navigationBar.prefersLargeTitles = true
    }
}
