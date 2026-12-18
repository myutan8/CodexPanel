# -*- coding: utf-8 -*-
"""CodexPanel local Trojan proxy hub.

FlClash subscriptions usually store nodes as Trojan endpoints (type: trojan),
while CodexPanel's helper can consume only standard proxy URLs (http/https/
socks5) through curl_cffi/Chrome. This hub reads the non-residential Japan and
US Trojan nodes exported from FlClash, opens one local HTTP-CONNECT listener on
127.0.0.1 per node, and forwards traffic inside a TLS Trojan tunnel.

Usage:
    python proxy_hub.py sync     # extract JP/US (non-residential) nodes from FlClash
                                 # -> proxy_hub/nodes.json + panel settings.proxy_pool_text
    python proxy_hub.py           # run the listeners described by nodes.json
    python proxy_hub.py status    # print listening status

Only Python stdlib is required for `run`; `sync` additionally needs PyYAML.
Secrets stay in %LOCALAPPDATA%\\CodexPanel\\proxy_hub\\nodes.json and are never
written to logs or status files.
"""
from __future__ import annotations

import argparse
import hashlib
import ipaddress
import json
import os
import signal
import socket
import ssl
import subprocess
import sys
import threading
import time
from urllib.parse import urlsplit

try:
    from local_state import FileMutex, data_root
except Exception:  # pragma: no cover - allow running from another cwd
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    from local_state import FileMutex, data_root


DEFAULT_PORT_BASE = 17891
HUB_HOST = "127.0.0.1"


def hub_dir() -> str:
    override = str(os.environ.get("CODEXPANEL_PROXY_HUB_DIR") or "").strip()
    if override:
        return os.path.abspath(os.path.expanduser(override))
    return os.path.join(data_root(), "proxy_hub")


def config_path() -> str:
    override = str(os.environ.get("CODEXPANEL_PROXY_HUB_CONFIG") or "").strip()
    if override:
        return os.path.abspath(os.path.expanduser(override))
    return os.path.join(hub_dir(), "nodes.json")


def status_path() -> str:
    return os.path.join(hub_dir(), "hub_status.json")


def log_path() -> str:
    return os.path.join(hub_dir(), "hub.log")


_LOG_LOCK = threading.Lock()
_DEBUG = bool(str(os.environ.get("CODEXPANEL_PROXY_DEBUG") or "").strip())


def log(message: str) -> None:
    line = "%s %s\n" % (time.strftime("%Y-%m-%d %H:%M:%S"), str(message or "").replace("\r", " ").replace("\n", " "))
    try:
        os.makedirs(hub_dir(), exist_ok=True)
        with _LOG_LOCK:
            path = log_path()
            try:
                if os.path.exists(path) and os.path.getsize(path) > 2 * 1024 * 1024:
                    os.replace(path, path + ".1")
            except Exception:
                pass
            with open(path, "a", encoding="utf-8") as fh:
                fh.write(line)
    except Exception:
        pass


def dlog(message: str) -> None:
    if _DEBUG:
        log("DEBUG " + str(message))


def _say(text: str) -> None:
    try:
        if sys.stdout is not None:
            print(text)
    except Exception:
        pass


def _atomic_json(path: str, obj) -> None:
    parent = os.path.dirname(path)
    if parent:
        os.makedirs(parent, exist_ok=True)
    tmp = "%s.tmp.%d.%d" % (path, os.getpid(), threading.get_ident())
    with open(tmp, "w", encoding="utf-8", newline="\n") as fh:
        json.dump(obj, fh, ensure_ascii=False, indent=2)
        fh.flush()
    for _ in range(6):
        try:
            os.replace(tmp, path)
            return
        except OSError:
            time.sleep(0.05)
    try:
        if os.path.exists(tmp):
            os.remove(tmp)
    except Exception:
        pass
    raise RuntimeError("无法原子写入 %s" % os.path.basename(path))


# ---------------------------------------------------------------------------
# Trojan client tunnel
# ---------------------------------------------------------------------------

