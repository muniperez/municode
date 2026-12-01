# SPDX-License-Identifier: MPL-2.0
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import unittest


ROOT = Path(__file__).resolve().parents[2]
FIXTURES = ROOT / ".local" / "artifacts" / "test-postgres-gate"

FAKE_COMMAND = r"""
import json
import os
from pathlib import Path
import sys

command, *args = sys.argv[1:]
state_file = Path(os.environ["FAKE_STATE"])
state = json.loads(state_file.read_text())
state["calls"].append([command, *args])
scenario = os.environ["FAKE_SCENARIO"]

def finish(code=0):
    state_file.write_text(json.dumps(state))
    raise SystemExit(code)

if command == "git":
    if args[:2] == ["rev-parse", "HEAD"]:
        print("fixture-sha")
    elif args[:2] == ["status", "--porcelain"]:
        if scenario == "dirty":
            print(" M modified")
    elif args[:1] != ["check-ignore"]:
        finish(90)
    finish()

if command == "docker":
    if args[0] == "run":
        # A bind mount represents the macOS host directory that PostgreSQL
        # cannot safely own. Docker-managed storage remains usable.
        for index, arg in enumerate(args):
            if arg in ("--volume", "-v"):
                source = args[index + 1].split(":", 1)[0]
                if source.startswith(("/", ".")):
                    print("host bind mount unavailable", file=sys.stderr)
                    finish(23)
            if arg == "--mount" and "type=bind" in args[index + 1]:
                print("host bind mount unavailable", file=sys.stderr)
                finish(23)
        cidfile = Path(args[args.index("--cidfile") + 1])
        if scenario == "start-absent":
            finish(21)
        if scenario == "start-empty":
            cidfile.touch()
            finish(22)
        state["containers"]["owned"] = {"volume": "owned-volume", "healthy": False}
        state["volumes"].append("owned-volume")
        cidfile.write_text("owned\n")
        if scenario == "start-created":
            finish(24)
        print("owned")
        finish()
    if args[0] == "inspect":
        if args[-1] != "owned" or "owned" not in state["containers"]:
            finish(25)
        if scenario == "unhealthy":
            print("unhealthy")
        else:
            state["containers"]["owned"]["healthy"] = True
            print("healthy")
        finish()
    if args[0] == "logs" and args[-1] == "owned":
        print("synthetic startup failure")
        finish()
    if args[0] == "port" and args[1] == "owned":
        print("127.0.0.1:15432")
        finish()
    if args[0] == "rm":
        if args[-1] != "owned" or "owned" not in state["containers"]:
            finish(26)
        if scenario == "cleanup-fails":
            finish(27)
        container = state["containers"].pop("owned")
        if any(arg.startswith("-") and "v" in arg for arg in args[1:-1]):
            state["volumes"].remove(container["volume"])
        finish()
    finish(28)

if command == "dotnet":
    if not state["containers"].get("owned", {}).get("healthy"):
        finish(29)
    if os.environ.get("MUNICODE_TEST_POSTGRES_PORT") != "15432":
        finish(30)
    project = "worker" if "Worker.Tests" in args[1] else "api"
    if scenario == "test-" + project:
        finish(31)
    results = Path(args[args.index("--results-directory") + 1])
    results.mkdir(parents=True, exist_ok=True)
    skipped = scenario == "skipped" and project == "worker"
    (results / (project + "-postgres.trx")).write_text(
        '<TestRun><Counters total="1" passed="{}" notExecuted="{}"/></TestRun>'.format(
            0 if skipped else 1, 1 if skipped else 0
        ))
    finish()

finish(32)
"""


