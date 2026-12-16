// Views\DoctorView.cs —— 防封防降智健康自检可视化工作台（支持一键修复本地代理劫持、清理 Cockpit 残留、Python 环境诊断）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CodexPanel
{
    internal sealed class DoctorView : UserControl
    {
        readonly CodexService _svc;
        readonly Action<string, Color> _toast;
        readonly Action _notifyGlobalRefresh;

        Panel _heroPanel;
        FlowLayoutPanel _listPanel;
        AntiBanReport _report;
        List<DoctorItem> _items = new List<DoctorItem>();
        PythonEnvInfo _pyEnv;

        public int WarningCount
        {
            get
            {
                int n = 0;
                foreach (var it in _items)
                    if (it.Severity == CheckSeverity.Warn || it.Severity == CheckSeverity.Error) n++;
                return n;
            }
        }

        public DoctorView(CodexService svc, Action<string, Color> toast, Action notifyGlobalRefresh)
        {
            _svc = svc;
            _toast = toast;
            _notifyGlobalRefresh = notifyGlobalRefresh;
            Dock = DockStyle.Fill;
            BackColor = Theme.BgCanvas;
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
                Padding = Theme.Pad(18, 12, 18, 10)
            };
            Theme.EnableDoubleBuffer(root);
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(54)));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(136)));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // 1. Header
            var head = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas };
            head.Controls.Add(new Label { Text = "防封防降智 · 环境自检", Font = Theme.FTitle, ForeColor = Theme.TextPrimary, AutoSize = true, Location = new Point(0, 0) });
            head.Controls.Add(new Label
            {
                Text = "检测本地代理劫持、客户端并发刷新碰撞、切号频率、Cockpit 残留、存档健康度与 Python 协议助手依赖",
                Font = Theme.FTiny,
                ForeColor = Theme.TextMuted,
                AutoSize = true,
                Location = new Point(2, Theme.S(30))
            });

            var headRight = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgCanvas, Padding = Theme.Pad(0, 4, 0, 0) };
            var btnRescan = new ModernButton("重新全面自检", ButtonVariant.Primary, 110) { Margin = Theme.Pad(0, 0, 6, 0) };
            btnRescan.Click += delegate { RunFullScan(true); };
            var btnCopy = new ModernButton("复制诊断报告", ButtonVariant.Secondary, 104);
            btnCopy.Click += delegate { CopyDiagnosticReport(); };
            headRight.Controls.Add(btnRescan);
            headRight.Controls.Add(btnCopy);
            head.Controls.Add(headRight);
            root.Controls.Add(head, 0, 0);

            // 2. 防封评分 Hero 面板
            _heroPanel = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas, Margin = Theme.Pad(0, 6, 0, 10) };
            Theme.EnableDoubleBuffer(_heroPanel);
            _heroPanel.Paint += HeroPanel_Paint;
            root.Controls.Add(_heroPanel, 0, 1);

            // 3. 诊断项目卡片列表
            _listPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(0, 0, 0, 6)
            };
            Theme.EnableDoubleBuffer(_listPanel);
            _listPanel.Resize += delegate { ResizeCards(); };
            root.Controls.Add(_listPanel, 0, 2);

            Controls.Add(root);
        }

        public void RunFullScan(bool checkPython)
        {
            RunFullScan(checkPython, null, null, null);
        }

        public void RunFullScan(bool checkPython, List<AccountSnapshot> cachedSnaps, QuotaData cachedQuota, AntiBanReport cachedReport)
        {
            List<AccountSnapshot> snaps = cachedSnaps;
            QuotaData quota = cachedQuota;
            if (snaps == null)
            {
                AuthInfo cur;
                snaps = _svc.LoadSnapshots(out cur);
                if (quota == null) quota = _svc.LoadQuota(cur != null ? cur.AccountId : null);
            }
            _report = cachedReport ?? _svc.EvaluateAntiBan(snaps, quota);
            _items = _svc.RunDoctorChecks(_pyEnv, snaps, null);
            RenderCards();
            _heroPanel.Invalidate();

            if (checkPython)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    var env = _svc.CheckPythonEnv();
                    if (IsDisposed) return;
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            _pyEnv = env;
                            _items = _svc.RunDoctorChecks(_pyEnv, snaps, null);
                            RenderCards();
                        }));
                    }
                    catch { }
                });
            }
        }

        public void OnThemeChanged()
        {
            RenderCards();
            _heroPanel.Invalidate();
        }

        void HeroPanel_Paint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            int w = _heroPanel.Width, h = _heroPanel.Height;
            if (w < 100 || h < 60) return;

            var rect = new RectangleF(0.5f, 0.5f, w - 1.5f, h - 1.5f);
            using (var path = Theme.RoundRect(rect, Theme.Sf(11f)))
            using (var fill = new LinearGradientBrush(rect, Theme.BgCardAlt, Theme.BgCard, 15f))
            using (var pen = new Pen(Theme.Border, 1f))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }

            var r = _report ?? new AntiBanReport { Score = 100, Level = "安全防护" };
            Color scColor = r.Score >= 85 ? Theme.Emerald : (r.Score >= 60 ? Theme.Amber : Theme.Red);
            Color scBg = r.Score >= 85 ? Theme.EmeraldBg : (r.Score >= 60 ? Theme.AmberBg : Theme.RedBg);

            float ringSz = Theme.Sf(78f);
            float ringY = (h - ringSz) / 2f;
            var ringRect = new RectangleF(Theme.Sf(20f), ringY, ringSz, ringSz);
            using (var trackPen = new Pen(Theme.TrackBg, Theme.Sf(6.5f)))
                g.DrawEllipse(trackPen, ringRect);
            using (var arcPen = new Pen(scColor, Theme.Sf(6.5f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(arcPen, ringRect, -90f, 360f * (r.Score / 100f));
            using (var bNum = new SolidBrush(scColor))
                g.DrawString(r.Score.ToString(), Theme.FKpiNum, bNum, ringRect, Theme.SfCenter);

            float leftX = Theme.Sf(118f);
            string heroTitle = "防封号 · 防降智核心防护状态";
            using (var bTitle = new SolidBrush(Theme.TextPrimary))
                g.DrawString(heroTitle, Theme.FHeading, bTitle, leftX, Theme.Sf(15f));
            float titleW = g.MeasureString(heroTitle, Theme.FHeading).Width;
            Theme.DrawPill(g, leftX + titleW + Theme.Sf(10f), Theme.Sf(15f), Theme.Sf(22f), r.Level, Theme.FTiny, scBg, scColor, Color.FromArgb(120, scColor));

            string[] names = new[] { "原生直连防降智", "进程锁防刷新碰撞", "切号频率守卫", "无重复身份冲突", "额度安全裕度" };
            bool[] flags = new[] { r.SafeDirect, r.NoRunningClients, r.SwitchFreqSafe, r.NoDuplicateIds, r.QuotaHealthy };
            float px = leftX, py = Theme.Sf(48f);
            float pillH = Theme.Sf(23f);
            for (int i = 0; i < names.Length; i++)
            {
                Color pbg = flags[i] ? Theme.EmeraldBg : Theme.AmberBg;
                Color pfg = flags[i] ? Theme.Emerald : Theme.Amber;
                Color pbd = flags[i] ? Theme.EmeraldBorder : Theme.AmberBorder;
                string txt = (flags[i] ? "✓ " : "▲ ") + names[i];
                float estW = g.MeasureString(txt, Theme.FTiny).Width + Theme.Sf(14f);
                if (px + estW > w - Theme.Sf(16f)) { px = leftX; py += pillH + Theme.Sf(6f); }
                float pw = Theme.DrawPill(g, px, py, pillH, txt, Theme.FTiny, pbg, pfg, pbd);
                px += pw + Theme.Sf(7f);
            }

            string foot = r.Advisories.Count > 0
                ? ("优先建议：" + r.Advisories[0])
                : "当前环境完全符合纯原生防封规范：零反代劫持、零监听端口、切换自动同步 Refresh Token。";
            using (var bFoot = new SolidBrush(r.Advisories.Count > 0 ? Theme.Amber : Theme.TextMuted))
                g.DrawString(foot, Theme.FTiny, bFoot, new RectangleF(leftX, h - Theme.Sf(24f), w - leftX - Theme.Sf(16f), Theme.Sf(18f)), Theme.SfLeftEllipsis);
        }

        void RenderCards()
        {
            _listPanel.SuspendLayout();
            // 释放旧卡片与子控件句柄，避免频繁自检/刷新导致 WinForms GDI/HWND 泄漏
            while (_listPanel.Controls.Count > 0)
            {
                var old = _listPanel.Controls[0];
                _listPanel.Controls.RemoveAt(0);
                old.Dispose();
            }
            int cardW = CalcCardWidth();
            foreach (var it in _items)
                _listPanel.Controls.Add(BuildDoctorCard(it, cardW));
            _listPanel.ResumeLayout();
            ResizeCards();
        }

        int CalcCardWidth()
        {
            int reserve = _listPanel.VerticalScroll.Visible ? Theme.S(6) : Theme.S(2);
            return Math.Max(Theme.S(500), _listPanel.ClientSize.Width - reserve);
        }

        void ResizeCards()
        {
            int cardW = CalcCardWidth();
            foreach (Control c in _listPanel.Controls)
                if (c.Width != cardW) c.Width = cardW;
        }

        Panel BuildDoctorCard(DoctorItem item, int width)
        {
            Color accent = item.Severity == CheckSeverity.Ok ? Theme.Emerald
                : (item.Severity == CheckSeverity.Warn ? Theme.Amber
                : (item.Severity == CheckSeverity.Error ? Theme.Red : Theme.Sky));

            var card = new Panel
            {
                Width = width,
                Height = Theme.S(72),
                BackColor = Theme.BgCard,
                Margin = Theme.Pad(0, 0, 0, 8)
            };
            card.Paint += delegate(object s, PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new RectangleF(0.5f, 0.5f, card.Width - 1.5f, card.Height - 1.5f);
                using (var path = Theme.RoundRect(r, Theme.Sf(10f)))
                {
                    using (var fill = new SolidBrush(Theme.BgCard)) g.FillPath(fill, path);
                    using (var pen = new Pen(Theme.Border, 1f)) g.DrawPath(pen, path);
                }
                using (var barPath = Theme.RoundRect(new RectangleF(Theme.Sf(2f), Theme.Sf(12f), Theme.Sf(3.2f), card.Height - Theme.Sf(24f)), Theme.Sf(1.6f)))
                using (var bar = new SolidBrush(accent))
                    g.FillPath(bar, barPath);
            };

            var lblCat = new Label
            {
                Text = item.Category,
                ForeColor = accent,
                Font = Theme.FTiny,
                AutoSize = true,
                Location = new Point(Theme.S(16), Theme.S(12)),
                BackColor = Theme.BgCard
            };
            int catWidth = TextRenderer.MeasureText(item.Category ?? "", Theme.FTiny).Width;
            var lblTitle = new Label
            {
                Text = item.Title,
                ForeColor = Theme.TextPrimary,
                Font = Theme.FBodyBold,
                AutoSize = true,
                Location = new Point(Theme.S(16) + Math.Max(Theme.S(84), catWidth + Theme.S(14)), Theme.S(10)),
                BackColor = Theme.BgCard
            };
            int rightReserve = !string.IsNullOrEmpty(item.ActionLabel) ? Theme.S(140) : Theme.S(20);
            var lblDetail = new Label
            {
                Text = item.Detail,
                ForeColor = Theme.TextSecondary,
                Font = Theme.FSmall,
                AutoSize = false,
                AutoEllipsis = true,
                Location = new Point(Theme.S(16), Theme.S(39)),
                Size = new Size(Math.Max(Theme.S(200), width - Theme.S(16) - rightReserve), Theme.S(22)),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = Theme.BgCard
            };
            card.Controls.Add(lblCat);
            card.Controls.Add(lblTitle);
            card.Controls.Add(lblDetail);

            if (!string.IsNullOrEmpty(item.ActionLabel))
            {
                var btn = new ModernButton(item.ActionLabel,
                    item.Severity == CheckSeverity.Error ? ButtonVariant.Danger : ButtonVariant.Secondary, 102)
                {
                    Anchor = AnchorStyles.Top | AnchorStyles.Right,
                    Height = Theme.S(30),
                    Font = Theme.FTiny
                };
                btn.Location = new Point(width - btn.Width - Theme.S(14), (card.Height - btn.Height) / 2);
                string tag = item.ActionTag;
                btn.Click += delegate { HandleAction(tag); };
                card.Controls.Add(btn);
            }
            return card;
        }

        void HandleAction(string tag)
        {
            if (tag == "clean_hijack")
            {
                if (MessageBox.Show(FindForm(),
                        "将自动备份 config.toml 后注释其中的本地代理 base_url（127.0.0.1 / localhost），以恢复官方原生直连防降智。\n\n确认执行？",
                        "安全恢复官方直连", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                string msg;
                bool ok = _svc.CleanConfigHijack(out msg);
                _toast(msg, ok ? Theme.Emerald : Theme.Red);
                _notifyGlobalRefresh();
                RunFullScan(false);
            }
            else if (tag == "clean_cockpit")
            {
                if (MessageBox.Show(FindForm(), "删除 .codex 目录下的 .cockpit* / cockpit-* 残留文件？",
                        "清理 Cockpit 残留", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                int n = _svc.CleanCockpitLeftovers();
                _toast("已清理 " + n + " 个 Cockpit 残留文件", Theme.Emerald);
                RunFullScan(false);
            }
            else if (tag == "open_home")
            {
                try { CodexService.StartDetached("explorer.exe", "\"" + _svc.CodexHome + "\"", true); } catch { }
            }
            else if (tag == "open_accs")
            {
                try { _svc.EnsureDirs(); CodexService.StartDetached("explorer.exe", "\"" + _svc.AccDir + "\"", true); } catch { }
            }
            else if (tag == "copy_pip")
            {
                try { Clipboard.SetText("python -m pip install curl_cffi pyotp"); _toast("已复制依赖安装命令", Theme.Emerald); } catch { }
            }
        }

        void CopyDiagnosticReport()
        {
            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            var sb = new StringBuilder();
            sb.AppendLine("=== CodexPanel v" + ver.Major + "." + ver.Minor + "." + ver.Build + " 防封防降智自检报告 ===");
            sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("CODEX_HOME：" + _svc.CodexHome);
            sb.AppendLine("面板数据目录：" + _svc.DataDir);
            if (_report != null)
                sb.AppendLine("防封综合评分：" + _report.Score + " / 100 (" + _report.Level + ")");
            sb.AppendLine();
            foreach (var it in _items)
                sb.AppendLine("[" + it.Severity + "] [" + it.Category + "] " + it.Title + " — " + it.Detail);
            try
            {
                Clipboard.SetText(sb.ToString());
                _toast("已复制诊断报告到剪贴板", Theme.Emerald);
            }
            catch { }
        }
    }
}
