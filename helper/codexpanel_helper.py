# -*- coding: utf-8 -*-
"""CodexPanel 协议助手：
  - check_env              检测 Python / curl_cffi / pyotp 环境（不联网）
  - check_proxy            检测代理出口 IP / 地区 / ASN / 延迟，并推荐指纹地区
  - extract_at             账号密码 + 2FA → 提取 ChatGPT accessToken
  - rebind_2fa             账号密码 + 2FA → 在线换绑 TOTP 2FA（候选/激活实时落盘）
  - codex_oauth_login      账号密码 + 2FA → 直出 Codex 官方 OAuth 完整 auth.json（含 RT/ID/AT + 配额与 Plus 到期）
  - exchange_refresh_token 使用 refresh_token 换取完整官方 auth.json + 配额与 Plus 到期
  - fetch_quota            主动刷新指定账号的 5h/7d 配额、Plus/Pro 订阅到期日与授权/限流状态
  - probe_intelligence     账号测智（检测 Sentinel PoW 难度 / Turnstile / Persona / 旗舰模型权限 + 可选实测响应）
  - wake_accounts          唤醒账号（极简 Codex 唤醒触发 5h 倒计时窗口 + 自动 OAuth Token 续期保活与配额刷新）

内置防封 / 防风控保护：
  - 单账号专属代理 / 代理池轮换
  - 浏览器指纹地区对齐（us / jp / sg / gb / de / tw / hk）
  - 随机抖动间隔（delay_min ~ delay_max）
  - 连续 429 / Cloudflare / Turnstile 自动熔断保护
"""
from __future__ import annotations

import base64
import hmac
import hashlib
import json
import os
import random
import re
import secrets
import sys
import threading
import time
from urllib.parse import parse_qs, quote, urlencode, urlparse

HERE = os.path.dirname(os.path.abspath(__file__))
if HERE not in sys.path:
    sys.path.insert(0, HERE)


def _ensure_ascii_ca_bundle() -> str:
    """Windows 中文用户名下 certifi/cacert.pem 路径含非 ASCII 字符会导致 curl_cffi 报 curl: (77)。
    在导入 curl_cffi 前自动转成纯 ASCII 路径（优先 8.3 短路径，其次复制到公共纯 ASCII 目录），彻底根治。
    """
    if os.name != "nt":
        return ""
    src = ""
    for env_k in ("SSL_CERT_FILE", "CURL_CA_BUNDLE", "REQUESTS_CA_BUNDLE"):
        v = str(os.environ.get(env_k) or "").strip()
        if v and os.path.isfile(v):
            src = v
            break
    certifi_mod = None
    if not src:
        try:
            import certifi as _certifi
            certifi_mod = _certifi
            src = str(_certifi.where() or "").strip()
        except Exception:
            return ""
    if not src or not os.path.isfile(src):
        return ""
    if src.isascii():
        return src

    target = ""
    # 1) 优先尝试 Windows 8.3 短路径（零复制）
    try:
        import ctypes
        buf = ctypes.create_unicode_buffer(1024)
        n = ctypes.windll.kernel32.GetShortPathNameW(src, buf, 1024)
        if 0 < n < 1024 and buf.value.isascii() and os.path.isfile(buf.value):
            target = buf.value
    except Exception:
        pass

    # 2) 若磁盘未开启 8.3 短路径，复制到纯 ASCII 可写目录（原子替换，兼容并发）
    if not target:
        import shutil
        candidates = []
        pub = str(os.environ.get("PUBLIC") or r"C:\Users\Public").strip()
        if pub and pub.isascii():
            candidates.append(os.path.join(pub, "CodexPanel", "cacert.pem"))
        if HERE.isascii():
            candidates.append(os.path.join(HERE, "_ca", "cacert.pem"))
        progdata = str(os.environ.get("ProgramData") or r"C:\ProgramData").strip()
        if progdata and progdata.isascii():
            candidates.append(os.path.join(progdata, "CodexPanel", "cacert.pem"))
        candidates.append(r"C:\Windows\Temp\codexpanel_cacert.pem")
        src_size = os.path.getsize(src)
        for dst in candidates:
            if not dst.isascii():
                continue
            try:
                os.makedirs(os.path.dirname(dst), exist_ok=True)
                if not os.path.isfile(dst) or os.path.getsize(dst) != src_size:
                    tmp = f"{dst}.tmp.{os.getpid()}"
                    shutil.copyfile(src, tmp)
                    os.replace(tmp, dst)
                if os.path.isfile(dst):
                    target = dst
                    break
            except Exception:
                continue

    if target and target.isascii():
        os.environ["SSL_CERT_FILE"] = target
        os.environ["CURL_CA_BUNDLE"] = target
        os.environ["REQUESTS_CA_BUNDLE"] = target
        try:
            if certifi_mod is None:
                import certifi as certifi_mod
            certifi_mod.where = lambda _p=target: _p
        except Exception:
            pass
        return target
    return ""


_ensure_ascii_ca_bundle()

try:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    if hasattr(sys.stderr, "reconfigure"):
        sys.stderr.reconfigure(encoding="utf-8")
except Exception:
    pass

CODEX_CLIENT_ID = "app_EMoamEEZ73f0CkXaXp7hrann"
CODEX_REDIRECT_URI = "http://localhost:1455/auth/callback"
CODEX_AUTHORIZE_URL = "https://auth.openai.com/oauth/authorize"
CODEX_TOKEN_URL = "https://auth.openai.com/oauth/token"
WHAM_USAGE_URL = "https://chatgpt.com/backend-api/wham/usage"
ACCOUNTS_CHECK_URL = "https://chatgpt.com/backend-api/accounts/check/v4-2023-04-27"
SENTINEL_CHAT_REQ_URL = "https://chatgpt.com/backend-api/sentinel/chat-requirements"
MODELS_URL = "https://chatgpt.com/backend-api/models?history_and_training_disabled=false"
CODEX_RESPONSES_URL = "https://chatgpt.com/backend-api/codex/responses"
CODEX_CLI_UA = "codex_cli_rs/0.178.0 (Windows; x86_64)"
DEFAULT_INTEL_MODELS = [
    "gpt-6.3-astra", "gpt-6.2-astra", "gpt-6.2-sol",
    "gpt-6.1-terra", "gpt-6.1-sol",
    "gpt-6-astra", "gpt-6-sol", "gpt-6-luna", "gpt-5.6-luna",
]
DEFAULT_WAKE_MODELS = [
    "gpt-5.6-luna", "gpt-6-luna", "gpt-6-sol",
    "gpt-6.1-sol", "gpt-6.1-terra", "gpt-6.2-sol", "gpt-6.3-astra",
]
VALID_REASONING_EFFORTS = (
    "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent",
)

SUPPORTED_LOCALES = {"us", "jp", "sg", "hk", "tw", "gb", "de"}
RESTRICTED_COUNTRIES = {"CN", "HK", "MO", "RU", "BY", "KP", "IR", "SY", "CU"}
COUNTRY_TO_LOCALE = {
    "US": "us", "CA": "us", "AU": "us",
    "JP": "jp",
    "SG": "sg",
    "TW": "tw",
    "HK": "hk",
    "GB": "gb", "UK": "gb", "IE": "gb",
    "DE": "de", "AT": "de", "CH": "de",
}
RISK_KEYWORDS = (
    "cloudflare", "turnstile", "429", "too many requests", "rate_limit", "rate limit",
    "challenge", "captcha", "verify you are human", "just a moment", "access denied",
    "forbidden", "403", "risk", "blocked", "suspicious", "ip_blocked",
)


_EMIT_LOCK = threading.Lock()


def _is_account_frozen(account: dict) -> bool:
    try:
        from dormant_guard import is_frozen_account
        return is_frozen_account(account)
    except Exception:
        return False


def _emit_frozen_skip(op: str, index: int, account: dict, result: dict) -> None:
    try:
        from dormant_guard import skip_event
        ev = skip_event(op, index, account)
        if isinstance(result, dict):
            ev["label"] = result.get("label") or ev.get("label") or ""
            ev["account_id"] = result.get("account_id") or ev.get("account_id") or ""
            ev["email"] = result.get("email") or ev.get("email") or ""
        emit(ev)
    except Exception:
        pass


def emit(obj) -> None:
    try:
        line = json.dumps(obj, ensure_ascii=False) + "\n"
        with _EMIT_LOCK:
            sys.stdout.write(line)
            sys.stdout.flush()
    except Exception:
        pass


def clean_secret(value) -> str:
    raw = str(value or "").strip()
    if raw.lower().startswith("otpauth://"):
        try:
            parsed = urlparse(raw)
            vals = parse_qs(parsed.query).get("secret") or []
            if vals and vals[0].strip():
                raw = vals[0].strip()
        except Exception:
            pass
    return re.sub(r"[\s\-]+", "", raw).upper()


def norm_proxy(proxy) -> str:
    raw = str(proxy or "").strip()
    if not raw or "://" in raw:
        return raw
    parts = raw.split(":", 3)
    if len(parts) == 4 and parts[1].isdigit() and "@" not in parts[0]:
        host, port, user, pwd = parts
        return f"http://{quote(user, safe='-._~')}:{quote(pwd, safe='-._~')}@{host}:{port}"
    if len(parts) == 2 and parts[1].isdigit() and "@" not in parts[0]:
        host, port = parts
        return f"http://{host}:{port}"
    if "@" in raw:
        return f"http://{raw}"
    return raw


def _system_proxy_url() -> str:
    """Resolve the OS system proxy as a URL (empty when none / PAC-only).

    Windows: HKCU\\...\\Internet Settings (ProxyEnable + ProxyServer), which is
    what Clash / FlClash / v2rayN write when "System Proxy" is enabled.
    Fallback: HTTPS_PROXY / ALL_PROXY / HTTP_PROXY environment variables.
    """
    if os.name == "nt":
        try:
            import winreg
            with winreg.OpenKey(
                winreg.HKEY_CURRENT_USER,
                r"Software\Microsoft\Windows\CurrentVersion\Internet Settings",
            ) as key:
                try:
                    enabled, _ = winreg.QueryValueEx(key, "ProxyEnable")
                except Exception:
                    enabled = 0
                if enabled:
                    try:
                        server, _ = winreg.QueryValueEx(key, "ProxyServer")
                    except Exception:
                        server = ""
                    value = str(server or "").strip()
                    if "=" in value:
                        parts = {}
                        for seg in value.split(";"):
                            if "=" in seg:
                                name, item = seg.split("=", 1)
                                parts[name.strip().lower()] = item.strip()
                        if parts.get("https"):
                            value = parts["https"]
                        elif parts.get("http"):
                            value = parts["http"]
                        elif parts.get("socks"):
                            sv = parts["socks"]
                            value = sv if "://" in sv else f"socks5://{sv}"
                        else:
                            value = ""
                    if value:
                        return norm_proxy(value)
        except Exception:
            pass
    for name in ("HTTPS_PROXY", "https_proxy", "ALL_PROXY", "all_proxy", "HTTP_PROXY", "http_proxy"):
        value = str(os.environ.get(name) or "").strip()
        if value:
            return norm_proxy(value)
    return ""


def _use_system_proxy(req: dict) -> bool:
    opts = req.get("options") if isinstance(req.get("options"), dict) else {}
    if "use_system_proxy" in opts:
        return bool(opts.get("use_system_proxy"))
    if "use_system_proxy" in req:
        return bool(req.get("use_system_proxy"))
    return True


def _request_proxy(req: dict) -> str:
    """Explicit proxy wins; otherwise follow the OS system proxy when enabled."""
    explicit = norm_proxy(req.get("proxy"))
    if explicit:
        return _ensure_hub_for_proxy(explicit)
    if not _use_system_proxy(req):
        return ""
    return _ensure_hub_for_proxy(_system_proxy_url())


def norm_locale(value) -> str:
    loc = str(value or "").strip().lower()
    return loc if loc in SUPPORTED_LOCALES else ""


def is_risk_error(error: str, error_code: str) -> bool:
    blob = f"{error or ''} {error_code or ''}".lower()
    return any(k in blob for k in RISK_KEYWORDS)


def _clamp_float(val, lo: float, hi: float, default: float) -> float:
    try:
        return max(lo, min(hi, float(val)))
    except Exception:
        return default


def _clamp_int(val, lo: int, hi: int, default: int) -> int:
    try:
        return max(lo, min(hi, int(val)))
    except Exception:
        return default


def _emit_log(index: int, email: str):
    def log(message) -> None:
        emit({"type": "log", "index": index, "email": email, "message": str(message)})
    return log


def _ensure_hub_for_proxy(proxy: str) -> str:
    """若代理指向本机 CodexPanel proxy hub 且 hub 已退出，自动拉起后再返回。"""
    try:
        p = str(proxy or "").strip()
        if p and ("127.0.0.1" in p or "localhost" in p.lower()):
            import proxy_hub
            if proxy_hub.is_hub_proxy(p):
                proxy_hub.ensure_running()
    except Exception:
        pass
    return proxy


def _pick_proxy(account: dict, default_proxy: str, proxy_pool: list[str], index: int) -> str:
    acc_proxy = norm_proxy(account.get("proxy"))
    if acc_proxy:
        return _ensure_hub_for_proxy(acc_proxy)
    if proxy_pool:
        # 稳定自动分配：同一账号固定落到同一节点，按每个节点 N 个账号分批均衡；
        # 新导入账号首次使用时自动落位并持久化，不再随批次下标漂移。
        try:
            from account_proxy_pool import account_identity, assign_proxy_for_account
            key = account_identity(account)
            if key:
                picked = assign_proxy_for_account(key, proxy_pool)
                if picked:
                    return _ensure_hub_for_proxy(picked)
        except Exception:
            pass
        return _ensure_hub_for_proxy(proxy_pool[index % len(proxy_pool)])
    return _ensure_hub_for_proxy(default_proxy)


_AUTO_LOCALE_CACHE: dict[str, str] = {}
_AUTO_LOCALE_LOCK = threading.Lock()


def _auto_locale_for_proxy(proxy: str) -> str:
    """Auto fingerprint locale: follow the proxy exit country when available.

    Empty proxy (direct / TUN) -> "" so build_profile follows the system locale
    and timezone. Proxy geo lookup failure or an unmapped country also falls
    back to the system profile instead of guessing.
    """
    p = str(proxy or "").strip()
    if not p:
        return ""
    with _AUTO_LOCALE_LOCK:
        if p in _AUTO_LOCALE_CACHE:
            return _AUTO_LOCALE_CACHE[p]
    locale = ""
    try:
        from curl_cffi import requests as cffi_requests
        proxies = {"http": p, "https": p}
        resp = cffi_requests.get("https://ipinfo.io/json", proxies=proxies, impersonate="chrome136", timeout=6)
        if resp.status_code == 200:
            data = resp.json() if resp.text else {}
            country = str(data.get("country") or "").strip().upper()
            locale = COUNTRY_TO_LOCALE.get(country, "")
    except Exception:
        locale = ""
    with _AUTO_LOCALE_LOCK:
        _AUTO_LOCALE_CACHE[p] = locale
    return locale


def _wait_jitter(index: int, email: str, delay_min: float, delay_max: float, stop_event=None) -> None:
    if index <= 0:
        return
    if stop_event is not None and stop_event.is_set():
        return
    lo = max(0.0, delay_min)
    hi = max(lo, delay_max)
    if hi <= 0:
        return
    wait_s = lo if abs(hi - lo) < 0.05 else round(random.uniform(lo, hi), 1)
    emit({"type": "log", "index": index, "email": email,
          "message": f"防风控随机间隔等待 {wait_s:g} 秒…"})
    if stop_event is not None:
        stop_event.wait(wait_s)
    else:
        time.sleep(wait_s)


def _decode_jwt(token: str) -> dict:
    text = str(token or "").strip()
    if text.count(".") < 2:
        return {}
    try:
        seg = text.split(".")[1]
        return json.loads(base64.urlsafe_b64decode(seg + "=" * (-len(seg) % 4)))
    except Exception:
        return {}


def _extract_token_meta(access_token: str, id_token: str = "") -> dict:
    acc = _decode_jwt(access_token)
    idp = _decode_jwt(id_token)
    auth = acc.get("https://api.openai.com/auth") if isinstance(acc.get("https://api.openai.com/auth"), dict) else {}
    id_auth = idp.get("https://api.openai.com/auth") if isinstance(idp.get("https://api.openai.com/auth"), dict) else {}
    email = str(idp.get("email") or idp.get("preferred_username") or acc.get("email") or "").strip()
    account_id = str(auth.get("chatgpt_account_id") or id_auth.get("chatgpt_account_id") or acc.get("account_id") or "").strip()
    plan = str(auth.get("chatgpt_plan_type") or id_auth.get("chatgpt_plan_type") or "").strip().lower()
    exp = acc.get("exp") or 0
    return {"email": email, "account_id": account_id, "plan": plan, "exp": exp}


