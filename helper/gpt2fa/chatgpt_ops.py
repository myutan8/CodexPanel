"""Pure-protocol ChatGPT account operations (2FA rebind, conversations, sessions).

All calls are same-origin `https://chatgpt.com/backend-api/...` requests that
need only:
  Authorization: Bearer <accessToken>
  ChatGPT-Account-ID: <jwt https://api.openai.com/auth.chatgpt_account_id>
  oai-device-id: <device id>
  + the web session cookie

Endpoints (verified against the live service):
  GET   /backend-api/me
  GET   /backend-api/accounts/check/v4-2023-04-27
  GET   /backend-api/accounts/mfa_info
  POST  /backend-api/accounts/mfa/user/disable_in_house      {"factor_id"}
  POST  /backend-api/accounts/mfa/enroll                     {"factor_type":"totp","source":"settings"}
  POST  /backend-api/accounts/mfa/user/activate_enrollment   {"factor_type":"totp","session_id","code","source"}
  GET   /backend-api/conversations?offset&limit&order
  PATCH /backend-api/conversation/{id}                       {"is_visible":false}
  PATCH /backend-api/conversations                           {"is_visible":false}
  GET   /backend-api/accounts/sessions
  POST  /backend-api/accounts/logout_all
  POST  /backend-api/accounts/logout
"""
from __future__ import annotations

import base64
import json
import time
from dataclasses import dataclass
from typing import Any, Callable

from .protocol_login import ProtocolSession
from .totp import current_totp

BACKEND = "https://chatgpt.com/backend-api"
CHECK_URL = f"{BACKEND}/accounts/check/v4-2023-04-27"
MFA_INFO_URL = f"{BACKEND}/accounts/mfa_info"
MFA_DISABLE_URL = f"{BACKEND}/accounts/mfa/user/disable_in_house"
MFA_ENROLL_URL = f"{BACKEND}/accounts/mfa/enroll"
MFA_ACTIVATE_URL = f"{BACKEND}/accounts/mfa/user/activate_enrollment"
CONVERSATIONS_URL = f"{BACKEND}/conversations"
SESSIONS_URL = f"{BACKEND}/accounts/sessions"
LOGOUT_ALL_URL = f"{BACKEND}/accounts/logout_all"

# The auth service rejects mfa writes when the password was verified longer ago
# than this window, so the whole rebind must run on a freshly minted token.
PWD_AUTH_WINDOW_SECONDS = 180


class OpsError(RuntimeError):
    """Structured backend-api failure."""

    def __init__(self, message: str, *, code: str = "ops_failed", status: int = 0, retryable: bool = False):
        super().__init__(message)
        self.code = code
        self.status = int(status or 0)
        self.retryable = bool(retryable)


class PwdAuthExpired(OpsError):
    """The access token's pwd_auth_time is outside the 180s window."""

    def __init__(self, age_seconds: int):
        super().__init__(
            f"登录凭证已过期 {age_seconds}s（窗口 {PWD_AUTH_WINDOW_SECONDS}s），未改动任何 2FA",
            code="pwd_auth_time_expired",
        )
        self.age_seconds = age_seconds


class RebindPendingActivation(OpsError):
    """Old factor removed and a new secret issued, but activation did not confirm."""

    def __init__(self, secret: str, detail: str, *, session_id: str = ""):
        super().__init__(
            f"旧 2FA 已移除、新秘钥已生成但激活未确认（{detail}）。新秘钥: {secret}",
            code="rebind_pending_activation",
        )
        self.secret = secret
        self.session_id = str(session_id or "").strip()


class RebindFactorClearedError(OpsError):
    """Old factor removed, but enrolling a new secret failed before any secret was returned."""

    def __init__(self, old_factor_ids: list[str], detail: str):
        super().__init__(
            f"旧 2FA 因子已移除，但生成新秘钥失败（{detail}）。请勿再使用旧 2FA 重试，请通过有效会话或邮箱验证码登录后再换绑",
            code="mfa_cleared_enroll_failed",
            retryable=False,
        )
        self.old_factor_ids = list(old_factor_ids)


