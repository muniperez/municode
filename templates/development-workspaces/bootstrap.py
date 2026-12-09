#!/usr/bin/env python3
"""One-shot prepared-image bootstrap. Never installs tools; formats only blank new raw volumes."""
import argparse
import errno
import json
import os
from pathlib import Path
import socket
import ssl
import sys
import time
import urllib.error
import urllib.request

from runtime import (Blocked, DIAGNOSTIC_STAGES, atomic_json, canonical_remote, failure_response,
                     image_identity, load_config, workspace_t3, read_image_manifest, require, run,
                     t3_descriptor_matches)


GIT_CREDENTIAL_HELPER = "/opt/municode-workspace/git-credential.py"

FAILURE_TYPES = frozenset({"blocked", "tool_exit", "tool_timeout", "permission_denied",
                           "file_missing", "filesystem_error", "sqlite_error", "missing_field",
                           "invalid_type", "invalid_value", "missing_attribute", "adapter_error"})
TOOLS = frozenset({"systemctl", "mount", "findmnt", "umount", "git", "runuser", "age"})
TOOL_ACTIONS = frozenset({"show", "stop", "start", "freeze", "thaw"})

# Codes match the worker's existing runtime rejection taxonomy. Never forward the reason.
SUPERVISOR_REASONS = {
    "Checkout mount is missing": "checkout_mount_missing",
    "Checkout mount options are unsafe": "checkout_mount_unsafe",
    "Workspace did not become read-only": "filesystem_readonly_failed",
    "No registered checkouts": "git_no_registered_checkouts",
    "Checkout outside workspace": "git_checkout_outside_workspace",
    "Symlink checkout is unsupported": "git_checkout_symlink",
    "Repository origin changed": "git_origin_changed",
    "Work branch changed": "git_branch_changed",
    "Stale VM/generation": "runtime_identity_stale",
    "Tool unavailable or failed: systemctl": "systemctl_failed",
    "Tool unavailable or failed: mount": "mount_failed",
    "Tool unavailable or failed: findmnt": "findmnt_failed",
    "Tool unavailable or failed: umount": "umount_failed",
    "Tool unavailable or failed: git": "git_failed",
    "Tool unavailable or failed: runuser": "runuser_failed",
    "Invalid request or adapter failure": "runtime_adapter_failed",
}


def sanitize_detail(value, stages):
    value = value if isinstance(value, dict) else {}
    def allowed(key, choices, fallback=None):
        item = value.get(key)
        return item if isinstance(item, str) and item in choices else fallback
    result = dict(stage=allowed("stage", stages, "unknown"),
                  failureType=allowed("failureType", FAILURE_TYPES, "unknown"))
    for key, choices in (("tool", TOOLS), ("toolAction", TOOL_ACTIONS)):
        if (item := allowed(key, choices)) is not None:
            result[key] = item
    for key, low, high in (("exitCode", -255, 255), ("errno", 1, 4095)):
        item = value.get(key)
        if type(item) is int and low <= item <= high:
            result[key] = item
    return result


class SupervisorRefusal(Blocked):
    def __init__(self, response):
        super().__init__("Runtime supervisor refused bootstrap")
        detail = response.get("diagnostic") if isinstance(response, dict) else None
        self.diagnostic = sanitize_detail(detail, DIAGNOSTIC_STAGES)
        reason = response.get("reason") if isinstance(response, dict) else None
        self.diagnostic["reasonCode"] = (
            SUPERVISOR_REASONS.get(reason, "unrecognized_runtime_rejection")
            if isinstance(reason, str) and len(reason) <= 256 else "unrecognized_runtime_rejection")