def _trojan_header(password: str, host: str, port: int, command: int = 1) -> bytes:
    auth = hashlib.sha224(str(password or "").encode("utf-8")).hexdigest().encode("ascii")
    host_text = str(host or "").strip()
    try:
        ip = ipaddress.ip_address(host_text)
        if ip.version == 4:
            atyp = b"\x01"
            addr = ip.packed
        else:
            atyp = b"\x04"
            addr = ip.packed
        dest = atyp + addr
    except ValueError:
        raw_host = host_text.encode("idna")
        if len(raw_host) > 255:
            raise ValueError("target hostname too long")
        dest = b"\x03" + bytes([len(raw_host)]) + raw_host
    return auth + b"\r\n" + bytes([command]) + dest + int(port).to_bytes(2, "big") + b"\r\n"


def _connect_any(host: str, port: int, timeout: float = 5.0) -> socket.socket:
    """Happy-Eyeballs style connect across every resolved address.

    Subscription servers often resolve to several IPs where one is unreachable;
    a sequential connect would stall for the whole timeout on the dead address.
    """
    infos = socket.getaddrinfo(host, int(port), 0, socket.SOCK_STREAM)
    addrs = []
    seen = set()
    for family, socktype, proto, _canon, sockaddr in infos:
        key = (family, sockaddr)
        if key in seen:
            continue
        seen.add(key)
        addrs.append((family, socktype, proto, sockaddr))
    if not addrs:
        raise OSError("no address for upstream host")
    if len(addrs) == 1:
        family, socktype, proto, sockaddr = addrs[0]
        sock = socket.socket(family, socktype, proto)
        sock.settimeout(timeout)
        try:
            sock.connect(sockaddr)
        except BaseException:
            sock.close()
            raise
        return sock
    winner: dict = {"sock": None}
    lock = threading.Lock()
    done = threading.Event()

    def attempt(item):
        family, socktype, proto, sockaddr = item
        sock = None
        try:
            sock = socket.socket(family, socktype, proto)
            sock.settimeout(timeout)
            sock.connect(sockaddr)
            with lock:
                if winner["sock"] is None:
                    winner["sock"] = sock
                    done.set()
                    return
            sock.close()
        except Exception:
            if sock is not None:
                try:
                    sock.close()
                except Exception:
                    pass

    for item in addrs:
        threading.Thread(target=attempt, args=(item,), daemon=True).start()
    if not done.wait(timeout + 0.2):
        raise TimeoutError("upstream connect timeout")
    with lock:
        sock = winner["sock"]
    if sock is None:
        raise OSError("upstream connect failed")
    sock.settimeout(None)
    return sock


