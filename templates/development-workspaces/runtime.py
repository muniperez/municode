#!/usr/bin/env python3
"""Root-owned, local-only development VM control protocol. No T3 mutation API."""
import argparse
import fcntl
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import select
import shutil
import signal
import socket
import sqlite3
import stat
import struct
import subprocess
import sys
import tarfile
import threading
import time
import uuid

IMAGE_MANIFEST = Path("/opt/municode-workspace/image-manifest.json")
RECIPE_LOCK = Path("/opt/municode-workspace/recipe.lock.json")
T3_ROOT = Path("/opt/municode-t3")
T3_RELAY_CLIENT = "/usr/local/bin/cloudflared"
T3_ENVIRONMENT_PROTOCOL = 2
T3_SERVICE_CGROUP = "0::/municodework.slice/municode-t3.service"
LIVE_T3_TERMINAL = "Live T3 terminal shell remains in the guest"
T3_TERMINAL_HANGUP_SECONDS = 5


class Blocked(Exception):
    def __init__(self, reason, state="Blocked"):
        super().__init__(reason)
        self.state = state


DIAGNOSTIC_STAGES = frozenset({
    "request", "git-preflight", "freeze-guard", "idle-before-freeze", "kernel-freeze",
    "idle-after-freeze", "t3-snapshot", "stop-services", "idle-after-stop",
    "t3-final-snapshot", "remount-readonly", "verify-fence", "git-inspect",
    "git-reinspect", "resume", "cancel-drain", "scratch-suspend", "scratch-unmount",
})


def failure_response(error, stage="request"):
    # Exception messages, filenames, command arguments and tool output are not diagnostics.
    cause = error
    for _ in range(4):
        if cause.__cause__ is None:
            break
        cause = cause.__cause__
    detail = dict(stage=stage if stage in DIAGNOSTIC_STAGES else "request")
    if isinstance(cause, subprocess.CalledProcessError):
        detail["failureType"] = "tool_exit"
        if type(cause.returncode) is int and -255 <= cause.returncode <= 255:
            detail["exitCode"] = cause.returncode
    elif isinstance(cause, subprocess.TimeoutExpired):
        detail["failureType"] = "tool_timeout"
    elif isinstance(cause, PermissionError):
        detail["failureType"] = "permission_denied"
    elif isinstance(cause, FileNotFoundError):
        detail["failureType"] = "file_missing"
    elif isinstance(cause, OSError):
        detail["failureType"] = "filesystem_error"
    elif isinstance(cause, sqlite3.Error):
        detail["failureType"] = "sqlite_error"
    elif isinstance(cause, KeyError):
        detail["failureType"] = "missing_field"
    elif isinstance(cause, TypeError):
        detail["failureType"] = "invalid_type"
    elif isinstance(cause, ValueError):
        detail["failureType"] = "invalid_value"
    elif isinstance(cause, AttributeError):
        detail["failureType"] = "missing_attribute"
    else:
        detail["failureType"] = "blocked" if isinstance(cause, Blocked) else "adapter_error"
    if isinstance(cause, OSError) and type(cause.errno) is int and 1 <= cause.errno <= 4095:
        detail["errno"] = cause.errno
    command = getattr(cause, "cmd", None)
    if isinstance(command, (list, tuple)) and command and isinstance(command[0], str):
        tool = Path(command[0]).name
        if tool in {"systemctl", "mount", "findmnt", "umount", "git", "runuser", "age"}:
            detail["tool"] = tool
            if len(command) > 1 and isinstance(command[1], str) and command[1] in {
                    "show", "stop", "start", "freeze", "thaw"}:
                detail["toolAction"] = command[1]
    return dict(ok=False, state=error.state if isinstance(error, Blocked) else "Blocked",
                reason=str(error) if isinstance(error, Blocked) else "Invalid request or adapter failure",
                diagnostic=detail)


def require(condition, reason):
    if not condition:
        raise Blocked(reason)


def read_image_manifest():
    Linux.verify_unit_file(str(IMAGE_MANIFEST))
    require(not IMAGE_MANIFEST.is_symlink(), "Installed image manifest must be a regular file")
    raw = IMAGE_MANIFEST.read_bytes()
    return json.loads(raw), raw


def image_identity(manifest, raw):
    """Digest the control plane binds at enrollment: the exact snapshot manifest, or the pinned
    recipe lock a stock VM was provisioned from (its manifest records nondeterministic packages)."""
    recipe = manifest.get("provenance", {}).get("recipeSha256") if isinstance(manifest, dict) else None
    if recipe is None:
        return hashlib.sha256(raw).hexdigest()
    Linux.verify_unit_file(str(RECIPE_LOCK))
    require(not RECIPE_LOCK.is_symlink() and isinstance(recipe, str) and
            hashlib.sha256(RECIPE_LOCK.read_bytes()).hexdigest() == recipe,
            "Provisioned recipe lock differs from the installed manifest")
    return recipe


def validated_t3(manifest, architecture, monitor_platform):
    require(isinstance(manifest, dict) and manifest.get("architecture") == architecture and
            isinstance(manifest.get("provenance"), dict) and
            manifest["provenance"].get("toolArtifactsVerified") is True, "Unqualified prepared image")
    t3 = manifest.get("t3")
    require(isinstance(t3, dict) and isinstance(t3.get("version"), str) and
            re.fullmatch(r"(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)", t3["version"]) and
            type(t3.get("environmentProtocol")) is int and t3["environmentProtocol"] == T3_ENVIRONMENT_PROTOCOL,
            "Unsupported qualified T3 version or protocol")
    monitor = t3.get("resourceMonitor")
    require(isinstance(monitor, dict) and isinstance(monitor.get("path"), str) and
            re.fullmatch(r"[A-Za-z0-9_-][A-Za-z0-9_.-]*/resource-monitor/" + monitor_platform +
                         r"/t3-resource-monitor", monitor["path"]), "Invalid qualified T3 telemetry helper path")
    for artifact in (t3.get("relayClient"), monitor):
        require(isinstance(artifact, dict) and isinstance(artifact.get("sha256"), str) and
                re.fullmatch(r"[0-9a-f]{64}", artifact["sha256"]), "Invalid qualified T3 helper digest")
    return t3


def qualified_t3(manifest):
    """T3 of a qualified linux/amd64 image: a prepared snapshot or a VM provisioned from the pinned recipe."""
    require(isinstance(manifest, dict) and "simulatorOnly" not in manifest, "Unqualified prepared image")
    return validated_t3(manifest, "linux/amd64", "linux-x64")


def simulator_t3(manifest, machine=None):
    """T3 of a stock linux/arm64 VM provisioned from the simulator-only recipe on an aarch64 guest."""
    provenance = manifest.get("provenance") if isinstance(manifest, dict) else None
    require(isinstance(provenance, dict) and manifest.get("simulatorOnly") is True and
            isinstance(provenance.get("recipeSha256"), str) and
            re.fullmatch(r"[0-9a-f]{64}", provenance["recipeSha256"]) and
            isinstance(provenance.get("qualification"), str) and
            provenance["qualification"].startswith("Simulator-only and unqualified") and
            (machine or os.uname().machine) == "aarch64", "Unqualified prepared image")
    return validated_t3(manifest, "linux/arm64", "linux-arm64")


def workspace_t3(manifest, machine=None):
    if isinstance(manifest, dict) and manifest.get("architecture") == "linux/arm64":
        return simulator_t3(manifest, machine)
    return qualified_t3(manifest)


def installed_t3():
    manifest, _ = read_image_manifest()
    return workspace_t3(manifest)


def t3_descriptor_matches(descriptor, t3):
    return (isinstance(descriptor, dict) and descriptor.get("serverVersion") == t3["version"] and
            type(descriptor.get("orchestrationProtocolVersion")) is int and
            descriptor["orchestrationProtocolVersion"] == t3["environmentProtocol"])


def run(argv, **kwargs):
    try:
        timeout = kwargs.pop("timeout", 120)
        return subprocess.run(argv, check=True, text=True, capture_output=True,
                              timeout=timeout, **kwargs).stdout.strip()
    except (OSError, subprocess.SubprocessError) as error:
        # Never include subprocess output: Git/SSH/service errors can contain credentials.
        raise Blocked("Tool unavailable or failed: " + Path(argv[0]).name) from error


def atomic_json(path, value):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    staging = path.with_suffix(".pending")
    fd = os.open(staging, os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, "w") as stream:
        json.dump(value, stream, sort_keys=True)
        stream.flush()
        os.fsync(stream.fileno())
    os.replace(staging, path)
    fd = os.open(path.parent, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True).encode()).hexdigest()


def under(path, root):
    return Path(path).resolve().is_relative_to(Path(root).resolve())


def canonical_remote(value):
    # Deliberately exclude URL passwords, local paths, helpers, alternate protocols and scp syntax.
    require(isinstance(value, str) and re.fullmatch(
        r"(https://[a-zA-Z0-9.-]+(?::[0-9]+)?/[a-zA-Z0-9._/-]+|"
        r"ssh://git@[a-zA-Z0-9.-]+(?::[0-9]+)?/[a-zA-Z0-9._/-]+)", value),
        "Repository origin must be a canonical credential-free HTTPS or ssh://git@ URL")
    require("/../" not in value and not value.endswith("/.."), "Invalid repository origin")
    return value


class Git:
    def __init__(self, allow_local=False, verification_dir=None):
        self.allow_local = allow_local  # Only the injected test adapter enables this.
        self.verification_dir = verification_dir

    def command(self, repo, *args):
        env = dict(PATH="/usr/bin:/bin", HOME="/nonexistent", GIT_TERMINAL_PROMPT="0",
                   GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL="/dev/null", GIT_OPTIONAL_LOCKS="0",
                   GIT_NO_REPLACE_OBJECTS="1", GIT_GRAFT_FILE="/dev/null",
                   GIT_SSH_COMMAND="ssh -F /dev/null -oBatchMode=yes -oStrictHostKeyChecking=yes "
                   "-oUserKnownHostsFile=/etc/municode-git-known-hosts "
                   "-oIdentitiesOnly=yes -i /run/municode-git/key")
        privilege = {} if self.allow_local else dict(user=2000, group=2000, extra_groups=[])
        helper = []
        if not self.allow_local and Path("/run/municode-git/credential.json").exists():
            path = Path("/opt/municode-workspace/git-credential.py")
            info = path.stat()
            require(info.st_uid == 0 and not info.st_mode & 0o022 and path.is_file() and
                    not path.is_symlink(), "Selected HTTPS credential helper is not root-owned")
            helper = ["-c", "credential.helper=" + str(path)]
        # Disable hooks and external filters; never execute checkout-owned programs.
        return run(["git", "-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false",
                    "-c", "credential.helper=", *helper, "-c", "credential.useHttpPath=true",
                    "-c", "http.followRedirects=false", "-c", "core.gitProxy=",
                    "-c", "protocol.ext.allow=never", "-c", "protocol.file.allow=" +
                    ("always" if self.allow_local else "never"), "-C", str(repo), *args],
                   env=env, **privilege)

    def prepare(self, registrations, workspace):
        require(registrations, "Ephemeral launch needs explicit repository registrations")
        for item in registrations:
            path = Path(item["path"])
            require(under(path, Path(workspace) / "repos") and
                    path.parent.resolve() == (Path(workspace) / "repos").resolve(),
                    "Initial clones must be direct children of /workspace/repos")
            canonical_remote(item["origin"]) if not self.allow_local else None
            require(re.fullmatch(r"[a-f0-9]{40}", item["baseSha"]), "Exact base SHA required")
            require(re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._/-]*", item["branch"]) and
                    ".." not in item["branch"] and item["branch"] not in
                    {"main", "master", *item.get("defaultBranches", [])},
                    "Unique non-default work branch required")
            if path.exists():
                require((path / ".git").exists(), "Partial clone requires explicit reconciliation")
                continue  # Resume bootstrap never destroys/re-clones existing root data.
            self.command(path.parent, "clone", "--no-checkout", "--origin", "origin", "--",
                         item["origin"], str(path))
            self.command(path, "checkout", "--no-track", "-b", item["branch"], item["baseSha"])

    @staticmethod
    def empty_codex_probe(path, workspace):
        cache = workspace / "home/.codex/.tmp"
        if path.parent != cache or re.fullmatch(r"git-[A-Za-z0-9]{6}", path.name) is None:
            return False
        descriptors = []
        flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
        try:
            if workspace.resolve(strict=True) != workspace.absolute():
                return False
            directory = os.open(workspace, flags)
            descriptors.append(directory)
            for name in ("home", ".codex", ".tmp", path.name):
                directory = os.open(name, flags, dir_fd=directory)
                descriptors.append(directory)
            # Codex 0.169.0 app-server initialization creates this empty, unborn scaffold.
            if set(os.listdir(directory)) != {"HEAD", "objects", "refs"}:
                return False
            for name in ("objects", "refs"):
                child = os.open(name, flags, dir_fd=directory)
                descriptors.append(child)
                if os.listdir(child):
                    return False
            head = os.open("HEAD", os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=directory)
            descriptors.append(head)
            info = os.fstat(head)
            expected = b"ref: refs/heads/main\n"
            return (stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and
                    info.st_size == len(expected) and os.read(head, len(expected) + 1) == expected)
        except (OSError, RuntimeError):
            return False
        finally:
            for descriptor in reversed(descriptors):
                os.close(descriptor)

    def inspect(self, registrations, workspace):
        require(registrations, "No registered checkouts")
        workspace = Path(workspace)
        cache = workspace / "home/.codex/.tmp"
        component = workspace
        for name in ("home", ".codex", ".tmp"):
            component /= name
            require(not component.is_symlink(), "Symlink Codex probe path is unsupported")
        discovered = set()
        # Detect unregistered nested checkouts, linked worktrees and bare Git directories.
        for root, dirs, files in os.walk(workspace, followlinks=False):
            for name in dirs + files:
                path = Path(root) / name
                if path.parent == cache and re.fullmatch(r"git-[A-Za-z0-9]{6}", name):
                    require(self.empty_codex_probe(path, workspace), "Unregistered bare repository")
            if ".git" in dirs or ".git" in files:
                discovered.add(str(Path(root).resolve()))
                if ".git" in dirs:
                    dirs.remove(".git")
            require(not ("HEAD" in files and "objects" in dirs and "refs" in dirs) or
                    self.empty_codex_probe(Path(root), workspace),
                    "Unregistered bare repository")
        expected = {str(Path(item["path"]).resolve()) for item in registrations}
        require(discovered == expected, "Registered checkout inventory differs from filesystem")
        evidence = []
        for item in registrations:
            path = Path(item["path"]).resolve()
            require(under(path, workspace), "Checkout outside workspace")
            require(not any(p.is_symlink() for p in (path, *path.parents) if under(p, workspace)),
                    "Symlink checkout is unsupported")
            origin = item["origin"] if self.allow_local else canonical_remote(item["origin"])
            require(item.get("pushAuthorized") is True, "Explicit push authority is required")
            ref = item["remoteRef"]
            require(re.fullmatch(r"refs/heads/[a-zA-Z0-9][a-zA-Z0-9._/-]*", ref)
                    and ".." not in ref and not ref.endswith("/"), "Invalid exact remote ref")
            branch = item["branch"]
            require(ref == "refs/heads/" + branch and
                    branch not in {"main", "master", *item.get("defaultBranches", [])},
                    "Only the authorized non-default work branch is allowed")
            base = item["baseSha"]
            require(re.fullmatch(r"[a-f0-9]{40}", base), "An exact base SHA is required")
            require(self.command(path, "rev-parse", "--show-toplevel") == str(path),
                    "Checkout root changed")
            for name in ("--git-common-dir", "--git-dir"):
                require(under(self.command(path, "rev-parse", "--path-format=absolute", name), workspace),
                        "Git metadata outside workspace")
            require(self.command(path, "remote", "get-url", "--all", "origin") == origin,
                    "Repository origin changed")
            require(self.command(path, "symbolic-ref", "--short", "HEAD") == branch,
                    "Work branch changed")
            require(not self.has_config(path, r"^(filter\.|remote\..*\.pushurl$)"),
                    "External filters or alternate push URLs are unsupported")
            require(not (path / ".gitmodules").exists(), "Submodules require separate verified support")
            tracked = self.command(path, "ls-files", "--stage")
            require(not any(line.startswith("160000 ") for line in tracked.splitlines()),
                    "Submodules require separate verified support")
            # LFS is intentionally unsupported, including pointer files without attributes.
            for name in self.command(path, "ls-files", "-z").split("\0"):
                if not name:
                    continue
                file = path / name
                if file.is_file() and not file.is_symlink():
                    with file.open("rb") as stream:
                        prefix = stream.read(1024)
                    require(b"version https://git-lfs.github.com/spec/" not in prefix,
                            "Git LFS content is unsupported")
                if file.name == ".gitattributes" and file.is_file():
                    require(b"filter=lfs" not in file.read_bytes(), "Git LFS is unsupported")
            require(not self.command(path, "status", "--porcelain=v1", "--untracked-files=all"),
                    "Resolve tracked modifications and untracked files")
            head = self.command(path, "rev-parse", "HEAD")
            self.command(path, "merge-base", "--is-ancestor", base, head)
            worktrees = self.command(path, "worktree", "list", "--porcelain")
            for line in worktrees.splitlines():
                if line.startswith("worktree "):
                    require(str(Path(line[9:]).resolve()) in expected, "Unregistered Git worktree")
            require(not self.has_config(path, r"^remote\..*\.promisor$") and
                    self.command(path, "rev-parse", "--is-shallow-repository") == "false",
                    "Partial/shallow clones are unsupported")
            # ls-remote provides fresh exact ref evidence. Fetch does not update a local work ref.
            require(self.verification_dir is not None, "Independent Git verification directory required")
            verifier = Path(self.verification_dir) / uuid.uuid4().hex
            verifier.mkdir(mode=0o700, parents=True)
            try:
                if not self.allow_local:
                    os.chown(verifier, 2000, 2000)
                self.command(verifier, "init", "--bare", "--quiet")
                remote = self.command(verifier, "ls-remote", "--refs", origin, ref)
                default = self.command(verifier, "ls-remote", "--symref", origin, "HEAD")
                default_refs = [line.split()[1] for line in default.splitlines() if line.startswith("ref: ")]
                require(len(default_refs) == 1 and default_refs[0] != ref,
                        "Default-branch save or unavailable remote default identity is forbidden")
                parts = remote.split()
                require(len(parts) == 2 and parts[1] == ref, "Authorized remote ref unavailable")
                remote_sha = parts[0]
                self.command(verifier, "-c", "fetch.writeCommitGraph=false", "fetch", "--no-tags",
                             "--no-write-fetch-head", origin, ref)
                self.command(verifier, "merge-base", "--is-ancestor", head, remote_sha)
                require(self.command(verifier, "ls-remote", "--refs", origin, ref) == remote,
                        "Remote ref changed during verification; retry")
            finally:
                shutil.rmtree(verifier)
            evidence.append(dict(path=str(path), origin=origin, baseSha=base, branch=branch,
                                 headSha=head, remoteRef=ref, remoteSha=remote_sha))
        return evidence

    def has_config(self, path, expression):
        # git config exit 1 means missing, all other failures fail closed.
        result = subprocess.run(["git", "-C", str(path), "config", "--get-regexp", expression],
                                capture_output=True, text=True, timeout=30,
                                env=dict(PATH="/usr/bin:/bin", HOME="/nonexistent",
                                         GIT_CONFIG_GLOBAL="/dev/null", GIT_CONFIG_NOSYSTEM="1"),
                                **({} if self.allow_local else dict(user=2000, group=2000, extra_groups=[])))
        require(result.returncode in (0, 1), "Cannot inspect Git configuration")
        return result.returncode == 0


