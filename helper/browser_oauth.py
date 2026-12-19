"""Edge / Chrome InPrivate visible-browser OAuth auto-fill engine (zero extra pip deps).

Launches a real local Microsoft Edge (--inprivate) or Google Chrome (--incognito) window
with an isolated temporary --user-data-dir and communicates over standard Chrome DevTools
Protocol (CDP) using pure Python stdlib sockets.

Human-in-the-loop boundary:
- Never attempts to solve, click through, or bypass CAPTCHAs / Cloudflare Turnstile /
  phone verification. Whenever a human verification challenge is detected, automation
  pauses passively and notifies the user to complete it manually in the visible browser.
"""
from __future__ import annotations

import base64
from html import escape
import http.server
import json
import os
import random
import re
import shutil
import socket
import struct
import subprocess
import tempfile
import threading
import time
import urllib.parse
import urllib.request
from typing import Callable, Optional


CODEX_CALLBACK_PORT = 1455
CODEX_CALLBACK_PATH = "/auth/callback"
CODEX_REDIRECT_URI = f"http://localhost:{CODEX_CALLBACK_PORT}{CODEX_CALLBACK_PATH}"
CODEX_CLIENT_ID = "app_EMoamEEZ73f0CkXaXp7hrann"
CODEX_AUTHORIZE_URL = "https://auth.openai.com/oauth/authorize"
CODEX_TOKEN_URL = "https://auth.openai.com/oauth/token"


def _registry_app_path(exe_name: str) -> str:
    if os.name != "nt":
        return ""
    try:
        import winreg
        subkey = rf"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exe_name}"
        for hive in (winreg.HKEY_CURRENT_USER, winreg.HKEY_LOCAL_MACHINE):
            try:
                with winreg.OpenKey(hive, subkey) as k:
                    val, _ = winreg.QueryValueEx(k, "")
                    p = str(val or "").strip().strip('"')
                    if p and os.path.isfile(p):
                        return p
            except OSError:
                continue
    except Exception:
        pass
    return ""


def find_browser_exe(preference: str = "edge") -> tuple[str, str]:
    """Locate local Edge or Chrome executable (including custom drive installs via Windows Registry)."""
    pref = str(preference or "edge").strip().lower()
    local_app = os.environ.get("LOCALAPPDATA", "")
    edge_cands = [
        _registry_app_path("msedge.exe"),
        r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        os.path.join(local_app, r"Microsoft\Edge\Application\msedge.exe") if local_app else "",
        shutil.which("msedge") or "",
    ]
    chrome_cands = [
        _registry_app_path("chrome.exe"),
        r"C:\Program Files\Google\Chrome\Application\chrome.exe",
        r"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
        os.path.join(local_app, r"Google\Chrome\Application\chrome.exe") if local_app else "",
        shutil.which("chrome") or "",
    ]
    order = [("edge", edge_cands), ("chrome", chrome_cands)]
    if pref == "chrome":
        order = [("chrome", chrome_cands), ("edge", edge_cands)]
    for kind, cands in order:
        for p in cands:
            if p and os.path.isfile(p):
                return p, kind
    return "", ""


def _free_local_port() -> int:
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])
    finally:
        s.close()


def _parse_proxy_for_browser(proxy_url: str) -> tuple[str, str, str]:
    """Split proxy URL into (chromium_proxy_arg, username, password)."""
    raw = str(proxy_url or "").strip()
    if not raw:
        return "", "", ""
    if "://" not in raw:
        raw = "http://" + raw
    parsed = urllib.parse.urlparse(raw)
    if not parsed.hostname or not parsed.port:
        return "", "", ""
    scheme = (parsed.scheme or "http").lower()
    if scheme == "socks5h":
        scheme = "socks5"
    user = urllib.parse.unquote(parsed.username or "")
    pwd = urllib.parse.unquote(parsed.password or "")
    arg = f"{scheme}://{parsed.hostname}:{parsed.port}"
    return arg, user, pwd


class _MinimalCDP:
    """Tiny RFC 6455 WebSocket + Chrome DevTools Protocol client using stdlib only."""

    def __init__(self, ws_url: str, timeout: float = 15.0):
        parsed = urllib.parse.urlparse(ws_url)
        host = parsed.hostname or "127.0.0.1"
        port = parsed.port or 80
        path = parsed.path or "/"
        if parsed.query:
            path += "?" + parsed.query

        self.ws_url = ws_url
        self.cdp_port = port
        self._sock = socket.create_connection((host, port), timeout=timeout)
        self._sock.settimeout(timeout)
        self._buf = bytearray()
        self._next_id = 1
        self._event_handlers: dict[str, list[Callable[[dict], None]]] = {}

        key = base64.b64encode(os.urandom(16)).decode("ascii")
        req = (
            f"GET {path} HTTP/1.1\r\n"
            f"Host: {host}:{port}\r\n"
            f"Upgrade: websocket\r\n"
            f"Connection: Upgrade\r\n"
            f"Sec-WebSocket-Key: {key}\r\n"
            f"Sec-WebSocket-Version: 13\r\n\r\n"
        )
        self._sock.sendall(req.encode("ascii"))
        header_bytes = self._read_until(b"\r\n\r\n")
        status_line = header_bytes.split(b"\r\n", 1)[0].decode("ascii", "ignore")
        if "101" not in status_line:
            self.close()
            raise RuntimeError(f"CDP WebSocket handshake failed: {status_line}")

    def on_event(self, method: str, handler: Callable[[dict], None]) -> None:
        self._event_handlers.setdefault(method, []).append(handler)

    def off_event(self, method: str, handler: Callable[[dict], None]) -> None:
        handlers = self._event_handlers.get(method)
        if handlers and handler in handlers:
            handlers.remove(handler)

    def _read_until(self, marker: bytes) -> bytes:
        while True:
            idx = self._buf.find(marker)
            if idx >= 0:
                end = idx + len(marker)
                out = bytes(self._buf[:end])
                del self._buf[:end]
                return out
            chunk = self._sock.recv(4096)
            if not chunk:
                raise ConnectionError("CDP socket closed during handshake")
            self._buf.extend(chunk)

    def _read_exact(self, n: int) -> bytes:
        while len(self._buf) < n:
            chunk = self._sock.recv(max(4096, n - len(self._buf)))
            if not chunk:
                raise ConnectionError("CDP socket closed")
            self._buf.extend(chunk)
        out = bytes(self._buf[:n])
        del self._buf[:n]
        return out

    def _send_frame(self, opcode: int, payload: bytes) -> None:
        mask = os.urandom(4)
        length = len(payload)
        header = bytearray()
        header.append(0x80 | (opcode & 0x0F))
        if length < 126:
            header.append(0x80 | length)
        elif length < 65536:
            header.append(0x80 | 126)
            header.extend(struct.pack("!H", length))
        else:
            header.append(0x80 | 127)
            header.extend(struct.pack("!Q", length))
        header.extend(mask)
        masked = bytes(b ^ mask[i & 3] for i, b in enumerate(payload))
        self._sock.sendall(bytes(header) + masked)

    def _recv_message(self, timeout: float = 15.0) -> Optional[str]:
        self._sock.settimeout(timeout)
        fragments: list[bytes] = []
        while True:
            b1, b2 = self._read_exact(2)
            fin = bool(b1 & 0x80)
            opcode = b1 & 0x0F
            masked = bool(b2 & 0x80)
            length = b2 & 0x7F
            if length == 126:
                length = struct.unpack("!H", self._read_exact(2))[0]
            elif length == 127:
                length = struct.unpack("!Q", self._read_exact(8))[0]
            mask_key = self._read_exact(4) if masked else b""
            data = self._read_exact(length) if length > 0 else b""
            if masked:
                data = bytes(b ^ mask_key[i & 3] for i, b in enumerate(data))
            if opcode == 0x8:  # close
                return None
            if opcode == 0x9:  # ping -> pong
                try:
                    self._send_frame(0xA, data)
                except Exception:
                    pass
                continue
            if opcode == 0xA:  # pong
                continue
            if opcode in (0x0, 0x1, 0x2):
                fragments.append(data)
                if fin:
                    return b"".join(fragments).decode("utf-8", "replace")

    def call(self, method: str, params: Optional[dict] = None, timeout: float = 15.0) -> dict:
        msg_id = self._next_id
        self._next_id += 1
        req = {"id": msg_id, "method": method}
        if params:
            req["params"] = params
        self._send_frame(0x1, json.dumps(req, ensure_ascii=False).encode("utf-8"))
        deadline = time.time() + timeout
        while True:
            rem = max(0.2, deadline - time.time())
            raw = self._recv_message(timeout=rem)
            if raw is None:
                raise ConnectionError("CDP connection closed")
            try:
                msg = json.loads(raw)
            except Exception:
                continue
            if msg.get("id") == msg_id:
                if "error" in msg:
                    err = msg["error"]
                    raise RuntimeError(f"CDP {method} error: {err.get('message', err)}")
                return msg.get("result") or {}
            ev_method = msg.get("method")
            if ev_method and ev_method in self._event_handlers:
                ev_params = msg.get("params") or {}
                for h in list(self._event_handlers[ev_method]):
                    try:
                        h(ev_params)
                    except Exception:
                        pass

    def eval_js(self, expression: str, timeout: float = 10.0):
        res = self.call(
            "Runtime.evaluate",
            {"expression": expression, "returnByValue": True, "awaitPromise": False},
            timeout=timeout,
        )
        obj = res.get("result") if isinstance(res, dict) else {}
        return obj.get("value")

    def eval_js_async(self, expression: str, timeout: float = 30.0):
        res = self.call(
            "Runtime.evaluate",
            {"expression": expression, "returnByValue": True, "awaitPromise": True},
            timeout=timeout,
        )
        if isinstance(res, dict) and res.get("exceptionDetails"):
            exc_obj = (res["exceptionDetails"].get("exception") or {})
            desc = exc_obj.get("description") or res["exceptionDetails"].get("text") or "JS exception"
            raise RuntimeError(str(desc))
        obj = res.get("result") if isinstance(res, dict) else {}
        return obj.get("value")

    def close(self) -> None:
        try:
            self._sock.close()
        except Exception:
            pass


class _ReusableHTTPServer(http.server.HTTPServer):
    allow_reuse_address = True


class _OAuthCallbackCatcher:
    """One-shot localhost:1455 OAuth callback catcher."""

    def __init__(self, expected_state: str):
        self.expected_state = expected_state
        self.code = ""
        self.error = ""
        self.done_event = threading.Event()
        self._server: Optional[_ReusableHTTPServer] = None
        self._thread: Optional[threading.Thread] = None

    def _matches_state(self, query: dict) -> bool:
        return bool(self.expected_state) and query.get("state") == [self.expected_state]

    def code_from_redirect(self, url: str) -> str:
        """The browser fallback must enforce the same session check as the listener."""
        try:
            parsed = urllib.parse.urlsplit(url)
        except ValueError:
            return ""
        if (parsed.scheme != "http" or parsed.netloc.lower() != f"localhost:{CODEX_CALLBACK_PORT}"
                or parsed.path != CODEX_CALLBACK_PATH):
            return ""
        query = urllib.parse.parse_qs(parsed.query, keep_blank_values=True)
        codes = query.get("code", [])
        if not self._matches_state(query) or query.get("error") or len(codes) != 1:
            return ""
        return codes[0].strip()

    def start(self) -> None:
        parent = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def log_message(self, format, *args):
                return

            def do_GET(self):
                parsed = urllib.parse.urlparse(self.path)
                if parsed.path != CODEX_CALLBACK_PATH:
                    self.send_response(404)
                    self.end_headers()
                    return
                qs = urllib.parse.parse_qs(parsed.query, keep_blank_values=True)
                err = (qs.get("error") or [""])[0].strip()
                err_desc = (qs.get("error_description") or [""])[0].strip()
                code = (qs.get("code") or [""])[0].strip()
                matched = parent._matches_state(qs)

                if matched and err:
                    parent.error = f"{err}: {err_desc}".strip(": ")
                    html = (
                        "<!doctype html><html><meta charset='utf-8'><body style='background:#0f172a;color:#f87171;"
                        "font-family:Segoe UI,Microsoft YaHei UI,sans-serif;display:flex;height:100vh;align-items:center;"
                        "justify-content:center;margin:0'><div style='text-align:center'><h2>授权未完成</h2>"
                        f"<p>{escape(parent.error)}</p></div></body></html>"
                    )
                    parent.done_event.set()
                elif matched and code and len(qs["code"]) == 1 and "error" not in qs:
                    parent.code = code
                    html = (
                        "<!doctype html><html><meta charset='utf-8'><body style='background:#0f172a;color:#34d399;"
                        "font-family:Segoe UI,Microsoft YaHei UI,sans-serif;display:flex;height:100vh;align-items:center;"
                        "justify-content:center;margin:0'><div style='text-align:center'><h2>✓ 授权成功</h2>"
                        "<p style='color:#94a3b8'>CodexPanel 已接收授权码，窗口即将自动关闭…</p></div></body></html>"
                    )
                    parent.done_event.set()
                else:
                    html = (
                        "<!doctype html><html><meta charset='utf-8'><body style='background:#0f172a;color:#fbbf24;"
                        "font-family:Segoe UI,Microsoft YaHei UI,sans-serif;display:flex;height:100vh;align-items:center;"
                        "justify-content:center;margin:0'><div style='text-align:center'><h2>状态不匹配</h2>"
                        "<p>请回到 CodexPanel 重试。</p></div></body></html>"
                    )
                body = html.encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                try:
                    self.wfile.write(body)
                except Exception:
                    pass

        try:
            self._server = _ReusableHTTPServer(("127.0.0.1", CODEX_CALLBACK_PORT), Handler)
        except OSError as exc:
            raise RuntimeError(
                f"本地 OAuth 回调端口 {CODEX_CALLBACK_PORT} 被占用（请关闭其他正在等待登录的 Codex / Cockpit 窗口后重试）：{exc}"
            ) from exc
        self._server.timeout = 0.5
        self._thread = threading.Thread(target=self._serve, daemon=True)
        self._thread.start()

    def _serve(self) -> None:
        srv = self._server
        if srv is None:
            return
        while not self.done_event.is_set():
            try:
                srv.handle_request()
            except Exception:
                break

    def stop(self) -> None:
        self.done_event.set()
        srv = self._server
        self._server = None
        if srv is not None:
            try:
                srv.server_close()
            except Exception:
                pass


