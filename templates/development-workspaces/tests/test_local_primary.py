"""Layout 3 lifecycle and system-disk binds; synthetic kernel, no cloud or root."""
import io
import json
import os
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))
import disk_usage as du
import runtime as rt
import scratch_mounts as sm
import storage_tiers as st
import t3_connect as connect
from test_runtime import FakeLinux

ARTIFACTS = HERE.parents[1] / ".local/artifacts/runtime"


class LocalLinux(FakeLinux):
    def mount_local(self, create=False, readonly=False):
        self.events.append("local-bind")
        self.mounted = True
        self.ro = readonly

    def writable(self):
        self.events.append("writable")
        super().writable()

    def thaw(self):
        self.events.append("thaw")
        super().thaw()


class LocalPrimaryTests(unittest.TestCase):
    def setUp(self):
        ARTIFACTS.mkdir(parents=True, exist_ok=True)
        directory = tempfile.TemporaryDirectory(dir=ARTIFACTS)
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.workspace = self.root / "workspace"
        self.workspace.mkdir()
        self.config = dict(vmId="local", generation=7, kind="primary", uid=2000, gid=2000,
                           workspace=str(self.workspace), storageLayout=3, volume=None)
        self.adapter = LocalLinux()
        self.runtime = rt.Runtime(self.config, self.root / "state", self.adapter, git=Mock(spec=rt.Git))

    def call(self, action, operation="stop", **values):
        return self.runtime.handle(dict(vmId="local", generation=7, operationId=operation, action=action,
                                        gatewayAdmissionsFenced=True, unobservableToolsAbsent=True,
                                        t3SnapshotSequence=0) | values)

    def bootstrap(self):
        return self.call("bootstrap", operation="bootstrap")

    def resume(self, receipt, operation="start"):
        return self.call("resume", operation=operation, deletionNotCommitted=True,
                         frozenReceiptId=receipt["receiptId"], frozenOperationId=receipt["operationId"])

    def test_bootstrap_retry_needs_no_volume_checkpoint_or_relocation(self):
        for unused in ("mount", "migrate_layout", "attach_repos", "checkpoint_repos", "scratch_resume"):
            setattr(self.adapter, unused, Mock(side_effect=AssertionError(unused)))
        self.assertEqual("BootstrapReady", self.bootstrap()["type"])
        (self.workspace / "retained").write_text("local data")
        self.bootstrap()
        self.assertEqual("local data", (self.workspace / "retained").read_text())
        self.assertEqual(["local-bind", "layout"] * 2, self.adapter.events)
        self.assertEqual("Ready", self.runtime.s["phase"])

    def test_stop_keeps_disk_frozen_then_receipt_bound_resume_same_generation(self):
        self.bootstrap()
        self.adapter.events.clear()
        receipt = self.call("quiesce")
        self.assertEqual("PrimaryQuiesced", receipt["type"])
        self.assertEqual(3, receipt["storageLayout"])
        self.assertFalse(receipt["unmounted"])
        self.assertFalse({"filesystemUuid", "volume", "checkpoint", "backup"} & receipt.keys())
        self.assertEqual("Frozen", self.runtime.s["phase"])
        self.assertTrue(self.adapter.mounted and self.adapter.frozen and self.adapter.ro)
        self.assertEqual(["idle", "freeze", "idle", "t3-proof", "stop-services",
                          "idle", "t3-proof", "readonly"], self.adapter.events)
        self.assertEqual(receipt, self.call("quiesce"))
        self.call("receipt-validate", receiptId=receipt["receiptId"])
        resumed = self.resume(receipt)
        self.assertEqual(("RuntimeResumed", 7), (resumed["type"], resumed["generation"]))
        self.assertEqual("Ready", self.runtime.s["phase"])
        self.assertFalse(self.adapter.frozen or self.adapter.ro)
        self.assertEqual(resumed, self.resume(receipt))
        self.assertEqual(1, self.adapter.events.count("start-services"))
        with self.assertRaisesRegex(rt.Blocked, "Stale receipt"):
            self.call("receipt-validate", receiptId=receipt["receiptId"])

    def test_stop_requires_idle_and_gateway_fence_without_losing_data(self):
        self.bootstrap()
        with self.assertRaisesRegex(rt.Blocked, "Fence gateway"):
            self.call("quiesce", gatewayAdmissionsFenced=False)
        self.adapter.unknown = True
        with self.assertRaisesRegex(rt.Blocked, "Unregistered"):
            self.call("quiesce")
        self.assertEqual("Fenced", self.runtime.s["phase"])
        self.assertNotIn("readonly", self.adapter.events)
        self.assertNotIn("unmount", self.adapter.events)
        self.adapter.unknown = False
        self.adapter.frozen = self.adapter.ro = True  # Boot recovery preserves the pending fence.
        self.call("cancel-drain")
        self.assertEqual("Ready", self.runtime.s["phase"])
        self.assertFalse(self.adapter.frozen or self.adapter.ro)
        self.assertIn("start-services", self.adapter.events)

    def test_partial_stop_can_retry_flush_or_cancel_before_receipt(self):
        self.bootstrap()
        original = self.adapter.readonly
        self.adapter.readonly = Mock(side_effect=rt.Blocked("flush failed"))
        with self.assertRaisesRegex(rt.Blocked, "flush failed"):
            self.call("quiesce")
        self.assertEqual("Frozen", self.runtime.s["phase"])
        self.assertFalse(self.runtime.s.get("freezeCompleted"))
        self.adapter.readonly = original
        receipt = self.call("quiesce")
        self.assertTrue(self.runtime.s["freezeCompleted"])
        self.assertEqual("PrimaryQuiesced", receipt["type"])
        self.resume(receipt)
        self.adapter.readonly = Mock(side_effect=rt.Blocked("flush failed"))
        with self.assertRaises(rt.Blocked):
            self.call("quiesce", operation="next-stop")
        self.call("resume", operation="next-stop", deletionNotCommitted=True)
        self.assertEqual("Ready", self.runtime.s["phase"])

    def test_resume_rejects_stale_receipt_and_retries_durable_intent_after_restart(self):
        self.bootstrap()
        receipt = self.call("quiesce")
        for fields in (dict(frozenReceiptId="stale", frozenOperationId="stop"),
                       dict(frozenReceiptId=receipt["receiptId"], frozenOperationId="other")):
            with self.subTest(fields=fields), self.assertRaisesRegex(rt.Blocked, "current frozen receipt"):
                self.call("resume", operation="start", deletionNotCommitted=True, **fields)
        self.adapter.start_services = Mock(side_effect=rt.Blocked("T3 not ready"))
        with self.assertRaisesRegex(rt.Blocked, "T3 not ready"):
            self.resume(receipt)
        self.assertEqual("Resuming", self.runtime.s["phase"])
        self.assertNotIn("stop", self.runtime.s["receipts"])
        self.runtime = rt.Runtime(self.config, self.root / "state", self.adapter, git=Mock(spec=rt.Git))
        with self.assertRaisesRegex(rt.Blocked, "Another operation"):
            self.resume(receipt, operation="other")
        self.adapter.start_services = Mock()
        self.resume(receipt)
        self.assertEqual("Ready", self.runtime.s["phase"])
        self.adapter.start_services.assert_called_once_with()

    def test_same_stop_operation_can_recover_receipt_lost_to_ssh_timeout(self):
        self.bootstrap()
        receipt = self.call("quiesce")
        self.adapter.start_services = Mock(side_effect=rt.Blocked("T3 not ready"))
        with self.assertRaises(rt.Blocked):
            self.call("resume", deletionNotCommitted=True)
        self.assertEqual(receipt["receiptId"], self.runtime.s["resumeIntent"]["frozenReceiptId"])
        self.adapter.start_services = Mock()
        resumed = self.call("resume", deletionNotCommitted=True)
        self.assertEqual(receipt["receiptId"], resumed["frozenReceiptId"])
        self.assertEqual(resumed, self.call("resume", deletionNotCommitted=True))
        self.adapter.start_services.assert_called_once_with()

    def test_resume_completion_persistence_crash_replays_receipt_or_retries_intent(self):
        self.bootstrap()
        for failure in ("before-state-write", "after-state-write", "receipt-file-write"):
            with self.subTest(failure=failure):
                receipt = self.call("quiesce", operation="stop-" + failure)
                operation = "start-" + failure
                original = rt.atomic_json
                injected = False
                def interrupted_write(path, value):
                    nonlocal injected
                    completion = path == self.runtime.state_file and value.get("phase") == "Ready"
                    receipt_file = path.parent == self.runtime.root / "receipts" and \
                        value.get("type") == "RuntimeResumed"
                    if not injected and ((completion and failure != "receipt-file-write") or
                                         (receipt_file and failure == "receipt-file-write")):
                        injected = True
                        if failure == "after-state-write":
                            original(path, value)
                        raise OSError("simulated resume persistence crash")
                    return original(path, value)
                with patch.object(rt, "atomic_json", side_effect=interrupted_write), \
                        self.assertRaisesRegex(OSError, "simulated resume persistence crash"):
                    self.resume(receipt, operation=operation)
                self.assertTrue(injected)
                persisted = json.loads(self.runtime.state_file.read_text())
                if failure == "before-state-write":
                    self.assertEqual("Resuming", persisted["phase"])
                    self.assertEqual(operation, persisted["resumeIntent"]["operationId"])
                    self.assertNotIn(operation, persisted["receipts"])
                else:
                    self.assertEqual("Ready", persisted["phase"])
                    self.assertEqual("RuntimeResumed", persisted["receipts"][operation]["type"])
                    self.assertNotIn("resumeIntent", persisted)
                self.runtime = rt.Runtime(self.config, self.root / "state", self.adapter, git=Mock(spec=rt.Git))
                started = self.adapter.events.count("start-services")
                resumed = self.resume(receipt, operation=operation)
                self.assertEqual("Ready", self.runtime.s["phase"])
                self.assertEqual(receipt["receiptId"], resumed["frozenReceiptId"])
                self.assertEqual(receipt["operationId"], resumed["frozenOperationId"])
                self.assertEqual(resumed, json.loads(self.runtime.state_file.read_text())["receipts"][operation])
                self.assertEqual(resumed, self.resume(receipt, operation=operation))
                self.assertEqual(started + (failure == "before-state-write"),
                                 self.adapter.events.count("start-services"))

    def test_unsupported_storage_paths_fail_explicitly_and_layouts_1_2_still_require_volume(self):
        for changes in (dict(volume={"id": "external"}), dict(backup={"recipient": "key"}),
                        dict(restore={"id": "restore"}), dict(requireFreshBackup=True),
                        dict(checkpointIntervalSeconds=60), dict(migrateStorageLayout=True),
                        dict(localReposRoot="/different/repos"), dict(kind="ephemeral")):
            with self.subTest(changes=changes), self.assertRaises(rt.Blocked):
                rt.Runtime(self.config | changes, self.root / "bad-state", self.adapter, git=Mock())
        for layout in (1, 2):
            with self.subTest(layout=layout), self.assertRaisesRegex(rt.Blocked, "Primary volume claim"):
                rt.Runtime(self.config | dict(storageLayout=layout), self.root / "bad-state",
                           self.adapter, git=Mock())
        self.bootstrap()
        with self.assertRaisesRegex(rt.Blocked, "does not support"):
            self.call("quiesce", backupRequired=True)
        self.call("quiesce")
        for action in ("backup", "backup-ack", "restore"):
            with self.subTest(action=action), self.assertRaisesRegex(rt.Blocked, "does not support"):
                self.call(action)
        with self.assertRaisesRegex(rt.Blocked, "does not support"):
            self.runtime.restore({})
        with self.assertRaisesRegex(rt.Blocked, "does not support"):
            self.runtime.export_backup("missing", io.BytesIO())
        self.assertEqual("Unsupported", self.call("status")["backup"]["state"])
        self.assertEqual(dict(action="disabled"), rt.checkpoint_periodic(self.config, self.root / "state"))

    def test_folder_delete_uses_same_disk_without_layout2_cross_device_or_scratch(self):
        self.bootstrap()
        self.adapter.filesystem_jobs_supported = lambda: True
        self.adapter.filesystem_running = lambda unit: False
        self.adapter.filesystem_launch = Mock(return_value=None)
        self.adapter.filesystem_prepare = Mock(side_effect=AssertionError("scratch preparation"))
        self.adapter.filesystem_finish = Mock(side_effect=AssertionError("scratch release"))
        self.call("fs-job-start", jobId="folder-job", mode="delete", path=["repos", "project"],
                  expect=dict(dev=1, ino=2))
        payload = self.adapter.filesystem_launch.call_args.args[1]
        self.assertNotIn("localRepos", payload)
        (self.root / "state/fsjobs/folder-job.out").write_text(json.dumps(dict(outcome="succeeded")))
        self.assertEqual("succeeded", self.call("fs-job-status", jobId="folder-job")["result"]["outcome"])

    def test_connect_checks_local_storage_and_never_admits_a_frozen_guest(self):
        self.bootstrap()
        config = self.config | dict(workspace="/workspace")
        with patch.object(connect, "Runtime", return_value=self.runtime):
            connect.admitted(config, self.root / "state")
            self.adapter.mounted = False
            with self.assertRaisesRegex(rt.Blocked, "local workspace mount"):
                connect.admitted(config, self.root / "state")
            self.adapter.mounted = True
            self.call("quiesce")
            with self.assertRaisesRegex(rt.Blocked, "fenced"):
                connect.admitted(config, self.root / "state")


class LocalBootTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory(dir=ARTIFACTS)
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.config = dict(vmId="local", generation=7, kind="primary", storageLayout=3,
                           workspace="/workspace", volume=None)
        self.state = dict(identity={key: self.config[key] for key in ("vmId", "generation", "kind")},
                          configDigest=rt.digest(self.config), phase="Ready")
        self.adapter = Mock(spec=rt.Linux)
        self.adapter.has_local_mount.return_value = False
        for patcher in (patch.object(rt, "Linux", return_value=self.adapter),
                        patch.object(rt, "load_config", return_value=self.state)):
            patcher.start()
            self.addCleanup(patcher.stop)
        (self.root / "state.json").touch()

    def test_ready_reboot_reattaches_only_claimed_local_tree_without_device_probe(self):
        rt.recover_local_at_boot(self.config, self.root)
        self.adapter.mount_local.assert_called_once_with(readonly=False)
        self.adapter.freeze.assert_not_called()
        rt.mount_for_services(self.config, self.root)
        self.assertEqual(2, self.adapter.mount_local.call_count)
        self.adapter.volume_device.assert_not_called()
        self.adapter.mount.assert_not_called()

    def test_service_recovery_reuses_same_filesystem_bind_without_lock_or_mount(self):
        self.adapter.has_local_mount.return_value = True
        with patch.object(rt.os.path, "ismount", return_value=False):
            rt.mount_for_services(self.config, self.root)
        self.adapter.verify_local_mount.assert_called_once_with(writable=True)
        self.adapter.mount_local.assert_not_called()
        self.assertFalse((self.root / "control.lock").exists())

    def test_service_recovery_refuses_unverifiable_mount(self):
        self.adapter.has_local_mount.side_effect = rt.Blocked("Cannot inspect mount table")
        with self.assertRaisesRegex(rt.Blocked, "mount table"):
            rt.mount_for_services(self.config, self.root)
        self.adapter.mount_local.assert_not_called()

    def test_stopped_reboot_rebuilds_readonly_and_freezer_but_never_reopens_t3(self):
        for phase in ("Frozen", "Fenced", "Resuming"):
            with self.subTest(phase=phase), patch.dict(self.state, phase=phase):
                self.adapter.reset_mock()
                rt.recover_local_at_boot(self.config, self.root)
                self.adapter.mount_local.assert_called_once_with(readonly=True)
                self.adapter.freeze.assert_called_once_with()
                self.adapter.start_services.assert_not_called()
                if phase != "Resuming":
                    with self.assertRaisesRegex(rt.Blocked, "unfenced ready"):
                        rt.mount_for_services(self.config, self.root)
        self.adapter.verify_local_mount.side_effect = rt.Blocked("Workspace no longer writable")
        with patch.dict(self.state, phase="Resuming"), self.assertRaises(rt.Blocked):
            rt.mount_for_services(self.config, self.root)

    def test_wrong_generation_or_missing_tree_blocks_without_fallback(self):
        with patch.dict(self.state, configDigest="wrong"), self.assertRaises(rt.Blocked):
            rt.recover_local_at_boot(self.config, self.root)
        self.adapter.mount_local.assert_not_called()
        self.adapter.mount_local.side_effect = rt.Blocked("Unclaimed local workspace data")
        with self.assertRaisesRegex(rt.Blocked, "Unclaimed"):
            rt.mount_for_services(self.config, self.root)
        self.adapter.mount.assert_not_called()


class LocalBindTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory(dir=ARTIFACTS)
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.backing = self.root / "local"
        self.backing.mkdir()
        self.workspace = self.root / "workspace"
        self.workspace.mkdir()
        self.adapter = rt.Linux(dict(storageLayout=3, workspace=str(self.workspace),
                                     vmId="local", generation=7, volume=None))
        self.mounted = False
        self.options = "rw,nodev,nosuid"
        self.commands = []
        original_stat, original_lstat = Path.stat, Path.lstat
        def stat_path(path, *args, **kwargs):
            if path == self.workspace and self.mounted:
                return original_stat(self.backing, *args, **kwargs)
            return original_stat(path, *args, **kwargs)

        def lstat_path(path, *args, **kwargs):
            info = original_lstat(path, *args, **kwargs)
            if path == self.backing / rt.LAYOUT_MARKER:
                return SimpleNamespace(st_mode=info.st_mode, st_uid=0)
            return info

        def command(argv, **kwargs):
            self.commands.append(argv)
            if argv[:2] == ["mount", "--bind"]:
                self.mounted = True
            if argv[0] == "umount":
                self.mounted = False
            if argv[:2] == ["mount", "-o"]:
                self.options = argv[2]
            if argv[0] == "findmnt":
                return self.options if argv[-1] == "OPTIONS" else str(self.workspace)
            return ""

        def mount_entries():
            return ([("8:1", "/", str(self.workspace), self.options)] if self.mounted else [])

        for patcher in (patch.object(self.adapter, "system_disk_root", return_value=self.backing),
                        patch.object(Path, "stat", stat_path), patch.object(Path, "lstat", lstat_path),
                        patch.object(rt, "mount_entries", side_effect=mount_entries),
                        patch.object(rt, "run", side_effect=command)):
            patcher.start()
            self.addCleanup(patcher.stop)

    def test_bind_retry_preserves_home_repos_t3_and_build_outputs_without_format(self):
        self.adapter.mount_local(create=True)
        marker = (self.backing / rt.LAYOUT_MARKER).read_bytes()
        for relative in ("home/file", "repos/project/.git/config", "repos/project/bin/output",
                         "t3/userdata/statev2.sqlite"):
            path = self.backing / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(relative)
        self.adapter.mount_local(create=True)
        self.mounted = False  # Reboot loses only the bind, not the backing tree.
        self.adapter.mount_local()
        self.assertEqual(marker, (self.backing / rt.LAYOUT_MARKER).read_bytes())
        self.assertEqual("repos/project/bin/output", (self.backing / "repos/project/bin/output").read_text())
        self.assertEqual(2, sum(argv[:2] == ["mount", "--bind"] for argv in self.commands))
        self.assertFalse(any(argv[0] in ("mkfs.ext4", "blkid", "umount") for argv in self.commands))

    def test_readonly_flushes_system_disk_without_remounting_root_then_writable_restores_bind(self):
        self.adapter.mount_local(create=True)
        with patch.object(rt.os, "sync") as sync:
            self.adapter.readonly()
            sync.assert_called_once_with()
        self.assertIn("ro", self.options.split(","))
        self.adapter.writable()
        self.assertIn("rw", self.options.split(","))
        self.assertTrue(all(argv[-1] == str(self.workspace) for argv in self.commands if argv[0] == "mount"))

    def test_failed_initial_bind_hardening_rolls_back_only_mount_and_can_retry(self):
        original = rt.run
        def fail_hardening(argv, **kwargs):
            if argv[:2] == ["mount", "-o"]:
                raise rt.Blocked("hardening failed")
            return original(argv, **kwargs)
        with patch.object(rt, "run", side_effect=fail_hardening), self.assertRaisesRegex(rt.Blocked, "hardening"):
            self.adapter.mount_local(create=True)
        self.assertFalse(self.mounted)
        self.assertTrue((self.backing / rt.LAYOUT_MARKER).exists())
        self.adapter.mount_local(create=True)
        self.assertTrue(self.mounted)

    def test_ready_readonly_bind_rejects_status_and_task_admission_until_writable(self):
        self.adapter.mount_local(create=True)
        config = dict(self.adapter.config, kind="primary", uid=2000, gid=2000)
        resources = Mock()
        resources.sample.return_value = {}
        runtime = rt.Runtime(config, self.root / "state", self.adapter, git=Mock(), resources=resources)
        runtime.s["phase"] = "Ready"
        runtime.save()
        with patch.object(rt.os, "sync"):
            self.adapter.readonly()
        request = dict(vmId="local", generation=7, operationId="admission")
        self.assertEqual("StorageUnavailable", runtime.handle(dict(request, action="status"))["phase"])
        with patch.object(self.adapter, "launch") as launch, self.assertRaises(rt.Blocked) as error:
            runtime.handle(dict(request, action="task-start", taskId="task", argv=["true"]))
        self.assertEqual("StorageUnavailable", error.exception.state)
        launch.assert_not_called()
        self.adapter.writable()
        self.assertEqual("Ready", runtime.handle(dict(request, action="status"))["phase"])

    def test_unclaimed_or_other_generation_tree_is_never_adopted(self):
        (self.backing / "user-file").write_text("preserve")
        with self.assertRaisesRegex(rt.Blocked, "Unclaimed"):
            self.adapter.mount_local(create=True)
        self.assertEqual("preserve", (self.backing / "user-file").read_text())
        self.assertFalse(self.mounted)
        (self.backing / "user-file").unlink()
        self.adapter.mount_local(create=True)
        self.adapter.config["generation"] += 1
        with self.assertRaisesRegex(rt.Blocked, "another generation"):
            self.adapter.mount_local()

    def test_nested_mount_or_missing_bind_refuses_writer_checks(self):
        self.adapter.mount_local(create=True)
        self.mounted = False
        with self.assertRaisesRegex(rt.Blocked, "bind mount is missing"):
            self.adapter.verify_workspace_mount()
        self.mounted = True
        with patch.object(rt, "mount_entries", return_value=[
                ("8:1", "/", str(self.workspace), self.options),
                ("8:1", "/foreign", str(self.workspace / "repos"), "rw")]):
            with self.assertRaisesRegex(rt.Blocked, "nested mounts"):
                self.adapter.verify_workspace_mount()

    def test_layout_two_nested_checkout_bind_is_allowed_but_stacked_is_not(self):
        self.adapter.mount_local(create=True)
        self.adapter.config["storageLayout"] = 2
        (self.backing / rt.LAYOUT_MARKER).unlink()
        self.adapter.local_marker(self.backing, create=True)
        entries = [("8:1", "/", str(self.workspace), self.options),
                   ("8:1", "/local/repos", str(self.workspace / "repos"), "rw,nodev,nosuid")]
        with patch.object(rt.os.path, "ismount", return_value=False), \
                patch.object(rt, "mount_entries", return_value=entries):
            self.adapter.verify_local_mount(writable=True)
        with patch.object(rt, "mount_entries", return_value=entries + entries[1:]), \
                self.assertRaisesRegex(rt.Blocked, "stacked"):
            self.adapter.verify_local_mount(writable=True)

    def test_system_disk_root_refuses_external_device_filesystem_and_symlink(self):
        original_stat = os.stat
        root_info = self.backing.stat()
        adapter = rt.Linux(self.adapter.config)
        with patch.object(rt, "SYSTEM_DISK_ROOT", str(self.backing)), \
                patch.object(Path, "lstat", side_effect=lambda *args, **kwargs:
                             SimpleNamespace(st_mode=root_info.st_mode, st_uid=0, st_dev=root_info.st_dev)), \
                patch.object(rt.os, "stat", side_effect=lambda path, *args, **kwargs:
                             SimpleNamespace(st_dev=root_info.st_dev + 1) if path == "/"
                             else original_stat(path, *args, **kwargs)), \
                patch.object(rt, "run", return_value="ext4"):
            with self.assertRaisesRegex(rt.Blocked, "must use the system disk"):
                adapter.system_disk_root()
        with patch.object(rt, "SYSTEM_DISK_ROOT", str(self.backing)), \
                patch.object(Path, "lstat", return_value=SimpleNamespace(st_mode=root_info.st_mode, st_uid=0, st_dev=root_info.st_dev)), \
                patch.object(rt.os, "stat", side_effect=lambda path, *args, **kwargs:
                             root_info if path == "/" else original_stat(path, *args, **kwargs)), \
                patch.object(rt, "run", return_value="nfs"):
            with self.assertRaisesRegex(rt.Blocked, "Unsupported local workspace filesystem"):
                adapter.system_disk_root()
        link = self.root / "external-link"
        link.symlink_to(self.backing)
        with patch.object(rt, "SYSTEM_DISK_ROOT", str(link)):
            with self.assertRaisesRegex(rt.Blocked, "Unsafe local workspace directory"):
                adapter.system_disk_root()

    def test_local_cache_and_scratch_relocation_disabled_without_mutating_files(self):
        self.adapter.mount_local(create=True)
        marker = self.backing / rt.LAYOUT_MARKER
        with patch.object(st.os, "lstat", return_value=SimpleNamespace(st_mode=0o100600, st_uid=0)):
            runner = Mock(side_effect=AssertionError("tmpfiles migration"))
            self.assertEqual("disabled", st.prepare(workspace=str(self.backing), runner=runner)["state"])
        with patch.object(sm, "WORKSPACE", str(self.backing)), patch.object(sm.os, "geteuid", return_value=0), \
                patch.object(sm, "Helper", side_effect=AssertionError("scratch helper")), \
                patch("sys.stdout", new_callable=io.StringIO) as output:
            self.assertEqual(0, sm.main(["apply"]))
            self.assertTrue(json.loads(output.getvalue())["ok"])
        self.assertTrue(marker.exists())

    def test_disk_jobs_scan_and_delete_same_system_disk_tree(self):
        repos = self.workspace / "repos/project"
        repos.mkdir(parents=True)
        (repos / "file").write_text("build output")
        info = repos.stat()
        scan = du.run(dict(mode="scan", workspace=str(self.workspace), path=["repos"]))
        self.assertNotIn("refused", scan)
        mounts = self.root / "mountinfo"
        mounts.touch()
        with patch.object(du, "CODING_UID", os.getuid()), patch.object(du, "MOUNTINFO", str(mounts)), \
                patch.object(du, "mount_id", return_value=1), \
                patch.object(du.os, "O_PATH", os.O_RDONLY, create=True):
            removed = du.run(dict(mode="delete", workspace=str(self.workspace), path=["repos", "project"],
                                  expect=dict(dev=info.st_dev, ino=info.st_ino)))
        self.assertEqual("succeeded", removed["outcome"])
        self.assertFalse(repos.exists())
