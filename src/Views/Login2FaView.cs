// Views\Login2FaView.cs —— 账号登录提取 AT / 在线换绑 2FA 工作台（内置离线实时 TOTP、代理池、地区指纹对齐与防风控熔断）
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CodexPanel
{
    internal sealed class Login2FaView : UserControl
    {
        readonly CodexService _svc;
        readonly Action<string, Color> _toast;
        readonly Action _notifyCountChanged;

        readonly List<LoginAccount> _accounts = new List<LoginAccount>();
        readonly List<LoginAccount> _filtered = new List<LoginAccount>();
        readonly HashSet<string> _checkedEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly List<string> _lastRebindLines = new List<string>();
        readonly List<string> _lastPwdLines = new List<string>();
        readonly Dictionary<string, string> _pendingNewPasswords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string _unknownPwdEmail = "";
        readonly HashSet<string> _confirmedThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> _runOldSecrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly StringBuilder _stderr = new StringBuilder();
        readonly object _lock = new object();

        TextBox _txtInput;
        ModernInputBox _txtProxy;
        ModernInputBox _txtSearch;
        DarkDropdown _cmbFilter;
        DarkDropdown _cmbExecMode;
        DarkDropdown _cmbLogoutMode;
        DarkDropdown _cmbLocale;
        DarkStepper _numDelayMin;
        DarkStepper _numDelayMax;
        DarkStepper _numCircuit;
        DarkStepper _numWorkers;
        CheckBox _chkClearChats;
        DataGridView _grid;
        TextBox _txtLog;
        ModernProgressBar _progress;

        ModernButton _btnImport;
        ModernButton _btnClearCheck;
        ModernButton _btnExtract;
        ModernButton _btnToCodex;
        ModernButton _btnRebind;
        ModernButton _btnChangePwd;
        ModernButton _btnStop;
        ModernButton _btnCheckProxy;
        ModernButton _btnCopy;
        ModernButton _btnExport;
        ModernButton _btnDelete;
        StatusPill _lblEnvBadge;
        Label _lblProxyStatus;
        SplitContainer _mainSplit;

        System.Windows.Forms.Timer _totpTimer;
        bool _gridNeedsRows;
        Process _proc;
        bool _busy;
        bool _storeUnavailable;
        int _doneCount;
        int _okCount;
        int _totalCount;
        int _runSeqCounter;
        bool _hasRunOrdering;

        public int AccountCount { get { return _accounts.Count; } }
        public bool IsBusy { get { return _busy; } }

        public Login2FaView(CodexService svc, Action<string, Color> toast, Action notifyCountChanged)
        {
            _svc = svc;
            _toast = toast;
            _notifyCountChanged = notifyCountChanged;
            Dock = DockStyle.Fill;
            BackColor = Theme.BgCanvas;

            BuildUi();
            ApplySettingsToControls();
            // MainForm 首次 RefreshAll 会统一加载列表，此处不再触发一次全局刷新。
            CheckPythonEnvAsync();

            _totpTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _totpTimer.Tick += delegate
            {
                if (Visible && _grid.Rows.Count > 0) _grid.InvalidateColumn(3);
            };
            VisibleChanged += delegate
            {
                if (_totpTimer != null) _totpTimer.Enabled = Visible;
                if (Visible && _gridNeedsRows && !Disposing && !IsDisposed) RenderFilteredRows();
            };
            _totpTimer.Enabled = Visible;
        }

        void BuildUi()
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(18, 12, 18, 10)
            };
            Theme.EnableDoubleBuffer(root);
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(54)));  // Header
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(188))); // Input + Anti-ban config split
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(46)));  // Toolbar
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(30)));  // Progress bar + selection cancel pill
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));           // Draggable Split: Grid + Log drawer

            // 1. Header（双列自适应，副标题自动省略，彻底杜绝压右侧徽章）
            var head = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 2,
                BackColor = Theme.BgCanvas,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            head.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(28)));
            head.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var title = new Label { Text = "提AT/改2fa", Font = Theme.FTitle, ForeColor = Theme.TextPrimary, Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0) };
            var sub = new Label { Text = "账号登录 · 提取 AT · 换绑 2FA · 离线实时 6 位 TOTP · 代理池轮换与 429 自动熔断", Font = Theme.FTiny, ForeColor = Theme.TextMuted, Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Margin = Theme.Pad(2, 0, 12, 0) };

            var headRight = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                WrapContents = false,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(0, 6, 0, 0),
                Margin = new Padding(0)
            };
            _lblEnvBadge = new StatusPill { Height = Theme.S(30), Margin = Theme.Pad(0, 1, 8, 0) };
            _lblEnvBadge.SetState("检测 Python 助手…", Theme.BgInput, Theme.TextSecondary, Theme.BorderStrong);
            _lblEnvBadge.Click += delegate { CheckPythonEnvAsync(); };

            var btnAddOne = new ModernButton("+ 新增账号", ButtonVariant.Secondary, 90) { Height = Theme.S(32), Margin = Theme.Pad(0, 0, 6, 0) };
            btnAddOne.Click += delegate { AddSingleAccount(); };
            var btnHistory = new ModernButton("变更历史 ▾", ButtonVariant.Secondary, 102) { Height = Theme.S(32), Margin = new Padding(0) };
            btnHistory.Click += delegate { ShowHistoryMenu(btnHistory); };

            headRight.Controls.Add(_lblEnvBadge);
            headRight.Controls.Add(btnAddOne);
            headRight.Controls.Add(btnHistory);

            head.Controls.Add(title, 0, 0);
            head.Controls.Add(sub, 0, 1);
            head.Controls.Add(headRight, 1, 0);
            head.SetRowSpan(headRight, 2);
            root.Controls.Add(head, 0, 0);

            // 2. 批量导入 + 防封风控配置双栏（圆角 Antigravity 卡片）
            var topSplit = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Theme.BgCanvas,
                Margin = Theme.Pad(0, 6, 0, 6)
            };
            topSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 43));
            topSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 57));
            topSplit.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // 左侧：批量粘贴圆角卡片
            var leftInner = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCard };
            var leftTop = new Panel { Dock = DockStyle.Top, Height = Theme.S(22), BackColor = Theme.BgCard };
            leftTop.Controls.Add(new Label
            {
                Text = "批量粘贴：邮箱----密码----2FA（每行一条）",
                ForeColor = Theme.TextPrimary,
                Font = Theme.FSmallBold,
                AutoSize = true,
                Location = new Point(0, Theme.S(1))
            });
            var lnkFile = new LinkLabel { Text = "从 .txt 导入", AutoSize = true, LinkColor = Theme.Sky, ActiveLinkColor = Theme.Emerald, Font = Theme.FTiny, Dock = DockStyle.Right, Padding = Theme.Pad(0, 2, 0, 0) };
            lnkFile.Click += delegate { ImportFromFile(); };
            leftTop.Controls.Add(lnkFile);

            var leftHint = new Label
            {
                Text = "可选第4段 ----AT/代理 · 分隔兼容 : | Tab · 2FA 支持密钥/otpauth://",
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                Dock = DockStyle.Top,
                Height = Theme.S(18),
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _txtInput = new TextBox
            {
                Multiline = true,
                MaxLength = 0,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                BackColor = Theme.BgInput,
                ForeColor = Theme.TextPrimary,
                BorderStyle = BorderStyle.None,
                AcceptsReturn = true,
                Font = Theme.FMonoSmall
            };
            var inputShell = Theme.WrapRoundedBox(_txtInput, Theme.BgInput, Theme.BorderStrong, 7, Theme.Pad(8, 6, 4, 6));
            inputShell.Margin = Theme.Pad(0, 4, 0, 0);
            leftInner.Controls.Add(inputShell);
            leftInner.Controls.Add(leftHint);
            leftInner.Controls.Add(leftTop);
            var leftCard = Theme.WrapRoundedBox(leftInner, Theme.BgCard, Theme.Border, 10, Theme.Pad(12, 9, 12, 9));
            leftCard.Margin = Theme.Pad(0, 0, 8, 0);

            // 右侧：防封防风控代理与换绑策略圆角卡片（科学分行，高 DPI 零裁切！）
            var rightInner = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                BackColor = Theme.BgCard,
                Margin = new Padding(0)
            };
            rightInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            rightInner.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(34)));
            rightInner.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(34)));
            rightInner.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(34)));
            rightInner.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(34)));
            rightInner.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // Row A: 全局代理 + 检测出口 + 代理池
            var rowA = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = Theme.BgCard, Margin = new Padding(0) };
            rowA.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            rowA.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            rowA.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            rowA.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            rowA.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            rowA.Controls.Add(new Label { Text = "全局代理", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 8, 6, 0) }, 0, 0);
            _txtProxy = new ModernInputBox { Placeholder = "留空跟随系统代理，或填 host:port / socks5://", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 2, 6, 2) };
            _txtProxy.TextChanged += delegate { _svc.Settings.DefaultProxy = _txtProxy.Text.Trim(); };
            _btnCheckProxy = new ModernButton("检测出口", ButtonVariant.Secondary, 72) { Height = Theme.S(28), Font = Theme.FTiny, Margin = Theme.Pad(0, 2, 6, 2) };
            _btnCheckProxy.Click += delegate { CheckProxyAsync(); };
            var btnPool = new ModernButton("代理池…", ButtonVariant.Secondary, 68) { Height = Theme.S(28), Font = Theme.FTiny, Margin = Theme.Pad(0, 2, 0, 2) };
            btnPool.Click += delegate { EditProxyPool(); };
            rowA.Controls.Add(_txtProxy, 1, 0);
            rowA.Controls.Add(_btnCheckProxy, 2, 0);
            rowA.Controls.Add(btnPool, 3, 0);
            rightInner.Controls.Add(rowA, 0, 0);

            // Row B: 执行方式（协议通道 vs Edge/Chrome 模拟人工无痕）+ 指纹
            var rowB = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.BgCard, Margin = new Padding(0), Padding = Theme.Pad(0, 3, 0, 0) };
            rowB.Controls.Add(new Label { Text = "执行方式", ForeColor = Theme.Emerald, Font = Theme.FSmallBold, AutoSize = true, Margin = Theme.Pad(0, 5, 6, 0) });
            _cmbExecMode = new DarkDropdown { Size = Theme.Sz(222, 27), Font = Theme.FSmallBold, AccentColor = Theme.Emerald, Margin = Theme.Pad(0, 0, 12, 0) };
            _cmbExecMode.SetItems(new[]
            {
                "Edge 无痕（模拟人工 · 更稳）",
                "Chrome 无痕（模拟人工 · 更稳）",
                "协议通道（无界面 · 高并发）"
            }, 0);
            _cmbExecMode.SelectedIndexChanged += delegate { UpdateExecModeHint(); };
            rowB.Controls.Add(_cmbExecMode);

            rowB.Controls.Add(new Label { Text = "指纹", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 6, 5, 0) });
            _cmbLocale = new DarkDropdown { Size = Theme.Sz(116, 27), Font = Theme.FTiny, Margin = new Padding(0) };
            _cmbLocale.SetItems(new[] { "自动（跟代理）", "us", "jp", "sg", "gb", "de", "tw", "hk" }, 0);
            rowB.Controls.Add(_cmbLocale);
            rightInner.Controls.Add(rowB, 0, 1);

            // Row C: 并发数 + 熔断 + 随机间隔(秒)（宽裕排布，完整显示减号/数字/加号）
            var rowW = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.BgCard, Margin = new Padding(0), Padding = Theme.Pad(0, 3, 0, 0) };
            rowW.Controls.Add(new Label { Text = "并发", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 6, 4, 0) });
            _numWorkers = new DarkStepper(1, 64, 2, 1) { Size = Theme.Sz(70, 27), Margin = Theme.Pad(0, 0, 10, 0) };
            _numWorkers.ValueChanged += delegate { if (_svc != null) { _svc.Settings.Workers = _numWorkers.Value; _svc.SaveSettings(); } };
            rowW.Controls.Add(_numWorkers);

            rowW.Controls.Add(new Label { Text = "熔断", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 6, 4, 0) });
            _numCircuit = new DarkStepper(0, 100, 6, 1) { Size = Theme.Sz(70, 27), Margin = Theme.Pad(0, 0, 10, 0) };
            _numCircuit.ValueChanged += delegate { if (_svc != null) { _svc.Settings.CircuitBreakerLimit = _numCircuit.Value; _svc.SaveSettings(); } };
            rowW.Controls.Add(_numCircuit);

            rowW.Controls.Add(new Label { Text = "间隔(秒)", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 6, 4, 0) });
            _numDelayMin = new DarkStepper(0, 60, 3, 1) { Size = Theme.Sz(64, 27), Margin = Theme.Pad(0, 0, 3, 0) };
            rowW.Controls.Add(_numDelayMin);
            rowW.Controls.Add(new Label { Text = "~", ForeColor = Theme.TextMuted, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 6, 3, 0) });
            _numDelayMax = new DarkStepper(0, 120, 8, 1) { Size = Theme.Sz(64, 27), Margin = new Padding(0) };
            rowW.Controls.Add(_numDelayMax);
            rightInner.Controls.Add(rowW, 0, 2);

            // Row D: 换绑选项（清理对话 + 换绑会话策略）
            var rowC = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Theme.BgCard, Margin = new Padding(0) };
            rowC.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            rowC.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            rowC.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            rowC.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            _chkClearChats = new CheckBox { Text = "换绑后清理对话", Checked = true, AutoSize = true, ForeColor = Theme.TextPrimary, Font = Theme.FTiny, Margin = Theme.Pad(0, 6, 12, 0) };
            rowC.Controls.Add(_chkClearChats, 0, 0);
            rowC.Controls.Add(new Label { Text = "换绑会话", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 8, 6, 0) }, 1, 0);
            _cmbLogoutMode = new DarkDropdown { Dock = DockStyle.Fill, Font = Theme.FTiny, Margin = Theme.Pad(0, 2, 0, 2) };
            _cmbLogoutMode.SetItems(new[] { "全设备登出（默认，不返回 AT）", "保留当前会话（不登出，导入 AT）" }, 0);
            rowC.Controls.Add(_cmbLogoutMode, 2, 0);
            rightInner.Controls.Add(rowC, 0, 3);

            // Row E: 提示（随执行方式动态更新）
            _lblProxyStatus = new Label
            {
                Text = "模拟人工（串行）：逐号拉起独立 Edge 无痕窗执行，遇验证暂停（改密遇验证跳过）",
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            rightInner.Controls.Add(_lblProxyStatus, 0, 4);

            var rightCard = Theme.WrapRoundedBox(rightInner, Theme.BgCard, Theme.Border, 10, Theme.Pad(12, 8, 12, 6));
            rightCard.Margin = new Padding(0);

            topSplit.Controls.Add(leftCard, 0, 0);
            topSplit.Controls.Add(rightCard, 1, 0);
            root.Controls.Add(topSplit, 0, 1);

            // 3. 操作工具条（响应式 4 列 TableLayoutPanel：搜索框自动伸缩，624+ 勾选也永不挤压/重叠！）
            var bar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 4,
                RowCount = 1,
                BackColor = Theme.BgCanvas,
                Margin = new Padding(0),
                Padding = Theme.Pad(0, 4, 0, 2)
            };
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            _btnImport = new ModernButton("导入", ButtonVariant.Indigo, 56) { Height = Theme.S(32), Margin = Theme.Pad(0, 1, 6, 0) };
            _btnImport.Click += delegate { ImportLines(); };
            _txtSearch = new ModernInputBox { Placeholder = "搜索邮箱 / 备注…", Dock = DockStyle.Fill, MinimumSize = Theme.Sz(84, 32), Height = Theme.S(32), Margin = Theme.Pad(0, 1, 6, 1) };
            _txtSearch.TextChanged += delegate { RefreshGridInternal(false); };
            _cmbFilter = new DarkDropdown { Size = Theme.Sz(106, 32), Margin = Theme.Pad(0, 1, 6, 0) };
            _cmbFilter.SetItems(new[] { "全部", "已有 AT", "未提取", "已换绑新 2FA", "未换绑 2FA", "已改密", "未改密", "失败", "Plus/Pro", "Free" }, 0);
            _cmbFilter.SelectedIndexChanged += delegate { RefreshGridInternal(false); };

            var barRight = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, BackColor = Theme.BgCanvas, Padding = new Padding(0), Margin = new Padding(0) };
            _btnExtract = new ModernButton("提取 AT", ButtonVariant.Primary, 66) { Height = Theme.S(32), Margin = Theme.Pad(0, 1, 4, 0) };
            _btnExtract.Click += delegate { RunOp(ResolveOp("extract_at"), SelectedAccounts()); };
            _btnToCodex = new ModernButton("导入号池", ButtonVariant.Blue, 76) { Height = Theme.S(32), Margin = Theme.Pad(0, 1, 4, 0) };
            _btnToCodex.Click += delegate { RunOp(ResolveOp("codex_oauth_login"), SelectedAccounts()); };
            _btnRebind = new ModernButton("换绑 2FA", ButtonVariant.Amber, 74) { Height = Theme.S(32), Margin = Theme.Pad(0, 1, 4, 0) };
            _btnRebind.Click += delegate { RunOp(ResolveOp("rebind_2fa"), SelectedAccounts()); };
            _btnChangePwd = new ModernButton("修改密码", ButtonVariant.Indigo, 74) { Height = Theme.S(32), Margin = Theme.Pad(0, 1, 4, 0) };
            _btnChangePwd.Click += delegate { RunOp("change_password_browser", SelectedAccounts()); };
            _btnStop = new ModernButton("停止", ButtonVariant.Danger, 50) { Height = Theme.S(32), Margin = Theme.Pad(0, 1, 4, 0), Enabled = false, Visible = false };
            _btnStop.Click += delegate { StopHelper(); };
            _btnCopy = new ModernButton("复制 ▾", ButtonVariant.Secondary, 60) { Height = Theme.S(32), Margin = Theme.Pad(0, 1, 4, 0) };
            _btnCopy.Click += delegate { ShowCopyMenu(); };
            _btnExport = new ModernButton("导出 ▾", ButtonVariant.Secondary, 62) { Height = Theme.S(32), Margin = Theme.Pad(0, 1, 4, 0) };
            _btnExport.Click += delegate { ShowExportMenu(); };
            _btnDelete = new ModernButton("删除", ButtonVariant.Secondary, 50) { Height = Theme.S(32), Margin = Theme.Pad(0, 1, 0, 0) };
            _btnDelete.Click += delegate { DeleteSelected(); };

            barRight.Controls.Add(_btnExtract);
            barRight.Controls.Add(_btnToCodex);
            barRight.Controls.Add(_btnRebind);
            barRight.Controls.Add(_btnChangePwd);
            barRight.Controls.Add(_btnStop);
            barRight.Controls.Add(_btnCopy);
            barRight.Controls.Add(_btnExport);
            barRight.Controls.Add(_btnDelete);

            bar.Controls.Add(_btnImport, 0, 0);
            bar.Controls.Add(_txtSearch, 1, 0);
            bar.Controls.Add(_cmbFilter, 2, 0);
            bar.Controls.Add(barRight, 3, 0);
            root.Controls.Add(bar, 0, 2);

            // 4. 批处理进度条 + 独立勾选取消胶囊（无论选中 1 个还是 9999 个，取消键永不消失！）
            var progRow = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Theme.BgCanvas,
                Margin = Theme.Pad(0, 2, 0, 4),
                Padding = new Padding(0)
            };
            progRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            progRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            progRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            _progress = new ModernProgressBar { Dock = DockStyle.Fill, Margin = new Padding(0) };
            _progress.SetProgress(0, 1, "就绪 · 勾选左侧邮箱（或按空格）批量提取 AT / 换绑 2FA / 导出 · 点击「实时 2FA 码」直接复制 · 可拖动下方分隔线调整日志高度", false);
            _btnClearCheck = new ModernButton("已选 0 · ✕ 取消", ButtonVariant.Amber, 104)
            {
                PillShape = true,
                Height = Theme.S(24),
                Font = Theme.FTiny,
                Margin = Theme.Pad(8, 0, 0, 0),
                Visible = false
            };
            _btnClearCheck.Click += delegate { ClearChecks(); };

            progRow.Controls.Add(_progress, 0, 0);
            progRow.Controls.Add(_btnClearCheck, 1, 0);
            root.Controls.Add(progRow, 0, 3);

            // 5. 可自由拖动上下分隔栏：上方账号表格 + 下方加高终端日志抽屉
            // 必须先设足够大的初始 Size，再设 Orientation / MinSize，避免高 DPI 下 WinForms 默认高度 100 触发 SplitterDistance 越界崩溃
            _mainSplit = new SplitContainer
            {
                Size = new Size(Theme.S(960), Theme.S(520)),
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                BackColor = Theme.BgCanvas,
                SplitterWidth = Theme.S(8),
                FixedPanel = FixedPanel.Panel2,
                Margin = new Padding(0)
            };
            _mainSplit.Panel1MinSize = Theme.S(110);
            _mainSplit.Panel2MinSize = Theme.S(84);
            _mainSplit.Panel1.BackColor = Theme.BgCanvas;
            _mainSplit.Panel2.BackColor = Theme.BgCanvas;
            _mainSplit.Paint += delegate(object s, PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var sr = _mainSplit.SplitterRectangle;
                float gw = Theme.Sf(44f), gh = Theme.Sf(3.2f);
                float gx = sr.Left + (sr.Width - gw) / 2f;
                float gy = sr.Top + (sr.Height - gh) / 2f;
                using (var gp = Theme.RoundRect(new RectangleF(gx, gy, gw, gh), gh / 2f))
                using (var br = new SolidBrush(Theme.BorderStrong))
                    g.FillPath(br, gp);
            };
            bool splitInitDone = false;
            _mainSplit.Resize += delegate
            {
                int minTotal = _mainSplit.Panel1MinSize + _mainSplit.Panel2MinSize + _mainSplit.SplitterWidth + Theme.S(20);
                if (!splitInitDone && _mainSplit.Height >= minTotal)
                {
                    splitInitDone = true;
                    int desiredLogH = Math.Max(Theme.S(148), (int)(_mainSplit.Height * 0.36));
                    int dist = Math.Max(_mainSplit.Panel1MinSize, _mainSplit.Height - desiredLogH - _mainSplit.SplitterWidth);
                    int maxDist = _mainSplit.Height - _mainSplit.Panel2MinSize - _mainSplit.SplitterWidth;
                    if (dist >= _mainSplit.Panel1MinSize && dist <= maxDist)
                    {
                        try { _mainSplit.SplitterDistance = dist; } catch { }
                    }
                }
            };

            // 5a. 账号表格（最左侧带全选/多选复选框）
            var gridShell = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Border, Padding = new Padding(1) };
            _grid = GridHelper.CreateDarkGrid(true);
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
            _grid.Columns.Add(GridHelper.MakeCol("email", "邮箱", 195, true));
            _grid.Columns.Add(GridHelper.MakeCol("plan", "套餐", 66, true));
            _grid.Columns.Add(GridHelper.MakeCol("totp", "实时 2FA 码", 136, false));
            _grid.Columns.Add(GridHelper.MakeCol("at", "Access Token", 150, false));
            _grid.Columns.Add(GridHelper.MakeCol("exp", "AT 到期", 140, true));
            _grid.Columns.Add(GridHelper.MakeCol("proxy", "代理 / 地区", 102, false));
            _grid.Columns.Add(GridHelper.MakeCol("msg", "状态 / 阶段", 172, false));

            _grid.CellFormatting += Grid_CellFormatting;
            _grid.CellPainting += Grid_CellPainting;
            _grid.ColumnHeaderMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.ColumnIndex == 0 && e.Button == MouseButtons.Left) ToggleCheckAllVisible();
            };
            _grid.CellMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.RowIndex < 0 || e.Button != MouseButtons.Left) return;
                var a = _grid.Rows[e.RowIndex].Tag as LoginAccount;
                if (a == null) return;
                if (e.ColumnIndex == 0) ToggleRowCheck(a.Email, e.RowIndex);
                else if (e.ColumnIndex == 3) CopyLiveTotp(a);
            };
            _grid.CellDoubleClick += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (e.RowIndex < 0 || e.ColumnIndex == 0) return;
                var a = _grid.Rows[e.RowIndex].Tag as LoginAccount;
                if (a != null) EditAccount(a);
            };
            _grid.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space && _grid.CurrentRow != null)
                {
                    e.Handled = true;
                    var a = _grid.CurrentRow.Tag as LoginAccount;
                    if (a != null) ToggleRowCheck(a.Email, _grid.CurrentRow.Index);
                }
            };

            var ctx = Theme.CreateDarkMenu();
            ctx.Items.Add("复制实时 6 位 2FA 验证码", null, delegate { var a = SelectedAccounts().FirstOrDefault(); if (a != null) CopyLiveTotp(a); });
            ctx.Items.Add("复制纯 AT（access_token）", null, delegate { CopyAt(); });
            ctx.Items.Add("复制素材行（邮箱----密码----最新2FA）", null, delegate { CopyLines(false); });
            ctx.Items.Add("复制完整素材（邮箱----密码----最新2FA----AT）", null, delegate { CopyLines(true); });
            ctx.Items.Add(new ToolStripSeparator());
            ctx.Items.Add("编辑账号 / 专属代理…", null, delegate { var a = SelectedAccounts().FirstOrDefault(); if (a != null) EditAccount(a); });
            ctx.Items.Add("提取选中账号 AT（跟随执行方式）", null, delegate { RunOp(ResolveOp("extract_at"), SelectedAccounts()); });
            ctx.Items.Add("导入切号存档（跟随执行方式）", null, delegate { RunOp(ResolveOp("codex_oauth_login"), SelectedAccounts()); });
            ctx.Items.Add("换绑选中账号 2FA（跟随执行方式）", null, delegate { RunOp(ResolveOp("rebind_2fa"), SelectedAccounts()); });
            ctx.Items.Add("修改选中账号密码（无痕浏览器 · 自动生成强密码）", null, delegate { RunOp("change_password_browser", SelectedAccounts()); });
            ctx.Items.Add("核验 / 补激活待确认 2FA（失败恢复）", null, delegate { RunOp(ResolveOp("recover_2fa"), SelectedAccounts()); });
            ctx.Items.Add("打开导出中心（全格式 AT + 账号密码/新 2FA）…", null, delegate { OpenExportDialog(); });
            ctx.Items.Add(new ToolStripSeparator());
            ctx.Items.Add("移入回收站", null, delegate { DeleteSelected(); });
            _grid.ContextMenuStrip = ctx;

            gridShell.Controls.Add(_grid);
            _mainSplit.Panel1.Controls.Add(gridShell);

            // 5b. 终端日志抽屉（圆角卡片 + 拖动提示 + 导出/清空日志）
            var logInner = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgTerminal };
            var logHead = new Panel { Dock = DockStyle.Top, Height = Theme.S(28), BackColor = Theme.BgHeader };
            logHead.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var pen = new Pen(Theme.Border, 1f))
                    e.Graphics.DrawLine(pen, 0, logHead.Height - 1, logHead.Width, logHead.Height - 1);
            };
            logHead.Controls.Add(new Label { Text = "  协议执行日志  ·  拖动上方横条可自由伸缩", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Location = new Point(Theme.S(4), Theme.S(6)) });
            var logLinks = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgHeader, Padding = Theme.Pad(0, 5, 10, 0), Margin = new Padding(0) };
            var btnExportLog = new LinkLabel { Text = "导出日志", LinkColor = Theme.Sky, ActiveLinkColor = Theme.Emerald, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 0, 12, 0) };
            btnExportLog.Click += delegate { ExportLog(); };
            var btnClearLog = new LinkLabel { Text = "清空日志", LinkColor = Theme.TextMuted, ActiveLinkColor = Theme.Sky, Font = Theme.FTiny, AutoSize = true, Margin = new Padding(0) };
            btnClearLog.Click += delegate { _txtLog.Clear(); };
            logLinks.Controls.Add(btnExportLog);
            logLinks.Controls.Add(btnClearLog);
            logHead.Controls.Add(logLinks);

            _txtLog = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                BackColor = Theme.BgTerminal,
                ForeColor = Theme.FgTerminal,
                BorderStyle = BorderStyle.None,
                Font = Theme.FMonoSmall
            };
            var logBodyPad = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgTerminal, Padding = Theme.Pad(8, 5, 4, 4) };
            logBodyPad.Controls.Add(_txtLog);
            logInner.Controls.Add(logBodyPad);
            logInner.Controls.Add(logHead);
            var logCard = Theme.WrapRoundedBox(logInner, Theme.BgTerminal, Theme.BorderStrong, 8, new Padding(1));
            _mainSplit.Panel2.Controls.Add(logCard);

            root.Controls.Add(_mainSplit, 0, 4);

            Controls.Add(root);
        }

        void ApplySettingsToControls()
        {
            _txtProxy.Text = _svc.Settings.DefaultProxy ?? "";
            string loc = _svc.Settings.DefaultLocale ?? "auto";
            if (string.IsNullOrEmpty(loc) || string.Equals(loc, "auto", StringComparison.OrdinalIgnoreCase)) _cmbLocale.SelectedIndex = 0;
            else { _cmbLocale.SelectedIndex = 0; _cmbLocale.SelectByValue(loc); }
            _numDelayMin.Value = Math.Max(0, Math.Min(60, (int)Math.Round(_svc.Settings.DelayMinSeconds)));
            _numDelayMax.Value = Math.Max(_numDelayMin.Value, Math.Min(120, (int)Math.Round(_svc.Settings.DelayMaxSeconds)));
            _numCircuit.Value = Math.Max(0, Math.Min(100, _svc.Settings.CircuitBreakerLimit));
            _numWorkers.Value = Math.Max(1, Math.Min(64, _svc.Settings.Workers));
            _chkClearChats.Checked = _svc.Settings.RebindClearChats;
            _cmbLogoutMode.SelectedIndex = _svc.Settings.RebindKeepSession ? 1 : 0;
        }

        void PersistOptions()
        {
            _svc.Settings.DefaultProxy = _txtProxy.Text.Trim();
            _svc.Settings.DefaultLocale = _cmbLocale.SelectedIndex <= 0 ? "auto" : (_cmbLocale.SelectedText ?? "auto");
            _svc.Settings.DelayMinSeconds = _numDelayMin.Value;
            _svc.Settings.DelayMaxSeconds = Math.Max(_numDelayMin.Value, _numDelayMax.Value);
            _svc.Settings.CircuitBreakerLimit = _numCircuit.Value;
            _svc.Settings.Workers = _numWorkers.Value;
            _svc.Settings.RebindClearChats = _chkClearChats.Checked;
            _svc.Settings.RebindKeepSession = _cmbLogoutMode.SelectedIndex == 1;
            _svc.SaveSettings();
        }

        public void FocusSearch()
        {
            if (_txtSearch != null) _txtSearch.Focus();
        }

        public void RefreshPrivacyMask()
        {
            RefreshEnvBadgeTheme();
            RefreshGridInternal(false);
        }

        string _envText = "检测 Python 助手…";
        int _envState; // 0=checking, 1=ready, 2=warn
        int _envCheckVersion;

        void RefreshEnvBadgeTheme()
        {
            if (_lblEnvBadge == null) return;
            if (_envState == 1) _lblEnvBadge.SetState(_envText, Theme.EmeraldBg, Theme.Emerald, Theme.EmeraldBorder);
            else if (_envState == 2) _lblEnvBadge.SetState(_envText, Theme.AmberBg, Theme.Amber, Theme.AmberBorder);
            else _lblEnvBadge.SetState(_envText, Theme.BgInput, Theme.TextSecondary, Theme.BorderStrong);
        }

        public void ReloadFromStore()
        {
            if (_busy) return;
            LoadStore();
            RefreshGridInternal(false);
        }

        // ────────────────────────────── Python 环境与代理检测 ──────────────────────────────

        public void CheckPythonEnvAsync()
        {
            int version = ++_envCheckVersion;
            _envState = 0;
            _envText = "正在检测 Python 助手…";
            RefreshEnvBadgeTheme();
            ThreadPool.QueueUserWorkItem(delegate
            {
                var env = _svc.CheckPythonEnv();
                Ui(delegate
                {
                    if (IsDisposed || Disposing || version != _envCheckVersion) return;
                    if (env.Ready)
                    {
                        _envState = 1;
                        _envText = "● Python " + env.PythonVersion + " 就绪";
                    }
                    else
                    {
                        _envState = 2;
                        _envText = "▲ 缺少 Python/依赖（点击重试）";
                    }
                    RefreshEnvBadgeTheme();
                });
            });
        }

        void CheckProxyAsync()
        {
            string proxy = _txtProxy.Text.Trim();
            _btnCheckProxy.Enabled = false;
            _lblProxyStatus.ForeColor = Theme.Sky;
            _lblProxyStatus.Text = "正在检测出口 IP 与地区…";
            ThreadPool.QueueUserWorkItem(delegate
            {
                var info = _svc.CheckProxyExit(proxy);
                Ui(delegate
                {
                    _btnCheckProxy.Enabled = true;
                    if (!info.Ok)
                    {
                        _lblProxyStatus.ForeColor = Theme.Red;
                        _lblProxyStatus.Text = "出口检测失败：" + info.Error;
                        AppendLog("代理检测失败：" + info.Error);
                        return;
                    }
                    string summary = "出口 " + info.Ip + " · " + info.Country +
                                     (string.IsNullOrEmpty(info.City) ? "" : "/" + info.City) +
                                     " · " + info.LatencyMs + "ms" +
                                     (string.IsNullOrEmpty(info.Org) ? "" : " · " + info.Org);
                    if (!string.IsNullOrEmpty(info.Warning))
                    {
                        _lblProxyStatus.ForeColor = info.Restricted ? Theme.Red : Theme.Amber;
                        _lblProxyStatus.Text = "⚠ " + info.Warning;
                    }
                    else
                    {
                        _lblProxyStatus.ForeColor = Theme.Emerald;
                        _lblProxyStatus.Text = "✓ " + summary + "（建议指纹 " + info.SuggestedLocale + "）";
                    }
                    AppendLog("代理检测完成：" + summary + (string.IsNullOrEmpty(info.Warning) ? "" : " | " + info.Warning));
                });
            });
        }

        void EditProxyPool()
        {
            using (var f = new Form
            {
                Text = "代理池配置",
                ClientSize = Theme.Sz(600, 390),
                MinimumSize = Theme.Sz(500, 320),
                StartPosition = FormStartPosition.CenterParent,
                BackColor = Theme.BgCanvas,
                ForeColor = Theme.TextPrimary,
                Font = Theme.FBody,
                AutoScaleMode = AutoScaleMode.None
            })
            {
                Theme.ApplyDarkTitleBar(f);
                Theme.ApplyDialogIcon(f);

                var head = Theme.CreateDialogHeader("代理池配置",
                    "每行一个代理（host:port:user:pass / http:// / socks5://），批处理多号时自动轮换出口 IP", null);

                var tb = new TextBox
                {
                    Multiline = true,
                    ScrollBars = ScrollBars.Vertical,
                    AcceptsReturn = true,
                    BackColor = Theme.BgTerminal,
                    ForeColor = Theme.TextPrimary,
                    BorderStyle = BorderStyle.None,
                    Font = Theme.FMono,
                    Text = _svc.Settings.ProxyPoolText ?? ""
                };
                var host = new Panel { Dock = DockStyle.Fill, Padding = Theme.Pad(18, 14, 18, 14), BackColor = Theme.BgCanvas };
                host.Controls.Add(Theme.WrapRoundedBox(tb, Theme.BgTerminal, Theme.BorderStrong, 9, Theme.Pad(12, 10, 8, 10)));

                var footer = Theme.CreateDialogFooter(62);
                var flow = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                var save = new ModernButton("保存代理池", ButtonVariant.Primary, 104) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                save.Click += delegate
                {
                    _svc.Settings.ProxyPoolText = tb.Text.Trim();
                    bool saved = _svc.SaveSettings();
                    int cnt = GetProxyPool().Count;
                    if (saved) _toast(cnt > 0 ? ("已保存代理池：" + cnt + " 条代理") : "已清空代理池", Theme.Emerald);
                    else _toast("代理池设置已生效，但未写入磁盘。请检查文件占用或目录权限后重试", Theme.Amber);
                    f.Close();
                };
                var cancel = new ModernButton("取消", ButtonVariant.Secondary, 78) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
                cancel.Click += delegate { f.Close(); };
                flow.Controls.Add(save);
                flow.Controls.Add(cancel);
                footer.Controls.Add(flow);

                f.Controls.Add(host);
                f.Controls.Add(head);
                f.Controls.Add(footer);
                f.ShowDialog(FindForm());
            }
        }

        List<string> GetProxyPool()
        {
            var list = new List<string>();
            foreach (var raw in (_svc.Settings.ProxyPoolText ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length > 0 && !line.StartsWith("#")) list.Add(line);
            }
            return list;
        }

        // ────────────────────────────── 存储读写 ──────────────────────────────

        void LoadStore()
        {
            try
            {
                var loaded = _svc.ReadLoginAccountsForUpdate();
                _accounts.Clear();
                _accounts.AddRange(loaded);
                _storeUnavailable = false;
            }
            catch
            {
                if (!_storeUnavailable) AppendLog("登录列表读取失败，已暂停修改。请检查文件或占用后按 F5 重试。");
                _storeUnavailable = true;
            }
        }

        bool CanUpdateStore()
        {
            if (!_storeUnavailable) return true;
            _toast("登录列表读取失败，请检查文件或占用后按 F5 重试", Theme.Red);
            return false;
        }

        bool SaveStore()
        {
            if (!CanUpdateStore()) return false;
            try { _svc.SaveLoginAccounts(_accounts); return true; }
            catch
            {
                const string msg = "账号列表写入失败，本次修改未保存。请检查文件占用和磁盘空间";
                AppendLog(msg);
                _toast(msg, Theme.Red);
                return false;
            }
        }

        void AppendHistory(string tag, LoginAccount a, string oldSecret, string newSecret)
        {
            try
            {
                _svc.EnsureDirs();
                string line = "[" + NowText() + "] [" + tag + "] " + a.Email + " | " + oldSecret + " -> " + newSecret +
                              " | line=" + a.Email + "----" + a.Password + "----" + newSecret + "\r\n";
                File.AppendAllText(_svc.HistoryPath, line, new UTF8Encoding(false));
            }
            catch { }
        }

        void AppendPasswordHistory(LoginAccount a)
        {
            if (a == null || string.IsNullOrEmpty(a.Email) || string.IsNullOrEmpty(a.Password)) return;
            try
            {
                _svc.EnsureDirs();
                string line = "[" + NowText() + "] [CONFIRMED] " + a.Email +
                              " | line=" + a.Email + "----" + a.Password + "----" + (a.TotpSecret ?? "") + "\r\n";
                File.AppendAllText(_svc.PasswordHistoryPath, line, new UTF8Encoding(false));
            }
            catch { }
        }

        // ────────────────────────────── 列表渲染与离线 TOTP 刷新 ──────────────────────────────

        public void RefreshGrid() { RefreshGridInternal(true); }

        static bool IsAccountRebound(LoginAccount a)
        {
            if (a == null) return false;
            return !string.IsNullOrEmpty(a.LastRebindAt) || (a.Message ?? "").IndexOf("换绑成功", StringComparison.Ordinal) >= 0;
        }

        static int RunSortBucket(LoginAccount a)
        {
            if (a == null) return 3;
            if (a.RunState == 2) return 0; // 正在执行中
            if (a.RunState == 3) return 1; // 已执行完成（按完成时间倒序：上一批执行好紧跟在执行中下方）
            if (a.RunState == 1) return 2; // 排队中
            return 3;                      // 未执行
        }

        void RefreshGridInternal(bool notify)
        {
            string kw = (_txtSearch.Text ?? "").Trim().ToLowerInvariant();
            int mode = _cmbFilter.SelectedIndex;
            _filtered.Clear();

            var origIdx = _hasRunOrdering ? new Dictionary<LoginAccount, int>(_accounts.Count) : null;
            for (int idx = 0; idx < _accounts.Count; idx++)
            {
                var a = _accounts[idx];
                if (origIdx != null) origIdx[a] = idx;
                if (mode == 1 && string.IsNullOrEmpty(a.AccessToken)) continue;
                if (mode == 2 && !string.IsNullOrEmpty(a.AccessToken)) continue;
                if (mode == 3 && !IsAccountRebound(a)) continue;
                if (mode == 4 && IsAccountRebound(a)) continue;
                if (mode == 5 && string.IsNullOrEmpty(a.PasswordChangedAt)) continue;
                if (mode == 6 && !string.IsNullOrEmpty(a.PasswordChangedAt)) continue;
                if (mode == 7 && (a.Message ?? "").IndexOf("失败", StringComparison.Ordinal) < 0) continue;
                if (mode == 8)
                {
                    string p = (a.Plan ?? "").ToLowerInvariant();
                    if (p != "plus" && p != "pro" && p != "team") continue;
                }
                if (mode == 9)
                {
                    string p = (a.Plan ?? "").ToLowerInvariant();
                    if (p != "free") continue;
                }
                if (kw.Length > 0)
                {
                    string hay = ((a.Email ?? "") + " " + (a.Note ?? "") + " " + (a.Message ?? "") + " " + (a.Plan ?? "")).ToLowerInvariant();
                    if (hay.IndexOf(kw, StringComparison.Ordinal) < 0) continue;
                }
                _filtered.Add(a);
            }

            if (origIdx != null && _filtered.Count > 1)
            {
                _filtered.Sort(delegate(LoginAccount x, LoginAccount y)
                {
                    int bx = RunSortBucket(x), by = RunSortBucket(y);
                    if (bx != by) return bx.CompareTo(by);
                    if (bx == 0)
                    {
                        int c = x.RunStartSeq.CompareTo(y.RunStartSeq);
                        if (c != 0) return c;
                    }
                    else if (bx == 1)
                    {
                        // 最新完成的一批紧排在「正在执行中」下方，再往下依次为更早完成的批次
                        int c = y.RunFinishSeq.CompareTo(x.RunFinishSeq);
                        if (c != 0) return c;
                    }
                    int ix = origIdx.ContainsKey(x) ? origIdx[x] : 0;
                    int iy = origIdx.ContainsKey(y) ? origIdx[y] : 0;
                    return ix.CompareTo(iy);
                });
            }

            var validEmails = new HashSet<string>(_accounts.Select(x => x.Email ?? ""), StringComparer.OrdinalIgnoreCase);
            _checkedEmails.RemoveWhere(e => !validEmails.Contains(e));

            // 后台批次仍需要最新筛选与勾选状态，隐藏页只推迟控件的行创建。
            if (Visible) RenderFilteredRows();
            else
            {
                _gridNeedsRows = true;
                if (_grid.Rows.Count > 0) _grid.Rows.Clear();
            }
            UpdateCheckToolbar();
            if (notify && _notifyCountChanged != null) _notifyCountChanged();
        }

        void RenderFilteredRows()
        {
            _gridNeedsRows = false;
            bool mask = _svc.Settings.PrivacyMode;
            bool hasProxyPool = GetProxyPool().Count > 0;
            _grid.SuspendLayout();
            _grid.Rows.Clear();
            foreach (var a in _filtered)
            {
                string exp = string.IsNullOrEmpty(a.AtExpires) ? "—" : a.AtExpires.Replace("T", " ").Replace("Z", "");
                if (exp.Length > 16) exp = exp.Substring(0, 16);
                string proxyInfo = !string.IsNullOrEmpty(a.Proxy) ? "专属代理" : (hasProxyPool ? "代理池" : "全局");
                if (!string.IsNullOrEmpty(a.Locale)) proxyInfo += " · " + a.Locale;
                string statusText = FormatStatusText(a);

                int i = _grid.Rows.Add(
                    "",
                    PrivacyHelper.MaskEmail(a.Email, mask),
                    string.IsNullOrEmpty(a.Plan) ? "—" : a.Plan.ToUpperInvariant(),
                    "—", // 实时码按需格式化，不在整张表中保留副本。
                    PrivacyHelper.MaskToken(a.AccessToken, mask),
                    exp,
                    proxyInfo,
                    statusText);
                _grid.Rows[i].Tag = a;
            }
            _grid.ResumeLayout();
            _grid.InvalidateCell(0, -1);
        }

        static string FormatStatusText(LoginAccount a)
        {
            if (a == null) return "";
            string statusText;
            if (!string.IsNullOrEmpty(a.LiveStage))
                statusText = (a.RunState == 1 ? "⏳ " : "⟳ ") + a.LiveStage;
            else
                statusText = a.Message ?? "";
            if (!string.IsNullOrEmpty(a.PasswordChangedAt) && statusText.IndexOf("密码", StringComparison.Ordinal) < 0)
                statusText = "✓新密码 · " + statusText;
            if (!string.IsNullOrEmpty(a.LastRebindAt) && statusText.IndexOf("换绑", StringComparison.Ordinal) < 0)
                statusText = "✓新2FA · " + statusText;
            if (!string.IsNullOrEmpty(a.Note)) statusText = "[" + Trunc(a.Note, 16) + "] " + statusText;
            return statusText;
        }

        void UpdateLiveStageInGrid(LoginAccount a)
        {
            if (a == null || _grid == null) return;
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (ReferenceEquals(row.Tag, a))
                {
                    row.Cells[7].Value = FormatStatusText(a);
                    _grid.InvalidateCell(7, row.Index);
                    return;
                }
            }
        }

        void ToggleRowCheck(string email, int rowIndex)
        {
            if (string.IsNullOrEmpty(email)) return;
            if (_checkedEmails.Contains(email)) _checkedEmails.Remove(email);
            else _checkedEmails.Add(email);
            if (rowIndex >= 0 && rowIndex < _grid.Rows.Count) _grid.InvalidateRow(rowIndex);
            _grid.InvalidateCell(0, -1);
            UpdateCheckToolbar();
        }

        void ToggleCheckAllVisible()
        {
            if (_filtered.Count == 0) return;
            bool all = _filtered.All(a => _checkedEmails.Contains(a.Email));
            foreach (var a in _filtered)
            {
                if (all) _checkedEmails.Remove(a.Email);
                else _checkedEmails.Add(a.Email);
            }
            _grid.Invalidate();
            UpdateCheckToolbar();
        }

        void ClearChecks()
        {
            _checkedEmails.Clear();
            _grid.Invalidate();
            UpdateCheckToolbar();
        }

        void UpdateCheckToolbar()
        {
            int n = _checkedEmails.Count;
            if (_btnClearCheck != null)
            {
                _btnClearCheck.Visible = n > 0;
                if (n > 0) _btnClearCheck.Text = "已勾选 " + n + " 个 · ✕ 取消";
            }
            if (_btnDelete != null)
            {
                _btnDelete.Variant = n > 0 ? ButtonVariant.Danger : ButtonVariant.Secondary;
                _btnDelete.Text = n > 0 ? ("删除(" + n + ")") : "删除";
            }
            if (_btnExport != null)
            {
                _btnExport.Text = n > 0 ? ("导出(" + n + ") ▾") : "导出 ▾";
            }
        }

        internal static string FormatTotpCell(string secret, bool mask, out int seconds)
        {
            seconds = 0;
            if (string.IsNullOrEmpty(secret)) return "—";
            if (mask)
            {
                if (!TotpEngine.IsValidSecret(secret)) return "—";
                TotpEngine.CurrentUnixSeconds(out seconds);
                return "••• ••• · " + seconds + "s";
            }
            string code = TotpEngine.GenerateCode(secret, out seconds);
            if (!string.IsNullOrEmpty(code)) return code.Insert(3, " ") + " · " + seconds + "s";
            seconds = 0;
            return "—";
        }

        void Grid_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _grid.Rows.Count) return;
            var a = _grid.Rows[e.RowIndex].Tag as LoginAccount;
            if (a == null) return;
            bool isChecked = _checkedEmails.Contains(a.Email);
            if (isChecked)
            {
                e.CellStyle.BackColor = Theme.BgCheckedRow;
                e.CellStyle.SelectionBackColor = Theme.BgCheckedRowSel;
            }
            if (e.ColumnIndex == 3)
            {
                int seconds;
                e.Value = FormatTotpCell(a.TotpSecret, _svc.Settings.PrivacyMode, out seconds);
                e.FormattingApplied = true;
                e.CellStyle.Font = Theme.FMonoBold;
                e.CellStyle.ForeColor = seconds > 0 && seconds <= 5 ? Theme.Amber : Theme.Emerald;
            }
            else if (e.ColumnIndex == 4)
            {
                e.CellStyle.Font = Theme.FMonoSmall;
                e.CellStyle.ForeColor = string.IsNullOrEmpty(a.AccessToken) ? Theme.TextMuted : Theme.TextSecondary;
            }
            else if (e.ColumnIndex == 7)
            {
                string msg = a.LiveStage.Length > 0 ? a.LiveStage : (a.Message ?? "");
                if (a.RunState == 2) e.CellStyle.ForeColor = Theme.Sky;
                else if (a.RunState == 1) e.CellStyle.ForeColor = Theme.TextMuted;
                else if (a.LiveStage.Length > 0) e.CellStyle.ForeColor = Theme.Sky;
                else if (msg.IndexOf("失败", StringComparison.Ordinal) >= 0 || msg.IndexOf("熔断", StringComparison.Ordinal) >= 0) e.CellStyle.ForeColor = Theme.Red;
                else if (msg.IndexOf("成功", StringComparison.Ordinal) >= 0 || msg.IndexOf("已提取", StringComparison.Ordinal) >= 0 || msg.IndexOf("转存", StringComparison.Ordinal) >= 0) e.CellStyle.ForeColor = Theme.Emerald;
                else e.CellStyle.ForeColor = Theme.Amber;
            }
        }

        void Grid_CellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex == -1 && e.ColumnIndex == 0)
            {
                var gh = e.Graphics;
                gh.SmoothingMode = SmoothingMode.AntiAlias;
                using (var bg = new SolidBrush(Theme.BgHeader)) gh.FillRectangle(bg, e.CellBounds);
                using (var sep = new Pen(Theme.BorderStrong, 1f))
                    gh.DrawLine(sep, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);
                int checkedInView = _filtered.Count(x => _checkedEmails.Contains(x.Email));
                int st = (_filtered.Count > 0 && checkedInView == _filtered.Count) ? 1 : (checkedInView > 0 ? 2 : 0);
                Theme.DrawCheckBox(gh, e.CellBounds, st);
                e.Handled = true;
                return;
            }
            if (e.RowIndex < 0) return;
            var a = _grid.Rows[e.RowIndex].Tag as LoginAccount;
            if (a == null) return;
            if (e.ColumnIndex == 0)
            {
                e.PaintBackground(e.CellBounds, true);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Theme.DrawCheckBox(e.Graphics, e.CellBounds, _checkedEmails.Contains(a.Email) ? 1 : 0);
                e.Handled = true;
                return;
            }
            if (e.ColumnIndex != 2) return;
            e.PaintBackground(e.CellBounds, true);
            string plan = string.IsNullOrEmpty(a.Plan) ? "—" : a.Plan.ToUpperInvariant();
            Color bg2, fg, bd;
            Theme.GetPlanColors(plan, out bg2, out fg, out bd);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float pillH = Theme.Sf(21f);
            Theme.DrawPill(e.Graphics, e.CellBounds.X + Theme.Sf(6f), e.CellBounds.Y + (e.CellBounds.Height - pillH) / 2f, pillH, plan, Theme.FTiny, bg2, fg, bd);
            e.Handled = true;
        }

        // ────────────────────────────── 账号增删改导入导出 ──────────────────────────────

        List<LoginAccount> SelectedAccounts()
        {
            if (_checkedEmails.Count > 0)
            {
                var checkedList = new List<LoginAccount>();
                foreach (var a in _accounts)
                {
                    if (_checkedEmails.Contains(a.Email)) checkedList.Add(a);
                }
                if (checkedList.Count > 0) return checkedList;
            }
            var list = new List<LoginAccount>();
            foreach (DataGridViewRow row in _grid.SelectedRows)
            {
                var a = row.Tag as LoginAccount;
                if (a != null && !list.Contains(a)) list.Add(a);
            }
            return list;
        }

        LoginAccount EnsureAccount(string email)
        {
            foreach (var a in _accounts)
            {
                if (string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase)) return a;
            }
            var n = new LoginAccount { Email = email ?? "" };
            _accounts.Add(n);
            return n;
        }

        void ImportLines()
        {
            ImportRawText(_txtInput.Text ?? "", true);
        }

        void ImportFromFile()
        {
            using (var dlg = new OpenFileDialog { Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*" })
            {
                if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
                ImportRawText(File.ReadAllText(dlg.FileName, Encoding.UTF8), false);
            }
        }

        static string[] SplitMaterialLine(string line)
        {
            if (line.IndexOf("----", StringComparison.Ordinal) >= 0)
                return line.Split(new[] { "----" }, StringSplitOptions.None);
            if (line.IndexOf('\t') >= 0)
                return line.Split('\t');
            if (line.IndexOf('|') >= 0)
                return line.Split('|');
            // 兼容 email:pass:totp（注意跳过 otpauth:// 内的冒号）
            if (line.IndexOf("otpauth://", StringComparison.OrdinalIgnoreCase) < 0 && line.Count(c => c == ':') == 2)
                return line.Split(':');
            return new string[0];
        }

        void ImportRawText(string text, bool clearInput)
        {
            if (!CanUpdateStore()) return;
            int added = 0, bad = 0;
            int lineNo = 0;
            foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                lineNo++;
                string line = raw.Trim('\uFEFF', '\u200B', ' ', '\t');
                if (line.Length == 0 || line.StartsWith("#")) continue;
                var parts = SplitMaterialLine(line);
                if (parts.Length < 3) { bad++; AppendLog("第 " + lineNo + " 行无法解析（需 邮箱----密码----2FA），已隐藏内容"); continue; }
                string email = parts[0].Trim();
                string pwd = parts[1];
                string sec = TotpEngine.NormalizeSecret(parts[2]);
                string extra = parts.Length >= 4 ? parts[3].Trim() : "";
                string at = "", accProxy = "", accNote = "";
                if (extra.StartsWith("eyJ") && extra.Length > 40) at = extra;
                else if (CodexService.LooksLikeProxy(extra)) accProxy = extra;
                else if (extra.Length > 0) accNote = extra;

                if (email.IndexOf('@') <= 0 || pwd.Length == 0 || !TotpEngine.IsValidSecret(sec))
                {
                    bad++;
                    AppendLog("第 " + lineNo + " 行无效（邮箱/密码/2FA 格式不合法），已隐藏内容");
                    continue;
                }
                var acc = EnsureAccount(email);
                acc.Password = pwd;
                acc.TotpSecret = sec;
                if (at.Length > 0) acc.AccessToken = at;
                if (accProxy.Length > 0) acc.Proxy = accProxy;
                if (accNote.Length > 0 && string.IsNullOrEmpty(acc.Note)) acc.Note = accNote;
                acc.UpdatedAt = NowText();
                if (string.IsNullOrEmpty(acc.Message)) acc.Message = "已导入";
                added++;
            }
            if (added > 0)
            {
                if (!SaveStore()) { ReloadFromStore(); return; }
                RefreshGrid();
                if (clearInput) _txtInput.Text = "";
            }
            string msg = "导入完成：新增/更新 " + added + " 条" + (bad > 0 ? "，跳过无效 " + bad + " 条" : "");
            AppendLog(msg);
            _toast(msg, added > 0 ? Theme.Emerald : Theme.Amber);
        }

        void AddSingleAccount()
        {
            if (!CanUpdateStore()) return;
            var acc = new LoginAccount();
            if (DarkDialogs.EditLoginAccount(FindForm(), acc, true))
            {
                var target = EnsureAccount(acc.Email);
                target.Password = acc.Password;
                target.TotpSecret = acc.TotpSecret;
                target.Proxy = acc.Proxy;
                target.Locale = acc.Locale;
                target.Note = acc.Note;
                target.UpdatedAt = NowText();
                if (string.IsNullOrEmpty(target.Message)) target.Message = "手动添加";
                if (!SaveStore()) { ReloadFromStore(); return; }
                RefreshGrid();
                _toast("已添加账号 " + target.Email, Theme.Emerald);
            }
        }

        void EditAccount(LoginAccount acc)
        {
            if (!CanUpdateStore()) return;
            if (_busy) { _toast("任务运行中暂不可编辑", Theme.Amber); return; }
            if (DarkDialogs.EditLoginAccount(FindForm(), acc, false))
            {
                acc.UpdatedAt = NowText();
                if (!SaveStore()) { ReloadFromStore(); return; }
                RefreshGrid();
                _toast("已更新账号配置", Theme.Emerald);
            }
        }

        void DeleteSelected()
        {
            if (!CanUpdateStore()) return;
            if (_busy) { _toast("任务运行中暂不可移入回收站", Theme.Amber); return; }
            var sel = SelectedAccounts();
            if (sel.Count == 0) { _toast("请先选中要移入回收站的行", Theme.Amber); return; }
            if (MessageBox.Show(FindForm(), "将选中的 " + sel.Count + " 个账号移入回收站？\n\n账号将静置，可在回收站还原。若包含当前登录账号，将尝试关闭本地客户端并隔离匹配的登录凭据。", "移入回收站",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            int moved;
            try { moved = _svc.MoveLoginAccountsToTrash(_accounts, sel); }
            catch (Exception)
            {
                RefreshGrid();
                _toast("回收站副本已保存，原列表写入失败，已保留原记录。请检查文件占用和磁盘空间", Theme.Red);
                return;
            }
            RefreshGrid();
            _toast(moved == sel.Count ? ("已将 " + moved + " 个账号移入回收站（可随时还原）")
                : ("移入回收站 " + moved + " / " + sel.Count + "，失败的账号已保留，请检查回收站清单和磁盘空间"),
                moved == sel.Count ? Theme.Emerald : Theme.Amber);
        }

        void CopyLiveTotp(LoginAccount a)
        {
            int rem;
            string code = TotpEngine.GenerateCode(a.TotpSecret, out rem);
            if (string.IsNullOrEmpty(code)) { _toast("该账号没有有效的 2FA 密钥", Theme.Amber); return; }
            try
            {
                Clipboard.SetText(code);
                _toast("已复制 2FA 验证码 " + code + "（剩余 " + rem + " 秒）", Theme.Emerald);
            }
            catch { }
        }

        string ScopeCaptionForMenu()
        {
            if (_checkedEmails.Count > 0) return "作用范围：已勾选 " + _checkedEmails.Count + " 个账号";
            var sel = SelectedAccounts();
            if (sel.Count > 1) return "作用范围：已选中 " + sel.Count + " 行";
            if (sel.Count == 1) return "作用范围：当前高亮 1 个（勾选左侧复选框可批量）";
            return "作用范围：当前列表全部 " + _filtered.Count + " 个账号";
        }

        List<LoginAccount> CopyOrExportTargets(bool fallbackAllWhenNoneMatched, Func<LoginAccount, bool> predicate)
        {
            var list = SelectedAccounts();
            if (list.Count == 0) return new List<LoginAccount>(_filtered);
            if (fallbackAllWhenNoneMatched && _checkedEmails.Count == 0 && _grid.SelectedRows.Count <= 1 && predicate != null && !list.Any(predicate))
            {
                var matched = _filtered.Where(predicate).ToList();
                if (matched.Count > 0) return matched;
            }
            return list;
        }

        void ShowCopyMenu()
        {
            var m = Theme.CreateDarkMenu();
            m.Items.Add(new ToolStripMenuItem(ScopeCaptionForMenu()) { Enabled = false });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("复制纯 AT（每行一条 access_token）", null, delegate { CopyAt(); });
            m.Items.Add("复制新 2FA 素材（仅已换绑：邮箱----密码----新2FA）", null, delegate { CopyReboundLines(); });
            m.Items.Add("复制纯素材（邮箱----密码----最新2FA）", null, delegate { CopyLines(false); });
            m.Items.Add("复制完整素材（邮箱----密码----最新2FA----AT）", null, delegate { CopyLines(true); });
            m.Closed += delegate { BeginInvoke(new Action(delegate { try { m.Dispose(); } catch { } })); };
            m.Show(_btnCopy, new Point(0, _btnCopy.Height + 2));
        }

        void CopyReboundLines()
        {
            var list = CopyOrExportTargets(true, a => !string.IsNullOrEmpty(a.LastRebindAt) || (a.Message ?? "").IndexOf("换绑成功", StringComparison.Ordinal) >= 0);
            int n;
            string content = CodexService.ExportLoginMaterials(list, "mat_rebound", out n).TrimEnd('\r', '\n');
            if (n == 0) { _toast("当前列表中暂无已完成 2FA 换绑的记录", Theme.Amber); return; }
            try { Clipboard.SetText(content); _toast("已复制 " + n + " 条新 2FA 素材", Theme.Emerald); } catch { }
        }

        void CopyLines(bool includeAt)
        {
            var list = CopyOrExportTargets(false, null);
            int n;
            string content = CodexService.ExportLoginMaterials(list, includeAt ? "mat_with_at" : "mat_basic", out n).TrimEnd('\r', '\n');
            if (n == 0) { _toast("没有可复制的素材行", Theme.Amber); return; }
            try { Clipboard.SetText(content); _toast("已复制 " + n + " 行素材", Theme.Emerald); } catch { }
        }

        void CopyAt()
        {
            var list = CopyOrExportTargets(true, a => !string.IsNullOrEmpty(a.AccessToken));
            int n;
            string content = CodexService.ExportLoginMaterials(list, "mat_at_only", out n).TrimEnd('\r', '\n');
            if (n == 0) { _toast("没有已提取的 AT 可复制", Theme.Amber); return; }
            try { Clipboard.SetText(content); _toast("已复制 " + n + " 个纯 AT", Theme.Emerald); } catch { }
        }

        void OpenExportDialog()
        {
            AuthInfo curAuth;
            var snaps = _svc.LoadSnapshots(out curAuth);
            using (var dlg = new ExportDialog(_svc, 1, null, snaps, SelectedAccounts(), _accounts))
            {
                dlg.ShowDialog(FindForm());
            }
        }

        void ShowExportMenu()
        {
            var m = Theme.CreateDarkMenu();
            m.Items.Add(new ToolStripMenuItem(ScopeCaptionForMenu()) { Enabled = false });
            m.Items.Add("打开导出中心（可选全部/勾选 · 全格式预览）…", null, delegate { OpenExportDialog(); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("导出纯 AT（每行一条 access_token .txt）", null, delegate { ExportMaterialFormat("mat_at_only", "txt", "codexpanel_at_"); });
            m.Items.Add("导出 AT：Session JSON（accessToken / authProvider）", null, delegate { ExportMaterialFormat("mat_session_json", "json", "codexpanel_at_session_"); });
            m.Items.Add("导出 AT：Cockpit Tools（扁平 JSON · 仅含 AT 无 RT）", null, delegate { ExportMaterialFormat("mat_cockpit_json", "json", "codexpanel_at_cockpit_"); });
            m.Items.Add("导出 AT：sub2api 标准导入包（sub2api-data v1 · 仅含 AT）", null, delegate { ExportMaterialFormat("mat_sub2api_json", "json", "codexpanel_at_sub2api_"); });
            m.Items.Add("导出 AT：CPA / CLIProxyAPI（JSON · 仅含 AT）", null, delegate { ExportMaterialFormat("mat_cpa_json", "json", "codexpanel_at_cpa_"); });
            m.Items.Add("导出 AT：CPA 格式（JSONL · 仅含 AT）", null, delegate { ExportMaterialFormat("mat_cpa_jsonl", "jsonl", "codexpanel_at_cpa_"); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("导出新 2FA 素材（仅已换绑：邮箱----密码----新2FA）", null, delegate { ExportMaterialFormat("mat_rebound", "txt", "codexpanel_new2fa_"); });
            m.Items.Add("导出纯素材（邮箱----密码----最新2FA）", null, delegate { ExportMaterialFormat("mat_basic", "txt", "codexpanel_accounts_"); });
            m.Items.Add("导出完整素材（邮箱----密码----最新2FA----AT）", null, delegate { ExportMaterialFormat("mat_with_at", "txt", "codexpanel_accounts_at_"); });
            m.Items.Add("导出 Excel CSV 表格（UTF-8 BOM）", null, delegate { ExportMaterialFormat("mat_csv", "csv", "codexpanel_accounts_"); });
            m.Closed += delegate { BeginInvoke(new Action(delegate { try { m.Dispose(); } catch { } })); };
            m.Show(_btnExport, new Point(0, _btnExport.Height + 2));
        }

        void ExportMaterialFormat(string formatKey, string ext, string filePrefix)
        {
            Func<LoginAccount, bool> pred = null;
            if (formatKey == "mat_rebound")
                pred = a => !string.IsNullOrEmpty(a.LastRebindAt) || (a.Message ?? "").IndexOf("换绑成功", StringComparison.Ordinal) >= 0;
            else if (formatKey == "mat_at_only" || formatKey == "mat_session_json" || formatKey == "mat_cockpit_json" || formatKey == "mat_sub2api_json" || formatKey == "mat_cpa_json" || formatKey == "mat_cpa_jsonl")
                pred = a => !string.IsNullOrEmpty(a.AccessToken);

            var list = CopyOrExportTargets(pred != null, pred);
            int n;
            string content = CodexService.ExportLoginMaterials(list, formatKey, out n);
            if (n == 0)
            {
                _toast(formatKey == "mat_rebound" ? "当前列表中暂无已完成 2FA 换绑的记录"
                    : (pred != null ? "当前列表中暂无已提取的 AT" : "没有可导出的账号"), Theme.Amber);
                return;
            }
            string filter = ext == "json" ? "JSON 文件 (*.json)|*.json"
                : (ext == "jsonl" ? "JSON Lines (*.jsonl)|*.jsonl"
                : (ext == "csv" ? "CSV 表格 (*.csv)|*.csv" : "文本文件 (*.txt)|*.txt"));
            using (var sfd = new SaveFileDialog { Filter = filter + "|所有文件 (*.*)|*.*", FileName = filePrefix + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "." + ext })
            {
                if (sfd.ShowDialog(FindForm()) != DialogResult.OK) return;
                try
                {
                    Encoding enc = ext == "csv" ? (Encoding)new UTF8Encoding(true) : new UTF8Encoding(false);
                    File.WriteAllText(sfd.FileName, content, enc);
                    _toast("已导出 " + n + " 条到 " + Path.GetFileName(sfd.FileName), Theme.Emerald);
                }
                catch (Exception ex)
                {
                    _toast("写入导出文件失败：" + ex.Message, Theme.Red);
                }
            }
        }

        List<string> BuildLatestReboundMaterialLines()
        {
            var linesByEmail = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            Action<string> addLine = delegate(string ln)
            {
                if (string.IsNullOrWhiteSpace(ln)) return;
                string clean = ln.Trim();
                int sep = clean.IndexOf("----", StringComparison.Ordinal);
                string key = sep > 0 ? clean.Substring(0, sep).Trim() : clean;
                if (!linesByEmail.ContainsKey(key)) order.Add(key);
                linesByEmail[key] = clean;
            };

            // 1) 从历史留档 twofa_history.log 解析全部已确认（CONFIRMED）的新 2FA 纯素材行（按时间顺序覆盖，保留每个邮箱最新一条）
            try
            {
                if (File.Exists(_svc.HistoryPath))
                {
                    foreach (var raw in File.ReadAllLines(_svc.HistoryPath, Encoding.UTF8))
                    {
                        if (raw.IndexOf("[CONFIRMED]", StringComparison.Ordinal) < 0) continue;
                        int idx = raw.IndexOf("line=", StringComparison.Ordinal);
                        if (idx >= 0) addLine(raw.Substring(idx + 5));
                    }
                }
            }
            catch { }

            // 2) 合并当前列表中已换绑的账号最新密钥
            foreach (var a in _accounts)
            {
                if (IsAccountRebound(a) && !string.IsNullOrEmpty(a.Email) && !string.IsNullOrEmpty(a.TotpSecret))
                    addLine(a.Email + "----" + a.Password + "----" + a.TotpSecret);
            }

            // 3) 优先覆盖本次运行刚换绑成功的结果行
            foreach (var ln in _lastRebindLines) addLine(ln);

            var result = new List<string>();
            // 倒序输出：最新换绑的排在最前面
            for (int i = order.Count - 1; i >= 0; i--)
            {
                string val;
                if (linesByEmail.TryGetValue(order[i], out val)) result.Add(val);
            }
            return result;
        }

        void ShowRebindResultsDialog(IWin32Window owner, List<string> explicitLines)
        {
            var lines = (explicitLines != null && explicitLines.Count > 0) ? explicitLines : BuildLatestReboundMaterialLines();
            if (lines.Count == 0)
            {
                MessageBox.Show(owner ?? FindForm(),
                    "暂无已确认成功的 2FA 换绑结果。\n执行「换绑 2FA」成功后，最新 邮箱----密码----新2FA 素材行会自动汇总在这里。",
                    "换绑结果", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DarkDialogs.ShowTextViewer(owner ?? FindForm(),
                "换绑结果 · 请妥善保存新的 2FA 素材",
                "以下 " + lines.Count + " 个账号的新密钥按最新换绑倒序排列，已按邮箱去重。请确认列表和留档已保存。",
                string.Join("\r\n", lines.ToArray()),
                "rebind_2fa_new_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
        }

        void ShowHistoryMenu(Control anchor)
        {
            var m = Theme.CreateDarkMenu();
            m.Items.Add("2FA 变更历史（twofa_history.log）", null, delegate { ShowHistoryDialog(); });
            m.Items.Add("查看最新 2FA 换绑结果", null, delegate { ShowRebindResultsDialog(FindForm(), null); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("查看改密结果历史（password_history.log）", null, delegate { ShowPasswordHistoryDialog(); });
            m.Closed += delegate { BeginInvoke(new Action(delegate { try { m.Dispose(); } catch { } })); };
            m.Show(anchor, new Point(0, anchor.Height + 2));
        }

        void ShowHistoryDialog()
        {
            string text = File.Exists(_svc.HistoryPath)
                ? File.ReadAllText(_svc.HistoryPath, Encoding.UTF8)
                : "暂无 2FA 变更记录。\n执行「换绑 2FA」时，服务端生成的候选密钥与激活密钥都会实时写入：\n" + _svc.HistoryPath;
            DarkDialogs.ShowTextViewer(FindForm(), "2FA 密钥变更历史留档",
                "文件位置：" + _svc.HistoryPath + "（包含 CANDIDATE / CONFIRMED / PENDING_ACTIVATION，防止异常断电丢密钥）",
                text, "twofa_history_" + DateTime.Now.ToString("yyyyMMdd") + ".txt",
                "查看换绑结果", delegate(Form ownerForm) { ShowRebindResultsDialog(ownerForm, null); });
        }

        void ShowPasswordHistoryDialog()
        {
            var latestByEmail = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            if (File.Exists(_svc.PasswordHistoryPath))
            {
                try
                {
                    foreach (var raw in File.ReadAllLines(_svc.PasswordHistoryPath, Encoding.UTF8))
                    {
                        if (raw.IndexOf("[CONFIRMED]", StringComparison.Ordinal) < 0) continue;
                        int idx = raw.IndexOf("line=", StringComparison.Ordinal);
                        if (idx < 0) continue;
                        string ln = raw.Substring(idx + 5).Trim();
                        if (ln.Length == 0) continue;
                        int sep = ln.IndexOf("----", StringComparison.Ordinal);
                        string em = sep > 0 ? ln.Substring(0, sep).Trim() : ln;
                        if (!latestByEmail.ContainsKey(em)) order.Add(em);
                        latestByEmail[em] = ln;
                    }
                }
                catch { }
            }
            var merged = new List<string>();
            for (int i = order.Count - 1; i >= 0; i--)
            {
                string val;
                if (latestByEmail.TryGetValue(order[i], out val)) merged.Add(val);
            }
            string text = merged.Count > 0
                ? string.Join("\r\n", merged.ToArray())
                : "暂无已确认成功的改密历史记录。\n执行「修改密码」并通过新密码重登验证后，最新 邮箱----新密码----2FA 会自动留档至：\n" + _svc.PasswordHistoryPath;
            DarkDialogs.ShowTextViewer(FindForm(), "改密结果历史 · 请妥善保存最新密码",
                "共 " + merged.Count + " 个已确认改密账号（按最新倒序去重，文件位置：" + _svc.PasswordHistoryPath + "）：",
                text, "password_history_" + DateTime.Now.ToString("yyyyMMdd") + ".txt");
        }

        // ────────────────────────────── 执行助手（提取 AT / 导入切号 / 换绑 2FA） ──────────────────────────────

        string SelectedExecBrowserKind()
        {
            if (_cmbExecMode == null) return "edge";
            if (_cmbExecMode.SelectedIndex == 1) return "chrome";
            if (_cmbExecMode.SelectedIndex == 2) return "protocol";
            return "edge";
        }

        string ResolveOp(string baseOp)
        {
            string mode = SelectedExecBrowserKind();
            if (mode == "protocol") return baseOp;
            if (baseOp == "extract_at") return "extract_at_browser";
            if (baseOp == "codex_oauth_login") return "codex_oauth_browser";
            if (baseOp == "rebind_2fa") return "rebind_2fa_browser";
            if (baseOp == "recover_2fa") return "recover_2fa_browser";
            return baseOp;
        }

        void UpdateExecModeHint()
        {
            string mode = SelectedExecBrowserKind();
            if (_cmbExecMode != null)
                _cmbExecMode.AccentColor = mode == "protocol" ? Theme.Sky : Theme.Emerald;
            if (_lblProxyStatus == null) return;
            _lblProxyStatus.ForeColor = Theme.TextMuted;
            if (mode == "protocol")
                _lblProxyStatus.Text = "协议通道：无界面高速并发（可调并发/熔断）· 共用会话策略与三段 180s 窗口校验";
            else
                _lblProxyStatus.Text = "模拟人工（串行）：逐号拉起独立 " + (mode == "chrome" ? "Chrome" : "Edge") + " 无痕窗执行，遇验证暂停（改密遇验证跳过）";
        }

        void RunOp(string op, List<LoginAccount> targets)
        {
            if (!CanUpdateStore()) return;
            if (_busy) return;
            PersistOptions();

            if (targets == null || targets.Count == 0)
            {
                if (_filtered.Count == 0) { _toast("列表为空：先粘贴账号并点「导入列表」", Theme.Amber); return; }
                if (MessageBox.Show(FindForm(), "未选中具体行。是否对当前列表全部 " + _filtered.Count + " 个账号执行？",
                        "批量执行确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                targets = new List<LoginAccount>(_filtered);
            }

            var usable = targets.Where(a => !string.IsNullOrEmpty(a.Email) && !string.IsNullOrEmpty(a.Password) && !string.IsNullOrEmpty(a.TotpSecret)).ToList();
            if (usable.Count == 0) { _toast("没有可执行的账号（需完整邮箱 + 密码 + 2FA）", Theme.Amber); return; }

            bool isRebind = op == "rebind_2fa" || op == "rebind_2fa_browser";
            bool isRecover = op == "recover_2fa" || op == "recover_2fa_browser";
            bool isChangePwd = op == "change_password_browser";
            bool isBrowserOp = op == "extract_at_browser" || op == "codex_oauth_browser" || op == "rebind_2fa_browser" || op == "recover_2fa_browser" || isChangePwd;
            string browserKind = SelectedExecBrowserKind() == "chrome" ? "chrome" : "edge";
            string browserLabel = browserKind == "chrome" ? "Chrome 无痕" : "Edge 无痕";

            if (isRebind)
            {
                bool keepMode = _cmbLogoutMode.SelectedIndex == 1;
                string method = isBrowserOp
                    ? browserLabel + "浏览器自动登录 → 校验当前 2FA → 绑定新 2FA → 激活校验"
                    : "协议登录 → 校验当前 2FA → 绑定新 2FA → 激活校验";
                string sessionText = keepMode ? "保留当前会话，踢出其他在线设备" : "全设备登出";
                string warn = "方式：" + method + "\r\n\r\n会话：" + sessionText + "\r\n\r\n注意：新账号一次性修改密码 + 2FA 容易触发风控。";
                if (!DarkDialogs.ConfirmAction(FindForm(), "确认换绑 2FA", "准备换绑 " + usable.Count + " 个账号的 2FA",
                        isBrowserOp ? browserLabel + "模拟人工 · 固定串行" : "协议通道 · 无界面",
                        warn, "开始换绑", ButtonVariant.Amber, true))
                    return;
            }
            else if (isChangePwd)
            {
                string warn = "方式：" + browserLabel + "浏览器自动登录 → 当前密码 + TOTP 重验 → 设置新密码 → 新密码重登验证\r\n\r\n" +
                              "2FA 保持不变；成功后更新本地密码，关联切号存档标记「需要重新授权」。\r\n" +
                              "遇人机 / 邮箱 / 手机验证将跳过该账号。\r\n\r\n" +
                              "注意：新账号一次性修改密码 + 2FA 容易触发风控。";
                if (!DarkDialogs.ConfirmAction(FindForm(), "确认修改密码", "准备修改 " + usable.Count + " 个账号的登录密码",
                        browserLabel + " · 固定串行", warn, "开始改密", ButtonVariant.Amber, true))
                    return;
            }
            else if (isRecover)
            {
                string method = isBrowserOp
                    ? browserLabel + "浏览器自动登录 → 优先核验现有 2FA → 待激活时补绑定并激活"
                    : "协议登录 → 优先核验现有 2FA → 待激活时补绑定并激活";
                if (!DarkDialogs.ConfirmAction(FindForm(), "核验 / 补激活 2FA", "准备核验 " + usable.Count + " 个账号的 2FA",
                        isBrowserOp ? browserLabel + " · 固定串行" : "协议通道 · 无界面",
                        "方式：" + method, "开始核验", ButtonVariant.Primary, false))
                    return;
            }

            _lastRebindLines.Clear();
            _lastPwdLines.Clear();
            _pendingNewPasswords.Clear();
            _unknownPwdEmail = "";
            _confirmedThisRun.Clear();
            _runOldSecrets.Clear();
            _runSeqCounter = 0;
            _hasRunOrdering = true;
            foreach (var a in _accounts)
            {
                a.LiveStage = "";
                a.RunState = 0;
                a.RunStartSeq = 0;
                a.RunFinishSeq = 0;
            }
            foreach (var a in usable)
            {
                _runOldSecrets[a.Email] = a.TotpSecret ?? "";
                a.RunState = 1;
                a.LiveStage = "排队中";
            }

            var accountsPayload = new List<Dictionary<string, object>>();
            foreach (var a in usable)
            {
                var item = new Dictionary<string, object>();
                item["email"] = a.Email;
                item["password"] = a.Password;
                item["totp_secret"] = a.TotpSecret;
                if (!string.IsNullOrEmpty(a.Proxy)) item["proxy"] = a.Proxy;
                if (!string.IsNullOrEmpty(a.Locale)) item["locale"] = a.Locale;
                if (isChangePwd)
                {
                    string np = CodexService.GenerateStrongPassword(20, 24);
                    while (np == a.Password) np = CodexService.GenerateStrongPassword(20, 24);
                    _pendingNewPasswords[a.Email] = np;
                    item["new_password"] = np;
                }
                if (string.Equals(op, "codex_oauth_login", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(op, "codex_oauth_browser", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(a.Plan)) item["plan"] = a.Plan;
                    if (!string.IsNullOrEmpty(a.AccessToken)) item["access_token"] = a.AccessToken;
                }
                accountsPayload.Add(item);
            }

            bool keep = _cmbLogoutMode.SelectedIndex == 1;
            var options = new Dictionary<string, object>();
            options["clear_chats"] = _chkClearChats.Checked;
            options["logout_all"] = !keep;
            options["keep_session"] = keep;
            options["require_plus"] = false;
            options["human_timeout"] = 180;
            string localeSel = _cmbLocale.SelectedIndex <= 0 ? "auto" : (_cmbLocale.SelectedText ?? "auto");
            options["locale"] = localeSel;
            options["delay_min"] = _svc.Settings.DelayMinSeconds;
            options["delay_max"] = _svc.Settings.DelayMaxSeconds;
            options["timeout"] = _svc.Settings.RequestTimeoutSeconds;
            options["circuit_breaker_limit"] = _svc.Settings.CircuitBreakerLimit;
            options["workers"] = isBrowserOp ? 1 : _numWorkers.Value;
            if (isBrowserOp) options["browser"] = browserKind;
            var pool = GetProxyPool();
            if (pool.Count > 0) options["proxy_pool"] = pool;

            var req = new Dictionary<string, object>();
            req["op"] = op;
            req["accounts"] = accountsPayload;
            req["proxy"] = _svc.Settings.DefaultProxy;
            req["use_system_proxy"] = _svc.Settings.UseSystemProxy;
            req["options"] = options;

            string payload = _svc.SerializeJson(req);
            _doneCount = 0; _okCount = 0; _totalCount = usable.Count;
            _progress.SetProgress(0, _totalCount, "准备执行（0 / " + _totalCount + "）…", false);
            string opName = op == "extract_at" ? "协议提取 AT"
                : (op == "extract_at_browser" ? (browserLabel + "提取 AT")
                : (op == "codex_oauth_browser" ? (browserLabel + "自动填表 OAuth 导入")
                : (op == "codex_oauth_login" ? "协议 OAuth 导入切号存档"
                : (op == "rebind_2fa_browser" ? (browserLabel + "换绑 2FA")
                : (op == "change_password_browser" ? (browserLabel + "修改密码")
                : (op == "recover_2fa_browser" ? (browserLabel + "核验/补激活 2FA")
                : (op == "recover_2fa" ? "协议核验/补激活 2FA" : "协议换绑 2FA")))))));
            AppendLog("开始" + opName + "：" + usable.Count + " 个账号 · 指纹=" +
                      (_cmbLocale.SelectedIndex <= 0 ? "自动（跟代理）" : _cmbLocale.SelectedText) + " · 间隔=" +
                      _svc.Settings.DelayMinSeconds + "~" + _svc.Settings.DelayMaxSeconds + "s · 熔断=" + _svc.Settings.CircuitBreakerLimit);
            SetBusy(true);
            RefreshGrid();

            var t = new Thread(delegate() { RunHelperWorker(op, payload); }) { IsBackground = true };
            t.Start();
        }

        public void StopHelper()
        {
            Process p;
            lock (_lock) { p = _proc; }
            if (p != null)
            {
                CodexService.KillProcessTree(p);
                AppendLog("已请求中止协议助手进程树");
            }
        }

        void RunHelperWorker(string op, string payload)
        {
            try
            {
                string script = _svc.FindHelperScript();
                if (script == null)
                {
                    AppendLog("找不到 helper\\codexpanel_helper.py：请确保 helper 目录在程序同级目录");
                    return;
                }
                string err;
                var proc = _svc.StartPythonHelper(script, out err);
                if (proc == null)
                {
                    AppendLog("启动 Python 失败（需 Python 3.10+ 与 curl_cffi、pyotp）：" + err);
                    return;
                }
                lock (_lock) { _proc = proc; _stderr.Length = 0; }
                using (proc)
                {
                    proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) { lock (_lock) { _stderr.AppendLine(e.Data); } }
                    };
                    proc.BeginErrorReadLine();

                    try
                    {
                        byte[] bytes = new UTF8Encoding(false).GetBytes(payload);
                        proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                        proc.StandardInput.BaseStream.Flush();
                        proc.StandardInput.Close();
                    }
                    catch (Exception ex) { AppendLog("写入请求失败：" + ex.Message); }

                    string line;
                    while ((line = proc.StandardOutput.ReadLine()) != null)
                    {
                        if (line.Trim().Length == 0) continue;
                        HandleEvent(line);
                    }
                    proc.WaitForExit();
                    string errText;
                    lock (_lock) { errText = _stderr.ToString().Trim(); }
                    if (errText.Length > 0) AppendLog("stderr: " + Trunc(errText, 1200));
                    if (proc.ExitCode != 0) AppendLog("协议助手退出码 " + proc.ExitCode);
                }
            }
            catch (Exception ex) { AppendLog("执行异常：" + ex.Message); }
            finally
            {
                lock (_lock) { _proc = null; }
                Ui(delegate
                {
                    foreach (var a in _accounts)
                    {
                        a.LiveStage = "";
                        if (a.RunState == 1 || a.RunState == 2) a.RunState = 0;
                    }
                    SetBusy(false);
                    RefreshGrid();
                    if ((op == "rebind_2fa" || op == "rebind_2fa_browser" || op == "recover_2fa" || op == "recover_2fa_browser") && _lastRebindLines.Count > 0)
                    {
                        ShowRebindResultsDialog(FindForm(), _lastRebindLines);
                    }
                    else if (op == "change_password_browser")
                    {
                        _pendingNewPasswords.Clear();
                        if (_lastPwdLines.Count > 0)
                        {
                            DarkDialogs.ShowTextViewer(FindForm(),
                                "改密结果 · 请妥善保存最新账号密码",
                                "以下 " + _lastPwdLines.Count + " 个账号的新密码已通过重登验证，2FA 保持不变。请确认本地列表已保存。",
                                string.Join("\r\n", _lastPwdLines.ToArray()),
                                "changed_passwords_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
                        }
                        if (!string.IsNullOrEmpty(_unknownPwdEmail))
                        {
                            MessageBox.Show(FindForm(),
                                "账号 " + _unknownPwdEmail + " 改密后新旧密码状态无法确认（password_state_unknown），已立即停止后续批量并保留本地原密码，请手动登录核实。",
                                "改密状态需人工核实", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        }
                    }
                });
            }
        }

        void HandleEvent(string line)
        {
            Dictionary<string, object> d;
            try { d = _svc.DeserializeDict(line); }
            catch { AppendLog("非 JSON 输出：" + Trunc(line, 180)); return; }
            if (d == null) return;
            string type = CodexService.Str(d, "type") ?? "";

            if (type == "log") { AppendLog("  " + (CodexService.Str(d, "email") ?? "") + " · " + (CodexService.Str(d, "message") ?? "")); return; }
            if (type == "fatal") { AppendLog("错误：" + (CodexService.Str(d, "error") ?? "")); return; }
            if (type == "start") { AppendLog("协议助手已启动，共 " + CodexService.IntVal(d, "total", 0) + " 个账号"); return; }
            if (type == "done")
            {
                int ok = CodexService.IntVal(d, "ok_count", 0);
                int tot = CodexService.IntVal(d, "total", _totalCount);
                Ui(delegate
                {
                    _progress.SetProgress(tot, Math.Max(1, tot), "执行结束 · 成功 " + ok + " / " + tot, ok < tot);
                });
                AppendLog("任务完成：成功 " + ok + " / " + tot);
                return;
            }
            if (type == "circuit_break")
            {
                string reason = CodexService.Str(d, "reason") ?? "触发防风控熔断";
                int rem = CodexService.IntVal(d, "remaining", 0);
                Ui(delegate
                {
                    _progress.SetProgress(_doneCount, Math.Max(1, _totalCount), "⚡ 防风控熔断已触发 · 保护剩余 " + rem + " 个账号", true);
                    _toast("防风控熔断触发：已保护剩余 " + rem + " 个账号", Theme.Amber);
                });
                AppendLog("⚡ [防风控熔断] " + reason + "（已跳过剩余 " + rem + " 个账号）");
                return;
            }
            if (type == "progress" || type == "stage")
            {
                string em = CodexService.Str(d, "email") ?? "";
                string stage = CodexService.Str(d, "stage") ?? "";
                Ui(delegate
                {
                    var a = _accounts.FirstOrDefault(x => string.Equals(x.Email, em, StringComparison.OrdinalIgnoreCase));
                    if (a != null)
                    {
                        bool becameActive = a.RunState != 2;
                        a.LiveStage = stage;
                        if (becameActive)
                        {
                            a.RunState = 2;
                            a.RunStartSeq = ++_runSeqCounter;
                            RefreshGridInternal(false);
                        }
                        else
                        {
                            UpdateLiveStageInGrid(a);
                        }
                    }
                    _progress.SetProgress(_doneCount, Math.Max(1, _totalCount),
                        "处理中 (" + Math.Min(_totalCount, _doneCount + 1) + "/" + _totalCount + ") · " + PrivacyHelper.MaskEmail(em, _svc.Settings.PrivacyMode) + " · " + stage, false);
                });
                return;
            }
            if (type == "enrolled")
            {
                string em = CodexService.Str(d, "email") ?? "";
                string sec = CodexService.Str(d, "new_totp_secret") ?? "";
                Ui(delegate { OnEnrolled(em, sec); });
                return;
            }
            if (type == "activated")
            {
                string em = CodexService.Str(d, "email") ?? "";
                string sec = CodexService.Str(d, "new_totp_secret") ?? "";
                Ui(delegate { OnActivated(em, sec); });
                return;
            }
            if (type == "result")
            {
                Ui(delegate { OnResult(d); });
            }
        }

        string OldSecretOf(string email)
        {
            string old;
            return _runOldSecrets.TryGetValue(email ?? "", out old) ? (old ?? "") : "";
        }

        void OnEnrolled(string email, string secret)
        {
            if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(secret)) return;
            var a = EnsureAccount(email);
            a.TotpSecret = TotpEngine.NormalizeSecret(secret);
            a.Message = "新 2FA 已生成，待激活确认";
            a.UpdatedAt = NowText();
            bool saved = SaveStore();
            AppendHistory("CANDIDATE", a, OldSecretOf(email), a.TotpSecret);
            if (saved) AppendLog("  " + email + " · 新 2FA 候选密钥已保存到账号列表");
            RefreshGrid();
        }

        void OnActivated(string email, string secret)
        {
            if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(secret)) return;
            var a = EnsureAccount(email);
            a.TotpSecret = TotpEngine.NormalizeSecret(secret);
            a.LastRebindAt = NowText();
            a.Message = "2FA 换绑成功";
            a.UpdatedAt = NowText();
            SaveStore();
            if (!_confirmedThisRun.Contains(email))
            {
                AppendHistory("CONFIRMED", a, OldSecretOf(email), a.TotpSecret);
                _confirmedThisRun.Add(email);
            }
            AppendLog("  " + email + " · 新 2FA 已激活并确认");
            RefreshGrid();
        }

        void OnResult(Dictionary<string, object> d)
        {
            string email = CodexService.Str(d, "email") ?? "";
            if (string.IsNullOrEmpty(email)) return;
            string op = CodexService.Str(d, "op") ?? "";
            bool ok = CodexService.BoolVal(d, "ok", false);
            var a = EnsureAccount(email);
            a.LiveStage = "";
            a.RunState = 3;
            a.RunFinishSeq = ++_runSeqCounter;
            _doneCount++;
            if (ok) _okCount++;

            if (op == "extract_at" || op == "extract_at_browser")
            {
                if (ok)
                {
                    a.AccessToken = CodexService.Str(d, "access_token") ?? "";
                    a.SessionToken = CodexService.Str(d, "session_token") ?? "";
                    string plan = CodexService.Str(d, "plan") ?? "";
                    if (plan.Length > 0) a.Plan = plan;
                    string exp = CodexService.Str(d, "expires") ?? "";
                    a.AtExpires = exp.Length > 0 ? exp : JwtExpiry(a.AccessToken);
                    a.Message = a.AccessToken.Length > 0 ? "AT 已提取" : "未拿到 AT";
                }
                else a.Message = "提取失败：" + Trunc(CodexService.Str(d, "error") ?? "", 180);
            }
            else if (op == "codex_oauth_login" || op == "codex_oauth_browser")
            {
                if (ok)
                {
                    string at = CodexService.Str(d, "access_token") ?? "";
                    string idt = CodexService.Str(d, "id_token") ?? "";
                    string rt = CodexService.Str(d, "refresh_token") ?? "";
                    string aid = CodexService.Str(d, "account_id") ?? "";
                    string plan = CodexService.Str(d, "plan") ?? "";
                    if (CodexService.BoolVal(d, "pool_only", false))
                    {
                        a.AccessToken = at;
                        if (plan.Length > 0) a.Plan = plan;
                        a.AtExpires = JwtExpiry(at);
                        string fl0, fa0, serr0;
                        if (_svc.SaveImportedTokens("", "", at, "", aid, email, plan, false, out fl0, out fa0, out serr0))
                        {
                            string tail0 = CodexService.BoolVal(d, "reused_at", false) ? "" : "；OAuth 需要邮箱/手机验证";
                            a.Message = "已加入号池「" + fl0 + "」（仅 AT，不可切换 Codex" + tail0 + "）";
                            if (_notifyCountChanged != null) _notifyCountChanged();
                        }
                        else if (string.Equals(serr0, "duplicate", StringComparison.OrdinalIgnoreCase))
                        {
                            a.Message = "号池已有该账号（保留现有存档；仅 AT，不可切换 Codex）";
                        }
                        else
                        {
                            a.Message = "加入号池失败：" + serr0;
                        }
                    }
                    else
                    {
                    a.AccessToken = at;
                    if (plan.Length > 0) a.Plan = plan;
                    a.AtExpires = JwtExpiry(at);

                    string fl, fa, serr;
                    if (_svc.SaveImportedTokens("", idt, at, rt, aid, email, plan, true, out fl, out fa, out serr))
                    {
                        double? u5 = d.ContainsKey("five_hour_used") && d["five_hour_used"] != null ? (double?)CodexService.Num(d["five_hour_used"]) : null;
                        double? uw = d.ContainsKey("weekly_used") && d["weekly_used"] != null ? (double?)CodexService.Num(d["weekly_used"]) : null;
                        _svc.UpdateQuotaAndStatus(_svc.GetMetaKeyForLabel(fl), u5, CodexService.Str(d, "five_hour_resets_at") ?? "",
                            uw, CodexService.Str(d, "weekly_resets_at") ?? "",
                            CodexService.Str(d, "subscription_until") ?? "",
                            CodexService.Str(d, "auth_status") ?? "ok",
                            CodexService.Str(d, "auth_detail") ?? "");
                        a.Message = "已转存切号存档「" + fl + "」";
                        if (_notifyCountChanged != null) _notifyCountChanged();
                    }
                    else a.Message = "保存切号存档失败：" + serr;
                    }
                }
                else
                {
                    string oauthErr = CodexService.Str(d, "error") ?? "";
                    string oauthCode = CodexService.Str(d, "error_code") ?? "";
                    string fbAt = CodexService.Str(d, "fallback_access_token") ?? "";
                    if (!string.IsNullOrEmpty(fbAt))
                    {
                        a.AccessToken = fbAt;
                        a.SessionToken = CodexService.Str(d, "fallback_session_token") ?? "";
                        a.AtExpires = JwtExpiry(fbAt);
                        string fbPlan = CodexService.Str(d, "plan") ?? "";
                        if (fbPlan.Length > 0) a.Plan = fbPlan;
                    }
                    string note = "";
                    bool isFree = string.Equals((a.Plan ?? "").Trim(), "free", StringComparison.OrdinalIgnoreCase);
                    if (isFree)
                    {
                        if (!string.IsNullOrEmpty(a.AccessToken))
                        {
                            string fl, fa, serr;
                            if (_svc.SaveImportedTokens("", "", a.AccessToken, "", "", a.Email, a.Plan, false, out fl, out fa, out serr))
                            {
                                note = "；已用已提取的 AT 加入号池「" + fl + "」（仅 AT，不可切换 Codex）";
                                if (_notifyCountChanged != null) _notifyCountChanged();
                            }
                            else if (string.Equals(serr, "duplicate", StringComparison.OrdinalIgnoreCase))
                            {
                                note = "；该账号已在号池中（保留现有存档）";
                            }
                            else
                            {
                                note = "；AT 加入号池失败：" + Trunc(serr, 80);
                            }
                        }
                        else
                        {
                            note = "；该账号是 Free，当前没有已提取的 AT，请先点「提取 AT」后再建立仅 AT 号池记录";
                        }
                    }
                    a.Message = "OAuth 导入失败：" + Trunc(oauthErr, 160) + note;
                }
            }
            else if (op == "rebind_2fa" || op == "rebind_2fa_browser")
            {
                string sec = CodexService.Str(d, "new_totp_secret") ?? "";
                bool rebindOk = CodexService.BoolVal(d, "rebind_ok", false);
                bool cleared = CodexService.BoolVal(d, "session_cleared", false);
                bool factorClearedNoSecret = CodexService.BoolVal(d, "factor_cleared_no_secret", false);
                int otherRevoked = CodexService.IntVal(d, "other_devices_revoked", 0);
                int otherTotal = CodexService.IntVal(d, "other_devices_total", 0);
                bool hasRevokeSup = d.ContainsKey("other_revoke_supported") && d["other_revoke_supported"] != null;
                bool revokeSup = hasRevokeSup && CodexService.BoolVal(d, "other_revoke_supported", false);

                if (!factorClearedNoSecret && sec.Length > 0)
                {
                    a.TotpSecret = sec;
                    string newLine = CodexService.Str(d, "line") ?? "";
                    if (newLine.Length > 0 && !_lastRebindLines.Contains(newLine)) _lastRebindLines.Add(newLine);
                }
                if (cleared)
                {
                    a.AccessToken = ""; a.SessionToken = ""; a.AtExpires = "";
                }
                else
                {
                    string at = CodexService.Str(d, "access_token") ?? "";
                    if (at.Length > 0)
                    {
                        a.AccessToken = at;
                        a.SessionToken = CodexService.Str(d, "session_token") ?? "";
                        string plan = CodexService.Str(d, "plan") ?? "";
                        if (plan.Length > 0) a.Plan = plan;
                        a.AtExpires = JwtExpiry(at);
                    }
                }
                if (rebindOk)
                {
                    a.LastRebindAt = NowText();
                    if (cleared)
                        a.Message = "2FA 换绑成功（全设备已登出）";
                    else if (otherRevoked > 0)
                        a.Message = "2FA 换绑成功（保留当前会话，已踢其他设备 " + otherRevoked + " 台）";
                    else if (otherTotal > 0 && hasRevokeSup && !revokeSup)
                        a.Message = "2FA 换绑成功（保留当前会话；官网单台踢出接口受限）";
                    else
                        a.Message = "2FA 换绑成功（已保留当前会话并写入 AT）";
                    if (sec.Length > 0 && !_confirmedThisRun.Contains(email))
                    {
                        AppendHistory("CONFIRMED", a, OldSecretOf(email), sec);
                        _confirmedThisRun.Add(email);
                    }
                }
                else if (factorClearedNoSecret)
                {
                    // P0: 旧因子已删但注册新密钥失败 -> 保留本地旧密钥备份，绝不覆盖，明确告警
                    a.Message = "⚠ 旧 2FA 已移除但新密钥注册失败（账号可能暂时无可用 2FA，旧密钥已保留；可右键「核验/补激活 2FA」恢复）";
                }
                else if (sec.Length > 0)
                {
                    a.Message = "新 2FA 待确认激活（可右键补激活）：" + Trunc(CodexService.Str(d, "error") ?? "", 120);
                    if (!_confirmedThisRun.Contains(email))
                    {
                        AppendHistory("PENDING_ACTIVATION", a, OldSecretOf(email), sec);
                        _confirmedThisRun.Add(email);
                    }
                }
                else a.Message = "换绑失败：" + Trunc(CodexService.Str(d, "error") ?? "", 180);
            }
            else if (op == "change_password_browser")
            {
                string errCode = CodexService.Str(d, "error_code") ?? "";
                string errMsg = CodexService.Str(d, "error") ?? "";
                string pendingPwd = "";
                _pendingNewPasswords.TryGetValue(email, out pendingPwd);
                _pendingNewPasswords.Remove(email);

                if (ok && !string.IsNullOrEmpty(pendingPwd))
                {
                    a.Password = pendingPwd;
                    a.PasswordChangedAt = NowText();
                    string at = CodexService.Str(d, "access_token") ?? "";
                    if (at.Length > 0)
                    {
                        a.AccessToken = at;
                        a.SessionToken = CodexService.Str(d, "session_token") ?? "";
                        a.AtExpires = JwtExpiry(at);
                    }
                    else
                    {
                        a.AccessToken = "";
                        a.SessionToken = "";
                        a.AtExpires = "";
                    }
                    string plan = CodexService.Str(d, "plan") ?? "";
                    if (plan.Length > 0) a.Plan = plan;
                    int markedSnaps = _svc.MarkSnapshotsNeedReauthByEmail(a.Email, "密码已修改，需要重新授权");
                    if (markedSnaps > 0 && _notifyCountChanged != null) _notifyCountChanged();
                    AppendPasswordHistory(a);
                    a.Message = markedSnaps > 0
                        ? ("密码已修改（已重登验证；" + markedSnaps + " 个切号存档已标需重授权）")
                        : "密码已修改（已重登验证）";
                    string lineOut = a.Email + "----" + a.Password + "----" + (a.TotpSecret ?? "");
                    if (!_lastPwdLines.Contains(lineOut)) _lastPwdLines.Add(lineOut);
                }
                else
                {
                    if (errCode == "password_state_unknown")
                    {
                        _unknownPwdEmail = email;
                        a.Message = "⚠ 密码状态不明（password_state_unknown，已停批并保留旧密码）";
                    }
                    else if (errCode == "verification_required")
                        a.Message = "改密跳过：触发人机/邮箱/手机验证（不暂停）";
                    else if (errCode == "sensitive_action_cooldown")
                        a.Message = "改密受限：24 小时安全冷却期";
                    else if (errCode == "password_unchanged")
                        a.Message = "改密未生效（旧密码仍有效，已保留原密码）";
                    else
                        a.Message = "改密失败：" + Trunc(errMsg, 160);
                }
            }
            else if (op == "recover_2fa" || op == "recover_2fa_browser")
            {
                string sec = CodexService.Str(d, "new_totp_secret") ?? "";
                string st = CodexService.Str(d, "recover_status") ?? CodexService.Str(d, "status") ?? "";
                if (ok)
                {
                    if (st == "already_active")
                    {
                        a.Message = "2FA 核验正常（服务端已有活跃因子）";
                    }
                    else
                    {
                        if (sec.Length > 0)
                        {
                            a.TotpSecret = sec;
                            string newLine = CodexService.Str(d, "line") ?? "";
                            if (newLine.Length > 0 && !_lastRebindLines.Contains(newLine)) _lastRebindLines.Add(newLine);
                            if (!_confirmedThisRun.Contains(email))
                            {
                                AppendHistory("CONFIRMED", a, OldSecretOf(email), sec);
                                _confirmedThisRun.Add(email);
                            }
                        }
                        a.LastRebindAt = NowText();
                        a.Message = "2FA 补激活成功";
                    }
                }
                else
                {
                    a.Message = "2FA 核验/补激活失败：" + Trunc(CodexService.Str(d, "error") ?? "", 160);
                }
            }

            a.UpdatedAt = NowText();
            SaveStore();
            AppendLog((ok ? "OK   " : "FAIL ") + email + " · " + a.Message);
            _progress.SetProgress(_doneCount, Math.Max(1, _totalCount),
                "已完成 " + _doneCount + " / " + _totalCount + " · 成功 " + _okCount, _doneCount > _okCount);
            RefreshGridInternal(false);
        }

        string JwtExpiry(string token)
        {
            var p = _svc.JwtPayload(token);
            if (p == null || !p.ContainsKey("exp") || p["exp"] == null) return "";
            try { return DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(p["exp"], CultureInfo.InvariantCulture)).LocalDateTime.ToString("yyyy-MM-dd HH:mm"); }
            catch { return ""; }
        }

        void SetBusy(bool busy)
        {
            _busy = busy;
            _btnImport.Enabled = !busy;
            _btnExtract.Enabled = !busy;
            if (_btnToCodex != null) _btnToCodex.Enabled = !busy;
            _btnRebind.Enabled = !busy;
            if (_btnChangePwd != null) _btnChangePwd.Enabled = !busy;
            _btnDelete.Enabled = !busy;
            _btnStop.Enabled = busy;
            _btnStop.Visible = busy;
        }

        void Ui(Action act)
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) BeginInvoke(act);
                else act();
            }
            catch { }
        }

        void AppendLog(string msg)
        {
            Ui(delegate
            {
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

        bool SaveLogToFile(string path)
        {
            try
            {
                File.WriteAllText(path, _txtLog.Text ?? "", new UTF8Encoding(true));
                return true;
            }
            catch { return false; }
        }

        void ExportLog()
        {
            try
            {
                if (_txtLog == null || string.IsNullOrEmpty(_txtLog.Text))
                {
                    _toast("当前没有日志可导出", Theme.Amber);
                    return;
                }
                using (var dlg = new SaveFileDialog())
                {
                    dlg.Title = "导出日志";
                    dlg.Filter = "文本文件 (*.txt)|*.txt";
                    dlg.FileName = "CodexPanel日志_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt";
                    dlg.DefaultExt = "txt";
                    dlg.AddExtension = true;
                    dlg.OverwritePrompt = true;
                    string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    if (!string.IsNullOrEmpty(desk) && Directory.Exists(desk)) dlg.InitialDirectory = desk;
                    if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
                    if (!SaveLogToFile(dlg.FileName))
                    {
                        MessageBox.Show(FindForm(), "写入日志文件失败：\r\n" + dlg.FileName, "导出日志", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }
                    _toast("日志已导出：" + dlg.FileName, Theme.Emerald);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(FindForm(), "导出日志失败：" + ex.Message, "导出日志", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        static string NowText() { return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"); }
        static string Trunc(string s, int n) { return s == null ? "" : (s.Length <= n ? s : s.Substring(0, n) + "…"); }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _totpTimer != null)
            {
                _totpTimer.Dispose();
                _totpTimer = null;
            }
            base.Dispose(disposing);
        }
    }
}
