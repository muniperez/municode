# SPDX-License-Identifier: MPL-2.0
"""`backup-restore`: deploy a distinct candidate, verify native backup and reconcile an interrupted restore."""

import json
import os
import re
import secrets
import shlex
import shutil

from harness import cli as harness_cli

from . import deploy_interrupt, seed_deploy
from .framework import Scenario, Step, StepFailed
from .runner_vm import WORKDIR

NAME = "backup-restore"
OPTIONS = ("previous_source", "candidate_bundle")
CANDIDATE_PLATFORM = "linux/arm64"
CANDIDATE_REMOTE = WORKDIR + "/candidate/bundle"
OFFHOST_BACKUP = WORKDIR + "/offhost-backup"
DEPLOY_BACKUP_FILES = (
    "active-release.json", "caddy-data.tar", "config.tar", "kratos.dump", "municode.dump",
    "openbao.tar", "postgres-globals.sql", "secrets.tar",
)
OWNER_SCRIPT = WORKDIR + "/guest/owner.py"


def report_ok(report):
    receipt = report.get("receipt") if isinstance(report, dict) else None
    return isinstance(receipt, dict) and receipt.get("outcome") == "succeeded"


class State(seed_deploy.SeedDeployState):
    def __init__(self, *, previous_source, **kwargs):
        self.prebuilt_candidate_bundle = kwargs.pop("candidate_bundle", None)
        self.candidate_root = kwargs["source_root"]
        self.previous_root = previous_source
        kwargs["source_root"] = previous_source
        super().__init__(**kwargs)
        self.markers = {}
        self.deploy = {}


def step_candidate_source(state: State):
    if not state.previous_root or os.path.realpath(state.previous_root) == os.path.realpath(state.candidate_root):
        raise StepFailed("backup-restore needs distinct --source and --previous-source checkouts")
    revision = seed_deploy.clean_revision(state, state.candidate_root)
    if revision == state.facts["source_revision"]:
        raise StepFailed("candidate source revision equals the seeded revision")
    state.facts["candidate_revision"] = revision
    return {"previous_revision": state.facts["source_revision"], "candidate_revision": revision}


def step_candidate_bundle(state: State):
    revision = state.facts["candidate_revision"]
    if state.prebuilt_candidate_bundle:
        output = os.path.abspath(state.prebuilt_candidate_bundle)
        if not os.path.isdir(output):
            raise StepFailed("prebuilt candidate bundle directory does not exist")
        destination = os.path.join(state.context.run_dir, "candidate-bundle", os.path.basename(output))
        os.makedirs(os.path.dirname(destination), mode=0o700, exist_ok=True)
        shutil.copytree(output, destination)
        built = False
    else:
        python = state.context.python
        if not python:
            raise StepFailed("no Python >= 3.11 for build_release.py; run `vps-sim doctor`")
        result = state.host.run(
            [python, "-B", os.path.join(state.candidate_root, "scripts/delivery/build_release.py"),
             "--ref", revision, "--platform", CANDIDATE_PLATFORM],
            env=seed_deploy._host_env(state), timeout=3600, cwd=state.candidate_root)
        lines = result.stdout.strip().splitlines()
        if not result.ok or not lines or not os.path.isdir(lines[-1].strip()):
            raise StepFailed("candidate build_release.py failed (exit {}): {}".format(
                result.returncode, seed_deploy._tail(result)))
        output = lines[-1].strip()
        destination = os.path.join(state.context.run_dir, "candidate-bundle", os.path.basename(output))
        os.makedirs(os.path.dirname(destination), mode=0o700, exist_ok=True)
        shutil.move(output, destination)
        built = True
    report = seed_deploy.verify_bundle(destination, revision)
    state.facts["candidate_bundle_sha256"] = report["bundle_sha256"]
    state.candidate_bundle_dir = destination
    return dict(report, built=built, directory_name=os.path.basename(destination))