class Procfs:
    """Process evidence; unsupported kernels and incoherent reads fail closed. Only hang_up signals."""
    def __init__(self, root="/proc", machine=None):
        self.root = Path(root)
        self.machine = machine or os.uname().machine

    def process(self, pid):
        directory = self.root / str(pid)
        raw = (directory / "stat").read_text()
        fields = raw[raw.rfind(")") + 2:].split()
        require(len(fields) >= 20 and raw.startswith(str(pid) + " ("),
                "Unparseable process identity")
        status = {}
        for line in (directory / "status").read_text().splitlines():
            if ":" in line:
                key, value = line.split(":", 1)
                status[key] = value.strip()
        uids = tuple(map(int, status.get("Uid", "").split()))
        require(len(uids) == 4, "Process ownership unavailable")
        return dict(pid=pid, state=fields[0], ppid=int(fields[1]), pgrp=int(fields[2]),
                    session=int(fields[3]), tty=int(fields[4]), foreground=int(fields[5]),
                    start=int(fields[19]), uids=uids, threads=int(status.get("Threads", "0")),
                    cgroup=(directory / "cgroup").read_text().strip())

    def inventory(self):
        processes = {}
        try:
            for directory in self.root.iterdir():
                if directory.name.isdecimal():
                    try:
                        pid = int(directory.name)
                        process = self.process(pid)
                        require(self.process(pid)["start"] == process["start"], "PID changed during inventory")
                        processes[pid] = process
                    except FileNotFoundError:
                        continue
        except (OSError, ValueError) as error:
            raise Blocked("Cannot enumerate all live work") from error
        return processes

    def executable(self, pid):
        executable = self.root / str(pid) / "exe"
        path = os.readlink(executable)
        info = executable.stat()
        return dict(path=path, uid=info.st_uid, mode=info.st_mode)

    def tty(self, pid):
        directory = self.root / str(pid) / "fd"
        result = []
        for number in ("0", "2"):
            path = directory / number
            name = os.readlink(path)
            require(re.fullmatch(r"/dev/pts/[0-9]+", name), "Shell descriptor is not a PTY slave")
            info = path.stat()
            require(stat.S_ISCHR(info.st_mode), "Shell descriptor is not a character device")
            result.append((name, info.st_dev, info.st_ino, info.st_rdev))
        require(result[0] == result[1], "Shell stdin/stderr PTY identity differs")
        return result[0]

    def interactive_shell(self, pid):
        executable = self.executable(pid)
        aliases = {"/usr/bin/bash": {"bash", "sh"}, "/usr/bin/dash": {"dash", "sh"}}
        require(executable["path"] in aliases and executable["uid"] == 0 and
                stat.S_ISREG(executable["mode"]) and not executable["mode"] & 0o022,
                "Shell executable is not an approved root-owned image binary")
        argv = (self.root / str(pid) / "cmdline").read_bytes().split(b"\0")
        require(argv[-1] == b"", "Incomplete shell command line")
        argv = [arg.decode("utf-8", errors="strict") for arg in argv[:-1]]
        options = {"-i", "-l", "-il", "-li", "--interactive", "--login",
                   "--noprofile", "--norc", "--noediting", "--posix"}
        require(argv and Path(argv[0]).name.removeprefix("-") in aliases[executable["path"]] and
                all(arg in options for arg in argv[1:]),
                "Shell scripts, -c commands and unknown invocation flags remain active work")
        return executable

    def controlling_pty(self, process):
        tty = self.tty(process["pid"])
        device = process["tty"] & 0xffffffff
        require((os.major(tty[3]), os.minor(tty[3])) ==
                ((device >> 8) & 0xfff, (device & 0xff) | ((device >> 12) & 0xfff00)),
                "PTY device/session/foreground group changed")
        return tty

    def live_t3_terminal(self, process, t3_pids):
        pid = process["pid"]
        if not (process["ppid"] in t3_pids and process["uids"] == (2000,) * 4 and
                process["cgroup"] == T3_SERVICE_CGROUP and process["tty"] != 0 and
                pid == process["session"] == process["pgrp"]):
            return False
        try:
            self.interactive_shell(pid)
            self.controlling_pty(process)
            return self.process(pid) == process
        except (Blocked, OSError, ValueError):
            return False  # Keep the original inventory refusal when attribution is uncertain.

    def hang_up(self, process):
        """Send SIGHUP through a pidfd, so a reused PID is never signalled. Returns the pidfd."""
        try:
            handle = os.pidfd_open(process["pid"])
        except ProcessLookupError:
            return None
        try:
            require(self.process(process["pid"]) == process, "Coding process inventory changed during inspection")
            signal.pidfd_send_signal(handle, signal.SIGHUP)
        except BaseException:
            os.close(handle)
            raise
        return handle

    def wait_exited(self, handles, seconds):
        """Wait for pidfds to become readable (process exit); close them and return how many remain."""
        poller, remaining = select.poll(), set(handles)
        for handle in handles:
            poller.register(handle, select.POLLIN)
        deadline = time.monotonic() + seconds
        try:
            while remaining and (left := deadline - time.monotonic()) > 0:
                for handle, _ in poller.poll(int(left * 1000) + 1):
                    remaining.discard(handle)
                    poller.unregister(handle)
            return len(remaining)
        finally:
            for handle in handles:
                os.close(handle)

    def idle_shell(self, process, inventory, t3_pids):
        pid = process["pid"]
        directory = self.root / str(pid)
        try:
            require(process["uids"] == (2000,) * 4 and process["threads"] == 1,
                    "Idle terminal requires a single-threaded coding-owned shell")
            require(process["state"] == "S" and pid == process["session"] == process["pgrp"] and
                    process["tty"] != 0 and process["foreground"] == process["pgrp"],
                    "Shell is not sleeping in its foreground controlling terminal")
            parent, seen = process["ppid"], {pid}
            while parent not in t3_pids:
                require(parent in inventory and parent not in seen and
                        inventory[parent]["uids"] == (2000,) * 4, "Shell is not a T3 descendant")
                seen.add(parent)
                parent = inventory[parent]["ppid"]
            require(not any(item["ppid"] == pid for item in inventory.values()),
                    "Interactive shell has children or stopped/background jobs")
            require(not (directory / "task" / str(pid) / "children").read_text().strip(),
                    "Interactive shell has children or stopped/background jobs")
            executable = self.interactive_shell(pid)
            syscall = (directory / "syscall").read_text().strip()
            parts = syscall.split()
            read_number = {"x86_64": 0, "aarch64": 63}.get(self.machine)
            require(read_number is not None and len(parts) == 9,
                    "Native terminal adapter required: no proven blocking stdin syscall")
            channel = (directory / "wchan").read_text().strip()
            polling = self.machine == "x86_64" and int(parts[0], 0) == 270
            if polling:
                require(int(parts[1], 0) == 1 and int(parts[2], 0) > 0 and
                        all(int(parts[index], 0) == 0 for index in (3, 4, 5)),
                        "Native terminal adapter required: pselect is not an infinite stdin-only wait")
                require(self.stdin_fd_set(pid, int(parts[2], 0)) == 1 and
                        (channel == "do_select" or channel == "get_signal" and self.frozen(process)),
                        "Native terminal adapter required: no proven sleeping stdin-only pselect")
            else:
                require(int(parts[0], 0) == read_number and int(parts[1], 0) == 0 and int(parts[3], 0) > 0,
                        "Native terminal adapter required: no proven blocking read(0) syscall")
                require(channel in ("n_tty_read", "wait_woken"),
                        "Native terminal adapter required: no proven sleeping PTY read")
            tty = self.controlling_pty(process)
            require(self.process(pid) == process and self.executable(pid) == executable and
                    (directory / "syscall").read_text().strip() == syscall and self.tty(pid) == tty and
                    not (directory / "task" / str(pid) / "children").read_text().strip(),
                    "Terminal evidence changed during inspection")
            if polling:
                require(self.stdin_fd_set(pid, int(parts[2], 0)) == 1 and
                        (directory / "wchan").read_text().strip() == channel and
                        (channel != "get_signal" or self.frozen(process)),
                        "Terminal stdin wait evidence changed during inspection")
        except (OSError, ValueError, UnicodeError) as error:
            raise Blocked("Cannot prove idle terminal from kernel evidence") from error

    def stdin_fd_set(self, pid, address):
        with (self.root / str(pid) / "mem").open("rb", buffering=0) as memory:
            mask = os.pread(memory.fileno(), 8, address)
        require(len(mask) == 8, "Native terminal adapter required: unreadable stdin fd set")
        return int.from_bytes(mask, "little")

    def frozen(self, process):
        group = process["cgroup"]
        require(group.startswith("0::/municodework.slice/") and
                ".." not in Path(group.removeprefix("0::")).parts,
                "Unknown terminal freezer cgroup")
        return "frozen 1" in (Path("/sys/fs/cgroup" + group.removeprefix("0::")) /
                              "cgroup.events").read_text().splitlines()

    def t3_relay_client(self, process, inventory, t3_pids):
        executable = self.executable(process["pid"])
        if executable["path"] != T3_RELAY_CLIENT:
            return False
        directory = self.root / str(process["pid"])
        require(process["ppid"] in t3_pids and process["uids"] == (2000,) * 4 and
                process["tty"] == 0 and process["state"] in ("R", "S") and
                process["cgroup"] == inventory[process["ppid"]]["cgroup"] ==
                "0::/municodework.slice/municode-t3.service",
                "Pinned T3 relay has an unknown process identity")
        require(executable["uid"] == 0 and not executable["mode"] & 0o022,
                "Pinned T3 relay is not root-owned immutable code")
        Linux.verify_unit_file(T3_RELAY_CLIENT)
        with Path(T3_RELAY_CLIENT).open("rb") as binary:
            require(hashlib.file_digest(binary, "sha256").hexdigest() == installed_t3()["relayClient"]["sha256"],
                    "Pinned T3 relay digest mismatch")
        argv = (directory / "cmdline").read_bytes().split(b"\0")
        expected = [os.fsencode(T3_RELAY_CLIENT), b"tunnel", b"--no-autoupdate",
                    b"--loglevel", b"info", b"--output", b"default", b"--metrics", b"127.0.0.1:0"]
        require(argv in (expected + [b"run", b""],
                         expected + [b"--protocol", b"http2", b"run", b""]) and
                not any(p["ppid"] == process["pid"] for p in inventory.values()) and
                not (directory / "task" / str(process["pid"]) / "children").read_text().strip(),
                "Pinned T3 relay has unsupported arguments or unregistered children")
        environment = {entry.split(b"=", 1)[0] for entry in
                       (directory / "environ").read_bytes().split(b"\0") if entry}
        require(b"TUNNEL_TOKEN" in environment and
                not environment.intersection({b"LD_PRELOAD", b"LD_LIBRARY_PATH", b"LD_AUDIT",
                                              b"GLIBC_TUNABLES"}),
                "Pinned T3 relay has an unsafe environment")
        return True

    def t3_resource_monitor(self, process, inventory, t3_pids):
        executable = self.executable(process["pid"])
        executable_path = Path(executable["path"])
        if not executable_path.is_relative_to(T3_ROOT) or executable_path.name != "t3-resource-monitor":
            return False
        monitor = installed_t3()["resourceMonitor"]
        monitor_path = T3_ROOT / monitor["path"]
        if executable_path != monitor_path:
            return False
        directory = self.root / str(process["pid"])
        require(process["ppid"] in t3_pids and process["uids"] == (2000,) * 4 and
                process["tty"] == 0 and process["threads"] in (1, 2) and process["state"] in ("R", "S") and
                process["cgroup"] == inventory[process["ppid"]]["cgroup"] ==
                "0::/municodework.slice/municode-t3.service",
                "Pinned T3 telemetry helper has an unknown process identity")
        require(executable["uid"] == 0 and not executable["mode"] & 0o022,
                "Pinned T3 telemetry helper is not root-owned immutable code")
        Linux.verify_unit_file(str(monitor_path))
        with monitor_path.open("rb") as binary:
            require(hashlib.file_digest(binary, "sha256").hexdigest() == monitor["sha256"],
                    "Pinned T3 telemetry helper digest mismatch")
        require((directory / "cmdline").read_bytes() == os.fsencode(monitor_path) + b"\0" and
                not any(p["ppid"] == process["pid"] for p in inventory.values()) and
                not (directory / "task" / str(process["pid"]) / "children").read_text().strip(),
                "Pinned T3 telemetry helper has arguments or unregistered children")
        environment = {entry.split(b"=", 1)[0] for entry in
                       (directory / "environ").read_bytes().split(b"\0") if entry}
        require(not environment.intersection({b"LD_PRELOAD", b"LD_LIBRARY_PATH", b"LD_AUDIT",
                                              b"GLIBC_TUNABLES"}),
                "Pinned T3 telemetry helper has unsafe loader environment")
        pipes = [os.readlink(directory / "fd" / str(fd)) for fd in (0, 1)]
        require(pipes[0] != pipes[1] and all(re.fullmatch(r"(?:pipe|socket):\[[0-9]+\]", p) for p in pipes),
                "Pinned T3 telemetry helper lacks its supervised stdio pipes")
        return True


def t3_idle_database(path, expected_sequence):
    """Pinned v0.1.9 committed-state proof, never an invented T3 drain endpoint."""
    require(expected_sequence is None or type(expected_sequence) is int and expected_sequence >= 0,
            "Actual authenticated T3 snapshot sequence is required")
    path = Path(path)
    require(path.is_file() and not path.is_symlink(), "Pinned T3 state database is unavailable")
    terminal = {
        "runs": {"completed", "interrupted", "failed", "cancelled", "rolled_back"},
        "run_attempts": {"completed", "interrupted", "failed", "cancelled", "superseded"},
        "nodes": {"idle", "completed", "interrupted", "failed", "cancelled", "rolled_back"},
        "runtime_requests": {"resolved", "expired", "cancelled"},
        "provider_sessions": {"ready", "stopped", "error"},
        "provider_threads": {"not_loaded", "idle", "archived", "closed", "error"},
        "provider_turns": {"completed", "interrupted", "failed", "cancelled"},
        "turn_items": {"idle", "completed", "interrupted", "failed", "cancelled"},
        "subagents": {"idle", "completed", "interrupted", "failed", "cancelled"},
    }
    tables = {"orchestration_v2_projection_" + name: statuses for name, statuses in terminal.items()}
    tables["orchestration_v2_effect_outbox"] = {"succeeded", "failed", "cancelled"}
    connection = None
    try:
        connection = sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True,
                                     isolation_level=None, timeout=1)
        connection.execute("PRAGMA query_only=ON")
        connection.execute("PRAGMA trusted_schema=OFF")
        connection.execute("BEGIN")
        required = {**{name: {"thread_id": "TEXT", "status": "TEXT"} for name in tables},
                    "orchestration_events": {"sequence": "INTEGER", "application_event_version": "INTEGER",
                                             "aggregate_kind": "TEXT"},
                    "orchestration_v2_projection_metadata": {"projection_name": "TEXT",
                                                              "schema_version": "INTEGER",
                                                              "last_sequence": "INTEGER"}}
        for name, columns in required.items():
            require(connection.execute("SELECT type FROM sqlite_master WHERE name=?", (name,)).fetchone()
                    == ("table",), "Unknown pinned T3 database schema")
            actual = {row[1]: row[2].upper() for row in connection.execute("PRAGMA table_info(" + name + ")")}
            require(all(actual.get(key) == value for key, value in columns.items()),
                    "Unknown pinned T3 database columns/types")
        thread_sequence, global_sequence, application_sequence = connection.execute(
            "SELECT COALESCE(MAX(CASE WHEN application_event_version=2 AND aggregate_kind='thread' "
            "THEN sequence END),0),"
            "COALESCE(MAX(CASE WHEN application_event_version=2 THEN sequence END),0),"
            "COALESCE(MAX(CASE WHEN aggregate_kind='project' OR "
            "(application_event_version=2 AND aggregate_kind='thread') THEN sequence END),0) "
            "FROM orchestration_events"
        ).fetchone()
        require(expected_sequence is None or application_sequence == expected_sequence,
                "T3 application state changed after the HTTP idle snapshot")
        metadata = connection.execute(
            "SELECT schema_version,last_sequence FROM orchestration_v2_projection_metadata "
            "WHERE projection_name='thread-projections'").fetchall()
        empty_bootstrap = False
        if metadata == [(1, 0)] and thread_sequence == 0:
            # Project writes do not advance the pinned Foundation thread projection.
            projections = [name for name, in connection.execute(
                "SELECT name FROM sqlite_master WHERE type='table' "
                "AND name GLOB 'orchestration_v2_projection_*'") if
                name != "orchestration_v2_projection_metadata"]
            require(all(re.fullmatch(r"orchestration_v2_projection_[a-z_]+", name)
                        for name in projections), "Unknown pinned T3 projection table")
            empty_bootstrap = (
                connection.execute("SELECT COUNT(*) FROM orchestration_events "
                                   "WHERE aggregate_kind IS NULL OR aggregate_kind!='project'").fetchone() == (0,) and
                connection.execute("SELECT COUNT(*) FROM orchestration_v2_effect_outbox").fetchone() == (0,) and
                all(connection.execute("SELECT COUNT(*) FROM " + name).fetchone() == (0,)
                    for name in projections))
        require(metadata == [(2, thread_sequence)] or empty_bootstrap,
                "Pinned T3 thread projection is unknown or not caught up to the V2 thread cursor")
        counts = {}
        for table, allowed in tables.items():
            count = 0
            for thread_id, status in connection.execute("SELECT thread_id,status FROM " + table):
                require(status in allowed, "T3 has active/pending work or an unknown status in " + table)
                count += 1
            counts[table] = count
        return dict(type="T3CommittedIdle", sourceCommit="24e77473ecf41bc1f7142529c7911c1c1aae1d76",
                    schemaVersion=metadata[0][0], emptyBootstrap=empty_bootstrap,
                    threadSequence=thread_sequence, globalV2Sequence=global_sequence,
                    applicationSequence=application_sequence,
                    projectionName="thread-projections", rowsChecked=counts)
    except sqlite3.Error as error:
        raise Blocked("Pinned T3 read-only state inspection failed; keep compute running") from error
    finally:
        if connection:
            connection.close()


RESOURCE_SAMPLE_SECONDS = 30
RESOURCE_PROBE_SECONDS = 2
FS_HELPER = "/opt/municode-workspace/disk_usage.py"
SCRATCH_HELPER = "/opt/municode-workspace/scratch_mounts.py"
SCRATCH_UNITS = ("municode-scratch-watch.service", "municode-scratch-mounts.service")
FS_JOB_PATTERN = r"[A-Za-z0-9_-]{8,128}"
FS_JOB_RETENTION_SECONDS = 24 * 3600
FS_OUTPUT_LIMIT = 320 * 1024
FS_DELETE_ROOTS = ("repos", "home", "artifacts")
# Storage tiers (#202): caches, temporary files and build outputs live on the VM's local disk.
SCRATCH_ROOT = "/var/lib/municode-scratch"
# Storage layout 2: checkouts live on the VM disk and are bind-mounted at /workspace/repos.
LOCAL_ROOT = "/var/lib/municode-local"
SYSTEM_DISK_ROOT = "/var/lib/workspaces-local"
RETAINED_ROOT = "/var/lib/municode/retained"
LOCAL_FILESYSTEMS = ("ext4", "xfs", "btrfs")
LAYOUT_MARKER = ".workspaces-layout.json"
CHECKPOINT_STORE = ".workspaces-checkpoints"
# Migration of a layout 1 volume: a root-only journal, the lineage of the old tree (it must stay on
# the volume, next to the tree) and the old tree, moved aside after cutover until it is deleted.
MIGRATION_JOURNAL = ".workspaces-layout-migration.json"
MIGRATION_LINEAGE = ".workspaces-layout-migration.lineage.json"
MIGRATION_OLD = ".workspaces-layout-migration-old"
MIGRATION_OPERATION = "storage-layout-2-migration"
SCRATCH_TRASH = ".municode-scratch-trash"
# Periodic checkpoints: the timer fires every minute; a save starts once the interval passed
# since the last attempt. Freshness turns Stale after CHECKPOINT_STALE_FACTOR intervals.
CHECKPOINT_UNIT = "municode-repos-checkpoint.service"
CHECKPOINT_INTERVAL_SECONDS = 300
CHECKPOINT_STALE_FACTOR = 3
SCRATCH_ENV = "/opt/municode-workspace/scratch.env"


def _unescape_mount(value):
    return re.sub(r"\\([0-7]{3})", lambda match: chr(int(match.group(1), 8)), value)


def mount_entries():
    """Read an unambiguous Linux mount table, including same-filesystem binds."""
    try:
        lines = Path("/proc/self/mountinfo").read_text().splitlines()
    except OSError as error:
        raise Blocked("Cannot inspect mount table") from error
    require(lines, "Cannot inspect mount table")
    entries = []
    mount_ids = set()
    for line in lines:
        fields = line.split()
        require(len(fields) >= 10 and fields[0].isdigit() and fields[1].isdigit() and
                re.fullmatch(r"\d+:\d+", fields[2]) and "-" in fields[6:] and
                fields.index("-", 6) + 4 == len(fields) and fields[0] not in mount_ids and
                (("rw" in fields[5].split(",")) != ("ro" in fields[5].split(","))) and
                fields[3].startswith("/") and fields[4].startswith("/") and
                not re.search(r"\\(?![0-7]{3})", fields[3] + fields[4]),
                "Invalid mount table")
        mount_ids.add(fields[0])
        entries.append((fields[2], _unescape_mount(fields[3]), _unescape_mount(fields[4]), fields[5]))
    return entries


def exact_mount(path, entries=None):
    entries = mount_entries() if entries is None else entries
    matches = [entry for entry in entries if entry[2] == str(path)]
    require(len(matches) <= 1, "Ambiguous stacked mount")
    return matches[0] if matches else None


def rollback_bind(path, backing):
    if exact_mount(path) is None:
        return
    require(not path.is_symlink(), "Unsafe bind mount rollback")
    live, source = path.stat(), backing.stat()
    require((live.st_dev, live.st_ino) == (source.st_dev, source.st_ino),
            "Bind mount changed during rollback")
    run(["umount", str(path)], timeout=30)
    require(exact_mount(path) is None, "Bind mount did not detach")