def decode_access_token(token: str) -> dict[str, Any]:
    """Decode (without verifying) an accessToken JWT payload."""
    text = str(token or "").strip()
    if text.count(".") < 2:
        return {}
    try:
        seg = text.split(".")[1]
        return json.loads(base64.urlsafe_b64decode(seg + "=" * (-len(seg) % 4)))
    except Exception:
        return {}


def token_auth_claims(token: str) -> dict[str, Any]:
    claims = decode_access_token(token)
    auth = claims.get("https://api.openai.com/auth")
    return auth if isinstance(auth, dict) else {}


def pwd_auth_time_ms(token: str) -> int:
    """`pwd_auth_time` in milliseconds (tolerates a seconds-based payload)."""
    claims = decode_access_token(token)
    raw = claims.get("pwd_auth_time")
    if isinstance(raw, (int, float)) and raw > 0:
        return int(raw * 1000) if raw < 1e12 else int(raw)
    # Fall back to iat when the claim is absent.
    iat = claims.get("iat")
    if isinstance(iat, (int, float)) and iat > 0:
        return int(iat * 1000)
    return 0


def check_pwd_auth_window(access_token: str, *, now_ms: int | None = None) -> int:
    """Return the token age in seconds and raise when it left the 180s window."""
    stamp = pwd_auth_time_ms(access_token)
    if not stamp:
        return 0
    now = int(now_ms if now_ms is not None else time.time() * 1000)
    age_ms = now - stamp
    if age_ms > PWD_AUTH_WINDOW_SECONDS * 1000:
        raise PwdAuthExpired(int(age_ms / 1000))
    return int(max(0, age_ms / 1000))


def plan_from_check(data: dict[str, Any], *, jwt_plan: str = "", active_account_id: str = "") -> dict[str, Any]:
    """Normalize `/accounts/check` into a plan summary."""
    accounts = data.get("accounts") if isinstance(data, dict) else None
    if not isinstance(accounts, dict):
        accounts = {}
    keys = [k for k in accounts if k != "default"] or list(accounts.keys())
    ordering = data.get("account_ordering") if isinstance(data, dict) else None
    ordering = ordering if isinstance(ordering, list) else []

    primary_id = ""
    if active_account_id and active_account_id in accounts:
        primary_id = active_account_id
    else:
        primary_id = next((i for i in ordering if i in accounts), "") or (keys[0] if keys else "")

    primary_plan = ""
    if primary_id:
        entry = accounts.get(primary_id) or {}
        plan_type = str((entry.get("account") or {}).get("plan_type") or "").lower()
        has_sub = (entry.get("entitlement") or {}).get("has_active_subscription")
        primary_plan = "free" if (plan_type == "plus" and has_sub is False) else plan_type

    has_plus = False
    has_personal_plus = False
    active_until = ""
    for key in keys:
        entry = accounts.get(key) or {}
        plan_type = str((entry.get("account") or {}).get("plan_type") or "").lower()
        ent = entry.get("entitlement") or {}
        sub_plan = str(ent.get("subscription_plan") or "").lower()
        has_active = ent.get("has_active_subscription")
        structure = str((entry.get("account") or {}).get("structure") or "").lower()
        if (plan_type == "plus" or "plus" in sub_plan) and has_active is not False:
            has_plus = True
            if not active_until:
                active_until = str(ent.get("expires_at") or ent.get("active_until") or "").strip()
            if structure in {"personal", ""}:
                has_personal_plus = True

    jwt_norm = str(jwt_plan or "").lower()
    return {
        "accounts_checked": len(keys),
        "primary_plan": primary_plan or jwt_norm or ("plus" if jwt_plan else "free"),
        "jwt_plan": jwt_norm,
        "has_active_plus": bool(has_plus or jwt_norm == "plus"),
        "has_personal_plus": bool(has_personal_plus or jwt_norm == "plus"),
        "active_until": active_until,
        "account_ids": keys,
    }


