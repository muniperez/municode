# SPDX-License-Identifier: MPL-2.0
"""`workspace-lifecycle`: exercise a simulator-only arm64 workspace end to end."""

import hashlib
import json
import os
import re
import shlex
import signal
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from typing import Any, Dict, Iterable, Optional

from . import capabilities, seed_deploy
from .framework import Scenario, Step, StepFailed
from .runner_vm import WORKDIR

NAME = "workspace-lifecycle"
IMAGE_ID = "ubuntu-arm64-sim"
PROFILE_ID = "sim-arm64"
PLAN_NAME = "vps-sim-arm64"
SERVER_TYPE = "cax21"
REGION = "fsn1"
WORKSPACE_TIMEOUT = 1800
UNCERTAIN_CREATE_TIMEOUT = 300
OUTCOME_UNKNOWN_FAULT = {"method": "POST", "path": "/v1/servers", "kind": "outcome_unknown"}
IN_FLIGHT_FAULT = {"method": "POST", "path": "/v1/servers", "kind": "delay", "seconds": 30}
UNCERTAIN_DELETE_IDENTITY_FAULT = {"method": "GET", "kind": "http", "status": 503, "times": 100}

_RECONCILE_STALE_PREDICATES = {
    "No current start operation can be reconciled.": "no_current_operation",
    "Operation no longer targets this workspace generation.": "operation_target_mismatch",
    "Wait for the current workspace operation or worker lease before reconciliation.": (
        "operation_or_lease_active"),
    "Only a blocked failed start with a retained compute reservation can be reconciled.": (
        "workspace_state_not_reconcilable"),
    "Operation evidence cannot be reconciled safely.": "operation_evidence_unreadable",
}


class WorkspaceLifecycleState(seed_deploy.SeedDeployState):
    """The seed scenario state plus workspace lifecycle evidence."""


def _token_file() -> str:
    return seed_deploy.OWNER_DIR + "/workspace-lifecycle.token"


_API_CLIENT = r"""
import json, sys, urllib.error, urllib.request
method, url, token_path = sys.argv[1:]
token = open(token_path, encoding="utf-8").read().strip()
headers = {"Accept": "application/json", "Authorization": "Bearer " + token}
body = sys.stdin.buffer.read()
if body:
    headers["Content-Type"] = "application/json"
request = urllib.request.Request(url, data=body or None, method=method, headers=headers)
try:
    response = urllib.request.urlopen(request, timeout=60)
    status, payload = response.status, response.read()
except urllib.error.HTTPError as error:
    status, payload = error.code, error.read()
try:
    value = json.loads(payload) if payload else None
except (ValueError, UnicodeError):
    value = None
print(json.dumps({"status": status, "body": value}, separators=(",", ":")))
"""

_T3_PROBE = r"""
import http.cookiejar, json, socket, ssl, sys, urllib.error, urllib.request
url = sys.stdin.read()
failure = None
try:
    opener = urllib.request.build_opener(
        urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    with opener.open(url, timeout=90) as response:
        status = response.status
except urllib.error.HTTPError as error:
    status = error.code
except (urllib.error.URLError, OSError) as error:
    reason = getattr(error, "reason", error)
    if isinstance(reason, ssl.SSLCertVerificationError):
        failure = "tls_certificate_verification_failed"
    elif isinstance(reason, ssl.SSLError):
        failure = "tls_handshake_failed"
    elif isinstance(reason, socket.gaierror):
        failure = "dns_resolution_failed"
    elif isinstance(reason, (TimeoutError, socket.timeout)):
        failure = "request_timeout"
    elif isinstance(reason, ConnectionRefusedError):
        failure = "connection_refused"
    else:
        failure = "transport_error"
print(json.dumps({"failure": failure, "status": None if failure else status}))
"""

_WORKSPACE_STATE_CATEGORIES = {
    "workspace_delete_compute_unverified": "delete_compute_unverified",
    "workspace_delete_confirmation_missing": "delete_confirmation_missing",
    "workspace_delete_identity_mismatch": "delete_identity_mismatch",
    "workspace_delete_intent_missing": "delete_intent_missing",
    "workspace_delete_quiescence_missing": "delete_quiescence_missing",
    "workspace_delete_reconciliation_required": "delete_reconciliation_required",
    "workspace_unenrolled_data_unconfirmed": "unenrolled_data_unconfirmed",
    "workspace_unenrolled_delete_required": "unenrolled_delete_required",
}
_WORKSPACE_MESSAGE_CATEGORIES = {
    "Local disk deletion no longer targets a stopped primary.": "delete_target_not_stopped",
    "A never-started local workspace unexpectedly owns compute.": "delete_unexpected_compute",
    "The retained VPS placement or IP changed.": "delete_server_identity_mismatch",
    "Provider inventory contains unexpected local compute resources.": "delete_inventory_mismatch",
    "Provider inventory still contains local workspace compute.": "delete_compute_still_present",
    "Local VPS absence is not confirmed.": "delete_compute_still_present",
    "The recorded workspace provider account or volume changed. Contact an operator; no volume was deleted.": (
        "delete_recorded_account_or_volume_mismatch"),
}


def _api(state: WorkspaceLifecycleState, method: str, path: str, body: Optional[Dict[str, Any]] = None,
         expected: Iterable[int] = (200,)) -> Any:
    url = "https://{}{}".format(seed_deploy.API, path)
    script = "python3 -c {} {} {} {}".format(
        shlex.quote(_API_CLIENT), shlex.quote(method), shlex.quote(url), shlex.quote(_token_file()))
    payload = b"" if body is None else json.dumps(body, separators=(",", ":")).encode("utf-8")
    result = state.runner.sh(script, timeout=120, input_bytes=payload)
    if result.returncode:
        raise StepFailed("control-plane API request failed")
    try:
        response = json.loads(result.output)
    except (ValueError, TypeError) as error:
        raise StepFailed("control-plane API returned invalid JSON") from error
    status, value = response.get("status"), response.get("body")
    expected = tuple(expected)
    if status not in expected:
        code = ""
        message = None
        if isinstance(value, dict):
            error = value.get("error")
            if isinstance(error, dict):
                code = error.get("code") or ""
                message = error.get("message")
            code = code or value.get("code") or ""
            message = message or value.get("message")
        detail = "control-plane API request returned HTTP {}{}".format(
            status, " ({})".format(code) if code else "")
        if (status == 409 and code == "workspace_operation_stale"
                and path.split("?", 1)[0].endswith("/reconcile-start")):
            predicate = (_RECONCILE_STALE_PREDICATES.get(message, "unclassified")
                         if isinstance(message, str) else "unclassified")
            detail += " [stale_predicate={}]".format(predicate)
        raise StepFailed(detail)
    return value


def _stale_reconcile_predicate(error: StepFailed) -> str:
    marker = "[stale_predicate="
    text = str(error)
    if marker not in text:
        return "unclassified"
    return text.split(marker, 1)[1].split("]", 1)[0]