# Pure DOM inspection & safe form interaction JS (NEVER touches CAPTCHA/Turnstile elements)
_JS_INSPECT_PAGE = r"""
(() => {
  const isVis = (el) => {
    if (!el) return false;
    const st = window.getComputedStyle(el);
    if (!st || st.display === 'none' || st.visibility === 'hidden' || parseFloat(st.opacity || '1') < 0.05) return false;
    const r = el.getBoundingClientRect();
    return r.width > 4 && r.height > 4;
  };
  const norm = (s) => (s || '').replace(/\s+/g, ' ').trim();
  const bodyText = norm(document.body ? document.body.innerText : '').slice(0, 2000);
  const lowBody = bodyText.toLowerCase();

  // Detect human-verification / CAPTCHA / phone challenges (strictly hand off to human!)
  const hasTurnstileIframe = Array.from(document.querySelectorAll('iframe')).some(f => {
    const src = (f.getAttribute('src') || '').toLowerCase();
    return (src.includes('challenges.cloudflare.com') || src.includes('turnstile') || src.includes('arkoselabs') || src.includes('hcaptcha') || src.includes('recaptcha')) && isVis(f);
  });
  const humanChallenge = hasTurnstileIframe ||
    lowBody.includes('verify you are human') ||
    lowBody.includes('confirm you are human') ||
    lowBody.includes('just a moment') ||
    lowBody.includes('checking your browser') ||
    bodyText.includes('确认您是真人') ||
    bodyText.includes('验证您是人类') ||
    bodyText.includes('请稍候');

  const phoneChallenge =
    (window.location.href || '').toLowerCase().includes('add_phone') ||
    bodyText.includes('验证您的手机') ||
    bodyText.includes('手机号验证') ||
    lowBody.includes('verify your phone');

  const inputs = Array.from(document.querySelectorAll('input')).filter(el => isVis(el) && !el.disabled && !el.readOnly);
  const isEditable = (el) => !!el && !el.disabled && !el.readOnly && el.getAttribute('aria-disabled') !== 'true';
  const findInput = (pred) => inputs.find(pred) || null;
  const rectOf = (el) => {
    if (!el) return null;
    const r = el.getBoundingClientRect();
    return {
      x: Math.round(r.left + r.width / 2),
      y: Math.round(r.top + r.height / 2),
      val: el.value || '',
      name: el.name || '',
      type: el.type || '',
      readOnly: !isEditable(el),
    };
  };

  const pwdInput = findInput(el => (el.type || '').toLowerCase() === 'password' && isEditable(el));
  const emailInput = findInput(el => {
    if (!isEditable(el)) return false;
    const t = (el.type || '').toLowerCase();
    const n = (el.name || '').toLowerCase();
    const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
    const ph = (el.getAttribute('placeholder') || '').toLowerCase();
    return t === 'email' || n === 'email' || n === 'username' || ac.includes('email') || ac.includes('username') || ph.includes('email') || ph.includes('电子邮件') || ph.includes('邮箱');
  });
  const codeInput = findInput(el => {
    if (!isEditable(el)) return false;
    const t = (el.type || '').toLowerCase();
    const n = (el.name || '').toLowerCase();
    const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
    const im = (el.getAttribute('inputmode') || '').toLowerCase();
    const ph = (el.getAttribute('placeholder') || '').toLowerCase();
    if (t === 'password' || t === 'email' || t === 'hidden' || t === 'checkbox' || t === 'radio') return false;
    return n === 'code' || n === 'otp' || ac === 'one-time-code' || im === 'numeric' || ph.includes('代码') || ph.includes('code') || ph.includes('验证码');
  });

  const buttons = Array.from(document.querySelectorAll('button, a, [role="button"]')).filter(isVis).map(el => ({
    text: norm(el.innerText || el.textContent || el.getAttribute('aria-label') || ''),
    tag: el.tagName.toLowerCase(),
    type: (el.getAttribute('type') || '').toLowerCase(),
    disabled: !!el.disabled || el.getAttribute('aria-disabled') === 'true',
    x: Math.round(el.getBoundingClientRect().left + el.getBoundingClientRect().width / 2),
    y: Math.round(el.getBoundingClientRect().top + el.getBoundingClientRect().height / 2),
  })).filter(b => b.text.length > 0 && b.text.length < 140);

  // Detect visible inline form errors
  const errNodes = Array.from(document.querySelectorAll('[role="alert"], [data-invalid="true"], .error, [class*="error"]'))
    .filter(isVis)
    .map(el => norm(el.innerText || el.textContent || ''))
    .filter(t => t.length > 2 && t.length < 220);

  return {
    url: window.location.href || '',
    title: document.title || '',
    readyState: document.readyState || '',
    body: bodyText.slice(0, 900),
    humanChallenge,
    phoneChallenge,
    emailInput: rectOf(emailInput),
    pwdInput: rectOf(pwdInput),
    codeInput: rectOf(codeInput),
    buttons,
    errors: errNodes.slice(0, 3),
  };
})()
"""


def _js_fill_input(selector_kind: str, value: str) -> str:
    val_js = json.dumps(value, ensure_ascii=False)
    return f"""
(() => {{
  const isVis = (el) => {{
    if (!el) return false;
    const st = window.getComputedStyle(el);
    if (!st || st.display === 'none' || st.visibility === 'hidden') return false;
    const r = el.getBoundingClientRect();
    return r.width > 4 && r.height > 4;
  }};
  const inputs = Array.from(document.querySelectorAll('input')).filter(el => isVis(el) && !el.disabled && !el.readOnly);
  let target = null;
  if ({json.dumps(selector_kind)} === 'password') {{
    target = inputs.find(el => (el.type || '').toLowerCase() === 'password');
  }} else if ({json.dumps(selector_kind)} === 'email') {{
    target = inputs.find(el => {{
      const t = (el.type || '').toLowerCase();
      const n = (el.name || '').toLowerCase();
      const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
      const ph = (el.getAttribute('placeholder') || '').toLowerCase();
      return t === 'email' || n === 'email' || n === 'username' || ac.includes('email') || ac.includes('username') || ph.includes('email') || ph.includes('电子邮件') || ph.includes('邮箱');
    }});
  }} else {{
    target = inputs.find(el => {{
      const t = (el.type || '').toLowerCase();
      const n = (el.name || '').toLowerCase();
      const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
      const im = (el.getAttribute('inputmode') || '').toLowerCase();
      const ph = (el.getAttribute('placeholder') || '').toLowerCase();
      if (t === 'password' || t === 'email' || t === 'hidden' || t === 'checkbox' || t === 'radio') return false;
      return n === 'code' || n === 'otp' || ac === 'one-time-code' || im === 'numeric' || ph.includes('代码') || ph.includes('code') || ph.includes('验证码');
    }});
  }}
  if (!target) return false;
  target.focus();
  const proto = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value');
  if (proto && proto.set) proto.set.call(target, {val_js});
  else target.value = {val_js};
  target.dispatchEvent(new Event('input', {{ bubbles: true }}));
  target.dispatchEvent(new Event('change', {{ bubbles: true }}));
  return true;
}})()
"""


def _cdp_click(cdp: _MinimalCDP, x: int, y: int) -> None:
    cdp.call("Input.dispatchMouseEvent", {"type": "mouseMoved", "x": x, "y": y})
    time.sleep(0.06)
    cdp.call("Input.dispatchMouseEvent", {"type": "mousePressed", "x": x, "y": y, "button": "left", "clickCount": 1})
    time.sleep(0.05)
    cdp.call("Input.dispatchMouseEvent", {"type": "mouseReleased", "x": x, "y": y, "button": "left", "clickCount": 1})


def _cdp_press_enter(cdp: _MinimalCDP) -> None:
    for ev_type in ("rawKeyDown", "char", "keyUp"):
        params = {"type": ev_type, "key": "Enter", "code": "Enter", "windowsVirtualKeyCode": 13, "nativeVirtualKeyCode": 13}
        if ev_type == "char":
            params["text"] = "\r"
        cdp.call("Input.dispatchKeyEvent", params)
        time.sleep(0.03)


def _cdp_type_input(cdp: _MinimalCDP, selector_kind: str, value: str) -> bool:
    """Focus the visible input, clear it, and type via genuine CDP Input.insertText (trusted React event)."""
    kind_js = json.dumps(selector_kind)
    js_locate = f"""
(() => {{
  const isVis = (el) => {{
    if (!el) return false;
    const st = window.getComputedStyle(el);
    if (!st || st.display === 'none' || st.visibility === 'hidden') return false;
    const r = el.getBoundingClientRect();
    return r.width > 4 && r.height > 4;
  }};
  const inputs = Array.from(document.querySelectorAll('input')).filter(el => isVis(el) && !el.disabled && !el.readOnly);
  let target = null;
  if ({kind_js} === 'password') {{
    target = inputs.find(el => (el.type || '').toLowerCase() === 'password');
  }} else if ({kind_js} === 'email') {{
    target = inputs.find(el => {{
      const t = (el.type || '').toLowerCase();
      const n = (el.name || '').toLowerCase();
      const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
      const ph = (el.getAttribute('placeholder') || '').toLowerCase();
      return t === 'email' || n === 'email' || n === 'username' || n === 'login_hint' || ac.includes('email') || ac.includes('username') || ph.includes('email') || ph.includes('电子邮件') || ph.includes('邮箱');
    }});
  }} else {{
    target = inputs.find(el => {{
      const t = (el.type || '').toLowerCase();
      const n = (el.name || '').toLowerCase();
      const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
      const im = (el.getAttribute('inputmode') || '').toLowerCase();
      const ph = (el.getAttribute('placeholder') || '').toLowerCase();
      if (t === 'password' || t === 'email' || t === 'hidden' || t === 'checkbox' || t === 'radio') return false;
      return n === 'code' || n === 'otp' || ac === 'one-time-code' || im === 'numeric' || ph.includes('代码') || ph.includes('code') || ph.includes('验证码');
    }});
  }}
  if (!target) return null;
  target.scrollIntoView({{ block: 'center', inline: 'center' }});
  target.focus();
  try {{ target.select(); }} catch (_) {{}}
  const r = target.getBoundingClientRect();
  return {{ x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2), hadVal: !!(target.value || '') }};
}})()
"""
    pos = cdp.eval_js(js_locate, timeout=6.0)
    if not isinstance(pos, dict) or not pos.get("x"):
        return False
    time.sleep(0.18)
    _cdp_click(cdp, int(pos["x"]), int(pos["y"]))
    time.sleep(0.08)
    # 选中已有内容并用真实退格清除
    cdp.eval_js("""
(() => {
  const el = document.activeElement;
  if (el && el.tagName === 'INPUT') { try { el.select(); } catch (_) {} }
})()
""")
    cdp.call("Input.dispatchKeyEvent", {"type": "rawKeyDown", "key": "Backspace", "code": "Backspace", "windowsVirtualKeyCode": 8})
    cdp.call("Input.dispatchKeyEvent", {"type": "keyUp", "key": "Backspace", "code": "Backspace", "windowsVirtualKeyCode": 8})
    time.sleep(0.05)
    cdp.call("Input.insertText", {"text": str(value)})
    time.sleep(0.12)
    return True