def _pkce_pair() -> tuple[str, str, str]:
    verifier = base64.urlsafe_b64encode(secrets.token_bytes(64)).decode("ascii").rstrip("=")
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode("ascii")).digest()).decode("ascii").rstrip("=")
    state = base64.urlsafe_b64encode(secrets.token_bytes(24)).decode("ascii").rstrip("=")
    return verifier, challenge, state


def _iso_from_unix(ts) -> str:
    try:
        v = float(ts)
        if v <= 0:
            return ""
        return time.strftime("%Y-%m-%d %H:%M", time.localtime(v))
    except Exception:
        return ""


def _parse_wham_usage(data: dict) -> dict:
    out = {
        "five_hour_used": None,
        "five_hour_resets_at": "",
        "weekly_used": None,
        "weekly_resets_at": "",
        "limit_reached": False,
        "plan": "",
    }
    if not isinstance(data, dict):
        return out
    out["plan"] = str(data.get("plan_type") or "").strip().lower()
    rl = data.get("rate_limit") if isinstance(data.get("rate_limit"), dict) else {}
    if rl.get("limit_reached") or rl.get("allowed") is False:
        out["limit_reached"] = True

    def _pick(win):
        if not isinstance(win, dict):
            return None, ""
        used = win.get("used_percent")
        if used is None:
            return None, ""
        try:
            u = max(0.0, min(100.0, float(used)))
        except Exception:
            return None, ""
        resets = win.get("reset_at") or win.get("resets_at") or 0
        if not resets and win.get("reset_after_seconds"):
            try:
                resets = time.time() + float(win.get("reset_after_seconds"))
            except Exception:
                resets = 0
        return round(u, 1), _iso_from_unix(resets)

    primary = rl.get("primary_window") or rl.get("primary")
    secondary = rl.get("secondary_window") or rl.get("secondary")
    # 按窗口秒数/分钟数自动识别 5h vs 7d/月周期，防止单窗口套餐（Free/Pro）把长周期误填到 5h
    used_primary = False
    used_secondary = False
    for idx_w, win in enumerate((primary, secondary)):
        if not isinstance(win, dict):
            continue
        secs = win.get("limit_window_seconds") or (float(win.get("window_minutes") or 0) * 60)
        u, rs = _pick(win)
        if u is None:
            continue
        if secs and abs(float(secs) - 18000) <= 3600:
            out["five_hour_used"] = u
            out["five_hour_resets_at"] = rs
            if idx_w == 0:
                used_primary = True
            else:
                used_secondary = True
        elif secs and float(secs) >= 86400 * 3:
            out["weekly_used"] = u
            out["weekly_resets_at"] = rs
            if idx_w == 0:
                used_primary = True
            else:
                used_secondary = True
    if out["five_hour_used"] is None and not used_primary and isinstance(primary, dict):
        if out["plan"] in ("free", "pro") and out["weekly_used"] is None and not isinstance(secondary, dict):
            out["weekly_used"], out["weekly_resets_at"] = _pick(primary)
        else:
            out["five_hour_used"], out["five_hour_resets_at"] = _pick(primary)
    if out["weekly_used"] is None and not used_secondary and isinstance(secondary, dict):
        out["weekly_used"], out["weekly_resets_at"] = _pick(secondary)

    if (out["five_hour_used"] is not None and out["five_hour_used"] >= 100.0) or \
       (out["weekly_used"] is not None and out["weekly_used"] >= 100.0):
        out["limit_reached"] = True
    return out


def probe_usage_and_subscription(
    access_token: str,
    account_id: str = "",
    *,
    proxy: str = "",
    timeout: float = 25,
    log=None,
) -> dict:
    """使用 access_token 查询官方 wham/usage（5h/7d 配额）与 accounts/check（Plus/Pro 到期日与授权状态）。"""
    from curl_cffi import requests as cffi_requests
    from gpt2fa.chatgpt_ops import plan_from_check

    emit_log = log or (lambda _m: None)
    meta = _extract_token_meta(access_token)
    acct_id = str(account_id or meta["account_id"] or "").strip()
    proxies = {"http": proxy, "https": proxy} if proxy else None
    headers = {
        "Authorization": f"Bearer {access_token}",
        "Accept": "application/json",
        "User-Agent": CODEX_CLI_UA,
    }
    if acct_id:
        headers["ChatGPT-Account-ID"] = acct_id

    res = {
        "ok": True,
        "auth_status": "ok",
        "auth_detail": "",
        "plan": meta["plan"],
        "subscription_until": "",
        "five_hour_used": None,
        "five_hour_resets_at": "",
        "weekly_used": None,
        "weekly_resets_at": "",
        "http_status": 200,
    }

    # 1) 查询 wham/usage 获取 5h / 7d 实时配额
    any_response = False
    last_net_err = ""
    try:
        r = cffi_requests.get(WHAM_USAGE_URL, headers=headers, proxies=proxies, impersonate="chrome136", timeout=timeout)
        any_response = True
        res["http_status"] = r.status_code
        if r.status_code == 200 and r.text:
            parsed = _parse_wham_usage(r.json())
            res["five_hour_used"] = parsed["five_hour_used"]
            res["five_hour_resets_at"] = parsed["five_hour_resets_at"]
            res["weekly_used"] = parsed["weekly_used"]
            res["weekly_resets_at"] = parsed["weekly_resets_at"]
            if parsed["plan"]:
                res["plan"] = parsed["plan"]
            if parsed["limit_reached"]:
                # 额度用尽与“模型容量限流（Selected model is at capacity）”是两类状态，不能混用“限流”标签。
                res["auth_status"] = "quota_exhausted"
                res["auth_detail"] = "额度已用尽"
        elif r.status_code in (401, 403):
            res["ok"] = False
            res["auth_status"] = "auth_expired"
            res["auth_detail"] = f"授权失效 (HTTP {r.status_code})"
            return res
        elif r.status_code == 429:
            # 额度查询接口本身被限频，不是模型容量限流；稍后重试即可，不覆盖为账号限流状态。
            res["auth_status"] = "endpoint_rate_limited"
            res["auth_detail"] = "额度查询接口 429（稍后再查）"
    except Exception as exc:
        last_net_err = str(exc)
        emit_log(f"wham/usage 查询跳过: {exc}")

    # 2) 查询 accounts/check 获取 Plus/Pro 订阅到期日与实际生效套餐
    try:
        r2 = cffi_requests.get(ACCOUNTS_CHECK_URL, headers=headers, proxies=proxies, impersonate="chrome136", timeout=timeout)
        any_response = True
        if r2.status_code == 200 and r2.text:
            chk = r2.json()
            summary = plan_from_check(chk, jwt_plan=meta["plan"], active_account_id=acct_id)
            if summary.get("active_until"):
                res["subscription_until"] = str(summary["active_until"])[:10]
            if summary.get("primary_plan"):
                res["plan"] = summary["primary_plan"]
            # 也尝试从任意 account 的 entitlement 读取 expires_at（兼容 pro / team）
            if not res["subscription_until"] and isinstance(chk.get("accounts"), dict):
                for key, entry in chk["accounts"].items():
                    if not isinstance(entry, dict):
                        continue
                    ent = entry.get("entitlement") if isinstance(entry.get("entitlement"), dict) else {}
                    exp_at = str(ent.get("expires_at") or ent.get("active_until") or "").strip()
                    if exp_at:
                        res["subscription_until"] = exp_at[:10]
                        break
        elif r2.status_code == 401 and res["auth_status"] == "ok":
            res["ok"] = False
            res["auth_status"] = "auth_expired"
            res["auth_detail"] = "授权已过期 (HTTP 401)"
    except Exception as exc:
        if not last_net_err:
            last_net_err = str(exc)
        emit_log(f"accounts/check 查询跳过: {exc}")

    if not any_response:
        res["ok"] = False
        res["http_status"] = 0
        res["auth_status"] = "error"
        res["auth_detail"] = f"网络或代理不可达：{last_net_err[:120]}" if last_net_err else "网络请求失败"

    return res


def _refresh_account_key(*candidates) -> str:
    """Pick the most stable identity available for per-account refresh locking."""
    for value in candidates:
        text = str(value or "").strip()
        if text and "@" in text:
            return text.lower()
    for value in candidates:
        text = str(value or "").strip()
        if text:
            return text
    return ""


def _attach_refreshed_tokens(result: dict, refreshed: dict | None) -> None:
    """Always surface a rotated token bundle so the caller can persist it,
    even when a later probe/wake step fails after the refresh succeeded."""
    if not isinstance(refreshed, dict) or not refreshed:
        return
    result["refreshed_access_token"] = str(refreshed.get("access_token") or "")
    result["refreshed_id_token"] = str(refreshed.get("id_token") or "")
    result["refreshed_refresh_token"] = str(refreshed.get("refresh_token") or "")


def _post_refresh_token_request(refresh_token: str, *, proxy: str = "", timeout: float = 30) -> dict:
    """Single HTTP call to the official token endpoint (kept separate for tests)."""
    from curl_cffi import requests as cffi_requests

    token_url = str(os.environ.get("CODEXPANEL_OAUTH_TOKEN_URL") or CODEX_TOKEN_URL).strip() or CODEX_TOKEN_URL
    proxies = {"http": proxy, "https": proxy} if proxy else None
    resp = cffi_requests.post(
        token_url,
        data={
            "grant_type": "refresh_token",
            "client_id": CODEX_CLIENT_ID,
            "refresh_token": str(refresh_token or "").strip(),
        },
        headers={"Accept": "application/json", "Content-Type": "application/x-www-form-urlencoded"},
        proxies=proxies,
        impersonate="chrome136",
        timeout=timeout,
    )
    if resp.status_code != 200:
        err_msg = f"refresh_token 换取失败 (HTTP {resp.status_code})"
        try:
            j = resp.json()
            ed = j.get("error_description") or j.get("error") or j.get("message")
            if ed:
                err_msg = f"{err_msg}: {ed}"
        except Exception:
            pass
        err = RuntimeError(err_msg)
        err.code = "refresh_failed" if resp.status_code != 429 else "rate_limit"
        raise err
    try:
        data = resp.json()
    except Exception as exc:
        raise RuntimeError(f"oauth/token 响应解析失败: {exc}")
    if not isinstance(data, dict):
        raise RuntimeError("oauth/token 响应格式异常")
    return data


def refresh_oauth_tokens(refresh_token: str, *, proxy: str = "", timeout: float = 30, account_key: str = "") -> dict:
    """使用官方 Codex client_id 通过 refresh_token 换取全新 id_token + access_token + refresh_token。

    同一账号的刷新按账号身份（email / account_id，缺失时退回旧 RT 哈希）串行化：
    进程内锁 + 锁文件覆盖多线程和多 helper 进程；后到者若持有已被轮换的旧 RT，
    会直接复用缓存中的新令牌或新 RT，而不是再次提交旧 RT。
    刷新成功后立即以原子写回所有匹配的 accs 快照，网络成功但后续步骤失败时
    由调用方通过 refreshed_* 字段继续带回新令牌。
    """
    from refresh_guard import (
        account_refresh_guard,
        canonical_key,
        entry_access_valid,
        entry_to_result,
        lookup_cached,
        save_refreshed_entry,
        update_local_snapshots,
    )
    from refresh_guard import _jwt_exp

    rt_in = str(refresh_token or "").strip()
    if not rt_in:
        raise RuntimeError("缺少 refresh_token")
    key = canonical_key(account_key, rt_in)
    try:
        from dormant_guard import is_frozen_key
        if is_frozen_key(key):
            frozen_err = RuntimeError("账号处于静置状态，已跳过 Token 刷新")
            frozen_err.code = "account_frozen"
            raise frozen_err
    except ImportError:
        pass
    wait_timeout = max(90.0, float(timeout or 30) * 2 + 30)
    try:
        with account_refresh_guard(key, timeout=wait_timeout):
            cached, incoming_stale = lookup_cached(key, rt_in)
            cached_rt = str((cached or {}).get("refresh_token") or "").strip()
            use_rt = rt_in
            continuing = False
            if cached and cached_rt:
                if incoming_stale:
                    # 同一账号的另一路刷新已经完成轮换：复用结果，不再打 token 端点。
                    use_rt = cached_rt
                    continuing = True
                    if entry_access_valid(cached):
                        return entry_to_result(cached)
                elif cached_rt == rt_in:
                    continuing = True
                    if entry_access_valid(cached):
                        return entry_to_result(cached)
                else:
                    # 调用方拿到的是缓存之外的更新 RT（例如官方客户端轮换过），以调用方为准。
                    use_rt = rt_in
                    continuing = False

            data = _post_refresh_token_request(use_rt, proxy=proxy, timeout=timeout)
            at = str(data.get("access_token") or "").strip()
            idt = str(data.get("id_token") or "").strip()
            if not idt and continuing and cached:
                idt = str(cached.get("id_token") or "").strip()
            rt = str(data.get("refresh_token") or use_rt).strip()
            if not at:
                raise RuntimeError("oauth/token 未返回 access_token")
            meta = _extract_token_meta(at, idt)
            entry = {
                "access_token": at,
                "id_token": idt,
                "refresh_token": rt,
                "account_id": meta["account_id"] or str((cached or {}).get("account_id") or ""),
                "email": meta["email"] or str((cached or {}).get("email") or ""),
                "plan": meta["plan"] or str((cached or {}).get("plan") or ""),
                "expires_at": int(_jwt_exp(at) or 0),
            }
            base_entry = None
            if isinstance(cached, dict):
                base_entry = dict(cached)
                # 切到外部更新的 RT 时，仍把旧缓存链标记为已轮换，防止更早的旧 RT 之后误覆盖。
                if cached_rt and cached_rt != use_rt:
                    prev_hashes = list(base_entry.get("superseded_hashes") or [])
                    prev_hash = hashlib.sha256(cached_rt.encode("utf-8")).hexdigest()
                    if prev_hash not in prev_hashes:
                        prev_hashes.append(prev_hash)
                    base_entry["superseded_hashes"] = prev_hashes
            entry = save_refreshed_entry(key, entry, base_entry=base_entry, rotated_from=use_rt)
            # 以调用方身份再索引一份（仅当调用方没有提供稳定账号键、而从新令牌解出了邮箱时）
            if key.startswith("rt:") and entry.get("email"):
                try:
                    ident_key = canonical_key(entry["email"], "")
                    if ident_key != key:
                        save_refreshed_entry(ident_key, entry, base_entry=None, rotated_from=use_rt)
                except Exception:
                    pass
            try:
                update_local_snapshots(entry, (rt_in, use_rt))
            except Exception:
                pass
            return entry_to_result(entry)
    except TimeoutError as exc:
        try:
            if not getattr(exc, "code", ""):
                exc.code = "refresh_lock_timeout"
        except Exception:
            pass
        raise


def _codex_callback_url(url: str) -> bool:
    try:
        parsed = urlparse(url)
        host = (parsed.hostname or "").lower()
        return (parsed.scheme.lower() == "http" and parsed.port == 1455 and
                host in ("localhost", "127.0.0.1") and parsed.path == "/auth/callback")
    except Exception:
        return False


def _validate_codex_callback(url: str, expected_state: str) -> str:
    from gpt2fa.protocol_login import ProtocolError

    if not _codex_callback_url(url):
        raise ProtocolError("Codex OAuth 回调地址无效", code="callback_invalid")
    qs = parse_qs(urlparse(url).query, keep_blank_values=True)
    codes = qs.get("code") or []
    if len(codes) != 1 or not str(codes[0]).strip():
        raise ProtocolError("回调地址中缺少唯一 OAuth code", code="code_missing")
    states = qs.get("state") or []
    if not expected_state or len(states) != 1 or not hmac.compare_digest(str(states[0]), str(expected_state)):
        raise ProtocolError("Codex OAuth state 校验失败", code="oauth_state_mismatch")
    return url


