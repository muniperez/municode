#!/usr/bin/env python3
"""Install ONLY inside an explicitly marked disposable Ubuntu image builder VM, or provision a
fresh stock Ubuntu 24.04 workspace VM in place on the control plane's explicit request."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import time
import urllib.request
import zipfile

HERE = Path(__file__).resolve().parent
LOCK = HERE / "manifest.lock.json"
# Unqualified linux/arm64 recipe for the local VPS simulator; selected only by its exact digest.
SIMULATOR_LOCK = HERE / "manifest.lock.arm64-sim.json"
LOCK_MACHINES = {"linux/amd64": "x86_64", "linux/arm64": "aarch64"}
sys.path.insert(0, str(HERE.parent))
from runtime import Blocked, atomic_json, exact_mount, mount_entries, require, run
from copilot_provider import probe as probe_copilot


def cloud_image_serial(path=Path("/etc/cloud/build.info")):
    try:
        text = path.read_text()
    except FileNotFoundError:
        # Provider stock images (for example Vultr's) omit it; boot the verified pinned image instead.
        raise Blocked("Builder lacks /etc/cloud/build.info; it was not booted from the pinned "
                      "Ubuntu cloud image") from None
    build = {}
    for line in text.splitlines():
        match = re.fullmatch(r"([a-zA-Z0-9_]+)\s*[:=]\s*([^#]+?)\s*", line)
        if match:
            build[match[1]] = match[2].strip("'\"")
    return build.get("serial")


def builder_cloud_init_guard():
    require(run(["cloud-init", "status", "--wait"], timeout=1800) == "status: done",
            "Builder cloud-init did not complete successfully")


def builder_guard(acknowledgement):
    require(acknowledgement == "DESTROY-DISPOSABLE-IMAGE-BUILDER",
            "Explicit disposable-image-builder acknowledgement required")
    marker = Path("/etc/municode-disposable-image-builder")
    require(marker.is_file() and marker.stat().st_uid == 0 and
            marker.read_text().strip() == acknowledgement, "Disposable builder marker missing")
    require(os.geteuid() == 0 and os.uname().machine == "x86_64", "Root linux/amd64 builder required")
    require('VERSION_ID="24.04"' in Path("/etc/os-release").read_text(), "Ubuntu 24.04 required")
    manifest = json.loads(LOCK.read_text())
    require(cloud_image_serial() == manifest["os"]["cloudImageSerial"],
            "Builder cloud-image serial does not match the pinned Ubuntu image")
    require(not Path("/etc/municode-workspace/runtime.json").exists(), "Already enrolled runtime")
    require(not exact_mount("/workspace") and
            not list(Path("/dev/disk/by-id").glob("*Volume*")), "Builder has workspace volume")
    require(run(["systemd-detect-virt", "--vm"]) not in ("", "none"), "A disposable VM is required")
    builder_cloud_init_guard()


def verify_size(item, target):
    require("size" not in item or target.stat().st_size == item["size"], "Pinned artifact size mismatch")


def download(item, target):
    with urllib.request.urlopen(item["url"], timeout=120) as source, target.open("wb") as output:
        shutil.copyfileobj(source, output)
    algorithm = "sha512" if "sha512" in item else "sha256"
    checksum = hashlib.new(algorithm)
    with target.open("rb") as stream:
        for data in iter(lambda: stream.read(1024 * 1024), b""):
            checksum.update(data)
    require(checksum.hexdigest() == item[algorithm], "Pinned artifact checksum mismatch")


RUNTIME_FILES = ("runtime.py", "bootstrap.py", "issue-t3-session.py", "git-credential.py",
                 "t3_connect.py", "t3-connect.html", "t3-connect.js", "t3-connect.css",
                 "copilot_provider.py", "disk_usage.py", "t3_project_defaults.py",
                 "storage_tiers.py", "scratch_mounts.py", "repo_checkpoint.py")
SYSTEMD_FILES = ("municode-workspace.service", "municode-workspace-mount.service",
                 "municode-t3.service", "municodework.slice",
                 "municode-t3-connect.service", "municode-t3-connect-activate.service",
                 "municode-scratch-mounts.service", "municode-scratch-watch.service",
                 "municode-repos-checkpoint.service", "municode-repos-checkpoint.timer")
PINNED_EXECUTABLE_FILES = (
    "/opt/municode-node/bin/node", "/opt/municode-dotnet/dotnet",
    "/opt/municode-tools/node_modules/@openai/codex/bin/codex.js",
    "/opt/municode-copilot/copilot", "/opt/municode-muse/muse",
    "/opt/municode-antigravity/agy_acp_server.par",
    "/opt/municode-antigravity/localharness_external",
    "/usr/local/bin/cloudflared", "/usr/local/bin/gh", "/usr/local/bin/glab",
    "/usr/local/bin/copilot", "/usr/local/bin/claude", "/usr/local/bin/gemini", "/usr/local/bin/muse",
)
# Tools a lock may omit (reported in its unavailableTools); their files are then neither installed nor recorded.
OPTIONAL_TOOL_FILES = {
    "antigravity": ("/opt/municode-antigravity/agy_acp_server.par", "/opt/municode-antigravity/localharness_external"),
    "muse": ("/opt/municode-muse/muse", "/usr/local/bin/muse"),
}


def pinned_executable_files(lock):
    omitted = {path for tool, paths in OPTIONAL_TOOL_FILES.items() if tool not in lock for path in paths}
    return tuple(path for path in PINNED_EXECUTABLE_FILES if path not in omitted)


def tools_directory(lock):
    """The npm manifest directory shared by the lock's Codex, Claude Code and Gemini CLI entries."""
    locks = {lock[name]["dependencyLock"] for name in ("codex", "claude", "gemini")}
    require(len(locks) == 1, "Pinned npm tools must share one dependency lock")
    relative = Path(locks.pop())
    require(not relative.is_absolute() and ".." not in relative.parts and relative.name == "package-lock.json" and
            relative.parts[0] == "tools", "Invalid pinned npm dependency lock")
    return relative.parent