def _cdp_type_password_index(cdp: _MinimalCDP, index: int, value: str) -> bool:
    """Focus the index-th visible input[type='password'] and type via genuine CDP Input.insertText."""
    js_locate = f"""
(() => {{
  const isVis = (el) => {{
    if (!el) return false;
    const st = window.getComputedStyle(el);
    if (!st || st.display === 'none' || st.visibility === 'hidden') return false;
    const r = el.getBoundingClientRect();
    return r.width > 4 && r.height > 4;
  }};
  const fields = Array.from(document.querySelectorAll('input[type="password"]'))
    .filter(el => isVis(el) && !el.disabled && !el.readOnly);
  const target = fields[{int(index)}];
  if (!target) return null;
  target.scrollIntoView({{ block: 'center', inline: 'center' }});
  target.focus();
  try {{ target.select(); }} catch (_) {{}}
  const r = target.getBoundingClientRect();
  return {{ x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) }};
}})()
"""
    pos = cdp.eval_js(js_locate, timeout=6.0)
    if not isinstance(pos, dict) or not pos.get("x"):
        return False
    time.sleep(0.15)
    _cdp_click(cdp, int(pos["x"]), int(pos["y"]))
    time.sleep(0.08)
    cdp.eval_js("""
(() => {
  const el = document.activeElement;
  if (el && el.tagName === 'INPUT') { try { el.select(); } catch (_) {} }
})()
""")
    cdp.call("Input.dispatchKeyEvent", {"type": "rawKeyDown", "key": "Backspace", "code": "Backspace", "windowsVirtualKeyCode": 8})
    cdp.call("Input.dispatchKeyEvent", {"type": "keyUp", "key": "Backspace", "code": "Backspace", "windowsVirtualKeyCode": 8})
    time.sleep(0.05)
    cdp.call("Input.insertText", {"text": str(value)})
    time.sleep(0.12)
    return True


def _click_button_live(cdp: _MinimalCDP, keywords: tuple[str, ...], prefer_submit: bool = False) -> bool:
    """Re-locate the target button in live DOM (avoiding stale coordinates during CSS/scroll) and click via CDP."""
    kw_json = json.dumps([k.lower() for k in keywords], ensure_ascii=False)
    pref_js = "true" if prefer_submit else "false"
    js_scroll = f"""
(() => {{
  const isVis = (el) => {{
    if (!el) return false;
    const st = window.getComputedStyle(el);
    if (!st || st.display === 'none' || st.visibility === 'hidden' || parseFloat(st.opacity || '1') < 0.05) return false;
    const r = el.getBoundingClientRect();
    return r.width > 4 && r.height > 4;
  }};
  const norm = (s) => (s || '').replace(/\\s+/g, ' ').trim().toLowerCase();
  const kws = {kw_json};
  const prefSub = {pref_js};
  const activeForm = document.activeElement && document.activeElement.closest ? document.activeElement.closest('form') : null;
  const pickFrom = (root) => {{
    const els = Array.from(root.querySelectorAll('button, a, [role="button"]')).filter(isVis);
    const cands = [];
    for (const el of els) {{
      if (el.disabled || el.getAttribute('aria-disabled') === 'true') continue;
      const t = norm(el.innerText || el.textContent || el.getAttribute('aria-label') || '');
      if (!t || t.length >= 140) continue;
      const isSub = (el.getAttribute('type') || '').toLowerCase() === 'submit';
      for (const kw of kws) {{
        if (t === kw) {{ cands.push([prefSub && isSub ? 0 : 1, el]); break; }}
        if (t.includes(kw)) {{ cands.push([prefSub && isSub ? 2 : 3, el]); break; }}
      }}
    }}
    cands.sort((a, b) => a[0] - b[0]);
    return cands.length ? cands[0][1] : null;
  }};
  let el = (prefSub && activeForm) ? pickFrom(activeForm) : null;
  if (!el) el = pickFrom(document);
  if (!el) return false;
  el.scrollIntoView({{ block: 'center', inline: 'center' }});
  window.__cpTargetBtn = el;
  return true;
}})()
"""
    found = cdp.eval_js(js_scroll, timeout=6.0)
    if not found:
        return False
    time.sleep(0.22)
    pos = cdp.eval_js("""
(() => {
  const el = window.__cpTargetBtn;
  if (!el) return null;
  const r = el.getBoundingClientRect();
  return { x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) };
})()
""", timeout=6.0)
    if isinstance(pos, dict) and pos.get("x") and pos.get("y"):
        _cdp_click(cdp, int(pos["x"]), int(pos["y"]))
        return True
    return False


def _cdp_has_live_page(cdp_port: int) -> bool:
    """Check whether the browser instance is still alive with at least one open page target."""
    try:
        with urllib.request.urlopen(f"http://127.0.0.1:{cdp_port}/json/list", timeout=1.5) as r:
            targets = json.loads(r.read().decode("utf-8"))
            return any(t.get("type") == "page" for t in targets)
    except Exception:
        return False


def _find_button(buttons: list[dict], exact_or_contains: tuple[str, ...], prefer_submit: bool = False) -> Optional[dict]:
    cands = []
    for b in buttons:
        if b.get("disabled"):
            continue
        t = (b.get("text") or "").strip().lower()
        for kw in exact_or_contains:
            kl = kw.lower()
            if t == kl:
                cands.append((0 if (prefer_submit and b.get("type") == "submit") else 1, b))
                break
            if kl in t:
                cands.append((2 if (prefer_submit and b.get("type") == "submit") else 3, b))
                break
    if not cands:
        return None
    cands.sort(key=lambda pair: pair[0])
    return cands[0][1]


def _is_fatal_auth_error(errors: list[str], body: str) -> str:
    blob = (" ".join(errors or []) + " " + (body or "")).lower()
    checks = [
        ("wrong email or password", "邮箱或密码不正确"),
        ("incorrect email address or password", "邮箱或密码不正确"),
        ("wrong password", "密码不正确"),
        ("密码不正确", "密码不正确"),
        ("电子邮件地址或密码不正确", "邮箱或密码不正确"),
        ("invalid code", "2FA 验证码无效（请检查 2FA 密钥或本机时间）"),
        ("incorrect code", "2FA 验证码无效（请检查 2FA 密钥或本机时间）"),
        ("验证码不正确", "2FA 验证码无效（请检查 2FA 密钥或本机时间）"),
        ("代码无效", "2FA 验证码无效（请检查 2FA 密钥或本机时间）"),
        ("account has been deactivated", "账号已被停用/封禁"),
        ("your account has been disabled", "账号已被停用/封禁"),
    ]
    for needle, msg in checks:
        if needle in blob:
            return msg
    return ""


def _terminate_browser(proc: Optional[subprocess.Popen], cdp: Optional[_MinimalCDP], profile_dir: str) -> None:
    if cdp is not None:
        try:
            cdp.call("Browser.close", timeout=2.0)
        except Exception:
            pass
        cdp.close()
    if proc is not None:
        try:
            proc.wait(timeout=2.5)
        except Exception:
            try:
                subprocess.run(
                    ["taskkill", "/F", "/T", "/PID", str(proc.pid)],
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    timeout=5,
                )
            except Exception:
                try:
                    proc.kill()
                except Exception:
                    pass
    if profile_dir:
        for _ in range(5):
            try:
                shutil.rmtree(profile_dir, ignore_errors=False)
                break
            except Exception:
                time.sleep(0.25)
        shutil.rmtree(profile_dir, ignore_errors=True)


