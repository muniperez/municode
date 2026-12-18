// swift-tools-version: 6.2
// SPDX-License-Identifier: MPL-2.0

import PackageDescription

// Swift 6 language mode enforces complete strict-concurrency checking for every target.
let strictConcurrency: [SwiftSetting] = [
    .enableUpcomingFeature("ExistentialAny"),
]

let package = Package(
    name: "MunicodeKit",
    defaultLocalization: "en",
    platforms: [.iOS(.v26)],
    products: [
        .library(name: "MunicodeCore", targets: ["MunicodeCore"]),
        .library(name: "MunicodeUI", targets: ["MunicodeUI"]),
        .library(name: "MunicodeFeatures", targets: ["MunicodeFeatures"]),
        .library(name: "MunicodeApp", targets: ["MunicodeApp"]),
    ],
    targets: [
        .target(name: "MunicodeCore", path: "MunicodeCore", swiftSettings: strictConcurrency),
        .target(name: "MunicodeUI", dependencies: ["MunicodeCore"], path: "MunicodeUI", swiftSettings: strictConcurrency),
        .target(
            name: "MunicodeFeatures", dependencies: ["MunicodeCore", "MunicodeUI"], path: "MunicodeFeatures",
            swiftSettings: strictConcurrency),
        .target(
            name: "MunicodeApp", dependencies: ["MunicodeCore", "MunicodeUI", "MunicodeFeatures"],
            path: "MunicodeApp/Sources", swiftSettings: strictConcurrency),
        .testTarget(
            name: "MunicodeCoreTests", dependencies: ["MunicodeCore"], path: "Tests/MunicodeCoreTests",
            resources: [.copy("Fixtures")], swiftSettings: strictConcurrency),
        .testTarget(
            name: "MunicodeUITests", dependencies: ["MunicodeCore", "MunicodeUI"], path: "Tests/MunicodeUITests",
            swiftSettings: strictConcurrency),
        .testTarget(
            name: "MunicodeFeaturesTests", dependencies: ["MunicodeCore", "MunicodeUI", "MunicodeFeatures"],
            path: "Tests/MunicodeFeaturesTests", swiftSettings: strictConcurrency),
        .testTarget(
            name: "MunicodeAppIntegrationTests",
            dependencies: ["MunicodeCore", "MunicodeUI", "MunicodeFeatures", "MunicodeApp"],
            path: "Tests/MunicodeAppIntegrationTests", swiftSettings: strictConcurrency),
    ],
    swiftLanguageModes: [.v6]
)