def step_candidate_upload(state: State):
    uploaded = {}
    for name in sorted(os.listdir(state.candidate_bundle_dir)):
        if name.startswith("."):
            continue
        uploaded[name] = state.file_upload(
            state.runner, os.path.join(state.candidate_bundle_dir, name), CANDIDATE_REMOTE + "/" + name,
            timeout=3600)
    with open(os.path.join(state.candidate_bundle_dir, "release-manifest.json"), encoding="utf-8") as handle:
        manifest = json.load(handle)
    if uploaded.get(manifest["bundle"]) != state.facts["candidate_bundle_sha256"]:
        raise StepFailed("uploaded candidate bundle differs from the reviewed hash")
    return {"files": uploaded, "source_revision": manifest["sourceRevision"],
            "bundle_sha256": state.facts["candidate_bundle_sha256"]}


def _owner_request(state, action, *, name=None, slug):
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "guest", "owner.py")
    with open(path, "rb") as handle:
        state.runner.upload(handle.read(), OWNER_SCRIPT, mode="0700")
    args = ["--api", "https://" + seed_deploy.API, "--console", "https://" + seed_deploy.DASHBOARD,
            "--email", seed_deploy.OWNER_EMAIL, "--secret-dir", seed_deploy.OWNER_DIR, "--slug", slug]
    if name:
        args += ["--name", name]
    script = "set -o pipefail; cd {work}; python3 -B {path} {action} {args}".format(
        work=WORKDIR, path=shlex.quote(OWNER_SCRIPT), action=shlex.quote(action),
        args=" ".join(shlex.quote(value) for value in args))
    result = state.runner.sh(script, timeout=180)
    lines = result.output.strip().splitlines()
    try:
        value = json.loads(lines[-1]) if result.returncode == 0 and lines else None
    except ValueError:
        value = None
    if not isinstance(value, dict):
        raise StepFailed("owner marker API request failed (exit {})".format(result.returncode))
    return value


def step_pre_restore_marker(state: State):
    slug = "vps-sim-before-" + secrets.token_hex(8)
    name = "vps-sim backup before " + slug[-16:]
    marker = _owner_request(state, "create-marker", name=name, slug=slug)
    if marker.get("slug") != slug or not marker.get("id"):
        raise StepFailed("pre-backup API marker was not created")
    state.markers["before"] = {"slug": slug, "id": marker["id"]}
    return {"created": "organization", "slug": slug}


def step_deploy_plan(state: State):
    result = seed_deploy._cli(state, [
        "deploy", "plan", "--instance", seed_deploy.DASHBOARD, "--bundle-dir", CANDIDATE_REMOTE,
        "--trust", "local-build", "--json"], timeout=1800)
    if result.returncode != 0:
        raise StepFailed("deploy plan failed: {}".format(seed_deploy._output_tail(result.output, 4)))
    try:
        response = json.loads(result.output)
        operation = response["operation"]
        plan = operation["plan"]
        deploy_id = plan["operationId"]
        approval = operation["approvalDigest"]
        target = plan["targetRelease"]
    except (ValueError, KeyError, TypeError):
        raise StepFailed("deploy plan returned no operation and approval digest")
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_-]{0,79}", str(deploy_id)) \
            or not re.fullmatch(r"[a-f0-9]{64}", str(approval)):
        raise StepFailed("deploy plan returned invalid operation metadata")
    if response.get("blockers"):
        raise StepFailed("deploy preflight is blocked: {}".format(response["blockers"][:3]))
    if target.get("sourceRevision") != state.facts["candidate_revision"] \
            or target.get("trust") != "local-build":
        raise StepFailed("backup scenario plan is not the candidate local-build release")
    state.deploy.update(operation_id=deploy_id, approval=approval)
    return {"operation_id": deploy_id, "target_revision": target["sourceRevision"],
            "trust": target["trust"], "candidate_revision": state.facts["candidate_revision"]}


