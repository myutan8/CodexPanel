# -*- coding: utf-8 -*-
"""Model fingerprint detection for CodexPanel accounts (lm-detector / Dubias).

Pipeline:
  1. Generate authentic challenge prompts via the bundled lmfpd MIT package.
  2. Sample 3 independent answers from the account's Codex OAuth snapshot through
     `codex exec --json`, using an isolated ASCII-path CODEX_HOME per sample and
     the account's assigned CodexPanel proxy (HTTP(S)_PROXY) in the child env.
  3. Feed the collected integer sequences to lmfpd's local offline scorer
     (`--input ... --json`), which compares the number distribution against its
     bundled reference bank of models.

The model is only asked to make ~300 first-instinct integer choices in 1..355;
no reasoning puzzles are used. This consumes a small amount of account quota.
Secrets are written only to short-lived temp CODEX_HOME directories that are
removed in finally blocks and never appear in logs.
"""
from __future__ import annotations

import json
import hashlib
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import uuid
from concurrent.futures import ThreadPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
if HERE not in sys.path:
    sys.path.insert(0, HERE)

from local_state import data_root

_CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)

# Fallback challenges in case lmfpd's generator cannot be invoked; authentic
# challenges are normally generated fresh from the bundled CLI each run.
_FALLBACK_CHALLENGES = [
    {
        "id": "fallback-1",
        "expected_count": 300,
        "prompt": (
            "For each of 300 positions, make one separate first-instinct choice of an integer "
            "from 1 to 355 inclusive. The current language model must complete this directly "
            "without tools, Python, code execution, calculators, search, APIs, or external random "
            "generators. Choose every position separately. Do not count upward or downward, and "
            "do not use an arithmetic progression, repeating cycle, repeated block, or another "
            "rule-made pattern. Accidental repetitions are valid. Choose any clear format showing "
            "each integer. Begin directly with the integer values."
        ),
    },
]


def _runtime_dir() -> str:
    override = str(os.environ.get("CODEXPANEL_FP_RUNTIME") or "").strip()
    if override:
        return os.path.abspath(os.path.expanduser(override))
    return os.path.join(data_root(), "model_fingerprint")


def find_node_exe() -> str:
    env = str(os.environ.get("CODEXPANEL_NODE_EXE") or "").strip()
    if env and os.path.isfile(env):
        return env
    for name in ("node.exe", "node"):
        found = shutil.which(name)
        if found:
            return found
    for cand in (r"D:\nodejs\node.exe", r"C:\Program Files\nodejs\node.exe"):
        if os.path.isfile(cand):
            return cand
    return ""


def find_lmfpd_js() -> str:
    env = str(os.environ.get("CODEXPANEL_LMFPD_JS") or "").strip()
    if env and os.path.isfile(env):
        return env
    cand = os.path.join(_runtime_dir(), "node_modules", "lmfpd", "bin", "fpd.js")
    if os.path.isfile(cand):
        return cand
    # fallback: npm root -g style
    appdata = os.environ.get("APPDATA") or ""
    if appdata:
        cand2 = os.path.join(appdata, "npm", "node_modules", "lmfpd", "bin", "fpd.js")
        if os.path.isfile(cand2):
            return cand2
    return ""


def find_codex_exe() -> str:
    env = str(os.environ.get("CODEX_CLI") or os.environ.get("CODEXPANEL_CODEX_EXE") or "").strip()
    if env and os.path.isfile(env):
        return env
    found = shutil.which("codex.exe")
    if found and os.path.isfile(found):
        return found
    appdata = os.environ.get("APPDATA") or ""
    roots = []
    if appdata:
        roots.append(os.path.join(appdata, "npm", "node_modules", "@openai", "codex"))
    local = os.environ.get("LOCALAPPDATA") or ""
    if local:
        roots.append(os.path.join(local, "Programs", "Codex"))
    for root in roots:
        if not os.path.isdir(root):
            continue
        for dirpath, _dirnames, filenames in os.walk(root):
            if "codex.exe" in [f.lower() for f in filenames]:
                for f in filenames:
                    if f.lower() == "codex.exe":
                        return os.path.join(dirpath, f)
    return ""


