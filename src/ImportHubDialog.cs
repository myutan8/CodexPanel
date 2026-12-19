// ImportHubDialog.cs —— 三合一账号导入中心（粘贴/文件万能导入 + 账号密码2FA批量协议导入 + OAuth无痕浏览器授权）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CodexPanel
{
    internal sealed class ImportHubDialog : Form
    {
        readonly CodexService _svc;
        readonly Action _onAccountsUpdated;

        ModernButton _tabPaste;
        ModernButton _tabPassword;
        ModernButton _tabOAuth;
        Panel _panePaste;
        Panel _panePassword;
        Panel _paneOAuth;

        // Tab 0: 粘贴 / 文件万能导入
        TextBox _txtUniversal;
        Panel _examplePanel;
        Label _lblExampleToggle;
        bool _exampleExpanded;
        ModernButton _btnParseImport;

        // Tab 1: 账号密码 + 2FA 批量导入（Edge/Chrome 无痕自动填表 或 协议通道）
        TextBox _txtPwdLines;
        DarkDropdown _cmbPwdMode;
        ModernInputBox _txtPwdProxy;
        DarkDropdown _cmbPwdLocale;
        DarkStepper _numMinDelay;
        DarkStepper _numMaxDelay;
        ModernButton _btnRunBatch;
        ModernButton _btnStopBatch;

        // Tab 2: OAuth 无痕浏览器授权
        DarkDropdown _cmbBrowser;
        ModernInputBox _txtOAuthLabel;
        ModernInputBox _txtOAuthProxy;
        ModernButton _btnStartOAuth;
        ModernButton _btnCopyUrl;
        ModernInputBox _txtManualCallback;
        ModernButton _btnManualSubmit;
        Label _lblOAuthState;
        OAuthSession _oauth;

        // 底部共用进度条 + 日志
        ModernProgressBar _progress;
        TextBox _txtLog;
        bool _logPlaceholderActive = true;

        Process _helperProc;
        readonly object _procLock = new object();
        volatile bool _busy;
        public int ImportedTotal { get; private set; }

        public ImportHubDialog(CodexService svc, int initialTab, Action onAccountsUpdated)
        {
            _svc = svc;
            _onAccountsUpdated = onAccountsUpdated;

            Text = "导入账号 · 支持多格式 / 账号密码 2FA / OAuth 无痕授权";
            Theme.ApplyResponsiveWindowBounds(this, 820, 670, 680, 520);
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.BgCanvas;
            ForeColor = Theme.TextPrimary;
            Font = Theme.FBody;
            AutoScaleMode = AutoScaleMode.None;
            Theme.ApplyDarkTitleBar(this);
            Theme.ApplyDialogIcon(this);

            BuildUi();
            SwitchTab(initialTab);

            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (_busy)
                {
                    e.Cancel = true;
                    MessageBox.Show(this, "后台导入任务正在运行，请先点「停止」或等待完成。", "导入账号",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                CloseOAuthSession();
            };
        }

        void BuildUi()
        {
            var head = Theme.CreateDialogHeader(
                "导入账号中心",
                "支持多格式授权文件秒导、账号密码 + 2FA（Edge 无痕自动填表 / 协议）与无痕浏览器 OAuth 授权",
                null);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(18, 12, 18, 10)
            };
            Theme.EnableDoubleBuffer(root);
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(54)));  // Tabs card
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));           // Active tab content
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(26)));  // Progress bar
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(136))); // Log drawer

            // 1. 顶部圆角 3 页签切换条
            var tabInner = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                WrapContents = false,
                BackColor = Theme.BgCard,
                Padding = new Padding(0),
                Margin = new Padding(0)
            };
            _tabPaste = new ModernButton("粘贴 / 文件导入", ButtonVariant.Secondary, 138) { CornerRadius = 7, Height = Theme.S(32), Margin = Theme.Pad(0, 0, 8, 0) };
            _tabPassword = new ModernButton("账号密码 + 2FA 导入", ButtonVariant.Secondary, 170) { CornerRadius = 7, Height = Theme.S(32), Margin = Theme.Pad(0, 0, 8, 0) };
            _tabOAuth = new ModernButton("浏览器单个 OAuth 授权", ButtonVariant.Secondary, 206) { CornerRadius = 7, Height = Theme.S(32), Margin = new Padding(0) };

            _tabPaste.Click += delegate { SwitchTab(0); };
            _tabPassword.Click += delegate { SwitchTab(1); };
            _tabOAuth.Click += delegate { SwitchTab(2); };
            tabInner.Controls.AddRange(new Control[] { _tabPaste, _tabPassword, _tabOAuth });
            var tabCard = Theme.WrapRoundedBox(tabInner, Theme.BgCard, Theme.Border, 9, Theme.Pad(6, 5, 6, 5));
            tabCard.Margin = Theme.Pad(0, 0, 0, 8);
            root.Controls.Add(tabCard, 0, 0);

            // 2. 中部内容区
            var host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas, Padding = Theme.Pad(0, 2, 0, 6) };
            _panePaste = BuildPasteTab();
            _panePassword = BuildPasswordTab();
            _paneOAuth = BuildOAuthTab();
            host.Controls.AddRange(new Control[] { _panePaste, _panePassword, _paneOAuth });
            root.Controls.Add(host, 0, 1);

            // 3. 进度条
            _progress = new ModernProgressBar { Dock = DockStyle.Fill, Margin = Theme.Pad(0, 2, 0, 4) };
            _progress.SetProgress(0, 1, "就绪 · 可随时导入多个账号", false);
            root.Controls.Add(_progress, 0, 2);

            // 4. 圆角执行日志抽屉（明确标识「执行日志（只读）」，避免误以为是输入框）
            var logInner = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgTerminal };
            var logHead = new Panel { Dock = DockStyle.Top, Height = Theme.S(24), BackColor = Theme.BgHeader };
            logHead.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var pen = new Pen(Theme.Border, 1f))
                    e.Graphics.DrawLine(pen, 0, logHead.Height - 1, logHead.Width, logHead.Height - 1);
            };
            logHead.Controls.Add(new Label
            {
                Text = "  执行日志（只读 · 实时显示导入进度与结果）",
                ForeColor = Theme.TextSecondary,
                Font = Theme.FTiny,
                AutoSize = true,
                Location = new Point(Theme.S(2), Theme.S(5))
            });
            var lnkClearLog = new LinkLabel
            {
                Text = "清空日志",
                LinkColor = Theme.TextMuted,
                ActiveLinkColor = Theme.Sky,
                Font = Theme.FTiny,
                AutoSize = true,
                Dock = DockStyle.Right,
                Padding = Theme.Pad(0, 5, 10, 0)
            };
            lnkClearLog.Click += delegate
            {
                _logPlaceholderActive = true;
                _txtLog.ForeColor = Theme.TextMuted;
                _txtLog.Text = "（执行日志区 · 仅展示导入过程与结果，请勿在此填写内容）";
            };
            logHead.Controls.Add(lnkClearLog);

            _txtLog = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                TabStop = false,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                BackColor = Theme.BgTerminal,
                ForeColor = Theme.TextMuted,
                BorderStyle = BorderStyle.None,
                Font = Theme.FMonoSmall,
                Text = "（执行日志区 · 仅展示导入过程与结果，请勿在此填写内容）"
            };
            var logBodyWrap = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgTerminal, Padding = Theme.Pad(10, 6, 6, 6) };
            logBodyWrap.Controls.Add(_txtLog);
            logInner.Controls.Add(logBodyWrap);
            logInner.Controls.Add(logHead);
            var logShell = Theme.WrapRoundedBox(logInner, Theme.BgTerminal, Theme.BorderStrong, 9, new Padding(1));
            logShell.Margin = Theme.Pad(0, 2, 0, 2);
            root.Controls.Add(logShell, 0, 3);

            // 5. 统一 Antigravity 底部栏
            var footer = Theme.CreateDialogFooter(62);
            var foot = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            foot.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var lblTip = new Label
            {
                Text = "所有导入仅添加账号存档，不会覆盖您当前正在使用的 Codex 登录态。",
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            var btnClose = new ModernButton("完成并关闭", ButtonVariant.Secondary, 106) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(10, 0, 0, 0) };
            btnClose.Click += delegate { Close(); };
            foot.Controls.Add(lblTip, 0, 0);
            foot.Controls.Add(btnClose, 1, 0);
            footer.Controls.Add(foot);

            CancelButton = btnClose;
            Controls.Add(root);
            Controls.Add(head);
            Controls.Add(footer);
        }

        // ────────────────────────────── Tab 0: 万能粘贴 / 文件导入 ──────────────────────────────

        Panel BuildPasteTab()
        {
            var p = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = Theme.BgCanvas
            };
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            p.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            p.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            p.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            p.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(44)));

            p.Controls.Add(new Label
            {
                Text = "粘贴 auth.json、Agent Identity、账号 JSON、Sub2API JSON、accessToken、个人访问令牌 at-...、refresh_token 或 邮箱----密码----2FA。",
                ForeColor = Theme.TextPrimary,
                Font = Theme.FBody,
                AutoSize = true,
                Margin = Theme.Pad(0, 2, 0, 8)
            }, 0, 0);

            // 可折叠示例条（参照截图 1）
            var accBox = new Panel { Dock = DockStyle.Top, AutoSize = true, BackColor = Theme.BgCard, Padding = Theme.Pad(12, 8, 12, 8), Margin = Theme.Pad(0, 0, 0, 8) };
            accBox.Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var path = Theme.RoundRect(new RectangleF(0.5f, 0.5f, accBox.Width - 1.5f, accBox.Height - 1.5f), Theme.Sf(8f)))
                using (var pen = new Pen(Theme.BorderStrong, 1f))
                    e.Graphics.DrawPath(pen, path);
            };
            var accStack = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Theme.BgCard };
            _lblExampleToggle = new Label
            {
                Text = "▸ 必填字段与示例（点击展开）",
                ForeColor = Theme.TextSecondary,
                Font = Theme.FSmall,
                AutoSize = true,
                Cursor = Cursors.Hand
            };
            _examplePanel = new Panel { Visible = false, AutoSize = true, BackColor = Theme.BgCard, Padding = Theme.Pad(0, 6, 0, 2) };
            _examplePanel.Controls.Add(new Label
            {
                Text =
                    "• 官方 auth.json / Agent Identity / Cockpit 数组 / Sub2API {\"accounts\":[...]}：含 id_token + access_token + refresh_token 即可离线秒导\n" +
                    "• 纯 refresh_token（每行一个 rt_... 或 {\"refresh_token\":\"rt_...\"}）：自动调用官方 oauth/token 换取完整凭据并探测配额\n" +
                    "• 纯 accessToken（eyJ...）或个人令牌（at-...）：自动导入并标记「仅 AT」状态\n" +
                    "• 邮箱----密码----2FA：自动识别并走 Codex OAuth 协议批量登录生成完整切号存档",
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                AutoSize = true
            });
            _lblExampleToggle.Click += delegate
            {
                _exampleExpanded = !_exampleExpanded;
                _examplePanel.Visible = _exampleExpanded;
                _lblExampleToggle.Text = _exampleExpanded ? "▾ 必填字段与示例（点击收起）" : "▸ 必填字段与示例（点击展开）";
            };
            accStack.Controls.Add(_lblExampleToggle);
            accStack.Controls.Add(_examplePanel);
            accBox.Controls.Add(accStack);
            p.Controls.Add(accBox, 0, 1);

            _txtUniversal = new TextBox
            {
                Multiline = true,
                MaxLength = 0,
                ScrollBars = ScrollBars.Both,
                AcceptsReturn = true,
                Dock = DockStyle.Fill,
                BackColor = Theme.BgInput,
                ForeColor = Theme.TextPrimary,
                BorderStyle = BorderStyle.None,
                Font = Theme.FMonoSmall
            };
            var txtShell = Theme.WrapRoundedBox(_txtUniversal, Theme.BgInput, Theme.BorderStrong, 9, Theme.Pad(10, 8, 8, 8));
            txtShell.Margin = Theme.Pad(0, 0, 0, 8);
            p.Controls.Add(txtShell, 0, 2);

            var btnBar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, BackColor = Theme.BgCanvas, Padding = Theme.Pad(0, 4, 0, 0) };
            _btnParseImport = new ModernButton("解析并导入", ButtonVariant.Primary, 114) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(8, 0, 0, 0) };
            _btnParseImport.Click += delegate { RunUniversalImport(); };
            var btnPasteClip = new ModernButton("从剪贴板粘贴", ButtonVariant.Secondary, 112) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(8, 0, 0, 0) };
            btnPasteClip.Click += delegate { try { _txtUniversal.Text = Clipboard.GetText(); } catch { } };
            var btnPickFolder = new ModernButton("选择文件夹导入…", ButtonVariant.Secondary, 130) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(8, 0, 0, 0) };
            btnPickFolder.Click += delegate { ImportUniversalFolder(); };
            var btnPickFiles = new ModernButton("选择 JSON / TXT 文件…", ButtonVariant.Secondary, 152) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
            btnPickFiles.Click += delegate { ImportUniversalFiles(); };

            btnBar.Controls.Add(_btnParseImport);
            btnBar.Controls.Add(btnPasteClip);
            btnBar.Controls.Add(btnPickFolder);
            btnBar.Controls.Add(btnPickFiles);
            p.Controls.Add(btnBar, 0, 3);
            return p;
        }

        // ────────────────────────────── Tab 1: 账号密码 + 2FA 批量导入 ──────────────────────────────

        Panel BuildPasswordTab()
        {
            var p = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                BackColor = Theme.BgCanvas
            };
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            p.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            p.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            p.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(36)));
            p.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(36)));
            p.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(42)));

            p.Controls.Add(new Label
            {
                Text = "每行一条：邮箱----密码----2FA（兼容 : / | / Tab 与 otpauth://）· 默认启动本机 Edge 无痕窗口自动填表完成官方 OAuth 授权，逐号独立隔离并自动获取配额与到期时间",
                ForeColor = Theme.TextSecondary,
                Font = Theme.FTiny,
                AutoSize = true,
                Margin = Theme.Pad(0, 2, 0, 6)
            }, 0, 0);

            _txtPwdLines = new TextBox
            {
                Multiline = true,
                MaxLength = 0,
                ScrollBars = ScrollBars.Vertical,
                AcceptsReturn = true,
                Dock = DockStyle.Fill,
                BackColor = Theme.BgInput,
                ForeColor = Theme.TextPrimary,
                BorderStyle = BorderStyle.None,
                Font = Theme.FMonoSmall
            };
            var shell = Theme.WrapRoundedBox(_txtPwdLines, Theme.BgInput, Theme.BorderStrong, 9, Theme.Pad(10, 8, 8, 8));
            shell.Margin = Theme.Pad(0, 0, 0, 6);
            p.Controls.Add(shell, 0, 1);

            // 参数条第 1 行：导入方式 + 代理
            var cfg1 = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.BgCanvas, Padding = Theme.Pad(0, 2, 0, 0) };
            cfg1.Controls.Add(new Label { Text = "方式", ForeColor = Theme.Emerald, Font = Theme.FSmallBold, AutoSize = true, Margin = Theme.Pad(0, 5, 5, 0) });
            _cmbPwdMode = new DarkDropdown { Size = Theme.Sz(262, 28), Font = Theme.FSmallBold, AccentColor = Theme.Emerald, Margin = Theme.Pad(0, 0, 14, 0) };
            _cmbPwdMode.SetItems(new[]
            {
                "Edge 无痕自动填表 OAuth（推荐 · 更稳）",
                "Chrome 无痕自动填表 OAuth（更稳）",
                "协议通道（无界面 · 极速）"
            }, 0);
            _cmbPwdMode.SelectedIndexChanged += delegate
            {
                _cmbPwdMode.AccentColor = _cmbPwdMode.SelectedIndex == 2 ? Theme.Sky : Theme.Emerald;
            };
            cfg1.Controls.Add(_cmbPwdMode);

            cfg1.Controls.Add(new Label { Text = "代理", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 7, 4, 0) });
            _txtPwdProxy = new ModernInputBox { Text = _svc.Settings.DefaultProxy ?? "", Placeholder = "留空跟随系统代理", Size = Theme.Sz(230, 28), Margin = new Padding(0) };
            cfg1.Controls.Add(_txtPwdProxy);
            p.Controls.Add(cfg1, 0, 2);

            // 参数条第 2 行：指纹 + 间隔 + 验证提示
            var cfg2 = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.BgCanvas, Padding = Theme.Pad(0, 2, 0, 0) };
            cfg2.Controls.Add(new Label { Text = "指纹", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 7, 4, 0) });
            _cmbPwdLocale = new DarkDropdown { Size = Theme.Sz(122, 28), Font = Theme.FTiny, Margin = Theme.Pad(0, 0, 12, 0) };
            _cmbPwdLocale.SetItems(new[] { "自动（跟代理）", "us", "jp", "sg", "gb", "de", "tw", "hk" }, 0);
            if (!string.IsNullOrEmpty(_svc.Settings.DefaultLocale) && !string.Equals(_svc.Settings.DefaultLocale, "auto", StringComparison.OrdinalIgnoreCase))
                _cmbPwdLocale.SelectByValue(_svc.Settings.DefaultLocale);
            cfg2.Controls.Add(_cmbPwdLocale);

            cfg2.Controls.Add(new Label { Text = "请求间隔(秒)", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 7, 4, 0) });
            _numMinDelay = new DarkStepper(0, 60, (int)Math.Round(_svc.Settings.DelayMinSeconds), 1) { Size = Theme.Sz(66, 28), Margin = Theme.Pad(0, 0, 3, 0) };
            _numMaxDelay = new DarkStepper(0, 120, (int)Math.Round(_svc.Settings.DelayMaxSeconds), 1) { Size = Theme.Sz(66, 28), Margin = Theme.Pad(0, 0, 12, 0) };
            cfg2.Controls.Add(_numMinDelay);
            cfg2.Controls.Add(new Label { Text = "~", ForeColor = Theme.TextMuted, AutoSize = true, Margin = Theme.Pad(0, 7, 3, 0) });
            cfg2.Controls.Add(_numMaxDelay);
            cfg2.Controls.Add(new Label { Text = "遇人机/手机验证将暂停，手动完成后自动继续", ForeColor = Theme.TextMuted, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 7, 0, 0) });
            p.Controls.Add(cfg2, 0, 3);

            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, BackColor = Theme.BgCanvas, Padding = Theme.Pad(0, 4, 0, 0) };
            _btnStopBatch = new ModernButton("停止", ButtonVariant.Danger, 72) { CornerRadius = 8, Height = Theme.S(34), Enabled = false, Margin = Theme.Pad(8, 0, 0, 0) };
            _btnStopBatch.Click += delegate { StopHelper(); };
            _btnRunBatch = new ModernButton("批量登录并导入切号存档", ButtonVariant.Primary, 188) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(8, 0, 0, 0) };
            _btnRunBatch.Click += delegate { RunBatchPasswordImport(); };
            var btnLoadTxt = new ModernButton("从 .txt 读取…", ButtonVariant.Secondary, 110) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
            btnLoadTxt.Click += delegate
            {
                using (var dlg = new OpenFileDialog { Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*" })
                    if (dlg.ShowDialog(this) == DialogResult.OK) _txtPwdLines.Text = File.ReadAllText(dlg.FileName, Encoding.UTF8);
            };
            bar.Controls.Add(_btnStopBatch);
            bar.Controls.Add(_btnRunBatch);
            bar.Controls.Add(btnLoadTxt);
            p.Controls.Add(bar, 0, 4);
            return p;
        }

        string SelectedPasswordBrowserMode()
        {
            if (_cmbPwdMode == null) return "edge";
            if (_cmbPwdMode.SelectedIndex == 1) return "chrome";
            if (_cmbPwdMode.SelectedIndex == 2) return "protocol";
            return "edge";
        }

        // ────────────────────────────── Tab 2: OAuth 无痕浏览器授权 ──────────────────────────────

        Panel BuildOAuthTab()
        {
            var card = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCard, Padding = Theme.Pad(18, 16, 18, 16) };
            card.Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var path = Theme.RoundRect(new RectangleF(0.5f, 0.5f, card.Width - 1.5f, card.Height - 1.5f), Theme.Sf(10f)))
                using (var pen = new Pen(Theme.Border, 1f))
                    e.Graphics.DrawPath(pen, path);
            };

            var stack = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 6,
                BackColor = Theme.BgCard
            };
            stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(44)));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(52)));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(34)));
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            stack.Controls.Add(new Label
            {
                Text = "在干净的无痕/隐私浏览器窗口中完成官方 OpenAI Codex OAuth 登录，防多号 Cookie 串号风控。\n登录完成后自动接收一次性本地回调并导入为完整切号存档（不影响当前已登录账号）。",
                ForeColor = Theme.TextSecondary,
                Font = Theme.FSmall,
                AutoSize = true,
                Margin = Theme.Pad(0, 0, 0, 12)
            }, 0, 0);

            var optRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, BackColor = Theme.BgCard, Margin = new Padding(0), Padding = new Padding(0) };
            optRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            optRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(194)));
            optRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            optRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
            optRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
            optRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            optRow.Controls.Add(new Label { Text = "无痕浏览器：", ForeColor = Theme.TextSecondary, AutoSize = true, Margin = Theme.Pad(0, 9, 4, 0) }, 0, 0);
            _cmbBrowser = new DarkDropdown { Dock = DockStyle.Fill, Margin = Theme.Pad(0, 4, 12, 6) };
            _cmbBrowser.SetItems(new[] { "自动无痕浏览器（推荐）", "Chrome 无痕模式", "Edge InPrivate", "系统默认浏览器" }, 0);
            optRow.Controls.Add(_cmbBrowser, 1, 0);

            optRow.Controls.Add(new Label { Text = "标签：", ForeColor = Theme.TextSecondary, AutoSize = true, Margin = Theme.Pad(0, 9, 4, 0) }, 2, 0);
            _txtOAuthLabel = new ModernInputBox { Placeholder = "留空按邮箱自动命名", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 4, 10, 6) };
            optRow.Controls.Add(_txtOAuthLabel, 3, 0);

            _txtOAuthProxy = new ModernInputBox { Text = _svc.Settings.DefaultProxy ?? "", Placeholder = "代理（留空跟随系统）", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 4, 0, 6) };
            optRow.Controls.Add(_txtOAuthProxy, 4, 0);
            stack.Controls.Add(optRow, 0, 1);

            var actRow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.BgCard, Padding = Theme.Pad(0, 6, 0, 0) };
            _btnStartOAuth = new ModernButton("OAuth 授权（打开无痕浏览器）", ButtonVariant.GradientOAuth, 240) { CornerRadius = 8, Height = Theme.S(36), Margin = Theme.Pad(0, 0, 10, 0) };
            _btnStartOAuth.Click += delegate { StartOAuthFlow(); };
            _btnCopyUrl = new ModernButton("复制授权链接", ButtonVariant.Secondary, 118) { CornerRadius = 8, Height = Theme.S(36), Margin = new Padding(0) };
            _btnCopyUrl.Click += delegate
            {
                EnsureOAuthSession();
                try { Clipboard.SetText(_oauth.AuthorizeUrl); AppendLog("已复制 OAuth 授权链接，可粘贴到任意无痕浏览器打开"); } catch { }
            };
            actRow.Controls.Add(_btnStartOAuth);
            actRow.Controls.Add(_btnCopyUrl);
            stack.Controls.Add(actRow, 0, 2);

            _lblOAuthState = new Label
            {
                Text = "尚未发起授权 · 点击上方「OAuth 授权」即可拉起无痕浏览器登录",
                ForeColor = Theme.TextMuted,
                Font = Theme.FSmall,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft
            };
            stack.Controls.Add(_lblOAuthState, 0, 3);

            stack.Controls.Add(new Label
            {
                Text = "备选：如果在其他设备/浏览器完成登录，或 1455 端口被占用，可直接粘贴浏览器跳转后的 localhost 回调 URL：",
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                AutoSize = true,
                Margin = Theme.Pad(0, 10, 0, 6)
            }, 0, 4);

            var manualRow = new TableLayoutPanel { Dock = DockStyle.Top, Height = Theme.S(36), ColumnCount = 2, RowCount = 1, BackColor = Theme.BgCard };
            manualRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            manualRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _txtManualCallback = new ModernInputBox { Placeholder = "粘贴 http://localhost:1455/auth/callback?code=...&state=...", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 2, 8, 2) };
            _btnManualSubmit = new ModernButton("提交回调码", ButtonVariant.Blue, 100) { Height = Theme.S(32), Margin = Theme.Pad(0, 2, 0, 2) };
            _btnManualSubmit.Click += delegate { SubmitManualOAuthCallback(); };
            manualRow.Controls.Add(_txtManualCallback, 0, 0);
            manualRow.Controls.Add(_btnManualSubmit, 1, 0);
            stack.Controls.Add(manualRow, 0, 5);

            card.Controls.Add(stack);
            return card;
        }

        void SwitchTab(int idx)
        {
            _panePaste.Visible = idx == 0;
            _panePassword.Visible = idx == 1;
            _paneOAuth.Visible = idx == 2;
            _tabPaste.Variant = idx == 0 ? ButtonVariant.Blue : ButtonVariant.Secondary;
            _tabPassword.Variant = idx == 1 ? ButtonVariant.Blue : ButtonVariant.Secondary;
            _tabOAuth.Variant = idx == 2 ? ButtonVariant.GradientOAuth : ButtonVariant.Secondary;
        }

        // ────────────────────────────── Tab 0 逻辑 ──────────────────────────────

        void ImportUniversalFiles()
        {
            if (_busy) return;
            using (var dlg = new OpenFileDialog
            {
                Title = "选择账号文件（JSON / JSONL / TXT，可按 Ctrl/Shift 多选）",
                Filter = "账号文件 (*.json;*.jsonl;*.txt)|*.json;*.jsonl;*.txt|所有文件 (*.*)|*.*",
                Multiselect = true
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                ImportFileBatch(dlg.FileNames);
            }
        }

        void ImportUniversalFolder()
        {
            if (_busy) return;
            using (var dlg = new FolderBrowserDialog
            {
                Description = "选择包含多个 .json / .jsonl / .txt 账号文件的目录"
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(dlg.SelectedPath)) return;
                var files = new List<string>();
                try
                {
                    foreach (var ext in new[] { "*.json", "*.jsonl", "*.txt" })
                        files.AddRange(Directory.GetFiles(dlg.SelectedPath, ext, SearchOption.TopDirectoryOnly));
                }
                catch (Exception ex) { AppendLog("扫描目录失败：" + ex.Message); return; }
                if (files.Count == 0) { AppendLog("所选文件夹下未找到 .json / .jsonl / .txt 文件"); return; }
                ImportFileBatch(files.ToArray());
            }
        }

        void ImportFileBatch(string[] filePaths)
        {
            if (_busy || filePaths == null || filePaths.Length == 0) return;
            int okFull = 0, okAt = 0, dup = 0, bad = 0, fileErr = 0;
            var rts = new List<string>();
            var pwdAccs = new List<LoginAccount>();
            // 逐个文件独立解析，避免多行美化 JSON 拼接成非法字符串导致漏导或仅导入第一个
            foreach (var f in filePaths)
            {
                try
                {
                    string content = File.ReadAllText(f, Encoding.UTF8);
                    string fallback = Path.GetFileNameWithoutExtension(f);
                    _svc.ImportUniversalText(content, string.IsNullOrEmpty(fallback) ? "imported" : fallback,
                        ref okFull, ref okAt, ref dup, ref bad, rts, pwdAccs);
                }
                catch (Exception ex)
                {
                    fileErr++;
                    AppendLog("读取文件失败 (" + Path.GetFileName(f) + ")：" + ex.Message);
                }
            }
            FinalizeUniversalImport(filePaths.Length, okFull, okAt, dup, bad + fileErr, rts, pwdAccs);
        }

        void RunUniversalImport()
        {
            if (_busy) return;
            string text = _txtUniversal.Text ?? "";
            if (string.IsNullOrWhiteSpace(text)) { AppendLog("请先粘贴内容或选择文件"); return; }

            int okFull = 0, okAt = 0, dup = 0, bad = 0;
            var rts = new List<string>();
            var pwdAccs = new List<LoginAccount>();
            _svc.ImportUniversalText(text, "imported", ref okFull, ref okAt, ref dup, ref bad, rts, pwdAccs);
            FinalizeUniversalImport(0, okFull, okAt, dup, bad, rts, pwdAccs);
        }

        void FinalizeUniversalImport(int fileCount, int okFull, int okAt, int dup, int bad,
            List<string> rts, List<LoginAccount> pwdAccs)
        {
            if (okFull > 0 || okAt > 0)
            {
                ImportedTotal += okFull + okAt;
                NotifyUpdated();
            }
            string prefix = fileCount > 0 ? ("批量文件解析完成（共 " + fileCount + " 个文件）：") : "本地解析完成：";
            AppendLog(prefix + "完整存档 +" + okFull + "，仅 AT +" + okAt + "，重复跳过 " + dup +
                      (bad > 0 ? "，未识别 " + bad : "") +
                      (rts.Count > 0 ? ("，待联网换取 refresh_token " + rts.Count + " 条") : "") +
                      (pwdAccs.Count > 0 ? ("，识别账号密码2FA " + pwdAccs.Count + " 条") : ""));

            if (rts.Count > 0)
            {
                if (pwdAccs.Count > 0)
                    AppendLog("提示：同时检测到 " + pwdAccs.Count + " 条账号密码/2FA，本次先执行 refresh_token 换取；完成后可切到「账号密码 + 2FA 导入」继续处理。");
                RunRefreshTokenExchange(rts);
            }
            else if (pwdAccs.Count > 0)
            {
                RunCodexOAuthBatch(pwdAccs, _svc.Settings.DefaultProxy ?? "", _svc.Settings.DefaultLocale ?? "auto",
                    _svc.Settings.DelayMinSeconds, _svc.Settings.DelayMaxSeconds, SelectedPasswordBrowserMode());
            }
            else if (okFull + okAt > 0)
            {
                _txtUniversal.Text = "";
                _progress.SetProgress(1, 1, "导入成功：共新增 " + (okFull + okAt) + " 个账号", false);
            }
        }

        // ────────────────────────────── Tab 1 / RT 批处理协议逻辑 ──────────────────────────────

        void RunBatchPasswordImport()
        {
            if (_busy) return;
            string text = _txtPwdLines.Text ?? "";
            var accs = new List<LoginAccount>();
            int bad = 0;
            foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim('\uFEFF', '\u200B', ' ', '\t');
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string[] parts = null;
                if (line.IndexOf("----", StringComparison.Ordinal) >= 0) parts = line.Split(new[] { "----" }, StringSplitOptions.None);
                else if (line.IndexOf('\t') >= 0) parts = line.Split('\t');
                else if (line.IndexOf('|') >= 0) parts = line.Split('|');
                else if (line.IndexOf("otpauth://", StringComparison.OrdinalIgnoreCase) < 0 && line.Split(':').Length == 3) parts = line.Split(':');
                if (parts == null || parts.Length < 3 || !parts[0].Contains("@") || !TotpEngine.IsValidSecret(parts[2]))
                {
                    bad++;
                    AppendLog("跳过无效行：" + (line.Length > 50 ? line.Substring(0, 50) + "…" : line));
                    continue;
                }
                string extra = parts.Length >= 4 ? parts[3].Trim() : "";
                bool isProxy = CodexService.LooksLikeProxy(extra);
                accs.Add(new LoginAccount
                {
                    Email = parts[0].Trim(),
                    Password = parts[1],
                    TotpSecret = TotpEngine.NormalizeSecret(parts[2]),
                    Proxy = isProxy ? extra : "",
                    Note = (!isProxy && extra.Length > 0) ? extra : ""
                });
            }
            if (accs.Count == 0) { AppendLog("没有可导入的有效账号行（需 邮箱----密码----2FA）"); return; }
            if (bad > 0) AppendLog("已忽略 " + bad + " 条格式异常行");
            string localeSel = _cmbPwdLocale.SelectedIndex <= 0 ? "auto" : (_cmbPwdLocale.SelectedText ?? "auto");
            RunCodexOAuthBatch(accs, _txtPwdProxy.Text.Trim(), localeSel, _numMinDelay.Value, Math.Max(_numMinDelay.Value, _numMaxDelay.Value), SelectedPasswordBrowserMode());
        }

        void RunRefreshTokenExchange(List<string> refreshTokens)
        {
            var list = new List<Dictionary<string, object>>();
            for (int i = 0; i < refreshTokens.Count; i++)
            {
                var d = new Dictionary<string, object>();
                d["refresh_token"] = refreshTokens[i];
                d["label"] = "rt_" + (i + 1);
                list.Add(d);
            }
            var req = new Dictionary<string, object>();
            req["op"] = "exchange_refresh_token";
            req["accounts"] = list;
            req["proxy"] = _svc.Settings.DefaultProxy ?? "";
            req["use_system_proxy"] = _svc.Settings.UseSystemProxy;
            var opts = new Dictionary<string, object>();
            opts["delay_min"] = _svc.Settings.DelayMinSeconds;
            opts["delay_max"] = _svc.Settings.DelayMaxSeconds;
            opts["timeout"] = _svc.Settings.RequestTimeoutSeconds;
            opts["circuit_breaker_limit"] = _svc.Settings.CircuitBreakerLimit;
            req["options"] = opts;
            StartHelperBatch("exchange_refresh_token", req, refreshTokens.Count);
        }

        void RunCodexOAuthBatch(List<LoginAccount> accs, string proxy, string locale, double dmin, double dmax, string browserMode)
        {
            bool useBrowser = string.Equals(browserMode, "edge", StringComparison.OrdinalIgnoreCase)
                || string.Equals(browserMode, "chrome", StringComparison.OrdinalIgnoreCase);
            if (useBrowser)
            {
                // 释放本对话框可能占用的 1455 回调端口，供无痕浏览器 OAuth 回调监听使用
                CloseOAuthSession();
                AppendLog("将逐个启动 " + (string.Equals(browserMode, "chrome", StringComparison.OrdinalIgnoreCase) ? "Chrome 无痕" : "Edge InPrivate") + " 窗口自动填表并等待官方 OAuth 回调…");
            }

            // 自动将通过账号密码 + 2FA 导入的凭据同步留底到「提AT/改2fa」，避免后续导出密码/2FA 或重新授权时缺失
            try
            {
                int synced = _svc.UpsertLoginAccounts(accs);
                if (synced > 0)
                {
                    AppendLog("已同步保存 " + synced + " 条账号密码与 2FA 至「提AT/改2fa」列表");
                    Ui(NotifyUpdated);
                }
            }
            catch { AppendLog("本地登录列表读写失败，未同步保存。请检查文件占用和列表格式。"); }

            var list = new List<Dictionary<string, object>>();
            foreach (var a in accs)
            {
                var d = new Dictionary<string, object>();
                d["email"] = a.Email;
                d["password"] = a.Password;
                d["totp_secret"] = a.TotpSecret;
                if (!string.IsNullOrEmpty(a.Proxy)) d["proxy"] = a.Proxy;
                list.Add(d);
            }
            string op = useBrowser ? "codex_oauth_browser" : "codex_oauth_login";
            var req = new Dictionary<string, object>();
            req["op"] = op;
            req["accounts"] = list;
            req["proxy"] = proxy ?? "";
            req["use_system_proxy"] = _svc.Settings.UseSystemProxy;
            var opts = new Dictionary<string, object>();
            opts["locale"] = string.IsNullOrEmpty(locale) ? "auto" : locale;
            opts["delay_min"] = dmin;
            opts["delay_max"] = Math.Max(dmin, dmax);
            opts["timeout"] = _svc.Settings.RequestTimeoutSeconds;
            opts["circuit_breaker_limit"] = _svc.Settings.CircuitBreakerLimit;
            opts["workers"] = Math.Max(1, Math.Min(64, _svc.Settings.Workers));
            if (useBrowser) opts["browser"] = browserMode.ToLowerInvariant();
            var pool = GetProxyPool();
            if (pool.Count > 0) opts["proxy_pool"] = pool;
            req["options"] = opts;
            StartHelperBatch(op, req, accs.Count);
        }

        List<string> GetProxyPool()
        {
            var list = new List<string>();
            foreach (var raw in (_svc.Settings.ProxyPoolText ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string l = raw.Trim();
                if (l.Length > 0 && !l.StartsWith("#")) list.Add(l);
            }
            return list;
        }

        void StartHelperBatch(string op, Dictionary<string, object> req, int total)
        {
            SetBusy(true);
            int done = 0, ok = 0;
            _progress.SetProgress(0, Math.Max(1, total), "准备执行 (" + total + " 个账号)…", false);
            string payload = _svc.SerializeJson(req);

            var th = new Thread(delegate()
            {
                try
                {
                    string script = _svc.FindHelperScript();
                    if (script == null) { AppendLog("找不到 helper\\codexpanel_helper.py"); return; }
                    string err;
                    var proc = _svc.StartPythonHelper(script, out err);
                    if (proc == null) { AppendLog("启动 Python 失败（需 curl_cffi 和 pyotp）：" + err); return; }
                    lock (_procLock) { _helperProc = proc; }
                    var errSb = new StringBuilder();
                    using (proc)
                    {
                    proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) lock (errSb) { errSb.AppendLine(e.Data); }
                    };
                    proc.BeginErrorReadLine();

                    byte[] bytes = new UTF8Encoding(false).GetBytes(payload);
                    proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                    proc.StandardInput.BaseStream.Flush();
                    proc.StandardInput.Close();

                    string line;
                    while ((line = proc.StandardOutput.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        Dictionary<string, object> ev;
                        try { ev = _svc.DeserializeDict(line); } catch { continue; }
                        if (ev == null) continue;
                        string type = CodexService.Str(ev, "type") ?? "";
                        if (type == "log") AppendLog("  " + (CodexService.Str(ev, "email") ?? "") + " · " + (CodexService.Str(ev, "message") ?? ""));
                        else if (type == "fatal") AppendLog("错误：" + (CodexService.Str(ev, "error") ?? ""));
                        else if (type == "circuit_break")
                        {
                            AppendLog("⚡ [防风控熔断] " + (CodexService.Str(ev, "reason") ?? ""));
                            Ui(delegate { _progress.SetProgress(done, Math.Max(1, total), "⚡ 防风控熔断已保护剩余账号", true); });
                        }
                        else if (type == "progress" || type == "stage")
                        {
                            string em = CodexService.Str(ev, "email") ?? "";
                            string st = CodexService.Str(ev, "stage") ?? "";
                            Ui(delegate { _progress.SetProgress(done, Math.Max(1, total), "(" + (done + 1) + "/" + total + ") " + em + " · " + st, false); });
                        }
                        else if (type == "result")
                        {
                            done++;
                            bool rok = CodexService.BoolVal(ev, "ok", false);
                            if (rok)
                            {
                                string at = CodexService.Str(ev, "access_token") ?? "";
                                string idt = CodexService.Str(ev, "id_token") ?? "";
                                string rt = CodexService.Str(ev, "refresh_token") ?? "";
                                string aid = CodexService.Str(ev, "account_id") ?? "";
                                string em = CodexService.Str(ev, "email") ?? "";
                                string plan = CodexService.Str(ev, "plan") ?? "";
                                string fl, fa, serr;
                                bool poolOnly = CodexService.BoolVal(ev, "pool_only", false);
                                if (_svc.SaveImportedTokens("", idt, at, rt, aid, em, plan, true, out fl, out fa, out serr))
                                {
                                    ok++;
                                    ImportedTotal++;
                                    double? u5 = ev.ContainsKey("five_hour_used") && ev["five_hour_used"] != null ? (double?)CodexService.Num(ev["five_hour_used"]) : null;
                                    double? uw = ev.ContainsKey("weekly_used") && ev["weekly_used"] != null ? (double?)CodexService.Num(ev["weekly_used"]) : null;
                                    _svc.UpdateQuotaAndStatus(_svc.GetMetaKeyForLabel(fl), u5, CodexService.Str(ev, "five_hour_resets_at") ?? "",
                                        uw, CodexService.Str(ev, "weekly_resets_at") ?? "",
                                        CodexService.Str(ev, "subscription_until") ?? "",
                                        CodexService.Str(ev, "auth_status") ?? (poolOnly ? "at_only" : "ok"),
                                        CodexService.Str(ev, "auth_detail") ?? "");
                                    if ((op == "codex_oauth_login" || op == "codex_oauth_browser") && !string.IsNullOrEmpty(em) && !string.IsNullOrEmpty(at))
                                    {
                                        try
                                        {
                                            _svc.UpsertLoginAccounts(new[]
                                            {
                                                new LoginAccount
                                                {
                                                    Email = em,
                                                    AccessToken = at,
                                                    Plan = plan,
                                                    Message = poolOnly ? ("已加入号池「" + fl + "」") : ("已转存切号存档「" + fl + "」")
                                                }
                                            });
                                        }
                                        catch { AppendLog("存档已保存，登录列表同步失败。请检查文件占用和列表格式。"); }
                                    }
                                    AppendLog((poolOnly ? "✓ 已加入号池（仅 AT）「" : "✓ 已导入切号存档「") + fl + "」(" + em + " · " + (string.IsNullOrEmpty(plan) ? "—" : plan.ToUpperInvariant()) + ")");
                                    Ui(NotifyUpdated);
                                }
                                else AppendLog("✗ 保存失败 (" + em + ")：" + serr);
                            }
                            else
                            {
                                AppendLog("✗ 失败 (" + (CodexService.Str(ev, "email") ?? CodexService.Str(ev, "label") ?? "") + ")：" + (CodexService.Str(ev, "error") ?? ""));
                            }
                            Ui(delegate { _progress.SetProgress(done, Math.Max(1, total), "已完成 " + done + " / " + total + " · 成功 " + ok, done > ok); });
                        }
                    }
                    proc.WaitForExit();
                    string stderrTxt;
                    lock (errSb) { stderrTxt = errSb.ToString().Trim(); }
                    if (stderrTxt.Length > 0) AppendLog("stderr: " + (stderrTxt.Length > 600 ? stderrTxt.Substring(0, 600) + "…" : stderrTxt));
                    }
                }
                catch (Exception ex) { AppendLog("执行异常：" + ex.Message); }
                finally
                {
                    lock (_procLock) { _helperProc = null; }
                    Ui(delegate { SetBusy(false); });
                }
            }) { IsBackground = true };
            th.Start();
        }

        void StopHelper()
        {
            Process p;
            lock (_procLock) { p = _helperProc; }
            if (p != null) { CodexService.KillProcessTree(p); AppendLog("已中止后台导入进程"); }
        }

        // ────────────────────────────── Tab 2: OAuth 无痕浏览器逻辑 ──────────────────────────────

        void EnsureOAuthSession()
        {
            if (_oauth != null) return;
            var session = new OAuthSession();
            _oauth = session;
            bool listening = session.StartListener(
                delegate(string code) { Ui(delegate { if (_oauth == session) HandleOAuthCode(code); }); },
                delegate(string err) { Ui(delegate
                {
                    if (_oauth != session) return;
                    _lblOAuthState.ForeColor = Theme.Amber;
                    _lblOAuthState.Text = err;
                    AppendLog(err);
                }); });
            if (listening)
            {
                _lblOAuthState.ForeColor = Theme.Sky;
                _lblOAuthState.Text = "● 正在监听 http://localhost:1455/auth/callback，等待无痕浏览器完成登录…";
            }
            else
            {
                _lblOAuthState.ForeColor = Theme.Amber;
                _lblOAuthState.Text = "1455 端口占用（" + _oauth.ListenerError + "）· 仍可登录并在下方手动粘贴回调 URL";
            }
        }

        void CloseOAuthSession()
        {
            if (_oauth != null) { _oauth.Dispose(); _oauth = null; }
        }

        void StartOAuthFlow()
        {
            CloseOAuthSession();
            EnsureOAuthSession();
            string mode = _cmbBrowser.SelectedIndex == 1 ? "chrome" : (_cmbBrowser.SelectedIndex == 2 ? "edge" : (_cmbBrowser.SelectedIndex == 3 ? "default" : "auto"));
            string launched;
            if (OAuthSession.LaunchIncognitoBrowser(_oauth.AuthorizeUrl, mode, out launched))
            {
                AppendLog("已在 " + launched + " 中打开 OpenAI 官方 OAuth 授权页，请在浏览器中完成登录…");
                _progress.SetProgress(1, 3, "等待无痕浏览器 OAuth 授权回调…", false);
            }
            else
            {
                AppendLog("自动打开浏览器失败，请点击「复制授权链接」手动打开");
            }
        }

        void SubmitManualOAuthCallback()
        {
            if (_oauth == null) { AppendLog("请先点击「OAuth 授权」或「复制授权链接」生成本次授权会话"); return; }
            string code = _oauth.ExtractCodeFromManualInput(_txtManualCallback.Text);
            if (string.IsNullOrEmpty(code)) { AppendLog("未找到授权码或授权会话不匹配，请粘贴本次授权的完整回调 URL"); return; }
            HandleOAuthCode(code);
        }

        void HandleOAuthCode(string code)
        {
            if (_oauth == null || _busy) return;
            var session = _oauth;
            string preferredLabel = _txtOAuthLabel.Text.Trim();
            string proxy = _txtOAuthProxy.Text.Trim();
            SetBusy(true);
            _lblOAuthState.ForeColor = Theme.Sky;
            _lblOAuthState.Text = "✓ 已收到 OAuth 授权码，正在换取官方 Codex Token 并探测配额…";
            _progress.SetProgress(2, 3, "正在换取官方 Codex Token…", false);
            AppendLog("已捕获 OAuth 回调，正在向 auth.openai.com/oauth/token 换取完整凭据…");

            var th = new Thread(delegate()
            {
                try
                {
                    string idt, at, rt, err;
                    if (!session.ExchangeCodeForTokens(_svc, code, proxy, _svc.Settings.UseSystemProxy, out idt, out at, out rt, out err))
                    {
                        Ui(delegate
                        {
                            _lblOAuthState.ForeColor = Theme.Red;
                            _lblOAuthState.Text = err;
                            _progress.SetProgress(3, 3, "换取 Token 失败", true);
                            AppendLog("✗ " + err);
                        });
                        return;
                    }
                    string finalLabel, finalAcct, serr;
                    if (!_svc.SaveImportedTokens(preferredLabel, idt, at, rt, "", "", "", true, out finalLabel, out finalAcct, out serr))
                    {
                        Ui(delegate { ShowOAuthFailure("保存存档失败：" + serr); });
                        return;
                    }

                    ImportedTotal++;
                    Ui(delegate
                    {
                        _lblOAuthState.ForeColor = Theme.Emerald;
                        _lblOAuthState.Text = "✓ 授权导入成功：「" + finalLabel + "」已加入切号列表（可再次点击继续授权下一个账号）";
                        _progress.SetProgress(3, 3, "✓ OAuth 导入成功：" + finalLabel, false);
                        _txtOAuthLabel.Text = "";
                        _txtManualCallback.Text = "";
                        AppendLog("✓ OAuth 授权完成！已保存为切号存档「" + finalLabel + "」");
                        NotifyUpdated();
                    });

                    // 顺便尝试异步探测一次该账号的 5h/7d 配额与 Plus 到期时间（不阻断成功提示）
                    ProbeSingleAccountQuotaBestEffort(finalLabel, finalAcct, at, rt, proxy);
                }
                catch (Exception ex)
                {
                    // 后台线程的异常不能交给 WinForms 消息循环，也不要记录原始请求或凭据。
                    string failure = "OAuth 导入未完成（" + ex.GetType().Name + "），请检查存档列表后重试";
                    Ui(delegate { ShowOAuthFailure(failure); });
                }
                finally
                {
                    Ui(delegate
                    {
                        CloseOAuthSession();
                        SetBusy(false);
                    });
                }
            }) { IsBackground = true };
            th.Start();
        }

        void ShowOAuthFailure(string message)
        {
            _lblOAuthState.ForeColor = Theme.Red;
            _lblOAuthState.Text = message;
            _progress.SetProgress(3, 3, "OAuth 导入未完成", true);
            AppendLog("✗ " + message);
        }

        void ProbeSingleAccountQuotaBestEffort(string label, string acctId, string at, string rt, string proxy)
        {
            try
            {
                string script = _svc.FindHelperScript();
                if (script == null) return;
                string err;
                var proc = _svc.StartPythonHelper(script, out err);
                if (proc == null) return;
                using (proc)
                {
                    proc.ErrorDataReceived += delegate { };
                    proc.BeginErrorReadLine();
                    var acc = new Dictionary<string, object>();
                    acc["label"] = label;
                    acc["account_id"] = acctId;
                    acc["access_token"] = at;
                    acc["refresh_token"] = rt;
                    var req = new Dictionary<string, object>();
                    req["op"] = "fetch_quota";
                    req["accounts"] = new List<Dictionary<string, object>> { acc };
                    req["proxy"] = proxy ?? "";
                    req["use_system_proxy"] = _svc.Settings.UseSystemProxy;
                    byte[] bytes = new UTF8Encoding(false).GetBytes(_svc.SerializeJson(req));
                    proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                    proc.StandardInput.BaseStream.Flush();
                    proc.StandardInput.Close();
                    string output = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(20000);
                    foreach (var l in (output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        try
                        {
                            var ev = _svc.DeserializeDict(l);
                            if (ev != null && CodexService.Str(ev, "type") == "result")
                            {
                                double? u5 = ev.ContainsKey("five_hour_used") && ev["five_hour_used"] != null ? (double?)CodexService.Num(ev["five_hour_used"]) : null;
                                double? uw = ev.ContainsKey("weekly_used") && ev["weekly_used"] != null ? (double?)CodexService.Num(ev["weekly_used"]) : null;
                                _svc.UpdateQuotaAndStatus(_svc.GetMetaKeyForLabel(label), u5, CodexService.Str(ev, "five_hour_resets_at") ?? "",
                                    uw, CodexService.Str(ev, "weekly_resets_at") ?? "",
                                    CodexService.Str(ev, "subscription_until") ?? "",
                                    CodexService.Str(ev, "auth_status") ?? "ok",
                                    CodexService.Str(ev, "auth_detail") ?? "");
                                Ui(NotifyUpdated);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        void SetBusy(bool busy)
        {
            _busy = busy;
            _btnParseImport.Enabled = !busy;
            _btnRunBatch.Enabled = !busy;
            _btnStopBatch.Enabled = busy;
            _btnStartOAuth.Enabled = !busy;
            _btnManualSubmit.Enabled = !busy;
        }

        void NotifyUpdated()
        {
            if (_onAccountsUpdated != null) _onAccountsUpdated();
        }

        void Ui(Action act)
        {
            if (IsDisposed) return;
            try { if (InvokeRequired) BeginInvoke(act); else act(); } catch { }
        }

        void AppendLog(string msg)
        {
            Ui(delegate
            {
                if (_logPlaceholderActive)
                {
                    _logPlaceholderActive = false;
                    _txtLog.Text = "";
                    _txtLog.ForeColor = Theme.FgTerminal;
                }
                if (_txtLog.TextLength > 48000)
                {
                    string cur = _txtLog.Text;
                    int cut = cur.IndexOf('\n', cur.Length / 2);
                    _txtLog.Text = cut > 0 ? cur.Substring(cut + 1) : "";
                }
                _txtLog.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + (msg ?? "") + "\r\n");
                _txtLog.SelectionStart = _txtLog.Text.Length;
                _txtLog.ScrollToCaret();
            });
        }
    }
}
