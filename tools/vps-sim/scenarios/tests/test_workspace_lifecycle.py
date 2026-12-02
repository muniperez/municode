# SPDX-License-Identifier: MPL-2.0
import io
import json
import os
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "harness" / "tests"))
from support import FakeHost, scratch_dir  # noqa: E402

from harness import components  # noqa: E402
from scenarios import registry, seed_deploy, workspace_lifecycle as lifecycle  # noqa: E402


def make_state(root):
    context = components.RunContext(
        run_id="abcdef", checkout=root, run_dir=root, lima_home=root + "/a", network="n",
        env={"PATH": "/usr/bin"}, python=None, log=lambda *_args: None, record=mock.Mock())
    return lifecycle.WorkspaceLifecycleState(
        host=FakeHost(), context=context, source_root=root, caps=mock.Mock(), sleep=lambda _seconds: None)


class ApiRunner:
    def __init__(self, value):
        self.value = value
        self.calls = []

    def sh(self, script, timeout=300, input_bytes=None):
        self.calls.append((script, timeout, input_bytes))
        return SimpleNamespace(returncode=0, output=json.dumps(self.value))


class WorkspaceLifecycleTests(unittest.TestCase):
    def setUp(self):
        self._tmp = scratch_dir()
        self.addCleanup(self._tmp.cleanup)
        self.root = os.path.realpath(self._tmp.name)

    def test_scenario_reuses_seed_steps_then_registers_workspace_lifecycle(self):
        scenario = lifecycle.build()
        names = [step.name for step in scenario.steps]
        seed_names = [step.name for step in seed_deploy.STEPS]
        expected = []
        for name in seed_names:
            if name == "emulator-forward":
                expected.append("supervised-emulator")
            expected.append(name)
        expected.extend(["workspace-provider", "workspace-create-list", "workspace-t3", "workspace-stop-start",
                         "workspace-delete", "workspace-outcome-unknown", "emulator-loss-recovery"])
        self.assertEqual(expected, names)
        self.assertIs(registry()["workspace-lifecycle"], lifecycle)

    def test_api_calls_keep_the_owner_token_out_of_command_and_capture_body_on_stdin(self):
        state = make_state(self.root)
        state.runner = ApiRunner({"status": 201, "body": {"id": "provider_1"}})
        result = lifecycle._api(state, "POST", "/api/providers", {
            "organizationId": "org_1", "credential": seed_deploy.SIM_TOKEN}, expected=(201,))
        self.assertEqual({"id": "provider_1"}, result)
        script, _, payload = state.runner.calls[0]
        self.assertNotIn(seed_deploy.SIM_TOKEN, script)
        self.assertIn('"Authorization": "Bearer " + token', lifecycle._API_CLIENT)
        self.assertEqual(seed_deploy.SIM_TOKEN, json.loads(payload)["credential"])

    def test_provider_registration_uses_simulator_account_and_arm64_plan(self):
        state = make_state(self.root)
        state.runner = ApiRunner(None)
        state.emulator = SimpleNamespace(url="http://127.0.0.1:41000/v1/")
        state.facts["organization_id"] = "org_1"
        responses = [
            {"organizations": [{"id": "org_1", "role": "api_key"}]},
            {"id": "provider_1"},
            {"id": "plan_1", "buildPlatform": "linux/arm64"},
            {"available": True, "options": [
                {"imageId": lifecycle.IMAGE_ID, "planId": "plan_1", "sku": lifecycle.SERVER_TYPE}]},
        ]
        requests = []

        def api(_state, method, path, body=None, expected=(200,)):
            requests.append((method, path, body, expected))
            return responses.pop(0)

        with mock.patch.object(lifecycle, "_api", side_effect=api), \
                mock.patch.object(lifecycle, "_target_ssh") as target_ssh:
            result = lifecycle.step_register_workspace_provider(state)

        self.assertEqual("local-only", result["storage"])
        self.assertEqual("synthetic", result["credential"])
        provider = requests[1][2]
        self.assertEqual(("hetzner", seed_deploy.SIM_TOKEN),
                         (provider["providerType"], provider["credential"]))
        plan = requests[2][2]
        self.assertEqual(("fsn1", "cax21", "linux/arm64"),
                         (plan["region"], plan["sku"], plan["buildPlatform"]))
        self.assertEqual("provider_1", state.facts["provider_account_id"])
        self.assertEqual("plan_1", state.facts["plan_id"])
        target_ssh.assert_called_once()

    def test_workspace_create_requests_local_storage_and_starts_primary_vm(self):
        state = make_state(self.root)
        state.facts.update(organization_id="org_1", plan_id="plan_1")
        responses = []

        def api(_state, method, path, body=None, expected=(200,)):
            responses.append((method, path, body, expected))
            return {"id": "workspace_1", "phase": "starting"}

        with mock.patch.object(lifecycle, "_api", side_effect=api):
            created = lifecycle._create_workspace(state, name="lifecycle")

        self.assertEqual("workspace_1", created["id"])
        request = responses[0][2]
        self.assertEqual(0, request["volumeSizeGb"])
        self.assertFalse(request["externalStorage"])
        self.assertTrue(request["startPrimaryVm"])
        self.assertEqual("plan_1", request["planId"])

    def test_workspace_scenario_reattaches_seed_supervisor_after_runner_is_ready(self):
        state = make_state(self.root)
        old = mock.Mock(url="http://127.0.0.1:41000/v1/")
        managed = mock.Mock(url="http://127.0.0.1:41001/v1/")
        state.emulator = old
        state.runner = SimpleNamespace(emulator_url=old.url)
        state.components.attach_supervised_emulator = mock.Mock(return_value=managed)

        result = lifecycle.step_supervise_emulator(state)

        self.assertTrue(result["supervised"])
        old.close.assert_called_once_with()
        state.components.attach_supervised_emulator.assert_called_once_with(state.context)
        self.assertIs(state.emulator, managed)
        self.assertEqual(managed.url, state.runner.emulator_url)

    def test_emulator_resource_filter_requires_all_ownership_labels(self):
        resources = [
            {"id": 1, "labels": {"managed-by": "municode", "organization": "org_1",
                                 "workspace": "ws_1", "kind": "primary"}},
            {"id": 2, "labels": {"managed-by": "municode", "organization": "org_1",
                                 "workspace": "ws_2", "kind": "primary"}},
            {"id": 3, "labels": {"managed-by": "municode", "organization": "org_1",
                                 "workspace": "ws_1", "kind": "secondary"}},
        ]
        self.assertEqual([1], [item["id"] for item in lifecycle._owned(resources, "org_1", "ws_1")])

    def test_emulator_loss_case_targets_the_server_create_boundary(self):
        self.assertEqual(("POST", "/v1/servers", "outcome_unknown"),
                         tuple(lifecycle.OUTCOME_UNKNOWN_FAULT[key] for key in ("method", "path", "kind")))
        self.assertEqual(("POST", "/v1/servers", "delay", 30),
                         tuple(lifecycle.IN_FLIGHT_FAULT[key] for key in ("method", "path", "kind", "seconds")))

    def test_worker_failure_diagnostic_only_reports_allowlisted_fields(self):
        state = make_state(self.root)
        summary = {
            "available": True, "operation_kind": "start", "step": "allocate",
            "exception_type": "HttpRequestException", "http_status": "502",
            "token": "must-not-appear",
        }
        with mock.patch.object(lifecycle, "_target_ssh", return_value=json.dumps(summary)) as ssh:
            result = lifecycle._worker_failure_diagnostic(state)

        self.assertEqual("worker start step allocate: HttpRequestException (HTTP 502)", result)
        self.assertNotIn("must-not-appear", result)
        self.assertIn('"docker", "logs"', ssh.call_args.args[1])

    def test_worker_failure_diagnostic_rejects_untrusted_log_fields(self):
        state = make_state(self.root)
        summary = {
            "available": True, "operation_kind": "start", "step": "allocate",
            "exception_type": "HttpRequestException\nsecret", "http_status": "502",
        }
        with mock.patch.object(lifecycle, "_target_ssh", return_value=json.dumps(summary)):
            self.assertEqual("worker failure details unavailable",
                             lifecycle._worker_failure_diagnostic(state))

    def test_worker_log_filter_emits_only_sanitized_failure_fields(self):
        output = io.StringIO()
        log_line = json.dumps({
            "Message": "Workspace operation op_secret failed; credential=never-print",
            "State": {
                "{OriginalFormat}": (
                    "Workspace operation {OperationId} ({OperationKind}) failed at step {Step}; "
                    "exception type {ExceptionType}; HTTP status {HttpStatusCode}. Reconciliation is required."
                ),
                "OperationId": "op_secret", "OperationKind": "start", "Step": "allocate",
                "ExceptionType": "HttpRequestException", "HttpStatusCode": 502,
                "credential": "never-print",
            },
        })
        calls = [
            SimpleNamespace(returncode=0, stdout="worker-id\n", stderr=""),
            SimpleNamespace(returncode=0, stdout=log_line + "\n", stderr=""),
        ]
        with mock.patch("subprocess.run", side_effect=calls), mock.patch("sys.stdout", output):
            try:
                exec(compile(lifecycle._WORKER_FAILURE_LOG, "<worker-log-filter>", "exec"), {})
            except SystemExit as exit_error:
                self.assertEqual(0, exit_error.code)

        result = json.loads(output.getvalue())
        self.assertEqual({
            "available": True, "operation_kind": "start", "step": "allocate",
            "exception_type": "HttpRequestException", "http_status": "502",
        }, result)
        self.assertNotIn("op_secret", output.getvalue())
        self.assertNotIn("credential", output.getvalue())


if __name__ == "__main__":
    unittest.main()