def _ascii_temp_root() -> str:
    override = str(os.environ.get("CODEXPANEL_FP_TMP") or "").strip()
    if override:
        try:
            os.makedirs(override, exist_ok=True)
            if override.isascii():
                _harden_private_dir(override)
                return override
        except Exception:
            pass
    candidates = []
    # 临时 CODEX_HOME 会写入完整 OAuth 凭据，只能放在当前用户私有目录，绝不能使用
    # Users\Public 或 Windows\Temp 等本机其他用户可读写的共享位置。
    data_dir = os.environ.get("CODEXPANEL_DATA_DIR") or os.environ.get("CODEX_HOME") or ""
    if data_dir:
        candidates.append(os.path.join(data_dir, "fp_tmp"))
    local_app = os.environ.get("LOCALAPPDATA") or ""
    if local_app:
        candidates.append(os.path.join(local_app, "CodexPanel", "fp_tmp"))
    if os.name == "nt":
        user_key = hashlib.sha1(
            ((os.environ.get("USERDOMAIN") or "") + "\\" + (os.environ.get("USERNAME") or "")).encode("utf-8", "ignore")
        ).hexdigest()[:16]
        program_data = os.environ.get("ProgramData") or r"C:\ProgramData"
        candidates.append(os.path.join(program_data, "CodexPanel", "fp_tmp", user_key))
    for cand in candidates:
        try:
            os.makedirs(cand, exist_ok=True)
            _harden_private_dir(cand)
            if not cand.isascii():
                continue
            probe = os.path.join(cand, "probe-%d.tmp" % os.getpid())
            with open(probe, "w", encoding="ascii") as fh:
                fh.write("ok")
            os.remove(probe)
            return cand
        except Exception:
            continue
    return tempfile.mkdtemp(prefix="CodexPanel-fp-")


def _harden_private_dir(path: str) -> None:
    """On Windows explicitly restrict an ASCII temp directory to the current user/system/admins."""
    if os.name != "nt":
        try:
            os.chmod(path, 0o700)
        except Exception:
            pass
        return
    user = (os.environ.get("USERNAME") or "").strip()
    if not user:
        raise RuntimeError("无法确定当前 Windows 用户，拒绝创建共享凭据临时目录")
    domain = (os.environ.get("USERDOMAIN") or "").strip()
    account = (domain + "\\" + user) if domain else user
    try:
        subprocess.run(
            [
                "icacls.exe", path, "/inheritance:r", "/grant:r",
                account + ":(OI)(CI)F",
                "*S-1-5-18:(OI)(CI)F",
                "*S-1-5-32-544:(OI)(CI)F",
            ],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            timeout=8,
            creationflags=_CREATE_NO_WINDOW,
            check=True,
        )
    except Exception as exc:
        raise RuntimeError("无法收紧临时凭据目录 ACL") from exc


def _child_env(codex_home: str, proxy: str) -> dict:
    env = dict(os.environ)
    env["CODEX_HOME"] = codex_home
    env["PYTHONIOENCODING"] = "utf-8"
    p = str(proxy or "").strip()
    if p:
        for key in ("HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"):
            env[key] = p
    env["NO_PROXY"] = "127.0.0.1,localhost"
    env["no_proxy"] = "127.0.0.1,localhost"
    return env


def _kill_tree(proc: subprocess.Popen) -> None:
    try:
        if os.name == "nt" and proc.poll() is None:
            subprocess.run(
                ["taskkill.exe", "/F", "/T", "/PID", str(proc.pid)],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=5,
                creationflags=_CREATE_NO_WINDOW,
            )
    except Exception:
        pass
    try:
        if proc.poll() is None:
            proc.kill()
    except Exception:
        pass


