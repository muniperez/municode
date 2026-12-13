#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Verify component digests inside an extracted Municode release."""

import hashlib
import json
from pathlib import Path
import re
import stat
import sys


def fail(message):
    raise ValueError(message)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def verify_env_contract(root, contract):
    template = {}
    for line in (root / ".env.example").read_text().splitlines():
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        key, separator, value = line.partition("=")
        if not separator or not re.fullmatch(r"[A-Z][A-Z0-9_]*", key) or key in template:
            fail(f"Invalid or duplicate environment assignment: {key}")
        template[key] = value
    if not isinstance(contract, dict) or contract.keys() != template.keys():
        fail("Environment contract keys do not match .env.example.")
    for key, entry in contract.items():
        if (not isinstance(entry, dict) or entry.keys() - {"owner", "default"}
                or entry.get("owner") not in ("release", "installer", "operator")
                or ("default" in entry and (entry["owner"] != "operator" or entry["default"] != template[key]))):
            fail(f"Invalid environment contract entry: {key}")
    return template


def verify_deploy_contract(root, manifest):
    if type(manifest.get("deployProtocol")) is not int or manifest["deployProtocol"] != 1:
        fail("Unsupported deploy protocol.")
    if not re.fullmatch(r"(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)"
                        r"(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?", manifest["version"]):
        fail("Invalid release version.")
    if not re.fullmatch(r"[0-9a-f]{40}|[0-9a-f]{64}", manifest["sourceRevision"]):
        fail("Invalid release source revision.")
    migrations = manifest["migrations"]
    if not isinstance(migrations, dict) or migrations.keys() != {"postgres", "sqlite"}:
        fail("Expected Postgres and SQLite migration inventories.")
    for provider, ids in migrations.items():
        if (not isinstance(ids, list) or not ids
                or any(not isinstance(id, str) or not re.fullmatch(r"[0-9]{14}_[A-Za-z0-9_]+", id) for id in ids)
                or ids != sorted(set(ids))):
            fail(f"Invalid ordered migration inventory: {provider}")
    contract = json.loads((root / "env-contract.json").read_text())
    template = verify_env_contract(root, contract)
    if manifest.get("envContract") != contract:
        fail("Manifest environment contract differs from env-contract.json.")
    if {"imageArchives", "imagePlatform", "sourceDirty"} & manifest.keys():
        verify_local_images(root, manifest, template, contract)


def verify_local_images(root, manifest, template, contract):
    if type(manifest.get("sourceDirty")) is not bool:
        fail("Missing local source checkout status.")
    if manifest.get("imagePlatform") not in ("linux/amd64", "linux/arm64"):
        fail("Invalid local image platform.")
    images = manifest.get("imageArchives")
    if not isinstance(images, dict) or images.keys() != {"api", "worker", "gateway"}:
        fail("Incomplete local image archive inventory.")
    image_directory = root / "images"
    if {entry.name for entry in image_directory.iterdir()} != {f"{name}.tar" for name in images}:
        fail("Local image archive directory differs from its manifest.")
    env = {"MUNICODE_RUNTIME_PULL_POLICY": "never"}
    for name, image in images.items():
        relative = f"images/{name}.tar"
        image_id = image["imageId"]
        if image["path"] != relative or not re.fullmatch(r"sha256:[0-9a-f]{64}", image_id):
            fail(f"Invalid local image metadata: {name}")
        reference = f"municode-{name}:local-{image_id.removeprefix('sha256:')}"
        if image["reference"] != reference:
            fail(f"Invalid local image reference: {name}")
        path = root / relative
        if not stat.S_ISREG(path.stat().st_mode) or digest(path) != image["sha256"]:
            fail(f"Local image archive digest mismatch: {name}")
        env[f"MUNICODE_{name.upper()}_IMAGE"] = reference
    for key, value in env.items():
        if template.get(key) != value or contract.get(key) != {"owner": "release"}:
            fail(f"Invalid local image environment setting: {key}")


SIMULATOR_ACME_EMAIL = "simulator-console@vps-sim.example.com"
SIMULATOR_API_ACME_EMAIL = "simulator-api@vps-sim.example.com"
SIMULATOR_API_SITE = "{$API_HOSTNAME} {\n"
SIMULATOR_API_ACME = (
    "\ttls {\n\t\tissuer acme {\n"
    f"\t\t\temail {SIMULATOR_API_ACME_EMAIL}\n"
    "\t\t}\n\t}\n"
)


