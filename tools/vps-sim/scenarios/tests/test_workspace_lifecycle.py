# SPDX-License-Identifier: MPL-2.0
import io
import http.server
import json
import os
import socket
import ssl
import subprocess
import sys
import threading
import unittest
import urllib.error
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "harness" / "tests"))
from support import FakeHost, scratch_dir  # noqa: E402

from harness import components, emulator_supervisor  # noqa: E402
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

    def test_run_report_names_local_e2e_resource_scaling(self):
        state = make_state(self.root)
        scaling = {"server_type": "cax21", "provider_memory_mib": 8192, "lima_memory_mib": 4096}
        state.context.extras["local-e2e resource scaling"] = scaling
        step = next(item.run for item in lifecycle.build().steps if item.name == "lima-driver")
        with mock.patch.object(seed_deploy, "step_lima_driver", return_value={"network": "n"}):
            evidence = step(state)
        self.assertEqual(scaling, evidence["local-e2e resource scaling"])

    def test_t3_probe_reports_only_allowlisted_transport_categories(self):
        cases = (
            (urllib.error.URLError(ssl.SSLCertVerificationError(1, "private certificate detail")),
             "tls_certificate_verification_failed"),
            (urllib.error.URLError(socket.gaierror(-2, "private hostname detail")),
             "dns_resolution_failed"),
            (urllib.error.URLError(TimeoutError("private timeout detail")), "request_timeout"),
            (urllib.error.URLError("private transport detail"), "transport_error"),
        )
        for error, expected in cases:
            with self.subTest(category=expected):
                output = io.StringIO()
                with mock.patch.object(sys, "stdin", io.StringIO("https://safe.invalid/")), \
                        mock.patch.object(sys, "stdout", output), \
                        mock.patch("urllib.request.build_opener", return_value=SimpleNamespace(
                            open=mock.Mock(side_effect=error))):
                    exec(lifecycle._T3_PROBE, {})
                result = json.loads(output.getvalue())
                self.assertEqual(expected, result["failure"])
                self.assertIsNone(result["status"])
                self.assertNotIn("private", output.getvalue())

        output = io.StringIO()
        http_error = urllib.error.HTTPError("https://safe.invalid/", 503, "unavailable", None, None)
        with mock.patch.object(sys, "stdin", io.StringIO("https://safe.invalid/")), \
                mock.patch.object(sys, "stdout", output), \
                mock.patch("urllib.request.build_opener", return_value=SimpleNamespace(
                    open=mock.Mock(side_effect=http_error))):
            exec(lifecycle._T3_PROBE, {})
        self.assertEqual({"failure": None, "status": 503}, json.loads(output.getvalue()))

    def test_t3_probe_redeems_launch_redirect_with_its_session_cookie(self):
        class Gateway(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                if self.path.startswith("/__municode/launch?code="):
                    self.send_response(302)
                    self.send_header("Location", "/")
                    self.send_header("Set-Cookie", "municode-workspace=session; Path=/; HttpOnly")
                    self.end_headers()
                elif self.path == "/" and self.headers.get("Cookie") == "municode-workspace=session":
                    self.send_response(200)
                    self.end_headers()
                else:
                    self.send_response(401)
                    self.end_headers()

            def log_message(self, *_args):
                pass

        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Gateway)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        url = "http://127.0.0.1:{}/__municode/launch?code={}".format(
            server.server_address[1], "a" * 64)
        result = subprocess.run([sys.executable, "-c", lifecycle._T3_PROBE], input=url.encode(),
                                capture_output=True, timeout=10, check=True)
        self.assertEqual({"failure": None, "status": 200}, json.loads(result.stdout))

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

    def test_api_failures_do_not_report_resource_identifiers(self):
        state = make_state(self.root)
        state.runner = ApiRunner({
            "status": 409, "body": {"error": {
                "code": "workspace_operation_stale",
                "message": "Wait for the current workspace operation or worker lease before reconciliation.",
            }},
        })
        with self.assertRaisesRegex(lifecycle.StepFailed, "HTTP 409 \\(workspace_operation_stale\\)") as caught:
            lifecycle._api(
                state, "POST",
                "/api/development-workspaces/private_workspace/vms/private_vm/reconcile-start")
        self.assertNotIn("private_workspace", str(caught.exception))
        self.assertNotIn("private_vm", str(caught.exception))
        self.assertIn("stale_predicate=operation_or_lease_active", str(caught.exception))

    def test_stale_reconciliation_diagnostic_is_allowlisted(self):
        state = make_state(self.root)
        state.runner = ApiRunner({
            "status": 409, "body": {"error": {
                "code": "workspace_operation_stale",
                "message": "private workspace private_vm lease token value",
            }},
        })
        with self.assertRaises(lifecycle.StepFailed) as caught:
            lifecycle._api(
                state, "POST",
                "/api/development-workspaces/private_workspace/vms/private_vm/reconcile-start")
        self.assertIn("stale_predicate=unclassified", str(caught.exception))
        self.assertNotIn("private", str(caught.exception))
        self.assertNotIn("token", str(caught.exception))

    def test_uncertain_reconcile_timeout_reports_predicate_counts(self):
        state = make_state(self.root)
        state.facts["organization_id"] = "org_1"
        stale = lifecycle.StepFailed(
            "control-plane API request returned HTTP 409 (workspace_operation_stale) "
            "[stale_predicate=operation_or_lease_active]")
        with mock.patch.object(lifecycle, "_vm", side_effect=[
                    {"id": "vm_1", "generation": 1},
                    {"startupOperationStatus": "running"},
                ]), \
                mock.patch.object(lifecycle, "_get_workspace", return_value={"phase": "blocked"}), \
                mock.patch.object(lifecycle, "_api", side_effect=stale), \
                mock.patch.object(lifecycle.time, "monotonic", side_effect=[0, 181]):
            with self.assertRaisesRegex(
                    lifecycle.StepFailed,
                    "stale_predicates=operation_or_lease_active:1; startup_operation_status=running"):
                lifecycle._stop_unenrolled_uncertain_create(
                    state, "workspace_1", {"id": "workspace_1", "primaryVmId": "vm_1"})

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

    def test_workspace_is_stopped_and_confirmed_before_delete(self):
        state = make_state(self.root)
        state.facts.update(organization_id="org_1")
        with mock.patch.object(lifecycle, "_api", return_value={}) as api, \
                mock.patch.object(lifecycle, "_wait_workspace", return_value={"phase": "stopped"}) as wait:
            result = lifecycle._stop_workspace(state, "workspace_1")
        api.assert_called_once_with(
            state, "POST", "/api/development-workspaces/workspace_1/stop?organizationId=org_1")
        wait.assert_called_once_with(
            state, "workspace_1", phase="stopped", desired="stopped", timeout=900)
        self.assertEqual("stopped", result["phase"])

    def test_uncertain_create_reconciles_then_stops_before_delete_fence(self):
        state = make_state(self.root)
        state.facts.update(organization_id="org_1")
        workspace = {"id": "workspace_1", "primaryVmId": "vm_1"}
        stale = lifecycle.StepFailed("control-plane API request returned HTTP 409 (workspace_operation_stale)")
        transition = lifecycle.StepFailed("control-plane API request returned HTTP 409 (workspace_transition_in_progress)")
        calls = [
            mock.call(state, "POST", "/api/development-workspaces/workspace_1/vms/vm_1/reconcile-start?organizationId=org_1",
                      {"generation": 1}),
            mock.call(state, "POST", "/api/development-workspaces/workspace_1/vms/vm_1/reconcile-start?organizationId=org_1",
                      {"generation": 1}),
            mock.call(state, "POST", "/api/development-workspaces/workspace_1/stop?organizationId=org_1"),
            mock.call(state, "POST", "/api/development-workspaces/workspace_1/stop?organizationId=org_1"),
        ]
        with mock.patch.object(lifecycle, "_vm", return_value={"id": "vm_1", "generation": 1}), \
                mock.patch.object(lifecycle, "_api", side_effect=[stale, None, transition, None]) as api, \
                mock.patch.object(lifecycle, "_get_workspace", return_value={
                    "phase": "blocked", "desiredState": "stopped",
                    "errorCode": "workspace_unenrolled_delete_required"}):
            stopped = lifecycle._stop_unenrolled_uncertain_create(state, "workspace_1", workspace)
        self.assertEqual("workspace_unenrolled_delete_required", stopped["errorCode"])
        self.assertEqual(calls, api.call_args_list)

    def test_uncertain_create_stop_wait_has_a_classified_deadline(self):
        state = make_state(self.root)
        state.facts.update(organization_id="org_1")
        with mock.patch.object(lifecycle, "_vm", return_value={"id": "vm_1", "generation": 1}), \
                mock.patch.object(lifecycle, "_api", return_value=None), \
                mock.patch.object(lifecycle, "_get_workspace", return_value={
                    "phase": "draining", "desiredState": "stopped"}), \
                mock.patch.object(lifecycle.time, "monotonic", side_effect=[0, 0, 0, 301]):
            with self.assertRaisesRegex(
                    lifecycle.StepFailed,
                    "uncertain create stop timed out before the local-data deletion fence \\(stop_pending\\)"):
                lifecycle._stop_unenrolled_uncertain_create(
                    state, "workspace_1", {"id": "workspace_1", "primaryVmId": "vm_1"})

    def test_workspace_deletion_stops_immediately_on_a_classified_blocker(self):
        state = make_state(self.root)
        with mock.patch.object(lifecycle, "_get_workspace", return_value={
            "phase": "blocked", "errorCode": "workspace_delete_identity_mismatch",
            "errorMessage": "The retained VPS placement or IP changed."}):
            with self.assertRaisesRegex(
                    lifecycle.StepFailed, "workspace deletion blocked \\(delete_server_identity_mismatch\\)"):
                lifecycle._wait_workspace_deleted(state, "workspace_1", timeout=300)

    def test_unknown_workspace_error_message_keeps_generic_state_category(self):
        workspace = {
            "phase": "blocked", "errorCode": "workspace_delete_identity_mismatch",
            "errorMessage": "Unrecognized private detail",
        }
        self.assertEqual("delete_identity_mismatch", lifecycle._workspace_state_category(workspace))

    def test_uncertain_delete_injects_provider_identity_failure_and_retains_server(self):
        state = make_state(self.root)
        state.emulator = SimpleNamespace(url="http://127.0.0.1:41000/v1/")
        state.facts.update(organization_id="org_1", unknown_workspace_id="workspace_1")
        with mock.patch.object(lifecycle, "_set_faults") as set_faults, \
                mock.patch.object(lifecycle, "_delete_workspace") as delete, \
                mock.patch.object(lifecycle, "_get_workspace", side_effect=[
                    {"phase": "deleting"},
                    {"phase": "delete_failed", "errorCode": "workspace_delete_reconciliation_required"},
                ]), \
                mock.patch.object(lifecycle, "_fault_state", return_value={"fired": [
                    {"method": "GET", "path": "/v1/servers/42", "kind": "http"},
                    {"method": "GET", "path": "/v1/servers/42", "kind": "http"},
                ]}), \
                mock.patch.object(lifecycle, "_clear_faults") as clear_faults, \
                mock.patch.object(lifecycle, "_emulator", return_value=(200, {"server": {
                    "id": 42, "labels": {
                        "managed-by": "municode", "organization": "org_1",
                        "workspace": "workspace_1", "kind": "primary",
                    },
                }})) as emulator:
            evidence = lifecycle._assert_uncertain_delete_fails_closed(state, "workspace_1", "42")
        set_faults.assert_called_once_with(state, [{
            "method": "GET", "path": "/v1/servers/42", "kind": "http", "status": 503, "times": 100,
        }])
        delete.assert_called_once_with(state, "workspace_1")
        clear_faults.assert_called_once_with(state)
        emulator.assert_called_once_with(state, "GET", "servers/42")
        self.assertEqual(
            {"phase": "delete_failed", "delete_blocker": "delete_reconciliation_required",
             "identity_read_failures": 2, "provider_server_retained": True}, evidence)

    def test_uncertain_server_cleanup_removes_only_labeled_resources(self):
        state = make_state(self.root)
        state.facts.update(organization_id="org_1", unknown_workspace_id="workspace_1")
        labels = {
            "managed-by": "municode", "organization": "org_1",
            "workspace": "workspace_1", "kind": "primary",
        }
        server = {
            "id": 7, "labels": labels,
            "public_net": {"ipv4": {"id": 8}, "firewalls": [{"id": 9, "status": "applied"}]},
        }
        responses = [
            (200, {"firewall": {"labels": labels,
                                "applied_to": [{"type": "server", "server": {"id": 7}}]}}),
            (200, {}), (404, {}), (404, {}),
            (200, {"firewall": {"labels": labels, "applied_to": []}}), (204, None),
            (200, {"servers": []}), (200, {"primary_ips": []}), (200, {"firewalls": []}),
        ]
        with mock.patch.object(lifecycle, "_emulator", side_effect=responses) as emulator:
            removed = lifecycle._cleanup_uncertain_server(state, server)
        self.assertEqual({"servers": 0, "primary_ips": 0, "firewalls": 0}, removed)
        calls = [(call.args[1], call.args[2]) for call in emulator.call_args_list]
        self.assertEqual([
            ("GET", "firewalls/9"), ("DELETE", "servers/7"), ("GET", "servers/7"),
            ("GET", "primary_ips/8"), ("GET", "firewalls/9"), ("DELETE", "firewalls/9"),
            ("GET", "servers"), ("GET", "primary_ips"), ("GET", "firewalls"),
        ], calls)

    def test_uncertain_server_cleanup_refuses_foreign_firewall_before_deleting_server(self):
        state = make_state(self.root)
        state.facts.update(organization_id="org_1", unknown_workspace_id="workspace_1")
        server = {
            "id": 7,
            "labels": {"managed-by": "municode", "organization": "org_1",
                       "workspace": "workspace_1", "kind": "primary"},
            "public_net": {"ipv4": {"id": 8}, "firewalls": [{"id": 9}]},
        }
        with mock.patch.object(lifecycle, "_emulator", return_value=(200, {
                "firewall": {"labels": {"managed-by": "other"}, "applied_to": []}})) as emulator:
            with self.assertRaisesRegex(lifecycle.StepFailed, "refused an unverified firewall"):
                lifecycle._cleanup_uncertain_server(state, server)
        emulator.assert_called_once_with(state, "GET", "firewalls/9")

    def test_t3_timeout_retries_with_a_fresh_launch_url(self):
        state = make_state(self.root)
        state.facts["workspace_id"] = "workspace_1"
        state.runner = SimpleNamespace(sh=mock.Mock(side_effect=[
            SimpleNamespace(returncode=0, output='{"failure":"request_timeout","status":null}'),
            SimpleNamespace(returncode=0, output='{"failure":null,"status":200}'),
        ]))
        launches = [
            {"url": "https://gateway.invalid/launch?code=first"},
            {"url": "https://gateway.invalid/launch?code=second"},
        ]
        with mock.patch.object(lifecycle, "_get_workspace", return_value={"id": "workspace_1"}), \
                mock.patch.object(lifecycle, "_vm", return_value={"id": "vm_1", "generation": 2}), \
                mock.patch.object(lifecycle, "_api", side_effect=launches) as api:
            result = lifecycle.step_t3(state)
        self.assertEqual(2, result["attempts"])
        self.assertEqual(2, api.call_count)
        self.assertIn(b"code=first", state.runner.sh.call_args_list[0].kwargs["input_bytes"])
        self.assertIn(b"code=second", state.runner.sh.call_args_list[1].kwargs["input_bytes"])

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

    def test_emulator_loss_uses_supervisor_snapshot_and_closes_dns_before_loss(self):
        state = make_state(self.root)
        state.facts["organization_id"] = "org_1"
        state.emulator = SimpleNamespace(pid=123, state_dir=self.root, url="http://127.0.0.1:41000/v1/")
        state.dns = SimpleNamespace(close=mock.Mock())
        state.driver = SimpleNamespace(run=SimpleNamespace(set_test_resolver=mock.Mock()))
        state.components.supervised_emulator_status = mock.Mock(return_value={"status": "lost"})
        state.components.attach_supervised_emulator = mock.Mock(
            side_effect=emulator_supervisor.EmulatorLost("safe lost state"))
        with mock.patch.object(lifecycle, "_set_faults"), \
                mock.patch.object(lifecycle, "_create_workspace", return_value={"id": "workspace_1"}), \
                mock.patch.object(lifecycle, "_fault_state", return_value={"fired": [
                    {"method": "POST", "path": "/v1/servers", "kind": "delay"}]}), \
                mock.patch.object(lifecycle.os, "kill"), \
                mock.patch.object(lifecycle, "_api", return_value=None), \
                mock.patch.object(lifecycle, "_get_workspace", return_value={"phase": "blocked"}), \
                mock.patch.object(emulator_supervisor.service, "read_private_json", return_value={
                    "state": {"servers": []}}):
            result = lifecycle.step_emulator_loss_recovery(state)
        self.assertEqual("EmulatorLost", result["loss_reported"])
        self.assertEqual("not restarted with empty state", result["recovery"])
        state.driver.run.set_test_resolver.assert_called_once_with(None, None)
        state.components.attach_supervised_emulator.assert_called_once_with(state.context)

    def test_worker_failure_diagnostic_only_reports_allowlisted_fields(self):
        state = make_state(self.root)
        summary = {
            "available": True, "operation_kind": "start", "step": "allocate",
            "exception_type": "HttpRequestException", "http_status": "502",
            "failure_site": "provider_action_failed", "provider_action_status": "error",
            "provider_action_error_code": "action_failed", "provider_failure_type": "lima_process_timeout",
            "provider_failure_stage": "limactl_create", "provider_failure_exit_code": 1,
            "provider_failure_category": "host_permission_denied",
            "token": "must-not-appear",
        }
        with mock.patch.object(lifecycle, "_target_ssh", return_value=json.dumps(summary)) as ssh:
            result = lifecycle._worker_failure_diagnostic(state)

        self.assertEqual(
            "worker start step allocate: HttpRequestException (provider_action_failed); "
            "provider action error action_failed (lima_process_timeout); Lima stage limactl_create "
            "exit 1; Lima category host_permission_denied (HTTP 502)", result)
        self.assertNotIn("must-not-appear", result)
        self.assertIn('"docker", "logs"', ssh.call_args.args[1])

    def test_worker_failure_diagnostic_rejects_untrusted_log_fields(self):
        state = make_state(self.root)
        summary = {
            "available": True, "operation_kind": "start", "step": "allocate",
            "exception_type": "HttpRequestException\nsecret", "http_status": "502",
            "failure_site": "provider_action_failed", "provider_action_status": "error",
            "provider_action_error_code": "secret-provider-code", "provider_failure_type": "secret-lima-type",
            "provider_failure_stage": "secret-command", "provider_failure_exit_code": 9000,
            "provider_failure_category": "secret-diagnostic",
        }
        with mock.patch.object(lifecycle, "_target_ssh", return_value=json.dumps(summary)):
            self.assertEqual("worker failure details unavailable",
                             lifecycle._worker_failure_diagnostic(state))

    def test_worker_log_filter_emits_only_sanitized_failure_fields(self):
        output = io.StringIO()
        log_line = json.dumps({
            "Message": "Workspace operation op_secret failed; credential=never-print; user-data=secret",
            "State": {
                "{OriginalFormat}": (
                    "Workspace operation ({OperationKind}) failed at step {Step}; "
                    "exception type {ExceptionType}; HTTP status {HttpStatusCode}; failure site {FailureSite}; "
                    "provider action status {ProviderActionStatus}; provider action error code "
                    "{ProviderActionErrorCode}; provider failure type {ProviderFailureType}; "
                    "provider failure stage {ProviderFailureStage}; provider failure exit code "
                    "{ProviderFailureExitCode}; provider failure category {ProviderFailureCategory}. "
                    "Reconciliation is required."
                ),
                "OperationId": "op_secret", "OperationKind": "start", "Step": "server-ready",
                "ExceptionType": "HttpRequestException", "HttpStatusCode": 502,
                "FailureSite": "provider_action_failed", "ProviderActionStatus": "error",
                "ProviderActionErrorCode": "action_failed", "ProviderFailureType": "lima_process_timeout",
                "ProviderFailureStage": "limactl_create", "ProviderFailureExitCode": 1,
                "ProviderFailureCategory": "host_permission_denied",
                "credential": "never-print", "userData": "secret",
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
            "available": True, "operation_kind": "start", "step": "server-ready",
            "exception_type": "HttpRequestException", "http_status": "502",
            "failure_site": "provider_action_failed", "provider_action_status": "error",
            "provider_action_error_code": "action_failed", "provider_failure_type": "lima_process_timeout",
            "provider_failure_stage": "limactl_create", "provider_failure_exit_code": 1,
            "provider_failure_category": "host_permission_denied",
        }, result)
        self.assertNotIn("op_secret", output.getvalue())
        self.assertNotIn("credential", output.getvalue())
        self.assertNotIn("user-data", output.getvalue())
        self.assertNotIn("secret", output.getvalue())

    def test_worker_log_filter_rejects_unallowlisted_diagnostic_values(self):
        output = io.StringIO()
        log_line = json.dumps({
            "State": {
                "{OriginalFormat}": (
                    "Workspace operation ({OperationKind}) failed at step {Step}; "
                    "exception type {ExceptionType}; HTTP status {HttpStatusCode}; failure site {FailureSite}; "
                    "provider action status {ProviderActionStatus}; provider action error code "
                    "{ProviderActionErrorCode}; provider failure type {ProviderFailureType}; "
                    "provider failure stage {ProviderFailureStage}; provider failure exit code "
                    "{ProviderFailureExitCode}; provider failure category {ProviderFailureCategory}. "
                    "Reconciliation is required."
                ),
                "OperationKind": "start", "Step": "server-ready",
                "ExceptionType": "WorkspaceOperationFailureException", "HttpStatusCode": None,
                "FailureSite": "server_absent", "ProviderActionStatus": "error",
                "ProviderActionErrorCode": "private-token", "ProviderFailureType": "private-key",
                "ProviderFailureStage": "private-command", "ProviderFailureExitCode": 1,
                "ProviderFailureCategory": "private-diagnostic",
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
        self.assertFalse(result["available"])
        self.assertNotIn("private-token", output.getvalue())
        self.assertNotIn("private-key", output.getvalue())


if __name__ == "__main__":
    unittest.main()
