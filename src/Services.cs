// Services.cs —— 本地存储引擎、JWT 解析、纯 C# RFC 6238 TOTP、多格式导入/导出、尾部快速额度扫描、实例与自检服务
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Management;
using Microsoft.Win32;

namespace CodexPanel
{
    internal static class PrivacyHelper
    {
        public static string MaskEmail(string email, bool mask)
        {
            if (!mask || string.IsNullOrEmpty(email)) return email ?? "";
            int at = email.IndexOf('@');
            if (at <= 0) return email.Length > 3 ? email.Substring(0, 2) + "•••" : "•••";
            string local = email.Substring(0, at);
            string domain = email.Substring(at);
            if (local.Length <= 2) return local[0] + "•••" + domain;
            if (local.Length <= 5) return local.Substring(0, 2) + "•••" + domain;
            return local.Substring(0, 2) + "•••" + local.Substring(local.Length - 2) + domain;
        }

        public static string MaskSecret(string secret, bool mask)
        {
            if (string.IsNullOrEmpty(secret)) return "—";
            if (mask) return "•••• ••••";
            if (secret.Length > 10) return secret.Substring(0, 4) + "…" + secret.Substring(secret.Length - 4);
            return secret;
        }

        public static string MaskToken(string token, bool mask)
        {
            if (string.IsNullOrEmpty(token)) return "—";
            if (mask) return "eyJ••••••（已脱敏）";
            return token.Length > 30 ? token.Substring(0, 30) + "…" : token;
        }

