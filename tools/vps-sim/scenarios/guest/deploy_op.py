# SPDX-License-Identifier: MPL-2.0
"""Supervise a native deploy CLI operation on the simulator runner."""

import argparse
import base64
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import select
import signal
import shlex
import stat
import subprocess
import sys
import time

MARKER = "MUNICODE_DEPLOY_OPERATION "
TOKEN = re.compile(r"[0-9a-f]{32}\Z")
REVISION = re.compile(r"(?:[a-f0-9]{40}|[a-f0-9]{64})\Z")
BUSY_STATES = frozenset(("inactive", "failed", "unknown"))


def _private(path, payload):
    temporary = path.with_name(path.name + ".tmp-" + str(os.getpid()))
    fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, "wb") as handle:
        handle.write((json.dumps(payload, sort_keys=True) + "\n").encode())
        handle.flush()
        os.fsync(handle.fileno())
    os.replace(temporary, path)
    directory = os.open(path.parent, os.O_RDONLY)
    try:
        os.fsync(directory)
    finally:
        os.close(directory)


def _read(path):
    with open(path, "rb") as handle:
        value = json.loads(handle.read().decode("utf-8"))
    if not isinstance(value, dict):
        raise ValueError("invalid deploy operation record")
    return value


def _validate(args):
    if not TOKEN.fullmatch(args.guard_id or ""):
        raise ValueError("invalid harness operation id")
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_-]{0,79}", args.deploy_id or ""):
        raise ValueError("invalid deploy operation id")
    if not REVISION.fullmatch(args.expected_revision or ""):
        raise ValueError("invalid expected source revision")
    if not re.fullmatch(r"[A-Za-z0-9.-]{1,253}", args.instance or ""):
        raise ValueError("invalid instance name")
    if args.mode not in ("supervise", "reconcile") and not args.argv:
        raise ValueError("deploy command is missing")
    if args.mode not in ("supervise", "reconcile") and args.argv[:2] != ["deploy", args.expected_action]:
        raise ValueError("deploy command does not match the guarded action")
    if (args.expected_action, args.expected_phase) not in (("apply", "committed"), ("rollback", "rolled-back")):
        raise ValueError("deploy action and expected phase do not match")


def _status(args, operation=None):
    command = [args.cli, "deploy", "status"]
    command += ["--instance", args.instance] if operation is None else [operation]
    command.append("--json")
    result = subprocess.run(command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                            timeout=90, check=False)
    if result.returncode != 0:
        return None
    try:
        value = json.loads(result.stdout)
    except (UnicodeDecodeError, ValueError):
        return None
    return value if isinstance(value, dict) else None


def _host_operation(status):
    host = status.get("hostOperation") if isinstance(status, dict) else None
    return host if isinstance(host, dict) else None


def _busy(host):
    unit = host.get("unit") if isinstance(host, dict) else None
    state = unit.get("activeState") if isinstance(unit, dict) else None
    return isinstance(state, str) and state not in BUSY_STATES


def _stopped(host):
    unit = host.get("unit") if isinstance(host, dict) else None
    state = unit.get("activeState") if isinstance(unit, dict) else None
    return isinstance(state, str) and state in BUSY_STATES


def _write_log(path, argv, *, timeout):
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, "wb") as output:
        return subprocess.run(argv, stdin=subprocess.DEVNULL, stdout=output, stderr=subprocess.STDOUT,
                              timeout=timeout, check=False).returncode


def _stop_unit(args):
    command = _pinned_ssh_prefix(args)
    unit = "municode-deploy-{}.service".format(args.deploy_id)
    if not re.fullmatch(r"municode-deploy-[A-Za-z0-9][A-Za-z0-9_-]{0,79}\.service", unit):
        raise RuntimeError("invalid deploy unit name")
    command += ["systemctl", "stop", unit]
    result = subprocess.run(command, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                            stderr=subprocess.DEVNULL, timeout=180, check=False)
    if result.returncode != 0:
        raise RuntimeError("could not stop the pinned deploy unit")
    state_command = _pinned_ssh_prefix(args) + ["systemctl", "show", "-p", "ActiveState", "--value", unit]
    state = subprocess.run(state_command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                           stderr=subprocess.DEVNULL, timeout=60, check=False)
    if state.returncode != 0 or state.stdout.decode("ascii", "replace").strip() not in BUSY_STATES:
        raise RuntimeError("pinned deploy unit did not stop after the interruption")