class ResourceSampler:
    """Cached, read-only CPU/memory/filesystem sampling for status. Never sleeps or walks directories.

    The cache lives in the long-running control service, so a status request reuses one sample for
    up to RESOURCE_SAMPLE_SECONDS and CPU utilization comes from the delta between two samples.
    """
    def __init__(self, proc=Path("/proc"), monotonic=time.monotonic, wall=time.time, statvfs=os.statvfs,
                 stat_path=os.stat, probe_seconds=RESOURCE_PROBE_SECONDS, scratch=SCRATCH_ROOT):
        self.proc = Path(proc)
        self.scratch = scratch
        self.monotonic = monotonic
        self.wall = wall
        self.statvfs = statvfs
        self.stat_path = stat_path
        self.probe_seconds = probe_seconds
        self.cached = None
        self.cached_at = None
        self.cpu_baseline = None
        self.probe = None

    def invalidate(self):
        self.cached = None

    def sample(self, config):
        identity = (config["vmId"], config["generation"])
        now = self.monotonic()
        if self.cached and self.cached[0] == identity and now - self.cached_at < RESOURCE_SAMPLE_SECONDS:
            return self.cached[1]
        unavailable = {}
        boot_id = self._read_boot_id()
        if boot_id is None:
            unavailable["bootId"] = "unreadable"
        cpu = self._cpu(now, boot_id, unavailable)
        memory = self._memory(unavailable)
        filesystems = self._filesystems(config["workspace"], unavailable)
        result = dict(schemaVersion=1, vmId=config["vmId"], generation=config["generation"],
                      observedAt=self.wall(), bootId=boot_id, cpu=cpu, memory=memory,
                      filesystems=filesystems, unavailable=unavailable)
        self.cached, self.cached_at = (identity, result), now
        return result

    def _read_boot_id(self):
        try:
            value = (self.proc / "sys/kernel/random/boot_id").read_text().strip()
            return value if re.fullmatch(r"[0-9a-f-]{36}", value) else None
        except OSError:
            return None

    def _cpu(self, now, boot_id, unavailable):
        try:
            lines = (self.proc / "stat").read_text().splitlines()
            fields = [int(value) for value in lines[0].split()[1:]]
            count = sum(1 for line in lines if re.match(r"cpu\d+\s", line))
            require(lines[0].startswith("cpu ") and len(fields) >= 4 and count > 0, "Unexpected /proc/stat")
        except (OSError, ValueError, IndexError, Blocked):
            unavailable["cpu"] = "unreadable"
            self.cpu_baseline = None
            return None
        # guest and guest_nice are already included in user and nice.
        busy_fields = fields[:8]
        idle = busy_fields[3] + (busy_fields[4] if len(busy_fields) > 4 else 0)
        total = sum(busy_fields)
        previous, self.cpu_baseline = self.cpu_baseline, (boot_id, count, total, idle, now)
        result = dict(logicalCount=count, utilizationPercent=None, windowSeconds=None)
        if previous is None:
            unavailable["cpu.utilizationPercent"] = "warming_up"
        elif previous[0] != boot_id or previous[1] != count or total < previous[2] or idle < previous[3]:
            unavailable["cpu.utilizationPercent"] = "counters_reset"
        elif total == previous[2] or now <= previous[4]:
            unavailable["cpu.utilizationPercent"] = "no_elapsed_time"
        else:
            busy = (total - previous[2]) - (idle - previous[3])
            result["utilizationPercent"] = round(max(0.0, min(100.0, 100.0 * busy / (total - previous[2]))), 1)
            result["windowSeconds"] = round(now - previous[4], 1)
        return result

    def _memory(self, unavailable):
        try:
            values = {}
            for line in (self.proc / "meminfo").read_text().splitlines():
                key, _, rest = line.partition(":")
                if key in ("MemTotal", "MemAvailable"):
                    number, unit = rest.split()
                    require(unit == "kB", "Unexpected meminfo unit")
                    values[key] = int(number) * 1024
            require("MemTotal" in values and "MemAvailable" in values, "Incomplete meminfo")
            return dict(totalBytes=values["MemTotal"], availableBytes=values["MemAvailable"])
        except (OSError, ValueError, Blocked):
            unavailable["memory"] = "unreadable"
            return None

    def _filesystems(self, workspace, unavailable):
        if self.probe is not None and self.probe.is_alive():
            # A hung statvfs stays isolated in its daemon thread; never start a second one.
            unavailable["filesystems"] = "probe_pending"
            return []
        box = {}

        def probe():
            try:
                box["value"] = self._probe_filesystems(workspace)
            except Exception as error:  # Reported as a bounded reason, never as status failure.
                box["error"] = error
        self.probe = threading.Thread(target=probe, name="resource-probe", daemon=True)
        self.probe.start()
        self.probe.join(self.probe_seconds)
        if self.probe.is_alive():
            unavailable["filesystems"] = "probe_timeout"
            return []
        if "error" in box:
            unavailable["filesystems"] = "unreadable"
            return []
        filesystems, reasons = box["value"]
        unavailable.update(reasons)
        return filesystems

    def _mount_table(self):
        rows = []
        for line in (self.proc / "self/mountinfo").read_text().splitlines():
            fields = line.split(" ")
            if len(fields) > 4:
                rows.append((fields[2], _unescape_mount(fields[3]), _unescape_mount(fields[4])))
        return rows

    def _probe_filesystems(self, workspace):
        workspace = os.path.normpath(workspace)
        try:
            rows = self._mount_table()
        except OSError:
            rows = None
        filesystems, unavailable = {}, {}
        for path, role in (("/", "system"), (workspace, "workspace"), (self.scratch, "scratch")):
            try:
                device = self.stat_path(path).st_dev
            except OSError:
                if role != "scratch":
                    raise
                unavailable["filesystems.scratch"] = "unreadable"
                continue
            if device in filesystems:
                item = filesystems[device]
                if role != "scratch":
                    item["paths"].append(path)
                item["roles"].append(role)
                continue
            if role == "scratch":
                # The legacy control-plane contract accepts only "/" and the workspace as paths.
                unavailable["filesystems.scratch"] = "separate_device"
                continue
            info = self.statvfs(path)
            size = info.f_frsize or info.f_bsize
            filesystems[device] = dict(paths=[path], roles=[role], totalBytes=info.f_blocks * size,
                                       freeBytes=info.f_bfree * size, availableBytes=info.f_bavail * size,
                                       inodesTotal=info.f_files or None,
                                       inodesAvailable=info.f_favail if info.f_files else None)
        nested = scratch = None
        if rows is not None:
            inside = {point for _, _, point in rows
                      if point != workspace and point.startswith(workspace.rstrip("/") + "/")}
            scratch = len(inside & scratch_bind_mounts(rows, self.scratch))
            nested = len(inside) - scratch
        for item in filesystems.values():
            owns = workspace in item["paths"]
            item["nestedMountsExcluded"] = nested if owns else 0
            item["scratchBindMounts"] = scratch if owns else 0
        return list(filesystems.values()), unavailable


def scratch_bind_mounts(rows, scratch=SCRATCH_ROOT):
    """Mountpoints whose source lies below the scratch repos directory (bind-mounted build outputs).

    rows are (major:minor, root within the filesystem, mountpoint) from /proc/self/mountinfo.
    """
    source = scratch.rstrip("/") + "/repos"
    best = None
    for device, root, point in rows:
        if (source == point or source.startswith(point.rstrip("/") + "/")) and \
                (best is None or len(point) >= len(best[2])):
            best = (device, root, point)
    if best is None:
        return set()
    prefix = os.path.normpath(best[1].rstrip("/") + "/" + source[len(best[2].rstrip("/")):].lstrip("/"))
    return {point for device, root, point in rows
            if device == best[0] and (root == prefix or root.startswith(prefix.rstrip("/") + "/")) and
            point != scratch and not point.startswith(scratch.rstrip("/") + "/")}


RESOURCES = ResourceSampler()


