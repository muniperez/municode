# SPDX-License-Identifier: MPL-2.0
import base64
import hashlib
import json
import os
import subprocess
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

from scenarios import backup_restore as br, deploy_interrupt, registry, seed_deploy
from scenarios.framework import StepFailed
from scenarios.guest import deploy_op
from scenarios.tests.test_scenarios import CommandResult, FakeRunner, make_state

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "harness" / "tests"))
from support import scratch_dir  # noqa: E402


class BackupRestoreTests(unittest.TestCase):
    def setUp(self):
        self.tmp = scratch_dir()
        self.addCleanup(self.tmp.cleanup)
        self.root = os.path.realpath(self.tmp.name)
        self.state = make_state(self.root, caps=mock.Mock())
        self.state.runner = FakeRunner()
        self.state.remote_port = 40123
        self.state.facts.update(source_revision="a" * 40)
        self.state.deploy = {}
        self.state.markers = {}

    def test_scenario_reuses_seed_and_orders_backup_before_restore(self):
        self.assertIs(registry()["backup-restore"], br)
        steps = br.build().steps
        names = [step.name for step in steps]
        self.assertEqual(names[:len(seed_deploy.STEPS)], [step.name for step in seed_deploy.STEPS])
        self.assertLess(names.index("owner-bootstrap"), names.index("pre-restore-marker"))
        self.assertEqual(br.OPTIONS, ("previous_source", "candidate_bundle"))
        self.assertLess(names.index("candidate-source"), names.index("deploy-plan"))
        self.assertLess(names.index("candidate-upload"), names.index("deploy-plan"))
        self.assertLess(names.index("apply-with-backup"), names.index("verify-offhost-backup"))
        self.assertLess(names.index("verify-offhost-backup"), names.index("state-change"))
        self.assertLess(names.index("state-change"), names.index("interrupted-restore"))
        self.assertLess(names.index("interrupted-restore"), names.index("restore-reconcile"))

    def test_candidate_bundle_reuses_only_exact_candidate_release(self):
        source = Path(self.root, "prebuilt")
        source.mkdir()
        (source / "release-manifest.json").write_text(json.dumps({
            "sourceRevision": "b" * 40, "sourceDirty": False,
            "imagePlatform": "linux/arm64", "bundle": "release.tar.gz",
            "version": "0.0.0-local",
        }))
        (source / "checksums.txt").write_text("checksums\n")
        (source / "release.tar.gz").write_bytes(b"candidate bundle")
        self.state.prebuilt_candidate_bundle = str(source)
        self.state.facts["candidate_revision"] = "b" * 40
        evidence = br.step_candidate_bundle(self.state)
        self.assertFalse(evidence["built"])
        self.assertEqual(evidence["bundle_sha256"],
                         hashlib.sha256(b"candidate bundle").hexdigest())
        self.assertTrue(Path(self.state.candidate_bundle_dir, "release.tar.gz").is_file())
        self.assertNotEqual(os.path.realpath(self.state.candidate_bundle_dir), os.path.realpath(source))

        mismatch = Path(self.root, "mismatch")
        mismatch.mkdir()
        (mismatch / "release-manifest.json").write_text(json.dumps({
            "sourceRevision": "c" * 40, "sourceDirty": False,
            "imagePlatform": "linux/arm64", "bundle": "release.tar.gz",
        }))
        (mismatch / "checksums.txt").write_text("checksums\n")
        (mismatch / "release.tar.gz").write_bytes(b"candidate bundle")
        self.state.prebuilt_candidate_bundle = str(mismatch)
        with self.assertRaisesRegex(StepFailed, "not a clean build"):
            br.step_candidate_bundle(self.state)

    def test_candidate_source_must_differ_from_seeded_source(self):
        self.state.previous_root = "/previous"
        self.state.candidate_root = "/candidate"
        self.state.facts["source_revision"] = "a" * 40
        with mock.patch.object(seed_deploy, "clean_revision", return_value="b" * 40) as clean:
            evidence = br.step_candidate_source(self.state)
        clean.assert_called_once_with(self.state, "/candidate")
        self.assertEqual(evidence, {"previous_revision": "a" * 40, "candidate_revision": "b" * 40})
        self.assertEqual(self.state.facts["candidate_revision"], "b" * 40)

        self.state.candidate_root = self.state.previous_root
        with self.assertRaisesRegex(StepFailed, "distinct"):
            br.step_candidate_source(self.state)

    def test_deploy_plan_targets_the_candidate_release(self):
        self.state.facts["candidate_revision"] = "b" * 40
        response = {
            "operation": {
                "plan": {
                    "operationId": "deploy-123",
                    "targetRelease": {"sourceRevision": "b" * 40, "trust": "local-build"},
                },
                "approvalDigest": "d" * 64,
            },
            "blockers": [],
        }
        self.state.runner.responses["deploy plan"] = CommandResult(returncode=0, output=json.dumps(response))
        evidence = br.step_deploy_plan(self.state)
        self.assertEqual(self.state.deploy, {"operation_id": "deploy-123", "approval": "d" * 64})
        self.assertEqual(evidence["candidate_revision"], "b" * 40)
        command = next(script for script in self.state.runner.scripts if "deploy plan" in script)
        self.assertIn("--bundle-dir " + br.CANDIDATE_REMOTE, command)
        self.assertIn("--trust local-build", command)

    def test_api_marker_slugs_match_owner_helper_contract(self):
        requests = []

        def create_marker(state, action, *, name=None, slug):
            requests.append((action, name, slug))
            return {"id": "org_marker", "slug": slug}

        with mock.patch.object(br, "_owner_request", side_effect=create_marker):
            br.step_pre_restore_marker(self.state)
            br.step_state_change(self.state)

        self.assertEqual([request[0] for request in requests], ["create-marker", "create-marker"])
        self.assertRegex(requests[0][2], r"^vps-sim-before-[a-f0-9]{16}$")
        self.assertRegex(requests[1][2], r"^vps-sim-after-[a-f0-9]{16}$")

    def test_apply_requests_offhost_backup_and_uses_shared_guard(self):
        self.state.deploy["operation_id"] = "deploy-123"
        self.state.deploy["approval"] = "d" * 64
        self.state.facts["candidate_revision"] = "b" * 40
        report = {"phase": "committed", "source_revision": "b" * 40,
                  "offhost_backup_verified": True, "receipt": {"outcome": "succeeded"}}
        with mock.patch.object(deploy_interrupt, "run_guarded", return_value=report) as guarded:
            evidence = br.step_apply_backup(self.state)
        args = guarded.call_args.args[1]
        self.assertIn("--offhost-backup", args)
        self.assertEqual(args[args.index("--offhost-backup") + 1], br.OFFHOST_BACKUP)
        self.assertEqual(guarded.call_args.kwargs["expected_action"], "apply")
        self.assertEqual(guarded.call_args.kwargs["expected_revision"], "b" * 40)
        self.assertEqual(guarded.call_args.kwargs.get("mode", "run"), "run")
        self.assertEqual(evidence["phase"], "committed")

    def test_backup_manifest_and_each_offhost_file_are_verified(self):
        directory = Path(self.root, "backup", "deploy-123")
        directory.mkdir(parents=True, mode=0o700)
        os.chmod(directory, 0o700)
        hashes = {}
        for name in br.DEPLOY_BACKUP_FILES:
            path = directory / name
            path.write_bytes(("fixture:" + name).encode())
            os.chmod(path, 0o600)
            hashes[name] = hashlib.sha256(path.read_bytes()).hexdigest()
        (directory / "backup-manifest.json").write_text(json.dumps({
            "format": 1, "operationId": "deploy-123", "files": hashes,
        }))
        script = subprocess.run(
            [sys.executable, "-B", "-c", br._verify_backup_script(), str(directory.parent), "deploy-123"],
            capture_output=True, text=True, check=False)
        self.assertEqual(script.returncode, 0, script.stderr)
        self.assertEqual(json.loads(script.stdout)["files"], hashes)

        (directory / "municode.dump").write_bytes(b"corrupt")
        failed = subprocess.run(
            [sys.executable, "-B", "-c", br._verify_backup_script(), str(directory.parent), "deploy-123"],
            capture_output=True, text=True, check=False)
        self.assertNotEqual(failed.returncode, 0)

    def test_rollback_uses_open_at_and_stops_unit_under_the_shared_guard(self):
        self.state.deploy["operation_id"] = "deploy-123"
        open_at = "2026-12-01T22:13:10Z"
        response = {"hostOperation": {"openAt": open_at, "workerResumed": True}}
        self.state.runner.responses["deploy status"] = CommandResult(returncode=0, output=json.dumps(response))
        report = {"receipt": {"outcome": "succeeded", "maintenance": "clear"},
                  "interrupted_client": True, "unit_stopped": True}
        guarded_evidence = {"down_exit": 4, "deploy": report}
        with mock.patch.object(deploy_interrupt, "run_guarded", return_value=guarded_evidence) as guarded:
            evidence = br.step_interrupted_restore(self.state)
        args = guarded.call_args.args[1]
        self.assertEqual(args[args.index("--accept-data-loss-since") + 1], open_at)
        self.assertIn("--accept-provider-reconciliation", args)
        self.assertEqual(guarded.call_args.kwargs["expected_action"], "rollback")
        self.assertEqual(guarded.call_args.kwargs["mode"], "interrupt")
        self.assertTrue(guarded.call_args.kwargs["stop_unit"])
        self.assertTrue(evidence["interrupted_client"])
        self.assertTrue(evidence["unit_stopped"])
        self.assertEqual(evidence["teardown_exit"], 4)

    def test_pinned_stop_unit_uses_instance_identity_and_host_key(self):
        config = Path(self.root, "config")
        instance = config / "municode" / "instances" / "cloud.vps-sim.example.com"
        instance.mkdir(parents=True)
        identity = instance / "id_ed25519"
        identity.write_text("synthetic private key")
        os.chmod(identity, 0o600)
        key = b"synthetic pinned host key"
        fingerprint = "SHA256:" + base64.b64encode(hashlib.sha256(key).digest()).decode().rstrip("=")
        known_hosts = instance / "known_hosts"
        known_hosts.write_text(
            "municode-instance ssh-ed25519 " + base64.b64encode(key).decode() + "\n")
        os.chmod(known_hosts, 0o600)
        (instance / "instance.json").write_text(json.dumps({
            "ssh": {
                "destination": "root@192.168.5.10",
                "identityFile": str(identity),
                "hostFingerprint": fingerprint,
            },
        }))
        args = SimpleNamespace(instance="cloud.vps-sim.example.com", deploy_id="deploy-123")
        with mock.patch.dict(os.environ, {"XDG_CONFIG_HOME": str(config)}), \
                mock.patch.object(deploy_op.subprocess, "run", side_effect=[
                    SimpleNamespace(returncode=0),
                    SimpleNamespace(returncode=0, stdout=b"inactive\n"),
                ]) as run:
            deploy_op._stop_unit(args)
        command = run.call_args_list[0].args[0]
        self.assertIn("StrictHostKeyChecking=yes", command)
        self.assertIn("HostKeyAlias=municode-instance", command)
        self.assertIn("UserKnownHostsFile=" + str(known_hosts), command)
        self.assertEqual(command[-3:], ["systemctl", "stop", "municode-deploy-deploy-123.service"])
        self.assertEqual(run.call_args_list[1].args[0][-6:],
                         ["systemctl", "show", "-p", "ActiveState", "--value",
                          "municode-deploy-deploy-123.service"])

    def test_pinned_stop_unit_requires_inactive_state(self):
        config = Path(self.root, "config")
        instance = config / "municode" / "instances" / "cloud.vps-sim.example.com"
        instance.mkdir(parents=True)
        identity = Path(self.root, "identity")
        identity.write_text("identity")
        identity.chmod(0o600)
        known_hosts = instance / "known_hosts"
        key = base64.b64encode(b"pinned host key").decode()
        known_hosts.write_text("municode-instance ssh-ed25519 " + key + "\n")
        known_hosts.chmod(0o600)
        fingerprint = "SHA256:" + base64.b64encode(
            hashlib.sha256(b"pinned host key").digest()).decode().rstrip("=")
        (instance / "instance.json").write_text(json.dumps({
            "ssh": {
                "destination": "root@192.168.5.10",
                "identityFile": str(identity),
                "hostFingerprint": fingerprint,
            },
        }))
        args = SimpleNamespace(instance="cloud.vps-sim.example.com", deploy_id="deploy-123")
        with mock.patch.dict(os.environ, {"XDG_CONFIG_HOME": str(config)}), \
                mock.patch.object(deploy_op.subprocess, "run", side_effect=[
                    SimpleNamespace(returncode=0),
                    SimpleNamespace(returncode=0, stdout=b"active\n"),
                ]):
            with self.assertRaisesRegex(RuntimeError, "did not stop"):
                deploy_op._stop_unit(args)

    def test_pinned_stop_unit_rejects_host_key_not_matching_instance_record(self):
        config = Path(self.root, "config")
        instance = config / "municode" / "instances" / "cloud.vps-sim.example.com"
        instance.mkdir(parents=True)
        identity = instance / "id_ed25519"
        identity.write_text("synthetic private key")
        os.chmod(identity, 0o600)
        key = b"synthetic pinned host key"
        known_hosts = instance / "known_hosts"
        known_hosts.write_text(
            "municode-instance ssh-ed25519 " + base64.b64encode(key).decode() + "\n")
        os.chmod(known_hosts, 0o600)
        (instance / "instance.json").write_text(json.dumps({
            "ssh": {
                "destination": "root@192.168.5.10",
                "identityFile": str(identity),
                "hostFingerprint": "SHA256:not-the-key",
            },
        }))
        args = SimpleNamespace(instance="cloud.vps-sim.example.com", deploy_id="deploy-123")
        with mock.patch.dict(os.environ, {"XDG_CONFIG_HOME": str(config)}), \
                mock.patch.object(deploy_op.subprocess, "run") as run:
            with self.assertRaisesRegex(RuntimeError, "does not match the recorded pin"):
                deploy_op._stop_unit(args)
        run.assert_not_called()

    def test_completed_restore_reconciliation_requires_resume_and_clear_status(self):
        guard_id = "a" * 32
        operation_id = "deploy-123"
        parsed = deploy_op._parse([
            "reconcile", "--state-dir", self.root, "--guard-id", guard_id,
            "--deploy-id", operation_id, "--cli", "/fake/municode",
            "--instance", "cloud.vps-sim.example.com", "--expected-revision", "a" * 40,
            "--expected-action", "rollback", "--expected-phase", "rolled-back",
            "--continue-file", "/run/continue",
        ])
        self.assertEqual(parsed.mode, "reconcile")
        operation_dir = Path(self.root, "deploy-operations", guard_id)
        operation_dir.mkdir(parents=True)
        (operation_dir / "request.json").write_text(json.dumps({
            "mode": "interrupt", "expected_action": "rollback", "expected_phase": "rolled-back",
            "argv": ["deploy", "rollback", operation_id, "--restore-database"],
        }))
        status = {
            "operation": {"execution": {"action": "rollback", "restoreDatabase": True}},
            "hostOperation": {
                "operationId": operation_id, "phase": "rolled-back",
                "unit": {"activeState": "inactive"},
            },
            "publicVersion": {"sourceRevision": "a" * 40},
        }
        args = SimpleNamespace(
            state_dir=str(operation_dir.parent), guard_id=guard_id, deploy_id=operation_id,
            expected_action="rollback", expected_phase="rolled-back", expected_revision="a" * 40,
            cli="/fake/municode", instance="cloud.vps-sim.example.com",
        )
        resume = SimpleNamespace(returncode=0, stdout=json.dumps(status).encode())
        with mock.patch.object(deploy_op, "_status", return_value=status), \
                mock.patch.object(deploy_op.subprocess, "run", return_value=resume) as run, \
                mock.patch("builtins.print"):
            deploy_op._reconcile_completed(args, operation_dir)
        self.assertEqual(run.call_args.args[0], [args.cli, "deploy", "resume", operation_id, "--json"])
        report = json.loads((operation_dir / "done.json").read_text())
        self.assertEqual(report["receipt"], {
            "schema": 1, "operation_id": guard_id, "operation": "upgrade",
            "state": "completed", "outcome": "succeeded", "maintenance": "clear",
        })
        self.assertTrue(report["reconciled_after_supervisor_failure"])
        self.assertFalse(report["interrupted_client"])

    def test_completed_restore_reconciliation_rejects_running_unit(self):
        guard_id = "a" * 32
        operation_id = "deploy-123"
        operation_dir = Path(self.root, "deploy-operations", guard_id)
        operation_dir.mkdir(parents=True)
        (operation_dir / "request.json").write_text(json.dumps({
            "mode": "interrupt", "expected_action": "rollback", "expected_phase": "rolled-back",
            "argv": ["deploy", "rollback", operation_id, "--restore-database"],
        }))
        status = {
            "operation": {"execution": {"action": "rollback", "restoreDatabase": True}},
            "hostOperation": {
                "operationId": operation_id, "phase": "rolled-back",
                "unit": {"activeState": "active"},
            },
            "publicVersion": {"sourceRevision": "a" * 40},
        }
        args = SimpleNamespace(
            state_dir=str(operation_dir.parent), guard_id=guard_id, deploy_id=operation_id,
            expected_action="rollback", expected_phase="rolled-back", expected_revision="a" * 40,
            cli="/fake/municode", instance="cloud.vps-sim.example.com",
        )
        with mock.patch.object(deploy_op, "_status", return_value=status), \
                mock.patch.object(deploy_op.subprocess, "run") as run:
            with self.assertRaisesRegex(RuntimeError, "does not prove"):
                deploy_op._reconcile_completed(args, operation_dir)
        run.assert_not_called()

    def test_guest_interrupt_kills_rollback_client_stops_unit_then_resumes(self):
        state_dir = Path(self.root, "deploy-operations")
        operation_dir = state_dir / ("a" * 32)
        operation_dir.mkdir(parents=True)
        cli_path = Path(self.root, "fake-municode")
        cli_path.write_text(
            "#!/usr/bin/env python3\n"
            "import json, sys, time\n"
            "a=sys.argv[1:]\n"
            "if a[:2] == ['deploy', 'rollback']:\n"
            "    time.sleep(20)\n"
            "elif a[:3] == ['deploy', 'status', '--instance']:\n"
            "    print(json.dumps({'hostOperation': {'operationId': 'deploy-123', 'phase': 'rollback', "
            "'unit': {'activeState': 'active'}}}))\n"
            "elif a[:2] == ['deploy', 'status']:\n"
            "    print(json.dumps({'operation': {'execution': {'action': 'rollback'}}, "
            "'hostOperation': {'operationId': 'deploy-123', 'phase': 'rolled-back', "
            "'unit': {'activeState': 'inactive'}}, "
            "'publicVersion': {'sourceRevision': '" + "a" * 40 + "'}}))\n"
            "sys.exit(0)\n")
        cli_path.chmod(0o700)
        continue_file = operation_dir / "continue"
        continue_file.touch()
        deploy_op._private(operation_dir / "request.json", {
            "mode": "interrupt", "expected_action": "rollback", "expected_phase": "rolled-back",
            "argv": ["deploy", "rollback", "deploy-123"],
            "continue_file": str(continue_file), "backup_dir": None, "stop_unit": True})
        args = SimpleNamespace(mode="supervise", supervise_mode="interrupt", state_dir=str(state_dir),
                               guard_id="a" * 32, deploy_id="deploy-123", cli=str(cli_path),
                               instance="cloud.vps-sim.example.com", expected_revision="a" * 40,
                               expected_action="rollback", expected_phase="rolled-back", wait_timeout=5,
                               stop_unit=True)
        def interrupt_client(_args, process):
            process.kill()
            process.wait(timeout=5)
            return "active", True, True

        with mock.patch.object(deploy_op, "_wait_for_active_unit",
                               side_effect=interrupt_client):
            deploy_op._supervise(args, operation_dir)
        report = json.loads((operation_dir / "done.json").read_text())
        self.assertEqual(report["receipt"]["outcome"], "succeeded")
        self.assertTrue(report["interrupted_client"])
        self.assertTrue(report["unit_stopped"])
        self.assertTrue(report["active_unit"]["unit_stopped"])
        self.assertEqual(report["resume_exit"], 0)
        self.assertFalse(report["unit_active"])

    def test_wait_for_active_unit_kills_client_after_pinned_unit_signal(self):
        process = deploy_op.subprocess.Popen(["/bin/sleep", "20"])
        args = SimpleNamespace(wait_timeout=2, stop_unit=True)
        try:
            with mock.patch.object(deploy_op, "_unit_watch_command", return_value=[
                    "/bin/sh", "-c", "sleep 0.1; printf 'ACTIVE:active\\n'"]), \
                    mock.patch.object(deploy_op, "_stop_unit") as stop_unit:
                result = deploy_op._wait_for_active_unit(args, process)
            self.assertEqual(result, ("active", True, True))
            self.assertEqual(process.returncode, -9)
            stop_unit.assert_called_once_with(args)
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=5)


if __name__ == "__main__":
    unittest.main()