def _pinned_ssh_prefix(args):
    config_home = os.environ.get("XDG_CONFIG_HOME")
    if not config_home or not re.fullmatch(r"[A-Za-z0-9.-]{1,253}", args.instance or ""):
        raise RuntimeError("cannot identify the pinned instance connection")
    instance_dir = Path(config_home) / "municode" / "instances" / args.instance
    entry = _read(instance_dir / "instance.json")
    ssh = entry.get("ssh")
    if not isinstance(ssh, dict):
        raise RuntimeError("instance has no pinned SSH connection")
    destination = ssh.get("destination")
    identity = ssh.get("identityFile")
    if not isinstance(destination, str) or not destination.startswith("root@"):
        raise RuntimeError("instance is not registered for root SSH")
    try:
        address = ipaddress.IPv4Address(destination.removeprefix("root@"))
    except ipaddress.AddressValueError:
        raise RuntimeError("instance has an invalid SSH address")
    if not isinstance(identity, str) or not os.path.isabs(identity) or os.path.islink(identity):
        raise RuntimeError("instance has no usable SSH identity")
    try:
        identity_stat = os.stat(identity, follow_symlinks=False)
    except OSError:
        raise RuntimeError("instance has no usable SSH identity")
    if not stat.S_ISREG(identity_stat.st_mode) or stat.S_IMODE(identity_stat.st_mode) & 0o077:
        raise RuntimeError("instance SSH identity is not owner-only")
    known_hosts = instance_dir / "known_hosts"
    if known_hosts.is_symlink() or not known_hosts.is_file() \
            or stat.S_IMODE(known_hosts.stat().st_mode) & 0o077:
        raise RuntimeError("instance has no pinned SSH host key")
    try:
        fields = known_hosts.read_text(encoding="utf-8").strip().split()
        key = base64.b64decode(fields[2], validate=True) if len(fields) == 3 else b""
    except (OSError, ValueError, IndexError):
        key = b""
        fields = []
    fingerprint = "SHA256:" + base64.b64encode(hashlib.sha256(key).digest()).decode("ascii").rstrip("=")
    if (len(fields) != 3 or fields[0] != "municode-instance"
            or ssh.get("hostFingerprint") != fingerprint):
        raise RuntimeError("instance SSH host key does not match the recorded pin")
    return [
        "ssh", "-F", "none", "-T",
        "-o", "StdinNull=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=20",
        "-o", "StrictHostKeyChecking=yes", "-o", "HostKeyAlias=municode-instance",
        "-o", "UserKnownHostsFile=" + str(known_hosts), "-o", "GlobalKnownHostsFile=none",
        "-o", "KnownHostsCommand=none", "-o", "VerifyHostKeyDNS=no", "-o", "CheckHostIP=no",
        "-o", "HashKnownHosts=no", "-o", "UpdateHostKeys=no", "-o", "ControlPath=none",
        "-o", "ForwardAgent=no", "-o", "ForwardX11=no", "-o", "ClearAllForwardings=yes",
        "-o", "GSSAPIDelegateCredentials=no", "-o", "ForkAfterAuthentication=no",
        "-o", "Tunnel=no", "-o", "PermitLocalCommand=no", "-o", "RemoteCommand=none",
        "-o", "SessionType=default", "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none",
        "-i", identity, "root@" + str(address),
    ]


def _unit_watch_command(args):
    unit = "municode-deploy-{}.service".format(args.deploy_id)
    if not re.fullmatch(r"municode-deploy-[A-Za-z0-9][A-Za-z0-9_-]{0,79}\.service", unit):
        raise RuntimeError("invalid deploy unit name")
    polls = max(1, int(args.wait_timeout * 20))
    script = (
        "for i in $(seq 1 {polls}); do "
        "state=$(systemctl show -p ActiveState --value {unit} 2>/dev/null || true); "
        "case \"$state\" in active|activating|reloading) printf 'ACTIVE:%s\\n' \"$state\"; exit 0;; esac; "
        "sleep 0.05; done; exit 1"
    ).format(polls=polls, unit=shlex.quote(unit))
    return _pinned_ssh_prefix(args) + ["bash -c " + shlex.quote(script)]


