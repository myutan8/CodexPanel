# -*- coding: utf-8 -*-
"""命令行批量模型指纹检测（CodexPanel 当前快照）。

用法：
    python fingerprint_accounts.py                 # 检测全部活动快照
    python fingerprint_accounts.py --email a@b.com # 只检测指定账号
    python fingerprint_accounts.py --model gpt-6.3-astra --effort low
    python fingerprint_accounts.py --json          # 输出 JSON

每个账号串行采样 3 个“约 300 个 1~355 随机整数”的挑战，再由本机 lmfpd
离线指纹库排序。不做智商/推理题，但每个账号约消耗 3 次短回复额度。
静置中的账号（frozen_accounts.json）会被跳过，不发送任何请求。
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
if HERE not in sys.path:
    sys.path.insert(0, HERE)

import codexpanel_helper as h  # noqa: E402
import model_fingerprint as mf  # noqa: E402
from dormant_guard import is_frozen_account  # noqa: E402
from local_state import accs_dir, data_root, panel_dir  # noqa: E402


def _default_model() -> str:
    cache = os.path.join(os.path.expanduser("~"), ".codex", "models_cache.json")
    try:
        with open(cache, "r", encoding="utf-8") as fh:
            d = json.load(fh)
        ms = d.get("models") if isinstance(d, dict) else d
        for m in ms if isinstance(ms, list) else []:
            if isinstance(m, dict) and str(m.get("slug") or "").strip():
                return str(m["slug"]).strip()
    except Exception:
        pass
    return "gpt-6.3-astra"


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description="CodexPanel 模型指纹检测（lm-detector / Dubias）")
    ap.add_argument("--email", default="", help="只检测指定邮箱")
    ap.add_argument("--model", default="", help="请求模型 slug（默认取 models_cache 首个模型）")
    ap.add_argument("--effort", default="low", help="推理强度（默认 low，降低耗时/消耗）")
    ap.add_argument("--timeout", type=float, default=150.0, help="单个样本超时秒数")
    ap.add_argument("--json", action="store_true", help="输出 JSON")
    args = ap.parse_args(argv)

    try:
        from curl_cffi import requests  # noqa: F401
        import pyotp  # noqa: F401
    except Exception as exc:
        print("缺少依赖 curl_cffi/pyotp: %s" % exc)
        return 2
    model = args.model or _default_model()
    settings = {}
    try:
        with open(os.path.join(panel_dir(), "settings.json"), "r", encoding="utf-8") as fh:
            settings = json.load(fh)
    except Exception:
        settings = {}
    pool = [ln.strip() for ln in str(settings.get("proxy_pool_text") or "").splitlines() if ln.strip() and not ln.strip().startswith("#")]
    default_proxy = str(settings.get("default_proxy") or "").strip()
    files = sorted(f for f in os.listdir(accs_dir()) if f.lower().endswith(".json") and f.lower() != "_last.json") if os.path.isdir(accs_dir()) else []
    results = []
    for idx, fn in enumerate(files):
        path = os.path.join(accs_dir(), fn)
        try:
            with open(path, "r", encoding="utf-8") as fh:
                snap = json.load(fh)
        except Exception:
            continue
        toks = snap.get("tokens") if isinstance(snap.get("tokens"), dict) else {}
        email = str(snap.get("email") or "")
        if args.email and email.lower() != args.email.lower():
            continue
        label = os.path.splitext(fn)[0]
        account = {"label": label, "email": email, "account_id": str(toks.get("account_id") or ""),
                   "access_token": str(toks.get("access_token") or ""), "refresh_token": str(toks.get("refresh_token") or "")}
        if is_frozen_account(account):
            rec = {"label": label, "email": email, "ok": False, "verdict": "frozen", "verdict_label": "已静置", "detail": "跳过：回收站静置保护"}
            results.append(rec)
            if not args.json:
                print("[%s] %s -> 已静置，跳过" % (label, email))
            continue
        proxy = h._pick_proxy(account, default_proxy, pool, idx)
        meta = h._extract_token_meta(account["access_token"])
        if account["refresh_token"] and (not account["access_token"] or not meta.get("exp") or float(meta["exp"]) < time.time() + 300):
            try:
                r = h.refresh_oauth_tokens(account["refresh_token"], proxy=proxy, timeout=40, account_key=email or account["account_id"])
                account["access_token"] = r["access_token"]
                account["refresh_token"] = r["refresh_token"]
                toks["id_token"] = r.get("id_token") or toks.get("id_token") or ""
            except Exception as exc:
                rec = {"label": label, "email": email, "ok": False, "verdict": "error", "verdict_label": "刷新失败", "detail": str(exc)}
                results.append(rec)
                if not args.json:
                    print("[%s] %s -> 刷新失败: %s" % (label, email, str(exc)[:120]))
                continue
        eff = str(args.effort or "low")
        res = mf.run_fingerprint(tokens={"id_token": str(toks.get("id_token") or ""), "access_token": account["access_token"], "refresh_token": account["refresh_token"], "account_id": account["account_id"]},
                                 email=email, account_id=account["account_id"], plan=str(snap.get("plan") or ""),
                                 model=model, effort=eff, proxy=proxy, timeout=args.timeout)
        rec = {"label": label, "email": email, "profile": os.path.basename(fn), "proxy": proxy, "requested_model": model, "effort": eff,
               "ok": bool(res.get("ok")), "verdict": res.get("verdict"), "verdict_label": res.get("verdict_label"),
               "predicted_model": res.get("predicted_model"), "probability": res.get("fingerprint_probability"),
               "used_samples": res.get("fingerprint_used_samples"), "total_samples": res.get("fingerprint_total_samples"),
               "candidates": res.get("fingerprint_candidates"), "detail": res.get("detail"),
               "input_tokens": res.get("input_tokens"), "output_tokens": res.get("output_tokens"),
               "reasoning_tokens": res.get("reasoning_tokens"), "elapsed_ms": res.get("elapsed_ms"),
               "tested_at": time.strftime("%Y-%m-%d %H:%M:%S")}
        results.append(rec)
        if not args.json:
            print("[%s] %s -> %s | %s | samples %s/%s | %s" % (
                label, email, rec["verdict_label"] or "—", rec.get("predicted_model") or "—",
                rec.get("used_samples") or 0, rec.get("total_samples") or 0, rec.get("detail") or ""))
    try:
        out = os.path.join(panel_dir(), "fingerprint_results.json")
        os.makedirs(panel_dir(), exist_ok=True)
        tmp = out + ".tmp.%d" % os.getpid()
        with open(tmp, "w", encoding="utf-8") as fh:
            json.dump({"version": 1, "updated_at": time.strftime("%Y-%m-%d %H:%M:%S"), "model": model, "results": results}, fh, ensure_ascii=False, indent=2)
        os.replace(tmp, out)
    except Exception:
        pass
    if args.json:
        print(json.dumps({"model": model, "results": results}, ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