def fresh_totp(secret: str, *, min_remaining: int = 5) -> tuple[str, int]:
    """Return a TOTP code that is safe to submit right now, plus its remaining TTL."""
    def _gen() -> tuple[str, int]:
        now = int(time.time())
        return current_totp(secret), 30 - (now % 30)

    code, remaining = _gen()
    if remaining < min_remaining:
        time.sleep(remaining + 2)
        code, remaining = _gen()
    elif remaining >= 29:
        # Avoid the 0~1s boundary in case the local clock leads the server.
        time.sleep(1.8)
        code, remaining = _gen()
    return code, remaining


class BackendClient:
    """Same-origin `/backend-api` client bound to one logged-in web session."""

    def __init__(
        self,
        ps: ProtocolSession,
        access_token: str,
        *,
        account_id: str = "",
        log: Callable[[str], None] | None = None,
    ):
        self.ps = ps
        self.access_token = str(access_token or "").strip()
        self.account_id = str(account_id or "").strip() or str(
            token_auth_claims(self.access_token).get("chatgpt_account_id") or ""
        )
        self.log = log or (lambda _m: None)

    # ---------------- transport ----------------

    def headers(self, *, referer: str = "https://chatgpt.com/") -> dict[str, str]:
        headers = self.ps._common_headers() if hasattr(self.ps, "_common_headers") else {}
        headers.update({
            "authorization": f"Bearer {self.access_token}",
            "content-type": "application/json",
            "accept": "*/*",
            "origin": "https://chatgpt.com",
            "referer": referer,
            "oai-device-id": self.ps.device_id,
            "oai-language": str(self.ps.profile.get("navigator_language") or "en-US"),
            "sec-fetch-site": "same-origin",
            "sec-fetch-mode": "cors",
            "sec-fetch-dest": "empty",
            "x-openai-target-path": "/backend-api/",
            "x-openai-target-route": "/backend-api/",
        })
        if self.account_id:
            headers["ChatGPT-Account-ID"] = self.account_id
        return headers

    def call(
        self,
        method: str,
        url: str,
        *,
        body: Any = None,
        referer: str = "https://chatgpt.com/",
        allow_status: tuple[int, ...] = (),
    ) -> tuple[int, Any]:
        payload = None
        if body is not None:
            payload = body if isinstance(body, str) else json.dumps(body, separators=(",", ":"))
        resp = self.ps.request(method, url, headers=self.headers(referer=referer), data=payload)
        status = int(getattr(resp, "status_code", 0) or 0)
        text = str(getattr(resp, "text", "") or "")
        try:
            data = resp.json()
        except Exception:
            data = {"_raw": text[:400]}
        if status >= 400 and status not in allow_status:
            code = ""
            if isinstance(data, dict):
                err = data.get("error")
                code = str((err or {}).get("code") if isinstance(err, dict) else data.get("detail") or "") or ""
            raise OpsError(
                f"{method} {url.split('?')[0]} 失败 HTTP {status} {code}: {text[:240]}",
                code=f"http_{status}",
                status=status,
                retryable=status in {429, 500, 502, 503, 504},
            )
        return status, data

    # ---------------- reads ----------------

    def me(self) -> dict[str, Any]:
        return self.call("GET", f"{BACKEND}/me")[1] or {}

    def check(self) -> dict[str, Any]:
        return self.call("GET", CHECK_URL)[1] or {}

    def plan(self) -> dict[str, Any]:
        jwt_plan = str(token_auth_claims(self.access_token).get("chatgpt_plan_type") or "")
        data = self.check()
        return plan_from_check(data, jwt_plan=jwt_plan, active_account_id=self.account_id)

    def mfa_info(self) -> dict[str, Any]:
        return self.call("GET", MFA_INFO_URL)[1] or {}

    def totp_factors(self) -> list[dict[str, Any]]:
        info = self.mfa_info()
        factors = info.get("factors") or {}
        items = factors.get("totp") or []
        return [f for f in items if isinstance(f, dict) and f.get("id")]

    def sessions(self) -> dict[str, Any]:
        return self.call("GET", SESSIONS_URL)[1] or {}

    def conversations(self, *, limit: int = 50) -> list[dict[str, Any]]:
        url = f"{CONVERSATIONS_URL}?offset=0&limit={int(limit)}&order=updated"
        data = self.call("GET", url)[1] or {}
        items = data.get("items")
        return items if isinstance(items, list) else []

    # ---------------- mfa ----------------

    def disable_totp(self, factor_id: str) -> None:
        self.call(
            "POST",
            MFA_DISABLE_URL,
            body={"factor_id": factor_id},
            referer="https://chatgpt.com/#settings/Security",
        )

    def enroll_totp(self) -> dict[str, Any]:
        status, data = self.call(
            "POST",
            MFA_ENROLL_URL,
            body={"factor_type": "totp", "source": "settings"},
            referer="https://chatgpt.com/#settings/Security",
        )
        d = data if isinstance(data, dict) else {}
        nested = d.get("totp") if isinstance(d.get("totp"), dict) else {}
        secret = str(d.get("secret") or nested.get("secret") or "").strip()
        if not secret:
            uri = str(d.get("uri") or d.get("otpauth_uri") or d.get("qr_uri") or nested.get("uri") or "")
            if "secret=" in uri:
                from urllib.parse import parse_qs, urlparse
                secret = str((parse_qs(urlparse(uri).query).get("secret") or [""])[0]).strip()
        session_id = str(d.get("session_id") or d.get("enrollment_id") or d.get("id") or nested.get("session_id") or "").strip()
        if not secret or not session_id:
            raise OpsError(
                f"enroll 未返回完整秘钥/会话 (status={status}): {json.dumps(data, ensure_ascii=False)[:200]}",
                code="enroll_missing_secret",
                status=status,
            )
        return {"secret": secret, "session_id": session_id}

    def activate_totp(self, session_id: str, code: str) -> tuple[bool, dict[str, Any]]:
        status, data = self.call(
            "POST",
            MFA_ACTIVATE_URL,
            body={
                "factor_type": "totp",
                "session_id": session_id,
                "code": str(code),
                "source": "settings",
            },
            referer="https://chatgpt.com/settings/security",
            allow_status=tuple(range(400, 600)),
        )
        d = dict(data) if isinstance(data, dict) else {"_raw": str(data)[:240]}
        d["_http_status"] = int(status)
        ok = status < 400 and bool(
            status == 204
            or d.get("success") is True
            or d.get("mfa_enabled") is True
            or str(d.get("status") or "").lower() in ("active", "enabled", "verified", "ok")
            or d.get("id")
            or d.get("factor_id")
        )
        return ok, d

    # ---------------- conversations ----------------

    def hide_conversation(self, conversation_id: str) -> None:
        self.call(
            "PATCH",
            f"{CONVERSATIONS_URL.rsplit('/', 1)[0]}/conversation/{conversation_id}",
            body={"is_visible": False},
        )

    def hide_all_conversations(self) -> None:
        self.call("PATCH", CONVERSATIONS_URL, body={"is_visible": False})

    # ---------------- sessions ----------------

    def logout_all(self) -> None:
        self.call("POST", LOGOUT_ALL_URL, body={}, referer="https://chatgpt.com/#settings/Security")

    def logout_current(self) -> None:
        self.call("POST", f"{BACKEND}/accounts/logout", body={}, referer="https://chatgpt.com/")


