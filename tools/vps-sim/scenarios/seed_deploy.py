# SPDX-License-Identifier: MPL-2.0
"""`seed-deploy`: seed a Municode control plane from exact local source on the simulator.

Local end-to-end evidence only, not provider qualification. Steps (requirements in brackets):

1. `source` - exact source revision; the tree must be clean. Records the seam capabilities.
2. `build-bundle` [source] - exact `build_release.py --ref SHA` for the native guest platform
   (or a prebuilt bundle from `VPS_SIM_BUNDLE_DIR` for the same clean revision and platform).
3. `build-cli` [source] - native Linux single-file CLI with `-p:EnableVpsSimulator=true` and the
   bundle's version convention (or a supplied `--runner-cli`), checked for the matching ELF machine.
4. `lima-driver` - the run's Lima driver (creates the run network).
5. `runner` [lima-driver, build-cli] - runner VM `r` with the CLI uploaded and `--version` checked.
6. `emulator` [runner, lima-driver] - supervised Hetzner emulator on host loopback, owning the Lima driver.
7. `dns-acme` [runner] - DNS/Pebble seam on the runner; `r` resolves the test zone through it
   and VMs created later do so through vendor-data.
8. `test-ca-trust` [dns-acme] - Pebble issuing root in `r`'s system trust and, through
   vendor-data, in VMs created later. It stands in for public ACME roots.
9. `upload` [runner, build-bundle] - bundle files streamed to `r`, SHA256-verified on the guest.
10. `emulator-forward` [runner, emulator] - SSH reverse forward to `r`'s loopback.
11. `emulator-private` [emulator-forward] - relay exposing the emulator on `r`'s private IPv4
    for the seeded API and worker (`--test-hetzner-api`).
12. `seed-plan` [upload, emulator-private, test-ca-trust] - `municode seed plan` with the
    simulator flags bound into the approval digest.
13. `seed-create` [seed-plan] - `municode seed apply --approve` creates the provider VM; the
    emulator server is awaited until running.
14. `host-key-pin` [seed-create] - the CLI's TOFU pin must equal the driver's authenticated pin.
15. `dns-records` [host-key-pin] - console, API and gateway probe A records in the test zone.
16. `seed-resume` [dns-records] - `municode seed resume` installs, verifies HTTPS and registers
    the instance; the API reports the exact source revision and `local-build` trust.
17. `owner-bootstrap` [seed-resume] - first-owner setup with the setup token, password sign-in,
    approval of a real `municode login --no-browser` session and an authenticated CLI call.

Seeding uses two VMs (runner and seed target). All evidence is sanitized.
"""

import hashlib
import json
import os
import re
import shlex
import shutil
import socket
import time
import urllib.request
from typing import Any, Dict, List, Optional

import host_platform
from harness import components

from . import capabilities
from .framework import Blocked, Closers, Scenario, Step, StepFailed
from .runner_vm import WORKDIR, host_key_fingerprint, sha256_file, upload_file

NAME = "seed-deploy"
OPTIONS = ()
LOCAL_VERSION = "0.0.0-local"
DASHBOARD = "cloud.vps-sim.example.com"
API = "api." + DASHBOARD
GATEWAY = "apps.vps-sim.example.com"
GATEWAY_PROBE = "municode-seed-probe." + GATEWAY
REGION = "fsn1"
SIM_TOKEN = "vps-sim-test-only"
OWNER_EMAIL = "owner@vps-sim.example.com"
BUNDLE_ENV = "VPS_SIM_BUNDLE_DIR"
CONFIG_HOME = WORKDIR + "/config"
CLI = WORKDIR + "/bin/municode"
BUNDLE_DIR = WORKDIR + "/bundle"
CREDENTIAL = WORKDIR + "/seed/credential"
OWNER_DIR = WORKDIR + "/owner"
LOGIN_OUT, LOGIN_EXIT = WORKDIR + "/login.out", WORKDIR + "/login.exit"