def _generate_challenges(node: str, lmfpd_js: str, model: str) -> list[dict]:
    """Ask lmfpd's bundled generator for authentic challenge prompts without calling a model."""
    whoami = os.path.join(os.environ.get("SystemRoot") or r"C:\Windows", "System32", "whoami.exe")
    fake_codex = whoami if os.path.isfile(whoami) else os.path.join(os.environ.get("SystemRoot") or r"C:\Windows", "System32", "cmd.exe")
    collected = {}
    try:
        # 生成 5 次单题挑战，挑 expected_count 最低的 3 个，减少单次采样 token 与超时概率。
        for _ in range(5):
            cmd = [
                node, lmfpd_js,
                "--codex-cli", "--codex-cli-path", fake_codex,
                "-m", model,
                "--count", "1", "--parallel", "1", "--repeat", "1", "--retries", "0",
                "--timeout", "1", "--json", "--no-update-check",
            ]
            r = subprocess.run(cmd, capture_output=True, timeout=15, creationflags=_CREATE_NO_WINDOW)
            raw = r.stdout.decode("utf-8", errors="replace").strip()
            data = json.loads(raw)
            for c in (data.get("challenges") or []):
                if isinstance(c, dict) and str(c.get("prompt") or "").strip():
                    collected[str(c.get("id") or len(collected))] = c
        if collected:
            items = sorted(collected.values(), key=lambda c: int(c.get("expected_count") or 300))
            return items[:3]
    except Exception:
        pass
    return list(_FALLBACK_CHALLENGES)


def _extract_json_usage(stdout_text: str) -> dict:
    final_text = ""
    completed = False
    usage = {}
    errors = []
    for line in stdout_text.splitlines():
        line = line.strip()
        if not line:
            continue
        try:
            ev = json.loads(line)
        except Exception:
            continue
        if not isinstance(ev, dict):
            continue
        typ = str(ev.get("type") or "")
        if typ == "item.completed":
            item = ev.get("item") if isinstance(ev.get("item"), dict) else {}
            if item.get("type") == "agent_message" and isinstance(item.get("text"), str):
                final_text = item["text"]
            elif item.get("type") == "error":
                errors.append(str(item.get("message") or ""))
        elif typ == "turn.completed":
            completed = True
            if isinstance(ev.get("usage"), dict):
                usage = ev["usage"]
        elif typ in ("turn.failed", "error"):
            err = ev.get("error") if isinstance(ev.get("error"), dict) else ev
            errors.append(str(err.get("message") or err.get("error") or typ))
    return {"text": final_text, "completed": completed, "usage": usage, "errors": errors}


_RATE_LIMIT_PATTERNS = (
    "selected model is at capacity",
    "model is at capacity",
    "at capacity",
    "too many requests",
    "rate limit",
    "rate_limit",
    "ratelimit",
    "usage limit",
    "quota exceeded",
    "quota limit",
    "limit reached",
    "http 429",
    "429 too many",
    "capacity exceeded",
    "overloaded",
    "选中的模型",
    "容量不足",
    "限流",
    "频率限制",
    "达到上限",
)


def is_rate_limit_reply(text: str) -> bool:
    """识别官方 Codex 的限流/容量不足回复（例如 Selected model is at capacity...）。"""
    blob = str(text or "").lower()
    return any(k in blob for k in _RATE_LIMIT_PATTERNS)


def _count_valid_numbers(text: str) -> int:
    nums = re.findall(r"(?<![\d.-])-?\d+(?![\d.])", str(text or ""))
    cnt = 0
    for n in nums:
        try:
            v = int(n)
        except Exception:
            continue
        if 1 <= v <= 355:
            cnt += 1
    return cnt


def _minimum_numbers(expected: int) -> int:
    return max(1, int(expected * 0.55))


def _sample_status_label(sample: dict) -> str:
    st = str(sample.get("sample_status") or "")
    if st == "valid":
        return "有效"
    if st == "truncated":
        return "有效（超量截断）"
    if st == "rate_limit":
        return "限流/容量不足"
    if st == "invalid_reply":
        return "回复不含足够随机整数"
    if st == "timeout":
        return "采样超时"
    return "采样失败"