PROVISION_ACKNOWLEDGEMENT = "PROVISION-FRESH-STOCK-WORKSPACE-VM"
PROVISION_STATE = Path("/var/lib/municode-provision")
# The control plane binds a provisioned VM to the pinned recipe through this installed lock copy.
RECIPE_LOCK = Path("/opt/municode-workspace/recipe.lock.json")
CODEX_DEVICE_AUTH_WRAPPER = Path("/opt/municode-workspace/codex-device-auth")


def install_systemd_units(source_directory, destination_directory):
    for source in source_directory.iterdir():
        destination = destination_directory / source.name
        shutil.copy2(source, destination)
        os.chown(destination, 0, 0)
        destination.chmod(0o644)


STORAGE_TIER_FILES = (("scratch.env", "{runtime}/scratch.env"),
                      ("tmpfiles.conf", "/etc/tmpfiles.d/municode-scratch.conf"),
                      ("profile.sh", "/etc/profile.d/municode-scratch.sh"))


def install_storage_tiers(source_directory, runtime, root=Path("/")):
    """Installs the shared scratch environment, the boot-time scratch layout and the login profile."""
    for name, target in STORAGE_TIER_FILES:
        destination = root / target.format(runtime=runtime).lstrip("/")
        destination.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source_directory / name, destination)
        os.chown(destination, 0, 0)
        destination.chmod(0o644)


def write_image_manifest(lock, source_directory=HERE.parent, root=Path("/")):
    """Record actual immutable inputs, checking source-managed copies before publication."""
    runtime = "/opt/municode-workspace"
    copies = [(source_directory / name, runtime + "/" + name) for name in RUNTIME_FILES]
    copies += [(source_directory / "storage" / name, target.format(runtime=runtime))
               for name, target in STORAGE_TIER_FILES]
    copies += [(source_directory / "systemd" / name, "/etc/systemd/system/" + name)
               for name in SYSTEMD_FILES]
    copies += [(source_directory / "image" / tools_directory(lock) / name, "/opt/municode-tools/" + name)
               for name in ("package.json", "package-lock.json")]
    files = {}

    def record(path, source=None):
        info = path.lstat()
        require(path.is_absolute() and path.resolve() == path and stat.S_ISREG(info.st_mode)
                and info.st_uid == 0 and not info.st_mode & 0o022,
                "Unsafe installed immutable input: " + str(path))
        with path.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        if source is not None:
            with source.open("rb") as stream:
                require(digest == hashlib.file_digest(stream, "sha256").hexdigest(),
                        "Installed immutable input differs from source: " + str(path))
        files[str(path)] = digest

    for source, target in copies:
        record(root / target.lstrip("/"), source)
    for target in (*pinned_executable_files(lock),
                   "/opt/municode-tools/" + lock["claude"]["executable"],
                   "/opt/municode-tools/" + lock["gemini"]["executable"], lock["gemini"]["systemSettings"],
                   "/opt/municode-t3/" + lock["t3"]["resourceMonitor"]["path"]):
        record(root / target.lstrip("/"))
    # The release's T3 directory is discovered during installation; record the real file,
    # not the /usr/local/bin symlink which the native guard deliberately rejects.
    t3 = (root / "usr/local/bin/t3").resolve(strict=True)
    require(t3.is_relative_to(root / "opt/municode-t3"), "Unexpected installed T3 executable")
    record(t3)
    lock["provenance"]["installedImmutableInputs"] = {"files": files}
    atomic_json(root / runtime.lstrip("/") / "image-manifest.json", lock)


