# SPDX-License-Identifier: MPL-2.0
import contextlib
import hashlib
import io
import json
import os
import stat
import subprocess
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "harness" / "tests"))
from support import FakeHost, Result, scratch_dir  # noqa: E402

from harness import cli, components  # noqa: E402
from scenarios import capabilities, framework, registry, runner_vm, seed_deploy  # noqa: E402
from scenarios.framework import Blocked, Scenario, Step, StepFailed  # noqa: E402

CommandResult = SimpleNamespace


def ok(_state):
    return {"value": 1}


class FrameworkTests(unittest.TestCase):
    def setUp(self):
        self._tmp = scratch_dir()
        self.addCleanup(self._tmp.cleanup)
        self.evidence = os.path.join(self._tmp.name, "evidence.json")
        self.messages = []

    def run_steps(self, steps, **kwargs):
        return framework.run_scenario(Scenario("t", steps), None, log=self.messages.append,
                                      evidence_path=self.evidence, **kwargs)

    def test_block_propagates_issue_and_independent_steps_continue(self):
        def blocked(_):
            raise Blocked(["#368", "#367"], "routing")

        def failed(_):
            raise StepFailed("boom")

        result = self.run_steps([Step("a", ok), Step("b", blocked, ("a",)), Step("c", ok, ("b",)),
                                 Step("d", failed), Step("e", ok, ("d",)), Step("f", ok)])
        status = {r.name: r.status for r in result.records}
        self.assertEqual(status, {"a": "passed", "b": "blocked", "c": "blocked", "d": "failed",
                                  "e": "skipped", "f": "passed"})
        self.assertEqual(result.records[1].detail, "blocked: depends on #367, #368 (routing)")
        self.assertIn("blocked: depends on #367, #368 (via b)", result.records[2].detail)
        self.assertEqual(result.first_blocker.name, "b")
        self.assertEqual(result.status, framework.FAILED)

    def test_only_blocked_means_blocked_and_until_means_partial(self):
        def blocked(_):
            raise Blocked(["#369"])

        self.assertEqual(self.run_steps([Step("a", ok), Step("b", blocked)]).status, framework.BLOCKED)
        partial = self.run_steps([Step("a", ok), Step("b", blocked)], until="a")
        self.assertEqual([r.status for r in partial.records], ["passed", "not-run"])
        self.assertEqual(partial.status, "partial")

    def test_evidence_is_private_and_redacted(self):
        def leaky(_):
            raise StepFailed("Authorization: Bearer abc123 token=hunter2")

        self.run_steps([Step("a", lambda _: {"password": "s3cret", "object": object()}), Step("b", leaky)])
        self.assertEqual(stat.S_IMODE(os.stat(self.evidence).st_mode), 0o600)
        text = Path(self.evidence).read_text()
        for secret in ("abc123", "hunter2", "s3cret"):
            self.assertNotIn(secret, text)
        data = json.loads(text)
        self.assertEqual([s["status"] for s in data["steps"]], ["passed", "failed"])
        self.assertIn("seconds", data["steps"][0])

    def test_closers_run_in_reverse_survive_errors_and_keep_guest_state(self):
        order = []
        closers = framework.Closers()
        closers.add("one", lambda: order.append(1))
        closers.add("two", lambda: (_ for _ in ()).throw(RuntimeError("x")))
        closers.add("guest", lambda: order.append("guest"), guest=True)
        closers.add("three", lambda: order.append(3))
        self.assertEqual(len(closers.close_all(self.messages.append, keep=True)), 1)
        self.assertEqual(order, [3, 1])

    def test_requirements_must_precede(self):
        with self.assertRaises(ValueError):
            Scenario("t", [Step("a", ok, ("b",)), Step("b", ok)])


class FakeRunner:
    """Records runner scripts; `responses` maps a substring to a result (first match wins)."""

    def __init__(self, responses=None):
        self.scripts, self.uploads, self.root_calls = [], {}, []
        self.responses = responses or {}
        self.instance, self.ipv4 = "r", "192.168.170.3"

    def sh(self, script, timeout=300, input_bytes=None):
        self.scripts.append(script)
        for needle, response in self.responses.items():
            if needle in script:
                return response.pop(0) if isinstance(response, list) else response
        return CommandResult(returncode=0, output="")

    def check(self, script, timeout=300, what=""):
        result = self.sh(script)
        if result.returncode:
            raise StepFailed(what)
        return result.output

    def upload(self, data, remote, mode="0600", timeout=600):
        self.uploads[remote] = data
        return hashlib.sha256(data).hexdigest()

    def root(self, command, input_bytes=None, timeout=180, allowed=(0,)):
        self.root_calls.append((command, input_bytes))
        return b""