class SeedDeployState:
    """Everything a step needs. Collaborators are injectable for unit tests."""

    def __init__(self, *, host, context: components.RunContext, source_root: str, runner_cli: Optional[str] = None,
                 dotnet: str = "dotnet", comp=components, caps=capabilities, port_picker=None,
                 file_upload=upload_file, sleep=time.sleep):
        self.host = host
        self.guest = host_platform.select(host.system(), host.machine())
        self.context = context
        self.source_root = source_root
        self.runner_cli = runner_cli
        self.dotnet = dotnet
        self.components = comp
        self.capabilities = caps
        self.port_picker = port_picker or _free_port
        self.file_upload = file_upload
        self.sleep = sleep
        self.closers = Closers()
        self.facts: Dict[str, Any] = {}
        self.driver = None
        self.emulator = None
        self.runner = None
        self.dns = None
        self.cli_path: Optional[str] = None
        self.bundle_dir: Optional[str] = None
        self.remote_port: Optional[int] = None
        self.test_hetzner_api: Optional[str] = None
        self.operation_id: Optional[str] = None
        self.target: Optional[Dict[str, str]] = None

    @property
    def log(self):
        return self.context.log


def _free_port() -> int:
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def _private_dir(path: str) -> str:
    os.makedirs(path, mode=0o700, exist_ok=True)
    os.chmod(path, 0o700)
    return path


def _host_env(state: SeedDeployState, **extra) -> Dict[str, str]:
    env = dict(state.context.env)
    env.update({"DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1"})
    env.update(extra)
    return env


def _tail(result, lines: int = 6) -> str:
    return "\n".join(((result.stdout or "") + (result.stderr or "")).strip().splitlines()[-lines:])


# -- host-side steps -----------------------------------------------------------

def clean_revision(state: SeedDeployState, source_root: str) -> str:
    head = state.host.run(["git", "-C", source_root, "rev-parse", "HEAD"], timeout=15)
    status = state.host.run(["git", "-C", source_root, "status", "--porcelain", "--untracked-files=normal"],
                            timeout=60)
    if not head.ok or not re.fullmatch(r"[0-9a-f]{40}", head.stdout.strip()):
        raise StepFailed("cannot resolve the source revision")
    if not status.ok or status.stdout.strip():
        raise StepFailed("source checkout has uncommitted changes; local builds need a clean commit")
    return head.stdout.strip()


def step_source(state: SeedDeployState) -> Dict[str, Any]:
    state.facts["source_revision"] = clean_revision(state, state.source_root)
    state.facts["capabilities"] = state.capabilities.report(state.source_root)
    return {"revision": state.facts["source_revision"], "clean": True,
            "capabilities": state.facts["capabilities"]}


def verify_bundle(directory: str, revision: str, platform: str = host_platform.MAC.container_platform) -> Dict[str, Any]:
    """Check a build_release.py output for this exact clean revision and image platform."""
    try:
        with open(os.path.join(directory, "release-manifest.json"), encoding="utf-8") as handle:
            manifest = json.load(handle)
    except (OSError, ValueError):
        raise StepFailed("bundle has no readable release-manifest.json")
    if manifest.get("sourceRevision") != revision or manifest.get("sourceDirty") is not False:
        raise StepFailed("bundle is not a clean build of the selected source revision")
    if manifest.get("imagePlatform") != platform:
        raise StepFailed("bundle images are not {}".format(platform))
    bundle = manifest.get("bundle")
    if not isinstance(bundle, str) or "/" in bundle or not os.path.isfile(os.path.join(directory, bundle)):
        raise StepFailed("bundle archive named by the manifest is missing")
    files = sorted(name for name in os.listdir(directory) if not name.startswith("."))
    if files != sorted(["checksums.txt", "release-manifest.json", bundle]):
        raise StepFailed("bundle directory has unexpected files")
    return {"bundle": bundle, "bundle_sha256": sha256_file(os.path.join(directory, bundle)),
            "manifest_sha256": sha256_file(os.path.join(directory, "release-manifest.json")),
            "bytes": os.path.getsize(os.path.join(directory, bundle)), "version": manifest.get("version"),
            "image_platform": manifest.get("imagePlatform"), "dependencies": manifest.get("dependencies")}


def step_build_bundle(state: SeedDeployState) -> Dict[str, Any]:
    revision = state.facts["source_revision"]
    prebuilt = state.context.env.get(BUNDLE_ENV)
    if prebuilt:
        directory, built = os.path.abspath(prebuilt), False
    else:
        python = state.context.python
        if not python:
            raise StepFailed("no Python >= 3.11 for build_release.py; run `vps-sim doctor`")
        result = state.host.run([python, "-B", os.path.join(state.source_root, "scripts/delivery/build_release.py"),
                                 "--ref", revision, "--platform", state.guest.container_platform],
                                env=_host_env(state), timeout=3600, cwd=state.source_root)
        lines = result.stdout.strip().splitlines()
        if not result.ok or not lines or not os.path.isdir(lines[-1].strip()):
            raise StepFailed("build_release.py failed (exit {}): {}".format(result.returncode, _tail(result)))
        built_dir = lines[-1].strip()
        # The release tool writes under the source's ignored .local/artifacts/; the run owns its copy.
        directory = os.path.join(_private_dir(os.path.join(state.context.run_dir, "bundle")),
                                 os.path.basename(built_dir))
        shutil.move(built_dir, directory)
        built = True
    report = verify_bundle(directory, revision, state.guest.container_platform)
    state.bundle_dir = directory
    state.facts["bundle_sha256"] = report["bundle_sha256"]
    return dict(report, built=built, directory_name=os.path.basename(directory))


