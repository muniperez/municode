# SPDX-License-Identifier: MPL-2.0
"""Local VPS simulator settings in the host installer and deploy agent (docs/specs/local-vps-simulator.md)."""

import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

import test_package
from test_package import ROOT, FakeDeployDocker, deploy_command, deploy_host

sys.path.insert(0, str(ROOT / "packaging" / "bundle"))
import install_host
sys.path.pop(0)


HETZNER = "http://10.20.0.2:8080/v1/"
ACME = "https://acme.vps-sim.test:14000/dir"
CA_CONFIG = """[req]
distinguished_name = dn
x509_extensions = ext
prompt = no
[dn]
CN = {name}
[ext]
basicConstraints = critical,CA:{ca}
"""


class SimulatorInstallTests(unittest.TestCase):
    setUp = test_package.PackageTests.setUp
    tearDown = test_package.PackageTests.tearDown
    command = test_package.PackageTests.command
    package = test_package.PackageTests.package
    preflight_command = test_package.PackageTests.preflight_command

    def certificate(self, name, *, ca=True):
        config = self.root / f"{name}.cnf"
        config.write_text(CA_CONFIG.format(name=name, ca="TRUE" if ca else "FALSE"))
        path = self.root / f"{name}.pem"
        subprocess.run(["openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256",
                        "-nodes", "-days", "1", "-config", config, "-keyout", self.root / f"{name}.key",
                        "-out", path], check=True, capture_output=True)
        path.chmod(0o644)
        return path

    def simulator_args(self, ca=None, hetzner=HETZNER):
        ca = ca or self.root / "test-acme-ca.pem"
        if not ca.exists():
            ca = self.certificate("test-acme-ca")
        return ["--test-hetzner-api", hetzner, "--test-acme-directory", ACME,
                "--test-acme-directory-ca", str(ca),
                "--test-acme-directory-ca-sha256", hashlib.sha256(ca.read_bytes()).hexdigest()]

    def local_bundle(self, version):
        import package

        images = self.root / f"images-{version}"
        images.mkdir()
        ids = {}
        for name in ("api", "worker", "gateway"):
            config = json.dumps({"architecture": "amd64", "config": {"Labels": {"component": name}},
                                 "rootfs": {"type": "layers", "diff_ids": []}}).encode()
            ids[name] = "sha256:" + hashlib.sha256(config).hexdigest()
            with tarfile.open(images / f"{name}.tar", "w") as archive:
                for path, data in (("manifest.json", json.dumps([{"Config": "config.json",
                                                                 "Layers": [], "RepoTags": None}]).encode()),
                                   ("config.json", config)):
                    member = tarfile.TarInfo(path)
                    member.size = len(data)
                    archive.addfile(member, io.BytesIO(data))
        args = package.parser().parse_args(self.command()[3:])
        args.version, args.output = version, self.root / f"local-{version}"
        with patch.dict(os.environ, PATH=str(self.root) + os.pathsep + os.environ["PATH"]):
            return package.package(args, local=package.LocalBuild(False, "linux/amd64", images, ids))

    def unpack(self, archive, name="unpacked"):
        with tarfile.open(archive) as bundle:
            bundle.extractall(self.root / name, filter="data")
        root, = (self.root / name).iterdir()
        return root, hashlib.sha256(archive.read_bytes()).hexdigest()

    def install(self, source, sha, *args, host=None):
        return subprocess.run([source / "install.sh", "--host-root", host or self.root / "host",
                               "--bundle-sha256", sha, *args], capture_output=True, text=True)

    def local_install(self, *args):
        source, sha = self.unpack(self.local_bundle("0.0.0-test"))
        result = self.install(source, sha, "--local-build", *args)
        self.assertEqual(result.returncode, 0, result.stderr)
        host = self.root / "host"
        return host, source, sha, host / "opt/municode/releases" / f"local-{'a' * 12}-{sha[:12]}"

    def test_signed_trust_refuses_every_simulator_setting(self):
        self.package()
        signed, sha = self.unpack(next(self.output.glob("*.tar.gz")))
        ca = self.certificate("test-acme-ca")
        options = self.simulator_args(ca)
        for index in range(0, len(options), 2):
            with self.subTest(option=options[index]):
                host = self.root / f"signed-{index}"
                result = self.install(signed, sha, "--verified-release-tag", "municode-v0.0.0-test",
                                      *options[index:index + 2], host=host)
                self.assertEqual(result.returncode, 2, result.stderr)
                self.assertIn("require --local-build trust", result.stderr)
                self.assertFalse(host.exists())
        # No tag but no explicit --local-build is not local-build trust for simulator settings either.
        local, local_sha = self.unpack(self.local_bundle("0.0.0-test"), "local")
        result = self.install(local, local_sha, *options, host=self.root / "implicit")
        self.assertEqual(result.returncode, 2, result.stderr)
        self.assertFalse((self.root / "implicit").exists())

    def test_unset_settings_leave_release_configuration_byte_identical(self):
        host, source, _, release = self.local_install()
        for name in ("Caddyfile", "compose.yml"):
            self.assertEqual((release / name).read_bytes(), (ROOT / "packaging/bundle" / name).read_bytes())
        env = deploy_host.assignments(release / ".env")
        self.assertEqual(env.keys(), deploy_host.assignments(source / ".env.example").keys())
        self.assertFalse(any("Providers" in value or "acme" in value.lower() for value in env.values()))
        for path in (host / "var/lib/municode/simulator.json", release / "simulator.json",
                     release / "simulator-acme-ca.pem"):
            self.assertFalse(path.exists())

    def test_local_build_install_records_and_renders_settings(self):
        ca = self.certificate("test-acme-ca")
        options = self.simulator_args(ca)
        host, source, sha, release = self.local_install(*options)
        expected = {"testHetznerApi": HETZNER, "testAcmeDirectory": ACME,
                    "testAcmeCaSha256": hashlib.sha256(ca.read_bytes()).hexdigest()}
        record = host / "var/lib/municode/simulator.json"
        self.assertEqual(json.loads(record.read_text()), expected)
        self.assertEqual(record.stat().st_mode & 0o777, 0o600)
        self.assertEqual(install_host.release_simulator(release), expected)
        self.assertEqual((release / "simulator-acme-ca.pem").read_bytes(), ca.read_bytes())
        legacy_caddy = ("{\n\tacme_ca " + ACME + "\n\tacme_ca_root /etc/caddy/simulator-acme-ca.pem\n"
                        + (source / "Caddyfile").read_text()[2:])
        caddyfile = release / "Caddyfile"
        rendered_caddy = caddyfile.read_text()
        self.assertEqual(
            rendered_caddy, legacy_caddy.replace(
                "\tacme_ca_root /etc/caddy/simulator-acme-ca.pem\n",
                "\tacme_ca_root /etc/caddy/simulator-acme-ca.pem\n\temail simulator-console@vps-sim.example.com\n")
            .replace(
                "{$API_HOSTNAME} {\n", "{$API_HOSTNAME} {\n\ttls {\n\t\tissuer acme {\n"
                "\t\t\temail simulator-api@vps-sim.example.com\n\t\t}\n\t}\n"))
        with tempfile.TemporaryDirectory(dir=self.root) as scratch:
            diagnostic = Path(scratch)
            for name in ("simulator.json", "simulator-acme-ca.pem", "compose.yml"):
                shutil.copyfile(release / name, diagnostic / name)
            candidate = diagnostic / "Caddyfile"
            candidate.write_text(legacy_caddy)
            self.assertEqual(install_host.release_simulator(diagnostic), expected)
            candidate.write_text(rendered_caddy.replace(
                "\temail simulator-console@vps-sim.example.com\n", "", 1))
            with self.assertRaisesRegex(ValueError, "overlay does not match"):
                install_host.release_simulator(diagnostic)
        compose = (release / "compose.yml").read_text()
        self.assertIn("x-shared-environment: &shared-environment\n"
                      f"  Providers__Hetzner__BaseUrl: {HETZNER}\n"
                      '  Providers__Hetzner__SimulatorOnly: "true"\n', compose)
        self.assertIn("      - ./Caddyfile:/etc/caddy/Caddyfile:ro\n"
                      "      - ./simulator-acme-ca.pem:/etc/caddy/simulator-acme-ca.pem:ro\n", compose)
        self.assertNotIn("Providers", (host / "etc/municode/config/municode.json").read_text())
        self.assertNotIn("Providers", (release / ".env").read_text())
        verified = subprocess.run([sys.executable, "-B", release / "verify_bundle.py"],
                                  capture_output=True, text=True)
        self.assertEqual(verified.returncode, 0, verified.stderr)

        self.assertEqual(self.install(source, sha, "--local-build", *options).returncode, 0)
        for changed in ([], self.simulator_args(ca, "http://10.20.0.3:8080/v1/"), options[:2]):
            with self.subTest(changed=changed):
                result = self.install(source, sha, "--local-build", *changed)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn("Active simulator settings differ", result.stderr)
        self.assertEqual(json.loads(record.read_text()), expected)

        if shutil.which("docker") and subprocess.run(["docker", "compose", "version"],
                                                     capture_output=True).returncode == 0:
            rendered = json.loads(subprocess.run(
                ["docker", "compose", "--project-directory", release, "--env-file", release / ".env",
                 "-f", release / "compose.yml", "config", "--format", "json"],
                check=True, capture_output=True, text=True).stdout)["services"]
            for name in ("api", "api-migrate", "worker"):
                self.assertEqual(rendered[name]["environment"]["Providers__Hetzner__BaseUrl"], HETZNER)
                self.assertEqual(rendered[name]["environment"]["Providers__Hetzner__SimulatorOnly"], "true")
            mount, = (v for v in rendered["caddy"]["volumes"] if v["target"].endswith("simulator-acme-ca.pem"))
            self.assertEqual((mount["source"], mount["read_only"]),
                             (str(release / "simulator-acme-ca.pem"), True))

    def test_resume_with_different_or_absent_settings_fails_closed(self):
        source, sha = self.unpack(self.local_bundle("0.0.0-test"))
        options = self.simulator_args()
        interrupted = self.install(source, sha, "--local-build", *options, "--policy-file", str(self.root))
        self.assertEqual(interrupted.returncode, 1, interrupted.stderr)
        pending = self.root / "host/var/lib/municode/install-pending.json"
        self.assertEqual(json.loads(pending.read_text())["simulator"]["testHetznerApi"], HETZNER)
        for changed in ([], self.simulator_args(hetzner="http://192.168.1.2:9000/v1/"), options[:2]):
            with self.subTest(changed=changed):
                result = self.install(source, sha, "--local-build", *changed)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn("Pending installation belongs to a different", result.stderr)
        self.assertFalse((self.root / "host/var/lib/municode/simulator.json").exists())
        result = self.install(source, sha, "--local-build", *options)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertTrue((self.root / "host/var/lib/municode/simulator.json").is_file())

    def test_simulator_values_are_validated(self):
        for url in ("http://8.8.8.8:80/v1/", "http://127.0.0.1:80/v1/", "http://169.254.1.1:80/v1/",
                    "http://010.0.0.1:80/v1/", "http://10.0.0.256:80/v1/", "http://10.0.0.1:70000/v1/",
                    "http://10.0.0.1/v1/", "https://10.0.0.1:443/v1/", "http://hetzner.test:80/v1/",
                    "http://10.0.0.1:80/v2/", "http://172.32.0.1:80/v1/"):
            with self.subTest(url=url), self.assertRaises(ValueError):
                install_host.test_hetzner_api(url)
        for url in ("http://10.0.0.1:80/v1/", "http://172.31.255.254:65535/v1/", "http://192.168.0.1:1/v1/"):
            self.assertEqual(install_host.test_hetzner_api(url), url)
        for url in ("http://acme.test/dir", "https://user@acme.test/dir", "https://acme.test/dir?x=1",
                    "https://acme.test/dir#x", "https://acme.test", "https://acme.test:99999/dir",
                    "https://-acme.test/dir", "https://acme..test/dir", "https://acme.test/a b",
                    "https://acme.test/{dir}"):
            with self.subTest(url=url), self.assertRaises(ValueError):
                install_host.test_acme_directory(url)
        self.assertEqual(install_host.test_acme_directory("https://pebble:14000/dir"), "https://pebble:14000/dir")

        ca = self.certificate("test-acme-ca")
        sha = hashlib.sha256(ca.read_bytes()).hexdigest()
        self.assertEqual(install_host.test_acme_ca(ca, sha), ca.read_bytes())
        link = self.root / "link.pem"
        link.symlink_to(ca)
        writable = self.root / "writable.pem"
        shutil.copyfile(ca, writable)
        writable.chmod(0o666)
        double = self.root / "double.pem"
        double.write_bytes(ca.read_bytes() + self.certificate("second-ca").read_bytes())
        leaf = self.certificate("leaf", ca=False)
        for path in (link, writable, double, leaf, Path("relative.pem")):
            with self.subTest(path=path.name), self.assertRaises(ValueError):
                install_host.test_acme_ca(path, hashlib.sha256(path.read_bytes()).hexdigest()
                                          if path.is_absolute() else sha)
        with self.assertRaisesRegex(ValueError, "differs"):
            install_host.test_acme_ca(ca, "0" * 64)

        class Args:
            test_acme_directory, test_acme_directory_ca, test_acme_directory_ca_sha256 = ACME, None, None
            test_hetzner_api = None

        with self.assertRaisesRegex(ValueError, "together"):
            install_host.simulator_settings(Args)
        Args.test_acme_directory = None
        self.assertIsNone(install_host.simulator_settings(Args))
        Args.test_hetzner_api = HETZNER
        self.assertEqual(install_host.simulator_settings(Args), ({"testHetznerApi": HETZNER}, None))

    def deploy_fixture(self, *options):
        host, _, _, active = self.local_install(*options)
        fake = FakeDeployDocker(active)
        for name in deploy_host.VOLUMES:
            path = host / name
            path.mkdir()
            (path / "data").write_text(f"synthetic {name}")
            fake.volumes[name] = path
        (host / "etc/municode/secrets/openbao-unseal-key").write_text("synthetic-unseal-key\n")
        return host, fake, self.local_bundle("0.0.0-next")

    def stage(self, host, fake, archive, op, *extra, trust="local-build"):
        tag = () if trust == "local-build" else ("--verified-release-tag", "municode-v0.0.0-test")
        return deploy_command(host, fake, "stage", "--operation", op, "--bundle", str(archive),
                              "--bundle-sha256", hashlib.sha256(archive.read_bytes()).hexdigest(),
                              "--trust", trust, *tag, *extra)

    def approve(self, host, fake, staged, op):
        code, result = self.preflight_command(host, fake, staged, op)
        self.assertEqual((code, result["blockers"]), (0, []), result)
        plan = host / "var/lib/municode/deploys" / op / "plan.json"
        request = json.loads(plan.read_text())
        request["approvalDigest"] = hashlib.sha256(deploy_host.canonical(result["digestInputs"])).hexdigest()
        plan.write_text(json.dumps(request))
        return str(plan)

    def test_deploy_carries_settings_forward_and_rollback_restores_them(self):
        options = self.simulator_args()
        host, fake, archive = self.deploy_fixture(*options)
        record_path = host / "var/lib/municode/simulator.json"
        record = json.loads(record_path.read_text())
        code, staged = self.stage(host, fake, archive, "carry")
        self.assertEqual(code, 0, staged)
        target = host / "opt/municode/releases" / staged["targetRelease"]["releaseId"]
        self.assertEqual(install_host.release_simulator(target), record)
        for name in ("Caddyfile", "compose.yml", "simulator-acme-ca.pem"):
            self.assertEqual((target / name).read_bytes(), (fake.current / name).read_bytes())
        self.assertEqual((target / "Caddyfile").stat().st_mode & 0o777, 0o444)
        self.assertEqual(self.stage(host, fake, archive, "carry")[0], 0)
        self.assertEqual(self.stage(host, fake, archive, "same", *options)[0], 0)
        plan = self.approve(host, fake, staged, "carry")
        with patch.object(deploy_host.time, "sleep"):
            code, result = deploy_command(host, fake, "run", "--plan", plan)
        self.assertEqual((code, result["state"]["phase"]), (0, "committed"), result)
        self.assertEqual((host / "opt/municode/current").resolve(), target)
        self.assertEqual(json.loads(record_path.read_text()), record)
        self.assertIn("commit-simulator-record", result["state"]["completedSteps"])

        # A post-open rollback reactivates the previous release and rewrites its record.
        record_path.unlink()
        state = result["state"]
        rollback = ("rollback", "--plan", plan, "--restore-database", "--accept-data-loss-since", state["openAt"],
                    "--accept-provider-reconciliation")
        with patch.object(deploy_host.time, "sleep"):
            code, result = deploy_command(host, fake, *rollback)
        self.assertEqual((code, result["state"]["phase"]), (0, "rolled-back"), result)
        self.assertEqual((host / "opt/municode/current").resolve(), fake.current)
        self.assertEqual(json.loads(record_path.read_text()), record)
        self.assertEqual(record_path.stat().st_mode & 0o777, 0o600)

    def test_deploy_refuses_cross_authority_and_changed_settings(self):
        options = self.simulator_args()
        host, fake, archive = self.deploy_fixture(*options)
        self.package()
        signed, = self.output.glob("*.tar.gz")
        cases = (
            ("signed-target", signed, (), "github-sigstore", "a signed (github-sigstore) release cannot"),
            ("signed-flags", signed, options[:2], "github-sigstore", "require local-build trust"),
            ("changed", archive, self.simulator_args(hetzner="http://10.20.0.9:8080/v1/"), "local-build",
             "deploy cannot introduce or change"),
            ("partial", archive, options[:2], "local-build", "deploy cannot introduce or change"),
        )
        for op, bundle, extra, trust, blocker in cases:
            with self.subTest(op=op):
                code, result = self.stage(host, fake, bundle, op, *extra, trust=trust)
                self.assertEqual(code, 1, result)
                self.assertIn(blocker, result["blockers"][0])
                self.assertFalse((host / "var/lib/municode/deploys" / op / "state.json").exists())

        # Preflight independently refuses a signed target staged on a simulator installation.
        with patch.object(deploy_host, "simulator_carry_forward", return_value=None):
            code, staged = self.stage(host, fake, signed, "bypass", trust="github-sigstore")
        self.assertEqual(code, 0, staged)
        code, result = self.preflight_command(host, fake, staged, "bypass")
        self.assertEqual(code, 1, result)
        self.assertIn("signed (github-sigstore) deploy refused", result["blockers"][0])
        self.assertNotIn("digestInputs", result)

    def test_deploy_cannot_introduce_settings_on_a_normal_installation(self):
        host, fake, archive = self.deploy_fixture()
        code, result = self.stage(host, fake, archive, "introduce", *self.simulator_args())
        self.assertEqual(code, 1, result)
        self.assertIn("deploy cannot introduce or change", result["blockers"][0])
        code, staged = self.stage(host, fake, archive, "plain")
        self.assertEqual(code, 0, staged)
        target = host / "opt/municode/releases" / staged["targetRelease"]["releaseId"]
        self.assertIsNone(install_host.release_simulator(target))
        plan = self.approve(host, fake, staged, "plain")
        with patch.object(deploy_host.time, "sleep"):
            code, result = deploy_command(host, fake, "run", "--plan", plan)
        self.assertEqual((code, result["state"]["phase"]), (0, "committed"), result)
        self.assertNotIn("commit-simulator-record", result["state"]["completedSteps"])
        self.assertFalse((host / "var/lib/municode/simulator.json").exists())


if __name__ == "__main__":
    unittest.main()