@dataclass
class RebindResult:
    old_factor_ids: list[str]
    new_secret: str
    verified_via_mfa_info: bool = False
    attempts: int = 1


def _guard_pwd_window_remaining(access_token: str, min_remaining_sec: int) -> int:
    """Pure-local JWT check: verify pwd_auth_time still has >= min_remaining_sec left in the 180s window."""
    age = check_pwd_auth_window(access_token)
    remaining = PWD_AUTH_WINDOW_SECONDS - age
    if remaining < min_remaining_sec:
        raise PwdAuthExpired(age)
    return remaining


def _is_explicit_activation_rejection(data: dict[str, Any]) -> bool:
    """Return True when activate_totp returned a clear 4xx business rejection (no need for extra mfa_info poll)."""
    status = int(data.get("_http_status") or 0)
    if 400 <= status < 500 and status != 429:
        blob = json.dumps(data, ensure_ascii=False).lower()
        if any(k in blob for k in ("invalid", "incorrect", "expired", "mismatch", "code", "totp", "bad_request")):
            return True
    return False


def rebind_totp(
    client: BackendClient,
    *,
    require_fresh_pwd: bool = True,
    max_activation_attempts: int = 3,
    log: Callable[[str], None] | None = None,
    on_enrolled: Callable[[str], None] | None = None,
    on_activated: Callable[[str], None] | None = None,
) -> RebindResult:
    """Atomically replace every TOTP factor: 3-point window guard → disable → enroll → activate."""
    emit = log or client.log

    # 1) 禁用旧因子前：本地检查 180s 窗口至少剩余 25s，不足直接退出且绝不删旧因子
    if require_fresh_pwd:
        rem = _guard_pwd_window_remaining(client.access_token, 25)
        emit(f"pwd_auth_time 窗口剩余 {rem}s / {PWD_AUTH_WINDOW_SECONDS}s（安全执行禁用旧因子）")

    factors = client.totp_factors()
    old_ids = [str(f["id"]) for f in factors]
    emit(f"当前 TOTP 因子 {len(old_ids)} 个: {', '.join(i[:8] + '…' for i in old_ids) or '无'}")

    for factor_id in old_ids:
        if require_fresh_pwd:
            _guard_pwd_window_remaining(client.access_token, 20)
        client.disable_totp(factor_id)
        emit(f"已移除旧因子 {factor_id[:8]}…")

    # 2) 注册新因子前：本地再检查一次 180s 窗口
    if require_fresh_pwd:
        try:
            _guard_pwd_window_remaining(client.access_token, 12)
        except PwdAuthExpired as exc:
            if old_ids:
                raise RebindFactorClearedError(old_ids, str(exc)) from exc
            raise

    try:
        enrolled = client.enroll_totp()
    except OpsError as exc:
        if old_ids:
            raise RebindFactorClearedError(old_ids, str(exc)) from exc
        raise
    secret, session_id = enrolled["secret"], enrolled["session_id"]
    emit(f"新秘钥已生成 {secret[:6]}…{secret[-4:]}（session_id={session_id[:8]}…）")
    if on_enrolled:
        try:
            on_enrolled(secret)
        except Exception:
            pass

    attempts = 0
    for attempt in range(1, max(1, max_activation_attempts) + 1):
        attempts = attempt
        # 3) 激活前：本地检查 180s 窗口是否仍有效
        if require_fresh_pwd:
            try:
                _guard_pwd_window_remaining(client.access_token, 4)
            except PwdAuthExpired as exc:
                raise RebindPendingActivation(secret, str(exc), session_id=session_id) from exc

        code, remaining = fresh_totp(secret)
        emit(f"提交激活码 {code}（剩余 {remaining}s，第 {attempt} 次）")
        ok = False
        data: dict[str, Any] = {}
        transport_err = False
        try:
            ok, data = client.activate_totp(session_id, code)
        except OpsError as exc:
            transport_err = True
            data = {"_error": str(exc), "_http_status": exc.status}
        if ok:
            emit("新 2FA 激活成功")
            if on_activated:
                try:
                    on_activated(secret)
                except Exception:
                    pass
            return RebindResult(old_factor_ids=old_ids, new_secret=secret, attempts=attempt)

        # P1 优化：返回明确 4xx 业务拒绝时不额外查 mfa_info；仅在响应不明确/5xx/网络异常时核验 mfa_info
        if not transport_err and _is_explicit_activation_rejection(data):
            emit(f"激活返回明确拒绝（HTTP {data.get('_http_status')}），短退避后重试")
        else:
            emit(f"激活响应未明确确认（{json.dumps(data, ensure_ascii=False)[:140]}），核验 mfa_info")
            try:
                info = client.mfa_info()
                current = [f for f in (info.get("factors") or {}).get("totp") or [] if f.get("id")]
                fresh_ids = [f["id"] for f in current if f["id"] not in old_ids]
                if info.get("mfa_enabled") and fresh_ids:
                    emit(f"mfa_info 核验通过，新因子 {fresh_ids[0][:8]}… 已存在")
                    if on_activated:
                        try:
                            on_activated(secret)
                        except Exception:
                            pass
                    return RebindResult(
                        old_factor_ids=old_ids,
                        new_secret=secret,
                        verified_via_mfa_info=True,
                        attempts=attempt,
                    )
            except OpsError as exc:
                emit(f"mfa_info 核验失败: {exc}")
        if attempt < max_activation_attempts:
            time.sleep(0.4 * attempt)

    raise RebindPendingActivation(secret, f"{attempts} 次激活均未确认", session_id=session_id)