def step_build_cli(state: SeedDeployState) -> Dict[str, Any]:
    revision = state.facts["source_revision"]
    if state.runner_cli:
        path, built = os.path.abspath(state.runner_cli), False
    else:
        out = os.path.join(state.context.run_dir, "cli")
        # Same version convention as scripts/delivery/build_release.py, so the CLI matches the bundle revision.
        result = state.host.run([state.dotnet, "publish", os.path.join(state.source_root,
                                                                       "src/Municode.Cli/Municode.Cli.csproj"),
                                 "-c", "Release", "--runtime", state.guest.dotnet_rid, "--self-contained", "true",
                                 "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
                                 "-p:PublishTrimmed=false", "-p:DebugType=None", "-p:DebugSymbols=false",
                                 "-p:EnableVpsSimulator=true", "-p:Version=" + LOCAL_VERSION,
                                 "-p:SourceRevisionId=" + revision,
                                 "-p:IncludeSourceRevisionInInformationalVersion=false",
                                 "-p:InformationalVersion={}+sha.{}".format(LOCAL_VERSION, revision),
                                 "--artifacts-path", os.path.join(state.context.run_dir, "cli-build"), "-o", out],
                                env=_host_env(state), timeout=1800, cwd=state.source_root)
        if not result.ok:
            raise StepFailed("dotnet publish failed (exit {}): {}".format(result.returncode, _tail(result)))
        path, built = os.path.join(out, "municode"), True
    with open(path, "rb") as handle:
        if not state.guest.matches_elf(handle.read(64)):
            raise StepFailed("runner CLI is not a 64-bit Linux {} ELF executable".format(state.guest.lima_arch))
    state.cli_path = path
    sha = sha256_file(path)
    state.facts["cli_sha256"] = sha
    dotnet = state.host.run([state.dotnet, "--version"], timeout=30)
    return {"built": built, "sha256": sha, "bytes": os.path.getsize(path), "elf": state.guest.lima_arch,
            "simulator_build": built or "supplied", "dotnet_sdk": dotnet.stdout.strip() if dotnet.ok else None}


# -- simulator components -----------------------------------------------------

def step_lima_driver(state: SeedDeployState) -> Dict[str, Any]:
    state.driver = state.components.create_driver(state.context)
    limactl = state.host.run([state.context.env.get("VPS_SIM_LIMACTL") or "limactl", "--version"],
                             env=state.context.env, timeout=30)
    return {"network": state.context.network, "limactl": limactl.stdout.strip() if limactl.ok else None,
            "vm_type": state.guest.vm_type, "guest_arch": state.guest.lima_arch,
            "base_image_sha256": state.guest.image_sha256,
            "image_scope": "owner-cache" if state.guest == host_platform.MAC else "run-private"}


def step_emulator(state: SeedDeployState) -> Dict[str, Any]:
    state.emulator = state.components.start_supervised_emulator(
        state.context, driver="lima", lima_run=state.driver.run)
    state.closers.add("emulator", state.emulator.close)
    state.runner.emulator_url = state.emulator.url
    return {"url": state.emulator.url}


def step_runner(state: SeedDeployState) -> Dict[str, Any]:
    state.runner = state.components.start_runner(state.context, state.cli_path, None)
    state.closers.add("runner-forwards", state.runner.close)
    facts = state.runner.facts()
    if facts.get("machine") != state.guest.lima_arch:
        raise StepFailed("runner is not " + state.guest.lima_arch)
    if getattr(state.runner, "cli_sha256", None) != state.facts["cli_sha256"]:
        raise StepFailed("runner CLI differs from the reviewed build")
    version = state.runner.check(shlex.quote(CLI) + " --version", what="runner CLI --version", timeout=120)
    state.facts["cli_version"] = version.strip().splitlines()[-1] if version.strip() else ""
    if state.facts["source_revision"] not in version:
        raise StepFailed("runner CLI version does not embed the selected source revision")
    return {"instance": state.runner.instance, "role": "r", "ipv4": state.runner.ipv4,
            "cli_version": state.facts["cli_version"], **facts}