        public static string MaskPath(string text, bool mask)
        {
            if (!mask || string.IsNullOrEmpty(text)) return text ?? "";
            string s = text;
            try
            {
                string prof = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(prof))
                {
                    s = Regex.Replace(s, Regex.Escape(prof), "%USERPROFILE%", RegexOptions.IgnoreCase);
                }
            }
            catch { }
            s = Regex.Replace(s, @"(?i)([A-Z]:\\Users\\)[^\\/\r\n""'\s]+", "$1***");
            return s;
        }
    }

    // 纯 C# RFC 6238 TOTP 验证码生成器（零外部依赖、纯离线）
    internal static class TotpEngine
    {
        const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

        public static string NormalizeSecret(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string text = raw.Trim();
            if (text.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var m = Regex.Match(text, @"[?&]secret=([^&]+)", RegexOptions.IgnoreCase);
                    if (m.Success) text = Uri.UnescapeDataString(m.Groups[1].Value);
                }
                catch { }
            }
            var sb = new StringBuilder();
            foreach (char ch in text)
            {
                if (!char.IsWhiteSpace(ch) && ch != '-') sb.Append(char.ToUpperInvariant(ch));
            }
            return sb.ToString();
        }

        public static bool IsValidSecret(string raw)
        {
            string norm = NormalizeSecret(raw);
            if (string.IsNullOrEmpty(norm)) return false;
            string body = norm.TrimEnd('=');
            if (body.Length < 8) return false;
            for (int i = 0; i < body.Length; i++)
            {
                if (Base32Alphabet.IndexOf(body[i]) < 0) return false;
            }
            return true;
        }

        static byte[] Base32Decode(string input)
        {
            string clean = NormalizeSecret(input).TrimEnd('=');
            if (clean.Length == 0) return new byte[0];
            int outLen = clean.Length * 5 / 8;
            byte[] output = new byte[outLen];
            int buffer = 0, bitsLeft = 0, idx = 0;
            foreach (char c in clean)
            {
                int val = Base32Alphabet.IndexOf(c);
                if (val < 0) throw new FormatException("Invalid Base32 char");
                buffer = (buffer << 5) | val;
                bitsLeft += 5;
                if (bitsLeft >= 8)
                {
                    output[idx++] = (byte)((buffer >> (bitsLeft - 8)) & 0xFF);
                    bitsLeft -= 8;
                }
            }
            return output;
        }

        internal static long CurrentUnixSeconds(out int secondsRemaining)
        {
            long unixSeconds = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            secondsRemaining = 30 - (int)(unixSeconds % 30);
            return unixSeconds;
        }

        public static string GenerateCode(string rawSecret, out int secondsRemaining)
        {
            long unixSeconds = CurrentUnixSeconds(out secondsRemaining);
            if (string.IsNullOrEmpty(rawSecret) || !IsValidSecret(rawSecret)) return "";
            try
            {
                byte[] key = Base32Decode(rawSecret);
                long counter = unixSeconds / 30;
                byte[] msg = new byte[8];
                for (int i = 7; i >= 0; i--)
                {
                    msg[i] = (byte)(counter & 0xFF);
                    counter >>= 8;
                }
                using (var hmac = new HMACSHA1(key))
                {
                    byte[] hash = hmac.ComputeHash(msg);
                    int offset = hash[hash.Length - 1] & 0x0F;
                    int binary = ((hash[offset] & 0x7F) << 24)
                               | ((hash[offset + 1] & 0xFF) << 16)
                               | ((hash[offset + 2] & 0xFF) << 8)
                               | (hash[offset + 3] & 0xFF);
                    int otp = binary % 1000000;
                    return otp.ToString("D6", CultureInfo.InvariantCulture);
                }
            }
            catch
            {
                return "";
            }
        }
    }

    internal sealed class CodexService
    {
        public static readonly Regex LabelRe = new Regex(@"^[\w\u4e00-\u9fa5.\-]{1,40}$");

        readonly object _stateLock = new object();
        static readonly object _importLock = new object();
        static readonly object _trashLock = new object();
        readonly Dictionary<string, AccountMeta> _metaByAccountId = new Dictionary<string, AccountMeta>(StringComparer.OrdinalIgnoreCase);
        readonly object _liveQuotaGate = new object();
        string _lastLiveQuotaKey = "";
        readonly List<string> _tagLibrary = new List<string>();
        bool _dataAclApplied;
        bool _galleryTempCleaned;

        static JavaScriptSerializer NewJson()
        {
            return new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
        }

        public string CodexHome { get; private set; }
        public string DataDir { get; private set; }
        public AppSettings Settings { get; private set; }

        public string AccDir { get { return Path.Combine(DataDir, "accs"); } }
        public string AuthPath { get { return Path.Combine(CodexHome, "auth.json"); } }
        public string LastPath { get { return Path.Combine(AccDir, "_last.json"); } }
        public string InstDir { get { return Path.Combine(DataDir, "instances"); } }
        public string PanelDir { get { return Path.Combine(DataDir, "panel"); } }
        public string SessionsDir { get { return Path.Combine(CodexHome, "sessions"); } }
        public string ConfigPath { get { return Path.Combine(CodexHome, "config.toml"); } }
        public string MetaPath { get { return Path.Combine(PanelDir, "meta.json"); } }
        public string SettingsPath { get { return Path.Combine(PanelDir, "settings.json"); } }
        public string LoginStorePath { get { return Path.Combine(PanelDir, "login_accounts.json"); } }
        public string HistoryPath { get { return Path.Combine(PanelDir, "twofa_history.log"); } }
        public string PasswordHistoryPath { get { return Path.Combine(PanelDir, "password_history.log"); } }
        public string SwitchLogPath { get { return Path.Combine(PanelDir, "switch_log.json"); } }
        public string TrashDir { get { return Path.Combine(DataDir, "trash"); } }
        public string TrashManifestPath { get { return Path.Combine(TrashDir, "manifest.json"); } }
        public string FrozenPath { get { return Path.Combine(PanelDir, "frozen_accounts.json"); } }
        public string QuarantineDir { get { return Path.Combine(DataDir, "quarantine"); } }

        readonly List<SwitchRecord> _switchLog = new List<SwitchRecord>();

        public CodexService()
        {
            string envCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            string envDataDir = Environment.GetEnvironmentVariable("CODEXPANEL_DATA_DIR");
            CodexHome = !string.IsNullOrEmpty(envCodexHome)
                ? envCodexHome
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            if (!string.IsNullOrEmpty(envDataDir))
                DataDir = envDataDir;
            else if (!string.IsNullOrEmpty(envCodexHome))
                DataDir = CodexHome; // 显式指定 CODEX_HOME 时保持沙箱隔离，不影响用户默认数据目录
            else
                DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexPanel");

            // 默认模式下自动将旧版 .codex\ 下的 accs/panel/trash/instances 无损迁移至独立数据目录
            if (string.IsNullOrEmpty(envDataDir) && string.IsNullOrEmpty(envCodexHome))
            {
                try { MigrateLegacySubdirs(CodexHome, DataDir); } catch { }
            }

            Settings = new AppSettings();
            LoadSettings();
            LoadMeta();
            LoadSwitchLog();
        }

        public static int MigrateLegacySubdirs(string legacyRoot, string targetRoot)
        {
            if (string.IsNullOrEmpty(legacyRoot) || string.IsNullOrEmpty(targetRoot)) return 0;
            string legFull = Path.GetFullPath(legacyRoot).TrimEnd('\\', '/');
            string tgtFull = Path.GetFullPath(targetRoot).TrimEnd('\\', '/');
            if (string.Equals(legFull, tgtFull, StringComparison.OrdinalIgnoreCase)) return 0;

            int migrated = 0;
            bool movedInstances = false;
            foreach (var sub in new[] { "accs", "panel", "trash", "instances" })
            {
                string oldSub = Path.Combine(legFull, sub);
                string newSub = Path.Combine(tgtFull, sub);
                if (!Directory.Exists(oldSub)) continue;
                try
                {
                    Directory.CreateDirectory(tgtFull);
                    if (!Directory.Exists(newSub))
                    {
                        try
                        {
                            Directory.Move(oldSub, newSub);
                            migrated++;
                            if (sub == "instances") movedInstances = true;
                            continue;
                        }
                        catch { }
                    }
                    if (MergeMoveDirectory(oldSub, newSub) > 0)
                    {
                        migrated++;
                        if (sub == "instances") movedInstances = true;
                    }
                }
                catch { }
            }

            if (movedInstances)
            {
                try
                {
                    string oldInst = Path.Combine(legFull, "instances");
                    string newInst = Path.Combine(tgtFull, "instances");
                    if (Directory.Exists(newInst))
                    {
                        foreach (var d in Directory.GetDirectories(newInst))
                        {
                            string cfg = Path.Combine(d, "config.toml");
                            if (!File.Exists(cfg)) continue;
                            string text = File.ReadAllText(cfg, Encoding.UTF8);
                            if (text.IndexOf(oldInst, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                string updated = Regex.Replace(text, Regex.Escape(oldInst), newInst.Replace("$", "$$"), RegexOptions.IgnoreCase);
                                File.WriteAllText(cfg, updated, new UTF8Encoding(false));
                            }
                        }
                    }
                }
                catch { }
            }
            return migrated;
        }

        static int MergeMoveDirectory(string sourceDir, string destDir)
        {
            if (IsReparsePoint(sourceDir)) return 0;
            int moved = 0;
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                string destFile = Path.Combine(destDir, Path.GetFileName(file));
                try
                {
                    if (!File.Exists(destFile))
                    {
                        try { File.Move(file, destFile); }
                        catch
                        {
                            File.Copy(file, destFile, false);
                            try { File.Delete(file); } catch { }
                        }
                        moved++;
                    }
                    else
                    {
                        // 目标已存在时保留目标文件，不覆盖
                    }
                }
                catch { }
            }
            foreach (var sub in Directory.GetDirectories(sourceDir))
            {
                if (IsReparsePoint(sub)) continue;
                string destSub = Path.Combine(destDir, Path.GetFileName(sub));
                moved += MergeMoveDirectory(sub, destSub);
            }
            try
            {
                if (Directory.GetFiles(sourceDir).Length == 0 && Directory.GetDirectories(sourceDir).Length == 0)
                    Directory.Delete(sourceDir, false);
            }
            catch { }
            return moved;
        }

        public void EnsureDirs()
        {
            try { Directory.CreateDirectory(DataDir); } catch { }
            try { Directory.CreateDirectory(AccDir); } catch { }
            try { Directory.CreateDirectory(PanelDir); } catch { }
            HardenDataPermissions();
            if (!_galleryTempCleaned)
            {
                _galleryTempCleaned = true;
                try { IntelGalleryHtml.CleanupOldTempFiles(DataDir); } catch { }
            }
        }

        // 凭据/快照/历史均属于本机敏感数据：收紧本地数据目录及其敏感子树的 ACL，
        // 仅当前用户、SYSTEM 与管理员可访问；失败时下次 EnsureDirs 会重试。
        void HardenDataPermissions()
        {
            if (_dataAclApplied) return;
            try
            {
                string dir = DataDir;
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    var userSid = identity != null ? identity.User : null;
                    if (userSid == null) return;
                    ApplyDirectoryAcl(dir, userSid);
                    string[] sensitiveDirs = new[]
                    {
                        PanelDir, AccDir, TrashDir, QuarantineDir, InstDir,
                        Path.Combine(DataDir, "proxy_hub"),
                        Path.Combine(DataDir, "temp_gallery")
                    };
                    foreach (var sd in sensitiveDirs)
                    {
                        try { if (Directory.Exists(sd)) ApplyTreeAcl(sd, userSid); } catch { }
                    }
                    try
                    {
                        foreach (var f in Directory.GetFiles(DataDir))
                        {
                            try { ApplyFileAcl(f, userSid); } catch { }
                        }
                    }
                    catch { }
                    _dataAclApplied = true;
                }
            }
            catch { }
        }

        static void AddAclRules(FileSystemSecurity sec, SecurityIdentifier userSid, bool inherit)
        {
            var flags = inherit ? (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) : InheritanceFlags.None;
            sec.AddAccessRule(new FileSystemAccessRule(userSid, FileSystemRights.FullControl, flags, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, flags, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, flags, PropagationFlags.None, AccessControlType.Allow));
        }

        static void ApplyDirectoryAcl(string path, SecurityIdentifier userSid)
        {
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            AddAclRules(sec, userSid, true);
            Directory.SetAccessControl(path, sec);
        }

        static void ApplyFileAcl(string path, SecurityIdentifier userSid)
        {
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(true, false);
            AddAclRules(sec, userSid, false);
            File.SetAccessControl(path, sec);
        }

        static bool IsReparsePoint(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch { return true; }
        }

        static void ApplyTreeAcl(string root, SecurityIdentifier userSid)
        {
            if (IsReparsePoint(root)) return;
            ApplyDirectoryAcl(root, userSid);
            foreach (var f in Directory.GetFiles(root))
            {
                try { if (!IsReparsePoint(f)) ApplyFileAcl(f, userSid); } catch { }
            }
            foreach (var d in Directory.GetDirectories(root))
            {
                if (IsReparsePoint(d)) continue;
                try { ApplyTreeAcl(d, userSid); } catch { }
            }
        }

        // ────────────────────────────── 原子文件操作（带短暂重试） ──────────────────────────────

        public void AtomicWriteText(string dest, string content)
        {
            WriteViaTemp(dest, tmp => File.WriteAllText(tmp, content ?? "", new UTF8Encoding(false)));
        }

        public void AtomicCopy(string source, string dest)
        {
            WriteViaTemp(dest, tmp =>
            {
                File.Copy(source, tmp, false);
                // 复制会继承源文件的旧时间戳；更新为目标写入时间，便于判断当前 auth.json
                // 切换后产生的新会话文件，避免把旧账号会话额度串给新账号。
                try { File.SetLastWriteTimeUtc(tmp, DateTime.UtcNow); } catch { }
            });
        }

        internal static void WriteViaTemp(string dest, Action<string> write)
        {
            string dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string tmp = dest + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                write(tmp);
                ReplaceWithRetry(tmp, dest);
            }
            catch
            {
                DeleteStagedFile(tmp);
                throw;
            }
        }

        static void DeleteStagedFile(string path)
        {
            // File.Copy 会继承源文件的只读属性。只清理本次创建且不再需要的文件。
            try { File.Delete(path); }
            catch (UnauthorizedAccessException)
            {
                try { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); } catch { }
            }
            catch (IOException) { }
        }

        static void ReplaceWithRetry(string tmp, string dest)
        {
            string bak = dest + ".bak-" + Guid.NewGuid().ToString("N");
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (File.Exists(dest))
                    {
                        File.Replace(tmp, dest, bak, true);
                        DeleteStagedFile(bak);
                    }
                    else
                    {
                        File.Move(tmp, dest);
                    }
                    return;
                }
                catch (IOException)
                {
                    if (attempt < 2) Thread.Sleep(60 * (attempt + 1));
                }
            }
            // 仅在成功备份后移除原件。恢复时不覆盖并发写入，恢复失败则保留备份。
            bool backedUp = false, removed = false;
            try
            {
                if (File.Exists(dest))
                {
                    File.Copy(dest, bak, false);
                    backedUp = true;
                    File.Delete(dest);
                    removed = true;
                }
                File.Move(tmp, dest);
            }
            catch
            {
                if (removed) { try { File.Move(bak, dest); } catch { } }
                else if (backedUp) DeleteStagedFile(bak);
                throw;
            }
            if (backedUp) DeleteStagedFile(bak);
        }

        // ────────────────────────────── 设置与元数据持久化 ──────────────────────────────

        public void LoadSettings()
        {
            Settings = new AppSettings();
            try
            {
                if (!File.Exists(SettingsPath)) return;
                var d = NewJson().Deserialize<Dictionary<string, object>>(File.ReadAllText(SettingsPath, Encoding.UTF8));
                if (d == null) return;
                // v1.2.0：最小化默认保留任务栏图标（隐藏到托盘会导致任务栏图标不亮、无法点击还原）；
                // 旧版本默认 true 的配置一次性迁移为 false，之后用户仍可在设置中主动开启隐藏到托盘。
                int settingsVer = IntVal(d, "version", 1);
                Settings.MinimizeToTray = settingsVer < 3 ? false : BoolVal(d, "minimize_to_tray", false);
                Settings.CloseToTray = BoolVal(d, "close_to_tray", false);
                Settings.ShowTrayBalloon = BoolVal(d, "show_tray_balloon", true);
                Settings.PrivacyMode = BoolVal(d, "privacy_mode", false);
                Settings.AutoRefreshSeconds = Math.Max(0, Math.Min(600, IntVal(d, "auto_refresh_seconds", 30)));
        Settings.DefaultProxy = Str(d, "default_proxy") ?? "";
        Settings.ProxyPoolText = Str(d, "proxy_pool_text") ?? "";
        Settings.UseSystemProxy = BoolVal(d, "use_system_proxy", true);
        Settings.DefaultLocale = Str(d, "default_locale") ?? "auto";
        if (string.IsNullOrEmpty(Settings.DefaultLocale)) Settings.DefaultLocale = "auto";
                Settings.DelayMinSeconds = Math.Max(0, Math.Min(60, NumVal(d, "delay_min_seconds", 3.0)));
                Settings.DelayMaxSeconds = Math.Max(Settings.DelayMinSeconds, Math.Min(120, NumVal(d, "delay_max_seconds", 8.0)));
                Settings.CircuitBreakerLimit = Math.Max(0, Math.Min(100, IntVal(d, "circuit_breaker_limit", 6)));
        Settings.RequestTimeoutSeconds = Math.Max(10, Math.Min(120, IntVal(d, "request_timeout_seconds", 40)));
        Settings.Workers = Math.Max(1, Math.Min(64, IntVal(d, "workers", 2)));
                Settings.EnableSwitchCooldownGuard = BoolVal(d, "enable_switch_cooldown_guard", true);
                Settings.SwitchCooldownSeconds = Math.Max(0, Math.Min(600, IntVal(d, "switch_cooldown_seconds", 60)));
                Settings.MaxSwitchesPer10Min = Math.Max(1, Math.Min(30, IntVal(d, "max_switches_per_10min", 3)));
                Settings.AutoCloseBeforeSwitch = BoolVal(d, "auto_close_before_switch", true);
                Settings.AutoLaunchAfterSwitch = BoolVal(d, "auto_launch_after_switch", true);
                Settings.LaunchTargetMode = Str(d, "launch_target_mode") ?? "desktop";
                Settings.CustomCodexDesktopExe = Str(d, "custom_codex_desktop_exe") ?? "";
                Settings.CustomCodexExe = Str(d, "custom_codex_exe") ?? "";
                Settings.CustomPythonExe = Str(d, "custom_python_exe") ?? "";
                Settings.RebindClearChats = BoolVal(d, "rebind_clear_chats", true);
                Settings.RebindKeepSession = BoolVal(d, "rebind_keep_session", false);
                Settings.ThemeMode = Str(d, "theme_mode") ?? "dark";
                Settings.WindowWidth = Math.Max(980, Math.Min(2560, IntVal(d, "window_width", 1240)));
                Settings.WindowHeight = Math.Max(660, Math.Min(1600, IntVal(d, "window_height", 820)));
            }
            catch { }
        }

        public bool SaveSettings()
        {
            try
            {
                var d = new Dictionary<string, object>();
                d["version"] = 3;
                d["minimize_to_tray"] = Settings.MinimizeToTray;
                d["close_to_tray"] = Settings.CloseToTray;
                d["show_tray_balloon"] = Settings.ShowTrayBalloon;
                d["privacy_mode"] = Settings.PrivacyMode;
                d["auto_refresh_seconds"] = Settings.AutoRefreshSeconds;
        d["default_proxy"] = Settings.DefaultProxy ?? "";
        d["proxy_pool_text"] = Settings.ProxyPoolText ?? "";
        d["use_system_proxy"] = Settings.UseSystemProxy;
        d["default_locale"] = Settings.DefaultLocale ?? "auto";
                d["delay_min_seconds"] = Settings.DelayMinSeconds;
                d["delay_max_seconds"] = Settings.DelayMaxSeconds;
                d["circuit_breaker_limit"] = Settings.CircuitBreakerLimit;
        d["request_timeout_seconds"] = Settings.RequestTimeoutSeconds;
        d["workers"] = Settings.Workers;
                d["enable_switch_cooldown_guard"] = Settings.EnableSwitchCooldownGuard;
                d["switch_cooldown_seconds"] = Settings.SwitchCooldownSeconds;
                d["max_switches_per_10min"] = Settings.MaxSwitchesPer10Min;
                d["auto_close_before_switch"] = Settings.AutoCloseBeforeSwitch;
                d["auto_launch_after_switch"] = Settings.AutoLaunchAfterSwitch;
                d["launch_target_mode"] = Settings.LaunchTargetMode ?? "desktop";
                d["custom_codex_desktop_exe"] = Settings.CustomCodexDesktopExe ?? "";
                d["custom_codex_exe"] = Settings.CustomCodexExe ?? "";
                d["custom_python_exe"] = Settings.CustomPythonExe ?? "";
                d["rebind_clear_chats"] = Settings.RebindClearChats;
                d["rebind_keep_session"] = Settings.RebindKeepSession;
                d["theme_mode"] = Settings.ThemeMode ?? "dark";
                d["window_width"] = Settings.WindowWidth;
                d["window_height"] = Settings.WindowHeight;
                AtomicWriteText(SettingsPath, NewJson().Serialize(d));
                return true;
            }
            catch { return false; }
        }

        public void LoadMeta()
        {
            lock (_stateLock)
            {
                _metaByAccountId.Clear();
                _tagLibrary.Clear();
                try
                {
                    if (!File.Exists(MetaPath)) return;
                    var root = NewJson().Deserialize<Dictionary<string, object>>(File.ReadAllText(MetaPath, Encoding.UTF8));
                    try
                    {
                        object tagsObj;
                        if (root != null && root.TryGetValue("tags", out tagsObj) && tagsObj != null)
                        {
                            var arr = tagsObj as object[];
                            if (arr == null && tagsObj is ArrayList) arr = ((ArrayList)tagsObj).ToArray();
                            if (arr != null)
                            {
                                foreach (var o in arr)
                                {
                                    string t = (o ?? "").ToString().Trim();
                                    if (t.Length == 0) continue;
                                    if (!_tagLibrary.Any(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase))) _tagLibrary.Add(t);
                                }
                            }
                        }
                    }
                    catch { }
                    var items = GetChildDict(root, "accounts");
                    if (items == null) return;
                    foreach (var kv in items)
                    {
                        var d = kv.Value as Dictionary<string, object>;
                        if (d == null) continue;
                        var m = new AccountMeta();
                        m.Note = Str(d, "note") ?? "";
                        m.Tag = Str(d, "tag") ?? "";
                        m.Pinned = BoolVal(d, "pinned", false);
                        object v5;
                        if (d.TryGetValue("cached_5h_used", out v5) && v5 != null) m.Cached5hUsed = Num(v5);
                        m.Cached5hResetsAt = Str(d, "cached_5h_resets_at") ?? "";
                        object vw;
                        if (d.TryGetValue("cached_week_used", out vw) && vw != null) m.CachedWeekUsed = Num(vw);
                        m.CachedWeekResetsAt = Str(d, "cached_week_resets_at") ?? "";
                        m.CachedQuotaAt = Str(d, "cached_quota_at") ?? "";
                        m.CachedQuotaSource = Str(d, "cached_quota_source") ?? "";
                        m.SubscriptionUntil = Str(d, "subscription_until") ?? "";
                        m.AuthStatus = Str(d, "auth_status") ?? "";
                        m.AuthStatusDetail = Str(d, "auth_status_detail") ?? "";
                        m.QuickStatus = Str(d, "quick_status") ?? "";
                        m.QuickLabel = Str(d, "quick_label") ?? "";
                        m.QuickDetail = Str(d, "quick_detail") ?? "";
                        m.QuickCheckedAt = Str(d, "quick_checked_at") ?? "";
                        m.QuickPow = Str(d, "quick_pow") ?? "";
                        m.QuickTurnstile = Str(d, "quick_turnstile") ?? "";
                        m.QuickPersona = Str(d, "quick_persona") ?? "";
                        m.FingerprintVerdict = Str(d, "fingerprint_verdict") ?? "";
                        m.FingerprintLabel = Str(d, "fingerprint_label") ?? "";
                        m.FingerprintPredicted = Str(d, "fingerprint_predicted") ?? "";
                        m.FingerprintRequested = Str(d, "fingerprint_requested") ?? "";
                        m.FingerprintCheckedAt = Str(d, "fingerprint_checked_at") ?? "";
                        m.FingerprintDetail = Str(d, "fingerprint_detail") ?? "";
                        _metaByAccountId[kv.Key] = m;
                    }
                }
                catch { }
            }
        }

        public void SaveMeta()
        {
            lock (_stateLock)
            {
                try
                {
                    var map = new Dictionary<string, object>();
                    foreach (var kv in _metaByAccountId)
                    {
                        var m = kv.Value;
                        var d = new Dictionary<string, object>();
                        d["note"] = m.Note ?? "";
                        d["tag"] = m.Tag ?? "";
                        d["pinned"] = m.Pinned;
                        if (m.Cached5hUsed.HasValue) d["cached_5h_used"] = m.Cached5hUsed.Value;
                        if (!string.IsNullOrEmpty(m.Cached5hResetsAt)) d["cached_5h_resets_at"] = m.Cached5hResetsAt;
                        if (m.CachedWeekUsed.HasValue) d["cached_week_used"] = m.CachedWeekUsed.Value;
                        if (!string.IsNullOrEmpty(m.CachedWeekResetsAt)) d["cached_week_resets_at"] = m.CachedWeekResetsAt;
                        if (!string.IsNullOrEmpty(m.CachedQuotaAt)) d["cached_quota_at"] = m.CachedQuotaAt;
                        if (!string.IsNullOrEmpty(m.CachedQuotaSource)) d["cached_quota_source"] = m.CachedQuotaSource;
                        if (!string.IsNullOrEmpty(m.SubscriptionUntil)) d["subscription_until"] = m.SubscriptionUntil;
                        if (!string.IsNullOrEmpty(m.AuthStatus)) d["auth_status"] = m.AuthStatus;
                        if (!string.IsNullOrEmpty(m.AuthStatusDetail)) d["auth_status_detail"] = m.AuthStatusDetail;
                        if (!string.IsNullOrEmpty(m.QuickStatus)) d["quick_status"] = m.QuickStatus;
                        if (!string.IsNullOrEmpty(m.QuickLabel)) d["quick_label"] = m.QuickLabel;
                        if (!string.IsNullOrEmpty(m.QuickDetail)) d["quick_detail"] = m.QuickDetail;
                        if (!string.IsNullOrEmpty(m.QuickCheckedAt)) d["quick_checked_at"] = m.QuickCheckedAt;
                        if (!string.IsNullOrEmpty(m.QuickPow)) d["quick_pow"] = m.QuickPow;
                        if (!string.IsNullOrEmpty(m.QuickTurnstile)) d["quick_turnstile"] = m.QuickTurnstile;
                        if (!string.IsNullOrEmpty(m.QuickPersona)) d["quick_persona"] = m.QuickPersona;
                        if (!string.IsNullOrEmpty(m.FingerprintVerdict)) d["fingerprint_verdict"] = m.FingerprintVerdict;
                        if (!string.IsNullOrEmpty(m.FingerprintLabel)) d["fingerprint_label"] = m.FingerprintLabel;
                        if (!string.IsNullOrEmpty(m.FingerprintPredicted)) d["fingerprint_predicted"] = m.FingerprintPredicted;
                        if (!string.IsNullOrEmpty(m.FingerprintRequested)) d["fingerprint_requested"] = m.FingerprintRequested;
                        if (!string.IsNullOrEmpty(m.FingerprintCheckedAt)) d["fingerprint_checked_at"] = m.FingerprintCheckedAt;
                        if (!string.IsNullOrEmpty(m.FingerprintDetail)) d["fingerprint_detail"] = m.FingerprintDetail;
                        map[kv.Key] = d;
                    }
                    var root = new Dictionary<string, object>();
                    root["version"] = 2;
                    root["tags"] = new List<string>(_tagLibrary);
                    root["accounts"] = map;
                    AtomicWriteText(MetaPath, NewJson().Serialize(root));
                }
                catch { }
            }
        }

        public AccountMeta GetOrCreateMeta(string accountId)
        {
            if (string.IsNullOrEmpty(accountId)) return new AccountMeta();
            lock (_stateLock)
            {
                AccountMeta m;
                if (!_metaByAccountId.TryGetValue(accountId, out m))
                {
                    m = new AccountMeta();
                    _metaByAccountId[accountId] = m;
                }
                return m;
            }
        }

        public void UpdateMetaNoteTag(string accountId, string tag, string note, bool pinned)
        {
            if (string.IsNullOrEmpty(accountId)) return;
            var m = GetOrCreateMeta(accountId);
            var parsed = AccountMeta.ParseTags(tag);
            m.Tag = AccountMeta.JoinTags(parsed);
            m.Note = (note ?? "").Trim();
            m.Pinned = pinned;
            lock (_stateLock) { AddTagsToLibraryLocked(parsed); }
            SaveMeta();
        }

        bool AddTagsToLibraryLocked(IEnumerable<string> tags)
        {
            if (tags == null) return false;
            bool changed = false;
            foreach (var raw in tags)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                foreach (var t in AccountMeta.ParseTags(raw))
                {
                    if (!_tagLibrary.Any(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase)))
                    {
                        _tagLibrary.Add(t);
                        changed = true;
                    }
                }
            }
            return changed;
        }

        // 记录用户创建/使用过的标签；即使之后某个标签暂时没有账号使用，也会保留在筛选/快捷选择里。
        public void RememberTags(IEnumerable<string> tags)
        {
            bool changed = false;
            lock (_stateLock) { changed = AddTagsToLibraryLocked(tags); }
            if (changed) SaveMeta();
        }

        public List<KeyValuePair<string, int>> GetAllTagCounts(IEnumerable<AccountSnapshot> accounts)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (accounts != null)
            {
                foreach (var a in accounts)
                {
                    if (a == null || a.Meta == null) continue;
                    foreach (var t in a.Meta.GetTags())
                    {
                        if (!display.ContainsKey(t)) display[t] = t;
                        int c;
                        map.TryGetValue(t, out c);
                        map[t] = c + 1;
                    }
                }
            }
            lock (_stateLock)
            {
                foreach (var t in _tagLibrary)
                {
                    if (string.IsNullOrWhiteSpace(t)) continue;
                    if (!display.ContainsKey(t)) display[t] = t;
                    if (!map.ContainsKey(t)) map[t] = 0;
                }
            }
            var res = new List<KeyValuePair<string, int>>();
            foreach (var kv in map) res.Add(new KeyValuePair<string, int>(display[kv.Key], kv.Value));
            res.Sort(delegate(KeyValuePair<string, int> x, KeyValuePair<string, int> y)
            {
                int cmp = y.Value.CompareTo(x.Value);
                return cmp != 0 ? cmp : string.Compare(x.Key, y.Key, StringComparison.CurrentCultureIgnoreCase);
            });
            return res;
        }

        public int BatchUpdateTags(IEnumerable<AccountSnapshot> targets, IEnumerable<string> tags, string mode)
        {
            if (targets == null) return 0;
            var tagList = new List<string>();
            if (tags != null)
            {
                foreach (var t in tags)
                {
                    foreach (var parsed in AccountMeta.ParseTags(t)) tagList.Add(parsed);
                }
            }
            if ((mode == "add" || mode == "replace") && tagList.Count > 0)
            {
                lock (_stateLock) { AddTagsToLibraryLocked(tagList); }
            }
            int updated = 0;
            foreach (var a in targets)
            {
                if (a == null) continue;
                string key = a.MetaKey;
                if (string.IsNullOrEmpty(key)) continue;
                var m = GetOrCreateMeta(key);
                var current = m.GetTags();
                if (mode == "clear")
                {
                    m.Tag = "";
                    updated++;
                }
                else if (mode == "replace")
                {
                    m.Tag = AccountMeta.JoinTags(tagList);
                    updated++;
                }
                else if (mode == "remove")
                {
                    var rm = new HashSet<string>(tagList, StringComparer.OrdinalIgnoreCase);
                    var next = new List<string>();
                    foreach (var t in current) if (!rm.Contains(t)) next.Add(t);
                    m.Tag = AccountMeta.JoinTags(next);
                    updated++;
                }
                else // "add"
                {
                    var next = new List<string>(current);
                    next.AddRange(tagList);
                    m.Tag = AccountMeta.JoinTags(next);
                    updated++;
                }
                a.Meta = m;
            }
            if (updated > 0) SaveMeta();
            return updated;
        }

        public void CacheQuotaForAccount(string accountId, QuotaData quota)
        {
            if (string.IsNullOrEmpty(accountId) || quota == null) return;
            if (quota.FiveHour == null && quota.Weekly == null) return;
            var m = GetOrCreateMeta(accountId);
            bool changed = false;
            if (quota.FiveHour != null)
            {
                double u = Math.Round(quota.FiveHour.UsedPercent, 1);
                string r = quota.FiveHour.HasResetTime
                    ? quota.FiveHour.ResetsAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "";
                if (!m.Cached5hUsed.HasValue || Math.Abs(m.Cached5hUsed.Value - u) > 0.05 || m.Cached5hResetsAt != r)
                {
                    m.Cached5hUsed = u;
                    m.Cached5hResetsAt = r;
                    changed = true;
                }
            }
            if (quota.Weekly != null)
            {
                double u = Math.Round(quota.Weekly.UsedPercent, 1);
                string r = quota.Weekly.HasResetTime
                    ? quota.Weekly.ResetsAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "";
                if (!m.CachedWeekUsed.HasValue || Math.Abs(m.CachedWeekUsed.Value - u) > 0.05 || m.CachedWeekResetsAt != r)
                {
                    m.CachedWeekUsed = u;
                    m.CachedWeekResetsAt = r;
                    changed = true;
                }
            }
            string upd = quota.UpdatedAt.HasValue ? quota.UpdatedAt.Value.ToString("yyyy-MM-dd HH:mm") : DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            if (m.CachedQuotaAt != upd) { m.CachedQuotaAt = upd; changed = true; }
            if (m.CachedQuotaSource != "local_session") { m.CachedQuotaSource = "local_session"; changed = true; }
            if (changed) SaveMeta();
        }

        public void UpdateQuotaAndStatus(string accountId, double? used5h, string reset5h, double? usedWeek, string resetWeek,
            string subscriptionUntil, string authStatus, string authDetail)
        {
            if (string.IsNullOrEmpty(accountId)) return;
            var m = GetOrCreateMeta(accountId);
            if (used5h.HasValue) m.Cached5hUsed = Math.Round(used5h.Value, 1);
            if (!string.IsNullOrEmpty(reset5h)) m.Cached5hResetsAt = reset5h;
            if (usedWeek.HasValue) m.CachedWeekUsed = Math.Round(usedWeek.Value, 1);
            if (!string.IsNullOrEmpty(resetWeek)) m.CachedWeekResetsAt = resetWeek;
            if (!string.IsNullOrEmpty(subscriptionUntil)) m.SubscriptionUntil = subscriptionUntil;
            if (!string.IsNullOrEmpty(authStatus)) m.AuthStatus = authStatus;
            m.AuthStatusDetail = authDetail ?? "";
            m.CachedQuotaAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            m.CachedQuotaSource = "server";
            SaveMeta();
        }

        public void UpdateQuickHealth(string accountId, string status, string label, string detail, string pow,
            string turnstile, string persona, string checkedAt)
        {
            if (string.IsNullOrEmpty(accountId)) return;
            var m = GetOrCreateMeta(accountId);
            m.QuickStatus = status ?? "";
            m.QuickLabel = label ?? "";
            m.QuickDetail = detail ?? "";
            m.QuickPow = pow ?? "";
            m.QuickTurnstile = turnstile ?? "";
            m.QuickPersona = persona ?? "";
            m.QuickCheckedAt = checkedAt ?? "";
            SaveMeta();
        }

        public void UpdateFingerprintHealth(string accountId, string verdict, string label, string predicted,
            string requested, string detail)
        {
            if (string.IsNullOrEmpty(accountId)) return;
            var m = GetOrCreateMeta(accountId);
            if (string.IsNullOrEmpty(verdict))
            {
                // 清空旧的指纹结论（例如本次指纹采样遇到限流，之前缓存的满血/改派结论不能再显示）。
                m.FingerprintVerdict = "";
                m.FingerprintLabel = "";
                m.FingerprintPredicted = "";
                m.FingerprintRequested = "";
                m.FingerprintDetail = "";
                m.FingerprintCheckedAt = "";
                SaveMeta();
                return;
            }
            m.FingerprintVerdict = verdict ?? "";
            m.FingerprintLabel = label ?? "";
            m.FingerprintPredicted = predicted ?? "";
            m.FingerprintRequested = requested ?? "";
            m.FingerprintDetail = detail ?? "";
            m.FingerprintCheckedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            SaveMeta();
        }

        public bool SaveImportedTokens(string preferredLabel, string idToken, string accessToken, string refreshToken,
            string accountId, string emailHint, string planHint, bool allowOverwriteSameAccount,
            out string finalLabel, out string finalAccountId, out string error)
        {
            lock (_importLock)
            {
                return SaveImportedTokensCore(preferredLabel, idToken, accessToken, refreshToken, accountId,
                    emailHint, planHint, allowOverwriteSameAccount, out finalLabel, out finalAccountId, out error);
            }
        }

        bool SaveImportedTokensCore(string preferredLabel, string idToken, string accessToken, string refreshToken,
            string accountId, string emailHint, string planHint, bool allowOverwriteSameAccount,
            out string finalLabel, out string finalAccountId, out string error)
        {
            finalLabel = ""; finalAccountId = ""; error = "";
            if (string.IsNullOrEmpty(accessToken)) { error = "缺少 access_token"; return false; }

            var idp = JwtPayload(idToken);
            var accp = JwtPayload(accessToken);
            string acct = !string.IsNullOrEmpty(accountId) ? accountId : DeriveAccountIdFromAccess(accessToken);
            if (string.IsNullOrEmpty(acct) && idp != null)
            {
                var idAuth = GetChildDict(idp, "https://api.openai.com/auth");
                acct = FindAnyString(idAuth, "chatgpt_account_id", "account_id") ?? FindAnyString(idp, "sub");
            }
            if (string.IsNullOrEmpty(acct))
            {
                using (var sha = SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(accessToken));
                    acct = "tok_" + BitConverter.ToString(h, 0, 8).Replace("-", "").ToLowerInvariant();
                }
            }
            finalAccountId = acct;

            string email = Str(idp, "email") ?? Str(idp, "preferred_username") ?? Str(accp, "email") ?? emailHint ?? "";
            var saveOai = GetChildDict(accp, "https://api.openai.com/auth") ?? GetChildDict(idp, "https://api.openai.com/auth");
            string saveUserId = Str(saveOai, "chatgpt_user_id") ?? FindAnyString(idp, "sub") ?? "";
            var saveIdentity = new AuthInfo { AccountId = acct, UserId = saveUserId, Email = email };
            bool hasFull = !string.IsNullOrEmpty(idToken) && !string.IsNullOrEmpty(refreshToken);

            try
            {
                EnsureDirs();
                string existing = FindLabelByAuth(saveIdentity);
                if (!string.IsNullOrEmpty(existing))
                {
                    if (!allowOverwriteSameAccount) { finalLabel = existing; error = "duplicate"; return false; }
                    finalLabel = existing;
                }
                else
                {
                    string baseLabel = !string.IsNullOrEmpty(preferredLabel)
                        ? preferredLabel
                        : SuggestLabelFromEmail(email, acct);
                    finalLabel = UniqueLabel(baseLabel);
                }

                var tokOut = new Dictionary<string, object>();
                tokOut["id_token"] = idToken ?? "";
                tokOut["access_token"] = accessToken;
                tokOut["refresh_token"] = refreshToken ?? "";
                tokOut["account_id"] = acct;

                var rootOut = new Dictionary<string, object>();
                rootOut["OPENAI_API_KEY"] = null;
                rootOut["auth_mode"] = hasFull ? "chatgpt" : "access_token_only";
                rootOut["last_refresh"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                if (!string.IsNullOrEmpty(email)) rootOut["email"] = email;
                if (!string.IsNullOrEmpty(planHint)) rootOut["plan"] = planHint;
                rootOut["tokens"] = tokOut;

                AtomicWriteText(Path.Combine(AccDir, finalLabel + ".json"), NewJson().Serialize(rootOut));
            }
            catch (UnauthorizedAccessException)
            {
                error = "无法写入存档，请检查存档目录的写入权限";
                return false;
            }
            catch (IOException)
            {
                error = "读写存档失败，请检查文件占用、路径和磁盘空间";
                return false;
            }
            if (!hasFull)
            {
                var m = GetOrCreateMeta(saveIdentity.IdentityKey);
                if (string.IsNullOrEmpty(m.AuthStatus)) m.AuthStatus = "at_only";
                SaveMeta();
            }
            return true;
        }

        public bool UpdateSnapshotTokens(string filePath, string idToken, string accessToken, string refreshToken)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath) || string.IsNullOrEmpty(accessToken)) return false;
            try
            {
                var guardInfo = ReadAuthInfo(filePath);
                if (IsAccountFrozen(guardInfo.Email, guardInfo.AccountId)) return false;
                var root = ReadJson(filePath) ?? new Dictionary<string, object>();
                var tok = GetChildDict(root, "tokens") ?? new Dictionary<string, object>();
                tok["access_token"] = accessToken;
                if (!string.IsNullOrEmpty(idToken)) tok["id_token"] = idToken;
                if (!string.IsNullOrEmpty(refreshToken)) tok["refresh_token"] = refreshToken;
                root["tokens"] = tok;
                root["last_refresh"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                if (!string.IsNullOrEmpty(Str(tok, "id_token")) && !string.IsNullOrEmpty(Str(tok, "refresh_token")))
                    root["auth_mode"] = "chatgpt";
                string serialized = NewJson().Serialize(root);
                AtomicWriteText(filePath, serialized);

                // 若刷新的是当前激活账号且 Codex 未在运行，同步更新 auth.json 防止 refresh_token 轮换错位
                string acctId = Str(tok, "account_id") ?? "";
                try
                {
                    if (!string.IsNullOrEmpty(acctId) && File.Exists(AuthPath) && GetRunningClients().Count == 0)
                    {
                        var cur = ReadAuthInfo(AuthPath);
                        if (cur != null && AuthInfo.SameIdentity(cur, guardInfo))
                            AtomicWriteText(AuthPath, serialized);
                    }
                }
                catch { }
                // 快照中的新令牌已原子落盘；激活 auth.json 镜像失败不应把已保存结果报告为失败。
                return true;
            }
            catch { return false; }
        }

        public Dictionary<string, string> ReadRawTokens(string filePath)
        {
            var res = new Dictionary<string, string>();
            try
            {
                var root = ReadJson(filePath);
                var t = GetChildDict(root, "tokens");
                if (t != null)
                {
                    res["access_token"] = Str(t, "access_token") ?? "";
                    res["refresh_token"] = Str(t, "refresh_token") ?? "";
                    res["id_token"] = Str(t, "id_token") ?? "";
                    res["account_id"] = Str(t, "account_id") ?? "";
                }
            }
            catch { }
            return res;
        }

        // ────────────────────────────── JSON / JWT 工具 ──────────────────────────────

        public Dictionary<string, object> ReadJson(string path)
        {
            return NewJson().Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
        }

        public string SerializeJson(object obj) { return NewJson().Serialize(obj); }

        public Dictionary<string, object> DeserializeDict(string text)
        {
            return NewJson().Deserialize<Dictionary<string, object>>(text);
        }

        public object DeserializeAny(string text) { return NewJson().Deserialize<object>(text); }

        public static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            return d != null && d.TryGetValue(k, out v) && v != null ? v.ToString() : null;
        }

        public static bool BoolVal(Dictionary<string, object> d, string k, bool def)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return def;
            try { return Convert.ToBoolean(v); } catch { return def; }
        }

        public static int IntVal(Dictionary<string, object> d, string k, int def)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return def;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return def; }
        }

        public static double NumVal(Dictionary<string, object> d, string k, double def)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return def;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return def; }
        }

        public static object DictVal(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        public static double Num(object v)
        {
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        public static Dictionary<string, object> GetChildDict(Dictionary<string, object> d, params string[] keys)
        {
            if (d == null) return null;
            foreach (var k in keys)
            {
                object v;
                if (d.TryGetValue(k, out v))
                {
                    var child = v as Dictionary<string, object>;
                    if (child != null) return child;
                }
            }
            return null;
        }

        public static string FindAnyString(Dictionary<string, object> d, params string[] keys)
        {
            if (d == null) return null;
            foreach (var k in keys)
            {
                object v;
                if (d.TryGetValue(k, out v) && v != null)
                {
                    var s = v as string;
                    if (s != null && s.Trim().Length > 0) return s.Trim();
                }
            }
            return null;
        }

        public static List<Dictionary<string, object>> ToDictList(object o)
        {
            var list = new List<Dictionary<string, object>>();
            if (o == null || o is string || o is Dictionary<string, object>) return list;
            var en = o as IEnumerable;
            if (en == null) return list;
            foreach (var it in en)
            {
                var d = it as Dictionary<string, object>;
                if (d != null) list.Add(d);
            }
            return list;
        }

        public Dictionary<string, object> JwtPayload(string jwt)
        {
            if (string.IsNullOrEmpty(jwt)) return null;
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            var b = parts[1].Replace('-', '+').Replace('_', '/');
            while (b.Length % 4 != 0) b += "=";
            try
            {
                var s = Encoding.UTF8.GetString(Convert.FromBase64String(b));
                return NewJson().Deserialize<Dictionary<string, object>>(s);
            }
            catch { return null; }
        }

        static DateTime? UnixClaim(Dictionary<string, object> payload, string key)
        {
            if (payload == null) return null;
            object raw;
            if (!payload.TryGetValue(key, out raw) || raw == null) return null;
            try
            {
                long ts = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                return DateTimeOffset.FromUnixTimeSeconds(ts).LocalDateTime;
            }
            catch { return null; }
        }

        public AuthInfo ReadAuthInfo(string path)
        {
            var info = new AuthInfo();
            try
            {
                var root = ReadJson(path);
                info.AuthMode = Str(root, "auth_mode");
                info.LastRefresh = Str(root, "last_refresh");
                object tokensObj;
                if (root == null || !root.TryGetValue("tokens", out tokensObj) || tokensObj == null)
                {
                    info.Error = "无 tokens 节点";
                    return info;
                }
                var t = tokensObj as Dictionary<string, object>;
                if (t == null)
                {
                    info.Error = "tokens 格式错误";
                    return info;
                }
                info.AccountId = Str(t, "account_id");
                info.HasRefresh = !string.IsNullOrEmpty(Str(t, "refresh_token"));

                var idp = JwtPayload(Str(t, "id_token"));
                var accp = JwtPayload(Str(t, "access_token"));
                info.Email = Str(idp, "email") ?? Str(idp, "preferred_username") ?? Str(accp, "email") ?? Str(root, "email");
                var oaiAuth = GetChildDict(accp, "https://api.openai.com/auth") ?? GetChildDict(idp, "https://api.openai.com/auth");
                info.Plan = Str(oaiAuth, "chatgpt_plan_type") ?? Str(root, "plan");
                info.UserId = Str(oaiAuth, "chatgpt_user_id") ?? Str(idp, "sub");
                info.IssuedAt = UnixClaim(accp, "iat");
                info.ExpiresAt = UnixClaim(accp, "exp");

                if (string.IsNullOrEmpty(info.AccountId))
                    info.AccountId = FindAnyString(oaiAuth, "chatgpt_account_id", "account_id");

                if (string.IsNullOrEmpty(info.AccountId)) info.Error = "缺少 account_id";
                else if (!info.HasRefresh) info.Error = info.AuthMode == "access_token_only" ? "仅 AT（不可直接切号）" : "缺少 refresh_token";
                else info.Valid = true;
            }
            catch
            {
                info.Error = "解析失败";
            }
            return info;
        }

        // ────────────────────────────── 快照列表 / 切换 / 回滚 ──────────────────────────────

        public AuthInfo GetCurrentAuth()
        {
            if (!File.Exists(AuthPath)) return null;
            return ReadAuthInfo(AuthPath);
        }

        public List<AccountSnapshot> LoadSnapshots(out AuthInfo currentAuth)
        {
            string activeLabel;
            return LoadSnapshots(out currentAuth, out activeLabel);
        }

        public List<AccountSnapshot> LoadSnapshots(out AuthInfo currentAuth, out string activeLabel)
        {
            EnsureDirs();
            currentAuth = GetCurrentAuth();
            activeLabel = null;
            var list = new List<AccountSnapshot>();
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            bool metaMigrated = false;

            var instSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (Directory.Exists(InstDir))
                {
                    foreach (var d in Directory.GetDirectories(InstDir))
                        instSet.Add(Path.GetFileName(d));
                }
            }
            catch { }

            try
            {
                string dir = AccDir;
                foreach (var fi in new DirectoryInfo(dir).EnumerateFiles("*.json"))
                {
                    string label = Path.GetFileNameWithoutExtension(fi.Name);
                    if (string.Equals(label, "_last", StringComparison.OrdinalIgnoreCase)) continue;
                    string f = Path.Combine(dir, fi.Name);
                    var info = ReadAuthInfo(f);
                    bool active = AuthInfo.SameIdentity(info, currentAuth);
                    // 与 FindLabelByAuth 一致，按目录枚举次序取首个匹配项，不受列表置顶排序影响。
                    if (active && activeLabel == null) activeLabel = label;
                    AccountMeta meta = null;
                    if (!string.IsNullOrEmpty(info.AccountId))
                    {
                        string identityKey = info.IdentityKey;
                        int count;
                        counts.TryGetValue(identityKey, out count);
                        counts[identityKey] = count + 1;
                        lock (_stateLock)
                        {
                            if (!_metaByAccountId.TryGetValue(identityKey, out meta) &&
                                !string.Equals(identityKey, info.AccountId, StringComparison.OrdinalIgnoreCase))
                            {
                                AccountMeta legacy;
                                if (_metaByAccountId.TryGetValue(info.AccountId, out legacy))
                                {
                                    _metaByAccountId.Remove(info.AccountId);
                                    _metaByAccountId[identityKey] = legacy;
                                    meta = legacy;
                                    metaMigrated = true;
                                }
                            }
                        }
                    }
                    list.Add(new AccountSnapshot
                    {
                        Label = label,
                        FilePath = f,
                        Info = info,
                        Meta = meta,
                        Bytes = fi.Length,
                        LastModified = fi.LastWriteTime,
                        ImportedAt = fi.CreationTime,
                        IsActive = active,
                        HasInstance = instSet.Contains(label)
                    });
                }
            }
            catch { }

            if (metaMigrated) SaveMeta();
            foreach (var a in list)
            {
                a.Warnings.Clear();
                if (a.Info != null && !string.IsNullOrEmpty(a.Info.AccountId))
                {
                    int c;
                    if (counts.TryGetValue(a.Info.IdentityKey, out c) && c > 1) a.Warnings.Add("重复身份");
                }
                if (a.IsExpired) a.Warnings.Add("token 已过期");
                else if (a.IsExpiringSoon) a.Warnings.Add("即将过期");
                if (a.Info != null && !a.Info.HasRefresh) a.Warnings.Add("缺 refresh_token");
            }

            // 排序：当前登录中使用中账号置顶 → 手动置顶 → 导入时间（旧→新）→ 标签字母序
            list.Sort(delegate(AccountSnapshot a, AccountSnapshot b)
            {
                if (a.IsActive != b.IsActive) return a.IsActive ? -1 : 1;
                bool pa = a.Meta != null && a.Meta.Pinned;
                bool pb = b.Meta != null && b.Meta.Pinned;
                if (pa != pb) return pa ? -1 : 1;
                int tc = a.ImportedAt.CompareTo(b.ImportedAt);
                if (tc != 0) return tc;
                return string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        public string FindLabelByAccountId(string accountId)
        {
            if (string.IsNullOrEmpty(accountId) || !Directory.Exists(AccDir)) return null;
            foreach (var f in Directory.GetFiles(AccDir, "*.json"))
            {
                if (string.Equals(Path.GetFileNameWithoutExtension(f), "_last", StringComparison.OrdinalIgnoreCase)) continue;
                var info = ReadAuthInfo(f);
                if (!string.IsNullOrEmpty(info.AccountId) && string.Equals(info.AccountId, accountId, StringComparison.OrdinalIgnoreCase))
                    return Path.GetFileNameWithoutExtension(f);
            }
            return null;
        }

        public string FindLabelByAuth(AuthInfo target)
        {
            if (target == null || string.IsNullOrEmpty(target.AccountId) || !Directory.Exists(AccDir)) return null;
            foreach (var f in Directory.GetFiles(AccDir, "*.json"))
            {
                if (string.Equals(Path.GetFileNameWithoutExtension(f), "_last", StringComparison.OrdinalIgnoreCase)) continue;
                var info = ReadAuthInfo(f);
                if (AuthInfo.SameIdentity(info, target)) return Path.GetFileNameWithoutExtension(f);
            }
            return null;
        }

        public string GetMetaKeyForLabel(string label)
        {
            if (string.IsNullOrEmpty(label)) return "";
            try
            {
                string p = Path.Combine(AccDir, label + ".json");
                if (File.Exists(p))
                {
                    var info = ReadAuthInfo(p);
                    if (info != null && !string.IsNullOrEmpty(info.AccountId)) return info.IdentityKey;
                }
            }
            catch { }
            return "label:" + label;
        }

        static bool IsExistingSnapshotNewer(AuthInfo existing, AuthInfo incoming)
        {
            if (existing == null || !existing.Valid || incoming == null) return false;
            if (existing.IssuedAt.HasValue && incoming.IssuedAt.HasValue && existing.IssuedAt.Value > incoming.IssuedAt.Value.AddSeconds(5))
                return true;
            DateTime dtEx, dtIn;
            if (!string.IsNullOrEmpty(existing.LastRefresh) && !string.IsNullOrEmpty(incoming.LastRefresh) &&
                DateTime.TryParse(existing.LastRefresh, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dtEx) &&
                DateTime.TryParse(incoming.LastRefresh, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dtIn) &&
                dtEx > dtIn.AddSeconds(5))
                return true;
            return false;
        }

        public string SyncCurrentSnapshot()
        {
            if (!File.Exists(AuthPath)) return null;
            var cur = ReadAuthInfo(AuthPath);
            if (IsAccountFrozen(cur.Email, cur.AccountId)) return null;
            if (string.IsNullOrEmpty(cur.AccountId) || !cur.Valid) return null;

            string label = FindLabelByAuth(cur);
            if (string.IsNullOrEmpty(label))
            {
                string baseLabel = SuggestLabelFromEmail(cur.Email, cur.AccountId);
                label = UniqueLabel(baseLabel);
            }
            EnsureDirs();
            string dest = Path.Combine(AccDir, label + ".json");
            if (File.Exists(dest) && IsExistingSnapshotNewer(ReadAuthInfo(dest), cur))
                return label;
            AtomicCopy(AuthPath, dest);
            return label;
        }

        public string SuggestLabelFromEmail(string email, string accountId)
        {
            string raw = "";
            if (!string.IsNullOrEmpty(email))
            {
                int at = email.IndexOf('@');
                raw = at > 0 ? email.Substring(0, at) : email;
            }
            if (string.IsNullOrEmpty(raw) && !string.IsNullOrEmpty(accountId))
                raw = "auto-" + accountId.Substring(0, Math.Min(8, accountId.Length));
            raw = Regex.Replace(raw ?? "", @"[^\w\u4e00-\u9fa5.\-]", "_").Trim('_');
            if (raw.Length > 32) raw = raw.Substring(0, 32);
            return raw.Length > 0 ? raw : "account";
        }

        // 标签同时用作快照文件名和实例目录名。Windows 会折叠目录末尾的点与空格。
        static bool IsWindowsDeviceName(string label)
        {
            string s = (label ?? "").Trim();
            int dot = s.IndexOf('.');
            if (dot >= 0) s = s.Substring(0, dot);
            s = s.TrimEnd(' ');
            if (s.Length == 0) return false;
            string u = s.ToUpperInvariant();
            if (u == "CON" || u == "PRN" || u == "AUX" || u == "NUL") return true;
            if (u.Length == 4 && (u.StartsWith("COM") || u.StartsWith("LPT")))
            {
                char d = u[3];
                return d >= '1' && d <= '9';
            }
            return false;
        }

        static bool IsReservedLabel(string label)
        {
            return string.IsNullOrWhiteSpace(label) ||
                string.Equals(label, "_last", StringComparison.OrdinalIgnoreCase) ||
                IsWindowsDeviceName(label) ||
                label.EndsWith(".", StringComparison.Ordinal) || label.EndsWith(" ", StringComparison.Ordinal) ||
                label.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0;
        }

        public string UniqueLabel(string baseLabel)
        {
            string clean = Regex.Replace(baseLabel ?? "account", @"[^\w\u4e00-\u9fa5.\-]", "_");
            if (clean.Length > 36) clean = clean.Substring(0, 36);
            if (IsReservedLabel(clean)) clean = "account";
            string label = clean;
            int n = 2;
            while (File.Exists(Path.Combine(AccDir, label + ".json")) ||
                   Directory.Exists(Path.Combine(InstDir, label)))
            {
                label = clean + "_" + n;
                n++;
            }
            return label;
        }

        public bool SaveCurrentSnapshot(string label, out string finalLabel, out string message)
        {
            finalLabel = label;
            if (IsReservedLabel(label) || !LabelRe.IsMatch(label))
            {
                message = "标签仅允许中文、字母、数字和 . _ -，长度 1~40，不能用 _last、Windows 保留设备名或以点结尾";
                return false;
            }
            if (!File.Exists(AuthPath))
            {
                message = "当前没有 auth.json，请先在 Codex 客户端里登录一个账号";
                return false;
            }
            var cur = ReadAuthInfo(AuthPath);
            if (!cur.Valid)
            {
                message = "当前 auth.json 不完整：" + (cur.Error ?? "未知错误");
                return false;
            }

            string existingLabel = FindLabelByAuth(cur);
            if (!string.IsNullOrEmpty(existingLabel) && !string.Equals(existingLabel, label, StringComparison.OrdinalIgnoreCase))
            {
                label = existingLabel;
                finalLabel = existingLabel;
            }
            string dest = Path.Combine(AccDir, label + ".json");
            if (File.Exists(dest))
            {
                var old = ReadAuthInfo(dest);
                if (!string.IsNullOrEmpty(old.AccountId) && !AuthInfo.SameIdentity(old, cur))
                {
                    message = "标签「" + label + "」已被另一个账号占用，请换一个标签。";
                    return false;
                }
            }
            EnsureDirs();
            try { AtomicCopy(AuthPath, dest); }
            catch (Exception ex) { message = "保存当前登录失败：" + ex.Message; return false; }
            finalLabel = label;
            message = "已保存当前登录到「" + label + "」(" + (cur.Email ?? "—") + ")";
            return true;
        }

        public bool SwitchToSnapshot(string label, out string message)
        {
            return SwitchToSnapshot(label, false, out message);
        }

        public bool SwitchToSnapshot(string label, bool allowRunningClients, out string message)
        {
            string src = Path.Combine(AccDir, label + ".json");
            if (!File.Exists(src)) { message = "存档不存在：" + label; return false; }
            var target = ReadAuthInfo(src);
            if (!target.Valid)
            {
                message = "「" + label + "」缺少 account_id 或 refresh_token，已拒绝写入";
                return false;
            }
            if (IsAccountFrozen(target.Email, target.AccountId))
            {
                message = "「" + label + "」处于回收站静置状态，已禁止切换；请先从回收站还原";
                return false;
            }
            if (string.Equals((target.Plan ?? "").Trim(), "free", StringComparison.OrdinalIgnoreCase))
            {
                message = "「" + label + "」是 Free 套餐，可留在号池查看额度，但不能切换到 Codex（需要 Plus/Pro/Team/Business 等套餐）";
                return false;
            }
            // 服务层进程锁：即使绕过界面的预检/旧入口，也绝不在 Codex 客户端运行时静默覆盖 auth.json。
            var runningNow = allowRunningClients ? new List<ClientProcessInfo>() : GetRunningClients();
            if (runningNow.Count > 0)
            {
                message = "检测到 Codex 客户端仍在运行（" + string.Join("、", runningNow.Take(3).Select(x => x.Display).ToArray()) +
                          "），已拒绝切号。请先关闭客户端或选择「自动关闭并切号重启」，避免 Refresh Token 并发冲突。";
                return false;
            }
            EnsureDirs();
            SyncCurrentSnapshot();

            string fromLabel = null;
            bool hadOldAuth = false;
            if (File.Exists(AuthPath))
            {
                var cur = ReadAuthInfo(AuthPath);
                if (AuthInfo.SameIdentity(cur, target))
                {
                    message = "「" + label + "」已经是当前使用中的账号";
                    return true;
                }
                fromLabel = FindLabelByAuth(cur) ?? cur.Email ?? "";
                AtomicCopy(AuthPath, LastPath);
                hadOldAuth = true;
            }
            try
            {
                AtomicCopy(src, AuthPath);
            }
            catch (Exception ex)
            {
                message = "替换 auth.json 失败，原登录态未变更：" + ex.Message;
                return false;
            }
            var verify = ReadAuthInfo(AuthPath);
            if (!verify.Valid || !AuthInfo.SameIdentity(verify, target))
            {
                try
                {
                    if (hadOldAuth && File.Exists(LastPath)) AtomicCopy(LastPath, AuthPath);
                    else if (!hadOldAuth && File.Exists(AuthPath)) File.Delete(AuthPath);
                }
                catch { }
                message = "切号后校验失败（目标身份不一致），已恢复原登录态";
                return false;
            }
            RecordSwitch(fromLabel ?? "", label, target.AccountId ?? "");
            message = "已安全切换到「" + label + "」（已回写旧凭据、校验目标身份并留存回滚点）" +
                      (allowRunningClients ? " —— 注意：本次为强制切号，客户端仍在运行，存在 Token 冲突风险" : " —— 请重启 Codex 客户端生效");
            return true;
        }

        public bool RevertLast(out string message)
        {
            return RevertLast(false, out message);
        }

        public bool RevertLast(bool allowRunningClients, out string message)
        {
            if (!File.Exists(LastPath)) { message = "没有可回滚的备份（_last.json 不存在）"; return false; }
            var target = ReadAuthInfo(LastPath);
            if (!target.Valid)
            {
                message = "回滚备份 _last.json 已损坏或不完整，已拒绝写入";
                return false;
            }
            if (IsAccountFrozen(target.Email, target.AccountId))
            {
                message = "回滚目标「" + (target.Email ?? target.AccountId) + "」处于回收站静置状态，已拒绝回滚";
                return false;
            }
            var runningNow = allowRunningClients ? new List<ClientProcessInfo>() : GetRunningClients();
            if (runningNow.Count > 0)
            {
                message = "检测到 Codex 客户端仍在运行，已拒绝回滚；请先关闭客户端后再试，避免 Refresh Token 并发冲突。";
                return false;
            }
            string fromLabel = "";
            if (File.Exists(AuthPath))
            {
                var cur = ReadAuthInfo(AuthPath);
                fromLabel = FindLabelByAuth(cur) ?? cur.Email ?? "";
            }
            SyncCurrentSnapshot();
            string preRevertBackup = null;
            if (File.Exists(AuthPath))
            {
                try
                {
                    preRevertBackup = Path.Combine(PanelDir, "revert_backup_" + Guid.NewGuid().ToString("N") + ".json");
                    AtomicCopy(AuthPath, preRevertBackup);
                }
                catch { preRevertBackup = null; }
            }
            try
            {
                AtomicCopy(LastPath, AuthPath);
            }
            catch (Exception ex)
            {
                try { if (preRevertBackup != null && File.Exists(preRevertBackup)) AtomicCopy(preRevertBackup, AuthPath); } catch { }
                try { if (preRevertBackup != null && File.Exists(preRevertBackup)) File.Delete(preRevertBackup); } catch { }
                message = "回滚替换 auth.json 失败，原登录态未变更：" + ex.Message;
                return false;
            }
            var verify = ReadAuthInfo(AuthPath);
            if (!verify.Valid || !AuthInfo.SameIdentity(verify, target))
            {
                try
                {
                    if (preRevertBackup != null && File.Exists(preRevertBackup)) AtomicCopy(preRevertBackup, AuthPath);
                    else if (File.Exists(AuthPath)) File.Delete(AuthPath);
                }
                catch { }
                try { if (preRevertBackup != null && File.Exists(preRevertBackup)) File.Delete(preRevertBackup); } catch { }
                message = "回滚后校验失败（目标身份不一致），已恢复回滚前登录态";
                return false;
            }
            try { if (preRevertBackup != null && File.Exists(preRevertBackup)) File.Delete(preRevertBackup); } catch { }
            string toLabel = FindLabelByAuth(target) ?? target.Email ?? "_last";
            RecordSwitch(fromLabel, toLabel, target.AccountId ?? "");
            message = "已安全回滚到上一次切换前的账号（" + toLabel + "，已校验目标身份）" +
                      (allowRunningClients ? " —— 注意：本次为强制回滚，客户端仍在运行，存在 Token 冲突风险" : "");
            return true;
        }

        public bool DeleteSnapshot(string label, out string message)
        {
            string p = Path.Combine(AccDir, label + ".json");
            if (!File.Exists(p)) { message = "存档不存在：" + label; return false; }
            File.Delete(p);
            message = "已删除存档「" + label + "」";
            return true;
        }

        public bool RenameSnapshot(string oldLabel, string newLabel, out string message)
        {
            if (IsReservedLabel(newLabel) || !LabelRe.IsMatch(newLabel))
            {
                message = "标签仅允许中文、字母、数字和 . _ -，长度 1~40，不能用 _last、Windows 保留设备名或以点结尾";
                return false;
            }
            if (oldLabel == newLabel) { message = "名称未变更"; return true; }
            string src = Path.Combine(AccDir, oldLabel + ".json");
            string dest = Path.Combine(AccDir, newLabel + ".json");
            if (!File.Exists(src)) { message = "存档不存在：" + oldLabel; return false; }
            if (File.Exists(dest)) { message = "标签「" + newLabel + "」已存在"; return false; }
            try { File.Move(src, dest); }
            catch (Exception ex) { message = "重命名存档失败：" + ex.Message; return false; }
            lock (_stateLock)
            {
                AccountMeta oldMeta;
                string oldKey = "label:" + oldLabel;
                if (_metaByAccountId.TryGetValue(oldKey, out oldMeta))
                {
                    _metaByAccountId.Remove(oldKey);
                    _metaByAccountId["label:" + newLabel] = oldMeta;
                    SaveMeta();
                }
            }
            message = "已将「" + oldLabel + "」重命名为「" + newLabel + "」";
            return true;
        }

        // ────────────────────────────── 多格式导入 / 导出（官方 / Cockpit / Sub2API / CPA） ──────────────────────────────

        static void UnpackParsedJson(object parsed, List<Dictionary<string, object>> result)
        {
            if (parsed == null) return;
            var root = parsed as Dictionary<string, object>;
            if (root != null)
            {
                foreach (var arrKey in new[] { "accounts", "items", "data", "users", "list", "entries", "records" })
                {
                    if (!root.ContainsKey(arrKey) || root[arrKey] == null) continue;
                    var list = ToDictList(root[arrKey]);
                    if (list.Count > 0)
                    {
                        foreach (var item in list) UnpackParsedJson(item, result);
                        return;
                    }
                    var nestedObj = root[arrKey] as Dictionary<string, object>;
                    if (nestedObj != null)
                    {
                        // 兼容 {"data": {"accounts": [...]}} 这类二层嵌套包装
                        foreach (var subKey in new[] { "accounts", "items", "list", "users", "entries" })
                        {
                            if (nestedObj.ContainsKey(subKey))
                            {
                                var subList = ToDictList(nestedObj[subKey]);
                                if (subList.Count > 0)
                                {
                                    foreach (var item in subList) UnpackParsedJson(item, result);
                                    return;
                                }
                            }
                        }
                    }
                }
                result.Add(root);
                return;
            }
            var arr = ToDictList(parsed);
            if (arr.Count > 0)
            {
                foreach (var item in arr) UnpackParsedJson(item, result);
            }
        }

        // 基于 JSON 词法状态机提取多个顶层 {...} 或 [...] 块（完美支持多文件拼接、多行美化 JSON 拼接、JSONL、逗号分隔对象）
        static List<string> ExtractTopLevelJsonBlocks(string text)
        {
            var blocks = new List<string>();
            if (string.IsNullOrEmpty(text)) return blocks;
            int n = text.Length;
            int i = 0;
            while (i < n)
            {
                char ch = text[i];
                if (ch != '{' && ch != '[') { i++; continue; }
                int start = i;
                int depth = 0;
                bool inStr = false;
                bool esc = false;
                int end = -1;
                for (int j = i; j < n; j++)
                {
                    char c = text[j];
                    if (inStr)
                    {
                        if (esc) { esc = false; continue; }
                        if (c == '\\') { esc = true; continue; }
                        if (c == '"') inStr = false;
                        continue;
                    }
                    if (c == '"') { inStr = true; continue; }
                    if (c == '{' || c == '[') depth++;
                    else if (c == '}' || c == ']')
                    {
                        depth--;
                        if (depth == 0) { end = j; break; }
                    }
                }
                if (end > start)
                {
                    blocks.Add(text.Substring(start, end - start + 1));
                    i = end + 1;
                }
                else
                {
                    break;
                }
            }
            return blocks;
        }

        public List<Dictionary<string, object>> ParseImportCandidates(string text, out string error)
        {
            error = null;
            var result = new List<Dictionary<string, object>>();
            if (string.IsNullOrWhiteSpace(text)) { error = "内容为空"; return result; }
            string clean = text.Trim('\uFEFF', '\u200B', ' ', '\t', '\r', '\n');
            var js = NewJson();

            // 1) 优先整段作为标准 JSON（单对象 / 数组 / Sub2API / Cockpit）
            try
            {
                object parsed = js.Deserialize<object>(clean);
                UnpackParsedJson(parsed, result);
                if (result.Count > 0) return result;
            }
            catch { }

            // 2) 多块 JSON 扫描（支持粘贴多个多行 auth.json、多个数组、JSONL、逗号分隔 {...},{...}）
            var blocks = ExtractTopLevelJsonBlocks(clean);
            foreach (var blk in blocks)
            {
                try
                {
                    object parsed = js.Deserialize<object>(blk);
                    UnpackParsedJson(parsed, result);
                }
                catch { }
            }
            if (result.Count > 0) return result;

            // 3) 兜底逐行解析单行 JSONL
            foreach (var rawLine in clean.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim().TrimEnd(',');
                if (line.Length == 0 || (line[0] != '{' && line[0] != '[')) continue;
                try
                {
                    object parsed = js.Deserialize<object>(line);
                    UnpackParsedJson(parsed, result);
                }
                catch { }
            }
            if (result.Count == 0) error = "无法解析为账号 JSON";
            return result;
        }

        string DeriveAccountIdFromAccess(string accessToken)
        {
            var p = JwtPayload(accessToken);
            var auth = GetChildDict(p, "https://api.openai.com/auth");
            return FindAnyString(auth, "chatgpt_account_id", "account_id") ?? FindAnyString(p, "account_id");
        }

        public bool TryExtractImport(Dictionary<string, object> obj, out AuthInfo info, out string normalized, out string error)
        {
            info = null; normalized = null; error = null;
            if (obj == null) { error = "空对象"; return false; }

            var sources = new List<Dictionary<string, object>> { obj };
            foreach (var key in new[] { "tokens", "credentials", "data", "account", "auth", "agentIdentity", "agent_identity", "session", "user", "extra" })
            {
                var sub = GetChildDict(obj, key);
                if (sub != null) sources.Add(sub);
            }

            string access = null, id = null, refresh = null, acct = null, emailHint = null, nameFallback = null, planHint = null;
            foreach (var s in sources)
            {
                if (access == null) access = FindAnyString(s, "access_token", "accessToken", "token");
                if (id == null) id = FindAnyString(s, "id_token", "idToken");
                if (refresh == null) refresh = FindAnyString(s, "refresh_token", "refreshToken", "session_token", "sessionToken");
                if (acct == null) acct = FindAnyString(s, "account_id", "accountId", "chatgpt_account_id", "chatgptAccountId");
                if (emailHint == null) emailHint = FindAnyString(s, "email");
                if (nameFallback == null) nameFallback = FindAnyString(s, "name");
                if (planHint == null) planHint = FindAnyString(s, "plan", "planType", "plan_type");
            }
            if (emailHint == null && !string.IsNullOrEmpty(nameFallback) && nameFallback.IndexOf('@') > 0)
                emailHint = nameFallback;
            if (string.IsNullOrEmpty(access))
            {
                error = !string.IsNullOrEmpty(refresh) ? "仅含 refresh_token（需在线换取完整 Token）" : "缺少 access_token";
                return false;
            }

            var idp = JwtPayload(id);
            var accp = JwtPayload(access);
            if (string.IsNullOrEmpty(acct)) acct = DeriveAccountIdFromAccess(access);
            if (string.IsNullOrEmpty(acct) && idp != null)
                acct = FindAnyString(GetChildDict(idp, "https://api.openai.com/auth"), "chatgpt_account_id", "account_id") ?? FindAnyString(idp, "sub");
            if (string.IsNullOrEmpty(acct))
            {
                using (var sha = SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(access));
                    acct = "tok_" + BitConverter.ToString(h, 0, 8).Replace("-", "").ToLowerInvariant();
                }
            }

            bool hasFull = !string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(refresh);
            var importOai = GetChildDict(accp, "https://api.openai.com/auth") ?? GetChildDict(idp, "https://api.openai.com/auth");
            string importUserId = Str(importOai, "chatgpt_user_id") ?? FindAnyString(idp, "sub") ?? "";
            info = new AuthInfo
            {
                AccountId = acct,
                UserId = importUserId,
                HasRefresh = !string.IsNullOrEmpty(refresh),
                Valid = hasFull,
                AuthMode = hasFull ? "chatgpt" : "access_token_only",
                Email = Str(idp, "email") ?? Str(idp, "preferred_username") ?? Str(accp, "email") ?? emailHint,
                Plan = Str(GetChildDict(accp, "https://api.openai.com/auth"), "chatgpt_plan_type") ?? planHint,
                ExpiresAt = UnixClaim(accp, "exp")
            };

            string lastRefresh = null;
            object lr;
            if (obj.TryGetValue("last_refresh", out lr) && lr != null)
            {
                if (lr is DateTime) lastRefresh = ((DateTime)lr).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
                else lastRefresh = lr.ToString().Trim();
            }
            if (string.IsNullOrEmpty(lastRefresh)) lastRefresh = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

            var tokOut = new Dictionary<string, object>();
            tokOut["id_token"] = id ?? "";
            tokOut["access_token"] = access;
            tokOut["refresh_token"] = refresh ?? "";
            tokOut["account_id"] = acct;

            var rootOut = new Dictionary<string, object>();
            rootOut["OPENAI_API_KEY"] = null;
            rootOut["auth_mode"] = hasFull ? "chatgpt" : "access_token_only";
            rootOut["last_refresh"] = lastRefresh;
            if (!string.IsNullOrEmpty(info.Email)) rootOut["email"] = info.Email;
            if (!string.IsNullOrEmpty(info.Plan)) rootOut["plan"] = info.Plan;
            rootOut["tokens"] = tokOut;
            normalized = NewJson().Serialize(rootOut);
            return true;
        }

        // 万能导入：自动分流 JSON / Agent Identity / Sub2API / Cockpit / 裸 accessToken / 裸 at-... / 裸 refresh_token / 账号密码2FA 行
        public void ImportUniversalText(string text, string fallbackName,
            ref int okFull, ref int okAtOnly, ref int dup, ref int bad,
            List<string> refreshTokensOut, List<LoginAccount> passwordAccountsOut)
        {
            lock (_importLock)
            {
                ImportUniversalTextCore(text, fallbackName, ref okFull, ref okAtOnly, ref dup, ref bad,
                    refreshTokensOut, passwordAccountsOut);
            }
        }

        void ImportUniversalTextCore(string text, string fallbackName,
            ref int okFull, ref int okAtOnly, ref int dup, ref int bad,
            List<string> refreshTokensOut, List<LoginAccount> passwordAccountsOut)
        {
            EnsureDirs();
            if (string.IsNullOrWhiteSpace(text)) return;

            string parseErr;
            var candidates = ParseImportCandidates(text, out parseErr);
            if (candidates.Count > 0)
            {
                foreach (var cand in candidates)
                {
                    AuthInfo info;
                    string normalized, extractErr;
                    if (TryExtractImport(cand, out info, out normalized, out extractErr))
                    {
                        if (FindLabelByAuth(info) != null) { dup++; continue; }
                        string baseLabel = !string.IsNullOrEmpty(info.Email) ? SuggestLabelFromEmail(info.Email, info.AccountId) : (fallbackName ?? "account");
                        string label = UniqueLabel(baseLabel);
                        try
                        {
                            AtomicWriteText(Path.Combine(AccDir, label + ".json"), normalized);
                            if (info.Valid) okFull++;
                            else
                            {
                                string mk = !string.IsNullOrEmpty(info.AccountId) ? info.IdentityKey : ("label:" + label);
                                var m = GetOrCreateMeta(mk);
                                m.AuthStatus = "at_only";
                                SaveMeta();
                                okAtOnly++;
                            }
                        }
                        catch { bad++; }
                    }
                    else
                    {
                        // 仅含 refresh_token 的 JSON 对象（如 {"refresh_token":"rt_..."}）
                        string rt = FindAnyString(cand, "refresh_token", "refreshToken");
                        var tokSub = GetChildDict(cand, "tokens", "credentials");
                        if (string.IsNullOrEmpty(rt) && tokSub != null) rt = FindAnyString(tokSub, "refresh_token", "refreshToken");
                        if (!string.IsNullOrEmpty(rt) && refreshTokensOut != null) refreshTokensOut.Add(rt);
                        else bad++;
                    }
                }
                return;
            }

            // 非 JSON：逐行识别 rt_... / eyJ... / at-... / 邮箱----密码----2FA
            foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim('\uFEFF', '\u200B', ' ', '\t');
                if (line.Length == 0 || line.StartsWith("#")) continue;

                // 1) 邮箱----密码----2FA（或 : / | / \t）
                string[] parts = null;
                if (line.IndexOf("----", StringComparison.Ordinal) >= 0) parts = line.Split(new[] { "----" }, StringSplitOptions.None);
                else if (line.IndexOf('\t') >= 0) parts = line.Split('\t');
                else if (line.IndexOf('|') >= 0) parts = line.Split('|');
                else if (line.IndexOf("otpauth://", StringComparison.OrdinalIgnoreCase) < 0 && line.Count(c => c == ':') == 2) parts = line.Split(':');
                if (parts != null && parts.Length >= 3 && parts[0].Contains("@") && TotpEngine.IsValidSecret(parts[2]))
                {
                    if (passwordAccountsOut != null)
                    {
                        string extra = parts.Length >= 4 ? parts[3].Trim() : "";
                        bool isProxy = LooksLikeProxy(extra);
                        passwordAccountsOut.Add(new LoginAccount
                        {
                            Email = parts[0].Trim(),
                            Password = parts[1],
                            TotpSecret = TotpEngine.NormalizeSecret(parts[2]),
                            Proxy = isProxy ? extra : "",
                            Note = (!isProxy && extra.Length > 0 && !(extra.StartsWith("eyJ") && extra.Length > 40)) ? extra : ""
                        });
                    }
                    continue;
                }

                // 2) 裸 refresh_token（rt_... 或 v1.M...）
                if (line.StartsWith("rt_", StringComparison.OrdinalIgnoreCase) || line.StartsWith("v1.M", StringComparison.Ordinal))
                {
                    if (refreshTokensOut != null) refreshTokensOut.Add(line);
                    continue;
                }

                // 3) 裸 JWT accessToken（eyJ...）或个人访问令牌（at-...）
                if ((line.StartsWith("eyJ", StringComparison.Ordinal) && line.Length > 40) ||
                    (line.StartsWith("at-", StringComparison.OrdinalIgnoreCase) && line.Length > 20))
                {
                    string fl, fa, err;
                    if (SaveImportedTokens("", "", line, "", "", "", "", false, out fl, out fa, out err)) okAtOnly++;
                    else if (err == "duplicate") dup++;
                    else bad++;
                    continue;
                }

                bad++;
            }
        }

        public void ImportFromText(string text, string fallbackName, ref int ok, ref int bad, ref int dup)
        {
            EnsureDirs();
            string parseErr;
            var candidates = ParseImportCandidates(text, out parseErr);
            if (candidates.Count == 0) { bad++; return; }

            foreach (var cand in candidates)
            {
                AuthInfo info;
                string normalized, extractErr;
                if (!TryExtractImport(cand, out info, out normalized, out extractErr)) { bad++; continue; }
                if (FindLabelByAuth(info) != null) { dup++; continue; }

                string baseLabel = !string.IsNullOrEmpty(info.Email)
                    ? SuggestLabelFromEmail(info.Email, info.AccountId)
                    : (fallbackName ?? "account");
                string label = UniqueLabel(baseLabel);
                try
                {
                    AtomicWriteText(Path.Combine(AccDir, label + ".json"), normalized);
                    ok++;
                }
                catch { bad++; }
            }
        }

        // 严格识别代理格式，防止将第 4 段的接码 URL（如 https://api.example.com/getcode?id=...）误判为代理
        public static bool LooksLikeProxy(string value)
        {
            string s = (value ?? "").Trim();
            if (s.Length < 4 || s.IndexOf(' ') >= 0) return false;
            if (s.IndexOf('?') >= 0 || s.IndexOf('#') >= 0) return false;
            if (s.IndexOf("://", StringComparison.Ordinal) >= 0)
            {
                Uri uri;
                if (!Uri.TryCreate(s, UriKind.Absolute, out uri)) return false;
                string sch = (uri.Scheme ?? "").ToLowerInvariant();
                if (sch != "http" && sch != "https" && sch != "socks5" && sch != "socks5h" && sch != "socks4") return false;
                string path = uri.AbsolutePath ?? "";
                if (path.Length > 1) return false; // 带 /api/... 路径的普通 HTTP 接口不是代理
                if (uri.IsDefaultPort && sch == "https") return false;
                return !string.IsNullOrEmpty(uri.Host) && uri.Port > 0;
            }
            if (s.IndexOf('/') >= 0) return false;
            // 兼容 user:pass@host:port
            string target = s;
            int atIdx = s.LastIndexOf('@');
            if (atIdx > 0) target = s.Substring(atIdx + 1);
            var segs = target.Split(':');
            if (segs.Length == 2 || segs.Length == 4)
            {
                int port;
                return !string.IsNullOrEmpty(segs[0]) && int.TryParse(segs[1], out port) && port > 0 && port <= 65535;
            }
            return false;
        }

        public static string PrettyJson(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var sb = new StringBuilder(raw.Length + 128);
            bool inStr = false, esc = false;
            int indent = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (inStr)
                {
                    sb.Append(ch);
                    if (esc) esc = false;
                    else if (ch == '\\') esc = true;
                    else if (ch == '"') inStr = false;
                }
                else
                {
                    if (ch == '"') { inStr = true; sb.Append(ch); }
                    else if (ch == '{' || ch == '[')
                    {
                        char closeCh = ch == '{' ? '}' : ']';
                        int peek = i + 1;
                        while (peek < raw.Length && char.IsWhiteSpace(raw[peek])) peek++;
                        if (peek < raw.Length && raw[peek] == closeCh)
                        {
                            sb.Append(ch);
                            sb.Append(closeCh);
                            i = peek;
                        }
                        else
                        {
                            sb.Append(ch);
                            indent++;
                            sb.Append("\r\n");
                            sb.Append(' ', indent * 2);
                        }
                    }
                    else if (ch == '}' || ch == ']')
                    {
                        indent = Math.Max(0, indent - 1);
                        sb.Append("\r\n");
                        sb.Append(' ', indent * 2);
                        sb.Append(ch);
                    }
                    else if (ch == ',')
                    {
                        sb.Append(",\r\n");
                        sb.Append(' ', indent * 2);
                    }
                    else if (ch == ':') sb.Append(": ");
                    else if (!char.IsWhiteSpace(ch)) sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        static Dictionary<string, object> DecodeJwtStatic(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            try
            {
                var parts = token.Split('.');
                if (parts.Length < 2) return null;
                string seg = parts[1].Replace('-', '+').Replace('_', '/');
                int mod = seg.Length % 4;
                if (mod == 2) seg += "==";
                else if (mod == 3) seg += "=";
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(seg));
                var js = new JavaScriptSerializer { MaxJsonLength = 1048576 };
                return js.DeserializeObject(json) as Dictionary<string, object>;
            }
            catch { return null; }
        }

        static string ExtractAccountIdFromJwtStatic(string token)
        {
            var dict = DecodeJwtStatic(token);
            if (dict == null) return "";
            var auth = GetChildDict(dict, "https://api.openai.com/auth");
            return Str(auth, "chatgpt_account_id") ?? Str(dict, "account_id") ?? "";
        }

        const string Sub2ApiCodexClientId = "app_EMoamEEZ73f0CkXaXp7hrann";

        static string ExtractUserIdFromJwtStatic(string token)
        {
            var dict = DecodeJwtStatic(token);
            if (dict == null) return "";
            var auth = GetChildDict(dict, "https://api.openai.com/auth");
            return Str(auth, "chatgpt_user_id") ?? Str(auth, "user_id") ?? Str(dict, "chatgpt_user_id") ?? Str(dict, "sub") ?? "";
        }

        static string ExtractOrgIdFromJwtStatic(string token)
        {
            var dict = DecodeJwtStatic(token);
            if (dict == null) return "";
            var auth = GetChildDict(dict, "https://api.openai.com/auth");
            return Str(auth, "organization_id") ?? Str(auth, "poid") ?? Str(dict, "organization_id") ?? "";
        }

        static string ExtractPlanFromJwtStatic(string token)
        {
            var dict = DecodeJwtStatic(token);
            if (dict == null) return "";
            var auth = GetChildDict(dict, "https://api.openai.com/auth");
            return (Str(auth, "chatgpt_plan_type") ?? "").Trim().ToLowerInvariant();
        }

        static string IsoUtc(DateTime? value)
        {
            if (!value.HasValue) return "";
            return value.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        }

        static string IsoUtcSec(DateTime? value)
        {
            if (!value.HasValue) return "";
            return value.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
        }

        static long JwtExpUnixStatic(string token)
        {
            var dict = DecodeJwtStatic(token);
            if (dict == null || !dict.ContainsKey("exp") || dict["exp"] == null) return 0;
            try
            {
                long exp = Convert.ToInt64(dict["exp"], CultureInfo.InvariantCulture);
                return exp > 0 ? exp : 0;
            }
            catch { return 0; }
        }

        static string JwtExpIsoStatic(string token)
        {
            long exp = JwtExpUnixStatic(token);
            if (exp <= 0) return "";
            try { return DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"); }
            catch { return ""; }
        }

        static string JwtExpIsoSecStatic(string token)
        {
            long exp = JwtExpUnixStatic(token);
            if (exp <= 0) return "";
            try { return DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"); }
            catch { return ""; }
        }

        static string AccountStructureForPlan(string plan)
        {
            string p = (plan ?? "").Trim().ToLowerInvariant();
            if (p == "team" || p == "business" || p == "enterprise" || p == "edu" || p == "education") return "workspace";
            return "personal";
        }

        // 严格符合 Wei-Shaw/sub2api DataAccount 规范（backend/internal/handler/admin/account_data.go）
        static Dictionary<string, object> BuildSub2ApiAccountItem(
            string name, string email, string plan, string at, string idt, string rt,
            string accountId, string userId, string orgId, DateTime? tokenExpiresAt, DateTime? subExpiresAt)
        {
            string effEmail = (email ?? "").Trim();
            string effName = !string.IsNullOrEmpty(name) ? name.Trim() : (!string.IsNullOrEmpty(effEmail) ? effEmail : "codex_account");
            string effPlan = (plan ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(effPlan)) effPlan = ExtractPlanFromJwtStatic(at);
            string effAid = !string.IsNullOrEmpty(accountId) ? accountId.Trim() : ExtractAccountIdFromJwtStatic(at);
            string effUid = !string.IsNullOrEmpty(userId) ? userId.Trim() : ExtractUserIdFromJwtStatic(at);
            if (string.IsNullOrEmpty(effUid)) effUid = ExtractUserIdFromJwtStatic(idt);
            string effOrg = !string.IsNullOrEmpty(orgId) ? orgId.Trim() : ExtractOrgIdFromJwtStatic(at);
            if (string.IsNullOrEmpty(effOrg)) effOrg = ExtractOrgIdFromJwtStatic(idt);

            long expUnix = 0;
            string expIso = "";
            if (tokenExpiresAt.HasValue)
            {
                DateTime utc = tokenExpiresAt.Value.ToUniversalTime();
                expUnix = (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                if (expUnix > 0) expIso = utc.ToString("yyyy-MM-ddTHH:mm:ssZ");
            }
            if (string.IsNullOrEmpty(expIso))
            {
                expUnix = JwtExpUnixStatic(at);
                expIso = JwtExpIsoSecStatic(at);
            }

            var creds = new Dictionary<string, object>();
            creds["access_token"] = at ?? "";
            if (!string.IsNullOrEmpty(expIso)) creds["expires_at"] = expIso;
            if (!string.IsNullOrEmpty(rt))
            {
                creds["refresh_token"] = rt;
                creds["client_id"] = Sub2ApiCodexClientId;
            }
            if (!string.IsNullOrEmpty(idt)) creds["id_token"] = idt;
            if (!string.IsNullOrEmpty(effEmail)) creds["email"] = effEmail;
            if (!string.IsNullOrEmpty(effAid)) creds["chatgpt_account_id"] = effAid;
            if (!string.IsNullOrEmpty(effUid)) creds["chatgpt_user_id"] = effUid;
            if (!string.IsNullOrEmpty(effOrg)) creds["organization_id"] = effOrg;
            if (!string.IsNullOrEmpty(effPlan)) creds["plan_type"] = effPlan;
            string subIso = IsoUtcSec(subExpiresAt);
            if (!string.IsNullOrEmpty(subIso)) creds["subscription_expires_at"] = subIso;

            var entry = new Dictionary<string, object>();
            entry["name"] = effName;
            entry["platform"] = "openai";
            entry["type"] = "oauth";
            entry["credentials"] = creds;
            entry["concurrency"] = 3;
            entry["priority"] = 50;
            if (string.IsNullOrEmpty(rt))
            {
                if (expUnix > 0) entry["expires_at"] = expUnix;
                entry["auto_pause_on_expired"] = true;
            }
            return entry;
        }

        // 严格符合 Wei-Shaw/sub2api DataPayload 顶层结构（type=sub2api-data, version=1, proxies=[], accounts=[...]）
        static Dictionary<string, object> WrapSub2ApiPayload(List<Dictionary<string, object>> accounts)
        {
            var wrapper = new Dictionary<string, object>();
            wrapper["type"] = "sub2api-data";
            wrapper["version"] = 1;
            wrapper["exported_at"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            wrapper["proxies"] = new List<object>();
            wrapper["accounts"] = accounts ?? new List<Dictionary<string, object>>();
            return wrapper;
        }

        // 严格符合 router-for-me/CLIProxyAPI（CPA）auth-dir JSON 规范（internal/auth/codex/token.go）
        static Dictionary<string, object> BuildCpaEntry(
            string email, string plan, string at, string idt, string rt,
            string accountId, string lastRefresh, DateTime? tokenExpiresAt)
        {
            string effAid = !string.IsNullOrEmpty(accountId) ? accountId.Trim() : ExtractAccountIdFromJwtStatic(at);
            string effPlan = (plan ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(effPlan)) effPlan = ExtractPlanFromJwtStatic(at);
            string expiredIso = tokenExpiresAt.HasValue ? IsoUtcSec(tokenExpiresAt) : JwtExpIsoSecStatic(at);
            string lr = !string.IsNullOrEmpty(lastRefresh) ? lastRefresh : DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

            var entry = new Dictionary<string, object>();
            entry["type"] = "codex";
            entry["id_token"] = idt ?? "";
            entry["access_token"] = at ?? "";
            entry["refresh_token"] = rt ?? "";
            entry["account_id"] = effAid ?? "";
            entry["last_refresh"] = lr;
            entry["email"] = email ?? "";
            entry["expired"] = expiredIso ?? "";
            if (!string.IsNullOrEmpty(effPlan)) entry["plan_type"] = effPlan;
            return entry;
        }

        // 导出 CPA / CLIProxyAPI 逐账号 .json 文件到指定目录（可直接放入 CLIProxyAPI 的 auth-dir）
        public void ExportCpaFolder(IEnumerable<AccountSnapshot> accounts, string targetDir, out int count)
        {
            count = 0;
            Directory.CreateDirectory(targetDir);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var acc in accounts)
            {
                if (acc == null || !File.Exists(acc.FilePath)) continue;
                string json = ExportBundleJson(new[] { acc }, "cpa_json");
                if (string.IsNullOrWhiteSpace(json) || json.Trim() == "[]") continue;
                string rawName = !string.IsNullOrEmpty(acc.Label) ? acc.Label : (acc.Info != null && !string.IsNullOrEmpty(acc.Info.Email) ? acc.Info.Email : "codex_account");
                var sb = new StringBuilder();
                foreach (char ch in rawName)
                {
                    if (Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0) sb.Append('_');
                    else sb.Append(ch);
                }
                string baseName = sb.ToString().Trim();
                if (baseName.Length == 0) baseName = "codex_account";
                string fname = baseName;
                int seq = 2;
                while (!used.Add(fname)) { fname = baseName + "_" + seq; seq++; }
                File.WriteAllText(Path.Combine(targetDir, fname + ".json"), json, new UTF8Encoding(false));
                count++;
            }
        }

        // 导出为多种授权格式（Cockpit Tools / Sub2API v1 / CPA CLIProxyAPI / Session JSON / Agent Identity / PAT / RefreshToken / AccessToken）
        public string ExportBundleJson(IEnumerable<AccountSnapshot> accounts, string format)
        {
            if (format == "cpa_jsonl")
            {
                var sb = new StringBuilder();
                foreach (var acc in accounts)
                {
                    if (acc == null || !File.Exists(acc.FilePath)) continue;
                    try
                    {
                        var root = ReadJson(acc.FilePath);
                        var tok = GetChildDict(root, "tokens");
                        if (tok == null) continue;
                        string email = acc.Info != null ? (acc.Info.Email ?? "") : "";
                        string plan = acc.Info != null ? (acc.Info.Plan ?? "") : "";
                        string at = Str(tok, "access_token") ?? "";
                        string idt = Str(tok, "id_token") ?? "";
                        string rt = Str(tok, "refresh_token") ?? "";
                        string aid = Str(tok, "account_id") ?? (acc.Info != null ? (acc.Info.AccountId ?? "") : "");
                        string lr = Str(root, "last_refresh") ?? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                        DateTime? expAt = acc.Info != null ? acc.Info.ExpiresAt : null;
                        var entry = BuildCpaEntry(email, plan, at, idt, rt, aid, lr, expAt);
                        sb.AppendLine(NewJson().Serialize(entry));
                    }
                    catch { }
                }
                return sb.ToString();
            }
            if (format == "refresh_tokens")
            {
                var sb = new StringBuilder();
                foreach (var acc in accounts)
                {
                    if (acc == null || !File.Exists(acc.FilePath)) continue;
                    var raw = ReadRawTokens(acc.FilePath);
                    string rt = raw.ContainsKey("refresh_token") ? raw["refresh_token"] : "";
                    if (!string.IsNullOrEmpty(rt)) sb.AppendLine(rt);
                }
                return sb.ToString();
            }
            if (format == "access_tokens")
            {
                var sb = new StringBuilder();
                foreach (var acc in accounts)
                {
                    if (acc == null || !File.Exists(acc.FilePath)) continue;
                    var raw = ReadRawTokens(acc.FilePath);
                    string at = raw.ContainsKey("access_token") ? raw["access_token"] : "";
                    if (string.IsNullOrEmpty(at)) continue;
                    sb.AppendLine(at);
                }
                return sb.ToString();
            }

            var items = new List<Dictionary<string, object>>();
            foreach (var acc in accounts)
            {
                if (acc == null || !File.Exists(acc.FilePath)) continue;
                try
                {
                    var root = ReadJson(acc.FilePath);
                    var tok = GetChildDict(root, "tokens");
                    if (tok == null) continue;
                    string email = acc.Info != null ? (acc.Info.Email ?? "") : "";
                    string plan = acc.Info != null ? (acc.Info.Plan ?? "") : "";
                    string at = Str(tok, "access_token") ?? "";
                    string idt = Str(tok, "id_token") ?? "";
                    string rt = Str(tok, "refresh_token") ?? "";
                    string aid = Str(tok, "account_id") ?? (acc.Info != null ? (acc.Info.AccountId ?? "") : "");
                    string uid = acc.Info != null ? (acc.Info.UserId ?? "") : "";
                    string lr = Str(root, "last_refresh") ?? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                    DateTime? expAt = acc.Info != null ? acc.Info.ExpiresAt : null;

                    if (format == "sub2api")
                    {
                        items.Add(BuildSub2ApiAccountItem(
                            acc.Label, email, plan, at, idt, rt, aid, uid, "", expAt, acc.SubscriptionExpiryDate));
                    }
                    else if (format == "cpa_json")
                    {
                        items.Add(BuildCpaEntry(email, plan, at, idt, rt, aid, lr, expAt));
                    }
                    else if (format == "session_json")
                    {
                        if (string.IsNullOrEmpty(at)) continue;
                        var u = new Dictionary<string, object>();
                        u["email"] = email;
                        var ac = new Dictionary<string, object>();
                        ac["id"] = aid;
                        var entry = new Dictionary<string, object>();
                        entry["user"] = u;
                        entry["account"] = ac;
                        entry["accessToken"] = at;
                        entry["authProvider"] = "openai";
                        items.Add(entry);
                    }
                    else if (format == "pat_json")
                    {
                        if (string.IsNullOrEmpty(at)) continue;
                        var entry = new Dictionary<string, object>();
                        entry["personal_access_token"] = at;
                        entry["account_id"] = aid;
                        items.Add(entry);
                    }
                    else if (format == "refresh_token_json")
                    {
                        if (string.IsNullOrEmpty(rt)) continue;
                        var entry = new Dictionary<string, object>();
                        entry["refresh_token"] = rt;
                        items.Add(entry);
                    }
                    else if (format == "agent_identity")
                    {
                        var entry = new Dictionary<string, object>();
                        entry["auth_mode"] = "agentIdentity";
                        entry["label"] = acc.Label;
                        entry["email"] = email;
                        entry["plan"] = plan;
                        entry["last_refresh"] = lr;
                        entry["tokens"] = tok;
                        items.Add(entry);
                    }
                    else // cockpit (Cockpit Tools 扁平账号 JSON 数组)
                    {
                        var entry = new Dictionary<string, object>();
                        entry["id_token"] = idt;
                        entry["access_token"] = at;
                        entry["refresh_token"] = rt;
                        entry["account_id"] = aid;
                        string lastRefresh = Str(root, "last_refresh") ?? "";
                        entry["last_refresh"] = string.IsNullOrEmpty(lastRefresh)
                            ? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") : lastRefresh;
                        entry["email"] = email;
                        entry["type"] = "codex";
                        entry["expired"] = expAt.HasValue
                            ? IsoUtc(expAt) : JwtExpIsoStatic(at);
                        entry["tags"] = acc.Tags != null ? new List<string>(acc.Tags) : new List<string>();
                        entry["account_name"] = string.IsNullOrEmpty(acc.Label) ? email : acc.Label;
                        entry["account_structure"] = AccountStructureForPlan(plan);
                        entry["group"] = "";
                        items.Add(entry);
                    }
                }
                catch { }
            }
            if (format == "sub2api")
            {
                return PrettyJson(NewJson().Serialize(WrapSub2ApiPayload(items)));
            }
            if ((format == "cpa_json" || format == "session_json" || format == "pat_json" || format == "refresh_token_json") && items.Count == 1)
            {
                return PrettyJson(NewJson().Serialize(items[0]));
            }
            return PrettyJson(NewJson().Serialize(items));
        }

        // ────────────────────────────── 登录/2FA 共享存储与多格式素材导出 ──────────────────────────────

        // 登录列表与回收站共用字段映射，旧备份缺少的可选字段按空值读取。
        static LoginAccount ParseLoginAccount(Dictionary<string, object> d)
        {
            return new LoginAccount
            {
                Email = Str(d, "email") ?? "",
                Password = Str(d, "password") ?? "",
                TotpSecret = Str(d, "totp_secret") ?? "",
                Proxy = Str(d, "proxy") ?? "",
                Locale = Str(d, "locale") ?? "",
                AccessToken = Str(d, "access_token") ?? "",
                SessionToken = Str(d, "session_token") ?? "",
                Plan = Str(d, "plan") ?? "",
                AtExpires = Str(d, "at_expires") ?? "",
                Message = Str(d, "message") ?? "",
                UpdatedAt = Str(d, "updated_at") ?? "",
                LastRebindAt = Str(d, "last_rebind_at") ?? "",
                PasswordChangedAt = Str(d, "password_changed_at") ?? "",
                Note = Str(d, "note") ?? ""
            };
        }

        static Dictionary<string, object> LoginAccountFields(LoginAccount a)
        {
            var d = new Dictionary<string, object>();
            d["email"] = a.Email ?? "";
            d["password"] = a.Password ?? "";
            d["totp_secret"] = a.TotpSecret ?? "";
            d["proxy"] = a.Proxy ?? "";
            d["locale"] = a.Locale ?? "";
            d["access_token"] = a.AccessToken ?? "";
            d["session_token"] = a.SessionToken ?? "";
            d["plan"] = a.Plan ?? "";
            d["at_expires"] = a.AtExpires ?? "";
            d["message"] = a.Message ?? "";
            d["updated_at"] = a.UpdatedAt ?? "";
            d["last_rebind_at"] = a.LastRebindAt ?? "";
            d["password_changed_at"] = a.PasswordChangedAt ?? "";
            d["note"] = a.Note ?? "";
            return d;
        }

        public List<LoginAccount> ReadLoginAccountsForUpdate()
        {
            var list = ReadStoredList(LoginStorePath, "accounts").ConvertAll(ParseLoginAccount);
            if (list.Any(a => string.IsNullOrWhiteSpace(a.Email)))
                throw new InvalidDataException("登录列表存在无效记录，已取消写入");
            return list;
        }

        public List<LoginAccount> LoadLoginAccounts()
        {
            try
            {
                return ReadStoredListTolerant(LoginStorePath, "accounts")
                    .ConvertAll(ParseLoginAccount)
                    .Where(a => !string.IsNullOrWhiteSpace(a.Email))
                    .ToList();
            }
            catch { return new List<LoginAccount>(); }
        }

        public int UpsertLoginAccounts(IEnumerable<LoginAccount> incoming)
        {
            if (incoming == null) return 0;
            var all = ReadLoginAccountsForUpdate();
            var byEmail = new Dictionary<string, LoginAccount>(StringComparer.OrdinalIgnoreCase);
            foreach (var cur in all)
            {
                if (cur != null && !string.IsNullOrEmpty(cur.Email))
                    byEmail[cur.Email.Trim()] = cur;
            }
            int changed = 0;
            string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            foreach (var inc in incoming)
            {
                if (inc == null || string.IsNullOrEmpty(inc.Email)) continue;
                string em = inc.Email.Trim();
                LoginAccount target;
                if (!byEmail.TryGetValue(em, out target))
                {
                    target = new LoginAccount { Email = em };
                    all.Add(target);
                    byEmail[em] = target;
                }
                if (!string.IsNullOrEmpty(inc.Password)) target.Password = inc.Password;
                if (!string.IsNullOrEmpty(inc.TotpSecret) && TotpEngine.IsValidSecret(inc.TotpSecret))
                    target.TotpSecret = TotpEngine.NormalizeSecret(inc.TotpSecret);
                if (!string.IsNullOrEmpty(inc.Proxy)) target.Proxy = inc.Proxy;
                if (!string.IsNullOrEmpty(inc.Locale)) target.Locale = inc.Locale;
                if (!string.IsNullOrEmpty(inc.AccessToken)) target.AccessToken = inc.AccessToken;
                if (!string.IsNullOrEmpty(inc.SessionToken)) target.SessionToken = inc.SessionToken;
                if (!string.IsNullOrEmpty(inc.Plan)) target.Plan = inc.Plan;
                if (!string.IsNullOrEmpty(inc.AtExpires)) target.AtExpires = inc.AtExpires;
                if (!string.IsNullOrEmpty(inc.LastRebindAt)) target.LastRebindAt = inc.LastRebindAt;
                if (!string.IsNullOrEmpty(inc.PasswordChangedAt)) target.PasswordChangedAt = inc.PasswordChangedAt;
                if (!string.IsNullOrEmpty(inc.Note) && string.IsNullOrEmpty(target.Note)) target.Note = inc.Note;
                if (!string.IsNullOrEmpty(inc.Message)) target.Message = inc.Message;
                else if (string.IsNullOrEmpty(target.Message)) target.Message = "已导入";
                target.UpdatedAt = now;
                changed++;
            }
            if (changed > 0) SaveLoginAccounts(all);
            return changed;
        }

        public void SaveLoginAccounts(IEnumerable<LoginAccount> accounts)
        {
            var list = accounts.Select(LoginAccountFields).ToList();
            var root = new Dictionary<string, object>();
            root["version"] = 2;
            root["accounts"] = list;
            AtomicWriteText(LoginStorePath, NewJson().Serialize(root));
        }

        // 生成 20~24 位密码学强随机密码（大小写 + 数字 + 安全符号，无空格/引号/----）
        public static string GenerateStrongPassword(int minLen, int maxLen)
        {
            if (minLen < 12) minLen = 12;
            if (maxLen < minLen) maxLen = minLen;
            const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
            const string lower = "abcdefghijkmnopqrstuvwxyz";
            const string digits = "23456789";
            const string symbols = "!@#$%^&*_+=?~";
            string all = upper + lower + digits + symbols;

            using (var rng = new RNGCryptoServiceProvider())
            {
                int targetLen = minLen + (maxLen > minLen ? NextCryptoInt(rng, maxLen - minLen + 1) : 0);
                var chars = new char[targetLen];
                chars[0] = upper[NextCryptoInt(rng, upper.Length)];
                chars[1] = upper[NextCryptoInt(rng, upper.Length)];
                chars[2] = lower[NextCryptoInt(rng, lower.Length)];
                chars[3] = lower[NextCryptoInt(rng, lower.Length)];
                chars[4] = digits[NextCryptoInt(rng, digits.Length)];
                chars[5] = digits[NextCryptoInt(rng, digits.Length)];
                chars[6] = symbols[NextCryptoInt(rng, symbols.Length)];
                chars[7] = symbols[NextCryptoInt(rng, symbols.Length)];
                for (int i = 8; i < targetLen; i++)
                    chars[i] = all[NextCryptoInt(rng, all.Length)];
                for (int i = targetLen - 1; i > 0; i--)
                {
                    int j = NextCryptoInt(rng, i + 1);
                    char tmp = chars[i];
                    chars[i] = chars[j];
                    chars[j] = tmp;
                }
                return new string(chars);
            }
        }

        static int NextCryptoInt(RNGCryptoServiceProvider rng, int maxExclusive)
        {
            if (maxExclusive <= 1) return 0;
            uint max = (uint)maxExclusive;
            uint limit = uint.MaxValue - (uint.MaxValue % max);
            var buf = new byte[4];
            while (true)
            {
                rng.GetBytes(buf);
                uint v = BitConverter.ToUInt32(buf, 0);
                if (v < limit) return (int)(v % max);
            }
        }

        // 将与指定邮箱关联的切号存档统一标记为「需要重新授权」
        public int MarkSnapshotsNeedReauthByEmail(string email, string detail)
        {
            string target = (email ?? "").Trim();
            if (target.Length == 0) return 0;
            int marked = 0;
            try
            {
                AuthInfo cur;
                var snaps = LoadSnapshots(out cur);
                bool anyChanged = false;
                foreach (var s in snaps)
                {
                    if (s == null || s.Info == null) continue;
                    string em = (s.Info.Email ?? "").Trim();
                    if (!string.Equals(em, target, StringComparison.OrdinalIgnoreCase)) continue;
                    string key = s.MetaKey;
                    if (string.IsNullOrEmpty(key)) continue;
                    var m = GetOrCreateMeta(key);
                    m.AuthStatus = "auth_expired";
                    m.AuthStatusDetail = string.IsNullOrEmpty(detail) ? "密码已修改，需要重新授权" : detail;
                    anyChanged = true;
                    marked++;
                }
                if (anyChanged) SaveMeta();
            }
            catch { }
            return marked;
        }

        static string CsvEscape(string s)
        {
            string t = s ?? "";
            if (t.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + t.Replace("\"", "\"\"") + "\"";
            return t;
        }

        public static string ExportLoginMaterials(IEnumerable<LoginAccount> accounts, string format, out int count)
        {
            count = 0;
            var js = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };

            if (format == "mat_session_json" || format == "mat_cockpit_json" || format == "mat_sub2api_json" || format == "mat_cpa_json" || format == "mat_pat_json")
            {
                var items = new List<Dictionary<string, object>>();
                int idx = 0;
                foreach (var a in accounts)
                {
                    if (a == null || string.IsNullOrEmpty(a.AccessToken)) continue;
                    idx++;
                    string aid = ExtractAccountIdFromJwtStatic(a.AccessToken);
                    string effPlan = !string.IsNullOrEmpty(a.Plan) ? a.Plan : ExtractPlanFromJwtStatic(a.AccessToken);
                    if (format == "mat_session_json")
                    {
                        var u = new Dictionary<string, object>(); u["email"] = a.Email ?? "";
                        var ac = new Dictionary<string, object>(); ac["id"] = aid;
                        var entry = new Dictionary<string, object>();
                        entry["user"] = u;
                        entry["account"] = ac;
                        entry["accessToken"] = a.AccessToken;
                        entry["authProvider"] = "openai";
                        items.Add(entry);
                    }
                    else if (format == "mat_pat_json")
                    {
                        var entry = new Dictionary<string, object>();
                        entry["personal_access_token"] = a.AccessToken;
                        entry["account_id"] = aid;
                        items.Add(entry);
                    }
                    else if (format == "mat_sub2api_json")
                    {
                        string accName = !string.IsNullOrEmpty(a.Email) ? a.Email : ("acc_" + idx);
                        items.Add(BuildSub2ApiAccountItem(
                            accName, a.Email ?? "", effPlan, a.AccessToken, "", "", aid, "", "", null, null));
                    }
                    else if (format == "mat_cpa_json")
                    {
                        items.Add(BuildCpaEntry(
                            a.Email ?? "", effPlan, a.AccessToken, "", "", aid,
                            DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), null));
                    }
                    else // mat_cockpit_json
                    {
                        var entry = new Dictionary<string, object>();
                        entry["id_token"] = "";
                        entry["access_token"] = a.AccessToken;
                        entry["refresh_token"] = "";
                        entry["account_id"] = aid;
                        entry["last_refresh"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                        entry["email"] = a.Email ?? "";
                        entry["type"] = "codex";
                        entry["expired"] = JwtExpIsoStatic(a.AccessToken);
                        entry["tags"] = new List<string>();
                        entry["account_name"] = string.IsNullOrEmpty(a.Email) ? ("acc_" + idx) : a.Email;
                        entry["account_structure"] = AccountStructureForPlan(effPlan);
                        entry["group"] = "";
                        items.Add(entry);
                    }
                }
                count = items.Count;
                if (count == 0) return "";
                if (format == "mat_sub2api_json")
                {
                    return PrettyJson(js.Serialize(WrapSub2ApiPayload(items)));
                }
                if ((format == "mat_cpa_json" || format == "mat_session_json" || format == "mat_pat_json") && items.Count == 1)
                    return PrettyJson(js.Serialize(items[0]));
                return PrettyJson(js.Serialize(items));
            }

            if (format == "mat_cpa_jsonl")
            {
                var sbj = new StringBuilder();
                string nowIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                foreach (var a in accounts)
                {
                    if (a == null || string.IsNullOrEmpty(a.AccessToken)) continue;
                    string aid = ExtractAccountIdFromJwtStatic(a.AccessToken);
                    string effPlan = !string.IsNullOrEmpty(a.Plan) ? a.Plan : ExtractPlanFromJwtStatic(a.AccessToken);
                    var entry = BuildCpaEntry(a.Email ?? "", effPlan, a.AccessToken, "", "", aid, nowIso, null);
                    sbj.AppendLine(js.Serialize(entry));
                    count++;
                }
                return sbj.ToString();
            }

            var sb = new StringBuilder();
            if (format == "mat_csv")
                sb.AppendLine("Email,Password,TotpSecret,Plan,AccessToken,AtExpires,LastRebindAt,Proxy,Locale,Note");

            foreach (var a in accounts)
            {
                if (a == null || string.IsNullOrEmpty(a.Email)) continue;
                if (format == "mat_rebound")
                {
                    bool rebound = !string.IsNullOrEmpty(a.LastRebindAt) || (a.Message ?? "").IndexOf("换绑成功", StringComparison.Ordinal) >= 0;
                    if (!rebound || string.IsNullOrEmpty(a.TotpSecret)) continue;
                    sb.AppendLine(a.Email + "----" + a.Password + "----" + a.TotpSecret);
                    count++;
                }
                else if (format == "mat_basic")
                {
                    if (string.IsNullOrEmpty(a.Password) && string.IsNullOrEmpty(a.TotpSecret)) continue;
                    sb.AppendLine(a.Email + "----" + a.Password + "----" + a.TotpSecret);
                    count++;
                }
                else if (format == "mat_with_at")
                {
                    string line = a.Email + "----" + a.Password + "----" + a.TotpSecret;
                    if (!string.IsNullOrEmpty(a.AccessToken)) line += "----" + a.AccessToken;
                    sb.AppendLine(line);
                    count++;
                }
                else if (format == "mat_with_proxy")
                {
                    string line = a.Email + "----" + a.Password + "----" + a.TotpSecret;
                    if (!string.IsNullOrEmpty(a.Proxy)) line += "----" + a.Proxy;
                    sb.AppendLine(line);
                    count++;
                }
                else if (format == "mat_email_at" || format == "mat_at_only")
                {
                    if (string.IsNullOrEmpty(a.AccessToken)) continue;
                    sb.AppendLine(a.AccessToken);
                    count++;
                }
                else if (format == "mat_csv")
                {
                    sb.AppendLine(string.Join(",", new[] {
                        CsvEscape(a.Email), CsvEscape(a.Password), CsvEscape(a.TotpSecret),
                        CsvEscape(a.Plan), CsvEscape(a.AccessToken), CsvEscape(a.AtExpires),
                        CsvEscape(a.LastRebindAt), CsvEscape(a.Proxy), CsvEscape(a.Locale), CsvEscape(a.Note)
                    }));
                    count++;
                }
            }
            return sb.ToString();
        }

        // ────────────────────────────── 回收站（软删除 / 随时还原 / 彻底清理） ──────────────────────────────

        // 兼容旧版裸数组和带版本号的对象。只有不存在才可当作空清单写回。
        List<Dictionary<string, object>> ReadStoredList(string path, string key)
        {
            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch (FileNotFoundException) { return new List<Dictionary<string, object>>(); }
            catch (DirectoryNotFoundException) { return new List<Dictionary<string, object>>(); }
            object parsed;
            try { parsed = DeserializeAny(text); }
            catch (ArgumentException) { throw new InvalidDataException("本地清单解析失败，已取消写入"); }
            catch (InvalidOperationException) { throw new InvalidDataException("本地清单解析失败，已取消写入"); }
            var root = parsed as Dictionary<string, object>;
            var rows = (root == null ? parsed : DictVal(root, key)) as IList;
            if (rows == null) throw new InvalidDataException("本地清单格式错误，已取消写入");
            var items = ToDictList(rows);
            if (items.Count != rows.Count) throw new InvalidDataException("本地清单包含无效记录，已取消写入");
            return items;
        }

        // 展示/计数路径容忍单条无效行；写回路径继续使用严格 ReadStoredList，避免覆盖损坏文件。
        List<Dictionary<string, object>> ReadStoredListTolerant(string path, string key)
        {
            var items = new List<Dictionary<string, object>>();
            try
            {
                string text;
                try { text = File.ReadAllText(path, Encoding.UTF8); }
                catch (FileNotFoundException) { return items; }
                catch (DirectoryNotFoundException) { return items; }
                object parsed;
                try { parsed = DeserializeAny(text); }
                catch { return items; }
                var root = parsed as Dictionary<string, object>;
                var rows = (root == null ? parsed : DictVal(root, key)) as IList;
                if (rows == null) return items;
                foreach (var row in rows)
                {
                    var d = row as Dictionary<string, object>;
                    if (d != null) items.Add(d);
                }
            }
            catch { }
            return items;
        }

        List<Dictionary<string, object>> ReadTrashManifestRaw()
        {
            return ReadStoredListTolerant(TrashManifestPath, "items");
        }

        void WriteTrashManifestRaw(List<Dictionary<string, object>> items)
        {
            Directory.CreateDirectory(TrashDir);
            var root = new Dictionary<string, object>();
            root["version"] = 1;
            root["items"] = items;
            AtomicWriteText(TrashManifestPath, NewJson().Serialize(root));
        }

        void AppendTrashItem(Dictionary<string, object> entry, Action<string> writePayload)
        {
            var items = ReadStoredList(TrashManifestPath, "items");
            string payload = Path.Combine(TrashDir, (string)entry["payload_file"]);
            if (File.Exists(payload)) throw new IOException("回收站文件名冲突，请重试");
            items.Add(entry);
            writePayload(payload);
            // File.Copy 会继承只读属性；回收站副本应可由清理/回滚正常删除。
            try
            {
                var attrs = File.GetAttributes(payload);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(payload, attrs & ~FileAttributes.ReadOnly);
            }
            catch { }
            try { WriteTrashManifestRaw(items); }
            catch
            {
                DeleteStagedFile(payload);
                throw;
            }
        }

        // ────────────────────────────── 回收站深静置 / 防二次风控 ──────────────────────────────

        static string Sha256Hex(string text)
        {
            string s = (text ?? "").Trim();
            if (s.Length == 0) return "";
            try
            {
                using (var sha = SHA256.Create())
                {
                    byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
                    var sb = new StringBuilder(bytes.Length * 2);
                    for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }

        List<Dictionary<string, object>> ReadFrozenRaw()
        {
            try
            {
                if (!File.Exists(FrozenPath)) return new List<Dictionary<string, object>>();
                var parsed = DeserializeAny(File.ReadAllText(FrozenPath, Encoding.UTF8));
                var root = parsed as Dictionary<string, object>;
                if (root != null && root.ContainsKey("accounts")) return ToDictList(root["accounts"]);
                return ToDictList(parsed);
            }
            catch { return new List<Dictionary<string, object>>(); }
        }

        void WriteFrozenRaw(List<Dictionary<string, object>> items)
        {
            Directory.CreateDirectory(PanelDir);
            var root = new Dictionary<string, object>();
            root["version"] = 1;
            root["accounts"] = items ?? new List<Dictionary<string, object>>();
            AtomicWriteText(FrozenPath, NewJson().Serialize(root));
        }

        static bool SameIdentityText(string a, string b)
        {
            return !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
                   string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        public bool IsAccountFrozen(string email, string accountId)
        {
            string em = (email ?? "").Trim();
            string id = (accountId ?? "").Trim();
            if (em.Length == 0 && id.Length == 0) return false;
            foreach (var e in ReadFrozenRaw())
            {
                string eEmail = Str(e, "email") ?? "";
                if (em.Length > 0 && eEmail.Length > 0)
                {
                    if (SameIdentityText(em, eEmail)) return true;
                    continue;
                }
                if (em.Length > 0 && SameIdentityText(em, eEmail)) return true;
                if (em.Length == 0 && id.Length > 0 && SameIdentityText(id, Str(e, "account_id"))) return true;
            }
            return false;
        }

        public bool IsSnapshotFrozen(AccountSnapshot a)
        {
            return a != null && a.Info != null && IsAccountFrozen(a.Info.Email, a.Info.AccountId);
        }

        public void AddFrozenIdentity(string email, string accountId, string label, string refreshToken, string accessToken)
        {
            try
            {
                string em = (email ?? "").Trim();
                string id = (accountId ?? "").Trim();
                if (em.Length == 0 && id.Length == 0) return;
                var items = ReadFrozenRaw();
                Dictionary<string, object> hit = null;
                foreach (var e in items)
                {
                    string eEmail = Str(e, "email") ?? "";
                    if (em.Length > 0)
                    {
                        if (eEmail.Length > 0 && SameIdentityText(em, eEmail)) { hit = e; break; }
                        continue;
                    }
                    if ((id.Length > 0 && SameIdentityText(id, Str(e, "account_id")))
                        && eEmail.Length == 0)
                    { hit = e; break; }
                }
                if (hit == null)
                {
                    hit = new Dictionary<string, object>();
                    hit["frozen_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    items.Add(hit);
                }
                if (em.Length > 0) hit["email"] = em;
                if (id.Length > 0) hit["account_id"] = id;
                if (!string.IsNullOrEmpty(label)) hit["label"] = label;
                if (!string.IsNullOrEmpty(refreshToken)) hit["rt_hash"] = Sha256Hex(refreshToken);
                if (!string.IsNullOrEmpty(accessToken)) hit["at_hash"] = Sha256Hex(accessToken);
                WriteFrozenRaw(items);
            }
            catch { }
        }

        public void RemoveFrozenIdentity(string email, string accountId)
        {
            lock (_trashLock) { RemoveFrozenIdentityCore(email, accountId); }
        }

        void RemoveFrozenIdentityCore(string email, string accountId)
        {
            try
            {
                string em = (email ?? "").Trim();
                string id = (accountId ?? "").Trim();
                if (em.Length == 0 && id.Length == 0) return;
                var items = ReadFrozenRaw();
                int removed = items.RemoveAll(delegate(Dictionary<string, object> e)
                {
                    string eEmail = Str(e, "email") ?? "";
                    if (em.Length > 0) return eEmail.Length > 0 && SameIdentityText(em, eEmail);
                    return id.Length > 0 && eEmail.Length == 0 && SameIdentityText(id, Str(e, "account_id"));
                });
                if (removed > 0) WriteFrozenRaw(items);
            }
            catch { }
        }

        bool AuthFileMatchesIdentity(string path, string email, string accountId, string refreshToken, string accessToken)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                var info = ReadAuthInfo(path);
                if (!string.IsNullOrEmpty(email) && !string.IsNullOrEmpty(info.Email))
                {
                    if (SameIdentityText(info.Email, email)) return true;
                }
                else
                {
                    if (SameIdentityText(info.Email, email)) return true;
                    if (SameIdentityText(info.AccountId, accountId)) return true;
                }
                var raw = ReadRawTokens(path);
                string rt = raw.ContainsKey("refresh_token") ? raw["refresh_token"] : "";
                string at = raw.ContainsKey("access_token") ? raw["access_token"] : "";
                if (!string.IsNullOrEmpty(refreshToken) && rt == refreshToken) return true;
                if (!string.IsNullOrEmpty(accessToken) && at == accessToken) return true;
            }
            catch { }
            return false;
        }

        bool QuarantineAuthFile(string sourcePath, string tag, string stamp)
        {
            try
            {
                if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath)) return false;
                Directory.CreateDirectory(QuarantineDir);
                string safe = Regex.Replace(tag ?? "auth.json", @"[^\w.\-]+", "_");
                string dst = Path.Combine(QuarantineDir, stamp + "_" + safe);
                int seq = 1;
                while (File.Exists(dst)) { dst = Path.Combine(QuarantineDir, stamp + "_" + seq + "_" + safe); seq++; }
                File.Copy(sourcePath, dst, true);
                File.Delete(sourcePath);
                return !File.Exists(sourcePath);
            }
            catch { return false; }
        }

        // 深静置：登记冻结身份 -> 仅当“当前官方登录账号”正是被冻结账号时才关闭运行中的 Codex 客户端 ->
        // 隔离匹配的官方 auth.json / 历史回滚 _last.json / 独立实例 auth.json，绝不调用任何服务器接口。
        public string FreezeIdentity(string email, string accountId, string label, string refreshToken, string accessToken)
        {
            lock (_trashLock)
            {
                return FreezeIdentityCore(email, accountId, label, refreshToken, accessToken);
            }
        }

        string FreezeIdentityCore(string email, string accountId, string label, string refreshToken, string accessToken)
        {
            var notes = new List<string>();
            try
            {
                AddFrozenIdentity(email, accountId, label, refreshToken, accessToken);
                bool officialMatch = AuthFileMatchesIdentity(AuthPath, email, accountId, refreshToken, accessToken);
                bool lastMatch = AuthFileMatchesIdentity(LastPath, email, accountId, refreshToken, accessToken);
                var instanceMatches = new List<string>();
                try
                {
                    if (Directory.Exists(InstDir))
                    {
                        foreach (var d in Directory.GetDirectories(InstDir))
                        {
                            string instAuth = Path.Combine(d, "auth.json");
                            if (AuthFileMatchesIdentity(instAuth, email, accountId, refreshToken, accessToken))
                                instanceMatches.Add(instAuth);
                        }
                    }
                }
                catch { }
                string stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
                int isolatedOfficial = 0, isolatedLast = 0, isolatedInstances = 0;

                // 只有当前官方登录态就是被移入回收站的账号时，运行中的官方客户端才真的在用这个账号，才需要关闭。
                // _last.json 只是历史回滚备份，独立实例凭据也只代表对应实例；它们匹配时绝不能关闭正在使用其它账号的客户端。
                if (officialMatch)
                {
                    int closed = 0;
                    try { CloseAllLocalCodexAndGptGracefully(1200, out closed); } catch { }
                    if (closed > 0) notes.Add("当前官方客户端正在使用该账号，已关闭 " + closed + " 个 Codex 客户端进程");
                    if (QuarantineAuthFile(AuthPath, "official_auth.json", stamp)) isolatedOfficial = 1;
                    else if (File.Exists(AuthPath)) notes.Add("官方登录凭据占用中，未能隔离，请手动关闭相关客户端");
                }
                if (lastMatch && QuarantineAuthFile(LastPath, "last.json", stamp)) isolatedLast = 1;
                foreach (var instAuth in instanceMatches)
                {
                    string tag = "instance_" + Path.GetFileName(Path.GetDirectoryName(instAuth)) + "_auth.json";
                    if (QuarantineAuthFile(instAuth, tag, stamp)) isolatedInstances++;
                }
                if (isolatedOfficial > 0) notes.Add("已隔离当前官方登录凭据");
                if (isolatedLast > 0) notes.Add("已隔离历史回滚备份 _last.json（未触碰运行中的客户端）");
                if (isolatedInstances > 0) notes.Add("已隔离 " + isolatedInstances + " 份独立实例凭据");
            }
            catch { }
            return notes.Count > 0 ? string.Join("；", notes.ToArray()) : "已登记静置（无活动登录态需要隔离）";
        }

        public int CountTrashItems()
        {
            return ReadTrashManifestRaw().Count;
        }

        public List<TrashItem> LoadTrashItems()
        {
            var result = new List<TrashItem>();
            foreach (var d in ReadTrashManifestRaw())
            {
                result.Add(new TrashItem
                {
                    Id = Str(d, "id") ?? "",
                    Kind = Str(d, "kind") ?? "snapshot",
                    Label = Str(d, "label") ?? "",
                    Email = Str(d, "email") ?? "",
                    Plan = Str(d, "plan") ?? "",
                    AccountId = Str(d, "account_id") ?? "",
                    DeletedAt = Str(d, "deleted_at") ?? "",
                    PayloadFile = Str(d, "payload_file") ?? "",
                    Detail = Str(d, "detail") ?? ""
                });
            }
            result.Sort((a, b) => string.Compare(b.DeletedAt, a.DeletedAt, StringComparison.Ordinal));
            return result;
        }

        public bool MoveSnapshotToTrash(string label, out string message)
        {
            lock (_trashLock)
            {
                string coreMessage;
                bool ok = MoveSnapshotToTrashCore(label, out coreMessage);
                message = coreMessage;
                return ok;
            }
        }

        bool MoveSnapshotToTrashCore(string label, out string message)
        {
            string src = Path.Combine(AccDir, label + ".json");
            if (!File.Exists(src)) { message = "存档不存在：" + label; return false; }
            try
            {
                Directory.CreateDirectory(TrashDir);
                var info = ReadAuthInfo(src);
                var rawTokens = ReadRawTokens(src);
                string id = "snap_" + DateTime.Now.ToString("yyyyMMddHHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                string payloadName = id + ".json";

                var entry = new Dictionary<string, object>();
                entry["id"] = id;
                entry["kind"] = "snapshot";
                entry["label"] = label;
                entry["email"] = info.Email ?? "";
                entry["plan"] = !string.IsNullOrEmpty(info.Plan) ? info.Plan.ToUpperInvariant() : "—";
                entry["account_id"] = info.AccountId ?? "";
                entry["deleted_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                entry["payload_file"] = payloadName;
                AccountMeta meta = null;
                if (!string.IsNullOrEmpty(info.AccountId))
                {
                    lock (_stateLock) { _metaByAccountId.TryGetValue(info.AccountId, out meta); }
                }
                entry["detail"] = meta != null && !string.IsNullOrEmpty(meta.Note) ? meta.Note : (info.Valid ? "完整官方授权快照" : (info.Error ?? "授权快照"));
                if (meta != null)
                {
                    var md = new Dictionary<string, object>();
                    md["tag"] = meta.Tag ?? "";
                    md["note"] = meta.Note ?? "";
                    md["pinned"] = meta.Pinned;
                    md["subscription_until"] = meta.SubscriptionUntil ?? "";
                    entry["meta"] = md;
                }

                // 先提交可还原的副本和索引，再执行隔离及删除原件。
                AppendTrashItem(entry, path => AtomicCopy(src, path));
                try { File.Delete(src); }
                catch
                {
                    // 原件未成功移走时不留下重复回收站条目，也不冻结账号。
                    RemoveTrashItemById(id);
                    throw;
                }
                string freezeNote = FreezeIdentity(
                    info.Email, info.AccountId, label,
                    rawTokens.ContainsKey("refresh_token") ? rawTokens["refresh_token"] : "",
                    rawTokens.ContainsKey("access_token") ? rawTokens["access_token"] : "");
                message = "已将「" + label + "」移入回收站并深静置（" + freezeNote + "；可随时还原）";
                return true;
            }
            catch (Exception ex) { message = "移入回收站失败：" + ex.Message; return false; }
        }

        public bool MoveLoginAccountToTrash(LoginAccount acc)
        {
            lock (_trashLock) { return MoveLoginAccountToTrashCore(acc); }
        }

        bool MoveLoginAccountToTrashCore(LoginAccount acc)
        {
            if (acc == null || string.IsNullOrEmpty(acc.Email)) return false;
            try
            {
                Directory.CreateDirectory(TrashDir);
                string id = "login_" + DateTime.Now.ToString("yyyyMMddHHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                string payloadName = id + ".json";
                var payload = LoginAccountFields(acc);

                var entry = new Dictionary<string, object>();
                entry["id"] = id;
                entry["kind"] = "login_2fa";
                entry["label"] = acc.Email;
                entry["email"] = acc.Email;
                entry["plan"] = string.IsNullOrEmpty(acc.Plan) ? "—" : acc.Plan.ToUpperInvariant();
                entry["account_id"] = "";
                entry["deleted_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                entry["payload_file"] = payloadName;
                entry["detail"] = (!string.IsNullOrEmpty(acc.TotpSecret) ? "含密码+2FA" : "登录账号") +
                                  (!string.IsNullOrEmpty(acc.AccessToken) ? " + AT" : "") +
                                  (!string.IsNullOrEmpty(acc.Note) ? (" · " + acc.Note) : "");
                AppendTrashItem(entry, path => AtomicWriteText(path, NewJson().Serialize(payload)));
                FreezeIdentity(acc.Email, "", acc.Email, "", acc.AccessToken);
                return true;
            }
            catch { return false; }
        }

        public int MoveLoginAccountsToTrash(List<LoginAccount> accounts, List<LoginAccount> selected)
        {
            // 确认对话框期间可能已刷新列表，跳过过期的行引用。
            var moved = new HashSet<LoginAccount>();
            foreach (var acc in selected.Intersect(accounts))
                if (MoveLoginAccountToTrash(acc)) moved.Add(acc);
            if (moved.Count == 0) return 0;
            // 原列表成功落盘后再更新界面持有的集合。失败时两份记录都可找回。
            SaveLoginAccounts(accounts.Where(a => !moved.Contains(a)));
            return accounts.RemoveAll(moved.Contains);
        }

        string TrashPayloadPath(Dictionary<string, object> entry)
        {
            string id = Str(entry, "id");
            string file = Str(entry, "payload_file");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(file) ||
                file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !string.Equals(file, id + ".json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(file, "manifest.json", StringComparison.OrdinalIgnoreCase))
                return null;
            return Path.Combine(TrashDir, file);
        }

        void RemoveTrashItemById(string id)
        {
            try
            {
                var items = ReadStoredList(TrashManifestPath, "items");
                int removed = items.RemoveAll(d => string.Equals(Str(d, "id"), id, StringComparison.Ordinal));
                if (removed > 0) WriteTrashManifestRaw(items);
            }
            catch { }
            try
            {
                string payload = Path.Combine(TrashDir, id + ".json");
                if (File.Exists(payload)) DeleteStagedFile(payload);
            }
            catch { }
        }

        static bool TrashStillHasIdentity(IEnumerable<Dictionary<string, object>> items, string email, string accountId)
        {
            string em = (email ?? "").Trim();
            string id = (accountId ?? "").Trim();
            if (em.Length == 0 && id.Length == 0) return false;
            foreach (var item in items)
            {
                if (item == null) continue;
                string e = (Str(item, "email") ?? "").Trim();
                string a = (Str(item, "account_id") ?? "").Trim();
                // 与冻结记录匹配规则保持一致：有邮箱时只按邮箱判断，避免 Team 同工作区不同成员
                // 共享 account_id 导致互相保留冻结或还原后仍被禁止切换。
                if (em.Length > 0)
                {
                    if (e.Length > 0 && SameIdentityText(em, e)) return true;
                }
                else if (id.Length > 0 && e.Length == 0 && a.Length > 0 && SameIdentityText(id, a))
                {
                    return true;
                }
            }
            return false;
        }

        public bool RestoreTrashItem(string id, out string message)
        {
            lock (_trashLock)
            {
                string coreMessage;
                bool ok = RestoreTrashItemCore(id, out coreMessage);
                message = coreMessage;
                return ok;
            }
        }

        bool RestoreTrashItemCore(string id, out string message)
        {
            List<Dictionary<string, object>> items;
            try { items = ReadStoredList(TrashManifestPath, "items"); }
            catch (Exception ex) { message = "回收站清单损坏，已取消还原：" + ex.Message; return false; }
            Dictionary<string, object> found = null;
            foreach (var d in items) { if (Str(d, "id") == id) { found = d; break; } }
            if (found == null) { message = "回收站中未找到该记录"; return false; }

            string kind = Str(found, "kind") ?? "snapshot";
            string foundEmail = Str(found, "email") ?? "";
            string foundAccountId = Str(found, "account_id") ?? "";
            string unfreezeEmail = foundEmail;
            string unfreezeAccountId = foundAccountId;
            string payloadPath = TrashPayloadPath(found);
            if (payloadPath == null) { message = "回收站文件名无效，已取消还原"; return false; }
            if (!File.Exists(payloadPath)) { message = "备份凭据文件已丢失"; return false; }

            try
            {
                if (kind == "snapshot")
                {
                    EnsureDirs();
                    string origLabel = Str(found, "label") ?? "restored";
                    if (string.IsNullOrWhiteSpace(origLabel) || origLabel.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    { message = "回收站标签无效，已取消还原"; return false; }
                    string destLabel = IsReservedLabel(origLabel) || File.Exists(Path.Combine(AccDir, origLabel + ".json"))
                        ? UniqueLabel(origLabel) : origLabel;
                    AtomicCopy(payloadPath, Path.Combine(AccDir, destLabel + ".json"));

                    string acctId = Str(found, "account_id") ?? "";
                    var md = GetChildDict(found, "meta");
                    if (!string.IsNullOrEmpty(acctId) && md != null)
                    {
                        var m = GetOrCreateMeta(GetMetaKeyForLabel(destLabel));
                        m.Tag = Str(md, "tag") ?? m.Tag;
                        m.Note = Str(md, "note") ?? m.Note;
                        m.Pinned = BoolVal(md, "pinned", m.Pinned);
                        if (!string.IsNullOrEmpty(Str(md, "subscription_until"))) m.SubscriptionUntil = Str(md, "subscription_until");
                        SaveMeta();
                    }
                    message = "已还原切号存档「" + destLabel + "」并解除静置（官方客户端需重新切换/登录）";
                }
                else
                {
                    var restored = ParseLoginAccount(ReadJson(payloadPath));
                    if (string.IsNullOrWhiteSpace(restored.Email))
                    { message = "登录备份缺少账号信息，已保留回收站副本"; return false; }
                    restored.Message = "已从回收站还原";
                    restored.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    var all = ReadLoginAccountsForUpdate();
                    all.RemoveAll(x => string.Equals(x.Email, restored.Email, StringComparison.OrdinalIgnoreCase));
                    all.Add(restored);
                    SaveLoginAccounts(all);
                    unfreezeEmail = restored.Email;
                    unfreezeAccountId = "";
                    message = "已还原登录/2FA 账号「" + restored.Email + "」并解除静置";
                }

                items.Remove(found);
                WriteTrashManifestRaw(items);
                if (!TrashStillHasIdentity(items, unfreezeEmail, unfreezeAccountId))
                    RemoveFrozenIdentity(unfreezeEmail, unfreezeAccountId);
                bool payloadDeleted = true;
                try { File.Delete(payloadPath); } catch { payloadDeleted = false; }
                if (!payloadDeleted) message += "（旧备份文件被占用，未能删除，请稍后手动清理）";
                return true;
            }
            catch (Exception ex) { message = "还原失败：" + ex.Message; return false; }
        }

        public int PurgeTrashItems(IEnumerable<string> confirmedIds)
        {
            lock (_trashLock) { return PurgeTrashItemsCore(confirmedIds); }
        }

        int PurgeTrashItemsCore(IEnumerable<string> confirmedIds)
        {
            var selected = new HashSet<string>(confirmedIds, StringComparer.Ordinal);
            var items = ReadStoredList(TrashManifestPath, "items");
            var removed = new List<Dictionary<string, object>>();
            foreach (var item in items)
            {
                if (!selected.Remove(Str(item, "id"))) continue;
                string path = TrashPayloadPath(item);
                if (path == null) continue;
                // File.Delete 允许清理文件已缺失的旧记录。占用或权限错误必须保留索引和静置状态。
                try { File.Delete(path); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                removed.Add(item);
            }
            if (removed.Count == 0) return 0;
            var remaining = items.Except(removed).ToList();
            WriteTrashManifestRaw(remaining);
            foreach (var item in removed)
            {
                string email = Str(item, "email") ?? "";
                string accountId = Str(item, "account_id") ?? "";
                if (!TrashStillHasIdentity(remaining, email, accountId))
                    RemoveFrozenIdentity(email, accountId);
            }
            return removed.Count;
        }

        // ────────────────────────────── 快速尾部额度扫描（纯本地、不联网） ──────────────────────────────

        static QuotaWindow PickQuotaWindow(Dictionary<string, object> rl, int minutes, string fallbackKey)
        {
            var primary = GetChildDict(rl, "primary");
            var secondary = GetChildDict(rl, "secondary");
            Dictionary<string, object> chosen = null;
            foreach (var d in new[] { primary, secondary })
            {
                if (d == null) continue;
                if ((int)Math.Round(Num(DictVal(d, "window_minutes"))) == minutes) { chosen = d; break; }
            }
            if (chosen == null)
            {
                var fb = fallbackKey == "primary" ? primary : secondary;
                if (fb != null)
                {
                    int wm = (int)Math.Round(Num(DictVal(fb, "window_minutes")));
                    // 避免单窗口套餐（Free/Pro，primary 为 7 天/月周期）被误归为 5h
                    if (wm <= 0 || (minutes <= 360 ? wm <= 480 : wm >= 1440))
                        chosen = fb;
                }
            }
            if (chosen == null) return null;
            try
            {
                long resets = Convert.ToInt64(Num(DictVal(chosen, "resets_at")));
                return new QuotaWindow
                {
                    UsedPercent = Math.Max(0, Math.Min(100, Num(DictVal(chosen, "used_percent")))),
                    ResetsAt = resets > 0 ? DateTimeOffset.FromUnixTimeSeconds(resets).LocalDateTime : DateTime.MinValue,
                    HasResetTime = resets > 0
                };
            }
            catch { return null; }
        }

        static string FindLastRateLimitLine(string filePath)
        {
            // 先读文件末尾 256KB（常见大对话日志快 100 倍），找不到再回退全文件扫描
            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long len = fs.Length;
                    if (len == 0) return null;
                    int tailBytes = (int)Math.Min(len, 262144L);
                    fs.Seek(len - tailBytes, SeekOrigin.Begin);
                    byte[] buf = new byte[tailBytes];
                    int read = fs.Read(buf, 0, tailBytes);
                    string chunk = Encoding.UTF8.GetString(buf, 0, read);
                    var lines = chunk.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = lines.Length - 1; i >= 0; i--)
                    {
                        string l = lines[i];
                        if (l.IndexOf("\"rate_limits\"", StringComparison.Ordinal) >= 0 &&
                            l.IndexOf("\"token_count\"", StringComparison.Ordinal) >= 0)
                            return l;
                    }
                    if (len <= tailBytes) return null;
                }
                string last = null;
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (line.IndexOf("\"rate_limits\"", StringComparison.Ordinal) >= 0 &&
                            line.IndexOf("\"token_count\"", StringComparison.Ordinal) >= 0)
                            last = line;
                    }
                }
                return last;
            }
            catch { return null; }
        }

        public static QuotaWindow QuotaWindowFromCached(double? used, string resetsAt)
        {
            if (!used.HasValue) return null;
            DateTime utc;
            bool hasReset = AccountMeta.TryGetResetUtc(resetsAt, out utc);
            double effectiveUsed = hasReset && utc <= DateTime.UtcNow ? 0.0 : used.Value;
            return new QuotaWindow
            {
                UsedPercent = Math.Max(0, Math.Min(100, effectiveUsed)),
                ResetsAt = hasReset ? utc.ToLocalTime() : DateTime.MinValue,
                HasResetTime = hasReset
            };
        }

        // 只从“按账号身份保存的服务端刷新缓存”(meta.json) 读取额度。
        // 不再扫描 ~/.codex/sessions：本地会话可能跨越切号继续写入，rate_limits 无法可靠归属到某个账号，
        // 之前会把旧账号的额度错显示/错缓存到刚切换的新账号上。
        public QuotaData LoadQuota(string activeAccountId)
        {
            var data = new QuotaData();
            if (string.IsNullOrEmpty(activeAccountId))
            {
                data.Message = "未登录";
                return data;
            }
            AccountMeta m = null;
            lock (_stateLock) { _metaByAccountId.TryGetValue(activeAccountId, out m); }
            if (m == null || (!m.Cached5hUsed.HasValue && !m.CachedWeekUsed.HasValue))
            {
                data.Message = "暂无本机额度记录，请点击「一键体检」刷新";
                return data;
            }
            data.FiveHour = QuotaWindowFromCached(m.Cached5hUsed, m.Cached5hResetsAt);
            data.Weekly = QuotaWindowFromCached(m.CachedWeekUsed, m.CachedWeekResetsAt);
            DateTime dt;
            if (DateTime.TryParseExact(m.CachedQuotaAt ?? "", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                data.UpdatedAt = dt;
            data.Message = m.CachedQuotaSource == "local_session"
                ? "来自官方客户端本地会话（零网络）"
                : "来自服务端刷新缓存（一键体检）";
            return data;
        }

        // 客户端在线时，把官方客户端本地会话里最新一次的用量事件同步到“当前官方登录账号”。
        // 仅在客户端进程确实运行、会话文件/事件都在近 15 分钟内时才采用，避免把旧会话/旧账号历史数据串给新账号。
        // 纯本地读取，不发任何网络请求，也不消耗额度/不刷新 Token。
        public bool SyncActiveQuotaFromClientSession()
        {
            try
            {
                if (!File.Exists(AuthPath) || !Directory.Exists(SessionsDir)) return false;
                var cur = ReadAuthInfo(AuthPath);
                if (cur == null || !cur.Valid || string.IsNullOrEmpty(cur.AccountId)) return false;
                if (IsAccountFrozen(cur.Email, cur.AccountId)) return false;
                FileInfo newest = null;
                try
                {
                    newest = new DirectoryInfo(SessionsDir).GetFiles("*.jsonl", SearchOption.AllDirectories)
                        .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
                }
                catch { return false; }
                if (newest == null) return false;
                if ((DateTime.UtcNow - newest.LastWriteTimeUtc).TotalMinutes > 15.0) return false;
                // 会话文件没有可靠的账号归属字段：至少要求它在当前 auth.json 最近一次写入之后
                // 仍有新事件，避免切换账号后把上一账号尚未过期的会话额度写入新账号。
                DateTime authWriteUtc;
                try { authWriteUtc = File.GetLastWriteTimeUtc(AuthPath); }
                catch { return false; }
                if (newest.LastWriteTimeUtc < authWriteUtc) return false;
                string liveKey;
                try
                {
                    liveKey = cur.IdentityKey + "|" + File.GetLastWriteTimeUtc(AuthPath).Ticks + "|" + newest.FullName + "|" +
                        newest.LastWriteTimeUtc.Ticks + "|" + newest.Length;
                }
                catch { liveKey = ""; }
                // 先比对会话文件变化；文件没变直接返回，避免每 10 秒重复枚举进程/解析日志。
                if (!string.IsNullOrEmpty(liveKey))
                {
                    lock (_liveQuotaGate)
                    {
                        if (liveKey == _lastLiveQuotaKey) return false;
                    }
                }
                if (GetRunningClients().Count == 0) return false;
                if (!string.IsNullOrEmpty(liveKey))
                {
                    lock (_liveQuotaGate) { _lastLiveQuotaKey = liveKey; }
                }
                string last = FindLastRateLimitLine(newest.FullName);
                if (last == null) return false;
                var rootObj = NewJson().Deserialize<Dictionary<string, object>>(last);
                var payload = GetChildDict(rootObj, "payload");
                var rl = GetChildDict(payload, "rate_limits");
                if (rl == null) return false;
                var data = new QuotaData();
                data.FiveHour = PickQuotaWindow(rl, 300, "primary");
                data.Weekly = PickQuotaWindow(rl, 10080, "secondary");
                if (data.FiveHour == null && data.Weekly == null) return false;
                object tsObj = DictVal(rootObj, "timestamp");
                DateTime dt;
                if (tsObj != null && DateTime.TryParse(tsObj.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dt))
                    data.UpdatedAt = dt.ToLocalTime();
                if (!data.UpdatedAt.HasValue || (DateTime.Now - data.UpdatedAt.Value).TotalMinutes > 15.0) return false;
                data.SourceFile = newest.Name;

                AccountMeta existing = null;
                string curIdentity = cur.IdentityKey;
                lock (_stateLock) { _metaByAccountId.TryGetValue(curIdentity, out existing); }
                DateTime cachedAt = DateTime.MinValue;
                bool hasCachedAt = existing != null;
                if (hasCachedAt)
                    hasCachedAt = DateTime.TryParseExact(existing.CachedQuotaAt ?? "",
                        "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out cachedAt);
                if (hasCachedAt && data.UpdatedAt.Value < cachedAt) return false;
                string old5 = existing != null && existing.Cached5hUsed.HasValue ? existing.Cached5hUsed.Value.ToString("0.0") + "|" + (existing.Cached5hResetsAt ?? "") : "";
                string oldW = existing != null && existing.CachedWeekUsed.HasValue ? existing.CachedWeekUsed.Value.ToString("0.0") + "|" + (existing.CachedWeekResetsAt ?? "") : "";
                string oldAt = existing != null ? (existing.CachedQuotaAt ?? "") : "";
                string oldSrc = existing != null ? (existing.CachedQuotaSource ?? "") : "";
                CacheQuotaForAccount(curIdentity, data);
                AccountMeta after = null;
                lock (_stateLock) { _metaByAccountId.TryGetValue(curIdentity, out after); }
                if (after == null) return false;
                string new5 = after.Cached5hUsed.HasValue ? after.Cached5hUsed.Value.ToString("0.0") + "|" + (after.Cached5hResetsAt ?? "") : "";
                string newW = after.CachedWeekUsed.HasValue ? after.CachedWeekUsed.Value.ToString("0.0") + "|" + (after.CachedWeekResetsAt ?? "") : "";
                return old5 != new5 || oldW != newW || oldAt != (after.CachedQuotaAt ?? "") || oldSrc != (after.CachedQuotaSource ?? "");
            }
            catch { return false; }
        }

        // ────────────────────────────── 客户端进程检测（低内存、零句柄泄漏） ──────────────────────────────

        static readonly int SelfPid = InitSelfPid();

        static int InitSelfPid()
        {
            try { using (var cur = Process.GetCurrentProcess()) return cur.Id; }
            catch { return -1; }
        }

        public static void StartDetached(string fileName, string arguments, bool useShellExecute)
        {
            var psi = new ProcessStartInfo(fileName, arguments ?? "") { UseShellExecute = useShellExecute };
            using (var p = Process.Start(psi)) { }
        }

        public static void StartDetached(ProcessStartInfo psi)
        {
            using (var p = Process.Start(psi)) { }
        }

        static bool IsHelperProcessName(string name)
        {
            return Regex.IsMatch(name ?? "", "(?i)sandbox|native-host|command-runner|extension-host|node_repl|codexpanel");
        }

        static bool IsCandidateClientName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.Equals("codex", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("chatgpt", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("chatgpt-desktop", StringComparison.OrdinalIgnoreCase);
        }

        // CodexPanel 自己的测智/指纹 helper 会启动 codex.exe exec（CODEX_HOME 在 fp_tmp 临时目录）。
        // 它不是官方客户端：不能计入“客户端运行中”，也不能被“关闭 Codex/GPT 进程”误杀。
        static bool IsCodexPanelOwnedCodexProcess(int pid, string processName)
        {
            if (!string.Equals(processName, "codex", StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT CommandLine,ParentProcessId FROM Win32_Process WHERE ProcessId=" + pid))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        try
                        {
                            string cmd = Convert.ToString(mo["CommandLine"] ?? "");
                            if (cmd.IndexOf("CodexPanel\\fp_tmp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                cmd.IndexOf("CodexPanel/fp_tmp", StringComparison.OrdinalIgnoreCase) >= 0)
                                return true;
                            uint ppid;
                            if (uint.TryParse(Convert.ToString(mo["ParentProcessId"] ?? ""), out ppid) && ppid > 0)
                            {
                                using (var ps = new ManagementObjectSearcher(
                                    "SELECT Name,CommandLine FROM Win32_Process WHERE ProcessId=" + ppid))
                                {
                                    foreach (ManagementObject po in ps.Get())
                                    {
                                        try
                                        {
                                            string pn = Convert.ToString(po["Name"] ?? "");
                                            string pc = Convert.ToString(po["CommandLine"] ?? "");
                                            if ((pn.Equals("python.exe", StringComparison.OrdinalIgnoreCase) ||
                                                 pn.Equals("pythonw.exe", StringComparison.OrdinalIgnoreCase)) &&
                                                pc.IndexOf("codexpanel_helper.py", StringComparison.OrdinalIgnoreCase) >= 0)
                                                return true;
                                        }
                                        finally { po.Dispose(); }
                                    }
                                }
                            }
                        }
                        finally { mo.Dispose(); }
                    }
                }
            }
            catch { }
            return false;
        }

        public List<ClientProcessInfo> GetRunningClients()
        {
            var list = new List<ClientProcessInfo>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == SelfPid) continue;
                    string name = p.ProcessName;
                    // 先按进程名 O(1) 过滤，避免对系统 200+ 无关进程打开 MainModule 导致内存与句柄暴涨
                    if (!IsCandidateClientName(name) || IsHelperProcessName(name)) continue;
                    if (IsCodexPanelOwnedCodexProcess(p.Id, name)) continue;

                    string path = null;
                    try { path = p.MainModule.FileName; } catch { }

                    bool hit = name.Equals("codex", StringComparison.OrdinalIgnoreCase);
                    if (!hit && !string.IsNullOrEmpty(path) &&
                        (path.IndexOf(@"\WindowsApps\OpenAI.Codex", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         path.IndexOf(@"\OpenAI\Codex\", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        hit = true;
                    }
                    if (!hit && (name.Equals("chatgpt-desktop", StringComparison.OrdinalIgnoreCase) ||
                                 (name.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(path))))
                    {
                        try
                        {
                            string title = p.MainWindowTitle ?? "";
                            if (title.IndexOf("Codex", StringComparison.OrdinalIgnoreCase) >= 0) hit = true;
                        }
                        catch { }
                    }
                    if (hit) list.Add(new ClientProcessInfo { Pid = p.Id, Name = name, Path = path ?? "" });
                }
                catch { }
                finally { p.Dispose(); }
            }
            list.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        // ────────────────────────────── 无缝重启与立即登录 Codex ──────────────────────────────

        public string FindCodexDesktopTarget(out string displayLabel)
        {
            displayLabel = "";
            if (!string.IsNullOrWhiteSpace(Settings.CustomCodexDesktopExe))
            {
                string custom = Settings.CustomCodexDesktopExe.Trim();
                if (custom.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || File.Exists(custom))
                {
                    displayLabel = custom;
                    return custom;
                }
            }

            // 1) 快速扫描 Windows Store / MSIX 包目录（OpenAI.Codex_*，排除 PrimaryRuntime）
            try
            {
                string pkgs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
                if (Directory.Exists(pkgs))
                {
                    foreach (var dir in Directory.GetDirectories(pkgs, "OpenAI.Codex_*"))
                    {
                        string family = Path.GetFileName(dir);
                        if (family.IndexOf("PrimaryRuntime", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        displayLabel = "MSIX: " + family + "!App";
                        return @"shell:AppsFolder\" + family + "!App";
                    }
                }
            }
            catch { }

            // 2) 注册表 AppModel Families 回退
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Families"))
                {
                    if (key != null)
                    {
                        foreach (var sub in key.GetSubKeyNames())
                        {
                            if (sub.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) &&
                                sub.IndexOf("PrimaryRuntime", StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                displayLabel = "MSIX: " + sub + "!App";
                                return @"shell:AppsFolder\" + sub + "!App";
                            }
                        }
                    }
                }
            }
            catch { }

            // 3) 独立 exe 安装路径回退
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (var rel in new[] { @"Programs\Codex\Codex.exe", @"OpenAI\Codex\Codex.exe", @"OpenAI\Codex\ChatGPT.exe" })
            {
                string full = Path.Combine(localApp, rel);
                if (File.Exists(full))
                {
                    displayLabel = full;
                    return full;
                }
            }
            return null;
        }

        static bool IsBrowserProcessName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("msedge", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("firefox", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("brave", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("opera", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("vivaldi", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("arc", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("iexplore", StringComparison.OrdinalIgnoreCase);
        }

        // 获取全部本地 Codex 与 ChatGPT 桌面端/CLI 进程（严格排除 Chrome/Edge 等浏览器与 CodexPanel 自身）
        public List<ClientProcessInfo> GetRunningLocalCodexAndGptClients()
        {
            var list = new List<ClientProcessInfo>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == SelfPid) continue;
                    string name = p.ProcessName ?? "";
                    if (IsBrowserProcessName(name) || name.IndexOf("codexpanel", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (!IsCandidateClientName(name)) continue;
                    if (IsCodexPanelOwnedCodexProcess(p.Id, name)) continue;

                    string path = null;
                    try { path = p.MainModule.FileName; } catch { }
                    bool hit = name.Equals("codex", StringComparison.OrdinalIgnoreCase) ||
                               name.Equals("chatgpt", StringComparison.OrdinalIgnoreCase) ||
                               name.Equals("chatgpt-desktop", StringComparison.OrdinalIgnoreCase);
                    if (!hit && !string.IsNullOrEmpty(path) &&
                        (path.IndexOf(@"\WindowsApps\OpenAI.Codex", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         path.IndexOf(@"\WindowsApps\OpenAI.ChatGPT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         path.IndexOf(@"\OpenAI\Codex\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         path.IndexOf(@"\OpenAI\ChatGPT\", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        hit = true;
                    }
                    if (hit) list.Add(new ClientProcessInfo { Pid = p.Id, Name = name, Path = path ?? "" });
                }
                catch { }
                finally { p.Dispose(); }
            }
            list.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        // 一键关闭本机全部 Codex / ChatGPT 桌面端与 CLI 进程（不动任何浏览器）
        public bool CloseAllLocalCodexAndGptGracefully(int waitMs, out int closedCount)
        {
            closedCount = 0;
            var clients = GetRunningLocalCodexAndGptClients();
            if (clients.Count == 0) return true;

            var pids = new HashSet<int>();
            foreach (var c in clients) pids.Add(c.Pid);

            foreach (int pid in pids)
            {
                try
                {
                    using (var p = Process.GetProcessById(pid))
                    {
                        if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                            p.CloseMainWindow();
                    }
                }
                catch { }
            }

            int waited = 0;
            while (waited < waitMs)
            {
                if (GetRunningLocalCodexAndGptClients().Count == 0) break;
                Thread.Sleep(150);
                waited += 150;
            }

            var remaining = GetRunningLocalCodexAndGptClients();
            foreach (var c in remaining)
            {
                try
                {
                    using (var p = Process.GetProcessById(c.Pid))
                    {
                        if (!p.HasExited)
                        {
                            p.Kill();
                            p.WaitForExit(1500);
                        }
                    }
                }
                catch { }
            }

            Thread.Sleep(350);
            closedCount = pids.Count;
            return GetRunningLocalCodexAndGptClients().Count == 0;
        }

        // 先优雅关闭主窗口（让 Codex 刷盘 SQLite 与 auth.json），超时后再结束残留进程并等待锁释放
        public bool CloseRunningClientsGracefully(int waitMs, out int closedCount)
        {
            closedCount = 0;
            var clients = GetRunningClients();
            if (clients.Count == 0) return true;

            var pids = new HashSet<int>();
            foreach (var c in clients) pids.Add(c.Pid);

            // 第一阶段：向带窗口的 GUI 进程发送 WM_CLOSE 优雅退出
            foreach (int pid in pids)
            {
                try
                {
                    using (var p = Process.GetProcessById(pid))
                    {
                        if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                            p.CloseMainWindow();
                    }
                }
                catch { }
            }

            // 轮询等待退出
            int waited = 0;
            while (waited < waitMs)
            {
                if (GetRunningClients().Count == 0) break;
                Thread.Sleep(150);
                waited += 150;
            }

            // 第二阶段：结束仍残留的 Codex 客户端进程（不碰 sandbox 服务与主面板）
            var remaining = GetRunningClients();
            foreach (var c in remaining)
            {
                try
                {
                    using (var p = Process.GetProcessById(c.Pid))
                    {
                        if (!p.HasExited)
                        {
                            p.Kill();
                            p.WaitForExit(1500);
                        }
                    }
                }
                catch { }
            }

            // 等待 auth.json / auth.json.lock 文件句柄彻底释放
            Thread.Sleep(450);
            closedCount = pids.Count;
            return GetRunningClients().Count == 0;
        }

        public bool LaunchCodexClient(string mode, out string message)
        {
            string m = (mode ?? Settings.LaunchTargetMode ?? "desktop").Trim().ToLowerInvariant();
            if (m == "none") { message = ""; return true; }

            bool wantDesktop = (m == "desktop" || m == "both");
            bool wantCli = (m == "cli" || m == "both");
            var launched = new List<string>();
            var errors = new List<string>();

            if (wantDesktop)
            {
                string disp;
                string target = FindCodexDesktopTarget(out disp);
                if (!string.IsNullOrEmpty(target))
                {
                    try
                    {
                        if (target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                        {
                            StartDetached("explorer.exe", target, true);
                        }
                        else
                        {
                            StartDetached(target, "", true);
                        }
                        launched.Add("Codex 桌面应用");
                    }
                    catch (Exception ex) { errors.Add("桌面端启动失败：" + ex.Message); }
                }
                else if (m == "desktop")
                {
                    // 未装桌面端时自动回退尝试启动 CLI
                    wantCli = true;
                }
                else errors.Add("未检测到 Codex 桌面应用");
            }

            if (wantCli)
            {
                string cli = FindCodexExe();
                if (!string.IsNullOrEmpty(cli))
                {
                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = cli,
                            UseShellExecute = false,
                            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                        };
                        psi.EnvironmentVariables["CODEX_HOME"] = CodexHome;
                        StartDetached(psi);
                        launched.Add("Codex CLI");
                    }
                    catch (Exception ex) { errors.Add("CLI 启动失败：" + ex.Message); }
                }
                else errors.Add("未找到 codex.exe");
            }

            if (launched.Count > 0)
            {
                message = "已启动 " + string.Join(" + ", launched.ToArray());
                return true;
            }
            message = errors.Count > 0 ? string.Join("；", errors.ToArray()) : "未找到可启动的 Codex 客户端";
            return false;
        }

        // ────────────────────────────── 独立 CLI 实例管理 ──────────────────────────────

        public string FindCodexExe()
        {
            if (!string.IsNullOrEmpty(Settings.CustomCodexExe) && File.Exists(Settings.CustomCodexExe))
                return Settings.CustomCodexExe;
            var env = Environment.GetEnvironmentVariable("CODEX_EXE");
            if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(';'))
            {
                try
                {
                    var d = dir.Trim().Trim('"');
                    if (d.Length == 0) continue;
                    var c = Path.Combine(d, "codex.exe");
                    if (File.Exists(c)) return c;
                }
                catch { }
            }
            var bundled = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"OpenAI\Codex\bin\codex.exe");
            if (File.Exists(bundled)) return bundled;
            return null;
        }

        static long DirSizeSafe(string dir)
        {
            long sum = 0;
            try
            {
                // 枚举时已取得文件大小，无需为每个路径重新查询文件系统。
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    try { sum += f.Length; } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return sum;
        }

        string[] InstanceDirectories()
        {
            try { return Directory.GetDirectories(InstDir); }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }

        public int CountInstances()
        {
            return InstanceDirectories().Length;
        }

        public List<InstanceInfo> ListInstances()
        {
            var list = new List<InstanceInfo>();
            foreach (var dir in InstanceDirectories())
            {
                string label = Path.GetFileName(dir);
                var di = new DirectoryInfo(dir);
                var instAuth = Path.Combine(dir, "auth.json");
                var snapPath = Path.Combine(AccDir, label + ".json");
                var item = new InstanceInfo
                {
                    Label = label,
                    DirectoryPath = dir,
                    HasAuth = File.Exists(instAuth),
                    SnapshotExists = File.Exists(snapPath),
                    SizeBytes = DirSizeSafe(dir),
                    LastModified = di.LastWriteTime
                };
                if (item.HasAuth)
                {
                    var info = ReadAuthInfo(instAuth);
                    item.Email = info.Email ?? "—";
                    item.Plan = !string.IsNullOrEmpty(info.Plan) ? info.Plan.ToUpperInvariant() : "—";
                    item.AccountId = info.AccountId ?? "";
                    if (item.SnapshotExists)
                    {
                        var snap = ReadAuthInfo(snapPath);
                        item.InSync = AuthInfo.SameIdentity(snap, info);
                    }
                }
                else
                {
                    item.Email = "（无 auth.json）";
                    item.Plan = "—";
                }
                list.Add(item);
            }
            list.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        public bool SyncInstanceFromSnapshot(string label, out string message)
        {
            if (IsReservedLabel(label)) { message = "请先将存档改为有效的实例名称"; return false; }
            string snapPath = Path.Combine(AccDir, label + ".json");
            if (!File.Exists(snapPath)) { message = "存档不存在：" + label; return false; }
            var snap = ReadAuthInfo(snapPath);
            if (!snap.Valid) { message = "存档不完整：" + (snap.Error ?? "未知"); return false; }
            if (IsAccountFrozen(snap.Email, snap.AccountId)) { message = "账号处于回收站静置状态，请先还原后再同步实例"; return false; }
            string homeDir = Path.Combine(InstDir, label);
            if ((Directory.Exists(InstDir) && IsReparsePoint(InstDir)) || (Directory.Exists(homeDir) && IsReparsePoint(homeDir)))
            { message = "实例目录是重解析点，已拒绝写入"; return false; }
            try
            {
                string instAuth = Path.Combine(homeDir, "auth.json");
                if (File.Exists(instAuth))
                {
                    var inst = ReadAuthInfo(instAuth);
                    if (!string.IsNullOrEmpty(inst.AccountId) && !AuthInfo.SameIdentity(inst, snap))
                    {
                        message = "实例目录中的登录身份与存档「" + label + "」不一致，已取消同步；请先重命名或删除该实例";
                        return false;
                    }
                }
                Directory.CreateDirectory(homeDir);
                AtomicCopy(snapPath, instAuth);
                EnsureInstanceConfig(homeDir);
                message = "已将存档「" + label + "」同步到独立实例目录";
                return true;
            }
            catch (Exception ex) { message = "同步实例失败：" + ex.Message; return false; }
        }

        void EnsureInstanceConfig(string homeDir)
        {
            string instCfg = Path.Combine(homeDir, "config.toml");
            if (!File.Exists(instCfg) && File.Exists(ConfigPath))
            {
                var text = File.ReadAllText(ConfigPath, Encoding.UTF8);
                text = Regex.Replace(text, "(?m)^(\\s*CODEX_HOME\\s*=\\s*)'[^']*'",
                    m => m.Groups[1].Value + "'" + homeDir + "'");
                File.WriteAllText(instCfg, text, new UTF8Encoding(false));
            }
        }

        public bool LaunchInstance(IWin32Window owner, string label, out string message)
        {
            if (IsReservedLabel(label)) { message = "请先将存档改为有效的实例名称"; return false; }
            string snapPath = Path.Combine(AccDir, label + ".json");
            if (!File.Exists(snapPath)) { message = "存档不存在：" + label; return false; }
            var snap = ReadAuthInfo(snapPath);
            if (!snap.Valid) { message = "存档「" + label + "」不完整，无法启动"; return false; }
            if (IsAccountFrozen(snap.Email, snap.AccountId)) { message = "账号「" + label + "」处于回收站静置状态，已禁止启动独立实例；请先还原"; return false; }

            string exe = FindCodexExe();
            if (string.IsNullOrEmpty(exe))
            {
                message = "找不到 codex.exe，请在「设置」中指定 Codex CLI 路径或设置环境变量 CODEX_EXE";
                return false;
            }

            string homeDir = Path.Combine(InstDir, label);
            if ((Directory.Exists(InstDir) && IsReparsePoint(InstDir)) || (Directory.Exists(homeDir) && IsReparsePoint(homeDir)))
            { message = "实例目录是重解析点，已拒绝启动"; return false; }
            try
            {
                Directory.CreateDirectory(homeDir);
                string instAuth = Path.Combine(homeDir, "auth.json");
                if (File.Exists(instAuth))
                {
                    var inst = ReadAuthInfo(instAuth);
                    if (AuthInfo.SameIdentity(inst, snap))
                        AtomicCopy(instAuth, snapPath);
                    else if (!string.IsNullOrEmpty(inst.AccountId))
                    {
                        message = "实例目录中的登录身份与存档「" + label + "」不一致，已中止启动";
                        return false;
                    }
                    else AtomicCopy(snapPath, instAuth);
                }
                else AtomicCopy(snapPath, instAuth);
                EnsureInstanceConfig(homeDir);
            }
            catch (Exception ex) { message = "准备独立实例失败：" + ex.Message; return false; }

            if (File.Exists(AuthPath))
            {
                var cur = ReadAuthInfo(AuthPath);
                if (AuthInfo.SameIdentity(cur, snap))
                {
                    var ans = MessageBox.Show(owner,
                        "「" + label + "」也是当前默认环境登录的账号。\n" +
                        "同时在两处运行同一账号可能触发 token 刷新竞争。\n\n仍要启动独立 CLI 实例吗？",
                        "同一账号已在默认环境使用", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                    if (ans != DialogResult.Yes) { message = "已取消启动独立实例"; return false; }
                }
            }

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                WorkingDirectory = Environment.CurrentDirectory
            };
            psi.EnvironmentVariables["CODEX_HOME"] = homeDir;
            StartDetached(psi);
            message = "已启动独立 CLI 实例「" + label + "」";
            return true;
        }

        public bool DeleteInstance(string label, out string message)
        {
            if (IsReservedLabel(label)) { message = "实例目录名称无效，已取消删除"; return false; }
            string dir = Path.Combine(InstDir, label);
            if (!Directory.Exists(dir)) { message = "实例目录不存在"; return false; }
            try
            {
                Directory.Delete(dir, true);
                message = "已删除独立实例「" + label + "」（不影响账号存档）";
                return true;
            }
            catch (Exception ex) { message = "删除独立实例失败：" + ex.Message; return false; }
        }

        // ────────────────────────────── Python 协议助手定位与环境检测 ──────────────────────────────

        public string FindHelperScript()
        {
            string env = Environment.GetEnvironmentVariable("CODEXPANEL_HELPER");
            if (!string.IsNullOrEmpty(env))
            {
                if (File.Exists(env)) return env;
                string p0 = Path.Combine(env, "codexpanel_helper.py");
                if (File.Exists(p0)) return p0;
            }
            string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "helper", "codexpanel_helper.py");
            if (File.Exists(p)) return p;
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                if (!string.IsNullOrEmpty(exeDir))
                {
                    p = Path.Combine(exeDir, "helper", "codexpanel_helper.py");
                    if (File.Exists(p)) return p;
                }
            }
            catch { }
            return null;
        }

        static bool IsWindowsStorePythonStub(string exePath)
        {
            if (string.IsNullOrEmpty(exePath)) return false;
            try
            {
                if (exePath.IndexOf(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase) < 0) return false;
                var fi = new FileInfo(exePath);
                return !fi.Exists || fi.Length == 0;
            }
            catch { return false; }
        }

        static string ResolveRealPathExecutable(string exeName)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var rawDir in pathEnv.Split(';'))
            {
                string dir = (rawDir ?? "").Trim().Trim('"');
                if (dir.Length == 0) continue;
                try
                {
                    string full = Path.Combine(dir, exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exeName : (exeName + ".exe"));
                    if (File.Exists(full) && !IsWindowsStorePythonStub(full)) return full;
                }
                catch { }
            }
            return null;
        }

        static IEnumerable<string> ScanStandardWindowsPythons()
        {
            var found = new List<string>();
            var roots = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Python"),
                @"C:\Program Files",
                @"C:\"
            };
            foreach (var r in roots)
            {
                try
                {
                    if (!Directory.Exists(r)) continue;
                    var dirs = Directory.GetDirectories(r, "Python3*");
                    Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                    Array.Reverse(dirs); // 优先最新 Python 3.x
                    foreach (var d in dirs)
                    {
                        string exe = Path.Combine(d, "python.exe");
                        if (File.Exists(exe) && !IsWindowsStorePythonStub(exe)) found.Add(exe);
                    }
                }
                catch { }
            }
            return found;
        }

        public Process StartPythonHelper(string script, out string error)
        {
            error = "";
            var candidates = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string, string> addCand = delegate(string exe, string argPrefix)
            {
                if (string.IsNullOrEmpty(exe)) return;
                string key = exe + "|" + (argPrefix ?? "");
                if (seen.Add(key)) candidates.Add(new KeyValuePair<string, string>(exe, argPrefix ?? ""));
            };

            if (!string.IsNullOrEmpty(Settings.CustomPythonExe) && File.Exists(Settings.CustomPythonExe))
                addCand(Settings.CustomPythonExe, "");
            string env = Environment.GetEnvironmentVariable("CODEXPANEL_PYTHON");
            if (!string.IsNullOrEmpty(env) && File.Exists(env))
                addCand(env, "");

            // 优先在 PATH 中定位真正的 python.exe（自动跳过 Windows Store 0 字节占位别名）
            string pathPy = ResolveRealPathExecutable("python.exe");
            if (!string.IsNullOrEmpty(pathPy)) addCand(pathPy, "");
            string pathPy3 = ResolveRealPathExecutable("python3.exe");
            if (!string.IsNullOrEmpty(pathPy3)) addCand(pathPy3, "");
            string pyLauncher = ResolveRealPathExecutable("py.exe");
            if (!string.IsNullOrEmpty(pyLauncher)) addCand(pyLauncher, "-3");

            foreach (var std in ScanStandardWindowsPythons()) addCand(std, "");

            // 兜底：交由系统解析
            addCand("python", "");
            addCand("py", "-3");
            addCand("python3", "");

            foreach (var c in candidates)
            {
                try
                {
                    string prefix = c.Value.Length > 0 ? (c.Value + " ") : "";
                    var psi = new ProcessStartInfo
                    {
                        FileName = c.Key,
                        Arguments = prefix + "-B -u \"" + script + "\"",
                        WorkingDirectory = Path.GetDirectoryName(script),
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = new UTF8Encoding(false),
                        StandardErrorEncoding = new UTF8Encoding(false)
                    };
                    // helper 的工作目录是脚本目录。显式传递面板实际使用的绝对路径，
                    // 让只设置 CODEX_HOME 或使用相对路径的面板共用同一份静置清单和缓存。
                    psi.EnvironmentVariables["CODEXPANEL_DATA_DIR"] = Path.GetFullPath(DataDir);
                    // 强制 UTF-8 与禁写 .pyc，兼容中文用户名/GBK 终端与只读安装目录
                    try
                    {
                        psi.EnvironmentVariables["PYTHONUTF8"] = "1";
                        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                        psi.EnvironmentVariables["PYTHONDONTWRITEBYTECODE"] = "1";
                    }
                    catch { }
                    var p = Process.Start(psi);
                    if (p != null) return p;
                }
                catch (Exception ex) { error = ex.Message; }
            }
            return null;
        }

        static void KillPidTree(int pid)
        {
            if (pid <= 0) return;
            try
            {
                using (var tk = Process.Start(new ProcessStartInfo
                {
                    FileName = "taskkill.exe",
                    Arguments = "/PID " + pid + " /T /F",
                    UseShellExecute = false,
                    CreateNoWindow = true
                }))
                {
                    if (tk != null) tk.WaitForExit(3000);
                }
            }
            catch { }
        }

        static void KillChildProcessesByParentPid(int parentPid)
        {
            if (parentPid <= 0) return;
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT ProcessId FROM Win32_Process WHERE ParentProcessId=" + parentPid))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        try
                        {
                            int childPid = Convert.ToInt32(mo["ProcessId"] ?? 0);
                            if (childPid > 0) KillPidTree(childPid);
                        }
                        finally { mo.Dispose(); }
                    }
                }
            }
            catch { }
        }

        public static void KillProcessTree(Process proc)
        {
            if (proc == null) return;
            int pid = 0;
            try { pid = proc.Id; } catch { }
            bool exited = false;
            try { exited = proc.HasExited; } catch { }
            if (!exited)
            {
                KillPidTree(pid);
                try { if (!proc.HasExited) proc.Kill(); } catch { }
            }
            // 父进程先退出时，后代仍可能持有重定向管道；按 ParentProcessId 清理残余子进程。
            KillChildProcessesByParentPid(pid);
        }

        // 仅用于无持久化副作用的短时检测。持续排空两条管道，限制保留的诊断文本。
        static async Task<string> ReadDiagnosticStream(StreamReader reader, int limit)
        {
            var output = new StringBuilder();
            var buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                output.Append(buffer, 0, Math.Min(count, limit - output.Length));
            return output.ToString();
        }

        static async Task SendDiagnosticRequest(StreamWriter input, string request)
        {
            using (input)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(request);
                await input.BaseStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            }
        }

        internal static string ReadDiagnosticResponse(Process proc, string request, int timeoutMs, out string stderr)
        {
            var timer = Stopwatch.StartNew();
            try
            {
                var output = ReadDiagnosticStream(proc.StandardOutput, 65536);
                var error = ReadDiagnosticStream(proc.StandardError, 2048);
                var input = SendDiagnosticRequest(proc.StandardInput, request);
                var io = Task.WhenAll(output, error, input);
                // 超时释放管道时异步任务仍可能返回 IOException。
                io.ContinueWith(t => t.Exception.Handle(ex => true), TaskContinuationOptions.OnlyOnFaulted);
                if (!proc.WaitForExit(Math.Max(0, timeoutMs - (int)timer.ElapsedMilliseconds)) ||
                    !io.Wait(Math.Max(0, timeoutMs - (int)timer.ElapsedMilliseconds)))
                    throw new TimeoutException("Python 助手检测超时，请检查解释器和依赖后重试");
                stderr = error.Result;
                return output.Result;
            }
            catch
            {
                KillProcessTree(proc);
                throw;
            }
        }

        public PythonEnvInfo CheckPythonEnv()
        {
            var res = new PythonEnvInfo { Checked = true };
            string script = FindHelperScript();
            res.HelperPath = script ?? "";
            if (string.IsNullOrEmpty(script))
            {
                res.Error = "未找到 helper\\codexpanel_helper.py";
                return res;
            }
            string startErr;
            var proc = StartPythonHelper(script, out startErr);
            if (proc == null)
            {
                res.Error = "未找到可用的 Python：" + startErr;
                return res;
            }
            try
            {
                using (proc)
                {
                    string stderr;
                    string output = ReadDiagnosticResponse(proc, "{\"op\":\"check_env\"}", 10000, out stderr);

                    foreach (var line in (output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        try
                        {
                            var d = DeserializeDict(line);
                            if (d != null && Str(d, "type") == "env")
                            {
                                res.Ready = BoolVal(d, "ok", false);
                                res.PythonVersion = Str(d, "python_version") ?? "";
                                res.PythonExe = Str(d, "python_exe") ?? "";
                                res.CurlCffiVersion = Str(d, "curl_cffi") ?? "";
                                res.PyOtpVersion = Str(d, "pyotp") ?? "";
                                res.Error = Str(d, "error") ?? "";
                                return res;
                            }
                        }
                        catch { }
                    }
                    res.Error = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : "未收到环境检测输出";
                }
            }
            catch (Exception ex)
            {
                res.Error = ex.Message;
            }
            return res;
        }

        // ────────────────────────────── 环境自检（Doctor） ──────────────────────────────

        public List<string> FindCockpitLeftovers()
        {
            var leftovers = new List<string>();
            try
            {
                if (!Directory.Exists(CodexHome)) return leftovers;
                foreach (var f in Directory.GetFiles(CodexHome))
                {
                    string n = Path.GetFileName(f);
                    if (n.StartsWith(".cockpit", StringComparison.OrdinalIgnoreCase) ||
                        n.StartsWith("cockpit-", StringComparison.OrdinalIgnoreCase))
                        leftovers.Add(n);
                }
            }
            catch { }
            return leftovers;
        }

        public int CleanCockpitLeftovers()
        {
            int n = 0;
            foreach (var name in FindCockpitLeftovers())
            {
                try { File.Delete(Path.Combine(CodexHome, name)); n++; } catch { }
            }
            return n;
        }

        public List<DoctorItem> RunDoctorChecks(PythonEnvInfo pyEnv)
        {
            return RunDoctorChecks(pyEnv, null, null);
        }

        public List<DoctorItem> RunDoctorChecks(PythonEnvInfo pyEnv, List<AccountSnapshot> cachedSnaps, List<ClientProcessInfo> cachedRunning)
        {
            var items = new List<DoctorItem>();

            // 1. 当前登录态
            var cur = GetCurrentAuth();
            if (cur != null && cur.Valid)
            {
                string exp = cur.ExpiresAt.HasValue ? cur.ExpiresAt.Value.ToString("yyyy-MM-dd HH:mm") : "未知";
                bool expired = cur.ExpiresAt.HasValue && cur.ExpiresAt.Value < DateTime.Now;
                items.Add(new DoctorItem
                {
                    Category = "登录态",
                    Title = expired ? "当前登录 Token 已过期" : "当前登录态有效",
                    Severity = expired ? CheckSeverity.Warn : CheckSeverity.Ok,
                    Detail = (cur.Email ?? "（无邮箱）") + "  ·  套餐 " + (cur.Plan ?? "—").ToUpperInvariant() + "  ·  到期 " + exp
                });
            }
            else
            {
                items.Add(new DoctorItem
                {
                    Category = "登录态",
                    Title = "未检测到有效 auth.json",
                    Severity = CheckSeverity.Warn,
                    Detail = cur != null && cur.Error != null ? cur.Error : "请先在官方 Codex 客户端登录一个账号"
                });
            }

            // 2. Codex 客户端进程
            var running = cachedRunning ?? GetRunningClients();
            if (running.Count > 0)
            {
                items.Add(new DoctorItem
                {
                    Category = "进程状态",
                    Title = "检测到 " + running.Count + " 个 Codex 客户端正在运行",
                    Severity = CheckSeverity.Warn,
                    Detail = string.Join("，", running.Select(r => r.Display).ToArray()) + "（切换账号前建议完全退出）",
                    ActionLabel = "优雅关闭",
                    ActionTag = "close_clients"
                });
            }
            else
            {
                items.Add(new DoctorItem
                {
                    Category = "进程状态",
                    Title = "无运行中的 Codex 客户端",
                    Severity = CheckSeverity.Ok,
                    Detail = "当前可安全执行账号切换与回滚操作"
                });
            }

            // 3. config.toml 检查
            if (File.Exists(ConfigPath))
            {
                try
                {
                    string cfg = File.ReadAllText(ConfigPath, Encoding.UTF8);
                    var bad = new List<string>();
                    var info = new List<string>();
                    foreach (Match m in Regex.Matches(cfg, "(?mi)^\\s*(base_url|wire_api|model_provider|model)\\s*=\\s*\"([^\"]+)\""))
                    {
                        string k = m.Groups[1].Value, v = m.Groups[2].Value;
                        if (k == "base_url" && Regex.IsMatch(v, "(?i)(localhost|127\\.0\\.0\\.1|::1)")) bad.Add("base_url=" + v);
                        else if (k == "model_provider" || k == "model" || k == "wire_api") info.Add(k + "=" + v);
                    }
                    if (bad.Count > 0)
                    {
                        items.Add(new DoctorItem
                        {
                            Category = "配置检查",
                            Title = "config.toml 存在本地代理网关指向",
                            Severity = CheckSeverity.Error,
                            Detail = string.Join("；", bad.ToArray()) + "（可能曾被反代工具改写，建议恢复官方直连）",
                            ActionLabel = "安全恢复直连",
                            ActionTag = "clean_hijack"
                        });
                    }
                    else
                    {
                        items.Add(new DoctorItem
                        {
                            Category = "配置检查",
                            Title = "config.toml 未见本地 base_url 改写",
                            Severity = CheckSeverity.Ok,
                            Detail = info.Count > 0 ? string.Join("  ·  ", info.ToArray()) : "配置干净，本工具不修改 provider / base_url"
                        });
                    }
                }
                catch (Exception ex)
                {
                    items.Add(new DoctorItem { Category = "配置检查", Title = "config.toml 读取失败", Severity = CheckSeverity.Error, Detail = ex.Message });
                }
            }
            else
            {
                items.Add(new DoctorItem { Category = "配置检查", Title = "尚未生成 config.toml", Severity = CheckSeverity.Info, Detail = "路径：" + ConfigPath });
            }

            // 4. Cockpit 残留
            var leftovers = FindCockpitLeftovers();
            if (leftovers.Count > 0)
            {
                items.Add(new DoctorItem
                {
                    Category = "环境清洁",
                    Title = "发现 " + leftovers.Count + " 个 Cockpit 残留文件",
                    Severity = CheckSeverity.Warn,
                    Detail = string.Join("，", leftovers.ToArray()),
                    ActionLabel = "清理残留",
                    ActionTag = "clean_cockpit"
                });
            }
            else
            {
                items.Add(new DoctorItem
                {
                    Category = "环境清洁",
                    Title = "无 Cockpit 残留文件",
                    Severity = CheckSeverity.Ok,
                    Detail = "目录 " + CodexHome + " 整洁",
                    ActionLabel = "打开 .codex",
                    ActionTag = "open_home"
                });
            }

            // 5. 账号存档健康度（区分「完整可切号」「仅 AT 号池」与真正损坏/过期/重复）
            AuthInfo dummy;
            var snaps = cachedSnaps ?? LoadSnapshots(out dummy);
            int fullCnt = snaps.Count(a => a.Info != null && a.Info.Valid);
            int atOnlyCnt = snaps.Count(a => a.Info != null && !a.Info.Valid &&
                (a.Info.AuthMode == "access_token_only" || (!a.Info.HasRefresh && !string.IsNullOrEmpty(a.Info.AccountId))));
            int brokenCnt = snaps.Count - fullCnt - atOnlyCnt;
            int expiredCnt = snaps.Count(a => a.EffectiveStatusCode == "auth_expired" && a.Info != null && a.Info.Valid);
            int dupCnt = snaps.Count(a => a.Warnings.Contains("重复身份"));
            if (brokenCnt > 0 || expiredCnt > 0 || dupCnt > 0)
            {
                var desc = new List<string> { "共 " + snaps.Count + " 个（可切号 " + fullCnt + (atOnlyCnt > 0 ? " · 仅 AT " + atOnlyCnt : "") + "）" };
                if (brokenCnt > 0) desc.Add("损坏/缺字段 " + brokenCnt);
                if (expiredCnt > 0) desc.Add("授权过期 " + expiredCnt + "（可在账号总览点「重新授权」）");
                if (dupCnt > 0) desc.Add("重复身份 " + dupCnt);
                items.Add(new DoctorItem
                {
                    Category = "存档健康",
                    Title = "部分账号存档存在告警",
                    Severity = CheckSeverity.Warn,
                    Detail = string.Join(" · ", desc.ToArray()),
                    ActionLabel = "打开存档目录",
                    ActionTag = "open_accs"
                });
            }
            else
            {
                items.Add(new DoctorItem
                {
                    Category = "存档健康",
                    Title = atOnlyCnt > 0
                        ? ("账号存档正常（可切号 " + fullCnt + " · 仅 AT " + atOnlyCnt + "）")
                        : ("全部 " + snaps.Count + " 个账号存档正常"),
                    Severity = CheckSeverity.Ok,
                    Detail = atOnlyCnt > 0
                        ? ("数据目录 " + DataDir + " 正常；仅 AT 记录用于号池查看与导出，不参与切号")
                        : ("数据目录 " + DataDir + " 正常，未发现损坏、重复身份或已过期 Token"),
                    ActionLabel = "打开存档目录",
                    ActionTag = "open_accs"
                });
            }

            // 6. Codex 桌面应用与 CLI
            string desktopDisp;
            string desktopTarget = FindCodexDesktopTarget(out desktopDisp);
            string codexExe = FindCodexExe();
            items.Add(new DoctorItem
            {
                Category = "客户端启动",
                Title = !string.IsNullOrEmpty(desktopTarget) ? "已定位 Codex 桌面应用（支持一键无缝切号登录）" : "未检测到 Codex 桌面应用",
                Severity = !string.IsNullOrEmpty(desktopTarget) ? CheckSeverity.Ok : CheckSeverity.Info,
                Detail = (!string.IsNullOrEmpty(desktopTarget) ? desktopDisp : "未发现 MSIX 或桌面安装") +
                         (!string.IsNullOrEmpty(codexExe) ? ("  ·  CLI: " + codexExe) : "  ·  未发现 codex.exe")
            });

            // 7. Python 协议助手环境
            if (pyEnv != null && pyEnv.Checked)
            {
                items.Add(new DoctorItem
                {
                Category = "提AT/改2fa 助手",
                    Title = pyEnv.Ready ? "Python 协议助手就绪" : "Python 协议助手缺少依赖或配置",
                    Severity = pyEnv.Ready ? CheckSeverity.Ok : CheckSeverity.Warn,
                    Detail = pyEnv.Ready
                        ? ("Python " + pyEnv.PythonVersion + " · curl_cffi " + pyEnv.CurlCffiVersion + " · pyotp " + pyEnv.PyOtpVersion)
                        : (pyEnv.Error + "  （执行：python -m pip install curl_cffi pyotp）"),
                    ActionLabel = pyEnv.Ready ? "" : "复制安装命令",
                    ActionTag = pyEnv.Ready ? "" : "copy_pip"
                });
            }

            return items;
        }

        // ────────────────────────────── 防封号 / 防降智防护引擎 ──────────────────────────────

        public void LoadSwitchLog()
        {
            lock (_stateLock)
            {
                _switchLog.Clear();
                try
                {
                    if (!File.Exists(SwitchLogPath)) return;
                    var parsed = NewJson().Deserialize<object>(File.ReadAllText(SwitchLogPath, Encoding.UTF8));
                    var items = ToDictList(parsed);
                    DateTime cutoff = DateTime.Now.AddDays(-7);
                    foreach (var d in items)
                    {
                        DateTime ts;
                        if (!DateTime.TryParse(Str(d, "ts") ?? "", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out ts))
                            continue;
                        ts = ts.ToLocalTime();
                        if (ts < cutoff) continue;
                        _switchLog.Add(new SwitchRecord
                        {
                            Timestamp = ts,
                            FromLabel = Str(d, "from") ?? "",
                            ToLabel = Str(d, "to") ?? "",
                            ToAccountId = Str(d, "to_id") ?? ""
                        });
                    }
                }
                catch { }
            }
        }

        public void RecordSwitch(string fromLabel, string toLabel, string toAccountId)
        {
            lock (_stateLock)
            {
                _switchLog.Add(new SwitchRecord
                {
                    Timestamp = DateTime.Now,
                    FromLabel = fromLabel ?? "",
                    ToLabel = toLabel ?? "",
                    ToAccountId = toAccountId ?? ""
                });
                DateTime cutoff = DateTime.Now.AddDays(-7);
                _switchLog.RemoveAll(r => r.Timestamp < cutoff);
                try
                {
                    var list = new List<Dictionary<string, object>>();
                    foreach (var r in _switchLog)
                    {
                        var d = new Dictionary<string, object>();
                        d["ts"] = r.Timestamp.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
                        d["from"] = r.FromLabel;
                        d["to"] = r.ToLabel;
                        d["to_id"] = r.ToAccountId;
                        list.Add(d);
                    }
                    AtomicWriteText(SwitchLogPath, NewJson().Serialize(list));
                }
                catch { }
            }
        }

        public string CheckSwitchRiskWarning()
        {
            if (!Settings.EnableSwitchCooldownGuard) return null;
            DateTime now = DateTime.Now;
            int last10;
            int secSinceLast = -1;
            lock (_stateLock)
            {
                last10 = _switchLog.Count(r => (now - r.Timestamp).TotalMinutes <= 10.0);
                if (_switchLog.Count > 0)
                {
                    var latest = _switchLog[_switchLog.Count - 1];
                    secSinceLast = (int)Math.Max(0, (now - latest.Timestamp).TotalSeconds);
                }
            }
            var reasons = new List<string>();
            if (secSinceLast >= 0 && Settings.SwitchCooldownSeconds > 0 && secSinceLast < Settings.SwitchCooldownSeconds)
                reasons.Add("距上次切号仅 " + secSinceLast + " 秒（建议冷却 " + Settings.SwitchCooldownSeconds + " 秒）");
            if (last10 >= Settings.MaxSwitchesPer10Min)
                reasons.Add("近 10 分钟内已切换 " + last10 + " 次（阈值 " + Settings.MaxSwitchesPer10Min + " 次）");
            if (reasons.Count == 0) return null;
            return "切号频控提醒：\n• " + string.Join("\n• ", reasons.ToArray()) +
                   "\n\n短时间内频繁来回切号可能增加会话冲突风险。\n确认要继续切换吗？";
        }

        public bool HasLocalConfigHijack(out string details)
        {
            details = "";
            if (!File.Exists(ConfigPath)) return false;
            try
            {
                string cfg = File.ReadAllText(ConfigPath, Encoding.UTF8);
                var bad = new List<string>();
                foreach (Match m in Regex.Matches(cfg, "(?mi)^\\s*base_url\\s*=\\s*\"([^\"]+)\""))
                {
                    string v = m.Groups[1].Value;
                    if (Regex.IsMatch(v, "(?i)(localhost|127\\.0\\.0\\.1|::1)")) bad.Add(v);
                }
                if (bad.Count > 0)
                {
                    details = string.Join("；", bad.ToArray());
                    return true;
                }
            }
            catch { }
            return false;
        }

        public bool CleanConfigHijack(out string message)
        {
            if (!File.Exists(ConfigPath)) { message = "config.toml 不存在"; return false; }
            try
            {
                string raw = File.ReadAllText(ConfigPath, Encoding.UTF8);
                string bak = ConfigPath + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(ConfigPath, bak, true);

                int count = 0;
                string cleaned = Regex.Replace(raw, "(?mi)^(\\s*base_url\\s*=\\s*\"[^\"]*(?:localhost|127\\.0\\.0\\.1|::1)[^\"]*\")", delegate(Match m)
                {
                    count++;
                    return "# [CodexPanel 已注释本地代理] " + m.Groups[1].Value;
                });
                if (count == 0) { message = "未发现本地代理 base_url 劫持项"; return true; }
                AtomicWriteText(ConfigPath, cleaned);
                message = "已安全注释 " + count + " 处本地代理 base_url（原文件已备份为 " + Path.GetFileName(bak) + "）";
                return true;
            }
            catch (Exception ex)
            {
                message = "修复失败：" + ex.Message;
                return false;
            }
        }

        public AntiBanReport EvaluateAntiBan(List<AccountSnapshot> snaps, QuotaData quota)
        {
            var r = new AntiBanReport();
            int score = 100;

            // 1. 官方直连配置检查
            string hijack;
            if (HasLocalConfigHijack(out hijack))
            {
                r.SafeDirect = false;
                r.HasConfigHijack = true;
                r.HijackDetails = hijack;
                score -= 35;
                r.Advisories.Add("config.toml 指向本地代理网关（" + hijack + "），建议恢复官方直连配置");
            }

            // 2. 客户端进程锁（防 refresh_token 并发刷新碰撞）
            var running = GetRunningClients();
            r.RunningClientCount = running.Count;
            if (running.Count > 0)
            {
                r.NoRunningClients = false;
                score -= 15;
                r.Advisories.Add("检测到 " + running.Count + " 个 Codex 客户端运行中，切号前请先退出以避免 Token 刷新碰撞");
            }

            // 3. 切号频率检查
            DateTime now = DateTime.Now;
            lock (_stateLock)
            {
                r.SwitchesLast10Min = _switchLog.Count(x => (now - x.Timestamp).TotalMinutes <= 10.0);
                r.SwitchesToday = _switchLog.Count(x => x.Timestamp.Date == now.Date);
                if (_switchLog.Count > 0)
                    r.SecondsSinceLastSwitch = (int)Math.Max(0, (now - _switchLog[_switchLog.Count - 1].Timestamp).TotalSeconds);
            }
            if (r.SwitchesLast10Min >= Settings.MaxSwitchesPer10Min)
            {
                r.SwitchFreqSafe = false;
                score -= 20;
                r.Advisories.Add("近 10 分钟切换 " + r.SwitchesLast10Min + " 次，建议放缓切号频率");
            }

            // 4. 重复身份检查
            if (snaps != null && snaps.Any(a => a.Warnings.Contains("重复身份")))
            {
                r.NoDuplicateIds = false;
                score -= 10;
                r.Advisories.Add("存档存在重复 account_id，建议清理重复副本");
            }

            // 5. 额度余量检查
            if (quota != null)
            {
                double minRem = 100;
                var activeSnap = snaps != null ? snaps.FirstOrDefault(a => a.IsActive) : null;
                bool fiveHourApplies = activeSnap == null || activeSnap.HasFiveHourQuota;
                if (fiveHourApplies && quota.FiveHour != null && !quota.FiveHour.IsResetPassed)
                    minRem = Math.Min(minRem, quota.FiveHour.RemainingPercent);
                if (quota.Weekly != null && !quota.Weekly.IsResetPassed)
                    minRem = Math.Min(minRem, quota.Weekly.RemainingPercent);
                if (minRem < 15)
                {
                    r.QuotaHealthy = false;
                    score -= 15;
                    r.Advisories.Add("当前额度余量偏低（" + Math.Round(minRem) + "%），建议提前切换到备用账号");
                }
            }

            r.Score = Math.Max(0, Math.Min(100, score));
            r.Level = r.Score >= 85 ? "状态良好" : (r.Score >= 60 ? "建议留意" : "存在告警");
            return r;
        }

        public AccountSnapshot RecommendNextAccount(List<AccountSnapshot> snaps)
        {
            if (snaps == null || snaps.Count == 0) return null;
            var candidates = snaps.Where(a => !a.IsActive && a.Info != null && a.Info.Valid && !a.IsExpired
                && a.EffectiveStatusCode != "rate_limited" && a.EffectiveStatusCode != "quota_exhausted"
                && !string.Equals((a.Info.Plan ?? "").Trim(), "free", StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count == 0) return null;

            List<SwitchRecord> logSnap;
            lock (_stateLock) { logSnap = new List<SwitchRecord>(_switchLog); }

            AccountSnapshot best = null;
            double bestScore = double.MinValue;
            foreach (var a in candidates)
            {
                double s = 0;
                // 优先选未临近过期的
                if (!a.IsExpiringSoon) s += 30;
                // 优先选 Pro / Plus / Team
                string plan = (a.Info.Plan ?? "").ToLowerInvariant();
                if (plan == "pro") s += 15;
                else if (plan == "plus" || plan == "team") s += 10;
                // 优先选已知剩余额度高的（Pro 无 5h 窗口，按周额度满权重 1.0 计分）
                if (a.HasFiveHourQuota)
                {
                    if (a.EffectiveCached5hUsed.HasValue)
                        s += (100.0 - a.EffectiveCached5hUsed.Value) * 0.6;
                    else s += 45; // 未知默认中性偏高
                    if (a.EffectiveCachedWeekUsed.HasValue)
                        s += (100.0 - a.EffectiveCachedWeekUsed.Value) * 0.4;
                    else s += 30;
                }
                else
                {
                    if (a.EffectiveCachedWeekUsed.HasValue)
                        s += (100.0 - a.EffectiveCachedWeekUsed.Value) * 1.0;
                    else s += 75;
                }
                // 冷却加分：最近未切过的号优先
                var lastUsed = logSnap.LastOrDefault(x => string.Equals(x.ToAccountId, a.Info.AccountId, StringComparison.OrdinalIgnoreCase));
                if (lastUsed == null) s += 25;
                else s += Math.Min(25, (DateTime.Now - lastUsed.Timestamp).TotalMinutes * 0.4);

                if (s > bestScore) { bestScore = s; best = a; }
            }
            return best;
        }

        public ProxyCheckInfo CheckProxyExit(string proxy)
        {
            var info = new ProxyCheckInfo();
            string script = FindHelperScript();
            if (string.IsNullOrEmpty(script)) { info.Error = "找不到 helper\\codexpanel_helper.py"; return info; }
            string err;
            var proc = StartPythonHelper(script, out err);
            if (proc == null) { info.Error = "无法启动 Python：" + err; return info; }
            try
            {
                using (proc)
                {
                    var req = new Dictionary<string, object>();
                    req["op"] = "check_proxy";
                    req["proxy"] = (proxy ?? "").Trim();
                    req["use_system_proxy"] = Settings.UseSystemProxy;
                    string stderr;
                    string output = ReadDiagnosticResponse(proc, NewJson().Serialize(req), 20000, out stderr);
                    foreach (var line in (output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        try
                        {
                            var d = DeserializeDict(line);
                            if (d == null) continue;
                            string type = Str(d, "type");
                            if (type == "fatal") { info.Error = Str(d, "error") ?? "依赖缺失"; return info; }
                            if (type == "proxy_check")
                            {
                                info.Ok = BoolVal(d, "ok", false);
                                info.Ip = Str(d, "ip") ?? "";
                                info.Country = Str(d, "country") ?? "";
                                info.City = Str(d, "city") ?? "";
                                info.Org = Str(d, "org") ?? "";
                                info.LatencyMs = IntVal(d, "latency_ms", 0);
                                info.Restricted = BoolVal(d, "restricted", false);
                                info.SuggestedLocale = Str(d, "suggested_locale") ?? "us";
                                info.Warning = Str(d, "warning") ?? "";
                                info.Error = Str(d, "error") ?? "";
                                return info;
                            }
                        }
                        catch { }
                    }
                    info.Error = "未收到检测响应";
                }
            }
            catch (Exception ex) { info.Error = ex.Message; }
            return info;
        }

        // 从本地 %CODEX_HOME%\models_cache.json 动态加载真实模型与推理强度挡位（缺失时回退内置最新模型目录）
        public List<CodexModelSpec> LoadCodexModelCatalog()
        {
            var result = new List<CodexModelSpec>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                string cachePath = Path.Combine(CodexHome, "models_cache.json");
                if (File.Exists(cachePath))
                {
                    var root = ReadJson(cachePath);
                    var models = ToDictList(root != null && root.ContainsKey("models") ? root["models"] : null);
                    foreach (var m in models)
                    {
                        string vis = (Str(m, "visibility") ?? "list").Trim().ToLowerInvariant();
                        if (vis == "hide" || vis == "hidden") continue;
                        string slug = (Str(m, "slug") ?? "").Trim();
                        if (string.IsNullOrEmpty(slug) || !seen.Add(slug)) continue;
                        var spec = new CodexModelSpec
                        {
                            Slug = slug,
                            DisplayName = (Str(m, "display_name") ?? slug).Trim(),
                            DefaultEffort = (Str(m, "default_reasoning_level") ?? "low").Trim().ToLowerInvariant()
                        };
                        object rawEffs;
                        if (m.TryGetValue("supported_reasoning_levels", out rawEffs) && rawEffs != null)
                        {
                            var en = rawEffs as IEnumerable;
                            if (en != null && !(rawEffs is string))
                            {
                                foreach (var it in en)
                                {
                                    string ef = "";
                                    if (it is string) ef = ((string)it).Trim().ToLowerInvariant();
                                    else
                                    {
                                        var d = it as Dictionary<string, object>;
                                        if (d != null) ef = (Str(d, "effort") ?? "").Trim().ToLowerInvariant();
                                    }
                                    if (!string.IsNullOrEmpty(ef) && !spec.SupportedEfforts.Contains(ef))
                                        spec.SupportedEfforts.Add(ef);
                                }
                            }
                        }
                        if (spec.SupportedEfforts.Count == 0)
                            spec.SupportedEfforts.AddRange(new[] { "low", "medium", "high", "xhigh", "max" });
                        result.Add(spec);
                    }
                }
            }
            catch { }

            // 补齐/回退内置完整 Codex 模型与推理挡位清单
            var defaults = new[]
            {
                new CodexModelSpec { Slug = "gpt-6.3-astra", DisplayName = "GPT-6.3-Astra", DefaultEffort = "low", SupportedEfforts = new List<string> { "low", "medium", "high", "xhigh", "max", "ultra", "persistent" } },
                new CodexModelSpec { Slug = "gpt-6.2-astra", DisplayName = "GPT-6.2-Astra", DefaultEffort = "low", SupportedEfforts = new List<string> { "low", "medium", "high", "xhigh", "max", "ultra" } },
                new CodexModelSpec { Slug = "gpt-6.2-sol",   DisplayName = "GPT-6.2-Sol",   DefaultEffort = "low", SupportedEfforts = new List<string> { "low", "medium", "high", "xhigh", "max", "ultra" } },
                new CodexModelSpec { Slug = "gpt-6.1-terra", DisplayName = "GPT-6.1 Terra", DefaultEffort = "low", SupportedEfforts = new List<string> { "low", "medium", "high", "xhigh", "max", "ultra" } },
                new CodexModelSpec { Slug = "gpt-6.1-sol",   DisplayName = "GPT-6.1-Sol",   DefaultEffort = "low", SupportedEfforts = new List<string> { "low", "medium", "high", "xhigh", "max", "ultra" } },
                new CodexModelSpec { Slug = "gpt-6-astra",   DisplayName = "GPT-6-Astra",   DefaultEffort = "low", SupportedEfforts = new List<string> { "low", "medium", "high", "xhigh", "max", "ultra" } },
                new CodexModelSpec { Slug = "gpt-6-sol",     DisplayName = "GPT-6-Sol",     DefaultEffort = "medium", SupportedEfforts = new List<string> { "low", "medium", "high", "xhigh", "max", "ultra" } },
                new CodexModelSpec { Slug = "gpt-6-luna",    DisplayName = "GPT-6-Luna",    DefaultEffort = "medium", SupportedEfforts = new List<string> { "low", "medium", "high", "xhigh", "max" } },
                new CodexModelSpec { Slug = "gpt-5.6-luna",  DisplayName = "GPT-5.6-Luna",  DefaultEffort = "medium", SupportedEfforts = new List<string> { "low", "medium", "high", "xhigh", "max" } }
            };
            foreach (var d in defaults)
            {
                if (seen.Add(d.Slug)) result.Add(d);
            }
            return result;
        }
    }
}
