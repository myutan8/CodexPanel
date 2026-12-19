# -*- coding: utf-8 -*-
"""Shared local state helpers for CodexPanel helper processes.

Only stdlib is used here so the module can be imported by every helper entry point
and by standalone tools (refresh guard, account proxy assignment, local proxy hub).
"""
from __future__ import annotations

import os
import threading
import time

try:  # Windows
    import msvcrt  # type: ignore
except Exception:  # pragma: no cover - non Windows
    msvcrt = None  # type: ignore

if msvcrt is None:  # pragma: no cover - non Windows
    import fcntl  # type: ignore


_THREAD_LOCKS: dict[str, threading.RLock] = {}
_THREAD_LOCKS_GUARD = threading.Lock()


def data_root() -> str:
    """Return the CodexPanel data directory.

    Mirrors the panel's own layout (%LOCALAPPDATA%\\CodexPanel by default) and
    honours CODEXPANEL_DATA_DIR so tests can use an isolated temp directory.
    """
    override = str(os.environ.get("CODEXPANEL_DATA_DIR") or "").strip()
    if override:
        return os.path.abspath(os.path.expanduser(override))
    codex_home = str(os.environ.get("CODEX_HOME") or "").strip()
    if codex_home:
        return os.path.abspath(os.path.expanduser(codex_home))
    local = str(os.environ.get("LOCALAPPDATA") or "").strip()
    if local:
        return os.path.join(local, "CodexPanel")
    return os.path.join(os.path.expanduser("~"), ".codexpanel")


def panel_dir() -> str:
    return os.path.join(data_root(), "panel")


def accs_dir() -> str:
    return os.path.join(data_root(), "accs")


def locks_dir() -> str:
    return os.path.join(data_root(), "locks")


def thread_lock_for(name: str) -> threading.RLock:
    """Process-local re-entrant lock registry keyed by an arbitrary name."""
    with _THREAD_LOCKS_GUARD:
        lock = _THREAD_LOCKS.get(name)
        if lock is None:
            lock = threading.RLock()
            _THREAD_LOCKS[name] = lock
        return lock


class FileMutex:
    """Small cross-process mutex backed by one byte in a lock file.

    Works on Windows (msvcrt.locking) and POSIX (fcntl.flock). The lock file itself
    is intentionally kept on disk; only the byte range lock is released on exit.
    """

    def __init__(self, path: str, timeout: float = 90.0, poll: float = 0.05):
        self.path = path
        self.timeout = max(0.0, float(timeout))
        self.poll = max(0.01, float(poll))
        self._fh = None
        self._locked = False

    def acquire(self) -> "FileMutex":
        parent = os.path.dirname(self.path)
        if parent:
            os.makedirs(parent, exist_ok=True)
        fh = open(self.path, "a+b")
        try:
            if os.fstat(fh.fileno()).st_size < 1:
                fh.seek(0, os.SEEK_END)
                fh.write(b"\0")
                fh.flush()
            deadline = time.monotonic() + self.timeout
            while True:
                try:
                    fh.seek(0)
                    if msvcrt is not None:
                        msvcrt.locking(fh.fileno(), msvcrt.LK_NBLCK, 1)
                    else:  # pragma: no cover - POSIX
                        fcntl.flock(fh.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
                    self._fh = fh
                    self._locked = True
                    return self
                except OSError:
                    if time.monotonic() >= deadline:
                        raise TimeoutError("等待本地文件锁超时: %s" % os.path.basename(self.path))
                    time.sleep(self.poll)
        except BaseException:
            try:
                fh.close()
            except Exception:
                pass
            raise

    def release(self) -> None:
        fh = self._fh
        if fh is None:
            return
        try:
            if self._locked:
                fh.seek(0)
                if msvcrt is not None:
                    try:
                        msvcrt.locking(fh.fileno(), msvcrt.LK_UNLCK, 1)
                    except OSError:
                        pass
                else:  # pragma: no cover - POSIX
                    try:
                        fcntl.flock(fh.fileno(), fcntl.LOCK_UN)
                    except OSError:
                        pass
        finally:
            self._locked = False
            self._fh = None
            try:
                fh.close()
            except Exception:
                pass

    def __enter__(self) -> "FileMutex":
        return self.acquire()

    def __exit__(self, exc_type, exc, tb) -> None:
        self.release()