def step_dns_acme(state: SeedDeployState) -> Dict[str, Any]:
    try:
        state.dns = state.components.start_dns_acme(state.context)
    except components.ComponentUnavailable as error:
        raise Blocked(error.issues, error.what)
    state.closers.add("dns-acme", state.dns.close, guest=True)
    # `r` predates the seam's resolver hook (only later VMs get it); route its test zone the same way.
    dropin = "[Resolve]\nDNS={}\nDomains=~{}\n".format(state.dns.address, state.dns.zone)
    state.runner.root("install -d -m 755 /etc/systemd/resolved.conf.d && "
                      "cat > /etc/systemd/resolved.conf.d/50-municode-vps-sim.conf && "
                      "systemctl restart systemd-resolved", input_bytes=dropin.encode("ascii"))
    return {"directory_url": state.dns.directory_url, "dns": state.dns.address, "zone": state.dns.zone,
            "directory_ca_sha256": state.dns.directory_ca["sha256"],
            "issuer_root_sha256": state.dns.issuer_root["sha256"]}


TRUST_PATH = "/usr/local/share/ca-certificates/municode-vps-sim-test-root.crt"
TRUST_SCRIPT = "set -e; umask 022; cat > {p}.new; mv {p}.new {p}; update-ca-certificates >/dev/null".format(p=TRUST_PATH)


def step_test_ca_trust(state: SeedDeployState) -> Dict[str, Any]:
    """Trust the run's Pebble issuing root as public ACME roots are trusted on a real host.

    The seed CLI on `r` verifies HTTPS with system trust. VMs created later (the seed target)
    get the same root through the driver's private vendor-data; TLS verification stays on."""
    root = state.dns.verify_root()
    with open(root["path"], "rb") as handle:
        pem = handle.read()
    if hashlib.sha256(pem).hexdigest() != root["sha256"]:
        raise StepFailed("issuing root file differs from the seam's recorded SHA256")
    state.runner.root(TRUST_SCRIPT, input_bytes=pem, timeout=120)
    state.driver.run.set_test_ca(pem)
    return {"issuer_root_sha256": root["sha256"], "hosts": ["r", "later-vms"]}


def step_upload(state: SeedDeployState) -> Dict[str, Any]:
    uploaded = {}
    for name in sorted(os.listdir(state.bundle_dir)):
        if name.startswith("."):
            continue
        uploaded[name] = state.file_upload(state.runner, os.path.join(state.bundle_dir, name),
                                           BUNDLE_DIR + "/" + name, timeout=3600)
    with open(os.path.join(state.bundle_dir, "release-manifest.json"), encoding="utf-8") as handle:
        bundle = json.load(handle)["bundle"]
    if uploaded.get(bundle) != state.facts["bundle_sha256"]:
        raise StepFailed("uploaded bundle differs from the reviewed hash")
    return {"files": uploaded}


def _probe_emulator(state: SeedDeployState, url: str) -> bool:
    for attempt in range(30):
        probe = state.runner.sh("curl -fsS -o /dev/null -w '%{{http_code}}' -H 'Authorization: Bearer {}' {}locations"
                                .format(SIM_TOKEN, shlex.quote(url)), timeout=30)
        if probe.returncode == 0 and probe.output.strip() == "200":
            return True
        if attempt < 29:
            state.sleep(1)
    return False


def step_emulator_forward(state: SeedDeployState) -> Dict[str, Any]:
    local_port = int(state.emulator.url.rsplit(":", 1)[1].split("/", 1)[0])
    remote_port = state.port_picker()
    # The driver records the forward process in the run manifest; `runner.close` stops it.
    state.runner.reverse_forward(remote_port, local_port)
    state.remote_port = remote_port
    url = "http://127.0.0.1:{}/v1/".format(remote_port)
    if not _probe_emulator(state, url):
        raise StepFailed("runner cannot reach the emulator through its loopback forward")
    return {"runner_url": url, "http": 200}


