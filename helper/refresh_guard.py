# -*- coding: utf-8 -*-
"""Cross-process single-flight guard for OAuth refresh-token rotation.

A refresh token is single-use: when two workers refresh the same account at the
same time, the second request presents an already rotated token and the provider
may invalidate the whole session. This module provides, per account:

  1. an in-process + cross-process mutex (lock file);
  2. a small token cache with rotation lineage so a late worker holding the old
     refresh token reuses the freshly rotated result instead of calling the
     token endpoint again;
  3. atomic write-back of the rotated tokens into every matching local snapshot
     under accs/ so callers that crashed or were restarted still see the new RT.

Only stdlib is used. Secrets are never logged by this module.
"""
from __future__ import annotations

import base64
import contextlib
import hashlib
import json
import os
import threading
import time
from typing import Any, Iterator

from local_state import FileMutex, accs_dir, data_root, locks_dir, panel_dir, thread_lock_for

_MAX_SUPERSEDED = 64


def _sha256_text(value: str) -> str:
    return hashlib.sha256(str(value or "").encode("utf-8")).hexdigest()


def _jwt_exp(token: str) -> int:
    text = str(token or "").strip()
    if text.count(".") < 2:
        return 0
    try:
        seg = text.split(".")[1]
        seg += "=" * (-len(seg) % 4)
        payload = json.loads(base64.urlsafe_b64decode(seg.encode("ascii")))
        return int(payload.get("exp") or 0)
    except Exception:
        return 0


def canonical_key(account_key: str = "", refresh_token: str = "") -> str:
    """Stable lock/cache key: account identity when known, otherwise old RT hash."""
    raw = str(account_key or "").strip().lower()
    if raw:
        return "acct:" + raw
    return "rt:" + _sha256_text(str(refresh_token or "").strip())


def _key_digest(key: str) -> str:
    return hashlib.sha256(str(key or "").encode("utf-8")).hexdigest()


@contextlib.contextmanager
def account_refresh_guard(key: str, timeout: float = 120.0) -> Iterator[None]:
    """Serialize refresh work for one account across threads and processes."""
    digest = _key_digest(key)
    tlock = thread_lock_for("refresh:acct:" + digest)
    lock_path = os.path.join(locks_dir(), "refresh_%s.lock" % digest[:40])
    with tlock:
        fm = FileMutex(lock_path, timeout=timeout)
        fm.acquire()
        try:
            yield
        finally:
            fm.release()


# ---------------------------------------------------------------------------
# token cache
# ---------------------------------------------------------------------------

def _cache_path() -> str:
    return os.path.join(panel_dir(), "refresh_cache.json")


def _cache_lock_path() -> str:
    return os.path.join(locks_dir(), "refresh_cache.lock")


@contextlib.contextmanager
def _cache_guard(timeout: float = 30.0) -> Iterator[None]:
    tlock = thread_lock_for("refresh:cache-file")
    with tlock:
        fm = FileMutex(_cache_lock_path(), timeout=timeout)
        fm.acquire()
        try:
            yield
        finally:
            fm.release()


def _load_cache_unlocked() -> dict:
    path = _cache_path()
    try:
        with open(path, "r", encoding="utf-8") as fh:
            data = json.load(fh)
        if isinstance(data, dict) and isinstance(data.get("entries"), dict):
            return data
    except Exception:
        pass
    return {"version": 1, "entries": {}}


def _atomic_write_json(path: str, obj: Any, *, indent: int | None = 2) -> bool:
    parent = os.path.dirname(path)
    if parent:
        os.makedirs(parent, exist_ok=True)
    tmp = "%s.tmp.%d.%d" % (path, os.getpid(), threading.get_ident())
    try:
        with open(tmp, "w", encoding="utf-8", newline="\n") as fh:
            json.dump(obj, fh, ensure_ascii=False, indent=indent)
            fh.flush()
            try:
                os.fsync(fh.fileno())
            except Exception:
                pass
        last_exc: Exception | None = None
        for _ in range(8):
            try:
                os.replace(tmp, path)
                return True
            except PermissionError as exc:  # target briefly opened by another process
                last_exc = exc
                time.sleep(0.05)
            except OSError as exc:
                last_exc = exc
                time.sleep(0.05)
        if last_exc:
            raise last_exc
    except Exception:
        pass
    finally:
        try:
            if os.path.exists(tmp):
                os.remove(tmp)
        except Exception:
            pass
    return False


def lookup_cached(key: str, incoming_refresh_token: str) -> tuple[dict | None, bool]:
    """Return (cached_entry, incoming_is_stale).

    incoming_is_stale is True only when the cache proves the supplied refresh
    token was already superseded by a rotation we performed. A different token
    that is NOT in the lineage is treated as a newer external rotation (for
    example the official Codex client refreshed it) and wins over the cache.
    """
    incoming = str(incoming_refresh_token or "").strip()
    with _cache_guard():
        cache = _load_cache_unlocked()
        entry = cache.get("entries", {}).get(key)
    if not isinstance(entry, dict):
        return None, False
    cached_rt = str(entry.get("refresh_token") or "").strip()
    if not cached_rt or cached_rt == incoming:
        return entry, False
    superseded = {str(x) for x in (entry.get("superseded_hashes") or [])}
    if _sha256_text(incoming) in superseded:
        return entry, True
    return entry, False