class BootstrapFailure(Blocked):
    def __init__(self, error, stage):
        super().__init__(str(error))
        self.stage = stage
        self.error = error

    def response(self):
        if self.stage == "enrollment-ambiguous":
            detail = dict(stage="enrollment", failureType="enrollment_ambiguous")
        else:
            detail = sanitize_detail(failure_response(self.error)["diagnostic"], DIAGNOSTIC_STAGES)
            detail["stage"] = self.stage
        if isinstance(self.error, SupervisorRefusal):
            detail["supervisor"] = self.error.diagnostic
        return dict(ok=False, state="Blocked", reason="Bootstrap failed", diagnostic=detail)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        raise Blocked("Enrollment redirects are forbidden")


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate runtime response field")
        result[key] = value
    return result


def call(request, socket_path="/run/municode-workspace/control.sock"):
    deadline = time.monotonic() + 30
    last_reason = "not attempted"
    while True:
        remaining = deadline - time.monotonic()
        require(remaining > 0,
                f"Runtime control socket readiness timed out after 30 seconds ({last_reason})")
        with socket.socket(socket.AF_UNIX) as client:
            client.settimeout(min(remaining, 1))
            try:
                client.connect(socket_path)
            except OSError as error:
                if error.errno not in (errno.ENOENT, errno.ECONNREFUSED):
                    code = error.errno if type(error.errno) is int and 0 < error.errno < 4096 else "unknown"
                    raise Blocked(f"Runtime control socket connection failed (errno {code}); not retried") from None
                last_reason = "ENOENT" if error.errno == errno.ENOENT else "ECONNREFUSED"
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise Blocked(
                        f"Runtime control socket readiness timed out after 30 seconds ({last_reason})") from None
                time.sleep(min(0.1, remaining))
                continue
            # Never reconnect once any request bytes may have been sent.
            client.settimeout(600)
            client.sendall(json.dumps(request).encode() + b"\n")
            data = b""
            while not data.endswith(b"\n"):
                part = client.recv(65536)
                require(part and len(data) + len(part) <= 1048576, "Invalid runtime response")
                data += part
            response = json.loads(data, object_pairs_hook=unique_object)
            if not isinstance(response, dict) or response.get("ok") is not True:
                raise SupervisorRefusal(response)
            return response["result"]


def configure_user_git(config):
    if config["kind"] != "ephemeral" or not config.get("repositories"):
        return
    environment = dict(PATH="/usr/bin:/bin", HOME=str(Path(config["workspace"]) / "home"),
                       GIT_CONFIG_NOSYSTEM="1", GIT_TERMINAL_PROMPT="0")
    for repository in config.get("repositories", []):
        origin = canonical_remote(repository["origin"])
        if not origin.startswith("https://"):
            continue
        prefix = "credential." + origin
        for operation, key, value in (
                ("--replace-all", prefix + ".helper", ""),
                ("--add", prefix + ".helper", GIT_CREDENTIAL_HELPER),
                ("--replace-all", prefix + ".useHttpPath", "true")):
            run(["git", "config", "--global", operation, key, value], env=environment, cwd=environment["HOME"],
                user=config["uid"], group=config["gid"], extra_groups=[])


def bootstrap(config_path, enrollment_path, state_dir):
    progress = ["configuration"]
    try:
        return _bootstrap(config_path, enrollment_path, state_dir, progress)
    except Exception as error:
        raise BootstrapFailure(error, progress[0]) from error