def step_emulator_private(state: SeedDeployState) -> Dict[str, Any]:
    """Expose the emulator at the runner's private address for the seeded API and worker."""
    port = state.port_picker()
    relay = os.path.join(os.path.dirname(os.path.abspath(__file__)), "guest", "relay.py")
    with open(relay, "rb") as handle:
        state.runner.upload(handle.read(), WORKDIR + "/relay.py", mode="0700")
    url = "http://{}:{}/v1/".format(state.runner.ipv4, port)
    # Recorded before start; the relay lives only inside the runner VM and stops with it.
    state.context.record({"kind": "guest-endpoint", "role": "emulator-relay", "instance": state.runner.instance,
                          "url": url})
    state.runner.check("setsid nohup python3 {w}/relay.py {ip} {p} {t} >{w}/relay.log 2>&1 </dev/null & "
                       "echo $! >{w}/relay.pid".format(w=WORKDIR, ip=state.runner.ipv4, p=port, t=state.remote_port),
                       what="start emulator relay")
    if not _probe_emulator(state, url):
        raise StepFailed("emulator is not reachable at the runner's private address")
    state.test_hetzner_api = url
    return {"test_hetzner_api": url, "http": 200}


# -- seed --------------------------------------------------------------------

def _sim_flags(state: SeedDeployState) -> List[str]:
    """Simulator flags; plan binds them into the approval digest, so apply and resume repeat them exactly."""
    return ["--test-hetzner-api", state.test_hetzner_api,
            "--test-acme-directory", state.dns.directory_url,
            "--test-acme-directory-ca", WORKDIR + "/seed/acme-directory-ca.pem"]


def _cli(state: SeedDeployState, args: List[str], *, timeout: float = 900, env: Optional[Dict[str, str]] = None):
    values = {"XDG_CONFIG_HOME": CONFIG_HOME, "NO_COLOR": "1",
              "MUNICODE_VPS_SIM_HETZNER_API": "http://127.0.0.1:{}/v1/".format(state.remote_port)}
    values.update(env or {})
    script = "set -o pipefail; umask 077; cd {w}; {e} {cli} {a} </dev/null".format(
        w=WORKDIR, e=" ".join("{}={}".format(k, shlex.quote(v)) for k, v in sorted(values.items())),
        cli=shlex.quote(CLI), a=" ".join(shlex.quote(a) for a in args))
    return state.runner.sh(script, timeout=timeout)


def _journal(state: SeedDeployState) -> Dict[str, Any]:
    result = _cli(state, ["seed", "status", state.operation_id], timeout=120)
    try:
        journal, _ = json.JSONDecoder().raw_decode(result.output.strip())
    except ValueError:
        raise StepFailed("seed status printed no journal (exit {})".format(result.returncode))
    return journal


def _journal_summary(journal: Dict[str, Any]) -> Dict[str, Any]:
    server = journal.get("server") or {}
    return {"phase": journal.get("phase"), "last_failure_phase": journal.get("lastFailurePhase"),
            "server": {k: server.get(k) for k in ("id", "region", "size", "address") if k in server},
            "host_fingerprint": journal.get("hostFingerprint"), "host_prepared": journal.get("hostPrepared"),
            "install_started": journal.get("installStarted"), "health_verified": journal.get("healthVerified"),
            "instance_registered": journal.get("instanceRegistered")}


def _output_tail(output: str, lines: int = 12) -> List[str]:
    return [line for line in output.strip().splitlines() if "token" not in line.lower()][-lines:]


def step_seed_plan(state: SeedDeployState) -> Dict[str, Any]:
    state.capabilities.require(state.source_root, ["seed-test-hetzner", "seed-test-acme", "host-simulator-record"])
    with open(state.dns.directory_ca["path"], "rb") as handle:
        state.runner.upload(handle.read(), WORKDIR + "/seed/acme-directory-ca.pem", mode="0644")
    state.runner.upload(SIM_TOKEN.encode("ascii"), CREDENTIAL)
    result = _cli(state, ["seed", "plan", "--provider", "hetzner", "--region", REGION, "--size", state.guest.seed_size,
                          "--dashboard-hostname", DASHBOARD, "--api-hostname", API, "--gateway-domain", GATEWAY,
                          "--bundle-dir", BUNDLE_DIR, "--trust", "local-build", "--credential-file", CREDENTIAL,
                          "--workspace-provider", "no"] + _sim_flags(state), timeout=300)
    operation = re.search(r"^Seed operation: ([0-9a-f]{32})$", result.output, re.M)
    approval = re.search(r"^Approval digest: (\S+)$", result.output, re.M)
    if result.returncode != 0 or not operation or not approval:
        raise StepFailed("seed plan did not produce an approvable plan (exit {}): {}".format(
            result.returncode, _output_tail(result.output, 4)))
    state.operation_id = operation.group(1)
    state.facts["approval"] = approval.group(1)
    simulator = re.search(r"^VPS SIMULATOR \(local e2e only, not provider qualification\): (.+)$", result.output, re.M)
    if not simulator:
        raise StepFailed("seed plan did not bind the simulator flags")
    return {"operation_id": state.operation_id, "approval": state.facts["approval"], "seed_size": state.guest.seed_size,
            "simulator": simulator.group(1), "output_tail": _output_tail(result.output, 6)}