def run_browser_oauth_single(
    *,
    email: str,
    password: str,
    totp_secret: str,
    browser_pref: str = "edge",
    proxy: str = "",
    timeout_total: float = 150.0,
    pkce_pair_fn: Callable[[], tuple[str, str, str]],
    totp_code_fn: Callable[[str], str],
    exchange_code_fn: Callable[[str, str, str, float], dict],
    stage_cb: Optional[Callable[[str], None]] = None,
    log_cb: Optional[Callable[[str], None]] = None,
    stop_event: Optional[threading.Event] = None,
) -> dict:
    """Open an isolated Edge/Chrome InPrivate window, auto-fill OAuth login, and exchange tokens."""
    stage = stage_cb or (lambda _s: None)
    log = log_cb or (lambda _m: None)

    exe, kind = find_browser_exe(browser_pref)
    if not exe:
        raise RuntimeError("未检测到本机 Microsoft Edge 或 Google Chrome，无法启动无痕浏览器自动登录")
    browser_label = "Edge 无痕" if kind == "edge" else "Chrome 无痕"

    verifier, challenge, state = pkce_pair_fn()
    auth_params = urllib.parse.urlencode({
        "response_type": "code",
        "client_id": CODEX_CLIENT_ID,
        "redirect_uri": CODEX_REDIRECT_URI,
        "scope": "openid profile email offline_access",
        "code_challenge": challenge,
        "code_challenge_method": "S256",
        "id_token_add_organizations": "true",
        "codex_cli_simplified_flow": "true",
        "state": state,
        "originator": "codex_cli_rs",
        "prompt": "login",
        "login_hint": email,
    })
    authorize_url = f"{CODEX_AUTHORIZE_URL}?{auth_params}"

    catcher = _OAuthCallbackCatcher(state)
    catcher.start()

    cdp_port = _free_local_port()
    profile_dir = tempfile.mkdtemp(prefix=f"codexpanel_{kind}_")
    proxy_arg, proxy_user, proxy_pass = _parse_proxy_for_browser(proxy)

    cmd = [
        exe,
        "--inprivate" if kind == "edge" else "--incognito",
        f"--user-data-dir={profile_dir}",
        f"--remote-debugging-port={cdp_port}",
        "--no-first-run",
        "--no-default-browser-check",
        "--disable-sync",
        "--disable-extensions",
        "--disable-popup-blocking",
        "--window-size=700,820",
        "--window-position=80,60",
    ]
    if proxy_arg:
        cmd.append(f"--proxy-server={proxy_arg}")
    cmd.append("about:blank")

    proc: Optional[subprocess.Popen] = None
    cdp: Optional[_MinimalCDP] = None
    try:
        stage(f"启动 {browser_label} 窗口")
        log(f"启动 {browser_label}：{os.path.basename(exe)} (CDP={cdp_port})")
        popen_kw: dict = {"stdout": subprocess.DEVNULL, "stderr": subprocess.DEVNULL}
        if os.name == "nt":
            si = subprocess.STARTUPINFO()
            si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
            si.wShowWindow = 1  # SW_SHOWNORMAL，确保从无控制台子进程拉起时窗口正常显示
            popen_kw["startupinfo"] = si
            popen_kw["creationflags"] = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
        proc = subprocess.Popen(cmd, **popen_kw)

        ws_url = ""
        for _ in range(60):
            if stop_event is not None and stop_event.is_set():
                raise RuntimeError("用户已中止")
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{cdp_port}/json/list", timeout=1.5) as r:
                    targets = json.loads(r.read().decode("utf-8"))
                    pages = [t for t in targets if t.get("type") == "page" and t.get("webSocketDebuggerUrl")]
                    if pages:
                        ws_url = pages[0]["webSocketDebuggerUrl"]
                        break
            except Exception:
                pass
            if proc.poll() is not None and _ >= 8:
                # 若 Edge 启动器移交到子进程，再确认一次调试端口是否可用
                if not _cdp_has_live_page(cdp_port):
                    raise RuntimeError(f"{browser_label} 窗口意外提前退出 (code={proc.returncode})")
            time.sleep(0.25)

        if not ws_url:
            raise RuntimeError(f"连接 {browser_label} 调试接口超时")

        cdp = _MinimalCDP(ws_url, timeout=12.0)
        cdp.call("Page.enable")
        cdp.call("Runtime.enable")
        try:
            cdp.call("Page.bringToFront")
        except Exception:
            pass
        if proxy_user or proxy_pass:
            try:
                cdp.call("Fetch.enable", {"handleAuthRequests": True})
                def _on_auth(params: dict) -> None:
                    req_id = params.get("requestId")
                    if req_id:
                        try:
                            cdp.call("Fetch.continueWithAuth", {
                                "requestId": req_id,
                                "authChallengeResponse": {
                                    "response": "ProvideCredentials",
                                    "username": proxy_user,
                                    "password": proxy_pass,
                                },
                            }, timeout=5.0)
                        except Exception:
                            pass
                cdp.on_event("Fetch.authRequired", _on_auth)
            except Exception:
                pass

        stage("打开官方 OAuth 登录页")
        cdp.call("Page.navigate", {"url": authorize_url})

        deadline = time.time() + max(45.0, float(timeout_total or 150.0))
        step_counts: dict[str, int] = {}
        last_stage = ""
        human_notified = False
        last_action_at = 0.0
        dead_checks = 0

        def set_stage(s: str) -> None:
            nonlocal last_stage
            if s != last_stage:
                last_stage = s
                stage(s)

        while time.time() < deadline:
            if stop_event is not None and stop_event.is_set():
                raise RuntimeError("用户已中止")
            if catcher.done_event.is_set():
                break

            time.sleep(0.65)
            if catcher.done_event.is_set():
                break

            try:
                info = cdp.eval_js(_JS_INSPECT_PAGE, timeout=8.0)
                dead_checks = 0
            except Exception:
                # 仅当进程已退出且调试端口连续 2 次无存活页面时才判定窗口被关闭
                if not _cdp_has_live_page(cdp_port):
                    dead_checks += 1
                    if dead_checks >= 2 or proc.poll() is not None:
                        if catcher.done_event.is_set():
                            break
                        rc_hint = f" (code={proc.returncode})" if proc.poll() is not None else ""
                        raise RuntimeError(f"{browser_label} 窗口已被关闭{rc_hint}")
                continue
            if not isinstance(info, dict):
                continue

            url = str(info.get("url") or "")
            low_url = url.lower()
            body = str(info.get("body") or "")
            low_body = body.lower()
            errors = info.get("errors") or []

            # 如果页面已经跳到了 localhost:1455/auth/callback，从 URL 兜底直接提取 code
            redirect_code = catcher.code_from_redirect(url)
            if redirect_code:
                catcher.code = redirect_code
                catcher.done_event.set()
                break

            # 1) 遇到 Cloudflare / 人机验证 / 手机验证：严格交由用户手动处理，绝不绕过
            if info.get("humanChallenge") or info.get("phoneChallenge"):
                msg = f"请在 {browser_label} 窗口中手动完成手机验证…" if info.get("phoneChallenge") else f"请在 {browser_label} 窗口中手动完成人机验证…"
                set_stage(msg)
                if not human_notified:
                    log(msg + "（完成后将自动继续）")
                    human_notified = True
                continue
            human_notified = False

            # 等待页面加载完成再自动点击，避免 CSS 未加载完时坐标漂移或 React 未挂载
            if info.get("readyState") not in ("complete", "interactive"):
                continue

            # 2) 检查明确的账号/密码/2FA 错误（防止无限重试）
            fatal_err = _is_fatal_auth_error(errors, body)
            if fatal_err and sum(step_counts.values()) > 0:
                raise RuntimeError(fatal_err)

            # 节流：每次自动点击后给页面留足 3.2s 响应与跳转时间，避免重复提交密码/2FA
            if time.time() - last_action_at < 3.2:
                continue

            # 3) 「你的会话已结束」页 -> 点击「登录 / Log in」
            if ("会话已结束" in body or "session has ended" in low_body) and not info.get("emailInput") and not info.get("pwdInput"):
                if step_counts.get("session_login", 0) < 2 and _click_button_live(cdp, ("登录", "log in", "sign in")):
                    set_stage("重新进入登录页")
                    log("检测到会话提示页，点击重新登录")
                    step_counts["session_login"] = step_counts.get("session_login", 0) + 1
                    last_action_at = time.time()
                    continue

            # 4) 「检查你的收件箱 / Check your inbox」邮箱验证码页 -> 点击「改用密码继续」
            is_inbox_page = ("收件箱" in body or "check your inbox" in low_body or "email_otp" in low_url or "email-verification" in low_url)
            if is_inbox_page:
                if step_counts.get("switch_pwd", 0) < 2 and _click_button_live(cdp, ("使用密码继续", "改用密码继续", "使用密码登录", "continue with password", "log in with password", "use password", "使用密码")):
                    set_stage("切换为密码登录")
                    log("检测到邮箱验证码页，自动点击「改用密码继续」")
                    step_counts["switch_pwd"] = step_counts.get("switch_pwd", 0) + 1
                    last_action_at = time.time()
                    continue

            # 5) 密码输入页（优先于邮箱页，避免 /log-in/password 上存在预填邮箱框时误走邮箱分支）
            if info.get("pwdInput"):
                if info.get("readyState") != "complete":
                    continue
                if step_counts.get("password", 0) < 2:
                    set_stage("输入登录密码")
                    log("自动填入登录密码并点击继续")
                    _cdp_type_input(cdp, "password", password)
                    time.sleep(0.3)
                    if not _click_button_live(cdp, ("继续", "continue", "登录", "log in", "sign in"), prefer_submit=True):
                        _cdp_press_enter(cdp)
                    step_counts["password"] = step_counts.get("password", 0) + 1
                    last_action_at = time.time()
                    continue

            # 6) 邮箱输入页（仅在无密码框且邮箱框可编辑时执行）
            if info.get("emailInput") and not info.get("pwdInput"):
                if info.get("readyState") != "complete":
                    continue
                if step_counts.get("email", 0) < 2:
                    set_stage("输入账号邮箱")
                    log("自动填入账号邮箱并点击继续")
                    _cdp_type_input(cdp, "email", email)
                    time.sleep(0.3)
                    if not _click_button_live(cdp, ("继续", "continue", "下一步", "next"), prefer_submit=True):
                        _cdp_press_enter(cdp)
                    step_counts["email"] = step_counts.get("email", 0) + 1
                    last_action_at = time.time()
                    continue

            # 7) 2FA 身份验证器页（排除邮箱 OTP 页，避免往邮箱验证码框里填 TOTP）
            if info.get("codeInput") and not is_inbox_page:
                is_totp_page = (
                    "验证器" in body
                    or "authenticator" in low_body
                    or "mfa" in low_url
                    or "one-time" in low_body
                    or "6 位" in body
                    or "6-digit" in low_body
                )
                if is_totp_page and totp_secret and step_counts.get("totp", 0) < 2:
                    set_stage("填入实时 6 位 2FA 码")
                    log("自动生成并填入实时 6 位 2FA 验证码")
                    code6 = totp_code_fn(totp_secret)
                    _cdp_type_input(cdp, "code", code6)
                    time.sleep(0.3)
                    if not _click_button_live(cdp, ("继续", "continue", "验证", "verify"), prefer_submit=True):
                        _cdp_press_enter(cdp)
                    step_counts["totp"] = step_counts.get("totp", 0) + 1
                    last_action_at = time.time()
                    continue

            # 8) OAuth 账号确认 / 选择工作空间 / 授权继续页（绝不在登录/密码/2FA 输入页误触发）
            is_auth_input_page = (
                bool(info.get("emailInput"))
                or bool(info.get("pwdInput"))
                or bool(info.get("codeInput"))
                or "/log-in" in low_url
                or "/u/login" in low_url
                or "/mfa" in low_url
                or is_inbox_page
            )
            if "auth.openai.com" in low_url and not is_auth_input_page:
                # 8a) 「欢迎回来 · 选择一个账号以继续访问 Codex」点击包含当前邮箱的账号卡片
                if step_counts.get("pick_account", 0) < 2 and _click_button_live(cdp, (email.lower(),)):
                    set_stage("确认登录账号")
                    log("自动选择登录账号卡片")
                    step_counts["pick_account"] = step_counts.get("pick_account", 0) + 1
                    last_action_at = time.time()
                    continue
                # 8b) 「选择一个工作空间」-> 优先点选工作空间项并点「继续」
                if "工作空间" in body or "workspace" in low_body:
                    if step_counts.get("pick_ws", 0) == 0 and _click_button_live(cdp, ("个人账户", "personal account", "personal")):
                        set_stage("选择工作空间")
                        log("自动选择个人工作空间")
                        step_counts["pick_ws"] = 1
                        last_action_at = time.time()
                        continue
                # 8c) 通用「继续 / Allow / Authorize」授权确认按钮
                if any(k in body or k in low_body for k in ("继续访问", "authorize", "allow", "工作空间", "workspace", "consent", "sign in to codex")):
                    consent_key = "consent_" + url[:60]
                    if step_counts.get(consent_key, 0) < 2 and _click_button_live(cdp, ("继续", "continue", "允许", "allow", "authorize"), prefer_submit=True):
                        set_stage("确认 OAuth 授权")
                        log("点击确认 OAuth 授权，等待回调…")
                        step_counts[consent_key] = step_counts.get(consent_key, 0) + 1
                        last_action_at = time.time()
                        continue

        if catcher.error:
            raise RuntimeError(f"OAuth 回调返回错误：{catcher.error}")
        if not catcher.code:
            raise RuntimeError("等待 Edge 无痕授权回调超时（请检查网络/代理或账号验证状态）")

        stage("换取 Codex 官方三件套 Token")
        tokens = exchange_code_fn(catcher.code, verifier, proxy, 35.0)
        return tokens
    finally:
        catcher.stop()
        _terminate_browser(proc, cdp, profile_dir)


# ─────────────────────────────────────────────────────────────────────────────
# 真实 Edge / Chrome 无痕浏览器：ChatGPT Web 登录 + 提取 AT / 换绑 2FA
# ─────────────────────────────────────────────────────────────────────────────

def _browser_fetch_json(
    cdp: _MinimalCDP,
    method: str,
    url: str,
    *,
    headers: Optional[dict] = None,
    body: Optional[str] = None,
    timeout: float = 30.0,
) -> tuple[int, object, str]:
    """Execute a genuine same-origin fetch() inside the live Edge/Chrome tab."""
    m_js = json.dumps(str(method or "GET").upper())
    u_js = json.dumps(str(url or ""))
    h_js = json.dumps(headers or {}, ensure_ascii=False)
    b_js = json.dumps(body, ensure_ascii=False) if body is not None else "null"
    expr = f"""
(async () => {{
  const opts = {{
    method: {m_js},
    credentials: 'include',
    headers: Object.assign({{}}, {h_js}),
  }};
  const rawBody = {b_js};
  if (rawBody !== null && opts.method !== 'GET' && opts.method !== 'HEAD') {{
    opts.body = rawBody;
  }}
  const dm = document.cookie.match(/(?:^|;\\s*)oai-did=([^;]+)/);
  if (dm && !opts.headers['oai-device-id']) {{
    opts.headers['oai-device-id'] = decodeURIComponent(dm[1]);
  }}
  const resp = await fetch({u_js}, opts);
  const text = await resp.text();
  return {{ status: resp.status, text }};
}})()
"""
    res = cdp.eval_js_async(expr, timeout=timeout)
    if not isinstance(res, dict):
        raise RuntimeError(f"浏览器 fetch({url}) 未返回有效响应")
    status = int(res.get("status") or 0)
    text = str(res.get("text") or "")
    try:
        data = json.loads(text) if text.strip() else {}
    except Exception:
        data = {"_raw": text[:400]}
    return status, data, text


def _get_session_cookie_from_cdp(cdp: _MinimalCDP) -> str:
    for method, params in (
        ("Network.getCookies", {"urls": ["https://chatgpt.com"]}),
        ("Network.getAllCookies", None),
    ):
        try:
            res = cdp.call(method, params, timeout=8.0)
            for ck in (res.get("cookies") or []):
                domain = str(ck.get("domain") or "").lower()
                name = str(ck.get("name") or "")
                if ("chatgpt.com" in domain or "openai.com" in domain) and name in ("__Secure-next-auth.session-token", "next-auth.session-token") and ck.get("value"):
                    return str(ck["value"])
        except Exception:
            pass
    return ""