def step_apply_backup(state: State):
    deploy_id = state.deploy["operation_id"]
    report = deploy_interrupt.run_guarded(
        state, ["deploy", "apply", deploy_id, "--approve", state.deploy["approval"],
                "--offhost-backup", OFFHOST_BACKUP, "--json"],
        deploy_id=deploy_id, expected_revision=state.facts["candidate_revision"],
        expected_action="apply", expected_phase="committed", backup_dir=OFFHOST_BACKUP, timeout=3900)
    if not report.get("offhost_backup_verified"):
        raise StepFailed("apply did not produce the matched off-host backup")
    state.deploy["apply_report"] = report
    return {"phase": report["phase"], "source_revision": report["source_revision"],
            "offhost_backup_created": True, "receipt": report["receipt"]}


def _verify_backup_script():
    return r"""
import hashlib, json, os, stat, sys
root, operation = sys.argv[1:]
directory = os.path.join(root, operation)
files = (
    "active-release.json", "caddy-data.tar", "config.tar", "kratos.dump", "municode.dump",
    "openbao.tar", "postgres-globals.sql", "secrets.tar",
)
with open(os.path.join(directory, "backup-manifest.json"), encoding="utf-8") as handle:
    manifest = json.load(handle)
if manifest.get("format") != 1 or manifest.get("operationId") != operation:
    raise SystemExit("manifest operation mismatch")
listed = manifest.get("files")
if not isinstance(listed, dict) or set(listed) != set(files):
    raise SystemExit("manifest file set mismatch")
expected_entries = set(files) | {"backup-manifest.json"}
if set(os.listdir(directory)) != expected_entries:
    raise SystemExit("unexpected off-host backup files")
directory_mode = stat.S_IMODE(os.stat(directory).st_mode)
if directory_mode & 0o077:
    raise SystemExit("off-host backup directory is not owner-only")
hashes = {}
for name in files:
    path = os.path.join(directory, name)
    mode = stat.S_IMODE(os.stat(path).st_mode)
    if mode & 0o077:
        raise SystemExit("off-host backup file is not owner-only")
    digest = hashlib.sha256(open(path, "rb").read()).hexdigest()
    if listed[name] != digest:
        raise SystemExit("off-host backup checksum mismatch")
    hashes[name] = digest
print(json.dumps({"operation_id": operation, "files": hashes, "directory_mode": directory_mode}))
"""


def step_verify_offhost_backup(state: State):
    deploy_id = state.deploy["operation_id"]
    command = "python3 -B -c {} {} {}".format(
        shlex.quote(_verify_backup_script()), shlex.quote(OFFHOST_BACKUP), shlex.quote(deploy_id))
    result = state.runner.sh(command, timeout=180)
    try:
        evidence = json.loads(result.output.strip().splitlines()[-1]) if result.returncode == 0 else None
    except (IndexError, ValueError):
        evidence = None
    if not isinstance(evidence, dict) or evidence.get("operation_id") != deploy_id \
            or set(evidence.get("files") or {}) != set(DEPLOY_BACKUP_FILES) \
            or evidence.get("directory_mode") != 0o700:
        raise StepFailed("off-host backup files or checksums did not verify")
    return {"operation_id": deploy_id, "verified_files": sorted(evidence["files"]),
            "sha256": evidence["files"], "directory_mode": evidence["directory_mode"]}


def step_state_change(state: State):
    slug = "vps-sim-after-" + secrets.token_hex(8)
    name = "vps-sim backup after " + slug[-16:]
    marker = _owner_request(state, "create-marker", name=name, slug=slug)
    if marker.get("slug") != slug or not marker.get("id"):
        raise StepFailed("post-backup API marker was not created")
    state.markers["after"] = {"slug": slug, "id": marker["id"]}
    return {"created": "organization", "slug": slug}


