# SPDX-License-Identifier: MPL-2.0
import concurrent.futures
import hashlib
import io
from pathlib import Path
import sys
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "harness" / "tests"))
from support import scratch_dir  # noqa: E402

from image_cache import ImageCache, ImageCacheError  # noqa: E402


class ImageCacheTests(unittest.TestCase):
    def setUp(self):
        scratch = scratch_dir()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.blob = b"pinned Ubuntu fixture"
        self.digest = hashlib.sha256(self.blob).hexdigest()
        self.fetch = mock.Mock(side_effect=lambda _: io.BytesIO(self.blob))
        self.cache = ImageCache(self.root, fetch=self.fetch)
        self.entry = self.cache.root / ("sha256-" + self.digest + ".img")

    def prepare(self, name):
        return self.cache.materialize("https://example.test/image", self.digest, self.root / name)

    def test_concurrent_miss_and_hit_copy_independent_files_and_prune_only_cache(self):
        with concurrent.futures.ThreadPoolExecutor(2) as pool:
            results = list(pool.map(self.prepare, ["run-one", "run-two"]))
        self.assertCountEqual(results, ["miss", "hit"])
        self.fetch.assert_called_once()
        (self.root / "run-one").write_bytes(b"modified guest")
        self.assertEqual(self.blob, self.entry.read_bytes())
        self.assertEqual(1, self.cache.prune())
        self.assertTrue((self.cache.root / ".lock").is_file())
        self.assertEqual(self.blob, (self.root / "run-two").read_bytes())

    def test_corrupt_entry_is_reported_then_repaired_before_use(self):
        self.prepare("run-one")
        self.entry.write_bytes(b"corrupt")
        self.assertFalse(self.cache.status()[0]["verified"])
        self.assertEqual("repaired", self.prepare("run-two"))
        self.assertEqual(self.blob, (self.root / "run-two").read_bytes())
        self.assertEqual(2, self.fetch.call_count)

    def test_invalid_download_leaves_no_entry_or_run_copy(self):
        self.fetch.side_effect = lambda _: io.BytesIO(b"wrong image")
        with self.assertRaisesRegex(ImageCacheError, "pinned SHA-256"):
            self.prepare("run-one")
        self.assertEqual([], self.cache.status())
        self.assertEqual([".lock"], [item.name for item in self.cache.root.iterdir()])
        self.assertFalse((self.root / "run-one").exists())

    def test_rejects_symlink_entry_without_modifying_target(self):
        self.prepare("run-one")
        self.entry.unlink()
        self.entry.symlink_to(self.root / "run-one")
        with self.assertRaises(OSError):
            self.prepare("run-two")
        with self.assertRaises(OSError):
            self.cache.prune()
        self.assertEqual(self.blob, (self.root / "run-one").read_bytes())