def _make_browser_backend_client(
    cdp: _MinimalCDP,
    access_token: str,
    *,
    account_id: str = "",
    log=None,
    pace_mfa: bool = False,
):
    """Subclass gpt2fa.chatgpt_ops.BackendClient so every /backend-api call runs via real Edge fetch()."""
    from gpt2fa.chatgpt_ops import BackendClient, OpsError, token_auth_claims

    class _BrowserBackendClient(BackendClient):
        def __init__(self):
            self.ps = None
            self._cdp = cdp
            self.access_token = str(access_token or "").strip()
            self.account_id = str(account_id or "").strip() or str(
                token_auth_claims(self.access_token).get("chatgpt_account_id") or ""
            )
            self.log = log or (lambda _m: None)
            self._pace_mfa = bool(pace_mfa)

        def call(
            self,
            method: str,
            url: str,
            *,
            body=None,
            referer: str = "https://chatgpt.com/",
            allow_status: tuple[int, ...] = (),
        ):
            if self._pace_mfa and method.upper() == "POST" and "/accounts/mfa/" in str(url):
                pause_s = random.uniform(1.5, 3.5)
                time.sleep(pause_s)
            payload = None
            if body is not None:
                payload = body if isinstance(body, str) else json.dumps(body, separators=(",", ":"))
            hdrs = {
                "authorization": f"Bearer {self.access_token}",
                "accept": "*/*",
            }
            if payload is not None:
                hdrs["content-type"] = "application/json"
            if self.account_id:
                hdrs["ChatGPT-Account-ID"] = self.account_id
            status, data, text = _browser_fetch_json(self._cdp, method, url, headers=hdrs, body=payload, timeout=30.0)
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

    return _BrowserBackendClient()


def _launch_and_login_chatgpt_web(
    *,
    email: str,
    password: str,
    totp_secret: str,
    browser_pref: str = "edge",
    proxy: str = "",
    timeout_total: float = 150.0,
    totp_code_fn: Callable[[str], str],
    stage_cb: Optional[Callable[[str], None]] = None,
    log_cb: Optional[Callable[[str], None]] = None,
    stop_event: Optional[threading.Event] = None,
    fail_on_verification: bool = False,
):
    """Open isolated Edge/Chrome InPrivate, log into chatgpt.com via real clicks, return (proc, cdp, profile_dir, session, session_token)."""
    stage = stage_cb or (lambda _s: None)
    log = log_cb or (lambda _m: None)

    exe, kind = find_browser_exe(browser_pref)
    if not exe:
        raise RuntimeError("未检测到本机 Microsoft Edge 或 Google Chrome，无法启动无痕浏览器")
    browser_label = "Edge 无痕" if kind == "edge" else "Chrome 无痕"

    cdp_port = _free_local_port()
    profile_dir = tempfile.mkdtemp(prefix=f"codexpanel_{kind}_web_")
    proxy_arg, proxy_user, proxy_pass = _parse_proxy_for_browser(proxy)

    cmd = [
        exe,
        "--inprivate" if kind == "edge" else "--incognito",
        f"--user-data-dir={profile_dir}",
        f"--remote-debugging-port={cdp_port}",
        "--no-first-run",
        "--no-default-browser-check",
        "--disable-sync",
        "--disable-extensions",
        "--disable-popup-blocking",
        "--window-size=760,840",
        "--window-position=80,50",
    ]
    if proxy_arg:
        cmd.append(f"--proxy-server={proxy_arg}")
    cmd.append("about:blank")

    proc: Optional[subprocess.Popen] = None
    cdp: Optional[_MinimalCDP] = None
    try:
        stage(f"启动 {browser_label} 窗口")
        log(f"启动 {browser_label}：{os.path.basename(exe)} (CDP={cdp_port})")
        popen_kw: dict = {"stdout": subprocess.DEVNULL, "stderr": subprocess.DEVNULL}
        if os.name == "nt":
            si = subprocess.STARTUPINFO()
            si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
            si.wShowWindow = 1
            popen_kw["startupinfo"] = si
            popen_kw["creationflags"] = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
        proc = subprocess.Popen(cmd, **popen_kw)

        ws_url = ""
        for idx_wait in range(60):
            if stop_event is not None and stop_event.is_set():
                raise RuntimeError("用户已中止")
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{cdp_port}/json/list", timeout=1.5) as r:
                    targets = json.loads(r.read().decode("utf-8"))
                    pages = [t for t in targets if t.get("type") == "page" and t.get("webSocketDebuggerUrl")]
                    if pages:
                        ws_url = pages[0]["webSocketDebuggerUrl"]
                        break
            except Exception:
                pass
            if proc.poll() is not None and idx_wait >= 8:
                if not _cdp_has_live_page(cdp_port):
                    raise RuntimeError(f"{browser_label} 窗口意外提前退出 (code={proc.returncode})")
            time.sleep(0.25)

        if not ws_url:
            raise RuntimeError(f"连接 {browser_label} 调试接口超时")

        cdp = _MinimalCDP(ws_url, timeout=12.0)
        cdp.call("Page.enable")
        cdp.call("Runtime.enable")
        try:
            cdp.call("Network.enable")
            cdp.call("Page.bringToFront")
        except Exception:
            pass

        if proxy_user or proxy_pass:
            try:
                cdp.call("Fetch.enable", {"handleAuthRequests": True})
                def _on_auth(params: dict) -> None:
                    req_id = params.get("requestId")
                    if req_id:
                        try:
                            cdp.call("Fetch.continueWithAuth", {
                                "requestId": req_id,
                                "authChallengeResponse": {
                                    "response": "ProvideCredentials",
                                    "username": proxy_user,
                                    "password": proxy_pass,
                                },
                            }, timeout=5.0)
                        except Exception:
                            pass
                cdp.on_event("Fetch.authRequired", _on_auth)
            except Exception:
                pass

        stage("打开 ChatGPT 登录页")
        cdp.call("Page.navigate", {"url": "https://chatgpt.com/auth/login"})

        deadline = time.time() + max(60.0, float(timeout_total or 150.0))
        step_counts: dict[str, int] = {}
        last_stage = ""
        human_notified = False
        last_action_at = 0.0
        dead_checks = 0
        logged_in_session = None

        def set_stage(s: str) -> None:
            nonlocal last_stage
            if s != last_stage:
                last_stage = s
                stage(s)

        while time.time() < deadline:
            if stop_event is not None and stop_event.is_set():
                raise RuntimeError("用户已中止")
            time.sleep(0.75)

            try:
                info = cdp.eval_js(_JS_INSPECT_PAGE, timeout=8.0)
                dead_checks = 0
            except Exception:
                if not _cdp_has_live_page(cdp_port):
                    dead_checks += 1
                    if dead_checks >= 2 or proc.poll() is not None:
                        rc_hint = f" (code={proc.returncode})" if proc.poll() is not None else ""
                        raise RuntimeError(f"{browser_label} 窗口已被关闭{rc_hint}")
                continue
            if not isinstance(info, dict):
                continue

            url = str(info.get("url") or "")
            low_url = url.lower()
            body = str(info.get("body") or "")
            low_body = body.lower()
            errors = info.get("errors") or []

            # 1) 遇到 Cloudflare / 人机验证 / 手机验证
            if info.get("humanChallenge") or info.get("phoneChallenge"):
                if fail_on_verification:
                    err = RuntimeError("触发人机或手机验证（改密模式不暂停人工处理）")
                    err.code = "verification_required"
                    raise err
                msg = f"请在 {browser_label} 窗口中手动完成手机验证…" if info.get("phoneChallenge") else f"请在 {browser_label} 窗口中手动完成人机验证…"
                set_stage(msg)
                if not human_notified:
                    log(msg + "（完成后将自动继续）")
                    human_notified = True
                # 人机验证后官网常会重定向回首页或登录页，允许重新填表
                step_counts["home_login"] = 0
                step_counts["email"] = 0
                continue
            human_notified = False

            # 2) 若已在 chatgpt.com 主站且完成了登录动作（或本身已有会话），直接通过浏览器 fetch 检查 /api/auth/session
            if "chatgpt.com" in low_url and "/auth/login" not in low_url:
                try:
                    st_s, s_data, _ = _browser_fetch_json(cdp, "GET", "https://chatgpt.com/api/auth/session", timeout=12.0)
                    if st_s == 200 and isinstance(s_data, dict) and str(s_data.get("accessToken") or "").strip():
                        logged_in_session = s_data
                        break
                except Exception:
                    pass

            if info.get("readyState") not in ("complete", "interactive"):
                continue

            fatal_err = _is_fatal_auth_error(errors, body)
            if fatal_err and sum(step_counts.values()) > 0:
                err = RuntimeError(fatal_err)
                low_fe = fatal_err.lower()
                if any(k in low_fe for k in ("密码", "password", "credentials", "email")):
                    err.code = "invalid_credentials"
                raise err

            if time.time() - last_action_at < 4.2:
                continue

            # 3) ChatGPT 首页未登录 -> 点击「登录 / Log in」
            if "chatgpt.com" in low_url and not info.get("emailInput") and not info.get("pwdInput"):
                if step_counts.get("home_login", 0) < 4 and _click_button_live(cdp, ("登录", "log in", "sign in")):
                    set_stage("点击网页登录")
                    log("在 ChatGPT 首页点击「登录」")
                    step_counts["home_login"] = step_counts.get("home_login", 0) + 1
                    last_action_at = time.time()
                    continue

            # 4) 邮箱验证码页 -> 点击「使用密码继续」；若改密严格模式下持续无密码入口则快速失败
            is_inbox_page = ("收件箱" in body or "check your inbox" in low_body or "email_otp" in low_url or "email-verification" in low_url)
            if is_inbox_page:
                if step_counts.get("switch_pwd", 0) < 3 and _click_button_live(cdp, ("使用密码继续", "改用密码继续", "使用密码登录", "continue with password", "log in with password", "use password", "使用密码")):
                    set_stage("切换为密码登录")
                    log("检测到邮箱验证码页，自动点击「使用密码继续」")
                    step_counts["switch_pwd"] = step_counts.get("switch_pwd", 0) + 1
                    step_counts["inbox_stuck"] = 0
                    last_action_at = time.time()
                    continue
                if fail_on_verification and info.get("readyState") == "complete":
                    step_counts["inbox_stuck"] = step_counts.get("inbox_stuck", 0) + 1
                    if step_counts["inbox_stuck"] >= 14:
                        err = RuntimeError("需要邮箱验证码且无密码切换入口")
                        err.code = "verification_required"
                        raise err

            # 5) 密码输入页
            if info.get("pwdInput"):
                if info.get("readyState") != "complete":
                    continue
                if step_counts.get("password", 0) < 3:
                    set_stage("输入登录密码")
                    log("自动填入登录密码并点击继续")
                    _cdp_type_input(cdp, "password", password)
                    time.sleep(0.3)
                    if not _click_button_live(cdp, ("继续", "continue", "登录", "log in", "sign in"), prefer_submit=True):
                        _cdp_press_enter(cdp)
                    step_counts["password"] = step_counts.get("password", 0) + 1
                    last_action_at = time.time()
                    continue

            # 6) 邮箱输入页
            if info.get("emailInput") and not info.get("pwdInput"):
                if info.get("readyState") != "complete":
                    continue
                if step_counts.get("email", 0) < 4:
                    set_stage("输入账号邮箱")
                    log("自动填入账号邮箱并点击继续")
                    _cdp_type_input(cdp, "email", email)
                    time.sleep(0.3)
                    if not _click_button_live(cdp, ("继续", "continue", "下一步", "next"), prefer_submit=True):
                        _cdp_press_enter(cdp)
                    step_counts["email"] = step_counts.get("email", 0) + 1
                    last_action_at = time.time()
                    continue

            # 7) 2FA 身份验证器页
            if info.get("codeInput") and not is_inbox_page:
                is_totp_page = (
                    "验证器" in body
                    or "authenticator" in low_body
                    or "mfa" in low_url
                    or "one-time" in low_body
                    or "6 位" in body
                    or "6-digit" in low_body
                )
                if is_totp_page and totp_secret and step_counts.get("totp", 0) < 3:
                    set_stage("填入实时 6 位 2FA 码")
                    log("自动生成并填入实时 6 位 2FA 验证码")
                    code6 = totp_code_fn(totp_secret)
                    _cdp_type_input(cdp, "code", code6)
                    time.sleep(0.3)
                    if not _click_button_live(cdp, ("继续", "continue", "验证", "verify"), prefer_submit=True):
                        _cdp_press_enter(cdp)
                    step_counts["totp"] = step_counts.get("totp", 0) + 1
                    last_action_at = time.time()
                    continue

            # 8) 账号/工作空间选择页
            if "auth.openai.com" in low_url and not info.get("emailInput") and not info.get("pwdInput") and not info.get("codeInput") and "/log-in" not in low_url:
                if step_counts.get("pick_account", 0) < 2 and _click_button_live(cdp, (email.lower(),)):
                    set_stage("确认登录账号")
                    log("自动选择登录账号卡片")
                    step_counts["pick_account"] = step_counts.get("pick_account", 0) + 1
                    last_action_at = time.time()
                    continue
                if ("工作空间" in body or "workspace" in low_body) and step_counts.get("pick_ws", 0) == 0:
                    if _click_button_live(cdp, ("个人账户", "personal account", "personal")):
                        set_stage("选择工作空间")
                        step_counts["pick_ws"] = 1
                        last_action_at = time.time()
                        continue

        if not logged_in_session:
            raise RuntimeError(f"等待 {browser_label} 登录 ChatGPT 超时（请检查网络/代理或账号验证状态）")

        session_token = _get_session_cookie_from_cdp(cdp)
        return proc, cdp, profile_dir, logged_in_session, session_token
    except Exception:
        _terminate_browser(proc, cdp, profile_dir)
        raise


