# SPDX-License-Identifier: MPL-2.0
"""`vps-sim` command line."""

import argparse
import json
import os
import signal
import sys
import threading
from typing import List, Optional

import host_platform
import image_cache

from . import components, doctor, startup_diagnostics
from .checkout import CheckoutError, require_ignored, resolve_checkout
from .runs import HOLDABLE, RunError, RunStore, child_env, validate_run_id, LOG
from .sanitize import RunLog
from .system import Host

EXIT_OK, EXIT_FAILED, EXIT_USAGE, EXIT_NOT_IMPLEMENTED, EXIT_TEARDOWN = 0, 1, 2, 3, 4
SCENARIOS = ("smoke",)


def _scenarios():
    try:
        from scenarios import registry  # beside the harness package, when present
    except ModuleNotFoundError as error:
        if error.name != "scenarios":
            raise
        return {}
    return registry()


def _default_checkout(host: Host) -> str:
    return host.environ().get("VPS_SIM_CHECKOUT") or components.TOOLS_DIR


def _store(host: Host, args, log: Optional[RunLog] = None) -> RunStore:
    return RunStore(host, resolve_checkout(host, args.checkout or _default_checkout(host)), log)


def _thresholds(args) -> doctor.Thresholds:
    return doctor.Thresholds(min_disk_gib=args.min_disk_gib, min_total_ram_gib=args.min_ram_gib,
                             min_available_ram_gib=args.min_available_ram_gib)


def _workspace_memory_mib(value) -> int:
    try:
        memory_mib = int(value)
    except (TypeError, ValueError):
        raise argparse.ArgumentTypeError("workspace memory must be an integer number of MiB")
    if not 2048 <= memory_mib <= 8192:
        raise argparse.ArgumentTypeError("workspace memory must be between 2048 and 8192 MiB")
    return memory_mib


def cmd_doctor(host: Host, args) -> int:
    report = doctor.run_doctor(host, args.checkout or _default_checkout(host), _thresholds(args))
    print(report.to_json() if args.json else report.render())
    return EXIT_FAILED if report.failed else EXIT_OK


def cmd_cache(host: Host, args) -> int:
    if (host.system(), host.machine()) != ("Darwin", "arm64"):
        raise RunError("The shared base-image cache is only used on Apple Silicon Macs")
    checkout = resolve_checkout(host, args.checkout or _default_checkout(host))
    require_ignored(host, checkout, ".local/artifacts/" + image_cache.DIRECTORY + "/x")
    cache = image_cache.ImageCache(checkout.artifacts)
    try:
        result = {"entries": cache.status()} if args.cache_action == "status" else {"removed": cache.prune()}
    except (OSError, image_cache.ImageCacheError) as error:
        raise RunError("Cannot access the verified base-image cache: {}".format(error)) from error
    print(json.dumps(result, sort_keys=True))
    return EXIT_OK


def _context(store: RunStore, manifest, log: RunLog) -> components.RunContext:
    return components.RunContext(
        run_id=manifest["run_id"], checkout=manifest["checkout"], run_dir=manifest["run_dir"]["path"],
        lima_home=manifest["lima_home"]["path"], network=manifest["network"],
        env=child_env(store.host.environ(), manifest), python=manifest.get("python"), log=log,
        record=store.recorder(manifest))