class NodeServer:
    """One local HTTP proxy listener pinned to one Trojan node."""

    def __init__(self, node: dict):
        self.node = dict(node)
        self.name = str(node.get("name") or "")
        self.region = str(node.get("region") or "")
        self.listen = str(node.get("listen") or HUB_HOST)
        self.port = int(node.get("local_port") or node.get("port") or 0)
        self.server = str(node.get("server") or "")
        self.server_port = int(node.get("server_port") or 0)
        self.password = str(node.get("password") or "")
        self.sni = str(node.get("sni") or self.server or "")
        self.skip_cert_verify = bool(node.get("skip_cert_verify", True))
        if not self.server or not self.server_port or not self.password or not self.port:
            raise ValueError("node config incomplete")
        self._ssl_ctx = self._build_ssl_context()
        self._sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self._sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self._sock.bind((self.listen, self.port))
        self._sock.listen(256)
        self._sock.settimeout(0.5)
        self._closed = False

    def _build_ssl_context(self) -> ssl.SSLContext:
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        if self.skip_cert_verify:
            ctx.check_hostname = False
            ctx.verify_mode = ssl.CERT_NONE
        else:
            ctx.check_hostname = True
            ctx.verify_mode = ssl.CERT_REQUIRED
            ctx.load_default_certs()
        return ctx

    def _open_tunnel(self, host: str, port: int) -> ssl.SSLSocket:
        raw = _connect_any(self.server, self.server_port, timeout=5.0)
        try:
            raw.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            raw.settimeout(10.0)
            upstream = self._ssl_ctx.wrap_socket(raw, server_hostname=self.sni or self.server)
        except BaseException:
            try:
                raw.close()
            except Exception:
                pass
            raise
        try:
            upstream.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            upstream.settimeout(None)
            upstream.sendall(_trojan_header(self.password, host, int(port), 1))
        except BaseException:
            try:
                upstream.close()
            except Exception:
                pass
            raise
        return upstream

    def serve(self, stop_event: threading.Event) -> None:
        log("listener %s (%s) -> 127.0.0.1:%d" % (self.port, self.region or "?", self.port))
        try:
            while not stop_event.is_set() and not self._closed:
                try:
                    client, _addr = self._sock.accept()
                except socket.timeout:
                    continue
                except OSError as exc:
                    if self._closed or stop_event.is_set():
                        break
                    log("listener %d accept OSError: %s" % (self.port, exc))
                    # 瞬时错误（例如网络适配器/TUN 切换）不退出监听线程，稍后继续。
                    time.sleep(0.15)
                    continue
                dlog("accept port=%d from=%s" % (self.port, _addr))
                threading.Thread(target=self._handle_client, args=(client,), daemon=True).start()
        except BaseException as exc:
            log("listener %d loop fatal: %s: %s" % (self.port, type(exc).__name__, str(exc)[:160]))
        dlog("listener %d loop exited" % self.port)

    def close(self) -> None:
        self._closed = True
        try:
            self._sock.close()
        except Exception:
            pass

    # ---------------- per connection ----------------
    @staticmethod
    def _read_head(sock: socket.socket) -> tuple[bytes, bytes]:
        buf = b""
        while b"\r\n\r\n" not in buf:
            chunk = sock.recv(8192)
            if not chunk:
                return b"", b""
            buf += chunk
            if len(buf) > 131072:
                raise ValueError("HTTP header too large")
        head, rest = buf.split(b"\r\n\r\n", 1)
        return head, rest

    @staticmethod
    def _split_target(target: str, default_port: int) -> tuple[str, int]:
        text = str(target or "").strip()
        if text.startswith("["):
            end = text.find("]")
            if end <= 0:
                raise ValueError("bad IPv6 target")
            host = text[1:end]
            rest = text[end + 1:]
            port = int(rest[1:]) if rest.startswith(":") else default_port
            return host, port
        if text.count(":") == 1:
            host, port_text = text.rsplit(":", 1)
            if port_text.isdigit():
                return host, int(port_text)
            raise ValueError("bad target port")
        return text, default_port

    @staticmethod
    def _pipe(src, dst) -> None:
        try:
            while True:
                data = src.recv(65536)
                if not data:
                    break
                dst.sendall(data)
        except Exception:
            pass
        finally:
            try:
                if isinstance(dst, ssl.SSLSocket):
                    # TLS has no meaningful TCP half-close here; leave shutdown to close.
                    pass
                else:
                    dst.shutdown(socket.SHUT_WR)
            except Exception:
                pass

    def _relay(self, client: socket.socket, upstream: ssl.SSLSocket) -> None:
        t = threading.Thread(target=self._pipe, args=(client, upstream), daemon=True)
        t.start()
        dlog("relay start port=%d" % self.port)
        self._pipe(upstream, client)
        dlog("relay upstream->client ended port=%d" % self.port)
        t.join(timeout=1.0)
        dlog("relay joined=%s port=%d" % (not t.is_alive(), self.port))
        for s in (upstream, client):
            try:
                s.close()
            except Exception:
                pass

    def _handle_client(self, client: socket.socket) -> None:
        upstream = None
        try:
            client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            client.settimeout(30.0)
            head, rest = self._read_head(client)
            if not head:
                client.close()
                return
            lines = head.split(b"\r\n")
            first = lines[0].decode("latin1")
            parts = first.split(" ", 2)
            if len(parts) < 3:
                raise ValueError("bad request line")
            method, target, version = parts[0].upper(), parts[1], parts[2]
            dlog("request port=%d %s %s" % (self.port, method, target[:120]))

            if method == "CONNECT":
                host, port = self._split_target(target, 443)
                upstream = self._open_tunnel(host, port)
                dlog("tunnel opened port=%d -> %s:%s" % (self.port, host, port))
                client.settimeout(None)
                client.sendall(b"HTTP/1.1 200 Connection Established\r\nProxy-Agent: CodexPanel-Hub\r\n\r\n")
                if rest:
                    upstream.sendall(rest)
                self._relay(client, upstream)
                upstream = None
                return

            parsed = urlsplit(target)
            if parsed.scheme not in ("http", "https") or not parsed.hostname:
                client.sendall(b"HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                client.close()
                return
            host = parsed.hostname
            default_port = 443 if parsed.scheme == "https" else 80
            port = parsed.port or default_port
            path = (parsed.path or "/") + (("?" + parsed.query) if parsed.query else "")
            headers = lines[1:]
            filtered = []
            has_host = False
            for h in headers:
                low = h.lower()
                if low.startswith((b"proxy-connection:", b"proxy-authorization:", b"connection:", b"keep-alive:")):
                    continue
                if low.startswith(b"host:"):
                    has_host = True
                filtered.append(h)
            if not has_host:
                filtered.insert(0, ("Host: %s" % parsed.netloc).encode("latin1"))
            filtered.append(b"Connection: close")
            new_head = ("%s %s %s\r\n" % (method, path, version)).encode("latin1") + b"\r\n".join(filtered) + b"\r\n\r\n"
            upstream = self._open_tunnel(host, port)
            client.settimeout(None)
            upstream.sendall(new_head + rest)
            self._relay(client, upstream)
            upstream = None
        except Exception as exc:
            dlog("handler exception port=%d upstream=%s: %s: %s" % (self.port, upstream is not None, type(exc).__name__, str(exc)[:160]))
            try:
                if upstream is None:
                    try:
                        client.sendall(b"HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                    except Exception:
                        pass
                log("node %s connection error: %s: %s" % (self.name or self.port, type(exc).__name__, str(exc)[:160]))
            except Exception:
                pass
        finally:
            for s in (upstream, client):
                if s is not None:
                    try:
                        s.close()
                    except Exception:
                        pass


# ---------------------------------------------------------------------------
# FlClash extraction / settings update
# ---------------------------------------------------------------------------

def _flclash_base_dir() -> str:
    override = str(os.environ.get("FLCLASH_DATA_DIR") or "").strip()
    if override:
        return os.path.abspath(os.path.expanduser(override))
    appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
    return os.path.join(appdata, "com.follow", "clash")


def _current_profile_file(base: str) -> tuple[str, str]:
    profile_id = ""
    pref_path = os.path.join(base, "shared_preferences.json")
    try:
        with open(pref_path, "r", encoding="utf-8") as fh:
            pref = json.load(fh)
        cfg_raw = pref.get("flutter.config")
        cfg = json.loads(cfg_raw) if isinstance(cfg_raw, str) else (cfg_raw or {})
        profile_id = str(cfg.get("currentProfileId") or "").strip()
    except Exception:
        profile_id = ""
    if profile_id:
        candidate = os.path.join(base, "profiles", profile_id + ".yaml")
        if os.path.isfile(candidate):
            return candidate, profile_id
    runtime = os.path.join(base, "config.yaml")
    if os.path.isfile(runtime):
        return runtime, "runtime-config"
    raise RuntimeError("找不到 FlClash 当前配置文件")


def _node_region(name: str) -> str:
    low = name.lower()
    if "住宅" in name or "residential" in low or "家宽" in name or "home" in low:
        return ""
    if "日本" in name or "🇯🇵" in name or "jp" in low:
        return "JP"
    if "美国" in name or "🇺🇸" in name or "us" in low:
        return "US"
    return ""


def sync_from_flclash(port_base: int = DEFAULT_PORT_BASE) -> list[dict]:
    """Extract eligible nodes from FlClash and write hub config + panel proxy pool."""
    try:
        import yaml  # type: ignore
    except Exception as exc:
        raise RuntimeError("缺少 PyYAML，无法读取 FlClash 配置: %s" % exc)
    base = _flclash_base_dir()
    profile_file, profile_id = _current_profile_file(base)
    with open(profile_file, "r", encoding="utf-8") as fh:
        profile = yaml.safe_load(fh) or {}
    if not isinstance(profile, dict):
        raise RuntimeError("FlClash 配置文件格式异常")
    proxies = profile.get("proxies") or []
    eligible = []
    for p in proxies:
        if not isinstance(p, dict):
            continue
        if str(p.get("type") or "").lower() != "trojan":
            continue
        name = str(p.get("name") or "").strip()
        region = _node_region(name)
        if not region:
            continue
        if not p.get("server") or not p.get("port") or not p.get("password"):
            continue
        eligible.append((p, name, region))
    if not eligible:
        raise RuntimeError("FlClash 当前配置中没有符合条件的日本/美国非住宅 Trojan 节点")
    nodes = []
    meta = []
    for idx, (p, name, region) in enumerate(eligible):
        local_port = int(port_base) + idx
        nodes.append({
            "name": name,
            "region": region,
            "listen": HUB_HOST,
            "local_port": local_port,
            "server": str(p.get("server") or ""),
            "server_port": int(p.get("port") or 0),
            "password": str(p.get("password") or ""),
            "sni": str(p.get("sni") or p.get("servername") or p.get("server") or ""),
            "skip_cert_verify": bool(p.get("skip-cert-verify", True)),
        })
        meta.append({
            "name": name, "region": region, "local_port": local_port,
            "upstream_type": "trojan", "upstream_port": int(p.get("port") or 0),
        })
    os.makedirs(hub_dir(), exist_ok=True)
    _atomic_json(config_path(), {"version": 1, "profile_id": profile_id, "nodes": nodes})
    _atomic_json(os.path.join(hub_dir(), "pool_meta.json"), {"profile_id": profile_id, "nodes": meta})

    # Update CodexPanel's proxy pool textarea (one proxy URL per line).
    settings_file = os.path.join(data_root(), "panel", "settings.json")
    settings = {}
    try:
        with open(settings_file, "r", encoding="utf-8") as fh:
            loaded = json.load(fh)
        if isinstance(loaded, dict):
            settings = loaded
    except Exception:
        settings = {}
    old_text = str(settings.get("proxy_pool_text") or "").strip()
    # Preserve any existing non-hub entries the user may have added manually.
    kept = []
    for line in old_text.splitlines():
        item = line.strip()
        if not item:
            continue
        if item.startswith("http://127.0.0.1:") and any(
            item == "http://127.0.0.1:%d" % n["local_port"] for n in meta
        ):
            continue
        # drop stale hub ports from our previous sync range
        try:
            port_txt = item.rsplit(":", 1)[1]
            if item.startswith("http://127.0.0.1:") and port_base <= int(port_txt) < port_base + 64:
                continue
        except Exception:
            pass
        kept.append(item)
    pool_lines = kept + ["http://127.0.0.1:%d" % n["local_port"] for n in meta]
    settings["proxy_pool_text"] = "\n".join(pool_lines)
    if not os.path.exists(settings_file + ".bak-before-proxy-pool-20261218"):
        try:
            with open(settings_file, "r", encoding="utf-8") as fh:
                prior = fh.read()
            with open(settings_file + ".bak-before-proxy-pool-20261218", "w", encoding="utf-8") as fh:
                fh.write(prior)
        except Exception:
            pass
    os.makedirs(os.path.dirname(settings_file), exist_ok=True)
    _atomic_json(settings_file, settings)
    return meta


# ---------------------------------------------------------------------------
# run / status / CLI
# ---------------------------------------------------------------------------

def _load_nodes() -> list[dict]:
    with open(config_path(), "r", encoding="utf-8") as fh:
        data = json.load(fh)
    nodes = data.get("nodes") if isinstance(data, dict) else data
    if not isinstance(nodes, list) or not nodes:
        raise RuntimeError("代理节点配置为空")
    return [n for n in nodes if isinstance(n, dict)]


_ENSURE_LOCK = threading.Lock()


def configured_ports() -> list[int]:
    ports: list[int] = []
    try:
        for n in _load_nodes():
            try:
                p = int(n.get("local_port") or n.get("port") or 0)
            except Exception:
                p = 0
            if 0 < p < 65536:
                ports.append(p)
    except Exception:
        pass
    return ports


def _tcp_open(port: int, timeout: float = 0.25) -> bool:
    try:
        with socket.create_connection((HUB_HOST, int(port)), timeout=timeout) as s:
            return True
    except Exception:
        return False


def is_hub_proxy(proxy: str) -> bool:
    """True when the proxy URL points at one of this hub's local listeners."""
    try:
        u = urlsplit(str(proxy or "").strip())
        if (u.hostname or "").lower() not in ("127.0.0.1", "localhost"):
            return False
        return int(u.port or 0) in set(configured_ports())
    except Exception:
        return False


def _pythonw_for_spawn() -> str:
    exe = sys.executable or ""
    if exe.lower().endswith("pythonw.exe"):
        return exe
    if exe.lower().endswith("python.exe"):
        cand = os.path.join(os.path.dirname(exe), "pythonw.exe")
        if os.path.isfile(cand):
            return cand
    return exe


def ensure_running(timeout: float = 6.0) -> bool:
    """Ensure the hub is listening; auto-start it when the process died.

    Called by codexpanel_helper before every account request that uses a
    local-hub proxy, so a killed/crashed hub recovers automatically instead of
    making every account fail with 'Failed to connect'.
    """
    ports = configured_ports()
    if not ports:
        return False
    def _all_open() -> bool:
        return all(_tcp_open(p) for p in ports)
    if _all_open():
        return True
    with _ENSURE_LOCK:
        if _all_open():
            return True
        # 部分端口存活（半死状态）：先结束旧 hub，再重新拉起完整实例。
        if any(_tcp_open(p) for p in ports):
            try:
                with open(status_path(), "r", encoding="utf-8") as fh:
                    old_pid = int((json.load(fh) or {}).get("pid") or 0)
                if old_pid > 0:
                    subprocess.run(
                        ["taskkill.exe", "/F", "/PID", str(old_pid)],
                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                        timeout=5, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
                    )
                    time.sleep(0.5)
            except Exception:
                pass
        try:
            if not os.path.isfile(config_path()):
                return False
            exe = _pythonw_for_spawn()
            script = os.path.abspath(__file__)
            flags = 0
            if os.name == "nt":
                flags = (
                    getattr(subprocess, "DETACHED_PROCESS", 0)
                    | getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
                    | getattr(subprocess, "CREATE_NO_WINDOW", 0)
                )
            subprocess.Popen(
                [exe, script],
                cwd=os.path.dirname(script),
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                creationflags=flags,
                close_fds=True,
            )
            log("auto-started hub from helper (was not listening)")
        except Exception as exc:
            log("auto-start hub failed: %s: %s" % (type(exc).__name__, str(exc)[:160]))
            return False
        deadline = time.time() + max(1.0, float(timeout))
        while time.time() < deadline:
            if _all_open():
                time.sleep(0.15)
                return True
            time.sleep(0.15)
        return _all_open()


def run_hub() -> int:
    os.makedirs(hub_dir(), exist_ok=True)
    # 崩溃取证：native crash / 未捕获异常写入 hub_crash.log，便于定位“进程无故消失”。
    try:
        import faulthandler
        _crash_file = open(os.path.join(hub_dir(), "hub_crash.log"), "a", encoding="utf-8")
        faulthandler.enable(file=_crash_file, all_threads=True)
    except Exception:
        _crash_file = None
    try:
        def _hook(exc_type, exc, tb):
            try:
                import traceback
                with open(os.path.join(hub_dir(), "hub_crash.log"), "a", encoding="utf-8") as fh:
                    fh.write("[%s] uncaught %s: %s\n" % (time.strftime("%Y-%m-%d %H:%M:%S"), getattr(exc_type, "__name__", exc_type), exc))
                    traceback.print_exception(exc_type, exc, tb, file=fh)
            except Exception:
                pass
        sys.excepthook = _hook
        try:
            threading.excepthook = lambda args: _hook(args.exc_type, args.exc_value, args.exc_traceback)
        except Exception:
            pass
    except Exception:
        pass
    lock = FileMutex(os.path.join(hub_dir(), "hub.lock"), timeout=0.25)
    try:
        lock.acquire()
    except TimeoutError:
        # Another hub instance is already alive.
        return 0
    servers: list[NodeServer] = []
    threads: list[threading.Thread] = []
    stop_event = threading.Event()
    try:
        nodes = _load_nodes()
        for node in nodes:
            try:
                servers.append(NodeServer(node))
            except Exception as exc:
                log("bind listener failed for %s: %s" % (node.get("name"), exc))
                raise
        status = {
            "state": "running", "pid": os.getpid(), "started_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
            "config": config_path(),
            "nodes": [
                {"name": s.name, "region": s.region, "listen": s.listen, "local_port": s.port}
                for s in servers
            ],
        }
        _atomic_json(status_path(), status)
        for srv in servers:
            th = threading.Thread(target=srv.serve, args=(stop_event,), daemon=True)
            th.start()
            threads.append(th)
        log("hub started pid=%d nodes=%d" % (os.getpid(), len(servers)))

        def _handle_signal(signum, _frame):
            stop_event.set()

        for sig_name in ("SIGTERM", "SIGINT"):
            try:
                sig = getattr(signal, sig_name, None)
                if sig is not None:
                    signal.signal(sig, _handle_signal)
            except Exception:
                pass
        while not stop_event.is_set():
            stop_event.wait(1.0)
            # 监听线程存活巡检：某个线程若异常退出，在本进程内自动重建该监听线程。
            try:
                for idx, th in enumerate(threads):
                    if stop_event.is_set():
                        break
                    if not th.is_alive():
                        log("listener thread for port %d died; restarting" % servers[idx].port)
                        nw = threading.Thread(target=servers[idx].serve, args=(stop_event,), daemon=True)
                        nw.start()
                        threads[idx] = nw
            except Exception as exc:
                log("watchdog loop error: %s: %s" % (type(exc).__name__, str(exc)[:160]))
        return 0
    except KeyboardInterrupt:
        stop_event.set()
        return 0
    except Exception as exc:
        log("hub fatal: %s: %s" % (type(exc).__name__, exc))
        return 1
    finally:
        stop_event.set()
        for srv in servers:
            srv.close()
        for th in threads:
            try:
                th.join(timeout=1.0)
            except Exception:
                pass
        try:
            if os.path.isfile(status_path()):
                with open(status_path(), "r", encoding="utf-8") as fh:
                    old = json.load(fh)
                if old.get("pid") == os.getpid():
                    old["state"] = "stopped"
                    old["stopped_at"] = time.strftime("%Y-%m-%dT%H:%M:%S%z")
                    _atomic_json(status_path(), old)
        except Exception:
            pass
        lock.release()


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="CodexPanel local Trojan proxy hub")
    parser.add_argument("command", nargs="?", default="run", choices=["run", "sync", "status", "ensure"])
    parser.add_argument("--port-base", type=int, default=DEFAULT_PORT_BASE)
    args = parser.parse_args(argv)
    if args.command == "sync":
        try:
            meta = sync_from_flclash(port_base=args.port_base)
        except Exception as exc:
            _say("同步失败: %s" % exc)
            log("sync failed: %s" % exc)
            return 1
        _say("已从 FlClash 同步 %d 个节点（已排除住宅节点）:" % len(meta))
        for item in meta:
            _say("  [%s] %s -> http://127.0.0.1:%d" % (item["region"], item["name"], item["local_port"]))
        return 0
    if args.command == "status":
        try:
            with open(status_path(), "r", encoding="utf-8") as fh:
                data = json.load(fh)
            _say(json.dumps(data, ensure_ascii=False, indent=2))
        except Exception as exc:
            _say("hub 未运行: %s" % exc)
        return 0
    if args.command == "ensure":
        ok = ensure_running()
        _say("hub running" if ok else "hub not available")
        return 0 if ok else 1
    return run_hub()


if __name__ == "__main__":
    raise SystemExit(main())
