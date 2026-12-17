# -*- coding: utf-8 -*-
"""离线自测 CodexPanel 的协议助手（不联网，协议函数全部用假实现替换）。

跑法：python helper\\test_helper.py
覆盖：环境检测、代理与密钥规范化、AT 提取结果字段、错误透传、换绑成功/未确认激活的事件流、CLI 参数校验。
"""
import io
import json
import subprocess
import sys
from pathlib import Path
from types import SimpleNamespace

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import codexpanel_helper as h  # noqa: E402
from gpt2fa import protocol_login, rebind, email_rebind, chatgpt_ops  # noqa: E402

PASS = FAIL = 0
OLD = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ"
NEW = "MFRGGZDFMZTWQ2LKNNWG23TPOBYXE43U"


def check(name, cond, detail=""):
    global PASS, FAIL
    if cond:
        PASS += 1
        print(f"  ok   {name}")
    else:
        FAIL += 1
        print(f"  FAIL {name} {detail}")


def run_capture(fn, req):
    old = sys.stdout
    buf = io.StringIO()
    sys.stdout = buf
    try:
        fn(req)
    finally:
        sys.stdout = old
    events = [json.loads(x) for x in buf.getvalue().splitlines() if x.strip()]
    return events


class FakeOutcome:
    def __init__(self, **kw):
        self.ok = kw.get("ok", True)
        self.email = kw.get("email", "")
        self.plan = kw.get("plan", {})
        self.old_factor_ids = ["f-old"]
        self.new_secret = kw.get("new_secret", NEW)
        self.rebind_ok = kw.get("rebind_ok", True)
        self.verified_via_mfa_info = False
        self.conversations_cleared = kw.get("conversations_cleared", 3)
        self.logged_out_devices = kw.get("logged_out_devices", 2)
        self.elapsed_seconds = 1.2
        self.skipped = ""
        self.error = kw.get("error", "")
        self.error_code = kw.get("error_code", "")
        self.steps = ["登录", "换绑"]
        self.session_payload = kw.get("session_payload")
        self.session_token = kw.get("session_token", "")

    def as_dict(self):
        return {
            "ok": self.ok, "email": self.email, "plan": self.plan,
            "old_factor_ids": self.old_factor_ids, "new_totp_secret": self.new_secret,
            "rebind_ok": self.rebind_ok, "verified_via_mfa_info": self.verified_via_mfa_info,
            "conversations_cleared": self.conversations_cleared,
            "logged_out_devices": self.logged_out_devices, "elapsed_seconds": 1.2,
            "skipped": self.skipped, "error": self.error, "error_code": self.error_code,
            "steps": self.steps,
        }


