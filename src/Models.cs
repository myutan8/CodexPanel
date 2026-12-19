// Models.cs —— 核心领域模型（账号快照、本地元数据/额度缓存、登录/2FA 账号、实例、自检与配置）
using System;
using System.Collections.Generic;
using System.Globalization;

namespace CodexPanel
{
    internal sealed class AuthInfo
    {
        public string AccountId;
        public string UserId;
        public string Email;
        public string Plan;
        public DateTime? IssuedAt;
        public DateTime? ExpiresAt;
        public string LastRefresh;
        public bool HasRefresh;
        public bool Valid;
        public string Error;
        public string AuthMode;

        // Team 工作区成员可能共用同一个 chatgpt_account_id，但 user_id/邮箱/Token 不同；
        // 用复合标识区分同一工作区下的多个成员账号。
        public string IdentityKey
        {
            get
            {
                if (string.IsNullOrEmpty(AccountId)) return "";
                string discriminator = !string.IsNullOrEmpty(UserId)
                    ? UserId.Trim().ToLowerInvariant()
                    : (Email ?? "").Trim().ToLowerInvariant();
                if (discriminator.Length == 0) return AccountId;
                return AccountId + "|" + discriminator;
            }
        }

        public static bool SameIdentity(AuthInfo a, AuthInfo b)
        {
            if (a == null || b == null) return false;
            if (string.IsNullOrEmpty(a.AccountId) || string.IsNullOrEmpty(b.AccountId)) return false;
            if (!string.Equals(a.AccountId, b.AccountId, StringComparison.OrdinalIgnoreCase)) return false;
            string au = (a.UserId ?? "").Trim();
            string bu = (b.UserId ?? "").Trim();
            if (au.Length > 0 && bu.Length > 0) return string.Equals(au, bu, StringComparison.OrdinalIgnoreCase);
            string ae = (a.Email ?? "").Trim();
            string be = (b.Email ?? "").Trim();
            if (ae.Length > 0 && be.Length > 0) return string.Equals(ae, be, StringComparison.OrdinalIgnoreCase);
            return true;
        }
    }

    internal sealed class AccountMeta
    {
        public string Note = "";
        public string Tag = "";
        public bool Pinned;
        public double? Cached5hUsed;
        public string Cached5hResetsAt = "";
        public double? CachedWeekUsed;
        public string CachedWeekResetsAt = "";
        public string CachedQuotaAt = "";
        public string CachedQuotaSource = ""; // "server" | "local_session"