def _wait_for_active_unit(args, process):
    watcher = subprocess.Popen(
        _unit_watch_command(args), stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
        stderr=subprocess.DEVNULL, close_fds=True)
    deadline = time.monotonic() + args.wait_timeout
    try:
        while time.monotonic() < deadline:
            ready, _, _ = select.select([watcher.stdout], [], [], 0.05)
            if ready:
                line = watcher.stdout.readline().decode("ascii", "replace").strip()
                if line.startswith("ACTIVE:"):
                    active_state = line.split(":", 1)[1]
                    if active_state not in ("active", "activating", "reloading") or process.poll() is not None:
                        return None, False, False
                    os.kill(process.pid, signal.SIGKILL)
                    process.wait(timeout=30)
                    unit_stopped = False
                    if args.stop_unit:
                        _stop_unit(args)
                        unit_stopped = True
                    return active_state, True, unit_stopped
            if process.poll() is not None:
                return None, False, False
            if watcher.poll() is not None:
                raise RuntimeError("pinned deploy unit monitor ended before the unit became active")
        raise RuntimeError("deploy operation did not reach an active host unit")
    finally:
        if watcher.poll() is None:
            watcher.terminate()
            try:
                watcher.wait(timeout=5)
            except subprocess.TimeoutExpired:
                watcher.kill()
                watcher.wait(timeout=5)
        if watcher.stdout:
            watcher.stdout.close()


def _supervise(args, directory):
    request = _read(directory / "request.json")
    mode = request["mode"]
    expected_action = request["expected_action"]
    expected_phase = request["expected_phase"]
    command = [args.cli] + request["argv"]
    if mode == "interrupt":
        with open(directory / "apply.log", "wb") as output:
            process = subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=output,
                                       stderr=subprocess.STDOUT, close_fds=True)
        try:
            active_state, interrupted_client, unit_stopped = _wait_for_active_unit(args, process)
        except BaseException:
            if process.poll() is None:
                os.kill(process.pid, signal.SIGKILL)
                process.wait(timeout=30)
            raise
        if not interrupted_client:
            if process.poll() is None:
                os.kill(process.pid, signal.SIGKILL)
                process.wait(timeout=30)
            if process.returncode is not None:
                raise RuntimeError("deploy command exited before the host unit became active")
            raise RuntimeError("deploy command did not start a verifiable host unit")
        status = _status(args, args.deploy_id)
        host = _host_operation(status)
        active = {"operation_id": args.deploy_id,
                  "phase": host.get("phase") if host and host.get("operationId") == args.deploy_id else None,
                  "active_state": active_state}
        if unit_stopped:
            active["unit_stopped"] = True
        _private(directory / "active.json", active)
        release = Path(request["continue_file"])
        release_deadline = time.monotonic() + args.wait_timeout
        while not release.exists() and time.monotonic() < release_deadline:
            time.sleep(0.25)
        if not release.exists():
            raise RuntimeError("scenario did not release the interrupted deploy")
        resume_code = _write_log(directory / "resume.log",
                                 [args.cli, "deploy", "resume", args.deploy_id, "--json"], timeout=3600)
        apply_code = None
        active_seen = active
    else:
        apply_code = _write_log(directory / "operation.log", command, timeout=3600)
        resume_code = None
        active_seen = None
        unit_stopped = False

    status = _status(args, args.deploy_id)
    host = _host_operation(status)
    operation = status.get("operation") if isinstance(status, dict) else None
    unit_active = _busy(host)
    version = status.get("publicVersion") if isinstance(status, dict) else None
    exact_revision = isinstance(version, dict) and version.get("sourceRevision") == args.expected_revision
    complete = (isinstance(host, dict) and host.get("operationId") == args.deploy_id
                and host.get("phase") == expected_phase and not unit_active and exact_revision)
    if isinstance(operation, dict):
        complete = complete and (operation.get("execution") or {}).get("action") == expected_action
    else:
        complete = False
    command_succeeded = resume_code == 0 if mode == "interrupt" else apply_code == 0
    receipt = {"schema": 1, "operation_id": args.guard_id, "operation": "upgrade", "state": "completed",
               "outcome": "succeeded" if complete and command_succeeded else "failed",
               "maintenance": "fenced" if unit_active else "clear"}
    backup_dir = request.get("backup_dir")
    backup_verified = False
    if backup_dir:
        expected_backup = os.path.join(backup_dir, args.deploy_id, "backup-manifest.json")
        backup_verified = os.path.isfile(expected_backup) and os.path.getsize(expected_backup) > 0
    _private(directory / "done.json", {
        "receipt": receipt, "operation_id": args.deploy_id, "phase": host.get("phase") if host else None,
        "source_revision": version.get("sourceRevision") if isinstance(version, dict) else None,
        "unit_active": unit_active, "interrupted_client": mode == "interrupt",
        "unit_stopped": unit_stopped,
        "apply_client_exit": apply_code, "resume_exit": resume_code, "active_unit": active_seen,
        "offhost_backup_verified": backup_verified})