def run_browser_extract_at_single(
    *,
    email: str,
    password: str,
    totp_secret: str,
    browser_pref: str = "edge",
    proxy: str = "",
    timeout_total: float = 150.0,
    totp_code_fn: Callable[[str], str],
    stage_cb: Optional[Callable[[str], None]] = None,
    log_cb: Optional[Callable[[str], None]] = None,
    stop_event: Optional[threading.Event] = None,
) -> dict:
    """Log into chatgpt.com in real Edge/Chrome InPrivate and read /api/auth/session + plan inside the browser."""
    stage = stage_cb or (lambda _s: None)
    log = log_cb or (lambda _m: None)
    proc = cdp = None
    profile_dir = ""
    try:
        proc, cdp, profile_dir, session, session_token = _launch_and_login_chatgpt_web(
            email=email,
            password=password,
            totp_secret=totp_secret,
            browser_pref=browser_pref,
            proxy=proxy,
            timeout_total=timeout_total,
            totp_code_fn=totp_code_fn,
            stage_cb=stage,
            log_cb=log,
            stop_event=stop_event,
        )
        at = str(session.get("accessToken") or "").strip()
        acct = session.get("account") if isinstance(session.get("account"), dict) else {}
        plan = str(acct.get("planType") or session.get("planType") or "").strip().lower()
        expires = str(session.get("expires") or "")
        account_id = str(acct.get("id") or "").strip()

        stage("浏览器内校验套餐")
        try:
            client = _make_browser_backend_client(cdp, at, account_id=account_id, log=log)
            plan_info = client.plan()
            if plan_info.get("primary_plan"):
                plan = str(plan_info["primary_plan"]).lower()
            if not account_id and client.account_id:
                account_id = client.account_id
        except Exception as exc:
            log(f"浏览器内套餐校验跳过：{exc}")

        log(f"已在浏览器内提取 AT（长度 {len(at)}，套餐 {plan or '—'}）")
        return {
            "access_token": at,
            "session_token": session_token,
            "plan": plan,
            "expires": expires,
            "account_id": account_id,
            "email": email,
        }
    finally:
        _terminate_browser(proc, cdp, profile_dir)



def run_browser_rebind_2fa_single(
    *,
    email: str,
    password: str,
    totp_secret: str,
    browser_pref: str = "edge",
    proxy: str = "",
    timeout_total: float = 180.0,
    human_timeout: float = 0.0,
    clear_chats: bool = True,
    logout_all: bool = True,
    keep_session: bool = False,
    require_plus: bool = False,
    totp_code_fn: Callable[[str], str],
    stage_cb: Optional[Callable[[str], None]] = None,
    log_cb: Optional[Callable[[str], None]] = None,
    on_enrolled: Optional[Callable[[str], None]] = None,
    on_activated: Optional[Callable[[str], None]] = None,
    stop_event: Optional[threading.Event] = None,
) -> dict:
    """Log into chatgpt.com in real Edge/Chrome InPrivate and execute atomic 2FA rebind inside the browser session."""
    from gpt2fa.chatgpt_ops import (
        OpsError,
        RebindFactorClearedError,
        RebindPendingActivation,
        check_pwd_auth_window,
        clear_conversations,
        logout_all_devices,
        rebind_totp,
        rescue_activate_totp,
        revoke_other_devices,
        token_auth_claims,
    )

    started = time.time()
    stage = stage_cb or (lambda _s: None)
    log = log_cb or (lambda _m: None)
    login_wait = float(human_timeout or timeout_total or 180.0)
    proc = cdp = None
    profile_dir = ""
    out = {
        "ok": False,
        "email": email,
        "new_totp_secret": "",
        "rebind_ok": False,
        "verified_via_mfa_info": False,
        "old_factor_ids": [],
        "conversations_cleared": 0,
        "logged_out_devices": 0,
        "other_devices_revoked": 0,
        "other_devices_total": 0,
        "other_revoke_supported": None,
        "factor_cleared_no_secret": False,
        "plan": "",
        "access_token": "",
        "session_token": "",
        "session_cleared": False,
        "error": "",
        "error_code": "",
    }
    try:
        proc, cdp, profile_dir, session, session_token = _launch_and_login_chatgpt_web(
            email=email,
            password=password,
            totp_secret=totp_secret,
            browser_pref=browser_pref,
            proxy=proxy,
            timeout_total=login_wait,
            totp_code_fn=totp_code_fn,
            stage_cb=stage,
            log_cb=log,
            stop_event=stop_event,
        )
        at = str(session.get("accessToken") or "").strip()
        acct = session.get("account") if isinstance(session.get("account"), dict) else {}
        jwt_plan = str(token_auth_claims(at).get("chatgpt_plan_type") or "").strip().lower()
        out["plan"] = str(acct.get("planType") or session.get("planType") or jwt_plan or "").strip().lower()
        client = _make_browser_backend_client(cdp, at, account_id=str(acct.get("id") or ""), log=log, pace_mfa=True)

        # 1. 校验 180s 密码登录新鲜窗口（纯本地计算，零网络耗时）
        age = check_pwd_auth_window(at)
        log(f"浏览器会话登录凭证时效 {age}s / 180s")

        # 2. P0 优化：仅 require_plus=True 时查 accounts/check，非必要跳过重复套餐查询
        if require_plus:
            stage("校验套餐")
            try:
                plan_info = client.plan()
                if plan_info.get("primary_plan"):
                    out["plan"] = str(plan_info["primary_plan"]).lower()
                if not plan_info.get("has_active_plus"):
                    log("非 Plus 账号，跳过换绑")
                    if logout_all and not keep_session:
                        try:
                            out["logged_out_devices"] = logout_all_devices(client, log=log)
                            out["session_cleared"] = True
                        except OpsError:
                            pass
                    out["ok"] = True
                    out["elapsed_seconds"] = round(time.time() - started, 1)
                    return out
            except Exception as exc:
                log(f"套餐校验跳过，继续换绑：{exc}")

        # 2.3 切到「安全设置」页停留 2~3s，补齐真实访问轨迹
        stage("打开安全设置页")
        try:
            cdp.call("Page.navigate", {"url": "https://chatgpt.com/settings/security"}, timeout=10.0)
            wait_sec = random.uniform(2.0, 3.0)
            log(f"已打开安全设置页，停留 {wait_sec:.1f}s…")
            time.sleep(wait_sec)
        except Exception:
            pass

        # 3. 原子换绑 2FA（三段 180s 本地窗口检查 + 同源 fetch + 拟人停顿）
        stage("浏览器内换绑 2FA")
        try:
            r_res = rebind_totp(
                client,
                log=log,
                on_enrolled=on_enrolled,
                on_activated=on_activated,
            )
            out["old_factor_ids"] = list(r_res.old_factor_ids or [])
            out["new_totp_secret"] = r_res.new_secret
            out["rebind_ok"] = True
            out["verified_via_mfa_info"] = bool(r_res.verified_via_mfa_info)
        except RebindPendingActivation as exc:
            out["new_totp_secret"] = exc.secret
            # P0: 失败时不立即关闭浏览器，同会话再抢救激活一次
            stage("同会话补激活新 2FA")
            rescued_ok, rescued_mfa = rescue_activate_totp(
                client, exc.session_id, exc.secret, log=log, on_activated=on_activated,
            )
            if rescued_ok:
                out["rebind_ok"] = True
                out["verified_via_mfa_info"] = rescued_mfa
            else:
                out["error"] = str(exc)
                out["error_code"] = exc.code
                out["elapsed_seconds"] = round(time.time() - started, 1)
                return out
        except RebindFactorClearedError as exc:
            out["old_factor_ids"] = list(exc.old_factor_ids or [])
            out["factor_cleared_no_secret"] = True
            out["error"] = str(exc)
            out["error_code"] = exc.code
            out["elapsed_seconds"] = round(time.time() - started, 1)
            return out

        # 4. 清理对话（可选）
        if clear_chats:
            stage("清理对话")
            try:
                out["conversations_cleared"] = clear_conversations(client, log=log)
            except OpsError as exc:
                log(f"清理对话跳过：{exc.code}")

        # 5. 会话策略：A) 全设备登出 或 B) 保留当前会话并导入 AT（同时尝试单台踢其他设备）
        if logout_all and not keep_session:
            stage("全设备登出")
            try:
                out["logged_out_devices"] = logout_all_devices(client, log=log)
            except OpsError as exc:
                log(f"全设备登出跳过：{exc.code}")
            out["session_cleared"] = True
        else:
            stage("保留当前会话并尝试清理其他设备")
            rk = revoke_other_devices(client, log=log)
            out["other_devices_revoked"] = int(rk.get("revoked") or 0)
            out["other_devices_total"] = int(rk.get("other_devices") or 0)
            out["other_revoke_supported"] = rk.get("supported")
            out["access_token"] = at
            out["session_token"] = session_token
            out["session_cleared"] = False

        out["ok"] = True
        out["elapsed_seconds"] = round(time.time() - started, 1)
        return out
    except Exception as exc:
        out["error"] = str(exc)
        out["error_code"] = str(getattr(exc, "code", "") or type(exc).__name__)
        out["elapsed_seconds"] = round(time.time() - started, 1)
        return out
    finally:
        _terminate_browser(proc, cdp, profile_dir)




def run_browser_recover_2fa_single(
    *,
    email: str,
    password: str,
    totp_secret: str,
    browser_pref: str = "edge",
    proxy: str = "",
    human_timeout: float = 180.0,
    totp_code_fn: Callable[[str], str],
    stage_cb: Optional[Callable[[str], None]] = None,
    log_cb: Optional[Callable[[str], None]] = None,
    on_enrolled: Optional[Callable[[str], None]] = None,
    on_activated: Optional[Callable[[str], None]] = None,
    stop_event: Optional[threading.Event] = None,
) -> dict:
    """Log in via Edge/Chrome InPrivate and verify/recover a CANDIDATE or PENDING_ACTIVATION 2FA state."""
    from gpt2fa.chatgpt_ops import verify_or_recover_totp

    started = time.time()
    stage = stage_cb or (lambda _s: None)
    log = log_cb or (lambda _m: None)
    proc = cdp = None
    profile_dir = ""
    out = {
        "ok": False,
        "email": email,
        "status": "",
        "new_totp_secret": "",
        "rebind_ok": False,
        "error": "",
        "error_code": "",
    }
    try:
        proc, cdp, profile_dir, session, _ = _launch_and_login_chatgpt_web(
            email=email,
            password=password,
            totp_secret=totp_secret,
            browser_pref=browser_pref,
            proxy=proxy,
            timeout_total=float(human_timeout or 180.0),
            totp_code_fn=totp_code_fn,
            stage_cb=stage,
            log_cb=log,
            stop_event=stop_event,
        )
        at = str(session.get("accessToken") or "").strip()
        acct = session.get("account") if isinstance(session.get("account"), dict) else {}
        client = _make_browser_backend_client(cdp, at, account_id=str(acct.get("id") or ""), log=log, pace_mfa=True)
        stage("核验 / 补救 2FA 状态")
        res = verify_or_recover_totp(client, log=log, on_enrolled=on_enrolled, on_activated=on_activated)
        out["ok"] = True
        out["status"] = str(res.get("status") or "")
        out["new_totp_secret"] = str(res.get("new_secret") or "")
        out["rebind_ok"] = True
        out["elapsed_seconds"] = round(time.time() - started, 1)
        return out
    except Exception as exc:
        out["error"] = str(exc)
        out["error_code"] = str(getattr(exc, "code", "") or type(exc).__name__)
        out["elapsed_seconds"] = round(time.time() - started, 1)
        return out
    finally:
        _terminate_browser(proc, cdp, profile_dir)


