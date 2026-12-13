# Local end-to-end scenarios

`vps-sim run SCENARIO` runs a named scenario against fresh Lima VMs and the
Hetzner emulator on this Mac. A run is local end-to-end evidence, not provider
qualification. For the design and decisions D1–D5, see the
[local VPS simulator spec](../../../docs/specs/local-vps-simulator.md).
For Apple Silicon requirements, workflow, evidence and test tiers, see the
[local end-to-end guide](../../../docs/local-e2e.md).

## Scenario status

| Scenario | Status on this branch |
| --- | --- |
| `seed-deploy` | Available (#366) |
| `upgrade-rollback` | Available (#367) |
| `backup-restore` | Available (#368) |
| `workspace-lifecycle` | Available (#369) |

The scenario registry is authoritative for what can run. `Available` means a
scenario is registered; it is not evidence that a live run passed.

```sh
PATH=/opt/homebrew/opt/openssl@3/bin:$PATH \
  tools/vps-sim/vps-sim --checkout OWNER_CHECKOUT run seed-deploy \
  [--source CLEAN_CHECKOUT] [--runner-cli LINUX_ARM64_CLI] [--until STEP] [--keep]
```

`--checkout` is the owning (non-linked) checkout whose git-ignored
`.local/artifacts/` holds run state. `--source` is the clean commit under test
and defaults to the checkout. `--until STEP` stops after that step and reports
`partial`. `--keep` leaves guest-side processes running for inspection. The
harness still records every resource, so `vps-sim down --run-id ID --purge`
removes them.

Each run writes `scenario-NAME.json` (mode 0600) in its run directory. It holds
per-step status, timings and sanitized evidence, plus the teardown result. The
exit codes are 0 for passed, 1 for failed, 3 for blocked and 4 for failed
teardown.

## seed-deploy (#366)

This scenario seeds a Municode control plane from exact local source with the
real `municode seed` CLI. It uses two VMs: runner `r` and the seed target that
the emulator creates. The steps and their dependencies are listed in the
[module docstring](seed_deploy.py). In outline:

1. Build an arm64 bundle with `build_release.py --platform linux/arm64`.
2. Build a simulator-enabled linux-arm64 CLI at the same revision.
3. Start the runner, the DNS/Pebble seam and the test-CA trust.
4. Expose the emulator privately through a relay.
5. Run `seed plan`, then `apply`, then `resume`. The CLI's host-key pin must
   equal the driver's.
6. Check the installed revision and `local-build` trust through
   `/health/version`.
7. Complete first-owner setup and approve a real `municode login --no-browser`.

To reuse a prebuilt bundle for the same clean revision, set
`VPS_SIM_BUNDLE_DIR=<release output directory>`. The scenario rejects a bundle
whose revision, dirty flag or platform differs.

## workspace-lifecycle (#369)

This scenario reuses `seed-deploy`, registers a separate Hetzner simulator
account and ARM plan through the seeded API using only
`vps-sim-test-only`, and adds simulator-only arm64 stock-Ubuntu policy to the
disposable control plane over its pinned seed SSH connection. It then creates
and lists a local-storage workspace, exercises T3 through its on-demand TLS
hostname, verifies stop/start retain the provider server ID and IPv4, stops the
workspace before deletion, and confirms deletion removed the server, Primary IP
and firewall.

The emulator is supervised for this scenario. It injects an uncertain server
create response, verifies the worker fails closed with exactly one owned
server, then makes reads of that exact server return a bounded synthetic
provider-unavailable response during workspace deletion. It waits for the
worker's deletion retries to fail closed, verifies the exact owned server is
still present, clears the fault, and removes only the labeled server and its
attached simulator resources directly through the emulator. This exercises an
unverifiable identity rather than relying on normal exact-ownership deletion
to fail, so the later emulator-loss case starts from empty provider state.
In a separate final case, the scenario kills the run-owned emulator while a
delayed server-create request is in flight. The supervisor must report `EmulatorLost`,
the durable emulator snapshot must show no server was created at that boundary,
and workspace deletion must not be reported complete while provider state is
unavailable. The emulator is not restarted over empty state; normal run teardown
removes the run-owned Lima instances after verifying the emulator process exited.
This tests local failure handling only, not provider qualification.

The T3 probe verifies TLS and transport using the runner's installed CA store.
A request timeout is retried once with a fresh launch URL; remaining failures
report only an allowlisted category such as DNS, certificate, timeout,
connection-refused, or generic transport failure. Exception text is excluded.

If workspace reconciliation fails, the scenario emits only fixed worker failure
sites, allowlisted provider action codes, and categorized Lima failure types.
Stale start-reconciliation conflicts include only a fixed predicate category;
on timeout, the scenario also reports the allowlisted startup-operation status
or `unavailable`. Unrecognized API messages are reported as `unclassified`.
Operation/resource identifiers, exception messages, user-data, and raw
container logs are never included in the report. Raw Lima host-agent logs, the
serial-log tail and `limactl start` stderr are retained separately in the
owner-only run artifact directory for local diagnosis; do not attach them to
issues or PRs.

## backup-restore (#368)

This scenario seeds from `--previous-source`, then deploys a distinct
`--source` candidate with `local-build` trust. It verifies every file in the
off-host snapshot against `backup-manifest.json`, then creates a post-backup
state change and rolls back with `--restore-database` and the exact `openAt`
acknowledgement. The rollback client is killed after its host systemd unit is
active; the unit is stopped over the instance's pinned SSH connection, teardown
must remain blocked while the restore is unresolved, and `deploy resume`
reconciles the operation. The pre-backup marker must remain and the post-backup
marker must disappear.

```sh
tools/vps-sim/vps-sim --checkout OWNER_CHECKOUT run backup-restore \
  --previous-source CLEAN_PREVIOUS_CHECKOUT --source CLEAN_CANDIDATE_CHECKOUT
```

For repeat validation, `--candidate-bundle` reuses a release bundle only when
its manifest matches the candidate's exact clean revision and `linux/arm64`.
The off-host backup stays on the disposable runner VM and is removed with the
run's Lima resources.

## upgrade-rollback (#367)

This scenario requires two clean checkouts: `--previous-source` is seeded, and
`--source` supplies the candidate bundle. It builds and applies the candidate
with the native `municode deploy` commands, kills the local apply CLI after the
host systemd unit is active, then resumes the same operation. It verifies an
off-host matched backup, creates API-backed organization markers on both sides
of the upgrade, and rolls back with the exact `openAt` timestamp and database
restore. The pre-upgrade marker must remain and the post-upgrade marker must be
gone. Teardown is attempted while the host unit is active and must fail closed
with exit 4; the harness guard is cleared only by a matching guest receipt.

```sh
tools/vps-sim/vps-sim --checkout OWNER_CHECKOUT run upgrade-rollback \
  --previous-source CLEAN_PREVIOUS_CHECKOUT --source CLEAN_CANDIDATE_CHECKOUT
```

The run owns its Lima resources and local evidence under the selected checkout's
ignored `.local/artifacts/`.

## Adding a scenario (#367, #368, #369)

1. Add a module with these members:
   - `NAME`
   - `build() -> Scenario`
   - a `State` class accepting `host`, `context`, `source_root`, `runner_cli` and
     any `OPTIONS`
   - optionally `OPTIONS`, for example `("previous_source",)` for upgrades

   Then list the module in `registry()` in `__init__.py`.
2. To reuse the seeded control plane, subclass `seed_deploy.SeedDeployState`.
   Build the scenario from `seed_deploy.STEPS`, followed by the new steps, each
   declaring its requirements. Steps return JSON evidence, raise `StepFailed`,
   or raise `Blocked([...issues])` when a seam is missing. Steps that depend on
   a blocked step are reported as blocked and do not run.
3. Gate a product seam on `capabilities.require(root, [keys])` and add a probe
   key in `capabilities.py` for anything new.
4. Register cleanup with `state.closers.add(name, fn, guest=...)`. Record
   external resources through `state.context.record(...)` so that
   `vps-sim down` can remove them after an interrupted run.
5. Add focused tests to `tests/test_scenarios.py` with `FakeRunner` and
   `make_state`.

```sh
python3 -B -m unittest discover -s tools/vps-sim/scenarios/tests -t tools/vps-sim
```