def install_copilot(lock, cache):
    artifact = cache / "copilot.tar.gz"
    download(lock["copilot"], artifact)
    destination = Path("/opt/municode-copilot")
    destination.mkdir(parents=True, exist_ok=True)
    destination.chmod(0o755)
    run(["tar", "--no-same-owner", "-xf", str(artifact), "-C", str(destination)])
    require((destination / "copilot").is_file(), "Unexpected Copilot release archive layout")
    (destination / "copilot").chmod(0o755)
    wrapper = Path("/usr/local/bin/copilot")
    wrapper.write_text("#!/bin/sh\nexport COPILOT_AUTO_UPDATE=false\n"
                       'exec /opt/municode-copilot/copilot "$@"\n')
    wrapper.chmod(0o755)
    return probe_copilot(expected_version=lock["copilot"]["version"],
                         environment=dict(PATH="/usr/local/bin:/usr/bin:/bin", HOME=str(cache)))


def write_wrapper(path, environment, executable):
    path.write_text("#!/bin/sh\nexport " + environment + "\nexec " + executable + ' "$@"\n')
    os.chown(path, 0, 0)
    path.chmod(0o755)


def make_agent_directory(destination):
    # mkdir's mode is masked by the builder's umask; T3 runs as coding and must traverse it.
    destination.mkdir()
    os.chown(destination, 0, 0)
    destination.chmod(0o755)


def install_claude(lock, tools, wrapper=Path("/usr/local/bin/claude")):
    item = lock["claude"]
    binary = tools / item["executable"]
    require(binary.is_file() and not binary.is_symlink(), "Unexpected Claude Code package layout")
    # npm verified the lockfile integrity; the wrapper keeps the pinned build from self-updating.
    write_wrapper(wrapper, "DISABLE_AUTOUPDATER=1", str(binary))
    output = run([str(wrapper), "--version"],
                 env={"PATH": "/usr/local/bin:/usr/bin:/bin", "HOME": str(tools), "LC_ALL": "C"})
    require(re.match(re.escape(item["version"]) + r"(?:\s|$)", output), "Wrong Claude Code version")


def install_gemini(lock, tools, cache, wrapper=Path("/usr/local/bin/gemini"), root=Path("/")):
    item = lock["gemini"]
    script = tools / item["executable"]
    require(script.is_file() and not script.is_symlink(), "Unexpected Gemini CLI package layout")
    # System settings take precedence over user settings, so the pinned build never self-updates.
    settings = root / item["systemSettings"].lstrip("/")
    settings.parent.mkdir(parents=True, exist_ok=True)
    settings.parent.chmod(0o755)
    settings.write_text(json.dumps({"general": {"enableAutoUpdate": False,
                                                "enableAutoUpdateNotification": False}}) + "\n")
    os.chown(settings, 0, 0)
    settings.chmod(0o644)
    write_wrapper(wrapper, "GEMINI_CLI_SYSTEM_SETTINGS_PATH=" + item["systemSettings"],
                  "/usr/local/bin/node " + str(script))
    output = run([str(wrapper), "--version"],
                 env={"PATH": "/usr/local/bin:/usr/bin:/bin", "HOME": str(cache), "LC_ALL": "C"})
    require(re.match(re.escape(item["version"]) + r"(?:\s|$)", output), "Wrong Gemini CLI version")


