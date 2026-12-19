# -*- coding: utf-8 -*-
"""Deep-freeze guard shared by CodexPanel helper processes.

When the panel moves an account into the recycle bin, CodexPanel's C# side
writes panel/frozen_accounts.json and removes matching official/instance auth
files. Every helper entry point and the refresh guard also consult this file so
even stale UI selections or queued batches cannot send requests for a dormant
account.
"""
from __future__ import annotations

import hashlib
import json
import os
from typing import Any

from local_state import panel_dir


def frozen_path() -> str:
    return os.path.join(panel_dir(), "frozen_accounts.json")


def _load_entries() -> list[dict]:
    try:
        with open(frozen_path(), "r", encoding="utf-8") as fh:
            data = json.load(fh)
    except Exception:
        return []
    items = data.get("accounts") if isinstance(data, dict) else data
    if not isinstance(items, list):
        return []
    return [x for x in items if isinstance(x, dict)]


def _sha256_hex(text: str) -> str:
    return hashlib.sha256(str(text or "").strip().encode("utf-8")).hexdigest()


def is_frozen_email_or_id(email: str = "", account_id: str = "") -> bool:
    email_l = str(email or "").strip().lower()
    acct_l = str(account_id or "").strip().lower()
    if not email_l and not acct_l:
        return False
    return _matches_identity(_load_entries(), email_l, acct_l)


def _matches_identity(entries: list[dict], email_l: str, acct_l: str) -> bool:
    for entry in entries:
        e_email = str(entry.get("email") or "").strip().lower()
        e_acct = str(entry.get("account_id") or "").strip().lower()
        # Team 工作区成员可能共用 account_id；有邮箱时只按邮箱精确匹配，避免误伤同工作区的其它成员账号。
        if email_l:
            if e_email:
                if email_l == e_email:
                    return True
                continue
            if acct_l and e_acct and acct_l == e_acct:
                return True
        elif acct_l and e_acct and acct_l == e_acct:
            return True
    return False


def is_frozen_account(account: dict[str, Any] | None) -> bool:
    if not isinstance(account, dict):
        return False
    email = str(account.get("email") or "").strip().lower()
    account_id = str(account.get("account_id") or account.get("accountId") or "").strip().lower()
    # Only share this snapshot within one check. The next call must see any freeze or restore.
    entries = _load_entries()
    if not entries:
        return False
    if (email or account_id) and _matches_identity(entries, email, account_id):
        return True
    hashes = set()
    for field in ("refresh_token", "access_token", "id_token", "session_token"):
        value = str(account.get(field) or "").strip()
        if value:
            hashes.add(_sha256_hex(value))
    if not hashes:
        return False
    for entry in entries:
        for field in ("rt_hash", "at_hash", "id_hash", "session_hash"):
            if str(entry.get(field) or "").strip().lower() in hashes:
                return True
    return False


def is_frozen_key(key: str) -> bool:
    """Check a refresh_guard canonical key ('acct:...' or 'rt:<sha256>')."""
    k = str(key or "")
    if k.startswith("acct:"):
        value = k[5:].strip().lower()
        if not value:
            return False
        for entry in _load_entries():
            e_email = str(entry.get("email") or "").strip().lower()
            if "@" in value:
                if e_email and value == e_email:
                    return True
            elif e_email:
                continue
            elif value == str(entry.get("account_id") or "").strip().lower():
                return True
        return False
    if k.startswith("rt:"):
        digest = k[3:].strip().lower()
        for entry in _load_entries():
            if digest and digest == str(entry.get("rt_hash") or "").strip().lower():
                return True
    return False


def skip_event(op: str, index: int, account: dict[str, Any] | None) -> dict:
    acc = account if isinstance(account, dict) else {}
    label = str(acc.get("label") or acc.get("email") or "").strip()
    email = str(acc.get("email") or label).strip()
    return {
        "type": "result",
        "index": index,
        "op": op,
        "label": label,
        "email": email,
        "account_id": str(acc.get("account_id") or ""),
        "ok": False,
        "error": "账号处于静置状态，已跳过全部联网操作",
        "error_code": "account_frozen",
        "verdict": "frozen",
        "verdict_label": "已静置",
        "detail": "回收站静置保护：不刷新 Token、不探测配额、不发送模型请求",
        "auth_status": "frozen",
        "wake_detail": "账号已静置，已跳过",
    }