        public static bool TryGetResetUtc(string resetsAt, out DateTime utc)
        {
            utc = DateTime.MinValue;
            string raw = (resetsAt ?? "").Trim();
            if (raw.Length == 0 || raw == "0001-01-01 00:00") return false;
            double seconds;
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
            {
                // 缓存约定为 Unix 秒。毫秒值和越界数值不应导致启动或绘制失败。
                if (!(seconds > 1000000000 && seconds <= 253402300799)) return false;
                utc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);
                return true;
            }
            DateTimeOffset parsed;
            if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out parsed))
                return false;
            utc = parsed.UtcDateTime;
            return true;
        }

        public static bool IsResetTimePassed(string resetsAt)
        {
            DateTime utc;
            return TryGetResetUtc(resetsAt, out utc) && utc <= DateTime.UtcNow;
        }

        public string SubscriptionUntil = ""; // YYYY-MM-DD (Plus / Pro / Team 订阅到期日)
        public string AuthStatus = "";        // ok | quota_exhausted | rate_limited(模型容量限流) | auth_expired | at_only
        public string AuthStatusDetail = "";
        public string QuickStatus = "";       // full | light_risk | suspect_degraded | rate_limited | auth_expired | unknown | frozen
        public string QuickLabel = "";        // 满血 / 轻风控 / 疑似降智 / 限流 / 失效 / 未测 / 静置
        public string QuickDetail = "";
        public string QuickCheckedAt = "";
        public string QuickPow = "";
        public string QuickTurnstile = "";
        public string QuickPersona = "";
        public string FingerprintVerdict = "";  // clean | warn | degraded | error
        public string FingerprintLabel = "";
        public string FingerprintPredicted = "";
        public string FingerprintRequested = "";
        public string FingerprintCheckedAt = "";
        public string FingerprintDetail = "";

        public static List<string> ParseTags(string raw)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return list;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in raw.Split(new[] { ',', '，', ';', '；', '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = part.Trim();
                if (t.Length == 0) continue;
                if (t.Length > 24) t = t.Substring(0, 24);
                if (seen.Add(t)) list.Add(t);
            }
            return list;
        }

        public static string JoinTags(IEnumerable<string> tags)
        {
            var list = new List<string>();
            if (tags != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in tags)
                {
                    string t = (raw ?? "").Trim();
                    if (t.Length == 0) continue;
                    if (t.Length > 24) t = t.Substring(0, 24);
                    if (seen.Add(t)) list.Add(t);
                }
            }
            return string.Join(", ", list.ToArray());
        }

        public List<string> GetTags()
        {
            return ParseTags(Tag);
        }

        public bool HasTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return false;
            string needle = tag.Trim();
            foreach (var t in GetTags())
            {
                if (string.Equals(t, needle, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    internal sealed class AccountSnapshot
    {
        public string Label;
        public string FilePath;
        public AuthInfo Info;
        public AccountMeta Meta;
        public long Bytes;
        public DateTime LastModified;
        public DateTime ImportedAt;
        public bool IsActive;
        public bool HasInstance;
        public List<string> Warnings = new List<string>();

        public string MetaKey
        {
            get
            {
                if (Info != null && !string.IsNullOrEmpty(Info.AccountId)) return Info.IdentityKey;
                return "label:" + (Label ?? "");
            }
        }

        public List<string> Tags
        {
            get { return Meta != null ? Meta.GetTags() : new List<string>(); }
        }

        public bool IsExpired
        {
            get { return Info != null && Info.ExpiresAt.HasValue && Info.ExpiresAt.Value < DateTime.Now; }
        }

        public bool IsExpiringSoon
        {
            get
            {
                if (Info == null || !Info.ExpiresAt.HasValue) return false;
                double hours = (Info.ExpiresAt.Value - DateTime.Now).TotalHours;
                return hours >= 0 && hours <= 48;
            }
        }

        public string EmailText
        {
            get
            {
                if (Info == null) return "(无法解析)";
                if (!string.IsNullOrEmpty(Info.Email)) return Info.Email;
                return Info.Error != null ? Info.Error : "—";
            }
        }

        public string PlanText
        {
            get { return Info != null && !string.IsNullOrEmpty(Info.Plan) ? Info.Plan.ToUpperInvariant() : "—"; }
        }

        public bool HasFiveHourQuota
        {
            get
            {
                string plan = Info != null ? (Info.Plan ?? "").Trim().ToLowerInvariant() : "";
                return plan != "free" && plan != "pro";
            }
        }

        public DateTime? SubscriptionExpiryDate
        {
            get
            {
                string plan = Info != null ? (Info.Plan ?? "").Trim().ToLowerInvariant() : "";
                if (plan == "free") return null;
                if (Meta == null || string.IsNullOrEmpty(Meta.SubscriptionUntil)) return null;
                DateTime dt;
                if (DateTime.TryParse(Meta.SubscriptionUntil, out dt)) return dt;
                return null;
            }
        }

        public DateTime? DisplayExpiryDate
        {
            get { return SubscriptionExpiryDate; }
        }

        public DateTime? TokenExpiryDate
        {
            get { return Info != null ? Info.ExpiresAt : null; }
        }

        public bool IsSubscriptionExpiry { get { return SubscriptionExpiryDate.HasValue; } }

        // 缓存里的已用百分比；如果该窗口的重置时间已经过去，按新窗口已用 0%（满额）展示，等待下次刷新拿到服务端最新值。
        public double? EffectiveCached5hUsed
        {
            get
            {
                if (Meta == null || !Meta.Cached5hUsed.HasValue) return null;
                return AccountMeta.IsResetTimePassed(Meta.Cached5hResetsAt) ? 0.0 : Meta.Cached5hUsed.Value;
            }
        }

        public double? EffectiveCachedWeekUsed
        {
            get
            {
                if (Meta == null || !Meta.CachedWeekUsed.HasValue) return null;
                return AccountMeta.IsResetTimePassed(Meta.CachedWeekResetsAt) ? 0.0 : Meta.CachedWeekUsed.Value;
            }
        }

        public string EffectiveStatusCode
        {
            get
            {
                if (Info == null || (!Info.Valid && Info.AuthMode != "access_token_only")) return "auth_expired";
                if (Info.AuthMode == "access_token_only" || !Info.HasRefresh) return "at_only";
                string st = Meta != null ? (Meta.AuthStatus ?? "") : "";
                if (st == "auth_expired") return "auth_expired";
                if (st == "rate_limited") return "rate_limited";
                double? e5 = HasFiveHourQuota ? EffectiveCached5hUsed : null;
                double? ew = EffectiveCachedWeekUsed;
                if (Meta != null && ((e5.HasValue && e5.Value >= 100.0) || (ew.HasValue && ew.Value >= 100.0)))
                    return "quota_exhausted";
                if (st == "quota_exhausted")
                {
                    // 服务端上次标记额度用尽，但缓存窗口的重置时间已过且按当前有效额度已不满：
                    // 旧的 quota_exhausted 状态已经过期，不再继续把账号筛进“额度用尽”。
                    if (!e5.HasValue && !ew.HasValue) return "quota_exhausted";
                }
                if (IsExpired) return "auth_expired";
                return "ok";
            }
        }

        public string ExpiryText
        {
            get
            {
                if (Info == null || !Info.ExpiresAt.HasValue) return "—";
                var dt = Info.ExpiresAt.Value;
                var span = dt - DateTime.Now;
                if (span.TotalSeconds < 0) return dt.ToString("MM-dd HH:mm") + " · 已过期";
                if (span.TotalDays >= 1) return dt.ToString("MM-dd HH:mm") + " · " + ((int)span.TotalDays) + " 天后";
                if (span.TotalHours >= 1) return dt.ToString("MM-dd HH:mm") + " · " + ((int)span.TotalHours) + " 小时后";
                return dt.ToString("MM-dd HH:mm") + " · 即将过期";
            }
        }

        public string QuotaSummaryText
        {
            get
            {
                if (Meta == null || (!Meta.Cached5hUsed.HasValue && !Meta.CachedWeekUsed.HasValue)) return "—";
                var parts = new List<string>();
                double? e5 = HasFiveHourQuota ? EffectiveCached5hUsed : null;
                if (e5.HasValue)
                {
                    double rem = Math.Max(0, Math.Min(100, 100.0 - e5.Value));
                    parts.Add("5h 剩余 " + Math.Round(rem).ToString("0") + "%");
                }
                double? ew = EffectiveCachedWeekUsed;
                if (ew.HasValue)
                {
                    double rem = Math.Max(0, Math.Min(100, 100.0 - ew.Value));
                    parts.Add("周 剩余 " + Math.Round(rem).ToString("0") + "%");
                }
                if (parts.Count == 0) return "—";
                return string.Join(" / ", parts.ToArray());
            }
        }

        public string SizeText
        {
            get { return Bytes < 1024 ? Bytes + " B" : (Bytes / 1024.0).ToString("0.0") + " KB"; }
        }

        public string NoteDisplayText
        {
            get
            {
                var parts = new List<string>();
                if (Meta != null && !string.IsNullOrEmpty(Meta.Tag)) parts.Add("[" + Meta.Tag + "]");
                if (Meta != null && !string.IsNullOrEmpty(Meta.Note)) parts.Add(Meta.Note);
                if (Warnings != null && Warnings.Count > 0) parts.Add(string.Join(" / ", Warnings.ToArray()));
                return string.Join("  ", parts.ToArray());
            }
        }
    }

    internal sealed class QuotaWindow
    {
        public double UsedPercent;
        public DateTime ResetsAt;
        public bool HasResetTime = true;
        public bool IsResetPassed { get { return HasResetTime && ResetsAt > DateTime.MinValue && ResetsAt < DateTime.Now; } }
        public double RemainingPercent
        {
            get
            {
                double r = 100.0 - UsedPercent;
                if (r < 0) return 0;
                if (r > 100) return 100;
                return r;
            }
        }
    }

    internal sealed class QuotaData
    {
        public QuotaWindow FiveHour;
        public QuotaWindow Weekly;
        public DateTime? UpdatedAt;
        public string SourceFile;
        public string Message;
    }

    internal sealed class ClientProcessInfo
    {
        public int Pid;
        public string Name;
        public string Path;
        public string Display { get { return Name + " (PID " + Pid + ")"; } }
    }

    internal sealed class InstanceInfo
    {
        public string Label;
        public string DirectoryPath;
        public string Email;
        public string Plan;
        public string AccountId;
        public bool HasAuth;
        public bool SnapshotExists;
        public bool InSync;
        public long SizeBytes;
        public DateTime LastModified;

        public string SizeText
        {
            get
            {
                if (SizeBytes < 1024) return SizeBytes + " B";
                if (SizeBytes < 1024 * 1024) return (SizeBytes / 1024.0).ToString("0.0") + " KB";
                return (SizeBytes / (1024.0 * 1024.0)).ToString("0.1") + " MB";
            }
        }
    }

    internal sealed class LoginAccount
    {
        public string Email = "";
        public string Password = "";
        public string TotpSecret = "";
        public string Proxy = "";
        public string Locale = "";
        public string AccessToken = "";
        public string SessionToken = "";
        public string Plan = "";
        public string AtExpires = "";
        public string Message = "";
        public string UpdatedAt = "";
        public string LastRebindAt = "";
        public string PasswordChangedAt = "";
        public string Note = "";
        public string LiveStage = "";
        // 运行期实时排序状态（不落盘）：0=未执行, 1=排队中, 2=正在执行, 3=已完成
        public int RunState;
        public int RunStartSeq;
        public int RunFinishSeq;
    }

    internal sealed class TrashItem
    {
        public string Id = "";
        public string Kind = "snapshot"; // "snapshot" | "login_2fa"
        public string Label = "";
        public string Email = "";
        public string Plan = "";
        public string AccountId = "";
        public string DeletedAt = "";
        public string PayloadFile = "";
        public string Detail = "";
    }

    internal sealed class SwitchRecord
    {
        public DateTime Timestamp;
        public string FromLabel = "";
        public string ToLabel = "";
        public string ToAccountId = "";
    }

    internal sealed class AntiBanReport
    {
        public int Score; // 0 ~ 100
        public string Level = "安全"; // 安全 / 注意 / 风险
        public bool SafeDirect = true;
        public bool NoRunningClients = true;
        public bool SwitchFreqSafe = true;
        public bool NoDuplicateIds = true;
        public bool QuotaHealthy = true;
        public bool HasConfigHijack;
        public string HijackDetails = "";
        public int RunningClientCount;
        public int SwitchesLast10Min;
        public int SwitchesToday;
        public int SecondsSinceLastSwitch = -1;
        public List<string> Advisories = new List<string>();
    }

    internal sealed class ProxyCheckInfo
    {
        public bool Ok;
        public string Ip = "";
        public string Country = "";
        public string City = "";
        public string Org = "";
        public int LatencyMs;
        public bool Restricted;
        public string SuggestedLocale = "us";
        public string Warning = "";
        public string Error = "";
    }

    internal enum CheckSeverity
    {
        Ok,
        Info,
        Warn,
        Error
    }

    internal sealed class DoctorItem
    {
        public string Category;
        public string Title;
        public CheckSeverity Severity;
        public string Detail;
        public string ActionLabel;
        public string ActionTag;
    }

    internal sealed class PythonEnvInfo
    {
        public bool Checked;
        public bool Ready;
        public string PythonExe = "";
        public string PythonVersion = "";
        public string CurlCffiVersion = "";
        public string PyOtpVersion = "";
        public string HelperPath = "";
        public string Error = "";
    }

    internal sealed class AppSettings
    {
        public bool MinimizeToTray = false;
        public bool CloseToTray = false;
        public bool ShowTrayBalloon = true;
        public bool PrivacyMode = false;
        public int AutoRefreshSeconds = 30;
        public string DefaultProxy = "";
        public string ProxyPoolText = "";
        public bool UseSystemProxy = true;
        public string DefaultLocale = "auto";
        public double DelayMinSeconds = 3.0;
        public double DelayMaxSeconds = 8.0;
        public int CircuitBreakerLimit = 6;
        public int RequestTimeoutSeconds = 40;
        public int Workers = 2;
        public bool EnableSwitchCooldownGuard = true;
        public int SwitchCooldownSeconds = 60;
        public int MaxSwitchesPer10Min = 3;
        public bool AutoCloseBeforeSwitch = true;
        public bool AutoLaunchAfterSwitch = true;
        public string LaunchTargetMode = "desktop"; // desktop | cli | both | none
        public string CustomCodexDesktopExe = "";
        public string CustomCodexExe = "";
        public string CustomPythonExe = "";
        public bool RebindClearChats = true;
        public bool RebindKeepSession = false;
        public string ThemeMode = "dark"; // dark | light
        public int WindowWidth = 1240;
        public int WindowHeight = 820;
    }

    internal sealed class CodexModelSpec
    {
        public string Slug = "";
        public string DisplayName = "";
        public string DefaultEffort = "low";
        public List<string> SupportedEfforts = new List<string>();
    }
}