def cmd_up(host: Host, args) -> int:
    if args.registry_disk_gib and host.system() != "Darwin":
        raise RunError("Run-scoped sparse APFS registry storage is Mac-only")
    report = doctor.run_doctor(host, args.checkout or _default_checkout(host), _thresholds(args))
    if report.failed:
        print(report.render(), file=sys.stderr)
        return EXIT_FAILED
    if not args.isolation_only:
        components.require("up", [components.LIMA_DRIVER, components.RUNNER_VM, components.DNS_ACME],
                           runner_cli=args.runner_cli, needs_cli=True)
    store = _store(host, args)
    manifest = store.create(report.facts)
    log = RunLog(os.path.join(manifest["run_dir"]["path"], LOG))
    store.log = log
    log("run {} created; LIMA_HOME {}".format(manifest["run_id"], manifest["lima_home"]["path"]))
    try:
        if args.registry_disk_gib:
            mount = store.create_disk_image(manifest, "registry", args.registry_disk_gib)
            log("registry storage: {} GiB sparse image mounted at {}".format(args.registry_disk_gib, mount))
        if args.isolation_only:
            print("run id: {}\nrun dir: {}\nLIMA_HOME: {}\nremove with: vps-sim down --run-id {}".format(
                manifest["run_id"], manifest["run_dir"]["path"], manifest["lima_home"]["path"],
                manifest["run_id"]))
            return EXIT_OK
        return _supervise(store, manifest, log, args)
    except BaseException as error:
        if not isinstance(error, (KeyboardInterrupt, SystemExit)):
            log("up failed: {}".format(error))
        if args.keep_on_failure:
            log("keeping run {} for inspection; remove with `vps-sim down --run-id {}`".format(
                manifest["run_id"], manifest["run_id"]))
        else:
            result = store.teardown(manifest["run_id"])
            if not result.ok:
                log("teardown incomplete: {}".format("; ".join(result.failures)))
        raise


def _supervise(store: RunStore, manifest, log: RunLog, args) -> int:
    """Foreground supervisor: owns the emulator until interrupted or `down`."""
    context = _context(store, manifest, log)
    pid = os.getpid()
    store.record(manifest, {"kind": "process", "role": "supervisor", "pid": pid,
                            "fingerprint": store.process_fingerprint(pid)})
    driver = components.create_driver(context)
    emulator = components.start_emulator(driver)
    stop = threading.Event()
    for sig in (signal.SIGINT, signal.SIGTERM):
        signal.signal(sig, lambda *_: stop.set())
    runner = dns = None
    try:
        runner = components.start_runner(context, args.runner_cli, emulator.url)
        context.runner = runner
        dns = components.start_dns_acme(context)
        log("run {} is up".format(manifest["run_id"]))
        stop.wait()
    finally:
        with store.cleanup_guard(manifest["run_id"]):
            try:
                if dns is not None:
                    dns.close()
            finally:
                try:
                    if runner is not None:
                        runner.close()
                finally:
                    emulator.close()
                    log("supervisor stopped; remove recorded resources with `vps-sim down --run-id {}`".format(
                        manifest["run_id"]))
    return EXIT_OK


def _require_run(host: Host, args):
    validate_run_id(args.run_id)
    return _store(host, args).load(args.run_id)


def cmd_run(host: Host, args) -> int:
    scenarios = _scenarios()
    if args.scenario in scenarios:
        return _run_scenario(host, args, scenarios[args.scenario])
    if not args.run_id:
        print("vps-sim: scenario {} needs --run-id".format(args.scenario), file=sys.stderr)
        return EXIT_USAGE
    _require_run(host, args)
    components.require("scenario {}".format(args.scenario),
                       [components.LIMA_DRIVER, components.RUNNER_VM, components.DNS_ACME],
                       runner_cli=args.runner_cli, needs_cli=True, needs_routing=True)
    print("vps-sim: `run smoke` only checks prerequisites of an existing run; registered scenarios: {}".format(
        ", ".join(sorted(scenarios)) or "none"), file=sys.stderr)
    return EXIT_USAGE


