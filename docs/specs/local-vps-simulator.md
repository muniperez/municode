# Local VPS simulator

Status: draft. Tracking issue:
[#358](https://github.com/muniperez/municode/issues/358). Integration PR:
[#357](https://github.com/muniperez/municode/pull/357).

Source: the Selfrun local VPS simulator,
[muniperez/selfrun#559](https://github.com/muniperez/selfrun/pull/559)
(branch `feat/vps-sim-local-e2e`, head `e49addb` when this spec was written).
Port the final merged Selfrun SHA and record it in each porting PR.

## Outcome

Run Municode end-to-end scenarios on disposable local Ubuntu VMs without a
provider account. The first target is Apple Silicon macOS with Lima 2.3.0 and
Apple Virtualization. Hetzner is the only emulated provider.

A developer can, from one clean checkout:

1. Start an isolated harness (Hetzner API emulator, Lima driver, runner VM,
   test DNS and a private ACME authority).
2. Build an exact local release (`scripts/delivery/build-release.sh --platform
   linux/arm64`) and a simulator-enabled CLI from the same SHA.
3. Seed it with `municode seed plan|apply|resume --bundle-dir <dir> --trust
   local-build` against the emulator, bootstrap the first owner and sign in.
4. Upgrade, roll back with a database restore and recover from an interrupted
   deploy with the native `municode deploy` commands.
5. Create, stop, start and delete a coding workspace on a simulator-only
   `linux/arm64` workspace path, including emulator loss during provisioning.
6. Remove every resource the run owns.

Results are local end-to-end evidence. They never qualify a provider, image or
release. Live-provider validation
([live seed validation](../setup/live-seed-validation.md)) remains required.

## Non-goals

- DigitalOcean or Vultr emulators.
- Provider power, snapshot or sleep/wake scenarios. Municode has no provider
  power or snapshot path; Selfrun's sleep/wake scenarios are not ported.
- Selfrun's `local_source.py`, `server_maintenance.py` and
  `--vps-simulator-ipv4`. Municode already builds local releases, deploys them
  natively and accepts a private management IPv4 in seed and install.
- Standalone `municode backup` / `municode restore` commands (D3).
- Persistent external workspace volumes in local e2e (D4).

## Decisions

| ID | Decision | Consequence |
| --- | --- | --- |
| D1 | **(b)** Add simulator-only `linux/arm64` workspace support. | Worker architecture checks, an arm64 variant of `templates/development-workspaces/image/manifest.lock.json`, `runtime.py` and bootstrap accept arm64 **only** on a simulator installation (`Providers:Hetzner:SimulatorOnly=true`). Production, signed and qualified paths keep the `x86` / `linux/amd64` requirements unless arm64 is explicitly qualified in a separate change. Workspace lifecycle scenarios depend on it. |
| D2 | **(i)** Add a provider endpoint guard. | Hetzner `BaseUrl` must be the default origin, or the simulator endpoint with `SimulatorOnly=true` and the synthetic credential. DigitalOcean and Vultr `BaseUrl` must be their default origin; they have no simulator mode. |
| D3 | Native deploy-coupled backup and rollback restore only. | The backup scenario uses `deploy apply --offhost-backup` and `deploy rollback --restore-database`. No new backup product commands. |
| D4 | Local storage only in local e2e; no volume shim. | The fake driver implements volumes in memory for contract tests. The Lima driver returns an explicit `unsupported` error for volume attach. Workspace scenarios use local primary storage. |
| D5 | `--workspace-provider no` is the `seed-deploy` default. | `seed-deploy` does not register the seed provider. The workspace scenario registers the emulator-backed Hetzner account explicitly through the API with the synthetic credential. |

## Design

- `tools/vps-sim/` holds the product-agnostic core copied from Selfrun:
  driver interface, catalog, Hetzner emulator and supervised emulator service,
  Lima driver, runner VM, test DNS and Pebble fixture, and the harness
  (`vps-sim doctor|up|run|down`) with run manifests and guest-operation guards.
- The emulator implements only the Hetzner API surface Municode uses (seed
  catalog and pricing, servers, Primary IPs with labels, images, firewalls with
  rules, volumes, per-resource actions, label selectors and fault injection).
  Unsupported requests fail explicitly with 501 or `unsupported`. Firewalls are
  recorded, not enforced.
- The Lima driver runs Ubuntu 24.04 ARM64 guests only and uses raw provider
  cloud-init `user_data`, so seed's root SSH key and host-key pinning are
  exercised as on a real provider.
- The runner VM shares the VM network and runs the `linux-arm64` CLI. The
  emulator is forwarded to the runner's loopback for the CLI and exposed to the
  guest's containers on an RFC 1918 address.
- Caddy uses a test ACME directory and CA through Caddy global options
  (`acme_ca`, `acme_ca_root`), for the control-plane names and the gateway's
  on-demand workspace names.
- Artifacts live under `.local/artifacts/vps-sim/`. Credentials, enrollment
  material and setup tokens never appear in reports or sanitized logs. Failed
  Lima VM startup may preserve raw host-agent, serial-tail and `limactl start`
  stderr files separately in owner-only run artifacts; reports and issues use
  only fixed classified categories, never those raw files.

### Checkout constraints

- `printf '%s' "$PWD/.local/artifacts" | wc -c` must be ≤ 69 bytes (Lima
  Unix-socket limits). Worktrees under `.local/artifacts/worktrees/` exceed it;
  use a short checkout or `--checkout`.
- Seed requires `sourceDirty: false` and a CLI whose source revision equals the
  bundle's `sourceRevision`. Build both from the same clean SHA.
- Only one live run at a time on the Mac (disk budget: about 45 GiB per VM).

## Simulator flag interface

This is the shared contract for the CLI seed seam (#360) and the host
install/deploy seam (#362). Implementations must use these names and rules.

### Build gate

| Item | Rule |
| --- | --- |
| MSBuild property | `EnableVpsSimulator=true` defines `MUNICODE_VPS_SIMULATOR` in `src/Municode.Cli`. Setting `DefineConstants=MUNICODE_VPS_SIMULATOR` directly fails the build (reserved-constant guard). Release workflows never set it. |
| Default build | Refuses every option below with a fixed message before reading any input. `municode help seed` lists them only in simulator builds. |
| Synthetic credential | `vps-sim-test-only`. Any other Hetzner credential is refused by a simulator plan and by a `SimulatorOnly` client. |
| CLI emulator endpoint | Env `MUNICODE_VPS_SIM_HETZNER_API`, simulator builds only. Must match `^http://127\.0\.0\.1:([1-9][0-9]{0,4})/v1/$` (port ≤ 65535). Uses `UseProxy=false` and a simulator-specific credential-scope hash. |

### Seed options (`municode seed plan|apply|resume`)

Allowed only in a simulator build, only with `--provider hetzner` and
`--trust local-build`, and only when the CLI endpoint override and synthetic
credential are in use.

| Option | Validation | Passed to host as |
| --- | --- | --- |
| `--test-hetzner-api URL` | `^http://(10\.\d{1,3}\.\d{1,3}\.\d{1,3}\|172\.(1[6-9]\|2\d\|3[01])\.\d{1,3}\.\d{1,3}\|192\.168\.\d{1,3}\.\d{1,3}):([1-9]\d{0,4})/v1/$`, canonical octets (no leading zeros, each ≤ 255), port ≤ 65535. Loopback, link-local, public and hostnames are refused. | `--test-hetzner-api URL` unchanged |
| `--test-acme-directory URL` | `https://` absolute URL, no userinfo, query or fragment. Required together with the CA option. | `--test-acme-directory URL` |
| `--test-acme-directory-ca FILE` | Regular file, not a symlink, not group/world-writable, exactly one PEM CA certificate. The CLI hashes it and copies it into the reviewed plan state. | Uploaded over the pinned SSH session as `--test-acme-directory-ca PATH` plus `--test-acme-directory-ca-sha256 HEX` (`^[0-9a-f]{64}$`), verified on the host before use. |

### Plan binding

- Values are recorded in `SeedPlan.Simulator` as `{ testHetznerApi,
  testAcmeDirectory, testAcmeCaSha256 }` and are part of the approval digest.
- The object is omitted when no option is set, so existing plans, journals and
  approval digests stay byte-identical (golden test).
- `apply` and `resume` re-verify the values, the CA hash, the endpoint and the
  credential. Any change requires a new plan and approval.

### Host install and deploy (`install_host.py`, `seed-start.sh`, `install.sh`, `deploy_host.py`)

- The four host flags are refused unless trust is `local-build`.
- The installer persists them in a root-owned record at
  `/var/lib/municode/simulator.json` (mode `0600`; implemented by #362)
  containing the simulator endpoint, test ACME directory and CA digest when
  configured. The CA certificate is stored separately with the local release.
  Keep the record with the installation and do not edit it manually: local-build
  deploy carries settings forward, rollback restores the previous record, and
  signed deploys or changed/missing settings fail closed. The installer renders:
  - `Providers:Hetzner:BaseUrl` and `Providers:Hetzner:SimulatorOnly=true` into
    installer-generated configuration, not into operator `municode.json`;
  - a Caddy global `acme_ca` / `acme_ca_root` snippet, empty when unset, with
    the CA mounted read-only into Caddy.
- Unset flags produce a byte-identical Caddyfile, `.env` and generated
  configuration.
- `deploy_host.py stage|preflight|run` carries the record forward to the next
  `local-build` release. Preflight refuses a `github-sigstore` target on a
  simulator installation and refuses simulator flags with signed trust.
  `rollback` restores the previous record.
- Resume with a different or absent value fails closed.

### Provider endpoint guard (D2)

- Hetzner: `BaseUrl` must equal `https://api.hetzner.cloud/v1/`, or
  `SimulatorOnly=true` with a URL matching the `--test-hetzner-api` rule. With
  `SimulatorOnly`, the client refuses any credential other than
  `vps-sim-test-only` before sending a request.
- DigitalOcean: `BaseUrl` must equal `https://api.digitalocean.com/v2/`.
- Vultr: `BaseUrl` must equal `https://api.vultr.com/v2/`.
- Violations fail options validation at API and worker startup. The guard does
  not relax TLS verification anywhere.

### Simulator-only arm64 workspaces (D1)

- The worker accepts a Hetzner `arm` stock image and `linux/arm64` workspace
  VM/manifest only when the account's provider options have
  `SimulatorOnly=true`. All other paths keep `x86` / `linux/amd64`.
- The arm64 toolchain lock is a separate file marked simulator-only and
  unqualified. Tools without a pinned arm64 artifact are omitted and reported
  as unavailable rather than emulated.
  - The lock is `templates/development-workspaces/image/manifest.lock.arm64-sim.json`,
    with its npm tools in `image/tools/arm64-sim/`.
  - Antigravity and Muse Code are omitted: neither has a published linux/arm64
    artifact digest.
  - A simulator workspace's policy image must be a stock Ubuntu image
    (`Source=ubuntu`, `Architecture=linux/arm64`) on a Hetzner account. Its plan
    must have `BuildPlatform=linux/arm64` and an arm server type.
  - The worker provisions the VM from the arm64 lock. `build.py` selects the
    shipped lock by its exact digest and requires an `aarch64` guest.
- `runtime.py` and `bootstrap.py` accept `linux/arm64` only with the
  simulator-only lock. A qualified prepared image remains amd64-only.

## Scenarios

| Scenario | Covers | Depends on |
| --- | --- | --- |
| `seed-deploy` | Available at integration base `2e07f26`: local build, simulator CLI, seed plan/apply/resume, TOFU host-key pin, test DNS/ACME, HTTPS health, first-owner setup, password sign-in, CLI login. `--workspace-provider no`. | #359–#363 |
| `upgrade-rollback` | Available at integration base `2e07f26`: deploy a candidate local build with `--offhost-backup`, data markers, `deploy rollback --restore-database`, interrupted `deploy apply` then `deploy resume`, teardown refused while the deploy unit is active. | `seed-deploy` |
| `backup-restore` | Planned in #368; not registered at base `2e07f26`. Native matched backup, off-host copy, state change, rollback restore, interrupted restore reconcile, teardown fenced. | `seed-deploy` |
| `workspace-lifecycle` | Planned in #369; not registered at base `2e07f26`. Register emulator Hetzner account, create arm64 local-storage workspace, T3 via on-demand TLS, stop/start (same server ID and IPv4), delete (server, Primary IP, firewall removed), injected `outcome_unknown`, emulator loss without double-create. | `seed-deploy`, #365, #363 |

## Safety and fidelity

- Simulator credentials are synthetic. Simulator endpoints, ACME settings and
  arm64 workspace acceptance are unreachable from signed trust and from default
  CLI builds. TLS verification and SSH host-key pinning are never bypassed.
- The test CA is trusted only by disposable runner and guest clients, never the
  Mac's global store. Test DNS never changes host-wide DNS or public records.
- Unsupported emulator semantics fail the scenario instead of reporting success.

## Test tiers

- Unit and contract tier (CI, no VMs): `tools/vps-sim` Python suites, the .NET
  simulator binding and guard tests, and the .NET contract tests against the
  Python emulator.
- Local e2e tier (opt-in, Mac with Lima): the scenarios above.
- Live provider tier: real API and cloud-init behavior, firewalls, volumes,
  public DNS and certificates, amd64 images and release qualification.

## Acceptance

- On the Mac, `tools/vps-sim/vps-sim --checkout "$PWD" doctor` passes and
  `run seed-deploy`, `run upgrade-rollback`, `run backup-restore` and
  `run workspace-lifecycle` pass, each leaving zero run-owned Lima instances.
- Evidence records the source SHA, bundle SHA256, Lima version, guest image
  SHA256, per-step timings, unsupported behavior and the label
  "local-e2e, not provider qualification".
- Worker failure evidence uses allowlisted provider categories and, for Lima
  subprocess failures, a fixed command stage, numeric exit status and a
  recognized error category; it never includes raw subprocess output or
  exception messages.
- Default CLI builds and signed installs refuse every simulator input; existing
  seed plans and approval digests are unchanged.
- CI runs the unit and contract tiers without VMs and asserts release builds
  never set `EnableVpsSimulator`.

See the [local end-to-end guide](../local-e2e.md) for the current host workflow,
scenario status, exact CI selectors and evidence requirements.
