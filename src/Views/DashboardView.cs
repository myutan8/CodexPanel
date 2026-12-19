// Views\DashboardView.cs —— Sub2API 风格双行配额/到期/授权状态账号台 + Cockpit 无痕 OAuth / 万能导入 / 无缝切号登录
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CodexPanel
{
    internal sealed class DashboardView : UserControl
    {
        readonly CodexService _svc;
        readonly Action<string, Color> _toast;
        readonly Action<string> _navigate;
        readonly Action _notifyGlobalRefresh;

        readonly List<AccountSnapshot> _allAccounts = new List<AccountSnapshot>();
        readonly List<AccountSnapshot> _filteredAccounts = new List<AccountSnapshot>();
        readonly HashSet<string> _checkedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly List<string> _tagFilterValues = new List<string>();
        readonly Dictionary<string, AccountOpsDialog> _modelessOps = new Dictionary<string, AccountOpsDialog>(StringComparer.OrdinalIgnoreCase);
        bool _suppressTagFilterEvent;
        string _quotaSortKey = "";          // "" | "5h" | "7d"
        bool _quotaSortDescending = true;   // true: 剩余额度从高到低

        AccountSnapshot _recommended;
        QuotaData _lastQuota;
        AntiBanReport _lastAntiBan;

        AccountSummaryBanner _banner;
        QuotaMeterCard _quota5h;
        QuotaMeterCard _quotaWeek;
        KpiMiniCard _kpiTotal;
        KpiMiniCard _kpiHealth;
        KpiMiniCard _kpiShield;

        ModernInputBox _txtSearch;
        DarkDropdown _cmbFilter;
        DarkDropdown _cmbTagFilter;
        ModernButton _btnClearCheck;
        ModernButton _btnIntel;
        ModernButton _btnBatchTrash;
        ModernButton _btnWake;
        DataGridView _grid;
        ModernButton _btnOAuth;
        ModernButton _btnImportHub;
        ModernButton _btnExport;
        ModernButton _btnQuotaSync;
        ModernButton _btnReauth;
        ModernButton _btnSwitchOnly;
        ModernButton _btnSwitchLogin;
        ModernButton _btnMore;
        Label _lblHint;

        bool _switching;
        bool _syncingQuota;
        bool _reauthorizing;
        int _hoverTagRow = -1;
        int _trashCount;
        bool _clientRunning;
        string _protectedActiveAccountId = "";

        public int AccountCount { get { return _allAccounts.Count; } }
        public AntiBanReport LastAntiBan { get { return _lastAntiBan; } }
        public QuotaData LastQuota { get { return _lastQuota; } }
        public List<AccountSnapshot> Accounts { get { return _allAccounts; } }

        public DashboardView(CodexService svc, Action<string, Color> toast, Action<string> navigate, Action notifyGlobalRefresh)
        {
            _svc = svc;
            _toast = toast;
            _navigate = navigate;
            _notifyGlobalRefresh = notifyGlobalRefresh;
            Dock = DockStyle.Fill;
            BackColor = Theme.BgCanvas;
            AllowDrop = true;
            DragEnter += OnDragEnterFiles;
            DragDrop += OnDragDropFiles;
            BuildUi();
        }

        void BuildUi()
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 6,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(18, 12, 18, 10)
            };
            Theme.EnableDoubleBuffer(root);
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(80)));  // Active banner
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(128))); // Quota + KPI
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(42)));  // Primary action bar
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(40)));  // Filter + Tag + Batch bar
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));           // Sub2-style DataGridView
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(22)));  // Subtle hint footer

            // 1. 顶部当前账号横幅
            _banner = new AccountSummaryBanner { Dock = DockStyle.Fill, Margin = Theme.Pad(0, 0, 0, 10) };
            _banner.RecommendClicked += delegate
            {
                if (_recommended == null) return;
                if (_banner.RecommendationIsCurrent) { LaunchCurrentCodex(); return; }
                SwitchAccountWithGuards(_recommended.Label, _svc.Settings.AutoLaunchAfterSwitch);
            };
            root.Controls.Add(_banner, 0, 0);

            // 2. 额度卡片 + KPI 指标行
            var mid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 1,
                BackColor = Theme.BgCanvas,
                Margin = Theme.Pad(0, 0, 0, 10)
            };
            Theme.EnableDoubleBuffer(mid);
            mid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
            mid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
            mid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
            mid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            _quota5h = new QuotaMeterCard { Dock = DockStyle.Fill, TitleText = "5 小时剩余额度", Accent = Theme.Sky, Margin = Theme.Pad(0, 0, 10, 0) };
            _quotaWeek = new QuotaMeterCard { Dock = DockStyle.Fill, TitleText = "每周剩余额度", Accent = Theme.Violet, Margin = Theme.Pad(0, 0, 10, 0) };

            var kpiStack = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 2,
                BackColor = Theme.BgCanvas,
                Margin = new Padding(0)
            };
            kpiStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            kpiStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            kpiStack.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            kpiStack.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

            _kpiTotal = new KpiMiniCard { Dock = DockStyle.Fill, Caption = "存档总数", Margin = Theme.Pad(0, 0, 6, 6) };
            _kpiHealth = new KpiMiniCard { Dock = DockStyle.Fill, Caption = "授权状态", Margin = Theme.Pad(0, 0, 0, 6) };
            _kpiShield = new KpiMiniCard { Dock = DockStyle.Fill, Caption = "今日切号 / 客户端", Margin = new Padding(0) };

            kpiStack.Controls.Add(_kpiTotal, 0, 0);
            kpiStack.Controls.Add(_kpiHealth, 1, 0);
            kpiStack.Controls.Add(_kpiShield, 0, 1);
            kpiStack.SetColumnSpan(_kpiShield, 2);

            mid.Controls.Add(_quota5h, 0, 0);
            mid.Controls.Add(_quotaWeek, 1, 0);
            mid.Controls.Add(kpiStack, 2, 0);
            root.Controls.Add(mid, 0, 1);

            // 3. 主操作条（左侧：OAuth / 导入 / 导出 / 刷新状态 / 重新授权；右侧：切换 / 切换并登录 / 更多）
            var actionBar = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas, Margin = Theme.Pad(0, 0, 0, 2) };
            var actLeft = new FlowLayoutPanel
            {
                Dock = DockStyle.Left,
                AutoSize = true,
                WrapContents = false,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(0, 3, 0, 0)
            };
            _btnOAuth = new ModernButton("OAuth 授权", ButtonVariant.GradientOAuth, 110) { Margin = Theme.Pad(0, 0, 6, 0) };
            _btnOAuth.Click += delegate { OpenImportHub(2); };

            _btnImportHub = new ModernButton("+ 导入", ButtonVariant.Secondary, 66) { Margin = Theme.Pad(0, 0, 6, 0) };
            _btnImportHub.Click += delegate { OpenImportHub(1); };

            _btnExport = new ModernButton("导出", ButtonVariant.Secondary, 56) { Margin = Theme.Pad(0, 0, 6, 0) };
            _btnExport.Click += delegate { OpenExportDialog(0); };

            _btnQuotaSync = new ModernButton("一键体检", ButtonVariant.Secondary, 92) { Margin = Theme.Pad(0, 0, 6, 0) };
            _btnQuotaSync.Click += delegate { SyncAccountsQuotaAsync(BatchTargets()); };

            _btnReauth = new ModernButton("重新授权", ButtonVariant.Amber, 82) { Margin = Theme.Pad(0, 0, 6, 0) };
            _btnReauth.Click += delegate { TriggerReauthorizeFromButton(); };

            actLeft.Controls.Add(_btnOAuth);
            actLeft.Controls.Add(_btnImportHub);
            actLeft.Controls.Add(_btnExport);
            actLeft.Controls.Add(_btnQuotaSync);
            actLeft.Controls.Add(_btnReauth);

            var actRight = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                WrapContents = false,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(0, 3, 0, 0)
            };
            _btnSwitchOnly = new ModernButton("切换", ButtonVariant.Secondary, 60) { Margin = Theme.Pad(0, 0, 6, 0) };
            _btnSwitchOnly.Click += delegate { SwitchSelected(false); };

            _btnSwitchLogin = new ModernButton("切换并登录", ButtonVariant.Blue, 94) { Margin = Theme.Pad(0, 0, 6, 0) };
            _btnSwitchLogin.Click += delegate { SwitchSelected(true); };

            _btnMore = new ModernButton("更多 ▾", ButtonVariant.Secondary, 64) { Margin = new Padding(0) };
            _btnMore.Click += delegate { ShowMoreMenu(); };

            actRight.Controls.Add(_btnSwitchOnly);
            actRight.Controls.Add(_btnSwitchLogin);
            actRight.Controls.Add(_btnMore);

            actionBar.Controls.Add(actRight);
            actionBar.Controls.Add(actLeft);
            root.Controls.Add(actionBar, 0, 2);

            // 4. 筛选 + 胶囊操作组（响应式 TableLayoutPanel，勾选上百账号时取消按钮绝不挤压遮挡）
            var filterBar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 4,
                RowCount = 1,
                BackColor = Theme.BgCanvas,
                Margin = Theme.Pad(0, 0, 0, 4),
                Padding = new Padding(0)
            };
            Theme.EnableDoubleBuffer(filterBar);
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            filterBar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            _txtSearch = new ModernInputBox
            {
                Placeholder = "搜索标签、邮箱、备注…",
                Dock = DockStyle.Fill,
                MinimumSize = Theme.Sz(108, 30),
                Margin = Theme.Pad(0, 3, 6, 3)
            };
            _txtSearch.TextChanged += delegate { ApplyFilter(); };

            _cmbFilter = new DarkDropdown { Size = Theme.Sz(164, 30), Margin = Theme.Pad(0, 3, 6, 3) };
            _cmbFilter.SetItems(new[] { "全部状态", "● 有额度可用", "满血（指纹一致）", "疑似改派 / 已改派", "额度用尽", "模型限流", "授权异常 / 仅AT", "即将到期", "Pro / Plus", "Free" }, 0);
            _cmbFilter.SelectedIndexChanged += delegate { ApplyFilter(); };

            _cmbTagFilter = new DarkDropdown { Size = Theme.Sz(92, 30), Margin = Theme.Pad(0, 3, 8, 3) };
            _cmbTagFilter.SetItems(new[] { "全部标签" }, 0);
            _tagFilterValues.Add("");
            _cmbTagFilter.SelectedIndexChanged += delegate
            {
                if (!_suppressTagFilterEvent) ApplyFilter();
            };

            var batchFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = false,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(0, 3, 0, 0),
                Margin = new Padding(0)
            };

            _btnClearCheck = new ModernButton("✕ 取消", ButtonVariant.Secondary, 58) { PillShape = true, Height = Theme.S(30), Font = Theme.FTiny, Margin = Theme.Pad(0, 0, 6, 0), Visible = false };
            _btnClearCheck.Click += delegate { ClearAllChecks(); };

            _btnIntel = new ModernButton("账号测智", ButtonVariant.Secondary, 88) { PillShape = true, IconKey = "play", Height = Theme.S(30), Font = Theme.FTiny, Margin = Theme.Pad(0, 0, 6, 0) };
            _btnIntel.Click += delegate { OpenOpsDialog("intel"); };

            _btnBatchTrash = new ModernButton("回收站", ButtonVariant.Secondary, 78) { PillShape = true, IconKey = "trash", Height = Theme.S(30), Font = Theme.FTiny, Margin = new Padding(0) };
            _btnBatchTrash.Click += delegate
            {
                if (_checkedLabels.Count > 0) DeleteSelected();
                else _navigate("trash");
            };

            _btnWake = new ModernButton("唤醒账号", ButtonVariant.Secondary, 88) { PillShape = true, IconKey = "power", Height = Theme.S(30), Font = Theme.FTiny, Margin = Theme.Pad(0, 0, 6, 0) };
            _btnWake.Click += delegate { OpenOpsDialog("wake"); };

            batchFlow.Controls.Add(_btnClearCheck);
            batchFlow.Controls.Add(_btnIntel);
            batchFlow.Controls.Add(_btnWake);
            batchFlow.Controls.Add(_btnBatchTrash);

            filterBar.Controls.Add(_txtSearch, 0, 0);
            filterBar.Controls.Add(_cmbFilter, 1, 0);
            filterBar.Controls.Add(_cmbTagFilter, 2, 0);
            filterBar.Controls.Add(batchFlow, 3, 0);
            root.Controls.Add(filterBar, 0, 3);

            // 5. Sub2API 风格双行配额/倒计时/到期/状态表格（最左侧带勾选框列 + 表头全选）
            var gridShell = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Theme.Border,
                Padding = new Padding(1),
                Margin = Theme.Pad(0, 0, 0, 6)
            };
            _grid = GridHelper.CreateDarkGrid(true);
            _grid.RowTemplate.Height = Theme.S(64);

            var colChk = new DataGridViewTextBoxColumn
            {
                Name = "chk",
                HeaderText = "",
                Width = Theme.S(38),
                MinimumWidth = Theme.S(34),
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Resizable = DataGridViewTriState.False,
                SortMode = DataGridViewColumnSortMode.NotSortable
            };
            _grid.Columns.Add(colChk);
            _grid.Columns.Add(GridHelper.MakeCol("account", "账号 · 套餐 & 标签", 302, true));
            _grid.Columns.Add(GridHelper.MakeCol("quota", "剩余额度", 144, false));
            _grid.Columns[2].ToolTipText = "点击表头右侧排序按钮，可按 5h / 7d 剩余额度正序或倒序排序";
            _grid.Columns.Add(GridHelper.MakeCol("expiry", "会员到期", 122, true));
            _grid.Columns.Add(GridHelper.MakeCol("status", "状态 · 标签", 162, false));

            _grid.CellPainting += Grid_CellPainting;
            _grid.CellFormatting += Grid_CellFormatting;
            _grid.ColumnHeaderMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                if (e.ColumnIndex == 0) ToggleCheckAllVisible();
                else if (e.ColumnIndex == 2) ShowQuotaSortMenu();
            };
            _grid.CellMouseMove += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                int nextHover = -1;
                if (e.RowIndex >= 0 && e.ColumnIndex == 4 && IsLocalPointInNotebook(e.RowIndex, e.Location))
                    nextHover = e.RowIndex;
                if (nextHover != _hoverTagRow)
                {
                    int old = _hoverTagRow;
                    _hoverTagRow = nextHover;
                    if (old >= 0 && old < _grid.Rows.Count) _grid.InvalidateCell(4, old);
                    if (_hoverTagRow >= 0 && _hoverTagRow < _grid.Rows.Count) _grid.InvalidateCell(4, _hoverTagRow);
                    _grid.Cursor = (_hoverTagRow >= 0 || (e.RowIndex >= 0 && e.ColumnIndex == 0)) ? Cursors.Hand : Cursors.Default;
                }
                else if (e.RowIndex >= 0 && e.ColumnIndex == 0)
                {
                    if (_grid.Cursor != Cursors.Hand) _grid.Cursor = Cursors.Hand;
                }
                else if (_hoverTagRow < 0 && _grid.Cursor != Cursors.Default)
                {
                    _grid.Cursor = Cursors.Default;
                }
            };
            _grid.CellMouseLeave += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (_hoverTagRow >= 0)
                {
                    int old = _hoverTagRow;
                    _hoverTagRow = -1;
                    if (old < _grid.Rows.Count) _grid.InvalidateCell(4, old);
                }
                if (_grid.Cursor != Cursors.Default) _grid.Cursor = Cursors.Default;
            };
            _grid.CellMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.RowIndex < 0 || e.Button != MouseButtons.Left) return;
                var a = _grid.Rows[e.RowIndex].Tag as AccountSnapshot;
                if (a == null) return;
                if (e.ColumnIndex == 0)
                {
                    ToggleRowCheck(a.Label, e.RowIndex);
                }
                else if (e.ColumnIndex == 4 && IsLocalPointInNotebook(e.RowIndex, e.Location))
                {
                    BatchManageTags(new List<AccountSnapshot> { a });
                }
            };
            _grid.CellDoubleClick += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (e.RowIndex < 0 || e.ColumnIndex == 0) return;
                if (e.ColumnIndex == 4 && _hoverTagRow == e.RowIndex) return;
                var a = SelectedAccount();
                if (a == null) return;
                // 双击只查看详情，绝不自动切号（避免误触）；切号必须通过按钮/菜单明确触发。
                DarkDialogs.ShowAccountDetail(FindForm(), a, _svc.Settings.PrivacyMode);
            };
            _grid.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space && _grid.CurrentRow != null)
                {
                    e.Handled = true;
                    var a = _grid.CurrentRow.Tag as AccountSnapshot;
                    if (a != null) ToggleRowCheck(a.Label, _grid.CurrentRow.Index);
                }
                else if (e.KeyCode == Keys.Enter) { e.Handled = true; SwitchSelected(_svc.Settings.AutoLaunchAfterSwitch); }
                else if (e.KeyCode == Keys.F2) { e.Handled = true; RenameSelected(); }
                else if (e.KeyCode == Keys.Delete) { e.Handled = true; DeleteSelected(); }
            };
            _grid.AllowDrop = true;
            _grid.DragEnter += OnDragEnterFiles;
            _grid.DragDrop += OnDragDropFiles;

            var ctx = Theme.CreateDarkMenu();
            ctx.Items.Add("切换（仅替换存档，不重启 Codex）", null, delegate { SwitchSelected(false); });
            ctx.Items.Add("切换并登录 Codex（自动重启并立即登录）", null, delegate { SwitchSelected(true); });
            ctx.Items.Add("刷新选中/已勾选账号配额与到期时间", null, delegate { SyncAccountsQuotaAsync(BatchTargets()); });
            ctx.Items.Add("重新授权（按账号密码 + 最新 2FA 刷新令牌）", null, delegate { ReauthorizeAccountsAsync(BatchTargets()); });
            ctx.Items.Add("账号测智（PoW 风控 / 模型满血检测）…", null, delegate { OpenOpsDialog("intel"); });
            ctx.Items.Add("唤醒账号（触发 5h 倒计时 / Token 续期）…", null, delegate { OpenOpsDialog("wake"); });
            ctx.Items.Add(new ToolStripSeparator());
            ctx.Items.Add("添加 / 管理标签…", null, delegate { BatchManageTags(BatchTargets()); });
            ctx.Items.Add("导出选中/已勾选账号（多格式授权文件 / 账号密码 2FA）…", null, delegate { OpenExportDialog(0); });
            ctx.Items.Add("查看详情（JWT / 路径）", null, delegate
            {
                var a = SelectedAccount();
                if (a != null) DarkDialogs.ShowAccountDetail(FindForm(), a, _svc.Settings.PrivacyMode);
            });
            ctx.Items.Add("编辑分组标签与备注 / 置顶", null, delegate { EditSelectedMeta(); });
            ctx.Items.Add("重命名存档", null, delegate { RenameSelected(); });
            ctx.Items.Add("用这个账号启动独立 CLI 实例", null, delegate { LaunchSelectedInstance(); });
            ctx.Items.Add(new ToolStripSeparator());
            ctx.Items.Add("复制邮箱", null, delegate
            {
                var a = SelectedAccount();
                if (a != null && a.Info != null && !string.IsNullOrEmpty(a.Info.Email))
                    try { Clipboard.SetText(a.Info.Email); _toast("已复制邮箱", Theme.Emerald); } catch { }
            });
            ctx.Items.Add("打开存档所在目录", null, delegate { OpenAccDir(); });
            ctx.Items.Add("移入回收站", null, delegate { DeleteSelected(); });
            _grid.ContextMenuStrip = ctx;

            gridShell.Controls.Add(_grid);
            root.Controls.Add(gridShell, 0, 4);

            // 6. 底部轻量提示
            _lblHint = new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "提示：进度条下方实时显示 5h / 7d 刷新倒计时 · 勾选账号可批量测智、唤醒、打标签、导出或移入回收站 · 点击状态右侧小本本可快捷打标签"
            };
            root.Controls.Add(_lblHint, 0, 5);

            Controls.Add(root);
        }

        // ────────────────────────────── 数据刷新 ──────────────────────────────

        public void RefreshData()
        {
            AuthInfo curAuth;
            var snaps = _svc.LoadSnapshots(out curAuth);
            _allAccounts.Clear();
            _allAccounts.AddRange(snaps);

            string curId = curAuth != null ? curAuth.IdentityKey : null;
            // 官方客户端正在运行时，先把其当前会话里最新的本地用量事件同步给激活账号（纯本地读取，零网络请求）。
            try { _svc.SyncActiveQuotaFromClientSession(); } catch { }
            _lastQuota = _svc.LoadQuota(curId);
            var validLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in _allAccounts)
            {
                validLabels.Add(a.Label ?? "");
                a.Meta = _svc.GetOrCreateMeta(a.MetaKey);
            }
            // 顶部额度卡优先展示当前账号最近一次「刷新状态」写入的服务端配额（比本地 session 兜底更新）
            var activeSnapQ = _allAccounts.FirstOrDefault(x => x.IsActive);
            if (activeSnapQ != null && activeSnapQ.Meta != null)
            {
                var am = activeSnapQ.Meta;
                if (am.Cached5hUsed.HasValue || am.CachedWeekUsed.HasValue)
                {
                    DateTime metaAt;
                    bool metaAtOk = DateTime.TryParseExact(am.CachedQuotaAt ?? "",
                        "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out metaAt);
                    if (!_lastQuota.UpdatedAt.HasValue || (metaAtOk && metaAt >= _lastQuota.UpdatedAt.Value))
                    {
                        var q = new QuotaData();
                        q.FiveHour = MetaQuotaWindow(am.Cached5hUsed, am.Cached5hResetsAt) ?? _lastQuota.FiveHour;
                        q.Weekly = MetaQuotaWindow(am.CachedWeekUsed, am.CachedWeekResetsAt) ?? _lastQuota.Weekly;
                        q.UpdatedAt = metaAtOk ? (DateTime?)metaAt : null;
                        q.Message = am.CachedQuotaSource == "local_session"
                            ? "来自官方客户端本地会话（零网络）"
                            : "来自服务端刷新缓存（一键体检）";
                        _lastQuota = q;
                    }
                }
            }
            _checkedLabels.RemoveWhere(l => !validLabels.Contains(l));
            _trashCount = _svc.LoadTrashItems().Count;
            RebuildTagFilter();

            _lastAntiBan = _svc.EvaluateAntiBan(_allAccounts, _lastQuota);
            _recommended = _svc.RecommendNextAccount(_allAccounts);
            _clientRunning = _lastAntiBan.RunningClientCount > 0;
            _protectedActiveAccountId = (_clientRunning && curAuth != null) ? (curAuth.AccountId ?? "") : "";
            if (_clientRunning && !string.IsNullOrEmpty(_protectedActiveAccountId))
            {
                var protectedSnap = _allAccounts.FirstOrDefault(x => x.IsActive);
                if (protectedSnap != null) _checkedLabels.Remove(protectedSnap.Label);
            }

            bool mask = _svc.Settings.PrivacyMode;
            bool loggedIn = curAuth != null && curAuth.Valid;
            string activeLabel = loggedIn ? _svc.FindLabelByAuth(curAuth) : "";
            string expText = "";
            if (loggedIn)
            {
                var activeSnap = _allAccounts.FirstOrDefault(x => x.IsActive);
                if (activeSnap != null)
                {
                    if (activeSnap.SubscriptionExpiryDate.HasValue)
                    {
                        int days = (int)Math.Ceiling((activeSnap.SubscriptionExpiryDate.Value - DateTime.Now).TotalDays);
                        expText = days < 0 ? "会员已过期" : (days == 0 ? "会员今日到期" : "会员剩 " + days + " 天");
                    }
                    else expText = "会员 --";
                }
            }

            _banner.SetData(
                loggedIn ? PrivacyHelper.MaskEmail(curAuth.Email ?? "（无邮箱）", mask) : "未登录",
                loggedIn ? curAuth.Plan : "",
                activeLabel ?? "",
                expText,
                loggedIn,
                _lastAntiBan,
                _recommended);

            string activePlan = curAuth != null ? (curAuth.Plan ?? "") : "";
            var planSnap = _allAccounts.FirstOrDefault(x => x.IsActive);
            if (planSnap != null && planSnap.Info != null && !string.IsNullOrEmpty(planSnap.Info.Plan)) activePlan = planSnap.Info.Plan;
            bool activeHasFiveHour = !(string.Equals((activePlan ?? "").Trim(), "free", StringComparison.OrdinalIgnoreCase)
                || string.Equals((activePlan ?? "").Trim(), "pro", StringComparison.OrdinalIgnoreCase));
            _quota5h.EmptyMessage = activeHasFiveHour ? "暂无本机额度记录" : "该套餐没有 5h 额度";
            _quota5h.SetData(activeHasFiveHour ? _lastQuota.FiveHour : null, _lastQuota.UpdatedAt, activeHasFiveHour ? _lastQuota.Message : "该套餐没有 5h 额度");
            _quotaWeek.SetData(_lastQuota.Weekly, _lastQuota.UpdatedAt, _lastQuota.Message);

            int availCnt = _allAccounts.Count(a => a.EffectiveStatusCode == "ok");
            int atOnlyCnt = _allAccounts.Count(a => a.EffectiveStatusCode == "at_only");
            int expiredCnt = _allAccounts.Count(a => a.EffectiveStatusCode == "auth_expired");
            int rateCnt = _allAccounts.Count(a => a.EffectiveStatusCode == "rate_limited");
            int issueCnt = expiredCnt + rateCnt;

            string totalSub = atOnlyCnt > 0 ? ("可切号 " + availCnt + " · 仅AT " + atOnlyCnt) : ("可用 " + availCnt + " 个");
            _kpiTotal.SetData(_allAccounts.Count.ToString(), totalSub, Theme.Sky);

            string healthSub;
            if (issueCnt == 0)
            {
                healthSub = atOnlyCnt > 0 ? ("全部有效 · 仅AT " + atOnlyCnt) : "全部授权有效";
            }
            else
            {
                var hp = new List<string>();
                if (expiredCnt > 0) hp.Add("过期 " + expiredCnt);
                if (rateCnt > 0) hp.Add("429 " + rateCnt);
                healthSub = string.Join(" · ", hp.ToArray());
            }
            _kpiHealth.SetData(issueCnt.ToString(), healthSub, issueCnt == 0 ? Theme.Emerald : (expiredCnt > 0 ? Theme.Red : Theme.Amber));

            string clientTxt = _lastAntiBan.RunningClientCount == 0
                ? "客户端未运行 · 可安全切号"
                : ("客户端运行中 (" + _lastAntiBan.RunningClientCount + ") · 切号将自动重启");
            _kpiShield.SetData(_lastAntiBan.SwitchesToday + " 次", clientTxt,
                _lastAntiBan.RunningClientCount == 0 ? Theme.Emerald : Theme.Amber);

            ApplyFilter();
            UpdateBatchBar();
        }

        static QuotaWindow MetaQuotaWindow(double? used, string resetsAt)
        {
            if (!used.HasValue) return null;
            DateTime dt = DateTime.MinValue;
            bool hasReset = false;
            string raw = (resetsAt ?? "").Trim();
            if (raw.Length > 0)
            {
                double epochSec;
                DateTimeOffset dto;
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out epochSec) && epochSec > 1000000000)
                {
                    dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(epochSec).ToLocalTime();
                    hasReset = true;
                }
                else if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out dto))
                {
                    dt = dto.LocalDateTime;
                    hasReset = true;
                }
            }
            var w = new QuotaWindow();
            double effectiveUsed = (hasReset && dt <= DateTime.Now) ? 0.0 : used.Value;
            w.UsedPercent = Math.Max(0, Math.Min(100, effectiveUsed));
            w.ResetsAt = dt;
            w.HasResetTime = hasReset;
            return w;
        }

        void RebuildTagFilter()
        {
            if (_cmbTagFilter == null) return;
            string prevVal = (_cmbTagFilter.SelectedIndex >= 0 && _cmbTagFilter.SelectedIndex < _tagFilterValues.Count)
                ? _tagFilterValues[_cmbTagFilter.SelectedIndex]
                : "";
            var counts = _svc.GetAllTagCounts(_allAccounts);
            // 把当前账号上正在使用的标签也记入标签库，之后即使暂时没有账号使用也能继续筛选。
            try { _svc.RememberTags(counts.Where(kv => kv.Value > 0).Select(kv => kv.Key)); } catch { }
            var labels = new List<string>();
            _tagFilterValues.Clear();

            labels.Add("全部标签");
            _tagFilterValues.Add("");
            foreach (var kv in counts)
            {
                labels.Add(kv.Key + " (" + kv.Value + ")");
                _tagFilterValues.Add(kv.Key);
            }
            int untagged = _allAccounts.Count(a => a.Tags.Count == 0);
            if (untagged > 0)
            {
                labels.Add("无标签 (" + untagged + ")");
                _tagFilterValues.Add("__untagged__");
            }

            int selIdx = 0;
            for (int i = 0; i < _tagFilterValues.Count; i++)
            {
                if (string.Equals(_tagFilterValues[i], prevVal, StringComparison.OrdinalIgnoreCase)) { selIdx = i; break; }
            }
            _suppressTagFilterEvent = true;
            _cmbTagFilter.SetItems(labels.ToArray(), selIdx);
            _suppressTagFilterEvent = false;
        }

        void ToggleRowCheck(string label, int rowIndex)
        {
            if (string.IsNullOrEmpty(label)) return;
            var target = _allAccounts.FirstOrDefault(x => string.Equals(x.Label, label, StringComparison.OrdinalIgnoreCase));
            if (IsProtectedAccount(target))
            {
                _toast("当前官方客户端正在运行并使用该账号，已受保护：暂停勾选、测智、唤醒与体检。请先关闭客户端或切换账号。", Theme.Amber);
                return;
            }
            if (_checkedLabels.Contains(label)) _checkedLabels.Remove(label);
            else _checkedLabels.Add(label);
            if (rowIndex >= 0 && rowIndex < _grid.Rows.Count) _grid.InvalidateRow(rowIndex);
            _grid.InvalidateCell(0, -1);
            UpdateBatchBar();
        }

        void ToggleCheckAllVisible()
        {
            if (_filteredAccounts.Count == 0) return;
            var selectable = _filteredAccounts.Where(a => !IsProtectedAccount(a)).ToList();
            if (selectable.Count == 0)
            {
                _toast("当前可见账号正在被官方客户端使用，已受保护，无法勾选。请先关闭客户端。", Theme.Amber);
                return;
            }
            bool allChecked = selectable.All(a => _checkedLabels.Contains(a.Label));
            if (allChecked)
            {
                foreach (var a in selectable) _checkedLabels.Remove(a.Label);
            }
            else
            {
                foreach (var a in selectable) _checkedLabels.Add(a.Label);
            }
            _grid.Invalidate();
            UpdateBatchBar();
        }

        void ClearAllChecks()
        {
            _checkedLabels.Clear();
            _grid.Invalidate();
            UpdateBatchBar();
        }

        public void SetDemoCheckedCount(int count)
        {
            _checkedLabels.Clear();
            for (int i = 0; i < Math.Min(count, _filteredAccounts.Count); i++)
                _checkedLabels.Add(_filteredAccounts[i].Label);
            _grid.Invalidate();
            UpdateBatchBar();
        }

        void UpdateBatchBar()
        {
            int n = _checkedLabels.Count;
            if (n > 0)
            {
                _btnClearCheck.Visible = true;
                _btnClearCheck.Text = "✕ 取消(" + n + ")";
                _btnExport.Text = "导出 (" + n + ")";
                if (_btnReauth != null && !_reauthorizing) _btnReauth.Text = "重新授权(" + n + ")";
                _btnBatchTrash.Text = "移入回收站 (" + n + ")";
                _btnBatchTrash.Variant = ButtonVariant.Danger;
            }
            else
            {
                _btnClearCheck.Visible = false;
                _btnExport.Text = "导出";
                if (_btnReauth != null && !_reauthorizing) _btnReauth.Text = "重新授权";
                _btnBatchTrash.Text = _trashCount > 0 ? ("回收站 (" + _trashCount + ")") : "回收站";
                _btnBatchTrash.Variant = ButtonVariant.Secondary;
            }
        }

        public void RepaintCountdowns()
        {
            if (_quota5h != null) _quota5h.Invalidate();
            if (_quotaWeek != null) _quotaWeek.Invalidate();
            if (_grid != null) _grid.Invalidate();
        }

        bool IsProtectedAccount(AccountSnapshot a)
        {
            return _clientRunning && a != null && a.IsActive && !string.IsNullOrEmpty(_protectedActiveAccountId);
        }

        public void UpdateClientProtection(int runningCount)
        {
            bool running = runningCount > 0;
            bool changed = running != _clientRunning;
            _clientRunning = running;
            if (!running)
            {
                _protectedActiveAccountId = "";
            }
            else
            {
                if (string.IsNullOrEmpty(_protectedActiveAccountId))
                {
                    var cur = _svc.GetCurrentAuth();
                    if (cur != null) _protectedActiveAccountId = cur.AccountId ?? "";
                }
                var active = _allAccounts.FirstOrDefault(x => x.IsActive);
                if (active != null && _checkedLabels.Remove(active.Label)) changed = true;
            }
            if (changed && _grid != null)
            {
                _grid.Invalidate();
                UpdateBatchBar();
            }
        }

        public void FocusSearch()
        {
            if (_txtSearch != null) _txtSearch.Focus();
        }

        double? QuotaRemainingForSort(AccountSnapshot a, string key)
        {
            if (a == null || a.Meta == null) return null;
            if (key == "5h")
            {
                if (!a.HasFiveHourQuota || !a.EffectiveCached5hUsed.HasValue) return null;
                return Math.Max(0.0, Math.Min(100.0, 100.0 - a.EffectiveCached5hUsed.Value));
            }
            if (key == "7d")
            {
                if (!a.EffectiveCachedWeekUsed.HasValue) return null;
                return Math.Max(0.0, Math.Min(100.0, 100.0 - a.EffectiveCachedWeekUsed.Value));
            }
            return null;
        }

        void SetQuotaSort(string key, bool descending)
        {
            _quotaSortKey = key ?? "";
            _quotaSortDescending = descending;
            ApplyFilter();
            _grid.InvalidateCell(2, -1);
        }

        void ShowQuotaSortMenu()
        {
            if (_grid == null) return;
            var m = Theme.CreateDarkMenu();
            m.Items.Add((_quotaSortKey == "5h" && !_quotaSortDescending ? "● " : "    ") + "5h 剩余额度：低 → 高（正序）", null, delegate { SetQuotaSort("5h", false); });
            m.Items.Add((_quotaSortKey == "5h" && _quotaSortDescending ? "● " : "    ") + "5h 剩余额度：高 → 低（倒序）", null, delegate { SetQuotaSort("5h", true); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add((_quotaSortKey == "7d" && !_quotaSortDescending ? "● " : "    ") + "7d 剩余额度：低 → 高（正序）", null, delegate { SetQuotaSort("7d", false); });
            m.Items.Add((_quotaSortKey == "7d" && _quotaSortDescending ? "● " : "    ") + "7d 剩余额度：高 → 低（倒序）", null, delegate { SetQuotaSort("7d", true); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add((string.IsNullOrEmpty(_quotaSortKey) ? "● " : "    ") + "恢复默认排序", null, delegate { SetQuotaSort("", true); });
            m.Closed += delegate { BeginInvoke(new Action(delegate { try { m.Dispose(); } catch { } })); };
            m.Show(Cursor.Position);
        }

        Rectangle QuotaSortChipBounds(Rectangle cell)
        {
            int w = Theme.S(48), h = Theme.S(22);
            return new Rectangle(cell.Right - w - Theme.S(6), cell.Top + (cell.Height - h) / 2, w, h);
        }

        void ApplyFilter()
        {
            string kw = (_txtSearch.Text ?? "").Trim().ToLowerInvariant();
            int mode = _cmbFilter.SelectedIndex;
            string tagFilter = (_cmbTagFilter != null && _cmbTagFilter.SelectedIndex >= 0 && _cmbTagFilter.SelectedIndex < _tagFilterValues.Count)
                ? _tagFilterValues[_cmbTagFilter.SelectedIndex]
                : "";
            _filteredAccounts.Clear();

            foreach (var a in _allAccounts)
            {
                string st = a.EffectiveStatusCode;
                if (mode == 1 && st != "ok") continue;
                if (mode == 2)
                {
                    string fp = a.Meta != null ? (a.Meta.FingerprintVerdict ?? "") : "";
                    if (fp != "clean") continue;
                }
                if (mode == 3)
                {
                    string fp = a.Meta != null ? (a.Meta.FingerprintVerdict ?? "") : "";
                    if (fp != "warn" && fp != "degraded") continue;
                }
                if (mode == 4 && st != "quota_exhausted") continue;
                if (mode == 5 && st != "rate_limited") continue;
                if (mode == 6 && st != "auth_expired" && st != "at_only") continue;
                if (mode == 7)
                {
                    if (!a.SubscriptionExpiryDate.HasValue) continue;
                    double days = (a.SubscriptionExpiryDate.Value - DateTime.Now).TotalDays;
                    if (days < 0 || days > 7) continue;
                }
                if (mode == 8)
                {
                    string p = a.Info != null ? (a.Info.Plan ?? "").ToLowerInvariant() : "";
                    if (p != "pro" && p != "plus" && p != "team") continue;
                }
                if (mode == 9)
                {
                    string p = a.Info != null ? (a.Info.Plan ?? "").ToLowerInvariant() : "";
                    if (p != "free") continue;
                }

                if (tagFilter == "__untagged__")
                {
                    if (a.Tags.Count > 0) continue;
                }
                else if (!string.IsNullOrEmpty(tagFilter))
                {
                    if (a.Meta == null || !a.Meta.HasTag(tagFilter)) continue;
                }

                if (kw.Length > 0)
                {
                    string tagText = a.Meta != null ? (a.Meta.Tag ?? "") : "";
                    string hay = ((a.Label ?? "") + " " + (a.EmailText ?? "") + " " + (a.PlanText ?? "") + " " + tagText + " " + (a.NoteDisplayText ?? "")).ToLowerInvariant();
                    if (hay.IndexOf(kw, StringComparison.Ordinal) < 0) continue;
                }
                _filteredAccounts.Add(a);
            }

            if (!string.IsNullOrEmpty(_quotaSortKey) && _filteredAccounts.Count > 1)
            {
                bool desc = _quotaSortDescending;
                _filteredAccounts.Sort(delegate(AccountSnapshot x, AccountSnapshot y)
                {
                    double? rx = QuotaRemainingForSort(x, _quotaSortKey);
                    double? ry = QuotaRemainingForSort(y, _quotaSortKey);
                    if (!rx.HasValue && !ry.HasValue) return string.Compare(x.Label ?? "", y.Label ?? "", StringComparison.OrdinalIgnoreCase);
                    if (!rx.HasValue) return 1;   // 没有该窗口数据（如 Free/Pro 无 5h）始终排在末尾
                    if (!ry.HasValue) return -1;
                    int cmp = rx.Value.CompareTo(ry.Value);
                    if (cmp == 0) return string.Compare(x.Label ?? "", y.Label ?? "", StringComparison.OrdinalIgnoreCase);
                    return desc ? -cmp : cmp;
                });
            }

            _grid.SuspendLayout();
            _grid.Rows.Clear();
            foreach (var a in _filteredAccounts)
            {
                string sortExp = a.SubscriptionExpiryDate.HasValue ? a.SubscriptionExpiryDate.Value.ToString("yyyy-MM-dd") : "9999-99-99";
                int idx = _grid.Rows.Add("", a.Label, "", sortExp, a.EffectiveStatusCode);
                _grid.Rows[idx].Tag = a;
                _grid.Rows[idx].Height = Theme.S(64);
                if (IsProtectedAccount(a))
                    _grid.Rows[idx].Cells[0].ToolTipText = "当前官方客户端正在运行并使用该账号，已受保护：暂停勾选、测智、唤醒与体检；请先关闭客户端或切换账号";
                try
                {
                    string quickLabel = a.Meta != null ? (a.Meta.QuickLabel ?? "") : "";
                    string fpLabel = a.Meta != null ? (a.Meta.FingerprintLabel ?? "") : "";
                    if (!string.IsNullOrEmpty(quickLabel) || !string.IsNullOrEmpty(fpLabel))
                    {
                        var tipLines = new List<string>();
                        if (a.Meta != null && !string.IsNullOrEmpty(quickLabel))
                        {
                            tipLines.Add("轻量快筛：" + quickLabel + "（不代表模型指纹）");
                            if (!string.IsNullOrEmpty(a.Meta.QuickDetail)) tipLines.Add(a.Meta.QuickDetail);
                            if (!string.IsNullOrEmpty(a.Meta.QuickPow)) tipLines.Add("PoW：" + a.Meta.QuickPow);
                            if (!string.IsNullOrEmpty(a.Meta.QuickTurnstile)) tipLines.Add("Turnstile：" + a.Meta.QuickTurnstile);
                            if (!string.IsNullOrEmpty(a.Meta.QuickPersona)) tipLines.Add("Persona：" + a.Meta.QuickPersona);
                            if (!string.IsNullOrEmpty(a.Meta.QuickCheckedAt)) tipLines.Add("快筛时间：" + a.Meta.QuickCheckedAt);
                        }
                        if (a.Meta != null && !string.IsNullOrEmpty(fpLabel))
                        {
                            tipLines.Add("模型指纹：" + fpLabel + (string.IsNullOrEmpty(a.Meta.FingerprintPredicted) ? "" : (" · 判定 " + a.Meta.FingerprintPredicted)));
                            if (!string.IsNullOrEmpty(a.Meta.FingerprintRequested)) tipLines.Add("请求模型：" + a.Meta.FingerprintRequested);
                            if (!string.IsNullOrEmpty(a.Meta.FingerprintDetail)) tipLines.Add(a.Meta.FingerprintDetail);
                            if (!string.IsNullOrEmpty(a.Meta.FingerprintCheckedAt)) tipLines.Add("指纹检测时间：" + a.Meta.FingerprintCheckedAt);
                        }
                        _grid.Rows[idx].Cells[4].ToolTipText = string.Join("\n", tipLines.ToArray());
                    }
                }
                catch { }
            }
            _grid.ResumeLayout();
            _grid.InvalidateCell(0, -1);
        }

        void Grid_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _grid.Rows.Count) return;
            var a = _grid.Rows[e.RowIndex].Tag as AccountSnapshot;
            if (a == null) return;
            bool isChecked = _checkedLabels.Contains(a.Label);
            if (a.IsActive)
            {
                e.CellStyle.BackColor = Theme.BgActiveRow;
                e.CellStyle.SelectionBackColor = Theme.BgActiveRowSel;
            }
            else if (isChecked)
            {
                e.CellStyle.BackColor = Theme.BgCheckedRow;
                e.CellStyle.SelectionBackColor = Theme.BgCheckedRowSel;
            }
            else
            {
                e.CellStyle.BackColor = e.RowIndex % 2 == 1 ? Theme.BgTableAlt : Theme.BgCard;
                e.CellStyle.SelectionBackColor = Theme.BgSelectedRow;
            }
        }

        // ────────────────────────────── Sub2API / Antigravity 双行自绘单元格 + 勾选框 + 小本本标签按钮 ──────────────────────────────

        static RectangleF GetNotebookRect(Rectangle cellBounds)
        {
            float sz = Theme.Sf(24f);
            return new RectangleF(cellBounds.Right - sz - Theme.Sf(10f), cellBounds.Top + (cellBounds.Height - sz) / 2f, sz, sz);
        }

        bool IsLocalPointInNotebook(int rowIndex, Point localPt)
        {
            if (rowIndex < 0 || rowIndex >= _grid.Rows.Count) return false;
            var rect = _grid.GetCellDisplayRectangle(4, rowIndex, false);
            if (rect.Width <= 0 || rect.Height <= 0) return false;
            var nb = GetNotebookRect(new Rectangle(0, 0, rect.Width, rect.Height));
            nb.Inflate(Theme.Sf(3f), Theme.Sf(3f));
            return nb.Contains(localPt);
        }

        static Color QuotaBarColor(double remaining)
        {
            if (remaining <= 15.0) return Theme.IsLight ? Color.FromArgb(220, 38, 38) : Color.FromArgb(225, 72, 92);
            if (remaining <= 50.0) return Theme.IsLight ? Color.FromArgb(217, 119, 6) : Color.FromArgb(217, 155, 62);
            return Theme.IsLight ? Color.FromArgb(5, 150, 105) : Color.FromArgb(52, 178, 126);
        }

        void Grid_CellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            // Col 0 表头：全选 / 半选 / 未选复选框
            if (e.RowIndex == -1 && e.ColumnIndex == 0)
            {
                var gh = e.Graphics;
                gh.SmoothingMode = SmoothingMode.AntiAlias;
                using (var bg = new SolidBrush(Theme.BgHeader)) gh.FillRectangle(bg, e.CellBounds);
                using (var sep = new Pen(Theme.BorderStrong, 1f))
                    gh.DrawLine(sep, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);
                int selectableInView = _filteredAccounts.Count(x => !IsProtectedAccount(x));
                int checkedInView = _filteredAccounts.Count(x => !IsProtectedAccount(x) && _checkedLabels.Contains(x.Label));
                int st = (selectableInView > 0 && checkedInView == selectableInView) ? 1 : (checkedInView > 0 ? 2 : 0);
                Theme.DrawCheckBox(gh, e.CellBounds, st);
                e.Handled = true;
                return;
            }

            // Col 2 表头：标题「剩余额度」+ 右侧小排序按钮（点击表头任意位置弹出排序菜单）
            if (e.RowIndex == -1 && e.ColumnIndex == 2)
            {
                var gh = e.Graphics;
                gh.SmoothingMode = SmoothingMode.AntiAlias;
                gh.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                using (var bg = new SolidBrush(Theme.BgHeader)) gh.FillRectangle(bg, e.CellBounds);
                using (var sep = new Pen(Theme.BorderStrong, 1f))
                    gh.DrawLine(sep, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);
                var titleRect = new RectangleF(
                    e.CellBounds.Left + Theme.Sf(8f), e.CellBounds.Top,
                    Math.Max(Theme.Sf(10f), e.CellBounds.Width - Theme.Sf(68f)), e.CellBounds.Height);
                using (var sfTitle = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                using (var tbTitle = new SolidBrush(Theme.TextSecondary))
                    gh.DrawString("剩余额度", Theme.FSmallBold, tbTitle, titleRect, sfTitle);

                Rectangle chip = QuotaSortChipBounds(e.CellBounds);
                bool activeSort = !string.IsNullOrEmpty(_quotaSortKey);
                Color chipBg = activeSort ? Theme.EmeraldBg : Theme.BgInput;
                Color chipFg = activeSort ? Theme.Emerald : Theme.TextSecondary;
                Color chipBd = activeSort ? Theme.EmeraldBorder : Theme.BorderStrong;
                using (var path = Theme.RoundRect(new RectangleF(chip.X, chip.Y, chip.Width, chip.Height), Theme.Sf(6f)))
                {
                    using (var br = new SolidBrush(chipBg)) gh.FillPath(br, path);
                    using (var pen = new Pen(chipBd, 1f)) gh.DrawPath(pen, path);
                }
                string chipText = _quotaSortKey == "5h"
                    ? ("5h" + (_quotaSortDescending ? "↓" : "↑"))
                    : (_quotaSortKey == "7d" ? ("7d" + (_quotaSortDescending ? "↓" : "↑")) : "排序▾");
                using (var sfChip = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                using (var brText = new SolidBrush(chipFg))
                    gh.DrawString(chipText, Theme.FTiny, brText, new RectangleF(chip.X, chip.Y, chip.Width, chip.Height), sfChip);
                e.Handled = true;
                return;
            }

            if (e.RowIndex < 0 || e.RowIndex >= _grid.Rows.Count) return;
            var a = _grid.Rows[e.RowIndex].Tag as AccountSnapshot;
            if (a == null) return;

            e.PaintBackground(e.CellBounds, true);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            // 底部分隔线
            using (var sep = new Pen(Theme.Border, 1f))
                g.DrawLine(sep, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);

            Rectangle b = e.CellBounds;
            bool mask = _svc.Settings.PrivacyMode;

            if (e.ColumnIndex == 0)
            {
                if (IsProtectedAccount(a)) Theme.DrawCheckBox(g, b, 3);
                else Theme.DrawCheckBox(g, b, _checkedLabels.Contains(a.Label) ? 1 : 0);
                e.Handled = true;
            }
            else if (e.ColumnIndex == 1)
            {
                // Col 1: 账号标签 + 套餐徽章 + 多标签徽章 / 邮箱 + 备注
                float x = b.Left + Theme.Sf(10f);
                float y1 = b.Top + Theme.Sf(11f);
                float y2 = b.Top + Theme.Sf(36f);

                if (a.IsActive)
                {
                    using (var dot = new SolidBrush(Theme.Emerald))
                        g.FillEllipse(dot, x, y1 + Theme.Sf(5.5f), Theme.Sf(7.5f), Theme.Sf(7.5f));
                    x += Theme.Sf(12f);
                }
                else if (a.Meta != null && a.Meta.Pinned)
                {
                    using (var sb = new SolidBrush(Theme.Amber))
                        g.DrawString("★", Theme.FTiny, sb, x - Theme.Sf(1f), y1 + Theme.Sf(2f));
                    x += Theme.Sf(13f);
                }

                string lbl = a.Label ?? "";
                SizeF lblSz = g.MeasureString(lbl, Theme.FBodyBold);
                using (var tb = new SolidBrush(a.IsActive ? Theme.Emerald : Theme.TextPrimary))
                    g.DrawString(lbl, Theme.FBodyBold, tb, x, y1);

                float pillX = x + lblSz.Width + Theme.Sf(6f);
                Color pbg, pfg, pbd;
                Theme.GetPlanColors(a.PlanText, out pbg, out pfg, out pbd);
                float pw = Theme.DrawPill(g, pillX, y1 + Theme.Sf(0.5f), Theme.Sf(18f), a.PlanText, Theme.FTiny, pbg, pfg, pbd);
                pillX += pw + Theme.Sf(5f);

                var tags = a.Tags;
                for (int ti = 0; ti < tags.Count; ti++)
                {
                    float maxRight = b.Right - Theme.Sf(34f);
                    if (pillX >= maxRight)
                    {
                        int leftCnt = tags.Count - ti;
                        if (pillX < b.Right - Theme.Sf(14f))
                            Theme.DrawPill(g, pillX, y1 + Theme.Sf(0.5f), Theme.Sf(18f), "+" + leftCnt, Theme.FTiny, Theme.BgInput, Theme.TextMuted, Theme.BorderStrong);
                        break;
                    }
                    Color tbg, tfg, tbd;
                    Theme.GetTagPillColors(tags[ti], out tbg, out tfg, out tbd);
                    float tw = Theme.DrawPill(g, pillX, y1 + Theme.Sf(0.5f), Theme.Sf(18f), tags[ti], Theme.FTiny, tbg, tfg, tbd);
                    pillX += tw + Theme.Sf(4f);
                }

                string sub = PrivacyHelper.MaskEmail(a.EmailText, mask);
                if (a.Meta != null && !string.IsNullOrEmpty(a.Meta.Note)) sub += "  ·  " + a.Meta.Note;
                using (var bSub = new SolidBrush(Theme.TextMuted))
                {
                    g.DrawString(sub, Theme.FTiny, bSub, new RectangleF(b.Left + Theme.Sf(10f), y2, b.Width - Theme.Sf(18f), Theme.Sf(18f)), Theme.SfLeftEllipsis);
                }
                e.Handled = true;
            }
            else if (e.ColumnIndex == 2)
            {
                // Col 2: 配额进度条（有 5h 额度时双行 5h · 7d；Free/Pro 只有一条剩余额度）
                bool has5h = a.Meta != null && a.Meta.Cached5hUsed.HasValue && a.HasFiveHourQuota;
                bool has7d = a.Meta != null && a.Meta.CachedWeekUsed.HasValue;
                if (!has5h && !has7d)
                {
                    using (var bm = new SolidBrush(Theme.TextMuted))
                        g.DrawString("— 未采样", Theme.FTiny, bm, new RectangleF(b.Left + Theme.Sf(10f), b.Top, b.Width - Theme.Sf(16f), b.Height), Theme.SfLeftCenter);
                    e.Handled = true;
                    return;
                }

                if (a.HasFiveHourQuota)
                {
                    DrawQuotaMiniRow(g, b, Theme.Sf(6f), has5h && a.EffectiveCached5hUsed.HasValue ? a.EffectiveCached5hUsed.Value : -1, a.Meta != null ? a.Meta.Cached5hResetsAt : "");
                    DrawQuotaMiniRow(g, b, Theme.Sf(34f), has7d && a.EffectiveCachedWeekUsed.HasValue ? a.EffectiveCachedWeekUsed.Value : -1, a.Meta != null ? a.Meta.CachedWeekResetsAt : "");
                }
                else
                {
                    // Free / Pro 没有 5h 额度，只显示一条剩余额度进度条
                    DrawQuotaMiniRow(g, b, Theme.Sf(18f), has7d && a.EffectiveCachedWeekUsed.HasValue ? a.EffectiveCachedWeekUsed.Value : -1, a.Meta != null ? a.Meta.CachedWeekResetsAt : "");
                }
                e.Handled = true;
            }
            else if (e.ColumnIndex == 3)
            {
                // Col 3: 会员到期（主行）+ 登录凭证到期（次行）
                var subDt = a.SubscriptionExpiryDate;
                var tokDt = a.TokenExpiryDate;
                float x = b.Left + Theme.Sf(10f);
                if (subDt.HasValue)
                {
                    string dateStr = subDt.Value.ToString("yyyy-MM-dd");
                    using (var bd = new SolidBrush(Theme.TextPrimary))
                        g.DrawString(dateStr, Theme.FMonoSmall, bd, x, b.Top + Theme.Sf(4f));
                    int days = (int)Math.Ceiling((subDt.Value - DateTime.Now).TotalDays);
                    string badgeTxt = days < 0 ? "已过期" : (days == 0 ? "今日到期" : ("剩 " + days + " 天"));
                    Color bg, fg, bdCol;
                    if (days <= 0) { bg = Theme.RedBg; fg = Theme.Red; bdCol = Theme.RedBorder; }
                    else if (days <= 5) { bg = Theme.RedBg; fg = Theme.Red; bdCol = Theme.RedBorder; }
                    else if (days <= 12) { bg = Theme.AmberBg; fg = Theme.Amber; bdCol = Theme.AmberBorder; }
                    else { bg = Theme.BgHeader; fg = Theme.TextSecondary; bdCol = Theme.BorderStrong; }
                    DrawSquarePill(g, x, b.Top + Theme.Sf(22f), Theme.Sf(18f), badgeTxt, bg, fg, bdCol);
                }
                else
                {
                    using (var bm = new SolidBrush(Theme.TextMuted))
                        g.DrawString("--", Theme.FMonoSmall, bm, x, b.Top + Theme.Sf(4f));
                }
                if (tokDt.HasValue)
                {
                    string tokTxt = "凭证 " + tokDt.Value.ToString("MM-dd HH:mm");
                    using (var bt = new SolidBrush(tokDt.Value < DateTime.Now ? Theme.Red : Theme.TextMuted))
                        g.DrawString(tokTxt, Theme.FMicro, bt, x, b.Top + Theme.Sf(44f));
                }
                e.Handled = true;
            }
            else if (e.ColumnIndex == 4)
            {
                // Col 4: 授权与配额状态 + 右侧「小本本」一键添加标签图标
                float x = b.Left + Theme.Sf(10f);
                float cy = b.Top + b.Height / 2f;
                string st = a.EffectiveStatusCode;
                string qLabel = a.Meta != null ? (a.Meta.QuickLabel ?? "") : "";
                string qStatus = a.Meta != null ? (a.Meta.QuickStatus ?? "") : "";
                string fpVerdict = a.Meta != null ? (a.Meta.FingerprintVerdict ?? "") : "";
                if (st == "rate_limited")
                {
                    // 仅“模型容量限流”（Selected model is at capacity / 429）显示限流；额度用尽只体现在进度条。
                    qLabel = "限流"; qStatus = "rate_limited";
                }
                else if (st == "auth_expired")
                {
                    qLabel = "失效"; qStatus = "auth_expired";
                }
                else if (st == "at_only")
                {
                    qLabel = "仅 AT 授权"; qStatus = "at_only";
                }
                else if (a.Meta != null && !string.IsNullOrEmpty(fpVerdict))
                {
                    if (fpVerdict == "clean") { qLabel = "满血"; qStatus = "fingerprint_clean"; }
                    else if (fpVerdict == "degraded") { qLabel = "已改派"; qStatus = "fingerprint_degraded"; }
                    else if (fpVerdict == "warn") { qLabel = "疑似改派"; qStatus = "fingerprint_warn"; }
                }

                if (!string.IsNullOrEmpty(qLabel))
                {
                    Color qbg, qfg, qbd;
                if (qStatus == "normal" || qStatus == "fingerprint_clean") { qbg = Theme.EmeraldBg; qfg = Theme.Emerald; qbd = Theme.EmeraldBorder; }
                else if (qStatus == "light_risk" || qStatus == "rate_limited" || qStatus == "quota_exhausted") { qbg = Theme.AmberBg; qfg = Theme.Amber; qbd = Theme.AmberBorder; }
                    else if (qStatus == "high_risk" || qStatus == "suspect_degraded" || qStatus == "auth_expired" || qStatus == "fingerprint_degraded") { qbg = Theme.RedBg; qfg = Theme.Red; qbd = Theme.RedBorder; }
                else if (qStatus == "fingerprint_warn") { qbg = Theme.AmberBg; qfg = Theme.Amber; qbd = Theme.AmberBorder; }
                else if (qStatus == "at_only") { qbg = Theme.SkyBg; qfg = Theme.Sky; qbd = Theme.SkyBorder; }
                    else if (qStatus == "frozen") { qbg = Theme.SkyBg; qfg = Theme.Sky; qbd = Theme.SkyBorder; }
                    else { qbg = Theme.BgInput; qfg = Theme.TextSecondary; qbd = Theme.BorderStrong; }
                    DrawSquarePill(g, x, cy - Theme.Sf(11f), Theme.Sf(22f), qLabel, qbg, qfg, qbd);
                }
                else if (st == "rate_limited")
                {
                    DrawSquarePill(g, x, cy - Theme.Sf(11f), Theme.Sf(22f), "429 达上限", Theme.AmberBg, Theme.Amber, Theme.AmberBorder);
                }
                else if (st == "auth_expired")
                {
                    DrawSquarePill(g, x, cy - Theme.Sf(11f), Theme.Sf(22f), "授权过期", Theme.RedBg, Theme.Red, Theme.RedBorder);
                }
                else if (st == "at_only")
                {
                    DrawSquarePill(g, x, cy - Theme.Sf(11f), Theme.Sf(22f), "仅 AT 授权", Theme.SkyBg, Theme.Sky, Theme.SkyBorder);
                }
                else
                {
                    if (a.IsActive)
                    {
                        Theme.DrawPill(g, x, cy - Theme.Sf(11f), Theme.Sf(22f), "● 使用中", Theme.FTiny, Theme.EmeraldBg, Theme.Emerald, Theme.EmeraldBorder);
                    }
                    else
                    {
                        using (var dot = new SolidBrush(Theme.Emerald))
                            g.FillEllipse(dot, x, cy - Theme.Sf(3f), Theme.Sf(6.5f), Theme.Sf(6.5f));
                        using (var tb = new SolidBrush(Theme.TextPrimary))
                            g.DrawString("可用", Theme.FSmall, tb, x + Theme.Sf(11f), cy - Theme.Sf(8f));
                    }
                }

                // 状态右侧「小本本」标签快捷按钮
                var nbRect = GetNotebookRect(b);
                bool nbHover = (e.RowIndex == _hoverTagRow);
                bool hasTags = a.Tags.Count > 0;
                Color nbBg = nbHover ? Theme.SkyBg : (hasTags ? Theme.BgHeader : Color.Transparent);
                Color nbBd = nbHover ? Theme.Sky : (hasTags ? Theme.BorderStrong : Theme.Border);
                Color nbFg = nbHover ? Theme.Sky : (hasTags ? Theme.TextPrimary : Theme.TextMuted);
                using (var nbPath = Theme.RoundRect(nbRect, Theme.Sf(6f)))
                {
                    if (nbBg != Color.Transparent)
                        using (var nbb = new SolidBrush(nbBg)) g.FillPath(nbb, nbPath);
                    using (var nbp = new Pen(nbBd, 1f)) g.DrawPath(nbp, nbPath);
                }
                var glyphRect = new RectangleF(nbRect.X + Theme.Sf(4.5f), nbRect.Y + Theme.Sf(4.5f), nbRect.Width - Theme.Sf(9f), nbRect.Height - Theme.Sf(9f));
                Theme.DrawNotebookIcon(g, glyphRect, nbFg);
                e.Handled = true;
            }
        }

        static void DrawQuotaMiniRow(Graphics g, Rectangle cell, float offsetY, double used, string resetsAt)
        {
            bool resetPassed = AccountMeta.IsResetTimePassed(resetsAt);
            if (resetPassed) used = 0.0;
            float x = cell.Left + Theme.Sf(10f);
            float y = cell.Top + offsetY;
            float pctW = Theme.Sf(36f);
            float barX = x;
            float avail = Math.Max(Theme.Sf(34f), cell.Width - Theme.Sf(20f) - pctW);
            float barW = Math.Min(Theme.Sf(70f), avail);
            float barH = Theme.Sf(5.2f);
            float barY = y + Theme.Sf(4.2f);

            using (var trackPath = Theme.RoundRect(new RectangleF(barX, barY, barW, barH), barH / 2f))
            using (var trackBrush = new SolidBrush(Theme.TrackBg))
                g.FillPath(trackBrush, trackPath);

            if (used >= 0)
            {
                double clampedUsed = Math.Max(0, Math.Min(100, used));
                double remaining = 100.0 - clampedUsed;
                if (remaining > 0.5)
                {
                    float fw = Math.Max(barH, barW * (float)(remaining / 100.0));
                    using (var fp = Theme.RoundRect(new RectangleF(barX, barY, Math.Min(barW, fw), barH), barH / 2f))
                    using (var fb = new SolidBrush(QuotaBarColor(remaining)))
                        g.FillPath(fb, fp);
                }
                string pctTxt = Math.Round(remaining).ToString("0") + "%";
                Color pctCol = remaining <= 15 ? Theme.Red : Theme.TextPrimary;
                using (var bp = new SolidBrush(pctCol))
                    g.DrawString(pctTxt, Theme.FMonoSmall, bp, new RectangleF(barX + barW + Theme.Sf(4f), y - Theme.Sf(1f), pctW - Theme.Sf(2f), Theme.Sf(15f)), Theme.SfRight);

                string cd = AccountOpsDialog.FormatShortCountdown(resetsAt);
                if (!string.IsNullOrEmpty(cd))
                {
                    Color cdCol = cd == "已重置" ? Theme.Emerald : (remaining <= 5 ? Theme.Amber : Theme.TextMuted);
                    using (var bcd = new SolidBrush(cdCol))
                        g.DrawString(cd, Theme.FMicro, bcd, new RectangleF(barX, y + Theme.Sf(12f), barW + pctW, Theme.Sf(13f)), Theme.SfLeftEllipsis);
                }
            }
            else
            {
                using (var bm = new SolidBrush(Theme.TextMuted))
                    g.DrawString("—", Theme.FTiny, bm, new RectangleF(barX + barW + Theme.Sf(4f), y, pctW - Theme.Sf(2f), Theme.Sf(15f)), Theme.SfRight);
            }
        }

        static void DrawSquarePill(Graphics g, float x, float y, float h, string text, Color bg, Color fg, Color border)
        {
            SizeF sz = g.MeasureString(text, Theme.FTiny);
            float w = Math.Max(Theme.Sf(42f), sz.Width + Theme.Sf(12f));
            var r = new RectangleF(x, y, w, h);
            using (var path = Theme.RoundRect(r, Theme.Sf(4.5f)))
            using (var bb = new SolidBrush(bg))
            using (var bp = new Pen(border, 1f))
            using (var bt = new SolidBrush(fg))
            {
                g.FillPath(bb, path);
                g.DrawPath(bp, path);
                g.DrawString(text, Theme.FTiny, bt, new RectangleF(r.X, r.Y - 0.5f, r.Width, r.Height + 1f), Theme.SfCenter);
            }
        }

        // ────────────────────────────── 导入中心与配额同步 ──────────────────────────────

        public void OpenImportHub(int initialTab)
        {
            using (var dlg = new ImportHubDialog(_svc, initialTab, delegate { _notifyGlobalRefresh(); }))
            {
                dlg.ShowDialog(FindForm());
                if (dlg.ImportedTotal > 0)
                {
                    _notifyGlobalRefresh();
                    _toast("已导入 " + dlg.ImportedTotal + " 个账号存档", Theme.Emerald);
                }
            }
        }

        public void ImportFromFilesDialog() { OpenImportHub(1); }

        public void OpenExportDialog(int initialTab)
        {
            using (var dlg = new ExportDialog(_svc, initialTab, BatchTargets(), _allAccounts, null, null))
            {
                dlg.ShowDialog(FindForm());
            }
        }

        List<AccountSnapshot> OpsTargets()
        {
            if (_checkedLabels.Count > 0)
            {
                var checkedList = new List<AccountSnapshot>();
                foreach (var a in _allAccounts)
                {
                    if (_checkedLabels.Contains(a.Label)) checkedList.Add(a);
                }
                if (checkedList.Count > 0) return checkedList;
            }
            return _filteredAccounts.Count > 0 ? new List<AccountSnapshot>(_filteredAccounts) : new List<AccountSnapshot>(_allAccounts);
        }

        public void OpenOpsDialog(string kind)
        {
            string kindKey = string.Equals(kind, "wake", StringComparison.OrdinalIgnoreCase) ? "wake" : "intel";
            AccountOpsDialog existing;
            if (_modelessOps.TryGetValue(kindKey, out existing) && existing != null && !existing.IsDisposed)
            {
                if (existing.WindowState == FormWindowState.Minimized) existing.WindowState = FormWindowState.Normal;
                existing.Activate();
                return;
            }
            var targets = OpsTargets();
            if (targets.Count == 0)
            {
                _toast("当前号池为空，请先导入或保存账号存档", Theme.Amber);
                return;
            }
            // 客户端正在运行时，当前官方登录账号受保护：测智/唤醒目标自动排除它，避免与官方客户端并发使用同一账号。
            bool clientRunningNow = _svc.GetRunningClients().Count > 0;
            if (clientRunningNow)
            {
                string protectedId = "";
                var curNow = _svc.GetCurrentAuth();
                if (curNow != null) protectedId = curNow.AccountId ?? "";
                if (!string.IsNullOrEmpty(protectedId))
                {
                    int skipped = 0;
                    var filtered = new List<AccountSnapshot>();
                    foreach (var a in targets)
                    {
                        if (a != null && a.Info != null && string.Equals(a.Info.AccountId ?? "", protectedId, StringComparison.OrdinalIgnoreCase))
                        { skipped++; continue; }
                        filtered.Add(a);
                    }
                    if (skipped > 0)
                    {
                        targets = filtered;
                        if (targets.Count == 0)
                        {
                            _toast("官方客户端正在运行并使用当前登录账号（受保护），没有其它可测试账号；如需检测当前账号请先关闭客户端。", Theme.Amber);
                            return;
                        }
                        _toast("官方客户端正在运行：已自动排除当前登录账号，不对其进行" + (kindKey == "wake" ? "唤醒" : "测智") + "。", Theme.Amber);
                    }
                }
            }
            // 测智/唤醒使用独立的非模态窗口：测试期间可以单独最小化、还原和缩放，不会阻塞或带着主面板一起最小化。
            var dlg = new AccountOpsDialog(_svc, kindKey, targets, delegate { _notifyGlobalRefresh(); });
            dlg.FormClosed += delegate
            {
                AccountOpsDialog cur;
                if (_modelessOps.TryGetValue(kindKey, out cur) && ReferenceEquals(cur, dlg)) _modelessOps.Remove(kindKey);
                try { _notifyGlobalRefresh(); } catch { }
            };
            _modelessOps[kindKey] = dlg;
            dlg.Show(FindForm());
        }

        List<AccountSnapshot> BatchTargets()
        {
            if (_checkedLabels.Count > 0)
            {
                var checkedList = new List<AccountSnapshot>();
                foreach (var a in _allAccounts)
                {
                    if (_checkedLabels.Contains(a.Label)) checkedList.Add(a);
                }
                if (checkedList.Count > 0) return checkedList;
            }
            return SelectedAccounts();
        }

        public bool AnyOpsRunning()
        {
            foreach (var kv in _modelessOps)
            {
                var d = kv.Value;
                if (d != null && !d.IsDisposed && d.IsRunning) return true;
            }
            return false;
        }

        bool BlockSwitchIfOpsRunning()
        {
            if (!AnyOpsRunning()) return false;
            _toast("测智 / 指纹 / 唤醒任务正在运行：已全局锁定切号与回滚，任务结束或手动停止后自动恢复。", Theme.Amber);
            return true;
        }

        void BatchManageTags(List<AccountSnapshot> targets)
        {
            if (targets == null || targets.Count == 0)
            {
                _toast("请先勾选左侧复选框或选中至少一个账号", Theme.Amber);
                return;
            }
            string title = targets.Count == 1
                ? ("目标账号：" + targets[0].Label + "（" + PrivacyHelper.MaskEmail(targets[0].EmailText, _svc.Settings.PrivacyMode) + "）")
                : ("目标：已选择 " + targets.Count + " 个账号");
            var existing = _svc.GetAllTagCounts(_allAccounts).Select(kv => kv.Key).ToList();
            string initTags = targets.Count == 1 && targets[0].Meta != null ? targets[0].Meta.Tag : "";

            List<string> tags;
            string mode;
            if (DarkDialogs.PromptBatchTags(FindForm(), title, existing, initTags, out tags, out mode))
            {
                int updated = _svc.BatchUpdateTags(targets, tags, mode);
                _notifyGlobalRefresh();
                string verb = mode == "clear" ? "已清空标签" : (mode == "remove" ? "已移除标签" : (mode == "replace" ? "已更新标签" : "已追加标签"));
                _toast(verb + "（影响 " + updated + " 个账号）", Theme.Emerald);
            }
        }

        void SyncAccountsQuotaAsync(List<AccountSnapshot> targets)
        {
            if (_syncingQuota) { _toast("正在刷新状态，请稍候…", Theme.Sky); return; }
            if (targets == null || targets.Count == 0) targets = new List<AccountSnapshot>(_filteredAccounts);
            if (targets.Count == 0) { _toast("当前没有可查询的账号", Theme.Amber); return; }

            // 客户端进程保护：当前官方登录账号正在被运行的 Codex/ChatGPT 客户端使用时，不对其发起额度探测/刷新。
            int protectedSkipped = 0;
            bool clientRunningNow = _svc.GetRunningClients().Count > 0;
            if (clientRunningNow)
            {
                string protectedId = "";
                var curNow = _svc.GetCurrentAuth();
                if (curNow != null) protectedId = curNow.AccountId ?? "";
                if (!string.IsNullOrEmpty(protectedId))
                {
                    var filtered = new List<AccountSnapshot>();
                    foreach (var a in targets)
                    {
                        if (a != null && a.Info != null && string.Equals(a.Info.AccountId ?? "", protectedId, StringComparison.OrdinalIgnoreCase))
                        {
                            protectedSkipped++;
                            continue;
                        }
                        filtered.Add(a);
                    }
                    targets = filtered;
                }
            }
            if (protectedSkipped > 0)
                _toast("官方客户端正在运行：已自动跳过当前登录账号（受保护），不会对其发起刷新。", Theme.Amber);
            if (targets == null || targets.Count == 0)
            {
                _toast("没有可查询的其它账号（当前登录账号在客户端运行时受保护）", Theme.Amber);
                return;
            }

            var payloadList = new List<Dictionary<string, object>>();
            var byLabel = new Dictionary<string, AccountSnapshot>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in targets)
            {
                var toks = _svc.ReadRawTokens(a.FilePath);
                string at = toks.ContainsKey("access_token") ? toks["access_token"] : "";
                string rt = toks.ContainsKey("refresh_token") ? toks["refresh_token"] : "";
                if (string.IsNullOrEmpty(at) && string.IsNullOrEmpty(rt)) continue;
                var item = new Dictionary<string, object>();
                item["label"] = a.Label;
                item["email"] = a.Info != null ? (a.Info.Email ?? "") : "";
                item["account_id"] = a.Info != null ? (a.Info.AccountId ?? "") : "";
                item["access_token"] = at;
                item["refresh_token"] = rt;
                payloadList.Add(item);
                byLabel[a.Label] = a;
            }
            if (payloadList.Count == 0) { _toast("选中的账号均缺少 Token", Theme.Amber); return; }

            _syncingQuota = true;
            _btnQuotaSync.Enabled = false;
            _btnQuotaSync.Text = "体检中…";
            _toast("正在检查 " + payloadList.Count + " 个账号的额度与轻量满血快筛…" +
                (protectedSkipped > 0 ? "（已跳过客户端正在使用的账号）" : ""), Theme.Sky);

            var req = new Dictionary<string, object>();
            req["op"] = "fetch_quota";
            req["accounts"] = payloadList;
            req["proxy"] = _svc.Settings.DefaultProxy ?? "";
            req["use_system_proxy"] = _svc.Settings.UseSystemProxy;
            var opts = new Dictionary<string, object>();
            opts["circuit_breaker_limit"] = _svc.Settings.CircuitBreakerLimit;
            opts["delay_min"] = Math.Min(1.5, _svc.Settings.DelayMinSeconds);
            opts["delay_max"] = Math.Min(3.0, _svc.Settings.DelayMaxSeconds);
            opts["timeout"] = 25;
            opts["workers"] = Math.Max(1, Math.Min(8, _svc.Settings.Workers <= 1 ? 3 : _svc.Settings.Workers));
            opts["light_probe"] = true;
            opts["quick_max_age_seconds"] = 300;
            var qPool = ParseSettingsProxyPool();
            if (qPool.Count > 0) opts["proxy_pool"] = qPool;
            req["options"] = opts;
            string jsonPayload = _svc.SerializeJson(req);

            ThreadPool.QueueUserWorkItem(delegate
            {
                int ok = 0, total = payloadList.Count;
                string errMsg = "";
                string firstFailDetail = "";
                var stderrBuf = new StringBuilder();
                try
                {
                    string script = _svc.FindHelperScript();
                    if (script == null) { errMsg = "找不到 helper\\codexpanel_helper.py"; }
                    else
                    {
                        string perr;
                        var proc = _svc.StartPythonHelper(script, out perr);
                        if (proc == null) { errMsg = "启动 Python 失败（需 curl_cffi 和 pyotp）"; }
                        else
                        {
                            using (proc)
                            {
                                proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                                {
                                    if (!string.IsNullOrEmpty(e.Data) && stderrBuf.Length < 600) stderrBuf.AppendLine(e.Data);
                                };
                                proc.BeginErrorReadLine();
                                byte[] bytes = new UTF8Encoding(false).GetBytes(jsonPayload);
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
                                    if (type == "fatal") { errMsg = CodexService.Str(ev, "error") ?? "依赖缺失"; break; }
                                    if (type == "result")
                                    {
                                        string lbl = CodexService.Str(ev, "label") ?? "";
                                        AccountSnapshot snap;
                                        if (!byLabel.TryGetValue(lbl, out snap)) continue;
                                        string metaKey = snap.MetaKey;

                                        string newAt = CodexService.Str(ev, "refreshed_access_token") ?? "";
                                        if (!string.IsNullOrEmpty(newAt))
                                        {
                                            _svc.UpdateSnapshotTokens(snap.FilePath,
                                                CodexService.Str(ev, "refreshed_id_token") ?? "",
                                                newAt,
                                                CodexService.Str(ev, "refreshed_refresh_token") ?? "");
                                        }

                                        double? u5 = ev.ContainsKey("five_hour_used") && ev["five_hour_used"] != null ? (double?)CodexService.Num(ev["five_hour_used"]) : null;
                                        double? uw = ev.ContainsKey("weekly_used") && ev["weekly_used"] != null ? (double?)CodexService.Num(ev["weekly_used"]) : null;
                                        string authDet = CodexService.Str(ev, "auth_detail") ?? "";
                                        string resErr = CodexService.Str(ev, "error") ?? "";
                                        _svc.UpdateQuotaAndStatus(metaKey, u5, CodexService.Str(ev, "five_hour_resets_at") ?? "",
                                            uw, CodexService.Str(ev, "weekly_resets_at") ?? "",
                                            CodexService.Str(ev, "subscription_until") ?? "",
                                            CodexService.Str(ev, "auth_status") ?? "",
                                            authDet);
                                        string qStatus = CodexService.Str(ev, "quick_status") ?? "";
                                        string qLabel = CodexService.Str(ev, "quick_label") ?? "";
                                        string qDetail = CodexService.Str(ev, "quick_detail") ?? "";
                                        string qPow = CodexService.Str(ev, "quick_pow") ?? "";
                                        string qTurn = CodexService.Str(ev, "quick_turnstile") ?? "";
                                        string qPersona = CodexService.Str(ev, "quick_persona") ?? "";
                                        string qAt = CodexService.Str(ev, "quick_checked_at") ?? "";
                                        string evAuthStatus = CodexService.Str(ev, "auth_status") ?? "";
                                        string evErrCode = CodexService.Str(ev, "error_code") ?? "";
                                        if (string.IsNullOrEmpty(qStatus))
                                        {
                                            if (evErrCode == "account_frozen") { qStatus = "frozen"; qLabel = "静置"; qDetail = "回收站静置，已跳过联网操作"; }
                                            else if (evAuthStatus == "quota_exhausted") { qStatus = "unknown"; qLabel = "未测"; qDetail = "额度已用尽（进度条已反映）；可照常查看指纹/快筛状态"; }
                                            else if (evAuthStatus == "rate_limited") { qStatus = "rate_limited"; qLabel = "限流"; qDetail = !string.IsNullOrEmpty(authDet) ? authDet : resErr; }
                                            else if (evAuthStatus == "auth_expired") { qStatus = "auth_expired"; qLabel = "失效"; qDetail = !string.IsNullOrEmpty(authDet) ? authDet : resErr; }
                                            else if (!CodexService.BoolVal(ev, "ok", false)) { qStatus = "unknown"; qLabel = "未测"; qDetail = !string.IsNullOrEmpty(authDet) ? authDet : resErr; }
                                            else { qStatus = "unknown"; qLabel = "未测"; qDetail = "未返回轻量快筛结果"; }
                                        }
                                        if (string.IsNullOrEmpty(qAt)) qAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                                        _svc.UpdateQuickHealth(metaKey, qStatus, qLabel, qDetail, qPow, qTurn, qPersona, qAt);
                                        if (CodexService.BoolVal(ev, "ok", false)) ok++;
                                        else if (string.IsNullOrEmpty(firstFailDetail))
                                            firstFailDetail = !string.IsNullOrEmpty(authDet) ? authDet : resErr;
                                        try { BeginInvoke(new Action(delegate { RefreshData(); })); } catch { }
                                    }
                                }
                                proc.WaitForExit(10000);
                                if (string.IsNullOrEmpty(errMsg) && ok == 0 && string.IsNullOrEmpty(firstFailDetail) && stderrBuf.Length > 0)
                                    firstFailDetail = stderrBuf.ToString().Trim();
                            }
                        }
                    }
                }
                catch (Exception ex) { errMsg = ex.Message; }

                if (!IsDisposed)
                {
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            _syncingQuota = false;
                            _btnQuotaSync.Enabled = true;
                            _btnQuotaSync.Text = "一键体检";
                            _notifyGlobalRefresh();
                            string prefix = "状态刷新";
                            if (!string.IsNullOrEmpty(errMsg)) _toast(prefix + "失败：" + errMsg, Theme.Red);
                            else if (ok == 0 && !string.IsNullOrEmpty(firstFailDetail))
                            {
                                string shortDet = firstFailDetail.Length > 80 ? firstFailDetail.Substring(0, 80) + "…" : firstFailDetail;
                                _toast(prefix + "失败 (0/" + total + ")：" + shortDet, Theme.Amber);
                            }
                            else _toast(prefix + "完成：成功 " + ok + " / " + total, ok > 0 ? Theme.Emerald : Theme.Amber);
                        }));
                    }
                    catch { }
                }
            });
        }

        void TriggerReauthorizeFromButton()
        {
            if (_checkedLabels.Count > 0)
            {
                ReauthorizeAccountsAsync(BatchTargets());
                return;
            }
            var expired = _allAccounts.Where(a => a.EffectiveStatusCode == "auth_expired").ToList();
            if (expired.Count > 0)
            {
                ReauthorizeAccountsAsync(expired);
                return;
            }
            ReauthorizeAccountsAsync(BatchTargets());
        }

        List<string> ParseSettingsProxyPool()
        {
            var pool = new List<string>();
            foreach (var raw in (_svc.Settings.ProxyPoolText ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length > 0 && !line.StartsWith("#")) pool.Add(line);
            }
            return pool;
        }

        string FormatJwtExpiryLocal(string token)
        {
            var p = _svc.JwtPayload(token);
            if (p == null || !p.ContainsKey("exp") || p["exp"] == null) return "";
            try { return DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(p["exp"], CultureInfo.InvariantCulture)).LocalDateTime.ToString("yyyy-MM-dd HH:mm"); }
            catch { return ""; }
        }

        // 一键重新授权：按邮箱自动匹配「提AT/改2fa」中的最新账号密码 + 2FA，重新获取完整 OAuth 令牌或最新 AT 并原地刷新存档
        public void ReauthorizeAccountsAsync(List<AccountSnapshot> targets)
        {
            if (_reauthorizing) { _toast("正在执行重新授权，请稍候…", Theme.Sky); return; }
            if (targets == null || targets.Count == 0)
            {
                _toast("请先勾选或选中需要重新授权的账号", Theme.Amber);
                return;
            }
            bool clientRunningNow = _svc.GetRunningClients().Count > 0;
            if (clientRunningNow)
            {
                string protectedId = "";
                var curNow = _svc.GetCurrentAuth();
                if (curNow != null) protectedId = curNow.AccountId ?? "";
                if (!string.IsNullOrEmpty(protectedId))
                {
                    int skipped = 0;
                    var filtered = new List<AccountSnapshot>();
                    foreach (var a in targets)
                    {
                        if (a != null && a.Info != null && string.Equals(a.Info.AccountId ?? "", protectedId, StringComparison.OrdinalIgnoreCase))
                        { skipped++; continue; }
                        filtered.Add(a);
                    }
                    if (skipped > 0)
                    {
                        targets = filtered;
                        if (targets.Count == 0)
                        {
                            _toast("官方客户端正在运行并使用当前登录账号（受保护），已取消重新授权；请先关闭客户端。", Theme.Amber);
                            return;
                        }
                        _toast("官方客户端正在运行：已跳过当前登录账号，不进行重新授权。", Theme.Amber);
                    }
                }
            }

            var allLogins = _svc.LoadLoginAccounts();
            var loginByEmail = new Dictionary<string, LoginAccount>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in allLogins)
            {
                if (l == null || string.IsNullOrEmpty(l.Email)) continue;
                if (!string.IsNullOrEmpty(l.Password) && TotpEngine.IsValidSecret(l.TotpSecret))
                    loginByEmail[l.Email.Trim()] = l;
            }

            var oauthItems = new List<Dictionary<string, object>>();
            var atItems = new List<Dictionary<string, object>>();
            var snapByEmail = new Dictionary<string, AccountSnapshot>(StringComparer.OrdinalIgnoreCase);
            var matchedEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var missingLabels = new List<string>();

            foreach (var snap in targets)
            {
                if (snap == null) continue;
                string email = snap.Info != null ? (snap.Info.Email ?? "").Trim() : "";
                LoginAccount cred;
                if (string.IsNullOrEmpty(email) || !loginByEmail.TryGetValue(email, out cred))
                {
                    missingLabels.Add(snap.Label);
                    continue;
                }
                if (!matchedEmails.Add(email)) continue;
                snapByEmail[email] = snap;

                var item = new Dictionary<string, object>();
                item["email"] = cred.Email;
                item["password"] = cred.Password;
                item["totp_secret"] = TotpEngine.NormalizeSecret(cred.TotpSecret);
                if (!string.IsNullOrEmpty(cred.Proxy)) item["proxy"] = cred.Proxy;
                if (!string.IsNullOrEmpty(cred.Locale)) item["locale"] = cred.Locale;

                string plan = snap.Info != null ? (snap.Info.Plan ?? "").Trim().ToLowerInvariant() : "";
                bool isAtOnlySnap = snap.Info != null && (snap.Info.AuthMode == "access_token_only" || !snap.Info.HasRefresh);
                if (isAtOnlySnap || plan == "free")
                {
                    atItems.Add(item);
                }
                else
                {
                    if (!string.IsNullOrEmpty(plan)) item["plan"] = plan;
                    oauthItems.Add(item);
                }
            }

            int total = oauthItems.Count + atItems.Count;
            if (total == 0)
            {
                bool goImport = DarkDialogs.ConfirmAction(FindForm(), "无法自动重新授权",
                    "未找到账号密码 / 2FA",
                    "当前所选账号缺少可用于自动重新授权的凭据",
                    "方式：\r\n• 先在「提AT/改2fa」导入 邮箱----密码----2FA\r\n• 或直接使用上方「OAuth 授权」在无痕浏览器中重新登录",
                    "前往导入", ButtonVariant.Primary, false);
                if (goImport) _navigate("login2fa");
                return;
            }

            string modeChoice = DarkDialogs.ChooseReauthorizeMode(FindForm(), total);
            if (modeChoice == "cancel") return;
            bool useBrowser = modeChoice == "browser";
            string oauthOp = useBrowser ? "codex_oauth_browser" : "codex_oauth_login";
            string atOp = useBrowser ? "extract_at_browser" : "extract_at";

            _reauthorizing = true;
            if (_btnReauth != null) { _btnReauth.Enabled = false; _btnReauth.Text = "授权中 0/" + total; }
            string skipHint = missingLabels.Count > 0 ? ("（已跳过 " + missingLabels.Count + " 个无密码/2FA 账号）") : "";
            _toast("正在使用" + (useBrowser ? "Edge 无痕" : "协议通道") + "为 " + total + " 个账号重新授权…" + skipHint, Theme.Sky);

            var pool = ParseSettingsProxyPool();
            var baseOpts = new Dictionary<string, object>();
            baseOpts["locale"] = string.IsNullOrEmpty(_svc.Settings.DefaultLocale) ? "auto" : _svc.Settings.DefaultLocale;
            baseOpts["delay_min"] = _svc.Settings.DelayMinSeconds;
            baseOpts["delay_max"] = _svc.Settings.DelayMaxSeconds;
            baseOpts["timeout"] = _svc.Settings.RequestTimeoutSeconds;
            baseOpts["circuit_breaker_limit"] = _svc.Settings.CircuitBreakerLimit;
            baseOpts["workers"] = useBrowser ? 1 : Math.Max(1, Math.Min(64, _svc.Settings.Workers));
            if (useBrowser) baseOpts["browser"] = "edge";
            if (pool.Count > 0) baseOpts["proxy_pool"] = pool;

            string oauthPayload = "";
            if (oauthItems.Count > 0)
            {
                var req = new Dictionary<string, object>();
                req["op"] = oauthOp;
                req["accounts"] = oauthItems;
                req["proxy"] = _svc.Settings.DefaultProxy ?? "";
                req["use_system_proxy"] = _svc.Settings.UseSystemProxy;
                req["options"] = baseOpts;
                oauthPayload = _svc.SerializeJson(req);
            }
            string atPayload = "";
            if (atItems.Count > 0)
            {
                var req = new Dictionary<string, object>();
                req["op"] = atOp;
                req["accounts"] = atItems;
                req["proxy"] = _svc.Settings.DefaultProxy ?? "";
                req["use_system_proxy"] = _svc.Settings.UseSystemProxy;
                req["options"] = baseOpts;
                atPayload = _svc.SerializeJson(req);
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                int done = 0, okFull = 0, okAt = 0;
                string fatalErr = "", lastErr = "";
                bool loginsDirty = false;
                try
                {
                    string script = _svc.FindHelperScript();
                    if (script == null)
                    {
                        fatalErr = "找不到 helper\\codexpanel_helper.py";
                    }
                    else
                    {
                        var batches = new List<KeyValuePair<string, string>>();
                        if (!string.IsNullOrEmpty(oauthPayload)) batches.Add(new KeyValuePair<string, string>(oauthOp, oauthPayload));
                        if (!string.IsNullOrEmpty(atPayload)) batches.Add(new KeyValuePair<string, string>(atOp, atPayload));

                        foreach (var batch in batches)
                        {
                            if (!string.IsNullOrEmpty(fatalErr)) break;
                            string perr;
                            var proc = _svc.StartPythonHelper(script, out perr);
                            if (proc == null) { fatalErr = "启动 Python 失败（需 curl_cffi 和 pyotp）"; break; }

                            using (proc)
                            {
                                proc.ErrorDataReceived += delegate { };
                                proc.BeginErrorReadLine();
                                byte[] bytes = new UTF8Encoding(false).GetBytes(batch.Value);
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
                                    if (type == "fatal") { fatalErr = CodexService.Str(ev, "error") ?? "依赖缺失"; break; }
                                    if (type == "circuit_break") { lastErr = CodexService.Str(ev, "reason") ?? "触发防风控熔断"; continue; }
                                    if (type != "result") continue;

                                    done++;
                                    string email = (CodexService.Str(ev, "email") ?? "").Trim();
                                    AccountSnapshot snap;
                                    if (!snapByEmail.TryGetValue(email, out snap)) continue;
                                    bool ok = CodexService.BoolVal(ev, "ok", false);
                                    LoginAccount loginRec;
                                    loginByEmail.TryGetValue(email, out loginRec);

                                    if (batch.Key == "codex_oauth_login" || batch.Key == "codex_oauth_browser")
                                    {
                                        if (ok && !CodexService.BoolVal(ev, "pool_only", false))
                                        {
                                            string at = CodexService.Str(ev, "access_token") ?? "";
                                            string idt = CodexService.Str(ev, "id_token") ?? "";
                                            string rt = CodexService.Str(ev, "refresh_token") ?? "";
                                            string aid = CodexService.Str(ev, "account_id") ?? "";
                                            string plan = CodexService.Str(ev, "plan") ?? "";
                                            if (_svc.UpdateSnapshotTokens(snap.FilePath, idt, at, rt))
                                            {
                                                string metaKey = snap.MetaKey;
                                                double? u5 = ev.ContainsKey("five_hour_used") && ev["five_hour_used"] != null ? (double?)CodexService.Num(ev["five_hour_used"]) : null;
                                                double? uw = ev.ContainsKey("weekly_used") && ev["weekly_used"] != null ? (double?)CodexService.Num(ev["weekly_used"]) : null;
                                                string st = CodexService.Str(ev, "auth_status") ?? "";
                                                if (string.IsNullOrEmpty(st)) st = "ok";
                                                _svc.UpdateQuotaAndStatus(metaKey, u5, CodexService.Str(ev, "five_hour_resets_at") ?? "",
                                                    uw, CodexService.Str(ev, "weekly_resets_at") ?? "",
                                                    CodexService.Str(ev, "subscription_until") ?? "", st, "已重新授权");
                                                if (loginRec != null && !string.IsNullOrEmpty(at))
                                                {
                                                    loginRec.AccessToken = at;
                                                    if (!string.IsNullOrEmpty(plan)) loginRec.Plan = plan;
                                                    loginRec.AtExpires = FormatJwtExpiryLocal(at);
                                                    loginRec.Message = "已重新授权并更新存档";
                                                    loginRec.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                                                    loginsDirty = true;
                                                }
                                                okFull++;
                                            }
                                        }
                                        else
                                        {
                                            string fbAt = ok ? (CodexService.Str(ev, "access_token") ?? "") : (CodexService.Str(ev, "fallback_access_token") ?? "");
                                            if (!string.IsNullOrEmpty(fbAt))
                                            {
                                                _svc.UpdateSnapshotTokens(snap.FilePath, "", fbAt, "");
                                                _svc.UpdateQuotaAndStatus(snap.MetaKey, null, "", null, "", "", "at_only", "已重新提取 AT");
                                                if (loginRec != null)
                                                {
                                                    loginRec.AccessToken = fbAt;
                                                    loginRec.AtExpires = FormatJwtExpiryLocal(fbAt);
                                                    loginRec.Message = "已重新提取 AT";
                                                    loginRec.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                                                    loginsDirty = true;
                                                }
                                                okAt++;
                                            }
                                            else
                                            {
                                                lastErr = CodexService.Str(ev, "error") ?? "重新授权失败";
                                            }
                                        }
                                    }
                                    else // extract_at
                                    {
                                        string at = CodexService.Str(ev, "access_token") ?? "";
                                        if (ok && !string.IsNullOrEmpty(at))
                                        {
                                            _svc.UpdateSnapshotTokens(snap.FilePath, "", at, "");
                                            _svc.UpdateQuotaAndStatus(snap.MetaKey, null, "", null, "", "", "at_only", "已重新提取 AT");
                                            if (loginRec != null)
                                            {
                                                loginRec.AccessToken = at;
                                                string st = CodexService.Str(ev, "session_token") ?? "";
                                                if (!string.IsNullOrEmpty(st)) loginRec.SessionToken = st;
                                                string plan = CodexService.Str(ev, "plan") ?? "";
                                                if (!string.IsNullOrEmpty(plan)) loginRec.Plan = plan;
                                                string exp = CodexService.Str(ev, "expires") ?? "";
                                                loginRec.AtExpires = !string.IsNullOrEmpty(exp) ? exp : FormatJwtExpiryLocal(at);
                                                loginRec.Message = "AT 已重新提取";
                                                loginRec.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                                                loginsDirty = true;
                                            }
                                            okAt++;
                                        }
                                        else
                                        {
                                            lastErr = CodexService.Str(ev, "error") ?? "重新提取 AT 失败";
                                        }
                                    }

                                    int curDone = done;
                                    try
                                    {
                                        BeginInvoke(new Action(delegate
                                        {
                                            if (_btnReauth != null) _btnReauth.Text = "授权中 " + curDone + "/" + total;
                                            RefreshData();
                                        }));
                                    }
                                    catch { }
                                }
                                proc.WaitForExit(10000);
                            }
                        }
                        if (loginsDirty)
                        {
                            try { _svc.SaveLoginAccounts(allLogins); } catch { }
                        }
                    }
                }
                catch (Exception ex) { fatalErr = ex.Message; }

                if (!IsDisposed)
                {
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            _reauthorizing = false;
                            if (_btnReauth != null) _btnReauth.Enabled = true;
                            UpdateBatchBar();
                            _notifyGlobalRefresh();
                            int okTotal = okFull + okAt;
                            if (!string.IsNullOrEmpty(fatalErr))
                                _toast("重新授权失败：" + fatalErr, Theme.Red);
                            else if (okTotal > 0)
                                _toast("重新授权完成：成功 " + okTotal + " / " + total +
                                    (okAt > 0 && okFull > 0 ? ("（完整 " + okFull + " · 仅AT " + okAt + "）") : "") +
                                    (missingLabels.Count > 0 ? ("，跳过无密码 " + missingLabels.Count) : ""), Theme.Emerald);
                            else
                                _toast("重新授权未成功" + (!string.IsNullOrEmpty(lastErr) ? ("：" + lastErr) : ""), Theme.Red);
                        }));
                    }
                    catch { }
                }
            });
        }

        // ────────────────────────────── 账号选择 / 切号 / 回滚 / 导出 ──────────────────────────────

        AccountSnapshot SelectedAccount()
        {
            return _grid.CurrentRow != null ? _grid.CurrentRow.Tag as AccountSnapshot : null;
        }

        List<AccountSnapshot> SelectedAccounts()
        {
            var list = new List<AccountSnapshot>();
            foreach (DataGridViewRow row in _grid.SelectedRows)
            {
                var a = row.Tag as AccountSnapshot;
                if (a != null && !list.Contains(a)) list.Add(a);
            }
            if (list.Count == 0)
            {
                var cur = SelectedAccount();
                if (cur != null) list.Add(cur);
            }
            return list;
        }

        bool CheckSwitchFrequencyGuard()
        {
            string freqWarn = _svc.CheckSwitchRiskWarning();
            if (!string.IsNullOrEmpty(freqWarn))
            {
                var ans = MessageBox.Show(FindForm(), freqWarn, "切号频控提醒",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (ans != DialogResult.Yes) return false;
            }
            return true;
        }

        public void SaveCurrentLogin()
        {
            var cur = _svc.GetCurrentAuth();
            if (cur == null || !cur.Valid)
            {
                _toast("当前没有有效的 auth.json，请先在官方 Codex 客户端登录", Theme.Red);
                return;
            }
            string existing = _svc.FindLabelByAuth(cur);
            string suggested = !string.IsNullOrEmpty(existing) ? existing : _svc.SuggestLabelFromEmail(cur.Email, cur.AccountId);
            string label = DarkDialogs.PromptText(FindForm(), "保存当前登录为存档",
                "为当前登录账号（" + PrivacyHelper.MaskEmail(cur.Email ?? "", _svc.Settings.PrivacyMode) + "）起一个标签：", suggested);
            if (label == null) return;

            string finalLabel, msg;
            if (_svc.SaveCurrentSnapshot(label, out finalLabel, out msg))
            {
                _notifyGlobalRefresh();
                _toast(msg, Theme.Emerald);
            }
            else _toast(msg, Theme.Red);
        }

        public void SwitchAccountWithGuards(string label, bool launchAfter)
        {
            if (BlockSwitchIfOpsRunning()) return;
            if (string.IsNullOrEmpty(label) || _switching) return;
            // 切号前先预检目标存档合法性与套餐，避免先关闭运行中的 Codex 后才发现目标存档不可切换
            string srcPath = Path.Combine(_svc.AccDir, label + ".json");
            if (!File.Exists(srcPath))
            {
                _toast("存档不存在：" + label, Theme.Red);
                return;
            }
            var targetInfo = _svc.ReadAuthInfo(srcPath);
            if (!targetInfo.Valid)
            {
                _toast("「" + label + "」缺少 account_id 或 refresh_token，无法直接切号", Theme.Amber);
                return;
            }
            if (string.Equals((targetInfo.Plan ?? "").Trim(), "free", StringComparison.OrdinalIgnoreCase))
            {
                _toast("「" + label + "」是 Free 套餐，可留在号池查看额度，但不能切换到 Codex（需 Plus/Pro/Team 等套餐）", Theme.Amber);
                return;
            }
            if (!CheckSwitchFrequencyGuard())
            {
                _toast("已取消切换（频控冷却提醒生效）", Theme.Amber);
                return;
            }

            bool needClose = false;
            bool allowRunning = false;
            var running = _svc.GetRunningClients();
            if (running.Count > 0)
            {
                if (_svc.Settings.AutoCloseBeforeSwitch) needClose = true;
                else
                {
                    string choice = DarkDialogs.ConfirmRunningClients(FindForm(), running);
                    if (choice == "cancel") { _toast("已取消切换（客户端仍在运行）", Theme.Amber); return; }
                    if (choice == "restart") { needClose = true; launchAfter = true; }
                    else if (choice == "force") allowRunning = true;
                }
            }
            RunSwitchWorker(false, label, needClose, launchAfter, allowRunning);
        }

        void SwitchSelected(bool launchAfter)
        {
            if (BlockSwitchIfOpsRunning()) return;
            var a = SelectedAccount();
            if (a == null) { _toast("请先选中一个账号存档", Theme.Amber); return; }
            if (a.Info != null && !a.Info.Valid)
            {
                _toast("「" + a.Label + "」仅含 AT 或缺少 refresh_token，请通过 OAuth 授权或账号密码+2FA 导入完整凭据后再切号", Theme.Amber);
                return;
            }
            if (a.IsActive)
            {
                if (launchAfter)
                {
                    string mode = _svc.Settings.LaunchTargetMode;
                    if (string.Equals(mode, "none", StringComparison.OrdinalIgnoreCase)) mode = "desktop";
                    string lmsg;
                    bool lok = _svc.LaunchCodexClient(mode, out lmsg);
                    _toast("「" + a.Label + "」已是当前账号 · " + lmsg, lok ? Theme.Emerald : Theme.Amber);
                }
                else _toast("「" + a.Label + "」已经是当前激活账号", Theme.Sky);
                return;
            }
            SwitchAccountWithGuards(a.Label, launchAfter);
        }

        void LaunchCurrentCodex()
        {
            if (AnyOpsRunning()) { _toast("测智 / 指纹 / 唤醒任务正在运行，暂不启动官方客户端；请等待任务结束或先手动停止任务。", Theme.Amber); return; }
            string mode = _svc.Settings.LaunchTargetMode;
            if (string.IsNullOrEmpty(mode) || string.Equals(mode, "none", StringComparison.OrdinalIgnoreCase)) mode = "desktop";
            string message;
            bool ok = _svc.LaunchCodexClient(mode, out message);
            if (ok) _toast(string.IsNullOrEmpty(message) ? "已启动 Codex" : ("已启动 Codex · " + message), Theme.Emerald);
            else _toast("启动 Codex 失败：" + message, Theme.Red);
        }

        public void RevertLast()
        {
            if (BlockSwitchIfOpsRunning()) return;
            if (_switching) return;
            if (!File.Exists(_svc.LastPath)) { _toast("没有可回滚的备份（尚未执行过切号）", Theme.Amber); return; }
            if (!CheckSwitchFrequencyGuard()) return;

            bool launchAfter = _svc.Settings.AutoLaunchAfterSwitch;
            bool needClose = false;
            bool allowRunning = false;
            var running = _svc.GetRunningClients();
            if (running.Count > 0)
            {
                if (_svc.Settings.AutoCloseBeforeSwitch) needClose = true;
                else
                {
                    string choice = DarkDialogs.ConfirmRunningClients(FindForm(), running);
                    if (choice == "cancel") return;
                    if (choice == "restart") { needClose = true; launchAfter = true; }
                    else if (choice == "force") allowRunning = true;
                }
            }
            RunSwitchWorker(true, null, needClose, launchAfter, allowRunning);
        }

        void RunSwitchWorker(bool isRevert, string label, bool closeRunning, bool launchAfter, bool allowRunningClients)
        {
            if (BlockSwitchIfOpsRunning()) return;
            _switching = true;
            if (_btnSwitchOnly != null) _btnSwitchOnly.Enabled = false;
            if (_btnSwitchLogin != null) _btnSwitchLogin.Enabled = false;
            _toast(closeRunning ? "正在优雅关闭 Codex 并安全切号…" : (isRevert ? "正在回滚…" : ("正在安全切换到「" + label + "」…")), Theme.Sky);

            ThreadPool.QueueUserWorkItem(delegate
            {
                string finalMsg = "";
                bool ok = false;
                try
                {
                    int closed;
                    bool closeOk = true;
                    if (closeRunning) closeOk = _svc.CloseRunningClientsGracefully(3500, out closed);
                    if (!closeOk)
                    {
                        finalMsg = "无法关闭 Codex 客户端，已取消切号，未修改 auth.json";
                    }
                    else
                    {
                        string swapMsg;
                        ok = isRevert ? _svc.RevertLast(allowRunningClients, out swapMsg) : _svc.SwitchToSnapshot(label, allowRunningClients, out swapMsg);
                        finalMsg = swapMsg;

                        if (ok && launchAfter)
                        {
                            string mode = _svc.Settings.LaunchTargetMode;
                            if (string.Equals(mode, "none", StringComparison.OrdinalIgnoreCase)) mode = "desktop";
                            string launchMsg;
                            bool lok = _svc.LaunchCodexClient(mode, out launchMsg);
                            if (lok && !string.IsNullOrEmpty(launchMsg))
                                finalMsg = (isRevert ? "已回滚账号" : ("已切换到「" + label + "」")) + " · " + launchMsg;
                            else if (!string.IsNullOrEmpty(launchMsg))
                                finalMsg += "（" + launchMsg + "）";
                        }
                    }
                }
                catch (Exception ex) { ok = false; finalMsg = "操作失败：" + ex.Message; }

                if (!IsDisposed)
                {
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            _switching = false;
                            if (_btnSwitchOnly != null) _btnSwitchOnly.Enabled = true;
                            if (_btnSwitchLogin != null) _btnSwitchLogin.Enabled = true;
                            _notifyGlobalRefresh();
                            _toast(finalMsg, ok ? Theme.Emerald : Theme.Red);
                        }));
                    }
                    catch { }
                }
            });
        }

        void ShowMoreMenu()
        {
            var m = Theme.CreateDarkMenu();
            var targets = BatchTargets();
            string scope = targets.Count > 0 && targets.Count < _allAccounts.Count ? ("（已选 " + targets.Count + " 个）") : ("（全部 " + _allAccounts.Count + " 个）");
            if (targets.Count == 0) targets = new List<AccountSnapshot>(_allAccounts);

            m.Items.Add("添加 / 批量管理标签" + scope + "…", null, delegate { BatchManageTags(BatchTargets()); });
            m.Items.Add("保存当前官方登录到号池（不切号，仅同步快照）", null, delegate { SaveCurrentLogin(); });
            m.Items.Add("打开导出中心（全格式授权文件 + 账号密码/2FA）…", null, delegate { OpenExportDialog(0); });
            m.Items.Add("账号测智（PoW 难度 / 风控 / 满血检测）…", null, delegate { OpenOpsDialog("intel"); });
            m.Items.Add("唤醒账号（触发 5h 倒计时 / Token 续期）…", null, delegate { OpenOpsDialog("wake"); });
            m.Items.Add("刷新全部账号配额与订阅到期", null, delegate { SyncAccountsQuotaAsync(new List<AccountSnapshot>(_allAccounts)); });
            m.Items.Add("重新授权" + scope + "（按账号密码 + 最新 2FA）", null, delegate { ReauthorizeAccountsAsync(targets); });
            m.Items.Add("回滚到上一次切换前", null, delegate { RevertLast(); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("快速导出：Cockpit Tools（扁平 JSON 数组）" + scope, null, delegate { ExportBundle(targets, "cockpit"); });
            m.Items.Add("快速导出：官方 auth.json（按标签分文件）" + scope, null, delegate { ExportOfficialFolder(targets); });
            m.Items.Add("快速导出：sub2api 标准导入包 (sub2api-data v1)" + scope, null, delegate { ExportBundle(targets, "sub2api"); });
            m.Items.Add("快速导出：CPA / CLIProxyAPI（分文件 .json 目录）" + scope, null, delegate { ExportCpaFolder(targets); });
            m.Items.Add("快速导出：CPA / CLIProxyAPI（JSONL）" + scope, null, delegate { ExportBundle(targets, "cpa_jsonl"); });
            m.Items.Add("快速导出：Session JSON（accessToken）" + scope, null, delegate { ExportBundle(targets, "session_json"); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("打开回收站（还原误删账号）", null, delegate { _navigate("trash"); });
            m.Items.Add("打开存档目录 (accs)", null, delegate { OpenAccDir(); });
            m.Closed += delegate { BeginInvoke(new Action(delegate { try { m.Dispose(); } catch { } })); };
            m.Show(_btnMore, new Point(0, _btnMore.Height + 2));
        }

        void RenameSelected()
        {
            var a = SelectedAccount();
            if (a == null) { _toast("请先选中一行", Theme.Amber); return; }
            string newLabel = DarkDialogs.PromptText(FindForm(), "重命名存档", "输入新的存档标签（中文/字母/数字/._-，1~40字）：", a.Label);
            if (newLabel == null) return;
            string msg;
            if (_svc.RenameSnapshot(a.Label, newLabel, out msg)) { _notifyGlobalRefresh(); _toast(msg, Theme.Emerald); }
            else _toast(msg, Theme.Red);
        }

        void EditSelectedMeta()
        {
            var a = SelectedAccount();
            if (a == null) { _toast("请先选中一个账号存档", Theme.Amber); return; }
            string tag, note; bool pinned;
            if (DarkDialogs.EditAccountMeta(FindForm(), a.Label, a.Meta, out tag, out note, out pinned))
            {
                _svc.UpdateMetaNoteTag(a.MetaKey, tag, note, pinned);
                _notifyGlobalRefresh();
                _toast("已更新「" + a.Label + "」的分组标签与备注", Theme.Emerald);
            }
        }

        void DeleteSelected()
        {
            var sel = BatchTargets();
            if (sel.Count == 0) { _toast("请先勾选或选中要移入回收站的存档", Theme.Amber); return; }
            string prompt = (sel.Count == 1 ? "将存档「" + sel[0].Label + "」移入回收站？"
                : "将已选择的 " + sel.Count + " 个账号存档批量移入回收站？") +
                "\n\n账号将静置，可在回收站还原。若包含当前登录账号，将尝试关闭本地客户端并隔离匹配的登录凭据。";
            if (MessageBox.Show(FindForm(), prompt, "移入回收站", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            int ok = 0;
            foreach (var a in sel)
            {
                string msg;
                if (_svc.MoveSnapshotToTrash(a.Label, out msg))
                {
                    _checkedLabels.Remove(a.Label);
                    ok++;
                }
            }
            _notifyGlobalRefresh();
            _toast(ok == sel.Count ? ("已将 " + ok + " 个存档移入回收站（可随时还原）")
                : ("移入回收站 " + ok + " / " + sel.Count + "，请检查未移入的原件和回收站清单"),
                ok == sel.Count ? Theme.Emerald : Theme.Amber);
        }

        void LaunchSelectedInstance()
        {
            if (AnyOpsRunning()) { _toast("测智 / 指纹 / 唤醒任务正在运行，暂不启动独立实例；请等待任务结束或先手动停止任务。", Theme.Amber); return; }
            var a = SelectedAccount();
            if (a == null) return;
            string msg;
            bool ok = _svc.LaunchInstance(FindForm(), a.Label, out msg);
            _notifyGlobalRefresh();
            _toast(msg, ok ? Theme.Emerald : Theme.Red);
        }

        void OpenAccDir() { try { _svc.EnsureDirs(); CodexService.StartDetached("explorer.exe", "\"" + _svc.AccDir + "\"", true); } catch { } }

        void OnDragEnterFiles(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
        }

        void OnDragDropFiles(object sender, DragEventArgs e)
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            _toast("正在后台导入 " + files.Length + " 个文件...", Theme.Sky);
            var svc = _svc;
            var notify = _notifyGlobalRefresh;
            var toast = _toast;
            ThreadPool.QueueUserWorkItem(delegate
            {
                int okFull = 0, okAt = 0, dup = 0, bad = 0;
                var rts = new List<string>();
                var pwds = new List<LoginAccount>();
                foreach (var f in files)
                {
                    try
                    {
                        string text = File.ReadAllText(f, Encoding.UTF8);
                        svc.ImportUniversalText(text, Path.GetFileNameWithoutExtension(f),
                            ref okFull, ref okAt, ref dup, ref bad, rts, pwds);
                    }
                    catch { bad++; }
                }
                string msg = "拖拽导入：完整 +" + okFull + "，仅AT +" + okAt + "，重复 " + dup +
                    (rts.Count + pwds.Count > 0 ? "（含需联网项目请使用导入窗口）" : "");
                Color color = (okFull + okAt) > 0 ? Theme.Emerald : Theme.Amber;
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        try { notify(); } catch { }
                        try { toast(msg, color); } catch { }
                    }));
                }
                catch { }
            });
        }

        void ExportOfficialFolder(List<AccountSnapshot> targets)
        {
            if (targets.Count == 0) { _toast("没有可导出的账号存档", Theme.Amber); return; }
            using (var dlg = new FolderBrowserDialog { Description = "选择导出目录（将创建带时间戳的子目录，含明文凭据请注意保管）" })
            {
                if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
                try
                {
                    string sub = Path.Combine(dlg.SelectedPath, "CodexPanel-export-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                    Directory.CreateDirectory(sub);
                    int n = 0;
                    foreach (var a in targets)
                        if (File.Exists(a.FilePath)) { File.Copy(a.FilePath, Path.Combine(sub, Path.GetFileName(a.FilePath)), true); n++; }
                    _toast("已导出 " + n + " 个官方存档到 " + sub, Theme.Emerald);
                }
                catch (Exception ex) { _toast("导出失败：" + ex.Message, Theme.Red); }
            }
        }

        void ExportCpaFolder(List<AccountSnapshot> targets)
        {
            if (targets.Count == 0) { _toast("没有可导出的账号存档", Theme.Amber); return; }
            using (var dlg = new FolderBrowserDialog { Description = "选择导出目录（将创建带时间戳的子目录，存放 CLIProxyAPI 分账号 .json 文件）" })
            {
                if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
                try
                {
                    string sub = Path.Combine(dlg.SelectedPath, "CodexPanel-cpa-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                    int n;
                    _svc.ExportCpaFolder(targets, sub, out n);
                    _toast("已导出 " + n + " 个 CLIProxyAPI 账号文件到 " + sub, Theme.Emerald);
                }
                catch (Exception ex) { _toast("导出失败：" + ex.Message, Theme.Red); }
            }
        }

        void ExportBundle(List<AccountSnapshot> targets, string format)
        {
            if (targets.Count == 0) { _toast("没有可导出的账号存档", Theme.Amber); return; }
            bool isJsonl = string.Equals(format, "cpa_jsonl", StringComparison.OrdinalIgnoreCase);
            string ext = isJsonl ? "jsonl" : "json";
            string flt = isJsonl ? "JSON Lines (*.jsonl)|*.jsonl|所有文件 (*.*)|*.*" : "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*";
            using (var sfd = new SaveFileDialog { Filter = flt, FileName = "codexpanel-" + format + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "." + ext })
            {
                if (sfd.ShowDialog(FindForm()) != DialogResult.OK) return;
                try
                {
                    File.WriteAllText(sfd.FileName, _svc.ExportBundleJson(targets, format), new UTF8Encoding(false));
                    _toast("已导出 " + targets.Count + " 个账号为 " + format.ToUpperInvariant() + " 格式", Theme.Emerald);
                }
                catch (Exception ex) { _toast("导出失败：" + ex.Message, Theme.Red); }
            }
        }
    }
}
