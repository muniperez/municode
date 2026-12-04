# Live seed validation

This checklist is intentionally separate from synthetic CI. It is a manual
validation for a designated disposable machine and provider account. It has not
been executed as part of implementation, and it must not use production
credentials, existing customer data or a shared installation.

The local VPS simulator is not provider qualification. Its Hetzner API, catalog,
VMs, DNS and ACME are synthetic/local, and its simulator-only arm64 workspace
path uses local storage. It does not establish real provider API or cloud-init
behavior, provider firewall or volume support, public DNS or certificates, or
amd64 release qualification. Use the live checks below for those claims; never
promote local simulator evidence as live-provider evidence.

## Safety gates

- [ ] Select a new, funded test provider account; record its billing and cleanup
      owner. Seed reuses this credential as `Default provider` unless run with
      `--workspace-provider no`.
- [ ] Use a fresh public DNS zone or isolated records under operator control.
- [ ] Use an exact published `municode-vX.Y.Z`, released `municode` CLI,
      Cosign 2.6.5 and the provider's current API token in an owner-only file.
- [ ] Confirm no pre-existing control-plane server carries the generated seed
      operation label. Confirm baseline zero coding VMs separately.

## Plan and interruption

- [ ] Run `municode seed plan` for each provider path selected for qualification.
      Check the provider-reported region, size, monthly/hourly amount, currency,
      exclusions, exact source revision, manifest digest and bundle digest.
      For a local-build qualification, plan with `--bundle-dir <dir> --trust
      local-build` and confirm the plan's unsigned local-build label.
- [ ] Run `municode seed apply` with the displayed approval digest.
- [ ] Interrupt or terminate the workstation process immediately after the
      provider reports VPS creation and before SSH preparation completes.
- [ ] Confirm exactly one operation-owned control-plane VPS exists in the
      provider console. Resume from a new process and confirm no second create
      request/server appears.
- [ ] Confirm apply or resume finds exactly one provider-confirmed VPS with the
      operation ownership marker and expected public IPv4, then automatically
      pins one ed25519 SSH key before running host commands or transferring
      secrets. Check that `known_hosts` is protected.
- [ ] Confirm SSH host commands use strict checking against the stored pin.
      A changed key must fail before commands or secret transfer; reconcile the
      server identity rather than replacing the pin.

## DNS, release and first owner

- [ ] Create the exact dashboard/API `A` records and gateway wildcard `A` record
      printed by seed. Remove competing A/AAAA records.
- [ ] Resume after DNS propagation. Confirm Sigstore identity, checksums,
      component hashes, all five release components and digest-pinned dependencies
      are accepted from the exact release.
- [ ] Confirm HTTPS succeeds with trusted certificates for dashboard and API,
      `/health` is ready, the setup-status endpoint responds, and public gateway
      DNS is present. No coding VM is needed to perform this control-plane check.
- [ ] Confirm Docker services include API, worker, gateway, dashboard, PostgreSQL,
      Kratos, OpenBao and Caddy. Inspect only sanitized status/log output.
- [ ] In an interactive terminal, open the printed `/setup#token=` link and
      confirm the token is prefilled and removed from the address bar. On
      another run, enter the protected local token manually at `/setup`.
      Complete first-owner setup, sign out, sign back in and list workspaces.
      The one-time token must not be reusable, and redirected output and the
      journal must not contain it.
- [ ] Confirm the provider credential never appears in the release, journal,
      control-plane environment, logs or URLs. If you answered no or ran
      unattended, also confirm no OpenBao path or provider account holds it.
- [ ] Accept the default workspace-provider reuse. After first-owner setup,
      confirm exactly one `Default provider` account and one
      `Default workspace plan` in the first organization, `provider.created`
      and `plan.created` audits from `system:seed`, the staged file removed
      from the `seed-provider` volume, and no duplicate after an API restart.
