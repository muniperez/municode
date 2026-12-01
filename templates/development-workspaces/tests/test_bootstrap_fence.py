import multiprocessing
import os
from pathlib import Path
import sys
import tempfile
import threading
import unittest

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))
from bootstrap_fence import BootstrapFence, FenceError

ARTIFACTS = HERE.parents[1] / ".local/artifacts/runtime"


def crash_after_admission(directory):
    with BootstrapFence(directory, "vm-fixture", 1, "start-fixture").writer("attempt-crash"):
        os._exit(23)


def hold_writer(directory, entered, release):
    with BootstrapFence(directory, "vm-fixture", 1, "start-fixture").writer("attempt-process"):
        entered.set()
        if not release.wait(5):
            raise TimeoutError("Test writer was not released")


class BootstrapFenceTests(unittest.TestCase):
    def setUp(self):
        ARTIFACTS.mkdir(parents=True, exist_ok=True)
        self.temporary = tempfile.TemporaryDirectory(dir=ARTIFACTS)
        self.addCleanup(self.temporary.cleanup)
        self.directory = Path(self.temporary.name)
        self.gate = BootstrapFence(self.directory, "vm-fixture", 1, "start-fixture")
        self.gate.initialize()

    def test_persistent_fence_rejects_delayed_and_replayed_attempts(self):
        self.assertTrue(self.gate.fence())
        self.assertTrue(BootstrapFence(self.directory, "vm-fixture", 1, "start-fixture").fence())
        for attempt in ("attempt-late", "attempt-late"):
            with self.assertRaises(FenceError):
                with self.gate.writer(attempt):
                    self.fail("A delayed writer entered after the fence")

    def test_fence_waits_for_inflight_writer_and_never_claims_prewrite(self):
        entered = threading.Event()
        release = threading.Event()
        finished = threading.Event()
        result = []

        def writer():
            with self.gate.writer("attempt-running"):
                entered.set()
                if not release.wait(5):
                    raise TimeoutError("Test writer was not released")

        def stop():
            result.append(self.gate.fence())
            finished.set()

        writer_thread = threading.Thread(target=writer)
        stop_thread = threading.Thread(target=stop)
        writer_thread.start()
        self.assertTrue(entered.wait(5))
        stop_thread.start()
        try:
            self.assertFalse(finished.wait(0.1))
        finally:
            release.set()
            writer_thread.join(5)
            stop_thread.join(5)
        self.assertFalse(writer_thread.is_alive())
        self.assertFalse(stop_thread.is_alive())
        self.assertEqual([False], result)
        with self.assertRaises(FenceError):
            with self.gate.writer("attempt-running"):
                self.fail("A writer replayed after the fence")

    def test_crashed_writer_leaves_durable_ambiguous_intent(self):
        process = multiprocessing.get_context("fork").Process(target=crash_after_admission, args=(self.directory,))
        process.start()
        process.join(5)
        self.assertFalse(process.is_alive())
        self.assertEqual(23, process.exitcode)
        self.assertFalse(self.gate.fence())
        with self.assertRaises(FenceError):
            with self.gate.writer("attempt-new"):
                self.fail("A writer entered after an ambiguous crash")

    def test_fence_waits_for_writer_in_another_process(self):
        context = multiprocessing.get_context("fork")
        entered = context.Event()
        release = context.Event()
        process = context.Process(target=hold_writer, args=(self.directory, entered, release))
        finished = threading.Event()
        result = []

        def stop():
            result.append(self.gate.fence())
            finished.set()

        process.start()
        thread = threading.Thread(target=stop)
        try:
            self.assertTrue(entered.wait(5))
            thread.start()
            self.assertFalse(finished.wait(0.1))
        finally:
            release.set()
            process.join(5)
            if thread.ident is not None:
                thread.join(5)
        self.assertEqual(0, process.exitcode)
        self.assertFalse(thread.is_alive())
        self.assertEqual([False], result)

    def test_stale_identity_and_corrupt_or_missing_state_fail_closed(self):
        for gate in (BootstrapFence(self.directory, "vm-fixture", 2, "start-fixture"),
                     BootstrapFence(self.directory, "vm-fixture", 1, "stale-start")):
            with self.assertRaises(FenceError):
                gate.fence()
        state = self.directory / "state.json"
        state.write_text('{"version":1}')
        with self.assertRaises(FenceError):
            self.gate.fence()
        state.unlink()
        with self.assertRaises(FenceError):
            self.gate.fence()

    def test_duplicate_and_mistyped_identity_fields_fail_closed(self):
        state = self.directory / "state.json"
        for contents in (
            '{"version":1,"version":1,"identity":{"vmId":"vm-fixture","generation":1,'
            '"operationId":"start-fixture"},"fenced":false,"writeAttempt":null}',
            '{"version":1,"identity":{"vmId":"vm-fixture","generation":true,'
            '"operationId":"start-fixture"},"fenced":false,"writeAttempt":null}',
            '{"version":1,"identity":{"vmId":"vm-fixture","generation":1,"generation":1,'
            '"operationId":"start-fixture"},"fenced":false,"writeAttempt":null}',
        ):
            state.write_text(contents)
            with self.subTest(contents=contents), self.assertRaises(FenceError):
                self.gate.fence()

    def test_initialization_cannot_reset_existing_state(self):
        self.assertTrue(self.gate.fence())
        with self.assertRaises(FenceError):
            self.gate.initialize()
        with self.assertRaises(FenceError):
            with self.gate.writer("attempt-late"):
                self.fail("A writer entered after initialization was retried")

    def test_missing_lock_fails_closed_without_recreating_it(self):
        lock = self.directory / "lock"
        lock.unlink()
        with self.assertRaises(FenceError):
            self.gate.fence()
        self.assertFalse(lock.exists())

    def test_initialization_does_not_replace_unlinked_inflight_lock(self):
        context = multiprocessing.get_context("fork")
        entered = context.Event()
        release = context.Event()
        process = context.Process(target=hold_writer, args=(self.directory, entered, release))
        process.start()
        try:
            self.assertTrue(entered.wait(5))
            lock = self.directory / "lock"
            lock.unlink()
            with self.assertRaises(FenceError):
                self.gate.initialize()
            self.assertFalse(lock.exists())
            with self.assertRaises(FenceError):
                self.gate.fence()
        finally:
            release.set()
            process.join(5)
        self.assertEqual(0, process.exitcode)
        with self.assertRaises(FenceError):
            self.gate.initialize()

    def test_initialization_marker_blocks_retry_after_lock_and_state_loss(self):
        (self.directory / "lock").unlink()
        (self.directory / "state.json").unlink()
        with self.assertRaises(FenceError):
            self.gate.initialize()
        self.assertFalse((self.directory / "lock").exists())
        with self.assertRaises(FenceError):
            self.gate.fence()


if __name__ == "__main__":
    unittest.main()