def install_antigravity(lock, cache, destination=Path("/opt/municode-antigravity")):
    item = lock["antigravity"]
    artifact = cache / "antigravity.zip"
    download(item, artifact)
    verify_size(item, artifact)
    make_agent_directory(destination)
    # Copy only the pinned regular members by exact name; never extract archive paths or links.
    with zipfile.ZipFile(artifact) as archive:
        entries = {entry.filename: entry for entry in archive.infolist()}
        for name, size in item["members"].items():
            entry = entries.get(name)
            require(entry is not None and not entry.is_dir() and entry.file_size == size and
                    (entry.external_attr >> 16) & 0o170000 in (0, 0o100000),
                    "Unexpected Antigravity release archive layout")
            target = destination / name
            with archive.open(entry) as source, target.open("xb") as output:
                shutil.copyfileobj(source, output, 1024 * 1024)
            require(target.stat().st_size == size, "Antigravity member size mismatch")
            os.chown(target, 0, 0)
            target.chmod(0o755)
    artifact.unlink()


def install_muse(lock, cache, destination=Path("/opt/municode-muse"), wrapper=Path("/usr/local/bin/muse")):
    item = lock["muse"]
    make_agent_directory(destination)
    binary = destination / "muse"
    download(item, binary)
    verify_size(item, binary)
    os.chown(binary, 0, 0)
    binary.chmod(0o755)
    write_wrapper(wrapper, "MUSE_NO_AUTO_UPDATE=1", str(binary))


def install_source_control_clis(lock, cache):
    for name in ("gh", "glab"):
        item = lock[name]
        artifact = cache / (name + ".tar.gz")
        download(item, artifact)
        destination = Path("/usr/local/bin") / name
        # Copy only the pinned executable; never extract archive paths or follow links.
        with tarfile.open(artifact, "r:gz") as archive:
            members = [member for member in archive.getmembers() if member.name == item["executable"]]
            require(len(members) == 1 and members[0].isfile() and
                    0 < members[0].size <= 256 * 1024**2, "Unexpected source-control CLI archive layout")
            require(not destination.exists() and not destination.is_symlink(),
                    "Source-control CLI destination already exists")
            with archive.extractfile(members[0]) as source, destination.open("xb") as output:
                shutil.copyfileobj(source, output)
        os.chown(destination, 0, 0)
        destination.chmod(0o755)
        output = run([str(destination), "--version"],
                     env={"PATH": "/usr/local/bin:/usr/bin:/bin", "HOME": str(cache), "LC_ALL": "C"})
        require(re.search(r"(?:^|\s)v?" + re.escape(item["version"]) + r"(?:$|[\s,])", output),
                "Wrong source-control CLI version")


APT_OPTIONS = ("-o", "DPkg::Lock::Timeout=900", "-o", "Acquire::Retries=8",
               "-o", "Acquire::http::Timeout=60", "-o", "Acquire::https::Timeout=60")
APT_ATTEMPTS = 3
APT_TAIL_LINES = 40
APT_TAIL_BYTES = 4096
_REDACTIONS = (
    (re.compile(r"([a-zA-Z][a-zA-Z0-9+.-]*://)[^/\s@]+@"), r"\1[redacted]@"),
    (re.compile(r"(?i)(authorization|proxy-authorization)\s*[:=]\s*\S.*"), r"\1: [redacted]"),
    (re.compile(r"(?i)\b(bearer|basic)\s+[A-Za-z0-9._~+/=-]+"), r"\1 [redacted]"),
    (re.compile(r"(?i)((?:password|passwd|token|secret|api[_-]?key|access[_-]?key)[^=:\s]*\s*[=:]\s*)\S+"),
     r"\1[redacted]"),
)


def apt_output_tail(output):
    """Returns a bounded, credential-redacted tail of apt output for operator diagnostics."""
    lines = (output or "").splitlines()[-APT_TAIL_LINES:]
    redacted = []
    for line in lines:
        for pattern, replacement in _REDACTIONS:
            line = pattern.sub(replacement, line)
        redacted.append(line)
    tail = "\n".join(redacted).encode("utf-8", "replace")[-APT_TAIL_BYTES:]
    return tail.decode("utf-8", "ignore")