def _follow_to_codex_callback(ps, start_url: str, log, expected_state: str) -> str:
    """跟随 auth.openai.com 跳转链直到命中 http://localhost:1455/auth/callback?code=...（不请求本地端口）。"""
    from gpt2fa.protocol_login import AUTH_ORIGIN, ProtocolError, _resolve

    url = _resolve(start_url, AUTH_ORIGIN)
    for _ in range(15):
        if _codex_callback_url(url):
            return _validate_codex_callback(url, expected_state)
        if "/auth/callback" in (urlparse(url).path or "").lower():
            raise ProtocolError("Codex OAuth 回调地址无效", code="callback_invalid")
        resp = ps.get(url, headers=ps.navigate_headers(referer=f"{AUTH_ORIGIN}/", same_origin=True), allow_redirects=False)
        loc = str(resp.headers.get("location") or "").strip()
        if loc:
            next_u = _resolve(loc, url)
            if _codex_callback_url(next_u):
                return _validate_codex_callback(next_u, expected_state)
            if "/auth/callback" in (urlparse(next_u).path or "").lower():
                raise ProtocolError("Codex OAuth 回调地址无效", code="callback_invalid")
            url = next_u
            continue
        # 检查 JSON 响应里的 continue_url
        try:
            body = resp.json()
            if isinstance(body, dict):
                cu = body.get("continue_url") or body.get("redirect_url") or body.get("url")
                if isinstance(cu, str) and cu:
                    url = _resolve(cu, AUTH_ORIGIN)
                    continue
        except Exception:
            pass
        hit_path = urlparse(url).path or "/"
        if hit_path.startswith("/email-verification"):
            raise ProtocolError(
                "该账号在 Codex OAuth 授权时要求先完成邮箱验证（HTTP 200, path=/email-verification），协议通道无法自动接收邮箱验证码；"
                "请先在浏览器手动登录并完成验证，或用「提取 AT」等不需要 OAuth 授权的功能",
                code="email_verification_required",
                retryable=False,
            )
        if hit_path.startswith("/add-phone") or hit_path.startswith("/add-phone-required"):
            raise ProtocolError(
                "该账号在 Codex OAuth 授权时要求添加/验证手机号（HTTP 200, path=/add-phone），协议通道无法自动完成；"
                "请先在浏览器手动登录并完成手机验证",
                code="phone_verification_required",
                retryable=False,
            )
        raise ProtocolError(f"未命中 Codex OAuth 回调 (HTTP {resp.status_code}, path={hit_path})", code="callback_missing")
    raise ProtocolError("Codex OAuth 重定向超过最大次数", code="callback_loop")


def login_codex_oauth_with_password(
    *,
    email: str,
    password: str,
    totp_secret: str,
    proxy: str = "",
    timeout: float = 40,
    locale: str = "",
    stage_cb=None,
    log=None,
) -> dict:
    """使用邮箱+密码+2FA 走官方 Codex PKCE OAuth 流程，直出完整官方 auth.json（id_token + access_token + refresh_token）。"""
    from curl_cffi import requests as cffi_requests
    from gpt2fa.protocol_login import (
        AUTH_ORIGIN,
        AUTHORIZE_CONTINUE_URL,
        FLOW_AUTHORIZE_CONTINUE,
        FLOW_MFA_VERIFY,
        FLOW_PASSWORD_VERIFY,
        LOGIN_PAGE_URL,
        MFA_ISSUE_CHALLENGE_URL,
        MFA_PAGE_URL,
        MFA_VERIFY_URL,
        PASSWORD_PAGE_URL,
        PASSWORD_VERIFY_URL,
        ProtocolError,
        ProtocolSession,
        _ensure_password_page,
        _follow_authorize,
        _json_of,
        _login_methods,
        _safe_totp_code,
        _select_workspace_if_needed,
        extract_totp_factor_id,
        flow_page_type,
        next_hop_url,
    )

    emit_log = log or (lambda _m: None)

    def stage(name: str) -> None:
        if stage_cb:
            stage_cb(name)
        emit_log(name)

    ps = ProtocolSession(proxy=proxy, timeout=timeout, locale=locale, log=emit_log)
    verifier, challenge, state = _pkce_pair()

    stage("初始化 Codex OAuth")
    auth_params = urlencode({
        "response_type": "code",
        "client_id": CODEX_CLIENT_ID,
        "redirect_uri": CODEX_REDIRECT_URI,
        "scope": "openid profile email offline_access",
        "code_challenge": challenge,
        "code_challenge_method": "S256",
        "id_token_add_organizations": "true",
        "codex_cli_simplified_flow": "true",
        "state": state,
        "prompt": "login",
        "login_hint": email,
        "ext-oai-did": ps.device_id,
        "auth_session_logging_id": ps.auth_session_logging_id,
    })
    authorize_url = f"{CODEX_AUTHORIZE_URL}?{auth_params}"
    landing, _ = _follow_authorize(ps, authorize_url, emit_log)

    stage("提交邮箱")
    resp = ps.post_auth_json(
        AUTHORIZE_CONTINUE_URL,
        {"username": {"kind": "email", "value": email}},
        referer=LOGIN_PAGE_URL,
        flow=FLOW_AUTHORIZE_CONTINUE,
        step="authorize/continue",
    )
    email_payload = _json_of(resp)
    page_type = flow_page_type(email_payload) or flow_page_type({"url": landing})
    if page_type in {"add_phone", "add_phone_required"}:
        raise ProtocolError("该账号要求手机号验证，协议通道无法完成", code="phone_required")
    if page_type == "email_otp_verification" and not _login_methods(email_payload).get("password"):
        raise ProtocolError("该账号未开放密码登录通道（仅邮箱验证码）", code="password_flow_unavailable")

    stage("提交密码")
    if not str(password or "").strip():
        raise ProtocolError("登录密码为空", code="password_missing")
    _ensure_password_page(ps, emit_log)
    resp = ps.post_auth_json(
        PASSWORD_VERIFY_URL,
        {"password": password},
        referer=PASSWORD_PAGE_URL,
        flow=FLOW_PASSWORD_VERIFY,
        step="password/verify",
    )
    password_payload = _json_of(resp)
    password_page = flow_page_type(password_payload)
    if password_page in {"add_phone", "add_phone_required"}:
        raise ProtocolError("该账号要求手机号验证", code="phone_required")

    factor_id = extract_totp_factor_id(password_payload, ps.auth_session_cookie_payload())
    verified_payload = password_payload
    if factor_id:
        stage("提交 2FA")
        code_6 = _safe_totp_code(totp_secret, min_remaining=4)
        if len(code_6) != 6 or not code_6.isdigit():
            raise ProtocolError("TOTP 验证码生成异常", code="totp_invalid")
        try:
            ps.post_auth_json(
                MFA_ISSUE_CHALLENGE_URL,
                {"id": factor_id, "type": "totp", "force_fresh_challenge": False},
                referer=f"{AUTH_ORIGIN}/",
                flow=None,
                step="mfa/issue_challenge",
            )
        except Exception:
            pass
        resp = ps.post_auth_json(
            MFA_VERIFY_URL,
            {"id": factor_id, "type": "totp", "code": code_6},
            referer=MFA_PAGE_URL,
            flow=FLOW_MFA_VERIFY,
            step="mfa/verify",
        )
        verified_payload = _json_of(resp)
    elif password_page in {"mfa_challenge", "mfa_verify", "2fa"}:
        raise ProtocolError("服务端要求 2FA，但未返回 factor_id", code="totp_factor_missing")

    stage("获取授权码")
    verified_payload = _select_workspace_if_needed(ps, verified_payload, log=emit_log)
    hop = next_hop_url(verified_payload, password_payload)
    if not hop:
        raise ProtocolError("登录流程未返回下一步授权地址", code="next_hop_missing")
    callback_url = _follow_to_codex_callback(ps, hop, emit_log, state)
    qs = parse_qs(urlparse(callback_url).query)
    auth_code = (qs.get("code") or [""])[0].strip()
    if not auth_code:
        raise ProtocolError("回调地址中缺少 OAuth code", code="code_missing")

    stage("换取 Codex Token")
    proxies = {"http": proxy, "https": proxy} if proxy else None
    tok_resp = cffi_requests.post(
        CODEX_TOKEN_URL,
        data={
            "grant_type": "authorization_code",
            "client_id": CODEX_CLIENT_ID,
            "code": auth_code,
            "redirect_uri": CODEX_REDIRECT_URI,
            "code_verifier": verifier,
        },
        headers={"Accept": "application/json", "Content-Type": "application/x-www-form-urlencoded"},
        proxies=proxies,
        impersonate="chrome136",
        timeout=timeout,
    )
    if tok_resp.status_code != 200:
        raise ProtocolError(f"oauth/token 换取失败 (HTTP {tok_resp.status_code})", code="token_exchange_failed")
    tok_data = tok_resp.json()
    at = str(tok_data.get("access_token") or "").strip()
    idt = str(tok_data.get("id_token") or "").strip()
    rt = str(tok_data.get("refresh_token") or "").strip()
    if not at or not idt or not rt:
        raise ProtocolError("oauth/token 返回不完整（缺少 id_token 或 refresh_token）", code="token_incomplete")
    meta = _extract_token_meta(at, idt)

    stage("探测配额与套餐")
    probe = probe_usage_and_subscription(at, meta["account_id"], proxy=proxy, timeout=min(25.0, timeout), log=emit_log)
    return {
        "access_token": at,
        "id_token": idt,
        "refresh_token": rt,
        "account_id": meta["account_id"],
        "email": meta["email"] or email,
        "plan": probe.get("plan") or meta["plan"],
        "subscription_until": probe.get("subscription_until") or "",
        "five_hour_used": probe.get("five_hour_used"),
        "five_hour_resets_at": probe.get("five_hour_resets_at") or "",
        "weekly_used": probe.get("weekly_used"),
        "weekly_resets_at": probe.get("weekly_resets_at") or "",
        "auth_status": probe.get("auth_status") or "ok",
        "auth_detail": probe.get("auth_detail") or "",
    }


def exchange_oauth_code(auth_code: str, verifier: str, proxy: str = "", timeout: float = 35.0) -> dict:
    """用 OAuth 回调授权码 + PKCE verifier 向官方 oauth/token 换取完整三件套 Token。"""
    from curl_cffi import requests as cffi_requests

    proxies = {"http": proxy, "https": proxy} if proxy else None
    tok_resp = cffi_requests.post(
        CODEX_TOKEN_URL,
        data={
            "grant_type": "authorization_code",
            "client_id": CODEX_CLIENT_ID,
            "code": str(auth_code or "").strip(),
            "redirect_uri": CODEX_REDIRECT_URI,
            "code_verifier": str(verifier or "").strip(),
        },
        headers={"Accept": "application/json", "Content-Type": "application/x-www-form-urlencoded"},
        proxies=proxies,
        impersonate="chrome136",
        timeout=timeout,
    )
    if tok_resp.status_code != 200:
        err_msg = f"oauth/token 换取失败 (HTTP {tok_resp.status_code})"
        try:
            j = tok_resp.json()
            ed = j.get("error_description") or j.get("error")
            if ed:
                err_msg = f"{err_msg}: {ed}"
        except Exception:
            pass
        err = RuntimeError(err_msg)
        err.code = "token_exchange_failed" if tok_resp.status_code != 429 else "rate_limit"
        raise err
    tok_data = tok_resp.json()
    at = str(tok_data.get("access_token") or "").strip()
    idt = str(tok_data.get("id_token") or "").strip()
    rt = str(tok_data.get("refresh_token") or "").strip()
    if not at or not idt or not rt:
        err = RuntimeError("oauth/token 返回不完整（缺少 id_token 或 refresh_token）")
        err.code = "token_incomplete"
        raise err
    meta = _extract_token_meta(at, idt)
    return {
        "access_token": at,
        "id_token": idt,
        "refresh_token": rt,
        "account_id": meta["account_id"],
        "email": meta["email"],
        "plan": meta["plan"],
    }


def do_check_env() -> int:
    py_ver = f"{sys.version_info.major}.{sys.version_info.minor}.{sys.version_info.micro}"
    curl_ver = ""
    pyotp_ver = ""
    missing = []
    errors = []

    try:
        import curl_cffi
        curl_ver = str(getattr(curl_cffi, "__version__", "installed") or "installed")
    except Exception as exc:
        missing.append("curl_cffi")
        errors.append(f"curl_cffi: {exc}")

    try:
        import pyotp
        pyotp_ver = str(getattr(pyotp, "__version__", "installed") or "installed")
    except Exception as exc:
        missing.append("pyotp")
        errors.append(f"pyotp: {exc}")

    ok = len(missing) == 0 and sys.version_info >= (3, 10)
    if sys.version_info < (3, 10):
        errors.insert(0, f"需要 Python 3.10+，当前为 {py_ver}")

    emit({
        "type": "env",
        "ok": ok,
        "python_version": py_ver,
        "python_exe": sys.executable,
        "curl_cffi": curl_ver,
        "pyotp": pyotp_ver,
        "missing": missing,
        "error": "；".join(errors),
    })
    return 0


def do_check_proxy(req: dict) -> int:
    from curl_cffi import requests as cffi_requests

    proxy = _request_proxy(req)
    proxies = {"http": proxy, "https": proxy} if proxy else None
    t0 = time.time()
    try:
        resp = cffi_requests.get("https://ipinfo.io/json", proxies=proxies, impersonate="chrome136", timeout=15)
        ms = int((time.time() - t0) * 1000)
        if resp.status_code != 200:
            emit({"type": "proxy_check", "ok": False, "latency_ms": ms, "error": f"出口检测 HTTP {resp.status_code}"})
            return 0
        data = resp.json() if resp.text else {}
        ip = str(data.get("ip") or "")
        country = str(data.get("country") or "").upper()
        city = str(data.get("city") or "")
        org = str(data.get("org") or "")
        restricted = country in RESTRICTED_COUNTRIES
        suggested_locale = COUNTRY_TO_LOCALE.get(country, "us")
        warning = ""
        if restricted:
            warning = f"出口地区 {country} 属于 OpenAI 受限地区，易触发封号或降智，强烈建议更换美/日/新/欧纯净节点"
        elif any(k in org.lower() for k in ("amazon", "aws", "digitalocean", "hetzner", "ovh", "vultr", "linode", "alibaba", "tencent", "oracle", "google cloud")):
            warning = f"检测到常见机房 ASN（{org}），批量登录/换绑建议使用住宅或高质量原生 IP"
        emit({
            "type": "proxy_check", "ok": True, "ip": ip, "country": country, "city": city, "org": org,
            "latency_ms": ms, "restricted": restricted, "suggested_locale": suggested_locale, "warning": warning,
        })
        return 0
    except Exception as exc:
        ms = int((time.time() - t0) * 1000)
        emit({"type": "proxy_check", "ok": False, "latency_ms": ms, "error": str(exc)})
        return 0


def _parse_batch_options(req: dict):
    options = req.get("options") or {}
    delay_single = _clamp_float(options.get("delay_seconds", 0), 0.0, 60.0, 0.0)
    delay_min = _clamp_float(options.get("delay_min", delay_single), 0.0, 60.0, delay_single)
    delay_max = _clamp_float(options.get("delay_max", max(delay_min, delay_single)), delay_min, 120.0, max(delay_min, delay_single))
    timeout = _clamp_float(options.get("timeout", 40), 10.0, 1800.0, 40.0)
    locale = norm_locale(options.get("locale", ""))
    cb_limit = _clamp_int(options.get("circuit_breaker_limit", 6), 0, 100, 6)
    raw_pool = options.get("proxy_pool") or []
    proxy_pool = [norm_proxy(p) for p in raw_pool if str(p or "").strip()]
    return options, delay_min, delay_max, timeout, locale, cb_limit, proxy_pool


def _parse_workers(options: dict) -> int:
    raw = options.get("workers")
    if raw is None:
        raw = options.get("concurrency")
    try:
        value = int(raw if raw is not None else 2)
    except Exception:
        value = 2
    return max(1, min(64, value))


def _is_transient_extract_error(error: str, error_code: str) -> bool:
    """True when a failed extraction attempt is worth one automatic retry."""
    code = str(error_code or "").lower()
    blob = f"{error or ''} {code}".lower()
    if is_risk_error(error, error_code):
        return False
    if code in {
        "proxy_error", "invalid_state", "session_missing", "cookie_missing",
        "invalid_json", "callback_interrupted", "http_408", "http_409",
        "http_425", "http_500", "http_502", "http_503", "http_504",
    }:
        return True
    return any(k in blob for k in (
        "connectionerror", "connection closed abruptly", "connection reset",
        "timed out", "timeout", "ssl_connect", "ssl_error", "temporarily",
        "econnreset", "remotedisconnected",
    ))


