// OAuthFlow.cs —— 纯 C# Codex 官方 PKCE OAuth 授权 + 无痕/隐私浏览器自动启动与一次性本地回调接收器
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexPanel
{
    internal sealed class OAuthSession : IDisposable
    {
        public const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
        public const string RedirectUri = "http://localhost:1455/auth/callback";
        public const string AuthorizeEndpoint = "https://auth.openai.com/oauth/authorize";
        public const string TokenEndpoint = "https://auth.openai.com/oauth/token";

        public string CodeVerifier { get; private set; }
        public string CodeChallenge { get; private set; }
        public string State { get; private set; }
        public string AuthorizeUrl { get; private set; }
        public bool ListenerRunning { get; private set; }
        public string ListenerError { get; private set; }

        HttpListener _listener;
        Thread _listenThread;
        volatile bool _disposed;

        public OAuthSession()
        {
            byte[] verBytes = new byte[48];
            byte[] stateBytes = new byte[24];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(verBytes);
                rng.GetBytes(stateBytes);
            }
            CodeVerifier = Base64Url(verBytes);
            State = Base64Url(stateBytes);
            using (var sha = SHA256.Create())
            {
                CodeChallenge = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(CodeVerifier)));
            }
            AuthorizeUrl = AuthorizeEndpoint
                + "?response_type=code"
                + "&client_id=" + Uri.EscapeDataString(ClientId)
                + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri)
                + "&scope=" + Uri.EscapeDataString("openid profile email offline_access")
                + "&code_challenge=" + Uri.EscapeDataString(CodeChallenge)
                + "&code_challenge_method=S256"
                + "&id_token_add_organizations=true"
                + "&codex_cli_simplified_flow=true"
                + "&state=" + Uri.EscapeDataString(State);
        }

        static string Base64Url(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        // 启动一次性本地回调监听（仅在 OAuth 授权对话框打开期间有效，完成或关闭立即释放 1455 端口）
        public bool StartListener(Action<string> onCode, Action<string> onError)
        {
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add("http://localhost:1455/auth/callback/");
                _listener.Start();
                ListenerRunning = true;
                ListenerError = "";
                _listenThread = new Thread(delegate()
                {
                    try
                    {
                        while (!_disposed && _listener != null && _listener.IsListening)
                        {
                            var ctx = _listener.GetContext();
                            string code, error;
                            bool matched = TryReadCallback(ctx.Request.Url.Query, out code, out error);
                            bool ok = matched && !string.IsNullOrEmpty(code);
                            string failure = !matched ? "授权会话不匹配，已忽略此次回调"
                                : (!string.IsNullOrEmpty(error) ? error : "未收到授权码");
                            string bgHex = Theme.IsLight ? "#f6f8fb" : "#0b0e14";
                            string cardHex = Theme.IsLight ? "#ffffff" : "#141923";
                            string txtHex = Theme.IsLight ? "#0f172a" : "#f1f5f9";
                            string subHex = Theme.IsLight ? "#475569" : "#94a3b8";
                            string html = ok
                                ? "<!doctype html><html><head><meta charset='utf-8'><title>CodexPanel 授权成功</title>" +
                                  "<style>body{background:" + bgHex + ";color:" + txtHex + ";font-family:'Microsoft YaHei UI',sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0;}" +
                                  ".card{background:" + cardHex + ";border:1px solid #10b981;border-radius:14px;padding:32px 40px;text-align:center;max-width:420px;box-shadow:0 8px 30px rgba(0,0,0,0.08);}" +
                                  "h2{color:#10b981;margin:0 0 10px;}p{color:" + subHex + ";font-size:14px;margin:0;}</style></head>" +
                                  "<body><div class='card'><h2>✓ OAuth 授权成功</h2><p>凭据正在自动导入 CodexPanel，您可以关闭此无痕窗口并返回应用。</p></div></body></html>"
                                : "<!doctype html><html><head><meta charset='utf-8'><title>授权未完成</title>" +
                                  "<style>body{background:" + bgHex + ";color:" + txtHex + ";font-family:'Microsoft YaHei UI',sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0;}" +
                                  ".card{background:" + cardHex + ";border:1px solid #ef4444;border-radius:14px;padding:32px 40px;text-align:center;max-width:440px;box-shadow:0 8px 30px rgba(0,0,0,0.08);}</style></head>" +
                                  "<body><div class='card'><h2 style='color:#ef4444;margin:0 0 10px'>授权未完成</h2><p style='color:" + subHex + "'>" +
                                  WebUtility.HtmlEncode(failure) + "</p></div></body></html>";

                            try
                            {
                                byte[] buf = Encoding.UTF8.GetBytes(html);
                                ctx.Response.ContentType = "text/html; charset=utf-8";
                                ctx.Response.ContentLength64 = buf.Length;
                                ctx.Response.OutputStream.Write(buf, 0, buf.Length);
                            }
                            catch (HttpListenerException) { /* 浏览器已关闭，仍需处理收到的回调。 */ }
                            catch (IOException) { }
                            finally
                            {
                                try { ctx.Response.OutputStream.Close(); } catch { }
                                try { ctx.Response.Close(); } catch { }
                            }

                            if (!matched)
                            {
                                if (onError != null) onError(failure);
                                continue;
                            }
                            if (ok)
                            {
                                if (onCode != null) onCode(code);
                                break;
                            }
                            else if (!string.IsNullOrEmpty(error))
                            {
                                if (onError != null) onError("OpenAI 返回授权错误：" + failure);
                                break;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!_disposed && onError != null) onError("回调监听结束：" + ex.Message);
                    }
                    finally { CloseListener(); }
                }) { IsBackground = true };
                _listenThread.Start();
                return true;
            }
            catch (Exception ex)
            {
                CloseListener();
                ListenerError = ex.Message;
                return false;
            }
        }

        internal bool TryReadCallback(string query, out string code, out string error, bool allowCodeOnly = false)
        {
            code = error = "";
            if (string.IsNullOrEmpty(query)) return false;
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in query.TrimStart('?').Split('&'))
            {
                int eq = part.IndexOf('=');
                string key = Uri.UnescapeDataString(eq < 0 ? part : part.Substring(0, eq));
                if (fields.ContainsKey(key)) return false;
                fields[key] = eq < 0 ? "" : Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
            }
            string state, value, description;
            if (!(allowCodeOnly && fields.Count == 1 && fields.ContainsKey("code")) &&
                (!fields.TryGetValue("state", out state) || !string.Equals(state, State, StringComparison.Ordinal)))
                return false;
            if (fields.TryGetValue("error", out value))
            {
                if (string.IsNullOrWhiteSpace(value)) return false;
                error = fields.TryGetValue("error_description", out description) && !string.IsNullOrWhiteSpace(description)
                    ? description : value;
            }
            else if (fields.TryGetValue("code", out value)) code = value.Trim();
            return true;
        }

        public string ExtractCodeFromManualInput(string input)
        {
            string raw = (input ?? "").Trim();
            if (raw.Length == 0) return "";
            string code, error;
            if (raw.Contains("://"))
            {
                Uri uri;
                if (!Uri.TryCreate(raw, UriKind.Absolute, out uri) ||
                    uri.GetLeftPart(UriPartial.Path).TrimEnd('/') != RedirectUri) return "";
                return TryReadCallback(uri.Query, out code, out error) ? code : "";
            }
            // 继续支持单独的授权码或 code=...，多字段回调必须匹配本次会话。
            int q = raw.IndexOf('?');
            if (q >= 0 || raw.Contains("&") || raw.StartsWith("code=", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("state=", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("error=", StringComparison.OrdinalIgnoreCase))
                return TryReadCallback(raw.Substring(q + 1), out code, out error, q <= 0) ? code : "";
            return raw.Length >= 16 ? raw : "";
        }

        // 启动无痕浏览器（自动优先 Edge InPrivate / Chrome Incognito / Brave Incognito，防多号 Cookie 串号风控）
        public static bool LaunchIncognitoBrowser(string url, string mode, out string launchedBrowser)
        {
            launchedBrowser = "";
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            var candidates = new List<KeyValuePair<string, string>>();
            Action addEdge = delegate
            {
                foreach (var p in new[] {
                    Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
                    Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe")
                }) if (File.Exists(p)) { candidates.Add(new KeyValuePair<string, string>(p, "--inprivate")); break; }
            };
            Action addChrome = delegate
            {
                foreach (var p in new[] {
                    Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
                    Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
                    Path.Combine(local, @"Google\Chrome\Application\chrome.exe")
                }) if (File.Exists(p)) { candidates.Add(new KeyValuePair<string, string>(p, "--incognito")); break; }
            };
            Action addBrave = delegate
            {
                foreach (var p in new[] {
                    Path.Combine(pf, @"BraveSoftware\Brave-Browser\Application\brave.exe"),
                    Path.Combine(local, @"BraveSoftware\Brave-Browser\Application\brave.exe")
                }) if (File.Exists(p)) { candidates.Add(new KeyValuePair<string, string>(p, "--incognito")); break; }
            };

            string m = (mode ?? "auto").ToLowerInvariant();
            if (m == "chrome") { addChrome(); addEdge(); addBrave(); }
            else if (m == "edge") { addEdge(); addChrome(); addBrave(); }
            else if (m == "default") { /* skip private candidates */ }
            else { addChrome(); addEdge(); addBrave(); }

            foreach (var c in candidates)
            {
                try
                {
                    CodexService.StartDetached(c.Key, c.Value + " \"" + url + "\"", true);
                    launchedBrowser = Path.GetFileNameWithoutExtension(c.Key) + "（无痕模式）";
                    return true;
                }
                catch { }
            }

            try
            {
                CodexService.StartDetached(url, "", true);
                launchedBrowser = "系统默认浏览器";
                return true;
            }
            catch { return false; }
        }

        public bool ExchangeCodeForTokens(string code, string proxy, out string idToken, out string accessToken, out string refreshToken, out string error)
        {
            return ExchangeCodeForTokens(code, proxy, true, out idToken, out accessToken, out refreshToken, out error);
        }

        public bool ExchangeCodeForTokens(string code, string proxy, bool useSystemProxy, out string idToken, out string accessToken, out string refreshToken, out string error)
        {
            return ExchangeCodeForTokens(null, code, proxy, useSystemProxy, out idToken, out accessToken, out refreshToken, out error);
        }

        public bool ExchangeCodeForTokens(CodexService svc, string code, string proxy, bool useSystemProxy, out string idToken, out string accessToken, out string refreshToken, out string error)
        {
            idToken = ""; accessToken = ""; refreshToken = ""; error = "";
            string trimmedProxy = (proxy ?? "").Trim();
            bool explicitSocks = trimmedProxy.IndexOf("socks", StringComparison.OrdinalIgnoreCase) >= 0;
            if (svc != null && explicitSocks)
            {
                return ExchangeCodeViaHelper(svc, code, trimmedProxy, useSystemProxy, out idToken, out accessToken, out refreshToken, out error);
            }
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
                var req = (HttpWebRequest)WebRequest.Create(TokenEndpoint);
                req.Method = "POST";
                req.ContentType = "application/x-www-form-urlencoded";
                req.Accept = "application/json";
                req.Timeout = 25000;
                req.UserAgent = "codex_cli_rs/0.21.0 (Windows; x86_64)";
                if (!string.IsNullOrWhiteSpace(trimmedProxy))
                {
                    try { req.Proxy = BuildWebProxy(trimmedProxy); } catch { }
                }
                else if (!useSystemProxy)
                {
                    req.Proxy = null;
                }

                string form = "grant_type=authorization_code"
                    + "&client_id=" + Uri.EscapeDataString(ClientId)
                    + "&code=" + Uri.EscapeDataString(code)
                    + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri)
                    + "&code_verifier=" + Uri.EscapeDataString(CodeVerifier);
                byte[] body = Encoding.UTF8.GetBytes(form);
                req.ContentLength = body.Length;
                using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);

                string respText;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    respText = sr.ReadToEnd();

                var json = new JavaScriptSerializer();
                var d = json.Deserialize<Dictionary<string, object>>(respText);
                accessToken = CodexService.Str(d, "access_token") ?? "";
                idToken = CodexService.Str(d, "id_token") ?? "";
                refreshToken = CodexService.Str(d, "refresh_token") ?? "";
                if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(idToken) || string.IsNullOrEmpty(refreshToken))
                {
                    error = "Token 接口返回不完整（缺少 id_token 或 refresh_token）";
                    return false;
                }
                return true;
            }
            catch (WebException wex)
            {
                string detail = wex.Message;
                try
                {
                    if (wex.Response != null)
                        using (wex.Response)
                        using (var sr = new StreamReader(wex.Response.GetResponseStream(), Encoding.UTF8))
                            detail = sr.ReadToEnd();
                }
                catch { }
                if (svc != null && wex.Response == null)
                {
                    string hIdt, hAt, hRt, hErr;
                    if (ExchangeCodeViaHelper(svc, code, trimmedProxy, useSystemProxy, out hIdt, out hAt, out hRt, out hErr))
                    {
                        idToken = hIdt; accessToken = hAt; refreshToken = hRt;
                        return true;
                    }
                    error = !string.IsNullOrEmpty(hErr) ? hErr : ("换取 Token 失败：" + detail);
                    return false;
                }
                error = "换取 Token 失败：" + detail;
                return false;
            }
            catch (Exception ex)
            {
                error = "换取 Token 异常：" + ex.Message;
                return false;
            }
        }

        bool ExchangeCodeViaHelper(CodexService svc, string code, string proxy, bool useSystemProxy, out string idToken, out string accessToken, out string refreshToken, out string error)
        {
            idToken = ""; accessToken = ""; refreshToken = ""; error = "";
            try
            {
                string script = svc.FindHelperScript();
                if (script == null) { error = "缺少 helper\\codexpanel_helper.py，无法通过 SOCKS5 代理换取 Token"; return false; }
                string startErr;
                var proc = svc.StartPythonHelper(script, out startErr);
                if (proc == null) { error = "启动 Python 助手失败（SOCKS5 代理需要 Python + curl_cffi）：" + startErr; return false; }

                using (proc)
                {
                    var req = new Dictionary<string, object>();
                    req["op"] = "exchange_oauth_code";
                    req["code"] = code ?? "";
                    req["code_verifier"] = CodeVerifier ?? "";
                    req["proxy"] = proxy ?? "";
                    req["use_system_proxy"] = useSystemProxy;
                    req["timeout"] = 30;
                    string jsonPayload = svc.SerializeJson(req);

                    proc.ErrorDataReceived += delegate { };
                    proc.BeginErrorReadLine();
                    byte[] bytes = Encoding.UTF8.GetBytes(jsonPayload);
                    proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                    proc.StandardInput.BaseStream.Flush();
                    proc.StandardInput.Close();

                    string stdout = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(35000);
                    foreach (var line in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        Dictionary<string, object> ev;
                        try { ev = svc.DeserializeDict(line); } catch { continue; }
                        if (ev == null) continue;
                        string type = CodexService.Str(ev, "type") ?? "";
                        if (type == "fatal") { error = CodexService.Str(ev, "error") ?? "Python 助手错误"; return false; }
                        if (type == "oauth_token")
                        {
                            if (CodexService.BoolVal(ev, "ok", false))
                            {
                                idToken = CodexService.Str(ev, "id_token") ?? "";
                                accessToken = CodexService.Str(ev, "access_token") ?? "";
                                refreshToken = CodexService.Str(ev, "refresh_token") ?? "";
                                if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(idToken) || string.IsNullOrEmpty(refreshToken))
                                {
                                    error = "Token 接口返回不完整（缺少 id_token 或 refresh_token）";
                                    return false;
                                }
                                return true;
                            }
                            error = CodexService.Str(ev, "error") ?? "SOCKS5 代理换取 Token 失败";
                            return false;
                        }
                    }
                    error = "Python 助手未返回有效的 oauth_token 结果";
                    return false;
                }
            }
            catch (Exception ex)
            {
                error = "SOCKS5 代理换取 Token 异常：" + ex.Message;
                return false;
            }
        }

        static IWebProxy BuildWebProxy(string raw)
        {
            string s = (raw ?? "").Trim();
            if (!s.Contains("://"))
            {
                var parts = s.Split(new[] { ':' }, 4);
                if (parts.Length == 4 && Regex.IsMatch(parts[1], @"^\d+$") && !parts[0].Contains("@"))
                {
                    var wp = new WebProxy("http://" + parts[0] + ":" + parts[1]);
                    wp.Credentials = new NetworkCredential(parts[2], parts[3]);
                    return wp;
                }
                s = "http://" + s;
            }
            var uri = new Uri(s);
            var proxy = new WebProxy(uri.GetLeftPart(UriPartial.Authority));
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                var up = uri.UserInfo.Split(new[] { ':' }, 2);
                proxy.Credentials = new NetworkCredential(Uri.UnescapeDataString(up[0]), up.Length > 1 ? Uri.UnescapeDataString(up[1]) : "");
            }
            return proxy;
        }

        void CloseListener()
        {
            ListenerRunning = false;
            var listener = Interlocked.Exchange(ref _listener, null);
            if (listener != null) { try { listener.Close(); } catch { } }
        }

        public void Dispose()
        {
            _disposed = true;
            CloseListener();
        }
    }
}