def run_apt(args, env, timeout=1800, attempts=APT_ATTEMPTS, sleep=time.sleep):
    """Runs apt-get with bounded retries; reports a redacted output tail and fails closed."""
    argv = ["apt-get", *APT_OPTIONS, *args]
    for attempt in range(1, attempts + 1):
        try:
            subprocess.run(argv, check=True, text=True, stdout=subprocess.PIPE,
                           stderr=subprocess.STDOUT, timeout=timeout, env=env)
            return
        except (OSError, subprocess.SubprocessError) as error:
            output = getattr(error, "stdout", None) or getattr(error, "output", None) or ""
            if isinstance(output, bytes):
                output = output.decode("utf-8", "replace")
            code = getattr(error, "returncode", None)
            step = "update" if "update" in args else "install"
            reason = "exit " + str(code) if code is not None else type(error).__name__
            print("apt-get %s attempt %d/%d failed (%s); output tail:\n%s" %
                  (step, attempt, attempts, reason, apt_output_tail(output)), file=sys.stderr, flush=True)
            if attempt == attempts or isinstance(error, OSError):
                raise Blocked("Tool unavailable or failed: apt-get") from error
            sleep(min(30 * 2 ** (attempt - 1), 120))


def install(source_revision, builder, recipe_sha256=None, lock_path=LOCK):
    """Builds the image; with a recipe digest, provisions a stock VM from its current Ubuntu archive."""
    stock = recipe_sha256 is not None
    require(stock or re.fullmatch(r"[a-f0-9]{40}", source_revision or ""), "Exact source commit required")
    require(builder, "Builder provenance identity required")
    require(stock or lock_path == LOCK, "Only stock provisioning may use the simulator-only recipe")
    lock = json.loads(lock_path.read_text())
    cache = Path.cwd() / ".local/artifacts/runtime/image-build"
    cache.mkdir(mode=0o700, parents=True, exist_ok=True)
    if not stock:
        # The snapshot only matches the pinned cloud image; a newer stock image keeps its own archive.
        snapshot = lock["os"]["aptSnapshot"]
        sources = Path("/etc/apt/sources.list.d")
        for path in sources.iterdir():
            if path.suffix in (".sources", ".list"):
                path.unlink()
        Path("/etc/apt/sources.list").write_text(
            "deb [check-valid-until=no] https://snapshot.ubuntu.com/ubuntu/" + snapshot +
            "/ noble main universe\n"
            "deb [check-valid-until=no] https://snapshot.ubuntu.com/ubuntu/" + snapshot +
            "/ noble-updates main universe\n"
            "deb [check-valid-until=no] https://snapshot.ubuntu.com/ubuntu/" + snapshot +
            "/ noble-security main universe\n")
    env = dict(os.environ, DEBIAN_FRONTEND="noninteractive")
    run_apt(["-qq", "update"], env)
    packages = ["python3", "git", "curl", "ca-certificates", "openssh-server", "openssh-client",
                "age", "util-linux", "e2fsprogs",
                "libicu74", "libssl3t64", "xz-utils", "build-essential", "pkg-config",
                "unzip", "zip", "jq", "ripgrep", "sqlite3", *lock["browserLibraries"]]
    run_apt(["-y", "-qq", "install", "--no-install-recommends", *packages], env)
    for name in ("node", "dotnet", "t3"):
        artifact = cache / (name + ".tar")
        download(lock[name], artifact)
        destination = Path("/opt") / ("municode-" + name)
        destination.mkdir(parents=True, exist_ok=True)
        argv = ["tar", "--no-same-owner", "-xf", str(artifact), "-C", str(destination)]
        if name == "node":
            argv += ["--strip-components=1"]
        run(argv)
    for executable in ("node", "npm", "npx"):
        Path("/usr/local/bin", executable).symlink_to("/opt/municode-node/bin/" + executable)
    Path("/usr/local/bin/dotnet").symlink_to("/opt/municode-dotnet/dotnet")
    t3 = list(Path("/opt/municode-t3").rglob("t3"))
    require(len(t3) == 1 and t3[0].is_file(), "Unexpected T3 release archive layout")
    Path("/usr/local/bin/t3").symlink_to(t3[0])
    relay = Path("/usr/local/bin/cloudflared")
    download(lock["t3"]["relayClient"], relay)
    relay.chmod(0o755)
    install_source_control_clis(lock, cache)
    monitor = Path("/opt/municode-t3") / lock["t3"]["resourceMonitor"]["path"]
    with monitor.open("rb") as binary:
        require(hashlib.file_digest(binary, "sha256").hexdigest() ==
                lock["t3"]["resourceMonitor"]["sha256"], "Pinned T3 telemetry helper checksum mismatch")
    tools = Path("/opt/municode-tools")
    tools.mkdir(exist_ok=True)
    for name in ("package.json", "package-lock.json"):
        shutil.copy2(HERE / tools_directory(lock) / name, tools / name)
        os.chown(tools / name, 0, 0)
        (tools / name).chmod(0o644)
    run(["npm", "ci", "--prefix", str(tools), "--ignore-scripts", "--omit=dev"],
        env=dict(os.environ, HOME=str(cache), npm_config_cache=str(cache / "npm")), timeout=600)
    Path("/usr/local/bin/codex").symlink_to(tools / "node_modules/.bin/codex")
    install_claude(lock, tools)
    install_gemini(lock, tools, cache)
    if "antigravity" in lock:
        install_antigravity(lock, cache)
    if "muse" in lock:
        install_muse(lock, cache)
    # ACP initialize needs no credentials and never creates a coding thread.
    copilot = install_copilot(lock, cache)
    run(["groupadd", "--gid", "2000", "coding"])
    run(["useradd", "--uid", "2000", "--gid", "2000", "--home-dir", "/workspace/home",
         "--no-create-home", "--shell", "/usr/sbin/nologin", "coding"])
    runtime = Path("/opt/municode-workspace")
    runtime.mkdir(exist_ok=True)
    for name in RUNTIME_FILES:
        shutil.copy2(HERE.parent / name, runtime / name)
        os.chown(runtime / name, 0, 0)
        (runtime / name).chmod(0o755)
    install_storage_tiers(HERE.parent / "storage", runtime)
    install_systemd_units(HERE.parent / "systemd", Path("/etc/systemd/system"))
    Path("/var/cache/municode-workspace/verification").mkdir(parents=True, exist_ok=True, mode=0o711)
    Path("/var/cache/municode-workspace").chmod(0o711)
    Path("/etc/municode-workspace").mkdir(mode=0o700, exist_ok=True)
    run(["systemctl", "mask", "apt-daily.service", "apt-daily-upgrade.service", "apt-daily.timer",
         "apt-daily-upgrade.timer", "unattended-upgrades.service"])
    Path("/etc/ssh/sshd_config.d/00-municode-workspace.conf").write_text(
        "PasswordAuthentication no\nKbdInteractiveAuthentication no\n"
        "PermitRootLogin prohibit-password\nAllowUsers root\n"
        "AllowAgentForwarding no\nPermitTunnel no\nX11Forwarding no\n"
        "GatewayPorts no\nAllowTcpForwarding local\n")
    run(["systemctl", "enable", "municode-workspace.service"])
    require(run(["node", "--version"]) == "v" + lock["node"]["version"], "Wrong Node version")
    require(run(["dotnet", "--version"]) == lock["dotnet"]["version"], "Wrong .NET version")
    require(lock["codex"]["version"] in run(["codex", "--version"]), "Wrong Codex version")
    require(lock["t3"]["version"] in run(["t3", "--version"]), "Wrong T3 version")
    # Do not assume auth CLI options merely because an upstream source revision supports them.
    help_text = run(["t3", "auth", "session", "issue", "--help"])
    require(all(option in help_text for option in
                ("--token-only", "--ttl", "--subject", "--scope", "--base-dir")),
            "Installed T3 lacks required headless session issuance")
    connect_help = run(["t3", "connect", "link", "--help"])
    require(all(option in connect_help for option in ("--headless", "--base-dir")),
            "Installed T3 lacks supported non-service-installing Connect enrollment")
    if stock:
        lock["provenance"].update(recipeSha256=recipe_sha256,
                                  provisionedFrom="stock Ubuntu 24.04 provider image")
    lock["provenance"].update(sourceRevision=source_revision, builderIdentity=builder,
                              installedPackages=run(["dpkg-query", "-W", "-f=${Package}=${Version}\n"]),
                              toolArtifactsVerified=True, headlessAuthOptionsChecked=True)
    lock["provenance"]["copilotStdioAcpVersionChecked"] = copilot["version"]
    lock["provenance"]["agentArtifactsVerified"] = [agent["id"] for agent in lock["agents"]]
    write_image_manifest(lock)
    shutil.rmtree(cache)