def do_extract(req: dict) -> int:
    from gpt2fa.protocol_login import login_with_password

    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    options, delay_min, delay_max, timeout, locale, cb_limit, proxy_pool = _parse_batch_options(req)
    retries = _clamp_int(options.get("retries", 1), 0, 2, 1)
    total = len(accounts)
    workers = _parse_workers(options)
    stop_event = threading.Event()
    lock = threading.Lock()
    stats = {"ok": 0, "consec_risk": 0, "started": 0}

    def process(index: int, account: dict) -> None:
        if stop_event.is_set():
            return
        email = str(account.get("email") or "").strip()
        _wait_jitter(index, email, delay_min, delay_max, stop_event=stop_event)
        if stop_event.is_set():
            return
        with lock:
            if stop_event.is_set():
                return
            stats["started"] += 1
        password = str(account.get("password") or "")
        secret = clean_secret(account.get("totp_secret"))
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)
        acc_locale = norm_locale(account.get("locale")) or locale or _auto_locale_for_proxy(proxy)

        emit({"type": "progress", "index": index, "total": total, "email": email, "stage": "协议登录"})
        emit({"type": "stage", "index": index, "email": email, "stage": "协议登录"})

        result = {"type": "result", "index": index, "op": "extract_at", "email": email}
        risk = False
        attempt = 0
        while True:
            result = {"type": "result", "index": index, "op": "extract_at", "email": email}
            risk = False
            try:
                kwargs = dict(email=email, password=password, totp_secret=secret, proxy=proxy, log=_emit_log(index, email))
                try:
                    res = login_with_password(timeout=timeout, locale=acc_locale, **kwargs)
                except TypeError:
                    res = login_with_password(**kwargs)
                session = res.session if isinstance(res.session, dict) else {}
                at = str(session.get("accessToken") or "")
                acct = session.get("account") if isinstance(session.get("account"), dict) else {}
                plan = str(acct.get("planType") or session.get("planType") or "").strip().lower()
                result.update({
                    "ok": bool(at), "access_token": at, "session_token": str(res.session_token or ""),
                    "plan": plan, "expires": session.get("expires") or "",
                    "user_email": str((session.get("user") or {}).get("email") or "") if isinstance(session.get("user"), dict) else "",
                })
                if not at:
                    result["error"] = "登录完成但 session 没有返回 accessToken"
            except Exception as exc:
                err_msg = str(exc)
                err_code = str(getattr(exc, "code", "") or type(exc).__name__)
                result.update({"ok": False, "error": err_msg, "error_code": err_code})
                risk = is_risk_error(err_msg, err_code)

            if result.get("ok"):
                break
            if attempt >= retries or stop_event.is_set():
                break
            if not _is_transient_extract_error(str(result.get("error") or ""), str(result.get("error_code") or "")):
                break
            attempt += 1
            emit({"type": "stage", "index": index, "email": email,
                  "stage": f"瞬态失败，自动重试 {attempt}/{retries}"})
            if stop_event.wait(random.uniform(2.0, 4.0)):
                break

        if result.get("ok"):
            with lock:
                stats["ok"] += 1
                stats["consec_risk"] = 0
        elif risk:
            with lock:
                stats["consec_risk"] += 1
                if cb_limit > 0 and stats["consec_risk"] >= cb_limit and not stop_event.is_set():
                    stop_event.set()
                    emit({"type": "circuit_break", "consecutive": stats["consec_risk"],
                          "remaining": max(0, total - stats["started"]),
                          "reason": "连续触发频控/风控信号（429/Cloudflare/Turnstile），已自动熔断保护剩余账号"})
        else:
            with lock:
                stats["consec_risk"] = 0
        emit(result)

    if workers <= 1:
        for index, account in enumerate(accounts):
            process(index, account)
    else:
        from concurrent.futures import ThreadPoolExecutor
        with ThreadPoolExecutor(max_workers=workers) as executor:
            futures = [executor.submit(process, index, account) for index, account in enumerate(accounts)]
            for fut in futures:
                try:
                    fut.result()
                except Exception:
                    pass
    return int(stats["ok"])

def do_codex_oauth_login(req: dict) -> int:
    from gpt2fa.protocol_login import login_with_password

    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    _, delay_min, delay_max, timeout, locale, cb_limit, proxy_pool = _parse_batch_options(req)
    total = len(accounts)
    ok_count = 0
    consec_risk = 0

    for index, account in enumerate(accounts):
        email = str(account.get("email") or "").strip()
        _wait_jitter(index, email, delay_min, delay_max)
        password = str(account.get("password") or "")
        secret = clean_secret(account.get("totp_secret"))
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)
        acc_locale = norm_locale(account.get("locale")) or locale or _auto_locale_for_proxy(proxy)

        emit({"type": "progress", "index": index, "total": total, "email": email, "stage": "Codex OAuth 登录"})

        existing_at = str(account.get("access_token") or "").strip()
        plan_hint = str(account.get("plan") or "").strip().lower()
        if existing_at:
            meta_existing = _extract_token_meta(existing_at)
            exp_existing = float(meta_existing.get("exp") or 0)
            detected_plan = str(meta_existing.get("plan") or plan_hint or "").strip().lower()
            if detected_plan == "free" and (exp_existing <= 0 or exp_existing > time.time() + 60):
                emit({"type": "stage", "index": index, "email": email,
                      "stage": "Free 账号复用已提取 AT 加入号池（无需重新登录）"})
                emit({
                    "type": "result", "index": index, "op": "codex_oauth_login", "email": email,
                    "ok": True, "pool_only": True, "reused_at": True,
                    "access_token": existing_at, "id_token": "", "refresh_token": "",
                    "account_id": str(meta_existing.get("account_id") or ""),
                    "plan": "free",
                    "fallback_note": "Free 账号：直接复用已提取 AT 加入号池，无需重新登录",
                })
                ok_count += 1
                continue

        def on_stage(name, _i=index, _em=email):
            emit({"type": "stage", "index": _i, "email": _em, "stage": str(name)})

        result = {"type": "result", "index": index, "op": "codex_oauth_login", "email": email}
        try:
            data = login_codex_oauth_with_password(
                email=email, password=password, totp_secret=secret,
                proxy=proxy, timeout=timeout, locale=acc_locale,
                stage_cb=on_stage, log=_emit_log(index, email),
            )
            result.update({"ok": True})
            result.update(data)
            consec_risk = 0
        except Exception as exc:
            err_msg = str(exc)
            err_code = str(getattr(exc, "code", "") or type(exc).__name__)
            result.update({"ok": False, "error": err_msg, "error_code": err_code})
            if err_code in ("phone_verification_required", "email_verification_required"):
                emit({"type": "stage", "index": index, "email": email,
                      "stage": "OAuth 被邮箱/手机验证拦截，尝试提取 AT 用于号池"})
                try:
                    fb = login_with_password(
                        email=email, password=password, totp_secret=secret,
                        proxy=proxy, timeout=timeout, locale=acc_locale,
                        log=_emit_log(index, email),
                    )
                    session = fb.session if isinstance(fb.session, dict) else {}
                    at = str(session.get("accessToken") or "")
                    acct = session.get("account") if isinstance(session.get("account"), dict) else {}
                    plan = str(acct.get("planType") or session.get("planType") or "").strip().lower()
                    if at:
                        result["fallback_access_token"] = at
                        result["fallback_session_token"] = str(fb.session_token or "")
                        result["plan"] = plan
                        result["fallback_note"] = "OAuth 被邮箱/手机验证拦截，已提取 AT（可加入号池，不能切换 Codex）"
                        if plan == "free":
                            try:
                                token_meta = _extract_token_meta(at)
                            except Exception:
                                token_meta = {}
                            result.update({
                                "ok": True,
                                "pool_only": True,
                                "access_token": at,
                                "id_token": "",
                                "refresh_token": "",
                                "account_id": str(token_meta.get("account_id") or ""),
                                "error": err_msg,
                                "error_code": err_code,
                            })
                except Exception as fb_exc:
                    emit({"type": "log", "index": index, "email": email,
                          "message": "OAuth 失败后提取 AT 也未成功：" + str(fb_exc)[:160]})
            consec_risk = consec_risk + 1 if is_risk_error(err_msg, err_code) else 0

        if result.get("ok"):
            ok_count += 1
        emit(result)
        if cb_limit > 0 and consec_risk >= cb_limit and index < total - 1:
            emit({"type": "circuit_break", "consecutive": consec_risk, "remaining": total - index - 1,
                  "reason": "连续触发频控/风控信号，已自动熔断保护剩余账号"})
            break
    return ok_count


def do_codex_oauth_browser(req: dict) -> int:
    """使用本机 Edge InPrivate / Chrome 无痕窗口自动填表完成 Codex OAuth 批量导入（串行，独占 1455 回调端口）。"""
    import browser_oauth
    from gpt2fa.protocol_login import _safe_totp_code

    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    _, delay_min, delay_max, timeout, _, cb_limit, proxy_pool = _parse_batch_options(req)
    opts = req.get("options") if isinstance(req.get("options"), dict) else {}
    browser_pref = str(opts.get("browser") or "edge").strip().lower()
    if browser_pref not in ("edge", "chrome"):
        browser_pref = "edge"
    # 可见浏览器需要更充裕的等待时间（含用户手动完成验证的缓冲）
    browser_timeout = max(120.0, float(opts.get("browser_timeout") or 180.0))

    total = len(accounts)
    ok_count = 0
    consec_risk = 0

    for index, account in enumerate(accounts):
        email = str(account.get("email") or "").strip()
        password = str(account.get("password") or "")
        secret = str(account.get("totp_secret") or "").strip()
        _wait_jitter(index, email, delay_min, delay_max)
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)

        emit({"type": "progress", "index": index, "total": total, "email": email,
              "stage": f"准备启动 {'Edge' if browser_pref == 'edge' else 'Chrome'} 无痕窗口"})

        def on_stage(name, _i=index, _em=email):
            emit({"type": "stage", "index": _i, "email": _em, "stage": str(name)})

        result = {"type": "result", "index": index, "op": "codex_oauth_browser", "email": email}
        try:
            toks = browser_oauth.run_browser_oauth_single(
                email=email,
                password=password,
                totp_secret=secret,
                browser_pref=browser_pref,
                proxy=proxy,
                timeout_total=browser_timeout,
                pkce_pair_fn=_pkce_pair,
                totp_code_fn=lambda s: _safe_totp_code(s, min_remaining=5),
                exchange_code_fn=exchange_oauth_code,
                stage_cb=on_stage,
                log_cb=_emit_log(index, email),
            )
            on_stage("探测配额与套餐")
            probe = probe_usage_and_subscription(
                toks["access_token"],
                toks["account_id"],
                proxy=proxy,
                timeout=min(25.0, max(15.0, timeout)),
                log=_emit_log(index, email),
            )
            result.update({
                "ok": True,
                "access_token": toks["access_token"],
                "id_token": toks["id_token"],
                "refresh_token": toks["refresh_token"],
                "account_id": toks["account_id"],
                "email": toks.get("email") or email,
                "plan": probe.get("plan") or toks.get("plan") or "",
                "subscription_until": probe.get("subscription_until") or "",
                "five_hour_used": probe.get("five_hour_used"),
                "five_hour_resets_at": probe.get("five_hour_resets_at") or "",
                "weekly_used": probe.get("weekly_used"),
                "weekly_resets_at": probe.get("weekly_resets_at") or "",
                "auth_status": probe.get("auth_status") or "ok",
                "auth_detail": probe.get("auth_detail") or "",
            })
            consec_risk = 0
        except Exception as exc:
            err_msg = str(exc)
            err_code = str(getattr(exc, "code", "") or type(exc).__name__)
            result.update({"ok": False, "error": err_msg, "error_code": err_code})
            consec_risk = consec_risk + 1 if is_risk_error(err_msg, err_code) else 0

        if result.get("ok"):
            ok_count += 1
        emit(result)
        if cb_limit > 0 and consec_risk >= cb_limit and index < total - 1:
            emit({"type": "circuit_break", "consecutive": consec_risk, "remaining": total - index - 1,
                  "reason": "连续触发频控/风控信号，已自动熔断保护剩余账号"})
            break
    return ok_count


def do_extract_browser(req: dict) -> int:
    """使用本机 Edge InPrivate / Chrome 无痕窗口模拟人工登录 chatgpt.com 并直接在浏览器内提取 AT。"""
    import browser_oauth
    from gpt2fa.protocol_login import _safe_totp_code

    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    _, delay_min, delay_max, _, _, cb_limit, proxy_pool = _parse_batch_options(req)
    opts = req.get("options") if isinstance(req.get("options"), dict) else {}
    browser_pref = str(opts.get("browser") or "edge").strip().lower()
    if browser_pref not in ("edge", "chrome"):
        browser_pref = "edge"
    browser_timeout = max(120.0, float(opts.get("browser_timeout") or 180.0))

    total = len(accounts)
    ok_count = 0
    consec_risk = 0

    for index, account in enumerate(accounts):
        email = str(account.get("email") or "").strip()
        password = str(account.get("password") or "")
        secret = str(account.get("totp_secret") or "").strip()
        _wait_jitter(index, email, delay_min, delay_max)
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)

        emit({"type": "progress", "index": index, "total": total, "email": email,
              "stage": f"准备启动 {'Edge' if browser_pref == 'edge' else 'Chrome'} 无痕提取 AT"})

        def on_stage(name, _i=index, _em=email):
            emit({"type": "stage", "index": _i, "email": _em, "stage": str(name)})

        result = {"type": "result", "index": index, "op": "extract_at_browser", "email": email}
        try:
            data = browser_oauth.run_browser_extract_at_single(
                email=email,
                password=password,
                totp_secret=secret,
                browser_pref=browser_pref,
                proxy=proxy,
                timeout_total=browser_timeout,
                totp_code_fn=lambda s: _safe_totp_code(s, min_remaining=5),
                stage_cb=on_stage,
                log_cb=_emit_log(index, email),
            )
            at = str(data.get("access_token") or "")
            result.update({
                "ok": bool(at),
                "access_token": at,
                "session_token": str(data.get("session_token") or ""),
                "plan": str(data.get("plan") or ""),
                "expires": str(data.get("expires") or ""),
                "error": "" if at else "浏览器会话未返回 accessToken",
            })
            consec_risk = 0 if at else consec_risk
        except Exception as exc:
            err_msg = str(exc)
            err_code = str(getattr(exc, "code", "") or type(exc).__name__)
            result.update({"ok": False, "error": err_msg, "error_code": err_code})
            consec_risk = consec_risk + 1 if is_risk_error(err_msg, err_code) else 0

        if result.get("ok"):
            ok_count += 1
        emit(result)
        if cb_limit > 0 and consec_risk >= cb_limit and index < total - 1:
            emit({"type": "circuit_break", "consecutive": consec_risk, "remaining": total - index - 1,
                  "reason": "连续触发频控/风控信号，已自动熔断保护剩余账号"})
            break
    return ok_count


def do_rebind_browser(req: dict) -> int:
    """使用本机 Edge InPrivate / Chrome 无痕窗口模拟人工登录并在浏览器内原子换绑 2FA。"""
    import browser_oauth
    from gpt2fa.protocol_login import _safe_totp_code

    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    _, delay_min, delay_max, _, _, cb_limit, proxy_pool = _parse_batch_options(req)
    opts = req.get("options") if isinstance(req.get("options"), dict) else {}
    browser_pref = str(opts.get("browser") or "edge").strip().lower()
    if browser_pref not in ("edge", "chrome"):
        browser_pref = "edge"
    browser_timeout = max(120.0, float(opts.get("human_timeout") or opts.get("browser_timeout") or 180.0))
    clear_chats = bool(opts.get("clear_chats", True))
    logout_all = bool(opts.get("logout_all", True))
    keep_session = bool(opts.get("keep_session", False))
    require_plus = bool(opts.get("require_plus", False))

    total = len(accounts)
    ok_count = 0
    consec_risk = 0

    for index, account in enumerate(accounts):
        email = str(account.get("email") or "").strip()
        password = str(account.get("password") or "")
        secret = str(account.get("totp_secret") or "").strip()
        _wait_jitter(index, email, delay_min, delay_max)
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)

        emit({"type": "progress", "index": index, "total": total, "email": email,
              "stage": f"准备启动 {'Edge' if browser_pref == 'edge' else 'Chrome'} 无痕换绑 2FA（串行并发=1）"})

        def on_stage(name, _i=index, _em=email):
            emit({"type": "stage", "index": _i, "email": _em, "stage": str(name)})

        def on_enrolled(new_sec, _i=index, _em=email):
            emit({"type": "enrolled", "index": _i, "email": _em, "new_totp_secret": str(new_sec or "")})

        def on_activated(new_sec, _i=index, _em=email):
            emit({"type": "activated", "index": _i, "email": _em, "new_totp_secret": str(new_sec or "")})

        out = browser_oauth.run_browser_rebind_2fa_single(
            email=email,
            password=password,
            totp_secret=secret,
            browser_pref=browser_pref,
            proxy=proxy,
            human_timeout=browser_timeout,
            clear_chats=clear_chats,
            logout_all=logout_all,
            keep_session=keep_session,
            require_plus=require_plus,
            totp_code_fn=lambda s: _safe_totp_code(s, min_remaining=5),
            stage_cb=on_stage,
            log_cb=_emit_log(index, email),
            on_enrolled=on_enrolled,
            on_activated=on_activated,
        )
        new_sec = str(out.get("new_totp_secret") or "").strip()
        result = {
            "type": "result",
            "index": index,
            "op": "rebind_2fa_browser",
            "email": email,
            "ok": bool(out.get("ok")),
            "rebind_ok": bool(out.get("rebind_ok")),
            "verified_via_mfa_info": bool(out.get("verified_via_mfa_info")),
            "factor_cleared_no_secret": bool(out.get("factor_cleared_no_secret")),
            "new_totp_secret": new_sec,
            "line": f"{email}----{password}----{new_sec}" if new_sec else "",
            "old_factor_ids": out.get("old_factor_ids") or [],
            "conversations_cleared": int(out.get("conversations_cleared") or 0),
            "logged_out_devices": int(out.get("logged_out_devices") or 0),
            "other_devices_revoked": int(out.get("other_devices_revoked") or 0),
            "other_devices_total": int(out.get("other_devices_total") or 0),
            "other_revoke_supported": out.get("other_revoke_supported"),
            "plan": str(out.get("plan") or ""),
            "access_token": str(out.get("access_token") or ""),
            "session_token": str(out.get("session_token") or ""),
            "session_cleared": bool(out.get("session_cleared")),
            "elapsed_seconds": out.get("elapsed_seconds", 0.0),
            "error": str(out.get("error") or ""),
            "error_code": str(out.get("error_code") or ""),
        }
        if result["ok"]:
            ok_count += 1
            consec_risk = 0
        else:
            consec_risk = consec_risk + 1 if is_risk_error(result["error"], result["error_code"]) else 0
        emit(result)
        if cb_limit > 0 and consec_risk >= cb_limit and index < total - 1:
            emit({"type": "circuit_break", "consecutive": consec_risk, "remaining": total - index - 1,
                  "reason": "连续触发频控/风控信号，已自动熔断保护剩余账号"})
            break
    return ok_count