class Linux:
    """Privileged adapter. Tests inject a fake; no default test can mount/kill anything."""
    def __init__(self, config, processes=None):
        self.config = config
        self.workspace = Path(config["workspace"])
        self.processes = processes or Procfs()

    @staticmethod
    def volume_device(claim):
        device = Path(claim["device"])
        require(device.parent == Path("/dev/disk/by-id"), "Stable provider device path required")
        require(device.name == claim["providerDeviceId"], "Provider volume/device identity mismatch")
        return device

    def probe_volume(self, claim):
        device = self.volume_device(claim)
        require(stat.S_ISBLK(device.stat().st_mode), "Expected block device unavailable")
        require(run(["blkid", "-s", "TYPE", "-o", "value", str(device)]) == "ext4",
                "Only existing ext4 is accepted; runtime never formats")
        require(run(["blkid", "-s", "UUID", "-o", "value", str(device)]) == claim["filesystemUuid"],
                "Filesystem UUID mismatch")
        return str(device.resolve())

    def mounted_source(self):
        return self.mount_source(self.workspace)

    @staticmethod
    def mount_source(path):
        if exact_mount(path) is None:
            return None
        result = subprocess.run(["findmnt", "-rn", "-M", str(path), "-o", "SOURCE,FSTYPE"],
                                capture_output=True, text=True, timeout=5)
        fields = result.stdout.split()
        require(result.returncode == 0 and len(fields) == 2, "Cannot inspect mount")
        source, fs = fields
        require(fs == "ext4", "Unexpected mount filesystem")
        return str(Path(source).resolve())

    @staticmethod
    def _mount_table():
        return [entry[:3] for entry in mount_entries()]

    def verify_workspace_mount(self):
        if self.local_only():
            self.verify_local_mount(writable=True)
            return
        if self.local_layout():
            self.verify_local_mount(writable=True)
            self.verify_repos_mount()
            return
        claim = self.config["volume"]
        source = self.mounted_source()
        require(source is not None, "Retained volume is not mounted")
        require(source == str(self.volume_device(claim).resolve(strict=True)), "Unexpected mount device")
        self.verify_owner(claim)

    def local_layout(self):
        return self.config.get("storageLayout") == 2

    def local_only(self):
        return self.config.get("storageLayout") == 3

    def system_disk_root(self):
        root = Path(SYSTEM_DISK_ROOT)
        require(self.config.get("localReposRoot", str(root / "repos")) == str(root / "repos"),
                "Unexpected local repository root")
        require(root.resolve() == root and not root.is_symlink(), "Unsafe local workspace directory")
        root.mkdir(mode=0o755, parents=True, exist_ok=True)
        info = root.lstat()
        require(stat.S_ISDIR(info.st_mode) and info.st_uid == 0 and not info.st_mode & 0o022,
                "Unsafe local workspace directory")
        require(info.st_dev == os.stat("/").st_dev, "Local workspace must use the system disk")
        require(run(["findmnt", "-rn", "-T", str(root), "-o", "FSTYPE"], timeout=5) in LOCAL_FILESYSTEMS,
                "Unsupported local workspace filesystem")
        return root

    def local_marker(self, root, create=False):
        path = root / LAYOUT_MARKER
        expected = dict(schemaVersion=1, storageLayout=self.config["storageLayout"], vmId=self.config["vmId"],
                        generation=self.config["generation"], kind="primary")
        if os.path.lexists(path):
            info = path.lstat()
            require(stat.S_ISREG(info.st_mode) and info.st_uid == 0 and not info.st_mode & 0o077,
                    "Unsafe local workspace marker")
            require(json.loads(path.read_text()) == expected,
                    "Local workspace belongs to another generation or layout")
        else:
            require(create and not any(root.iterdir()), "Unclaimed local workspace data")
            atomic_json(path, expected)

    def has_local_mount(self):
        return exact_mount(self.workspace) is not None

    def verify_local_mount(self, writable=None):
        root = self.system_disk_root()
        self.local_marker(root)
        entries = mount_entries()
        workspace_mount = exact_mount(self.workspace, entries)
        require(not self.workspace.is_symlink() and workspace_mount is not None,
                "Local workspace bind mount is missing")
        live, backing = self.workspace.stat(), root.stat()
        require((live.st_dev, live.st_ino) == (backing.st_dev, backing.st_ino),
                "Local workspace mount is not the system-disk tree")
        options = workspace_mount[3].split(",")
        require((writable is None or ("rw" if writable else "ro") in options) and
                "nodev" in options and "nosuid" in options, "Local workspace mount options are unsafe")
        # A nested mount could redirect any writer away from the system disk.
        prefix = str(self.workspace).rstrip("/") + "/"
        targets = [entry[2] for entry in entries if entry[2] == str(self.workspace) or
                   entry[2].startswith(prefix)]
        require(len(targets) == len(set(targets)), "Ambiguous stacked mount")
        expected = {str(self.workspace)}
        if self.local_layout() and exact_mount(self.workspace / "repos", entries):
            expected.add(str(self.workspace / "repos"))
        expected |= {point for point in scratch_bind_mounts([entry[:3] for entry in entries], SCRATCH_ROOT)
                     if point.startswith(prefix)}
        require(set(targets) == expected, "Local workspace has unexpected nested mounts")

    def mount_local(self, create=False, readonly=False):
        root = self.system_disk_root()
        self.local_marker(root, create=create)
        require(not self.workspace.is_symlink(), "Workspace layout symlink")
        if not self.has_local_mount():
            self.workspace.mkdir(mode=0o755, parents=True, exist_ok=True)
            require(not any(self.workspace.iterdir()), "Refuse to hide existing workspace data")
            run(["mount", "--bind", str(root), str(self.workspace)])
            try:
                run(["mount", "-o", "remount,bind,nodev,nosuid," + ("ro" if readonly else "rw"),
                     str(self.workspace)])
                self.verify_local_mount(writable=not readonly)
            except (Blocked, OSError, ValueError, subprocess.SubprocessError):
                rollback_bind(self.workspace, root)
                raise
        self.verify_local_mount(writable=None if readonly else True)
        if readonly:
            self.readonly()

    def repos_binding(self):
        claim = self.config["volume"]
        return dict(workspaceId=claim["owner"]["workspaceId"], providerVolumeId=claim["providerVolumeId"],
                    filesystemUuid=claim["filesystemUuid"], vmId=self.config["vmId"],
                    generation=self.config["generation"], writerGeneration=self.config["generation"])

    def verify_repos_mount(self, writable=True):
        mountpoint = self.workspace / "repos"
        mount = exact_mount(mountpoint)
        require(mount is not None and not mountpoint.is_symlink(), "Checkout mount is missing")
        live = os.stat(mountpoint, follow_symlinks=False)
        local = os.stat(Path(LOCAL_ROOT) / "repos", follow_symlinks=False)
        require((live.st_dev, live.st_ino) == (local.st_dev, local.st_ino) and
                live.st_dev == os.stat(self.workspace).st_dev,
                "Checkout mount is not on the VPS system disk")
        options = mount[3].split(",")
        require((writable is None or ("rw" if writable else "ro") in options) and
                "nodev" in options and "nosuid" in options,
                "Checkout mount options are unsafe")

    def local_root(self):
        """The VM-disk directory holding the live checkout tree and its lineage; root-only."""
        root = Path(LOCAL_ROOT)
        root.mkdir(mode=0o700, parents=True, exist_ok=True)
        info = os.lstat(root)
        require(stat.S_ISDIR(info.st_mode) and info.st_uid == os.geteuid(), "Unsafe local checkout directory")
        os.chmod(root, 0o700)
        require(info.st_dev == os.stat(self.workspace).st_dev,
                "Local checkouts must use the VPS system disk")
        require(run(["findmnt", "-rn", "-T", str(root), "-o", "FSTYPE"], timeout=5) in LOCAL_FILESYSTEMS,
                "Unsupported local checkout filesystem")
        return root

    def layout_marker(self, create=False, initial_checkpoint=None):
        """Binds the retained volume to layout 2 without putting workspace data on it."""
        path = Path(RETAINED_ROOT) / LAYOUT_MARKER
        claim = self.config["volume"]
        expected = dict(schemaVersion=1, storageLayout=2, workspaceId=claim["owner"]["workspaceId"],
                        providerVolumeId=claim["providerVolumeId"], filesystemUuid=claim["filesystemUuid"])
        if os.path.lexists(path):
            info = path.lstat()
            require(stat.S_ISREG(info.st_mode) and info.st_uid == os.geteuid() and not info.st_mode & 0o077,
                    "Unsafe storage layout marker")
            try:
                value = json.loads(path.read_text())
            except ValueError as error:
                raise Blocked("Storage layout marker is corrupt") from error
            require(isinstance(value, dict) and set(value) == set(expected) | {"initialCheckpoint"} and
                    all(value[key] == expected[key] for key in expected),
                    "Storage layout marker belongs to another volume or layout")
            return value
        require(create, "Checkout storage requires bootstrap")
        value = dict(expected, initialCheckpoint=initial_checkpoint)
        atomic_json(path, value)
        return value

    def ensure_checkpoint_layout(self):
        self.verify_retained_mount()
        marker_path = Path(RETAINED_ROOT) / LAYOUT_MARKER
        if os.path.lexists(marker_path):
            return self.layout_marker()
        store = Path(RETAINED_ROOT) / CHECKPOINT_STORE
        require(not os.path.lexists(store) or
                (store.is_dir() and not store.is_symlink() and not any(store.iterdir())),
                "Checkpoint store exists without its layout marker")
        return self.layout_marker(create=True)

    def has_verified_local_checkout(self, root, checkpoints):
        repository_root = root / "repos"
        try:
            info = repository_root.lstat()
        except FileNotFoundError:
            return False
        require(stat.S_ISDIR(info.st_mode), "Unsafe local checkout directory")
        try:
            lineage = checkpoints.read_lineage(str(root / "repos.lineage.json"))
        except checkpoints.Failed as error:
            raise Blocked("Local checkout lineage cannot be verified") from error
        if lineage is None:
            return False
        require(checkpoints.same_volume(lineage, self.repos_binding()) and
                (lineage["device"], lineage["rootIno"]) == (info.st_dev, info.st_ino),
                "Local checkout lineage does not match the retained volume")
        return True

    def record_initial_checkpoint(self, checkpoint_id):
        marker = self.layout_marker()
        if marker["initialCheckpoint"] is None:
            atomic_json(Path(RETAINED_ROOT) / LAYOUT_MARKER,
                        dict(marker, initialCheckpoint=checkpoint_id))

    def attach_repos(self, restore=True, readonly=False):
        """Restore or keep the VM-disk checkout tree, then mount it at /workspace/repos.

        Runs before T3 or any job can write. restore=False (boot-time service recovery) only
        reattaches an existing tree whose lineage matches the current checkpoint. If the optional
        retained volume is unavailable, the local tree remains mounted and usable without writing
        to the unmounted volume's mountpoint."""
        mountpoint = self.workspace / "repos"
        import repo_checkpoint as checkpoints
        if exact_mount(mountpoint):
            self.verify_repos_mount(writable=not readonly)
            root = self.local_root()
            if self.has_verified_local_checkout(root, checkpoints):
                return dict(action="attached")
            repository_root = root / "repos"
            require(not any(repository_root.iterdir()),
                    "Unverified mounted checkout contains data; refusing to replace it")
            require(restore and self.retained_is_verified(),
                    "Empty checkout must wait for retained checkpoint restore")
            run(["umount", str(mountpoint)], timeout=30)
            require(not exact_mount(mountpoint), "Empty checkout mount did not detach")
            require(not any(mountpoint.iterdir()), "Checkout mountpoint contains hidden data")
            repository_root.rmdir()
        require(mountpoint.is_dir() and not mountpoint.is_symlink() and not any(mountpoint.iterdir()),
                "Checkout mountpoint contains hidden data or is unsafe")
        root = self.local_root()
        if not self.retained_is_verified():
            repository_root = root / "repos"
            require(self.has_verified_local_checkout(root, checkpoints),
                    "Retained checkpoint volume is unavailable and no verified local checkout exists")
            run(["mount", "--bind", str(repository_root), str(mountpoint)])
            try:
                run(["mount", "-o", "remount,bind,nodev,nosuid," + ("ro" if readonly else "rw"),
                     str(mountpoint)])
                self.verify_repos_mount(writable=not readonly)
            except (Blocked, OSError):
                rollback_bind(mountpoint, repository_root)
                raise
            return dict(action="checkpoint_unavailable")
        store = Path(RETAINED_ROOT) / CHECKPOINT_STORE
        marker_path = Path(RETAINED_ROOT) / LAYOUT_MARKER
        if os.path.lexists(marker_path):
            marker = self.layout_marker()
        else:
            require(restore, "Checkout storage requires bootstrap")
            require(not os.path.lexists(store) or (store.is_dir() and not store.is_symlink() and
                                                   not any(store.iterdir())),
                    "Checkpoint store exists without a storage layout marker")
            require(not any(mountpoint.iterdir()), "Existing repository data requires migration")
            marker = self.layout_marker(create=True)
        try:
            result = checkpoints.prepare_tree(
                str(store), str(root), "repos", self.repos_binding(), str(root / "repos.lineage.json"),
                allow_empty=restore and marker["initialCheckpoint"] is None, restore_missing=restore,
                uid=self.config["uid"], gid=self.config["gid"])
        except (checkpoints.Failed, checkpoints.Deferred) as error:
            raise Blocked("Checkout storage unavailable: " + error.reason) from error
        if marker["initialCheckpoint"] is None:
            atomic_json(Path(RETAINED_ROOT) / LAYOUT_MARKER,
                        dict(marker, initialCheckpoint=result["checkpointId"]))
        run(["mount", "--bind", str(root / "repos"), str(mountpoint)])
        try:
            run(["mount", "-o", "remount,bind,nodev,nosuid," + ("ro" if readonly else "rw"), str(mountpoint)])
            self.verify_repos_mount(writable=not readonly)
        except (Blocked, OSError):
            rollback_bind(mountpoint, root / "repos")
            raise
        return result

    def migration_journal(self):
        path = self.workspace / MIGRATION_JOURNAL
        if not os.path.lexists(path):
            return None
        info = path.lstat()
        require(stat.S_ISREG(info.st_mode) and info.st_uid == os.geteuid() and not info.st_mode & 0o077,
                "Unsafe storage layout migration journal")
        try:
            value = json.loads(path.read_text())
        except ValueError as error:
            raise Blocked("Storage layout migration journal is corrupt") from error
        claim = self.config["volume"]
        require(isinstance(value, dict) and value.get("schemaVersion") == 1 and
                value.get("state") in ("started", "cutover", "detached") and
                value.get("workspaceId") == claim["owner"]["workspaceId"] and
                value.get("providerVolumeId") == claim["providerVolumeId"] and
                value.get("filesystemUuid") == claim["filesystemUuid"],
                "Storage layout migration journal belongs to another volume or is corrupt")
        return value

    def migrate_layout(self, requested):
        """Moves the checkouts of a layout 1 volume to the VM disk (storage layout 2).

        Runs in bootstrap after the volume is mounted and before anything can write. The old tree is
        checkpointed under a writer fence, deep-verified, restored to the VM disk and compared with
        the checkpoint. Only then is the layout marker written (cutover). Before cutover the old
        tree is never modified, and any failure, crash or a bootstrap without the request rolls back
        to layout 1. After cutover the old tree is moved aside; finish_layout_migration deletes it
        once the new checkout mount is attached. Returns the migration record, or None."""
        journal = self.migration_journal()
        marker = os.path.lexists(self.workspace / LAYOUT_MARKER)
        if journal is not None and not marker:
            # The marker is the cutover point; the journal reaches "cutover" just before it.
            require(journal["state"] in ("started", "cutover"), "Storage layout migration lost its layout marker")
            self.rollback_layout_migration()
            journal = None
        repos = self.workspace / "repos"
        if marker:
            if not self.local_layout() or journal is None or journal["state"] != "cutover":
                return journal  # An older layout refuses the marker in layout().
            # Cutover happened but the old tree was not moved aside yet. A mounted checkout tree
            # (same-VM reboot) hides it; the journal then waits for a bootstrap without the mount.
            if not exact_mount(repos):
                if not os.path.lexists(self.workspace / MIGRATION_OLD):
                    os.rename(repos, self.workspace / MIGRATION_OLD)
                journal = dict(journal, state="detached")
                atomic_json(self.workspace / MIGRATION_JOURNAL, journal)
            return journal
        if not requested or not repos.is_dir() or repos.is_symlink() or exact_mount(repos) or \
                not any(repos.iterdir()):
            return None  # Nothing to migrate: an empty volume starts layout 2 with an empty tree.
        import repo_checkpoint as checkpoints
        store = self.workspace / CHECKPOINT_STORE
        require(not os.path.lexists(store) or (store.is_dir() and not store.is_symlink() and
                                               not any(store.iterdir())),
                "Checkpoint store exists without a storage layout marker")
        root = self.local_root()
        require(not any(os.path.lexists(root / name) for name in ("repos", "repos.lineage.json")),
                "A VM-disk checkout tree already exists; refusing to migrate over it")
        started = time.monotonic()
        scratch = self.scratch_detach()
        require(not os.path.lexists(self.workspace / SCRATCH_TRASH),
                "A scratch build-output relocation is unresolved; migration waits until it is recovered")
        claim = self.config["volume"]
        journal = dict(schemaVersion=1, state="started", workspaceId=claim["owner"]["workspaceId"],
                       providerVolumeId=claim["providerVolumeId"], filesystemUuid=claim["filesystemUuid"],
                       vmId=self.config["vmId"], generation=self.config["generation"])
        atomic_json(self.workspace / MIGRATION_JOURNAL, journal)
        binding = self.repos_binding()
        try:
            saved = checkpoints.save(str(repos), str(store), binding, str(self.workspace / MIGRATION_LINEAGE),
                                     fenced=True, operation_id=MIGRATION_OPERATION, logical_root=str(repos))
            checked = time.monotonic()
            checkpoints.verify(str(store), binding, saved["checkpointId"], MIGRATION_OPERATION, deep=True)
            verified = time.monotonic()
            restored = checkpoints.restore(str(store), str(root), "repos", binding, str(root / "repos.lineage.json"),
                                           checkpoint_id=saved["checkpointId"],
                                           uid=self.config["uid"], gid=self.config["gid"])
            restored_at = time.monotonic()
            proof = checkpoints.compare_tree(str(store), str(root / "repos"), binding, saved["checkpointId"],
                                             deep=True)
            compared = time.monotonic()
        except (checkpoints.Failed, checkpoints.Deferred) as error:
            self.rollback_layout_migration()
            raise Blocked("Storage layout migration failed and was rolled back: " + error.reason) from error
        except BaseException:
            self.rollback_layout_migration()
            raise
        record = dict(checkpointId=saved["checkpointId"], manifestSha256=saved["manifestSha256"],
                      files=saved["files"], bytes=saved["bytes"], bytesWritten=saved["bytesWritten"],
                      peakStoreGrowthBytes=saved["peakStoreGrowthBytes"], omittedCount=saved["omittedCount"],
                      skippedCount=saved["skippedCount"], externalReferences=len(saved["externalReferences"]),
                      saveMs=saved["durationMs"], verifyMs=int((verified - checked) * 1000),
                      restoreMs=restored["durationMs"], restoredEntries=proof["entries"],
                      compareMs=int((compared - restored_at) * 1000),
                      scratchUnmounted=(scratch or {}).get("unmounted", 0))
        journal = dict(journal, state="cutover", migration=record)
        atomic_json(self.workspace / MIGRATION_JOURNAL, journal)
        # Cutover: from here the volume is layout 2 and the checkpoint is its only checkout source.
        self.layout_marker(create=True, initial_checkpoint=saved["checkpointId"])
        os.rename(repos, self.workspace / MIGRATION_OLD)
        journal = dict(journal, state="detached",
                       migration=dict(record, writersBlockedMs=int((time.monotonic() - started) * 1000)))
        atomic_json(self.workspace / MIGRATION_JOURNAL, journal)
        return journal

    def rollback_layout_migration(self):
        """Undo a migration that did not reach cutover. Only its own outputs are removed: a store
        without a layout marker, the migration lineage and the VM-disk tree. The old tree stays."""
        require(not os.path.lexists(self.workspace / LAYOUT_MARKER),
                "Storage layout migration already cut over; it cannot be rolled back")

        def remove(path):
            if path.is_dir() and not path.is_symlink():
                shutil.rmtree(path)
            elif os.path.lexists(path):
                path.unlink()

        remove(self.workspace / CHECKPOINT_STORE)
        remove(self.workspace / MIGRATION_LINEAGE)
        root = self.local_root()
        for name in ("repos", ".restore-staging", "repos.lineage.json"):
            remove(root / name)
        (self.workspace / MIGRATION_JOURNAL).unlink(missing_ok=True)

    def finish_layout_migration(self):
        """After the new checkout mount is attached, delete the old tree and the migration files."""
        journal = self.migration_journal()
        if journal is None or journal["state"] != "detached":
            return None
        require(os.path.lexists(self.workspace / LAYOUT_MARKER), "Storage layout migration lost its layout marker")
        old = self.workspace / MIGRATION_OLD
        if old.is_dir() and not old.is_symlink():
            shutil.rmtree(old)
        elif os.path.lexists(old):
            old.unlink()
        (self.workspace / MIGRATION_LINEAGE).unlink(missing_ok=True)
        (self.workspace / MIGRATION_JOURNAL).unlink(missing_ok=True)
        return journal.get("migration")

    def checkpoint_repos(self, operation):
        """Fenced final checkpoint of the VM-disk checkout tree into the retained volume.

        Runs as root after every writer stopped; Git classification inside the engine drops to the
        coding user in this process's cgroup, never in the frozen work slice."""
        import repo_checkpoint as checkpoints
        marker = self.ensure_checkpoint_layout()
        self.verify_repos_mount()
        root = self.local_root()
        try:
            result = checkpoints.save(str(root / "repos"), str(Path(RETAINED_ROOT) / CHECKPOINT_STORE),
                                      self.repos_binding(), str(root / "repos.lineage.json"),
                                      fenced=True, operation_id=operation)
        except (checkpoints.Failed, checkpoints.Deferred) as error:
            raise Blocked("Final checkout checkpoint failed: " + error.reason) from error
        checkpoint = dict(checkpointId=result["checkpointId"], manifestSha256=result["manifestSha256"],
                          operationId=operation, binding=result["binding"], files=result["files"],
                          bytes=result["bytes"], durationMs=result["durationMs"])
        if marker["initialCheckpoint"] is None:
            self.record_initial_checkpoint(checkpoint["checkpointId"])
        self.verify_checkpoint(checkpoint, operation)
        return checkpoint

    def checkpoint_status(self):
        import repo_checkpoint as checkpoints
        if not self.retained_is_verified():
            return dict(state="unavailable", reason="Retained checkpoint volume is not mounted and verified")
        return checkpoints.status(str(Path(RETAINED_ROOT) / CHECKPOINT_STORE))

    def stop_periodic_checkpoints(self):
        """Ends a running periodic save. Later timer runs see the fence and exit before Git runs."""
        run(["systemctl", "stop", CHECKPOINT_UNIT], timeout=90)
        require(run(["systemctl", "show", CHECKPOINT_UNIT, "-p", "ActiveState", "--value"])
                in ("inactive", "failed"), "Periodic checkout checkpoint did not stop")

    def verify_checkpoint(self, checkpoint, operation):
        """The final checkpoint is complete, bound to this writer and still the current one."""
        import repo_checkpoint as checkpoints
        self.verify_retained_mount()
        store = str(Path(RETAINED_ROOT) / CHECKPOINT_STORE)
        try:
            found = checkpoints.verify(store, self.repos_binding(), checkpoint["checkpointId"], operation)
        except checkpoints.Failed as error:
            raise Blocked("Final checkout checkpoint is not verifiable: " + error.reason) from error
        require(found["manifestSha256"] == checkpoint["manifestSha256"] and
                checkpoints.status(store).get("checkpointId") == checkpoint["checkpointId"],
                "Final checkout checkpoint is no longer the current checkpoint")

    def backup_scope(self):
        import repo_checkpoint as checkpoints
        try:
            self.verify_retained_mount()
            store = Path(RETAINED_ROOT) / CHECKPOINT_STORE
            return LocalBackupScope(checkpoints.backup_files(str(store)), store)
        except (checkpoints.Failed, checkpoints.Deferred) as error:
            raise Blocked("Checkout checkpoint cannot be backed up: " + error.reason) from error

    def adopt_checkpoint(self, source, operation):
        """Bind the checkpoint restored from an off-host backup to this volume and mark its layout.

        The archive was extracted as root, but directory modes are not restored, so the store is
        made root-only again first. Only directories and regular files may be in it."""
        import repo_checkpoint as checkpoints
        self.verify_retained_mount()
        store = Path(RETAINED_ROOT) / CHECKPOINT_STORE
        require(not os.path.lexists(Path(RETAINED_ROOT) / LAYOUT_MARKER),
                "Restore target already has a storage layout")
        require(store.is_dir() and not store.is_symlink(), "Backup lacks the checkout checkpoint store")
        for path in (store, *store.rglob("*")):
            info = path.lstat()
            require(stat.S_ISDIR(info.st_mode) or stat.S_ISREG(info.st_mode) and info.st_nlink == 1,
                    "Restored checkpoint store is unsafe")
            path.chmod(0o700 if stat.S_ISDIR(info.st_mode) else 0o600)
        volume = dict(workspaceId=source["volumeOwner"].get("workspaceId"),
                      providerVolumeId=source["sourceVolumeId"], filesystemUuid=source["sourceFilesystemUuid"])
        try:
            result = checkpoints.adopt(str(store), volume, self.repos_binding(), operation,
                                       expected=source["checkpoint"])
        except (checkpoints.Failed, checkpoints.Deferred) as error:
            raise Blocked("Restored checkout checkpoint is unusable: " + error.reason) from error
        marker = self.layout_marker(create=True)
        atomic_json(Path(RETAINED_ROOT) / LAYOUT_MARKER, dict(marker, initialCheckpoint=result["checkpointId"]))
        return dict(checkpointId=result["checkpointId"], manifestSha256=result["manifestSha256"],
                    adoptedFrom=result["adoptedFrom"], files=result["files"])

    def mount(self, claim):
        device = self.probe_volume(claim)
        self.workspace.mkdir(mode=0o755, parents=True, exist_ok=True)
        require(self.workspace.is_dir() and not self.workspace.is_symlink(), "Invalid workspace mountpoint")
        source = self.mounted_source()
        if source is None:
            require(not any(self.workspace.iterdir()), "Refuse local workspace fallback")
            run(["mount", "-t", "ext4", "-o", "nodev,nosuid", device, str(self.workspace)])
        else:
            require(source == device, "Unexpected mount device")
        try:
            if source is None:
                require(self.mounted_source() == device, "Mounted device differs from the verified volume")
            marker = self.workspace / ".municode-volume.json"
            if not marker.exists() and claim.get("initializeOwner") is True:
                require(set(p.name for p in self.workspace.iterdir()) <= {"lost+found"} and
                        (not (self.workspace / "lost+found").exists() or
                         not any((self.workspace / "lost+found").iterdir())),
                        "Ownership initialization requires an empty, separately provisioned volume")
                atomic_json(marker, claim["owner"])
            self.verify_owner(claim)
        except (Blocked, OSError, ValueError):
            if source is None:
                run(["umount", str(self.workspace)], timeout=10)
            raise

    def retained_is_verified(self):
        try:
            self.verify_retained_mount()
            return True
        except (Blocked, OSError, ValueError, subprocess.SubprocessError):
            return False

    def verify_retained_mount(self):
        claim = self.config["volume"]
        point = Path(RETAINED_ROOT)
        source = self.mount_source(point)
        require(source is not None, "Retained checkpoint volume is not mounted")
        require(source == str(self.volume_device(claim).resolve(strict=True)),
                "Unexpected retained checkpoint device")
        self.verify_owner(claim, point)

    def mount_retained(self, claim):
        """Mount only the provider-identified checkpoint volume; never write through its bare mountpoint."""
        device = self.probe_volume(claim)
        point = Path(RETAINED_ROOT)
        point.mkdir(mode=0o755, parents=True, exist_ok=True)
        require(point.is_dir() and not point.is_symlink(), "Invalid retained checkpoint mountpoint")
        source = self.mount_source(point)
        if source is None:
            require(not any(point.iterdir()), "Refuse writes to an unmounted retained mountpoint")
            run(["mount", "-t", "ext4", "-o", "nodev,nosuid", device, str(point)])
        else:
            require(source == device, "Unexpected retained checkpoint device")
        try:
            if source is None:
                require(self.mount_source(point) == device,
                        "Mounted device differs from the verified retained volume")
            marker = point / ".municode-volume.json"
            if not marker.exists() and claim.get("initializeOwner") is True:
                require(set(p.name for p in point.iterdir()) <= {"lost+found"} and
                        (not (point / "lost+found").exists() or
                         not any((point / "lost+found").iterdir())),
                        "Ownership initialization requires an empty, separately provisioned volume")
                atomic_json(marker, claim["owner"])
            self.verify_owner(claim, point)
        except (Blocked, OSError, ValueError):
            if source is None:
                run(["umount", str(point)], timeout=10)
            raise

    def try_mount_retained(self):
        """Best effort for T3: optional checkpoint storage never blocks the local workspace."""
        try:
            claim = self.config["volume"]
            if not self.volume_device(claim).exists():
                return dict(state="unavailable", reason="Provider volume device is unavailable")
            self.mount_retained(claim)
            return dict(state="ready")
        except (Blocked, OSError, ValueError, subprocess.SubprocessError) as error:
            return dict(state="unavailable", reason=str(error)[:200])

    def verify_owner(self, claim, mountpoint=None):
        require(all(claim.get("owner", {}).get(key) for key in
                    ("organizationId", "workspaceId", "providerAccountId", "location", "providerVolumeId"))
                and claim["owner"]["providerVolumeId"] == claim["providerVolumeId"],
                "Incomplete or inconsistent volume ownership claim")
        mountpoint = Path(mountpoint or self.workspace)
        marker = mountpoint / ".municode-volume.json"
        require(marker.is_file() and not marker.is_symlink(), "Missing volume ownership claim")
        info = marker.stat()
        require(info.st_uid == 0 and not info.st_mode & 0o022, "Unsafe volume ownership claim")
        require(json.loads(marker.read_text()) == claim["owner"], "Unexpected volume owner claim")
        require(run(["findmnt", "-rn", "-M", str(mountpoint), "-o", "UUID"], timeout=5) ==
                claim["filesystemUuid"], "Mount is not the expected filesystem")

    def ephemeral(self):
        require(not exact_mount(self.workspace), "Ephemeral cannot mount a primary volume")
        require(not any("volume" in p.name.lower() for p in Path("/dev/disk/by-id").iterdir())
                if Path("/dev/disk/by-id").exists() else True, "Ephemeral has attached volume")
        filesystems = run(["findmnt", "-rn", "-o", "FSTYPE"]).splitlines()
        require(not any(fs in ("nfs", "nfs4", "cifs", "9p", "virtiofs", "fuse.sshfs")
                        for fs in filesystems), "Ephemeral filesystem export side-channel")
        for forbidden in ("/mnt/primary", "/mnt/backups", "/var/run/docker.sock",
                          "/var/run/podman/podman.sock", *self.config.get("forbiddenPaths", [])):
            require(not Path(forbidden).exists(), "Ephemeral storage side-channel present")
        self.workspace.mkdir(mode=0o755, parents=True, exist_ok=True)
        require(not (self.workspace / ".municode-volume.json").exists(), "Primary data on ephemeral")

    def layout(self):
        require(self.workspace.is_dir() and not self.workspace.is_symlink(), "Workspace layout symlink")
        local = self.local_layout()
        require(local or self.local_only() or not os.path.lexists(self.workspace / LAYOUT_MARKER),
                "Workspace volume keeps checkouts on the VM disk; this runtime cannot mount them")
        self.workspace.chmod(0o755)
        for relative in ("repos", "t3", "transcripts", "artifacts", "config", "home", "home/.codex"):
            directory = self.workspace / relative
            directory.mkdir(parents=True, exist_ok=True, mode=0o700)
            require(not directory.is_symlink(), "Workspace layout symlink")
            if local and relative == "repos":
                self.repos_mountpoint(directory)
                continue
            os.chown(directory, self.config["uid"], self.config["gid"])
        # Dedicated subdirectories retain ignored/untracked files. Root home is disposable.

    def repos_mountpoint(self, directory):
        if exact_mount(directory):
            return  # Already attached; attach_repos verifies it.
        require(not any(directory.iterdir()), "Existing repository data requires migration")
        # Root-owned and read-only: if the checkout mount is ever missing, nothing can clone underneath.
        os.chown(directory, 0, 0)
        directory.chmod(0o555)

    def restore_ownership(self):
        # The checkpoint store and layout marker stay root-only; layout() owns the repos mount point.
        skipped = {self.workspace / ".municode-volume.json", self.workspace / "lost+found"}
        if self.local_layout():
            skipped |= {self.workspace / LAYOUT_MARKER, self.workspace / "repos"}
        for path in self.workspace.rglob("*"):
            if path in skipped or self.local_layout() and \
                    path.relative_to(self.workspace).parts[0] == CHECKPOINT_STORE:
                continue
            os.chown(path, self.config["uid"], self.config["gid"], follow_symlinks=False)

    def launch(self, task_id, argv):
        unit = "municode-task-" + hashlib.sha256(task_id.encode()).hexdigest()[:24]
        run(["systemd-run", "--quiet", "--unit=" + unit,
             "--uid=" + str(self.config["uid"]), "--gid=" + str(self.config["gid"]),
             "--slice=municodework.slice", "--working-directory=" + str(self.workspace),
             "--property=KillMode=control-group", "--property=NoNewPrivileges=yes",
             "--property=ProtectSystem=strict",
             "--property=ReadWritePaths=" + str(self.workspace) + " -" + SCRATCH_ROOT,
             "--property=EnvironmentFile=-" + SCRATCH_ENV,
             "--property=PrivateTmp=yes", "--setenv=HOME=" + str(self.workspace / "home"),
             "--", *argv])
        return unit

    def filesystem_jobs_supported(self):
        return Path(FS_HELPER).is_file() and shutil.which("systemd-run") is not None

    def filesystem_launch(self, unit, payload, output):
        preparation = None
        require(payload.get("localRepos", False) == self.local_layout(), "Stale folder job storage layout")
        if payload["mode"] == "delete" and payload["path"][0] == "repos" and \
                not (self.local_layout() or self.local_only()):
            require(payload.get("vmId") == self.config["vmId"] and
                    payload.get("generation") == self.config["generation"] and
                    payload["workspace"] == str(self.workspace), "Stale folder job identity")
            if "chain" not in payload:
                preparation = self.filesystem_prepare(payload)
                if not preparation.get("ready"):
                    atomic_json(output, preparation)
                    return preparation
                payload = dict(payload, chain=preparation["chain"])
        writable = []
        if payload["mode"] == "delete":
            # Only the user data roots become writable; every other path stays read-only.
            writable = ["--property=ReadWritePaths=" + " ".join(
                "-" + str(self.workspace / name) for name in FS_DELETE_ROOTS)]
        run(["systemd-run", "--quiet", "--collect", "--unit=" + unit,
             "--uid=" + str(self.config["uid"]), "--gid=" + str(self.config["gid"]),
             "--slice=municodework.slice", "--working-directory=/",
             "--property=KillMode=control-group", "--property=TimeoutStopSec=5",
             "--property=RuntimeMaxSec=" + ("90" if payload["mode"] == "delete" else "60"),
             "--property=CPUQuota=10%", "--property=MemoryMax=128M", "--property=MemorySwapMax=0",
             "--property=Nice=19", "--property=IOSchedulingClass=idle",
             "--property=NoNewPrivileges=yes", "--property=ProtectSystem=strict",
             "--property=PrivateTmp=yes", "--property=PrivateNetwork=yes",
             "--property=InaccessiblePaths=-/run/municode-workspace -/var/lib/municode-workspace "
             "-/etc/municode-workspace -/run/municode-git",
             *writable,
             # The service manager opens the root-only output file before dropping privileges.
             "--property=StandardOutput=truncate:" + str(output), "--property=StandardError=null",
             "--", "/usr/bin/python3", "-I", "-B", FS_HELPER, json.dumps(payload, sort_keys=True)])
        return preparation

    def filesystem_prepare(self, payload):
        require(payload.get("vmId") == self.config["vmId"] and
                payload.get("generation") == self.config["generation"] and
                payload["workspace"] == str(self.workspace), "Stale folder job identity")
        return self.filesystem_scratch("prepare-delete", payload)

    def filesystem_scratch(self, command, payload):
        request = dict(payload, uid=self.config["uid"], gid=self.config["gid"])
        try:
            result = subprocess.run(["/usr/bin/python3", "-I", "-B", SCRATCH_HELPER, command,
                                     "--delete-request", json.dumps(request, sort_keys=True)],
                                    capture_output=True, text=True, timeout=30)
        except (OSError, subprocess.SubprocessError) as error:
            raise Blocked("Checkout mount preparation response unavailable") from error
        require(result.returncode == 0, "Checkout mount preparation failed")
        try:
            value = json.loads(result.stdout)
        except ValueError as error:
            raise Blocked("Checkout mount preparation response unavailable") from error
        require(isinstance(value, dict), "Checkout mount preparation response unavailable")
        return value

    def filesystem_finish(self, record):
        payload = dict(workspace=str(self.workspace), path=record["path"], jobId=record["jobId"],
                       vmId=self.config["vmId"], generation=self.config["generation"],
                       expect=record["expect"])
        return self.filesystem_scratch("finish-delete", payload)

    def filesystem_running(self, unit):
        return self.task_running(dict(unit=unit))

    def filesystem_stop(self, unit):
        subprocess.run(["systemctl", "stop", unit], capture_output=True, timeout=30)
        require(not self.task_running(dict(unit=unit)), "Folder job did not stop")

    def task_running(self, task):
        unit = task.get("unit")
        require(unit is not None, "Ambiguous task launch requires explicit reconciliation")
        result = subprocess.run(["systemctl", "show", unit, "-p", "ActiveState", "-p", "LoadState"],
                                capture_output=True, text=True, timeout=30)
        properties = dict(line.split("=", 1) for line in result.stdout.splitlines() if "=" in line)
        require(result.returncode == 0 or properties.get("LoadState") == "not-found",
                "Unreachable task service manager")
        active = properties.get("ActiveState")
        require(active in ("active", "activating", "inactive", "failed", "deactivating"),
                "Unknown task service state")
        return active in ("active", "activating", "deactivating")

    def freeze(self):
        run(["systemctl", "freeze", "municodework.slice"])
        require("frozen 1" in Path("/sys/fs/cgroup/municodework.slice/cgroup.events").read_text(),
                "Work cgroup did not freeze")

    def thaw(self):
        run(["systemctl", "thaw", "municodework.slice"])

    def thaw_for_managed_stop(self):
        try:
            self.thaw()
        except Blocked as error:
            cause = error.__cause__
            if not (isinstance(cause, subprocess.CalledProcessError) and cause.returncode > 0 and
                    cause.cmd == ["systemctl", "thaw", "municodework.slice"]):
                raise
            # A queued stop job can make systemd thaw the slice before our explicit thaw.
            deadline = time.monotonic() + 5
            while time.monotonic() < deadline:
                try:
                    events = Path("/sys/fs/cgroup/municodework.slice/cgroup.events").read_text().splitlines()
                    remaining = deadline - time.monotonic()
                    if remaining <= 0:
                        break
                    state = run(["systemctl", "show", "municodework.slice",
                                 "-p", "FreezerState", "--value"], timeout=min(1, remaining))
                except (OSError, Blocked):
                    raise error
                if "frozen 0" in events and state == "running" and time.monotonic() < deadline:
                    return
                time.sleep(min(0.05, max(0, deadline - time.monotonic())))
            raise

    def writable(self):
        if self.local_only():
            if not self.has_local_mount():
                self.mount_local()
            else:
                self.verify_local_mount()
            run(["mount", "-o", "remount,bind,rw,nodev,nosuid", str(self.workspace)])
            self.verify_local_mount(writable=True)
            return
        if self.local_layout():
            if not self.has_local_mount():
                self.mount_local()
            else:
                self.verify_local_mount()
            self.try_mount_retained()
            run(["mount", "-o", "remount,bind,rw,nodev,nosuid", str(self.workspace)])
            self.verify_local_mount(writable=True)
            if exact_mount(self.workspace / "repos"):
                self.verify_repos_mount(writable=None)
                run(["mount", "-o", "remount,bind,rw,nodev,nosuid", str(self.workspace / "repos")])
                self.verify_repos_mount()
            else:
                self.attach_repos(restore=False)
            return
        if self.config["kind"] == "primary":
            self.probe_volume(self.config["volume"])
            self.verify_owner(self.config["volume"])
        run(["mount", "-o", "remount,bind,rw" if self.config["kind"] == "ephemeral" else "remount,rw",
             str(self.workspace)])
        require("rw" in run(["findmnt", "-rn", "-M", str(self.workspace), "-o", "OPTIONS"]).split(","),
                "Cannot restore writable workspace")
        if self.local_layout():
            if exact_mount(self.workspace / "repos"):
                run(["mount", "-o", "remount,bind,rw,nodev,nosuid", str(self.workspace / "repos")])
                self.verify_repos_mount()
            else:
                self.attach_repos(restore=False)

    def start_services(self):
        if self.config.get("startServices", True):
            run(["systemctl", "start", "municode-t3.service"])

    def infrastructure_units(self):
        units = self.config.get("infrastructureUnits", ["municode-t3.service"])
        require(isinstance(units, list) and all(isinstance(unit, str) and
                (unit == "municode-t3.service" or
                 re.fullmatch(r"municode-preview-[a-z0-9-]{1,24}\.service", unit))
                for unit in units), "Unsupported infrastructure allowlist")
        require(len(set(units)) == len(units), "Duplicate infrastructure registration")
        stops = self.config.get("stopUnits", ["municode-t3.service"])
        require(isinstance(stops, list) and all(isinstance(unit, str) and
                (unit == "municode-t3.service" or unit in units)
                for unit in stops), "Stop service is not explicitly registered")
        require(all(unit in stops for unit in units),
                "Registered infrastructure must have a designated graceful stop")
        return units

    @staticmethod
    def verify_unit_file(filename):
        require(isinstance(filename, str) and re.fullmatch(r"/[A-Za-z0-9_./@:-]+", filename),
                "Unknown preview unit file")
        path = Path(filename)
        resolved = path.resolve(strict=True)
        require(stat.S_ISREG(resolved.stat().st_mode), "Preview unit file is not regular")
        for component in {resolved, *resolved.parents, *path.parents}:
            info = component.stat()
            require(info.st_uid == 0 and not info.st_mode & 0o022,
                    "Preview unit must be root/operator-owned and not group/other writable")

    def verify_preview_unit(self, unit):
        require(unit in self.infrastructure_units() and unit != "municode-t3.service",
                "Preview unit is not explicitly registered")
        properties = run(["systemctl", "show", unit, "-p", "LoadState", "-p", "FragmentPath",
                          "-p", "DropInPaths", "-p", "KillMode", "-p", "SendSIGKILL", "-p", "Slice"])
        values = dict(line.split("=", 1) for line in properties.splitlines() if "=" in line)
        require(values.get("LoadState") == "loaded" and values.get("KillMode") == "process" and
                values.get("SendSIGKILL") == "no" and values.get("Slice") == "municodework.slice",
                "Preview unit requires loaded owned slice, KillMode=process and SendSIGKILL=no")
        require(values.get("FragmentPath") and "DropInPaths" in values,
                "Preview unit needs known root/operator-owned unit files")
        for filename in [values["FragmentPath"], *values["DropInPaths"].split()]:
            self.verify_unit_file(filename)

    def verify_fence(self, unmounted=False):
        require("frozen 1" in Path("/sys/fs/cgroup/municodework.slice/cgroup.events").read_text(),
                "Work cgroup is no longer frozen")
        if self.local_only():
            require(not unmounted, "Local-only workspace must remain on its VM")
            self.verify_local_mount(writable=False)
            self.verify_t3_stopped()
            return
        if self.local_layout():
            # The system-disk bind stays mounted read-only on the fenced VM; only the checkout
            # bind and the retained volume are detached after quiescence.
            self.verify_local_mount(writable=False)
            if unmounted:
                require(not exact_mount(self.workspace / "repos"), "Checkout remounted after quiescence")
            else:
                self.verify_repos_mount(writable=False)
            if unmounted:
                require(self.mount_source(RETAINED_ROOT) is None,
                        "Retained checkpoint volume is still mounted")
            else:
                self.verify_retained_mount()
            return
        result = subprocess.run(["findmnt", "-rn", "-M", str(self.workspace), "-o", "OPTIONS"],
                                capture_output=True, text=True, timeout=30)
        if unmounted:
            require(result.returncode == 1, "Primary remounted after quiescence")
        else:
            require(result.returncode == 0 and "ro" in result.stdout.strip().split(","),
                    "Workspace no longer read-only")
            if self.local_layout():
                self.verify_repos_mount(writable=False)

    def idle(self, tasks, *, report_terminal=False):
        for task in tasks.values():
            require(not self.task_running(task), "Registered task still running; lease expiry is not completion")
        allowed, t3_pids, preview_pids, preview_groups = {}, set(), set(), set()
        for unit in self.infrastructure_units():
            if unit != "municode-t3.service":
                self.verify_preview_unit(unit)
                preview_groups.add("0::/municodework.slice/" + unit)
            pid = run(["systemctl", "show", unit, "-p", "MainPID", "--value"])
            require(pid.isdecimal(), "Unreachable tool")
            if pid != "0":
                require(int(pid) not in allowed, "Conflicting infrastructure MainPID claims")
                allowed[int(pid)] = unit
                (t3_pids if unit == "municode-t3.service" else preview_pids).add(int(pid))
        inventory = self.processes.inventory()
        for pid, unit in allowed.items():
            require(pid in inventory and inventory[pid]["uids"] == (self.config["uid"],) * 4 and
                    inventory[pid]["cgroup"] == "0::/municodework.slice/" + unit,
                    ("T3" if unit == "municode-t3.service" else "Preview") +
                    " service identity is unknown or outside its owned cgroup")
        def verify_preview_children(values):
            require(not any(p["ppid"] in preview_pids or
                            (p["pid"] not in preview_pids and any(
                                p["cgroup"] == group or p["cgroup"].startswith(group + "/")
                                for group in preview_groups)) for p in values.values()),
                    "Preview service has unregistered children or leftover cgroup processes")
        verify_preview_children(inventory)
        parents = {process["ppid"] for process in inventory.values()}
        # Inspect shells before their children so any stopped/background child is
        # rejected by the shell's children guard, independent of procfs ordering.
        for process in sorted(inventory.values(),
                               key=lambda value: (value["pid"] not in parents, value["pid"])):
            if self.config["uid"] not in process["uids"]:
                continue
            require("/municodework.slice/" in process["cgroup"],
                    "Coding process escaped supervised work slice")
            if process["pid"] not in allowed and self.processes.t3_resource_monitor(process, inventory, t3_pids):
                allowed[process["pid"]] = "pinned-t3-resource-monitor"
            if process["pid"] not in allowed and self.processes.t3_relay_client(process, inventory, t3_pids):
                allowed[process["pid"]] = "pinned-t3-relay-client"
            if process["pid"] not in allowed:
                try:
                    require(self.config.get("observedTerminalInputs") is True,
                            "Unregistered live coding process; terminal input observation is not qualified")
                    self.processes.idle_shell(process, inventory, t3_pids)
                except Blocked as error:
                    if report_terminal and self.processes.live_t3_terminal(process, t3_pids):
                        raise Blocked(LIVE_T3_TERMINAL) from error
                    raise
        after = self.processes.inventory()
        verify_preview_children(after)
        identity = lambda values: {pid: (p["start"], p["ppid"], p["pgrp"], p["session"], p["uids"], p["cgroup"])
                                   for pid, p in values.items() if self.config["uid"] in p["uids"]}
        require(identity(inventory) == identity(after), "Coding process inventory changed during inspection")
        for process in inventory.values():
            if process["pid"] not in allowed and self.config["uid"] in process["uids"]:
                require(not any(p["ppid"] == process["pid"] for p in after.values()),
                        "Shell acquired children during idle inspection")

    def release_t3_terminals(self, tasks):
        """Stop only: hang up idle T3 shells whose terminal was closed. Busy or unproven shells stay."""
        for task in tasks.values():
            require(not self.task_running(task), "Registered task still running; lease expiry is not completion")
        pid = run(["systemctl", "show", "municode-t3.service", "-p", "MainPID", "--value"])
        require(pid.isdecimal(), "Unreachable tool")
        if pid == "0":
            return dict(released=0, remaining=0)
        inventory = self.processes.inventory()
        t3 = inventory.get(int(pid))
        require(t3 and t3["uids"] == (self.config["uid"],) * 4 and t3["cgroup"] == T3_SERVICE_CGROUP,
                "T3 service identity is unknown or outside its owned cgroup")
        handles = []
        try:
            for process in inventory.values():
                if not self.processes.live_t3_terminal(process, {t3["pid"]}):
                    continue
                try:
                    # Full kernel idle proof, even when terminal input observation is not qualified.
                    self.processes.idle_shell(process, inventory, {t3["pid"]})
                except Blocked:
                    continue
                handle = self.processes.hang_up(process)
                if handle is not None:
                    handles.append(handle)
        except BaseException:
            for handle in handles:
                os.close(handle)
            raise
        # A shell that ignores SIGHUP is never escalated; the inventory check keeps blocking Stop.
        remaining = self.processes.wait_exited(handles, T3_TERMINAL_HANGUP_SECONDS) if handles else 0
        return dict(released=len(handles) - remaining, remaining=remaining)

    def verify_t3_snapshot(self, expected_sequence):
        path = self.workspace / "t3/userdata/statev2.sqlite"
        if self.config.get("startServices") is False and not path.exists():
            require(run(["systemctl", "show", "municode-t3.service", "-p", "MainPID", "--value"]) == "0",
                    "Unexpected T3 process without a state snapshot")
            return None
        require(under(path, self.workspace), "T3 state database escapes the workspace")
        return t3_idle_database(path, expected_sequence)

    @staticmethod
    def t3_cgroup_empty():
        events = Path("/sys/fs/cgroup/municodework.slice/municode-t3.service/cgroup.events")
        try:
            return "populated 0" in events.read_text().splitlines()
        except FileNotFoundError:
            return True  # systemd can remove the empty service cgroup

    def verify_t3_stopped(self):
        unit = "municode-t3.service"

        def stopped_state():
            output = run(["systemctl", "show", unit, "-p", "ActiveState", "-p", "SubState",
                          "-p", "Result", "-p", "Job", "-p", "MainPID", "-p", "ControlPID"])
            state = dict(line.split("=", 1) for line in output.splitlines() if "=" in line)
            require(state.get("Job") == "" and state.get("MainPID") == state.get("ControlPID") == "0"
                    and self.t3_cgroup_empty(), "Managed T3 still has a job or processes")
            return state

        state = stopped_state()
        # A canceled restart can leave a crash result, e.g. if systemd signals
        # ExecStartPre. Clear it only after the explicit stop has drained the unit.
        if ((state.get("ActiveState"), state.get("SubState")) == ("failed", "failed") and
                state.get("Result") in ("signal", "oom-kill")):
            run(["systemctl", "reset-failed", unit])
            state = stopped_state()
        require((state.get("ActiveState"), state.get("SubState")) == ("inactive", "dead"),
                "Designated service did not stop cleanly")

    def stop_services(self):
        self.infrastructure_units()
        for unit in self.config.get("stopUnits", ["municode-t3.service"]):
            if unit != "municode-t3.service":
                self.verify_preview_unit(unit)
        for unit in self.config.get("stopUnits", ["municode-t3.service"]):
            require(re.fullmatch(r"[A-Za-z0-9@_.-]+\.service", unit), "Invalid service unit")
            if unit != "municode-t3.service":
                self.verify_preview_unit(unit)
            # Only explicitly managed infrastructure can stop; unknown work still blocks.
            try:
                run(["systemctl", "stop", "--no-block", unit])
                self.thaw_for_managed_stop()
                run(["systemctl", "stop", unit])
                if unit == "municode-t3.service":
                    # The monitor can still be exiting after losing its T3 parent.
                    deadline = time.monotonic() + 5
                    while not self.t3_cgroup_empty():
                        require(time.monotonic() < deadline, "Managed T3 cgroup did not drain")
                        time.sleep(0.05)
            finally:
                self.freeze()
            if unit == "municode-t3.service":
                self.verify_t3_stopped()
            else:
                state = run(["systemctl", "show", unit, "-p", "ActiveState", "--value"])
                require(state == "inactive", "Designated service did not stop cleanly")

    def readonly(self):
        if self.local_only():
            self.verify_local_mount()
            os.sync()
            run(["mount", "-o", "remount,bind,ro,nodev,nosuid", str(self.workspace)])
            self.verify_local_mount(writable=False)
            return
        if self.local_layout():
            self.verify_repos_mount(writable=None)
            run(["mount", "-o", "remount,bind,ro,nodev,nosuid", str(self.workspace / "repos")])
            self.verify_repos_mount(writable=False)
            os.sync()
            run(["mount", "-o", "remount,bind,ro,nodev,nosuid", str(self.workspace)])
            self.verify_local_mount(writable=False)
            return
        if self.config["kind"] == "primary":
            expected = self.probe_volume(self.config["volume"])
            self.verify_owner(self.config["volume"])
            source = run(["findmnt", "-rn", "-M", str(self.workspace), "-o", "SOURCE"])
            require(str(Path(source).resolve()) == expected, "Primary mounted device changed")
        os.sync()
        if self.config["kind"] == "ephemeral":
            # Separate bind mount prevents accidental continued writes through /workspace.
            if not exact_mount(self.workspace):
                run(["mount", "--bind", str(self.workspace), str(self.workspace)])
            run(["mount", "-o", "remount,bind,ro", str(self.workspace)])
        else:
            if self.local_layout():
                self.verify_repos_mount(writable=None)
                run(["mount", "-o", "remount,bind,ro,nodev,nosuid", str(self.workspace / "repos")])
                self.verify_repos_mount(writable=False)
            run(["mount", "-o", "remount,ro", str(self.workspace)])
        options = run(["findmnt", "-rn", "-M", str(self.workspace), "-o", "OPTIONS"]).split(",")
        require("ro" in options, "Workspace did not become read-only")

    # Build-output scratch bind mounts (scratch_mounts.py) never outlive a fence or the volume.
    def scratch_helper(self, command):
        if self.local_only():
            return None
        if not Path(SCRATCH_HELPER).is_file():
            return None  # Image without the helper: nothing is ever mounted.
        output = run(["/usr/bin/python3", "-I", "-B", SCRATCH_HELPER, command], timeout=180)
        try:
            return json.loads(output.splitlines()[-1])
        except (IndexError, ValueError) as error:
            raise Blocked("Scratch mount helper returned no result") from error

    def scratch_suspend(self):
        if self.scratch_helper("suspend") is not None:
            run(["systemctl", "stop", *SCRATCH_UNITS], timeout=150)

    def scratch_detach(self):
        self.scratch_suspend()
        report = self.scratch_helper("unmount-all")
        if report is None:
            return None
        require(report.get("failed") == 0, "Scratch build-output mounts remain under the workspace")
        return dict(unmounted=report.get("unmounted", 0), lazy=report.get("lazy", 0),
                    lazyPaths=report.get("lazyPaths", [])[:50])

    def scratch_resume(self):
        if self.scratch_helper("resume") is not None:
            run(["systemctl", "start", "--no-block", *reversed(SCRATCH_UNITS)])

    def unmount(self):
        require(not self.local_only(), "Local-only workspace must retain its VM and system disk")
        self.scratch_helper("unmount-all")
        if self.local_layout() and exact_mount(self.workspace / "repos"):
            self.verify_repos_mount(writable=False)
            run(["umount", str(self.workspace / "repos")])
            require(not exact_mount(self.workspace / "repos"), "Checkout mount did not detach")
        if self.local_layout():
            if self.mount_source(RETAINED_ROOT) is not None:
                run(["umount", RETAINED_ROOT])
            require(self.mount_source(RETAINED_ROOT) is None,
                    "Retained checkpoint volume is still mounted")
            self.verify_local_mount(writable=False)
            return
        run(["umount", str(self.workspace)])
        result = subprocess.run(["findmnt", "-rn", "-M", str(self.workspace)],
                                capture_output=True, timeout=30)
        require(result.returncode == 1, "Primary filesystem is still mounted")


