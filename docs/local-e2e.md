# Local VPS simulator (local end-to-end)

The local VPS simulator runs Municode's seed, deploy and workspace paths on
disposable Lima VMs against a local Hetzner API emulator. It does not need a
provider account. Its results are **local-e2e evidence, not provider
qualification**. Use the separate [live validation checklist](setup/live-seed-validation.md)
for real provider validation.

## What is available

The registry contains:

| Scenario | Host | Coverage |
| --- | --- | --- |
| `seed-deploy` | Mac VZ, Linux KVM | Builds a local bundle and simulator CLI, seeds a control plane, checks pinned SSH, test DNS/ACME, HTTPS health, first-owner setup and CLI login. |
| `upgrade-rollback` | Mac VZ | Applies a candidate local build, resumes an interrupted deploy, checks the matched off-host backup and restores the previous release and database. |
| `backup-restore` | Mac VZ | Native deploy-coupled backup/restore and interrupted-restore reconciliation. |
| `workspace-lifecycle` | Mac VZ | Simulator-only ARM64 workspace lifecycle and emulator-loss handling. |

Registration is not a claim that a live scenario has passed.

## Platform and safety limits

- The live path uses stock Lima 2.3.0: Apple Virtualization (`vz`) on Apple
  Silicon (macOS 13 or later), or hardware KVM (`qemu`) on native x86-64 Linux.
  Intel Macs, Windows/WSL and Linux ARM are unsupported. Ryzen/WSL2 is not
  qualified.
- The only emulated provider is Hetzner. The emulator and its catalog are
  synthetic, and do not send requests to Hetzner.
- `linux/arm64` coding workspaces are permitted only on simulator-only Hetzner
  installations. Production, signed and qualified workspace paths remain
  `x86`/`linux/amd64` unless separately qualified.
- Local e2e uses local primary storage. Lima volume attach/detach is explicitly
  unsupported; no volume shim or external-volume qualification is provided.
- DigitalOcean and Vultr have no simulator mode. The production provider guard
  accepts only their default API origins. In the simulator, the CLI's
  `MUNICODE_VPS_SIM_HETZNER_API` points to runner loopback; the seeded host's
  Hetzner endpoint is a private RFC1918 HTTP URL. Both require simulator-only
  settings and the synthetic credential `vps-sim-test-only`. The guard does
  not relax TLS verification for normal HTTPS provider connections.
- Simulator options are local-build-only. Default CLI builds and signed
  releases refuse them, and a simulator installation cannot be upgraded with
  a signed release.

## Prepare the Mac

Install the requirements checked by `doctor`: Lima, Docker with a reachable
`linux/arm64` builder, .NET SDK 10+, Node.js 22+, Python 3.11+ and OpenSSL 3+.
Use Python 3.13 for the documented test commands below. The host needs at least
16 GiB RAM and 20 GiB free disk for preflight; a live scenario needs about
45 GiB free for each catalog VM. Do not run live scenarios concurrently on
the same Mac.

Before each Lima VM is created, the driver checks `vm_stat` and requires the
requested guest memory plus a 2 GiB host reserve. A workspace create that does
not meet this threshold fails before invoking Lima with the sanitized
`insufficient_memory` category.

The `workspace-lifecycle` scenario applies **local-e2e resource scaling** to its
`cax21` backing Lima VM: the emulator still advertises the catalog's 8 GiB,
while Lima defaults to 4 GiB. Set `--workspace-memory-mib` or
`VPS_SIM_WORKSPACE_MEMORY_MIB` to a value from 2048 through 8192 to override
the local cap. The seed `cax11` remains at its catalog size (4 GiB); the runner
is also unchanged. The scaling policy and catalog/backing memory values appear
in scenario evidence. This simulator-only adapter setting does not alter
product code or provider API data.

The owning checkout's `.local/artifacts/` path must be no more than 69 bytes
for Lima's Unix-socket limit. Check before starting:

```sh
printf '%s' "$PWD/.local/artifacts" | wc -c
tools/vps-sim/vps-sim --checkout "$PWD" doctor
```

Run from a short, clean owning checkout. Do not use a checkout nested under
`.local/artifacts/worktrees/`; use `--checkout` to point at a short owner
checkout if the source tree is elsewhere. The scenario source must be clean,
and the local bundle and simulator CLI are built from the same source revision.

## Prepare Linux x86-64

Use Ubuntu 24.04 x86-64 with stock Lima 2.3.0, `qemu-system-x86`, `qemu-utils`,
`ovmf`, `xorriso`, `libarchive-tools`, and OpenSSH. Install the same build tools
as on the Mac, with a native `linux/amd64` Docker builder. The running user
must have read/write access to the `/dev/kvm` character device (for example via
the `kvm` group) and be able to create a VM through the KVM API. The driver
refuses TCG and verifies that both live QEMU guests hold a KVM VM descriptor.
The pinned Ubuntu amd64 image is fetched and verified by Lima using its
run-private cache; the Mac owner's image cache is not used.

With sufficient disk space (45 GiB free before seed guest creation), run:

```sh
tools/vps-sim/vps-sim --checkout "$PWD" doctor --min-ram-gib 15
tools/vps-sim/vps-sim --checkout "$PWD" run seed-deploy --source "$PWD" --min-ram-gib 15
```

Only `seed-deploy` is supported on Linux in this tier; APFS registry storage,
snapshots and workspace scenarios stay Mac-only.

The hosted Linux workflow uploads only the allowlisted `evidence.json`, not
its private scenario and cleanup logs. If a run fails before creating a
manifest, the evidence records the exit code and any recognized startup
phase and failure category. Missing scenario or teardown proof fails the job.