def entry_access_valid(entry: dict | None, skew_seconds: int = 120) -> bool:
    if not isinstance(entry, dict):
        return False
    token = str(entry.get("access_token") or "").strip()
    if not token:
        return False
    exp = int(entry.get("expires_at") or 0) or _jwt_exp(token)
    return bool(exp and exp > time.time() + max(0, int(skew_seconds)))


def entry_to_result(entry: dict) -> dict:
    return {
        "access_token": str(entry.get("access_token") or ""),
        "id_token": str(entry.get("id_token") or ""),
        "refresh_token": str(entry.get("refresh_token") or ""),
        "account_id": str(entry.get("account_id") or ""),
        "email": str(entry.get("email") or ""),
        "plan": str(entry.get("plan") or ""),
    }


def save_refreshed_entry(
    key: str,
    entry: dict,
    *,
    base_entry: dict | None = None,
    rotated_from: str = "",
) -> dict:
    """Persist the fresh entry into the cache, preserving rotation lineage."""
    new_entry = dict(entry)
    superseded: list[str] = []
    if isinstance(base_entry, dict):
        superseded = [str(x) for x in (base_entry.get("superseded_hashes") or []) if x]
    old_rt = str(rotated_from or "").strip()
    new_rt = str(new_entry.get("refresh_token") or "").strip()
    if old_rt and new_rt and old_rt != new_rt:
        h = _sha256_text(old_rt)
        if h not in superseded:
            superseded.append(h)
    new_entry["superseded_hashes"] = superseded[-_MAX_SUPERSEDED:]
    new_entry["updated_at"] = time.time()
    with _cache_guard():
        cache = _load_cache_unlocked()
        entries = cache.setdefault("entries", {})
        entries[key] = new_entry
        # prune very old entries to keep the cache small
        if len(entries) > 2048:
            ordered = sorted(entries.items(), key=lambda kv: float((kv[1] or {}).get("updated_at") or 0))
            for old_key, _ in ordered[: len(entries) - 1024]:
                entries.pop(old_key, None)
        _atomic_write_json(_cache_path(), cache, indent=None)
    return new_entry


# ---------------------------------------------------------------------------
# snapshot write-back
# ---------------------------------------------------------------------------

def update_local_snapshots(entry: dict, old_refresh_tokens: tuple[str, ...] | list[str] = ()) -> list[str]:
    """Write rotated tokens into every matching accs/*.json snapshot.

    Match priority: same account_id, same email, or exact old refresh token.
    Returns the list of updated file basenames (no token material).
    """
    directory = accs_dir()
    if not os.path.isdir(directory):
        return []
    account_id = str(entry.get("account_id") or "").strip()
    email = str(entry.get("email") or "").strip().lower()
    old_tokens = {str(x or "").strip() for x in old_refresh_tokens if str(x or "").strip()}
    stamp = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
    updated: list[str] = []
    try:
        names = sorted(os.listdir(directory))
    except Exception:
        return []
    for name in names:
        if not name.lower().endswith(".json") or ".tmp" in name.lower():
            continue
        path = os.path.join(directory, name)
        if not os.path.isfile(path):
            continue
        try:
            with open(path, "r", encoding="utf-8") as fh:
                obj = json.load(fh)
        except Exception:
            continue
        if not isinstance(obj, dict):
            continue
        tokens = obj.get("tokens")
        if not isinstance(tokens, dict):
            continue
        tok_account = str(tokens.get("account_id") or "").strip()
        file_email = str(obj.get("email") or "").strip().lower()
        tok_rt = str(tokens.get("refresh_token") or "").strip()
        # Team 工作区成员可能共用 account_id：有邮箱时按邮箱/旧 RT 精确匹配，
        # 不能仅凭 account_id 把 A 的新 Token 写入同工作区的 B 存档。
        if email and file_email:
            matched = bool((email == file_email) or (tok_rt and tok_rt in old_tokens))
        else:
            matched = bool(
                (account_id and tok_account and account_id == tok_account)
                or (tok_rt and tok_rt in old_tokens)
            )
        if not matched:
            continue
        changed = False
        for field in ("access_token", "id_token", "refresh_token"):
            new_value = str(entry.get(field) or "").strip()
            if new_value and tokens.get(field) != new_value:
                tokens[field] = new_value
                changed = True
        if entry.get("account_id") and not tokens.get("account_id"):
            tokens["account_id"] = account_id
            changed = True
        if obj.get("last_refresh") != stamp:
            obj["last_refresh"] = stamp
            changed = True
        if not changed:
            continue
        if _atomic_write_json(path, obj, indent=2):
            updated.append(name)
    return updated
