# SPDX-License-Identifier: MPL-2.0
import json
from pathlib import Path
import unittest

import hosted_evidence
from host_platform import LINUX


class HostedEvidenceTests(unittest.TestCase):
    def test_only_allowlisted_proof_is_exported_and_missing_kvm_or_cleanup_is_detected(self):
        artifacts = Path(__file__).resolve().parents[3] / ".local" / "artifacts"
        revision = "a" * 40
        data = {
            "source": {"revision": revision},
            "build-bundle": {"image_platform": "linux/amd64", "bundle_sha256": "b" * 64},
            "build-cli": {"elf": "x86_64", "sha256": "c" * 64},
            "runner": {"machine": "x86_64", "private_detail": "do-not-export"},
            "lima-driver": {"vm_type": "qemu", "limactl": "limactl version 2.3.0",
                            "base_image_sha256": LINUX.image_sha256, "image_scope": "run-private"},
            "seed-plan": {"seed_size": "cx23"},
            "seed-create": {"hardware_kvm_guests": 2},
        }
        report = {"status": "passed", "seconds": 2.5, "teardown": {"ok": True},
                  "steps": [{"name": name, "status": "passed", "seconds": 1.0, "evidence": values,
                             "detail": "do-not-export"} for name, values in data.items()]}
        manifest = {"run_id": "abcdef", "state": "down", "lima_home": {"path": str(artifacts / "z")},
                    "resources": [{"kind": kind, "state": "removed", "path": "do-not-export"}
                                  for kind in ("lima-instance", "lima-instance", "lima-network", "directory")]}
        output = hosted_evidence.summarize(report, manifest, artifacts, "abcdef", revision)
        self.assertTrue(all(output["checks"].values()), output)
        self.assertNotIn("do-not-export", json.dumps(output))
        data["seed-create"]["hardware_kvm_guests"] = 1
        manifest["resources"][1]["state"] = "present"
        output = hosted_evidence.summarize(report, manifest, artifacts, "abcdef", revision)
        self.assertFalse(output["checks"]["teardown"])
        self.assertFalse(output["checks"]["kvm"])
