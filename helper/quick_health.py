# -*- coding: utf-8 -*-
"""Lightweight zero-quota health probe used by fetch_quota ("一键体检").

One POST to Sentinel chat-requirements per account (cached for a few minutes):
  - PoW difficulty / required
  - Turnstile required
  - Persona downgrade for paid plans
No model prompt is sent and no conversation quota is consumed.
"""
from __future__ import annotations

import hashlib
import json
import os
import re
import threading
import time

from local_state import FileMutex, panel_dir, thread_lock_for

SENTINEL_URL = "https://chatgpt.com/backend-api/sentinel/chat-requirements"
CODEX_UA = "codex_cli_rs/0.178.0 (Windows; x86_64)"
LABELS = {
    "normal": "正常",
    "light_risk": "轻风控",
    "high_risk": "风控高",
    "suspect_degraded": "疑似降智",
    "rate_limited": "请求受限",
    "auth_expired": "失效",
    "unknown": "未测",
    "frozen": "静置",
}


def _cache_path() -> str:
    return os.path.join(panel_dir(), "quick_health_cache.json")


def _cache_key(account_id: str, access_token: str) -> str:
    a = str(account_id or "").strip()
    if a:
        return a
    return "tok:" + hashlib.sha256(str(access_token or "").encode("utf-8")).hexdigest()[:32]


def _read_cache() -> dict:
    try:
        with open(_cache_path(), "r", encoding="utf-8") as fh:
            data = json.load(fh)
        if isinstance(data, dict) and data.get("version") == 2 and isinstance(data.get("entries"), dict):
            return data
    except Exception:
        pass
    return {"version": 2, "entries": {}}


def _write_cache(data: dict) -> None:
    path = _cache_path()
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = "%s.tmp.%d.%d" % (path, os.getpid(), threading.get_ident())
    try:
        with open(tmp, "w", encoding="utf-8", newline="\n") as fh:
            json.dump(data, fh, ensure_ascii=False, indent=2)
            fh.flush()
        for _ in range(5):
            try:
                os.replace(tmp, path)
                return
            except OSError:
                time.sleep(0.05)
    finally:
        try:
            if os.path.exists(tmp):
                os.remove(tmp)
        except Exception:
            pass


def _score_pow(diff_hex: str, required: bool) -> tuple[int, str]:
    s = str(diff_hex or "").strip().lower()
    if not required or not s:
        return 0, "免验证 (极纯净)"
    clean = re.sub(r"^0x", "", s)
    zeros = len(clean) - len(clean.lstrip("0"))
    try:
        val = int(clean, 16)
    except Exception:
        val = 0x0FFFFF
    if zeros >= 4 or val < 0x000100:
        return 2, "%s (高风控)" % clean
    if zeros == 3 or val < 0x001000:
        return 1, "%s (中度风控)" % clean
    if zeros == 2:
        return 0, "%s (正常)" % clean
    return 0, "%s (低难度·纯净)" % clean


def _entry_to_result(entry: dict, cached: bool) -> dict:
    out = dict(entry)
    out["cached"] = bool(cached)
    return out