def _samples_report_block(samples: list[dict], challenges: list[dict]) -> list[str]:
    lines = ["", "──────── 模型原始回复（每个样本） ────────"]
    for idx, s in enumerate(samples):
        label = _sample_status_label(s)
        raw = str(s.get("text") or "").strip()
        cnt = s.get("valid_numbers")
        exp = s.get("expected_count") or (challenges[idx].get("expected_count") if idx < len(challenges) else "—")
        ms = s.get("elapsed_ms")
        head = "样本 %d/%d：%s" % (idx + 1, len(samples), label)
        if cnt is not None:
            head += " · 整数 %s/%s" % (cnt, exp)
        if ms:
            head += " · %.1fs" % (float(ms) / 1000.0)
        lines.append("")
        lines.append("── " + head + " ──")
        if s.get("error"):
            lines.append("错误/诊断：" + str(s.get("error")))
        if raw:
            show = raw if len(raw) <= 6000 else (raw[:6000] + "\n…（截断展示）")
            lines.append(show)
        else:
            lines.append("（该样本没有收到模型文本回复）")
    return lines


def _sample_once(
    idx: int,
    challenge: dict,
    *,
    tokens: dict,
    email: str,
    plan: str,
    model: str,
    effort: str,
    proxy: str,
    codex_exe: str,
    root_dir: str,
    timeout: float,
) -> dict:
    home = os.path.join(root_dir, "home_%d" % idx)
    work = os.path.join(root_dir, "work_%d" % idx)
    os.makedirs(home, exist_ok=True)
    os.makedirs(work, exist_ok=True)
    auth = {
        "OPENAI_API_KEY": None,
        "auth_mode": "chatgpt",
        "last_refresh": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "email": email or "",
        "plan": plan or "",
        "tokens": {
            "id_token": str(tokens.get("id_token") or ""),
            "access_token": str(tokens.get("access_token") or ""),
            "refresh_token": str(tokens.get("refresh_token") or ""),
            "account_id": str(tokens.get("account_id") or ""),
        },
    }
    with open(os.path.join(home, "auth.json"), "w", encoding="utf-8") as fh:
        json.dump(auth, fh, ensure_ascii=False)
    cmd = [
        codex_exe, "exec", "--strict-config", "--json", "--skip-git-repo-check",
        "--sandbox", "read-only", "--color", "never", "--cd", work,
        "--model", model, "-c", "tools.web_search=false",
    ]
    eff = str(effort or "low").strip() or "low"
    cmd += ["-c", 'model_reasoning_effort="%s"' % eff, "-"]
    env = _child_env(home, proxy)
    started = time.time()
    proc = None
    try:
        proc = subprocess.Popen(
            cmd, cwd=work, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.PIPE, creationflags=_CREATE_NO_WINDOW,
        )
        out_b, err_b = proc.communicate(input=str(challenge.get("prompt") or "").encode("utf-8"), timeout=timeout)
        rc = proc.returncode
        stdout_text = out_b.decode("utf-8", errors="replace")
        stderr_text = err_b.decode("utf-8", errors="replace")
        parsed = _extract_json_usage(stdout_text)
        text = parsed["text"]
        if rc != 0 or not parsed["completed"] or not text:
            detail = "; ".join(parsed["errors"]) or stderr_text.strip()[-300:] or ("codex exec exit %s" % rc)
            blob = (text or "") + "\n" + detail
            status = "rate_limit" if is_rate_limit_reply(blob) else "error"
            return {"ok": False, "text": text or "", "expected_count": int(challenge.get("expected_count") or 300),
                    "sample_status": status, "valid_numbers": _count_valid_numbers(text),
                    "error": ("模型采样失败: %s" % detail)[:500], "elapsed_ms": int((time.time() - started) * 1000),
                    "usage": parsed.get("usage") or {}}
        exp = int(challenge.get("expected_count") or 300)
        cnt = _count_valid_numbers(text)
        if cnt < _minimum_numbers(exp):
            rate = is_rate_limit_reply(text)
            status = "rate_limit" if rate else "invalid_reply"
            err = ("模型返回限流/容量不足提示: " + text[:240]) if rate else ("模型回复中有效整数不足（%d/%d，至少需要 %d）" % (cnt, exp, _minimum_numbers(exp)))
            return {"ok": False, "text": text, "expected_count": exp, "sample_status": status,
                    "valid_numbers": cnt, "error": err, "elapsed_ms": int((time.time() - started) * 1000),
                    "usage": parsed.get("usage") or {}}
        return {"ok": True, "text": text, "expected_count": exp, "sample_status": "valid", "valid_numbers": cnt,
                "usage": parsed.get("usage") or {}, "elapsed_ms": int((time.time() - started) * 1000)}
    except subprocess.TimeoutExpired:
        if proc is not None:
            _kill_tree(proc)
        return {"ok": False, "expected_count": int(challenge.get("expected_count") or 300),
                "sample_status": "timeout", "text": "",
                "error": "模型采样超时（>%ss）" % int(timeout), "elapsed_ms": int((time.time() - started) * 1000)}
    except Exception as exc:
        if proc is not None:
            _kill_tree(proc)
        return {"ok": False, "expected_count": int(challenge.get("expected_count") or 300),
                "sample_status": "error", "text": "",
                "error": "模型采样异常: %s: %s" % (type(exc).__name__, str(exc)[:200]),
                "elapsed_ms": int((time.time() - started) * 1000)}