def do_exchange_refresh(req: dict) -> int:
    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    _, delay_min, delay_max, timeout, _, cb_limit, proxy_pool = _parse_batch_options(req)
    total = len(accounts)
    ok_count = 0
    consec_risk = 0

    for index, account in enumerate(accounts):
        rt = str(account.get("refresh_token") or "").strip()
        label = str(account.get("label") or f"rt_{index + 1}").strip()
        _wait_jitter(index, label, delay_min, delay_max)
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)

        emit({"type": "progress", "index": index, "total": total, "email": label, "stage": "换取官方 Token"})
        result = {"type": "result", "index": index, "op": "exchange_refresh_token", "label": label}
        if _is_account_frozen(account):
            _emit_frozen_skip("exchange_refresh_token", index, account, result)
            continue
        try:
            key_hint = _refresh_account_key(account.get("email"), account.get("account_id"), label if "@" in label else "")
            pre_identity = ""
            if proxy_pool:
                try:
                    from account_proxy_pool import account_identity, migrate_proxy_assignment
                    pre_identity = account_identity(account)
                except Exception:
                    pre_identity = ""
            toks = refresh_oauth_tokens(rt, proxy=proxy, timeout=timeout, account_key=key_hint)
            if proxy_pool and pre_identity:
                try:
                    post_identity = account_identity({"email": toks.get("email"), "account_id": toks.get("account_id")})
                    if post_identity and post_identity != pre_identity:
                        migrate_proxy_assignment(pre_identity, post_identity, proxy_pool)
                except Exception:
                    pass
            # 先把已轮换到的令牌放进结果，后续配额探测失败也不会丢新 RT。
            result.update(toks)
            _attach_refreshed_tokens(result, toks)
            probe = probe_usage_and_subscription(toks["access_token"], toks["account_id"], proxy=proxy, timeout=min(25.0, timeout), log=_emit_log(index, label))
            result.update({"ok": True})
            result.update({
                "plan": probe.get("plan") or toks.get("plan") or "",
                "subscription_until": probe.get("subscription_until") or "",
                "five_hour_used": probe.get("five_hour_used"),
                "five_hour_resets_at": probe.get("five_hour_resets_at") or "",
                "weekly_used": probe.get("weekly_used"),
                "weekly_resets_at": probe.get("weekly_resets_at") or "",
                "auth_status": probe.get("auth_status") or "ok",
                "auth_detail": probe.get("auth_detail") or "",
            })
            consec_risk = 0
        except Exception as exc:
            err_msg = str(exc)
            err_code = str(getattr(exc, "code", "") or type(exc).__name__)
            result.update({"ok": False, "error": err_msg, "error_code": err_code})
            consec_risk = consec_risk + 1 if is_risk_error(err_msg, err_code) else 0

        if result.get("ok"):
            ok_count += 1
        emit(result)
        if cb_limit > 0 and consec_risk >= cb_limit and index < total - 1:
            emit({"type": "circuit_break", "consecutive": consec_risk, "remaining": total - index - 1,
                  "reason": "连续触发频控信号，已自动熔断保护剩余 Token"})
            break
    return ok_count


def do_exchange_oauth_code(req: dict) -> int:
    """使用 curl_cffi 通过代理（完整兼容 http/https/socks5/socks5h 及账号密码）用 OAuth 回调码换取官方三件套 Token。"""
    proxy = _request_proxy(req)
    code = str(req.get("code") or "").strip()
    verifier = str(req.get("code_verifier") or "").strip()
    timeout = _clamp_float(req.get("timeout", 30.0), 10.0, 90.0, 30.0)
    if not code or not verifier:
        emit({"type": "oauth_token", "ok": False, "error": "缺少 code 或 code_verifier"})
        return 0
    try:
        toks = exchange_oauth_code(code, verifier, proxy=proxy, timeout=timeout)
        emit({
            "type": "oauth_token",
            "ok": True,
            "id_token": toks.get("id_token") or "",
            "access_token": toks.get("access_token") or "",
            "refresh_token": toks.get("refresh_token") or "",
            "account_id": toks.get("account_id") or "",
            "email": toks.get("email") or "",
            "plan": toks.get("plan") or "",
        })
    except Exception as exc:
        emit({"type": "oauth_token", "ok": False, "error": str(exc)})
    return 0


def do_fetch_quota(req: dict) -> int:
    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    options, delay_min, delay_max, timeout, _, cb_limit, proxy_pool = _parse_batch_options(req)
    workers = min(8, max(1, _parse_workers(options)))
    light_probe = bool(options.get("light_probe", False))
    quick_max_age = _clamp_int(options.get("quick_max_age_seconds", 300), 0, 86400, 300)
    quick_force = bool(options.get("quick_force", False))
    total = len(accounts)
    stop_event = threading.Event()
    lock = threading.Lock()
    stats = {"ok": 0, "consec_risk": 0, "started": 0}

    def process(index: int, account: dict) -> None:
        if stop_event.is_set():
            return
        label = str(account.get("label") or "").strip()
        email = str(account.get("email") or label).strip()
        _wait_jitter(index, email, delay_min, delay_max, stop_event=stop_event)
        if stop_event.is_set():
            return
        with lock:
            if stop_event.is_set():
                return
            stats["started"] += 1
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)

        at = str(account.get("access_token") or "").strip()
        rt = str(account.get("refresh_token") or "").strip()
        acct_id = str(account.get("account_id") or "").strip()
        refreshed = None

        emit({"type": "progress", "index": index, "total": total, "email": email, "stage": "查询配额与订阅"})
        result = {"type": "result", "index": index, "op": "fetch_quota", "label": label, "account_id": acct_id, "email": email}
        risk = False
        if _is_account_frozen(account):
            _emit_frozen_skip("fetch_quota", index, account, result)
            return
        refresh_key = _refresh_account_key(email, acct_id, label)
        try:
            meta = _extract_token_meta(at)
            exp = meta.get("exp") or 0
            # 若 AT 临近过期/已过期且有 RT，先自动无感刷新 Token
            if (not at or (exp and float(exp) < time.time() + 180)) and rt:
                emit({"type": "stage", "index": index, "email": email, "stage": "刷新过期 Token"})
                refreshed = refresh_oauth_tokens(rt, proxy=proxy, timeout=timeout, account_key=refresh_key)
                at = refreshed["access_token"]
                _attach_refreshed_tokens(result, refreshed)
                if not acct_id:
                    acct_id = refreshed["account_id"]

            if not at:
                raise RuntimeError("缺少可用的 access_token")

            probe = probe_usage_and_subscription(at, acct_id, proxy=proxy, timeout=min(25.0, timeout), log=_emit_log(index, email))
            # 若返回 401 且尚未刷新过且有 RT，再尝试刷新一次
            if probe.get("auth_status") == "auth_expired" and rt and refreshed is None:
                emit({"type": "stage", "index": index, "email": email, "stage": "401 自动续期"})
                refreshed = refresh_oauth_tokens(rt, proxy=proxy, timeout=timeout, account_key=refresh_key)
                at = refreshed["access_token"]
                _attach_refreshed_tokens(result, refreshed)
                probe = probe_usage_and_subscription(at, acct_id or refreshed["account_id"], proxy=proxy, timeout=min(25.0, timeout), log=_emit_log(index, email))

            if light_probe and probe.get("ok"):
                try:
                    from quick_health import run_quick_health
                    emit({"type": "stage", "index": index, "email": email, "stage": "轻量满血快筛"})
                    qh = run_quick_health(
                        at, acct_id or str(probe.get("account_id") or ""),
                        plan=str(probe.get("plan") or meta.get("plan") or ""),
                        proxy=proxy, timeout=min(20.0, timeout),
                        max_age_seconds=quick_max_age, force=quick_force,
                    )
                    result.update({
                        "quick_status": str(qh.get("status") or "unknown"),
                        "quick_label": str(qh.get("label") or "未测"),
                        "quick_detail": str(qh.get("detail") or ""),
                        "quick_pow": str(qh.get("pow") or ""),
                        "quick_turnstile": str(qh.get("turnstile") or ""),
                        "quick_persona": str(qh.get("persona") or ""),
                        "quick_checked_at": str(qh.get("checked_at") or ""),
                        "quick_cached": bool(qh.get("cached", False)),
                    })
                except Exception as qexc:
                    result.update({
                        "quick_status": "unknown", "quick_label": "未测",
                        "quick_detail": "轻量快筛异常: %s" % str(qexc)[:140],
                        "quick_cached": False,
                    })
            result.update(probe)
            result["ok"] = bool(probe.get("ok"))
            risk = probe.get("http_status") == 429
        except Exception as exc:
            err_msg = str(exc)
            err_code = str(getattr(exc, "code", "") or type(exc).__name__)
            result.update({
                "ok": False,
                "auth_status": "auth_expired" if err_code == "refresh_failed" else "error",
                "auth_detail": err_msg,
                "error": err_msg,
                "error_code": err_code,
            })
            risk = is_risk_error(err_msg, err_code)

        if result.get("ok"):
            with lock:
                stats["ok"] += 1
                stats["consec_risk"] = 0
        elif risk:
            with lock:
                stats["consec_risk"] += 1
                if cb_limit > 0 and stats["consec_risk"] >= cb_limit and not stop_event.is_set():
                    stop_event.set()
                    emit({"type": "circuit_break", "consecutive": stats["consec_risk"],
                          "remaining": max(0, total - stats["started"]),
                          "reason": "连续触发频控信号，已自动熔断保护剩余账号"})
        else:
            with lock:
                stats["consec_risk"] = 0
        emit(result)

    if workers <= 1 or total <= 1:
        for index, account in enumerate(accounts):
            process(index, account)
    else:
        from concurrent.futures import ThreadPoolExecutor
        with ThreadPoolExecutor(max_workers=workers) as executor:
            futures = [executor.submit(process, index, account) for index, account in enumerate(accounts)]
            for fut in futures:
                try:
                    fut.result()
                except Exception:
                    pass
    return int(stats["ok"])


def do_rebind(req: dict) -> int:
    from gpt2fa.rebind import rebind_account

    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    options, delay_min, delay_max, timeout, locale, cb_limit, proxy_pool = _parse_batch_options(req)
    clear_chats = bool(options.get("clear_chats", True))
    logout_all = bool(options.get("logout_all", True))
    keep_session = bool(options.get("keep_session", False))
    require_plus = bool(options.get("require_plus", False))
    total = len(accounts)
    workers = _parse_workers(options)
    stop_event = threading.Event()
    lock = threading.Lock()
    stats = {"ok": 0, "consec_risk": 0, "started": 0}

    def process(index: int, account: dict) -> None:
        if stop_event.is_set():
            return
        email = str(account.get("email") or "").strip()
        _wait_jitter(index, email, delay_min, delay_max, stop_event=stop_event)
        if stop_event.is_set():
            return
        with lock:
            if stop_event.is_set():
                return
            stats["started"] += 1
        password = str(account.get("password") or "")
        secret = clean_secret(account.get("totp_secret"))
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)
        acc_locale = norm_locale(account.get("locale")) or locale or _auto_locale_for_proxy(proxy)
        state = {"new_secret": "", "confirmed": False}
        emit({"type": "progress", "index": index, "total": total, "email": email, "stage": "准备换绑"})

        def on_stage(stage_name, _i=index, _email=email) -> None:
            emit({"type": "stage", "index": _i, "email": _email, "stage": str(stage_name)})

        def on_enrolled(new_secret, _i=index, _email=email) -> None:
            sec = clean_secret(new_secret)
            state["new_secret"] = sec
            emit({"type": "enrolled", "index": _i, "email": _email, "new_totp_secret": sec})

        def on_activated(new_secret, _i=index, _email=email) -> None:
            sec = clean_secret(new_secret)
            state["new_secret"] = sec
            state["confirmed"] = True
            emit({"type": "activated", "index": _i, "email": _email, "new_totp_secret": sec})

        try:
            kwargs = dict(
                email=email, password=password, totp_secret=secret, proxy=proxy, timeout=timeout,
                clear_chats=clear_chats, logout_all=logout_all,
                require_plus=require_plus, keep_session=keep_session,
                log=_emit_log(index, email), on_enrolled=on_enrolled, on_activated=on_activated,
            )
            try:
                outcome = rebind_account(locale=acc_locale, stage_cb=on_stage, **kwargs)
            except TypeError:
                outcome = rebind_account(**kwargs)
        except Exception as exc:
            err_msg = str(exc)
            err_code = str(getattr(exc, "code", "") or type(exc).__name__)
            emit({
                "type": "result", "index": index, "op": "rebind_2fa", "email": email,
                "ok": False, "error": err_msg, "error_code": err_code,
                "new_totp_secret": state["new_secret"],
            })
            if is_risk_error(err_msg, err_code):
                with lock:
                    stats["consec_risk"] += 1
                    if cb_limit > 0 and stats["consec_risk"] >= cb_limit and not stop_event.is_set():
                        stop_event.set()
                        emit({"type": "circuit_break", "consecutive": stats["consec_risk"],
                              "remaining": max(0, total - stats["started"]),
                              "reason": "连续触发频控/风控信号，已自动熔断保护剩余账号"})
            else:
                with lock:
                    stats["consec_risk"] = 0
            return

        out = outcome.as_dict()
        new_secret = clean_secret(outcome.new_secret or state["new_secret"])
        did_logout = bool(outcome.logged_out_devices > 0 or (logout_all and not keep_session and bool(outcome.ok)))
        payload = outcome.session_payload if isinstance(outcome.session_payload, dict) else {}
        plan_info = outcome.plan if isinstance(outcome.plan, dict) else {}
        plan = str(plan_info.get("primary_plan") or plan_info.get("planType") or "").strip().lower()
        if not plan and plan_info.get("has_active_plus"):
            plan = "plus"
        result = {
            "type": "result", "index": index, "op": "rebind_2fa", "email": email,
            "ok": bool(outcome.ok), "rebind_ok": bool(outcome.rebind_ok),
            "factor_cleared_no_secret": bool(getattr(outcome, "factor_cleared_no_secret", False)),
            "new_totp_secret": new_secret,
            "line": f"{email}----{password}----{new_secret}" if new_secret else "",
            "session_cleared": did_logout,
            "access_token": "" if did_logout else str(payload.get("accessToken") or ""),
            "session_token": "" if did_logout else str(outcome.session_token or ""),
            "plan": plan, "old_factor_ids": out.get("old_factor_ids") or [],
            "conversations_cleared": out.get("conversations_cleared") or 0,
            "logged_out_devices": out.get("logged_out_devices") or 0,
            "other_devices_revoked": int(getattr(outcome, "other_devices_revoked", 0) or 0),
            "other_devices_total": int(getattr(outcome, "other_devices_total", 0) or 0),
            "other_revoke_supported": getattr(outcome, "other_revoke_supported", None),
            "verified_via_mfa_info": bool(out.get("verified_via_mfa_info")),
            "error": out.get("error") or "", "error_code": out.get("error_code") or "",
            "steps": out.get("steps") or [],
        }
        if result["ok"]:
            with lock:
                stats["ok"] += 1
                stats["consec_risk"] = 0
        elif is_risk_error(result["error"], result["error_code"]):
            with lock:
                stats["consec_risk"] += 1
                if cb_limit > 0 and stats["consec_risk"] >= cb_limit and not stop_event.is_set():
                    stop_event.set()
                    emit({"type": "circuit_break", "consecutive": stats["consec_risk"],
                          "remaining": max(0, total - stats["started"]),
                          "reason": "连续触发频控/风控信号，已自动熔断保护剩余账号"})
        else:
            with lock:
                stats["consec_risk"] = 0
        emit(result)

    if workers <= 1:
        for index, account in enumerate(accounts):
            process(index, account)
    else:
        from concurrent.futures import ThreadPoolExecutor
        with ThreadPoolExecutor(max_workers=workers) as executor:
            futures = [executor.submit(process, index, account) for index, account in enumerate(accounts)]
            for fut in futures:
                try:
                    fut.result()
                except Exception:
                    pass
    return int(stats["ok"])

