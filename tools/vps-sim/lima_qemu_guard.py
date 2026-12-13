# SPDX-License-Identifier: MPL-2.0
"""Linux-only QEMU entry point for stock Lima 2.3.0; refuse non-KVM guest launches."""

import os
from pathlib import Path
import sys

QEMU = "/usr/bin/qemu-system-x86_64"
PROBES = (["--version"], ["-M", "none", "-accel", "help"], ["-M", "none", "-netdev", "help"],
          ["-machine", "help"])


def _values(args, *flags):
    return [value for option, value in zip(args, args[1:]) if option in flags]


def requests_kvm(args):
    machine = _values(args, "-machine", "--machine", "-M")
    return (len(machine) == 1
            and [part for part in machine[0].split(",") if part.startswith("accel=")] == ["accel=kvm"]
            and not _values(args, "-accel", "--accel")
            and not any(arg.startswith(("-accel=", "--accel=", "-machine=", "--machine=", "-M="))
                        for arg in args))


def verify_live(instance_dir, proc=Path("/proc")):
    """Check stock Lima's owned PID and the running QEMU process's actual KVM VM fd."""
    path = Path(instance_dir)
    pid = int((path / "qemu.pid").read_text().strip())
    if pid <= 1:
        raise ValueError("Invalid owned QEMU PID")
    process = proc / str(pid)
    args = os.fsdecode((process / "cmdline").read_bytes()).rstrip("\0").split("\0")[1:]
    if (not requests_kvm(args) or _values(args, "-pidfile") != [str(path / "qemu.pid")]
            or not os.path.samefile(process / "exe", QEMU)):
        raise ValueError("Owned QEMU process is not exclusively configured for KVM")
    for fd in (process / "fd").iterdir():
        try:
            if os.readlink(fd) in ("anon_inode:kvm-vm", "anon_inode:[kvm-vm]"):
                return
        except FileNotFoundError:
            continue
    raise ValueError("Owned QEMU process has no hardware KVM VM descriptor")


if __name__ == "__main__":
    args = sys.argv[1:]
    cpu_help = len(args) == 4 and args[:3] == ["-cpu", "help", "-machine"] and args[3] == "q35"
    if args not in PROBES and not cpu_help and not requests_kvm(args):
        sys.exit("Municode VPS simulator requires explicit KVM acceleration; TCG is refused")
    os.execv(QEMU, [QEMU, *args])
