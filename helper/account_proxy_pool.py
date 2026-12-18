# -*- coding: utf-8 -*-
"""Stable auto-assignment of proxy-pool nodes to CodexPanel accounts.

Behaviour (when a proxy pool is configured and the account has no dedicated proxy):

* each account is mapped to exactly one pool entry and keeps it across batches;
* assignments are balanced: every node receives ``accounts_per_node`` accounts
  (default 3) before any node receives one more, then the next round starts;
* the mapping is persisted in panel/proxy_assignment.json under a cross-process
  lock, so concurrent helper processes never hand the same slot out twice;
* unknown accounts are assigned on first use, which covers accounts imported in
  the future without any manual step.

Only stdlib is used. Proxy URLs come from the panel's proxy_pool_text and are
treated as opaque strings here.
"""
from __future__ import annotations

import hashlib
import json
import os
import threading
import time
from typing import Any

from local_state import FileMutex, panel_dir, thread_lock_for

DEFAULT_ACCOUNTS_PER_NODE = 3


def assignment_path() -> str:
    override = str(os.environ.get("CODEXPANEL_PROXY_ASSIGN_FILE") or "").strip()
    if override:
        return os.path.abspath(os.path.expanduser(override))
    return os.path.join(panel_dir(), "proxy_assignment.json")


def _configured_group_size() -> int | None:
    raw = str(os.environ.get("CODEXPANEL_ACCOUNTS_PER_NODE") or "").strip()
    if raw:
        try:
            return max(1, min(10000, int(raw)))
        except Exception:
            pass
    return None


def _load_state() -> dict[str, Any]:
    path = assignment_path()
    state: dict[str, Any] = {}
    try:
        with open(path, "r", encoding="utf-8") as fh:
            data = json.load(fh)
        if isinstance(data, dict):
            state = data
    except Exception:
        state = {}
    if not isinstance(state.get("assignments"), dict):
        state["assignments"] = {}
    if not isinstance(state.get("accounts_per_node"), int) or state.get("accounts_per_node") < 1:
        state["accounts_per_node"] = DEFAULT_ACCOUNTS_PER_NODE
    env_size = _configured_group_size()
    if env_size is not None:
        state["accounts_per_node"] = env_size
    state["version"] = 1
    return state


def _save_state(state: dict[str, Any]) -> None:
    path = assignment_path()
    parent = os.path.dirname(path)
    if parent:
        os.makedirs(parent, exist_ok=True)
    tmp = "%s.tmp.%d.%d" % (path, os.getpid(), threading.get_ident())
    try:
        with open(tmp, "w", encoding="utf-8", newline="\n") as fh:
            json.dump(state, fh, ensure_ascii=False, indent=2)
            fh.flush()
        last_exc: Exception | None = None
        for _ in range(6):
            try:
                os.replace(tmp, path)
                return
            except OSError as exc:
                last_exc = exc
                time.sleep(0.05)
        if last_exc:
            raise last_exc
    finally:
        try:
            if os.path.exists(tmp):
                os.remove(tmp)
        except Exception:
            pass


def account_identity(account: dict) -> str:
    """Stable identity for assignment. Prefer email, then account id, then tokens."""
    if not isinstance(account, dict):
        return ""
    for field in ("email", "account_id", "accountId", "id"):
        value = str(account.get(field) or "").strip()
        if value:
            return value.lower() if "@" in value else value
    label = str(account.get("label") or "").strip()
    if "@" in label:
        return label.lower()
    for field in ("refresh_token", "access_token"):
        value = str(account.get(field) or "").strip()
        if value:
            return "tok:" + hashlib.sha256(value.encode("utf-8")).hexdigest()[:32]
    return ""


