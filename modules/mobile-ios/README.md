# Municode iOS

Native iOS client for Municode Workspaces, written in Swift 6 and UIKit for iOS 26 (Liquid Glass). The behavior
and API contract are specified in [`docs/mobile-app-spec.md`](../../docs/mobile-app-spec.md). Work is tracked in
[#145](https://github.com/muniperez/municode/issues/145).

## Layout

| Path | Target | Contents |
| :--- | :--- | :--- |
| `MunicodeCore/` | `MunicodeCore` | `Models/` (wire models, status logic, polling policy, launch URL validator), `Protocols/`, `Mocks/`, `Network/`, `Instances/` |
| `MunicodeUI/` | `MunicodeUI` | Theme, Liquid Glass components, formatters |
| `MunicodeFeatures/` | `MunicodeFeatures` | `InstancesSheet/`, `WorkspacesList/`, `CreateWorkspace/`, `WorkspaceDetail/`, `T3Connect/` |
| `MunicodeApp/Sources/` | `MunicodeApp` | `AppDelegate`, `SceneDelegate`, `RootCoordinator`, dependency wiring |
| `MunicodeApp/Host/` | Xcode app `Municode` | `main.swift` and `Info.plist` for the installable app |
| `Tests/` | test targets | One Swift Testing target per module, plus app integration tests |

`Package.swift` defines the libraries and tests. `project.yml` is an [XcodeGen](https://github.com/yonaskolb/XcodeGen)
spec for the app host that depends on the package. The generated `Municode.xcodeproj` is not committed.

## Requirements

- macOS with Xcode 26 or later (iOS 26 SDK, Swift 6.2 toolchain)
- XcodeGen (`brew install xcodegen`) to build the app host

## Build and test

Run these commands from `modules/mobile-ios`.

```sh
# Unit and integration tests for every module on an iOS simulator
xcodebuild test -scheme MunicodeKit-Package \
  -destination 'platform=iOS Simulator,name=iPhone 17' \
  -skipPackagePluginValidation

# Generate and build the app
xcodegen generate
xcodebuild build -project Municode.xcodeproj -scheme Municode \
  -destination 'platform=iOS Simulator,name=iPhone 17'
```

Use any installed iOS 26 simulator name in `-destination`. To run on a device, open `Municode.xcodeproj`, select a
development team for the `Municode` target, and run.

## Conventions

- Swift 6 language mode with complete strict-concurrency checking and `ExistentialAny`. View controllers and view
  models are `@MainActor`; services are `Sendable` actors or immutable types.
- Features depend only on `MunicodeCore` protocols and `MunicodeUI`. Live implementations are injected by
  `MunicodeApp`. Tests use the deterministic doubles in `MunicodeCore/Mocks`.
- `MunicodeFeatures` is one target. Prefix feature types with the feature name to avoid collisions.
- Never log bearer tokens or the `code` query value of a launch URL.
- Status labels, startup stages, and polling cadence come from `WorkspaceStatus` and `AdaptivePollingPolicy`,
  which mirror `modules/dashboard`. Change them together with the dashboard.
