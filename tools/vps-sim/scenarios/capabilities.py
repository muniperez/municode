# SPDX-License-Identifier: MPL-2.0
"""Capability probes for simulator seams delivered by other issues.

Each probe inspects the source revision under test (not the host) and
returns whether the documented interface exists. A missing capability makes
the dependent step fail with `blocked: depends on #NNN`; the scenario never
emulates or bypasses the missing component.

| Key | Issue | Probe | Interface the scenario uses |
| --- | --- | --- | --- |
| `seed-test-hetzner` | #360 | `src/Municode.Cli` (non-test `.cs`) contains `--test-hetzner-api` | Simulator-build `municode seed plan/apply/resume --test-hetzner-api http://RFC1918:PORT/v1/`, bound into the approval digest and passed to the host install. |
| `seed-test-acme` | #360 | `src/Municode.Cli` contains `--test-acme-directory` | `--test-acme-directory URL --test-acme-directory-ca FILE`, bound into the approval digest. |
| `provider-endpoint-guard` | #361 | `src/Municode.Common` contains `SimulatorOnly` | `Providers:Hetzner:BaseUrl` + `SimulatorOnly=true` accepted by API/worker startup only with the synthetic credential. |
| `host-simulator-record` | #362 | `packaging/bundle/install_host.py` defines `SIMULATOR_RECORD` | Host installer persists the simulator flags (`simulator.json`) and renders the Caddy test-ACME snippet. |
| `lima-dns` | #359 | `tools/vps-sim/dns-acme/seam.py` defines `start_for_run` | `start_for_run(context)` needs `context.driver` and `context.runner`; handle has `address`, `zone`, `directory_url`, `directory_ca`/`issuer_root`, `set_records()`, `verify_root()`, `close()`. |

Later scenarios add their own keys here (for example simulator-only arm64
workspaces, #365) and call `require()` from the step that needs them.
"""

import os
import re
from dataclasses import dataclass
from typing import Callable, Dict, Iterable, List, Tuple

from .framework import Blocked


@dataclass(frozen=True)
class Capability:
    key: str
    issue: str
    what: str
    probe: Callable[[str], bool]


def _grep(root: str, relative_dir: str, pattern: str, suffixes: Tuple[str, ...]) -> bool:
    regex = re.compile(pattern)
    base = os.path.join(root, relative_dir)
    for directory, _, files in os.walk(base):
        relative = directory[len(base):]
        if "Tests" in relative or "/tests" in relative or "/bin" in relative or "/obj" in relative:
            continue
        for name in files:
            if name.endswith(suffixes):
                try:
                    with open(os.path.join(directory, name), encoding="utf-8", errors="replace") as handle:
                        if regex.search(handle.read()):
                            return True
                except OSError:
                    continue
    return False


def _file_contains(root: str, relative: str, pattern: str) -> bool:
    try:
        with open(os.path.join(root, relative), encoding="utf-8", errors="replace") as handle:
            return re.search(pattern, handle.read(), re.M) is not None
    except OSError:
        return False


CAPABILITIES: Dict[str, Capability] = {c.key: c for c in (
    Capability("seed-test-hetzner", "#360", "seed wiring of --test-hetzner-api",
               lambda root: _grep(root, "src/Municode.Cli", r"--test-hetzner-api", (".cs",))),
    Capability("seed-test-acme", "#360", "seed wiring of the test ACME directory",
               lambda root: _grep(root, "src/Municode.Cli", r"--test-acme-directory", (".cs",))),
    Capability("provider-endpoint-guard", "#361", "Hetzner BaseUrl/SimulatorOnly endpoint guard",
               lambda root: _grep(root, "src/Municode.Common", r"\bSimulatorOnly\b", (".cs",))),
    Capability("host-simulator-record", "#362", "host installer simulator record and Caddy test ACME",
               lambda root: _file_contains(root, "packaging/bundle/install_host.py", r"^SIMULATOR_RECORD\s*=")),
    Capability("lima-dns", "#359", "DNS/Pebble seam on the Lima network",
               lambda root: _file_contains(root, "tools/vps-sim/dns-acme/seam.py", r"def start_for_run\b")),
    Capability("simulator-arm64-workspaces", "#365", "simulator-only arm64 stock-Ubuntu workspace path",
               lambda root: _file_contains(root, "src/Municode.Common/Services/WorkspaceArchitecture.cs",
                                           r"SimulatorArm64")
               and _file_contains(root, "templates/development-workspaces/image/manifest.lock.arm64-sim.json",
                                  r'"simulatorOnly"\s*:\s*true')),
)}


def missing(root: str, keys: Iterable[str]) -> List[Capability]:
    return [CAPABILITIES[k] for k in keys if not CAPABILITIES[k].probe(root)]


def require(root: str, keys: Iterable[str]) -> None:
    gaps = missing(root, keys)
    if gaps:
        raise Blocked([c.issue for c in gaps], "; ".join(c.what for c in gaps))


def report(root: str) -> Dict[str, bool]:
    return {key: cap.probe(root) for key, cap in CAPABILITIES.items()}