def recipe_digest(path=LOCK):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def recipe_lock(recipe_sha256):
    """The shipped lock with exactly this digest: the qualified amd64 recipe or the simulator-only arm64 one."""
    for path in (LOCK, SIMULATOR_LOCK):
        if re.fullmatch(r"[0-9a-f]{64}", recipe_sha256 or "") and path.is_file() and recipe_digest(path) == recipe_sha256:
            lock = json.loads(path.read_text())
            require(path == LOCK and lock.get("architecture") == "linux/amd64" and "simulatorOnly" not in lock or
                    path == SIMULATOR_LOCK and lock.get("architecture") == "linux/arm64" and
                    lock.get("simulatorOnly") is True, "Invalid pinned recipe architecture")
            return path, lock
    raise Blocked("Uploaded recipe differs from the control plane's pinned recipe")


def provision_guard(acknowledgement, recipe_sha256):
    require(acknowledgement == PROVISION_ACKNOWLEDGEMENT,
            "Explicit fresh stock workspace VM provisioning acknowledgement required")
    path, lock = recipe_lock(recipe_sha256)
    require(os.geteuid() == 0 and os.uname().machine == LOCK_MACHINES[lock["architecture"]],
            "Root " + lock["architecture"] + " VM required")
    require('VERSION_ID="24.04"' in Path("/etc/os-release").read_text(), "Ubuntu 24.04 required")
    require(not Path("/etc/municode-workspace/runtime.json").exists(), "Already enrolled runtime")
    require(not exact_mount("/workspace"), "Provisioning must precede the workspace volume mount")
    require(run(["systemd-detect-virt", "--vm"]) not in ("", "none"), "A workspace VM is required")
    return path