def _run_scenario(host: Host, args, module) -> int:
    """Create a fresh isolated run, execute the scenario, then tear down through the manifest."""
    from scenarios import framework

    if host.system() == "Linux" and args.scenario != "seed-deploy":
        raise RunError("Only seed-deploy is supported on Linux KVM")
    with startup_diagnostics.phase("preflight"):
        report = doctor.run_doctor(host, args.checkout or _default_checkout(host), _thresholds(args))
    if report.failed:
        startup_diagnostics.emit("preflight", "failed_checks",
                                 checks=[check.name for check in report.checks if check.status == doctor.FAIL])
        print(report.render(), file=sys.stderr)
        return EXIT_FAILED
    with startup_diagnostics.phase("scenario"):
        scenario = module.build()
    if args.until and args.until not in [step.name for step in scenario.steps]:
        print("vps-sim: unknown step {} for {}".format(args.until, args.scenario), file=sys.stderr)
        return EXIT_USAGE
    with startup_diagnostics.phase("source_checkout"):
        source = resolve_checkout(host, args.source or components.TOOLS_DIR).root
    options = {}
    previous = getattr(args, "previous_source", None)
    if isinstance(previous, str) and previous:
        if "previous_source" not in getattr(module, "OPTIONS", ()):
            print("vps-sim: {} does not take --previous-source".format(args.scenario), file=sys.stderr)
            return EXIT_USAGE
        options["previous_source"] = resolve_checkout(host, previous).root
    workspace_memory_mib = None
    requested_memory_mib = getattr(args, "workspace_memory_mib", None)
    if type(requested_memory_mib) is int:
        if args.scenario != "workspace-lifecycle":
            print("vps-sim: --workspace-memory-mib only applies to workspace-lifecycle", file=sys.stderr)
            return EXIT_USAGE
        workspace_memory_mib = requested_memory_mib
    elif args.scenario == "workspace-lifecycle":
        try:
            workspace_memory_mib = _workspace_memory_mib(
                host.environ().get("VPS_SIM_WORKSPACE_MEMORY_MIB", "4096"))
        except argparse.ArgumentTypeError as error:
            print("vps-sim: {}".format(error), file=sys.stderr)
            return EXIT_USAGE
    candidate_bundle = getattr(args, "candidate_bundle", None)
    if isinstance(candidate_bundle, str) and candidate_bundle:
        if "candidate_bundle" not in getattr(module, "OPTIONS", ()):
            print("vps-sim: {} does not take --candidate-bundle".format(args.scenario), file=sys.stderr)
            return EXIT_USAGE
        options["candidate_bundle"] = os.path.abspath(candidate_bundle)
    with startup_diagnostics.phase("owning_checkout"):
        store = _store(host, args)
    with startup_diagnostics.phase("run_allocation"):
        manifest = store.create(report.facts)
    run_dir = manifest["run_dir"]["path"]
    log = RunLog(os.path.join(run_dir, LOG))
    store.log = log
    context = _context(store, manifest, log)
    if workspace_memory_mib is not None:
        context.extras["workspace_memory_mib"] = workspace_memory_mib
        context.extras["local-e2e resource scaling"] = {
            "server_type": "cax21", "provider_memory_mib": 8192,
            "lima_memory_mib": workspace_memory_mib,
        }
    log("run {} scenario {} (source {})".format(manifest["run_id"], args.scenario, source))
    for option, value in options.items():
        log("{} {}".format(option.replace("_", " "), value))
    state = module.State(host=host, context=context, source_root=source,
                         runner_cli=args.runner_cli, **options)
    evidence = os.path.join(run_dir, "scenario-{}.json".format(args.scenario))
    meta = {"run_id": manifest["run_id"], "scenario": args.scenario, "host": host.machine(),
            "macos": host.mac_version(), "doctor": {k: report.facts.get(k) for k in ("python", "openssl_dir", "limactl")},
            "until": args.until, "kept": bool(args.keep)}
    if "local-e2e resource scaling" in context.extras:
        meta["local-e2e resource scaling"] = context.extras["local-e2e resource scaling"]
    result = None
    try:
        result = framework.run_scenario(scenario, state, log=log, evidence_path=evidence, meta=meta, until=args.until)
    finally:
        try:
            run = getattr(getattr(state, "driver", None), "run", None)
            if getattr(run, "guest", None) == host_platform.MAC:
                meta["base_image_preparations"] = run.image_preparations()
        except (RuntimeError, OSError, ValueError):
            log("could not read run image preparation evidence")
        try:
            with store.cleanup_guard(manifest["run_id"]):
                failures = state.closers.close_all(log, keep=bool(args.keep))
                if args.keep:
                    log("keeping run {}; remove with `vps-sim down --run-id {}`".format(
                        manifest["run_id"], manifest["run_id"]))
                    teardown = {"ok": not failures, "kept": True, "failures": failures}
                else:
                    outcome = store.teardown(manifest["run_id"])
                    teardown = {"ok": outcome.ok and not failures, "removed": outcome.removed,
                                "failures": failures + outcome.failures}
        except RunError as error:
            log("cleanup blocked: {}".format(error))
            teardown = {"ok": False, "kept": True, "failures": [str(error)]}
        if result is not None:
            result.teardown = teardown
            framework.final_evidence(evidence, result, meta)
    print(framework.render(result))
    print("evidence: {}".format(evidence))
    if not teardown["ok"]:
        return EXIT_TEARDOWN
    if result.status == framework.FAILED:
        return EXIT_FAILED
    return EXIT_NOT_IMPLEMENTED if result.status == framework.BLOCKED else EXIT_OK