def rescue_activate_totp(
    client: BackendClient,
    session_id: str,
    secret: str,
    *,
    old_factor_ids: list[str] | None = None,
    log: Callable[[str], None] | None = None,
    on_activated: Callable[[str], None] | None = None,
) -> tuple[bool, bool]:
    """Same-session rescue activation before closing browser/session. Returns (activated_ok, verified_via_mfa_info)."""
    emit = log or client.log
    if not session_id or not secret:
        return False, False
    try:
        rem = _guard_pwd_window_remaining(client.access_token, 6)
    except PwdAuthExpired:
        emit("同会话补激活跳过：180s 密码窗口已耗尽")
        return False, False
    emit(f"保留当前会话尝试补激活新 2FA（窗口剩余 {rem}s）…")
    try:
        code, ttl = fresh_totp(secret, min_remaining=6)
        emit(f"同会话补提交激活码 {code}（剩余 {ttl}s）")
        ok, _ = client.activate_totp(session_id, code)
        if ok:
            emit("同会话补激活成功")
            if on_activated:
                try:
                    on_activated(secret)
                except Exception:
                    pass
            return True, False
    except Exception as exc:
        emit(f"同会话补提交异常：{exc}")
    # 兜底核验一次 mfa_info
    try:
        info = client.mfa_info()
        old_set = set(old_factor_ids or [])
        current = [f for f in (info.get("factors") or {}).get("totp") or [] if f.get("id")]
        fresh_ids = [f["id"] for f in current if f["id"] not in old_set]
        if info.get("mfa_enabled") and fresh_ids:
            emit(f"同会话 mfa_info 核验确认新因子 {fresh_ids[0][:8]}… 已生效")
            if on_activated:
                try:
                    on_activated(secret)
                except Exception:
                    pass
            return True, True
    except Exception as exc:
        emit(f"同会话 mfa_info 核验失败：{exc}")
    return False, False


