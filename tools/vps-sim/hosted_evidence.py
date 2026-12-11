# SPDX-License-Identifier: MPL-2.0
"""Emit only allowlisted facts from a hosted seed-deploy run and its teardown receipt."""

import argparse
from collections import Counter
import json
import os
from pathlib import Path
import re
import sys

from host_platform import LINUX
from harness import startup_diagnostics
from scenarios.seed_deploy import STEPS

SHA = re.compile(r"[0-9a-f]{40}\Z")
DIGEST = re.compile(r"[0-9a-f]{64}\Z")
STEP_NAMES = {step.name for step in STEPS}
STATUSES = ("passed", "failed", "blocked", "skipped", "not-run", "partial")
KINDS = ("directory", "process", "lima-instance", "lima-network", "guest-endpoint", "disk-image")


def _digest(value):
    return value if isinstance(value, str) and DIGEST.fullmatch(value) else None


def _seconds(value):
    return value if type(value) in (float, int) and 0 <= value <= 86400 else None


def startup_failure(revision, exit_code, manifest_count, log_path, cleanup_ok):
    startup = None
    try:
        with log_path.open("rb") as log:
            log.seek(max(0, log_path.stat().st_size - 65536))
            for line in log.read(65536).decode("utf-8", "replace").splitlines():
                startup = startup_diagnostics.decode(line) or startup
    except OSError:
        pass
    return {
        "scenario": "seed-deploy",
        "qualification": "local-e2e, not provider qualification",
        "expected_revision": revision if SHA.fullmatch(revision) else None,
        "status": "failed",
        "scenario_exit": exit_code if 0 <= exit_code <= 255 else None,
        "manifest_count": manifest_count,
        "manifest_status": "missing" if manifest_count == 0 else "unavailable",
        "startup": startup,
        "cleanup_verified": cleanup_ok,
    }


def summarize(report, manifest, artifacts, run_id, revision):
    records = {row["name"]: row for row in report.get("steps", []) if row.get("name") in STEP_NAMES}

    def evidence(step, key):
        return records.get(step, {}).get("evidence", {}).get(key)

    removed = Counter(row["kind"] for row in manifest["resources"]
                      if row["kind"] in KINDS and row["state"] == "removed")
    home = Path(manifest["lima_home"]["path"])
    clean = (manifest["run_id"] == run_id and manifest["state"] == "down"
             and sum(removed.values()) == len(manifest["resources"])
             and home.parent == artifacts and re.fullmatch(r"[a-z0-9]", home.name) is not None
             and not os.path.lexists(home))
    kvm_count = evidence("seed-create", "hardware_kvm_guests")
    bundle_sha = _digest(evidence("build-bundle", "bundle_sha256"))
    cli_sha = _digest(evidence("build-cli", "sha256"))
    checks = {
        "revision": SHA.fullmatch(revision) is not None and evidence("source", "revision") == revision,
        "bundle": evidence("build-bundle", "image_platform") == LINUX.container_platform and bundle_sha is not None,
        "cli": evidence("build-cli", "elf") == LINUX.lima_arch and cli_sha is not None,
        "guest": evidence("runner", "machine") == LINUX.lima_arch
        and evidence("lima-driver", "vm_type") == "qemu"
        and evidence("lima-driver", "limactl") == "limactl version 2.3.0"
        and evidence("lima-driver", "base_image_sha256") == LINUX.image_sha256
        and evidence("lima-driver", "image_scope") == "run-private"
        and evidence("seed-plan", "seed_size") == LINUX.seed_size,
        "kvm": type(kvm_count) is int and kvm_count == 2,
        "teardown": bool(clean and removed["lima-instance"] == 2 and removed["lima-network"] == 1
                         and (report.get("teardown") or {}).get("ok") is True),
    }
    return {
        "scenario": "seed-deploy",
        "qualification": "local-e2e, not provider qualification",
        "expected_revision": revision if SHA.fullmatch(revision) else None,
        "status": report["status"] if report.get("status") in STATUSES else None,
        "seconds": _seconds(report.get("seconds")),
        "steps": {name: {"status": row["status"] if row.get("status") in STATUSES else None,
                         "seconds": _seconds(row.get("seconds"))} for name, row in records.items()},
        "bundle_sha256": bundle_sha,
        "cli_sha256": cli_sha,
        "base_image_sha256": LINUX.image_sha256 if checks["guest"] else None,
        "hardware_kvm_guests": kvm_count if checks["kvm"] else None,
        "run_home_absent": bool(clean),
        "removed": dict(removed),
        "checks": checks,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--checkout", type=Path, required=True)
    parser.add_argument("--run-id")
    parser.add_argument("--revision", required=True)
    parser.add_argument("--scenario-exit", type=int, required=True)
    parser.add_argument("--startup-log", type=Path, required=True)
    parser.add_argument("--manifest-count", type=int, required=True)
    parser.add_argument("--cleanup-ok", action="store_true")
    args = parser.parse_args()
    output = None
    try:
        if args.manifest_count == 1 and args.run_id and re.fullmatch(r"[0-9a-f]{6}", args.run_id):
            artifacts = args.checkout.resolve() / ".local" / "artifacts"
            run = artifacts / "vps-sim" / args.run_id
            manifest = json.loads((run / "manifest.json").read_text())
            report_path = run / "scenario-seed-deploy.json"
            report = json.loads(report_path.read_text()) if report_path.is_file() else {}
            output = summarize(report, manifest, artifacts, args.run_id, args.revision)
    except (OSError, AttributeError, KeyError, TypeError, ValueError):
        pass
    if output is None:
        print(json.dumps(startup_failure(args.revision, args.scenario_exit, args.manifest_count,
                                         args.startup_log, args.cleanup_ok), indent=2, sort_keys=True))
        return 1
    output["scenario_exit"] = args.scenario_exit if 0 <= args.scenario_exit <= 255 else None
    output["checks"]["teardown"] &= args.cleanup_ok
    print(json.dumps(output, indent=2, sort_keys=True))
    return 0 if (args.scenario_exit == 0 and output["status"] == "passed" and set(output["steps"]) == STEP_NAMES
                 and all(row["status"] == "passed" for row in output["steps"].values())
                 and all(output["checks"].values())) else 1


if __name__ == "__main__":
    sys.exit(main())
