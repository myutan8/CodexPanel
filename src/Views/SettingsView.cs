// Views\SettingsView.cs —— 全自适应流式/表格布局偏好设置与安全边界说明
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace CodexPanel
{
    internal sealed class SettingsView : UserControl
    {
        readonly CodexService _svc;
        readonly Action<string, Color> _toast;
        readonly Action _onSettingsChanged;

        CheckBox _chkGuard;
        CheckBox _chkAutoClose;
        CheckBox _chkAutoLaunch;
        DarkDropdown _cmbLaunchMode;
        DarkStepper _numCooldown;
        DarkStepper _numMax10m;
        DarkStepper _numAutoRefresh;

        CheckBox _chkPrivacy;
        CheckBox _chkMinTray;
        CheckBox _chkCloseTray;
        CheckBox _chkBalloon;
        CheckBox _chkSystemProxy;
        DarkDropdown _cmbTheme;

        ModernInputBox _txtCodexDesktop;
        ModernInputBox _txtCodexExe;
        ModernInputBox _txtPythonExe;
        Label _lblAboutBody;
        Label _lblHomeVal;
        Label _lblDataVal;

        public SettingsView(CodexService svc, Action<string, Color> toast, Action onSettingsChanged)
        {
            _svc = svc;
            _toast = toast;
            _onSettingsChanged = onSettingsChanged;
            Dock = DockStyle.Fill;
            BackColor = Theme.BgCanvas;
            BuildUi();
            LoadFromSettings();
        }

        void BuildUi()
        {
            var outer = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas, AutoScroll = true, Padding = Theme.Pad(18, 12, 18, 14) };
            var stack = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Theme.BgCanvas
            };

            // Header
            var head = new Panel { Height = Theme.S(54), BackColor = Theme.BgCanvas, Margin = Theme.Pad(0, 0, 0, 10) };
            head.Controls.Add(new Label { Text = "偏好设置与安全边界", Font = Theme.FTitle, ForeColor = Theme.TextPrimary, AutoSize = true, Location = new Point(0, 0) });
            head.Controls.Add(new Label { Text = "自定义切号频控策略、隐私脱敏、托盘行为与本地工具链路径", Font = Theme.FTiny, ForeColor = Theme.TextMuted, AutoSize = true, Location = new Point(2, Theme.S(30)) });
            var btnSave = new ModernButton("保存设置", ButtonVariant.Primary, 96) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
            btnSave.Click += delegate { SaveToSettings(); };
            head.Controls.Add(btnSave);
            stack.Controls.Add(head);

            // Card 1: 无缝切号与频控保护
            var c1 = MakeSectionCard("切号登录 Codex · 进程与频控保护");
            _chkAutoClose = new CheckBox { Text = "切号前自动优雅关闭运行中的 Codex（退出回写最新 Refresh Token，防止碰撞失效）", AutoSize = true, ForeColor = Theme.TextPrimary, Margin = Theme.Pad(0, 2, 0, 6) };
            _chkAutoLaunch = new CheckBox { Text = "切号 / 回滚完成后立即启动 Codex 登录新账号（无缝切换生效）", AutoSize = true, ForeColor = Theme.TextPrimary, Margin = Theme.Pad(0, 0, 0, 8) };
            c1.Controls.Add(_chkAutoClose);
            c1.Controls.Add(_chkAutoLaunch);

            var launchRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = Theme.BgCard, Margin = Theme.Pad(0, 0, 0, 8) };
            launchRow.Controls.Add(new Label { Text = "切号后启动目标：", AutoSize = true, ForeColor = Theme.TextSecondary, Margin = Theme.Pad(0, 6, 6, 4) });
            _cmbLaunchMode = new DarkDropdown { Size = Theme.Sz(300, 30), Margin = Theme.Pad(0, 0, 0, 4) };
            _cmbLaunchMode.SetItems(new[] { "Codex 桌面应用（推荐，自动识别 MSIX）", "Codex CLI 终端（codex.exe）", "同时启动桌面应用 + CLI", "仅切换存档（不自动启动）" }, 0);
            launchRow.Controls.Add(_cmbLaunchMode);
            c1.Controls.Add(launchRow);

            _chkGuard = new CheckBox { Text = "启用高频切号冷却提醒（避免短时间频繁切号触发频控）", AutoSize = true, ForeColor = Theme.TextPrimary, Margin = Theme.Pad(0, 2, 0, 8) };
            c1.Controls.Add(_chkGuard);

            var c1Row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = Theme.BgCard, Margin = Theme.Pad(0, 0, 0, 6) };
            c1Row.Controls.Add(new Label { Text = "切号冷却间隔(秒)：", AutoSize = true, ForeColor = Theme.TextSecondary, Margin = Theme.Pad(0, 5, 4, 4) });
            _numCooldown = new DarkStepper(0, 600, 60, 10) { Size = Theme.Sz(84, 28), Margin = Theme.Pad(0, 0, 18, 4) };
            c1Row.Controls.Add(_numCooldown);

            c1Row.Controls.Add(new Label { Text = "10分钟建议切号上限：", AutoSize = true, ForeColor = Theme.TextSecondary, Margin = Theme.Pad(0, 5, 4, 4) });
            _numMax10m = new DarkStepper(1, 30, 3, 1) { Size = Theme.Sz(74, 28), Margin = Theme.Pad(0, 0, 18, 4) };
            c1Row.Controls.Add(_numMax10m);

            c1Row.Controls.Add(new Label { Text = "本地界面刷新周期(秒,0关，仅重绘/不联网)：", AutoSize = true, ForeColor = Theme.TextSecondary, Margin = Theme.Pad(0, 5, 4, 4) });
            _numAutoRefresh = new DarkStepper(0, 600, 30, 10) { Size = Theme.Sz(84, 28), Margin = Theme.Pad(0, 0, 0, 4) };
            c1Row.Controls.Add(_numAutoRefresh);
            c1.Controls.Add(c1Row);

            var lblC1Note = new Label
            {
                Text = "说明：切号前始终执行客户端进程锁检测 + 自动回写最新 Refresh Token，并保留 _last.json 一键回滚点。客户端运行时每 10 秒自动读取本机会话同步当前账号额度（零网络请求）。",
                AutoSize = true,
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                Margin = Theme.Pad(0, 2, 0, 0)
            };
            c1.Controls.Add(lblC1Note);
            stack.Controls.Add(c1);

            // Card 1.5: 网络代理（默认跟随 Windows 系统代理）
            var cNet = MakeSectionCard("网络代理 · 默认跟随 Windows 系统代理");
            _chkSystemProxy = new CheckBox
            {
                Text = "默认跟随 Windows 系统代理（Clash / FlClash / v2rayN 等开启「系统代理」后无需再手动填代理；也兼容 HTTPS_PROXY / HTTP_PROXY 环境变量）",
                AutoSize = true,
                ForeColor = Theme.TextPrimary,
                Margin = Theme.Pad(0, 2, 0, 6)
            };
            cNet.Controls.Add(_chkSystemProxy);
            var lblNetNote = new Label
            {
                Text = "说明：手动填写的代理（如 127.0.0.1:7890）始终优先；留空时若勾选本项则跟随系统代理，否则直连。仅当系统只配置了 PAC 自动脚本、未设置固定端口时无法自动识别。",
                AutoSize = true,
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                Margin = Theme.Pad(0, 2, 0, 0)
            };
            cNet.Controls.Add(lblNetNote);
            stack.Controls.Add(cNet);

            // Card 2: 外观主题、托盘与隐私模式
            var c2 = MakeSectionCard("外观主题 · 托盘与隐私保护");
            var themeRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = Theme.BgCard, Margin = Theme.Pad(0, 0, 0, 8) };
            themeRow.Controls.Add(new Label { Text = "界面主题：", AutoSize = true, ForeColor = Theme.TextSecondary, Margin = Theme.Pad(0, 6, 6, 4) });
            _cmbTheme = new DarkDropdown { Size = Theme.Sz(140, 30), Margin = Theme.Pad(0, 0, 0, 4) };
            _cmbTheme.SetItems(new[] { "Dark", "Light" }, 0);
            themeRow.Controls.Add(_cmbTheme);
            c2.Controls.Add(themeRow);

            _chkPrivacy = new CheckBox { Text = "开启隐私脱敏模式（隐藏邮箱、密钥、Token 与本机用户名路径，适合截图/录屏）", AutoSize = true, ForeColor = Theme.TextPrimary, Margin = Theme.Pad(0, 2, 0, 6) };
            _chkMinTray = new CheckBox { Text = "最小化窗口时隐藏到系统托盘（默认关闭：最小化保留任务栏图标，点击任务栏即可还原；开启后需从托盘双击恢复）", AutoSize = true, ForeColor = Theme.TextPrimary, Margin = Theme.Pad(0, 0, 0, 6) };
            _chkCloseTray = new CheckBox { Text = "点击关闭按钮时最小化到托盘（需从托盘右键「退出程序」关闭）", AutoSize = true, ForeColor = Theme.TextPrimary, Margin = Theme.Pad(0, 0, 0, 6) };
            _chkBalloon = new CheckBox { Text = "最小化到托盘时显示系统气泡提示", AutoSize = true, ForeColor = Theme.TextSecondary, Margin = new Padding(0) };
            c2.Controls.AddRange(new Control[] { _chkPrivacy, _chkMinTray, _chkCloseTray, _chkBalloon });
            stack.Controls.Add(c2);

            // Card 3: 路径与数据目录
            var c3 = MakeSectionCard("本地路径与数据目录");
            var pathGrid = new TableLayoutPanel
            {
                AutoSize = true,
                ColumnCount = 4,
                RowCount = 5,
                BackColor = Theme.BgCard,
                Margin = Theme.Pad(0, 2, 0, 8)
            };
            pathGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pathGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pathGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pathGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            pathGrid.Controls.Add(new Label { Text = "CODEX_HOME：", AutoSize = true, ForeColor = Theme.TextSecondary, Margin = Theme.Pad(0, 6, 8, 8) }, 0, 0);
            _lblHomeVal = new Label { Text = PrivacyHelper.MaskPath(_svc.CodexHome, _svc.Settings.PrivacyMode), AutoSize = false, AutoEllipsis = true, Dock = DockStyle.Fill, ForeColor = Theme.Sky, Font = Theme.FMono, TextAlign = ContentAlignment.MiddleLeft, Margin = Theme.Pad(0, 2, 0, 6) };
            pathGrid.Controls.Add(_lblHomeVal, 1, 0);
            pathGrid.SetColumnSpan(_lblHomeVal, 3);

            pathGrid.Controls.Add(new Label { Text = "面板数据目录：", AutoSize = true, ForeColor = Theme.TextSecondary, Margin = Theme.Pad(0, 6, 8, 8) }, 0, 1);
            _lblDataVal = new Label { Text = PrivacyHelper.MaskPath(_svc.DataDir, _svc.Settings.PrivacyMode), AutoSize = false, AutoEllipsis = true, Dock = DockStyle.Fill, ForeColor = Theme.Emerald, Font = Theme.FMono, TextAlign = ContentAlignment.MiddleLeft, Margin = Theme.Pad(0, 2, 0, 6) };
            pathGrid.Controls.Add(_lblDataVal, 1, 1);
            pathGrid.SetColumnSpan(_lblDataVal, 3);

            pathGrid.Controls.Add(new Label { Text = "Codex 桌面端：", AutoSize = true, ForeColor = Theme.TextSecondary, Margin = Theme.Pad(0, 8, 8, 8) }, 0, 2);
            _txtCodexDesktop = new ModernInputBox { Placeholder = "留空则自动识别 Store/MSIX 版 Codex（shell:AppsFolder\\OpenAI.Codex_...）", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 2, 6, 6) };
            var btnBrowseDesktop = new ModernButton("浏览…", ButtonVariant.Secondary, 68) { Height = Theme.S(30), Margin = Theme.Pad(0, 2, 6, 6) };
            btnBrowseDesktop.Click += delegate { BrowseExe(_txtCodexDesktop, "选择 Codex 桌面端 exe"); };
            var btnAutoDesktop = new ModernButton("自动检测", ButtonVariant.Secondary, 74) { Height = Theme.S(30), Margin = Theme.Pad(0, 2, 0, 6) };
            btnAutoDesktop.Click += delegate
            {
                string disp;
                string f = _svc.FindCodexDesktopTarget(out disp);
                if (!string.IsNullOrEmpty(f)) { _txtCodexDesktop.Text = f; _toast("已定位桌面端：" + disp, Theme.Emerald); }
                else _toast("未检测到 Codex 桌面应用，将回退使用 CLI", Theme.Amber);
            };
            pathGrid.Controls.Add(_txtCodexDesktop, 1, 2);
            pathGrid.Controls.Add(btnBrowseDesktop, 2, 2);
            pathGrid.Controls.Add(btnAutoDesktop, 3, 2);

            pathGrid.Controls.Add(new Label { Text = "codex.exe 路径：", AutoSize = true, ForeColor = Theme.TextSecondary, Margin = Theme.Pad(0, 8, 8, 8) }, 0, 3);
            _txtCodexExe = new ModernInputBox { Placeholder = "留空则自动从 PATH / CODEX_EXE 检测", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 2, 6, 6) };
            var btnBrowseCodex = new ModernButton("浏览…", ButtonVariant.Secondary, 68) { Height = Theme.S(30), Margin = Theme.Pad(0, 2, 6, 6) };
            btnBrowseCodex.Click += delegate { BrowseExe(_txtCodexExe, "选择 codex.exe"); };
            var btnAutoCodex = new ModernButton("自动检测", ButtonVariant.Secondary, 74) { Height = Theme.S(30), Margin = Theme.Pad(0, 2, 0, 6) };
            btnAutoCodex.Click += delegate
            {
                string f = _svc.FindCodexExe();
                if (!string.IsNullOrEmpty(f)) { _txtCodexExe.Text = f; _toast("已定位：" + f, Theme.Emerald); }
                else _toast("未在 PATH 中找到 codex.exe", Theme.Amber);
            };
            pathGrid.Controls.Add(_txtCodexExe, 1, 3);
            pathGrid.Controls.Add(btnBrowseCodex, 2, 3);
            pathGrid.Controls.Add(btnAutoCodex, 3, 3);

            pathGrid.Controls.Add(new Label { Text = "Python 路径：", AutoSize = true, ForeColor = Theme.TextSecondary, Margin = Theme.Pad(0, 8, 8, 4) }, 0, 4);
            _txtPythonExe = new ModernInputBox { Placeholder = "留空则自动检测 python / py -3（仅提取 AT / 换绑 2FA 需要）", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 2, 6, 2) };
            var btnBrowsePy = new ModernButton("浏览…", ButtonVariant.Secondary, 68) { Height = Theme.S(30), Margin = Theme.Pad(0, 2, 0, 2) };
            btnBrowsePy.Click += delegate { BrowseExe(_txtPythonExe, "选择 python.exe"); };
            pathGrid.Controls.Add(_txtPythonExe, 1, 4);
            pathGrid.Controls.Add(btnBrowsePy, 2, 4);
            c3.Controls.Add(pathGrid);

            var dirRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = Theme.BgCard, Margin = new Padding(0) };
            AddQuickOpen(dirRow, "打开 .codex", _svc.CodexHome);
            AddQuickOpen(dirRow, "打开数据目录", _svc.DataDir);
            AddQuickOpen(dirRow, "打开 accs 存档", _svc.AccDir);
            AddQuickOpen(dirRow, "打开 instances", _svc.InstDir);
            AddQuickOpen(dirRow, "打开 panel 配置", _svc.PanelDir);
            var btnAcl = new ModernButton("复制目录权限加固命令 (icacls)", ButtonVariant.Secondary, 180) { Height = Theme.S(29), Font = Theme.FTiny, Margin = Theme.Pad(0, 2, 0, 2) };
            btnAcl.Click += delegate
            {
                string cmd = "icacls \"" + _svc.DataDir + "\" /inheritance:r /grant:r \"%USERNAME%:(OI)(CI)F\"";
                try { Clipboard.SetText(cmd); _toast("已复制 icacls 加固命令到剪贴板", Theme.Emerald); } catch { }
            };
            dirRow.Controls.Add(btnAcl);
            c3.Controls.Add(dirRow);
            stack.Controls.Add(c3);

            // Card 4: 安全边界与版本信息
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            var c4 = MakeSectionCard("安全边界与关于 · CodexPanel v" + ver.Major + "." + ver.Minor + "." + ver.Build);
            _lblAboutBody = new Label
            {
                Text =
                    "• 快照切号 / 额度读取 / 离线 TOTP 验证码 / 环境自检：100% 纯本地运行，零网络请求，不开任何监听端口。\n" +
                    "• 原生直连架构：不搭建 API 代理网关，绝不改写 config.toml 的 provider / base_url，保持官方客户端原生直连。\n" +
                    "• 凭据同步保护：切号前检测运行进程避免 Refresh Token 刷新碰撞、自动回写最新凭据、内置切号冷却提醒；\n" +
                    "  批量提取 AT / 换绑 2FA 支持代理池轮换、出口 IP 地区校验、指纹自动（优先代理出口，否则系统）或手动指定地区、随机抖动间隔与 429/CF 自动熔断。\n" +
                    "• 明文凭据提示：数据目录（%LOCALAPPDATA%\\CodexPanel）内的 accs\\*.json 与 panel\\login_accounts.json 为明文凭据，请勿同步至公有云盘。",
                AutoSize = true,
                ForeColor = Theme.TextSecondary,
                Font = Theme.FSmall,
                Margin = Theme.Pad(0, 2, 0, 0)
            };
            c4.Controls.Add(_lblAboutBody);
            stack.Controls.Add(c4);

            outer.Controls.Add(stack);

            Action relayout = delegate
            {
                int w = Math.Max(Theme.S(680), outer.ClientSize.Width - Theme.S(48));
                head.Width = w;
                btnSave.Location = new Point(w - btnSave.Width, Theme.S(6));
                c1.MinimumSize = new Size(w, 0); c1.Width = w;
                cNet.MinimumSize = new Size(w, 0); cNet.Width = w;
                c2.MinimumSize = new Size(w, 0); c2.Width = w;
                c3.MinimumSize = new Size(w, 0); c3.Width = w;
                c4.MinimumSize = new Size(w, 0); c4.Width = w;
                int innerW = Math.Max(Theme.S(400), w - Theme.S(36));
                pathGrid.Width = innerW;
                c1Row.MaximumSize = new Size(innerW, 0);
                dirRow.MaximumSize = new Size(innerW, 0);
                lblC1Note.MaximumSize = new Size(innerW, 0);
                _chkSystemProxy.MaximumSize = new Size(innerW, 0);
                lblNetNote.MaximumSize = new Size(innerW, 0);
                _lblAboutBody.MaximumSize = new Size(innerW, 0);
            };
            outer.Resize += delegate { relayout(); };
            HandleCreated += delegate { relayout(); };
            Controls.Add(outer);
        }

        FlowLayoutPanel MakeSectionCard(string title)
        {
            var p = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Theme.BgCard,
                Padding = Theme.Pad(16, 12, 16, 14),
                Margin = Theme.Pad(0, 0, 0, 12)
            };
            p.Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var path = Theme.RoundRect(new RectangleF(0.5f, 0.5f, p.Width - 1.5f, p.Height - 1.5f), Theme.Sf(10f)))
                using (var pen = new Pen(Theme.Border, 1f))
                    e.Graphics.DrawPath(pen, path);
            };
            p.Controls.Add(new Label { Text = title, Font = Theme.FSection, ForeColor = Theme.TextPrimary, AutoSize = true, Margin = Theme.Pad(0, 0, 0, 8) });
            return p;
        }

        void AddQuickOpen(FlowLayoutPanel row, string text, string dir)
        {
            var b = new ModernButton(text, ButtonVariant.Secondary, 96) { Height = Theme.S(29), Font = Theme.FTiny, Margin = Theme.Pad(0, 2, 6, 2) };
            b.Click += delegate
            {
                try { if (!Directory.Exists(dir)) Directory.CreateDirectory(dir); CodexService.StartDetached("explorer.exe", "\"" + dir + "\"", true); } catch { }
            };
            row.Controls.Add(b);
        }

        void BrowseExe(ModernInputBox target, string title)
        {
            using (var dlg = new OpenFileDialog { Title = title, Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*" })
            {
                if (dlg.ShowDialog(FindForm()) == DialogResult.OK) target.Text = dlg.FileName;
            }
        }

        static int ModeToIndex(string mode)
        {
            string m = (mode ?? "desktop").ToLowerInvariant();
            if (m == "cli") return 1;
            if (m == "both") return 2;
            if (m == "none") return 3;
            return 0;
        }

        static string IndexToMode(int idx)
        {
            if (idx == 1) return "cli";
            if (idx == 2) return "both";
            if (idx == 3) return "none";
            return "desktop";
        }

        public void RefreshPrivacyMask()
        {
            bool mask = _svc != null && _svc.Settings != null && _svc.Settings.PrivacyMode;
            if (_lblHomeVal != null) _lblHomeVal.Text = PrivacyHelper.MaskPath(_svc.CodexHome, mask);
            if (_lblDataVal != null) _lblDataVal.Text = PrivacyHelper.MaskPath(_svc.DataDir, mask);
        }

        public void LoadFromSettings()
        {
            RefreshPrivacyMask();
            var s = _svc.Settings;
            _chkAutoClose.Checked = s.AutoCloseBeforeSwitch;
            _chkAutoLaunch.Checked = s.AutoLaunchAfterSwitch;
            _cmbLaunchMode.SelectedIndex = ModeToIndex(s.LaunchTargetMode);
            _chkGuard.Checked = s.EnableSwitchCooldownGuard;
            _numCooldown.Value = Math.Max(0, Math.Min(600, s.SwitchCooldownSeconds));
            _numMax10m.Value = Math.Max(1, Math.Min(30, s.MaxSwitchesPer10Min));
            _numAutoRefresh.Value = Math.Max(0, Math.Min(600, s.AutoRefreshSeconds));
            _chkPrivacy.Checked = s.PrivacyMode;
            _cmbTheme.SelectedIndex = string.Equals(s.ThemeMode, "light", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _chkMinTray.Checked = s.MinimizeToTray;
            _chkCloseTray.Checked = s.CloseToTray;
            _chkBalloon.Checked = s.ShowTrayBalloon;
            _chkSystemProxy.Checked = s.UseSystemProxy;
            _txtCodexDesktop.Text = s.CustomCodexDesktopExe ?? "";
            _txtCodexExe.Text = s.CustomCodexExe ?? "";
            _txtPythonExe.Text = s.CustomPythonExe ?? "";
        }

        void SaveToSettings()
        {
            var s = _svc.Settings;
            s.AutoCloseBeforeSwitch = _chkAutoClose.Checked;
            s.AutoLaunchAfterSwitch = _chkAutoLaunch.Checked;
            s.LaunchTargetMode = IndexToMode(_cmbLaunchMode.SelectedIndex);
            s.EnableSwitchCooldownGuard = _chkGuard.Checked;
            s.SwitchCooldownSeconds = _numCooldown.Value;
            s.MaxSwitchesPer10Min = _numMax10m.Value;
            s.AutoRefreshSeconds = _numAutoRefresh.Value;
            s.PrivacyMode = _chkPrivacy.Checked;
            s.ThemeMode = _cmbTheme.SelectedIndex == 1 ? "light" : "dark";
            s.MinimizeToTray = _chkMinTray.Checked;
            s.CloseToTray = _chkCloseTray.Checked;
            s.ShowTrayBalloon = _chkBalloon.Checked;
            s.UseSystemProxy = _chkSystemProxy.Checked;
            s.CustomCodexDesktopExe = _txtCodexDesktop.Text.Trim();
            s.CustomCodexExe = _txtCodexExe.Text.Trim();
            s.CustomPythonExe = _txtPythonExe.Text.Trim();
            bool saved = _svc.SaveSettings();
            if (_onSettingsChanged != null) _onSettingsChanged();
            if (saved) _toast("设置已保存并立即生效", Theme.Emerald);
            else _toast("设置已生效，但未写入磁盘。请检查文件占用或目录权限后重试", Theme.Amber);
        }
    }
}