class PostgresGateTests(unittest.TestCase):
    def setUp(self):
        self.fixture = FIXTURES / self._testMethodName
        shutil.rmtree(self.fixture, ignore_errors=True)
        self.repo = self.fixture / "repo"
        delivery = self.repo / "scripts" / "delivery"
        delivery.mkdir(parents=True)
        for name in ("run-postgres-tests.sh", "verify-postgres-test-results.py"):
            shutil.copy2(ROOT / "scripts" / "delivery" / name, delivery / name)
        fake_bin = self.fixture / "bin"
        fake_bin.mkdir()
        driver = self.fixture / "fake_command.py"
        driver.write_text(FAKE_COMMAND)
        for name in ("git", "docker", "dotnet"):
            wrapper = fake_bin / name
            wrapper.write_text(
                '#!/bin/sh\nexec "$FAKE_PYTHON" "$FAKE_DRIVER" '
                + name
                + ' "$@"\n'
            )
            wrapper.chmod(0o755)
        self.state_file = self.fixture / "state.json"
        self.state_file.write_text(json.dumps({
            "calls": [],
            "containers": {"foreign": {"volume": "foreign-volume"}},
            "volumes": ["foreign-volume"],
        }))
        self.env = os.environ.copy()
        self.env.pop("GITHUB_STEP_SUMMARY", None)
        self.env.update({
            "PATH": str(fake_bin) + os.pathsep + os.environ["PATH"],
            "FAKE_PYTHON": sys.executable,
            "FAKE_DRIVER": str(driver),
            "FAKE_STATE": str(self.state_file),
        })

    def tearDown(self):
        shutil.rmtree(self.fixture)

    def run_gate(self, scenario, sha="fixture-sha"):
        self.env["FAKE_SCENARIO"] = scenario
        self.state_file.write_text(json.dumps({
            "calls": [],
            "containers": {"foreign": {"volume": "foreign-volume"}},
            "volumes": ["foreign-volume"],
        }))
        result = subprocess.run(
            [str(self.repo / "scripts" / "delivery" / "run-postgres-tests.sh"), sha],
            env=self.env, capture_output=True, text=True, timeout=30,
        )
        return result, json.loads(self.state_file.read_text())

    def assert_cleaned(self, state):
        self.assertEqual(state["containers"], {"foreign": {"volume": "foreign-volume"}})
        self.assertEqual(state["volumes"], ["foreign-volume"])
        self.assertEqual(list((self.repo / ".local" / "artifacts").glob("*.cid")), [])

    def test_succeeds_without_usable_host_bind_mount(self):
        result, state = self.run_gate("success")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_cleaned(state)
        calls = state["calls"]
        self.assertEqual(sum(call[:2] == ["docker", "inspect"] for call in calls), 1)
        self.assertEqual(sum(call[0] == "dotnet" for call in calls), 2)
        summary = (self.repo / ".local/artifacts/postgres-tests/summary.md").read_text()
        self.assertIn("| API | 1 | 1 | 0 |", summary)
        self.assertIn("| worker | 1 | 1 | 0 |", summary)

    def test_startup_failures_cleanup_only_created_resources(self):
        for scenario, code in (("start-absent", 21), ("start-empty", 22),
                               ("start-created", 24), ("unhealthy", 1)):
            with self.subTest(scenario=scenario):
                result, state = self.run_gate(scenario)
                self.assertEqual(result.returncode, code, result.stderr)
                self.assert_cleaned(state)
                removes = [call for call in state["calls"] if call[:2] == ["docker", "rm"]]
                self.assertEqual(len(removes), 0 if scenario in ("start-absent", "start-empty") else 1)
                self.assertFalse(any(call[0] == "dotnet" for call in state["calls"]))

    def test_test_failure_removes_container_and_volume(self):
        for scenario in ("test-api", "test-worker"):
            with self.subTest(scenario=scenario):
                result, state = self.run_gate(scenario)
                self.assertEqual(result.returncode, 31, result.stderr)
                self.assert_cleaned(state)
                self.assertEqual(sum(call[0] == "dotnet" for call in state["calls"]),
                                 1 if scenario == "test-api" else 2)

    def test_skipped_test_fails_verification_and_cleans_up(self):
        result, state = self.run_gate("skipped")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("skipped", result.stderr)
        self.assert_cleaned(state)

    def test_cleanup_failure_retains_owned_id_and_fails_gate(self):
        result, state = self.run_gate("cleanup-fails")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("ID retained", result.stderr)
        cidfiles = list((self.repo / ".local" / "artifacts").glob("*.cid"))
        self.assertEqual(len(cidfiles), 1)
        self.assertEqual(cidfiles[0].read_text().strip(), "owned")
        self.assertIn("owned", state["containers"])
        self.assertIn("owned-volume", state["volumes"])
        self.assertIn("foreign", state["containers"])
        self.assertIn("foreign-volume", state["volumes"])

    def test_revision_and_clean_checkout_guards_run_before_docker(self):
        for scenario, sha in (("success", "wrong-sha"), ("dirty", "fixture-sha")):
            with self.subTest(scenario=scenario, sha=sha):
                result, state = self.run_gate(scenario, sha)
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(any(call[0] == "docker" for call in state["calls"]))


if __name__ == "__main__":
    unittest.main()