def verify_or_recover_totp(
    client: BackendClient,
    *,
    log: Callable[[str], None] | None = None,
    on_enrolled: Callable[[str], None] | None = None,
    on_activated: Callable[[str], None] | None = None,
) -> dict[str, Any]:
    """Check server mfa_info for a CANDIDATE/PENDING account: confirm if active, or enroll+activate if no TOTP exists."""
    emit = log or client.log
    info = client.mfa_info()
    factors = [f for f in (info.get("factors") or {}).get("totp") or [] if isinstance(f, dict) and f.get("id")]
    if info.get("mfa_enabled") and factors:
        emit(f"mfa_info 核验：服务端已存在 {len(factors)} 个活跃 2FA 因子（{factors[0]['id'][:8]}…），账号 2FA 状态正常")
        return {"status": "already_active", "factor_ids": [f["id"] for f in factors], "new_secret": ""}
    emit("mfa_info 核验：服务端当前无活跃 TOTP 因子，立即补注册并激活新 2FA…")
    res = rebind_totp(client, require_fresh_pwd=True, log=emit, on_enrolled=on_enrolled, on_activated=on_activated)
    return {
        "status": "recovered_new",
        "factor_ids": [],
        "new_secret": res.new_secret,
        "verified_via_mfa_info": res.verified_via_mfa_info,
    }


