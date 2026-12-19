// IntelHistory.cs —— 账号测智历史记录（本机持久化 + 应用内画廊窗口）
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Forms;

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
        public List<IntelHistoryResult> Results { get; set; }
    }

    internal static class IntelHistoryStore
    {
        public const int MaxBatches = 10;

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
                }
                return list.Take(MaxBatches).ToList();
            }
            catch { return new List<IntelHistoryBatch>(); }
        }

        public static bool SaveBatch(CodexService svc, IntelHistoryBatch batch)
        {
            if (svc == null || batch == null) return false;
            try
            {
                Directory.CreateDirectory(svc.PanelDir);
                string path = PathFor(svc);
                var list = Load(svc);
                list.Insert(0, batch);
                while (list.Count > MaxBatches) list.RemoveAt(list.Count - 1);
                string json = NewJson().Serialize(list);
                string tmp = path + ".tmp." + Guid.NewGuid().ToString("N").Substring(0, 8);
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
            catch { return false; }
        }
    }

    internal sealed class IntelHistoryDialog : Form
    {
        readonly CodexService _svc;
        readonly List<IntelHistoryBatch> _batches;
        DarkDropdown _cmbBatch;
        Label _lblSummary;
        WebBrowser _browser;

        public IntelHistoryDialog(CodexService svc, List<IntelHistoryBatch> batches)
        {
            _svc = svc;
            _batches = batches ?? new List<IntelHistoryBatch>();
            Text = "测智历史记录 · 上一次测智";
            Theme.ApplyResponsiveWindowBounds(this, 1180, 760, 920, 560);
            FormBorderStyle = FormBorderStyle.Sizable;
            ShowInTaskbar = true;
            MinimizeBox = true;
            MaximizeBox = true;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.BgCanvas;
            ForeColor = Theme.TextPrimary;
            Font = Theme.FBody;
            AutoScaleMode = AutoScaleMode.None;
            Theme.ApplyDarkTitleBar(this);
            Theme.ApplyDialogIcon(this);
            BuildUi();
        }

        void BuildUi()
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(14, 10, 14, 10)
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(64)));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(44)));

            var top = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Theme.BgCanvas,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var left = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas };
            left.Controls.Add(new Label { Text = "测智历史记录", Font = Theme.FTitle, ForeColor = Theme.TextPrimary, AutoSize = true, Location = new Point(0, 0) });
            _lblSummary = new Label
            {
                Text = "最近 10 个测智批次 · 仅保存在本机 · 不保存 Token / 密码 / 2FA / 代理",
                Font = Theme.FTiny,
                ForeColor = Theme.TextMuted,
                AutoSize = true,
                Location = new Point(1, Theme.S(31))
            };
            left.Controls.Add(_lblSummary);
            top.Controls.Add(left, 0, 0);

            var right = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = false,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(0, 4, 0, 0),
                Margin = new Padding(0)
            };
            right.Controls.Add(new Label { Text = "批次：", AutoSize = true, ForeColor = Theme.TextSecondary, Font = Theme.FTiny, Margin = Theme.Pad(0, 9, 2, 0) });
            _cmbBatch = new DarkDropdown { Size = Theme.Sz(450, 32), Margin = Theme.Pad(0, 2, 0, 2), Font = Theme.FTiny };
            var labels = new List<string>();
            foreach (var b in _batches)
            {
                int succ = b.Results != null ? b.Results.Count(r => r != null && r.Ok) : 0;
                int fail = b.Results != null ? b.Results.Count(r => r != null && !r.Ok) : 0;
                labels.Add((b.Time ?? "") + " · " + (b.ModeLabel ?? b.Mode ?? "") + " · 成功 " + succ + " / 失败 " + fail);
            }
            _cmbBatch.SetItems(labels.ToArray(), 0);
            _cmbBatch.SelectedIndexChanged += delegate { ShowBatch(_cmbBatch.SelectedIndex); };
            right.Controls.Add(_cmbBatch);
            top.Controls.Add(right, 1, 0);
            root.Controls.Add(top, 0, 0);

            var browserHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Border, Padding = new Padding(1), Margin = Theme.Pad(0, 4, 0, 6) };
            _browser = new WebBrowser
            {
                Dock = DockStyle.Fill,
                ScriptErrorsSuppressed = true,
                AllowWebBrowserDrop = false,
                IsWebBrowserContextMenuEnabled = false,
                WebBrowserShortcutsEnabled = true,
                ScrollBarsEnabled = true
            };
            browserHost.Controls.Add(_browser);
            root.Controls.Add(browserHost, 0, 1);

            var footer = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas };
            var hint = new Label
            {
                Text = "历史记录只读：可在「账号测智」中重新测试以生成新结果。",
                Font = Theme.FTiny,
                ForeColor = Theme.TextMuted,
                AutoSize = true,
                Location = new Point(0, Theme.S(12))
            };
            footer.Controls.Add(hint);
            var btnClose = new ModernButton("关闭", ButtonVariant.Primary, 82)
            {
                CornerRadius = 8,
                Height = Theme.S(32),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Location = new Point(Theme.S(1060), Theme.S(2))
            };
            btnClose.Click += delegate { Close(); };
            footer.Controls.Add(btnClose);
            footer.Resize += delegate { btnClose.Left = Math.Max(0, footer.ClientSize.Width - btnClose.Width); };
            root.Controls.Add(footer, 0, 2);

            Controls.Add(root);
            CancelButton = btnClose;
            Shown += delegate
            {
                btnClose.Left = Math.Max(0, footer.ClientSize.Width - btnClose.Width);
                if (_batches.Count > 0) ShowBatch(0);
            };
            FormClosed += delegate
            {
                try { _browser.Dispose(); } catch { }
            };
        }

        void ShowBatch(int idx)
        {
            if (idx < 0 || idx >= _batches.Count) return;
            var b = _batches[idx];
            try
            {
                _lblSummary.Text = (b.Time ?? "") + " · " + (b.ModeLabel ?? b.Mode ?? "") +
                    (string.IsNullOrEmpty(b.Model) ? "" : (" · " + b.Model)) +
                    (string.IsNullOrEmpty(b.Effort) ? "" : (" · " + b.Effort)) +
                    " · " + (b.Results != null ? b.Results.Count : 0) + " 个账号";
                _browser.DocumentText = BuildHtml(b);
            }
            catch { }
        }

        static string HtmlEnc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        static string SanitizeSvg(string svg)
        {
            if (string.IsNullOrEmpty(svg)) return "";
            string s = Regex.Replace(svg, @"<script\b[^>]*>[\s\S]*?</script>", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<foreignObject\b[^>]*>[\s\S]*?</foreignObject>", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\s+on[a-zA-Z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"javascript\s*:", "", RegexOptions.IgnoreCase);
            return s;
        }

        static string NormalizeSvgForPreview(string svg)
        {
            string s = SanitizeSvg(svg);
            if (string.IsNullOrEmpty(s)) return "";
            var m = Regex.Match(s, @"<svg\b([^>]*)>", RegexOptions.IgnoreCase);
            if (!m.Success) return "";
            string attrs = m.Groups[1].Value;
            bool hasViewBox = Regex.IsMatch(attrs, @"\bviewBox\s*=", RegexOptions.IgnoreCase);
            if (!hasViewBox)
            {
                var mw = Regex.Match(attrs, @"\bwidth\s*=\s*[""']?(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
                var mh = Regex.Match(attrs, @"\bheight\s*=\s*[""']?(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
                string vw = mw.Success ? mw.Groups[1].Value : "600";
                string vh = mh.Success ? mh.Groups[1].Value : "400";
                attrs += " viewBox=\"0 0 " + vw + " " + vh + "\"";
            }
            attrs = Regex.Replace(attrs, @"\s+\b(?:width|height|preserveAspectRatio)\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", "", RegexOptions.IgnoreCase);
            string openTag = "<svg" + attrs + " width=\"100%\" height=\"100%\" preserveAspectRatio=\"xMidYMid meet\">";
            return s.Substring(0, m.Index) + openTag + s.Substring(m.Index + m.Length);
        }

        static string ModeText(string mode)
        {
            switch ((mode ?? "").ToLowerInvariant())
            {
                case "pelican": return "鹈鹕骑车 2D 动画";
                case "logic": return "逻辑推理盲测";
                case "custom": return "自定义 Prompt";
                case "fingerprint": return "模型指纹检测";
                case "pow": return "无损 PoW 测智";
                default: return mode ?? "账号测智";
            }
        }

        static string BuildHtml(IntelHistoryBatch b)
        {
            int succ = b.Results != null ? b.Results.Count(r => r != null && r.Ok) : 0;
            int fail = b.Results != null ? b.Results.Count(r => r != null && !r.Ok) : 0;
            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\"><style>");
            sb.AppendLine("*{box-sizing:border-box} html,body{margin:0;padding:0;background:#f5f9fb;color:#1f2d3d;font-family:'Microsoft YaHei UI','Segoe UI',sans-serif;}");
            sb.AppendLine(".wrap{padding:14px 16px 18px;} h1{font-size:19px;margin:0 0 4px;} .sub{font-size:12px;color:#758593;margin-bottom:12px;}");
            sb.AppendLine("table.grid{width:100%;border-collapse:separate;border-spacing:0;table-layout:fixed;} td.col{width:50%;vertical-align:top;padding:0 7px 14px 0;} td.colR{padding:0 0 14px 7px;}");
            sb.AppendLine(".card{background:#fff;border:1px solid #d6e4ec;border-radius:8px;padding:10px;height:100%;} .card.fail{background:#fffafa;}");
            sb.AppendLine(".chead{overflow:hidden;margin-bottom:7px;} .name{float:left;font-size:12px;font-weight:bold;color:#22313f;max-width:73%;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;} .plan{float:right;font-size:10px;border-radius:9px;padding:2px 8px;font-weight:bold;background:#e6f8f1;color:#138b70;border:1px solid #a6dfcf;} .plan.team{background:#f0eafd;color:#7250b8;border-color:#cdb9f3;}");
            sb.AppendLine(".thumb{height:205px;border:1px solid #dbe7ee;border-radius:6px;background:#eaf6fb;overflow:hidden;margin-bottom:8px;text-align:center;} .thumb svg{width:100%;height:100%;display:block;}");
            sb.AppendLine(".textbox{background:#f7fafc;text-align:left;padding:10px;overflow:hidden;} .textbox.fail{background:#fdf0ef;border-color:#f1c7c1;}");
            sb.AppendLine(".big{font-size:16px;font-weight:bold;color:#c4483a;margin:4px 0 2px;} .big.ok{color:#12856d;} .snippet{font-family:Consolas,monospace;font-size:11px;line-height:1.55;white-space:pre-wrap;word-break:break-word;color:#3a4d5e;}");
            sb.AppendLine(".statusline{margin-top:2px;overflow:hidden;} .status{display:inline-block;font-size:11px;border-radius:4px;padding:2px 8px;background:#ebf8f2;color:#12856d;border:1px solid #b9e5d8;} .status.bad{background:#fdeceb;color:#c44739;border-color:#f1c1bc;} .lat{float:right;font-size:12px;color:#35495b;font-weight:bold;padding-top:2px;}");
            sb.AppendLine(".meta{font-size:11px;color:#758593;margin-top:6px;line-height:1.55;} .meta b{color:#42566a;}");
            sb.AppendLine("</style></head><body><div class=\"wrap\">");
            sb.AppendLine("<h1>测智历史画廊</h1><div class=\"sub\">" + HtmlEnc(b.Time ?? "") + " · " + HtmlEnc(b.ModeLabel ?? ModeText(b.Mode)) +
                (string.IsNullOrEmpty(b.Model) ? "" : (" · 模型 " + HtmlEnc(b.Model))) +
                (string.IsNullOrEmpty(b.Effort) ? "" : (" · 档位 " + HtmlEnc(b.Effort))) +
                " · 共 " + (b.Results != null ? b.Results.Count : 0) + " 个账号 · 成功 " + succ + " / 失败 " + fail + "</div>");
            sb.AppendLine("<table class=\"grid\"><tr>");
            int n = 0;
            if (b.Results != null)
            {
                foreach (var r in b.Results)
                {
                    if (r == null) continue;
                    if (n > 0 && n % 2 == 0) sb.AppendLine("</tr><tr>");
                    sb.AppendLine("<td class=\"col" + (n % 2 == 1 ? "R" : "") + "\">" + BuildCard(r) + "</td>");
                    n++;
                }
            }
            if (n % 2 == 1) sb.AppendLine("<td class=\"colR\"></td>");
            sb.AppendLine("</tr></table></div></body></html>");
            return sb.ToString();
        }

        static string BuildCard(IntelHistoryResult r)
        {
            string mode = (r.TestMode ?? "").ToLowerInvariant();
            bool fail = !r.Ok;
            var sb = new StringBuilder();
            sb.Append("<div class=\"card" + (fail ? " fail" : "") + "\">");
            sb.Append("<div class=\"chead\"><span class=\"name\">" + HtmlEnc(r.Label ?? "") + "</span><span class=\"plan" + (string.Equals(r.Plan, "TEAM", StringComparison.OrdinalIgnoreCase) ? " team" : "") + "\">" + HtmlEnc(string.IsNullOrEmpty(r.Plan) ? "—" : r.Plan) + "</span></div>");
            string svg = NormalizeSvgForPreview(r.SvgCode);
            if (!string.IsNullOrEmpty(svg))
            {
                sb.Append("<div class=\"thumb\">" + svg + "</div>");
            }
            else
            {
                string title = string.IsNullOrEmpty(r.VerdictLabel) ? (fail ? "失败" : "已完成") : r.VerdictLabel;
                string bodyText = "";
                if (fail)
                {
                    bodyText = !string.IsNullOrEmpty(r.Detail) ? r.Detail : (!string.IsNullOrEmpty(r.Reply) ? r.Reply : "未返回详细错误");
                }
                else if (mode == "logic")
                {
                    bodyText = "逻辑结论：" + (r.LogicPassed.HasValue ? (r.LogicPassed.Value ? "通过" : "未通过") : "—") +
                        (string.IsNullOrEmpty(r.LogicAnswer) ? "" : ("\n答案：" + r.LogicAnswer)) +
                        (!string.IsNullOrEmpty(r.Detail) ? ("\n" + r.Detail) : "");
                }
                else if (mode == "fingerprint")
                {
                    bodyText = (!string.IsNullOrEmpty(r.Model) ? "预测模型：" + r.Model + "\n" : "") +
                        (!string.IsNullOrEmpty(r.Detail) ? r.Detail : (!string.IsNullOrEmpty(r.Reply) ? r.Reply : ""));
                }
                else if (mode == "pow")
                {
                    bodyText = "PoW：" + (string.IsNullOrEmpty(r.PowLabel) ? "—" : r.PowLabel) +
                        (!string.IsNullOrEmpty(r.Detail) ? ("\n" + r.Detail) : "");
                }
                else
                {
                    bodyText = !string.IsNullOrEmpty(r.Reply) ? r.Reply : (r.Detail ?? "");
                }
                if (bodyText.Length > 1100) bodyText = bodyText.Substring(0, 1100) + "\n…";
                sb.Append("<div class=\"thumb textbox" + (fail ? " fail" : "") + "\"><div class=\"big" + (fail ? "" : " ok") + "\">" + HtmlEnc(title) + "</div><div class=\"snippet\">" + HtmlEnc(bodyText) + "</div></div>");
            }
            sb.Append("<div class=\"statusline\"><span class=\"status" + (fail ? " bad" : "") + "\">" + HtmlEnc(fail ? "失败" : "已完成") + "</span><span class=\"lat\">" + (r.LatencyMs / 1000.0).ToString("0.0") + "s</span></div>");
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(r.Model)) parts.Add("模型 " + HtmlEnc(r.Model));
            if (r.ReasoningTokens > 0 || r.OutputTokens > 0) parts.Add("推理 " + r.ReasoningTokens + " / 输出 " + r.OutputTokens + " Token");
            if (!string.IsNullOrEmpty(r.PowLabel) && r.PowLabel != "—") parts.Add("PoW " + HtmlEnc(r.PowLabel));
            if (!string.IsNullOrEmpty(r.VerdictLabel) && !fail) parts.Add(HtmlEnc(r.VerdictLabel));
            sb.Append("<div class=\"meta\">" + (parts.Count > 0 ? string.Join(" · ", parts.ToArray()) : "—") + "</div>");
            sb.Append("</div>");
            return sb.ToString();
        }
    }
}