def _emulator_servers(state: SeedDeployState, timeout: float = 15) -> List[Dict[str, Any]]:
    request = urllib.request.Request(state.emulator.url + "servers",
                                     headers={"Authorization": "Bearer " + SIM_TOKEN})
    with urllib.request.urlopen(request, timeout=timeout) as response:
        return json.loads(response.read()).get("servers") or []


def _await_running(state: SeedDeployState, server_id: Optional[str], timeout: float) -> Dict[str, Any]:
    """Wait for the emulator's (asynchronous, like Hetzner) server create to reach `running` with an IPv4."""
    deadline = time.monotonic() + timeout
    while True:
        servers = _emulator_servers(state)
        if server_id is None and len(servers) == 1:
            server_id = str(servers[0]["id"])
        server = next((s for s in servers if str(s["id"]) == str(server_id)), None)
        if server_id is not None and server is None:
            raise StepFailed("emulator has no server {}".format(server_id))
        ipv4 = (((server or {}).get("public_net") or {}).get("ipv4") or {}).get("ip")
        if server and server.get("status") == "running" and ipv4:
            return {"id": str(server_id), "ipv4": ipv4}
        if server and server.get("status") not in ("initializing", "starting", "running"):
            raise StepFailed("emulator server {} is {}".format(server_id, server.get("status")))
        if time.monotonic() >= deadline:
            raise StepFailed("emulator server {} did not reach running".format(server_id))
        state.sleep(5)


def _seed_resume(state: SeedDeployState, timeout: float) -> Dict[str, Any]:
    result = _cli(state, ["seed", "resume", state.operation_id, "--credential-file", CREDENTIAL] + _sim_flags(state),
                  timeout=timeout)
    return {"exit": result.returncode, "output_tail": _output_tail(result.output)}


def step_seed_create(state: SeedDeployState) -> Dict[str, Any]:
    result = _cli(state, ["seed", "apply", state.operation_id, "--credential-file", CREDENTIAL,
                          "--approve", state.facts["approval"]] + _sim_flags(state), timeout=2400)
    evidence: Dict[str, Any] = {"exit": result.returncode, "output_tail": _output_tail(result.output)}
    journal = _journal(state)
    server = journal.get("server") or {}
    # Without DNS the first apply stops at awaiting_dns (exit 2); a slow first boot may stop it earlier
    # (exit 4). Both are resumable once the single operation-owned server exists.
    if result.returncode not in (0, 2, 4) or not journal.get("serverCreateStarted") or not server.get("id"):
        raise StepFailed("seed apply did not create a target (exit {}, phase {}): {}".format(
            result.returncode, journal.get("phase"), evidence["output_tail"][-4:]))
    started = time.monotonic()
    running = _await_running(state, str(server["id"]), timeout=900)
    if server.get("address") and server["address"] != running["ipv4"]:
        raise StepFailed("seed journal address differs from the emulator server")
    evidence["boot_wait_seconds"] = round(time.monotonic() - started, 1)
    if state.guest == host_platform.LINUX:
        count = state.driver.run.hardware_kvm_count()
        if count != 2:
            raise StepFailed("Expected runner and seed VM with verified hardware KVM")
        evidence["hardware_kvm_guests"] = count
    state.target = {"serverId": running["id"], "ipv4": running["ipv4"]}
    evidence["journal"] = _journal_summary(journal)
    return evidence


def _pinned_key(state: SeedDeployState, server_id: int) -> str:
    run = state.driver.run
    import lima_seed  # beside the harness; loaded by the driver
    for _name, path, meta in run._states():
        if meta.get("server_id") == server_id:
            key = lima_seed.known_key(path / "known_hosts")
            if not key:
                raise StepFailed("provider VM has no authenticated host-key pin")
            return key
    raise StepFailed("provider VM {} is not owned by this run".format(server_id))


