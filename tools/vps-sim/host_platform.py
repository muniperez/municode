# SPDX-License-Identifier: MPL-2.0
"""Native guest architecture selection for the local simulator only."""

import fcntl
import os
import platform
import re
import stat
from dataclasses import dataclass

UBUNTU_RELEASE = "https://cloud-images.ubuntu.com/releases/noble/release-20261017/"
KVM_TOOLS = ("/usr/bin/ssh", "/usr/bin/bsdtar", "/usr/bin/xorriso", "/usr/bin/qemu-img",
             "/usr/bin/qemu-system-x86_64")


class UnsupportedPlatform(RuntimeError):
    pass


class KvmProbeError(UnsupportedPlatform):
    def __init__(self, stage, errno):
        super().__init__("Hardware KVM VM creation is unavailable; TCG is not permitted")
        self.stage = stage
        self.errno = errno


@dataclass(frozen=True)
class GuestPlatform:
    vm_type: str
    lima_arch: str
    api_arch: str
    oci_arch: str
    dotnet_rid: str
    elf_machine: int
    seed_size: str
    image_sha256: str

    @property
    def container_platform(self):
        return "linux/" + self.oci_arch

    @property
    def image(self):
        url = UBUNTU_RELEASE + "ubuntu-24.04-server-cloudimg-" + self.oci_arch + ".img"
        return {"location": url, "arch": self.lima_arch, "digest": "sha256:" + self.image_sha256}

    def matches_elf(self, data):
        return (len(data) >= 20 and data[:7] == b"\x7fELF\x02\x01\x01"
                and int.from_bytes(data[16:18], "little") in (2, 3)
                and int.from_bytes(data[18:20], "little") == self.elf_machine)


MAC = GuestPlatform("vz", "aarch64", "arm", "arm64", "linux-arm64", 0xB7, "cax11",
                    "50e24e1fb79e89116e939d90aa7738f7af48c442fa1bc2510131e0b39c50348e")
LINUX = GuestPlatform("qemu", "x86_64", "x86", "amd64", "linux-x64", 0x3E, "cx23",
                      "04e8f2461a16a44e78a370284471f29616cdd9baf1893df25807b71f985b6c94")


def select(system, machine):
    if system == "Darwin" and machine == "arm64":
        return MAC
    if system == "Linux" and machine in ("x86_64", "amd64"):
        return LINUX
    raise UnsupportedPlatform("Supported hosts: Apple Silicon macOS (Lima/VZ) or x86_64 Linux (Lima/KVM)")


def current():
    return select(platform.system(), platform.machine())


def linux_memory(text, key):
    match = re.search(r"^" + key + r":[ \t]+([0-9]+)[ \t]+kB$", text, flags=re.MULTILINE)
    if not match:
        raise ValueError("Missing Linux memory measurement")
    return int(match[1]) * 1024


def require_kvm(device="/dev/kvm"):
    """Require a native Linux KVM character device on which this user can create a VM."""
    if "microsoft" in platform.release().lower():
        raise UnsupportedPlatform("WSL is outside the simulator's supported KVM hosts")
    stage = "open"
    try:
        fd = os.open(device, os.O_RDWR | os.O_CLOEXEC | os.O_NOFOLLOW)
        try:
            stage = "api"
            if not stat.S_ISCHR(os.fstat(fd).st_mode) or fcntl.ioctl(fd, 0xAE00) != 12:
                raise UnsupportedPlatform("Expected the /dev/kvm character device with API version 12")
            stage = "create_vm"
            os.close(fcntl.ioctl(fd, 0xAE01, 0))  # KVM_CREATE_VM
        finally:
            os.close(fd)
    except OSError as exc:
        raise KvmProbeError(stage, exc.errno) from exc