# ─────────────────────────────────────────────────────────────────────────────
# 浏览器 UI 流程改密（移植自 MIT 开源项目 zixfelw/Change-2fa-Password-GPT-Auto
# session_phase.py::change_password_with_session，Copyright (c) 2024-2026 Infinity AI Store）
# ─────────────────────────────────────────────────────────────────────────────

_JS_LIST_VISIBLE_PASSWORD_INPUTS = """
(() => {
  const isVis = (el) => {
    if (!el) return false;
    const st = window.getComputedStyle(el);
    if (!st || st.display === 'none' || st.visibility === 'hidden') return false;
    const r = el.getBoundingClientRect();
    return r.width > 4 && r.height > 4;
  };
  return Array.from(document.querySelectorAll('input[type="password"]'))
    .filter(el => isVis(el) && !el.disabled && !el.readOnly)
    .map((el, idx) => ({
      index: idx,
      desc: [
        el.name || '',
        el.id || '',
        el.getAttribute('autocomplete') || '',
        el.getAttribute('placeholder') || '',
        el.getAttribute('aria-label') || '',
      ].join(' ').toLowerCase(),
    }));
})()
"""

_JS_CLICK_SECURITY_PASSWORD_CONTROL = """
(() => {
  const norm = (s) => (s || '').replace(/\\s+/g, ' ').trim().toLowerCase();
  const isVis = (el) => {
    if (!el) return false;
    const st = window.getComputedStyle(el);
    if (!st || st.display === 'none' || st.visibility === 'hidden') return false;
    const r = el.getBoundingClientRect();
    return r.width > 8 && r.height > 8;
  };
  const clickTarget = (el) => {
    el.scrollIntoView({ block: 'center', inline: 'center' });
    const r = el.getBoundingClientRect();
    return { x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) };
  };

  // 1) 中文安全设置行：「密码 ... 更改」
  const btns = Array.from(document.querySelectorAll('button, a, [role="button"], [role="link"]')).filter(isVis);
  const cnBtn = btns.find(b => {
    const t = norm(b.innerText || b.textContent || '');
    return (t.includes('密码') && (t.includes('更改') || t.includes('修改')))
      || (t.includes('password') && (t.includes('change') || t.includes('manage')));
  });
  if (cnBtn) return clickTarget(cnBtn);

  // 2) 语义控件 / 精确叶子标签回退（参考 session_phase.py _open_security_password_control）
  const labels = Array.from(document.querySelectorAll('*')).filter(el => {
    const t = norm(el.textContent);
    return (t === 'password' || t === '密码' || t === 'mật khẩu')
      && !Array.from(el.children).some(ch => norm(ch.textContent) === t);
  });
  for (const label of labels) {
    const target = label.closest('button,a,[role="button"],[role="link"],[tabindex="0"]') || label.parentElement;
    if (target && isVis(target)) return clickTarget(target);
  }
  return null;
})()
"""


def _looks_like_wrong_password_error(err_msg: str, err_code: str = "") -> bool:
    blob = f"{err_msg or ''} {err_code or ''}".lower()
    return any(k in blob for k in (
        "invalid_credentials", "wrong_password", "incorrect email", "invalid email or password",
        "wrong email or password", "账号或密码错误", "密码错误", "密码不正确",
    ))


def _attach_auth_tab_if_opened(cdp_port: int, current_cdp: _MinimalCDP) -> Optional[_MinimalCDP]:
    """Check if clicking Password opened a new auth.openai.com tab and attach a new CDP client."""
    try:
        with urllib.request.urlopen(f"http://127.0.0.1:{cdp_port}/json/list", timeout=2.0) as r:
            targets = json.loads(r.read().decode("utf-8"))
        for t in targets:
            if t.get("type") != "page":
                continue
            u = str(t.get("url") or "").lower()
            ws = str(t.get("webSocketDebuggerUrl") or "")
            if "auth.openai.com" in u and ws and ws != getattr(current_cdp, "ws_url", ""):
                new_cdp = _MinimalCDP(ws, timeout=12.0)
                new_cdp.call("Page.enable")
                new_cdp.call("Runtime.enable")
                try:
                    new_cdp.call("Network.enable")
                    new_cdp.call("Page.bringToFront")
                except Exception:
                    pass
                return new_cdp
    except Exception:
        pass
    return None


def _verify_password_login(
    *,
    email: str,
    password: str,
    totp_secret: str,
    browser_pref: str,
    proxy: str,
    locale: str,
    timeout: float,
    totp_code_fn: Callable[[str], str],
    log: Callable[[str], None],
    stop_event: Optional[threading.Event] = None,
) -> tuple[str, str, str, str]:
    """Verify credentials. Returns (status, access_token, session_token, detail).
    status in {'ok', 'wrong_password', 'ambiguous'}."""
    # 1) 优先协议快速验证（与参考仓库 service.py 一致，约 5~8s）
    try:
        from gpt2fa.protocol_login import login_with_password
        res = login_with_password(
            email=email,
            password=password,
            totp_secret=totp_secret,
            proxy=proxy or "",
            locale=locale or "us",
            timeout=min(35.0, float(timeout or 35.0)),
        )
        sess_dict = res.session if isinstance(getattr(res, "session", None), dict) else {}
        at = str(sess_dict.get("accessToken") or "").strip()
        if at:
            return "ok", at, str(getattr(res, "session_token", "") or ""), ""
        log("协议复核未返回 accessToken，切换独立无痕浏览器复核…")
    except Exception as exc:
        err_msg = str(exc)
        err_code = str(getattr(exc, "code", "") or "")
        if _looks_like_wrong_password_error(err_msg, err_code):
            return "wrong_password", "", "", err_msg
        log(f"协议复核受阻（{err_code or type(exc).__name__}），切换独立无痕浏览器复核…")

    # 2) 回退：独立干净无痕窗口复核登录
    v_proc = v_cdp = None
    v_prof = ""
    try:
        v_proc, v_cdp, v_prof, sess, st = _launch_and_login_chatgpt_web(
            email=email,
            password=password,
            totp_secret=totp_secret,
            browser_pref=browser_pref,
            proxy=proxy,
            timeout_total=min(85.0, max(60.0, float(timeout or 75.0))),
            totp_code_fn=totp_code_fn,
            log_cb=lambda _m: None,
            stop_event=stop_event,
            fail_on_verification=True,
        )
        at = str((sess or {}).get("accessToken") or "").strip()
        if at:
            return "ok", at, str(st or ""), ""
        return "ambiguous", "", "", "复核登录后未返回 accessToken"
    except Exception as exc:
        code = str(getattr(exc, "code", "") or "")
        if _looks_like_wrong_password_error(str(exc), code):
            return "wrong_password", "", "", str(exc)
        return "ambiguous", "", "", str(exc)
    finally:
        _terminate_browser(v_proc, v_cdp, v_prof)


