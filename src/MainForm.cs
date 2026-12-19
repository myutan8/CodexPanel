// MainForm.cs —— 现代侧边栏控制台主窗体、热监听自动刷新、托盘快捷切号、单实例唤醒与快捷键路由
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace CodexPanel
{
    internal sealed class MainForm : Form
    {
        readonly CodexService _svc;
        readonly EventWaitHandle _wakeEvent;
        readonly string _captureDir;

        Panel _sidebar;
        Panel _contentHost;
        ToastOverlay _toast;

        NavItemButton _navDash;
        NavItemButton _navLogin;
        NavItemButton _navInst;
        NavItemButton _navTrash;
        NavItemButton _navDoctor;
        NavItemButton _navSettings;

        Panel _clientPill;
        ModernButton _btnCloseClients;
        ModernButton _btnTheme;
        ModernButton _btnPrivacy;
        ModernButton _btnRefresh;

        DashboardView _dashView;
        Login2FaView _loginView;
        InstancesView _instView;
        TrashView _trashView;
        DoctorView _doctorView;
        SettingsView _settingsView;

        string _currentPage = "dashboard";
        int _runningClients;
        bool _reallyExit;

        NotifyIcon _tray;
        ContextMenuStrip _trayMenu;
        Icon _appIcon;
        System.Windows.Forms.Timer _refreshTimer;
        System.Windows.Forms.Timer _autoQuotaTimer;
        System.Windows.Forms.Timer _sessionQuotaDebounce;
        FileSystemWatcher _sessionWatcher;
        System.Windows.Forms.Timer _debounceTimer;
        FileSystemWatcher _watcher;
        FileSystemWatcher _dataWatcher;
        Thread _wakeThread;
        volatile bool _stopping;

        public MainForm(EventWaitHandle wakeEvent, string captureDir)
        {
            _wakeEvent = wakeEvent;
            _captureDir = captureDir;
            _svc = new CodexService();
            Theme.ApplyTheme(_svc.Settings.ThemeMode);

            Text = "Codex 账号面板";
            int initW = Math.Max(Theme.S(1160), _svc.Settings.WindowWidth);
            int initH = Math.Max(Theme.S(720), _svc.Settings.WindowHeight);
            Theme.ApplyResponsiveWindowBounds(this, initW, initH, 920, 580, true);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.BgCanvas;
            ForeColor = Theme.TextPrimary;
            Font = Theme.FBody;
            AutoScaleMode = AutoScaleMode.None;
            KeyPreview = true;
            DoubleBuffered = true;

            Theme.ApplyDarkTitleBar(this);
            try { _appIcon = Theme.CreateAppIcon(); Icon = _appIcon; } catch { }

            BuildShell();
            BuildTray();
            SetupWatchersAndTimers();
            StartWakeListener();

            RefreshAll();
            SwitchPage("dashboard");

            if (!string.IsNullOrEmpty(_captureDir))
            {
                Shown += delegate { CaptureAllViewsAndExit(); };
            }
            else
            {
                Shown += delegate { Theme.TrimWorkingSet(); };
            }
        }

        void BuildShell()
        {
            int sideW = Theme.S(224);
            _sidebar = new Panel
            {
                Dock = DockStyle.Left,
                Width = sideW,
                BackColor = Theme.BgSidebar
            };
            _sidebar.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var pen = new Pen(Theme.Border, 1f))
                    e.Graphics.DrawLine(pen, _sidebar.Width - 1, 0, _sidebar.Width - 1, _sidebar.Height);
            };

            // 品牌标志区
            var brand = new Panel { Dock = DockStyle.Top, Height = Theme.S(74), BackColor = Theme.BgSidebar };
            brand.Paint += delegate(object s, PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                float isz = Theme.Sf(34f);
                var iconRect = new RectangleF(Theme.Sf(16f), Theme.Sf(19f), isz, isz);
                using (var path = Theme.RoundRect(iconRect, Theme.Sf(9f)))
                using (var br = new LinearGradientBrush(iconRect, Theme.Emerald, Color.FromArgb(14, 116, 144), 45f))
                    g.FillPath(br, path);
                using (var pen = new Pen(Color.White, Theme.Sf(2.6f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(pen, Theme.Sf(24f), Theme.Sf(27f), Theme.Sf(18f), Theme.Sf(18f), 45f, 270f);
                using (var dot = new SolidBrush(Color.White))
                    g.FillEllipse(dot, Theme.Sf(38f), Theme.Sf(34f), Theme.Sf(4f), Theme.Sf(4f));

                float tx = Theme.Sf(58f);
                using (var b1 = new SolidBrush(Theme.TextPrimary))
                    g.DrawString("CodexPanel", Theme.FBrand, b1, tx, Theme.Sf(25f));
                using (var sep = new Pen(Theme.Border, 1f))
                    g.DrawLine(sep, Theme.S(14), brand.Height - 1, brand.Width - Theme.S(14), brand.Height - 1);
            };

            // 导航项容器
            var navHost = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Theme.BgSidebar,
                Padding = new Padding(0, Theme.S(10), 0, 0)
            };
            _navDash = MakeNav("dashboard", "账号与额度", sideW - 1, delegate { SwitchPage("dashboard"); });
            _navLogin = MakeNav("login2fa", "提AT/改2fa", sideW - 1, delegate { SwitchPage("login2fa"); });
            _navInst = MakeNav("instances", "独立实例", sideW - 1, delegate { SwitchPage("instances"); });
            _navTrash = MakeNav("trash", "回收站", sideW - 1, delegate { SwitchPage("trash"); });
            _navDoctor = MakeNav("doctor", "自检", sideW - 1, delegate { SwitchPage("doctor"); });
            _navSettings = MakeNav("settings", "偏好设置", sideW - 1, delegate { SwitchPage("settings"); });
            navHost.Controls.AddRange(new Control[] { _navDash, _navLogin, _navInst, _navTrash, _navDoctor, _navSettings });

            // 底部实时状态与快捷开关区
            int btnW = sideW - Theme.S(24);
            var footer = new Panel { Dock = DockStyle.Bottom, Height = Theme.S(198), BackColor = Theme.BgSidebar };
            footer.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var sep = new Pen(Theme.Border, 1f))
                    e.Graphics.DrawLine(sep, Theme.S(14), 0, footer.Width - Theme.S(14), 0);
            };

            _clientPill = new Panel { Location = new Point(Theme.S(12), Theme.S(10)), Size = new Size(btnW, Theme.S(30)), BackColor = Theme.BgSidebar, Cursor = Cursors.Hand };
            _clientPill.Paint += ClientPill_Paint;
            _clientPill.Click += delegate { SwitchPage("doctor"); };

            var btnLaunchCodex = new ModernButton("▶ 立即启动 Codex", ButtonVariant.Primary, 100) { Location = new Point(Theme.S(12), Theme.S(46)), Height = Theme.S(31), Font = Theme.FTiny };
            btnLaunchCodex.SetFixedWidth(btnW);
            btnLaunchCodex.Click += delegate { LaunchCodexNow(); };

            _btnCloseClients = new ModernButton("■ 关闭 Codex/GPT 进程", ButtonVariant.Secondary, 100) { Location = new Point(Theme.S(12), Theme.S(83)), Height = Theme.S(30), Font = Theme.FTiny };
            _btnCloseClients.SetFixedWidth(btnW);
            _btnCloseClients.Click += delegate { CloseCodexAndGptClientsNow(); };

            int halfW = (btnW - Theme.S(6)) / 2;
            _btnTheme = new ModernButton(Theme.IsLight ? "深色模式" : "浅色模式", ButtonVariant.Secondary, 80)
            {
                Location = new Point(Theme.S(12), Theme.S(119)),
                Height = Theme.S(30),
                Font = Theme.FTiny,
                IconKey = Theme.IsLight ? "moon" : "sun"
            };
            _btnTheme.SetFixedWidth(halfW);
            _btnTheme.Click += delegate { ToggleThemeMode(); };

            _btnPrivacy = new ModernButton("隐私：关", ButtonVariant.Secondary, 80) { Location = new Point(Theme.S(12) + halfW + Theme.S(6), Theme.S(119)), Height = Theme.S(30), Font = Theme.FTiny };
            _btnPrivacy.SetFixedWidth(btnW - halfW - Theme.S(6));
            _btnPrivacy.Click += delegate { TogglePrivacyMode(); };

            _btnRefresh = new ModernButton("立即刷新状态 (F5)", ButtonVariant.Secondary, 100) { Location = new Point(Theme.S(12), Theme.S(155)), Height = Theme.S(30), Font = Theme.FTiny };
            _btnRefresh.SetFixedWidth(btnW);
            _btnRefresh.Click += delegate { RefreshAll(); ShowToast("已刷新本地账号与额度状态", Theme.Sky); };

            footer.Controls.AddRange(new Control[] { _clientPill, btnLaunchCodex, _btnCloseClients, _btnTheme, _btnPrivacy, _btnRefresh });

            _sidebar.Controls.Add(navHost);
            _sidebar.Controls.Add(brand);
            _sidebar.Controls.Add(footer);

            // 右侧主画布 + 6 大页面
            _contentHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas };
            _dashView = new DashboardView(_svc, ShowToast, SwitchPage, RefreshAll);
            _loginView = new Login2FaView(_svc, ShowToast, delegate
            {
                RefreshDashboardAndTrash();
                UpdateNavBadges();
            });
            _instView = new InstancesView(_svc, ShowToast, RefreshAll);
            _trashView = new TrashView(_svc, ShowToast, RefreshAll);
            _doctorView = new DoctorView(_svc, ShowToast, RefreshAll);
            _settingsView = new SettingsView(_svc, ShowToast, OnSettingsChanged);

            _contentHost.Controls.AddRange(new Control[] { _dashView, _loginView, _instView, _trashView, _doctorView, _settingsView });

            _toast = new ToastOverlay();
            Controls.Add(_toast);
            Controls.Add(_contentHost);
            Controls.Add(_sidebar);
            _toast.BringToFront();

            Resize += delegate
            {
                if (WindowState == FormWindowState.Minimized && _svc.Settings.MinimizeToTray && string.IsNullOrEmpty(_captureDir))
                {
                    Hide();
                    Theme.TrimWorkingSet();
                    if (_svc.Settings.ShowTrayBalloon && _tray != null)
                        _tray.ShowBalloonTip(1400, "Codex 账号面板", "已最小化到系统托盘，双击恢复或右键快速切号", ToolTipIcon.Info);
                }
                else if (_toast != null && _toast.Visible)
                {
                    _toast.Location = new Point(ClientSize.Width - _toast.Width - 20, ClientSize.Height - _toast.Height - 18);
                }
            };

            KeyDown += MainForm_KeyDown;
            FormClosing += MainForm_FormClosing;
        }

        NavItemButton MakeNav(string icon, string text, int widthPx, EventHandler onClick)
        {
            var b = new NavItemButton { IconKey = icon, Text = text, Width = widthPx, Height = Theme.S(40), Margin = new Padding(0, 1, 0, 1) };
            b.Click += onClick;
            return b;
        }

        void ClientPill_Paint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            bool ok = _runningClients == 0;
            Color bg = ok ? Theme.EmeraldBg : Theme.AmberBg;
            Color fg = ok ? Theme.Emerald : Theme.Amber;
            Color bd = ok ? Theme.EmeraldBorder : Theme.AmberBorder;
            var r = new RectangleF(0.5f, 0.5f, _clientPill.Width - 1.5f, _clientPill.Height - 1.5f);
            using (var path = Theme.RoundRect(r, Theme.Sf(8f)))
            using (var br = new SolidBrush(bg))
            using (var pen = new Pen(bd, 1f))
            {
                g.FillPath(br, path);
                g.DrawPath(pen, path);
            }
            float dotSz = Theme.Sf(7f);
            using (var dot = new SolidBrush(fg))
                g.FillEllipse(dot, Theme.Sf(11f), (_clientPill.Height - dotSz) / 2f, dotSz, dotSz);
            string txt = ok ? "Codex 客户端：未运行" : ("Codex 运行中 (" + _runningClients + ")");
            using (var tb = new SolidBrush(fg))
                g.DrawString(txt, Theme.FTiny, tb, new RectangleF(Theme.Sf(23f), 0f, _clientPill.Width - Theme.Sf(28f), _clientPill.Height), Theme.SfLeftCenterEllipsis);
        }

        void SwitchPage(string page)
        {
            _currentPage = page;
            _dashView.Visible = page == "dashboard";
            _loginView.Visible = page == "login2fa";
            _instView.Visible = page == "instances";
            _trashView.Visible = page == "trash";
            _doctorView.Visible = page == "doctor";
            _settingsView.Visible = page == "settings";

            _navDash.Selected = page == "dashboard";
            _navLogin.Selected = page == "login2fa";
            _navInst.Selected = page == "instances";
            _navTrash.Selected = page == "trash";
            _navDoctor.Selected = page == "doctor";
            _navSettings.Selected = page == "settings";

            if (page == "doctor") _doctorView.RunFullScan(true);
            else if (page == "settings") _settingsView.LoadFromSettings();
            else if (page == "instances")
            {
                _instView.RefreshData(_dashView.Accounts);
                UpdateNavBadges();
            }
            else if (page == "trash")
            {
                _trashView.RefreshData();
                UpdateNavBadges();
            }
        }

        void RefreshDashboardAndTrash()
        {
            if (_currentPage == "trash") _trashView.RefreshData();
            else _trashView.RefreshCount();
            _dashView.RefreshData(trashCount: _trashView.ItemCount);
        }

        public void RefreshAll()
        {
            RefreshDashboardAndTrash();
            if (_loginView != null && !_loginView.IsBusy) _loginView.ReloadFromStore();
            // 隐藏页仅需导航计数，打开实例页时再读凭据并统计目录大小。
            if (_currentPage == "instances") _instView.RefreshData(_dashView.Accounts);
            else _instView.RefreshCount();
            _doctorView.RunFullScan(false, _dashView.Accounts, _dashView.LastQuota, _dashView.LastAntiBan);
            _runningClients = _dashView.LastAntiBan != null ? _dashView.LastAntiBan.RunningClientCount : 0;
            _clientPill.Invalidate();
            UpdateCloseClientsButton();
            UpdateThemeButton();
            UpdatePrivacyButton();
            UpdateNavBadges();
            RebuildTrayMenu();
        }

        void UpdateNavBadges()
        {
            Color neutralBg = Theme.IsLight ? Theme.Border : Theme.BgInput;
            if (_dashView != null && _navDash != null)
                _navDash.SetBadge(_dashView.AccountCount.ToString(), neutralBg, Theme.TextSecondary);
            if (_loginView != null && _navLogin != null)
                _navLogin.SetBadge(_loginView.AccountCount.ToString(), neutralBg, Theme.TextSecondary);
            if (_instView != null && _navInst != null)
                _navInst.SetBadge(_instView.InstanceCount > 0 ? _instView.InstanceCount.ToString() : "", neutralBg, Theme.TextSecondary);
            if (_trashView != null && _navTrash != null)
                _navTrash.SetBadge(_trashView.ItemCount > 0 ? _trashView.ItemCount.ToString() : "", Theme.AmberBg, Theme.Amber);
            if (_doctorView != null && _navDoctor != null)
            {
                int warns = _doctorView.WarningCount;
                if (warns > 0) _navDoctor.SetBadge(warns.ToString(), Theme.AmberBg, Theme.Amber);
                else _navDoctor.SetBadge("OK", Theme.EmeraldBg, Theme.Emerald);
            }
        }

        void UpdateThemeButton()
        {
            if (_btnTheme == null) return;
            _btnTheme.IconKey = Theme.IsLight ? "moon" : "sun";
            _btnTheme.Text = Theme.IsLight ? "深色模式" : "浅色模式";
            _btnTheme.Invalidate();
        }

        void ApplyThemeLive(string mode)
        {
            Theme.SwitchThemeLive(this, mode);
            UpdateThemeButton();
            if (_doctorView != null) _doctorView.OnThemeChanged();
            RefreshDashboardAndTrash();
            UpdateNavBadges();
            _loginView.RefreshPrivacyMask();
            if (_doctorView != null) _doctorView.RefreshPrivacyMask();
            if (_settingsView != null) _settingsView.RefreshPrivacyMask();
            if (_trayMenu != null)
            {
                _trayMenu.BackColor = Theme.BgCard;
                _trayMenu.ForeColor = Theme.TextPrimary;
            }
            RebuildTrayMenu();
        }

        void ToggleThemeMode()
        {
            string next = Theme.IsLight ? "dark" : "light";
            _svc.Settings.ThemeMode = next;
            bool saved = _svc.SaveSettings();
            ApplyThemeLive(next);
            if (_settingsView != null) _settingsView.LoadFromSettings();
            if (saved) ShowToast(Theme.IsLight ? "已切换为 Light" : "已切换为 Dark", Theme.Sky);
            else ShowToast("主题已切换，但未写入磁盘。请在偏好设置中重新保存", Theme.Amber);
        }

        void UpdatePrivacyButton()
        {
            bool on = _svc.Settings.PrivacyMode;
            _btnPrivacy.Text = on ? "隐私：开 ●" : "隐私：关";
            _btnPrivacy.Variant = on ? ButtonVariant.Amber : ButtonVariant.Secondary;
        }

        void TogglePrivacyMode()
        {
            _svc.Settings.PrivacyMode = !_svc.Settings.PrivacyMode;
            bool saved = _svc.SaveSettings();
            OnSettingsChanged();
            string message = _svc.Settings.PrivacyMode ? "已开启隐私脱敏（邮箱与密钥已遮罩）" : "已关闭隐私脱敏";
            ShowToast(saved ? message : message + "，未写入磁盘，请重新保存", saved ? Theme.Sky : Theme.Amber);
        }

        void OnSettingsChanged()
        {
            string desired = string.Equals(_svc.Settings.ThemeMode, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
            if (!string.Equals(desired, Theme.CurrentMode, StringComparison.OrdinalIgnoreCase))
                ApplyThemeLive(desired);
            UpdatePrivacyButton();
            if (_refreshTimer != null)
            {
                int sec = _svc.Settings.AutoRefreshSeconds;
                if (sec <= 0) _refreshTimer.Stop();
                else { _refreshTimer.Interval = sec * 1000; _refreshTimer.Start(); }
            }
            RefreshDashboardAndTrash();
            _loginView.RefreshPrivacyMask();
            if (_currentPage == "instances") _instView.RefreshData(_dashView.Accounts);
            if (_doctorView != null) _doctorView.RefreshPrivacyMask();
            if (_settingsView != null) _settingsView.RefreshPrivacyMask();
            RebuildTrayMenu();
        }

        public void ShowToast(string message, Color accent)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { try { BeginInvoke(new Action(delegate { ShowToast(message, accent); })); } catch { } return; }
            _toast.ShowToast(message, accent, 3800);
        }

        // ────────────────────────────── 系统托盘（含快速切号菜单） ──────────────────────────────

        void BuildTray()
        {
            if (!string.IsNullOrEmpty(_captureDir)) return;
            _trayMenu = Theme.CreateDarkMenu();
            _tray = new NotifyIcon
            {
                Icon = _appIcon ?? SystemIcons.Application,
                Text = "Codex 账号面板",
                Visible = true,
                ContextMenuStrip = _trayMenu
            };
            _tray.DoubleClick += delegate { RestoreWindow(); };
        }

        void RebuildTrayMenu()
        {
            if (_trayMenu == null) return;
            var previous = _trayMenu.Items.Cast<ToolStripItem>().ToArray();
            _trayMenu.Items.Clear();
            foreach (var item in previous) item.Dispose();

            var active = _dashView.Accounts.FirstOrDefault(a => a.IsActive);
            string curTxt = active != null
                ? ("当前：" + active.Label + " (" + PrivacyHelper.MaskEmail(active.EmailText, _svc.Settings.PrivacyMode) + ")")
                : "当前：未登录";
            var headerItem = new ToolStripMenuItem(curTxt) { Enabled = false };
            _trayMenu.Items.Add(headerItem);
            _trayMenu.Items.Add(new ToolStripSeparator());

            _trayMenu.Items.Add(CreateSwitchMenu("切换并登录 Codex", true));
            _trayMenu.Items.Add(CreateSwitchMenu("仅切换存档（不重启）", false));
            _trayMenu.Items.Add("立即启动 Codex", null, delegate { LaunchCodexNow(); });
            _trayMenu.Items.Add("打开主面板", null, delegate { RestoreWindow(); });
            _trayMenu.Items.Add(Theme.IsLight ? "切换为深色暗夜主题" : "切换为浅色白昼主题", null, delegate { ToggleThemeMode(); });
            _trayMenu.Items.Add(_svc.Settings.PrivacyMode ? "关闭隐私脱敏" : "开启隐私脱敏", null, delegate { TogglePrivacyMode(); });
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("退出程序", null, delegate { _reallyExit = true; Close(); });
        }

        ToolStripMenuItem CreateSwitchMenu(string caption, bool launchAfter)
        {
            var menu = new ToolStripMenuItem(caption);
            // 占位项保证 WinForms 显示子菜单箭头。展开时才创建该组的账号项。
            var empty = new ToolStripMenuItem("（无可用备用存档）") { Enabled = false };
            menu.DropDownItems.Add(empty);
            bool populated = false;
            menu.DropDownOpening += delegate
            {
                if (populated) return;
                var items = new List<ToolStripItem>();
                EventHandler onClick = delegate(object sender, EventArgs args)
                {
                    string label = (string)((ToolStripItem)sender).Tag;
                    RestoreWindow();
                    _dashView.SwitchAccountWithGuards(label, launchAfter);
                };
                foreach (var acc in _dashView.Accounts)
                {
                    if (acc.IsActive || acc.Info == null || !acc.Info.Valid ||
                        string.Equals((acc.Info.Plan ?? "").Trim(), "free", StringComparison.OrdinalIgnoreCase)) continue;
                    string text = acc.Label + "  [" + acc.PlanText + "]  " + PrivacyHelper.MaskEmail(acc.EmailText, _svc.Settings.PrivacyMode);
                    items.Add(new ToolStripMenuItem(text, null, onClick) { Tag = acc.Label });
                }
                if (items.Count == 0) return;
                empty.Dispose();
                menu.DropDownItems.AddRange(items.ToArray());
                populated = true;
            };
            return menu;
        }

        void UpdateCloseClientsButton()
        {
            if (_btnCloseClients == null || _btnCloseClients.IsDisposed) return;
            int localCnt = 0;
            try { localCnt = _svc.GetRunningLocalCodexAndGptClients().Count; } catch { localCnt = _runningClients; }
            if (localCnt > 0)
            {
                _btnCloseClients.Text = "■ 关闭 Codex/GPT (" + localCnt + ")";
                _btnCloseClients.Variant = ButtonVariant.Danger;
            }
            else
            {
                _btnCloseClients.Text = "■ 关闭 Codex/GPT 进程";
                _btnCloseClients.Variant = ButtonVariant.Secondary;
            }
        }

        void CloseCodexAndGptClientsNow()
        {
            var running = _svc.GetRunningLocalCodexAndGptClients();
            if (running.Count == 0)
            {
                ShowToast("当前没有运行中的本地 Codex / ChatGPT 桌面端或 CLI 进程", Theme.Sky);
                UpdateCloseClientsButton();
                return;
            }
            if (_btnCloseClients != null) { _btnCloseClients.Enabled = false; _btnCloseClients.Text = "正在关闭…"; }
            ShowToast("正在关闭 " + running.Count + " 个本地 Codex / ChatGPT 进程（不影响浏览器与面板内测试任务）…", Theme.Sky);
            ThreadPool.QueueUserWorkItem(delegate
            {
                int closed = 0;
                bool clean = false;
                try { clean = _svc.CloseAllLocalCodexAndGptGracefully(2500, out closed); } catch { }
                if (!IsDisposed)
                {
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (_btnCloseClients != null) _btnCloseClients.Enabled = true;
                            RefreshAll();
                            ShowToast(clean
                                ? ("已关闭 " + closed + " 个本地 Codex / ChatGPT 进程（浏览器未受影响）")
                                : ("已尝试关闭 " + closed + " 个进程，仍有残留（可能受系统保护、需要管理员权限，或刚被重新拉起）"),
                                clean ? Theme.Emerald : Theme.Amber);
                        }));
                    }
                    catch { }
                }
            });
        }

        void LaunchCodexNow()
        {
            if (_dashView != null && _dashView.AnyOpsRunning())
            {
                ShowToast("测智 / 指纹 / 唤醒任务正在运行，暂不启动官方客户端；请等待任务结束或先手动停止任务。", Theme.Amber);
                return;
            }
            string mode = _svc.Settings.LaunchTargetMode;
            if (string.Equals(mode, "none", StringComparison.OrdinalIgnoreCase)) mode = "desktop";
            string msg;
            bool ok = _svc.LaunchCodexClient(mode, out msg);
            ShowToast(msg, ok ? Theme.Emerald : Theme.Red);
        }

        void RestoreWindow()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(RestoreWindow)); } catch { }
                return;
            }
            try
            {
                ShowInTaskbar = true;
                // 先恢复正常状态再显示，避免“最小化后被 Hide 的窗体”Show() 仍保持最小化/不可见。
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                if (!Visible) Show();
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                BringToFront();
                Activate();
                TopMost = true;
                TopMost = false;
                Activate();
            }
            catch { }
        }

        // ────────────────────────────── 定时刷新、文件监听与单实例唤醒 ──────────────────────────────

        void SetupWatchersAndTimers()
        {
            _refreshTimer = new System.Windows.Forms.Timer { Interval = Math.Max(5, _svc.Settings.AutoRefreshSeconds) * 1000 };
            _refreshTimer.Tick += delegate
            {
                if (!Visible || WindowState == FormWindowState.Minimized) return;
                _dashView.RepaintCountdowns();
                var clients = _svc.GetRunningClients();
                if (clients.Count != _runningClients)
                {
                    _runningClients = clients.Count;
                    _clientPill.Invalidate();
                    try { _dashView.UpdateClientProtection(clients.Count); } catch { }
                }
                UpdateCloseClientsButton();
            };
            if (_svc.Settings.AutoRefreshSeconds > 0) _refreshTimer.Start();

            // 本地额度实时同步：客户端在线时每 10 秒只读最新会话用量，零网络请求，不与客户端争抢 Token。
            _autoQuotaTimer = new System.Windows.Forms.Timer { Interval = 10000 };
            _autoQuotaTimer.Tick += delegate { LiveQuotaTick(); };
            _autoQuotaTimer.Start();
            // 官方客户端写入会话时立即触发一次本地同步（600ms 防抖），10 秒定时器仅作兜底。
            try
            {
                if (Directory.Exists(_svc.SessionsDir))
                {
                    _sessionWatcher = new FileSystemWatcher(_svc.SessionsDir)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                        EnableRaisingEvents = true
                    };
                    FileSystemEventHandler onSessionFile = delegate
                    {
                        try
                        {
                            BeginInvoke(new Action(delegate
                            {
                                if (_sessionQuotaDebounce != null && !IsDisposed)
                                {
                                    _sessionQuotaDebounce.Stop();
                                    _sessionQuotaDebounce.Start();
                                }
                            }));
                        }
                        catch { }
                    };
                    _sessionWatcher.Changed += onSessionFile;
                    _sessionWatcher.Created += onSessionFile;
                }
            }
            catch { }
            _sessionQuotaDebounce = new System.Windows.Forms.Timer { Interval = 600 };
            _sessionQuotaDebounce.Tick += delegate
            {
                _sessionQuotaDebounce.Stop();
                LiveQuotaTick();
            };

            _debounceTimer = new System.Windows.Forms.Timer { Interval = 700 };
            _debounceTimer.Tick += delegate
            {
                _debounceTimer.Stop();
                if (!IsDisposed) RefreshAll();
            };

            try
            {
                _svc.EnsureDirs();
                FileSystemEventHandler onFs = delegate(object s, FileSystemEventArgs e)
                {
                    string name = (e.Name ?? "").ToLowerInvariant();
                    if (name.EndsWith("auth.json") || name.StartsWith("accs\\") || name.StartsWith("trash\\"))
                    {
                        try { BeginInvoke(new Action(delegate { _debounceTimer.Stop(); _debounceTimer.Start(); })); } catch { }
                    }
                };
                if (Directory.Exists(_svc.CodexHome))
                {
                    _watcher = new FileSystemWatcher(_svc.CodexHome)
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                        EnableRaisingEvents = true
                    };
                    _watcher.Changed += onFs;
                    _watcher.Created += onFs;
                    _watcher.Deleted += onFs;
                }
                if (Directory.Exists(_svc.DataDir) && !string.Equals(_svc.DataDir, _svc.CodexHome, StringComparison.OrdinalIgnoreCase))
                {
                    _dataWatcher = new FileSystemWatcher(_svc.DataDir)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                        EnableRaisingEvents = true
                    };
                    _dataWatcher.Changed += onFs;
                    _dataWatcher.Created += onFs;
                    _dataWatcher.Deleted += onFs;
                }
                else if (_watcher != null)
                {
                    _watcher.IncludeSubdirectories = true;
                }
            }
            catch { }
        }

        void LiveQuotaTick()
        {
            if (!string.IsNullOrEmpty(_captureDir)) return;
            // 窗口最小化/隐藏到托盘时暂停；恢复后下一次 tick 自动继续。
            if (!Visible || WindowState == FormWindowState.Minimized) return;
            try
            {
                if (_svc.SyncActiveQuotaFromClientSession())
                {
                    // 本轮已读过会话目录，刷新列表时直接用刚更新的额度缓存。
                    _dashView.RefreshData(syncSession: false);
                }
            }
            catch { }
        }

        void StartWakeListener()
        {
            if (_wakeEvent == null) return;
            _wakeThread = new Thread(delegate()
            {
                while (!_stopping)
                {
                    try
                    {
                        if (_wakeEvent.WaitOne(500) && !_stopping && !IsDisposed)
                        {
                            BeginInvoke(new Action(RestoreWindow));
                        }
                    }
                    catch { break; }
                }
            }) { IsBackground = true };
            _wakeThread.Start();
        }

        void MainForm_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.F5 || (e.Control && e.KeyCode == Keys.R))
            {
                e.Handled = true;
                RefreshAll();
                ShowToast("已刷新状态", Theme.Sky);
            }
            else if (e.Control && e.KeyCode == Keys.F)
            {
                if (_currentPage == "dashboard") { e.Handled = true; _dashView.FocusSearch(); }
                else if (_currentPage == "login2fa") { e.Handled = true; _loginView.FocusSearch(); }
                else if (_currentPage == "trash") { e.Handled = true; _trashView.FocusSearch(); }
            }
            else if (e.Control && e.KeyCode == Keys.S && _currentPage == "dashboard")
            {
                e.Handled = true;
                _dashView.SaveCurrentLogin();
            }
            else if (e.Control && e.KeyCode == Keys.I && _currentPage == "dashboard")
            {
                e.Handled = true;
                _dashView.ImportFromFilesDialog();
            }
            else if (e.Control && e.KeyCode == Keys.E && _currentPage == "dashboard")
            {
                e.Handled = true;
                _dashView.OpenExportDialog(0);
            }
            else if (e.Control && e.KeyCode == Keys.D1) { SwitchPage("dashboard"); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.D2) { SwitchPage("login2fa"); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.D3) { SwitchPage("instances"); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.D4) { SwitchPage("trash"); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.D5) { SwitchPage("doctor"); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.D6) { SwitchPage("settings"); e.Handled = true; }
        }

        void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (_loginView != null && _loginView.IsBusy && !_reallyExit)
            {
                e.Cancel = true;
            MessageBox.Show(this, "「提AT/改2fa」有协议任务正在执行，请先停止任务或等待完成后再关闭。",
                    "Codex 账号面板", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!_reallyExit && _svc.Settings.CloseToTray && e.CloseReason == CloseReason.UserClosing && string.IsNullOrEmpty(_captureDir))
            {
                e.Cancel = true;
                Hide();
                if (_svc.Settings.ShowTrayBalloon && _tray != null)
                    _tray.ShowBalloonTip(1400, "Codex 账号面板", "仍在系统托盘运行，右键托盘可快速切号或退出", ToolTipIcon.Info);
                return;
            }

            _stopping = true;
            if (WindowState == FormWindowState.Normal)
            {
                _svc.Settings.WindowWidth = ClientSize.Width;
                _svc.Settings.WindowHeight = ClientSize.Height;
                _svc.SaveSettings();
            }
            if (_loginView != null && _loginView.IsBusy) _loginView.StopHelper();
            if (_watcher != null) { _watcher.EnableRaisingEvents = false; _watcher.Dispose(); }
            if (_dataWatcher != null) { _dataWatcher.EnableRaisingEvents = false; _dataWatcher.Dispose(); }
            if (_sessionWatcher != null) { _sessionWatcher.EnableRaisingEvents = false; _sessionWatcher.Dispose(); }
            if (_refreshTimer != null) { _refreshTimer.Stop(); _refreshTimer.Dispose(); }
            if (_autoQuotaTimer != null) { _autoQuotaTimer.Stop(); _autoQuotaTimer.Dispose(); }
            if (_sessionQuotaDebounce != null) { _sessionQuotaDebounce.Stop(); _sessionQuotaDebounce.Dispose(); }
            if (_debounceTimer != null) { _debounceTimer.Stop(); _debounceTimer.Dispose(); }
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            if (_trayMenu != null) _trayMenu.Dispose();
            if (_appIcon != null) _appIcon.Dispose();
        }

        void CaptureAllViewsAndExit()
        {
            var t = new System.Windows.Forms.Timer { Interval = 500 };
            int step = 0;
            string[] pages = new[] { "dashboard", "login2fa", "instances", "trash", "doctor", "settings" };
            string[] names = new[] { "01_dashboard.png", "02_login2fa.png", "03_instances.png", "04_trash.png", "05_doctor.png", "06_settings.png" };
            t.Tick += delegate
            {
                if (step < pages.Length)
                {
                    SwitchPage(pages[step]);
                    Application.DoEvents();
                    try
                    {
                        Directory.CreateDirectory(_captureDir);
                        using (var bmp = new Bitmap(Width, Height))
                        {
                            DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                            // 裁剪掉 GDI DrawToBitmap 的经典非客户区边框，仅保留干净客户端区域
                            Point pt = PointToClient(Location);
                            int cropX = Math.Max(0, -pt.X);
                            int cropY = Math.Max(0, -pt.Y);
                            int cropW = Math.Min(ClientSize.Width, bmp.Width - cropX);
                            int cropH = Math.Min(ClientSize.Height, bmp.Height - cropY);
                            using (var clean = bmp.Clone(new Rectangle(cropX, cropY, cropW, cropH), bmp.PixelFormat))
                            {
                                clean.Save(Path.Combine(_captureDir, names[step]), System.Drawing.Imaging.ImageFormat.Png);
                            }
                        }
                    }
                    catch { }
                    step++;
                }
                else
                {
                    t.Stop();
                    t.Dispose();
                    // 额外渲染：多选勾选态的主界面（展示左侧勾选框 + 批量标签/导出/移入回收站条）
                    try
                    {
                        SwitchPage("dashboard");
                        _dashView.SetDemoCheckedCount(2);
                        Application.DoEvents();
                        using (var bmp = new Bitmap(Width, Height))
                        {
                            DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                            Point pt = PointToClient(Location);
                            int cx = Math.Max(0, -pt.X), cy = Math.Max(0, -pt.Y);
                            int cw = Math.Min(ClientSize.Width, bmp.Width - cx), ch = Math.Min(ClientSize.Height, bmp.Height - cy);
                            using (var clean = bmp.Clone(new Rectangle(cx, cy, cw, ch), bmp.PixelFormat))
                                clean.Save(Path.Combine(_captureDir, "11_dashboard_checked.png"), System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                    catch { }
                    // 额外渲染三合一导入中心 + 统一导出中心弹窗
                    try
                    {
                        foreach (var pair in new[] { new KeyValuePair<int, string>(0, "07_import_paste.png"), new KeyValuePair<int, string>(2, "08_import_oauth.png") })
                        {
                            using (var dlg = new ImportHubDialog(_svc, pair.Key, null))
                            {
                                dlg.StartPosition = FormStartPosition.Manual;
                                dlg.Location = new Point(-2000, -2000);
                                dlg.Show();
                                Application.DoEvents();
                                using (var bmp = new Bitmap(dlg.Width, dlg.Height))
                                {
                                    dlg.DrawToBitmap(bmp, new Rectangle(0, 0, dlg.Width, dlg.Height));
                                    Point pt = dlg.PointToClient(dlg.Location);
                                    int cx = Math.Max(0, -pt.X), cy = Math.Max(0, -pt.Y);
                                    int cw = Math.Min(dlg.ClientSize.Width, bmp.Width - cx), ch = Math.Min(dlg.ClientSize.Height, bmp.Height - cy);
                                    using (var clean = bmp.Clone(new Rectangle(cx, cy, cw, ch), bmp.PixelFormat))
                                        clean.Save(Path.Combine(_captureDir, pair.Value), System.Drawing.Imaging.ImageFormat.Png);
                                }
                                dlg.Close();
                            }
                        }
                        foreach (var pair in new[] { new KeyValuePair<int, string>(0, "09_export_auth.png"), new KeyValuePair<int, string>(1, "10_export_material.png") })
                        {
                            using (var dlg = new ExportDialog(_svc, pair.Key, null, _dashView.Accounts, null, _svc.LoadLoginAccounts()))
                            {
                                dlg.StartPosition = FormStartPosition.Manual;
                                dlg.Location = new Point(-2000, -2000);
                                dlg.Show();
                                Application.DoEvents();
                                using (var bmp = new Bitmap(dlg.Width, dlg.Height))
                                {
                                    dlg.DrawToBitmap(bmp, new Rectangle(0, 0, dlg.Width, dlg.Height));
                                    Point pt = dlg.PointToClient(dlg.Location);
                                    int cx = Math.Max(0, -pt.X), cy = Math.Max(0, -pt.Y);
                                    int cw = Math.Min(dlg.ClientSize.Width, bmp.Width - cx), ch = Math.Min(dlg.ClientSize.Height, bmp.Height - cy);
                                    using (var clean = bmp.Clone(new Rectangle(cx, cy, cw, ch), bmp.PixelFormat))
                                        clean.Save(Path.Combine(_captureDir, pair.Value), System.Drawing.Imaging.ImageFormat.Png);
                                }
                                dlg.Close();
                            }
                        }
                        foreach (var pair in new[] { new KeyValuePair<string, string>("intel", "16_intel_dialog.png"), new KeyValuePair<string, string>("wake", "17_wake_dialog.png") })
                        {
                            using (var dlg = new AccountOpsDialog(_svc, pair.Key, _dashView.Accounts, null))
                            {
                                dlg.StartPosition = FormStartPosition.Manual;
                                dlg.Location = new Point(-2000, -2000);
                                dlg.Show();
                                if (pair.Key == "intel")
                                {
                                    dlg.SeedDemoIntelResults();
                                    for (int wi = 0; wi < 12; wi++) { Application.DoEvents(); Thread.Sleep(35); }
                                }
                                Application.DoEvents();
                                using (var bmp = new Bitmap(dlg.Width, dlg.Height))
                                {
                                    dlg.DrawToBitmap(bmp, new Rectangle(0, 0, dlg.Width, dlg.Height));
                                    Point pt = dlg.PointToClient(dlg.Location);
                                    int cx = Math.Max(0, -pt.X), cy = Math.Max(0, -pt.Y);
                                    int cw = Math.Min(dlg.ClientSize.Width, bmp.Width - cx), ch = Math.Min(dlg.ClientSize.Height, bmp.Height - cy);
                                    using (var clean = bmp.Clone(new Rectangle(cx, cy, cw, ch), bmp.PixelFormat))
                                        clean.Save(Path.Combine(_captureDir, pair.Value), System.Drawing.Imaging.ImageFormat.Png);
                                }
                                dlg.Close();
                            }
                        }
                        using (var hdlg = DarkDialogs.CreateTextViewerForm("2FA 密钥变更历史留档",
                            "文件位置：" + _svc.HistoryPath + "（包含 CANDIDATE / CONFIRMED / PENDING_ACTIVATION，防止异常断电丢密钥）",
                            "暂无 2FA 变更记录。\r\n执行「换绑 2FA」时，服务端生成的候选密钥与激活密钥都会实时写入：\r\n" + _svc.HistoryPath,
                            "twofa_history.txt"))
                        {
                            hdlg.StartPosition = FormStartPosition.Manual;
                            hdlg.Location = new Point(-2000, -2000);
                            hdlg.Show();
                            Application.DoEvents();
                            using (var bmp = new Bitmap(hdlg.Width, hdlg.Height))
                            {
                                hdlg.DrawToBitmap(bmp, new Rectangle(0, 0, hdlg.Width, hdlg.Height));
                                Point pt = hdlg.PointToClient(hdlg.Location);
                                int cx = Math.Max(0, -pt.X), cy = Math.Max(0, -pt.Y);
                                int cw = Math.Min(hdlg.ClientSize.Width, bmp.Width - cx), ch = Math.Min(hdlg.ClientSize.Height, bmp.Height - cy);
                                using (var clean = bmp.Clone(new Rectangle(cx, cy, cw, ch), bmp.PixelFormat))
                                    clean.Save(Path.Combine(_captureDir, "18_history_dialog.png"), System.Drawing.Imaging.ImageFormat.Png);
                            }
                            hdlg.Close();
                        }
                    }
                    catch { }
                    // 额外渲染：Antigravity 纯净白昼版（主界面、登录/2FA、回收站、防封自检）
                    try
                    {
                        ApplyThemeLive("light");
                        _dashView.SetDemoCheckedCount(0);
                        foreach (var lp in new[] {
                            new KeyValuePair<string, string>("dashboard", "12_dashboard_light.png"),
                            new KeyValuePair<string, string>("login2fa", "13_login2fa_light.png"),
                            new KeyValuePair<string, string>("trash", "14_trash_light.png"),
                            new KeyValuePair<string, string>("doctor", "15_doctor_light.png")
                        })
                        {
                            SwitchPage(lp.Key);
                            Application.DoEvents();
                            using (var bmp = new Bitmap(Width, Height))
                            {
                                DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                                Point pt = PointToClient(Location);
                                int cx = Math.Max(0, -pt.X), cy = Math.Max(0, -pt.Y);
                                int cw = Math.Min(ClientSize.Width, bmp.Width - cx), ch = Math.Min(ClientSize.Height, bmp.Height - cy);
                                using (var clean = bmp.Clone(new Rectangle(cx, cy, cw, ch), bmp.PixelFormat))
                                    clean.Save(Path.Combine(_captureDir, lp.Value), System.Drawing.Imaging.ImageFormat.Png);
                            }
                        }
                        ApplyThemeLive("dark");
                    }
                    catch { }
                    _reallyExit = true;
                    Close();
                }
            };
            t.Start();
        }
    }
}
