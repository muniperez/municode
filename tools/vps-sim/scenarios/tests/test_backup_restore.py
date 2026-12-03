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
        self.assertEqual(br.OPTIONS, ("previous_source",))
        self.assertLess(names.index("candidate-source"), names.index("deploy-plan"))
        self.assertLess(names.index("candidate-upload"), names.index("deploy-plan"))
        self.assertLess(names.index("apply-with-backup"), names.index("verify-offhost-backup"))
        self.assertLess(names.index("verify-offhost-backup"), names.index("state-change"))
        self.assertLess(names.index("state-change"), names.index("interrupted-restore"))
        self.assertLess(names.index("interrupted-restore"), names.index("restore-reconcile"))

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
        self.assertTrue(evidence["unit_stopped"])
        self.assertEqual(evidence["teardown_exit"], 4)

    def test_pinned_stop_unit_uses_instance_identity_and_host_key(self):
        config = Path(self.root, "config")
        instance = config / "instances" / "cloud.vps-sim.example.com"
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
                mock.patch.object(deploy_op.subprocess, "run", return_value=SimpleNamespace(returncode=0)) as run:
            deploy_op._stop_unit(args)
        command = run.call_args.args[0]
        self.assertIn("StrictHostKeyChecking=yes", command)
        self.assertIn("HostKeyAlias=municode-instance", command)
        self.assertIn("UserKnownHostsFile=" + str(known_hosts), command)
        self.assertEqual(command[-3:], ["systemctl", "stop", "municode-deploy-deploy-123.service"])

    def test_pinned_stop_unit_rejects_host_key_not_matching_instance_record(self):
        config = Path(self.root, "config")
        instance = config / "instances" / "cloud.vps-sim.example.com"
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
        with mock.patch.object(deploy_op, "_stop_unit") as stop_unit:
            deploy_op._supervise(args, operation_dir)
        report = json.loads((operation_dir / "done.json").read_text())
        stop_unit.assert_called_once_with(args)
        self.assertEqual(report["receipt"]["outcome"], "succeeded")
        self.assertTrue(report["interrupted_client"])
        self.assertTrue(report["unit_stopped"])
        self.assertTrue(report["active_unit"]["unit_stopped"])
        self.assertEqual(report["resume_exit"], 0)
        self.assertFalse(report["unit_active"])


if __name__ == "__main__":
    unittest.main()