def provisioned(recipe_sha256):
    try:
        return hashlib.sha256(RECIPE_LOCK.read_bytes()).hexdigest() == recipe_sha256
    except FileNotFoundError:
        return False


def provision(recipe_sha256, state=PROVISION_STATE, lock_path=LOCK):
    """Installs the pinned runtime on a fresh stock VM, then applies what a snapshot boot would."""
    state.mkdir(mode=0o700, parents=True, exist_ok=True)
    if not provisioned(recipe_sha256):
        require(not Path("/opt/municode-tools").exists(),
                "A previous provisioning attempt left partial state; replace this VM")
        # Wait for first-boot configuration (host key, management key) and the provider's own apt runs.
        subprocess.run(["cloud-init", "status", "--wait"], capture_output=True, timeout=1800, check=False)
        subprocess.run(["systemctl", "stop", "unattended-upgrades.service", "apt-daily.service",
                        "apt-daily-upgrade.service", "apt-daily.timer", "apt-daily-upgrade.timer"],
                       capture_output=True, timeout=300, check=False)
        install(None, "municode-worker stock provisioning", recipe_sha256, lock_path)
        shutil.copy2(lock_path, RECIPE_LOCK)
        os.chown(RECIPE_LOCK, 0, 0)
        RECIPE_LOCK.chmod(0o644)
    run(["systemctl", "daemon-reload"])
    run(["systemd-tmpfiles", "--create", "/etc/tmpfiles.d/municode-scratch.conf"])
    # Cloud-init's first boot ran before Codex existed; apply its device-auth launcher now.
    codex = Path("/usr/local/bin/codex")
    if CODEX_DEVICE_AUTH_WRAPPER.is_file() and codex.is_symlink() and os.readlink(codex) == "/opt/municode-tools/node_modules/.bin/codex":
        temporary = codex.with_name(".codex-device-auth")
        temporary.unlink(missing_ok=True)
        temporary.symlink_to(CODEX_DEVICE_AUTH_WRAPPER)
        os.replace(temporary, codex)
    run(["systemctl", "reload-or-restart", "ssh"])
    atomic_json(state / "result.json", {"state": "Provisioned", "recipeSha256": recipe_sha256})