def step_interrupted_restore(state: State):
    deploy_id = state.deploy["operation_id"]
    status_result = seed_deploy._cli(state, ["deploy", "status", deploy_id, "--json"], timeout=180)
    try:
        status = json.loads(status_result.output)
        host = status["hostOperation"]
        open_at = host["openAt"]
    except (ValueError, KeyError, TypeError):
        raise StepFailed("deploy status has no openAt timestamp for the destructive restore")
    if status_result.returncode != 0 or not isinstance(open_at, str) or not open_at:
        raise StepFailed("deploy status did not return a valid openAt timestamp")
    args = ["deploy", "rollback", deploy_id, "--restore-database", "--accept-data-loss-since", open_at]
    if host.get("workerResumed") is True:
        args.append("--accept-provider-reconciliation")
    args.append("--json")
    evidence = deploy_interrupt.run_guarded(
        state, args, deploy_id=deploy_id, expected_revision=state.facts["source_revision"],
        expected_action="rollback", expected_phase="rolled-back", mode="interrupt", stop_unit=True, timeout=3900)
    report = evidence["deploy"]
    if (evidence.get("down_exit") != harness_cli.EXIT_TEARDOWN or
            not report.get("interrupted_client") or not report.get("unit_stopped") or
            report.get("receipt", {}).get("maintenance") != "clear"):
        raise StepFailed("interrupted restore was not fenced, stopped, and reconciled safely")
    state.deploy["rollback_report"] = report
    return {"open_at_used": open_at, "provider_reconciliation_acknowledged":
            host.get("workerResumed") is True, "interrupted_client": report["interrupted_client"],
            "unit_stopped": report["unit_stopped"],
            "teardown_exit": evidence["down_exit"], "receipt": report["receipt"]}


def step_restore_reconcile(state: State):
    deploy_id = state.deploy["operation_id"]
    result = seed_deploy._cli(state, ["deploy", "status", deploy_id, "--json"], timeout=180)
    try:
        status = json.loads(result.output)
        host = status["hostOperation"]
        version = status["publicVersion"]
        execution = status["operation"]["execution"]
    except (ValueError, KeyError, TypeError):
        raise StepFailed("deploy status returned no reconciled restore state")
    if (result.returncode != 0 or host.get("phase") != "rolled-back"
            or host.get("operationId") != deploy_id
            or (host.get("unit") or {}).get("activeState") not in ("inactive", "failed", "unknown")
            or version.get("sourceRevision") != state.facts["source_revision"]
            or execution.get("action") != "rollback"
            or execution.get("restoreDatabase") is not True
            or not report_ok(state.deploy.get("rollback_report"))):
        raise StepFailed("deploy resume did not reconcile the interrupted database restore")
    before = _owner_request(state, "check-marker", slug=state.markers["before"]["slug"])
    after = _owner_request(state, "check-marker", slug=state.markers["after"]["slug"])
    if before.get("present") is not True or after.get("present") is not False:
        raise StepFailed("database restore did not recover the matched state")
    return {"phase": host["phase"], "source_revision": version["sourceRevision"],
            "pre_backup_marker": True, "post_backup_marker": False,
            "unit_active": (host.get("unit") or {}).get("activeState")}


STEPS = list(seed_deploy.STEPS) + [
    Step("candidate-source", step_candidate_source, ("owner-bootstrap",)),
    Step("candidate-bundle", step_candidate_bundle, ("candidate-source",)),
    Step("candidate-upload", step_candidate_upload, ("candidate-bundle", "runner")),
    Step("pre-restore-marker", step_pre_restore_marker, ("owner-bootstrap",)),
    Step("deploy-plan", step_deploy_plan, ("pre-restore-marker", "candidate-upload")),
    Step("apply-with-backup", step_apply_backup, ("deploy-plan",)),
    Step("verify-offhost-backup", step_verify_offhost_backup, ("apply-with-backup",)),
    Step("state-change", step_state_change, ("verify-offhost-backup",)),
    Step("interrupted-restore", step_interrupted_restore, ("state-change",)),
    Step("restore-reconcile", step_restore_reconcile, ("interrupted-restore",)),
]


def build(**_options):
    return Scenario(NAME, STEPS, description=__doc__.strip().splitlines()[0])