class Runtime:
    def __init__(self, config, state_dir, adapter=None, git=None, clock=time.time, resources=None):
        self.c = config
        self.resources = resources or RESOURCES
        self.root = Path(state_dir)
        self.root.mkdir(mode=0o700, parents=True, exist_ok=True)
        self.adapter = adapter or Linux(config)
        verification = Path("/var/cache/municode-workspace/verification")
        if git is None:
            for directory in (verification.parent, verification):
                directory.mkdir(mode=0o711, parents=True, exist_ok=True)
                require(directory.stat().st_uid == 0 and not directory.stat().st_mode & 0o022,
                        "Unsafe disposable Git verification cache")
                directory.chmod(0o711)
        # The verifier runs unprivileged and never writes to the frozen checkout.
        self.git = git or Git(verification_dir=verification)
        self.clock = clock
        allowed = {"vmId", "generation", "kind", "uid", "gid", "workspace", "volume", "backup",
                   "restore", "requireFreshBackup", "ignoredDataAcknowledged", "repositories",
                   "infrastructureUnits", "stopUnits", "forbiddenPaths",
                   "startServices", "observedTerminalInputs", "storageLayout", "checkpointIntervalSeconds",
                   "localReposRoot"}
        require(not set(config) - allowed, "Unknown runtime configuration field; reject implicit credentials")
        require(config["kind"] in ("primary", "ephemeral"), "Invalid VM kind")
        require(config["uid"] == 2000 and config["gid"] == 2000, "Coding UID/GID must be 2000")
        require(config["generation"] > 0 and config["vmId"], "Invalid VM identity")
        require(Path(config["workspace"]).is_absolute(), "Absolute workspace path required")
        require(config.get("storageLayout", 1) in (1, 2, 3) and type(config.get("storageLayout", 1)) is int,
                "Unknown storage layout")
        self.local = config.get("storageLayout") == 2
        self.local_only = config.get("storageLayout") == 3
        require(not (self.local or self.local_only) or config["kind"] == "primary",
                "Local checkouts require a primary workspace")
        require("localReposRoot" not in config or self.local_only and
                config["localReposRoot"] == str(Path(SYSTEM_DISK_ROOT) / "repos"), "Unexpected local repository root")
        require(self.local or "checkpointIntervalSeconds" not in config, "Checkpoint interval requires local checkouts")
        checkpoint_interval(config)
        if config["kind"] == "ephemeral":
            require(not any(config.get(key) for key in
                            ("volume", "backup", "restore")),
                    "Ephemeral has forbidden storage/backup/export configuration")
            require(config.get("ignoredDataAcknowledged") is True,
                    "Acknowledge loss of ignored files and all non-Git root data at launch")
        elif self.local_only:
            require(not any(config.get(key) for key in ("volume", "backup", "restore", "requireFreshBackup")),
                    "Local-only workspace does not support retained-volume backup or restore")
        else:
            require(config.get("volume"), "Primary volume claim required")
            for policy in (config.get("backup", {}), config.get("restore", {})):
                require(not any(policy.get(key) for key in ("identityFile", "privateKey", "decryptionKey")),
                        "Recovery private keys must remain off the VM")
        self.state_file = self.root / "state.json"
        if self.state_file.exists():
            self.s = json.loads(self.state_file.read_text())
            require(self.s["identity"] == self.identity(), "State belongs to a different generation")
            require(self.s["configDigest"] == digest(config), "Runtime configuration changed")
        else:
            self.s = dict(identity=self.identity(), configDigest=digest(config), phase="New",
                          tasks={}, receipts={}, revision=0, activityAt=None)
            self.save()

    def identity(self):
        return {key: self.c[key] for key in ("vmId", "generation", "kind")}

    def save(self):
        self.s["revision"] += 1
        atomic_json(self.state_file, self.s)

    def scratch(self, step):
        if self.local or self.local_only:
            return None  # Local layouts have no build-output relocation.
        method = getattr(self.adapter, "scratch_" + step, None)
        return method() if method else None

    def require_workspace(self):
        if self.c["kind"] == "primary":
            try:
                self.adapter.verify_workspace_mount()
            except (Blocked, OSError, ValueError, subprocess.SubprocessError) as error:
                reason = ("Cannot verify the local workspace mount" if self.local_only else
                          "Cannot verify the retained workspace mount")
                raise Blocked(reason, "StorageUnavailable") from error

    def receipt(self, receipt_type, operation, **extra):
        result = dict(schemaVersion=1, type=receipt_type, **self.identity(), operationId=operation,
                      revision=self.s["revision"] + 1, issuedAt=self.clock(), **extra)
        result["receiptId"] = digest(result)
        self.s["receipts"][operation] = result
        self.save()
        atomic_json(self.root / "receipts" / (result["receiptId"] + ".json"), result)
        return result

    def capabilities(self):
        values = ["resources-v1"]
        supported = getattr(self.adapter, "filesystem_jobs_supported", None)
        try:
            if supported is not None and supported():
                values += ["disk-usage-v1", "directory-delete-v1"]
        except OSError:
            pass
        return values

    def filesystem_dir(self):
        directory = self.root / "fsjobs"
        directory.mkdir(mode=0o700, parents=True, exist_ok=True)
        return directory

    @staticmethod
    def filesystem_unit(job_id):
        return "municode-fsjob-" + hashlib.sha256(job_id.encode()).hexdigest()[:24] + ".service"

    def filesystem_records(self):
        directory = self.root / "fsjobs"
        if not directory.is_dir():
            return []
        records = []
        for path in sorted(directory.glob("*.json")):
            try:
                records.append(json.loads(path.read_text()))
            except (OSError, ValueError):
                continue
        return records

    def stop_filesystem_jobs(self):
        stop = getattr(self.adapter, "filesystem_stop", None)
        for record in self.filesystem_records():
            if stop is not None and self.adapter.filesystem_running(record["unit"]):
                stop(record["unit"])

    def filesystem_job(self, action, request):
        require(callable(getattr(self.adapter, "filesystem_launch", None)) and
                "disk-usage-v1" in self.capabilities(), "Folder jobs are not supported by this image")
        job_id = request.get("jobId")
        require(isinstance(job_id, str) and re.fullmatch(FS_JOB_PATTERN, job_id), "Folder job ID required")
        directory = self.filesystem_dir()
        record_path, output = directory / (job_id + ".json"), directory / (job_id + ".out")
        record = json.loads(record_path.read_text()) if record_path.exists() else None
        if action == "fs-job-start":
            mode, path, expect = request.get("mode"), request.get("path"), request.get("expect")
            require(mode in ("scan", "delete"), "Unknown folder job mode")
            require(isinstance(path, list) and len(path) <= 64 and all(
                isinstance(name, str) and name not in ("", ".", "..") and "/" not in name and "\0" not in name
                and len(name.encode("utf-8", "surrogatepass")) <= 255 for name in path), "Invalid folder path")
            require(expect is None or (isinstance(expect, dict) and set(expect) == {"dev", "ino"} and
                    all(type(value) is int and value >= 0 for value in expect.values())),
                    "Invalid folder identity")
            if mode == "delete":
                require(len(path) >= 2 and path[0] in FS_DELETE_ROOTS and expect is not None,
                        "Only identified folders inside repos, home or artifacts can be deleted")
            if record is not None:
                # Only preparation is replayable; an ambiguous deletion-unit launch is not.
                require((record["mode"], record["path"], record.get("expect")) == (mode, path, expect),
                        "Folder job ID was reused with another request")
                require(record.get("vmId", self.c["vmId"]) == self.c["vmId"] and
                        record.get("generation", self.c["generation"]) == self.c["generation"],
                        "Stale folder job identity")
                return self.filesystem_resume(record, output)
            require(self.s["phase"] == "Ready" and not self.s.get("fenceOperation") and
                    not self.s.get("freezeCompleted") and not self.s.get("filesystemReadOnly"),
                    "Folder jobs require a running dev environment that is not stopping")
            self.require_workspace()
            self.prune_filesystem_jobs(directory)
            require(not any(self.adapter.filesystem_running(other["unit"])
                            for other in self.filesystem_records()), "Another folder job is running")
            record = dict(jobId=job_id, mode=mode, path=path, expect=expect,
                          unit=self.filesystem_unit(job_id), startedAt=self.clock(),
                          vmId=self.c["vmId"], generation=self.c["generation"])
            if mode == "delete" and path[0] == "repos" and not (self.local or self.local_only) and \
                    callable(getattr(self.adapter, "filesystem_prepare", None)):
                record["stage"] = "preparing"
            atomic_json(record_path, record)
            output.unlink(missing_ok=True)
            if record.get("stage") == "preparing":
                return self.filesystem_resume(record, output)
            payload = dict(mode=mode, workspace=self.c["workspace"], path=path, expect=expect,
                           jobId=job_id, vmId=self.c["vmId"], generation=self.c["generation"])
            if self.local:
                payload["localRepos"] = True
            try:
                preparation = self.adapter.filesystem_launch(record["unit"], payload, output)
                if preparation is not None:
                    record["preparation"] = preparation
                    atomic_json(record_path, record)
            except Blocked:
                record["launchAmbiguous"] = True
                atomic_json(record_path, record)
            return self.filesystem_state(record, output)
        if record is None:
            return dict(type="FilesystemJob", jobId=job_id, state="not_found")
        require(record.get("vmId", self.c["vmId"]) == self.c["vmId"] and
                record.get("generation", self.c["generation"]) == self.c["generation"],
                "Stale folder job identity")
        if record.get("stage") == "preparing":
            return self.filesystem_resume(record, output, cancelled=action == "fs-job-cancel")
        if action == "fs-job-cancel" and self.adapter.filesystem_running(record["unit"]):
            self.adapter.filesystem_stop(record["unit"])
        return self.filesystem_state(record, output, final=action == "fs-job-cancel")

    def filesystem_resume(self, record, output, cancelled=False):
        if record.get("stage") != "preparing":
            return self.filesystem_state(record, output)
        require(self.s["phase"] == "Ready" and not self.s.get("fenceOperation") and
                not self.s.get("freezeCompleted") and not self.s.get("filesystemReadOnly"),
                "Folder jobs require a running dev environment that is not stopping")
        self.require_workspace()
        require(not any(other["jobId"] != record["jobId"] and
                        self.adapter.filesystem_running(other["unit"])
                        for other in self.filesystem_records()), "Another folder job is running")
        require(not self.adapter.filesystem_running(record["unit"]), "Folder preparation unit is running")
        payload = dict(mode=record["mode"], workspace=self.c["workspace"], path=record["path"],
                       expect=record["expect"], jobId=record["jobId"], vmId=self.c["vmId"],
                       generation=self.c["generation"], cancelled=cancelled)
        preparation = self.adapter.filesystem_prepare(payload)
        record["preparation"] = preparation
        if not preparation.get("ready"):
            atomic_json(output, preparation)
            record["stage"] = "completed"
            atomic_json(output.with_suffix(".json"), record)
            return self.filesystem_state(record, output)
        require(not cancelled, "Cancelled checkout preparation unexpectedly succeeded")
        payload["chain"] = preparation["chain"]
        # Persist before systemd-run: process death after this point must never launch twice.
        record["stage"] = "launching"
        atomic_json(output.with_suffix(".json"), record)
        try:
            self.adapter.filesystem_launch(record["unit"], payload, output)
        except Blocked:
            record["launchAmbiguous"] = True
            atomic_json(output.with_suffix(".json"), record)
        return self.filesystem_state(record, output)

    def filesystem_state(self, record, output, final=False):
        result = dict(type="FilesystemJob", jobId=record["jobId"], mode=record["mode"])
        if self.adapter.filesystem_running(record["unit"]):
            return dict(result, state="running")
        try:
            with output.open("rb") as stream:
                data = stream.read(FS_OUTPUT_LIMIT + 1)
            require(len(data) <= FS_OUTPUT_LIMIT, "Folder job output is too large")
            value = json.loads(data)
            require(isinstance(value, dict), "Folder job output is not an object")
            if record["mode"] == "delete":
                # The next status reports freed space instead of a cached sample.
                self.resources.invalidate()
                preparation = record.get("preparation") or {}
                if preparation.get("inhibited"):
                    value["unmountedMounts"] = preparation.get("unmountedMounts", 0)
                    value["remountSuppressed"] = True
                    if value.get("refused") and value["unmountedMounts"]:
                        code = value.pop("refused")
                        value.update(mode="delete", path=record["path"],
                                     outcome="cancelled" if code == "cancelled" else "failed",
                                     removedEntries=0, removedBytes=0, errors={code: 1})
        except (OSError, ValueError, Blocked):
            return dict(result, state="lost")
        if record["mode"] == "delete" and value.get("outcome") == "succeeded" and \
                record["path"][0] == "repos" and not (self.local or self.local_only):
            # Launch can succeed before its acknowledgement/preparation is persisted.
            finish = getattr(self.adapter, "filesystem_finish", None)
            if finish is not None:
                try:
                    value["remountSuppressed"] = not finish(record).get("released", False)
                except (OSError, ValueError, Blocked) as error:
                    # The deletion output is durable: retry the release on a later poll, and on the
                    # final (cancel) poll report the measured removal with inhibition retained.
                    if not final:
                        raise Blocked("Checkout mount release unavailable; poll the folder job again") from error
                    value["remountSuppressed"] = True
                    value.setdefault("errors", {})["inhibition_unknown"] = 1
            if value.get("remountSuppressed"):
                value["outcome"] = "partially_deleted"
                if "inhibition_unknown" not in value.setdefault("errors", {}):
                    value["errors"]["target_changed" if finish is not None else "io_error"] = 1
        return dict(result, state="completed", result=value)

    def prune_filesystem_jobs(self, directory):
        for record in self.filesystem_records():
            if self.clock() - record.get("startedAt", 0) > FS_JOB_RETENTION_SECONDS and \
                    not self.adapter.filesystem_running(record["unit"]):
                (directory / (record["jobId"] + ".out")).unlink(missing_ok=True)
                (directory / (record["jobId"] + ".json")).unlink(missing_ok=True)

    def validate_request(self, request):
        require(request.get("vmId") == self.c["vmId"] and
                request.get("generation") == self.c["generation"], "Stale VM/generation")
        require(re.fullmatch(r"[A-Za-z0-9_-]{1,128}", request.get("operationId", "")),
                "Operation ID required")

    def respond(self, request):
        self.diagnostic_stage = "request"
        try:
            return dict(ok=True, result=self.handle(request))
        except Exception as error:
            return failure_response(error, self.diagnostic_stage)

    def require_no_connect_operation(self):
        require(not (self.root / "connect-operation.json").exists(), "T3 account approval is pending")
        path = self.root / "connect-activation.json"
        if path.exists():
            value = json.loads(path.read_text())
            require(not (value.get("vmId") == self.c["vmId"] and
                         value.get("generation") == self.c["generation"] and
                         value.get("state") in ("pending", "restarting") and
                         value.get("deadline", 0) > time.time()),
                    "T3 Connect activation is pending")

    def resume_local(self, request, cancel_drain=False):
        operation = request["operationId"]
        require(request.get("deletionNotCommitted") is True,
                "Local resume requires confirmation that deletion is not committed")
        existing = self.s["receipts"].get(operation)
        if existing and existing["type"] == "RuntimeResumed" and self.s["phase"] == "Ready":
            rollback = (not request.get("frozenReceiptId") and not request.get("frozenOperationId") and
                        existing.get("frozenOperationId") == operation)
            require(rollback or existing.get("frozenReceiptId") == request.get("frozenReceiptId") and
                    existing.get("frozenOperationId") == request.get("frozenOperationId"),
                    "Resume operation was reused with another frozen receipt")
            return existing
        intent = dict(operationId=operation, frozenReceiptId=request.get("frozenReceiptId"),
                      frozenOperationId=request.get("frozenOperationId"))
        rollback = not intent["frozenReceiptId"] and not intent["frozenOperationId"]
        if self.s["phase"] == "Resuming":
            previous = self.s.get("resumeIntent") or {}
            if rollback and previous.get("operationId") == previous.get("frozenOperationId") == operation:
                intent = previous
            require(self.s.get("resumeIntent") == intent, "Another operation owns the local resume")
        else:
            require(self.s["phase"] == "Frozen" or cancel_drain and self.s["phase"] == "Fenced",
                    "Local resume requires a frozen generation")
            stop = self.s.get("fenceOperation")
            receipt = self.s["receipts"].get(stop)
            if receipt:
                if rollback and operation == stop:
                    # An SSH timeout can hide a completed stop receipt from its own caller.
                    intent.update(frozenReceiptId=receipt["receiptId"], frozenOperationId=stop)
                require(receipt["type"] == "PrimaryQuiesced" and receipt.get("storageLayout") == 3 and
                        receipt["receiptId"] == intent["frozenReceiptId"] and stop == intent["frozenOperationId"],
                        "Local resume requires the current frozen receipt")
                self.handle(dict(request, action="receipt-validate", operationId=stop,
                                 receiptId=receipt["receiptId"]))
            else:
                # A failed stop can be explicitly cancelled before it produced a receipt.
                require(stop == operation and not intent["frozenReceiptId"] and not intent["frozenOperationId"],
                        "Only the failed stop operation can cancel its incomplete freeze")
            self.s.update(phase="Resuming", resumeIntent=intent, receipts={})
            self.s.pop("fenceOperation", None)
            self.save()  # Revoke stop/deletion authority before restoring any writer.
        self.adapter.writable()
        self.adapter.thaw()
        self.adapter.start_services()
        self.s.update(phase="Ready", filesystemReadOnly=False, freezeCompleted=False)
        self.s.pop("frozenT3State", None)
        self.s.pop("resumeIntent", None)
        # The receipt's save commits Ready and release proof in one atomic state replacement.
        return self.receipt("RuntimeResumed", operation, storageLayout=3,
                            frozenReceiptId=intent["frozenReceiptId"],
                            frozenOperationId=intent["frozenOperationId"])

    def handle(self, request):
        self.validate_request(request)
        action, operation = request["action"], request["operationId"]
        if action == "status":
            result = dict(schemaVersion=1, type="RuntimeStatus", **self.identity(),
                          phase=self.s["phase"], tasks=self.s["tasks"], revision=self.s["revision"],
                          activityAt=self.s["activityAt"], backup=self.backup_status(),
                          freezeCompleted=self.s.get("freezeCompleted", False),
                          filesystemReadOnly=self.s.get("filesystemReadOnly", False))
            if self.local:
                result["checkpoint"] = self.checkpoint_summary()
            if result["phase"] == "Ready":
                try:
                    self.require_workspace()
                except Blocked as error:
                    return dict(result, phase=error.state, storageError=str(error))
            if request.get("includeWorkInventory") is True:
                try:
                    self.require_no_connect_operation()
                    self.adapter.idle(self.s["tasks"], report_terminal=True)
                    result["workInventory"] = dict(state="IdleCandidate", authoritative=False)
                except Blocked as error:
                    result["workInventory"] = dict(state="BusyOrUnknown", authoritative=False,
                                                   reason=str(error))
                except (OSError, ValueError, subprocess.SubprocessError):
                    result["workInventory"] = dict(state="BusyOrUnknown", authoritative=False,
                                                   reason="Cannot enumerate all live work")
            result["capabilities"] = self.capabilities()
            try:
                result["resources"] = self.resources.sample(self.c)
            except Exception:  # Telemetry never fails status or the heartbeat.
                result["resources"] = dict(schemaVersion=1, vmId=self.c["vmId"],
                                           generation=self.c["generation"], observedAt=self.clock(),
                                           unavailable=dict(sample="sampling_failed"))
            return result
        if action in ("fs-job-start", "fs-job-status", "fs-job-cancel"):
            return self.filesystem_job(action, request)
        if action == "git-check":
            self.diagnostic_stage = "git-preflight"
            require(self.c["kind"] == "ephemeral" and self.s["phase"] == "Ready",
                    "Git preflight requires an admitting ephemeral runtime")
            try:
                evidence = self.git.inspect(self.c.get("repositories", []), self.c["workspace"])
            except Blocked as error:
                raise Blocked(str(error), "AwaitingGitSave") from error
            return dict(schemaVersion=1, type="GitSaveCandidate", **self.identity(),
                        operationId=operation, repositories=evidence, deletionEligible=False)
        if action == "bootstrap":
            require(self.s["phase"] in ("New", "Ready"), "Cannot bootstrap frozen runtime")
            if self.local_only:
                self.adapter.mount_local(create=True)
            elif self.local:
                self.adapter.mount_local(create=True)
                self.adapter.try_mount_retained()
            elif self.c["kind"] == "primary":
                self.adapter.mount(self.c["volume"])
                # Also rolls back a migration that never reached cutover, whatever the layout.
                self.adapter.migrate_layout(self.local and self.c.get("migrateStorageLayout") is True)
            else:
                self.adapter.ephemeral()
            self.adapter.layout()
            if self.local:
                # Restore or keep the checkout tree before Ready; a missing checkpoint blocks here.
                self.adapter.attach_repos(restore=self.s["phase"] == "New")
            if self.c["kind"] == "ephemeral":
                self.git.prepare(self.c.get("repositories", []), self.c["workspace"])
            self.scratch("resume")  # Initial clones get their build-output mounts before T3 starts.
            self.s["phase"] = "Ready"
            self.save()
            extra = {}
            if self.local_only:
                extra["storageLayout"] = 3
            return self.receipt("BootstrapReady", operation, toolchainReinstalled=False, **extra)
        if action == "task-start":
            require(self.s["phase"] == "Ready", "Admissions fenced")
            self.require_workspace()
            task_id = request["taskId"]
            require(re.fullmatch(r"[A-Za-z0-9_-]{1,128}", task_id), "Invalid task ID")
            require(task_id not in self.s["tasks"],
                    "Task ID already admitted; never replay ambiguous commands")
            argv = request.get("argv")
            require(isinstance(argv, list) and argv and all(isinstance(a, str) and "\0" not in a for a in argv),
                    "Task requires argv, not shell text")
            lease = request.get("leaseSeconds", 300)
            require(isinstance(lease, int) and 1 <= lease <= 3600, "Lease must be 1..3600 seconds")
            self.s["tasks"][task_id] = dict(state="LaunchIntent", expiresAt=self.clock() + lease)
            self.save()  # Persist before side effects: an ambiguous launch cannot be replayed.
            unit = self.adapter.launch(task_id, argv)
            self.s["tasks"][task_id].update(state="Running", unit=unit)
            self.s["activityAt"] = self.clock()
            self.save()
            return dict(type="TaskAdmitted", taskId=task_id, unit=unit, **self.identity())
        if action in ("task-renew", "task-complete"):
            require(self.s["phase"] == "Ready", "Admissions and task mutations fenced")
            task = self.s["tasks"].get(request.get("taskId"))
            require(task is not None, "Unknown task")
            if action == "task-complete":
                require(not self.adapter.task_running(task), "Task still running")
                task["state"] = "Completed"
            else:
                lease = request.get("leaseSeconds", 300)
                require(isinstance(lease, int) and 1 <= lease <= 3600, "Invalid lease")
                require(task["state"] == "Running", "Task not renewable")
                task["expiresAt"] = self.clock() + lease
            self.save()
            return dict(type="TaskUpdated", **self.identity())
        if action == "activity":
            require(self.s["phase"] == "Ready", "Runtime fenced")
            require(request.get("source") in ("user-input", "task-progress"),
                    "Keepalive, passive sockets, probes and logs are not useful activity")
            if request["source"] == "task-progress":
                task = self.s["tasks"].get(request.get("taskId"))
                require(task and task["state"] == "Running" and self.adapter.task_running(task),
                        "Useful task progress requires a registered live task")
            self.s["activityAt"] = self.clock()
            self.save()
            return dict(type="UsefulActivity", **self.identity())
        if action == "release-t3-terminals":
            require(self.s["phase"] == "Ready", "Admissions fenced")
            self.require_no_connect_operation()
            return dict(type="T3TerminalsReleased", **self.identity(), operationId=operation,
                        **self.adapter.release_t3_terminals(self.s["tasks"]))
        if action == "cancel-drain":
            self.diagnostic_stage = "cancel-drain"
            if self.local_only:
                self.resume_local(dict(request, deletionNotCommitted=True), cancel_drain=True)
                return dict(type="DrainCancelled", **self.identity())
            require(self.s["phase"] == "Fenced" and self.s.get("fenceOperation") == operation,
                    "Only an unfrozen pending drain can be cancelled")
            self.adapter.thaw()
            self.scratch("resume")
            self.s["phase"] = "Ready"
            self.s.pop("fenceOperation", None)
            self.s.pop("reposCheckpoint", None)
            self.save()
            return dict(type="DrainCancelled", **self.identity())
        if action == "resume":
            self.diagnostic_stage = "resume"
            if self.local_only:
                return self.resume_local(request)
            require(self.s["phase"] == "Frozen" and self.s.get("fenceOperation") == operation and
                    request.get("deletionNotCommitted") is True,
                    "Only an explicitly cancelled, not-delete-committed frozen VM can resume")
            self.s["phase"] = "Resuming"
            self.s["receipts"] = {}
            prepared = self.s.pop("preparedBackup", None)
            self.s.pop("fenceOperation", None)
            self.s.pop("reposCheckpoint", None)
            self.save()  # Revoke all deletion receipts durably before allowing a single write.
            if prepared:
                (self.root / prepared["objectId"]).unlink(missing_ok=True)
            if self.s.get("filesystemReadOnly", True):
                self.adapter.writable()
            self.scratch("resume")
            self.adapter.thaw()
            self.adapter.start_services()
            self.s["phase"] = "Ready"
            self.s["filesystemReadOnly"] = False
            self.s["freezeCompleted"] = False
            self.s.pop("frozenT3State", None)
            self.save()
            return self.receipt("RuntimeResumed", operation)
        if action in ("quiesce", "git-save", "discard"):
            self.diagnostic_stage = "freeze-guard"
            self.require_no_connect_operation()
            require(request.get("gatewayAdmissionsFenced") is True and
                    request.get("unobservableToolsAbsent") is True,
                    "Fence gateway/in-flight mutations and verify no unobservable tools before shutdown")
            if self.c["kind"] == "ephemeral":
                require(action in ("git-save", "discard"), "Ephemeral requires Git save or explicit discard")
            else:
                require(action == "quiesce", "Primary requires retained-volume quiescence")
            require(not self.local_only or not request.get("backupRequired"),
                    "Local-only workspace does not support retained-volume backup")
            if self.s.get("fenceOperation") not in (None, operation):
                raise Blocked("Another operation owns the freeze; stale operation")
            # Folder size and deletion jobs must have exited before any freeze evidence is taken.
            self.stop_filesystem_jobs()
            existing = self.s["receipts"].get(operation)
            if existing and existing["type"] in ("GitSaved", "DiscardAuthorized", "PrimaryQuiesced"):
                require(existing["type"] == {"git-save": "GitSaved", "discard": "DiscardAuthorized",
                                             "quiesce": "PrimaryQuiesced"}[action],
                        "Operation ID already has another receipt type")
                self.handle(dict(request, action="receipt-validate", receiptId=existing["receiptId"]))
                return existing
            sequence = request.get("t3SnapshotSequence")
            require(type(sequence) is int and sequence >= 0, "Authenticated T3 snapshot sequence required")
            if self.s.get("freezeCompleted"):
                require(sequence == self.s["freezeHttpSequence"], "Stale freeze snapshot sequence")
                self.diagnostic_stage = "idle-after-freeze"
                self.adapter.idle(self.s["tasks"])
                self.diagnostic_stage = "verify-fence"
                self.adapter.verify_fence()
                previous = self.s["frozenT3State"]
                expected = previous["applicationSequence"] if previous else None
                self.diagnostic_stage = "t3-final-snapshot"
                require(self.adapter.verify_t3_snapshot(expected) == previous,
                        "Frozen T3 state changed after quiescence")
                if self.local:
                    self.diagnostic_stage = "repos-checkpoint-verify"
                    checkpoint = self.s.get("reposCheckpoint")
                    require(checkpoint and checkpoint["operationId"] == operation,
                            "Final checkout checkpoint is missing for this operation")
                    self.adapter.verify_checkpoint(checkpoint, operation)
            else:
                self.s["fenceOperation"] = operation
                self.s["phase"] = "Fenced"
                self.save()
                if self.local:
                    # Its Git children run as the coding user outside the work slice, and a save
                    # published after this fence would supersede the final checkpoint.
                    self.diagnostic_stage = "periodic-checkpoint-stop"
                    self.adapter.stop_periodic_checkpoints()
                # The helper acts as root over the checkout; it stops before any idle evidence.
                self.diagnostic_stage = "scratch-suspend"
                self.scratch("suspend")
                # Check both before and after the kernel freeze to close the task-start race.
                self.diagnostic_stage = "idle-before-freeze"
                self.adapter.idle(self.s["tasks"])
                self.diagnostic_stage = "kernel-freeze"
                self.adapter.freeze()
                self.s.update(phase="Frozen", filesystemReadOnly=False, freezeHttpSequence=sequence)
                self.save()
                self.diagnostic_stage = "idle-after-freeze"
                self.adapter.idle(self.s["tasks"])
                self.diagnostic_stage = "t3-snapshot"
                self.adapter.verify_t3_snapshot(sequence)
                self.diagnostic_stage = "stop-services"
                self.adapter.stop_services()
                self.diagnostic_stage = "scratch-unmount"
                self.s["scratchUnmount"] = self.scratch("detach")
                self.save()
                self.diagnostic_stage = "idle-after-stop"
                self.adapter.idle(self.s["tasks"])
                self.diagnostic_stage = "t3-final-snapshot"
                final_t3 = self.adapter.verify_t3_snapshot(None)
                if self.local:
                    # The VM disk is lost with the VM: the retained volume must hold the final tree
                    # before anything becomes read-only. A failure leaves the VM and its files intact.
                    checkpoint = self.s.get("reposCheckpoint")
                    if checkpoint and checkpoint["operationId"] == operation:
                        # Writers stayed fenced since this operation saved (resume and cancel-drain
                        # drop it), and a retry after the read-only remount could not save again.
                        self.diagnostic_stage = "repos-checkpoint-verify"
                        self.adapter.verify_checkpoint(checkpoint, operation)
                    else:
                        self.diagnostic_stage = "repos-checkpoint"
                        self.s["reposCheckpoint"] = self.adapter.checkpoint_repos(operation)
                        self.save()
                self.s["filesystemReadOnly"] = True
                self.save()
                self.diagnostic_stage = "remount-readonly"
                self.adapter.readonly()
                self.diagnostic_stage = "verify-fence"
                self.adapter.verify_fence()
                self.s.update(freezeCompleted=True, frozenT3State=final_t3)
                self.save()
            if action == "git-save":
                try:
                    self.diagnostic_stage = "git-inspect"
                    evidence = self.git.inspect(self.c.get("repositories", []), self.c["workspace"])
                    # A second full inspection catches mutations during remote evidence collection.
                    self.diagnostic_stage = "git-reinspect"
                    require(evidence == self.git.inspect(self.c["repositories"], self.c["workspace"]),
                            "Checkout changed during verification")
                except Blocked as error:
                    raise Blocked(str(error), "AwaitingGitSave") from error
                return self.receipt("GitSaved", operation, repositories=evidence,
                                    ignoredDataAcknowledged=True, ignoredDataPreserved=False,
                                    t3State=self.s["frozenT3State"],
                                    t3SnapshotSequence=self.s["freezeHttpSequence"])
            if action == "discard":
                require(request.get("acknowledgeLostIgnoredAndRootData") is True and
                        request.get("authorizedDiscard") is True,
                        "Explicit authorized discard and ignored/root-data acknowledgement required")
                return self.receipt("DiscardAuthorized", operation, ignoredDataPreserved=False,
                                    t3State=self.s["frozenT3State"],
                                    t3SnapshotSequence=self.s["freezeHttpSequence"])
            backup = None
            if request.get("backupRequired") or self.c.get("requireFreshBackup"):
                backup = self.backup(operation)
                require(backup["type"] == "PrimaryBackup",
                        "Encrypted backup awaits durable off-host acknowledgement; export then backup-ack")
            if self.local_only:
                return self.receipt("PrimaryQuiesced", operation, storageLayout=3, unmounted=False,
                                    t3State=self.s["frozenT3State"],
                                    t3SnapshotSequence=self.s["freezeHttpSequence"])
            self.adapter.unmount()
            self.s["phase"] = "Quiesced"
            self.save()
            local = dict(storageLayout=2, checkpoint=self.s["reposCheckpoint"]) if self.local else {}
            return self.receipt("PrimaryQuiesced", operation, filesystemUuid=
                                self.c["volume"]["filesystemUuid"], unmounted=True, backup=backup,
                                scratchMounts=self.s.get("scratchUnmount"), **local,
                                t3State=self.s["frozenT3State"],
                                t3SnapshotSequence=self.s["freezeHttpSequence"])
        if action == "receipt-validate":
            receipt = self.s["receipts"].get(operation)
            require(receipt and receipt["type"] in ("GitSaved", "DiscardAuthorized", "PrimaryQuiesced")
                    and receipt["receiptId"] == request.get("receiptId"), "Stale receipt")
            require(self.s.get("fenceOperation") == operation, "Freeze operation changed")
            self.adapter.idle(self.s["tasks"])
            self.adapter.verify_fence(unmounted=receipt["type"] == "PrimaryQuiesced" and not self.local_only)
            if self.local_only:
                require(receipt.get("storageLayout") == 3 and receipt.get("unmounted") is False and
                        not any(key in receipt for key in ("filesystemUuid", "volume", "checkpoint", "backup")),
                        "Invalid local-only quiescence receipt")
                require(self.s["phase"] == "Frozen" and self.s.get("freezeCompleted") and
                        self.s.get("filesystemReadOnly") and
                        self.adapter.verify_t3_snapshot(None) == self.s["frozenT3State"],
                        "Local-only quiescence state changed")
            if self.local and receipt["type"] == "PrimaryQuiesced":
                checkpoint = self.s.get("reposCheckpoint")
                require(receipt.get("storageLayout") == 2 and checkpoint and
                        checkpoint["operationId"] == operation and receipt.get("checkpoint") == checkpoint,
                        "Quiescence receipt lacks the final checkout checkpoint")
            if self.c["kind"] == "ephemeral" and receipt["type"] == "GitSaved":
                require(self.git.inspect(self.c["repositories"], self.c["workspace"]) ==
                        receipt["repositories"], "Checkout or remote changed since save receipt")
            return dict(type="ReceiptValid", receiptId=receipt["receiptId"], **self.identity(),
                        operationId=operation)
        if action == "backup":
            require(not self.local_only, "Local-only workspace does not support retained-volume backup")
            require(self.s["phase"] == "Frozen", "Backup requires a frozen, stopped, read-only primary")
            return self.backup(operation)
        if action == "backup-ack":
            require(not self.local_only, "Local-only workspace does not support retained-volume backup")
            require(self.c["kind"] == "primary" and self.s["phase"] == "Frozen",
                    "Only a frozen primary accepts an off-host backup acknowledgement")
            prepared = self.s.get("preparedBackup")
            require(prepared and prepared["operationId"] == operation and
                    request.get("preparedReceiptId") == prepared["receiptId"] and
                    request.get("ciphertextSha256") == prepared["ciphertextSha256"],
                    "Stale backup acknowledgement or ciphertext mismatch")
            require(request.get("durablyStoredOffHost") is True and
                    request.get("destinationIdentity") == prepared["destinationIdentity"] and
                    request.get("independentRecoveryKeyConfirmed") is True,
                    "Authenticated off-host durability and independent recovery key confirmation required")
            result = self.receipt("PrimaryBackup", operation, **{
                key: value for key, value in prepared.items() if key not in {
                    "schemaVersion", "type", "vmId", "generation", "kind", "operationId", "revision",
                    "issuedAt", "receiptId", "freshness", "verifiedAt"}},
                freshness="VerifiedOffHost", verifiedAt=self.clock())
            self.s["lastBackup"] = result
            self.s.pop("preparedBackup", None)
            self.save()
            (self.root / prepared["objectId"]).unlink(missing_ok=True)
            return result
        if action == "restore":
            require(not self.local_only, "Local-only workspace does not support retained-volume restore")
            require(self.c["kind"] == "primary" and self.s["phase"] == "New",
                    "Restore only into a new, separate primary target")
            return self.restore(request)
        raise Blocked("Unknown action")

    def checkpoint_summary(self):
        """Freshness of the layout 2 checkout checkpoint; never fails status or the heartbeat."""
        try:
            value = self.adapter.checkpoint_status()
        except Exception:
            return dict(state="Unavailable")
        interval = checkpoint_interval(self.c)
        result = dict(state="Missing", intervalSeconds=interval)
        if value.get("state") == "unavailable":
            return dict(result, state="Unavailable",
                        reason=str(value.get("reason") or "Retained checkpoint volume is unavailable")[:200])
        if value.get("state") == "corrupt":
            return dict(result, state="Failed", reason=str(value.get("reason") or "Checkpoint store is corrupt")[:200])
        completed = value.get("completedAt") if value.get("state") == "ready" else None
        if type(completed) is int:
            completed_at = completed / 1e9
            result.update(checkpointId=value.get("checkpointId"), completedAt=completed_at,
                          state="Fresh" if self.clock() - completed_at <= CHECKPOINT_STALE_FACTOR * interval
                          else "Stale")
        attempt = value.get("lastAttempt")
        if isinstance(attempt, dict) and type(attempt.get("at")) is int and \
                attempt.get("outcome") in ("succeeded", "deferred", "failed"):
            result["lastAttempt"] = dict(at=attempt["at"] / 1e9, outcome=attempt["outcome"])
            if attempt.get("reason"):
                result["lastAttempt"]["reason"] = str(attempt["reason"])[:200]
            # A deferred save (the tree kept changing) only ages the checkpoint toward Stale.
            if attempt["outcome"] == "failed" and (type(completed) is not int or attempt["at"] > completed):
                result.update(state="Failed", reason=result["lastAttempt"].get("reason", "Checkpoint failed"))
        return result

    def backup_status(self):
        if self.local_only:
            return dict(state="Unsupported", reason="Local-only system disk has no retained-volume backup")
        if self.c["kind"] == "ephemeral":
            return dict(state="Forbidden")
        last = self.s.get("lastBackup")
        result = dict(state="NotConfigured" if not self.c.get("backup") else "NeverBackedUp")
        if last:
            maximum_age = self.c.get("backup", {}).get("maxAgeSeconds", 86400)
            result.update(state="Fresh" if self.clock() - last["verifiedAt"] <= maximum_age
                          and self.clock() <= last["retentionUntil"] else "Stale",
                          verifiedAt=last["verifiedAt"], receiptId=last["receiptId"],
                          retentionUntil=last["retentionUntil"])
        if self.s.get("preparedBackup"):
            result["state"] = "AwaitingOffHostAcknowledgement"
        elif self.s.get("backupFreshness") == "Failed":
            result["state"] = "Failed"
        return result

    def backup(self, operation):
        require(not self.local_only, "Local-only workspace does not support retained-volume backup")
        require(self.c["kind"] == "primary", "No ephemeral backup capability")
        require(self.s.get("freezeCompleted"), "Backup requires completed service/data quiescence")
        policy = self.c.get("backup")
        require(policy and policy.get("recipient") and policy.get("keyRecoveryId"),
                "Independent age recipient and recoverable external key reference required")
        require(policy.get("retentionDays", 0) > 0, "Explicit retention policy required")
        last = self.s.get("lastBackup")
        if (last and self.s["receipts"].get(operation) == last and last["operationId"] == operation
                and last["freshness"] in ("VerifiedOffHost", "VerifiedUpload")):
            return last
        prepared = self.s.get("preparedBackup")
        if prepared:
            require(prepared["operationId"] == operation, "Another backup awaits off-host acknowledgement")
            return prepared
        streaming = policy.get("transport") == "management-ssh-stream"
        require(policy.get("destinationIdentity") not in (None, "", self.c["vmId"]),
                "Independent off-host destination required")
        transport = None if streaming else SshArchive(policy, self.root, self.identity())
        source = Path(self.c["workspace"])
        scope, layout = None, {}
        if self.local:
            # The live checkout tree is on the VM disk; the final checkpoint stands for it.
            checkpoint = self.s.get("reposCheckpoint")
            require(checkpoint, "Backup requires the final checkout checkpoint")
            self.adapter.verify_checkpoint(checkpoint, checkpoint["operationId"])
            scope = self.adapter.backup_scope()
            layout = dict(storageLayout=2, checkpoint=dict(checkpointId=checkpoint["checkpointId"],
                                                           manifestSha256=checkpoint["manifestSha256"]))
            require(dict(checkpointId=scope.checkpoint_id, manifestSha256=scope.manifest_sha) ==
                    layout["checkpoint"], "Backup checkpoint is not the final checkout checkpoint")
        validate_backup_tree(source, scope)
        hashes = representative_hashes(source, scope)
        require(hashes, "No representative files available for backup verification")
        object_id = str(uuid.uuid4()) + ".tar.age"
        encrypted = self.root / object_id
        try:
            # Only encrypted bytes leave the VM. Never put private encryption keys in the VM image.
            encrypt_archive(source, encrypted, policy["recipient"], scope=scope)
            if self.local:
                self.adapter.verify_checkpoint(checkpoint, checkpoint["operationId"])
            sha = file_hash(encrypted)
            if transport:
                transport.upload(encrypted, object_id, sha)
            now = self.clock()
            receipt = self.receipt("PrimaryBackupPrepared" if streaming else "PrimaryBackup",
                                  operation, objectId=object_id,
                                  ciphertextSha256=sha, representativeHashes=hashes,
                                  destinationIdentity=policy["destinationIdentity"],
                                  sourceVolumeId=self.c["volume"]["providerVolumeId"],
                                  sourceFilesystemUuid=self.c["volume"]["filesystemUuid"],
                                  volumeOwner=self.c["volume"]["owner"], **layout,
                                  keyRecoveryId=policy["keyRecoveryId"],
                                  retentionUntil=now + policy["retentionDays"] * 86400,
                                  freshness="AwaitingOffHostAcknowledgement" if streaming else "VerifiedUpload",
                                  verifiedAt=None if streaming else now,
                                  providerVolumeEncryptionClaim=False)
            self.s["preparedBackup" if streaming else "lastBackup"] = receipt
            self.s.pop("backupFreshness", None)
            self.save()
            return receipt
        except Blocked:
            self.s["backupFreshness"] = "Failed"
            self.save()
            raise
        finally:
            if not self.s.get("preparedBackup"):
                encrypted.unlink(missing_ok=True)

    def restore(self, request):
        require(not self.local_only and request.get("backupReceipt", {}).get("storageLayout") != 3,
                "Local-only workspace does not support retained-volume restore")
        source = request.get("backupReceipt", {})
        require(request.get("authorizedRestore") is True, "Explicit restore authorization required")
        require(source.get("type") == "PrimaryBackup" and source.get("kind") == "primary",
                "A primary backup receipt is required")
        target = self.c["volume"]
        require(source.get("sourceVolumeId") != target["providerVolumeId"],
                "Restore target must be a separate volume")
        require(source.get("sourceFilesystemUuid") != target["filesystemUuid"],
                "Restore target must have its own filesystem UUID")
        require({k: v for k, v in source.get("volumeOwner", {}).items() if k != "providerVolumeId"} ==
                {k: v for k, v in target["owner"].items() if k != "providerVolumeId"},
                "Backup source and restore target ownership differ")
        require(source.get("receiptId") == digest({k: v for k, v in source.items() if k != "receiptId"}),
                "Backup receipt corrupt")
        require(source.get("freshness") in ("VerifiedOffHost", "VerifiedUpload") and
                source.get("representativeHashes"), "A verified off-host backup with hashes is required")
        # Changing the storage layout is a migration, never a side effect of a restore.
        require((source.get("storageLayout") == 2) == self.local,
                "Backup storage layout differs from the restore target")
        require(not self.local or isinstance(source.get("checkpoint"), dict),
                "Backup lacks the final checkout checkpoint")
        require(request.get("independentRecoveryKeyConfirmed") is True,
                "Restore decryption must occur off VM with the independent recovery key")
        if self.local:
            self.adapter.mount_local(create=True)
            self.adapter.mount_retained(target)
        else:
            self.adapter.mount(target)
        workspace = Path(self.c["workspace"])
        allowed = {".municode-volume.json", "lost+found"}
        if self.local:
            allowed.add(LAYOUT_MARKER)
        require(set(p.name for p in workspace.iterdir()) <= allowed,
                "Restore target is not empty")
        lost = workspace / "lost+found"
        require(not lost.exists() or not any(lost.iterdir()), "Restore target lost+found is not empty")
        self.s["restoreSource"] = source
        self.s["restoreOperation"] = request["operationId"]
        self.s["phase"] = "RestoreReady"
        self.save()
        return self.receipt("RestoreImportReady", request["operationId"],
                            sourceBackupReceiptId=source["receiptId"],
                            targetVolumeId=target["providerVolumeId"])

    def restore_import(self, operation, stream):
        require(not self.local_only, "Local-only workspace does not support retained-volume restore")
        require(self.c["kind"] == "primary" and self.s["phase"] == "RestoreReady" and
                self.s["restoreOperation"] == operation, "No authenticated restore admission")
        if self.local:
            self.adapter.verify_local_mount(writable=True)
            self.adapter.verify_retained_mount()
        else:
            self.require_workspace()
        source = self.s["restoreSource"]
        target = self.c["volume"]
        workspace = Path(self.c["workspace"])
        self.s["phase"] = "Restoring"
        self.save()  # A partial restore is never automatically replayed over nonempty data.
        try:
            links = {}
            with tarfile.open(fileobj=stream, mode="r|") as archive:
                for member in archive:
                    require(member.name.startswith("data/") or member.name == "data",
                            "Unexpected archive member")
                    member.name = member.name.removeprefix("data").lstrip("/")
                    if not member.name or member.name in (".municode-volume.json", LAYOUT_MARKER):
                        continue  # Both name the source volume; the target has or gets its own.
                    require(Path(member.name).parts and Path(member.name).parts[0] != "lost+found",
                            "Archive contains filesystem metadata")
                    checkpoint_store_member = self.local and Path(member.name).parts[0] == CHECKPOINT_STORE
                    require(not checkpoint_store_member or member.isfile() or member.isdir(),
                            "Archive checkpoint store contains links")
                    if member.issym():
                        # Validate the destination without following the archived link target.
                        checked = tarfile.data_filter(member.replace(linkname="."), workspace)
                        path = (workspace / checked.name).resolve()
                        require(under(path, workspace) and path not in links and member.linkname,
                                "Invalid or duplicate archive symlink")
                        links[path] = member.linkname
                        continue
                    if member.islnk():
                        require(member.linkname.startswith("data/"), "Unexpected hardlink target")
                        member.linkname = member.linkname.removeprefix("data/")
                        linked_file = (workspace / member.linkname).resolve()
                        require(under(linked_file, workspace) and linked_file.relative_to(workspace).parts and
                                linked_file.relative_to(workspace).parts[0] not in
                                (".municode-volume.json", "lost+found"),
                                "Archive hardlink targets volume ownership metadata")
                        require(linked_file.is_file() and not (workspace / member.linkname).is_symlink(),
                                "Archive hardlink must reference an already restored regular file")
                    archive.extract(member, Path(RETAINED_ROOT) if checkpoint_store_member else workspace,
                                    filter="data")
            for relative, expected in source["representativeHashes"].items():
                relative_path = Path(relative)
                root = Path(RETAINED_ROOT) if relative_path.parts and relative_path.parts[0] == CHECKPOINT_STORE \
                    else workspace
                file = root / relative_path
                require(under(file, root) and not file.is_symlink() and
                        file_hash(file) == expected, "Restored representative file hash mismatch")
            require(all(not path.exists() and not path.is_symlink() and
                        not any(parent in links for parent in path.parents) for path in links),
                    "Archive symlink conflicts with restored data or another link")
            for path in links:
                path.parent.mkdir(parents=True, exist_ok=True)
            adopted = {}
            if self.local:
                # The bootstrap that follows restores the checkout tree from this checkpoint.
                adopted = dict(storageLayout=2, checkpoint=self.adapter.adopt_checkpoint(source, operation))
            self.adapter.restore_ownership()
            self.adapter.layout()
            require(all(not path.exists() and not path.is_symlink() for path in links),
                    "Archive symlink conflicts with managed workspace layout")
            for path, link_target in links.items():
                os.symlink(link_target, path)
                os.chown(path, self.c["uid"], self.c["gid"], follow_symlinks=False)
            os.sync()
            self.s["phase"] = "New"
            self.save()
            return self.receipt("PrimaryRestored", operation,
                                sourceBackupReceiptId=source["receiptId"],
                                targetVolumeId=target["providerVolumeId"],
                                representativeHashesVerified=True, **adopted)
        except Exception:
            self.s["phase"] = "RestoreFailed"
            self.save()
            raise

    def export_backup(self, receipt_id, stream):
        require(not self.local_only, "Local-only workspace does not support retained-volume backup")
        require(self.c["kind"] == "primary" and self.s["phase"] == "Frozen",
                "Backup export only available on a frozen primary")
        receipt = self.s.get("preparedBackup")
        require(receipt and receipt["receiptId"] == receipt_id, "Stale backup export receipt")
        self.adapter.verify_fence()
        encrypted = self.root / receipt["objectId"]
        require(file_hash(encrypted) == receipt["ciphertextSha256"], "Prepared backup corrupted")
        with encrypted.open("rb") as source:
            shutil.copyfileobj(source, stream)