def make_state(root, **kwargs):
    context = components.RunContext(run_id="abcdef", checkout=root, run_dir=root, lima_home=root + "/a", network="n",
                                    env=kwargs.pop("env", {"PATH": "/usr/bin"}), python=kwargs.pop("python", None),
                                    log=lambda *_a, **_k: None, record=mock.Mock())
    kwargs.setdefault("sleep", lambda _s: None)
    return seed_deploy.SeedDeployState(host=kwargs.pop("host", FakeHost()), context=context, source_root=root, **kwargs)


def journal(phase, **extra):
    value = {"id": "c" * 32, "phase": phase, "serverCreateStarted": True,
             "server": {"id": "7", "region": "fsn1", "size": "cax11", "address": "192.168.170.9"}}
    value.update(extra)
    return CommandResult(returncode=0, output=json.dumps(value, indent=2) + "\nLocal journal only.")


class SeedDeployTests(unittest.TestCase):
    def setUp(self):
        self._tmp = scratch_dir()
        self.addCleanup(self._tmp.cleanup)
        self.root = os.path.realpath(self._tmp.name)

    def seeded_state(self, runner):
        state = make_state(self.root, caps=mock.Mock())
        state.runner, state.remote_port, state.operation_id = runner, 40123, "c" * 32
        state.test_hetzner_api = "http://192.168.170.3:41000/v1/"
        state.dns = mock.Mock(directory_url="https://acme.vps-sim.example.com:14000/dir")
        state.facts.update(source_revision="a" * 40, approval="d" * 64)
        return state

    def write_bundle(self, directory, **manifest):
        os.makedirs(directory)
        Path(directory, "b.tar.gz").write_bytes(b"bundle")
        Path(directory, "checksums.txt").write_text("x\n")
        values = {"sourceRevision": "a" * 40, "sourceDirty": False, "imagePlatform": "linux/arm64",
                  "bundle": "b.tar.gz", "version": "0.0.0-local"}
        values.update(manifest)
        Path(directory, "release-manifest.json").write_text(json.dumps(values))

    def test_dirty_source_and_non_arm_cli_fail(self):
        host = FakeHost({("git", "-C", self.root, "rev-parse"): Result(0, "a" * 40 + "\n"),
                         ("git", "-C", self.root, "status"): Result(0, " M file\n")})
        with self.assertRaisesRegex(StepFailed, "uncommitted"):
            seed_deploy.step_source(make_state(self.root, host=host))
        cli_path = os.path.join(self.root, "municode")
        header = bytearray(64)
        header[:7] = b"\x7fELF\x02\x01\x01"
        header[16:18] = (2).to_bytes(2, "little")
        header[18:20] = (0x3E).to_bytes(2, "little")  # x86-64
        Path(cli_path).write_bytes(bytes(header))
        state = make_state(self.root, runner_cli=cli_path)
        state.facts["source_revision"] = "a" * 40
        with self.assertRaisesRegex(StepFailed, "aarch64"):
            seed_deploy.step_build_cli(state)
        header[18:20] = (0xB7).to_bytes(2, "little")
        Path(cli_path).write_bytes(bytes(header))
        self.assertEqual(seed_deploy.step_build_cli(state)["elf"], "aarch64")
        self.assertEqual(state.cli_path, cli_path)

    def test_linux_seed_uses_native_bundle_cli_and_size(self):
        bundle = os.path.join(self.root, "linux")
        self.write_bundle(bundle, imagePlatform="linux/amd64")
        cli_path = Path(self.root, "municode")
        header = bytearray(64)
        header[:7] = b"\x7fELF\x02\x01\x01"
        header[16:20] = b"\x02\x00\x3e\x00"
        cli_path.write_bytes(header)
        state = make_state(self.root, host=FakeHost(system="Linux", machine="x86_64"), caps=mock.Mock(),
                           env={seed_deploy.BUNDLE_ENV: bundle}, runner_cli=str(cli_path))
        state.facts["source_revision"] = "a" * 40
        self.assertEqual("linux/amd64", seed_deploy.step_build_bundle(state)["image_platform"])
        self.assertEqual("x86_64", seed_deploy.step_build_cli(state)["elf"])
        Path(self.root, "dir-ca.pem").write_bytes(b"CA")
        state.dns = SimpleNamespace(directory_ca={"path": os.path.join(self.root, "dir-ca.pem")},
                                    directory_url="https://acme.example.test/dir")
        state.test_hetzner_api = "http://192.168.167.4:22555/v1/"
        state.runner = FakeRunner({"seed plan": CommandResult(
            returncode=0, output=("Seed operation: {}\nApproval digest: {}\n"
                                  "VPS SIMULATOR (local e2e only, not provider qualification): synthetic\n")
            .format("c" * 32, "e" * 64))})
        self.assertEqual("cx23", seed_deploy.step_seed_plan(state)["seed_size"])
        self.assertIn("--size cx23", state.runner.scripts[-1])

    def test_prebuilt_bundle_must_match_clean_revision_and_arm64(self):
        good = os.path.join(self.root, "good")
        self.write_bundle(good)
        state = make_state(self.root, env={seed_deploy.BUNDLE_ENV: good})
        state.facts["source_revision"] = "a" * 40
        evidence = seed_deploy.step_build_bundle(state)
        self.assertEqual((evidence["built"], evidence["bundle_sha256"]), (False, hashlib.sha256(b"bundle").hexdigest()))
        for name, manifest, message in (("dirty", {"sourceDirty": True}, "clean build"),
                                        ("other", {"sourceRevision": "b" * 40}, "clean build"),
                                        ("amd64", {"imagePlatform": "linux/amd64"}, "linux/arm64")):
            directory = os.path.join(self.root, name)
            self.write_bundle(directory, **manifest)
            with self.assertRaisesRegex(StepFailed, message):
                seed_deploy.verify_bundle(directory, "a" * 40)

    def test_build_bundle_moves_release_output_into_the_run(self):
        built = os.path.join(self.root, "src", ".local", "artifacts", "release", "local-aaaa-bbbb")
        self.write_bundle(built)
        host = FakeHost({("/py",): Result(0, "building\n" + built + "\n")})
        state = make_state(self.root, host=host, python="/py")
        state.facts["source_revision"] = "a" * 40
        evidence = seed_deploy.step_build_bundle(state)
        self.assertTrue(evidence["built"])
        self.assertFalse(os.path.exists(built))
        self.assertEqual(state.bundle_dir, os.path.join(self.root, "bundle", "local-aaaa-bbbb"))

    def test_missing_dns_seam_is_blocked(self):
        comp = mock.Mock(start_dns_acme=mock.Mock(side_effect=components.ComponentUnavailable("test DNS/ACME", ["#359"])))
        state = make_state(self.root, comp=comp)
        with self.assertRaises(Blocked) as caught:
            seed_deploy.step_dns_acme(state)
        self.assertEqual(caught.exception.issues, ("#359",))

    def test_seed_plan_binds_simulator_flags_and_records_approval(self):
        Path(self.root, "dir-ca.pem").write_bytes(b"CA")
        output = ("Seed operation: {}\nVPS SIMULATOR (local e2e only, not provider qualification): Hetzner emulator x\n"
                  "Approval digest: {}\n").format("c" * 32, "e" * 64)
        runner = FakeRunner({"seed plan": CommandResult(returncode=0, output=output)})
        state = self.seeded_state(runner)
        state.operation_id = None
        state.dns.directory_ca = {"path": os.path.join(self.root, "dir-ca.pem")}
        evidence = seed_deploy.step_seed_plan(state)
        self.assertEqual((state.operation_id, state.facts["approval"]), ("c" * 32, "e" * 64))
        self.assertEqual(evidence["simulator"], "Hetzner emulator x")
        script = next(s for s in runner.scripts if "seed plan" in s)
        for part in ("MUNICODE_VPS_SIM_HETZNER_API=http://127.0.0.1:40123/v1/", "--trust local-build",
                     "--test-hetzner-api http://192.168.170.3:41000/v1/", "--size cax11",
                     "--test-acme-directory https://acme.vps-sim.example.com:14000/dir",
                     "--test-acme-directory-ca " + seed_deploy.WORKDIR + "/seed/acme-directory-ca.pem"):
            self.assertIn(part, script)
        self.assertEqual(runner.uploads[seed_deploy.CREDENTIAL], b"vps-sim-test-only")
        runner.responses["seed plan"] = CommandResult(returncode=2, output="Invalid domain")
        with self.assertRaisesRegex(StepFailed, "Invalid domain"):
            seed_deploy.step_seed_plan(state)

    def test_seed_create_accepts_dns_pause_and_awaits_running_server(self):
        runner = FakeRunner({"seed apply": CommandResult(returncode=2, output="DNS is not ready"),
                             "seed status": journal("awaiting_dns")})
        state = self.seeded_state(runner)
        booting = {"id": 7, "status": "initializing", "public_net": {"ipv4": {"ip": "192.168.170.9"}}}
        running = dict(booting, status="running")
        with mock.patch.object(seed_deploy, "_emulator_servers", side_effect=[[booting], [running]]):
            evidence = seed_deploy.step_seed_create(state)
        self.assertEqual(state.target, {"serverId": "7", "ipv4": "192.168.170.9"})
        self.assertEqual(evidence["journal"]["phase"], "awaiting_dns")
        self.assertIn("--approve " + "d" * 64, next(s for s in runner.scripts if "seed apply" in s))
        runner.responses["seed apply"] = CommandResult(returncode=1, output="boom")
        with self.assertRaisesRegex(StepFailed, "did not create"):
            seed_deploy.step_seed_create(state)

    def test_host_key_pin_resumes_and_requires_the_driver_pin(self):
        key = "ssh-ed25519 " + __import__("base64").b64encode(b"\0\0\0\x0bssh-ed25519\0\0\0 " + b"k" * 32).decode()
        fingerprint = runner_vm.host_key_fingerprint(key)
        runner = FakeRunner({"seed resume": CommandResult(returncode=2, output="DNS is not ready"),
                             "seed status": [journal("pinning_ssh"), journal("awaiting_dns", hostFingerprint=fingerprint)]})
        state = self.seeded_state(runner)
        state.target = {"serverId": "7", "ipv4": "192.168.170.9"}
        state.driver = mock.Mock()
        state.driver.inspect.return_value = SimpleNamespace(status="running", ipv4="192.168.170.9")
        with mock.patch.object(seed_deploy, "_pinned_key", return_value=key):
            evidence = seed_deploy.step_host_key_pin(state)
        self.assertEqual((evidence["host_fingerprint"], evidence["resume_exits"]), (fingerprint, [2]))
        runner.responses["seed status"] = journal("awaiting_dns", hostFingerprint="SHA256:other")
        with mock.patch.object(seed_deploy, "_pinned_key", return_value=key):
            with self.assertRaisesRegex(StepFailed, "other than the driver"):
                seed_deploy.step_host_key_pin(state)

    def test_dns_records_include_gateway_probe_and_check_resolution(self):
        state = make_state(self.root)
        state.dns = mock.Mock()
        state.target = {"ipv4": "192.168.170.9"}
        state.runner = FakeRunner({"getent": CommandResult(returncode=0, output="192.168.170.9")})
        seed_deploy.step_dns_records(state)
        state.dns.set_records.assert_called_once_with({name: "192.168.170.9" for name in (
            "cloud.vps-sim.example.com", "api.cloud.vps-sim.example.com",
            "*.apps.vps-sim.example.com")})
        state.runner.responses["getent"] = CommandResult(returncode=0, output="10.0.0.1")
        with self.assertRaisesRegex(StepFailed, "does not resolve"):
            seed_deploy.step_dns_records(state)

    def test_seed_resume_requires_complete_registered_exact_revision(self):
        version = {"tag": "municode-v0.0.0-local", "sourceRevision": "a" * 40, "trust": "local-build"}
        runner = FakeRunner({"seed resume": CommandResult(returncode=0, output="Registered instance 'x'."),
                             "seed status": journal("complete", healthVerified=True),
                             "health/version": CommandResult(returncode=0, output=json.dumps(version)),
                             "http_code": CommandResult(returncode=0, output="200")})
        state = self.seeded_state(runner)
        self.assertEqual(seed_deploy.step_seed_resume(state)["health_version"], version)
        runner.responses["health/version"] = CommandResult(returncode=0, output=json.dumps(dict(version, trust="release")))
        with self.assertRaisesRegex(StepFailed, "local-build"):
            seed_deploy.step_seed_resume(state)

    def test_owner_bootstrap_approves_real_cli_login(self):
        summary = {"organizationId": "org_1", "setupBefore": "required", "setupAfter": "completed",
                   "approval": "approved", "scopes": ["workspaces:read"]}
        login = CommandResult(returncode=0, output="Open this URL:\nhttps://cloud/cli/login?session=s_1\n"
                                                   "Logged in as owner@vps-sim.example.com\nToken: mncd_live_12...")
        runner = FakeRunner({"owner.py bootstrap": CommandResult(returncode=0, output="noise\n" + json.dumps(summary)),
                             "login.exit": CommandResult(returncode=0, output="0"),
                             "login.out": login})
        state = self.seeded_state(runner)
        evidence = seed_deploy.step_owner_bootstrap(state)
        self.assertEqual((evidence["organization_id"], evidence["workspaces_list_exit"]), ("org_1", 0))
        bootstrap = next(s for s in runner.scripts if "owner.py bootstrap" in s)
        self.assertIn("--cli-session s_1", bootstrap)
        self.assertIn("/municode/seed/{}/setup-token |".format("c" * 32), bootstrap)
        self.assertNotIn("mncd_live", json.dumps(evidence))
        runner.responses["owner.py bootstrap"] = CommandResult(returncode=1, output="HTTP 403 csrf_invalid")
        with self.assertRaisesRegex(StepFailed, "csrf_invalid"):
            seed_deploy.step_owner_bootstrap(state)

    def test_owner_client_sets_up_signs_in_approves_and_keeps_secrets_private(self):
        from scenarios.guest import owner
        calls = []
        replies = {
            ("GET", "/api/account/capabilities"): {"password": True, "passkey": True},
            ("GET", "/api/account/setup"): {"state": "required"},
            ("POST", "/api/account/setup"): {},
            ("GET", "/api/account/flows/login/browser"): {"flow": {"id": "f1", "ui": {"nodes": [
                {"name": "csrf_token", "value": "c1"}]}}},
            ("POST", "/api/account/flows/login"): {"session": {"csrfToken": "x1"}},
            ("GET", "/api/me"): {"organizations": [{"id": "org_9", "role": "owner"}]},
            ("POST", "/api/cli-login-sessions/s1/approve"): {"status": "approved", "scopes": ["a"]},
            ("POST", "/api/api-keys"): {"token": "mncd_test_scoped"},
        }

        def call(client, method, path, body=None, **kwargs):
            calls.append((method, path, body, kwargs, client.csrf))
            return replies[(method, path.split("?")[0])]

        secret_dir = Path(self.root, "owner")
        out = io.StringIO()
        with mock.patch.object(owner.Client, "call", call), mock.patch("sys.stdin", io.StringIO("setup-secret\n")), \
                mock.patch("sys.stdout", out):
            owner.main(["bootstrap", "--api", "https://api.x", "--console", "https://x", "--email", "o@x",
                        "--secret-dir", str(secret_dir), "--cli-session", "s1"])
        setup = next(c for c in calls if c[:2] == ("POST", "/api/account/setup"))
        self.assertEqual(setup[2]["setupToken"], "setup-secret")
        self.assertIsNone(setup[4])
        approve = next(c for c in calls if c[1].endswith("/approve"))
        self.assertEqual((approve[2], approve[4]), ({"organizationId": "org_9"}, "x1"))
        key_call = next(c for c in calls if c[1] == "/api/api-keys")
        self.assertEqual(key_call[3]["expect"], (201,))
        self.assertEqual(set(key_call[2]["scopes"]), set(owner.WORKSPACE_LIFECYCLE_SCOPES))
        token_path = secret_dir / "workspace-lifecycle.token"
        self.assertEqual(token_path.read_text(), "mncd_test_scoped\n")
        self.assertEqual(stat.S_IMODE(token_path.stat().st_mode), 0o600)
        self.assertEqual(stat.S_IMODE((secret_dir / "owner-password").stat().st_mode), 0o600)
        self.assertNotIn("secret", out.getvalue())
        self.assertNotIn(setup[2]["password"], out.getvalue())
        self.assertEqual(json.loads(out.getvalue())["signInMethods"], ["passkey", "password"])
        self.assertEqual(json.loads(out.getvalue())["organizationId"], "org_9")
        self.assertNotIn("mncd_test_scoped", out.getvalue())
        with self.assertRaises(SystemExit):
            owner.main(["bootstrap", "--api", "a", "--console", "c", "--email", "e", "--secret-dir", str(secret_dir),
                        "--cli-session", "../x"])

    def test_emulator_private_relay_is_recorded(self):
        runner = FakeRunner({"curl": CommandResult(returncode=0, output="200")})
        state = make_state(self.root, port_picker=lambda: 41000)
        state.runner, state.remote_port = runner, 40123
        evidence = seed_deploy.step_emulator_private(state)
        self.assertEqual(evidence["test_hetzner_api"], "http://192.168.170.3:41000/v1/")
        state.context.record.assert_called_once_with({"kind": "guest-endpoint", "role": "emulator-relay",
                                                     "instance": "r", "url": evidence["test_hetzner_api"]})
        self.assertIn("relay.py 192.168.170.3 41000 40123", "\n".join(runner.scripts))
        self.assertEqual([c.key for c in capabilities.missing(self.root, ["seed-test-hetzner"])],
                         ["seed-test-hetzner"])

    def test_registry_lists_seed_deploy(self):
        self.assertIs(registry()["seed-deploy"], seed_deploy)