def _reconcile_completed(args, directory):
    request = _read(directory / "request.json")
    request_argv = request.get("argv")
    if (request.get("mode") != "interrupt" or request.get("expected_action") != "rollback"
            or request.get("expected_phase") != "rolled-back" or (directory / "done.json").exists()):
        raise RuntimeError("deploy operation is not eligible for completed-rollback reconciliation")
    if not isinstance(request_argv, list) or request_argv[:3] != ["deploy", "rollback", args.deploy_id] \
            or "--restore-database" not in request_argv:
        raise RuntimeError("deploy request does not match the restore operation")

    def completed_status():
        status = _status(args, args.deploy_id)
        host = _host_operation(status)
        operation = status.get("operation") if isinstance(status, dict) else None
        execution = operation.get("execution") if isinstance(operation, dict) else None
        version = status.get("publicVersion") if isinstance(status, dict) else None
        unit = host.get("unit") if isinstance(host, dict) else None
        unit_active = unit.get("activeState") if isinstance(unit, dict) else None
        complete = (
            isinstance(host, dict) and host.get("operationId") == args.deploy_id
            and host.get("phase") == args.expected_phase and unit_active in BUSY_STATES
            and isinstance(version, dict) and version.get("sourceRevision") == args.expected_revision
            and isinstance(execution, dict) and execution.get("action") == args.expected_action
            and execution.get("restoreDatabase") is True
        )
        if not complete:
            raise RuntimeError("deploy status does not prove the expected completed, quiescent restore")
        return host, version

    completed_status()
    result = subprocess.run(
        [args.cli, "deploy", "resume", args.deploy_id, "--json"],
        stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
        timeout=3600, check=False)
    if result.returncode != 0:
        raise RuntimeError("deploy resume did not confirm the completed restore")
    try:
        resumed = json.loads(result.stdout)
    except (UnicodeDecodeError, ValueError):
        raise RuntimeError("deploy resume returned no completion status")
    resumed_host = _host_operation(resumed)
    if (not isinstance(resumed_host, dict) or resumed_host.get("operationId") != args.deploy_id
            or resumed_host.get("phase") != args.expected_phase):
        raise RuntimeError("deploy resume returned a different host operation")
    host, version = completed_status()
    unit_active = host["unit"]["activeState"]
    receipt = {"schema": 1, "operation_id": args.guard_id, "operation": "upgrade", "state": "completed",
               "outcome": "succeeded", "maintenance": "clear"}
    report = {
        "receipt": receipt, "operation_id": args.deploy_id, "phase": host["phase"],
        "source_revision": version["sourceRevision"], "unit_active": unit_active,
        "interrupted_client": False, "unit_stopped": False, "resume_exit": 0,
        "reconciled_after_supervisor_failure": True,
    }
    _private(directory / "done.json", report)
    print(MARKER + json.dumps(report, sort_keys=True), flush=True)