def main():
    print("[0] 工具函数（norm_proxy / clean_secret）")
    check("norm_proxy host:port", h.norm_proxy("127.0.0.1:7890") == "http://127.0.0.1:7890")
    check("norm_proxy host:port:user:pass",
          h.norm_proxy("p.example:8080:u@1:p:2") == "http://u%401:p%3A2@p.example:8080")
    check("norm_proxy socks5 透传", h.norm_proxy("socks5://127.0.0.1:1080") == "socks5://127.0.0.1:1080")
    check("norm_proxy user:pass@host:port", h.norm_proxy("u:p@127.0.0.1:8080") == "http://u:p@127.0.0.1:8080")
    check("clean_secret 去空白与短横", h.clean_secret("gezd-gnbv gy3t qojq") == "GEZDGNBVGY3TQOJQ")
    check("clean_secret 解析 otpauth URI",
          h.clean_secret(f"otpauth://totp/OpenAI:a@b.com?secret={OLD}&issuer=OpenAI") == OLD)

    print("[0b] 邮箱验证码提取 + 代理端口探测兜底")
    check("extract_codes 识别主题里的 6 位验证码",
          email_rebind.extract_codes("Your ChatGPT verification code", "123456 is your code", "")[:1] == ["123456"])
    check("extract_codes 从 HTML 正文提取验证码",
          "246810" in email_rebind.extract_codes("OpenAI", "", "<p>Your verification code is <b>246810</b></p>"))
    check("extract_codes 无验证码提示词时不乱抓数字",
          email_rebind.extract_codes("Your password was changed", "123456", "") == [])
    msgs = [
        {"subject": "Your ChatGPT verification code", "text": "Use 654321 to verify", "date": "2026-12-16T12:00:00Z"},
        {"subject": "Your ChatGPT verification code", "text": "Use 111111 to verify", "date": "2026-12-16T11:00:00Z"},
    ]
    check("mail_code_from_messages 取最新验证码并忽略过期旧邮件",
          email_rebind.mail_code_from_messages(msgs, since_ts=1797000000) == "654321",
          str(email_rebind.mail_code_from_messages(msgs, since_ts=1797000000)))

    orig_sys_proxy = h._system_proxy_url
    orig_probe = h._probe_local_proxy
    try:
        h._local_proxy_cache.update(at=0.0, url="")
        h._system_proxy_url = lambda: ""
        probes = []
        def fake_probe(port):
            probes.append(port)
            return "socks5h" if port == 7897 else ""
        h._probe_local_proxy = fake_probe
        check("无系统代理时自动回落到本机 7897",
              h._request_proxy({}) == "socks5h://127.0.0.1:7897", str(probes))
        check("探测结果缓存 15 秒（第二次不重复探测）",
              h._request_proxy({}) == "socks5h://127.0.0.1:7897" and len(probes) == 1, str(probes))
        check("显式代理优先于探测",
              h._request_proxy({"proxy": "127.0.0.1:9000"}) == "http://127.0.0.1:9000")
        check("关闭系统代理跟随则直连不回落探测",
              h._request_proxy({"use_system_proxy": False}) == "")
    finally:
        h._system_proxy_url = orig_sys_proxy
        h._probe_local_proxy = orig_probe
        h._local_proxy_cache.update(at=0.0, url="")

    orig_login = protocol_login.login_with_password
    orig_rebind = rebind.rebind_account
    try:
        print("[1] extract_at")
        def fake_login(**kw):
            return SimpleNamespace(
                session={"accessToken": "AT_X", "account": {"planType": "plus"},
                         "expires": "2026-12-25T00:00:00Z", "user": {"email": kw["email"]}},
                session_token="ST_X", driver="protocol", steps=["a"],
            )
        protocol_login.login_with_password = fake_login
        ev = run_capture(h.do_extract, {
            "accounts": [{"email": "a@example.com", "password": "pw", "totp_secret": OLD}],
            "proxy": "host:8080:user:pass",
        })
        res = [e for e in ev if e.get("type") == "result"]
        prog = [e for e in ev if e.get("type") == "progress"]
        check("发出 progress 事件", len(prog) == 1 and prog[0].get("total") == 1, str(ev))
        check("返回一条 result", len(res) == 1, str(ev))
        r = res[0]
        check("字段齐全（ok/AT/session/plan/expires）",
              r.get("ok") is True and r.get("access_token") == "AT_X"
              and r.get("session_token") == "ST_X" and r.get("plan") == "plus"
              and r.get("expires") == "2026-12-25T00:00:00Z", str(r))

        def bad_login(**kw):
            err = RuntimeError("密码错误")
            err.code = "password_invalid"
            raise err
        protocol_login.login_with_password = bad_login
        ev = run_capture(h.do_extract, {"accounts": [{"email": "b@example.com", "password": "pw", "totp_secret": OLD}]})
        r = [e for e in ev if e.get("type") == "result"][0]
        check("错误透传（ok=false/error/error_code）",
              r.get("ok") is False and "密码错误" in r.get("error", "")
              and r.get("error_code") == "password_invalid", str(r))

        print("[1b] 防风控：代理池轮换 + locale 对齐 + 连续 429 熔断")
        seen_calls = []
        def cf_login(**kw):
            seen_calls.append((kw.get("email"), kw.get("proxy"), kw.get("locale")))
            err = RuntimeError("HTTP 429 Too Many Requests (Cloudflare)")
            err.code = "rate_limit"
            raise err
        protocol_login.login_with_password = cf_login
        ev = run_capture(h.do_extract, {
            "accounts": [
                {"email": "r1@example.com", "password": "pw", "totp_secret": OLD},
                {"email": "r2@example.com", "password": "pw", "totp_secret": OLD},
                {"email": "r3@example.com", "password": "pw", "totp_secret": OLD},
            ],
            "options": {
                "locale": "jp",
                "proxy_pool": ["1.1.1.1:8080", "2.2.2.2:8080"],
                "circuit_breaker_limit": 2,
                "delay_min": 0, "delay_max": 0,
            },
        })
        cb_ev = [e for e in ev if e.get("type") == "circuit_break"]
        check("代理池按账号轮换且透传 locale",
              len(seen_calls) == 2 and seen_calls[0][1] == "http://1.1.1.1:8080"
              and seen_calls[1][1] == "http://2.2.2.2:8080" and seen_calls[0][2] == "jp", str(seen_calls))
        check("连续 2 次风控触发 circuit_break 保护第 3 个账号",
              len(cb_ev) == 1 and cb_ev[0].get("remaining") == 1, str(ev))

        print("[1c] 并发 extract_at（workers=3 + 瞬态失败重试）")
        retry_seen = {}
        def flaky_login(**kw):
            em = kw["email"]
            retry_seen[em] = retry_seen.get(em, 0) + 1
            if em == "c2@example.com" and retry_seen[em] == 1:
                err = RuntimeError("connection reset by peer")
                err.code = "network_error"
                raise err
            return SimpleNamespace(
                session={"accessToken": "AT_" + em, "account": {"planType": "plus"}, "expires": "", "user": {"email": em}},
                session_token="", driver="protocol", steps=["a"],
            )
        protocol_login.login_with_password = flaky_login
        ev = run_capture(h.do_extract, {
            "accounts": [
                {"email": "c1@example.com", "password": "pw", "totp_secret": OLD},
                {"email": "c2@example.com", "password": "pw", "totp_secret": OLD},
                {"email": "c3@example.com", "password": "pw", "totp_secret": OLD},
            ],
            "options": {"concurrency": 3, "delay_min": 0, "delay_max": 0},
        })
        cres = [e for e in ev if e.get("type") == "result"]
        check("并发 3 提取全部成功且 c2 触发瞬态重试",
              len(cres) == 3 and all(x.get("ok") is True for x in cres) and retry_seen.get("c2@example.com") == 2,
              f"res={cres} retries={retry_seen}")

        print("[2] rebind_2fa 调度（假 rebind_account 驱动回调事件）")
        def fake_rebind(**kw):
            if kw.get("stage_cb"):
                kw["stage_cb"]("协议登录")
                kw["stage_cb"]("激活新 2FA")
            kw["on_enrolled"](NEW)
            kw["on_activated"](NEW)
            return FakeOutcome(ok=True, email=kw["email"], new_secret=NEW, rebind_ok=True,
                               logged_out_devices=2,
                               plan={"primary_plan": "plus"}, session_payload={"accessToken": "AT_NEW"})
        rebind.rebind_account = fake_rebind
        ev = run_capture(h.do_rebind, {
            "accounts": [{"email": "c@example.com", "password": "pwC", "totp_secret": OLD}],
            "options": {"clear_chats": True, "logout_all": True, "keep_session": False},
        })
        types = [e.get("type") for e in ev]
        r = [e for e in ev if e.get("type") == "result"][0]
        check("透传 stage 阶段事件", types.count("stage") == 2, str(types))
        check("先发 enrolled 再发 activated", types.count("enrolled") == 1 and types.count("activated") == 1
              and types.index("enrolled") < types.index("activated"), str(types))
        check("换绑成功后 session_cleared=true、旧会话不入结果",
              r.get("session_cleared") is True and r.get("access_token") == "", str(r))
        check("结果带新密钥与 line",
              r.get("new_totp_secret") == NEW and r.get("line") == f"c@example.com----pwC----{NEW}", str(r))

        def fake_pending(**kw):
            kw["on_enrolled"](NEW)
            return FakeOutcome(ok=False, email=kw["email"], new_secret=NEW, rebind_ok=False,
                               error="3 次激活均未确认", error_code="pending",
                               logged_out_devices=0,
                               session_payload={"accessToken": "AT_AFTER"}, session_token="ST_AFTER")
        rebind.rebind_account = fake_pending
        ev = run_capture(h.do_rebind, {
            "accounts": [{"email": "d@example.com", "password": "pwD", "totp_secret": OLD}],
            "options": {"logout_all": True},
        })
        r = [e for e in ev if e.get("type") == "result"][0]
        check("未确认激活仍返回新密钥",
              r.get("ok") is False and r.get("new_totp_secret") == NEW and r.get("rebind_ok") is False, str(r))
        check("未登出时回传最新 AT/session",
              r.get("session_cleared") is False and r.get("access_token") == "AT_AFTER"
              and r.get("session_token") == "ST_AFTER", str(r))

        print("[2b] wham/usage 解析 + codex_oauth_login + exchange_refresh_token + fetch_quota")
        wu = h._parse_wham_usage({
            "plan_type": "plus",
            "rate_limit": {
                "limit_reached": False,
                "primary_window": {"limit_window_seconds": 18000, "used_percent": 72.4, "reset_at": 1800000000},
                "secondary_window": {"limit_window_seconds": 604800, "used_percent": 27.0, "reset_at": 1800500000},
            }
        })
        check("wham/usage 解析 5h=72.4% / 7d=27.0% / plus",
              wu["five_hour_used"] == 72.4 and wu["weekly_used"] == 27.0 and wu["plan"] == "plus" and not wu["limit_reached"], str(wu))
        wu_lim = h._parse_wham_usage({"rate_limit": {"primary_window": {"limit_window_seconds": 18000, "used_percent": 100}}})
        check("wham/usage 100% 触发 limit_reached", wu_lim["limit_reached"] is True, str(wu_lim))
        wu_free = h._parse_wham_usage({
            "plan_type": "free",
            "rate_limit": {"primary_window": {"limit_window_seconds": 604800, "used_percent": 33.0, "reset_at": 1800500000}},
        })
        check("wham/usage Free 单周窗口不误填 five_hour_used",
              wu_free["five_hour_used"] is None and wu_free["weekly_used"] == 33.0, str(wu_free))
        check("完整模型目录与低耗唤醒顺序",
              h.DEFAULT_WAKE_MODELS[0] == "gpt-5.6-luna"
              and "gpt-6.3-astra" in h.DEFAULT_INTEL_MODELS
              and "gpt-6.2-sol" in h.DEFAULT_INTEL_MODELS
              and "gpt-6.1-terra" in h.DEFAULT_INTEL_MODELS
              and all(k in h.VALID_REASONING_EFFORTS for k in ("low", "medium", "high", "xhigh", "max", "ultra", "persistent")))

        orig_oauth = h.login_codex_oauth_with_password
        orig_rt = h.refresh_oauth_tokens
        orig_probe = h.probe_usage_and_subscription
        try:
            h.login_codex_oauth_with_password = lambda **kw: {
                "access_token": "AT_O", "id_token": "ID_O", "refresh_token": "RT_O",
                "account_id": "acct_1", "email": kw["email"], "plan": "plus",
                "subscription_until": "2027-01-15", "five_hour_used": 12.0, "weekly_used": 34.0,
                "five_hour_resets_at": "", "weekly_resets_at": "", "auth_status": "ok", "auth_detail": "",
            }
            ev = run_capture(h.do_codex_oauth_login, {"accounts": [{"email": "o@example.com", "password": "pw", "totp_secret": OLD}]})
            r = [e for e in ev if e.get("type") == "result"][0]
            check("codex_oauth_login 返回完整三件套与订阅到期",
                  r.get("ok") is True and r.get("refresh_token") == "RT_O" and r.get("subscription_until") == "2027-01-15", str(r))

            ev = run_capture(h.do_codex_oauth_login, {
                "accounts": [{"email": "free@example.com", "password": "pw", "totp_secret": OLD, "access_token": "AT_EXISTING", "plan": "free"}]
            })
            r_free = [e for e in ev if e.get("type") == "result"][0]
            check("codex_oauth_login Free 账号带 plan 提示复用已提取 AT",
                  r_free.get("ok") is True and r_free.get("pool_only") is True and r_free.get("reused_at") is True, str(r_free))

            h.refresh_oauth_tokens = lambda rt, **kw: {
                "access_token": "AT_R", "id_token": "ID_R", "refresh_token": "RT_NEW",
                "account_id": "acct_r", "email": "rt@example.com", "plan": "pro",
            }
            h.probe_usage_and_subscription = lambda at, aid, **kw: {
                "ok": True, "auth_status": "rate_limited", "auth_detail": "429 达上限",
                "plan": "pro", "subscription_until": "2027-02-01",
                "five_hour_used": 100.0, "five_hour_resets_at": "", "weekly_used": 40.0, "weekly_resets_at": "",
            }
            ev = run_capture(h.do_exchange_refresh, {"accounts": [{"refresh_token": "rt_demo"}]})
            r = [e for e in ev if e.get("type") == "result"][0]
            check("exchange_refresh_token 换取完整 token 并附带 429 配额状态",
                  r.get("ok") is True and r.get("refresh_token") == "RT_NEW" and r.get("auth_status") == "rate_limited", str(r))

            ev = run_capture(h.do_fetch_quota, {"accounts": [{"label": "a", "email": "rt@example.com", "access_token": "AT_X", "refresh_token": "rt_demo", "account_id": "acct_r"}]})
            r = [e for e in ev if e.get("type") == "result"][0]
            check("fetch_quota 返回 5h/7d 配额与订阅到期",
                  r.get("ok") is True and r.get("five_hour_used") == 100.0 and r.get("subscription_until") == "2027-02-01", str(r))

            print("[2c] 账号测智 (probe_intelligence) + 唤醒账号 (wake_accounts) + PoW 评分")
            r_clean = h._score_pow_difficulty("0fffff", True)
            r_warn = h._score_pow_difficulty("000320", True)
            r_deg = h._score_pow_difficulty("000032", True)
            check("PoW 难度分级（0fffff=0 / 000320=1 / 000032=2）",
                  r_clean[0] == 0 and r_warn[0] == 1 and r_deg[0] == 2, f"{r_clean} / {r_warn} / {r_deg}")

            orig_intel = h.probe_account_intelligence
            orig_ping = h._send_codex_ping
            try:
                h.probe_account_intelligence = lambda at, aid, **kw: {
                    "ok": True, "verdict": "clean", "verdict_label": "满血纯净",
                    "plan": "pro", "pow_difficulty": "0fffff", "pow_label": "0fffff (低难度·纯净)",
                    "turnstile_required": False, "persona": "chatgpt-paid",
                    "models_preview": "gpt-5.4, o3", "detail": "PoW=0fffff · 模型正常", "latency_ms": 180,
                }
                ev = run_capture(h.do_probe_intelligence, {
                    "accounts": [{"label": "a", "email": "rt@example.com", "access_token": "AT_X", "refresh_token": "rt_demo", "account_id": "acct_r"}],
                    "options": {"test_mode": "pow"},
                })
                r = [e for e in ev if e.get("type") == "result"][0]
                check("probe_intelligence 返回 PoW 难度与满血结论",
                      r.get("ok") is True and r.get("verdict") == "clean" and r.get("pow_difficulty") == "0fffff", str(r))

                # 鹈鹕 SVG 提取、安全净化与分级
                dirty_svg = '```svg\n<svg viewBox="0 0 600 400" onclick="alert(1)"><script>evil()</script>' + "".join(f'<circle cx="{i*20}" cy="200" r="10"/>' for i in range(20)) + ('<path d="M0 0 L100 100"/>' * 20) + '</svg>\n```'
                clean_svg, svg_st = h._extract_svg(dirty_svg)
                check("_extract_svg 提取并剥离 script/onclick 且评为 rich",
                      svg_st["valid"] and svg_st["grade"] == "rich" and "<script" not in clean_svg.lower() and "onclick" not in clean_svg.lower() and "xmlns=" in clean_svg,
                      f"{svg_st} len={len(clean_svg)}")
                empty_svg, bad_st = h._extract_svg("sorry I cannot draw")
                check("_extract_svg 缺失 SVG 时标记 fail", (not bad_st["valid"]) and bad_st["grade"] == "fail" and empty_svg == "", str(bad_st))

                # 逻辑盲测题自动判卷
                ok1, ans1, _ = h._grade_logic_reply("经过不变量推导，最终结果为 <answer>1600</answer>")
                ok2, ans2, _ = h._grade_logic_reply("答案是 <answer>1400</answer>")
                ok3, ans3, _ = h._grade_logic_reply("Step 1... Final integer:\n1600")
                check("_grade_logic_reply 准确判分（1600 通过 / 1400 失败 / 末行回退）",
                      ok1 and ans1 == "1600" and (not ok2) and ans2 == "1400" and ok3 and ans3 == "1600",
                      f"{ok1}/{ans1}, {ok2}/{ans2}, {ok3}/{ans3}")

                # 透传 test_mode / model / reasoning_effort / custom_prompt
                captured_intel = []
                def fake_intel_cap(at, aid, **kw):
                    captured_intel.append(kw)
                    return {
                        "ok": True, "test_mode": kw.get("test_mode"), "verdict": "clean", "verdict_label": "构图丰富",
                        "plan": "pro", "pow_difficulty": "0fffff", "pow_label": "0fffff (低难度·纯净)",
                        "deep_model": kw.get("model") or "gpt-5.4", "svg_code": clean_svg,
                        "svg_elements": svg_st["elements"], "svg_grade": "rich",
                        "reasoning_tokens": 512, "output_tokens": 1240, "detail": "鹈鹕SVG:构图丰富", "latency_ms": 2400,
                    }
                h.probe_account_intelligence = fake_intel_cap
                ev = run_capture(h.do_probe_intelligence, {
                    "accounts": [
                        {"label": "a1", "email": "a1@example.com", "access_token": "AT_X", "refresh_token": "rt_demo", "account_id": "acct_1"},
                        {"label": "a2", "email": "a2@example.com", "access_token": "AT_X", "refresh_token": "rt_demo", "account_id": "acct_2"},
                        {"label": "a3", "email": "a3@example.com", "access_token": "AT_X", "refresh_token": "rt_demo", "account_id": "acct_3"},
                    ],
                    "options": {"test_mode": "pelican", "model": "gpt-6.3-astra", "reasoning_effort": "xhigh", "concurrency": 3, "delay_min": 0, "delay_max": 0},
                })
                res_intel = [e for e in ev if e.get("type") == "result"]
                prog_intel = [e for e in ev if e.get("type") == "progress"]
                check("do_probe_intelligence 并发 3 透传 pelican/gpt-6.3-astra/xhigh 并携带 label",
                      len(res_intel) == 3 and all(x.get("ok") is True and x.get("reasoning_tokens") == 512 for x in res_intel)
                      and all(bool(p.get("label")) for p in prog_intel)
                      and len(captured_intel) == 3 and captured_intel[0].get("model") == "gpt-6.3-astra"
                      and captured_intel[0].get("reasoning_effort") == "xhigh",
                      str(captured_intel))

                wake_calls = []
                def fake_wake_ping(at, aid, **kw):
                    wake_calls.append(kw)
                    return {"ok": True, "http_status": 200, "model": "gpt-5.6-luna", "reply": "OK", "latency_ms": 210}
                h._send_codex_ping = fake_wake_ping
                h.probe_usage_and_subscription = lambda at, aid, **kw: {
                    "ok": True, "auth_status": "ok", "auth_detail": "",
                    "plan": "pro", "subscription_until": "2027-02-01",
                    "five_hour_used": 1.0, "five_hour_resets_at": "2026-12-16 02:50",
                    "weekly_used": 12.0, "weekly_resets_at": "2026-12-22 21:50",
                }
                ev = run_capture(h.do_wake_accounts, {
                    "accounts": [
                        {"label": "w1", "email": "w1@example.com", "access_token": "AT_X", "refresh_token": "rt_demo", "account_id": "acct_1"},
                        {"label": "w2", "email": "w2@example.com", "access_token": "AT_X", "refresh_token": "rt_demo", "account_id": "acct_2"},
                    ],
                    "options": {"wake_mode": "ping", "concurrency": 2, "delay_min": 0, "delay_max": 0},
                })
                wres = [e for e in ev if e.get("type") == "result"]
                check("wake_accounts 并发 2 默认最低模型(prefer_cheapest+low+hi)唤醒并返回 5h 刷新时间",
                      len(wres) == 2 and all(x.get("ok") is True and x.get("wake_model") == "gpt-5.6-luna" and x.get("five_hour_resets_at") == "2026-12-16 02:50" for x in wres)
                      and len(wake_calls) == 2 and all(c.get("prefer_cheapest") is True and c.get("reasoning_effort") == "low" and c.get("prompt") == "hi" for c in wake_calls),
                      str(wake_calls))

                # 回归测试：唤醒 ping 成功但 wham/usage 偶发失败时，绝不可误判为「唤醒失败」
                h.probe_usage_and_subscription = lambda at, aid="", proxy="", timeout=15, log=None: {"ok": False, "auth_status": "error", "http_status": 0}
                ev_wf = run_capture(h.do_wake_accounts, {
                    "accounts": [{"label": "w_ok", "email": "wok@example.com", "access_token": "AT_X", "refresh_token": "rt_demo", "account_id": "acct_1"}],
                    "options": {"wake_mode": "ping", "delay_min": 0, "delay_max": 0},
                })
                wf_res = [e for e in ev_wf if e.get("type") == "result"]
                check("wake_accounts 唤醒成功但倒计时查询超时时仍返回 ok=True 且 auth_status=ok",
                      len(wf_res) == 1 and wf_res[0].get("ok") is True and wf_res[0].get("auth_status") == "ok" and "已唤醒" in wf_res[0].get("wake_detail", ""),
                      str(wf_res))

                # 回归测试：_send_codex_ping 遇到 SSE 临时上游错误（Our servers...）时自动回退下一个低耗模型并成功
                import curl_cffi.requests as _cffi_req
                orig_post_ping = _cffi_req.post
                ping_models = []
                class _FakeResp:
                    def __init__(self, code, text):
                        self.status_code = code
                        self.text = text
                def _fake_post_fallback(url, **kw):
                    mdl = (kw.get("json") or {}).get("model", "")
                    ping_models.append(mdl)
                    if len(ping_models) == 1:
                        return _FakeResp(200, 'data: {"type":"response.failed","response":{"error":{"message":"Our servers are currently experiencing high demand"}}}\n')
                    return _FakeResp(200, f'data: {{"type":"response.completed","response":{{"model":"{mdl}","output":[{{"content":[{{"text":"OK"}}]}}]}}}}\n')
                try:
                    _cffi_req.post = _fake_post_fallback
                    pr = orig_ping("AT_X", "acct_1", prompt="hi", prefer_cheapest=True, reasoning_effort="low", timeout=5)
                    check("_send_codex_ping 遇到 Our servers 上游抖动自动回退下一个模型并成功",
                          pr.get("ok") is True and len(ping_models) == 2 and ping_models[0] != ping_models[1],
                          f"models={ping_models} pr={pr}")
                finally:
                    _cffi_req.post = orig_post_ping

                # 网络全挂时 probe_usage_and_subscription & probe_account_intelligence(pow) 必须返回 ok=False
                import curl_cffi.requests as _cffi_req
                orig_get, orig_post = _cffi_req.get, _cffi_req.post
                def _boom(*a, **k):
                    raise ConnectionError("simulated network down")
                try:
                    _cffi_req.get = _boom
                    _cffi_req.post = _boom
                    pu = orig_probe("AT_X", "acct_1", timeout=1)
                    pi = orig_intel("AT_X", "acct_1", test_mode="pow", timeout=1)
                    check("全接口网络失败时 probe_usage 返回 ok=False", pu.get("ok") is False and pu.get("auth_status") == "error", str(pu))
                    check("全接口网络失败时 PoW 测智返回 ok=False 而非满血纯净", pi.get("ok") is False and pi.get("verdict") == "error", str(pi))
                finally:
                    _cffi_req.get, _cffi_req.post = orig_get, orig_post
            finally:
                h.probe_account_intelligence = orig_intel
                h._send_codex_ping = orig_ping
        finally:
            h.login_codex_oauth_with_password = orig_oauth
            h.refresh_oauth_tokens = orig_rt
            h.probe_usage_and_subscription = orig_probe
    finally:
        protocol_login.login_with_password = orig_login
        rebind.rebind_account = orig_rebind

    print("[2c] rebind_email（自动取码 / 手动填码）与 logout_all")
    orig_begin = email_rebind.begin_email_rebind
    orig_wait = email_rebind.wait_for_mail_code
    orig_verify = email_rebind.verify_email_rebind
    orig_manual = h._read_manual_code
    orig_ps = protocol_login.ProtocolSession
    orig_logout_devices = chatgpt_ops.logout_all_devices
    try:
        verified = {}
        class FakeMailSession:
            pass
        def fake_begin(**kw):
            if kw.get("stage_cb"):
                kw["stage_cb"]("协议登录")
                kw["stage_cb"]("向新邮箱发送验证码")
            return FakeMailSession()
        def fake_wait(new_email, client_id, refresh_token, **kw):
            return "654321", refresh_token + "-rotated", ""
        def fake_verify(session, code):
            verified["code"] = code
            return {"ok": True}
        email_rebind.begin_email_rebind = fake_begin
        email_rebind.wait_for_mail_code = fake_wait
        email_rebind.verify_email_rebind = fake_verify

        ev = run_capture(h.do_rebind_email, {
            "accounts": [{
                "email": "old@example.com", "password": "pw", "totp_secret": OLD,
                "new_email": "new@outlook.com", "new_client_id": "cid-1", "new_refresh_token": "R" * 30,
            }],
            "options": {"workers": 1, "delay_min": 0, "delay_max": 0, "mail_wait_seconds": 10, "mail_poll_seconds": 1},
        })
        r = [e for e in ev if e.get("type") == "result"][0]
        check("自动取码：发出 email_code_sent 并成功换绑",
              r.get("ok") is True and r.get("email") == "old@example.com" and r.get("new_email") == "new@outlook.com"
              and verified.get("code") == "654321" and r.get("mail_refresh_token") == "R" * 30 + "-rotated"
              and any(e.get("type") == "email_code_sent" and e.get("mode") == "auto" for e in ev), str(r))

        verified.clear()
        wait_called = {"n": 0}
        def fake_wait_forbid(*a, **kw):
            wait_called["n"] += 1
            return "", "", "should not wait"
        email_rebind.wait_for_mail_code = fake_wait_forbid
        h._read_manual_code = lambda: "112233"
        ev = run_capture(h.do_rebind_email, {
            "accounts": [{"email": "m@example.com", "password": "pw", "totp_secret": OLD, "new_email": "m-new@outlook.com"}],
            "options": {"workers": 1, "delay_min": 0, "delay_max": 0, "mail_mode": "manual"},
        })
        r = [e for e in ev if e.get("type") == "result"][0]
        check("手动填码：发出 email_awaiting_code 并用 stdin 验证码完成换绑",
              r.get("ok") is True and verified.get("code") == "112233" and wait_called["n"] == 0
              and any(e.get("type") == "email_awaiting_code" for e in ev), str(ev))

        def fake_begin_ineligible(**kw):
            raise email_rebind.EmailRebindError("该账号当前不能换绑邮箱 (type=org)", code="NOT_ELIGIBLE")
        email_rebind.begin_email_rebind = fake_begin_ineligible
        ev = run_capture(h.do_rebind_email, {
            "accounts": [{"email": "no@example.com", "password": "pw", "totp_secret": OLD, "new_email": "x@outlook.com"}],
            "options": {"workers": 1, "delay_min": 0, "delay_max": 0, "mail_mode": "manual"},
        })
        r = [e for e in ev if e.get("type") == "result"][0]
        check("不可换绑账号错误码透传",
              r.get("ok") is False and r.get("error_code") == "NOT_ELIGIBLE", str(r))

        protocol_login.ProtocolSession = lambda **kw: SimpleNamespace(device_id="d", profile={})
        protocol_login.login_with_password = lambda **kw: SimpleNamespace(
            session={"accessToken": "AT_LOGOUT", "account": {"planType": "plus"}}, session_token="ST")
        chatgpt_ops.logout_all_devices = lambda client, log=None: 3
        ev = run_capture(h.do_logout_all, {
            "accounts": [{"email": "out@example.com", "password": "pw", "totp_secret": OLD}],
            "options": {"workers": 1, "delay_min": 0, "delay_max": 0},
        })
        r = [e for e in ev if e.get("type") == "result"][0]
        check("logout_all 透传登出设备数",
              r.get("ok") is True and r.get("logged_out_devices") == 3 and r.get("session_cleared") is True, str(r))
    finally:
        email_rebind.begin_email_rebind = orig_begin
        email_rebind.wait_for_mail_code = orig_wait
        email_rebind.verify_email_rebind = orig_verify
        h._read_manual_code = orig_manual
        protocol_login.ProtocolSession = orig_ps
        chatgpt_ops.logout_all_devices = orig_logout_devices

    print("[3] CLI 事件协议（子进程）")
    script = str(HERE / "codexpanel_helper.py")
    p = subprocess.run([sys.executable, script], input='{"op":"check_env"}',
                       capture_output=True, text=True, encoding="utf-8", timeout=60)
    lines = [json.loads(x) for x in p.stdout.splitlines() if x.strip()]
    check("check_env 返回 env 事件与 python_version",
          p.returncode == 0 and len(lines) == 1 and lines[0].get("type") == "env"
          and bool(lines[0].get("python_version")), f"rc={p.returncode} out={p.stdout!r}")

    p = subprocess.run([sys.executable, script], input='{"op":"nope","accounts":[{"email":"x@y.z"}]}',
                       capture_output=True, text=True, encoding="utf-8", timeout=60)
    lines = [json.loads(x) for x in p.stdout.splitlines() if x.strip()]
    check("未知 op 返回 fatal 且退出码非 0",
          p.returncode == 2 and any(x.get("type") == "fatal" for x in lines), f"rc={p.returncode} out={p.stdout!r} err={p.stderr[-200:]!r}")
    p = subprocess.run([sys.executable, script], input='{"op":"extract_at","accounts":[]}',
                       capture_output=True, text=True, encoding="utf-8", timeout=60)
    lines = [json.loads(x) for x in p.stdout.splitlines() if x.strip()]
    check("空 accounts 返回 fatal", p.returncode == 2 and any(x.get("type") == "fatal" for x in lines),
          f"rc={p.returncode} out={p.stdout!r}")
    p = subprocess.run([sys.executable, script], input='not json',
                       capture_output=True, text=True, encoding="utf-8", timeout=60)
    check("非法 JSON 返回 fatal", p.returncode == 2 and "fatal" in p.stdout, f"rc={p.returncode} out={p.stdout!r}")

    print(f"\n结果：{PASS} 通过 / {FAIL} 失败")
    return 0 if FAIL == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