class UploadFileTests(unittest.TestCase):
    def test_streams_file_and_verifies_guest_hash(self):
        with scratch_dir() as tmp:
            path = os.path.join(tmp, "bundle.tar.gz")
            Path(path).write_bytes(b"payload")
            digest = hashlib.sha256(b"payload").hexdigest()
            run = mock.Mock(home=Path(tmp))
            run.ssh_argv.return_value = ["ssh", "r"]
            runner = SimpleNamespace(run=run, instance="r")
            seen = {}

            def file_run(argv, stdin, **_kwargs):
                seen["argv"], seen["data"] = argv, stdin.read()
                return subprocess.CompletedProcess(argv, 0, (digest + "  /x\n").encode(), b"")

            remote = runner_vm.WORKDIR + "/bundle/bundle.tar.gz"
            self.assertEqual(runner_vm.upload_file(runner, path, remote, file_run=file_run), digest)
            self.assertEqual(seen["data"], b"payload")
            self.assertIn("sha256sum -c", seen["argv"][-1])
            with self.assertRaisesRegex(StepFailed, "SHA256"):
                runner_vm.upload_file(runner, path, remote, file_run=lambda argv, **_k: subprocess.CompletedProcess(
                    argv, 0, b"0000 /x\n", b""))
            with self.assertRaisesRegex(StepFailed, "unsafe"):
                runner_vm.upload_file(runner, path, runner_vm.WORKDIR + "/../etc/x", file_run=file_run)