def revoke_other_devices(client: BackendClient, *, log: Callable[[str], None] | None = None) -> dict[str, Any]:
    """Shared device kicker for both browser & protocol modes: queries sessions once, revokes only is_current_device=False."""
    from urllib.parse import quote

    emit = log or client.log
    out: dict[str, Any] = {"total_devices": 0, "other_devices": 0, "revoked": 0, "supported": None}
    try:
        data = client.sessions()
    except Exception as exc:
        emit(f"查询在线设备失败（跳过单台踢出）：{exc}")
        return out
    devices = [d for d in (data.get("devices") or []) if isinstance(d, dict)]
    others = [d for d in devices if not d.get("is_current_device")]
    out["total_devices"] = len(devices)
    out["other_devices"] = len(others)
    if not others:
        emit(f"在线设备共 {len(devices)} 台（仅当前会话），无需踢出其他设备")
        out["supported"] = True
        return out

    emit(f"检测到 {len(others)} 台其他在线设备（共 {len(devices)} 台），尝试仅踢出非当前设备…")
    kicked = 0
    for dev in others:
        sid = str(dev.get("session_id") or dev.get("hashed_device_id") or dev.get("render_id") or "").strip()
        if not sid:
            continue
        desc = str(dev.get("human_readable_description") or dev.get("display_name") or sid[:10])
        try:
            st, _ = client.call(
                "DELETE",
                f"{BACKEND}/accounts/logout_session?session_id={quote(sid)}",
                body={"session_id": sid},
                referer="https://chatgpt.com/settings/security",
                allow_status=(400, 404, 405, 422),
            )
            if 200 <= st < 300:
                kicked += 1
                out["supported"] = True
                emit(f"已踢出其他设备：{desc} ({sid[:10]}…)")
            else:
                # 首次即遇到 404/405 等明确不支持，不反复重试，避免无效请求
                out["supported"] = False
                emit(f"官网单台踢出接口受限 (HTTP {st})，跳过剩余设备（不反复重试）")
                break
        except Exception as exc:
            out["supported"] = False
            emit(f"单台踢出跳过：{exc}")
            break
    out["revoked"] = kicked
    return out


def clear_conversations(client: BackendClient, *, max_rounds: int = 6, log: Callable[[str], None] | None = None) -> int:
    """Hide every conversation until the list is empty."""
    emit = log or client.log
    removed = 0
    for _ in range(max(1, max_rounds)):
        items = client.conversations(limit=50)
        if not items:
            break
        for item in items:
            conv_id = str(item.get("id") or "")
            if not conv_id:
                continue
            try:
                client.hide_conversation(conv_id)
            except OpsError as exc:
                emit(f"隐藏对话 {conv_id[:8]}… 失败: {exc.code}")
        try:
            client.hide_all_conversations()
        except OpsError:
            pass
        removed += len(items)
        emit(f"已清理 {len(items)} 条对话（累计 {removed}）")
    remaining = len(client.conversations(limit=10))
    emit(f"对话清理完成：本次处理 {removed} 条，剩余 {remaining} 条")
    return removed


def logout_all_devices(client: BackendClient, *, log: Callable[[str], None] | None = None) -> int:
    """Revoke every active session for the account."""
    emit = log or client.log
    devices: list[dict[str, Any]] = []
    try:
        data = client.sessions()
        devices = [d for d in (data.get("devices") or []) if isinstance(d, dict)]
        emit(f"活动会话设备 {len(devices)} 台")
    except OpsError as exc:
        emit(f"读取活动会话失败（继续执行登出）: {exc.code}")
    client.logout_all()
    emit("已提交全设备登出")
    return len(devices)