def cmd_shell(host: Host, args) -> int:
    _require_run(host, args)
    components.require("shell", [components.RUNNER_VM])
    raise components.ComponentUnavailable("runner shell", ["a later issue"])


def cmd_proxy(host: Host, args) -> int:
    _require_run(host, args)
    components.require("browser proxy", [components.RUNNER_VM, components.DNS_ACME])
    raise components.ComponentUnavailable("browser proxy", ["a later issue"])


def cmd_down(host: Host, args) -> int:
    validate_run_id(args.run_id)
    store = _store(host, args)
    manifest = store.load(args.run_id)
    store.log = RunLog(os.path.join(manifest["run_dir"]["path"], LOG))
    result = store.teardown(args.run_id, purge=args.purge)
    for item in result.removed:
        print("removed: {}".format(item))
    for item in result.failures:
        print("FAILED: {}".format(item), file=sys.stderr)
    if not result.ok:
        print("teardown incomplete; resources above were left in place", file=sys.stderr)
        return EXIT_TEARDOWN
    print("run {} is down{}".format(args.run_id, "" if args.purge else
                                     "; output kept in {}".format(store.run_dir(args.run_id))))
    return EXIT_OK


def cmd_guest_status(host: Host, args) -> int:
    validate_run_id(args.run_id)
    record = _store(host, args).guest_operation_status(args.run_id)
    if record is None:
        print("run {}: no unresolved guest operation".format(args.run_id))
        return EXIT_OK
    print("run {}: unresolved guest {} operation {}; local observations: {}".format(
        args.run_id, record["operation"], record["operation_id"], ", ".join(record["observations"]) or "none"))
    if "follows" in record:
        print("run {}: continues held {} {}".format(args.run_id, record["follows"].get("operation", "restore"),
                                                    record["follows"]["operation_id"]))
    if "fenced_receipt" in record:
        settle = HOLDABLE[record["operation"]]
        print("run {}: fenced {} awaiting {}; reconcile only with the guest's clear {} receipt for operation {}".format(
            args.run_id, record["operation"], settle, settle, record["operation_id"]))
    return EXIT_TEARDOWN


def cmd_guest_reconcile(host: Host, args) -> int:
    validate_run_id(args.run_id)
    store = _store(host, args)
    manifest = store.load(args.run_id)
    store.log = RunLog(os.path.join(manifest["run_dir"]["path"], LOG))
    receipt = store.read_guest_receipt(args.receipt)
    store.reconcile_guest_operation(args.run_id, args.operation_id, receipt, accept_failed=args.accept_failed)
    store.log("run {}: guest operation {} reconciled from its completion receipt".format(
        args.run_id, args.operation_id))
    print("run {}: guest operation {} reconciled; `vps-sim down --run-id {}` may proceed".format(
        args.run_id, args.operation_id, args.run_id))
    return EXIT_OK