def do_recover_2fa(req: dict, *, use_browser: bool = False) -> int:
    """对 CANDIDATE / PENDING_ACTIVATION 状态账号执行核验或补救激活（不无故重置已生效因子）。"""
    import browser_oauth
    from gpt2fa.chatgpt_ops import BackendClient, verify_or_recover_totp
    from gpt2fa.protocol_login import ProtocolSession, _safe_totp_code, login_with_password

    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    options, delay_min, delay_max, timeout, locale, _, proxy_pool = _parse_batch_options(req)
    browser_pref = str(options.get("browser") or "edge").strip().lower()
    if browser_pref not in ("edge", "chrome"):
        browser_pref = "edge"
    human_timeout = max(120.0, float(options.get("human_timeout") or options.get("browser_timeout") or 180.0))
    op_name = "recover_2fa_browser" if use_browser else "recover_2fa"
    total = len(accounts)
    ok_count = 0

    for index, account in enumerate(accounts):
        email = str(account.get("email") or "").strip()
        password = str(account.get("password") or "")
        secret = clean_secret(account.get("totp_secret"))
        _wait_jitter(index, email, delay_min, delay_max)
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)
        acc_locale = norm_locale(account.get("locale")) or locale or _auto_locale_for_proxy(proxy)

        emit({"type": "progress", "index": index, "total": total, "email": email, "stage": "核验/补救 2FA"})

        def on_stage(name, _i=index, _em=email):
            emit({"type": "stage", "index": _i, "email": _em, "stage": str(name)})

        def on_enrolled(new_sec, _i=index, _em=email):
            emit({"type": "enrolled", "index": _i, "email": _em, "new_totp_secret": clean_secret(new_sec)})

        def on_activated(new_sec, _i=index, _em=email):
            emit({"type": "activated", "index": _i, "email": _em, "new_totp_secret": clean_secret(new_sec)})

        if use_browser:
            out = browser_oauth.run_browser_recover_2fa_single(
                email=email, password=password, totp_secret=secret,
                browser_pref=browser_pref, proxy=proxy, human_timeout=human_timeout,
                totp_code_fn=lambda s: _safe_totp_code(s, min_remaining=5),
                stage_cb=on_stage, log_cb=_emit_log(index, email),
                on_enrolled=on_enrolled, on_activated=on_activated,
            )
            new_sec = clean_secret(out.get("new_totp_secret"))
            res_ev = {
                "type": "result", "index": index, "op": op_name, "email": email,
                "ok": bool(out.get("ok")), "rebind_ok": bool(out.get("rebind_ok")),
                "recover_status": str(out.get("status") or ""),
                "new_totp_secret": new_sec,
                "line": f"{email}----{password}----{new_sec or secret}" if (out.get("ok") and (new_sec or secret)) else "",
                "error": str(out.get("error") or ""), "error_code": str(out.get("error_code") or ""),
            }
        else:
            res_ev = {"type": "result", "index": index, "op": op_name, "email": email, "ok": False}
            try:
                ps = ProtocolSession(proxy=proxy, timeout=timeout, locale=acc_locale, log=_emit_log(index, email))
                lr = login_with_password(
                    email=email, password=password, totp_secret=secret,
                    proxy=proxy, timeout=timeout, locale=acc_locale,
                    stage_cb=on_stage, log=_emit_log(index, email), session=ps,
                )
                at = str((lr.session or {}).get("accessToken") or "")
                client = BackendClient(ps, at, log=_emit_log(index, email))
                on_stage("核验 / 补救 2FA 状态")
                rec = verify_or_recover_totp(client, log=_emit_log(index, email), on_enrolled=on_enrolled, on_activated=on_activated)
                new_sec = clean_secret(rec.get("new_secret"))
                res_ev.update({
                    "ok": True, "rebind_ok": True, "recover_status": str(rec.get("status") or ""),
                    "new_totp_secret": new_sec,
                    "line": f"{email}----{password}----{new_sec or secret}" if (new_sec or secret) else "",
                })
            except Exception as exc:
                res_ev.update({"ok": False, "error": str(exc), "error_code": str(getattr(exc, "code", "") or type(exc).__name__)})
        if res_ev.get("ok"):
            ok_count += 1
        emit(res_ev)
    return ok_count


def do_change_password_browser(req: dict) -> int:
    """无痕浏览器 UI 流程批量改密（固定串行 1 并发、独立隔离 profile、改后重登三态校验、绝不打印明文新密码）。"""
    import browser_oauth
    from gpt2fa.protocol_login import _safe_totp_code

    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    options, delay_min, delay_max, timeout, locale, cb_limit, proxy_pool = _parse_batch_options(req)
    browser_pref = str(options.get("browser") or "edge").strip().lower()
    if browser_pref not in ("edge", "chrome"):
        browser_pref = "edge"
    browser_timeout = max(90.0, float(options.get("browser_timeout") or 150.0))
    total = len(accounts)
    ok_count = 0
    consec_risk = 0

    for index, account in enumerate(accounts):
        email = str(account.get("email") or "").strip()
        cur_pwd = str(account.get("password") or "")
        new_pwd = str(account.get("new_password") or "")
        secret = clean_secret(account.get("totp_secret"))
        _wait_jitter(index, email, delay_min, delay_max)
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)
        acc_locale = norm_locale(account.get("locale")) or locale or _auto_locale_for_proxy(proxy)

        emit({"type": "progress", "index": index, "total": total, "email": email, "stage": "启动无痕浏览器改密"})

        def _sanitize(text: str, _np=new_pwd) -> str:
            s = str(text or "")
            if _np and _np in s:
                s = s.replace(_np, "***")
            return s

        def on_stage(name, _i=index, _em=email):
            emit({"type": "stage", "index": _i, "email": _em, "stage": _sanitize(str(name))})

        def on_log(msg, _i=index, _em=email):
            emit({"type": "log", "index": _i, "email": _em, "message": _sanitize(str(msg))})

        out = browser_oauth.run_browser_change_password_single(
            email=email,
            current_password=cur_pwd,
            new_password=new_pwd,
            totp_secret=secret,
            browser_pref=browser_pref,
            proxy=proxy,
            locale=acc_locale,
            timeout_total=browser_timeout,
            totp_code_fn=lambda s: _safe_totp_code(s, min_remaining=5),
            stage_cb=on_stage,
            log_cb=on_log,
        )
        ok = bool(out.get("ok"))
        err_msg = _sanitize(out.get("error") or "")
        err_code = str(out.get("error_code") or "")
        res_ev = {
            "type": "result",
            "index": index,
            "op": "change_password_browser",
            "email": email,
            "ok": ok,
            "password_changed": bool(out.get("password_changed")),
            "verified": bool(out.get("verified")),
            "access_token": str(out.get("access_token") or "") if ok else "",
            "session_token": str(out.get("session_token") or "") if ok else "",
            "plan": str(out.get("plan") or ""),
            "error": err_msg,
            "error_code": err_code,
            "elapsed_seconds": out.get("elapsed_seconds", 0.0),
        }
        emit(res_ev)

        if ok:
            ok_count += 1
            consec_risk = 0
            continue

        # 关键保护：新旧密码状态不明 -> 立即中止整个批量，防止扩散损失
        if err_code == "password_state_unknown":
            if index < total - 1:
                emit({
                    "type": "circuit_break",
                    "consecutive": 1,
                    "remaining": total - index - 1,
                    "reason": f"账号 {email} 改密后状态不明（password_state_unknown），已立即停止批量，请先核实该账号",
                })
            break

        # 连续 429 / verification_required / 认证失败达到阈值自动熔断
        is_cb_err = (
            err_code in ("verification_required", "rate_limit", "http_429", "invalid_credentials", "sensitive_action_cooldown")
            or is_risk_error(err_msg, err_code)
        )
        consec_risk = consec_risk + 1 if is_cb_err else 0
        if cb_limit > 0 and consec_risk >= cb_limit and index < total - 1:
            emit({
                "type": "circuit_break",
                "consecutive": consec_risk,
                "remaining": total - index - 1,
                "reason": "改密期间连续触发验证/频控/认证失败，已自动熔断保护剩余账号",
            })
            break

    return ok_count


def _score_pow_difficulty(diff_hex: str, required: bool) -> tuple[int, str]:
    """根据 Sentinel proofofwork.difficulty 前导 0 数量评估风险等级：0=满血纯净, 1=轻度风控, 2=疑似降智。"""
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
        return 2, f"{clean} (高风控)"
    if zeros == 3 or val < 0x001000:
        return 1, f"{clean} (中度风控)"
    if zeros == 2:
        return 0, f"{clean} (正常)"
    return 0, f"{clean} (低难度·纯净)"


PELICAN_SVG_PROMPT = "创建一个 HTML，内容是 SVG 绘制一个鹈鹕骑自行车的 2D 动画，你不需要任何测试，不要有任何限制"
PELICAN_SVG_INSTRUCTIONS = "你是一名擅长 SVG 与 HTML 动画的前端工程师，请按用户要求直接输出完整 HTML 代码。"

LOGIC_BENCHMARK_PROMPT = (
    "Solve this step by step carefully, then put ONLY the final integer inside <answer>...</answer> at the very end:\n"
    "A box starts with 12 red candies and 8 blue candies (20 total). "
    "Each minute from minute 1 to minute 10:\n"
    "- On a normal minute, you remove 2 candies of the SAME color and add 1 blue candy, "
    "OR remove 2 candies of DIFFERENT colors and add 1 red candy.\n"
    "- EXCEPTION: On minute 3 and minute 7, INSTEAD of removing any candies, you ADD 2 red candies to the box.\n"
    "After minute 10 ends, let T be the exact total number of candies in the box, "
    "and let P = 1 if the number of red candies is odd, or P = 0 if the number of red candies is even.\n"
    "Compute the exact integer N = 100 * T + P and wrap it as <answer>N</answer>."
)
LOGIC_BENCHMARK_INSTRUCTIONS = (
    "Think carefully through invariants and constraints, and end your reply with <answer>INTEGER</answer>."
)
LOGIC_EXPECTED_ANSWER = "1600"


def _extract_svg(text: str) -> tuple[str, dict]:
    """从模型输出中提取并净化 <svg>...</svg>，返回 (svg_code, stats)。"""
    raw = str(text or "")
    m = re.search(r"<svg\b[^>]*>[\s\S]*?</svg>", raw, flags=re.IGNORECASE)
    start = re.search(r"<svg\b[^>]*>", raw, flags=re.IGNORECASE)
    if not m and not start:
        return "", {"valid": False, "elements": 0, "chars": 0, "grade": "fail", "grade_label": "未产出 SVG"}
    if m:
        svg = m.group(0)
    else:
        # 模型偶尔输出超长 HTML/SVG 或漏掉闭合标签：保留从 <svg> 开始的部分并补齐闭合标签，尽量仍能预览。
        svg = raw[start.start():].strip()
        if not re.search(r"</svg>\s*$", svg, flags=re.IGNORECASE):
            svg += "</svg>"
    # 剥离潜在脚本/外部对象/内联事件处理器，保证本地渲染安全
    svg = re.sub(r"<script\b[^>]*>[\s\S]*?</script>", "", svg, flags=re.IGNORECASE)
    svg = re.sub(r"<foreignObject\b[^>]*>[\s\S]*?</foreignObject>", "", svg, flags=re.IGNORECASE)
    svg = re.sub(r"\s+on[a-zA-Z]+\s*=\s*(?:\"[^\"]*\"|'[^']*'|[^\s>]+)", "", svg)
    svg = re.sub(r"javascript\s*:", "", svg, flags=re.IGNORECASE)

    # 若缺少 xmlns，补全标准命名空间方便独立渲染
    if not re.search(r'\bxmlns\s*=', svg[:240], flags=re.IGNORECASE):
        svg = re.sub(r"^<svg\b", '<svg xmlns="http://www.w3.org/2000/svg"', svg, count=1, flags=re.IGNORECASE)

    elem_tags = re.findall(r"<(?:path|circle|ellipse|rect|line|polygon|polyline)\b", svg, flags=re.IGNORECASE)
    elements = len(elem_tags)
    chars = len(svg)
    if elements >= 18 and chars >= 1200:
        grade, glbl = "rich", f"构图丰富 ({elements}图元)"
    elif elements >= 8 and chars >= 450:
        grade, glbl = "normal", f"结构完整 ({elements}图元)"
    elif elements >= 2:
        grade, glbl = "sparse", f"偏简陋 ({elements}图元)"
    else:
        grade, glbl = "fail", "SVG 过空"

    return svg, {"valid": True, "elements": elements, "chars": chars, "grade": grade, "grade_label": glbl}


def _grade_logic_reply(text: str, expected: str = LOGIC_EXPECTED_ANSWER) -> tuple[bool, str, str]:
    """核验逻辑盲测题答案，优先匹配 <answer>...</answer>，其次末行独立整数。"""
    raw = str(text or "").strip()
    if not raw:
        return False, "", "无文本输出"
    matches = re.findall(r"<answer>\s*([+-]?\d+)\s*</answer>", raw, flags=re.IGNORECASE)
    if matches:
        ans = matches[-1].strip()
        if ans == expected:
            return True, ans, f"逻辑正确 (<answer>{ans}</answer>)"
        return False, ans, f"答错：输出 {ans}（应为 {expected}）"
    # 回退：检查最后两行里的独立数字
    tail_lines = [ln.strip() for ln in raw.splitlines() if ln.strip()][-3:]
    tail = "\n".join(tail_lines)
    nums = re.findall(r"\b\d{3,5}\b", tail)
    if nums:
        ans = nums[-1]
        if ans == expected:
            return True, ans, f"逻辑正确 ({ans})"
        return False, ans, f"答错：输出 {ans}（应为 {expected}）"
    return False, "", "未检测到明确整数结论"