def step_host_key_pin(state: SeedDeployState) -> Dict[str, Any]:
    """The CLI pins the first host key it sees (TOFU); the driver's enrollment pin must agree."""
    journal = _journal(state)
    resumes = []
    for _ in range(3):
        if journal.get("hostFingerprint") and journal.get("phase") == "awaiting_dns":
            break
        resumes.append(_seed_resume(state, timeout=2400))
        journal = _journal(state)
    if journal.get("phase") != "awaiting_dns" or not journal.get("hostFingerprint"):
        raise StepFailed("seed did not reach awaiting_dns with a pinned host key (phase {}): {}".format(
            journal.get("phase"), resumes[-1]["output_tail"][-4:] if resumes else []))
    server_id = int(state.target["serverId"])
    info = state.driver.inspect(server_id)
    if info is None or info.status != "running" or info.ipv4 != state.target["ipv4"]:
        raise StepFailed("emulator target does not match the running provider VM")
    expected = host_key_fingerprint(_pinned_key(state, server_id))
    if journal["hostFingerprint"] != expected:
        raise StepFailed("seed CLI pinned a host key other than the driver's authenticated pin")
    state.target["hostFingerprint"] = expected
    return {"server_id": server_id, "ipv4": info.ipv4, "host_fingerprint": expected,
            "resume_exits": [r["exit"] for r in resumes],
            "last_resume_tail": resumes[-1]["output_tail"] if resumes else [],
            "source": "lima enrollment HMAC pin (simulated provider console)", "journal": _journal_summary(journal)}


def step_dns_records(state: SeedDeployState) -> Dict[str, Any]:
    """Publish the seed's A records in the test zone and check them from `r` (the seed CLI's resolver)."""
    ip = state.target["ipv4"]
    records = {DASHBOARD: ip, API: ip, "*." + GATEWAY: ip}
    probes = [DASHBOARD, API, GATEWAY_PROBE]
    state.dns.set_records(records)
    for name in probes:
        answer = state.runner.check("getent ahostsv4 {} | awk 'NR==1{{print $1}}'".format(name),
                                    what="resolve " + name)
        if answer.strip() != ip:
            raise StepFailed("{} does not resolve to the target through the test DNS".format(name))
    return {"records": list(records), "ipv4": ip, "wildcard": "*.{} probed as {}".format(GATEWAY, GATEWAY_PROBE)}


def step_seed_resume(state: SeedDeployState) -> Dict[str, Any]:
    evidence = _seed_resume(state, timeout=3600)
    journal = _journal(state)
    evidence["journal"] = _journal_summary(journal)
    if evidence["exit"] != 0 or journal.get("phase") != "complete" or not journal.get("healthVerified"):
        raise StepFailed("seed resume did not complete (exit {}, phase {}): {}".format(
            evidence["exit"], journal.get("phase"), evidence["output_tail"][-4:]))
    if not any(line.startswith("Registered instance") for line in evidence["output_tail"]):
        raise StepFailed("seed resume did not register the instance")
    version = state.runner.sh("curl -fsS --max-time 20 https://{}/health/version".format(API), timeout=60)
    try:
        reported = json.loads(version.output) if version.returncode == 0 else {}
    except ValueError:
        reported = {}
    if reported.get("sourceRevision") != state.facts["source_revision"] or reported.get("trust") != "local-build":
        raise StepFailed("API /health/version does not report the selected revision with local-build trust")
    dashboard = state.runner.sh("curl -fsS -o /dev/null -w '%{{http_code}}' --max-time 20 https://{}/".format(DASHBOARD),
                                timeout=60)
    if dashboard.returncode != 0 or dashboard.output.strip() != "200":
        raise StepFailed("dashboard is not served over test-CA HTTPS")
    evidence["health_version"] = {k: reported.get(k) for k in ("tag", "sourceRevision", "trust")}
    evidence["dashboard_http"] = 200
    return evidence