def file_hash(path):
    result = hashlib.sha256()
    with Path(path).open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            result.update(chunk)
    return result.hexdigest()


BACKUP_EXCLUDED = (".municode-volume.json", "lost+found", LAYOUT_MARKER)


class LocalBackupScope:
    """Include only the committed checkpoint from the separate retained volume.

    The VM-local workspace, including T3 state, home and live checkouts, is never archived.
    The checkpoint store contributes only its current pointer, manifest and objects; unfinished
    saves, the lock, attempt status, older checkpoints and source layout marker stay behind."""
    def __init__(self, checkpoint, store_root):
        self.checkpoint_id = checkpoint["checkpointId"]
        self.manifest_sha = checkpoint["manifestSha256"]
        store = Path(CHECKPOINT_STORE)
        self.store_root = Path(store_root)
        self.files = {store / name for name in checkpoint["files"]}
        self.directories = {store, *(store / name for name in checkpoint["directories"])} | \
            {parent for path in self.files for parent in path.parents if parent != Path(".")}

    def include(self, relative, info):
        if relative == Path(LAYOUT_MARKER) or not relative.parts or relative.parts[0] != CHECKPOINT_STORE:
            return False
        return relative in (self.directories if stat.S_ISDIR(info.st_mode) else self.files)

    def enter(self, relative):
        return relative == Path(CHECKPOINT_STORE)

    def external_entries(self):
        relative_paths = self.directories | self.files
        entries = []
        for relative in sorted(relative_paths, key=lambda path: path.as_posix()):
            actual = self.store_root / relative.relative_to(Path(CHECKPOINT_STORE))
            info = actual.lstat()
            require(stat.S_ISDIR(info.st_mode) or stat.S_ISREG(info.st_mode),
                    "Checkpoint archive contains unsupported entries")
            entries.append((actual, relative))
        return entries