def assign_proxy_for_account(account_key: str, pool: list[str]) -> str | None:
    """Return the stable proxy URL for account_key, assigning one if new."""
    pool = [str(p or "").strip() for p in (pool or []) if str(p or "").strip()]
    if not pool:
        return None
    key = str(account_key or "").strip()
    if not key:
        return None
    if key.startswith("tok:"):
        # Pure refresh_token import: no email/account_id is known before the
        # first network call. Use a deterministic temporary node without
        # consuming a persistent slot; after the token exchange reveals the
        # email, migrate_proxy_assignment() moves it to the email key.
        digest = hashlib.sha256(key.encode("utf-8")).digest()
        return pool[int.from_bytes(digest[:8], "big") % len(pool)]
    path = assignment_path()
    lock_name = "proxy-assign:" + os.path.abspath(path).lower()
    try:
        with thread_lock_for(lock_name):
            with FileMutex(path + ".lock", timeout=20.0):
                state = _load_state()
                assignments: dict = state["assignments"]
                policy = state.get("accounts_per_node", DEFAULT_ACCOUNTS_PER_NODE)
                pool_set = set(pool)
                counts = [0] * len(pool)
                for existing in assignments.values():
                    if not isinstance(existing, dict):
                        continue
                    proxy = str(existing.get("proxy") or "")
                    if proxy in pool_set:
                        counts[pool.index(proxy)] += 1
                current = assignments.get(key)
                if isinstance(current, dict):
                    old_proxy = str(current.get("proxy") or "")
                    if old_proxy in pool_set:
                        current["last_seen_at"] = time.time()
                        _save_state(state)
                        return old_proxy
                under = [i for i in range(len(pool)) if counts[i] < policy]
                if under:
                    # 先按池顺序把每个节点填到 N 个账号，例如 3 个账号一组：
                    # 账号1-3→节点1，账号4-6→节点2……，不逐号轮询打散。
                    chosen_idx = min(under)
                else:
                    # 所有节点都已满一轮：从当前最空的节点开始续排（并列取靠前的），
                    # 这样 44 个账号 / 11 个节点会变成每节点 4 个，而不是全堆到节点1。
                    chosen_idx = min(range(len(pool)), key=lambda i: (counts[i], i))
                chosen = pool[chosen_idx]
                assignments[key] = {
                    "proxy": chosen,
                    "node_index": chosen_idx,
                    "assigned_at": time.time(),
                }
                _save_state(state)
                return chosen
    except Exception:
        # Never fail an account operation because the assignment file is locked;
        # deterministic hash fallback still keeps one account on one node.
        digest = hashlib.sha256(key.encode("utf-8")).digest()
        idx = int.from_bytes(digest[:8], "big") % len(pool)
        return pool[idx]


def migrate_proxy_assignment(old_key: str, new_key: str, pool: list[str]) -> str | None:
    """Move a temporary token-hash assignment to the stable email key."""
    old_key = str(old_key or "").strip()
    new_key = str(new_key or "").strip()
    if not new_key or old_key == new_key:
        return None
    if "@" in new_key:
        new_key = new_key.lower()
    pool = [str(p or "").strip() for p in (pool or []) if str(p or "").strip()]
    if not pool:
        return None
    path = assignment_path()
    lock_name = "proxy-assign:" + os.path.abspath(path).lower()
    try:
        with thread_lock_for(lock_name):
            with FileMutex(path + ".lock", timeout=20.0):
                state = _load_state()
                assignments: dict = state["assignments"]
                old_entry = assignments.get(old_key)
                old_proxy = ""
                if isinstance(old_entry, dict):
                    old_proxy = str(old_entry.get("proxy") or "")
                elif old_key.startswith("tok:"):
                    # tok: entries are intentionally not persisted; recompute the
                    # same deterministic temporary node used during exchange.
                    digest = hashlib.sha256(old_key.encode("utf-8")).digest()
                    old_proxy = pool[int.from_bytes(digest[:8], "big") % len(pool)]
                if old_proxy not in pool:
                    return None
                if new_key not in assignments:
                    assignments[new_key] = {
                        "proxy": old_proxy,
                        "node_index": pool.index(old_proxy),
                        "assigned_at": (old_entry.get("assigned_at") if isinstance(old_entry, dict) else None) or time.time(),
                    }
                    _save_state(state)
                return old_proxy
    except Exception:
        return None
