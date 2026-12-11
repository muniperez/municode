# SPDX-License-Identifier: MPL-2.0
"""Owner-scoped cache for immutable, SHA-256-pinned Mac Lima base images."""

import contextlib
import fcntl
import hashlib
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import urllib.request

DIRECTORY = "vps-sim-cache"
MAX_BYTES = 4 * 1024 ** 3
CHUNK = 1024 ** 2
SHA256 = re.compile(r"[0-9a-f]{64}\Z")
ENTRY = re.compile(r"sha256-([0-9a-f]{64})\.img\Z")
PARTIAL = re.compile(r"\.partial-[0-9a-f]{16}\Z")


class ImageCacheError(RuntimeError):
    pass


def _https_fetch(url):
    if not url.startswith("https://"):
        raise ImageCacheError("Only HTTPS image sources are supported")
    response = urllib.request.urlopen(
        urllib.request.Request(url, headers={"User-Agent": "municode-vps-sim"}), timeout=60)
    if response.status != 200 or not response.geturl().startswith("https://"):
        response.close()
        raise ImageCacheError("Image download did not return HTTP 200 over HTTPS")
    return response


def _open_regular(path, flags, mode=0o600):
    fd = os.open(path, flags | os.O_NOFOLLOW | os.O_NONBLOCK, mode)
    info = os.fstat(fd)
    if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid()
            or info.st_nlink != 1 or info.st_mode & 0o077):
        os.close(fd)
        raise ImageCacheError("Image cache file is not private, owned and independent")
    return fd


def file_sha256(path):
    digest = hashlib.sha256()
    with os.fdopen(_open_regular(path, os.O_RDONLY), "rb") as stream:
        for block in iter(lambda: stream.read(CHUNK), b""):
            digest.update(block)
    return digest.hexdigest()


def copy_private(source, destination):
    with (os.fdopen(_open_regular(source, os.O_RDONLY), "rb") as src,
          os.fdopen(_open_regular(destination, os.O_WRONLY | os.O_CREAT | os.O_EXCL), "wb") as dst):
        shutil.copyfileobj(src, dst, CHUNK)


def _sync_directory(path):
    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


class ImageCache:
    def __init__(self, artifacts, *, fetch=_https_fetch, clone=copy_private):
        self.artifacts = Path(artifacts)
        self.root = self.artifacts / DIRECTORY
        self.fetch = fetch
        self.clone = clone

    @contextlib.contextmanager
    def _locked(self, *, create=False):
        if self.artifacts.resolve() != self.artifacts:
            raise ImageCacheError("Artifacts path must not use a symlink")
        try:
            info = self.artifacts.lstat()
        except FileNotFoundError:
            if create:
                raise
            yield False
            return
        if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid():
            raise ImageCacheError("Artifacts path is not an owned directory")
        if create:
            self.root.mkdir(mode=0o700, exist_ok=True)
        try:
            info = self.root.lstat()
        except FileNotFoundError:
            yield False
            return
        if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
            raise ImageCacheError("Image cache is not a private, owned directory")
        fd = _open_regular(self.root / ".lock", os.O_RDWR | os.O_CREAT)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX)
            for entry in self.root.iterdir():
                if PARTIAL.fullmatch(entry.name) and not stat.S_ISDIR(entry.lstat().st_mode):
                    entry.unlink()
            yield True
        finally:
            os.close(fd)

    @staticmethod
    def _entry_size(entry):
        fd = _open_regular(entry, os.O_RDONLY)
        try:
            return os.fstat(fd).st_size
        finally:
            os.close(fd)

    def _download(self, url, sha256, entry):
        partial = self.root / (".partial-" + secrets.token_hex(8))
        try:
            digest, size = hashlib.sha256(), 0
            with os.fdopen(_open_regular(partial, os.O_WRONLY | os.O_CREAT | os.O_EXCL), "wb") as out:
                with contextlib.closing(self.fetch(url)) as source:
                    for block in iter(lambda: source.read(CHUNK), b""):
                        size += len(block)
                        if size > MAX_BYTES:
                            raise ImageCacheError("Image download exceeds the size limit")
                        digest.update(block)
                        out.write(block)
                out.flush()
                os.fsync(out.fileno())
            if digest.hexdigest() != sha256:
                raise ImageCacheError("Downloaded image does not match the pinned SHA-256")
            os.replace(partial, entry)
            _sync_directory(self.root)
        finally:
            partial.unlink(missing_ok=True)

    def materialize(self, url, sha256, destination):
        """Publish a verified run-private copy; report hit, miss or repaired."""
        if not isinstance(sha256, str) or not SHA256.fullmatch(sha256):
            raise ImageCacheError("Invalid pinned SHA-256")
        entry = self.root / ("sha256-" + sha256 + ".img")
        destination = Path(destination)
        partial = destination.with_name(".partial-" + secrets.token_hex(8))
        if os.path.lexists(destination):
            raise ImageCacheError("Run image already exists")
        status = "hit"
        with self._locked(create=True):
            for _ in range(2):
                try:
                    self._entry_size(entry)
                except FileNotFoundError:
                    self._download(url, sha256, entry)
                    if status == "hit":
                        status = "miss"
                try:
                    self.clone(entry, partial)
                    if file_sha256(partial) == sha256:
                        os.replace(partial, destination)
                        return status
                finally:
                    partial.unlink(missing_ok=True)
                entry.unlink()
                status = "repaired"
        raise ImageCacheError("Fresh cache image copy failed SHA-256 verification")

    def status(self):
        with self._locked() as present:
            if not present:
                return []
            return [{"sha256": match[1], "bytes": self._entry_size(entry),
                     "verified": file_sha256(entry) == match[1]}
                    for entry in sorted(self.root.iterdir()) if (match := ENTRY.fullmatch(entry.name))]

    def prune(self):
        """Delete only cache entries, leaving the lock in place for concurrent waiters."""
        with self._locked() as present:
            if not present:
                return 0
            entries = [entry for entry in sorted(self.root.iterdir()) if ENTRY.fullmatch(entry.name)]
            for entry in entries:
                self._entry_size(entry)
            for entry in entries:
                entry.unlink()
            _sync_directory(self.root)
            return len(entries)