def backup_paths(source, scope=None):
    """Sorted one-filesystem walk; a LocalBackupScope limits layout 2 archives to checkpoints."""
    root = Path(source)
    info = root.lstat()
    device = info.st_dev
    yield root, info
    pending = [iter([root / name for name in sorted(os.listdir(root)) if name not in BACKUP_EXCLUDED])]
    while pending:
        path = next(pending[-1], None)
        if path is None:
            pending.pop()
            continue
        info = path.lstat()
        relative = path.relative_to(root)
        if scope is not None and not scope.include(relative, info):
            continue
        yield path, info
        if stat.S_ISDIR(info.st_mode) and info.st_dev == device and (scope is None or scope.enter(relative)):
            pending.append(iter([path / name for name in sorted(os.listdir(path))]))


def write_backup_archive(source, stream, scope=None):
    lost = Path(source) / "lost+found"
    require(not lost.is_symlink() and (not lost.exists() or lost.is_dir() and not any(lost.iterdir())),
            "Backup filesystem metadata is unsafe or contains recovered data")
    with tarfile.open(fileobj=stream, mode="w|") as archive:
        for path, _ in backup_paths(source, scope):
            relative = path.relative_to(source)
            archive.add(path, arcname="data" if relative == Path(".") else "data/" + relative.as_posix(),
                        recursive=False)
        if scope is not None:
            for path, relative in scope.external_entries():
                archive.add(path, arcname="data/" + relative.as_posix(), recursive=False)


