"""Early cloud-init compatibility for the locked Vultr Ubuntu builder only."""
import os
from pathlib import Path
import re
import subprocess


PINNED_SERIAL = "__PINNED_SERIAL__"
FINAL_DROPIN = "[Unit]\nRequires=ssh.service\nAfter=ssh.service\n"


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
    final = root / "usr/lib/systemd/system/cloud-final.service"
    require(final.is_file() and not final.is_symlink() and
            systemctl("show", "--property=LoadState", "--value", "cloud-final.service") == "loaded" and
            fragment("cloud-final.service") == final.resolve(), "Unexpected cloud-final.service")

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
    directory = root / "etc/systemd/system/cloud-final.service.d"
    require(not directory.is_symlink() and (not directory.exists() or directory.is_dir()),
            "Conflicting cloud-final.service drop-in directory")
    dropin = directory / "50-municode-vultr-ssh.conf"
    if os.path.lexists(dropin):
        require(dropin.is_file() and not dropin.is_symlink() and dropin.read_text() == FINAL_DROPIN,
                "Conflicting cloud-final.service drop-in")
    else:
        directory.mkdir(mode=0o755, exist_ok=True)
        fd = os.open(dropin, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o644)
        with os.fdopen(fd, "w") as stream:
            stream.write(FINAL_DROPIN)
    if not os.path.lexists(alias):
        alias.symlink_to("../../../usr/lib/systemd/system/ssh.service")
    systemctl("daemon-reload")
    require(systemctl("show", "--property=LoadState", "--value", "sshd.service") == "loaded" and
            fragment("sshd.service") == unit.resolve(), "sshd.service alias failed to load")
    require("cloud-init.service" in systemctl("show", "--property=After", "--value",
                                              "ssh.service").split(),
            "ssh.service must wait for cloud-init")
    for property_name in ("Requires", "After"):
        require("ssh.service" in systemctl("show", "--property=" + property_name, "--value",
                                           "cloud-final.service").split(),
                "cloud-final.service must wait for ssh.service")
    require("/etc/systemd/system/cloud-final.service.d/50-municode-vultr-ssh.conf" in
            systemctl("show", "--property=DropInPaths", "--value", "cloud-final.service").split(),
            "cloud-final.service drop-in not loaded")
    for service, forbidden in (("ssh.service", {"cloud-final.service"}),
                               ("cloud-init.service", {"ssh.service", "sshd.service", "cloud-final.service"})):
        after = systemctl("list-dependencies", "--after", "--plain", "--no-legend",
                          "--no-pager", service).splitlines()
        require(not forbidden.intersection(line.strip() for line in after),
                "Conflicting SSH/cloud-init ordering cycle")
    systemctl("start", "--no-block", "ssh.service")


if __name__ == "__main__":
    configure()