def _bootstrap(config_path, enrollment_path, state_dir, progress):
    c, enrollment = load_config(config_path), load_config(enrollment_path)
    require(enrollment["vmId"] == c["vmId"] and enrollment["generation"] == c["generation"],
            "Enrollment generation mismatch")
    require(enrollment["expiresAt"] > time.time(), "Enrollment expired")
    require(enrollment["url"].startswith("https://"), "Enrollment requires verified HTTPS")
    state = Path(state_dir)
    state.mkdir(parents=True, mode=0o700, exist_ok=True)
    intent = state / "enrollment-intent.json"
    progress[0] = "enrollment-ambiguous"
    require(not intent.exists(), "Enrollment already attempted; reconcile ambiguous result, do not replay")
    progress[0] = "image"
    manifest, manifest_bytes = read_image_manifest()
    image_digest = image_identity(manifest, manifest_bytes)
    t3 = workspace_t3(manifest)
    request = dict(vmId=c["vmId"], generation=c["generation"],
                   operationId=enrollment["operationId"], action="bootstrap")
    progress[0] = "supervisor-start"
    run(["systemctl", "start", "municode-workspace.service"])
    progress[0] = "supervisor-action"
    ready = call(request)
    progress[0] = "git-config"
    configure_user_git(c)
    if c.get("startServices", True):
        progress[0] = "t3-start"
        run(["systemctl", "start", "municode-t3.service"])
        progress[0] = "t3-readiness"
        descriptor = None
        for attempt in range(30):
            try:
                # Loopback only, no bearer or external network needed for the public descriptor.
                opener = urllib.request.build_opener(NoRedirect())
                with opener.open("http://127.0.0.1:3773/.well-known/t3/environment", timeout=2) as response:
                    raw = response.read(65537)
                    require(len(raw) <= 65536, "Oversized T3 descriptor")
                    descriptor = json.loads(raw)
                break
            except (OSError, ValueError):
                time.sleep(1)
        require(t3_descriptor_matches(descriptor, t3), "Qualified T3 version or protocol is not ready")
        if c["kind"] == "primary":
            progress[0] = "t3-enable"
            # Only a successfully bootstrapped primary should start T3 automatically on this VM.
            run(["systemctl", "enable", "municode-t3.service"])
            try:
                run(["systemctl", "start", "municode-t3-connect.service"], timeout=15)
            except Blocked:
                # Optional enrollment readiness is probed separately; never break routine Open T3.
                pass
    # Enrollment means runtime ready, not T3 gateway authenticated. Parent registers the gateway later.
    progress[0] = "enrollment"
    body = dict(schemaVersion=1, vmId=c["vmId"], generation=c["generation"], kind=c["kind"],
                operationId=enrollment["operationId"],
                imageManifestSha256=image_digest,
                bootstrapReceipt=ready)
    atomic_json(intent, dict(vmId=c["vmId"], generation=c["generation"],
                             operationId=enrollment["operationId"], attemptedAt=time.time()))
    progress[0] = "enrollment-ambiguous"
    try:
        context = ssl.create_default_context(cafile=enrollment.get("caFile"))
        opener = urllib.request.build_opener(NoRedirect(), urllib.request.HTTPSHandler(context=context))
        request = urllib.request.Request(enrollment["url"], data=json.dumps(body).encode(),
                                         headers={"Authorization": "Bearer " + enrollment["token"],
                                                  "Content-Type": "application/json"}, method="POST")
        with opener.open(request, timeout=30) as response:
            require(response.status == 200 and len(response.read(65537)) <= 65536,
                    "Enrollment was not explicitly accepted")
        atomic_json(state / "enrollment-accepted.json", dict(type="EnrollmentAccepted",
                    vmId=c["vmId"], generation=c["generation"],
                    operationId=enrollment["operationId"]))
    except Exception as error:
        raise Blocked("Enrollment result ambiguous or rejected; reconcile at control plane") from error
    finally:
        Path(enrollment_path).unlink(missing_ok=True)
    return dict(type="EnrollmentAccepted", vmId=c["vmId"], generation=c["generation"])


def probe(device, provider_device_id):
    # Read-only initial trusted attached-volume probe; parent persists UUID before admitting a writer.
    import stat
    path = Path(device)
    require(str(path).startswith("/dev/disk/by-id/") and path.name == provider_device_id,
            "Expected provider device identity required")
    require(stat.S_ISBLK(path.stat().st_mode), "Expected block device unavailable")
    require(run(["blkid", "-s", "TYPE", "-o", "value", device]) == "ext4", "Existing ext4 required")
    fs_uuid = run(["blkid", "-s", "UUID", "-o", "value", device])
    require(fs_uuid, "Filesystem UUID unavailable")
    return dict(schemaVersion=1, type="VolumeProbe", providerDeviceId=provider_device_id,
                device=device, filesystemUuid=fs_uuid, filesystem="ext4", formatted=False)


