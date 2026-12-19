// IntelHistory.cs —— 账号测智历史记录（本机持久化、紧凑存储）
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexPanel
{
    internal sealed class IntelHistoryResult
    {
        public string Label { get; set; }
        public string Email { get; set; }
        public string Plan { get; set; }
        public string TestMode { get; set; }
        public bool Ok { get; set; }
        public string Verdict { get; set; }
        public string VerdictLabel { get; set; }
        public string PowLabel { get; set; }
        public string Model { get; set; }
        public string ModelsPreview { get; set; }
        public string Reply { get; set; }
        public string SvgCode { get; set; }
        public int SvgElements { get; set; }
        public string SvgGradeLabel { get; set; }
        public int InputTokens { get; set; }
        public int OutputTokens { get; set; }
        public int ReasoningTokens { get; set; }
        public int LatencyMs { get; set; }
        public string Detail { get; set; }
        public bool? LogicPassed { get; set; }
        public string LogicAnswer { get; set; }
    }

    internal sealed class IntelHistoryBatch
    {
        public string Id { get; set; }
        public string Time { get; set; }
        public string Mode { get; set; }
        public string ModeLabel { get; set; }
        public string Model { get; set; }
        public string Effort { get; set; }
        public int Concurrency { get; set; }
        public long CreatedTicks { get; set; }
        public List<IntelHistoryResult> Results { get; set; }
    }

    internal static class IntelHistoryStore
    {
        public const int MaxBatches = 10;
        static readonly object _writeLock = new object();

        public static string PathFor(CodexService svc)
        {
            return Path.Combine(svc.PanelDir, "intel_history.json");
        }

        static JavaScriptSerializer NewJson()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        }

        public static List<IntelHistoryBatch> Load(CodexService svc)
        {
            lock (_writeLock)
            {
                try
                {
                    string path = PathFor(svc);
                    if (!File.Exists(path)) return new List<IntelHistoryBatch>();
                    string txt = File.ReadAllText(path, Encoding.UTF8);
                    if (string.IsNullOrWhiteSpace(txt)) return new List<IntelHistoryBatch>();
                    var list = NewJson().Deserialize<List<IntelHistoryBatch>>(txt) ?? new List<IntelHistoryBatch>();
                    foreach (var b in list)
                    {
                        if (b == null) continue;
                        if (b.Results == null) b.Results = new List<IntelHistoryResult>();
                        foreach (var r in b.Results)
                        {
                            if (r == null) continue;
                            // 邮箱不参与历史画廊展示，也不应持久化到历史文件。
                            r.Email = "";
                            if (string.IsNullOrEmpty(r.SvgCode)) continue;
                            string rep = r.Reply ?? "";
                            // 完整 HTML 回复已经包含 SVG 时不再重复保留 SvgCode，旧历史读入时同步归一化。
                            if (rep.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                rep.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                rep.IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase) >= 0)
                                r.SvgCode = "";
                        }
                    }
                    return list.Take(MaxBatches).ToList();
                }
                catch { return new List<IntelHistoryBatch>(); }
            }
        }

        public static bool SaveBatch(CodexService svc, IntelHistoryBatch batch)
        {
            if (svc == null || batch == null) return false;
            lock (_writeLock)
            {
                string tmp = "";
                try
                {
                    Directory.CreateDirectory(svc.PanelDir);
                    string path = PathFor(svc);
                    var list = Load(svc);
                    list.Insert(0, batch);
                    // 后台写入可能乱序完成；按批次时间倒序归并并只保留最近 10 批。
                    list = list.Where(b => b != null)
                        .OrderByDescending(b => b.Time ?? "")
                        .ThenByDescending(b => b.CreatedTicks)
                        .ThenByDescending(b => b.Id ?? "")
                        .Take(MaxBatches).ToList();
                    string json = NewJson().Serialize(list);
                    tmp = path + ".tmp." + Guid.NewGuid().ToString("N").Substring(0, 8);
                    File.WriteAllText(tmp, json, new UTF8Encoding(false));
                    if (File.Exists(path))
                    {
                        try { File.Replace(tmp, path, null); }
                        catch { File.Copy(tmp, path, true); try { File.Delete(tmp); } catch { } }
                    }
                    else
                    {
                        File.Move(tmp, path);
                    }
                    return true;
                }
                catch
                {
                    try { if (!string.IsNullOrEmpty(tmp) && File.Exists(tmp)) File.Delete(tmp); } catch { }
                    return false;
                }
            }
        }
    }
}
