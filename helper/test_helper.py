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
from gpt2fa import protocol_login, rebind  # noqa: E402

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
    print("[0] 工具函数（norm_proxy / clean_secret / ASCII CA 防 curl(77)）")
    import os as _os
    ca_path = h._ensure_ascii_ca_bundle()
    check("Windows 中文用户名下 CA 证书路径为纯 ASCII 且可读",
          (_os.name != "nt") or (bool(ca_path) and ca_path.isascii() and _os.path.isfile(ca_path)),
          f"ca={ca_path!r}")
    check("norm_proxy host:port", h.norm_proxy("127.0.0.1:7890") == "http://127.0.0.1:7890")
    check("norm_proxy host:port:user:pass",
          h.norm_proxy("p.example:8080:u@1:p:2") == "http://u%401:p%3A2@p.example:8080")
    check("norm_proxy socks5 透传", h.norm_proxy("socks5://127.0.0.1:1080") == "socks5://127.0.0.1:1080")
    check("norm_proxy user:pass@host:port", h.norm_proxy("u:p@127.0.0.1:8080") == "http://u:p@127.0.0.1:8080")
    check("clean_secret 去空白与短横", h.clean_secret("gezd-gnbv gy3t qojq") == "GEZDGNBVGY3TQOJQ")
    check("clean_secret 解析 otpauth URI",
          h.clean_secret(f"otpauth://totp/OpenAI:a@b.com?secret={OLD}&issuer=OpenAI") == OLD)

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

                # browser_oauth 工具函数与 do_codex_oauth_browser（Mock，不弹真窗）
                import browser_oauth as bo
                p_arg, p_u, p_p = bo._parse_proxy_for_browser("socks5h://user%401:pa%23ss@127.0.0.1:7890")
                check("browser_oauth 代理拆分支持 socks5h 与账号密码解码",
                      p_arg == "socks5://127.0.0.1:7890" and p_u == "user@1" and p_p == "pa#ss",
                      f"{p_arg} {p_u} {p_p}")
                check("browser_oauth 识别明确密码错误",
                      "密码" in bo._is_fatal_auth_error(["Wrong email or password"], ""), "fatal err")
                check("browser_oauth 定位本机 Edge 或 Chrome",
                      bool(bo.find_browser_exe("edge")[0]), str(bo.find_browser_exe("edge")))

                orig_run_bo = bo.run_browser_oauth_single
                try:
                    def _fake_browser_oauth(**kw):
                        if kw.get("stage_cb"):
                            kw["stage_cb"]("模拟 Edge 无痕完成")
                        # 实际调用传入的 pkce_pair_fn 与 totp_code_fn，确保无未导入符号
                        v, ch, st = kw["pkce_pair_fn"]()
                        code6 = kw["totp_code_fn"](kw["totp_secret"])
                        assert len(v) > 20 and len(ch) > 20 and len(st) > 10 and len(code6) == 6 and code6.isdigit()
                        return {
                            "access_token": "eyJ.at.browser",
                            "id_token": "eyJ.id.browser",
                            "refresh_token": "rt_browser_1",
                            "account_id": "acct_browser_1",
                            "email": kw["email"],
                            "plan": "plus",
                        }
                    bo.run_browser_oauth_single = _fake_browser_oauth
                    h.probe_usage_and_subscription = lambda at, acct_id, **kw: {
                        "ok": True, "plan": "plus", "subscription_until": "2027-01-01",
                        "five_hour_used": 12.0, "five_hour_resets_at": "2026-12-17 15:00",
                        "weekly_used": 5.0, "weekly_resets_at": "2026-12-23 00:00",
                        "auth_status": "ok", "auth_detail": "",
                    }
                    ev_bo = run_capture(h.do_codex_oauth_browser, {
                        "op": "codex_oauth_browser",
                        "options": {"browser": "edge", "delay_min": 0, "delay_max": 0},
                        "accounts": [{"email": "edge@example.com", "password": "pw", "totp_secret": "JBSWY3DPEHPK3PXP"}],
                    })
                    bo_res = [e for e in ev_bo if e.get("type") == "result"]
                    check("do_codex_oauth_browser 产出完整三件套 Token 与配额",
                          len(bo_res) == 1 and bo_res[0].get("ok") is True
                          and bo_res[0].get("op") == "codex_oauth_browser"
                          and bo_res[0].get("refresh_token") == "rt_browser_1"
                          and bo_res[0].get("five_hour_used") == 12.0,
                          f"res={bo_res}")

                    # 测试 do_extract_browser 与 do_rebind_browser（Mock）
                    orig_ext_bo = bo.run_browser_extract_at_single
                    orig_reb_bo = bo.run_browser_rebind_2fa_single
                    try:
                        def _fake_ext_bo(**kw):
                            code6 = kw["totp_code_fn"](kw["totp_secret"])
                            assert len(code6) == 6 and code6.isdigit()
                            return {"access_token": "eyJ.at.web", "session_token": "st_web", "plan": "plus", "expires": "2027-01-01"}
                        def _fake_reb_bo(**kw):
                            code6 = kw["totp_code_fn"](kw["totp_secret"])
                            assert len(code6) == 6 and code6.isdigit()
                            if kw.get("on_enrolled"): kw["on_enrolled"]("NEWSEC2222222222")
                            if kw.get("on_activated"): kw["on_activated"]("NEWSEC2222222222")
                            return {
                                "ok": True, "rebind_ok": True, "verified_via_mfa_info": True,
                                "new_totp_secret": "NEWSEC2222222222", "old_factor_ids": ["f1"],
                                "conversations_cleared": 2, "logged_out_devices": 1,
                                "plan": "plus", "session_cleared": True, "elapsed_seconds": 9.5,
                            }
                        bo.run_browser_extract_at_single = _fake_ext_bo
                        bo.run_browser_rebind_2fa_single = _fake_reb_bo
                        ev_eb = run_capture(h.do_extract_browser, {
                            "op": "extract_at_browser",
                            "options": {"browser": "edge", "delay_min": 0, "delay_max": 0},
                            "accounts": [{"email": "eb@example.com", "password": "pw", "totp_secret": "JBSWY3DPEHPK3PXP"}],
                        })
                        eb_res = [e for e in ev_eb if e.get("type") == "result"]
                        check("do_extract_browser 正常提取 AT 与套餐",
                              len(eb_res) == 1 and eb_res[0].get("ok") is True
                              and eb_res[0].get("op") == "extract_at_browser"
                              and eb_res[0].get("access_token") == "eyJ.at.web",
                              f"res={eb_res}")
                        ev_rb = run_capture(h.do_rebind_browser, {
                            "op": "rebind_2fa_browser",
                            "options": {"browser": "edge", "delay_min": 0, "delay_max": 0},
                            "accounts": [{"email": "rb@example.com", "password": "pw", "totp_secret": "JBSWY3DPEHPK3PXP"}],
                        })
                        rb_types = [e.get("type") for e in ev_rb]
                        rb_res = [e for e in ev_rb if e.get("type") == "result"]
                        check("do_rebind_browser 依次发出 enrolled/activated/result 并输出最新 2FA 行",
                              "enrolled" in rb_types and "activated" in rb_types
                              and rb_types.index("enrolled") < rb_types.index("activated")
                              and len(rb_res) == 1 and rb_res[0].get("rebind_ok") is True
                              and rb_res[0].get("line") == "rb@example.com----pw----NEWSEC2222222222",
                              f"types={rb_types} res={rb_res}")
                    finally:
                        bo.run_browser_extract_at_single = orig_ext_bo
                        bo.run_browser_rebind_2fa_single = orig_reb_bo

                    # 测试共用 revoke_other_devices：绝不踢出 is_current_device=True
                    from gpt2fa import chatgpt_ops as _ops_rk
                    revoked_sids = []
                    class _FakeSessClient:
                        log = staticmethod(lambda _m: None)
                        def sessions(self):
                            return {"devices": [
                                {"session_id": "cur_1", "is_current_device": True, "display_name": "Me"},
                                {"session_id": "oth_1", "is_current_device": False, "display_name": "Other1"},
                                {"session_id": "oth_2", "is_current_device": False, "display_name": "Other2"},
                            ]}
                        def call(self, method, url, body=None, **kw):
                            if method == "DELETE" and body and body.get("session_id"):
                                revoked_sids.append(body["session_id"])
                                return 200, {"ok": True}
                            return 405, {}
                    rk_ok = _ops_rk.revoke_other_devices(_FakeSessClient())
                    check("共用 revoke_other_devices 仅踢非当前设备（绝不踢自己）",
                          rk_ok["revoked"] == 2 and revoked_sids == ["oth_1", "oth_2"] and "cur_1" not in revoked_sids,
                          f"rk={rk_ok} sids={revoked_sids}")

                    print("[2e] 2FA 换绑 P0 + P1 核心保护单测")
                    import base64
                    import time as _time
                    from gpt2fa import chatgpt_ops as ops

                    def _make_jwt(pwd_age_sec: int) -> str:
                        hdr = base64.urlsafe_b64encode(b'{"alg":"none"}').rstrip(b"=").decode()
                        now_ms = int(_time.time() * 1000) - int(pwd_age_sec * 1000)
                        pl = json.dumps({"pwd_auth_time": now_ms, "https://api.openai.com/auth": {"chatgpt_account_id": "acct_t"}}).encode()
                        b64 = base64.urlsafe_b64encode(pl).rstrip(b"=").decode()
                        return f"{hdr}.{b64}.sig"

                    # P0-1: 180s 窗口剩余不足 25s 时，在禁用旧因子前直接中止，绝不删除旧 2FA
                    class _ExpiredWindowClient:
                        def __init__(self, age_sec: int):
                            self.access_token = _make_jwt(age_sec)
                            self.log = lambda _m: None
                            self.disabled = 0
                        def mfa_info(self):
                            return {"mfa_enabled": True, "factors": {"totp": [{"id": "old_f1"}]}}
                        def disable_totp(self, fid):
                            self.disabled += 1

                    c_exp = _ExpiredWindowClient(165)  # 仅剩 15s < 25s
                    got_exp = False
                    try:
                        ops.rebind_totp(c_exp)
                    except ops.PwdAuthExpired:
                        got_exp = True
                    check("P0-1: 180s 窗口不足 25s 直接退出且不删旧因子",
                          got_exp and c_exp.disabled == 0, f"got_exp={got_exp} disabled={c_exp.disabled}")

                    # P0-4: 旧因子已删但 enroll 失败 -> 抛出 RebindFactorClearedError 且不覆盖本地旧密钥
                    class _ClearedEnrollFailClient:
                        def __init__(self):
                            self.access_token = _make_jwt(10)
                            self.log = lambda _m: None
                        def mfa_info(self):
                            return {"mfa_enabled": True, "factors": {"totp": [{"id": "old_f1"}]}}
                        def totp_factors(self):
                            return [{"id": "old_f1"}]
                        def disable_totp(self, fid):
                            return {}
                        def enroll_totp(self):
                            raise ops.OpsError("enroll 500", code="http_500", status=500)

                    got_cleared = False
                    try:
                        ops.rebind_totp(_ClearedEnrollFailClient())
                    except ops.RebindFactorClearedError as exc:
                        got_cleared = (exc.code == "mfa_cleared_enroll_failed" and exc.old_factor_ids == ["old_f1"])
                    check("P0-4: 旧因子已删但注册失败抛 RebindFactorClearedError", got_cleared)

                    # P0-3 + P1-1: 激活明确返回 400 时不重复查 mfa_info；PendingActivation 时同会话 rescue_activate_totp 抢救成功
                    class _RescueClient:
                        def __init__(self):
                            self.access_token = _make_jwt(10)
                            self.log = lambda _m: None
                            self.mfa_calls = 0
                            self.act_calls = 0
                        def mfa_info(self):
                            self.mfa_calls += 1
                            return {"mfa_enabled": True, "factors": {"totp": [{"id": "old_f1"}]}}
                        def totp_factors(self):
                            self.mfa_calls += 1
                            return [{"id": "old_f1"}]
                        def disable_totp(self, fid):
                            return {}
                        def enroll_totp(self):
                            return {"secret": NEW, "session_id": "sess_rescue_1"}
                        def activate_totp(self, sid, code):
                            self.act_calls += 1
                            if self.act_calls <= 3:
                                return False, {"_http_status": 400, "detail": "invalid_code"}
                            return True, {"_http_status": 200, "activated": True}

                    rc = _RescueClient()
                    pend_exc = None
                    try:
                        ops.rebind_totp(rc)
                    except ops.RebindPendingActivation as exc:
                        pend_exc = exc
                    check("P1-1: 明确 400 失败路径不额外查 mfa_info（仅初始 1 次）",
                          pend_exc is not None and pend_exc.session_id == "sess_rescue_1" and rc.mfa_calls == 1,
                          f"pend={pend_exc} mfa_calls={rc.mfa_calls}")
                    ok_rescue, _ = ops.rescue_activate_totp(rc, pend_exc.session_id, pend_exc.secret)
                    check("P0-3: PendingActivation 同会话 rescue_activate_totp 用原 session_id 抢救成功",
                          ok_rescue is True and rc.act_calls == 4, f"ok={ok_rescue} calls={rc.act_calls}")

                    # P1-4: verify_or_recover_totp 核验已激活时不再重新生成新密钥
                    class _AlreadyActiveClient:
                        def __init__(self):
                            self.access_token = _make_jwt(10)
                            self.log = lambda _m: None
                            self.enrolled = 0
                        def mfa_info(self):
                            return {"mfa_enabled": True, "factors": {"totp": [{"id": "active_f9"}]}}
                        def enroll_totp(self):
                            self.enrolled += 1
                            return {"secret": NEW, "session_id": "s"}
                    aac = _AlreadyActiveClient()
                    rec_info = ops.verify_or_recover_totp(aac)
                    check("P1-4: 服务端已激活时 verify_or_recover_totp 直接确认且不重新生成密钥",
                          rec_info["status"] == "already_active" and rec_info["new_secret"] == "" and aac.enrolled == 0,
                          str(rec_info))

                    # P1-5: 共用 revoke_other_devices 遇到 405 立即停止不反复重试，且绝不踢当前设备
                    call_cnt = [0]
                    class _LimitedSessClient:
                        log = staticmethod(lambda _m: None)
                        def sessions(self):
                            return {"devices": [
                                {"session_id": "cur", "is_current_device": True},
                                {"session_id": "o1", "is_current_device": False},
                                {"session_id": "o2", "is_current_device": False},
                            ]}
                        def call(self, method, url, body=None, **kw):
                            call_cnt[0] += 1
                            return 405, {}
                    rk405 = ops.revoke_other_devices(_LimitedSessClient())
                    check("P1-5: 共用 revoke_other_devices 遇 405 仅试 1 次即停、supported=False",
                          call_cnt[0] == 1 and rk405["supported"] is False and rk405["other_devices"] == 2 and rk405["revoked"] == 0,
                          f"calls={call_cnt[0]} res={rk405}")

                    # P0-5: 协议模式 do_recover_2fa 与浏览器模式 do_rebind_browser 透传新字段
                    orig_rec_bo = bo.run_browser_recover_2fa_single
                    try:
                        bo.run_browser_recover_2fa_single = lambda **kw: {
                            "ok": True, "status": "already_active", "new_totp_secret": "", "rebind_ok": True, "elapsed_seconds": 3.2
                        }
                        ev_rec = run_capture(lambda r: h.do_recover_2fa(r, use_browser=True), {
                            "op": "recover_2fa_browser",
                            "options": {"browser": "edge", "delay_min": 0, "delay_max": 0},
                            "accounts": [{"email": "rec@example.com", "password": "pw", "totp_secret": OLD}],
                        })
                        rec_r = [e for e in ev_rec if e.get("type") == "result"]
                        check("do_recover_2fa (browser) 正常返回 already_active",
                              len(rec_r) == 1 and rec_r[0].get("ok") is True and rec_r[0].get("recover_status") == "already_active",
                              str(rec_r))
                    finally:
                        bo.run_browser_recover_2fa_single = orig_rec_bo

                    print("[2f] 无痕浏览器 UI 改密 (change_password_browser) 调度与防泄密/停批单测")
                    orig_chgpwd = bo.run_browser_change_password_single
                    try:
                        # 1) 成功路径：校验明文新密码绝不出现在任何 log/stage/result 事件里
                        secret_new_pw = "Super$Secret!NewPwd2026#9"
                        def _fake_chgpwd_ok(**kw):
                            if kw.get("stage_cb"):
                                kw["stage_cb"]("提交新密码并监听响应")
                            if kw.get("log_cb"):
                                # 即使底层意外拼接了新密码，do_change_password_browser 也必须脱敏屏蔽
                                kw["log_cb"](f"debug leak check {kw['new_password']}")
                            return {
                                "ok": True, "password_changed": True, "verified": True,
                                "access_token": "eyJ.fresh.at", "session_token": "st_fresh",
                                "plan": "plus", "error": "", "error_code": "", "elapsed_seconds": 12.3,
                            }
                        bo.run_browser_change_password_single = _fake_chgpwd_ok
                        ev_cp = run_capture(h.do_change_password_browser, {
                            "op": "change_password_browser",
                            "options": {"browser": "edge", "delay_min": 0, "delay_max": 0},
                            "accounts": [{"email": "cp@example.com", "password": "oldPw", "new_password": secret_new_pw, "totp_secret": OLD}],
                        })
                        cp_res = [e for e in ev_cp if e.get("type") == "result"]
                        raw_ev_dump = json.dumps(ev_cp, ensure_ascii=False)
                        check("change_password_browser 成功返回 verified=True 且明文新密码绝不泄漏到任何事件/日志",
                              len(cp_res) == 1 and cp_res[0].get("ok") is True and cp_res[0].get("verified") is True
                              and secret_new_pw not in raw_ev_dump,
                              f"res={cp_res}")

                        # 2) password_state_unknown 必须立即中止整个批量，跳过后续账号
                        seen_emails = []
                        def _fake_chgpwd_unknown(**kw):
                            seen_emails.append(kw["email"])
                            return {
                                "ok": False, "password_changed": False, "verified": False,
                                "error": "状态无法确认", "error_code": "password_state_unknown", "elapsed_seconds": 8.0,
                            }
                        bo.run_browser_change_password_single = _fake_chgpwd_unknown
                        ev_unk = run_capture(h.do_change_password_browser, {
                            "op": "change_password_browser",
                            "options": {"browser": "edge", "delay_min": 0, "delay_max": 0, "circuit_breaker_limit": 6},
                            "accounts": [
                                {"email": "u1@example.com", "password": "p1", "new_password": "NewPassword!2026#1111", "totp_secret": OLD},
                                {"email": "u2@example.com", "password": "p2", "new_password": "NewPassword!2026#2222", "totp_secret": OLD},
                            ],
                        })
                        has_cb = any(e.get("type") == "circuit_break" and e.get("remaining") == 1 for e in ev_unk)
                        check("password_state_unknown 立即停止批量并保护第 2 个账号",
                              seen_emails == ["u1@example.com"] and has_cb,
                              f"seen={seen_emails} ev={ev_unk}")

                        # 3) 连续 verification_required 达到阈值触发熔断
                        seen_v = []
                        def _fake_chgpwd_ver(**kw):
                            seen_v.append(kw["email"])
                            return {"ok": False, "error": "触发人机验证", "error_code": "verification_required", "elapsed_seconds": 4.0}
                        bo.run_browser_change_password_single = _fake_chgpwd_ver
                        ev_ver = run_capture(h.do_change_password_browser, {
                            "op": "change_password_browser",
                            "options": {"browser": "edge", "delay_min": 0, "delay_max": 0, "circuit_breaker_limit": 2},
                            "accounts": [
                                {"email": "v1@example.com", "password": "p1", "new_password": "NewPassword!2026#1111", "totp_secret": OLD},
                                {"email": "v2@example.com", "password": "p2", "new_password": "NewPassword!2026#2222", "totp_secret": OLD},
                                {"email": "v3@example.com", "password": "p3", "new_password": "NewPassword!2026#3333", "totp_secret": OLD},
                            ],
                        })
                        has_vcb = any(e.get("type") == "circuit_break" and e.get("remaining") == 1 for e in ev_ver)
                        check("连续 2 次 verification_required 触发熔断保护第 3 个账号",
                              seen_v == ["v1@example.com", "v2@example.com"] and has_vcb,
                              f"seen={seen_v}")
                    finally:
                        bo.run_browser_change_password_single = orig_chgpwd

                    print("[2g] 并发 fetch_quota + 代理池轮换 & SOCKS5 exchange_oauth_code")
                    seen_q_proxies = {}
                    def _fake_probe_quota(at, aid, **kw):
                        seen_q_proxies[aid] = kw.get("proxy")
                        return {
                            "ok": True, "auth_status": "ok", "auth_detail": "",
                            "plan": "plus", "subscription_until": "2027-02-01",
                            "five_hour_used": 10.0, "five_hour_resets_at": "",
                            "weekly_used": 20.0, "weekly_resets_at": "", "http_status": 200,
                        }
                    h.probe_usage_and_subscription = _fake_probe_quota
                    ev_fq = run_capture(h.do_fetch_quota, {
                        "options": {
                            "workers": 3, "delay_min": 0, "delay_max": 0,
                            "proxy_pool": ["http://127.0.0.1:7890", "socks5://127.0.0.1:7891"],
                        },
                        "accounts": [
                            {"label": "q1", "email": "q1@example.com", "account_id": "aid1", "access_token": "AT1", "refresh_token": "rt1"},
                            {"label": "q2", "email": "q2@example.com", "account_id": "aid2", "access_token": "AT2", "refresh_token": "rt2"},
                            {"label": "q3", "email": "q3@example.com", "account_id": "aid3", "access_token": "AT3", "refresh_token": "rt3"},
                        ],
                    })
                    fq_res = [e for e in ev_fq if e.get("type") == "result"]
                    check("fetch_quota 并发 3 全部成功并按代理池轮换",
                          len(fq_res) == 3 and all(x.get("ok") is True for x in fq_res)
                          and seen_q_proxies.get("aid1") == "http://127.0.0.1:7890"
                          and seen_q_proxies.get("aid2") == "socks5://127.0.0.1:7891"
                          and seen_q_proxies.get("aid3") == "http://127.0.0.1:7890",
                          f"proxies={seen_q_proxies}")

                    orig_ex_oauth = h.exchange_oauth_code
                    try:
                        seen_socks = {}
                        def _fake_ex_code(code, verifier, proxy="", timeout=30.0):
                            seen_socks["code"] = code
                            seen_socks["proxy"] = proxy
                            return {
                                "access_token": "AT_SOCKS", "id_token": "ID_SOCKS",
                                "refresh_token": "RT_SOCKS", "account_id": "aid_s",
                                "email": "s@example.com", "plan": "plus",
                            }
                        h.exchange_oauth_code = _fake_ex_code
                        ev_sx = run_capture(h.do_exchange_oauth_code, {
                            "op": "exchange_oauth_code",
                            "code": "ac_123",
                            "code_verifier": "ver_456",
                            "proxy": "socks5h://u:p@127.0.0.1:1080",
                        })
                        sx_res = [e for e in ev_sx if e.get("type") == "oauth_token"]
                        check("do_exchange_oauth_code 透传 SOCKS5 代理并返回完整 oauth_token",
                              len(sx_res) == 1 and sx_res[0].get("ok") is True
                              and sx_res[0].get("refresh_token") == "RT_SOCKS"
                              and seen_socks.get("proxy") == "socks5h://u:p@127.0.0.1:1080",
                              f"res={sx_res} seen={seen_socks}")
                    finally:
                        h.exchange_oauth_code = orig_ex_oauth
                finally:
                    bo.run_browser_oauth_single = orig_run_bo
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
