# SPDX-License-Identifier: MPL-2.0
"""`upgrade-rollback`: native local-build deploy, interrupted apply and database rollback."""

import json
import os
import re
import shlex
import shutil
import secrets

from . import deploy_interrupt, seed_deploy
from .framework import Scenario, Step, StepFailed
from .runner_vm import WORKDIR

NAME = "upgrade-rollback"
OPTIONS = ("previous_source",)
CANDIDATE_PLATFORM = "linux/arm64"
CANDIDATE_REMOTE = WORKDIR + "/candidate/bundle"
OFFHOST_BACKUP = WORKDIR + "/offhost-backup"
OWNER_SCRIPT = WORKDIR + "/guest/owner.py"


class State(seed_deploy.SeedDeployState):
    def __init__(self, *, previous_source, **kwargs):
        self.candidate_root = kwargs["source_root"]
        self.previous_root = previous_source
        kwargs["source_root"] = previous_source
        super().__init__(**kwargs)
        self.markers = {}
        self.deploy = {}


def step_candidate_source(state: State):
    if not state.previous_root or os.path.realpath(state.previous_root) == os.path.realpath(state.candidate_root):
        raise StepFailed("upgrade-rollback needs distinct --source and --previous-source checkouts")
    revision = seed_deploy.clean_revision(state, state.candidate_root)
    if revision == state.facts["source_revision"]:
        raise StepFailed("candidate source revision equals the seeded revision")
    state.facts["candidate_revision"] = revision
    return {"previous_revision": state.facts["source_revision"], "candidate_revision": revision}


def step_candidate_bundle(state: State):
    python = state.context.python
    if not python:
        raise StepFailed("no Python >= 3.11 for build_release.py; run `vps-sim doctor`")
    revision = state.facts["candidate_revision"]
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
    report = seed_deploy.verify_bundle(destination, revision)
    state.facts["candidate_bundle_sha256"] = report["bundle_sha256"]
    state.bundle_dir = destination
    return dict(report, directory_name=os.path.basename(destination))


def step_candidate_upload(state: State):
    uploaded = {}
    for name in sorted(os.listdir(state.bundle_dir)):
        if name.startswith("."):
            continue
        uploaded[name] = state.file_upload(state.runner, os.path.join(state.bundle_dir, name),
                                           CANDIDATE_REMOTE + "/" + name, timeout=3600)
    manifest_path = os.path.join(state.bundle_dir, "release-manifest.json")
    with open(manifest_path, encoding="utf-8") as handle:
        manifest = json.load(handle)
    if uploaded.get(manifest["bundle"]) != state.facts["candidate_bundle_sha256"]:
        raise StepFailed("uploaded candidate bundle differs from its reviewed SHA256")
    return {"files": uploaded, "source_revision": manifest["sourceRevision"],
            "bundle_sha256": state.facts["candidate_bundle_sha256"]}


def _owner_request(state, action, *, name=None, slug):
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "guest", "owner.py")
    with open(path, "rb") as handle:
        state.runner.upload(handle.read(), OWNER_SCRIPT, mode="0700")
    args = [action, "--api", "https://" + seed_deploy.API, "--console", "https://" + seed_deploy.DASHBOARD,
            "--email", seed_deploy.OWNER_EMAIL, "--secret-dir", seed_deploy.OWNER_DIR, "--slug", slug]
    if name:
        args += ["--name", name]
    script = "set -o pipefail; cd {work}; python3 -B {path} {args}".format(
        work=WORKDIR, path=shlex.quote(OWNER_SCRIPT),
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


def step_pre_upgrade_marker(state: State):
    slug = "vps-sim-before-" + secrets.token_hex(8)
    name = "vps-sim before upgrade " + slug[-16:]
    marker = _owner_request(state, "create-marker", name=name, slug=slug)
    if marker.get("slug") != slug or not marker.get("id"):
        raise StepFailed("pre-upgrade API marker was not created")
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
        deploy_id = operation["plan"]["operationId"]
        approval = operation["approvalDigest"]
    except (ValueError, KeyError, TypeError):
        raise StepFailed("deploy plan returned no operation and approval digest")
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_-]{0,79}", str(deploy_id)) \
            or not re.fullmatch(r"[a-f0-9]{64}", str(approval)):
        raise StepFailed("deploy plan returned invalid operation metadata")
    if response.get("blockers"):
        raise StepFailed("deploy preflight is blocked: {}".format(response["blockers"][:3]))
    state.deploy.update(operation_id=deploy_id, approval=approval)
    return {"operation_id": deploy_id, "target_revision": state.facts["candidate_revision"],
            "trust": operation["plan"]["targetRelease"]["trust"], "approval": approval}


def step_interrupted_apply(state: State):
    deploy_id = state.deploy["operation_id"]
    evidence = deploy_interrupt.run_guarded(
        state, ["deploy", "apply", deploy_id, "--approve", state.deploy["approval"],
                "--offhost-backup", OFFHOST_BACKUP, "--json"],
        deploy_id=deploy_id, expected_revision=state.facts["candidate_revision"],
        expected_action="apply", expected_phase="committed", mode="interrupt",
        backup_dir=OFFHOST_BACKUP, timeout=3900)
    report = evidence["deploy"]
    if not report.get("interrupted_client") or not report.get("offhost_backup_verified"):
        raise StepFailed("apply was not interrupted and resumed with a verified off-host backup")
    state.deploy["apply_report"] = report
    return evidence


