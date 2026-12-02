# SPDX-License-Identifier: MPL-2.0
"""Scenario helpers around the #359 runner VM `r` (`lima_driver.RunnerVm`).

The runner itself (creation, pinned SSH, small uploads, loopback reverse
forwards) belongs to the Lima driver and is started through
`harness.components.start_runner`. This module adds what scenarios need on
top: streaming large host files to the runner and OpenSSH host-key
fingerprints.
"""

import base64
import hashlib
import re
import shlex
import subprocess
from typing import Callable

from .framework import StepFailed

WORKDIR = "/home/simops/sim"
_SAFE_PART = re.compile(r"[A-Za-z0-9_.-]+")


def host_key_fingerprint(public_key: str) -> str:
    """OpenSSH SHA256 fingerprint of an `ssh-ed25519 BASE64` public key."""
    fields = public_key.split()
    if len(fields) < 2 or fields[0] != "ssh-ed25519":
        raise StepFailed("pinned host key is not ed25519")
    blob = base64.b64decode(fields[1], validate=True)
    return "SHA256:" + base64.b64encode(hashlib.sha256(blob).digest()).decode("ascii").rstrip("=")


def sha256_file(path: str) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def upload_file(runner, path: str, remote: str, *, mode: str = "0600", timeout: float = 1800,
                file_run: Callable = subprocess.run) -> str:
    """Stream a (possibly large) host file to a runner path under WORKDIR over the pinned SSH.

    The driver's `upload` frames its payload in memory, which suits small files only. The
    guest writes a temporary file, checks its SHA256 and only then moves it into place."""
    parts = remote[len(WORKDIR) + 1:].split("/") if remote.startswith(WORKDIR + "/") else []
    if not parts or any(not _SAFE_PART.fullmatch(p) or p in (".", "..") for p in parts) \
            or not re.fullmatch(r"0[0-7]{3}", mode):
        raise StepFailed("unsafe runner upload path or mode")
    expected = sha256_file(path)
    script = ("set -euo pipefail; umask 077; mkdir -p {d}; cat > {p}.part; chmod {m} {p}.part; "
              "printf '%s  %s\\n' {s} {p}.part | sha256sum -c --quiet; mv -f {p}.part {p}; sha256sum {p}").format(
        d=shlex.quote(remote.rsplit("/", 1)[0]), p=shlex.quote(remote), m=mode, s=expected)
    run = runner.run
    argv = run.ssh_argv(runner.instance) + ["bash -c {}".format(shlex.quote(script))]
    with open(path, "rb") as handle:
        try:
            result = file_run(argv, env=run._env(), cwd=str(run.home), stdin=handle,
                              stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=timeout)
        except subprocess.TimeoutExpired:
            raise StepFailed("upload to {} timed out".format(remote))
    if result.returncode != 0 or result.stdout.decode("ascii", "replace").split()[:1] != [expected]:
        raise StepFailed("upload to {} failed or its SHA256 did not match".format(remote))
    return expected
