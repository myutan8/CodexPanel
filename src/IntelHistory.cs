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

        internal static bool IsHtmlReply(string text)
        {
            return !string.IsNullOrEmpty(text) &&
                (text.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 text.IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        internal static bool HasAnimationMarkup(string text)
        {
            return !string.IsNullOrEmpty(text) &&
                (text.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0 || IsHtmlReply(text));
        }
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
        public const int MaxBatches = 2;
        static readonly object _writeLock = new object();

        public static string PathFor(CodexService svc)
        {
            return Path.Combine(svc.PanelDir, "intel_history.json");
        }

        static JavaScriptSerializer NewJson()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        }

        internal static void WriteBatchJson(TextWriter writer, IntelHistoryBatch batch, bool inScript)
        {
            // 保留框架序列化规则，分段输出，避免再生成一份与整批回复等长的字符串。
            var json = new StringBuilder();
            NewJson().Serialize(batch, json);
            var buffer = new char[Math.Min(8192, json.Length)];
            for (int offset = 0; offset < json.Length; offset += buffer.Length)
            {
                int count = Math.Min(buffer.Length, json.Length - offset);
                json.CopyTo(offset, buffer, 0, count);
                int start = 0;
                if (inScript)
                {
                    // 防止回复中的 </script> 提前结束画廊里的 JSON 数据块。
                    int index;
                    while ((index = Array.IndexOf(buffer, '<', start, count - start)) >= 0)
                    {
                        writer.Write(buffer, start, index - start);
                        writer.Write("\\u003c");
                        start = index + 1;
                    }
                }
                writer.Write(buffer, start, count - start);
            }
        }

        static void WriteBatches(string path, List<IntelHistoryBatch> batches)
        {
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(false), 8192))
            {
                writer.Write('[');
                for (int i = 0; i < batches.Count; i++)
                {
                    if (i != 0) writer.Write(',');
                    WriteBatchJson(writer, batches[i], false);
                }
                writer.Write(']');
            }
        }

        static void CompactBatch(IntelHistoryBatch batch)
        {
            if (batch.Results == null) batch.Results = new List<IntelHistoryResult>();
            foreach (var r in batch.Results)
            {
                if (r == null) continue;
                r.Email = "";
                if (!string.IsNullOrEmpty(r.SvgCode) && IntelHistoryResult.HasAnimationMarkup(r.Reply))
                    r.SvgCode = "";
            }
        }

        // 仅缺失文件视为首次保存。占用或解析失败时保留原文件，让上层决定是否重试。
        static List<IntelHistoryBatch> ReadBatches(string path)
        {
            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch (FileNotFoundException) { return new List<IntelHistoryBatch>(); }
            catch (DirectoryNotFoundException) { return new List<IntelHistoryBatch>(); }

            var batches = new List<IntelHistoryBatch>(MaxBatches);
            if (string.IsNullOrWhiteSpace(text)) return batches;
            var stored = NewJson().Deserialize<List<IntelHistoryBatch>>(text);
            if (stored == null) return batches;
            foreach (var batch in stored)
            {
                if (batch == null) continue;
                if (!string.IsNullOrEmpty(batch.Id) && batches.Any(b => b.Id == batch.Id)) continue;
                CompactBatch(batch);
                batches.Add(batch);
                if (batches.Count == MaxBatches) break;
            }
            return batches;
        }

        public static List<IntelHistoryBatch> Load(CodexService svc)
        {
            lock (_writeLock) return ReadBatches(PathFor(svc));
        }

        public static bool SaveBatch(CodexService svc, IntelHistoryBatch batch)
        {
            if (svc == null || batch == null) return false;
            lock (_writeLock)
            {
                try
                {
                    string path = PathFor(svc);
                    var list = ReadBatches(path);
                    // 仅按非空批次 ID 合并重试，兼容没有 ID 的旧批次。
                    if (!string.IsNullOrEmpty(batch.Id)) list.RemoveAll(b => b.Id == batch.Id);
                    CompactBatch(batch);
                    list.Insert(0, batch);
                    // 后台写入可能乱序完成；按批次时间倒序归并并只保留最近 2 批。
                    list = list.OrderByDescending(b => b.Time ?? "")
                        .ThenByDescending(b => b.CreatedTicks)
                        .ThenByDescending(b => b.Id ?? "")
                        .Take(MaxBatches).ToList();
                    CodexService.WriteViaTemp(path, tmp => WriteBatches(tmp, list));
                    return true;
                }
                catch { return false; }
            }
        }
    }
}