def render_test_acme_caddyfile(caddy, directory, ca_path):
    if not caddy.startswith("{\n") or "acme_ca" in caddy or caddy.count(SIMULATOR_API_SITE) != 1:
        raise ValueError("Packaged Caddy configuration changed; review the simulator overlay.")
    # CertMagic 0.17 registers the two startup sites concurrently without an account lock.
    # Give them separate storage keys; after console readiness the gateway reuses its account.
    global_options = (f"\tacme_ca {directory}\n\tacme_ca_root {ca_path}\n"
                      f"\temail {SIMULATOR_ACME_EMAIL}\n")
    return ("{\n" + global_options + caddy[2:]).replace(
        SIMULATOR_API_SITE, SIMULATOR_API_SITE + SIMULATOR_API_ACME)


def valid_test_acme_accounts(caddy, acme):
    counts = (caddy.count(SIMULATOR_ACME_EMAIL), caddy.count(SIMULATOR_API_ACME_EMAIL))
    # Releases rendered before account isolation remain usable for resume and rollback.
    return counts == (0, 0) or (
        acme and counts == (1, 1)
        and f"\temail {SIMULATOR_ACME_EMAIL}\n" in caddy.split("\n}\n", 1)[0]
        and SIMULATOR_API_SITE + SIMULATOR_API_ACME in caddy
    )


def verify_simulator_overlay(root, manifest):
    """A release may carry a host-rendered simulator overlay only with its record, and only for a local build."""
    marker, ca = root / "simulator.json", root / "simulator-acme-ca.pem"
    caddy, compose = (root / "Caddyfile").read_text(), (root / "compose.yml").read_text()
    if not marker.exists():
        if ca.exists() or "acme_ca" in caddy or "Providers__" in compose or not valid_test_acme_accounts(caddy, False):
            fail("Simulator configuration without a simulator record.")
        return
    record = json.loads(marker.read_text())
    if (not stat.S_ISREG(marker.stat().st_mode) or "imageArchives" not in manifest
            or manifest.get("sourceDirty") is not False or not isinstance(record, dict) or not record
            or record.keys() - {"testHetznerApi", "testAcmeDirectory", "testAcmeCaSha256"}):
        fail("A simulator overlay is allowed only on a clean local build.")
    acme = "testAcmeCaSha256" in record
    if (acme != ca.exists() or acme != ("testAcmeDirectory" in record)
            or (acme and (not stat.S_ISREG(ca.stat().st_mode) or digest(ca) != record["testAcmeCaSha256"]))
            or caddy.count("acme_ca") != (2 if acme else 0)
            or not valid_test_acme_accounts(caddy, acme)
            or compose.count("Providers__") != (2 if "testHetznerApi" in record else 0)):
        fail("Simulator overlay does not match its record.")


def main(root=None):
    if root is None:
        root = Path(__file__).resolve().parent
    for entry in root.rglob("*"):
        if entry.is_symlink():
            fail(f"Symlinks are forbidden in a release: {entry}")
    manifest = json.loads((root / "release-manifest.json").read_text())
    if manifest.get("schemaVersion") != 1 or manifest.get("product") != "municode":
        fail("Unexpected release manifest.")
    verify_deploy_contract(root, manifest)
    verify_simulator_overlay(root, manifest)
    agent = root / "deploy_host.py"
    if not agent.is_file() or manifest.get("hostAgent") != {"path": agent.name, "sha256": digest(agent)}:
        fail("Host deploy agent inventory mismatch.")
    roots = {
        "api": root / "runtime" / "api",
        "worker": root / "runtime" / "worker",
        "gateway": root / "runtime" / "gateway",
        "dashboard": root / "dashboard",
        "cli": root / "cli",
    }
    for component, component_root in roots.items():
        expected = manifest["components"][component]
        actual = []
        for entry in sorted(component_root.rglob("*")):
            if entry.is_file():
                actual.append(
                    {"path": entry.relative_to(component_root).as_posix(),
                     "sha256": digest(entry),
                     "size": entry.stat().st_size,
                     "executable": bool(entry.stat().st_mode & stat.S_IXUSR)}
                )
                if not stat.S_ISREG(entry.stat().st_mode):
                    fail(f"Non-regular release file: {entry}")
        if actual != expected["files"]:
            fail(f"Component inventory mismatch: {component}")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except (OSError, TypeError, ValueError, KeyError, json.JSONDecodeError) as error:
        print(f"Release verification failed: {error}", file=sys.stderr)
        raise SystemExit(1)