def generalize():
    # Guard is applied by main before either install or this destructive operation.
    os.chdir("/")
    for unit in ("municode-repos-checkpoint.timer", "municode-repos-checkpoint.service",
                 "municode-scratch-watch.service", "municode-scratch-mounts.service",
                 "municode-workspace-mount.service",
                 "municode-workspace.service", "municode-t3.service",
                 "municode-t3-connect.service", "municode-t3-connect-activate.service"):
        subprocess.run(["systemctl", "stop", unit], capture_output=True, timeout=120, check=False)
    require(not exact_mount("/workspace"), "Never erase an attached workspace")
    run(["systemctl", "disable", "municode-t3.service"])
    # Build-output bind mounts must go first: erasing through one would empty scratch, not the image.
    if Path("/opt/municode-workspace/scratch_mounts.py").is_file():
        subprocess.run(["/usr/bin/python3", "-I", "-B", "/opt/municode-workspace/scratch_mounts.py",
                        "unmount-all"], capture_output=True, timeout=180, check=False)
    mounts = mount_entries()
    require(not any(entry[2].startswith("/workspace/") for entry in mounts),
            "Never erase through a mount below the workspace")
    # The helper self-binds scratch/repos (nosuid,nodev); ismount() misses a same-filesystem bind.
    scratch_repos = "/var/lib/municode-scratch/repos"
    for _ in range(4):
        if not exact_mount(scratch_repos):
            break
        run(["umount", scratch_repos])
    else:
        require(False, "Scratch repos is still mounted")
    for path in ("/workspace", "/root/.codex", "/root/.t3", "/root/.config", "/root/.cache",
                 "/root/.npm", "/root/.ssh", "/home/ubuntu/.ssh", "/var/lib/municode-workspace",
                 "/var/lib/municode-scratch",
                 "/var/cache/municode-workspace/verification",
                 "/etc/municode-workspace", "/var/log/journal"):
        target = Path(path)
        if target.is_dir() and not target.is_symlink():
            shutil.rmtree(target)
        else:
            target.unlink(missing_ok=True)
    for home in Path("/home").iterdir():
        if home.is_dir():
            shutil.rmtree(home)
    for path in Path("/root").iterdir():
        if path.is_dir() and not path.is_symlink():
            shutil.rmtree(path)
        else:
            path.unlink()
    staging = Path("/opt/municode-image-source")
    if staging.exists():
        shutil.rmtree(staging)
    for path in Path("/etc/ssh").glob("ssh_host_*"):
        path.unlink()
    for name in ("/root/.bash_history", "/root/.git-credentials", "/root/.gitconfig",
                 "/etc/ssh/ssh_host_ed25519_key", "/var/lib/dbus/machine-id",
                 "/var/lib/systemd/random-seed", "/var/lib/systemd/credential.secret"):
        Path(name).unlink(missing_ok=True)
    run(["cloud-init", "clean", "--logs", "--seed", "--machine-id"])
    Path("/etc/machine-id").write_text("")
    for path in Path("/var/log").rglob("*"):
        if path.is_file() and not path.is_symlink():
            with path.open("wb"):
                pass
    require(not list(Path("/etc/ssh").glob("ssh_host_*")), "SSH host keys remain")
    Path("/etc/municode-disposable-image-builder").unlink()
    os.sync()
    print(json.dumps({"type": "ImageGeneralized", "captureOnlyAfterPowerOff": True,
                      "providerVolumeEncryptionClaim": False}))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("install", "generalize", "provision"))
    parser.add_argument("--acknowledgement", required=True)
    parser.add_argument("--source-revision")
    parser.add_argument("--builder-identity")
    parser.add_argument("--recipe-sha256")
    args = parser.parse_args()
    if args.action == "provision":
        try:
            provision(args.recipe_sha256, lock_path=provision_guard(args.acknowledgement, args.recipe_sha256))
        except Exception as error:
            PROVISION_STATE.mkdir(mode=0o700, parents=True, exist_ok=True)
            atomic_json(PROVISION_STATE / "result.json",
                        {"state": "Failed", "error": (str(error) if isinstance(error, Blocked)
                                                      else type(error).__name__)[:400]})
            raise
        return
    builder_guard(args.acknowledgement)
    if args.action == "install":
        install(args.source_revision or "", args.builder_identity)
    else:
        generalize()


if __name__ == "__main__":
    main()