def run_browser_change_password_single(
    *,
    email: str,
    current_password: str,
    new_password: str,
    totp_secret: str,
    browser_pref: str = "edge",
    proxy: str = "",
    locale: str = "us",
    timeout_total: float = 150.0,
    totp_code_fn: Callable[[str], str],
    stage_cb: Optional[Callable[[str], None]] = None,
    log_cb: Optional[Callable[[str], None]] = None,
    stop_event: Optional[threading.Event] = None,
) -> dict:
    """Browser UI flow to change OpenAI account password (ported from MIT zixfelw/Change-2fa-Password-GPT-Auto).
    Never logs plaintext new_password. Confirms via POST 2xx response + post-change re-login verification."""
    from gpt2fa.chatgpt_ops import check_pwd_auth_window, PwdAuthExpired

    started = time.time()
    stage = stage_cb or (lambda _s: None)
    log = log_cb or (lambda _m: None)
    out = {
        "ok": False,
        "email": email,
        "password_changed": False,
        "verified": False,
        "access_token": "",
        "session_token": "",
        "plan": "",
        "error": "",
        "error_code": "",
        "elapsed_seconds": 0.0,
    }

    if not current_password or not new_password:
        out["error"] = "缺少当前密码或新密码"
        out["error_code"] = "invalid_arguments"
        return out
    if current_password == new_password:
        out["error"] = "新密码不能与当前密码相同"
        out["error_code"] = "same_password"
        return out

    proc = cdp = extra_cdp = None
    profile_dir = ""
    post_confirmed = False
    try:
        # 1. 启动隔离无痕浏览器并自动填表登录（严格不暂停人工验证）
        proc, cdp, profile_dir, session, _ = _launch_and_login_chatgpt_web(
            email=email,
            password=current_password,
            totp_secret=totp_secret,
            browser_pref=browser_pref,
            proxy=proxy,
            timeout_total=float(timeout_total or 150.0),
            totp_code_fn=totp_code_fn,
            stage_cb=stage,
            log_cb=log,
            stop_event=stop_event,
            fail_on_verification=True,
        )
        at = str((session or {}).get("accessToken") or "").strip()
        acct = session.get("account") if isinstance(session.get("account"), dict) else {}
        out["plan"] = str(acct.get("planType") or session.get("planType") or "").strip().lower()
        if not at:
            out["error"] = "网页会话未获取到 accessToken"
            out["error_code"] = "session_missing"
            out["elapsed_seconds"] = round(time.time() - started, 1)
            return out

        try:
            age_s = check_pwd_auth_window(at)
            log(f"已获取网页会话，当前登录窗口已用 {age_s}s / 180s")
        except PwdAuthExpired as exc:
            out["error"] = str(exc)
            out["error_code"] = "pwd_auth_time_expired"
            out["elapsed_seconds"] = round(time.time() - started, 1)
            return out

        # 2. 入口 1：优先直达 https://auth.openai.com/log-in/password（参考 session_phase.py 第 439 行）
        stage("打开密码修改页")
        log("尝试直达 auth.openai.com/log-in/password 验证页…")
        active_cdp = cdp
        direct_ok = False
        try:
            active_cdp.call("Page.navigate", {"url": "https://auth.openai.com/log-in/password"}, timeout=12.0)
            verify_markers = (
                "verify it's you", "verify your identity", "current password",
                "验证你的身份", "确认你的身份", "当前密码", "xác minh danh tính", "mật khẩu hiện tại",
            )
            dl_dir = time.time() + 7.5
            while time.time() < dl_dir:
                time.sleep(0.5)
                info = active_cdp.eval_js(_JS_INSPECT_PAGE, timeout=8.0)
                if not isinstance(info, dict):
                    continue
                u = str(info.get("url") or "").lower()
                bd = str(info.get("body") or "").lower()
                pfields = active_cdp.eval_js(_JS_LIST_VISIBLE_PASSWORD_INPUTS, timeout=6.0) or []
                if "auth.openai.com/log-in/password" in u and len(pfields) == 1 and any(m in bd for m in verify_markers):
                    direct_ok = True
                    log("已直达密码身份验证页")
                    break
        except Exception:
            direct_ok = False

        # 3. 入口 2：回退到 https://chatgpt.com/settings/security（参考 session_phase.py 第 450 行）
        if not direct_ok:
            log("直达验证页不适用，回退至 ChatGPT 安全设置页…")
            active_cdp.call("Page.navigate", {"url": "https://chatgpt.com/settings/security"}, timeout=12.0)
            clicked_ctrl = False
            dl_sec = time.time() + 24.0
            while time.time() < dl_sec:
                if stop_event is not None and stop_event.is_set():
                    raise RuntimeError("用户已中止")
                time.sleep(0.6)
                info = active_cdp.eval_js(_JS_INSPECT_PAGE, timeout=8.0)
                if not isinstance(info, dict):
                    continue
                bd = str(info.get("body") or "")
                low_bd = bd.lower()
                if any(k in bd or k in low_bd for k in ("暂时无法更改密码", "等待 24 小时", "wait 24 hours", "unable to change password")):
                    err = RuntimeError("账号处于 24 小时敏感操作冷却期（近期改过 2FA 或安全设置），暂时无法修改密码")
                    err.code = "sensitive_action_cooldown"
                    raise err
                if len(bd) > 60 and "正在加载设置" not in bd:
                    pos = active_cdp.eval_js(_JS_CLICK_SECURITY_PASSWORD_CONTROL, timeout=6.0)
                    if isinstance(pos, dict) and pos.get("x"):
                        _cdp_click(active_cdp, int(pos["x"]), int(pos["y"]))
                        clicked_ctrl = True
                        log("已在安全设置页点击「密码 / 更改」")
                        break
            if not clicked_ctrl:
                err = RuntimeError("未在安全设置页找到「密码 / 更改」入口（该账号可能未启用密码登录）")
                err.code = "password_control_not_found"
                raise err

            # 等待跳转到 auth.openai.com（兼容同标签跳转或新开标签页）
            dl_nav = time.time() + 15.0
            on_auth = False
            while time.time() < dl_nav:
                time.sleep(0.4)
                info = active_cdp.eval_js(_JS_INSPECT_PAGE, timeout=6.0)
                if isinstance(info, dict) and "auth.openai.com" in str(info.get("url") or "").lower():
                    on_auth = True
                    break
                maybe_new = _attach_auth_tab_if_opened(active_cdp.cdp_port, active_cdp)
                if maybe_new is not None:
                    extra_cdp = maybe_new
                    active_cdp = maybe_new
                    on_auth = True
                    log("已切换到新打开的 auth.openai.com 改密标签页")
                    break
            if not on_auth:
                err = RuntimeError("点击修改密码后未跳转到 auth.openai.com 验证页")
                err.code = "password_page_not_opened"
                raise err

        # 4. 二次身份验证：处理「使用密码继续」 -> 当前密码 -> 实时 TOTP，直到出现新密码双框表单
        stage("验证当前密码与 2FA")
        did_cur_pwd = False
        did_mfa = False
        switch_tries = 0
        inbox_stuck = 0
        pwd_fields: list[dict] = []
        dl_form = time.time() + 38.0
        while time.time() < dl_form:
            if stop_event is not None and stop_event.is_set():
                raise RuntimeError("用户已中止")
            time.sleep(0.5)
            try:
                info = active_cdp.eval_js(_JS_INSPECT_PAGE, timeout=8.0)
                pfields = active_cdp.eval_js(_JS_LIST_VISIBLE_PASSWORD_INPUTS, timeout=6.0) or []
            except Exception:
                continue
            if not isinstance(info, dict):
                continue
            url = str(info.get("url") or "")
            low_url = url.lower()
            body = str(info.get("body") or "")
            low_body = body.lower()
            errors = info.get("errors") or []

            if info.get("humanChallenge") or info.get("phoneChallenge"):
                err = RuntimeError("改密身份验证触发人机/手机验证（不暂停人工处理）")
                err.code = "verification_required"
                raise err

            if any(k in body or k in low_body for k in ("暂时无法更改密码", "等待 24 小时", "wait 24 hours")):
                err = RuntimeError("账号处于 24 小时敏感操作冷却期，暂时无法修改密码")
                err.code = "sensitive_action_cooldown"
                raise err

            fatal = _is_fatal_auth_error(errors, body)
            if fatal and (did_cur_pwd or did_mfa):
                err = RuntimeError(f"改密验证失败：{fatal}")
                err.code = "invalid_credentials"
                raise err

            if len(pfields) >= 2:
                pwd_fields = pfields
                break

            is_inbox = ("收件箱" in body or "check your inbox" in low_body or "email-verification" in low_url or "email_otp" in low_url)
            if is_inbox:
                if switch_tries < 3 and _click_button_live(active_cdp, ("使用密码继续", "改用密码继续", "continue with password", "use password", "使用密码")):
                    switch_tries += 1
                    inbox_stuck = 0
                    log("二次验证页检测到邮箱验证码，自动点击「使用密码继续」")
                    time.sleep(1.5)
                    continue
                if info.get("readyState") == "complete":
                    inbox_stuck += 1
                    if inbox_stuck >= 18:
                        snippet = re.sub(r"\s+", " ", body).strip()[:100]
                        log(f"二次验证落点需邮箱验证：url={url.split('?')[0]} · {snippet}")
                        err = RuntimeError("改密二次验证要求邮箱验证码且无密码切换入口（OpenAI 该账号改密触发了邮箱验证）")
                        err.code = "verification_required"
                        raise err
                continue

            if len(pfields) == 1 and "/log-in/password" in low_url and not did_cur_pwd:
                log("正在填写当前密码进行身份重验…")
                _cdp_type_password_index(active_cdp, 0, current_password)
                time.sleep(0.25)
                if not _click_button_live(active_cdp, ("继续", "continue", "save", "保存", "update password", "change password"), prefer_submit=True):
                    _cdp_press_enter(active_cdp)
                did_cur_pwd = True
                time.sleep(1.5)
                continue

            if info.get("codeInput") and not is_inbox and not did_mfa:
                log("正在填写实时 6 位 2FA 码完成身份重验…")
                code6 = totp_code_fn(totp_secret)
                _cdp_type_input(active_cdp, "code", code6)
                time.sleep(0.25)
                if not _click_button_live(active_cdp, ("继续", "continue", "验证", "verify"), prefer_submit=True):
                    _cdp_press_enter(active_cdp)
                did_mfa = True
                time.sleep(1.5)
                continue

        if len(pwd_fields) < 2:
            err = RuntimeError("二次身份验证后未出现新密码输入表单")
            err.code = "password_form_not_found"
            raise err

        # 5. 识别并填写新密码与确认密码（绝不打印明文新密码）
        stage("提交新密码并监听响应")
        descs = [str(f.get("desc") or "") for f in pwd_fields]
        cur_idx = next((i for i, d in enumerate(descs) if "current" in d or "当前" in d), None)
        conf_idx = next((i for i, d in enumerate(descs) if any(k in d for k in ("confirm", "repeat", "确认", "重复"))), None)
        if cur_idx is None and len(pwd_fields) >= 3:
            cur_idx = 0
        if cur_idx is not None:
            _cdp_type_password_index(active_cdp, cur_idx, current_password)

        rem_indices = [i for i in range(len(pwd_fields)) if i != cur_idx]
        new_idx = next((i for i in rem_indices if ("new" in descs[i] or "新" in descs[i]) and i != conf_idx), rem_indices[0] if rem_indices else None)
        if conf_idx is None:
            conf_idx = next((i for i in rem_indices if i != new_idx), None)
        if new_idx is None or conf_idx is None:
            err = RuntimeError("未能定位新密码与确认密码输入框")
            err.code = "password_inputs_incomplete"
            raise err

        log("正在填入新密码并提交（内存直写，不落日志）…")
        _cdp_type_password_index(active_cdp, new_idx, new_password)
        _cdp_type_password_index(active_cdp, conf_idx, new_password)
        time.sleep(0.25)

        # 6. 注册 CDP Network 监听器，按参考项目规则判断 POST *password* 响应状态（非 /verify）
        req_map: dict[str, tuple[str, str]] = {}
        password_responses: list[tuple[int, str]] = []

        def _on_req(params: dict) -> None:
            try:
                rid = str(params.get("requestId") or "")
                req = params.get("request") or {}
                method = str(req.get("method") or "").upper()
                u = str(req.get("url") or "")
                if rid and method == "POST" and "password" in u.lower():
                    req_map[rid] = (method, u.lower())
            except Exception:
                pass

        def _on_resp(params: dict) -> None:
            try:
                rid = str(params.get("requestId") or "")
                resp = params.get("response") or {}
                u = str(resp.get("url") or "").lower()
                st = int(resp.get("status") or 0)
                if rid in req_map:
                    password_responses.append((st, req_map[rid][1] or u))
            except Exception:
                pass

        active_cdp.on_event("Network.requestWillBeSent", _on_req)
        active_cdp.on_event("Network.responseReceived", _on_resp)
        try:
            if not _click_button_live(
                active_cdp,
                ("保存密码", "更新密码", "更改密码", "修改密码", "save password", "update password", "change password", "保存", "save", "继续", "continue"),
                prefer_submit=True,
            ):
                _cdp_press_enter(active_cdp)

            dl_post = time.time() + 18.0
            while time.time() < dl_post:
                time.sleep(0.3)
                try:
                    cur_state = active_cdp.eval_js("({ url: location.href, body: (document.body && document.body.innerText || '').slice(0, 400) })", timeout=4.0)
                except Exception:
                    cur_state = None

                accepted = any(
                    200 <= status < 300 and not u.rstrip("/").endswith("/verify")
                    for status, u in password_responses
                )
                if accepted:
                    post_confirmed = True
                    log("浏览器监听到改密 POST 2xx 响应，准备重登验证…")
                    break
                rejected = next(
                    (status for status, u in password_responses if not u.rstrip("/").endswith("/verify") and status >= 400),
                    None,
                )
                if rejected is not None:
                    err = RuntimeError(f"改密请求被服务端拒绝（HTTP {rejected}）")
                    err.code = "rate_limit" if rejected == 429 else "password_change_rejected"
                    raise err
                if isinstance(cur_state, dict):
                    cu = str(cur_state.get("url") or "").lower()
                    cb = str(cur_state.get("body") or "").lower()
                    if "chatgpt.com/settings/security" in cu or any(k in cb for k in ("密码已更改", "密码已更新", "password updated", "password changed")):
                        post_confirmed = True
                        log("页面已跳转并确认密码修改成功，准备重登验证…")
                        break
        finally:
            active_cdp.off_event("Network.requestWillBeSent", _on_req)
            active_cdp.off_event("Network.responseReceived", _on_resp)

        if not post_confirmed:
            err = RuntimeError("未监听到改密成功响应，已中止并保留旧密码")
            err.code = "password_change_unconfirmed"
            raise err
    except Exception as exc:
        out["error"] = str(exc)
        out["error_code"] = str(getattr(exc, "code", "") or type(exc).__name__)
        out["elapsed_seconds"] = round(time.time() - started, 1)
        return out
    finally:
        if extra_cdp is not None:
            try:
                extra_cdp.close()
            except Exception:
                pass
        _terminate_browser(proc, cdp, profile_dir)

    # 7. 用新密码自动重新登录验证（三态判定：新密码成功 / 旧密码仍有效 / 状态不明立即停批）
    stage("用新密码重登验证")
    log("正在使用新密码 + 原 2FA 自动重登核验…")
    v_new_st, v_at, v_st, v_det = _verify_password_login(
        email=email,
        password=new_password,
        totp_secret=totp_secret,
        browser_pref=browser_pref,
        proxy=proxy,
        locale=locale,
        timeout=min(75.0, float(timeout_total or 75.0)),
        totp_code_fn=totp_code_fn,
        log=log,
        stop_event=stop_event,
    )
    if v_new_st == "ok":
        out["ok"] = True
        out["password_changed"] = True
        out["verified"] = True
        out["access_token"] = v_at
        out["session_token"] = v_st
        out["elapsed_seconds"] = round(time.time() - started, 1)
        log("新密码重登验证通过，改密已完成")
        return out

    # 新密码未能直接通过 -> 核查旧密码是否仍可登录
    if v_new_st == "wrong_password":
        stage("核查旧密码状态")
        log("新密码登录未通过，正在核查旧密码是否仍有效…")
        v_old_st, _, _, _ = _verify_password_login(
            email=email,
            password=current_password,
            totp_secret=totp_secret,
            browser_pref=browser_pref,
            proxy=proxy,
            locale=locale,
            timeout=min(60.0, float(timeout_total or 60.0)),
            totp_code_fn=totp_code_fn,
            log=log,
            stop_event=stop_event,
        )
        if v_old_st == "ok":
            out["error"] = "改密后核验发现旧密码仍可登录（改密未生效，已保留旧密码）"
            out["error_code"] = "password_unchanged"
            out["elapsed_seconds"] = round(time.time() - started, 1)
            return out

    out["error"] = f"改密后新旧密码状态无法确认（{v_det[:100]}），已立即停止批量并保留原密码"
    out["error_code"] = "password_state_unknown"
    out["elapsed_seconds"] = round(time.time() - started, 1)
    return out
