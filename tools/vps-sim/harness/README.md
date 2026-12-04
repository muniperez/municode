# vps-sim harness (CLI, run isolation, preflight)

See the [local end-to-end guide](../../../docs/local-e2e.md) for the current
scenario list, host workflow and CI test tiers.

Ported from the Selfrun harness (provenance in [../README.md](../README.md)). It runs
with Python 3.9+ and the standard library only, and targets Apple Silicon
macOS with stock Lima 2.3.0 (`vmType: vz`). `up --isolation-only` creates no
VM; full `up` creates a run-owned runner VM and starts test DNS/ACME on it.

```sh
tools/vps-sim/vps-sim doctor                 # host preflight; exit 1 on failure
tools/vps-sim/vps-sim up --isolation-only    # run dir + LIMA_HOME + manifest only
tools/vps-sim/vps-sim list
tools/vps-sim/vps-sim down --run-id ID [--purge]
tools/vps-sim/vps-sim guest-status | guest-reconcile --run-id ID   # guest maintenance guard, see below
tools/vps-sim/vps-sim up | run smoke | shell | proxy --run-id ID   # seams, see below
tools/vps-sim/vps-sim run SCENARIO [--until STEP] [--keep]        # scenarios/, e.g. seed-deploy (#366)
```

`--checkout PATH` (or `VPS_SIM_CHECKOUT`) selects the owning git checkout.
Its `.local/artifacts/` must be git-ignored; the harness checks this with
`git check-ignore` before writing.

## doctor

| Check | Requirement |
| --- | --- |
| virtualization | macOS 13+ on arm64 with `kern.hv_support=1` (Lima vz) |
| lima | `limactl` (or `VPS_SIM_LIMACTL`) 2.x; anything except the verified 2.3.0 warns |
| python | an interpreter >= 3.11 with `hashlib.file_digest` for the local release build and spawned processes (`VPS_SIM_PYTHON`, `python3`, `python3.14`…`3.11`, Homebrew paths). macOS `/usr/bin/python3` 3.9 does not qualify |
| openssl | OpenSSL 3+. macOS `/usr/bin/openssl` is LibreSSL and breaks installer tests. If an OpenSSL 3 exists elsewhere (for example `/opt/homebrew/opt/openssl@3/bin`) doctor warns and the harness prepends that directory to `PATH` for the processes it spawns. It never changes shell or global configuration |
| docker | daemon reachable with a `linux/arm64` server and `docker buildx` (`scripts/delivery/build-release.sh --platform linux/arm64`) |
| dotnet | .NET SDK 10 or newer on `PATH` (release and simulator CLI builds) |
| node | Node.js 22 or newer on `PATH` (dashboard build) |

The Lima driver checks available host memory before each VM create and requires
the requested guest memory plus a 2 GiB reserve for macOS. A low-memory create
fails before Lima starts and reports only the `insufficient_memory` category.
The first Lima image download can take several minutes; `limactl create` has a
15-minute timeout.
The workspace-lifecycle scenario defaults to a 4096 MiB local Lima cap for
catalog `cax21` (8192 MiB); override it with `--workspace-memory-mib` or
`VPS_SIM_WORKSPACE_MEMORY_MIB` (2048-8192). The provider catalog remains
unchanged, and the scenario evidence labels the adjustment `local-e2e resource
scaling`. Seed `cax11` and the runner are not scaled.
| checkout | owning checkout found and `.local/artifacts/` ignored |
| socket paths | every planned Unix socket path is < 104 **bytes** (see below) |
| disk | free space on the checkout's data volume (`/System/Volumes/Data`, not the sealed system snapshot). Fails below 20 GiB (`--min-disk-gib`). A live scenario needs about 45 GiB per catalog VM |
| ram | fails below 16 GiB total; warns below 6 GiB free+inactive |

`doctor --json` emits the same result as JSON. Threshold flags are listed in
`doctor --help`.

### Socket path budget

Each run uses `LIMA_HOME=<checkout>/.local/artifacts/<c>`, where `<c>` is a
single free character claimed with an atomic `mkdir`. It names the runner
instance `r`, keeps server instances to 5 bytes or less, and uses a `user-v2`
network named `n`. Doctor checks these paths:

- `<home>/<instance>/ha.sock` and `ssh.sock`
- Lima's reserved `<home>/<instance>/ssh.sock.1234567890123456`
- `<home>/_networks/n/n_qemu.sock`, `n_ep.sock` and `n_fd.sock`

The reserved SSH path is the binding constraint, so
`<checkout>/.local/artifacts` must be at most **69 bytes**. The verified main
checkout is exactly 69 bytes, which leaves a 71-byte home and a 103-byte
reserved path. Deeper worktrees fail. Pass `--checkout` for a shorter checkout.
The default network name `user-v2` would need 107 bytes at the same home.

## Run model

- Run IDs are 6 random hex characters. Output goes to
  `.local/artifacts/vps-sim/<run>/` (`0700`), including `manifest.json` and
  `harness.log` (`0600`). The one-character `LIMA_HOME` is `0700`.
- `manifest.json` records every owned resource with its state. Supported kinds
  are `directory` (the run's `LIMA_HOME`, pinned by device and inode),
  `lima-instance`, `lima-network`, `process` (PID plus a start-time/command
  fingerprint), `disk-image` and `guest-endpoint` (a process inside a recorded
  Lima instance, released only after that instance is removed). Components
  record each resource before it is used.
- `down` acts only on recorded resources, in this order: processes, Lima
  instances, guest endpoints, Lima networks, disk images, then `LIMA_HOME`.
  Lima commands run with the run's own `LIMA_HOME`. If the PID belongs to
  another process, it is not signalled. Teardown takes the driver's lock and
  refuses unresolved operations or uncertain prior deletions. Identity
  mismatches, unrecorded instance directories and failed deletions stop teardown
  and leave remaining resources in place. There is no automatic reconciliation
  of an uncertain outcome. Output is kept unless you pass `--purge`. There is
  no prune, name-pattern matching or default Lima home.
- `RunStore.record(snapshot, resource)` is the cross-process resource-add
  transaction. It takes `.manifest.lock`, reloads and validates the current
  private manifest and the snapshot's run/home identities, requires an
  `isolated` run with no removal in progress, rejects duplicate resource
  identities, and writes/fsyncs the updated manifest before returning.
- A Lima instance name is reused only through a **deletion receipt**. The
  driver records each instance with a random `generation`. After `limactl
  delete`, it verifies that the instance directory and inventory entry are
  gone and marks that generation `deleted` in its private `instance.json`.
  Still holding Lima's `.lock`, it calls
  `context.record.retire_lima_instance(name, generation)`. Under the manifest
  lock the store checks that the driver lock is held, that `.owner.json` is
  bound to this harness run, that no Lima operation is pending, that the
  directory is absent, and that the same generation is marked `deleted`. In
  one fsynced write it then marks the record `removed` with a `retirement`
  receipt containing the harness run ID, driver run ID, generation and a
  random receipt ID. A later same-name `record` (snapshot restore at a
  retained IPv4) needs a fresh generation and a receipt on every earlier
  record from the same driver. It also requires the driver lock, an absent
  directory and the driver's `allocating` state for the new generation. An
  active, unreceipted, forged, foreign-driver or non-driver duplicate is
  still rejected. If the receipt cannot be written, the driver keeps the
  instance state and raises `CleanupRequired`. Restore and teardown then
  fail closed. A caller
  may retain a snapshot for identity only; it must not write it back. There is
  no public whole-manifest save or resource-state reconciliation interface.
  Driver resource recording may hold Lima's `.lock` before taking the manifest
  lock. Teardown takes the guest lock, then Lima's lock **nonblocking**, then
  the manifest lock, and reloads again before acting; this avoids waiting for
  Lima while holding the guest lock. Never take the guest lock while holding
  only the manifest lock.
- `up --registry-disk-gib N` mounts a run-scoped sparse APFS image at
  `<run>/registry` (`hdiutil`, `-nobrowse`) for run-scoped storage off the
  data volume. `down` detaches only the device backed by
  that image file and then deletes it.
- `harness.log` and console messages are redacted. The redaction covers
  private-key blocks, `Authorization`/Bearer values, `*token*`, `*secret*`,
  `*password*` and `user_data` assignments, and cloud-init bodies. Do not pass
  real credentials.
- On a failed Lima VM start, raw `ha.stderr.log`, a tail of `serial.log`, and
  `limactl start` stderr are copied before instance cleanup to
  `.local/artifacts/vps-sim/<run>/lima-failure/`. The directory is `0700` and
  files are `0600`; these local diagnostics are intentionally not redacted.
  They are excluded from reports and must not be attached to issues or PRs.

### Guest maintenance guard

Wrap every guest backup, backup verification, restore, restore confirmation,
upgrade or fence transfer in the harness guard. The guard is a private,
run-bound journal (`guest-operation.json`), written and fsynced **before** the remote command
starts:

```python
from harness.runs import GuestOperationUnresolved, guest_operation

with guest_operation(state.context, "restore") as op:  # backup | verify-backup | restore | restore-confirm
                                                       # | upgrade | transfer
    run_remote(..., operation_id=op.operation_id)       # guest wrapper must echo this ID
    op.confirm(read_guest_receipt(op.operation_id))     # raises unless safe
```

- `state.context` must be the harness `RunContext`. Its `record` is a
  `RunRecorder`, so a mock or foreign context is refused.
- The guest-side wrapper (supplied by the scenario) writes a durable completion receipt
  for this operation after the maintenance process has exited. The receipt is
  exactly `{"schema": 1, "operation_id", "operation", "state": "completed",
  "outcome": "succeeded"|"failed", "maintenance": "clear"|"fenced"}` and
  contains no secrets.
- Leaving the block normally after `confirm` with `succeeded` and `clear`
  archives the journal and receipt to `guest-operations/<id>.json` and clears
  the guard.
- The guard is retained in these cases, with the local observation recorded:
  an exception in the block (`timeout`, `interrupted`, `disconnected`,
  `failed`), a `failed` or `fenced` receipt, a malformed or foreign receipt
  (`receipt-rejected`), or leaving without `confirm` (`unconfirmed`). The
  last three raise `GuestOperationUnresolved`.
- A restore ends fenced by design (`restored_fenced`, awaiting
  `restore-confirm`). Its guest receipt (`succeeded`, `fenced`) is accepted
  only by `op.hold_fenced(receipt)`, which records it in the journal and keeps
  the guard. The next guarded `guest_operation(context, "restore-confirm",
  follows=restore_operation_id)` atomically replaces that journal (archived as
  `fenced-continued`), so the run is never unguarded; only a `succeeded`/`clear`
  receipt for the restore-confirm resolves it. A held restore can be
  reconciled only with a clear `restore-confirm` receipt under the restore's
  own operation ID. `vps-sim guest-status` reports a held restore.
- A `transfer --keep-fenced` (`transferred`, fence kept for a
  different-release restore) can be held the same way. Only a guarded
  `restore` with `follows=transfer_operation_id` continues it, and that
  restore is then held for its `restore-confirm`. A held transfer can be
  reconciled only with a clear `release` receipt under the transfer's own
  operation ID. An `upgrade` is never held: it clears only with a
  `succeeded`/`clear` receipt.
- While any journal exists, including a corrupt file or symlink, these fail
  closed: `down` (with or without `--purge`), automatic scenario teardown,
  registered closers (emulator, forwards, relays, DNS/ACME) and the `up`
  supervisor's shutdown. The runner and collaborators stay up in the
  scenario process. Only one guarded operation can run per run.

Reconcile an uncertain operation only from the guest's receipt for that exact
operation ID:

```sh
tools/vps-sim/vps-sim guest-status --run-id ID      # exit 4 while unresolved
# copy the guest's receipt for OPERATION_ID to a private (0600) file, then:
tools/vps-sim/vps-sim guest-reconcile --run-id ID --operation-id OPERATION_ID \
  --receipt PATH [--accept-failed]
```

Reconciliation requires `state: completed` and `maintenance: clear`. A
definite `failed` outcome is cleared only with `--accept-failed`. A `fenced`,
running, foreign or malformed receipt is refused. A local timeout, lost SSH,
absent PID or a later maintenance `status` is not proof. Never edit or remove
the journal by hand. If the guest cannot produce a quiescent, clear receipt,
retain the run.

A restore interrupted before the harness held its fenced receipt (for example a
killed scenario process) is reconciled the same way as a held restore. On the
target, the guest wrapper must report the restore `succeeded`/`fenced`.
Then run `restore-confirm` through the wrapper with `--operation-id` set to the
restore's guard ID, and pass that `restore-confirm` receipt to
`guest-reconcile`.
An interrupted `transfer --keep-fenced` is reconciled the same way with a
wrapper `release` receipt under the transfer's guard ID.

An upgrade that failed and left writes fenced is recovered by the documented
rollback, not by clearing its guard: with the management containers stopped,
run the **previous** release's `restore` of the pre-upgrade backup through the
wrapper with `--operation-id` set to the upgrade's guard ID, then
`restore-confirm` under the same ID. Pass that clear `restore-confirm` receipt
to `guest-reconcile --accept-failed`. Without `--accept-failed`, or with any
other receipt, the guard is retained.

**Limitation:** `vps-sim shell` is not implemented, so reaching the target
needs the run's pinned SSH (runner `known_hosts` and seed key) by hand. The
default in-process emulator dies with the scenario process; a scenario that
must survive interruption opts in to the supervised emulator.

## Component seams

When a component is missing, the command exits 3 with
`not yet implemented: … depends on #NNN`. `up` checks the seams **before** it
creates any run state.

| Seam | Owner | Contract |
| --- | --- | --- |
| Hetzner emulator | #359 | `components.start_emulator(driver)` serves `hetzner.LoopbackServer("127.0.0.1", 0, driver)` and returns `.url` (`http://127.0.0.1:PORT/v1/`) and `.close()` |
| Supervised emulator (opt-in) | #359 | `components.start_supervised_emulator(context)`, `attach_supervised_emulator(context)` and `supervised_emulator_status(context)`; see [Supervised emulator](../README.md#supervised-emulator-opt-in) |
| VM driver | #359 | `tools/vps-sim/lima_driver.py: create_run_driver(context) -> driver.VmDriver`, as specified in `driver.py` |
| Runner VM | #359 | `lima_driver.start_runner(context, runner_cli, emulator_url)` creates `r`, verifies and uploads the ARM64 CLI, and provides pinned SSH, guest command/upload and scoped loopback forwarding |
| DNS/ACME | #359 | `tools/vps-sim/dns-acme/seam.py: start_for_run(context)` returns a handle with `close()`, `directory_url`, `directory_ca`, `issuer_root`, `set_records()` and `verify_root()`; it needs `context.driver` and `context.runner` (start the runner first); `proxy` and `up` require it |
| Runner CLI | #360 | `--runner-cli PATH`: Linux ARM64 Seed CLI built with `-p:EnableVpsSimulator=true` |
| API/worker routing | #362 | required by `run smoke` |

`context` is `components.RunContext`. It provides `run_id`, `checkout`,
`run_dir`, `lima_home`, `network` (`n`), `env`, `python` (the compatible
interpreter) and `log` (redacting). `env` contains the run's `LIMA_HOME` and an
OpenSSL 3 `PATH`. Components call `record(resource)` with one of the manifest
kinds above **before** they create a resource. They also derive Lima names from
the budget: the runner is `r` and each server is at most 5 bytes.

## Tests

```sh
python3 -B -m unittest discover -s tools/vps-sim/harness/tests -t tools/vps-sim/harness/tests
```

These are unit tests; they do not start Lima VMs. CI runs this suite alongside
the fake emulator, DNS/ACME and scenario suites documented in the
[local-e2e guide](../../../docs/local-e2e.md#ci-and-test-tiers).

The tests mock subprocesses and use temporary directories under
`.local/artifacts/vps-sim/test-tmp/`. They create no VM, disk image or Lima
state. `test_emulator_supervisor.py` starts real loopback emulator processes
with the fake driver and stops them; it also kills a stand-in scenario process.