def run_quick_health(
    access_token: str,
    account_id: str = "",
    *,
    plan: str = "",
    proxy: str = "",
    timeout: float = 20.0,
    max_age_seconds: int = 300,
    force: bool = False,
) -> dict:
    from curl_cffi import requests as cffi_requests

    at = str(access_token or "").strip()
    key = _cache_key(account_id, at)
    now = time.time()
    # 缓存读取（轻量短锁，避免多线程/多进程同时写坏文件）
    lock_name = "quick_health:" + os.path.abspath(_cache_path()).lower()
    cached_entry = None
    with thread_lock_for(lock_name):
        with FileMutex(_cache_path() + ".lock", timeout=10.0):
            cached_entry = _read_cache().get("entries", {}).get(key)
    if isinstance(cached_entry, dict) and not force:
        try:
            age = now - float(cached_entry.get("checked_ts") or 0)
            if 0 <= age < max(0, int(max_age_seconds)):
                return _entry_to_result(cached_entry, True)
        except Exception:
            pass

    headers = {
        "Authorization": "Bearer " + at,
        "Accept": "application/json",
        "User-Agent": CODEX_UA,
        "Content-Type": "application/json",
    }
    if account_id:
        headers["ChatGPT-Account-ID"] = str(account_id)
    proxies = {"http": proxy, "https": proxy} if proxy else None
    try:
        r = cffi_requests.post(
            SENTINEL_URL, headers=headers, json={}, proxies=proxies,
            impersonate="chrome136", timeout=min(20.0, float(timeout or 20.0)),
        )
    except Exception as exc:
        return {"status": "unknown", "label": LABELS["unknown"],
                "detail": "Sentinel 未响应：%s" % str(exc)[:160],
                "pow": "", "turnstile": "", "persona": "",
                "checked_at": time.strftime("%Y-%m-%d %H:%M:%S"), "checked_ts": now, "cached": False}
    if r.status_code in (401, 403):
        return {"status": "auth_expired", "label": LABELS["auth_expired"],
                "detail": "Sentinel HTTP %s" % r.status_code,
                "pow": "", "turnstile": "", "persona": "",
                "checked_at": time.strftime("%Y-%m-%d %H:%M:%S"), "checked_ts": now, "cached": False}
    if r.status_code == 429:
        return {"status": "rate_limited", "label": LABELS["rate_limited"],
                "detail": "Sentinel 429 频率限制",
                "pow": "", "turnstile": "", "persona": "",
                "checked_at": time.strftime("%Y-%m-%d %H:%M:%S"), "checked_ts": now, "cached": False}
    if r.status_code != 200 or not r.text:
        return {"status": "unknown", "label": LABELS["unknown"],
                "detail": "Sentinel HTTP %s" % r.status_code,
                "pow": "", "turnstile": "", "persona": "",
                "checked_at": time.strftime("%Y-%m-%d %H:%M:%S"), "checked_ts": now, "cached": False}

    try:
        j = r.json()
    except Exception as exc:
        return {"status": "unknown", "label": LABELS["unknown"],
                "detail": "Sentinel 响应解析失败：%s" % str(exc)[:120],
                "pow": "", "turnstile": "", "persona": "",
                "checked_at": time.strftime("%Y-%m-%d %H:%M:%S"), "checked_ts": now, "cached": False}

    pow_obj = j.get("proofofwork") if isinstance(j.get("proofofwork"), dict) else {}
    ts_obj = j.get("turnstile") if isinstance(j.get("turnstile"), dict) else {}
    pow_req = bool(pow_obj.get("required"))
    pow_diff = str(pow_obj.get("difficulty") or "").strip()
    ts_req = bool(ts_obj.get("required"))
    persona = str(j.get("persona") or "").strip()
    risk, pow_lbl = _score_pow(pow_diff, pow_req)
    notes = ["PoW=%s" % pow_lbl]
    if ts_req:
        notes.append("需 Turnstile")
    else:
        notes.append("无 Turnstile")
    plan_l = str(plan or "").strip().lower()
    paid_plan = plan_l in ("plus", "pro", "team", "business", "enterprise")
    persona_downgraded = False
    if persona:
        notes.append("Persona=%s" % persona)
        if "free" in persona.lower() and paid_plan:
            persona_downgraded = True
            notes.append("Persona 降级")
    # 只有 Persona 与套餐不匹配才标记“疑似降智”；PoW 高中低只描述风控难度。
    if persona_downgraded:
        status = "suspect_degraded"
    elif risk >= 2:
        status = "high_risk"
    elif risk == 1:
        status = "light_risk"
    else:
        status = "normal"
    entry = {
        "status": status,
        "label": LABELS[status],
        "detail": " · ".join(notes) + (" · 仅轻量快筛，不代表模型指纹" if status == "normal" else ""),
        "pow": pow_lbl,
        "pow_difficulty": pow_diff if pow_diff else ("none" if not pow_req else "unknown"),
        "turnstile": "需要" if ts_req else "不需要",
        "persona": persona,
        "checked_at": time.strftime("%Y-%m-%d %H:%M:%S"),
        "checked_ts": now,
    }
    try:
        with thread_lock_for(lock_name):
            with FileMutex(_cache_path() + ".lock", timeout=10.0):
                data = _read_cache()
                entries = data.setdefault("entries", {})
                entries[key] = entry
                if len(entries) > 2048:
                    ordered = sorted(entries.items(), key=lambda kv: float((kv[1] or {}).get("checked_ts") or 0))
                    for old_key, _ in ordered[: len(entries) - 1024]:
                        entries.pop(old_key, None)
                _write_cache(data)
    except Exception:
        pass
    return _entry_to_result(entry, False)
