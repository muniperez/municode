"""Persistent pre-write fence primitive; not an SSH authorization boundary."""

import contextlib
import fcntl
import json
import os
from pathlib import Path
import re
import secrets
import stat


class FenceError(Exception):
    pass


def _identity(vm_id, generation, operation_id):
    if (not isinstance(vm_id, str) or not re.fullmatch(r"[A-Za-z0-9_-]{1,128}", vm_id)
            or type(generation) is not int or generation < 1
            or not isinstance(operation_id, str)
            or not re.fullmatch(r"[A-Za-z0-9_-]{1,128}", operation_id)):
        raise FenceError("Invalid fence identity")
    return {"vmId": vm_id, "generation": generation, "operationId": operation_id}


def _attempt(value):
    if not isinstance(value, str) or not re.fullmatch(r"[A-Za-z0-9_-]{1,128}", value):
        raise FenceError("Invalid attempt identity")
    return value


def _unique_pairs(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise FenceError("Duplicate fence state field")
        result[key] = value
    return result


class BootstrapFence:
    """Non-authoritative until every writer and this directory have an enforced access boundary.

    Initialization must be authorized exactly once by durable external state; deletion of
    the marker, lock and state cannot be distinguished from a new directory here. A false
    result from fence means writes may have escaped the caller, including detached descendants.
    """

    def __init__(self, directory, vm_id, generation, operation_id):
        self.directory = Path(directory)
        self.identity = _identity(vm_id, generation, operation_id)

    @contextlib.contextmanager
    def _locked(self, create=False):
        directory = os.open(self.directory, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        lock = None
        try:
            info = os.fstat(directory)
            if info.st_uid != os.geteuid() or info.st_mode & 0o077:
                raise FenceError("Unsafe fence directory")
            if create:
                # The durable marker must precede the lock. Otherwise an initialization
                # retry can replace a missing lock while a writer holds its old inode.
                try:
                    os.stat("state.json", dir_fd=directory, follow_symlinks=False)
                except FileNotFoundError:
                    pass
                else:
                    raise FenceError("Fence already initialized")
                try:
                    marker = os.open("initialized", os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW,
                                     0o600, dir_fd=directory)
                except FileExistsError as error:
                    raise FenceError("Fence initialization already attempted") from error
                try:
                    os.fsync(marker)
                    os.fsync(directory)
                finally:
                    os.close(marker)
            else:
                try:
                    marker = os.open("initialized", os.O_RDONLY | os.O_NOFOLLOW, dir_fd=directory)
                except FileNotFoundError as error:
                    raise FenceError("Fence initialization marker is missing") from error
                try:
                    info = os.fstat(marker)
                    if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid()
                            or info.st_mode & 0o077 or info.st_nlink != 1 or info.st_size != 0):
                        raise FenceError("Unsafe fence initialization marker")
                finally:
                    os.close(marker)
            flags = os.O_RDWR | os.O_NOFOLLOW
            if create:
                flags |= os.O_CREAT | os.O_EXCL
            try:
                lock = os.open("lock", flags, 0o600, dir_fd=directory)
            except (FileExistsError, FileNotFoundError) as error:
                raise FenceError("Fence lock already exists or is missing") from error
            info = os.fstat(lock)
            if not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid() or info.st_mode & 0o077 or info.st_nlink != 1:
                raise FenceError("Unsafe fence lock")
            fcntl.flock(lock, fcntl.LOCK_EX)
            if create:
                os.fsync(lock)
                os.fsync(directory)
            yield directory
        finally:
            if lock is not None:
                os.close(lock)
            os.close(directory)

    def _read(self, directory):
        try:
            fd = os.open("state.json", os.O_RDONLY | os.O_NOFOLLOW, dir_fd=directory)
        except FileNotFoundError as error:
            raise FenceError("Fence state is missing") from error
        try:
            info = os.fstat(fd)
            if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid()
                    or info.st_mode & 0o077 or info.st_nlink != 1 or info.st_size > 4096):
                raise FenceError("Unsafe fence state")
            with os.fdopen(fd, "rb") as stream:
                fd = None
                state = json.load(stream, object_pairs_hook=_unique_pairs)
        except (ValueError, UnicodeError) as error:
            raise FenceError("Invalid fence state") from error
        finally:
            if fd is not None:
                os.close(fd)
        identity = state.get("identity") if isinstance(state, dict) else None
        if (not isinstance(state, dict)
                or set(state) != {"version", "identity", "fenced", "writeAttempt"}
                or type(state["version"]) is not int or state["version"] != 1
                or not isinstance(identity, dict)
                or set(identity) != {"vmId", "generation", "operationId"}
                or type(identity["generation"]) is not int or identity != self.identity
                or type(state["fenced"]) is not bool
                or state["writeAttempt"] is not None and
                (not isinstance(state["writeAttempt"], str) or not re.fullmatch(r"[A-Za-z0-9_-]{1,128}", state["writeAttempt"]))):
            raise FenceError("Fence state does not match the reserved identity")
        return state

    @staticmethod
    def _write(directory, state):
        name = "state-" + secrets.token_hex(16)
        fd = os.open(name, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600, dir_fd=directory)
        try:
            with os.fdopen(fd, "wb") as stream:
                fd = None
                stream.write(json.dumps(state, sort_keys=True, separators=(",", ":")).encode())
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(name, "state.json", src_dir_fd=directory, dst_dir_fd=directory)
            os.fsync(directory)
        finally:
            if fd is not None:
                os.close(fd)
            try:
                os.unlink(name, dir_fd=directory)
            except FileNotFoundError:
                pass

    def initialize(self):
        with self._locked(create=True) as directory:
            try:
                os.stat("state.json", dir_fd=directory, follow_symlinks=False)
            except FileNotFoundError:
                self._write(directory, {"version": 1, "identity": self.identity, "fenced": False, "writeAttempt": None})
                return
            raise FenceError("Fence already initialized")

    @contextlib.contextmanager
    def writer(self, attempt_id):
        attempt = _attempt(attempt_id)
        with self._locked() as directory:
            state = self._read(directory)
            if state["fenced"] or state["writeAttempt"] is not None:
                raise FenceError("Bootstrap writer is fenced or already admitted")
            state["writeAttempt"] = attempt
            self._write(directory, state)
            yield

    def fence(self):
        with self._locked() as directory:
            state = self._read(directory)
            if not state["fenced"]:
                state["fenced"] = True
                self._write(directory, state)
            return state["writeAttempt"] is None