def _wait(args):
    directory = Path(args.state_dir) / args.guard_id
    directory.mkdir(mode=0o700, parents=True, exist_ok=False)
    os.chmod(directory, 0o700)
    request = {"argv": args.argv, "mode": args.mode, "expected_action": args.expected_action,
               "expected_phase": args.expected_phase, "continue_file": args.continue_file,
               "backup_dir": args.backup_dir, "stop_unit": getattr(args, "stop_unit", False)}
    _private(directory / "request.json", request)
    child = subprocess.Popen([sys.executable, "-B", os.path.abspath(__file__), "supervise",
                              "--state-dir", args.state_dir, "--guard-id", args.guard_id,
                              "--deploy-id", args.deploy_id, "--cli", args.cli,
                              "--instance", args.instance, "--expected-revision", args.expected_revision,
                              "--expected-action", args.expected_action, "--expected-phase", args.expected_phase,
                              "--continue-file", args.continue_file,
                              "--supervise-mode", args.mode,
                              "--wait-timeout", str(args.wait_timeout)] +
                              (["--backup-dir", args.backup_dir] if args.backup_dir else []) +
                              (["--stop-unit"] if getattr(args, "stop_unit", False) else []),
                             stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                             close_fds=True, start_new_session=True)
    deadline = time.monotonic() + args.wait_timeout + 3700
    done = directory / "done.json"
    while not done.exists() and time.monotonic() < deadline:
        if child.poll() is not None:
            raise RuntimeError("deploy supervisor stopped without a completion receipt")
        time.sleep(0.5)
    if not done.exists():
        raise RuntimeError("deploy supervisor timed out")
    report = _read(done)
    print(MARKER + json.dumps(report, sort_keys=True), flush=True)
    return 0 if report["receipt"]["outcome"] == "succeeded" else 1


def _parse(argv):
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=("run", "interrupt", "supervise", "reconcile"))
    parser.add_argument("--supervise-mode", choices=("run", "interrupt"))
    parser.add_argument("--state-dir", required=True)
    parser.add_argument("--guard-id", required=True)
    parser.add_argument("--deploy-id", required=True)
    parser.add_argument("--cli", required=True)
    parser.add_argument("--instance", required=True)
    parser.add_argument("--expected-revision", required=True)
    parser.add_argument("--expected-action", choices=("apply", "rollback"), required=True)
    parser.add_argument("--expected-phase", choices=("committed", "rolled-back"), required=True)
    parser.add_argument("--continue-file", required=True)
    parser.add_argument("--backup-dir")
    parser.add_argument("--stop-unit", action="store_true")
    parser.add_argument("--wait-timeout", type=int, default=1800)
    args, remainder = parser.parse_known_args(argv)
    args.argv = remainder[1:] if remainder[:1] == ["--"] else remainder
    _validate(args)
    if args.mode == "supervise" and args.supervise_mode not in ("run", "interrupt"):
        raise ValueError("invalid supervisor mode")
    if args.stop_unit and not (args.mode == "interrupt"
                               or args.mode == "supervise" and args.supervise_mode == "interrupt"):
        raise ValueError("--stop-unit is only valid for an interrupted deploy")
    if args.stop_unit and args.expected_action != "rollback":
        raise ValueError("--stop-unit is only valid for an interrupted rollback")
    if args.mode not in ("supervise", "reconcile") and not args.argv:
        raise ValueError("deploy command is missing")
    return args


def main(argv=None):
    os.umask(0o077)
    args = _parse(list(sys.argv[1:] if argv is None else argv))
    if args.mode == "supervise":
        directory = Path(args.state_dir) / args.guard_id
        _supervise(args, directory)
        return 0
    if args.mode == "reconcile":
        directory = Path(args.state_dir) / args.guard_id
        _reconcile_completed(args, directory)
        return 0
    return _wait(args)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        print("deploy operation failed: {}".format(type(error).__name__), file=sys.stderr)
        sys.exit(1)
