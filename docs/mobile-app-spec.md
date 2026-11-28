# Municode Mobile App Specification (iOS & Android)

This specification defines the native **iOS (Swift + UIKit)** and **Android (Kotlin + Material 3 Expressive)** mobile clients for Municode Workspaces. Every capability, endpoint, wire value, and auth constraint is grounded strictly in the existing control plane (`Municode.Api`, `Municode.Common`, `Municode.Gateway`, `Municode.Cli`, `modules/dashboard`, and `templates/development-workspaces/t3_connect.py`).

Implementation is tracked in [iOS #145](https://github.com/muniperez/municode/issues/145) and [Android #146](https://github.com/muniperez/municode/issues/146).

The workspace creation flow must use the server's current storage contract. The volume size and pricing described below apply to volume-backed workspaces. Track local-disk defaults and optional external volumes in [#217](https://github.com/muniperez/municode/issues/217).

## 1. Scope & Non-Goals

### In Scope
1. **Multi-Instance Configuration:** Add, switch, and remove one or more self-hosted Municode installations (`console` or `api` HTTPS origin), with per-instance isolated credential storage.
2. **Workspaces Overview:** List workspaces for the active instance/organization with search, filters, sorting, pull-to-refresh, quick Start/Stop, and foreground adaptive polling.
3. **Create Workspace:** Load operator-admitted selections (`GET /api/development-workspaces/selections`), configure name, size/location, and storage (`10`–`10,000 GB`, default `20`), display cost estimates, and create with a persisted UUID `idempotencyKey` (`startPrimaryVm: true`).
4. **Workspace Detail & VM Lifecycle:** Inspect and control the primary VM and any temporary (ephemeral) Git-backed VMs — startup stage progression, latest resource usage (`CPU`, `RAM`, `Disk` in `GiB`/`MiB`) and last-hour resource history, Start, Stop, Stop All, Cancel Idle Stop, Idle Timeout / Keep Running, Resize Next Start, Launch Temporary VM, Discard Temporary VM, and Permanent Workspace Deletion.
5. **T3 & T3 Connect:**
   - Launch T3 web app (`service: "t3"`) on any running, ready VM via `SFSafariViewController` (iOS) / Chrome Custom Tabs (Android).
   - Access **T3 Connect** account linking (`service: "connect"`) on a running, ready primary VM via browser handoff to `<consoleBaseUrl>/workspaces/<workspaceId>` in `SFSafariViewController` / Chrome Custom Tabs (respecting the backend's browser-session requirement).

### Explicit Non-Goals (Not Supported by Current Backend)
- No push notifications (no APNs/FCM registration or webhooks in `Municode.Api`).
- No WebSocket/SSE workspace status stream (status uses polling only).
- No native SSH/terminal client (Municode exposes gateway-authenticated T3 and T3 Connect only).
- No live CPU/RAM resize (API schedules `nextImageId`/`nextProfile`/`nextPlanId` for next start).
- No provider account, plan, or GitHub App administration in v1.
- No bottom tab bar — the app has a single **Workspaces** root; instances open from the top-bar instance switcher pill/chip.

---

## 2. Repository Layout (Parallel-Agent Isolation)

Client mobile apps live beside `modules/dashboard`:

- **iOS (Swift + UIKit, iOS 26 Liquid Glass):** `modules/mobile-ios/`
  - `MunicodeCore/` — `Models/`, `Protocols/`, `Mocks/`, `Network/`, `Instances/`
  - `MunicodeUI/` — `Theme/`, `Components/`, `Formatters/`
  - `MunicodeFeatures/` — `InstancesSheet/`, `WorkspacesList/`, `CreateWorkspace/`, `WorkspaceDetail/`, `T3Connect/`
  - `MunicodeApp/` — AppDelegate, SceneDelegate, RootCoordinator, DI wiring
  - `Tests/` — Mirror unit tests per module
- **Android (Kotlin + Material 3 Expressive, minSdk 26 / targetSdk 36):** `modules/mobile-android/`
  - `core/model/` — Domain models, repository/client interfaces, mock fixtures
  - `core/network/` — OkHttp/Retrofit client, `kotlinx.serialization` DTOs, launch URL validator
  - `core/instances/` — Instance persistence, Keystore-encrypted token store, discovery, CLI device auth
  - `core/ui/` — Material 3 Expressive theme, shared components, formatters
  - `feature/instances/` — Instances `ModalBottomSheet` & Add Instance flow
  - `feature/workspaces/` — Root Workspaces list screen & adaptive polling
  - `feature/create/` — Create Workspace full-screen dialog/sheet
  - `feature/detail/` — Workspace Detail, Primary VM, Temporary VMs, Workspace Settings & Danger dialogs
  - `feature/t3connect/` — T3 launch & T3 Connect Chrome Custom Tabs handoff
  - `app/` — Application, MainActivity, NavHost, DI wiring

---

## 3. Platform Design Standards

### iOS — Swift + UIKit (iOS 26 Liquid Glass)
- Single `UINavigationController` (`prefersLargeTitles = true`) — **no `UITabBarController`**.
- Do **not** override `UINavigationBarAppearance` with custom opaque fills; use native iOS 26 **Liquid Glass** floating bar items (top-left instance switcher pill `console.example.com ▾`, circular `+`, back `‹`, `•••`) and automatic scroll-edge refraction.
- **No glass-on-glass:** Keep content surfaces crisp (`UICollectionView` `.insetGrouped` with concentric rounded corners); apply Liquid Glass only to functional chrome, floating bar buttons, modal sheet controls (`✕` / prominent tinted blue `✓`), and `UIButton.Configuration.glass()` / `.prominentGlass()` capsule buttons.
- Use `UISheetPresentationController` for Instances, Create Workspace, Launch Temporary VM, and Resize Next Start; `UIAlertController` for destructive confirmations; `SFSafariViewController` for browser sign-in, T3 launch, and T3 Connect handoff.
- Use SF Symbols and Dynamic Type throughout; support Light and Dark appearance natively.

### Android — Kotlin + Material 3 Expressive (Android 16)
- Single Workspaces root — **no bottom navigation bar**.
- Top App Bar with instance switcher pill chip (`console.example.com ▾`) opening `ModalBottomSheet` and overflow actions; single anchored squircle FAB (`Create workspace`) on Workspaces List.
- Use Material 3 Expressive connected button groups (`ButtonGroup` / split pill inner radii) for coupled VM actions (`Open T3` + `Stop`), rounded `22dp` cards, Material Symbols, `ModalBottomSheet` / full-screen dialogs for forms, `AlertDialog` for destructive confirmations, and AndroidX `CustomTabsIntent` for browser sign-in, T3 launch, and T3 Connect handoff.
- Support Dynamic Color / Light & Dark themes and foreground-only lifecycle polling (`repeatOnLifecycle(Lifecycle.State.STARTED)`).

---

## 4. Authoritative API & Data Contracts

All JSON payloads use camelCase (`JsonNamingPolicy.CamelCase` in `WorkspacesApiServiceCollectionExtensions.cs`). Error payloads follow:
```json
{ "error": { "code": "string", "message": "string", "details": [{ "field": "string", "message": "string" }] } }
```

### 4.1 Instance Discovery & Health
| Action | Request | Response / Behavior | Source |
| :--- | :--- | :--- | :--- |
| Console discovery | `GET <consoleUrl>/runtime-config.json` | `{ apiBaseUrl, sourceUrl, auth: { origin, capabilitiesUrl } }` | `packaging/bundle/Caddyfile` |
| Liveness / Readiness | `GET <apiUrl>/health/ready` | `200 { status: "ready" }` or `503` | `HealthController.cs` |
| Capabilities | `GET <apiUrl>/api/account/capabilities` | `{ password, google, passkey, emailRecovery, bootstrapState, keepSignedIn }`; `503 auth_unavailable` when auth is not configured. If `bootstrapState != "ready"`, block sign-in and instruct operator to complete setup on console. | `AccountController.cs` |

### 4.2 Authentication (Zero-Backend-Changes Path)
| Method | Endpoints | Constraints in Code |
| :--- | :--- | :--- |
| **CLI Device Login (Browser)** | `POST /api/cli-login-sessions` → `{ sessionId, loginUrl, status, expiresAt }` (10 min expiry). Open `loginUrl` in `SFSafariViewController` / `CustomTabsIntent`. Poll `POST /api/cli-login-sessions/{sessionId}/exchange` every 2s (`202 Accepted` while pending, `200 OK` `{ token, email, organization, scopes }` on approval). | Approving user must be org `Owner` or `Admin` (`CliLoginSessionsController.cs`). Mints single-org API key with scopes `["github:read", "workspaces:read", "workspaces:write", "plans:read"]`. |
| **Manual Scoped API Key** | `GET /api/me` with `Authorization: Bearer <token>` → `{ id, email: "api-key", displayName: "API key", organizations: [{ ..., role: "api_key" }] }`. The response does not include scopes. | Single-org scoped. Scopes are unknown for manual keys, so the client treats the key as write-capable until a mutation returns `403 forbidden`, then marks the instance read-only and hides/disables mutations. CLI login returns scopes up front. |

**Secret Storage:**
- iOS: Keychain (`kSecClassGenericPassword`, `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`) keyed by instance UUID; non-secret metadata in local store.
- Android: Android Keystore-backed encryption (Tink / `EncryptedSharedPreferences`) keyed by instance UUID; non-secret metadata in Room/DataStore.
- Never log Bearer tokens or launch URL `?code=` values.

### 4.3 Workspaces & VMs Endpoints
All endpoints require `Authorization: Bearer <token>` and `organizationId` query parameter (except `POST /api/development-workspaces` which carries `organizationId` in the JSON body).

| Operation | Method & Path | Request Body / Notes |
| :--- | :--- | :--- |
| List workspaces | `GET /api/development-workspaces?organizationId={orgId}` | Returns `DevelopmentWorkspace[]` including `vms[]`, `volumeStatus`, `estimatedMonthlyStorage`, `estimatedMonthlyCompute`, `currency`, `agents`, and latest `resources`. The list uses `ToStartupResponsesAsync`, so starting VMs include `startupStage` and `startupOperationStatus`. Mutation responses use `ToResponse` and leave `startupStage` null. |
| Get workspace detail | `GET /api/development-workspaces/{id}?organizationId={orgId}` | Returns `DevelopmentWorkspace` with `startupStage` populated on starting VMs (`ToDetailResponseAsync`). |
| Get selections | `GET /api/development-workspaces/selections?organizationId={orgId}[&workspaceId={wsId}]` | Returns `{ available, unavailableReason, options[], currency, volumeMonthlyRatePerGb }`. |
| Create workspace | `POST /api/development-workspaces` | `{ organizationId, name, imageId, profile, planId, volumeSizeGb, idempotencyKey, startPrimaryVm: true, idleTimeoutMinutes?, keepRunning? }`. Validations: `name` 1–128 non-control chars, `volumeSizeGb` integer 10–10000. Persist `idempotencyKey` per payload until accepted. |
| Start / Stop / Stop All / Cancel Idle Stop | `POST /api/development-workspaces/{id}/{start\|stop\|stop-all\|cancel-idle-stop}?organizationId={orgId}` | Empty body. Returns updated `DevelopmentWorkspace`. |
| Update idle timeout | `PUT /api/development-workspaces/{id}/idle-timeout?organizationId={orgId}` | `{ idleTimeoutMinutes: int? (1..10080), keepRunning: bool }`. |
| Permanent delete | `DELETE /api/development-workspaces/{id}?organizationId={orgId}&confirmPermanentDeletion=true` | Irreversible; requires typed workspace name confirmation. Returns `200` (`deleted`) or `202` (`deleting`). |
| Launch temporary VM | `POST /api/development-workspaces/{id}/vms/ephemeral?organizationId={orgId}` | `{ imageId, profile, planId, repository, baseRef, baseCommit, pushAuthorized: true, acknowledgeIgnoredDataLoss: true, idempotencyKey, repositoryCredentialRef? }`. `repository` must be HTTPS (no userinfo/query/fragment/loopback), `baseCommit` 40-char hex SHA. |
| VM Start / Stop / Cancel Idle Stop | `POST /api/development-workspaces/{id}/vms/{vmId}/{start\|stop\|cancel-idle-stop}?organizationId={orgId}` | `{ generation: long }` (generation-fenced). Failed-start retry calls `stop` then `start` on the same `generation` (matching `WorkspaceVmCard.tsx`). |
| VM Resize Next Start | `POST /api/development-workspaces/{id}/vms/{vmId}/resize?organizationId={orgId}` | `{ generation, imageId, profile, planId }`. Never resizes live compute. |
| VM Discard (ephemeral) | `POST /api/development-workspaces/{id}/vms/{vmId}/discard?organizationId={orgId}` | `{ generation, discardLocalData: true, acknowledgeIgnoredDataLoss: true }`. Only for ephemeral VMs; requires explicit typed confirmation `discard {vmId} {generation}`. |
| VM Resource History | `GET /api/development-workspaces/{id}/vms/{vmId}/resource-history?organizationId={orgId}` | Last 60 1-minute samples (`DevelopmentWorkspaceVmResourceHistory`); never contacts VM. |
| Gateway Launch (T3) | `POST /api/development-workspaces/{id}/vms/{vmId}/launch?organizationId={orgId}` | `{ generation, service: "t3" }` → `{ url, expiresAt }`. Validate `scheme == "https"`, non-empty host, no user/password, `expiresAt > now`. Open in `SFSafariViewController` / `CustomTabsIntent`. Never starts a stopped VM. Returns `503` with an empty body when the gateway is not configured and `409 { "error": "workspace_gateway_not_ready_or_authorized" }` (a string, not the standard error envelope) when the VM is not ready. |

**Contract verification against `main` (791230c):** The rows above were checked against the controllers and contracts on `main`. Additional fields the clients must tolerate: `storageLayout`, `lastCheckpointAt`, `checkpointStatus`, `lastBackupAt`, and `backupStatus` on workspaces, and `startupOperationStatus` on VMs. Resource history samples report used bytes (`memoryUsedBytes`, `workspaceDiskUsedBytes`). Maintenance mode returns `503 workspace_maintenance` with `Retry-After`. Optional retained volumes for primary workspaces (#217) are not on `main` yet, so `volumeSizeGb` is still required. Clients hide storage cost when `volumeMonthlyRatePerGb` is null and accept a null `volumeStatus`.

### 4.4 Exact Wire Enums & Labels (Matching `workspaceCollection.ts`, `WorkspaceVmStartup.tsx`, `WorkspaceVmResources.tsx`)
- **Primary / VM Phase mapping:**
  - `ready` (with `desiredState == "running"` and no `errorCode`) → **Running**
  - `stopped` → **Stopped**
  - `provisioning`, `attaching`, `bootstrapping`, `enrolling`, `starting` → **Starting**
  - `draining`, `deleting`, `stopping` → **Stopping**
  - `awaiting_git_save` → **Git save blocked**
  - `blocked`, `failed`, `recovering` (or non-null `errorCode`) → **Needs attention** (or **VM startup failed** when `desiredState == "running"` and `phase` in `["blocked", "failed"]`)
- **Startup stages (detail view only, `vm.startupStage`):**
  - `preparing_vm` ("Preparing VM") → `preparing_storage` ("Preparing storage", primary VM only) → `setting_up` ("Setting up VM") → `checking_readiness` ("Checking readiness") → `ready` ("Ready")
- **Volume status (`workspace.volumeStatus`):** `pending`, `creating`, `retained`, `attaching`, `mounted`, `deleting`, `deleted`, `unavailable`.
- **Git status (`vm.gitStatus`):** `not_applicable`, `base_verification_pending`, `awaiting_save`, `saved` (formatted by replacing `_` with space and capitalizing first letter).
- **Resource snapshot (`vm.resources`):** `state` is `current`, `stale`, `historical`, or `unsupported`. Display `cpu.utilizationPercent`, `memory.availableBytes` / `memory.totalBytes`, and `filesystems[].availableBytes` / `totalBytes` formatted in `B / KiB / MiB / GiB / TiB`.
- **Adaptive foreground polling (matching `WorkspacesModule.tsx`):**
  - When any VM is starting (`startAfterStop || starting`): poll every `3s` for the first `45s`, then every `10s` up to `180s` auto-refresh limit, then pause with manual refresh trigger.
  - Pause all polling when app enters background.

### 4.5 T3 Connect (Account Linking) Contract
- `POST /api/development-workspaces/{id}/vms/{vmId}/launch` with `service: "connect"` is restricted by `DevelopmentWorkspaceGatewayService.CanManageConnectAsync` to a **dashboard browser session** (`UserId != null && ApiKeyId == null`) belonging to the workspace creator or an org `Owner`, on a `running` + `ready` `primary` VM.
- **Mobile v1 implementation (zero backend changes):**
  - On Workspace Detail, show the **T3 Connect (Optional)** card for the primary VM, enabled only when `primary.phase == "ready" && primary.desiredState == "running" && primary.errorCode == null` and `consoleBaseUrl` is configured.
  - Tapping **Manage T3 Connect** opens `<consoleBaseUrl>/workspaces/<workspaceId>` in `SFSafariViewController` (iOS) / `CustomTabsIntent` (Android). The user's browser session authorizes `service: "connect"` and completes the 3-step `t3-connect.html` flow (`1. Approve account` → `2. Activate link` → `3. Ready to connect` / `Unlink T3 Connect`).
  - When the browser sheet dismisses, refresh workspace detail.

---

## 5. Parallel Agent Execution Plan

Both platforms execute independently in parallel, organized into 3 waves per platform with strict file-ownership boundaries:

- **Wave 0 (1 issue per platform — blocking prerequisite):** Project scaffold, build/test configuration, frozen domain models, client/store protocol interfaces, and deterministic mock fixtures.
- **Wave 1 (8 parallel issues per platform — zero overlapping files):**
  1. Core API Client, DTOs & Launch URL Validator
  2. Instance Store, Keychain/Keystore, Discovery & Auth
  3. Native UI Design System, Components & Formatters
  4. Instances Switcher & Add Instance Sheet
  5. Workspaces List Screen & Adaptive Polling
  6. Create Workspace Sheet
  7. Workspace Detail, Primary VM, Temporary VMs & Workspace Settings
  8. T3 Launch & T3 Connect Handoff Module
- **Wave 2 (1 issue per platform — integration):** Wire live implementations into App entry point, navigation flows, end-to-end verification, and CI build/test checks.
