# SPDX-License-Identifier: MPL-2.0
import os
from pathlib import Path
import sys
import errno
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "harness" / "tests"))
from support import scratch_dir  # noqa: E402

import host_platform  # noqa: E402
import lima_qemu_guard  # noqa: E402


class NativeGuestTests(unittest.TestCase):
    def test_selects_native_host_and_rejects_other_hosts(self):
        mac = host_platform.select("Darwin", "arm64")
        linux = host_platform.select("Linux", "x86_64")
        self.assertEqual((mac.vm_type, mac.lima_arch, mac.dotnet_rid), ("vz", "aarch64", "linux-arm64"))
        self.assertEqual((linux.vm_type, linux.lima_arch, linux.dotnet_rid), ("qemu", "x86_64", "linux-x64"))
        self.assertNotEqual(mac.image["digest"], linux.image["digest"])
        for system, machine in [("Darwin", "x86_64"), ("Linux", "aarch64"), ("Windows", "AMD64")]:
            with self.assertRaises(host_platform.UnsupportedPlatform):
                host_platform.select(system, machine)

    def test_kvm_device_must_create_vm_not_just_provide_api_version(self):
        with (mock.patch("host_platform.os.open", return_value=3),
              mock.patch("host_platform.os.close") as close,
              mock.patch("host_platform.os.fstat", return_value=mock.Mock(st_mode=0o20660)),
              mock.patch("host_platform.fcntl.ioctl", side_effect=[12, OSError(errno.ENODEV, "unavailable")])):
            with self.assertRaisesRegex(host_platform.KvmProbeError, "TCG is not permitted") as error:
                host_platform.require_kvm()
            self.assertEqual(("create_vm", errno.ENODEV), (error.exception.stage, error.exception.errno))
            close.assert_called_once_with(3)

    def test_qemu_requires_kvm_and_refuses_software_fallback(self):
        launch = ["-machine", "q35,accel=kvm"]
        self.assertTrue(lima_qemu_guard.requests_kvm(launch))
        for args in (["-machine", "q35"], ["-machine", "q35,accel=kvm:tcg"],
                     launch + ["-accel", "tcg"], launch + ["--machine", "q35,accel=tcg"]):
            with self.subTest(args=args):
                self.assertFalse(lima_qemu_guard.requests_kvm(args))

    def test_live_qemu_proof_requires_owned_pid_and_kernel_vm_descriptor(self):
        with scratch_dir() as scratch:
            root = Path(scratch)
            instance = root / "vm"
            instance.mkdir()
            (instance / "qemu.pid").write_text("123\n")
            process = root / "123"
            (process / "fd").mkdir(parents=True)
            qemu = root / "qemu"
            qemu.touch()
            (process / "exe").symlink_to(qemu)
            (process / "cmdline").write_bytes(b"\0".join(map(os.fsencode, [
                qemu, "-pidfile", instance / "qemu.pid", "-machine", "q35,accel=kvm", "",
            ])))
            with mock.patch.object(lima_qemu_guard, "QEMU", qemu):
                with self.assertRaisesRegex(ValueError, "no hardware KVM VM descriptor"):
                    lima_qemu_guard.verify_live(instance, root)
                (process / "fd" / "9").symlink_to("anon_inode:kvm-vm")
                lima_qemu_guard.verify_live(instance, root)