## Run a scenario

For the seed/deploy flow, from the repository root:

```sh
tools/vps-sim/vps-sim --checkout "$PWD" run seed-deploy --source "$PWD"
```

The `upgrade-rollback` scenario also requires a distinct clean checkout of the
previous release:

```sh
tools/vps-sim/vps-sim --checkout "$PWD" run upgrade-rollback \
  --previous-source /path/to/clean/previous-checkout \
  --source "$PWD"
```

Use `--until STEP` to stop after one scenario step or `--keep` to retain
guest-side services for inspection. Retained runs still own and record their
resources; inspect `vps-sim list` and use the run's guest status/reconciliation
commands before teardown if a guest operation may be unresolved. Never delete
or edit a run journal to force cleanup.

Each run writes a sanitized `scenario-NAME.json` and harness logs under the
owning checkout's git-ignored `.local/artifacts/vps-sim/`. The report records
per-step status and timing, teardown, source identity and sanitized evidence.
Reports should identify the source SHA, bundle SHA-256, Lima version, guest
image SHA-256, unsupported behavior, and the label **local-e2e, not provider
qualification**. Do not put credentials, setup tokens, private keys or
bearer URLs in evidence.

On Mac, the pinned Ubuntu ARM64 base image is shared between runs in the owning
checkout's ignored `.local/artifacts/vps-sim-cache/`. Cache operations are
serialized; only SHA-256-verified downloads are published. A digest mismatch
in a cached image triggers a verified re-download. Each run uses its own
verified copy, and Lima verifies its pinned digest too. Guest disks and
credentials are never cached. The scenario report's
`meta.base_image_preparations` records the duration and source (`miss`, `hit`,
`repaired` or verified `run` reuse) for each base-image preparation.

Teardown preserves the cache. Use `vps-sim --checkout "$PWD" cache status` to
check each entry's digest and size, and `vps-sim --checkout "$PWD" cache prune`
to explicitly clear the cache for that owning checkout. Prune does not touch
run copies or Docker state.

Lima gives VM creation up to 15 minutes to prepare its disk. On Lima
create/start failure, owner-only raw `ha.stderr.log`, tails from
`serial*.log` files and the corresponding `limactl create` or `limactl start`
stderr are kept separately in the run artifact directory. If post-start guest
inspection fails, a summary of cloud-init status and a sanitized schema
diagnostic (error IDs, safe keys/paths, and fixed categories) are kept there;
user-data and raw schema output are never captured. Raw Lima and serial logs
can contain host or guest details; inspect them locally only.
Scenario reports and issue/PR comments contain only fixed, allowlisted failure
categories and never copy raw logs. A Lima start failure to query host CPU
features is classified as `cpu_features_unavailable`; this points to the local
virtualization host rather than guest memory or provider capacity. Lima's "did
not receive running status" or explicit SSH-connection failure is classified
as `ssh_readiness_failed`; check the guest's allowed SSH users and
authentication policy.

If seed host preparation fails, the CLI reports a `MUNICODE_SEED_PREP_FAILURE`
step name, exit code and allowlisted error detail. URLs and common
credential-shaped values are redacted; share only this sanitized diagnostic,
not raw host or service logs.

Successful scenarios tear down their run-owned resources. For a retained run
whose guest state is known to be quiescent, remove only that run:

```sh
tools/vps-sim/vps-sim --checkout "$PWD" list
tools/vps-sim/vps-sim --checkout "$PWD" down --run-id RUN_ID --purge
```

If teardown reports an unresolved guest operation, retain the run and follow
the guarded reconciliation instructions in
[`tools/vps-sim/harness/README.md`](../tools/vps-sim/harness/README.md#guest-maintenance-guard).

## CI and test tiers

CI runs the Python unit/contract suites and the .NET tests against the local
emulator; they start no Lima VMs. The full solution `dotnet test` command
already includes the .NET tests tagged `Category=VpsSimContract`. The focused
filter is useful when rerunning just those tests:

```sh
dotnet test Municode.slnx -c Release \
  --filter 'Category=VpsSimContract' \
  --results-directory .local/artifacts/vps-sim/dotnet-results
```

Run all simulator Python suites from the repository root:

```sh
python3.13 -B -m unittest discover -s tools/vps-sim/tests -p 'test_*.py'
python3.13 -B -m unittest discover -s tools/vps-sim/harness/tests -t tools/vps-sim/harness/tests
python3.13 -B -m unittest discover -s tools/vps-sim/dns-acme -p 'test_*.py'
python3.13 -B -m unittest discover -s tools/vps-sim/scenarios/tests -t tools/vps-sim
```

The tiers have different claims:

1. **Unit/contract (CI):** fake-driver, harness, DNS/ACME and scenario tests,
   plus .NET provider/seed contracts against the Python emulator. No VMs or
   provider accounts.
2. **Local e2e (opt-in):** the scenarios above on Lima with test DNS and
   Pebble. Synthetic resources only. The optional
   [VPS simulator KVM workflow](../.github/workflows/vps-sim-e2e.yml) also runs
   `seed-deploy` on GitHub-hosted Ubuntu x86-64 for relevant PR paths and on
   manual dispatch. It fails without KVM or clean scoped teardown and uploads
   only an allowlisted JSON summary, never raw logs, guest state, or keys.
3. **Live provider (manual):** real API, cloud-init, provider networking and
   storage, public DNS/certificates, and production architecture/release
   qualification. Follow the [live checklist](setup/live-seed-validation.md).