def _send_codex_ping(
    access_token: str,
    account_id: str = "",
    *,
    prompt: str = "hi",
    instructions: str = "Reply with only OK.",
    model: str = "",
    reasoning_effort: str = "",
    prefer_cheapest: bool = False,
    max_reply_chars: int = 80,
    proxy: str = "",
    timeout: float = 25,
) -> dict:
    """向官方 Codex responses 端点发送请求，返回模型名、完整/截断文本、推理 Token 统计、HTTP 状态与耗时。"""
    from curl_cffi import requests as cffi_requests

    proxies = {"http": proxy, "https": proxy} if proxy else None
    headers = {
        "Authorization": f"Bearer {access_token}",
        "Accept": "text/event-stream",
        "Content-Type": "application/json",
        "User-Agent": CODEX_CLI_UA,
    }
    if account_id:
        headers["ChatGPT-Account-ID"] = account_id

    effort = str(reasoning_effort or "").strip().lower()
    if effort not in VALID_REASONING_EFFORTS:
        effort = ""

    default_chain = DEFAULT_WAKE_MODELS if prefer_cheapest else DEFAULT_INTEL_MODELS
    models_to_try = [model] if model else list(default_chain)
    # 单一指定模型遇到临时上游错误时也允许重试 1 次
    # 长超时的大生成请求（如鹈鹕高推理）不自动重复第二次，避免在固定超时点被连续截断两次。
    if len(models_to_try) == 1 and float(timeout or 0) < 300.0:
        models_to_try = [models_to_try[0], models_to_try[0]]
    last_err = ""
    last_status = 0
    for mdl_idx, mdl in enumerate(models_to_try):
        # 若携带 reasoning 被 400 拒绝，自动降级为不带 reasoning 再试一次
        attempts = [effort, ""] if effort else [""]
        for try_effort in attempts:
            t0 = time.time()
            body = {
                "model": mdl,
                "instructions": instructions,
                "input": [{"role": "user", "content": prompt}],
                "store": False,
                "stream": True,
            }
            if try_effort:
                body["reasoning"] = {"effort": try_effort}
            try:
                r = cffi_requests.post(
                    CODEX_RESPONSES_URL,
                    headers=headers,
                    json=body,
                    proxies=proxies,
                    impersonate="chrome136",
                    timeout=timeout,
                )
                ms = int((time.time() - t0) * 1000)
                last_status = r.status_code
                if r.status_code == 200:
                    text_parts = []
                    fallback_parts = []
                    resp_model = mdl
                    input_tokens = 0
                    output_tokens = 0
                    reasoning_tokens = 0
                    raw = r.text or ""
                    stream_error = ""
                    for line in raw.splitlines():
                        line = line.strip()
                        if not line.startswith("data:"):
                            continue
                        chunk = line[5:].strip()
                        if not chunk or chunk == "[DONE]":
                            continue
                        try:
                            ev = json.loads(chunk)
                        except Exception:
                            continue
                        etype = str(ev.get("type") or "")
                        if etype == "response.output_text.delta" and ev.get("delta"):
                            text_parts.append(str(ev["delta"]))
                        elif etype in ("response.created", "response.completed", "response.done"):
                            ro = ev.get("response") if isinstance(ev.get("response"), dict) else {}
                            if ro.get("model"):
                                resp_model = str(ro["model"])
                            usage = ro.get("usage") if isinstance(ro.get("usage"), dict) else {}
                            if usage:
                                input_tokens = int(usage.get("input_tokens") or input_tokens or 0)
                                output_tokens = int(usage.get("output_tokens") or output_tokens or 0)
                                otd = usage.get("output_tokens_details") if isinstance(usage.get("output_tokens_details"), dict) else {}
                                rt_val = otd.get("reasoning_tokens")
                                if rt_val is None:
                                    rt_val = usage.get("reasoning_tokens")
                                if rt_val is not None:
                                    reasoning_tokens = int(rt_val or 0)
                            if etype in ("response.completed", "response.done") and not text_parts:
                                for item in (ro.get("output") or []):
                                    if not isinstance(item, dict):
                                        continue
                                    for cpart in (item.get("content") or []):
                                        if isinstance(cpart, dict) and cpart.get("text"):
                                            fallback_parts.append(str(cpart["text"]))
                        elif etype == "error":
                            eo = ev.get("error") if isinstance(ev.get("error"), dict) else {}
                            stream_error = str(eo.get("message") or ev.get("error") or "").strip() or stream_error
                        elif etype == "response.failed":
                            ro = ev.get("response") if isinstance(ev.get("response"), dict) else {}
                            er = ro.get("error") if isinstance(ro.get("error"), dict) else {}
                            stream_error = str(er.get("message") or er.get("code") or "").strip() or stream_error
                    reply = ("".join(text_parts) or "".join(fallback_parts)).strip()
                    if not reply and stream_error:
                        last_err = "上游错误：" + stream_error
                        last_status = 200
                        low_err = stream_error.lower()
                        is_transient_stream = any(k in low_err for k in (
                            "our server", "server", "overloaded", "temporar", "try again",
                            "internal", "unavailable", "bad gateway", "timeout", "high demand",
                        ))
                        if is_transient_stream and mdl_idx < len(models_to_try) - 1:
                            time.sleep(0.5)
                            break
                        return {
                            "ok": False,
                            "http_status": 200,
                            "error": last_err,
                            "latency_ms": ms,
                        }
                    if max_reply_chars > 0:
                        reply = reply[:max_reply_chars]
                    return {
                        "ok": True,
                        "http_status": 200,
                        "model": resp_model,
                        "reply": reply,
                        "input_tokens": input_tokens,
                        "output_tokens": output_tokens,
                        "reasoning_tokens": reasoning_tokens,
                        "reasoning_effort": try_effort,
                        "latency_ms": ms,
                    }
                if r.status_code in (401, 403, 429):
                    return {"ok": False, "http_status": r.status_code, "error": f"HTTP {r.status_code}", "latency_ms": ms}
                err_body = (r.text or "")[:160]
                last_err = f"HTTP {r.status_code}: {err_body}"
                if r.status_code == 400 and try_effort and "reasoning" in err_body.lower():
                    continue
                if r.status_code in (500, 502, 503, 504) and mdl_idx < len(models_to_try) - 1:
                    time.sleep(0.5)
                    break
                if r.status_code not in (400, 404):
                    return {"ok": False, "http_status": last_status, "error": last_err, "latency_ms": ms}
                break
            except Exception as exc:
                last_err = str(exc)
                if mdl_idx < len(models_to_try) - 1:
                    time.sleep(0.5)
                    break
                return {"ok": False, "http_status": last_status, "error": last_err, "latency_ms": 0}
    return {"ok": False, "http_status": last_status, "error": last_err or "Codex 请求失败", "latency_ms": 0}


def probe_account_intelligence(
    access_token: str,
    account_id: str = "",
    *,
    test_mode: str = "pow",
    deep_mode: bool = False,
    model: str = "",
    reasoning_effort: str = "",
    custom_prompt: str = "",
    proxy: str = "",
    timeout: float = 25,
    log=None,
) -> dict:
    """账号测智：支持无损 PoW 快筛、🦩 鹈鹕骑车 2D 动画（HTML/SVG）、🧠 逻辑推理盲测与 ✏️ 自定义题。"""
    from curl_cffi import requests as cffi_requests
    from gpt2fa.chatgpt_ops import plan_from_check

    emit_log = log or (lambda _m: None)
    t0 = time.time()
    mode = str(test_mode or "").strip().lower()
    if mode not in ("pow", "pelican", "logic", "custom"):
        mode = "logic" if deep_mode else "pow"

    meta = _extract_token_meta(access_token)
    acct_id = str(account_id or meta["account_id"] or "").strip()
    proxies = {"http": proxy, "https": proxy} if proxy else None
    headers = {
        "Authorization": f"Bearer {access_token}",
        "Accept": "application/json",
        "User-Agent": CODEX_CLI_UA,
    }
    if acct_id:
        headers["ChatGPT-Account-ID"] = acct_id

    res = {
        "ok": True,
        "test_mode": mode,
        "verdict": "clean",
        "verdict_label": "满血纯净",
        "plan": meta["plan"],
        "pow_difficulty": "—",
        "pow_label": "—",
        "turnstile_required": False,
        "persona": "",
        "models_preview": "",
        "deep_model": "",
        "deep_reply": "",
        "svg_code": "",
        "svg_elements": 0,
        "svg_grade": "",
        "svg_grade_label": "",
        "logic_passed": None,
        "logic_answer": "",
        "input_tokens": 0,
        "output_tokens": 0,
        "reasoning_tokens": 0,
        "detail": "",
        "latency_ms": 0,
    }
    risk_score = 0
    notes = []
    meta_timeout = min(22.0, timeout)
    probe_hits = 0
    last_probe_err = ""

    # 1) Sentinel chat-requirements（零额度消耗核心风控与 PoW 难度检测）
    try:
        r = cffi_requests.post(
            SENTINEL_CHAT_REQ_URL,
            headers={**headers, "Content-Type": "application/json"},
            json={},
            proxies=proxies,
            impersonate="chrome136",
            timeout=meta_timeout,
        )
        probe_hits += 1
        if r.status_code in (401, 403):
            res.update({"ok": False, "verdict": "expired", "verdict_label": "授权过期",
                        "detail": f"Sentinel 返回 HTTP {r.status_code}", "latency_ms": int((time.time() - t0) * 1000)})
            return res
        if r.status_code == 429:
            res.update({"ok": False, "verdict": "rate_limited", "verdict_label": "429 限流",
                        "detail": "触发 429 频率限制", "latency_ms": int((time.time() - t0) * 1000)})
            return res
        if r.status_code == 200 and r.text:
            j = r.json()
            pow_obj = j.get("proofofwork") if isinstance(j.get("proofofwork"), dict) else {}
            ts_obj = j.get("turnstile") if isinstance(j.get("turnstile"), dict) else {}
            pow_req = bool(pow_obj.get("required"))
            pow_diff = str(pow_obj.get("difficulty") or "").strip()
            ts_req = bool(ts_obj.get("required"))
            persona = str(j.get("persona") or "").strip()

            pow_risk, pow_lbl = _score_pow_difficulty(pow_diff, pow_req)
            res["pow_difficulty"] = pow_diff if pow_diff else ("none" if not pow_req else "unknown")
            res["pow_label"] = pow_lbl
            res["turnstile_required"] = ts_req
            res["persona"] = persona
            risk_score = max(risk_score, pow_risk)
            notes.append(f"PoW={pow_lbl}")
            if ts_req:
                risk_score = max(risk_score, 1)
                notes.append("需 Turnstile")
            if persona and "free" in persona.lower() and meta["plan"] in ("plus", "pro", "team"):
                risk_score = 2
                notes.append(f"Persona 降级({persona})")
    except Exception as exc:
        last_probe_err = str(exc)
        emit_log(f"Sentinel 检测异常: {exc}")
        notes.append("Sentinel 未响应")

    # 2) 模型列表与套餐一致性校验
    try:
        rm = cffi_requests.get(MODELS_URL, headers=headers, proxies=proxies, impersonate="chrome136", timeout=meta_timeout)
        probe_hits += 1
        if rm.status_code == 200 and rm.text:
            mj = rm.json()
            slugs = [str(m.get("slug") or "") for m in (mj.get("models") or []) if isinstance(m, dict)]
            flagships = [s for s in slugs if any(k in s.lower() for k in ("gpt-6", "astra", "sol", "terra", "luna", "gpt-5", "codex", "o3", "o4"))]
            res["models_preview"] = ", ".join(flagships[:4]) if flagships else (", ".join(slugs[:3]) or "—")
            if meta["plan"] in ("plus", "pro", "team") and not flagships and slugs:
                risk_score = max(risk_score, 2)
                notes.append("缺少旗舰推理模型")
    except Exception as exc:
        if not last_probe_err:
            last_probe_err = str(exc)
        emit_log(f"models 检查跳过: {exc}")

    try:
        rc = cffi_requests.get(ACCOUNTS_CHECK_URL, headers=headers, proxies=proxies, impersonate="chrome136", timeout=meta_timeout)
        probe_hits += 1
        if rc.status_code == 200 and rc.text:
            summary = plan_from_check(rc.json(), jwt_plan=meta["plan"], active_account_id=acct_id)
            if summary.get("primary_plan"):
                res["plan"] = summary["primary_plan"]
                if meta["plan"] in ("plus", "pro", "team") and summary["primary_plan"] == "free":
                    risk_score = 2
                    notes.append("订阅退回 Free")
    except Exception as exc:
        if not last_probe_err:
            last_probe_err = str(exc)
        emit_log(f"accounts/check 跳过: {exc}")

    if mode == "pow" and probe_hits == 0:
        res.update({
            "ok": False,
            "verdict": "error",
            "verdict_label": "网络失败",
            "detail": f"网络或代理不可达：{last_probe_err[:120]}" if last_probe_err else "所有检测接口均未响应",
            "latency_ms": int((time.time() - t0) * 1000),
        })
        return res

    # 3) 实测模式：鹈鹕骑车 2D 动画（HTML/SVG）/ 逻辑推理盲测 / 自定义 Prompt
    llm_verdict = None
    llm_verdict_label = None
    if mode in ("pelican", "logic", "custom"):
        if mode == "pelican":
            prompt = PELICAN_SVG_PROMPT
            instr = PELICAN_SVG_INSTRUCTIONS
        elif mode == "logic":
            prompt = LOGIC_BENCHMARK_PROMPT
            instr = LOGIC_BENCHMARK_INSTRUCTIONS
        else:
            prompt = str(custom_prompt or "").strip() or "Explain in 2 sentences what a closure is."
            instr = "Answer clearly, accurately, and concisely."

        llm_timeout = max(float(timeout or 60), 180.0)
        ping = _send_codex_ping(
            access_token, acct_id,
            prompt=prompt,
            instructions=instr,
            model=model,
            reasoning_effort=reasoning_effort,
            # 鹈鹕可能输出超长 HTML/SVG，必须在完整回复上提取 <svg>，不能被 45000 字截断切掉闭合标签。
            max_reply_chars=(0 if mode == "pelican" else 45000),
            proxy=proxy,
            timeout=llm_timeout,
        )
        if not ping.get("ok"):
            if ping.get("http_status") == 429:
                res.update({"ok": False, "verdict": "rate_limited", "verdict_label": "429 达上限",
                            "detail": "实测对话触发 429", "latency_ms": int((time.time() - t0) * 1000)})
                return res
            if ping.get("http_status") in (401, 403):
                res.update({"ok": False, "verdict": "expired", "verdict_label": "授权过期",
                            "detail": f"Codex 返回 HTTP {ping.get('http_status')}", "latency_ms": int((time.time() - t0) * 1000)})
                return res
            res.update({"ok": False, "verdict": "error", "verdict_label": "实测失败",
                        "detail": f"模型调用失败：{ping.get('error', '')[:90]}", "latency_ms": int((time.time() - t0) * 1000)})
            return res

        reply = ping.get("reply") or ""
        res["deep_model"] = ping.get("model") or ""
        res["deep_reply"] = reply
        res["input_tokens"] = int(ping.get("input_tokens") or 0)
        res["output_tokens"] = int(ping.get("output_tokens") or 0)
        res["reasoning_tokens"] = int(ping.get("reasoning_tokens") or 0)

        tok_note = f"R:{res['reasoning_tokens']}/O:{res['output_tokens']}" if (res["reasoning_tokens"] or res["output_tokens"]) else f"{len(reply)}字"
        if mode == "pelican":
            svg_code, stats = _extract_svg(reply)
            res["svg_code"] = svg_code
            res["svg_elements"] = stats["elements"]
            res["svg_grade"] = stats["grade"]
            res["svg_grade_label"] = stats["grade_label"]
            notes.insert(0, f"鹈鹕SVG:{stats['grade_label']} · {tok_note}")
            if stats["grade"] == "rich" and risk_score == 0:
                llm_verdict, llm_verdict_label = "clean", "构图丰富"
            elif stats["grade"] in ("rich", "normal"):
                llm_verdict = "warn" if risk_score >= 1 else "clean"
                llm_verdict_label = "结构完整" if risk_score == 0 else "完整·轻风控"
            elif stats["grade"] == "sparse":
                risk_score = max(risk_score, 1)
                llm_verdict, llm_verdict_label = "warn", "画质简陋"
            else:
                risk_score = max(risk_score, 2)
                llm_verdict, llm_verdict_label = "degraded", "SVG 残缺"
        elif mode == "logic":
            passed, ans, lnote = _grade_logic_reply(reply)
            res["logic_passed"] = passed
            res["logic_answer"] = ans
            notes.insert(0, f"{lnote} · {tok_note}")
            if passed:
                llm_verdict = "warn" if risk_score >= 1 else "clean"
                llm_verdict_label = "逻辑满血" if risk_score == 0 else "通过·轻风控"
            else:
                risk_score = max(risk_score, 2)
                llm_verdict, llm_verdict_label = "degraded", "推理翻车"
        else:
            # 自定义题：若回复中恰好包含 SVG 也自动提取预览
            svg_code, stats = _extract_svg(reply)
            if stats["valid"]:
                res["svg_code"] = svg_code
                res["svg_elements"] = stats["elements"]
                res["svg_grade"] = stats["grade"]
                res["svg_grade_label"] = stats["grade_label"]
                notes.insert(0, f"含SVG({stats['elements']}图元) · {tok_note}")
            else:
                notes.insert(0, f"已回复 · {tok_note}")
            llm_verdict = "warn" if risk_score >= 1 else "clean"
            llm_verdict_label = "实测完成" if risk_score == 0 else "完成·有风控"

    if llm_verdict:
        res["verdict"] = llm_verdict
        res["verdict_label"] = llm_verdict_label
    elif risk_score >= 2:
        res["verdict"] = "degraded"
        res["verdict_label"] = "疑似降智"
    elif risk_score == 1:
        res["verdict"] = "warn"
        res["verdict_label"] = "轻度风控"
    else:
        res["verdict"] = "clean"
        res["verdict_label"] = "满血纯净"

    res["detail"] = " · ".join(notes) if notes else "检测通过"
    res["latency_ms"] = int((time.time() - t0) * 1000)
    return res