def _startup_operation_status(state: WorkspaceLifecycleState, workspace_id: str) -> str:
    try:
        workspace = _get_workspace(state, workspace_id)
        status = _vm(state, workspace).get("startupOperationStatus")
    except StepFailed:
        return "unavailable"
    return status if status in ("pending", "running", "failed") else "unavailable"


def _emulator(state: WorkspaceLifecycleState, method: str, path: str, body: Optional[Dict[str, Any]] = None):
    data = None if body is None else json.dumps(body, separators=(",", ":")).encode("utf-8")
    request = urllib.request.Request(
        state.emulator.url + path, data=data, method=method,
        headers={"Authorization": "Bearer " + seed_deploy.SIM_TOKEN,
                 **({"Content-Type": "application/json"} if data is not None else {})})
    try:
        with urllib.request.urlopen(request, timeout=15) as response:
            payload = response.read()
            return response.status, json.loads(payload) if payload else None
    except urllib.error.HTTPError as error:
        payload = error.read()
        try:
            value = json.loads(payload) if payload else None
        except ValueError:
            value = None
        return error.code, value
    except (OSError, urllib.error.URLError) as error:
        raise StepFailed("Hetzner emulator is unavailable") from error


def _set_faults(state: WorkspaceLifecycleState, rules) -> None:
    base = state.emulator.url.split("/v1/", 1)[0]
    request = urllib.request.Request(
        base + "/__vps-sim/faults",
        data=json.dumps({"faults": list(rules)}, separators=(",", ":")).encode("utf-8"),
        method="POST",
        headers={"Authorization": "Bearer " + seed_deploy.SIM_TOKEN, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(request, timeout=15) as response:
            if response.status != 201:
                raise StepFailed("Hetzner emulator rejected fault injection")
    except (OSError, urllib.error.URLError) as error:
        raise StepFailed("Hetzner emulator is unavailable") from error


def _clear_faults(state: WorkspaceLifecycleState) -> None:
    base = state.emulator.url.split("/v1/", 1)[0]
    request = urllib.request.Request(
        base + "/__vps-sim/faults", method="DELETE",
        headers={"Authorization": "Bearer " + seed_deploy.SIM_TOKEN})
    try:
        with urllib.request.urlopen(request, timeout=15) as response:
            if response.status != 204:
                raise StepFailed("Hetzner emulator fault state could not be cleared")
    except (OSError, urllib.error.URLError) as error:
        raise StepFailed("Hetzner emulator is unavailable") from error


def _fault_state(state: WorkspaceLifecycleState) -> Dict[str, Any]:
    base = state.emulator.url.split("/v1/", 1)[0]
    request = urllib.request.Request(
        base + "/__vps-sim/faults", headers={"Authorization": "Bearer " + seed_deploy.SIM_TOKEN})
    try:
        with urllib.request.urlopen(request, timeout=15) as response:
            if response.status != 200:
                raise StepFailed("Hetzner emulator fault state is unavailable")
            return json.loads(response.read())
    except (OSError, urllib.error.URLError) as error:
        raise StepFailed("Hetzner emulator is unavailable") from error


_CONFIGURE_POLICY = r"""
import json, os, stat, sys
account, plan, region, sku = json.loads(sys.stdin.buffer.read())
path = "/etc/municode/config/municode.json"
info = os.lstat(path)
if not stat.S_ISREG(info.st_mode):
    raise SystemExit("policy is not a regular file")
with open(path, encoding="utf-8") as handle:
    document = json.load(handle)
now = __import__("datetime").datetime.now(__import__("datetime").timezone.utc).isoformat(timespec="seconds")
workspaces = document.setdefault("DevelopmentWorkspaces", {})
profiles = workspaces.setdefault("Profiles", {})
profiles["sim-arm64"] = {
    "MemoryGiB": 8, "CpuCount": 4, "ComputeHourlyRate": 0.05,
    "AllowedPlanIds": [plan], "DefaultPlanIdsForNewWorkspaces": [plan],
    "AllowedSkus": [sku], "AllowedRegions": [region]
}
images = workspaces.setdefault("Images", {})
images["ubuntu-arm64-sim"] = {
    "DisplayName": "Ubuntu 24.04 ARM64 (local simulator)", "Source": "ubuntu",
    "ProviderImageId": "1002", "Architecture": "linux/arm64",
    "ProviderAccountId": account, "AllowedRegions": [region], "Enabled": True,
    "RuntimeQualified": True, "QualifiedAt": now, "T3ConnectForNewWorkspaces": True
}
workspaces["Currency"] = "USD"
workspaces["PricingUpdatedAt"] = now
workspaces["MaxPricingAgeDays"] = 365
temporary = path + ".vps-sim-pending"
fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, stat.S_IMODE(info.st_mode))
try:
    with os.fdopen(fd, "w", encoding="utf-8") as handle:
        json.dump(document, handle, indent=2)
        handle.write("\n")
        handle.flush()
        os.fsync(handle.fileno())
    os.chown(temporary, info.st_uid, info.st_gid)
    os.replace(temporary, path)
    directory = os.open(os.path.dirname(path), os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(directory)
    finally:
        os.close(directory)
finally:
    if os.path.exists(temporary):
        os.unlink(temporary)
"""

_WORKER_FAILURE_LOG = r"""
import json, re, subprocess

template = (
    "Workspace operation ({OperationKind}) failed at step {Step}; "
    "exception type {ExceptionType}; HTTP status {HttpStatusCode}; failure site {FailureSite}; "
    "provider action status {ProviderActionStatus}; provider action error code {ProviderActionErrorCode}; "
    "provider failure type {ProviderFailureType}; provider failure stage {ProviderFailureStage}; "
    "provider failure exit code {ProviderFailureExitCode}; "
    "provider failure category {ProviderFailureCategory}. Reconciliation is required."
)
pattern = re.compile(
    r"Workspace operation \((start|stop|resume-local)\) failed at step "
    r"([A-Za-z0-9_-]+); exception type ([A-Za-z0-9_.+`]+); HTTP status "
    r"(?:([1-5][0-9]{2})|<null>|\(null\)|null)?; failure site ([A-Za-z0-9_-]+); "
    r"provider action status (error|running|success|<null>|\(null\)|null); "
    r"provider action error code ([A-Za-z0-9_-]+|<null>|\(null\)|null); "
    r"provider failure type ([A-Za-z0-9_-]+|<null>|\(null\)|null); "
    r"provider failure stage ([A-Za-z0-9_-]+|<null>|\(null\)|null); "
    r"provider failure exit code (-?[0-9]{1,3}|<null>|\(null\)|null); "
    r"provider failure category ([A-Za-z0-9_-]+|<null>|\(null\)|null)\. Reconciliation is required\."
)
allowed_kinds = {"start", "stop", "resume-local"}
allowed_exception_types = {
    "ArgumentException", "Exception", "HttpRequestException", "InvalidOperationException",
    "JsonException", "KeyNotFoundException", "TimeoutException", "WorkspaceOperationFailureException",
}
allowed_failure_sites = {
    "primary_ip_invariant", "provider_action_failed", "server_absent",
    "server_ownership_mismatch", "server_placement_mismatch", "unclassified",
}
allowed_action_statuses = {"error", "running", "success"}
allowed_action_error_codes = {
    "action_failed", "driver_error", "invalid_input", "locked", "not_found", "other",
    "resource_in_use", "server_error", "unsupported_operation", "volume_busy",
}
allowed_failure_types = {
    "driver_error", "lima_address_unavailable", "lima_cleanup_required", "lima_driver_error",
    "lima_inspect_failed", "lima_ownership", "lima_process_failed", "lima_process_start_failed",
    "lima_process_timeout", "lima_snapshot_unavailable", "lima_unsupported", "os_error",
    "other", "unexpected",
}
allowed_failure_stages = {
    "limactl_create", "limactl_start", "limactl_stop", "limactl_delete", "limactl_list",
    "limactl_info", "limactl_shell", "limactl_copy", "lima_other", "other",
}
allowed_failure_categories = {
    "disk_full", "memory_pressure", "insufficient_memory", "insufficient_cpu",
    "host_permission_denied", "port_conflict", "network_failure", "virtualization_unavailable",
    "vz_error", "image_download_failed", "image_verification_failed", "image_unavailable",
    "dependency_missing", "socket_path_too_long", "instance_name_collision",
    "unsupported_architecture", "unsupported_vm_type", "invalid_configuration", "startup_timeout", "other",
}

def summary(kind, step, exception_type, http_status, failure_site, action_status, action_error_code,
            failure_type, failure_stage, failure_exit_code, failure_category):
    if (not isinstance(kind, str) or kind not in allowed_kinds
            or not isinstance(step, str) or not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", step)):
        return None
    if (not isinstance(exception_type, str) or exception_type not in allowed_exception_types
            or not isinstance(failure_site, str) or failure_site not in allowed_failure_sites):
        return None
    if http_status is not None and (not isinstance(http_status, (str, int))
                                    or not re.fullmatch(r"[1-5][0-9]{2}", str(http_status))):
        return None
    if action_status is not None and (not isinstance(action_status, str) or action_status not in allowed_action_statuses):
        return None
    if (action_error_code is not None
            and (not isinstance(action_error_code, str) or action_error_code not in allowed_action_error_codes)):
        return None
    if failure_type is not None and (not isinstance(failure_type, str) or failure_type not in allowed_failure_types):
        return None
    if failure_stage is not None and (
        not isinstance(failure_stage, str) or failure_stage not in allowed_failure_stages
    ):
        return None
    if failure_exit_code is not None:
        if type(failure_exit_code) is int:
            pass
        elif isinstance(failure_exit_code, str) and re.fullmatch(r"-?[0-9]{1,3}", failure_exit_code):
            failure_exit_code = int(failure_exit_code)
        else:
            return None
        if not -255 <= failure_exit_code <= 255:
            return None
    if failure_category is not None and (
        not isinstance(failure_category, str) or failure_category not in allowed_failure_categories
    ):
        return None
    return {
        "available": True, "operation_kind": kind, "step": step,
        "exception_type": exception_type,
        "http_status": None if http_status is None else str(http_status),
        "failure_site": failure_site, "provider_action_status": action_status,
        "provider_action_error_code": action_error_code, "provider_failure_type": failure_type,
        "provider_failure_stage": failure_stage, "provider_failure_exit_code": failure_exit_code,
        "provider_failure_category": failure_category,
    }

def nullable(value):
    return None if value in (None, "null", "<null>", "(null)") else value

def emit_unavailable(reason):
    print(json.dumps({"available": False, "reason": reason}, separators=(",", ":")))

listing = subprocess.run(
    ["docker", "ps", "-q", "--filter", "label=com.docker.compose.service=worker"],
    capture_output=True, text=True, check=False,
)
if listing.returncode:
    emit_unavailable("worker_container_listing_failed")
    raise SystemExit(0)
service_ids = listing.stdout.split()
if not service_ids:
    emit_unavailable("worker_container_not_found")
    raise SystemExit(0)
log_read_failed = False
for service_id in service_ids:
    logs = subprocess.run(
        ["docker", "logs", "--since", "15m", "--tail", "500", service_id],
        capture_output=True, text=True, check=False,
    )
    if logs.returncode:
        log_read_failed = True
        continue
    for line in (logs.stdout + "\n" + logs.stderr).splitlines():
        try:
            record = json.loads(line)
        except (ValueError, TypeError):
            record = {}
        properties = record.get("State") or record.get("Properties") or record.get("properties") or {}
        if isinstance(properties, dict):
            original_format = properties.get("{OriginalFormat}") or properties.get("OriginalFormat")
            if original_format == template:
                details = summary(
                    properties.get("OperationKind"), properties.get("Step"),
                    properties.get("ExceptionType"), properties.get("HttpStatusCode"),
                    properties.get("FailureSite"), nullable(properties.get("ProviderActionStatus")),
                    nullable(properties.get("ProviderActionErrorCode")),
                    nullable(properties.get("ProviderFailureType")),
                    nullable(properties.get("ProviderFailureStage")),
                    nullable(properties.get("ProviderFailureExitCode")),
                    nullable(properties.get("ProviderFailureCategory")),
                )
                if details:
                    print(json.dumps(details, separators=(",", ":")))
                    raise SystemExit(0)
        messages = [record.get(key) for key in ("Message", "RenderedMessage", "message", "renderedMessage")]
        messages = [message for message in messages if isinstance(message, str)]
        if not messages:
            messages = [line]
        for message in messages:
            match = pattern.search(message)
            if match:
                (kind, step, exception_type, http_status, failure_site, action_status,
                 action_error_code, failure_type, failure_stage, failure_exit_code,
                 failure_category) = match.groups()
                details = summary(kind, step, exception_type, http_status, failure_site,
                                  nullable(action_status), nullable(action_error_code), nullable(failure_type),
                                  nullable(failure_stage), nullable(failure_exit_code), nullable(failure_category))
                if details:
                    print(json.dumps(details, separators=(",", ":")))
                    raise SystemExit(0)
emit_unavailable("worker_logs_unavailable" if log_read_failed else "worker_failure_record_not_found")
"""


def _target_ssh(state: WorkspaceLifecycleState, remote_script: str, input_bytes: bytes = b"", timeout: int = 180):
    key_dir = "{}/municode/seed/{}".format(seed_deploy.CONFIG_HOME, state.operation_id)
    key, known_hosts = key_dir + "/id_ed25519", key_dir + "/known_hosts"
    args = [
        "ssh", "-F", "/dev/null", "-T", "-o", "BatchMode=yes", "-o", "IdentitiesOnly=yes",
        "-o", "StrictHostKeyChecking=yes", "-o", "CheckHostIP=yes", "-o", "ConnectTimeout=20",
        "-o", "PasswordAuthentication=no", "-o", "KbdInteractiveAuthentication=no", "-o", "ForwardAgent=no",
        "-o", "ClearAllForwardings=yes", "-o", "HostKeyAlgorithms=ssh-ed25519", "-o", "UpdateHostKeys=no",
        "-o", "GlobalKnownHostsFile=/dev/null", "-o", "UserKnownHostsFile=" + known_hosts,
        "-i", key, "root@" + state.target["ipv4"],
        "env -i HOME=/root PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin /bin/sh -c "
        + shlex.quote(remote_script)
    ]
    command = " ".join(shlex.quote(value) for value in args)
    result = state.runner.sh(command, timeout=timeout, input_bytes=input_bytes)
    if result.returncode:
        raise StepFailed("pinned SSH operation on the simulator control plane failed")
    return result.output


def _worker_failure_diagnostic(state: WorkspaceLifecycleState) -> str:
    try:
        output = _target_ssh(
            state, "python3 -c {}".format(shlex.quote(_WORKER_FAILURE_LOG)), timeout=60)
        summary = json.loads(output.strip().splitlines()[-1])
    except (StepFailed, ValueError, IndexError, TypeError):
        return "worker failure details unavailable"
    if not isinstance(summary, dict) or summary.get("available") is not True:
        reason = summary.get("reason") if isinstance(summary, dict) else None
        allowed_reasons = {
            "worker_container_listing_failed", "worker_container_not_found",
            "worker_logs_unavailable", "worker_failure_record_not_found",
        }
        return ("worker failure details unavailable ({})".format(reason)
                if reason in allowed_reasons else "worker failure details unavailable")
    kind, step, exception_type, failure_site = (summary.get(key) for key in
                                                ("operation_kind", "step", "exception_type", "failure_site"))
    if (kind not in ("start", "stop", "resume-local")
            or not isinstance(step, str) or not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", step)
            or not isinstance(exception_type, str) or exception_type not in {
                "ArgumentException", "Exception", "HttpRequestException", "InvalidOperationException",
                "JsonException", "KeyNotFoundException", "TimeoutException", "WorkspaceOperationFailureException",
            }
            or not isinstance(failure_site, str) or failure_site not in {
                "primary_ip_invariant", "provider_action_failed", "server_absent",
                "server_ownership_mismatch", "server_placement_mismatch", "unclassified",
            }):
        return "worker failure details unavailable"
    status = summary.get("http_status")
    if status is not None and (not isinstance(status, str) or not re.fullmatch(r"[1-5][0-9]{2}", status)):
        return "worker failure details unavailable"
    action_status = summary.get("provider_action_status")
    action_error_code = summary.get("provider_action_error_code")
    failure_type = summary.get("provider_failure_type")
    failure_stage = summary.get("provider_failure_stage")
    failure_exit_code = summary.get("provider_failure_exit_code")
    failure_category = summary.get("provider_failure_category")
    if action_status is not None and (not isinstance(action_status, str)
                                      or action_status not in ("error", "running", "success")):
        return "worker failure details unavailable"
    if action_error_code is not None and (not isinstance(action_error_code, str) or action_error_code not in {
        None, "action_failed", "driver_error", "invalid_input", "locked", "not_found", "other",
        "resource_in_use", "server_error", "unsupported_operation", "volume_busy",
    }):
        return "worker failure details unavailable"
    if failure_type is not None and (not isinstance(failure_type, str) or failure_type not in {
        None, "driver_error", "lima_address_unavailable", "lima_cleanup_required", "lima_driver_error",
        "lima_inspect_failed", "lima_ownership", "lima_process_failed", "lima_process_start_failed",
        "lima_process_timeout", "lima_snapshot_unavailable", "lima_unsupported", "os_error", "other",
        "unexpected",
    }):
        return "worker failure details unavailable"
    if failure_stage is not None and failure_stage not in {
        "limactl_create", "limactl_start", "limactl_stop", "limactl_delete", "limactl_list",
        "limactl_info", "limactl_shell", "limactl_copy", "lima_other", "other",
    }:
        return "worker failure details unavailable"
    if failure_exit_code is not None and (
        type(failure_exit_code) is not int or not -255 <= failure_exit_code <= 255
    ):
        return "worker failure details unavailable"
    if failure_category is not None and failure_category not in {
        "disk_full", "memory_pressure", "insufficient_memory", "insufficient_cpu",
        "host_permission_denied", "port_conflict", "network_failure", "virtualization_unavailable",
        "vz_error", "image_download_failed", "image_verification_failed", "image_unavailable",
        "dependency_missing", "socket_path_too_long", "instance_name_collision",
        "unsupported_architecture", "unsupported_vm_type", "invalid_configuration",
        "startup_timeout", "other",
    }:
        return "worker failure details unavailable"
    detail = "worker {} step {}: {} ({})".format(kind, step, exception_type, failure_site)
    if action_status == "error":
        detail += "; provider action error {}".format(action_error_code or "unknown")
        if failure_type is not None:
            detail += " ({})".format(failure_type)
        if failure_stage is not None:
            detail += "; Lima stage {}".format(failure_stage)
        if failure_exit_code is not None:
            detail += " exit {}".format(failure_exit_code)
        if failure_category is not None:
            detail += "; Lima category {}".format(failure_category)
    http = " (HTTP {})".format(status) if status is not None else ""
    return detail + http


def step_register_workspace_provider(state: WorkspaceLifecycleState) -> Dict[str, Any]:
    state.capabilities.require(state.source_root, ["simulator-arm64-workspaces", "provider-endpoint-guard"])
    identity = _api(state, "GET", "/api/me")
    organizations = (identity or {}).get("organizations", [])
    organization_id = state.facts.get("organization_id")
    if not organization_id or not any(item.get("id") == organization_id for item in organizations):
        raise StepFailed("owner-bootstrap organization is not accessible to the CLI token")
    account = _api(state, "POST", "/api/providers", {
        "organizationId": organization_id,
        "name": "Local Hetzner simulator",
        "providerType": "hetzner",
        "credential": seed_deploy.SIM_TOKEN,
    }, expected=(201,))
    account_id = account.get("id") if isinstance(account, dict) else None
    if not account_id:
        raise StepFailed("provider registration returned no account identifier")
    plan = _api(state, "POST", "/api/plans", {
        "organizationId": organization_id, "providerAccountId": account_id,
        "name": PLAN_NAME, "region": REGION, "sku": SERVER_TYPE, "image": "1002",
        "buildPlatform": "linux/arm64", "enabled": True,
    }, expected=(201,))
    plan_id = plan.get("id") if isinstance(plan, dict) else None
    if not plan_id:
        raise StepFailed("provider plan registration returned no identifier")
    patch_input = json.dumps([account_id, plan_id, REGION, SERVER_TYPE], separators=(",", ":")).encode("utf-8")
    command = "python3 -c {} && /usr/local/sbin/municode-compose up -d --force-recreate api worker".format(
        shlex.quote(_CONFIGURE_POLICY))
    _target_ssh(state, command, patch_input)
    selection_path = "/api/development-workspaces/selections?" + urllib.parse.urlencode(
        {"organizationId": organization_id})
    deadline = time.monotonic() + 180
    chosen = None
    while time.monotonic() < deadline:
        try:
            selection = _api(state, "GET", selection_path)
        except StepFailed:
            state.sleep(3)
            continue
        options = selection.get("options", []) if isinstance(selection, dict) else []
        chosen = next((item for item in options if item.get("imageId") == IMAGE_ID
                       and item.get("planId") == plan_id and item.get("sku") == SERVER_TYPE), None)
        if selection.get("available") and chosen is not None:
            break
        state.sleep(3)
    if chosen is None:
        raise StepFailed("simulator-only arm64 workspace selection is unavailable")
    state.facts.update(organization_id=organization_id, provider_account_id=account_id, plan_id=plan_id)
    return {"provider": "hetzner", "plan_region": REGION, "plan_sku": SERVER_TYPE,
            "build_platform": plan.get("buildPlatform"), "image_id": IMAGE_ID,
            "storage": "local-only", "credential": "synthetic"}


def step_supervise_emulator(state: WorkspaceLifecycleState) -> Dict[str, Any]:
    """Reattach to seed-deploy's run-owned loss-detecting emulator."""
    state.emulator.close()
    state.emulator = state.components.attach_supervised_emulator(state.context)
    state.runner.emulator_url = state.emulator.url
    state.closers.add("supervised emulator", state.emulator.close)
    return {"supervised": True, "loss_detection": "EmulatorLost"}


def step_lima_driver(state: WorkspaceLifecycleState) -> Dict[str, Any]:
    evidence = seed_deploy.step_lima_driver(state)
    scaling = state.context.extras.get("local-e2e resource scaling")
    if scaling is not None:
        evidence["local-e2e resource scaling"] = scaling
    return evidence


def _workspace_path(state: WorkspaceLifecycleState, workspace_id: str) -> str:
    return "/api/development-workspaces/{}?{}".format(
        urllib.parse.quote(workspace_id, safe=""),
        urllib.parse.urlencode({"organizationId": state.facts["organization_id"]}))


def _get_workspace(state: WorkspaceLifecycleState, workspace_id: str) -> Dict[str, Any]:
    result = _api(state, "GET", _workspace_path(state, workspace_id))
    if not isinstance(result, dict):
        raise StepFailed("workspace read returned an invalid response")
    return result


def _wait_workspace(state: WorkspaceLifecycleState, workspace_id: str, *, phase: str,
                    desired: Optional[str] = None, timeout: int = WORKSPACE_TIMEOUT) -> Dict[str, Any]:
    deadline = time.monotonic() + timeout
    while True:
        workspace = _get_workspace(state, workspace_id)
        if workspace.get("phase") == phase and (desired is None or workspace.get("desiredState") == desired):
            return workspace
        error = workspace.get("errorCode")
        if error and workspace.get("phase") not in ("stopping", "starting", "deleting", "provisioning"):
            detail = "workspace {} ended in {} ({})".format(
                workspace_id, workspace.get("phase"), error)
            if error == "workspace_reconciliation_required":
                detail += "; " + _worker_failure_diagnostic(state)
            raise StepFailed(detail)
        if time.monotonic() >= deadline:
            raise StepFailed("workspace {} did not reach {}".format(workspace_id, phase))
        state.sleep(5)


def _workspace_state_category(workspace: Dict[str, Any]) -> str:
    message = workspace.get("errorMessage")
    if isinstance(message, str) and message in _WORKSPACE_MESSAGE_CATEGORIES:
        return _WORKSPACE_MESSAGE_CATEGORIES[message]
    error = workspace.get("errorCode")
    if isinstance(error, str) and error in _WORKSPACE_STATE_CATEGORIES:
        return _WORKSPACE_STATE_CATEGORIES[error]
    return {
        "blocked": "worker_blocked",
        "deleting": "deletion_pending",
        "draining": "stop_pending",
        "provisioning": "start_pending",
        "starting": "start_pending",
        "stopping": "stop_pending",
    }.get(workspace.get("phase"), "unexpected_state")


def _wait_workspace_deleted(state: WorkspaceLifecycleState, workspace_id: str, *, timeout: int) -> Dict[str, Any]:
    deadline = time.monotonic() + timeout
    while True:
        current = _get_workspace(state, workspace_id)
        if current.get("phase") == "deleted":
            return current
        if current.get("phase") == "blocked" or current.get("errorCode"):
            raise StepFailed("workspace deletion blocked ({})".format(_workspace_state_category(current)))
        if time.monotonic() >= deadline:
            raise StepFailed("workspace deletion timed out ({})".format(_workspace_state_category(current)))
        state.sleep(5)


def _create_workspace(state: WorkspaceLifecycleState, *, name: str) -> Dict[str, Any]:
    created = _api(state, "POST", "/api/development-workspaces", {
        "organizationId": state.facts["organization_id"], "name": name, "imageId": IMAGE_ID,
        "profile": PROFILE_ID, "planId": state.facts["plan_id"], "volumeSizeGb": 0,
        "idempotencyKey": uuid.uuid4().hex, "startPrimaryVm": True, "externalStorage": False,
    }, expected=(201,))
    if not isinstance(created, dict) or not created.get("id"):
        raise StepFailed("workspace creation returned no workspace identifier")
    return created


def _vm(state: WorkspaceLifecycleState, workspace: Dict[str, Any]) -> Dict[str, Any]:
    vm_id = workspace.get("primaryVmId")
    if not vm_id:
        raise StepFailed("workspace has no primary VM identifier")
    values = _api(state, "GET", "/api/development-workspaces/{}/vms?{}".format(
        urllib.parse.quote(workspace["id"], safe=""),
        urllib.parse.urlencode({"organizationId": state.facts["organization_id"]})))
    if not isinstance(values, list):
        raise StepFailed("workspace VM list is invalid")
    result = next((item for item in values if item.get("id") == vm_id), None)
    if result is None:
        raise StepFailed("workspace primary VM is missing")
    return result


def _emulator_resources(state: WorkspaceLifecycleState, resource: str) -> list:
    status, payload = _emulator(state, "GET", resource)
    if status != 200 or not isinstance(payload, dict) or not isinstance(payload.get(resource), list):
        raise StepFailed("Hetzner emulator {} inventory is unavailable".format(resource))
    return payload[resource]


def _owned(resources, organization_id: str, workspace_id: str):
    return [item for item in resources
            if (item.get("labels") or {}).get("managed-by") == "municode"
            and (item.get("labels") or {}).get("organization") == organization_id
            and (item.get("labels") or {}).get("workspace") == workspace_id
            and (item.get("labels") or {}).get("kind") == "primary"]


def _server_address(state: WorkspaceLifecycleState, server_id: str) -> Optional[str]:
    status, payload = _emulator(state, "GET", "servers/" + urllib.parse.quote(server_id, safe=""))
    if status != 200 or not isinstance(payload, dict):
        return None
    server = payload.get("server") or {}
    return (((server.get("public_net") or {}).get("ipv4") or {}).get("ip"))


def step_create_and_list(state: WorkspaceLifecycleState) -> Dict[str, Any]:
    created = _create_workspace(state, name="Simulator arm64 lifecycle")
    state.facts["workspace_id"] = created["id"]
    workspace = _wait_workspace(state, created["id"], phase="ready", desired="running")
    listed = _api(state, "GET", "/api/development-workspaces?"
                   + urllib.parse.urlencode({"organizationId": state.facts["organization_id"]}))
    if not isinstance(listed, list) or not any(item.get("id") == created["id"] for item in listed):
        raise StepFailed("created workspace is missing from the organization workspace list")
    if (workspace.get("volumeStatus") != "local" or workspace.get("volumeSizeGb") != 0
            or workspace.get("providerVolumeId") is not None or workspace.get("storageLayout") != 3):
        raise StepFailed("workspace did not use local primary storage")
    vm = _vm(state, workspace)
    if vm.get("sku") != SERVER_TYPE or vm.get("providerServerId") is None:
        raise StepFailed("workspace primary VM is not the selected simulator arm64 server")
    state.facts.update(provider_server_id=str(vm["providerServerId"]), initial_ipv4=_server_address(
        state, str(vm["providerServerId"])))
    if not state.facts["initial_ipv4"]:
        raise StepFailed("workspace server has no emulator IPv4 address")
    return {"workspace_id": created["id"], "phase": workspace.get("phase"),
            "desired_state": workspace.get("desiredState"), "server_id": str(vm["providerServerId"]),
            "ipv4": state.facts["initial_ipv4"], "storage": workspace.get("volumeStatus"),
            "volume_size_gb": workspace.get("volumeSizeGb"), "external_volume": False}


def step_t3(state: WorkspaceLifecycleState) -> Dict[str, Any]:
    workspace = _get_workspace(state, state.facts["workspace_id"])
    vm = _vm(state, workspace)
    path = "/api/development-workspaces/{}/vms/{}/launch".format(
        urllib.parse.quote(workspace["id"], safe=""), urllib.parse.quote(vm["id"], safe=""))
    for attempt in range(2):
        launch = _api(state, "POST", path, {"generation": vm["generation"], "service": "t3"})
        url = launch.get("url") if isinstance(launch, dict) else None
        if not isinstance(url, str) or not url.startswith("https://"):
            raise StepFailed("gateway did not issue an HTTPS T3 launch URL")
        result = state.runner.sh("python3 -c {}".format(shlex.quote(_T3_PROBE)), timeout=120,
                                 input_bytes=url.encode("utf-8"))
        if result.returncode:
            raise StepFailed("T3 gateway request probe failed")
        try:
            probe_result = json.loads(result.output)
        except (ValueError, AttributeError):
            probe_result = {}
        failure = probe_result.get("failure")
        if failure == "request_timeout" and attempt == 0:
            continue
        if failure in {
            "tls_certificate_verification_failed", "tls_handshake_failed",
            "dns_resolution_failed", "request_timeout", "connection_refused", "transport_error",
        }:
            raise StepFailed("T3 gateway request failed ({})".format(failure))
        status = probe_result.get("status")
        if status != 200:
            raise StepFailed("T3 gateway returned HTTP {}".format(status))
        from urllib.parse import urlsplit
        return {"t3_http": status, "gateway_host": urlsplit(url).hostname, "tls_verified": True,
                "attempts": attempt + 1}


def step_stop_start(state: WorkspaceLifecycleState) -> Dict[str, Any]:
    workspace_id = state.facts["workspace_id"]
    org_id = state.facts["organization_id"]
    base = "/api/development-workspaces/{}".format(urllib.parse.quote(workspace_id, safe=""))
    query = "?" + urllib.parse.urlencode({"organizationId": org_id})
    _api(state, "POST", base + "/stop" + query)
    stopped = _wait_workspace(state, workspace_id, phase="stopped", desired="stopped", timeout=900)
    stopped_vm = _vm(state, stopped)
    if str(stopped_vm.get("providerServerId")) != state.facts["provider_server_id"]:
        raise StepFailed("workspace stop replaced or lost its provider server")
    if _server_address(state, state.facts["provider_server_id"]) != state.facts["initial_ipv4"]:
        raise StepFailed("workspace stop changed its provider IPv4")
    _api(state, "POST", base + "/start" + query)
    started = _wait_workspace(state, workspace_id, phase="ready", desired="running", timeout=WORKSPACE_TIMEOUT)
    started_vm = _vm(state, started)
    address = _server_address(state, state.facts["provider_server_id"])
    if (str(started_vm.get("providerServerId")) != state.facts["provider_server_id"]
            or address != state.facts["initial_ipv4"]):
        raise StepFailed("workspace start did not retain the same provider server and IPv4")
    return {"stopped_phase": stopped.get("phase"), "started_phase": started.get("phase"),
            "same_server_id": True, "same_ipv4": True}


def _delete_workspace(state: WorkspaceLifecycleState, workspace_id: str) -> Dict[str, Any]:
    path = "/api/development-workspaces/{}?{}".format(
        urllib.parse.quote(workspace_id, safe=""),
        urllib.parse.urlencode({"organizationId": state.facts["organization_id"],
                                "confirmPermanentDeletion": "true"}))
    response = _api(state, "DELETE", path, expected=(200, 202))
    return response if isinstance(response, dict) else {}


def _stop_workspace(state: WorkspaceLifecycleState, workspace_id: str) -> Dict[str, Any]:
    path = "/api/development-workspaces/{}/stop?{}".format(
        urllib.parse.quote(workspace_id, safe=""),
        urllib.parse.urlencode({"organizationId": state.facts["organization_id"]}))
    _api(state, "POST", path)
    return _wait_workspace(state, workspace_id, phase="stopped", desired="stopped", timeout=900)


def _stop_unenrolled_uncertain_create(state: WorkspaceLifecycleState, workspace_id: str,
                                      workspace: Dict[str, Any]) -> Dict[str, Any]:
    vm = _vm(state, workspace)
    reconcile_path = "/api/development-workspaces/{}/vms/{}/reconcile-start?{}".format(
        urllib.parse.quote(workspace_id, safe=""), urllib.parse.quote(vm["id"], safe=""),
        urllib.parse.urlencode({"organizationId": state.facts["organization_id"]}))
    reconcile_deadline = time.monotonic() + 180
    stale_predicates = {}
    while True:
        try:
            _api(state, "POST", reconcile_path, {"generation": vm["generation"]})
            break
        except StepFailed as error:
            if "HTTP 409 (workspace_operation_stale)" not in str(error):
                raise StepFailed("uncertain create reconciliation was refused") from error
            predicate = _stale_reconcile_predicate(error)
            stale_predicates[predicate] = stale_predicates.get(predicate, 0) + 1
            if time.monotonic() >= reconcile_deadline:
                summary = ",".join("{}:{}".format(key, stale_predicates[key])
                                   for key in sorted(stale_predicates))
                operation_status = _startup_operation_status(state, workspace_id)
                raise StepFailed("uncertain create reconciliation timed out "
                                 "(stale_predicates={}; startup_operation_status={})".format(
                                     summary, operation_status)) from error
            state.sleep(2)

    stop_path = "/api/development-workspaces/{}/stop?{}".format(
        urllib.parse.quote(workspace_id, safe=""),
        urllib.parse.urlencode({"organizationId": state.facts["organization_id"]}))
    deadline = time.monotonic() + 180
    while True:
        try:
            _api(state, "POST", stop_path)
            break
        except StepFailed as error:
            if "HTTP 409 (workspace_transition_in_progress)" not in str(error):
                raise
            if time.monotonic() >= deadline:
                raise StepFailed("uncertain create stop timed out waiting for transition admission") from error
            state.sleep(2)

    deadline = time.monotonic() + UNCERTAIN_CREATE_TIMEOUT
    while True:
        stopped = _get_workspace(state, workspace_id)
        if (stopped.get("phase") == "blocked" and stopped.get("desiredState") == "stopped"
                and stopped.get("errorCode") == "workspace_unenrolled_delete_required"):
            return stopped
        if stopped.get("errorCode") and stopped.get("phase") not in ("draining", "stopping"):
            raise StepFailed("uncertain create stop ended in an unexpected workspace state ({})".format(
                _workspace_state_category(stopped)))
        if time.monotonic() >= deadline:
            raise StepFailed("uncertain create stop timed out before the local-data deletion fence ({})".format(
                _workspace_state_category(stopped)))
        state.sleep(5)


def _assert_provider_resources_removed(state: WorkspaceLifecycleState, workspace_id: str) -> Dict[str, int]:
    organization_id = state.facts["organization_id"]
    counts = {
        "servers": len(_owned(_emulator_resources(state, "servers"), organization_id, workspace_id)),
        "primary_ips": len(_owned(_emulator_resources(state, "primary_ips"), organization_id, workspace_id)),
        "firewalls": len(_owned(_emulator_resources(state, "firewalls"), organization_id, workspace_id)),
    }
    if any(counts.values()):
        raise StepFailed("deleted workspace still owns emulator resources")
    return counts


def _assert_uncertain_delete_fails_closed(
        state: WorkspaceLifecycleState, workspace_id: str, server_id: str) -> Dict[str, Any]:
    path = "/v1/servers/{}".format(urllib.parse.quote(server_id, safe=""))
    fault = dict(UNCERTAIN_DELETE_IDENTITY_FAULT, path=path)
    _set_faults(state, [fault])
    try:
        _delete_workspace(state, workspace_id)
        deadline = time.monotonic() + UNCERTAIN_CREATE_TIMEOUT
        while True:
            workspace = _get_workspace(state, workspace_id)
            if workspace.get("phase") == "deleted":
                raise StepFailed("uncertain workspace deletion unexpectedly completed")
            if workspace.get("phase") == "delete_failed":
                if workspace.get("errorCode") != "workspace_delete_reconciliation_required":
                    raise StepFailed("uncertain workspace deletion failed for an unexpected reason")
                break
            if workspace.get("errorCode") not in (None, "workspace_delete_reconciliation_required"):
                raise StepFailed("uncertain workspace deletion failed for an unexpected reason")
            if time.monotonic() >= deadline:
                raise StepFailed("uncertain workspace deletion did not stop on provider identity failure")
            state.sleep(5)

        fired = _fault_state(state).get("fired", [])
        failed_reads = sum(1 for item in fired if item.get("method") == "GET"
                           and item.get("path") == path and item.get("kind") == "http")
        if failed_reads == 0:
            raise StepFailed("uncertain workspace deletion did not exercise the provider identity fault")
    finally:
        _clear_faults(state)

    status, payload = _emulator(state, "GET", "servers/" + urllib.parse.quote(server_id, safe=""))
    server = payload.get("server") if isinstance(payload, dict) else None
    if (status != 200 or not isinstance(server, dict) or str(server.get("id")) != server_id
            or not _is_uncertain_workspace_owner(server.get("labels"), state)):
        raise StepFailed("uncertain workspace deletion did not retain the exact owned VPS")
    return {"phase": "delete_failed", "delete_blocker": "delete_reconciliation_required",
            "identity_read_failures": failed_reads, "provider_server_retained": True}


def _is_uncertain_workspace_owner(labels: Any, state: WorkspaceLifecycleState) -> bool:
    return (isinstance(labels, dict) and labels.get("managed-by") == "municode"
            and labels.get("organization") == state.facts["organization_id"]
            and labels.get("workspace") == state.facts["unknown_workspace_id"]
            and labels.get("kind") == "primary")


def _cleanup_uncertain_server(state: WorkspaceLifecycleState, server: Dict[str, Any]) -> Dict[str, int]:
    labels = server.get("labels") or {}
    if not _is_uncertain_workspace_owner(labels, state):
        raise StepFailed("uncertain server cleanup refused an ownership mismatch")
    server_id = str(server["id"])
    network = server.get("public_net") or {}
    ipv4 = network.get("ipv4") or {}
    ip_id = str(ipv4["id"]) if ipv4.get("id") is not None else None
    if ip_id is None:
        raise StepFailed("simulator cleanup refused an incomplete primary IP identity")
    firewalls = network.get("firewalls") or []
    if any(not isinstance(item, dict) or item.get("id") is None for item in firewalls):
        raise StepFailed("simulator cleanup refused an invalid firewall identity")
    firewall_ids = [str(item["id"]) for item in firewalls]
    for firewall_id in firewall_ids:
        status, payload = _emulator(
            state, "GET", "firewalls/" + urllib.parse.quote(firewall_id, safe=""))
        firewall = payload.get("firewall") if isinstance(payload, dict) else None
        applied_to = firewall.get("applied_to") if isinstance(firewall, dict) else None
        if (status != 200 or not isinstance(firewall, dict)
                or not _is_uncertain_workspace_owner(firewall.get("labels"), state)
                or not isinstance(applied_to, list)
                or any(not isinstance(item, dict) or not isinstance(item.get("server"), dict)
                       or item["server"].get("id") != server["id"] for item in applied_to)
                or any(not isinstance(item, dict) for item in applied_to)
                or len(applied_to) != 1):
            raise StepFailed("simulator cleanup refused an unverified firewall")

    status, _ = _emulator(state, "DELETE", "servers/" + urllib.parse.quote(server_id, safe=""))
    if status != 200:
        raise StepFailed("simulator cleanup could not remove the owned uncertain server")
    status, _ = _emulator(state, "GET", "servers/" + urllib.parse.quote(server_id, safe=""))
    if status != 404:
        raise StepFailed("simulator cleanup could not confirm uncertain server absence")

    status, payload = _emulator(state, "GET", "primary_ips/" + urllib.parse.quote(ip_id, safe=""))
    if status == 200:
        primary = payload.get("primary_ip") if isinstance(payload, dict) else None
        if not isinstance(primary, dict) or primary.get("assignee_id") is not None:
            raise StepFailed("simulator cleanup refused an assigned primary IP")
        status, _ = _emulator(state, "DELETE", "primary_ips/" + urllib.parse.quote(ip_id, safe=""))
        if status != 204:
            raise StepFailed("simulator cleanup could not remove the owned primary IP")
        status, _ = _emulator(state, "GET", "primary_ips/" + urllib.parse.quote(ip_id, safe=""))
    if status != 404:
        raise StepFailed("simulator cleanup could not confirm primary IP absence")

    for firewall_id in firewall_ids:
        path = "firewalls/" + urllib.parse.quote(firewall_id, safe="")
        status, payload = _emulator(state, "GET", path)
        if status == 404:
            continue
        firewall = payload.get("firewall") if isinstance(payload, dict) else None
        applied_to = firewall.get("applied_to") if isinstance(firewall, dict) else None
        if (status != 200 or not isinstance(firewall, dict)
                or not _is_uncertain_workspace_owner(firewall.get("labels"), state)
                or applied_to):
            raise StepFailed("simulator cleanup refused an unverified firewall")
        status, _ = _emulator(state, "DELETE", path)
        if status != 204:
            raise StepFailed("simulator cleanup could not remove the owned firewall")

    return _assert_provider_resources_removed(state, state.facts["unknown_workspace_id"])


def step_delete(state: WorkspaceLifecycleState) -> Dict[str, Any]:
    workspace_id = state.facts["workspace_id"]
    _stop_workspace(state, workspace_id)
    _delete_workspace(state, workspace_id)
    _wait_workspace_deleted(state, workspace_id, timeout=WORKSPACE_TIMEOUT)
    removed = _assert_provider_resources_removed(state, workspace_id)
    return {"phase": "deleted", "resources_remaining": removed}


def step_outcome_unknown(state: WorkspaceLifecycleState) -> Dict[str, Any]:
    _set_faults(state, [OUTCOME_UNKNOWN_FAULT])
    created = _create_workspace(state, name="Simulator unknown create outcome")
    workspace_id = created["id"]
    state.facts["unknown_workspace_id"] = workspace_id
    deadline = time.monotonic() + UNCERTAIN_CREATE_TIMEOUT
    while True:
        workspace = _get_workspace(state, workspace_id)
        if workspace.get("phase") == "blocked" and workspace.get("errorCode") == "workspace_reconciliation_required":
            break
        if workspace.get("errorCode") and workspace.get("phase") not in ("starting", "provisioning"):
            raise StepFailed("uncertain create ended in an unexpected workspace state")
        if time.monotonic() >= deadline:
            raise StepFailed("uncertain create timed out before fail-closed reconciliation (start_pending)")
        state.sleep(5)

    matches = _owned(_emulator_resources(state, "servers"), state.facts["organization_id"], workspace_id)
    fired = _fault_state(state)
    if len(matches) != 1 or len((fired or {}).get("fired", [])) != 1:
        raise StepFailed("uncertain server create did not leave exactly one owned provider server")
    _stop_unenrolled_uncertain_create(state, workspace_id, workspace)
    deletion = _assert_uncertain_delete_fails_closed(state, workspace_id, str(matches[0]["id"]))
    removed = _cleanup_uncertain_server(state, matches[0])
    return {"outcome_unknown_injected": True, "fault_fired": True, "server_creates": len(matches),
            "workspace_phase": "blocked", "delete_refused": True,
            "delete_blocker": deletion["delete_blocker"],
            "identity_read_failures": deletion["identity_read_failures"],
            "provider_server_retained": deletion["provider_server_retained"],
            "simulator_cleanup": removed}


def step_emulator_loss_recovery(state: WorkspaceLifecycleState) -> Dict[str, Any]:
    _set_faults(state, [IN_FLIGHT_FAULT])
    created = _create_workspace(state, name="Simulator emulator loss")
    workspace_id = created["id"]
    deadline = time.monotonic() + 180
    while True:
        fired = _fault_state(state)
        if any(item.get("method") == "POST" and item.get("path") == "/v1/servers"
               and item.get("kind") == "delay" for item in fired.get("fired", [])):
            break
        if time.monotonic() >= deadline:
            raise StepFailed("workspace provisioning never reached the injected server-create boundary")
        state.sleep(1)

    handle = state.emulator
    state.driver.run.set_test_resolver(None, None)
    os.kill(handle.pid, signal.SIGKILL)
    from harness import emulator_supervisor

    status = state.components.supervised_emulator_status(state.context)
    try:
        state.components.attach_supervised_emulator(state.context)
    except emulator_supervisor.EmulatorLost:
        loss_reported = True
    else:
        loss_reported = False
    if status.get("status") != "lost" or not loss_reported:
        raise StepFailed("the run did not report EmulatorLost after its emulator process was killed")

    service = emulator_supervisor.service
    try:
        snapshot = service.read_private_json(os.path.join(handle.state_dir, service.STATE))
        emulator_state = snapshot.get("state") or {}
    except (OSError, ValueError, service.PrivateFileError) as error:
        raise StepFailed("the durable emulator snapshot could not verify the loss boundary") from error
    servers = _owned(emulator_state.get("servers", []), state.facts["organization_id"], workspace_id)
    if servers:
        raise StepFailed("provider create mutated the emulator after the loss boundary")

    try:
        _api(state, "DELETE", "/api/development-workspaces/{}?{}".format(
            urllib.parse.quote(workspace_id, safe=""),
            urllib.parse.urlencode({"organizationId": state.facts["organization_id"],
                                   "confirmPermanentDeletion": "true"})), expected=(200, 202, 409, 503))
    except StepFailed:
        pass
    state.sleep(10)
    current = _get_workspace(state, workspace_id)
    if current.get("phase") == "deleted":
        raise StepFailed("workspace teardown reported success while the provider emulator was lost")
    return {"emulator": "lost", "loss_reported": "EmulatorLost", "server_creates": 0,
            "workspace_delete_phase": current.get("phase"), "teardown_fail_closed": True,
            "recovery": "not restarted with empty state"}


STEPS = [
    Step("workspace-provider", step_register_workspace_provider, ("owner-bootstrap",)),
    Step("workspace-create-list", step_create_and_list, ("workspace-provider",)),
    Step("workspace-t3", step_t3, ("workspace-create-list",)),
    Step("workspace-stop-start", step_stop_start, ("workspace-t3",)),
    Step("workspace-delete", step_delete, ("workspace-stop-start",)),
    Step("workspace-outcome-unknown", step_outcome_unknown, ("workspace-delete",)),
    Step("emulator-loss-recovery", step_emulator_loss_recovery, ("workspace-outcome-unknown",)),
]


def build(**_options) -> Scenario:
    steps = []
    for step in seed_deploy.STEPS:
        if step.name == "lima-driver":
            step = Step(step.name, step_lima_driver, step.requires, step.description)
        if step.name == "emulator-forward":
            steps.append(Step("supervised-emulator", step_supervise_emulator, ("upload",)))
            step = Step(step.name, step.run, step.requires + ("supervised-emulator",), step.description)
        steps.append(step)
    return Scenario(NAME, steps + list(STEPS), description=__doc__.strip().splitlines()[0])


State = WorkspaceLifecycleState
