# SPDX-License-Identifier: MPL-2.0
"""Fixed diagnostic fields for failures before a scenario owns guest resources."""

import contextlib
import errno
import json
import sys

from .checkout import CheckoutError
from .doctor import FAIL
from .runs import RunError

PREFIX = "VPS_SIM_STARTUP "
PHASES = ("preflight", "scenario", "source_checkout", "owning_checkout", "run_allocation")
CATEGORIES = ("failed_checks", "checkout_error", "run_error", "os_error", "internal_error")
CHECKS = ("virtualization", "lima", "python", "openssl", "docker", "dotnet", "node",
          "checkout", "socket paths", "disk", "ram")
KVM_STAGES = ("open", "api", "create_vm")


def emit(phase, category, **details):
    print(PREFIX + json.dumps({"phase": phase, "category": category, **details}), file=sys.stderr)


def preflight_failure(report):
    details = {"checks": [check.name for check in report.checks if check.status == FAIL]}
    if report.kvm_error:
        details["kvm"] = {"stage": report.kvm_error.stage, "errno": errno.errorcode.get(report.kvm_error.errno)}
    emit("preflight", "failed_checks", **details)


@contextlib.contextmanager
def phase(name):
    try:
        yield
    except Exception as error:
        if isinstance(error, CheckoutError):
            emit(name, "checkout_error")
        elif isinstance(error, RunError):
            emit(name, "run_error")
        elif isinstance(error, OSError):
            emit(name, "os_error", errno=errno.errorcode.get(error.errno))
        else:
            emit(name, "internal_error")
        raise


def decode(line):
    """Rebuild the allowlisted record; never return paths or exception text from logs."""
    if not line.startswith(PREFIX) or len(line) > 1024:
        return None
    try:
        data = json.loads(line[len(PREFIX):])
    except ValueError:
        return None
    if not isinstance(data, dict) or data.get("phase") not in PHASES or data.get("category") not in CATEGORIES:
        return None
    result = {"phase": data["phase"], "category": data["category"]}
    if data["category"] == "failed_checks" and isinstance(data.get("checks"), list):
        result["checks"] = [name for name in CHECKS if name in data["checks"]]
        kvm = data.get("kvm")
        if "virtualization" in result["checks"] and isinstance(kvm, dict) and kvm.get("stage") in KVM_STAGES:
            result["kvm"] = {"stage": kvm["stage"]}
            if kvm.get("errno") in errno.errorcode.values():
                result["kvm"]["errno"] = kvm["errno"]
    if data["category"] == "os_error" and data.get("errno") in errno.errorcode.values():
        result["errno"] = data["errno"]
    return result