- [ ] Without any further configuration, launch one coding VM on the default
      plan and stock Ubuntu image. Confirm provisioning completes, T3 connects
      and the Codex, Claude, Gemini and Copilot CLIs report their pinned
      versions; then delete the VM and its volume. On a second disposable seed
      with `--workspace-provider no`, confirm no provider account exists.
- [ ] Confirm the host policy's `DevelopmentWorkspaceWorker:ManagementAddresses`
      holds the VPS's public IPv4 `/32`.
- [ ] Confirm seed itself created no workspace/coding VM; the only one is the
      VM launched above, now deleted.

## Recovery and cleanup

- [ ] Re-run resume after verified completion and confirm it reports an existing
      completed operation rather than provisioning another VPS.
- [ ] Export/secure the OpenBao unseal/recovery material, installation secrets,
      PostgreSQL backup and Caddy state according to the operator policy.
- [ ] Reconcile all provider resources and invoices, then explicitly decommission
      the disposable VPS and DNS through normal provider/host procedures. Seed
      does not silently roll back an installed control plane.

Evidence should record provider, region, size, exact release tag/source,
operation ID, timestamps, public health result, resource counts and cleanup,
without credentials, setup token, OpenBao material, private keys or bearer URLs.

## Live deploy validation

This deploy checklist is also manual and is not part of CI. Use only a
designated disposable control plane with isolated data and provider capacity.
The deploy CLI requires an SSH-pinned host and a release installed with deploy
support. Do not run these steps on `dev.muni.dev` or another shared instance
without the owner's explicit approval.

### Disposable seeded instance

- [ ] Start with an older signed release and confirm it is healthy. Register it
      with `municode instance add` only if seed did not register it.
- [ ] Run `municode deploy plan --instance <name> --release latest`. Review the
      exact target, preflight, migration and configuration changes, blockers,
      approval digest and estimated drain. Confirm latest resolves to the
      intended published release.
- [ ] Apply the reviewed plan with `municode deploy apply <operation> --approve
      <digest> --offhost-backup <protected-dir>`. Confirm health and
      `/health/version` report the target release; confirm the local backup
      manifest verifies and keep its secret-bearing files protected.
- [ ] In a disposable test release, inject a controlled migration failure.
      Confirm the agent restores the matched snapshot and starts the previous
      release before traffic may have opened. Check database and public health.
- [ ] Complete a successful deploy, then test manual rollback after traffic
      opened. Read the exact `openAt` from `municode deploy status <operation>`;
      use `--restore-database --accept-data-loss-since <openAt>`. If the worker
      resumed, also use `--accept-provider-reconciliation` and reconcile the
      exported provider operations. Confirm the previous release and health.
- [ ] Build an unsigned bundle from a clean source revision with
      `scripts/delivery/build-release.sh --ref <git-ref>`. Plan it with
      `municode deploy plan --instance <name> --bundle-dir <dir> --trust
      local-build`, review the local-build trust label and digest, apply it and
      confirm `/health/version` identifies the result.

### `install.sh` instance

- [ ] Prepare a disposable host using a release with deploy support and
      `install.sh`. Create a non-root SSH account with passwordless `sudo -n`.
- [ ] Register it with `municode instance add <name> --ssh <alias>` without a
      fingerprint handoff. Confirm the observed host key is pinned, and a
      later changed key is rejected.
- [ ] Repeat plan and apply from the older signed release to latest. Confirm
      pinned SSH works as the non-root user, the deploy succeeds, and
      `/health/version` reports the target.

### Owner-approved personal instance

- [ ] Do not reinstall `dev.muni.dev` without explicit owner approval. There is
      no backwards compatibility: reinstalling loses workspace data, so record
      and accept that impact before proceeding. Reinstall it from a release
      containing deploy support, either by reseeding or by installing on a fresh
      host and registering it with `municode instance add`.
- [ ] Publish or build a newer release, then run deploy plan and apply against
      `dev.muni.dev`. Confirm `/health/version` reports the newer release and
      record health, timestamps and any recovery actions on issue #177.

Keep logs and evidence under `.local/artifacts/`; do not record credentials,
unseal material, backup contents, private keys or bearer URLs.