def cmd_list(host: Host, args) -> int:
    for manifest in _store(host, args).list_runs():
        live = sum(1 for r in manifest["resources"] if r.get("state") != "removed")
        print("{}  {:<20} {} live resource(s)  {}".format(
            manifest["run_id"], manifest.get("state"), live, manifest.get("created_at")))
    return EXIT_OK


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(prog="vps-sim", description="Local VPS simulator (macOS Lima/VZ or Linux Lima/KVM).")
    parser.add_argument("--checkout", help="owning git checkout (default: VPS_SIM_CHECKOUT or this checkout)")
    sub = parser.add_subparsers(dest="command", required=True)

    def thresholds(p):
        p.add_argument("--min-disk-gib", type=float, default=doctor.Thresholds.min_disk_gib)
        p.add_argument("--min-ram-gib", type=float, default=doctor.Thresholds.min_total_ram_gib)
        p.add_argument("--min-available-ram-gib", type=float, default=doctor.Thresholds.min_available_ram_gib)

    p = sub.add_parser("doctor", help="check host prerequisites")
    p.add_argument("--json", action="store_true")
    thresholds(p)
    p.set_defaults(func=cmd_doctor)

    p = sub.add_parser("cache", help="inspect or prune the Mac owner's verified base-image cache")
    p.add_argument("cache_action", choices=("status", "prune"))
    p.set_defaults(func=cmd_cache)

    p = sub.add_parser("up", help="create an isolated run and start the simulator")
    p.add_argument("--isolation-only", action="store_true",
                   help="only create the run directory, LIMA_HOME and manifest (no VMs)")
    p.add_argument("--runner-cli", help="native Linux Seed CLI built with EnableVpsSimulator=true (#360)")
    p.add_argument("--registry-disk-gib", type=int, default=0,
                   help="mount a run-scoped sparse APFS image of this size for registry storage")
    p.add_argument("--keep-on-failure", action="store_true")
    thresholds(p)
    p.set_defaults(func=cmd_up)

    p = sub.add_parser("run", help="run a scenario (registered scenarios create and remove their own run)")
    p.add_argument("scenario", choices=SCENARIOS + tuple(sorted(_scenarios())))
    p.add_argument("--run-id", help="existing run (only for `smoke`)")
    p.add_argument("--runner-cli", help="prebuilt native Linux simulator CLI instead of building it")
    p.add_argument("--source", help="clean git checkout to build and package (default: this tool's checkout)")
    p.add_argument("--workspace-memory-mib", type=_workspace_memory_mib,
                   help="local-e2e Lima memory for cax21 workspace VMs (2048-8192 MiB); "
                        "default: VPS_SIM_WORKSPACE_MEMORY_MIB or 4096")
    p.add_argument("--previous-source",
                   help="upgrade-rollback: clean git checkout of the previous (installed) revision; "
                        "--source is the upgrade candidate")
    p.add_argument("--candidate-bundle",
                   help="backup-restore: reuse a verified local release bundle for the candidate revision")
    p.add_argument("--until", help="stop after this step; later steps are recorded as not-run")
    p.add_argument("--keep", action="store_true", help="keep VMs and run state for inspection")
    thresholds(p)
    p.set_defaults(func=cmd_run)

    for name, func, text in (("shell", cmd_shell, "open a shell on the runner VM"),
                             ("proxy", cmd_proxy, "start the isolated browser proxy")):
        p = sub.add_parser(name, help=text)
        p.add_argument("--run-id", required=True)
        p.set_defaults(func=func)

    p = sub.add_parser("down", help="remove only the resources recorded in a run's manifest")
    p.add_argument("--run-id", required=True)
    p.add_argument("--purge", action="store_true", help="also remove the run's output directory")
    p.set_defaults(func=cmd_down)

    p = sub.add_parser("guest-status", help="show a run's unresolved guest maintenance operation")
    p.add_argument("--run-id", required=True)
    p.set_defaults(func=cmd_guest_status)

    p = sub.add_parser("guest-reconcile",
                       help="clear an uncertain guest operation from its guest completion receipt")
    p.add_argument("--run-id", required=True)
    p.add_argument("--operation-id", required=True)
    p.add_argument("--receipt", required=True,
                   help="private (0600) JSON completion receipt copied from the guest for this operation")
    p.add_argument("--accept-failed", action="store_true",
                   help="also clear a completed, quiescent operation that failed with a clear fence")
    p.set_defaults(func=cmd_guest_reconcile)

    p = sub.add_parser("list", help="list runs in this checkout")
    p.set_defaults(func=cmd_list)
    return parser


def main(argv: Optional[List[str]] = None, host: Optional[Host] = None) -> int:
    args = build_parser().parse_args(argv)
    host = host or Host()
    try:
        return args.func(host, args)
    except components.ComponentUnavailable as error:
        print("vps-sim: {}".format(error), file=sys.stderr)
        return EXIT_NOT_IMPLEMENTED
    except (RunError, CheckoutError) as error:
        print("vps-sim: {}".format(error), file=sys.stderr)
        return EXIT_FAILED