def block_signatures(device):
    """Return low-level signatures (filesystem, RAID, partition table); blkid exits 2 for none."""
    import subprocess
    try:
        found = subprocess.run(["blkid", "-p", "-o", "export", device], text=True, capture_output=True,
                               timeout=60, check=False)
    except (OSError, subprocess.SubprocessError) as error:
        raise Blocked("Tool unavailable or failed: blkid") from error
    if found.returncode == 2:
        return {}
    require(found.returncode == 0, "Cannot inspect the volume signature")
    return dict(line.split("=", 1) for line in found.stdout.splitlines() if "=" in line)


FORMAT_LOCK = "/run/municode-workspace/volume-format.lock"


def format_volume(device, provider_device_id):
    """Create ext4 once on a blank volume the worker just created; idempotent on retry."""
    import fcntl
    import stat
    path = Path(device)
    require(str(path).startswith("/dev/disk/by-id/") and path.name == provider_device_id,
            "Expected provider device identity required")
    require(stat.S_ISBLK(path.stat().st_mode), "Expected block device unavailable")
    resolved = str(path.resolve())
    Path(FORMAT_LOCK).parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    lock = os.open(FORMAT_LOCK, os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600)
    try:
        # A retry after a management SSH timeout must not race a format that is still running on the
        # guest, or adopt its half-written filesystem. mkfs inherits the lock so it is held until it exits.
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise Blocked("A volume format is still in progress; retry later")
        with open("/proc/mounts") as mounts:
            sources = {line.split()[0] for line in mounts if line.strip()}
        require(device not in sources and resolved not in sources, "Refusing to format a mounted device")
        signatures = block_signatures(device)
        if signatures.get("TYPE") == "ext4":
            return probe(device, provider_device_id)
        require(not signatures, "Refusing to format a volume that already has a signature")
        # No -F: mkfs refuses mounted or partitioned devices on its own as well. The volume is new and blank,
        # so skip the whole-device discard and defer inode/journal zeroing to keep mkfs well inside the
        # worker's management command timeout regardless of volume size.
        run(["mkfs.ext4", "-q", "-E", "nodiscard,lazy_itable_init=1,lazy_journal_init=1",
             "-L", "workspaces-ws", device], timeout=1800, pass_fds=(lock,))
        return dict(probe(device, provider_device_id), formatted=True)
    finally:
        os.close(lock)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("bootstrap", "volume-probe", "volume-format"))
    parser.add_argument("--config", default="/etc/municode-workspace/runtime.json")
    parser.add_argument("--enrollment", default="/run/municode-workspace/enrollment.json")
    parser.add_argument("--state-dir", default="/var/lib/municode-workspace")
    parser.add_argument("--device")
    parser.add_argument("--provider-device-id")
    args = parser.parse_args()
    require(os.geteuid() == 0, "Bootstrap requires root over pinned management SSH")
    os.umask(0o077)
    try:
        if args.action == "volume-probe":
            result = probe(args.device, args.provider_device_id)
        elif args.action == "volume-format":
            result = format_volume(args.device, args.provider_device_id)
        else:
            result = bootstrap(args.config, args.enrollment, args.state_dir)
        print(json.dumps(dict(ok=True, result=result), sort_keys=True))
    except BootstrapFailure as error:
        print(json.dumps(error.response(), sort_keys=True))
        sys.exit(1)
    except Blocked as error:
        print(json.dumps(dict(ok=False, state=error.state, reason=str(error))))
        sys.exit(1)


if __name__ == "__main__":
    main()