def step_candidate_health(state: State):
    result = seed_deploy._cli(state, ["deploy", "status", state.deploy["operation_id"], "--json"], timeout=180)
    try:
        status = json.loads(result.output)
        host = status["hostOperation"]
        version = status["publicVersion"]
    except (ValueError, KeyError, TypeError):
        raise StepFailed("deploy status returned no committed candidate state")
    if (result.returncode != 0 or host.get("phase") != "committed"
            or host.get("operationId") != state.deploy["operation_id"]
            or version.get("sourceRevision") != state.facts["candidate_revision"]
            or not report_ok(state.deploy.get("apply_report"))):
        raise StepFailed("deploy resume did not commit the candidate source revision")
    return {"phase": host["phase"], "source_revision": version["sourceRevision"],
            "unit": (host.get("unit") or {}).get("activeState")}


def report_ok(report):
    receipt = report.get("receipt") if isinstance(report, dict) else None
    return isinstance(receipt, dict) and receipt.get("outcome") == "succeeded"


def step_post_upgrade_marker(state: State):
    slug = "vps-sim-after-" + secrets.token_hex(8)
    name = "vps-sim after upgrade " + slug[-16:]
    marker = _owner_request(state, "create-marker", name=name, slug=slug)
    if marker.get("slug") != slug or not marker.get("id"):
        raise StepFailed("post-upgrade API marker was not created")
    state.markers["after"] = {"slug": slug, "id": marker["id"]}
    return {"created": "organization", "slug": slug}


def step_rollback(state: State):
    deploy_id = state.deploy["operation_id"]
    status_result = seed_deploy._cli(state, ["deploy", "status", deploy_id, "--json"], timeout=180)
    try:
        status = json.loads(status_result.output)
        host = status["hostOperation"]
        open_at = host["openAt"]
    except (ValueError, KeyError, TypeError):
        raise StepFailed("deploy status has no openAt timestamp for the destructive rollback")
    if status_result.returncode != 0 or not isinstance(open_at, str) or not open_at:
        raise StepFailed("deploy status did not return a valid openAt timestamp")
    args = ["deploy", "rollback", deploy_id, "--restore-database", "--accept-data-loss-since", open_at]
    if host.get("workerResumed") is True:
        args.append("--accept-provider-reconciliation")
    args.append("--json")
    report = deploy_interrupt.run_guarded(
        state, args, deploy_id=deploy_id, expected_revision=state.facts["source_revision"],
        expected_action="rollback", expected_phase="rolled-back", timeout=3900)
    state.deploy["rollback_report"] = report
    return {"open_at_used": open_at, "provider_reconciliation_acknowledged":
            host.get("workerResumed") is True, "receipt": report["receipt"]}


def step_rollback_health(state: State):
    deploy_id = state.deploy["operation_id"]
    result = seed_deploy._cli(state, ["deploy", "status", deploy_id, "--json"], timeout=180)
    try:
        status = json.loads(result.output)
        host = status["hostOperation"]
        version = status["publicVersion"]
    except (ValueError, KeyError, TypeError):
        raise StepFailed("rollback status returned no previous-release state")
    if (result.returncode != 0 or host.get("phase") != "rolled-back"
            or host.get("operationId") != deploy_id
            or version.get("sourceRevision") != state.facts["source_revision"]):
        raise StepFailed("rollback did not restore the seeded source revision")
    before = _owner_request(state, "check-marker", slug=state.markers["before"]["slug"])
    after = _owner_request(state, "check-marker", slug=state.markers["after"]["slug"])
    if before.get("present") is not True or after.get("present") is not False:
        raise StepFailed("database rollback did not preserve the pre-upgrade marker and remove the later marker")
    return {"phase": host["phase"], "source_revision": version["sourceRevision"],
            "pre_upgrade_marker": True, "post_upgrade_marker": False}


STEPS = list(seed_deploy.STEPS) + [
    Step("candidate-source", step_candidate_source, ("owner-bootstrap",)),
    Step("candidate-bundle", step_candidate_bundle, ("candidate-source",)),
    Step("candidate-upload", step_candidate_upload, ("candidate-bundle",)),
    Step("pre-upgrade-marker", step_pre_upgrade_marker, ("owner-bootstrap",)),
    Step("deploy-plan", step_deploy_plan, ("candidate-upload", "pre-upgrade-marker")),
    Step("interrupted-apply", step_interrupted_apply, ("deploy-plan",)),
    Step("candidate-health", step_candidate_health, ("interrupted-apply",)),
    Step("post-upgrade-marker", step_post_upgrade_marker, ("candidate-health",)),
    Step("rollback", step_rollback, ("post-upgrade-marker",)),
    Step("rollback-health", step_rollback_health, ("rollback",)),
]


def build(**_options):
    return Scenario(NAME, STEPS, description=__doc__.strip().splitlines()[0])
