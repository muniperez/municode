"""Synthetic Linux mount tables and bind lifecycle; never mounts the host."""
from pathlib import Path
import os
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))
import runtime as rt

ARTIFACTS = HERE.parents[1] / ".local/artifacts/runtime"


class MountTableTests(unittest.TestCase):
    def test_exact_same_filesystem_bind_and_escaped_path(self):
        table = ("1 0 8:1 / / rw - ext4 /dev/root rw\n"
                 "2 1 8:1 /backing /workspace/repos\\040tree rw,nosuid,nodev - ext4 /dev/root rw\n")
        with patch.object(Path, "read_text", return_value=table), \
                patch.object(os.path, "ismount", return_value=False):
            entry = rt.exact_mount("/workspace/repos tree")
            self.assertEqual(("8:1", "/backing", "/workspace/repos tree", "rw,nosuid,nodev"), entry)
            self.assertIsNone(rt.exact_mount("/workspace/repos"))

    def test_missing_corrupt_or_stacked_table_fails_closed(self):
        valid = "1 0 8:1 / / rw - ext4 /dev/root rw\n"
        bind = "2 1 8:1 /backing /workspace/repos rw,nodev,nosuid - ext4 /dev/root rw\n"
        for data in ("", "garbage\n", valid + bind + bind, valid + "2 1 8:1 / /bad\\xx rw - ext4 x rw\n"):
            with self.subTest(data=data), patch.object(Path, "read_text", return_value=data):
                with self.assertRaises(rt.Blocked):
                    rt.exact_mount("/workspace/repos")
        with patch.object(Path, "read_text", side_effect=OSError("unavailable")), self.assertRaises(rt.Blocked):
            rt.exact_mount("/workspace/repos")


class CheckoutMountTests(unittest.TestCase):
    def setUp(self):
        ARTIFACTS.mkdir(parents=True, exist_ok=True)
        directory = tempfile.TemporaryDirectory(dir=ARTIFACTS)
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.workspace = self.root / "workspace"
        self.repos = self.workspace / "repos"
        self.repos.mkdir(parents=True)
        self.backing = self.root / "local"
        (self.backing / "repos").mkdir(parents=True)
        self.adapter = rt.Linux(dict(workspace=str(self.workspace), storageLayout=2))
        self.entry = ("8:1", "/local/repos", str(self.repos), "rw,nodev,nosuid")

    def verify(self, entry, same=True):
        original_stat = os.stat
        def stat_path(path, *args, **kwargs):
            if same and Path(path) == self.repos:
                return original_stat(self.backing / "repos", *args, **kwargs)
            return original_stat(path, *args, **kwargs)
        with patch.object(rt, "LOCAL_ROOT", str(self.backing)), \
                patch.object(rt, "exact_mount", return_value=entry), \
                patch.object(rt.os, "stat", side_effect=stat_path), \
                patch.object(rt.os.path, "ismount", return_value=False):
            self.adapter.verify_repos_mount()

    def test_bind_identity_options_and_missing_are_checked(self):
        self.verify(self.entry)
        for entry, same in ((None, True), (self.entry, False),
                            (self.entry[:3] + ("rw",), True)):
            with self.subTest(entry=entry, same=same), self.assertRaises(rt.Blocked):
                self.verify(entry, same)

    def test_existing_verified_bind_is_reused_and_never_remounted(self):
        with patch.object(rt, "exact_mount", return_value=self.entry), \
                patch.object(self.adapter, "verify_repos_mount") as verify, \
                patch.object(self.adapter, "local_root", return_value=self.backing), \
                patch.object(self.adapter, "has_verified_local_checkout", return_value=True), \
                patch.object(rt, "run") as command:
            self.assertEqual({"action": "attached"}, self.adapter.attach_repos())
            verify.assert_called_once_with(writable=True)
            command.assert_not_called()

    def test_fence_unmount_verifies_identity_and_detachment(self):
        with patch.object(rt, "exact_mount", side_effect=[self.entry, None]), \
                patch.object(self.adapter, "verify_repos_mount") as verify, \
                patch.object(self.adapter, "verify_local_mount"), \
                patch.object(self.adapter, "mount_source", return_value=None), \
                patch.object(self.adapter, "scratch_helper"), patch.object(rt, "run") as command:
            self.adapter.unmount()
            verify.assert_called_once_with(writable=False)
            command.assert_called_once_with(["umount", str(self.repos)])
        with patch.object(rt, "exact_mount", side_effect=[self.entry, self.entry]), \
                patch.object(self.adapter, "verify_repos_mount"), \
                patch.object(self.adapter, "scratch_helper"), patch.object(rt, "run"), \
                self.assertRaisesRegex(rt.Blocked, "did not detach"):
            self.adapter.unmount()

    def test_hidden_mountpoint_data_is_not_overmounted(self):
        (self.repos / "user-file").write_text("keep")
        with patch.object(rt, "exact_mount", return_value=None), patch.object(rt, "run") as command, \
                self.assertRaisesRegex(rt.Blocked, "hidden data"):
            self.adapter.attach_repos()
        command.assert_not_called()
        self.assertEqual("keep", (self.repos / "user-file").read_text())

    def test_rollback_refuses_changed_or_ambiguous_mount(self):
        for result in (self.entry, rt.Blocked("Ambiguous stacked mount")):
            with self.subTest(result=result), patch.object(rt, "exact_mount",
                    side_effect=result if isinstance(result, Exception) else None,
                    return_value=result), patch.object(rt, "run") as command, \
                    self.assertRaises(rt.Blocked):
                rt.rollback_bind(self.repos, self.backing / "repos")
            command.assert_not_called()
