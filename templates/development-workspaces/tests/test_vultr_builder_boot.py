import importlib.util
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch


HERE = Path(__file__).resolve().parents[1]
ARTIFACTS = HERE.parents[1] / ".local/artifacts/runtime"
IMAGE = HERE / "image"


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, IMAGE / file)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


boot = load("vultr_builder_boot", "vultr-builder-boot.py")
builder = load("vultr_test_builder", "build.py")


class VultrBuilderBootTests(unittest.TestCase):
    def setUp(self):
        ARTIFACTS.mkdir(parents=True, exist_ok=True)
        self.tmp = tempfile.TemporaryDirectory(dir=ARTIFACTS)
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        for directory in ("etc/cloud", "etc/systemd/system", "usr/lib/systemd/system"):
            (self.root / directory).mkdir(parents=True)
        (self.root / "etc/os-release").write_text('ID=ubuntu\nVERSION_ID="24.04"\n')
        (self.root / "etc/cloud/build.info").write_text("serial: 20251001\n")
        (self.root / "usr/lib/systemd/system/ssh.service").write_text("[Service]\nExecStart=/bin/true\n")
        (self.root / "usr/lib/systemd/system/cloud-final.service").write_text("[Service]\nExecStart=/bin/true\n")
        self.alias = self.root / "etc/systemd/system/sshd.service"
        self.dropin = self.root / "etc/systemd/system/cloud-final.service.d/50-municode-vultr-ssh.conf"
        self.cloud = "vultr"
        self.arch = "x86_64"
        self.ssh_state = "loaded"
        self.conflict = False
        self.other_unit = False
        self.bad_fragment = False
        self.reloads = 0
        self.fail_reload_at = None
        self.ssh_after_cloud_init = True
        self.final_dependency = True
        self.start_calls = 0
        self.fail_start = False
        self.alias_reloaded = False
        self.cycle_service = None

    def command(self, *args):
        if args == ("cloud-id",):
            return self.cloud
        if args == ("uname", "-m"):
            return self.arch
        if args == ("systemd-analyze", "unit-paths"):
            return "/etc/systemd/system\n/run/systemd/system\n/usr/lib/systemd/system"
        if args == ("systemctl", "daemon-reload"):
            self.reloads += 1
            if self.reloads == self.fail_reload_at:
                raise subprocess.CalledProcessError(1, args)
            self.alias_reloaded = self.alias.is_symlink()
            return ""
        if args[:5] == ("systemctl", "list-dependencies", "--after", "--plain", "--no-legend"):
            service = args[-1]
            if service == "ssh.service":
                return ("ssh.service\n  ssh.socket\n  cloud-init.service\n" +
                        ("  cloud-final.service\n" if self.cycle_service == service else ""))
            if service == "cloud-init.service":
                return ("cloud-init.service\n  cloud-init-local.service\n" +
                        ("  ssh.service\n" if self.cycle_service == service else ""))
            raise AssertionError(args)
        if args == ("systemctl", "start", "--no-block", "ssh.service"):
            self.start_calls += 1
            if self.fail_start:
                raise subprocess.CalledProcessError(1, args)
            return ""
        if args[0:2] == ("systemctl", "show"):
            name, prop = args[-1], args[2]
            if name == "cloud-final.service":
                if prop == "--property=LoadState":
                    return "loaded"
                if prop == "--property=FragmentPath":
                    return "/usr/lib/systemd/system/cloud-final.service"
                if prop == "--property=DropInPaths":
                    return ("/etc/systemd/system/cloud-final.service.d/50-municode-vultr-ssh.conf"
                            if self.dropin.exists() else "")
                if prop in ("--property=Requires", "--property=After"):
                    return "ssh.service" if self.final_dependency and self.dropin.exists() else ""
            if name == "ssh.service":
                state = self.ssh_state
                if prop == "--property=After":
                    return ("systemd-journald.socket pollinate.service basic.target network.target ssh.socket "
                            + ("cloud-init.service" if self.alias_reloaded and self.ssh_after_cloud_init else ""))
            else:
                state = "masked" if self.conflict else (
                    "loaded" if self.other_unit or self.alias.is_symlink() else "not-found")
            if prop == "--property=LoadState":
                return state
            if self.bad_fragment or (name == "sshd.service" and self.other_unit):
                return "/usr/lib/systemd/system/unrelated.service"
            return "/lib/systemd/system/ssh.service"
        raise AssertionError(args)

    def configure(self):
        with patch.object(boot, "PINNED_SERIAL", "20251001"):
            boot.configure(self.root, self.command)

    def test_creation_and_idempotence(self):
        # Ubuntu's /lib is a compatibility link to /usr/lib.
        (self.root / "lib").symlink_to("usr/lib")
        self.configure()
        self.assertEqual(self.alias.resolve(), (self.root / "usr/lib/systemd/system/ssh.service").resolve())
        self.assertEqual(self.dropin.read_text(), boot.FINAL_DROPIN)
        self.assertEqual(self.start_calls, 1)
        self.configure()
        self.assertEqual(self.reloads, 4)
        self.assertEqual(self.start_calls, 2)

    def test_wrong_identity_or_unit_never_creates_alias(self):
        (self.root / "lib").symlink_to("usr/lib")
        cases = [
            ("cloud", lambda: setattr(self, "cloud", "other")),
            ("arch", lambda: setattr(self, "arch", "aarch64")),
            ("os", lambda: (self.root / "etc/os-release").write_text('ID=debian\nVERSION_ID="24.04"\n')),
            ("serial", lambda: (self.root / "etc/cloud/build.info").write_text("serial: 20251002\n")),
            ("unit", lambda: setattr(self, "ssh_state", "not-found")),
            ("wrong fragment", lambda: setattr(self, "bad_fragment", True)),
            ("masked", lambda: setattr(self, "conflict", True)),
            ("other unit", lambda: setattr(self, "other_unit", True)),
            ("reload", lambda: setattr(self, "fail_reload_at", 1)),
        ]
        for name, change in cases:
            with self.subTest(name=name):
                self.cloud, self.arch, self.ssh_state = "vultr", "x86_64", "loaded"
                self.conflict, self.other_unit, self.bad_fragment = False, False, False
                self.reloads, self.fail_reload_at = 0, None
                (self.root / "etc/os-release").write_text('ID=ubuntu\nVERSION_ID="24.04"\n')
                (self.root / "etc/cloud/build.info").write_text("serial: 20251001\n")
                change()
                with self.assertRaises((RuntimeError, subprocess.CalledProcessError)):
                    self.configure()
                self.assertFalse(os.path.lexists(self.alias))

    def test_order_is_verified_after_alias_reload(self):
        (self.root / "lib").symlink_to("usr/lib")
        self.assertNotIn("cloud-init.service",
                         self.command("systemctl", "show", "--property=After", "--value", "ssh.service").split())
        self.configure()
        self.assertIn("cloud-init.service",
                      self.command("systemctl", "show", "--property=After", "--value", "ssh.service").split())
        self.assertEqual(self.start_calls, 1)

    def test_missing_post_alias_order_fails_closed(self):
        (self.root / "lib").symlink_to("usr/lib")
        self.ssh_after_cloud_init = False
        with self.assertRaisesRegex(RuntimeError, "ssh.service must wait"):
            self.configure()
        self.assertTrue(self.alias.is_symlink())
        self.assertEqual(self.start_calls, 0)

    def test_transitive_ordering_cycles_fail_closed(self):
        (self.root / "lib").symlink_to("usr/lib")
        for service in ("ssh.service", "cloud-init.service"):
            with self.subTest(service=service):
                self.cycle_service = service
                with self.assertRaisesRegex(RuntimeError, "ordering cycle"):
                    self.configure()
                self.assertEqual(self.start_calls, 0)

    def test_conflicting_final_dropin_is_preserved(self):
        (self.root / "lib").symlink_to("usr/lib")
        self.dropin.parent.mkdir()
        for kind in ("file", "symlink"):
            with self.subTest(kind=kind):
                if kind == "file":
                    self.dropin.write_text("unrelated")
                else:
                    self.dropin.symlink_to("/dev/null")
                with self.assertRaisesRegex(RuntimeError, "Conflicting cloud-final"):
                    self.configure()
                self.assertTrue(os.path.lexists(self.dropin))
                self.assertFalse(os.path.lexists(self.alias))
                self.assertEqual(self.start_calls, 0)
                self.dropin.unlink()

    def test_missing_effective_final_dependency_fails_closed(self):
        (self.root / "lib").symlink_to("usr/lib")
        self.final_dependency = False
        with self.assertRaisesRegex(RuntimeError, "must wait"):
            self.configure()
        self.assertEqual(self.start_calls, 0)

    def test_failed_ssh_start_blocks_boot(self):
        (self.root / "lib").symlink_to("usr/lib")
        self.fail_start = True
        with self.assertRaises(subprocess.CalledProcessError):
            self.configure()
        self.assertEqual(self.start_calls, 1)

    def test_reload_failure_after_creation_blocks_boot(self):
        (self.root / "lib").symlink_to("usr/lib")
        self.fail_reload_at = 2
        with self.assertRaises(subprocess.CalledProcessError):
            self.configure()
        self.assertTrue(self.alias.is_symlink())

    def test_builder_gate_rejects_disabled_or_failed_cloud_init(self):
        with patch.object(builder, "run", return_value="status: done"):
            builder.builder_cloud_init_guard()
        for status in ("status: disabled", "status: error - done"):
            with self.subTest(status=status), patch.object(builder, "run", return_value=status):
                with self.assertRaises(builder.Blocked):
                    builder.builder_cloud_init_guard()
        with patch.object(builder, "run", side_effect=builder.Blocked("cloud-init failed")):
            with self.assertRaises(builder.Blocked):
                builder.builder_cloud_init_guard()

    def test_conflicting_file_or_symlink_is_preserved(self):
        (self.root / "lib").symlink_to("usr/lib")
        for kind in ("file", "symlink"):
            with self.subTest(kind=kind):
                if kind == "file":
                    self.alias.write_text("unrelated")
                else:
                    self.alias.symlink_to("/dev/null")
                with self.assertRaisesRegex(RuntimeError, "Conflicting"):
                    self.configure()
                self.assertTrue(os.path.lexists(self.alias))
                self.alias.unlink()

    def test_alias_specific_dropins_and_dependencies_are_preserved(self):
        (self.root / "lib").symlink_to("usr/lib")
        for suffix in (".d", ".wants", ".requires", ".upholds"):
            with self.subTest(suffix=suffix):
                configuration = self.alias.parent / ("sshd.service" + suffix)
                configuration.mkdir()
                with self.assertRaisesRegex(RuntimeError, "Conflicting sshd.service configuration"):
                    self.configure()
                self.assertTrue(configuration.is_dir())
                self.assertFalse(os.path.lexists(self.alias))
                configuration.rmdir()

    def test_generated_cloud_config_contains_executable_locked_bootcmd(self):
        config = subprocess.check_output(
            ["python3", "-B", str(IMAGE / "vultr-builder-cloud-config.py")], text=True)
        header, payload = config.split("\n", 1)
        self.assertEqual(header, "#cloud-config")
        data = json.loads(payload)
        self.assertEqual(set(data), {"bootcmd"})
        command = data["bootcmd"][0]
        self.assertEqual(command[:2], ["/usr/bin/python3", "-c"])
        scope = {"__name__": "not_main"}
        exec(compile(command[2], "<bootcmd>", "exec"), scope)
        lock = json.loads((IMAGE / "manifest.lock.json").read_text())
        self.assertEqual(scope["PINNED_SERIAL"], lock["os"]["cloudImageSerial"])
        (self.root / "lib").symlink_to("usr/lib")
        scope["configure"](self.root, self.command)
        self.assertTrue(self.alias.is_symlink())

    def test_generalization_keeps_alias_for_next_boot(self):
        (self.root / "lib").symlink_to("usr/lib")
        self.configure()
        for directory in ("home", "root", "proc/self", "etc/ssh", "var/log", "var/lib/cloud"):
            (self.root / directory).mkdir(parents=True, exist_ok=True)
        (self.root / "proc/self/mountinfo").write_text("")
        (self.root / "etc/municode-disposable-image-builder").write_text("marker")
        real_path = Path

        def rooted(path):
            return self.root / str(path).lstrip("/")

        def fake_run(args):
            if args[:2] == ["cloud-init", "clean"]:
                import shutil
                shutil.rmtree(self.root / "var/lib/cloud")
            return ""

        with patch.object(builder, "Path", side_effect=rooted), \
             patch.object(builder, "run", side_effect=fake_run), \
             patch.object(builder.subprocess, "run"), \
             patch.object(builder.os, "chdir"), patch.object(builder.os, "sync"), \
             patch.object(builder, "exact_mount", return_value=None), \
             patch.object(builder, "mount_entries", return_value=[]):
            builder.generalize()
        self.assertFalse((self.root / "var/lib/cloud").exists())
        self.assertEqual(self.alias.resolve(), real_path(self.root / "usr/lib/systemd/system/ssh.service").resolve())
        self.assertEqual(self.dropin.read_text(), boot.FINAL_DROPIN)
        self.assertEqual(self.command("systemctl", "show", "--property=LoadState", "--value",
                                      "sshd.service"), "loaded")


if __name__ == "__main__":
    unittest.main()