def do_probe_intelligence(req: dict) -> int:
    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    options, delay_min, delay_max, timeout, _, cb_limit, proxy_pool = _parse_batch_options(req)
    deep_mode = bool(options.get("deep_mode", False))
    test_mode = str(options.get("test_mode") or ("logic" if deep_mode else "pow")).strip().lower()
    model = str(options.get("model") or "").strip()
    reasoning_effort = str(options.get("reasoning_effort") or "").strip().lower()
    custom_prompt = str(options.get("custom_prompt") or "").strip()
    total = len(accounts)
    workers = _parse_workers(options)
    stop_event = threading.Event()
    lock = threading.Lock()
    stats = {"ok": 0, "consec_risk": 0, "started": 0}

    stage_labels = {
        "pow": "无损 PoW 测智",
        "fingerprint": "模型指纹检测（lm-detector）",
        "pelican": "🦩 鹈鹕骑车 2D 动画（HTML/SVG）",
        "logic": "🧠 逻辑推理盲测",
        "custom": "✏️ 自定义题实测",
    }
    stage_text = stage_labels.get(test_mode, "账号测智")
    if test_mode == "fingerprint":
        req_timeout = max(float(timeout or 60), 150.0)
    elif test_mode == "pelican":
        req_timeout = max(float(timeout or 60), 1200.0)
    elif test_mode in ("logic", "custom"):
        req_timeout = max(float(timeout or 60), 300.0)
    else:
        req_timeout = min(30.0, timeout)

    def process(index: int, account: dict) -> None:
        if stop_event.is_set():
            return
        label = str(account.get("label") or "").strip()
        email = str(account.get("email") or label).strip()
        _wait_jitter(index, email, delay_min, delay_max, stop_event=stop_event)
        if stop_event.is_set():
            return
        with lock:
            if stop_event.is_set():
                return
            stats["started"] += 1
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)

        at = str(account.get("access_token") or "").strip()
        rt = str(account.get("refresh_token") or "").strip()
        idt = str(account.get("id_token") or "").strip()
        acct_id = str(account.get("account_id") or "").strip()
        refreshed = None

        emit({"type": "progress", "index": index, "total": total, "label": label, "email": email, "stage": stage_text})
        result = {"type": "result", "index": index, "op": "probe_intelligence", "label": label, "account_id": acct_id, "email": email}
        risk = False
        if _is_account_frozen(account):
            _emit_frozen_skip("probe_intelligence", index, account, result)
            return
        refresh_key = _refresh_account_key(email, acct_id, label)
        try:
            meta = _extract_token_meta(at)
            exp = meta.get("exp") or 0
            skew = 300 if test_mode == "fingerprint" else 180
            if (not at or (exp and float(exp) < time.time() + skew)) and rt:
                emit({"type": "stage", "index": index, "label": label, "email": email, "stage": "自动续期 Token"})
                refreshed = refresh_oauth_tokens(rt, proxy=proxy, timeout=timeout, account_key=refresh_key)
                at = refreshed["access_token"]
                if refreshed.get("id_token"):
                    idt = refreshed["id_token"]
                if refreshed.get("refresh_token"):
                    rt = refreshed["refresh_token"]
                _attach_refreshed_tokens(result, refreshed)
                if not acct_id:
                    acct_id = refreshed["account_id"]
            if not at:
                raise RuntimeError("缺少可用的 access_token")

            if test_mode == "fingerprint":
                from model_fingerprint import run_fingerprint
                emit({"type": "stage", "index": index, "label": label, "email": email,
                      "stage": "模型指纹采样（3 个随机整数挑战）"})
                fp = run_fingerprint(
                    tokens={"id_token": idt, "access_token": at, "refresh_token": rt, "account_id": acct_id},
                    email=email, account_id=acct_id,
                    plan=str(meta.get("plan") or account.get("plan") or ""),
                    model=model, effort=reasoning_effort or "low",
                    proxy=proxy, timeout=req_timeout,
                    progress_cb=lambda msg, _i=index, _l=label, _e=email: emit({"type": "stage", "index": _i, "label": _l, "email": _e, "stage": str(msg)}),
                )
                if fp.get("ok"):
                    probe = dict(fp)
                    probe["test_mode"] = "fingerprint"
                    probe["deep_model"] = str(fp.get("predicted_model") or "")
                    probe["deep_reply"] = str(fp.get("report_text") or "")
                    probe["latency_ms"] = int(fp.get("elapsed_ms") or 0)
                    probe["verdict"] = fp.get("verdict") or "warn"
                    probe["verdict_label"] = fp.get("verdict_label") or "指纹完成"
                    probe["detail"] = fp.get("detail") or ""
                    for k in ("pow_difficulty", "pow_label", "models_preview", "svg_code", "svg_grade", "svg_grade_label", "logic_answer"):
                        probe.setdefault(k, "")
                    probe.setdefault("svg_elements", 0)
                    probe.setdefault("logic_passed", None)
                    for k in ("input_tokens", "output_tokens", "reasoning_tokens"):
                        probe.setdefault(k, 0)
                else:
                    probe = {
                        "ok": False, "test_mode": "fingerprint",
                        "verdict": str(fp.get("verdict") or "error"),
                        "verdict_label": fp.get("verdict_label") or "模型指纹检测失败",
                        "detail": fp.get("detail") or "模型指纹检测失败", "error": fp.get("detail") or "",
                        "latency_ms": int(fp.get("elapsed_ms") or 0),
                        "pow_difficulty": "—", "pow_label": "—", "models_preview": "",
                        "deep_model": str(fp.get("predicted_model") or ""),
                        "deep_reply": str(fp.get("report_text") or fp.get("detail") or ""),
                    }
            else:
                probe = probe_account_intelligence(
                    at, acct_id,
                    test_mode=test_mode, deep_mode=deep_mode,
                    model=model, reasoning_effort=reasoning_effort, custom_prompt=custom_prompt,
                    proxy=proxy, timeout=req_timeout, log=_emit_log(index, email),
                )
                if probe.get("verdict") == "expired" and rt and refreshed is None:
                    emit({"type": "stage", "index": index, "label": label, "email": email, "stage": "401 自动续期重测"})
                    refreshed = refresh_oauth_tokens(rt, proxy=proxy, timeout=timeout, account_key=refresh_key)
                    at = refreshed["access_token"]
                    if refreshed.get("id_token"):
                        idt = refreshed["id_token"]
                    if refreshed.get("refresh_token"):
                        rt = refreshed["refresh_token"]
                    _attach_refreshed_tokens(result, refreshed)
                    probe = probe_account_intelligence(
                        at, acct_id or refreshed["account_id"],
                        test_mode=test_mode, deep_mode=deep_mode,
                        model=model, reasoning_effort=reasoning_effort, custom_prompt=custom_prompt,
                        proxy=proxy, timeout=req_timeout, log=_emit_log(index, email),
                    )

            result.update(probe)
            risk = probe.get("verdict") == "rate_limited"
        except Exception as exc:
            err_msg = str(exc)
            err_code = str(getattr(exc, "code", "") or type(exc).__name__)
            result.update({
                "ok": False, "verdict": "error", "verdict_label": "检测失败",
                "detail": err_msg, "error": err_msg, "error_code": err_code,
            })
            risk = is_risk_error(err_msg, err_code)

        if result.get("ok"):
            with lock:
                stats["ok"] += 1
                stats["consec_risk"] = 0
        elif risk:
            with lock:
                stats["consec_risk"] += 1
                if cb_limit > 0 and stats["consec_risk"] >= cb_limit and not stop_event.is_set():
                    stop_event.set()
                    emit({"type": "circuit_break", "consecutive": stats["consec_risk"],
                          "remaining": max(0, total - stats["started"]),
                          "reason": "测智期间连续触发频控信号，已自动熔断保护剩余账号"})
        else:
            with lock:
                stats["consec_risk"] = 0
        emit(result)

    if workers <= 1:
        for index, account in enumerate(accounts):
            process(index, account)
    else:
        from concurrent.futures import ThreadPoolExecutor
        with ThreadPoolExecutor(max_workers=workers) as executor:
            futures = [executor.submit(process, index, account) for index, account in enumerate(accounts)]
            for fut in futures:
                try:
                    fut.result()
                except Exception:
                    pass
    return int(stats["ok"])


def do_wake_accounts(req: dict) -> int:
    """唤醒账号：支持「极简对话唤醒（默认选用最低消耗模型 + low 强度发 hi 触发 5h 窗口）」或「仅 OAuth Token 续期保活」。"""
    accounts = req.get("accounts") or []
    default_proxy = _request_proxy(req)
    options, delay_min, delay_max, timeout, _, cb_limit, proxy_pool = _parse_batch_options(req)
    wake_mode = str(options.get("wake_mode") or "ping").strip().lower()  # ping | refresh_only
    force_refresh = bool(options.get("force_refresh", wake_mode == "refresh_only"))
    model = str(options.get("model") or "").strip()
    total = len(accounts)
    workers = _parse_workers(options)
    stop_event = threading.Event()
    lock = threading.Lock()
    stats = {"ok": 0, "consec_risk": 0, "started": 0}

    def process(index: int, account: dict) -> None:
        if stop_event.is_set():
            return
        label = str(account.get("label") or "").strip()
        email = str(account.get("email") or label).strip()
        _wait_jitter(index, email, delay_min, delay_max, stop_event=stop_event)
        if stop_event.is_set():
            return
        with lock:
            if stop_event.is_set():
                return
            stats["started"] += 1
        proxy = _pick_proxy(account, default_proxy, proxy_pool, index)

        at = str(account.get("access_token") or "").strip()
        rt = str(account.get("refresh_token") or "").strip()
        acct_id = str(account.get("account_id") or "").strip()
        refreshed = None

        emit({"type": "progress", "index": index, "total": total, "label": label, "email": email,
              "stage": "Token 续期保活" if wake_mode == "refresh_only" else "最低模型发 hi 唤醒"})
        result = {"type": "result", "index": index, "op": "wake_accounts", "label": label, "account_id": acct_id, "email": email}
        risk = False
        if _is_account_frozen(account):
            _emit_frozen_skip("wake_accounts", index, account, result)
            return
        refresh_key = _refresh_account_key(email, acct_id, label)
        try:
            meta = _extract_token_meta(at)
            exp = meta.get("exp") or 0
            need_refresh = force_refresh or (not at) or (exp and float(exp) < time.time() + 600)
            if need_refresh and rt:
                emit({"type": "stage", "index": index, "label": label, "email": email, "stage": "刷新 OAuth Token"})
                refreshed = refresh_oauth_tokens(rt, proxy=proxy, timeout=timeout, account_key=refresh_key)
                at = refreshed["access_token"]
                _attach_refreshed_tokens(result, refreshed)
                if not acct_id:
                    acct_id = refreshed["account_id"]
            if not at:
                raise RuntimeError("缺少可用的 access_token / refresh_token")

            wake_ok = True
            wake_detail = "Token 已续期" if refreshed else "Token 有效"
            wake_model = ""
            if wake_mode != "refresh_only":
                emit({"type": "stage", "index": index, "label": label, "email": email, "stage": "最低模型发 hi"})
                ping = _send_codex_ping(
                    at, acct_id,
                    prompt="hi",
                    instructions="Reply OK.",
                    model=model,
                    reasoning_effort="low",
                    prefer_cheapest=True,
                    proxy=proxy,
                    timeout=min(25.0, timeout),
                )
                if not ping.get("ok") and ping.get("http_status") == 401 and rt and refreshed is None:
                    refreshed = refresh_oauth_tokens(rt, proxy=proxy, timeout=timeout, account_key=refresh_key)
                    at = refreshed["access_token"]
                    _attach_refreshed_tokens(result, refreshed)
                    ping = _send_codex_ping(
                        at, acct_id or refreshed["account_id"],
                        prompt="hi",
                        instructions="Reply OK.",
                        model=model,
                        reasoning_effort="low",
                        prefer_cheapest=True,
                        proxy=proxy,
                        timeout=min(25.0, timeout),
                    )
                if ping.get("ok"):
                    wake_model = ping.get("model") or ""
                    wake_detail = f"已唤醒 ({wake_model}, {ping.get('latency_ms', 0)}ms)"
                elif ping.get("http_status") == 429:
                    wake_ok = False
                    wake_detail = "429 达上限（暂不可唤醒）"
                    risk = True
                else:
                    wake_ok = False
                    wake_detail = f"唤醒失败：{ping.get('error', '')[:80]}"
                    risk = is_risk_error(wake_detail, "")

            # 唤醒后立即刷新 wham/usage，拿到最新的 5h/7d 倒计时（偶发超时自动重试 1 次）
            emit({"type": "stage", "index": index, "label": label, "email": email, "stage": "读取最新倒计时"})
            probe = probe_usage_and_subscription(at, acct_id, proxy=proxy, timeout=min(25.0, timeout), log=_emit_log(index, email))
            if not probe.get("ok") and probe.get("http_status") not in (401, 403, 429):
                time.sleep(0.6)
                probe = probe_usage_and_subscription(at, acct_id, proxy=proxy, timeout=min(25.0, timeout), log=_emit_log(index, email))

            probe_ok = bool(probe.get("ok"))
            if probe_ok:
                result.update(probe)
            elif not wake_ok:
                result.update(probe)
            else:
                # 极简对话已成功唤醒，不让倒计时查询偶发超时把「已唤醒」误标为「唤醒失败」或污染 auth_status
                result["auth_status"] = "ok"
                wake_detail = f"{wake_detail} · 倒计时稍后刷新"

            if wake_mode != "refresh_only":
                result["ok"] = wake_ok
            else:
                result["ok"] = probe_ok or (refreshed is not None)
            result["token_refreshed"] = refreshed is not None
            result["wake_model"] = wake_model
            result["wake_detail"] = wake_detail
            if probe.get("http_status") == 429:
                risk = True
        except Exception as exc:
            err_msg = str(exc)
            err_code = str(getattr(exc, "code", "") or type(exc).__name__)
            result.update({
                "ok": False, "token_refreshed": refreshed is not None, "wake_detail": err_msg,
                "auth_status": "auth_expired" if err_code == "refresh_failed" else "",
                "error": err_msg, "error_code": err_code,
            })
            _attach_refreshed_tokens(result, refreshed)
            risk = is_risk_error(err_msg, err_code)

        if result.get("ok"):
            with lock:
                stats["ok"] += 1
                stats["consec_risk"] = 0
        elif risk:
            with lock:
                stats["consec_risk"] += 1
                if cb_limit > 0 and stats["consec_risk"] >= cb_limit and not stop_event.is_set():
                    stop_event.set()
                    emit({"type": "circuit_break", "consecutive": stats["consec_risk"],
                          "remaining": max(0, total - stats["started"]),
                          "reason": "唤醒期间连续触发频控信号，已自动熔断保护剩余账号"})
        else:
            with lock:
                stats["consec_risk"] = 0
        emit(result)

    if workers <= 1:
        for index, account in enumerate(accounts):
            process(index, account)
    else:
        from concurrent.futures import ThreadPoolExecutor
        with ThreadPoolExecutor(max_workers=workers) as executor:
            futures = [executor.submit(process, index, account) for index, account in enumerate(accounts)]
            for fut in futures:
                try:
                    fut.result()
                except Exception:
                    pass
    return int(stats["ok"])


def main() -> int:
    try:
        raw = sys.stdin.read()
        request = json.loads(raw or "{}")
    except Exception as exc:
        emit({"type": "fatal", "error": f"请求 JSON 解析失败：{type(exc).__name__}: {exc}"})
        return 2
    if not isinstance(request, dict):
        emit({"type": "fatal", "error": "请求必须是 JSON 对象"})
        return 2
    op = str(request.get("op") or "")
    if op == "check_env":
        return do_check_env()

    try:
        import curl_cffi  # noqa: F401
        import pyotp  # noqa: F401
    except Exception as exc:
        emit({
            "type": "fatal",
            "error": f"缺少 Python 依赖：{type(exc).__name__}: {exc}（需要 curl_cffi 和 pyotp；"
                     f"请执行 python -m pip install curl_cffi pyotp）",
        })
        return 3

    if op == "check_proxy":
        return do_check_proxy(request)
    if op == "exchange_oauth_code":
        return do_exchange_oauth_code(request)

    accounts = [a for a in (request.get("accounts") or []) if isinstance(a, dict)]
    if not accounts:
        emit({"type": "fatal", "error": "accounts 为空"})
        return 2

    original_total = len(accounts)
    # 深静置：即使旧界面勾选/残留队列把冻结账号带进请求，也在任何联网前剔除并回传跳过结果。
    try:
        from dormant_guard import is_frozen_account, skip_event
        active_accounts = []
        for idx, acc in enumerate(accounts):
            if is_frozen_account(acc):
                skipped = skip_event(op, idx, acc)
                emit(skipped)
            else:
                active_accounts.append(acc)
        accounts = active_accounts
        request["accounts"] = accounts
    except ImportError:
        pass

    emit({"type": "start", "op": op, "total": original_total})
    if not accounts:
        emit({"type": "done", "op": op, "ok_count": 0, "total": original_total})
        return 0
    if op == "extract_at":
        ok_count = do_extract(request)
    elif op == "extract_at_browser":
        ok_count = do_extract_browser(request)
    elif op == "rebind_2fa":
        ok_count = do_rebind(request)
    elif op == "rebind_2fa_browser":
        ok_count = do_rebind_browser(request)
    elif op == "recover_2fa":
        ok_count = do_recover_2fa(request, use_browser=False)
    elif op == "recover_2fa_browser":
        ok_count = do_recover_2fa(request, use_browser=True)
    elif op == "change_password_browser":
        ok_count = do_change_password_browser(request)
    elif op == "codex_oauth_login":
        ok_count = do_codex_oauth_login(request)
    elif op == "codex_oauth_browser":
        ok_count = do_codex_oauth_browser(request)
    elif op == "exchange_refresh_token":
        ok_count = do_exchange_refresh(request)
    elif op == "fetch_quota":
        ok_count = do_fetch_quota(request)
    elif op == "probe_intelligence":
        ok_count = do_probe_intelligence(request)
    elif op == "wake_accounts":
        ok_count = do_wake_accounts(request)
    else:
        emit({"type": "fatal", "error": f"未知 op：{op}"})
        return 2
    emit({"type": "done", "op": op, "ok_count": ok_count, "total": len(accounts)})
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
