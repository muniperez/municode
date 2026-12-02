# SPDX-License-Identifier: MPL-2.0
"""Interrupted native deploy helpers shared by the #367 scenario."""

import contextlib
import io
import json
import os
import shlex
import threading
import time

from harness import cli as harness_cli
from harness.runs import guest_operation

from . import seed_deploy
from .framework import StepFailed
from .runner_vm import WORKDIR

WRAPPER = WORKDIR + "/guest/deploy_op.py"
STATE_DIR = WORKDIR + "/deploy-operations"


def _upload_wrapper(state):
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "guest", "deploy_op.py")
    with open(path, "rb") as handle:
        state.runner.upload(handle.read(), WRAPPER, mode="0700")


def _wrapper_command(state, mode, guard_id, deploy_id, expected_revision, expected_action, expected_phase,
                     argv, *, continue_file, backup_dir=None, stop_unit=False, timeout=3600):
    _upload_wrapper(state)
    args = [WRAPPER, mode, "--state-dir", STATE_DIR, "--guard-id", guard_id, "--deploy-id", deploy_id,
            "--cli", seed_deploy.CLI, "--instance", seed_deploy.DASHBOARD,
            "--expected-revision", expected_revision, "--expected-action", expected_action,
            "--expected-phase", expected_phase, "--continue-file", continue_file]
    if backup_dir:
        args += ["--backup-dir", backup_dir]
    if stop_unit:
        args.append("--stop-unit")
    args += ["--wait-timeout", "1800", "--"] + argv
    environment = {
        "XDG_CONFIG_HOME": seed_deploy.CONFIG_HOME,
        "MUNICODE_VPS_SIM_HETZNER_API": "http://127.0.0.1:{}/v1/".format(state.remote_port),
        "NO_COLOR": "1",
    }
    script = "set -o pipefail; cd {work}; {env} python3 -B {args} </dev/null".format(
        work=WORKDIR,
        env=" ".join("{}={}".format(key, shlex.quote(value)) for key, value in sorted(environment.items())),
        args=" ".join(shlex.quote(value) for value in args))
    return state.runner.sh(script, timeout=timeout)


def _report(output):
    for line in reversed((output or "").splitlines()):
        if line.startswith("MUNICODE_DEPLOY_OPERATION "):
            try:
                report = json.loads(line[len("MUNICODE_DEPLOY_OPERATION "):])
            except ValueError:
                break
            if isinstance(report, dict) and isinstance(report.get("receipt"), dict):
                return report
    raise StepFailed("deploy supervisor produced no verified completion receipt")


def run_guarded(state, argv, *, deploy_id, expected_revision, expected_action, expected_phase,
                mode="run", backup_dir=None, continue_file=None, stop_unit=False, timeout=3600):
    """Run a deploy under a durable harness guard and confirm only its guest receipt."""
    outcome = {}

    def run():
        try:
            with guest_operation(state.context, "upgrade") as guard:
                outcome["guard_id"] = guard.operation_id
                remote_continue = continue_file or (STATE_DIR + "/" + guard.operation_id + "/continue")
                result = _wrapper_command(
                    state, mode, guard.operation_id, deploy_id, expected_revision, expected_action,
                    expected_phase, argv, continue_file=remote_continue, backup_dir=backup_dir,
                    stop_unit=stop_unit, timeout=timeout)
                if result.returncode != 0:
                    report = _report(result.output)
                    outcome["report"] = report
                    guard.confirm(report["receipt"])
                    raise StepFailed("deploy command completed with a failed host outcome")
                report = _report(result.output)
                guard.confirm(report["receipt"])
                outcome["report"] = report
        except BaseException as error:
            outcome["error"] = error

    if mode == "run":
        if stop_unit:
            raise StepFailed("stopping the deploy unit requires an interrupted rollback")
        run()
        if "error" in outcome:
            raise outcome["error"]
        return outcome["report"]

    if mode != "interrupt":
        raise StepFailed("invalid interrupted-deploy scenario inputs")
    if stop_unit and expected_action != "rollback":
        raise StepFailed("stopping the deploy unit is only supported for an interrupted rollback")
    thread = threading.Thread(target=run, name="vps-sim-deploy-interrupt", daemon=True)
    thread.start()
    remote_continue = None
    active = None
    down_exit = None
    try:
        deadline = time.monotonic() + 1800
        while time.monotonic() < deadline:
            guard_id = outcome.get("guard_id")
            if guard_id:
                remote_continue = STATE_DIR + "/" + guard_id + "/continue"
                marker = STATE_DIR + "/" + guard_id + "/active.json"
                probe = state.runner.sh("cat {} 2>/dev/null".format(shlex.quote(marker)), timeout=30)
                if probe.returncode == 0:
                    try:
                        active = json.loads(probe.output)
                    except ValueError:
                        active = {}
                    if active.get("operation_id") == deploy_id and active.get("active_state") not in (
                            "inactive", "failed", "unknown"):
                        if stop_unit and active.get("unit_stopped") is not True:
                            state.sleep(1)
                            continue
                        break
            if not thread.is_alive():
                break
            state.sleep(1)
        else:
            raise StepFailed("deploy operation did not reach an active host unit")

        if not outcome.get("guard_id") or not thread.is_alive():
            raise StepFailed("deploy operation exited before its host unit could be guarded")
        # A real `down` must fail closed while the interrupted operation guard is unresolved.
        stdout, stderr = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            code = harness_cli.main(["--checkout", state.context.checkout, "down",
                                     "--run-id", state.context.run_id], host=state.host)
        if code != harness_cli.EXIT_TEARDOWN:
            raise StepFailed("vps-sim down returned {} during active deploy, expected exit 4".format(code))
        down_exit = code
    finally:
        if remote_continue:
            state.runner.sh("touch {}".format(shlex.quote(remote_continue)), timeout=30)
        thread.join(timeout=3700)
        if thread.is_alive():
            raise StepFailed("interrupted deploy supervisor did not finish")
        if "error" in outcome:
            raise outcome["error"]
    return {"active_unit": active, "down_exit": down_exit, "deploy": outcome["report"]}
