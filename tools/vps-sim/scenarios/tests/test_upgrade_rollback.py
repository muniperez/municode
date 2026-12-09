# SPDX-License-Identifier: MPL-2.0
import contextlib
import io
import json
import os
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "harness" / "tests"))
from support import FakeHost, Result, scratch_dir  # noqa: E402

from harness import cli, runs  # noqa: E402
from harness.checkout import Checkout  # noqa: E402
from harness.runs import guest_operation  # noqa: E402
from scenarios import deploy_interrupt, registry, seed_deploy, upgrade_rollback  # noqa: E402
from scenarios.framework import StepFailed  # noqa: E402
from scenarios.tests.test_scenarios import CommandResult, FakeRunner, make_state  # noqa: E402
from scenarios.guest import owner  # noqa: E402
from scenarios.guest import deploy_op  # noqa: E402


class UpgradeRollbackTests(unittest.TestCase):
    def setUp(self):
        self.tmp = scratch_dir()
        self.addCleanup(self.tmp.cleanup)
        self.root = os.path.realpath(self.tmp.name)
        self.state = make_state(self.root, caps=mock.Mock())
        self.state.runner = FakeRunner()
        self.state.remote_port = 40123
        self.state.deploy = {}
        self.state.markers = {}
        self.state.facts.update(source_revision="a" * 40, candidate_revision="b" * 40)

    def test_scenario_reuses_seed_and_registers_both_recovery_steps(self):
        self.assertIs(registry()["upgrade-rollback"], upgrade_rollback)
        steps = upgrade_rollback.build().steps
        names = [step.name for step in steps]
        self.assertEqual(names[:len(seed_deploy.STEPS)], [step.name for step in seed_deploy.STEPS])
        self.assertLess(names.index("owner-bootstrap"), names.index("candidate-source"))
        self.assertLess(names.index("candidate-bundle"), names.index("deploy-plan"))
        self.assertIn("interrupted-apply", names)
        self.assertLess(names.index("interrupted-apply"), names.index("rollback"))
        self.assertEqual(upgrade_rollback.OPTIONS, ("previous_source",))

    def test_seed_runner_precedes_supervised_emulator_which_owns_the_lima_driver(self):
        names = [step.name for step in seed_deploy.STEPS]
        self.assertLess(names.index("runner"), names.index("emulator"))
        self.state.facts["source_revision"] = "a" * 40
        self.state.facts["cli_sha256"] = "b" * 64
        self.state.cli_path = "/verified/municode"
        runner = mock.Mock()
        runner.facts.return_value = {"machine": "aarch64"}
        runner.cli_sha256 = "b" * 64
        runner.check.return_value = "municode 0.0.0-local+sha." + "a" * 40
        self.state.components = mock.Mock(start_runner=mock.Mock(return_value=runner))
        seed_deploy.step_runner(self.state)
        self.state.components.start_runner.assert_called_once_with(self.state.context, self.state.cli_path, None)

        lima_run = object()
        self.state.driver = SimpleNamespace(run=lima_run)
        emulator = SimpleNamespace(url="http://127.0.0.1:40123/v1/", close=mock.Mock())
        self.state.runner = runner
        self.state.components.start_supervised_emulator.return_value = emulator
        evidence = seed_deploy.step_emulator(self.state)
        self.state.components.start_supervised_emulator.assert_called_once_with(
            self.state.context, driver="lima", lima_run=lima_run)
        self.assertEqual((evidence["url"], runner.emulator_url), (emulator.url, emulator.url))

    def test_deploy_plan_binds_the_uploaded_local_build_to_candidate_revision(self):
        response = {"operation": {"plan": {"operationId": "deploy-123",
                                            "targetRelease": {"trust": "local-build"}},
                                  "approvalDigest": "d" * 64}, "blockers": []}
        self.state.runner.responses["deploy plan"] = CommandResult(returncode=0, output=json.dumps(response))
        evidence = upgrade_rollback.step_deploy_plan(self.state)
        self.assertEqual((self.state.deploy["operation_id"], self.state.deploy["approval"]),
                         ("deploy-123", "d" * 64))
        self.assertEqual(evidence["target_revision"], "b" * 40)
        command = next(script for script in self.state.runner.scripts if "deploy plan" in script)
        self.assertIn("--bundle-dir " + upgrade_rollback.CANDIDATE_REMOTE, command)
        self.assertIn("--trust local-build", command)

    def test_rollback_uses_status_open_at_and_acknowledges_resumed_worker(self):
        open_at = "2026-12-01T22:13:10Z"
        response = {"hostOperation": {"openAt": open_at, "workerResumed": True}}
        self.state.runner.responses["deploy status"] = CommandResult(returncode=0, output=json.dumps(response))
        self.state.deploy["operation_id"] = "deploy-123"
        report = {"receipt": {"outcome": "succeeded", "operation": "upgrade"}}
        with mock.patch.object(deploy_interrupt, "run_guarded", return_value=report) as guarded:
            evidence = upgrade_rollback.step_rollback(self.state)
        args = guarded.call_args.args[1]
        self.assertEqual(args[args.index("--accept-data-loss-since") + 1], open_at)
        self.assertIn("--accept-provider-reconciliation", args)
        self.assertEqual(evidence["open_at_used"], open_at)
        self.assertEqual(guarded.call_args.kwargs["expected_revision"], "a" * 40)

    def test_api_marker_helper_checks_authenticated_organization_presence(self):
        slug = "vps-sim-before-0123456789abcdef"
        client = mock.Mock()
        client.call.return_value = {"id": "org_123", "slug": slug}
        args = SimpleNamespace(secret_dir="/private", name="vps-sim marker", slug=slug,
                               api="https://api.example", console="https://example", email="owner@example")
        output = io.StringIO()
        with mock.patch.object(owner, "authenticated_client", return_value=client), \
                contextlib.redirect_stdout(output):
            owner.create_marker(args)
        self.assertEqual(json.loads(output.getvalue()), {"id": "org_123", "slug": slug})
        client.call.assert_called_once_with("POST", "/api/organizations", {"name": args.name, "slug": slug},
                                            expect=(201,))

        client.call.reset_mock()
        client.call.return_value = [{"id": "org_123", "slug": slug}]
        output = io.StringIO()
        with mock.patch.object(owner, "authenticated_client", return_value=client), \
                contextlib.redirect_stdout(output):
            owner.check_marker(args)
        self.assertEqual(json.loads(output.getvalue()), {"present": True, "slug": slug})

    def test_guest_supervisor_kills_apply_client_then_resumes_same_active_host_operation(self):
        state_dir = Path(self.root, "deploy-operations")
        operation_dir = state_dir / ("a" * 32)
        operation_dir.mkdir(parents=True)
        cli_path = Path(self.root, "fake-municode")
        cli_path.write_text(
            "#!/usr/bin/env python3\n"
            "import json, sys, time\n"
            "a=sys.argv[1:]\n"
            "if a[:2] == ['deploy', 'apply']:\n"
            "    time.sleep(20)\n"
            "elif a[:3] == ['deploy', 'status', '--instance']:\n"
            "    print(json.dumps({'hostOperation': {'operationId': 'deploy-123', 'phase': 'drain', "
            "'unit': {'activeState': 'active'}}}))\n"
            "elif a[:2] == ['deploy', 'status']:\n"
            "    print(json.dumps({'operation': {'execution': {'action': 'apply'}}, "
            "'hostOperation': {'operationId': 'deploy-123', 'phase': 'committed', "
            "'unit': {'activeState': 'inactive'}}, "
            "'publicVersion': {'sourceRevision': '" + "b" * 40 + "'}}))\n"
            "sys.exit(0)\n")
        cli_path.chmod(0o700)
        continue_file = operation_dir / "continue"
        continue_file.touch()
        deploy_op._private(operation_dir / "request.json", {
            "mode": "interrupt", "expected_action": "apply", "expected_phase": "committed",
            "argv": ["deploy", "apply", "deploy-123"],
            "continue_file": str(continue_file), "backup_dir": None})
        args = SimpleNamespace(mode="supervise", state_dir=str(state_dir), guard_id="a" * 32,
                               deploy_id="deploy-123", cli=str(cli_path), instance="api.example.com",
                               expected_revision="b" * 40, expected_action="apply", expected_phase="committed",
                               wait_timeout=5, stop_unit=False)

        def interrupt_client(_args, process):
            process.kill()
            process.wait(timeout=5)
            return "active", True, False

        with mock.patch.object(deploy_op, "_wait_for_active_unit", side_effect=interrupt_client):
            deploy_op._supervise(args, operation_dir)
        report = json.loads((operation_dir / "done.json").read_text())
        self.assertEqual(report["receipt"]["outcome"], "succeeded")
        self.assertTrue(report["interrupted_client"])
        self.assertEqual(report["active_unit"]["active_state"], "active")
        self.assertEqual(report["resume_exit"], 0)
        self.assertFalse(report["unit_active"])

    def test_guest_waiter_passes_required_continue_file_to_supervisor(self):
        state_dir = Path(self.root, "deploy-operations")
        args = SimpleNamespace(
            mode="interrupt", state_dir=str(state_dir), guard_id="a" * 32,
            deploy_id="deploy-123", cli="/verified/municode", instance="api.example.com",
            expected_revision="b" * 40, expected_action="apply", expected_phase="committed",
            continue_file="/private/continue", backup_dir=None, wait_timeout=5,
            argv=["deploy", "apply", "deploy-123"])
        commands = []

        def start_supervisor(command, **_kwargs):
            commands.append(command)
            operation_dir = state_dir / args.guard_id
            deploy_op._private(operation_dir / "done.json", {
                "receipt": {"outcome": "succeeded"}})
            return mock.Mock(poll=mock.Mock(return_value=None))

        with mock.patch.object(deploy_op.subprocess, "Popen", side_effect=start_supervisor), \
                contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(deploy_op._wait(args), 0)

        command = commands[0]
        self.assertIn("--continue-file", command)
        self.assertEqual(command[command.index("--continue-file") + 1], args.continue_file)

    def test_real_down_command_returns_exit_four_while_upgrade_guard_is_active(self):
        os.makedirs(os.path.join(self.root, ".local", "artifacts"), exist_ok=True)
        host = FakeHost({("git", "-C", self.root, "check-ignore"): Result(0),
                         ("git", "-C"): Result(0, self.root + "\n")})
        with mock.patch.object(runs.sockets, "planned_socket_paths", return_value=("", [])):
            store = runs.RunStore(host, Checkout(self.root))
            manifest = store.create({})
            context = SimpleNamespace(run_id=manifest["run_id"], record=store.recorder(manifest))
            with guest_operation(context, "upgrade") as operation:
                stdout, stderr = io.StringIO(), io.StringIO()
                with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
                    code = cli.main(["--checkout", self.root, "down", "--run-id", manifest["run_id"]], host=host)
                self.assertEqual(code, cli.EXIT_TEARDOWN)
                self.assertIn("teardown incomplete", stderr.getvalue())
                operation.confirm({"schema": 1, "operation_id": operation.operation_id, "operation": "upgrade",
                                   "state": "completed", "outcome": "succeeded", "maintenance": "clear"})
            self.assertTrue(store.teardown(manifest["run_id"]).ok)


if __name__ == "__main__":
    unittest.main()