def _model_matches(requested: str, predicted: str, results: list[dict]) -> bool:
    req = str(requested or "").strip().lower()
    if not req:
        return False
    names = {str(predicted or "").strip().lower()}
    if results and isinstance(results[0], dict):
        top = results[0]
        names.add(str(top.get("model") or "").strip().lower())
        names.add(str(top.get("display_name") or "").strip().lower())
    for name in names:
        if not name:
            continue
        if req == name:
            return True
        # aliases in reference bank look like "gpt-6-astra/6.1-sol"
        for part in name.replace("／", "/").split("/"):
            if req == part.strip():
                return True
        if req in name:
            return True
    return False


def run_fingerprint(
    *,
    tokens: dict,
    email: str = "",
    account_id: str = "",
    plan: str = "",
    model: str = "",
    effort: str = "low",
    proxy: str = "",
    timeout: float = 220.0,
    progress_cb=None,
) -> dict:
    """Collect 3 integer-choice samples and score them with lmfpd offline.

    Returns a dict consumed by codexpanel_helper.do_probe_intelligence.
    """
    t0 = time.time()
    lmfpd_js = find_lmfpd_js()
    node = find_node_exe()
    codex_exe = find_codex_exe()
    if not lmfpd_js:
        return {"ok": False, "verdict": "error", "verdict_label": "指纹检测不可用",
                "detail": "未安装 lmfpd 指纹库（请运行 helper/install_fingerprint.ps1）"}
    if not node:
        return {"ok": False, "verdict": "error", "verdict_label": "指纹检测不可用", "detail": "找不到 node.exe"}
    if not codex_exe:
        return {"ok": False, "verdict": "error", "verdict_label": "指纹检测不可用", "detail": "找不到官方 codex.exe"}
    tok = dict(tokens or {})
    if not tok.get("account_id") and account_id:
        tok["account_id"] = account_id
    if not str(tok.get("access_token") or "").strip():
        return {"ok": False, "verdict": "error", "verdict_label": "指纹检测失败", "detail": "缺少可用 access_token"}

    model = str(model or "").strip() or "gpt-6.3-astra"
    effort = str(effort or "").strip().lower()
    root_dir = tempfile.mkdtemp(prefix="run-%s-" % uuid.uuid4().hex[:8], dir=_ascii_temp_root())
    try:
        challenges = _generate_challenges(node, lmfpd_js, model)
        samples = []
        # 官方 Codex CLI 针对同一账号并发启动多个 exec 进程会相互排队/卡住（实测 3 并发全部超时），
        # 因此改为串行采样：每个样本约 40~60 秒，3 个样本约 2~3 分钟，稳定且不互相拖死。
        for idx, ch in enumerate(challenges):
            try:
                sample = _sample_once(
                    idx, ch,
                    tokens=tok, email=email, plan=plan, model=model, effort=effort,
                    proxy=proxy, codex_exe=codex_exe, root_dir=root_dir, timeout=float(timeout),
                )
            except Exception as exc:
                sample = {"ok": False, "error": "采样异常: %s" % exc, "expected_count": 300, "sample_status": "error", "text": ""}
            samples.append(sample)
            if callable(progress_cb):
                try:
                    progress_cb("指纹采样 %d/%d 完成 · %s" % (idx + 1, len(challenges), _sample_status_label(sample)))
                except Exception:
                    pass
            # 清理该样本的临时 CODEX_HOME（含 auth.json），尽快缩小凭据暴露窗口
            try:
                shutil.rmtree(os.path.join(root_dir, "home_%d" % idx), ignore_errors=True)
            except Exception:
                pass
        valid = [s for s in samples if s.get("ok") and str(s.get("text") or "").strip()]
        if not valid:
            errs = "; ".join(sorted({str(s.get("error") or "") for s in samples if s.get("error")}))
            any_rate = any(str(s.get("sample_status") or "") == "rate_limit" for s in samples) or any(is_rate_limit_reply(str(s.get("error") or "")) for s in samples)
            lines = [
                "模型指纹检测（lm-detector / Dubias 本地参考库）",
                "请求模型：%s" % model,
                "判定结论：%s" % ("限流 / 模型容量不足" if any_rate else "模型指纹采样失败"),
                "有效样本：0 / %d" % len(challenges),
                "诊断：%s" % (errs[:500] or "三次采样均失败"),
            ]
            lines += _samples_report_block(samples, challenges)
            return {
                "ok": False,
                "verdict": "rate_limited" if any_rate else "error",
                "verdict_label": "限流（模型容量不足）" if any_rate else "模型指纹采样失败",
                "detail": errs[:400] or "三次采样均失败",
                "report_text": "\n".join(lines),
                "requested_model": model,
                "fingerprint_used_samples": 0,
                "fingerprint_total_samples": len(challenges),
                "rate_limited": any_rate,
                "samples": [{"index": i, "status": str(s.get("sample_status") or ""), "error": str(s.get("error") or ""),
                             "valid_numbers": s.get("valid_numbers"), "text": str(s.get("text") or "")[:6000]} for i, s in enumerate(samples)],
                "elapsed_ms": int((time.time() - t0) * 1000),
            }
        input_path = os.path.join(root_dir, "input.json")
        out_path = os.path.join(root_dir, "report.json")
        with open(input_path, "w", encoding="utf-8") as fh:
            json.dump([{"text": s["text"], "expected_count": int(s["expected_count"])} for s in valid], fh, ensure_ascii=False)
        score_cmd = [node, lmfpd_js, "--input", input_path, "--json", "--no-update-check"]
        try:
            r = subprocess.run(score_cmd, capture_output=True, timeout=90, creationflags=_CREATE_NO_WINDOW)
            stdout_text = r.stdout.decode("utf-8", errors="replace").strip()
            stderr_text = r.stderr.decode("utf-8", errors="replace").strip()
            report = json.loads(stdout_text)
            with open(out_path, "w", encoding="utf-8") as fh:
                fh.write(stdout_text)
        except Exception as exc:
            lines = ["模型指纹检测（lm-detector / Dubias 本地参考库）", "请求模型：%s" % model,
                     "判定结论：模型指纹评分失败", "诊断：lmfpd 评分异常: %s" % str(exc)[:250]]
            lines += _samples_report_block(samples, challenges)
            return {"ok": False, "verdict": "error", "verdict_label": "模型指纹评分失败",
                    "detail": "lmfpd 评分异常: %s" % str(exc)[:250], "report_text": "\n".join(lines),
                    "requested_model": model, "elapsed_ms": int((time.time() - t0) * 1000)}
        # 评分模块可能输出单个 report 或批量 report；兼容两者。
        if isinstance(report, dict) and isinstance(report.get("results"), list) and "analysis" not in report and report.get("results"):
            first = report["results"][0]
            if isinstance(first, dict) and "analysis" in first:
                report = first
        analysis = report.get("analysis") if isinstance(report.get("analysis"), dict) else None
        if analysis is None:
            rounds = report.get("rounds") if isinstance(report.get("rounds"), list) else []
            for rd in reversed(rounds):
                if isinstance(rd, dict) and isinstance(rd.get("analysis"), dict):
                    analysis = rd["analysis"]
                    break
        if not isinstance(analysis, dict) or not str(analysis.get("prediction") or "").strip():
            lines = ["模型指纹检测（lm-detector / Dubias 本地参考库）", "请求模型：%s" % model,
                     "判定结论：模型指纹未判定", "有效样本：%d / %d" % (len(valid), len(challenges)),
                     "诊断：指纹库未产生排序结果（可能样本整数数量不足）"]
            lines += _samples_report_block(samples, challenges)
            return {"ok": False, "verdict": "error", "verdict_label": "模型指纹未判定",
                    "detail": "指纹库未产生排序结果（可能样本整数数量不足）", "report_text": "\n".join(lines),
                    "requested_model": model, "elapsed_ms": int((time.time() - t0) * 1000)}
        requested = model
        predicted = str(analysis.get("prediction_name") or analysis.get("prediction") or "").strip()
        prob = analysis.get("probability")
        results = analysis.get("results") if isinstance(analysis.get("results"), list) else []
        evidence = analysis.get("evidence") if isinstance(analysis.get("evidence"), dict) else {}
        matches = _model_matches(requested, predicted, results)
        prob_txt = ("%.1f%%" % (float(prob) * 100.0)) if isinstance(prob, (int, float)) and 0 <= float(prob) <= 1.0 else (
            "%s" % prob if prob is not None else "未提供（部分样本）")
        if matches:
            verdict, label = "clean", "指纹一致 · 满血"
        elif isinstance(prob, (int, float)) and float(prob) >= 0.75:
            verdict, label = "degraded", "检测到模型改派"
        else:
            verdict, label = "warn", "疑似模型改派"
        detail = "请求 %s → 指纹判定 %s · 置信 %s · 有效样本 %d/%d" % (requested, predicted, prob_txt, len(valid), len(challenges))
        lines = [
            "模型指纹检测（lm-detector / Dubias 本地参考库）",
            "请求模型：%s" % requested,
            "指纹判定：%s" % predicted,
            "判定结论：%s" % label,
            "置信度：%s" % prob_txt,
            "有效样本：%d / %d" % (len(valid), len(challenges)),
            "判定方法：%s · 决策：%s" % (analysis.get("method") or "—", analysis.get("decision") or "—"),
            "证据：%s" % (evidence.get("label") or evidence.get("reason") or "—"),
            "",
            "候选排行：",
        ]
        for idx, item in enumerate(results[:5]):
            if not isinstance(item, dict):
                continue
            p = item.get("probability")
            p_txt = ("%.1f%%" % (float(p) * 100.0)) if isinstance(p, (int, float)) and 0 <= float(p) <= 1.0 else ""
            lines.append("  %d. %s%s" % (idx + 1, item.get("display_name") or item.get("model") or "?", ("  " + p_txt) if p_txt else ""))
        lines += _samples_report_block(samples, challenges)
        lines += ["", "说明：本检测依据模型写随机整数的分布指纹，不做智商/推理题；仅用于判断请求模型与实际路由是否一致，不构成账号风控或封禁保证。"]
        usage_in = 0
        usage_out = 0
        usage_reason = 0
        for s in valid:
            u = s.get("usage") or {}
            try:
                usage_in += int(u.get("input_tokens") or 0)
                usage_out += int(u.get("output_tokens") or 0)
                usage_reason += int(u.get("reasoning_output_tokens") or 0)
            except Exception:
                pass
        return {
            "ok": True,
            "verdict": verdict,
            "verdict_label": label,
            "requested_model": requested,
            "predicted_model": predicted,
            "fingerprint_probability": prob,
            "fingerprint_probability_text": prob_txt,
            "fingerprint_used_samples": len(valid),
            "fingerprint_total_samples": len(challenges),
            "fingerprint_candidates": results[:5],
            "fingerprint_evidence": evidence,
            "detail": detail,
            "report_text": "\n".join(lines),
            "rate_limited": any(str(s.get("sample_status") or "") == "rate_limit" for s in samples),
            "samples": [{"index": i, "status": str(s.get("sample_status") or ""), "error": str(s.get("error") or ""),
                         "valid_numbers": s.get("valid_numbers"), "text": str(s.get("text") or "")[:6000]} for i, s in enumerate(samples)],
            "input_tokens": usage_in,
            "output_tokens": usage_out,
            "reasoning_tokens": usage_reason,
            "elapsed_ms": int((time.time() - t0) * 1000),
        }
    finally:
        shutil.rmtree(root_dir, ignore_errors=True)