class FakeModule:
    """A scenario module whose single step is blocked."""

    @staticmethod
    def build():
        return Scenario("fake", [Step("needs-dns", lambda _: (_ for _ in ()).throw(Blocked(["#359"])))])

    class State:
        def __init__(self, **_kwargs):
            self.closers = framework.Closers()


class CliScenarioTests(unittest.TestCase):
    def test_run_creates_run_tears_down_and_exits_blocked(self):
        with scratch_dir() as tmp:
            run_dir = os.path.join(tmp, "run")
            os.mkdir(run_dir)
            manifest = {"run_id": "abcdef", "checkout": tmp, "run_dir": {"path": run_dir},
                        "lima_home": {"path": tmp + "/a"}, "network": "n"}
            store = mock.Mock(host=FakeHost())
            store.cleanup_guard.return_value = contextlib.nullcontext()
            store.create.return_value = manifest
            store.teardown.return_value = mock.Mock(ok=True, removed=["directory lima-home"], failures=[])
            passed = mock.Mock(failed=False, facts={})
            host = FakeHost({("git", "-C"): Result(0, tmp + "\n")})
            out = io.StringIO()
            with mock.patch.object(cli, "_scenarios", return_value={"fake": FakeModule}), \
                    mock.patch.object(cli.doctor, "run_doctor", return_value=passed), \
                    mock.patch.object(cli, "_store", return_value=store), \
                    contextlib.redirect_stdout(out), contextlib.redirect_stderr(io.StringIO()):
                code = cli.main(["--checkout", tmp, "run", "fake"], host=host)
            self.assertEqual(code, cli.EXIT_NOT_IMPLEMENTED)
            store.teardown.assert_called_once_with("abcdef")
            evidence = json.loads(Path(run_dir, "scenario-fake.json").read_text())
            self.assertEqual(evidence["status"], "blocked")
            self.assertEqual(evidence["blocked_on"], ["#359"])
            self.assertTrue(evidence["teardown"]["ok"])
            self.assertIn("first blocker: needs-dns", out.getvalue())


if __name__ == "__main__":
    unittest.main()