def step_owner_bootstrap(state: SeedDeployState) -> Dict[str, Any]:
    """First-owner setup with the seed's one-time token, then approve a real CLI login from `r`."""
    with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "guest", "owner.py"), "rb") as handle:
        state.runner.upload(handle.read(), WORKDIR + "/guest/owner.py")
    env = "XDG_CONFIG_HOME={c} MUNICODE_API_URL={a} NO_COLOR=1".format(c=CONFIG_HOME, a=shlex.quote("https://" + API))
    login = "{e} {cli} login --no-browser </dev/null >{o} 2>&1; echo $? >{x}".format(
        e=env, cli=shlex.quote(CLI), o=LOGIN_OUT, x=LOGIN_EXIT)
    state.runner.check("umask 077; rm -f {o} {x}; setsid nohup bash -c {c} >/dev/null 2>&1 </dev/null &".format(
        o=LOGIN_OUT, x=LOGIN_EXIT, c=shlex.quote(login)), what="start municode login")
    session = None
    for _ in range(60):
        output = state.runner.sh("cat {} 2>/dev/null".format(LOGIN_OUT), timeout=30).output
        match = re.search(r"[?&]session=([A-Za-z0-9_-]{1,128})", output)
        if match:
            session = match.group(1)
            break
        state.sleep(1)
    if not session:
        raise StepFailed("municode login printed no login URL")
    token_file = "{}/municode/seed/{}/setup-token".format(CONFIG_HOME, state.operation_id)
    result = state.runner.sh("set -o pipefail; umask 077; cat {t} | python3 -B {w}/guest/owner.py bootstrap "
                             "--api {api} --console {console} --email {email} --secret-dir {d} --cli-session {s}".format(
                                 t=shlex.quote(token_file), w=WORKDIR, api=shlex.quote("https://" + API),
                                 console=shlex.quote("https://" + DASHBOARD), email=OWNER_EMAIL, d=OWNER_DIR,
                                 s=session), timeout=300)
    lines = result.output.strip().splitlines()
    try:
        summary = json.loads(lines[-1]) if result.returncode == 0 and lines else None
    except ValueError:
        summary = None
    if summary is None:
        raise StepFailed("owner bootstrap failed (exit {}): {}".format(result.returncode, lines[-1:]))
    organization_id = summary.get("organizationId")
    if not organization_id:
        raise StepFailed("owner bootstrap returned no organization identifier")
    state.facts["organization_id"] = organization_id
    exit_code = None
    for _ in range(60):
        exit_code = state.runner.sh("cat {} 2>/dev/null".format(LOGIN_EXIT), timeout=30).output.strip() or None
        if exit_code is not None:
            break
        state.sleep(1)
    output = state.runner.sh("cat {} 2>/dev/null".format(LOGIN_OUT), timeout=30).output
    if exit_code != "0" or "Logged in as " + OWNER_EMAIL not in output:
        raise StepFailed("municode login did not complete after approval (exit {})".format(exit_code))
    listed = state.runner.sh("{} {} workspaces list </dev/null".format(env, shlex.quote(CLI)), timeout=120)
    if listed.returncode != 0:
        raise StepFailed("authenticated `municode workspaces list` failed (exit {})".format(listed.returncode))
    return {"organization_id": organization_id, "setup_before": summary.get("setupBefore"),
            "setup_after": summary.get("setupAfter"), "approval": summary.get("approval"),
            "scopes": summary.get("scopes"), "sign_in_methods": summary.get("signInMethods"),
            "cli_login_exit": 0, "workspaces_list_exit": 0}


STEPS = [
    Step("source", step_source),
    Step("build-bundle", step_build_bundle, ("source",)),
    Step("build-cli", step_build_cli, ("source",)),
    Step("lima-driver", step_lima_driver),
    Step("runner", step_runner, ("lima-driver", "build-cli")),
    Step("emulator", step_emulator, ("lima-driver", "runner")),
    Step("dns-acme", step_dns_acme, ("runner",)),
    Step("test-ca-trust", step_test_ca_trust, ("dns-acme",)),
    Step("upload", step_upload, ("runner", "build-bundle")),
    Step("emulator-forward", step_emulator_forward, ("runner", "emulator")),
    Step("emulator-private", step_emulator_private, ("emulator-forward",)),
    Step("seed-plan", step_seed_plan, ("upload", "emulator-private", "test-ca-trust")),
    Step("seed-create", step_seed_create, ("seed-plan",)),
    Step("host-key-pin", step_host_key_pin, ("seed-create",)),
    Step("dns-records", step_dns_records, ("host-key-pin",)),
    Step("seed-resume", step_seed_resume, ("dns-records",)),
    Step("owner-bootstrap", step_owner_bootstrap, ("seed-resume",)),
]


def build(**_options) -> Scenario:
    return Scenario(NAME, list(STEPS), description=__doc__.strip().splitlines()[0])


State = SeedDeployState
