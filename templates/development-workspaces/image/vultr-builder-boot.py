"""Early cloud-init compatibility for the locked Vultr Ubuntu builder only."""
import os
from pathlib import Path
import re
import subprocess


PINNED_SERIAL = "__PINNED_SERIAL__"


def command(*args):
    return subprocess.run(args, check=True, text=True, capture_output=True).stdout.strip()


def configure(root=Path("/"), run=command):
    def require(condition, message):
        if not condition:
            raise RuntimeError(message)

    def systemctl(*args):
        return run("systemctl", *args)

    def fragment(name):
        path = systemctl("show", "--property=FragmentPath", "--value", name)
        require(path.startswith("/"), "Unit has no absolute fragment path")
        return (root / path.lstrip("/")).resolve()

    require(run("cloud-id") == "vultr", "Not a Vultr builder")
    require(run("uname", "-m") == "x86_64", "Not an x86_64 builder")
    release = (root / "etc/os-release").read_text()
    require(re.search(r'^ID="?ubuntu"?$', release, re.M) is not None and
            re.search(r'^VERSION_ID="?24\.04"?$', release, re.M) is not None,
            "Not Ubuntu 24.04")
    build = (root / "etc/cloud/build.info").read_text()
    serials = re.findall(r'^\s*serial\s*[:=]\s*["\']?(\d+)["\']?\s*$', build, re.M)
    require(serials == [PINNED_SERIAL], "Builder serial does not match the pinned image")

    unit = root / "usr/lib/systemd/system/ssh.service"
    require(unit.is_file() and not unit.is_symlink(), "Expected Ubuntu ssh.service is missing")
    systemctl("daemon-reload")
    require(systemctl("show", "--property=LoadState", "--value", "ssh.service") == "loaded" and
            fragment("ssh.service") == unit.resolve(), "Unexpected ssh.service")

    paths = run("systemd-analyze", "unit-paths").splitlines()
    require(paths and all(path.startswith("/") for path in paths), "Invalid systemd unit search paths")
    for path in paths:
        for suffix in (".d", ".wants", ".requires", ".upholds"):
            require(not os.path.lexists(root / path.lstrip("/") / ("sshd.service" + suffix)),
                    "Conflicting sshd.service configuration")

    alias = root / "etc/systemd/system/sshd.service"
    if os.path.lexists(alias):
        require(alias.is_symlink() and alias.resolve() == unit.resolve(), "Conflicting sshd.service")
    state = systemctl("show", "--property=LoadState", "--value", "sshd.service")
    require(state == "not-found" or (state == "loaded" and fragment("sshd.service") == unit.resolve()),
            "Conflicting systemd sshd.service")
    if not os.path.lexists(alias):
        alias.symlink_to("../../../usr/lib/systemd/system/ssh.service")
    systemctl("daemon-reload")
    require(systemctl("show", "--property=LoadState", "--value", "sshd.service") == "loaded" and
            fragment("sshd.service") == unit.resolve(), "sshd.service alias failed to load")


if __name__ == "__main__":
    configure()