def encrypt_archive(source, output, recipient, scope=None):
    process = None
    try:
        process = subprocess.Popen(["age", "--encrypt", "--recipient", recipient,
                                    "--output", str(output)], stdin=subprocess.PIPE,
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        write_backup_archive(source, process.stdin, scope)
        process.stdin.close()
        require(process.wait(timeout=600) == 0, "Age encryption failed")
    except (OSError, subprocess.SubprocessError) as error:
        raise Blocked("Age encryption unavailable or failed") from error
    finally:
        if process and process.poll() is None:
            process.kill()  # Only the exact encryption helper, never a user task.
            process.wait()


def validate_backup_tree(source, scope=None):
    for _, info in backup_paths(source, scope):
        mode = info.st_mode
        require(stat.S_ISREG(mode) or stat.S_ISDIR(mode) or stat.S_ISLNK(mode),
                "Backup contains unsupported live socket/device/FIFO")
    if scope is not None:
        scope.external_entries()


def representative_hashes(root, scope=None):
    files = sorted(p for p, info in backup_paths(root, scope) if stat.S_ISREG(info.st_mode)
                   and under(p, root) and p.name != ".municode-volume.json")
    first_per_category = {}
    for path in files:
        first_per_category.setdefault(path.relative_to(root).parts[0], path)
    representatives = list(dict.fromkeys([*first_per_category.values(), *files]))[:64]
    result = {str(p.relative_to(root)): file_hash(p) for p in representatives}
    if scope is not None:
        for path, relative in scope.external_entries():
            if stat.S_ISREG(path.lstat().st_mode) and len(result) < 64:
                result[relative.as_posix()] = file_hash(path)
    return result


class SshArchive:
    """Concrete pinned-SSH off-host ciphertext transport; no operator endpoints in source."""
    def __init__(self, policy, state_dir, identity):
        self.policy = policy
        require(policy.get("destinationIdentity") not in
                (None, "", identity["vmId"]), "Independent off-host destination required")
        host = policy.get("host", "")
        require(re.fullmatch(r"[a-zA-Z0-9.-]+", host), "Invalid backup host")
        try:
            addresses = {entry[4][0] for entry in socket.getaddrinfo(host, 22)}
            local = {"127.0.0.1", "::1", *socket.gethostbyname_ex(socket.gethostname())[2]}
        except OSError as error:
            raise Blocked("Cannot resolve independent backup host") from error
        require(addresses and not addresses & local and
                all(not ipaddress.ip_address(a).is_loopback and not ipaddress.ip_address(a).is_unspecified
                    for a in addresses), "Backup destination must be off-host")
        require(re.fullmatch(r"[a-z_][a-z0-9_-]*", policy.get("user", "")), "Invalid SSH backup user")
        require(re.fullmatch(r"/[A-Za-z0-9_./-]+", policy.get("directory", "")) and
                ".." not in policy["directory"], "Absolute backup directory required")
        for name in ("knownHostsFile", "sshIdentityFile"):
            path = Path(policy.get(name, ""))
            require(path.is_file() and path.stat().st_uid == 0 and not path.stat().st_mode & 0o022,
                    "Root-owned pinned SSH files required")
        self.ssh = ["ssh", "-oBatchMode=yes", "-oStrictHostKeyChecking=yes",
                    "-oIdentitiesOnly=yes", "-oUserKnownHostsFile=" + policy["knownHostsFile"],
                    "-i", policy["sshIdentityFile"], policy["user"] + "@" + host]

    def remote_path(self, object_id):
        require(re.fullmatch(r"[a-f0-9-]{36}\.tar\.age", object_id), "Invalid backup object ID")
        return self.policy["directory"] + "/" + object_id

    def upload(self, path, object_id, sha):
        import shlex
        remote = self.remote_path(object_id)
        # Exclusive create, fsync, and server-side checksum. Remote account owns retention policy.
        program = ("import os,sys,hashlib; p=sys.argv[1]; "
                   "f=open(p,'xb'); h=hashlib.sha256(); "
                   "exec('for b in iter(lambda:sys.stdin.buffer.read(1048576),b\\\"\\\"):\\n"
                   " f.write(b); h.update(b)'); f.flush(); os.fsync(f.fileno()); f.close(); "
                   "d=os.open(os.path.dirname(p),os.O_DIRECTORY); os.fsync(d); os.close(d); "
                   "print(h.hexdigest())")
        command = "umask 077; python3 -c " + shlex.quote(program) + " " + shlex.quote(remote)
        with Path(path).open("rb") as stream:
            result = run([*self.ssh, command], stdin=stream)
        require(result == sha, "Off-host encrypted upload checksum mismatch")

    def download(self, object_id, path):
        import shlex
        command = "cat -- " + shlex.quote(self.remote_path(object_id))
        try:
            with Path(path).open("xb") as stream:
                subprocess.run([*self.ssh, command], stdout=stream, stderr=subprocess.DEVNULL,
                               check=True, timeout=600)
        except (OSError, subprocess.SubprocessError) as error:
            raise Blocked("Cannot retrieve encrypted off-host backup") from error


def load_config(path):
    path = Path(path)
    info = path.stat()
    require(info.st_uid == 0 and not info.st_mode & 0o077 and not path.is_symlink(),
            "Configuration must be a root-owned 0600 regular file")
    require(path.is_file(), "Invalid configuration")
    return json.loads(path.read_text())


DEVICE_WAIT_SECONDS = 45


def checkpoint_interval(config):
    value = config.get("checkpointIntervalSeconds", CHECKPOINT_INTERVAL_SECONDS)
    require(type(value) is int and 60 <= value <= 3600, "Checkpoint interval must be 60 to 3600 seconds")
    return value


def checkpoint_periodic(config, state_dir, adapter=None, clock=time.time_ns):
    """Timer-driven checkpoint of the VM-disk checkout tree while the primary is Ready.

    Never takes the control lock: a long control request must not delay checkpoints, and a stop
    waits for the store lock while holding it. The engine rechecks admission under its store
    lock, so no periodic save starts after a stop fenced writers."""
    if config.get("kind") != "primary" or config.get("storageLayout") != 2:
        return dict(action="disabled")
    import repo_checkpoint as checkpoints
    interval = checkpoint_interval(config)
    adapter = adapter or Linux(config)
    state_file = Path(state_dir) / "state.json"
    identity = {key: config[key] for key in ("vmId", "generation", "kind")}

    def admit():
        try:
            value = load_config(state_file)
        except FileNotFoundError:
            raise checkpoints.Deferred("Workspace is not bootstrapped") from None
        if value.get("identity") != identity or value.get("configDigest") != digest(config) or \
                value.get("phase") != "Ready" or \
                any(value.get(key) for key in ("fenceOperation", "freezeCompleted", "filesystemReadOnly")):
            raise checkpoints.Deferred("Workspace is not admitting periodic checkpoints")

    try:
        admit()
    except checkpoints.Deferred as error:
        return dict(action="skipped", reason=error.reason)
    if adapter.try_mount_retained().get("state") != "ready":
        return dict(action="unavailable", reason="Retained checkpoint volume is not mounted and verified")
    marker = adapter.ensure_checkpoint_layout()
    attempt = adapter.checkpoint_status().get("lastAttempt")
    if isinstance(attempt, dict) and type(attempt.get("at")) is int and \
            0 <= clock() - attempt["at"] < interval * 10**9:
        return dict(action="skipped", reason="Checkpoint interval has not elapsed")
    adapter.verify_workspace_mount()
    root = adapter.local_root()
    result = checkpoints.save(str(root / "repos"), str(Path(RETAINED_ROOT) / CHECKPOINT_STORE),
                              adapter.repos_binding(), str(root / "repos.lineage.json"), admit=admit)
    if marker["initialCheckpoint"] is None:
        adapter.record_initial_checkpoint(result["checkpointId"])
    return dict(action="saved", **{key: result[key] for key in
                                    ("checkpointId", "durationMs", "files", "bytes", "bytesWritten")})


def mount_for_services(config, state_dir):
    if config["kind"] == "ephemeral":
        return
    require(config["kind"] == "primary" and config["workspace"] == "/workspace",
            "Invalid configuration for retained mount recovery")
    adapter = Linux(config)
    state_dir = Path(state_dir)
    identity = {key: config[key] for key in ("vmId", "generation", "kind")}

    def state():
        value = load_config(state_dir / "state.json")
        require(value["identity"] == identity and value["configDigest"] == digest(config),
                "Retained mount recovery requires the bootstrapped generation")
        return value

    def require_recovery_authority():
        value = state()
        require(value["phase"] == "Ready" and not any(value.get(key) for key in
                    ("fenceOperation", "freezeCompleted", "filesystemReadOnly")),
                "Retained mount recovery requires an unfenced ready generation")

    if config.get("storageLayout") == 3:
        value = state()
        if value["phase"] == "Resuming":
            # Resume holds the control lock and has already restored writable storage.
            adapter.verify_local_mount(writable=True)
            return
        require_recovery_authority()
        if adapter.has_local_mount():
            adapter.verify_local_mount(writable=True)
            return
        with (state_dir / "control.lock").open("a") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            require_recovery_authority()
            adapter.mount_local()
        return

    if config.get("storageLayout") == 2:
        value = state()
        require(value["phase"] in ("Ready", "Resuming") and
                (value["phase"] == "Resuming" or not any(value.get(key) for
                 key in ("fenceOperation", "freezeCompleted", "filesystemReadOnly"))),
                "Cannot start services for a stopped workspace")
        if not adapter.has_local_mount():
            adapter.mount_local(create=True)
        else:
            adapter.verify_local_mount(writable=True)
        adapter.try_mount_retained()
        if not exact_mount(adapter.workspace / "repos"):
            adapter.attach_repos(restore=False)
        else:
            adapter.verify_repos_mount()
        return

    if adapter.mounted_source() is not None:
        # Explicit bootstrap and resume already mounted the volume. Never take the
        # control lock here: resume can be waiting on systemctl start.
        require(state()["phase"] in ("New", "Ready", "Fenced", "Resuming"),
                "Cannot start services for a stopped workspace")
        # Layout 2 also verifies the checkout mount: T3 never starts before bootstrap attaches it.
        adapter.verify_workspace_mount()
        return

    require_recovery_authority()
    claim = config["volume"]
    device = adapter.volume_device(claim)
    deadline = time.monotonic() + DEVICE_WAIT_SECONDS
    while not device.exists():
        remaining = deadline - time.monotonic()
        require(remaining > 0, f"Retained volume device did not appear within {DEVICE_WAIT_SECONDS} seconds")
        time.sleep(min(0.5, remaining))
    with (state_dir / "control.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        require_recovery_authority()
        adapter.mount(dict(claim, initializeOwner=False))
        if config.get("storageLayout") == 2:
            try:
                # Same-VM reboot: reattach the kept tree. Restores only run in bootstrap.
                adapter.attach_repos(restore=False)
            except (Blocked, OSError, ValueError, subprocess.SubprocessError):
                run(["umount", str(adapter.workspace)], timeout=30)
                raise


def recover_local_at_boot(config, state_dir):
    """Rebuild volatile bind/freezer state without reopening stopped guest admissions."""
    if config.get("storageLayout") not in (2, 3) or not (Path(state_dir) / "state.json").exists():
        return
    with (Path(state_dir) / "control.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        value = load_config(Path(state_dir) / "state.json")
        require(value["identity"] == {key: config[key] for key in ("vmId", "generation", "kind")} and
                value["configDigest"] == digest(config), "Local recovery requires the bootstrapped generation")
        if value["phase"] == "New":
            return
        adapter = Linux(config)
        stopped = value["phase"] != "Ready" or any(value.get(key) for key in
                     ("fenceOperation", "freezeCompleted", "filesystemReadOnly"))
        adapter.mount_local(readonly=stopped)
        if config.get("storageLayout") == 2:
            adapter.try_mount_retained()
            adapter.attach_repos(restore=False, readonly=stopped)
        if stopped:
            adapter.freeze()


def serve(config, state_dir, socket_path):
    require(os.geteuid() == 0, "Agent requires root")
    recover_local_at_boot(config, state_dir)
    sock = Path(socket_path)
    require(not sock.exists(), "Control socket already exists; investigate stale agent")
    sock.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    with socket.socket(socket.AF_UNIX) as server:
        server.bind(str(sock))
        os.chmod(sock, 0o600)
        server.listen(8)
        try:
            while True:
                connection, _ = server.accept()
                with connection:
                    connection.settimeout(10)
                    _, uid, _ = struct.unpack("3i", connection.getsockopt(socket.SOL_SOCKET,
                                                                         socket.SO_PEERCRED, 12))
                    if uid != 0:
                        continue
                    try:
                        data = b""
                        while not data.endswith(b"\n"):
                            part = connection.recv(65536)
                            require(part and len(data) + len(part) <= 262144, "Invalid request size")
                            data += part
                        with (Path(state_dir) / "control.lock").open("a") as lock:
                            fcntl.flock(lock, fcntl.LOCK_EX)
                            runtime = Runtime(config, state_dir)
                            response = runtime.respond(json.loads(data))
                    except Exception as error:
                        response = failure_response(error)
                    try:
                        connection.sendall(json.dumps(response, sort_keys=True).encode() + b"\n")
                    except OSError:
                        # The caller gave up (management SSH timeout). The state is saved, so a
                        # retry replays the outcome; the agent must keep serving.
                        pass
        finally:
            sock.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("serve", "call", "export-backup", "restore-import", "mount-for-services",
                                         "checkpoint-periodic"))
    parser.add_argument("--config", default="/etc/municode-workspace/runtime.json")
    parser.add_argument("--state-dir", default="/var/lib/municode-workspace")
    parser.add_argument("--socket", default="/run/municode-workspace/control.sock")
    parser.add_argument("--receipt-id")
    parser.add_argument("--operation-id")
    args = parser.parse_args()
    os.umask(0o077)
    if args.mode == "mount-for-services":
        try:
            require(os.geteuid() == 0, "Mount guard requires root")
            mount_for_services(load_config(args.config), args.state_dir)
        except (Blocked, OSError, ValueError, subprocess.SubprocessError) as error:
            print(failure_response(error)["reason"], file=sys.stderr)
            sys.exit(1)
    elif args.mode == "checkpoint-periodic":
        import repo_checkpoint as checkpoints
        try:
            require(os.geteuid() == 0, "Checkpoints require root")
            result = checkpoint_periodic(load_config(args.config), args.state_dir)
        except checkpoints.Deferred as error:
            print(json.dumps(dict(ok=False, state="Deferred", reason=error.reason), sort_keys=True))
            sys.exit(checkpoints.EX_DEFERRED)
        except checkpoints.Failed as error:
            print(json.dumps(dict(ok=False, state="Failed", reason=error.reason), sort_keys=True))
            sys.exit(1)
        except (Blocked, OSError, ValueError, subprocess.SubprocessError) as error:
            print(failure_response(error)["reason"], file=sys.stderr)
            sys.exit(1)
        print(json.dumps(dict(ok=True, result=result), sort_keys=True))
    elif args.mode == "serve":
        Path(args.state_dir).mkdir(mode=0o700, parents=True, exist_ok=True)
        serve(load_config(args.config), args.state_dir, args.socket)
    elif args.mode == "call":
        require(os.geteuid() == 0, "Control client requires root (use pinned restricted SSH)")
        data = sys.stdin.buffer.readline(262145)
        require(data.endswith(b"\n") and len(data) <= 262144, "One bounded JSON request line required")
        with socket.socket(socket.AF_UNIX) as client:
            client.settimeout(600)
            client.connect(args.socket)
            client.sendall(data)
            result = b""
            while not result.endswith(b"\n"):
                part = client.recv(65536)
                require(part and len(result) + len(part) <= 1048576, "Invalid response")
                result += part
            sys.stdout.buffer.write(result)
    else:
        require(os.geteuid() == 0, "Archive transport requires authenticated root management SSH")
        with (Path(args.state_dir) / "control.lock").open("a") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            runtime = Runtime(load_config(args.config), args.state_dir)
            if args.mode == "export-backup":
                runtime.export_backup(args.receipt_id, sys.stdout.buffer)
            else:
                result = runtime.restore_import(args.operation_id, sys.stdin.buffer)
                print(json.dumps(dict(ok=True, result=result), sort_keys=True))


if __name__ == "__main__":
    main()
