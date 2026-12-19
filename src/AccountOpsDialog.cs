// AccountOpsDialog.cs —— 账号测智（🦩 鹈鹕骑车 2D 动画 HTML/SVG / 🧠 逻辑推理盲测 / ✏️ 自定义题 / ⚡ 无损 PoW）与 唤醒账号工作台
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CodexPanel
{
    internal sealed class IntelResultRecord
    {
        public string Label = "";
        public string Email = "";
        public string Plan = "";
        public string TestMode = "";
        public string Verdict = "idle";
        public string VerdictLabel = "待检测";
        public string PowLabel = "—";
        public string Model = "";
        public string ModelsPreview = "";
        public string Reply = "";
        public string SvgCode = "";
        public int SvgElements;
        public string SvgGradeLabel = "";
        public int InputTokens;
        public int OutputTokens;
        public int ReasoningTokens;
        public int LatencyMs;
        public string Detail = "";
        public bool Ok;
        public bool? LogicPassed;
        public string LogicAnswer = "";
        public string RunningStage = "";
    }

    internal sealed class AccountOpsDialog : Form
    {
        readonly CodexService _svc;
        readonly string _kind; // "intel" | "wake"
        readonly List<AccountSnapshot> _targets;
        readonly List<CodexModelSpec> _catalog;
        readonly Action _onAccountsUpdated;
        readonly Dictionary<string, AccountSnapshot> _byLabel = new Dictionary<string, AccountSnapshot>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, int> _rowByLabel = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, IntelResultRecord> _records = new Dictionary<string, IntelResultRecord>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _checkedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly object _lock = new object();

        DarkDropdown _cmbMode;
        DarkDropdown _cmbModel;
        DarkDropdown _cmbEffort;
        DarkStepper _numConcurrency;
        ModernInputBox _txtProxy;
        ModernInputBox _txtCustomPrompt;
        DarkStepper _numDelay;
        ModernButton _btnStart;
        ModernButton _btnStop;
        ModernButton _btnHistory;
        ModernButton _btnGallery;
        ModernButton _btnPlayAnim;
        ModernButton _btnAddTag;
        StatusPill _hdrBadge;
        StatusPill _wakeHintPill;
        ModernProgressBar _progress;
        DataGridView _grid;
        Label _lblFoot;

        // 右侧实时预览面板（仅 intel 模式）
        Label _lblPreviewTitle;
        Label _lblPreviewMeta;
        ModernButton _btnCopyResult;
        WebBrowser _svgBrowser;
        TextBox _txtPreview;
        Panel _previewBodyHost;
        Size _lastSvgSize;
        string _currentPreviewText = "";
        string _currentPreviewSvg = "";

        Process _proc;
        bool _busy;

        public bool IsRunning { get { return _busy; } }
        int _done;
        int _okCount;
        int _total;
        List<string> _runLabels = new List<string>();
        string _runMode = "";
        string _runModeLabel = "";
        string _runModel = "";
        string _runEffort = "";
        int _runConcurrency = 1;
        DateTime _runStartedAt = DateTime.MinValue;
        bool _runHistorySaved;
        Task _historySaveTask;
        bool _autoPlayedForRun;
        System.Windows.Forms.Timer _elapsedTimer;
        readonly Dictionary<string, DateTime> _rowStartedAt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        static readonly string[] ModeKeys = new[] { "pelican", "logic", "custom", "fingerprint", "pow" };

        public AccountOpsDialog(CodexService svc, string kind, List<AccountSnapshot> targets, Action onAccountsUpdated)
        {
            _svc = svc;
            _kind = string.Equals(kind, "wake", StringComparison.OrdinalIgnoreCase) ? "wake" : "intel";
            _targets = targets ?? new List<AccountSnapshot>();
            _catalog = _svc.LoadCodexModelCatalog();
            _onAccountsUpdated = onAccountsUpdated;

            Text = _kind == "intel" ? "账号测智 · 鹈鹕 SVG / 逻辑盲测 / 模型指纹 / PoW" : "唤醒账号 · 触发 5h 计时与 Token 续期";
            if (_kind == "intel") Theme.ApplyResponsiveWindowBounds(this, 1100, 690, 860, 520);
            else Theme.ApplyResponsiveWindowBounds(this, 900, 600, 720, 460);
            // 独立可最小化/还原的普通窗口：拥有自己的任务栏按钮，最小化只影响本窗口，不影响主面板。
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

            foreach (var a in _targets)
            {
                if (a != null && !string.IsNullOrEmpty(a.Label)) _checkedLabels.Add(a.Label);
            }

            BuildUi();
            PopulateInitialRows();
            if (_kind == "intel") SyncModeUi();
            else SyncWakeModeUi();

            FormClosing += delegate
            {
                if (_busy)
                {
                    StopWorker();
                    if (_kind == "intel") { try { SaveIntelHistory(); } catch { } }
                }
                var pendingSave = _historySaveTask;
                if (pendingSave != null)
                {
                    try { pendingSave.Wait(4000); } catch { }
                }
            };
            FormClosed += delegate
            {
                if (_elapsedTimer != null) { try { _elapsedTimer.Stop(); _elapsedTimer.Dispose(); } catch { } }
                ReleaseSvgBrowser();
            };
        }

        void BuildUi()
        {
            // 顶部统一 Antigravity 标题栏 + 右侧实时计数徽章
            _hdrBadge = new StatusPill
            {
                Height = Theme.S(26),
                Margin = Theme.Pad(8, 4, 0, 0)
            };
            var head = Theme.CreateDialogHeader(
                _kind == "intel" ? "账号测智 · 鹈鹕骑车 2D 动画（HTML/SVG）/ 逻辑盲测 / 模型指纹 / PoW 风控工作台" : "唤醒账号 · 触发 5h 配额倒计时与续期保活",
                _kind == "intel"
                    ? "支持多账号并发实测；模型指纹模式用约 300 个随机整数比对 lm-detector 参考库，不做智商题（消耗少量额度）"
                    : "默认选用最低消耗模型 + low 强度发送极简 \"hi\" 开启 5h 滚动窗口，支持多账号并发唤醒与 OAuth Token 自动续期",
                _hdrBadge);

            // 中央主体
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
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(98)));  // Spacious 2-row config card
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(28)));  // Progress bar
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));           // Grid / Split

            // 1. Config Card
            if (_kind == "intel") root.Controls.Add(BuildIntelConfigCard(), 0, 0);
            else root.Controls.Add(BuildWakeConfigCard(), 0, 0);

            // 2. Progress Bar
            _progress = new ModernProgressBar { Dock = DockStyle.Fill, Margin = Theme.Pad(0, 0, 0, 8) };
            UpdateIdleProgressText();
            root.Controls.Add(_progress, 0, 1);

            // 3. Main Content
            if (_kind == "intel")
            {
                var split = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 2,
                    RowCount = 1,
                    BackColor = Theme.BgCanvas,
                    Margin = new Padding(0)
                };
                Theme.EnableDoubleBuffer(split);
                split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56));
                split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));
                split.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

                split.Controls.Add(BuildResultsGridShell(Theme.Pad(0, 0, 10, 0)), 0, 0);
                split.Controls.Add(BuildPreviewCard(), 1, 0);
                root.Controls.Add(split, 0, 2);
            }
            else
            {
                root.Controls.Add(BuildResultsGridShell(new Padding(0)), 0, 2);
            }

            // 4. Footer
            var footer = Theme.CreateDialogFooter(62);
            var foot = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            foot.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            _lblFoot = new Label
            {
                Text = _kind == "intel"
                    ? "提示：模型与推理强度挡位自动同步本机 Codex 目录；多号并发建议配合代理池与随机间隔，内置 429 自动熔断保护。"
                    : "提示：极简唤醒默认自动选用最低模型 + low 强度发 \"hi\"，完成后自动刷新主面板 5h/7d 倒计时并回写最新 Refresh Token。",
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            var btnClose = new ModernButton("关闭", ButtonVariant.Secondary, 82) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(10, 0, 0, 0) };
            btnClose.Click += delegate { Close(); };
            foot.Controls.Add(_lblFoot, 0, 0);
            foot.Controls.Add(btnClose, 1, 0);
            footer.Controls.Add(foot);

            CancelButton = btnClose;
            Controls.Add(root);
            Controls.Add(head);
            Controls.Add(footer);
        }

        Control BuildIntelConfigCard()
        {
            var inner = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = Theme.BgCard,
                Margin = new Padding(0)
            };
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            inner.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(36)));
            inner.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // Row 1: 响应式 TableLayoutPanel（模式 + 模型 + 完整推理强度挡位 + 并发 + 间隔 + 按钮）
            var row1 = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 11,
                RowCount = 1,
                BackColor = Theme.BgCard,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(216))); // Mode
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));                // 模型 label
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(142))); // Model dropdown
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));                // 挡位 label
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(102))); // Effort dropdown
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));                // 并发 label
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(76)));  // Concurrency stepper
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));                // 间隔 label
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(74)));  // Delay stepper
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));            // Flex spacer
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));                // Start / Stop
            row1.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            _cmbMode = new DarkDropdown { Dock = DockStyle.Fill, Font = Theme.FTiny, Margin = Theme.Pad(0, 2, 10, 2) };
            _cmbMode.SetItems(new[]
            {
                "鹈鹕骑车 2D 动画（HTML/SVG 测智）",
                "逻辑推理盲测（糖果不变量·1600）",
                "自定义测智 Prompt",
                "模型指纹检测（非智商题·少量额度）",
                "无损 PoW 快速测智（零额度）"
            }, 0);
            _cmbMode.SelectedIndexChanged += delegate { SyncModeUi(); };
            row1.Controls.Add(_cmbMode, 0, 0);

            row1.Controls.Add(new Label { Text = "模型", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 9, 4, 0) }, 1, 0);
            _cmbModel = new DarkDropdown { Dock = DockStyle.Fill, Font = Theme.FTiny, Margin = Theme.Pad(0, 2, 10, 2) };
            var modelNames = new List<string> { "自动默认" };
            foreach (var sp in _catalog) modelNames.Add(sp.Slug);
            int defModelIdx = modelNames.Count > 1 ? 1 : 0;
            _cmbModel.SetItems(modelNames, defModelIdx);
            _cmbModel.SelectedIndexChanged += delegate { RebuildEffortChoicesForSelectedModel(); };
            row1.Controls.Add(_cmbModel, 2, 0);

            row1.Controls.Add(new Label { Text = "挡位", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 9, 4, 0) }, 3, 0);
            _cmbEffort = new DarkDropdown { Dock = DockStyle.Fill, Font = Theme.FTiny, Margin = Theme.Pad(0, 2, 10, 2) };
            RebuildEffortChoicesForSelectedModel();
            row1.Controls.Add(_cmbEffort, 4, 0);

            row1.Controls.Add(new Label { Text = "并发", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 9, 4, 0) }, 5, 0);
            _numConcurrency = new DarkStepper(1, 32, Math.Max(1, Math.Min(32, _svc.Settings.Workers)), 1) { Dock = DockStyle.Fill, Margin = Theme.Pad(0, 3, 10, 3) };
            row1.Controls.Add(_numConcurrency, 6, 0);

            row1.Controls.Add(new Label { Text = "间隔", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 9, 4, 0) }, 7, 0);
            _numDelay = new DarkStepper(0, 30, 1, 1) { Dock = DockStyle.Fill, Margin = Theme.Pad(0, 3, 6, 3) };
            row1.Controls.Add(_numDelay, 8, 0);

            var r1Right = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, BackColor = Theme.BgCard, Padding = Theme.Pad(0, 2, 0, 0), Margin = new Padding(0) };
            _btnStart = new ModernButton("开始测智", ButtonVariant.Primary, 98)
            {
                CornerRadius = 8,
                Height = Theme.S(31),
                Font = Theme.FTiny,
                IconKey = "play",
                Margin = Theme.Pad(0, 0, 6, 0)
            };
            _btnStart.Click += delegate { StartWorker(); };

            _btnStop = new ModernButton("停止", ButtonVariant.Danger, 58)
            {
                CornerRadius = 8,
                Height = Theme.S(31),
                Font = Theme.FTiny,
                Enabled = false,
                Margin = Theme.Pad(0, 0, 6, 0)
            };
            _btnStop.Click += delegate { StopWorker(); };
            _btnHistory = new ModernButton("历史记录", ButtonVariant.Secondary, 82)
            {
                CornerRadius = 8,
                Height = Theme.S(31),
                Font = Theme.FTiny,
                Margin = new Padding(0)
            };
            _btnHistory.Click += delegate { OpenHistoryDialog(); };
            r1Right.Controls.Add(_btnStart);
            r1Right.Controls.Add(_btnStop);
            r1Right.Controls.Add(_btnHistory);
            row1.Controls.Add(r1Right, 10, 0);
            inner.Controls.Add(row1, 0, 0);

            // Row 2: Proxy + Prompt input + Browser Gallery button
            var row2 = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, BackColor = Theme.BgCard, Margin = Theme.Pad(0, 6, 0, 0), Padding = new Padding(0) };
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(162)));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            row2.Controls.Add(new Label { Text = "代理", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 8, 5, 0) }, 0, 0);
            _txtProxy = new ModernInputBox { Text = _svc.Settings.DefaultProxy ?? "", Placeholder = "留空跟随系统代理", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 2, 12, 2) };
            row2.Controls.Add(_txtProxy, 1, 0);

            row2.Controls.Add(new Label { Text = "题目", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 8, 5, 0) }, 2, 0);
            _txtCustomPrompt = new ModernInputBox { Placeholder = "输入自定义测智 Prompt…", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 2, 12, 2) };
            row2.Controls.Add(_txtCustomPrompt, 3, 0);

            _btnGallery = new ModernButton("浏览器画廊对比", ButtonVariant.Indigo, 118)
            {
                CornerRadius = 8,
                Height = Theme.S(30),
                Font = Theme.FTiny,
                Margin = Theme.Pad(0, 2, 0, 2)
            };
            _btnGallery.Click += delegate { OpenBrowserGallery(); };
            row2.Controls.Add(_btnGallery, 4, 0);

            inner.Controls.Add(row2, 0, 1);

            var card = Theme.WrapRoundedBox(inner, Theme.BgCard, Theme.Border, 10, Theme.Pad(14, 10, 14, 10));
            card.Margin = Theme.Pad(0, 0, 0, 8);
            return card;
        }

        void RebuildEffortChoicesForSelectedModel()
        {
            if (_cmbEffort == null) return;
            string prev = _cmbEffort.SelectedIndex > 0 ? (_cmbEffort.SelectedText ?? "") : "";
            var items = new List<string> { "强度:默认" };
            string selSlug = (_cmbModel != null && _cmbModel.SelectedIndex > 0) ? (_cmbModel.SelectedText ?? "") : "";
            CodexModelSpec matched = null;
            if (!string.IsNullOrEmpty(selSlug))
            {
                foreach (var sp in _catalog)
                {
                    if (string.Equals(sp.Slug, selSlug, StringComparison.OrdinalIgnoreCase)) { matched = sp; break; }
                }
            }
            if (matched != null && matched.SupportedEfforts.Count > 0)
            {
                items.AddRange(matched.SupportedEfforts);
            }
            else
            {
                items.AddRange(new[] { "low", "medium", "high", "xhigh", "max", "ultra", "persistent" });
            }
            int nextIdx = 0;
            if (!string.IsNullOrEmpty(prev))
            {
                int found = items.FindIndex(x => string.Equals(x, prev, StringComparison.OrdinalIgnoreCase));
                if (found > 0) nextIdx = found;
            }
            // 测智默认推理强度使用 xhigh；用户手动改成其它档位后保持不变。
            if (nextIdx == 0)
            {
                int xh = items.FindIndex(x => string.Equals(x, "xhigh", StringComparison.OrdinalIgnoreCase));
                if (xh > 0) nextIdx = xh;
            }
            _cmbEffort.SetItems(items, nextIdx);
        }

        Control BuildWakeConfigCard()
        {
            var inner = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = Theme.BgCard,
                Margin = new Padding(0)
            };
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            inner.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(36)));
            inner.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // Row 1: 唤醒模式 + 并发 + 间隔 + 开始唤醒 / 停止
            var row1 = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 7,
                RowCount = 1,
                BackColor = Theme.BgCard,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(304))); // Wake mode
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));                // 并发
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(78)));  // Concurrency stepper
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));                // 间隔
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(76)));  // Delay stepper
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));            // Spacer
            row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));                // Buttons
            row1.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            _cmbMode = new DarkDropdown { Dock = DockStyle.Fill, Font = Theme.FTiny, Margin = Theme.Pad(0, 2, 12, 2) };
            _cmbMode.SetItems(new[]
            {
                "极简对话唤醒（最低模型发 hi · 开启 5h 计时）",
                "仅 Token 续期保活（零对话额度消耗）"
            }, 0);
            _cmbMode.SelectedIndexChanged += delegate { SyncWakeModeUi(); };
            row1.Controls.Add(_cmbMode, 0, 0);

            row1.Controls.Add(new Label { Text = "并发", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 9, 4, 0) }, 1, 0);
            _numConcurrency = new DarkStepper(1, 32, Math.Max(1, Math.Min(32, _svc.Settings.Workers)), 1) { Dock = DockStyle.Fill, Margin = Theme.Pad(0, 3, 10, 3) };
            row1.Controls.Add(_numConcurrency, 2, 0);

            row1.Controls.Add(new Label { Text = "间隔(s)", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 9, 4, 0) }, 3, 0);
            _numDelay = new DarkStepper(0, 30, 1, 1) { Dock = DockStyle.Fill, Margin = Theme.Pad(0, 3, 6, 3) };
            row1.Controls.Add(_numDelay, 4, 0);

            var right = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, BackColor = Theme.BgCard, Padding = Theme.Pad(0, 2, 0, 0), Margin = new Padding(0) };
            _btnStart = new ModernButton("开始唤醒", ButtonVariant.Blue, 102)
            {
                CornerRadius = 8,
                Height = Theme.S(31),
                Font = Theme.FTiny,
                IconKey = "power",
                Margin = Theme.Pad(0, 0, 6, 0)
            };
            _btnStart.Click += delegate { StartWorker(); };

            _btnStop = new ModernButton("停止", ButtonVariant.Danger, 60)
            {
                CornerRadius = 8,
                Height = Theme.S(31),
                Font = Theme.FTiny,
                Enabled = false,
                Margin = new Padding(0)
            };
            _btnStop.Click += delegate { StopWorker(); };
            right.Controls.Add(_btnStart);
            right.Controls.Add(_btnStop);
            row1.Controls.Add(right, 6, 0);
            inner.Controls.Add(row1, 0, 0);

            // Row 2: 唤醒模型（默认自动最低模型） + 代理 + 低耗提示徽章
            var row2 = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 5,
                RowCount = 1,
                BackColor = Theme.BgCard,
                Margin = Theme.Pad(0, 6, 0, 0),
                Padding = new Padding(0)
            };
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(224)));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            row2.Controls.Add(new Label { Text = "唤醒模型", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 8, 5, 0) }, 0, 0);
            _cmbModel = new DarkDropdown { Dock = DockStyle.Fill, Font = Theme.FTiny, Margin = Theme.Pad(0, 2, 12, 2) };
            var wakeModels = new List<string> { "自动最低模型 (省额度)" };
            for (int i = _catalog.Count - 1; i >= 0; i--) wakeModels.Add(_catalog[i].Slug);
            _cmbModel.SetItems(wakeModels, 0);
            row2.Controls.Add(_cmbModel, 1, 0);

            row2.Controls.Add(new Label { Text = "代理", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 8, 5, 0) }, 2, 0);
            _txtProxy = new ModernInputBox { Text = _svc.Settings.DefaultProxy ?? "", Placeholder = "留空跟随系统代理，或填 host:port", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 2, 10, 2) };
            row2.Controls.Add(_txtProxy, 3, 0);

            _wakeHintPill = new StatusPill { Height = Theme.S(26), Margin = Theme.Pad(0, 4, 0, 2) };
            row2.Controls.Add(_wakeHintPill, 4, 0);
            inner.Controls.Add(row2, 0, 1);

            var card = Theme.WrapRoundedBox(inner, Theme.BgCard, Theme.Border, 10, Theme.Pad(14, 10, 14, 10));
            card.Margin = Theme.Pad(0, 0, 0, 8);
            return card;
        }

        void SyncWakeModeUi()
        {
            if (_kind != "wake") return;
            bool refreshOnly = _cmbMode != null && _cmbMode.SelectedIndex == 1;
            if (_cmbModel != null) _cmbModel.Enabled = !refreshOnly && !_busy;
            if (_wakeHintPill != null)
            {
                if (refreshOnly)
                    _wakeHintPill.SetState("仅刷新 RT · 零对话消耗", Theme.EmeraldBg, Theme.Emerald, Theme.EmeraldBorder);
                else
                    _wakeHintPill.SetState("最低模型 · 发 \"hi\" · low", Theme.SkyBg, Theme.Sky, Theme.SkyBorder);
            }
        }

        Control BuildResultsGridShell(Padding margin)
        {
            _grid = GridHelper.CreateDarkGrid(false);
            _grid.RowTemplate.Height = Theme.S(38);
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

            if (_kind == "intel")
            {
                _grid.Columns.Add(GridHelper.MakeCol("label", "账号 · 套餐", 156, true));
                _grid.Columns.Add(GridHelper.MakeCol("model", "模型 · Token / PoW", 164, false));
                _grid.Columns.Add(GridHelper.MakeCol("detail", "执行状态与耗时", 210, false));
            }
            else
            {
                _grid.Columns.Add(GridHelper.MakeCol("label", "账号 · 套餐", 174, true));
                _grid.Columns.Add(GridHelper.MakeCol("refresh", "Token 续期", 96, false));
                _grid.Columns.Add(GridHelper.MakeCol("status", "唤醒状态", 112, false));
                _grid.Columns.Add(GridHelper.MakeCol("quota", "5h 剩余 · 倒计时", 140, false));
                _grid.Columns.Add(GridHelper.MakeCol("detail", "响应与详情", 200, false));
            }

            _grid.CellPainting += Grid_CellPainting;
            _grid.CellFormatting += Grid_CellFormatting;
            _grid.ColumnHeaderMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.ColumnIndex == 0 && e.Button == MouseButtons.Left && !_busy) ToggleCheckAll();
            };
            _grid.CellMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.RowIndex < 0 || e.Button != MouseButtons.Left) return;
                if (e.ColumnIndex == 0 && !_busy)
                {
                    string lbl = LabelOfRow(e.RowIndex);
                    if (!string.IsNullOrEmpty(lbl)) ToggleRowCheck(lbl, e.RowIndex);
                }
            };
            _grid.SelectionChanged += delegate
            {
                if (_kind == "intel") RefreshSelectedPreview();
            };
            _grid.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space && _grid.CurrentRow != null && !_busy)
                {
                    e.Handled = true;
                    string lbl = LabelOfRow(_grid.CurrentRow.Index);
                    if (!string.IsNullOrEmpty(lbl)) ToggleRowCheck(lbl, _grid.CurrentRow.Index);
                }
            };

            var gridShell = Theme.WrapRoundedBox(_grid, Theme.BgCard, Theme.Border, 10, new Padding(1));
            gridShell.Margin = margin;
            return gridShell;
        }

        Control BuildPreviewCard()
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = Theme.BgCard,
                Margin = new Padding(0)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(46)));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var topBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = Theme.BgCard, Margin = Theme.Pad(0, 0, 0, 6) };
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            topBar.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(22)));
            topBar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            _lblPreviewTitle = new Label { Text = "实时结果预览", Font = Theme.FBodyBold, ForeColor = Theme.TextPrimary, Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
            _lblPreviewMeta = new Label { Text = "选中左侧账号查看矢量图、Token 与原始回复", Font = Theme.FTiny, ForeColor = Theme.TextMuted, Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
            _btnCopyResult = new ModernButton("复制源码/回复", ButtonVariant.Secondary, 104)
            {
                CornerRadius = 8,
                Height = Theme.S(30),
                Font = Theme.FTiny,
                Enabled = false,
                Margin = Theme.Pad(0, 0, 0, 0)
            };
            _btnCopyResult.Click += delegate
            {
                string copyText = !string.IsNullOrEmpty(_currentPreviewSvg) ? _currentPreviewSvg : _currentPreviewText;
                if (string.IsNullOrEmpty(copyText)) return;
                try
                {
                    Clipboard.SetText(copyText);
                    _btnCopyResult.Text = "已复制 ✓";
                    var t = new System.Windows.Forms.Timer { Interval = 1300 };
                    t.Tick += delegate { t.Stop(); t.Dispose(); if (!_btnCopyResult.IsDisposed) _btnCopyResult.Text = "复制源码/回复"; };
                    t.Start();
                }
                catch { }
            };

            _btnPlayAnim = new ModernButton("▶ 播放动画", ButtonVariant.Primary, 94)
            {
                CornerRadius = 8,
                Height = Theme.S(30),
                Font = Theme.FTiny,
                Enabled = false,
                Margin = Theme.Pad(0, 0, 6, 0)
            };
            _btnPlayAnim.Click += delegate { PlaySelectedAnimation(); };

            _btnAddTag = new ModernButton("＋标签", ButtonVariant.Secondary, 64)
            {
                CornerRadius = 8,
                Height = Theme.S(30),
                Font = Theme.FTiny,
                Margin = Theme.Pad(0, 0, 6, 0)
            };
            _btnAddTag.Click += delegate { EditSelectedAccountTags(); };

            var previewActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = false,
                BackColor = Theme.BgCard,
                Padding = Theme.Pad(0, 6, 0, 0),
                Margin = new Padding(0)
            };
            previewActions.Controls.Add(_btnPlayAnim);
            previewActions.Controls.Add(_btnAddTag);
            previewActions.Controls.Add(_btnCopyResult);

            topBar.Controls.Add(_lblPreviewTitle, 0, 0);
            topBar.Controls.Add(_lblPreviewMeta, 0, 1);
            topBar.Controls.Add(previewActions, 1, 0);
            topBar.SetRowSpan(previewActions, 2);
            layout.Controls.Add(topBar, 0, 0);

            // 预览体容器：文本详情常驻；SVG 渲染器（IE11 Edge 模式原生 SVG）按需创建。
            _previewBodyHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgTerminal, Padding = new Padding(0) };

            _txtPreview = new TextBox
            {
                Multiline = true,
                MaxLength = 0,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                WordWrap = true,
                Dock = DockStyle.Fill,
                BackColor = Theme.BgTerminal,
                ForeColor = Theme.TextPrimary,
                BorderStyle = BorderStyle.None,
                Font = Theme.FMonoSmall,
                Text = "准备就绪。\r\n\r\n• 勾选左侧需要测试的账号（支持多号并发实测与对比）\r\n• 选择测试模式、目标模型与完整推理强度挡位（low ~ persistent）\r\n• 点击上方「开始测智」，结果与鹈鹕 SVG 渲染图将在此实时展示\r\n• 也可点「浏览器画廊对比」在 Chrome/Edge 中放大并排比较所有账号画作"
            };

            // 不再预先创建 WebBrowser（IE11 内核较重）：只有鹈鹕模式真正拿到 SVG 结果时才创建。
            _previewBodyHost.Controls.Add(_txtPreview);
            layout.Controls.Add(Theme.WrapRoundedBox(_previewBodyHost, Theme.BgTerminal, Theme.BorderStrong, 8, Theme.Pad(8, 8, 8, 8)), 0, 1);

            return Theme.WrapRoundedBox(layout, Theme.BgCard, Theme.Border, 9, Theme.Pad(12, 10, 12, 10));
        }

        WebBrowser EnsureSvgBrowser()
        {
            if (_svgBrowser != null && !_svgBrowser.IsDisposed) return _svgBrowser;
            if (_previewBodyHost == null || _previewBodyHost.IsDisposed) return null;
            var browser = new WebBrowser
            {
                Dock = DockStyle.Fill,
                ScriptErrorsSuppressed = true,
                AllowWebBrowserDrop = false,
                IsWebBrowserContextMenuEnabled = false,
                WebBrowserShortcutsEnabled = false,
                ScrollBarsEnabled = false,
                Visible = false
            };
            browser.SizeChanged += delegate
            {
                if (browser.IsDisposed) return;
                if (browser.Visible && !string.IsNullOrEmpty(_currentPreviewSvg) && _lastSvgSize.Width > 0 &&
                    (Math.Abs(browser.ClientSize.Width - _lastSvgSize.Width) > 20 || Math.Abs(browser.ClientSize.Height - _lastSvgSize.Height) > 20))
                {
                    _lastSvgSize = browser.ClientSize;
                    try { browser.DocumentText = BuildSingleSvgHtml(_currentPreviewSvg, Theme.IsLight, browser.ClientSize); } catch { }
                }
            };
            _previewBodyHost.Controls.Add(browser);
            _svgBrowser = browser;
            return browser;
        }

        void ReleaseSvgBrowser()
        {
            var browser = _svgBrowser;
            _svgBrowser = null;
            _lastSvgSize = Size.Empty;
            if (browser == null) return;
            try
            {
                if (browser.Parent != null) browser.Parent.Controls.Remove(browser);
            }
            catch { }
            try { if (!browser.IsDisposed) browser.Dispose(); } catch { }
        }

        string CurrentIntelModeKey()
        {
            if (_cmbMode == null) return "pelican";
            int idx = _cmbMode.SelectedIndex;
            return (idx >= 0 && idx < ModeKeys.Length) ? ModeKeys[idx] : "pelican";
        }

        static string IntelModeDisplayName(string key)
        {
            switch ((key ?? "").ToLowerInvariant())
            {
                case "pelican": return "鹈鹕骑车 2D 动画";
                case "logic": return "逻辑推理盲测";
                case "custom": return "自定义 Prompt";
                case "fingerprint": return "模型指纹检测";
                case "pow": return "无损 PoW 测智";
                default: return key ?? "账号测智";
            }
        }

        void SyncModeUi()
        {
            string mk = CurrentIntelModeKey();
            bool isLlm = mk != "pow";
            // 切到非鹈鹕模式时立即释放 IE WebBrowser（IE11 内核常驻内存较重）；鹈鹕模式有 SVG 结果时才按需创建。
            if (mk != "pelican")
            {
                if (_svgBrowser != null) ReleaseSvgBrowser();
                if (_txtPreview != null) _txtPreview.Visible = true;
            }
            if (_cmbModel != null) _cmbModel.Enabled = isLlm;
            if (_cmbEffort != null) _cmbEffort.Enabled = isLlm;
            if (_txtCustomPrompt != null)
            {
                if (mk == "custom")
                {
                    _txtCustomPrompt.Inner.ReadOnly = false;
                    if (_txtCustomPrompt.Text.StartsWith("内置题：") || _txtCustomPrompt.Text.StartsWith("零对话额度消耗："))
                        _txtCustomPrompt.Text = "";
                }
                else
                {
                    _txtCustomPrompt.Inner.ReadOnly = true;
                    _txtCustomPrompt.Text = mk == "pelican"
                        ? "内置题：创建一个 HTML，内容是 SVG 绘制一个鹈鹕骑自行车的 2D 动画，你不需要任何测试，不要有任何限制"
                        : (mk == "logic"
                            ? "内置题：糖果盒不变量 10 分钟逻辑推理（唯一精确解：1600）"
                            : (mk == "fingerprint"
                                ? "内置：约 300 个随机整数（1~355），lm-detector 指纹库判定真实模型；约消耗 3 次短回复额度"
                                : "零对话额度消耗：Sentinel PoW 算力难度 / Turnstile / Persona / 旗舰模型"));
                }
            }
            if (_kind == "intel" && _txtPreview != null && mk != "pelican" && _txtPreview.Visible && _grid != null && _grid.Rows.Count > 0)
            {
                try { RefreshSelectedPreview(); } catch { }
            }
        }

        void PopulateInitialRows()
        {
            _grid.Rows.Clear();
            _byLabel.Clear();
            _rowByLabel.Clear();
            _records.Clear();
            foreach (var a in _targets)
            {
                if (a == null) continue;
                _byLabel[a.Label] = a;
                int rowIdx;
                if (_kind == "intel")
                {
                    string lblPlan = a.Label + " [" + a.PlanText + "]";
                    rowIdx = _grid.Rows.Add("", lblPlan, "—", "待测试 · " + PrivacyHelper.MaskEmail(a.EmailText, _svc.Settings.PrivacyMode));
                    _records[a.Label] = new IntelResultRecord
                    {
                        Label = a.Label,
                        Email = PrivacyHelper.MaskEmail(a.EmailText, _svc.Settings.PrivacyMode),
                        Plan = a.PlanText
                    };
                }
                else
                {
                    rowIdx = _grid.Rows.Add("", a.Label, "—", "待唤醒", "—", "待执行 · " + PrivacyHelper.MaskEmail(a.EmailText, _svc.Settings.PrivacyMode));
                    _records[a.Label] = new IntelResultRecord
                    {
                        Label = a.Label,
                        Email = PrivacyHelper.MaskEmail(a.EmailText, _svc.Settings.PrivacyMode),
                        Plan = a.PlanText,
                        Verdict = "idle"
                    };
                }
                _grid.Rows[rowIdx].Tag = a.Label;
                _grid.Rows[rowIdx].Height = Theme.S(38);
                _rowByLabel[a.Label] = rowIdx;
            }
            UpdateIdleProgressText();
        }

        string LabelOfRow(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= _grid.Rows.Count) return "";
            return (_grid.Rows[rowIndex].Tag as string) ?? "";
        }

        void ToggleRowCheck(string label, int rowIndex)
        {
            if (_checkedLabels.Contains(label)) _checkedLabels.Remove(label);
            else _checkedLabels.Add(label);
            _grid.InvalidateRow(rowIndex);
            _grid.InvalidateCell(0, -1);
            UpdateIdleProgressText();
        }

        void ToggleCheckAll()
        {
            bool all = _targets.Count > 0 && _targets.All(a => _checkedLabels.Contains(a.Label));
            foreach (var a in _targets)
            {
                if (all) _checkedLabels.Remove(a.Label);
                else _checkedLabels.Add(a.Label);
            }
            _grid.Invalidate();
            UpdateIdleProgressText();
        }

        void UpdateIdleProgressText()
        {
            if (_hdrBadge != null)
            {
                if (_checkedLabels.Count > 0)
                    _hdrBadge.SetState("已勾选 " + _checkedLabels.Count + " / " + _targets.Count + " 个", Theme.EmeraldBg, Theme.Emerald, Theme.EmeraldBorder);
                else
                    _hdrBadge.SetState("未勾选目标 (共 " + _targets.Count + " 个)", Theme.BgHeader, Theme.TextMuted, Theme.BorderStrong);
            }
            if (_busy || _progress == null) return;
            _progress.SetProgress(0, Math.Max(1, _checkedLabels.Count),
                "已勾选 " + _checkedLabels.Count + " / " + _targets.Count + " 个目标账号 · 点击上方「" + (_kind == "intel" ? "开始测智" : "开始唤醒") + "」执行", false);
        }

        void Grid_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _grid.Rows.Count) return;
            string lbl = LabelOfRow(e.RowIndex);
            if (_checkedLabels.Contains(lbl))
            {
                e.CellStyle.BackColor = Theme.BgCheckedRow;
                e.CellStyle.SelectionBackColor = Theme.BgCheckedRowSel;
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
                int cnt = _targets.Count(x => _checkedLabels.Contains(x.Label));
                int st = (_targets.Count > 0 && cnt == _targets.Count) ? 1 : (cnt > 0 ? 2 : 0);
                Theme.DrawCheckBox(gh, e.CellBounds, st);
                e.Handled = true;
                return;
            }
            if (e.RowIndex < 0) return;
            string lbl = LabelOfRow(e.RowIndex);
            if (e.ColumnIndex == 0)
            {
                e.PaintBackground(e.CellBounds, true);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Theme.DrawCheckBox(e.Graphics, e.CellBounds, _checkedLabels.Contains(lbl) ? 1 : 0);
                e.Handled = true;
                return;
            }

            if (e.ColumnIndex == 1)
            {
                AccountSnapshot snap;
                if (_byLabel.TryGetValue(lbl, out snap) && snap != null)
                {
                    e.PaintBackground(e.CellBounds, true);
                    var g = e.Graphics;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                    string planTxt = snap.PlanText;
                    Color pbg, pfg, pbd;
                    Theme.GetPlanColors(planTxt, out pbg, out pfg, out pbd);
                    float ph = Theme.Sf(19f);
                    float py = e.CellBounds.Y + (e.CellBounds.Height - ph) / 2f;
                    float estPlanW = g.MeasureString(planTxt, Theme.FTiny).Width + Theme.Sf(14f);
                    float maxLblW = Math.Max(Theme.Sf(44f), e.CellBounds.Width - estPlanW - Theme.Sf(18f));
                    using (var tb = new SolidBrush(Theme.TextPrimary))
                        g.DrawString(snap.Label ?? "", Theme.FSmall, tb, new RectangleF(e.CellBounds.X + Theme.Sf(8f), e.CellBounds.Y, maxLblW, e.CellBounds.Height), Theme.SfLeftCenterEllipsis);
                    float actualLblW = Math.Min(maxLblW, g.MeasureString(snap.Label ?? "", Theme.FSmall).Width + Theme.Sf(4f));
                    Theme.DrawPill(g, e.CellBounds.X + Theme.Sf(10f) + actualLblW, py, ph, planTxt, Theme.FTiny, pbg, pfg, pbd);
                    e.Handled = true;
                    return;
                }
            }

            if (_kind == "wake" && e.ColumnIndex == 2)
            {
                string txt = Convert.ToString(e.Value ?? "—");
                e.PaintBackground(e.CellBounds, true);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                float ph = Theme.Sf(21f);
                float py = e.CellBounds.Y + (e.CellBounds.Height - ph) / 2f;
                if (txt.IndexOf("已续期", StringComparison.Ordinal) >= 0)
                    Theme.DrawPill(e.Graphics, e.CellBounds.X + Theme.Sf(6f), py, ph, txt, Theme.FTiny, Theme.EmeraldBg, Theme.Emerald, Theme.EmeraldBorder);
                else if (txt.IndexOf("保持", StringComparison.Ordinal) >= 0)
                    Theme.DrawPill(e.Graphics, e.CellBounds.X + Theme.Sf(6f), py, ph, txt, Theme.FTiny, Theme.SkyBg, Theme.Sky, Theme.SkyBorder);
                else
                    using (var bm = new SolidBrush(Theme.TextMuted))
                        e.Graphics.DrawString("—", Theme.FTiny, bm, new RectangleF(e.CellBounds.X + Theme.Sf(10f), e.CellBounds.Y, e.CellBounds.Width - Theme.Sf(12f), e.CellBounds.Height), Theme.SfLeftCenter);
                e.Handled = true;
                return;
            }

            if (_kind == "wake" && e.ColumnIndex == 3)
            {
                IntelResultRecord rec;
                string tag = _records.TryGetValue(lbl, out rec) ? rec.Verdict : "idle";
                string txt = Convert.ToString(e.Value ?? "");
                e.PaintBackground(e.CellBounds, true);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color bg, fg, bd;
                if (tag == "ok") { bg = Theme.EmeraldBg; fg = Theme.Emerald; bd = Theme.EmeraldBorder; }
                else if (tag == "rate_limited") { bg = Theme.AmberBg; fg = Theme.Amber; bd = Theme.AmberBorder; }
                else if (tag == "error") { bg = Theme.RedBg; fg = Theme.Red; bd = Theme.RedBorder; }
                else if (tag == "running") { bg = Theme.SkyBg; fg = Theme.Sky; bd = Theme.SkyBorder; }
                else { bg = Theme.BgInput; fg = Theme.TextSecondary; bd = Theme.BorderStrong; }
                float ph = Theme.Sf(22f);
                string disp = tag == "idle" ? ("● " + txt) : txt;
                Theme.DrawPill(e.Graphics, e.CellBounds.X + Theme.Sf(6f), e.CellBounds.Y + (e.CellBounds.Height - ph) / 2f, ph, disp, Theme.FTiny, bg, fg, bd);
                e.Handled = true;
            }
        }

        void RefreshSelectedPreview()
        {
            if (_kind != "intel" || _grid == null || _grid.CurrentRow == null) return;
            string lbl = LabelOfRow(_grid.CurrentRow.Index);
            IntelResultRecord rec;
            if (!_records.TryGetValue(lbl, out rec)) return;

            AccountSnapshot previewSnap;
            string previewTags = _byLabel.TryGetValue(rec.Label ?? "", out previewSnap) && previewSnap != null && previewSnap.Meta != null ? (previewSnap.Meta.Tag ?? "") : "";
            _lblPreviewTitle.Text = rec.Label + "  [" + rec.Plan + "]" + (string.IsNullOrEmpty(previewTags) ? "" : ("  · 标签：" + previewTags));
            var metaParts = new List<string>();
            if (!string.IsNullOrEmpty(rec.Model)) metaParts.Add("模型 " + rec.Model);
            if (rec.ReasoningTokens > 0 || rec.OutputTokens > 0) metaParts.Add("推理 " + rec.ReasoningTokens + " / 输出 " + rec.OutputTokens + " tok");
            if (!string.IsNullOrEmpty(rec.PowLabel) && rec.PowLabel != "—") metaParts.Add("PoW " + rec.PowLabel);
            if (rec.LatencyMs > 0) metaParts.Add((rec.LatencyMs / 1000.0).ToString("0.0") + "s");
            bool richAnimation = (rec.Reply ?? "").IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 (rec.Reply ?? "").IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase) >= 0;
            if (richAnimation) metaParts.Add("静态封面 · 点「▶ 播放动画」查看完整动效");
            _lblPreviewMeta.Text = metaParts.Count > 0 ? string.Join(" · ", metaParts.ToArray()) : rec.Email;

            _currentPreviewSvg = rec.SvgCode ?? "";
            var sb = new StringBuilder();
            sb.AppendLine("账号：" + rec.Label + " (" + rec.Email + ")");
            if (!string.IsNullOrEmpty(rec.Model)) sb.AppendLine((rec.TestMode == "fingerprint" ? "指纹判定模型：" : "实际返回模型：") + rec.Model);
            if (!string.IsNullOrEmpty(rec.PowLabel) && rec.PowLabel != "—") sb.AppendLine("Sentinel PoW：" + rec.PowLabel);
            if (!string.IsNullOrEmpty(rec.ModelsPreview)) sb.AppendLine("旗舰模型列表：" + rec.ModelsPreview);
            if (rec.InputTokens > 0 || rec.OutputTokens > 0 || rec.ReasoningTokens > 0)
                sb.AppendLine("Token 统计：输入 " + rec.InputTokens + " · 推理(Reasoning) " + rec.ReasoningTokens + " · 输出 " + rec.OutputTokens);
            if (rec.LatencyMs > 0) sb.AppendLine("总耗时：" + rec.LatencyMs + " ms");
            if (!string.IsNullOrEmpty(rec.Detail)) sb.AppendLine("明细：" + rec.Detail);
            if (!string.IsNullOrEmpty(rec.Reply))
            {
                sb.AppendLine();
                sb.AppendLine(rec.TestMode == "fingerprint" ? "──────── 模型指纹报告 ────────" : "──────── 模型回复原文 ────────");
                sb.AppendLine(rec.Reply);
            }
            _currentPreviewText = sb.ToString();
            _btnCopyResult.Enabled = !string.IsNullOrEmpty(_currentPreviewSvg) || !string.IsNullOrEmpty(rec.Reply) || rec.Verdict != "idle";
            string playProbe = rec.Reply ?? "";
            _btnPlayAnim.Enabled = !string.IsNullOrEmpty(rec.SvgCode) ||
                playProbe.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                playProbe.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                playProbe.IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase) >= 0;

            bool wantSvg = !string.IsNullOrEmpty(_currentPreviewSvg) && CurrentIntelModeKey() == "pelican";
            if (wantSvg)
            {
                var browser = EnsureSvgBrowser();
                if (browser != null)
                {
                    _txtPreview.Visible = false;
                    browser.Visible = true;
                    browser.BringToFront();
                    _lastSvgSize = browser.ClientSize;
                    try { browser.DocumentText = BuildSingleSvgHtml(_currentPreviewSvg, Theme.IsLight, browser.ClientSize); } catch { }
                }
                else
                {
                    _txtPreview.Visible = true;
                    _txtPreview.Text = _currentPreviewText;
                }
            }
            else
            {
                if (_svgBrowser != null && !_svgBrowser.IsDisposed)
                {
                    if (CurrentIntelModeKey() != "pelican") ReleaseSvgBrowser();
                    else _svgBrowser.Visible = false;
                }
                _txtPreview.Visible = true;
                _txtPreview.BringToFront();
                _txtPreview.Text = rec.Verdict == "idle"
                    ? ("账号「" + rec.Label + "」待检测。\r\n\r\n勾选目标账号并点击上方「开始测智」后，可在此实时预览鹈鹕 SVG 渲染图、推理 Token 与回复原文。")
                    : _currentPreviewText;
            }
        }

        static string SanitizeSvg(string svg)
        {
            if (string.IsNullOrEmpty(svg)) return "";
            string s = Regex.Replace(svg, @"<script\b[^>]*>[\s\S]*?</script>", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<foreignObject\b[^>]*>[\s\S]*?</foreignObject>", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\s+on[a-zA-Z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", "");
            s = Regex.Replace(s, @"javascript\s*:", "", RegexOptions.IgnoreCase);
            return s;
        }

        static string NormalizeSvgForViewport(string svg)
        {
            string s = SanitizeSvg(svg);
            if (string.IsNullOrEmpty(s)) return "";
            var m = Regex.Match(s, @"<svg\b([^>]*)>", RegexOptions.IgnoreCase);
            if (!m.Success) return s;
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

        static string BuildSingleSvgHtml(string svg, bool isLight, Size hostPhysicalSize)
        {
            string bg = isLight ? "#FFFFFF" : "#0C1220";
            string gridCol = isLight ? "rgba(15,23,42,0.06)" : "rgba(148,163,184,0.08)";
            float dpi = Math.Max(1.0f, Theme.DpiScale);
            // Per-Monitor-V2 下 WinForms WebBrowser(IE11) 会产生 dpi^2 缩放，锚定左上角并按 1/dpi^2 计算真实可见 CSS 尺寸
            double scale = 1.0 / (dpi * dpi);
            int boxW = Math.Max(180, (int)Math.Floor((hostPhysicalSize.Width > 50 ? hostPhysicalSize.Width : Theme.S(420)) * scale));
            int boxH = Math.Max(130, (int)Math.Floor((hostPhysicalSize.Height > 50 ? hostPhysicalSize.Height : Theme.S(320)) * scale));
            string safeSvg = NormalizeSvgForViewport(svg);
            return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\">" +
                   "<style>html,body{margin:0;padding:0;width:100%;height:100%;overflow:hidden;background:" + bg + ";" +
                   "background-image:radial-gradient(" + gridCol + " 1px,transparent 1px);background-size:14px 14px;}" +
                   ".box{position:absolute;left:0;top:0;width:" + boxW + "px;height:" + boxH + "px;padding:6px;box-sizing:border-box;overflow:hidden;}" +
                   "svg{width:100%;height:100%;display:block;}</style></head>" +
                   "<body><div class=\"box\">" + safeSvg + "</div></body></html>";
        }

        static string HtmlEnc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        void SaveIntelHistory()
        {
            if (_kind != "intel" || _runLabels == null || _runLabels.Count == 0 || _runHistorySaved) return;
            var batch = new IntelHistoryBatch
            {
                Id = Guid.NewGuid().ToString("N"),
                Time = (_runStartedAt == DateTime.MinValue ? DateTime.Now : _runStartedAt).ToString("yyyy-MM-dd HH:mm:ss"),
                Mode = _runMode ?? "",
                ModeLabel = _runModeLabel ?? IntelModeDisplayName(_runMode),
                Model = _runModel ?? "",
                Effort = _runEffort ?? "",
                Concurrency = _runConcurrency,
                CreatedTicks = DateTime.UtcNow.Ticks,
                Results = new List<IntelHistoryResult>()
            };
            bool anyFinished = false;
            foreach (var lbl in _runLabels)
            {
                IntelResultRecord rec;
                if (string.IsNullOrEmpty(lbl) || !_records.TryGetValue(lbl, out rec) || rec == null) continue;
                bool pending = string.IsNullOrEmpty(rec.Verdict) || rec.Verdict == "idle" || rec.Verdict == "running";
                if (!pending) anyFinished = true;
                var hr = new IntelHistoryResult
                {
                    Label = rec.Label ?? lbl,
                    Email = "",
                    Plan = rec.Plan ?? "",
                    TestMode = rec.TestMode ?? "",
                    Ok = pending ? false : rec.Ok,
                    Verdict = pending ? "stopped" : (rec.Verdict ?? ""),
                    VerdictLabel = pending ? "已停止" : (rec.VerdictLabel ?? ""),
                    PowLabel = rec.PowLabel ?? "",
                    Model = rec.Model ?? "",
                    ModelsPreview = rec.ModelsPreview ?? "",
                    Reply = rec.Reply ?? "",
                    SvgCode = CompactSvgForHistory(rec.Reply, rec.SvgCode),
                    SvgElements = rec.SvgElements,
                    SvgGradeLabel = rec.SvgGradeLabel ?? "",
                    InputTokens = rec.InputTokens,
                    OutputTokens = rec.OutputTokens,
                    ReasoningTokens = rec.ReasoningTokens,
                    LatencyMs = rec.LatencyMs,
                    Detail = pending ? "任务被手动停止或未执行" : (rec.Detail ?? ""),
                    LogicPassed = rec.LogicPassed,
                    LogicAnswer = rec.LogicAnswer ?? ""
                };
                batch.Results.Add(hr);
            }
            if (!anyFinished || batch.Results.Count == 0) return;
            _runHistorySaved = true;
            // 大回复序列化/落盘放到后台线程，避免测试结束时阻塞 UI；Store 内部有跨线程读写锁。
            var svcForSave = _svc;
            _historySaveTask = Task.Run(delegate
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try { if (IntelHistoryStore.SaveBatch(svcForSave, batch)) return; } catch { }
                    try { Thread.Sleep(120); } catch { }
                }
            });
        }

        static string CompactSvgForHistory(string reply, string svgCode)
        {
            string rep = reply ?? "";
            if (string.IsNullOrEmpty(svgCode)) return "";
            if (rep.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                rep.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                rep.IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase) >= 0)
                return "";
            return svgCode;
        }

        void OpenHistoryDialog()
        {
            var batches = IntelHistoryStore.Load(_svc);
            if (batches == null || batches.Count == 0)
            {
                MessageBox.Show(this, "暂无测智历史记录。\n完成一次测智（或手动停止并产生部分结果）后会自动保存最近 2 个批次。",
                    "测智历史记录", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string html = IntelGalleryHtml.Build(batches);
            string err;
            if (!IntelGalleryHtml.OpenInAppWindow(html, "CodexPanel-intel-history-", _svc.DataDir, out err))
            {
                MessageBox.Show(this, "打开历史画廊失败：" + err, "测智历史记录", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        IntelHistoryBatch BuildGalleryBatch(IEnumerable<IntelResultRecord> recs, bool single)
        {
            var batch = new IntelHistoryBatch
            {
                Id = Guid.NewGuid().ToString("N"),
                Time = (_runStartedAt == DateTime.MinValue ? DateTime.Now : _runStartedAt).ToString("yyyy-MM-dd HH:mm:ss"),
                Mode = _runMode ?? (CurrentIntelModeKey()),
                ModeLabel = string.IsNullOrEmpty(_runModeLabel) ? IntelModeDisplayName(_runMode ?? CurrentIntelModeKey()) : _runModeLabel,
                Model = _runModel ?? "",
                Effort = _runEffort ?? "",
                Concurrency = _runConcurrency > 0 ? _runConcurrency : 1,
                CreatedTicks = DateTime.UtcNow.Ticks,
                Results = new List<IntelHistoryResult>()
            };
            foreach (var rec in recs)
            {
                if (rec == null) continue;
                batch.Results.Add(new IntelHistoryResult
                {
                    Label = rec.Label ?? "",
                    Email = "",
                    Plan = rec.Plan ?? "",
                    TestMode = rec.TestMode ?? "",
                    Ok = rec.Ok,
                    Verdict = rec.Verdict ?? "",
                    VerdictLabel = rec.VerdictLabel ?? "",
                    PowLabel = rec.PowLabel ?? "",
                    Model = rec.Model ?? "",
                    ModelsPreview = rec.ModelsPreview ?? "",
                    Reply = rec.Reply ?? "",
                    SvgCode = CompactSvgForHistory(rec.Reply, rec.SvgCode),
                    SvgElements = rec.SvgElements,
                    SvgGradeLabel = rec.SvgGradeLabel ?? "",
                    InputTokens = rec.InputTokens,
                    OutputTokens = rec.OutputTokens,
                    ReasoningTokens = rec.ReasoningTokens,
                    LatencyMs = rec.LatencyMs,
                    Detail = rec.Detail ?? "",
                    LogicPassed = rec.LogicPassed,
                    LogicAnswer = rec.LogicAnswer ?? ""
                });
            }
            return batch;
        }

        void PlaySelectedAnimation()
        {
            if (_grid == null || _grid.CurrentRow == null)
            {
                MessageBox.Show(this, "请先选中一个已完成的测智结果。", "播放动画", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string lbl = LabelOfRow(_grid.CurrentRow.Index);
            IntelResultRecord rec;
            if (string.IsNullOrEmpty(lbl) || !_records.TryGetValue(lbl, out rec) || rec == null)
            {
                MessageBox.Show(this, "当前行没有可播放的结果。", "播放动画", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string probe = (rec.Reply ?? "") + " " + (rec.SvgCode ?? "");
            if (probe.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) < 0 &&
                probe.IndexOf("<html", StringComparison.OrdinalIgnoreCase) < 0 &&
                probe.IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase) < 0)
            {
                MessageBox.Show(this, "当前结果没有可渲染的 HTML/SVG 动画。", "播放动画", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var batch = BuildGalleryBatch(new List<IntelResultRecord> { rec }, true);
            string html = IntelGalleryHtml.Build(new List<IntelHistoryBatch> { batch });
            string err;
            if (!IntelGalleryHtml.OpenInAppWindow(html, "CodexPanel-intel-preview-", _svc.DataDir, out err))
                MessageBox.Show(this, "打开动画预览失败：" + err, "播放动画", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        void EditSelectedAccountTags()
        {
            if (_grid == null || _grid.CurrentRow == null)
            {
                MessageBox.Show(this, "请先选中一个账号行。", "添加标签", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string lbl = LabelOfRow(_grid.CurrentRow.Index);
            AccountSnapshot snap;
            if (string.IsNullOrEmpty(lbl) || !_byLabel.TryGetValue(lbl, out snap) || snap == null)
            {
                MessageBox.Show(this, "当前行没有对应的账号存档。", "添加标签", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var existing = _svc.GetAllTagCounts(_byLabel.Values.ToList()).Select(kv => kv.Key).ToList();
            string init = snap.Meta != null ? (snap.Meta.Tag ?? "") : "";
            List<string> tags;
            string mode;
            if (DarkDialogs.PromptBatchTags(FindForm(), "账号：" + snap.Label + "（" + snap.EmailText + "）", existing, init, out tags, out mode))
            {
                _svc.BatchUpdateTags(new List<AccountSnapshot> { snap }, tags, mode);
                if (_onAccountsUpdated != null) _onAccountsUpdated();
                RefreshSelectedPreview();
            }
        }

        void OpenBrowserGallery()
        {
            _autoPlayedForRun = true;
            var doneList = _records.Values.Where(r => r.Verdict != "idle" && r.Verdict != "running" && !string.IsNullOrEmpty(r.Verdict)).ToList();
            if (doneList.Count == 0)
            {
                MessageBox.Show(this, "当前暂无已完成的测智结果。\n请先勾选账号并点击「开始测智」，完成后即可在独立窗口中并排查看所有画作与推理结果。",
                    "浏览器画廊对比", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var batch = BuildGalleryBatch(doneList, false);
            string html = IntelGalleryHtml.Build(new List<IntelHistoryBatch> { batch });
            string err;
            if (!IntelGalleryHtml.OpenInAppWindow(html, "CodexPanel-intel-gallery-", _svc.DataDir, out err))
                MessageBox.Show(this, "打开画廊失败：" + err, "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        static bool HasRenderableAnimation(IntelResultRecord rec)
        {
            if (rec == null) return false;
            string p = (rec.Reply ?? "") + " " + (rec.SvgCode ?? "");
            return p.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   p.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   p.IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void MaybeAutoOpenPlayback()
        {
            if (_kind != "intel" || _autoPlayedForRun || IsDisposed || Disposing || _runLabels == null) return;
            var results = new List<IntelResultRecord>();
            foreach (var lbl in _runLabels)
            {
                IntelResultRecord rec;
                if (string.IsNullOrEmpty(lbl) || !_records.TryGetValue(lbl, out rec) || rec == null) continue;
                if (!rec.Ok || !string.Equals(rec.TestMode ?? "", "pelican", StringComparison.OrdinalIgnoreCase)) continue;
                if (!HasRenderableAnimation(rec)) continue;
                results.Add(rec);
            }
            if (results.Count == 0) return;
            _autoPlayedForRun = true;
            var batch = BuildGalleryBatch(results, false);
            string html = IntelGalleryHtml.Build(new List<IntelHistoryBatch> { batch });
            string err;
            // 测智批次结束后自动打开动图画廊；每批只尝试一次，失败不打断结果展示。
            try { IntelGalleryHtml.OpenInAppWindow(html, "CodexPanel-intel-autoplay-", _svc.DataDir, out err); } catch { }
        }

        // 仅用于自动化截图自检：注入一份高质量鹈鹕 SVG 演示样本，确保画布与预览零遮挡
        public void SeedDemoIntelResults()
        {
            if (_kind != "intel" || _targets.Count == 0) return;
            string demoSvg =
                "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 600 400\">" +
                "<rect width=\"600\" height=\"400\" rx=\"16\" fill=\"#0F172A\"/>" +
                "<line x1=\"40\" y1=\"340\" x2=\"560\" y2=\"340\" stroke=\"#334155\" stroke-width=\"3\" stroke-dasharray=\"10 8\"/>" +
                "<circle cx=\"190\" cy=\"285\" r=\"52\" fill=\"none\" stroke=\"#38BDF8\" stroke-width=\"6\"/>" +
                "<circle cx=\"190\" cy=\"285\" r=\"8\" fill=\"#38BDF8\"/>" +
                "<circle cx=\"410\" cy=\"285\" r=\"52\" fill=\"none\" stroke=\"#38BDF8\" stroke-width=\"6\"/>" +
                "<circle cx=\"410\" cy=\"285\" r=\"8\" fill=\"#38BDF8\"/>" +
                "<path d=\"M190 285 L285 285 L350 205 L235 205 Z\" fill=\"none\" stroke=\"#10B981\" stroke-width=\"6\" stroke-linejoin=\"round\"/>" +
                "<path d=\"M350 205 L410 285 M350 205 L368 168 L398 165\" fill=\"none\" stroke=\"#10B981\" stroke-width=\"6\" stroke-linecap=\"round\"/>" +
                "<path d=\"M235 205 L220 178 M204 178 L242 178\" stroke=\"#94A3B8\" stroke-width=\"6\" stroke-linecap=\"round\"/>" +
                "<ellipse cx=\"268\" cy=\"158\" rx=\"58\" ry=\"36\" fill=\"#F8FAFC\"/>" +
                "<path d=\"M230 155 Q272 132 308 166 Q272 184 226 172 Z\" fill=\"#CBD5E1\"/>" +
                "<circle cx=\"318\" cy=\"112\" r=\"24\" fill=\"#F8FAFC\"/>" +
                "<circle cx=\"324\" cy=\"106\" r=\"4\" fill=\"#0F172A\"/>" +
                "<path d=\"M338 106 L446 118 L342 126 Z\" fill=\"#F59E0B\"/>" +
                "<path d=\"M342 122 Q390 162 436 120 Z\" fill=\"#FBBF24\"/>" +
                "<path d=\"M262 192 L280 262 L298 285\" fill=\"none\" stroke=\"#F59E0B\" stroke-width=\"5\" stroke-linecap=\"round\"/>" +
                "<text x=\"24\" y=\"34\" fill=\"#94A3B8\" font-size=\"14\" font-family=\"Consolas\">Pelican SVG Preview · gpt-6.3-astra</text>" +
                "</svg>";

            int i = 0;
            foreach (var a in _targets)
            {
                IntelResultRecord rec;
                if (!_records.TryGetValue(a.Label, out rec)) continue;
                int rowIdx;
                if (!_rowByLabel.TryGetValue(a.Label, out rowIdx)) continue;
                if (i == 0)
                {
                    rec.Verdict = "clean"; rec.Model = "gpt-6.3-astra";
                    rec.PowLabel = "0fffff"; rec.ReasoningTokens = 468; rec.OutputTokens = 1320;
                    rec.LatencyMs = 4200; rec.SvgCode = demoSvg; rec.SvgElements = 22;
                    rec.Detail = "已完成 · 22 图元 · 4.2s";
                    _grid.Rows[rowIdx].Cells[2].Value = "gpt-6.3-astra · R:468 / O:1320";
                    _grid.Rows[rowIdx].Cells[3].Value = rec.Detail;
                }
                else if (i == 1)
                {
                    rec.Verdict = "clean"; rec.Model = "gpt-6.3-astra";
                    rec.PowLabel = "0fffff"; rec.ReasoningTokens = 310; rec.OutputTokens = 890;
                    rec.LatencyMs = 3600; rec.SvgCode = demoSvg; rec.SvgElements = 14;
                    rec.Detail = "已完成 · 14 图元 · 3.6s";
                    _grid.Rows[rowIdx].Cells[2].Value = "gpt-6.3-astra · R:310 / O:890";
                    _grid.Rows[rowIdx].Cells[3].Value = rec.Detail;
                }
                else if (i == 2)
                {
                    rec.Verdict = "done"; rec.Model = "gpt-6.3-astra";
                    rec.PowLabel = "000320"; rec.ReasoningTokens = 48; rec.OutputTokens = 210;
                    rec.LatencyMs = 1900; rec.Detail = "已完成 · 5 图元 · 1.9s";
                    _grid.Rows[rowIdx].Cells[2].Value = "gpt-6.3-astra · R:48 / O:210";
                    _grid.Rows[rowIdx].Cells[3].Value = rec.Detail;
                }
                i++;
            }
            if (_grid.Rows.Count > 0)
            {
                _grid.CurrentCell = _grid.Rows[0].Cells[1];
                RefreshSelectedPreview();
            }
            _progress.SetProgress(3, Math.Max(3, _targets.Count), "演示预览 · 已选中「" + _targets[0].Label + "」展示鹈鹕 SVG 与推理指标", false);
        }

        void StartWorker()
        {
            if (_busy) return;
            var selectedTargets = _targets.Where(a => a != null && _checkedLabels.Contains(a.Label)).ToList();
            if (selectedTargets.Count == 0)
            {
                MessageBox.Show(this, "请至少勾选一个左侧账号后再开始执行。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // 客户端运行保护：即使窗口打开时已勾选，只要官方客户端正在使用当前登录账号，也不允许对它测智/唤醒。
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
                    foreach (var a in selectedTargets)
                    {
                        if (a.Info != null && string.Equals(a.Info.AccountId ?? "", protectedId, StringComparison.OrdinalIgnoreCase))
                        { skipped++; continue; }
                        filtered.Add(a);
                    }
                    if (skipped > 0)
                    {
                        selectedTargets = filtered;
                        if (selectedTargets.Count == 0)
                        {
                            MessageBox.Show(this,
                                "当前官方 Codex/ChatGPT 客户端正在运行，并使用所选账号。\n\n为避免与客户端并发使用同一账号（可能引发 Refresh Token 冲突、会话失效或风控），该账号已被保护，暂时不能进行测智/唤醒。\n\n请先关闭官方客户端后再试。",
                                "当前账号受保护", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            return;
                        }
                        _progress.SetProgress(0, Math.Max(1, selectedTargets.Count),
                            "官方客户端运行中：已自动跳过当前登录账号（受保护），继续处理其它账号", false);
                    }
                }
            }

            if (_kind == "intel" && CurrentIntelModeKey() == "custom" && string.IsNullOrWhiteSpace(_txtCustomPrompt.Text))
            {
                MessageBox.Show(this, "请先在上方「题目」框中输入要发送给模型的自定义 Prompt。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var payloadAccounts = new List<Dictionary<string, object>>();
            foreach (var a in selectedTargets)
            {
                var raw = _svc.ReadRawTokens(a.FilePath);
                string at = raw.ContainsKey("access_token") ? raw["access_token"] : "";
                string rt = raw.ContainsKey("refresh_token") ? raw["refresh_token"] : "";
                string idt = raw.ContainsKey("id_token") ? raw["id_token"] : "";
                if (string.IsNullOrEmpty(at) && string.IsNullOrEmpty(rt)) continue;
                var d = new Dictionary<string, object>();
                d["label"] = a.Label;
                d["email"] = a.Info != null ? (a.Info.Email ?? "") : "";
                d["account_id"] = a.Info != null ? (a.Info.AccountId ?? "") : "";
                d["access_token"] = at;
                d["refresh_token"] = rt;
                d["id_token"] = idt;
                payloadAccounts.Add(d);
            }
            if (payloadAccounts.Count == 0)
            {
                MessageBox.Show(this, "勾选的账号均缺少有效 Token，无法执行。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (_kind == "intel")
            {
                _runLabels = new List<string>();
                foreach (var d in payloadAccounts)
                {
                    string rl = Convert.ToString(d.ContainsKey("label") ? d["label"] : "") ?? "";
                    if (!string.IsNullOrEmpty(rl)) _runLabels.Add(rl);
                }
                _runMode = CurrentIntelModeKey();
                _runModeLabel = IntelModeDisplayName(_runMode);
                _runModel = _cmbModel != null && _cmbModel.SelectedIndex > 0 ? (_cmbModel.SelectedText ?? "自动默认") : "自动默认";
                _runEffort = _cmbEffort != null && _cmbEffort.SelectedIndex > 0 ? (_cmbEffort.SelectedText ?? "默认") : "默认";
                _runConcurrency = _numConcurrency != null ? _numConcurrency.Value : 1;
                _runStartedAt = DateTime.Now;
                _runHistorySaved = false;
                _autoPlayedForRun = false;
                // 新批次只观察本次勾选的账号；重置这些账号的旧结果，避免历史批次串入上一轮数据。
                foreach (var lbl in _runLabels)
                {
                    AccountSnapshot ss;
                    if (!_byLabel.TryGetValue(lbl, out ss)) continue;
                    _rowStartedAt.Remove(lbl);
                    _records[lbl] = new IntelResultRecord
                    {
                        Label = lbl,
                        Email = PrivacyHelper.MaskEmail(ss.EmailText, _svc.Settings.PrivacyMode),
                        Plan = ss.PlanText
                    };
                }
            }

            var opts = new Dictionary<string, object>();
            int conc = _numConcurrency != null ? _numConcurrency.Value : 2;
            opts["concurrency"] = conc;
            opts["workers"] = conc;
            opts["delay_min"] = _numDelay.Value;
            opts["delay_max"] = _numDelay.Value + (_numDelay.Value > 0 ? 2 : 0);
            opts["circuit_breaker_limit"] = _svc.Settings.CircuitBreakerLimit;
            if (_kind == "intel")
            {
                string mk = CurrentIntelModeKey();
                opts["test_mode"] = mk;
                // 鹈鹕是完整 HTML/SVG 2D 动画，高推理强度可能超过 10 分钟；单独给 1200 秒/次。逻辑/自定义 300 秒。
                opts["timeout"] = mk == "pow" ? 30 : (mk == "fingerprint" ? 120 : (mk == "pelican" ? 1200 : 300));
                if (_cmbModel != null && _cmbModel.SelectedIndex > 0) opts["model"] = _cmbModel.SelectedText;
                if (_cmbEffort != null && _cmbEffort.SelectedIndex > 0) opts["reasoning_effort"] = _cmbEffort.SelectedText;
                if (mk == "custom") opts["custom_prompt"] = _txtCustomPrompt.Text.Trim();
            }
            else
            {
                opts["timeout"] = 30;
                opts["wake_mode"] = _cmbMode.SelectedIndex == 1 ? "refresh_only" : "ping";
                if (_cmbModel != null && _cmbModel.SelectedIndex > 0 && _cmbMode.SelectedIndex == 0)
                    opts["model"] = _cmbModel.SelectedText;
            }

            var pool = new List<string>();
            foreach (var rawLine in (_svc.Settings.ProxyPoolText ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string ln = rawLine.Trim();
                if (ln.Length > 0 && !ln.StartsWith("#")) pool.Add(ln);
            }
            if (pool.Count > 0) opts["proxy_pool"] = pool;

            var req = new Dictionary<string, object>();
            req["op"] = _kind == "intel" ? "probe_intelligence" : "wake_accounts";
            req["accounts"] = payloadAccounts;
            req["proxy"] = _txtProxy.Text.Trim();
            req["use_system_proxy"] = _svc.Settings.UseSystemProxy;
            req["options"] = opts;
            string json = _svc.SerializeJson(req);

            _done = 0; _okCount = 0; _total = payloadAccounts.Count;
            SetBusy(true);
            _progress.SetProgress(0, _total, "正在启动协议助手（0 / " + _total + "）…", false);

            var th = new Thread(delegate() { RunHelper(json); }) { IsBackground = true };
            th.Start();
        }

        void StopWorker()
        {
            Process p;
            lock (_lock) { p = _proc; }
            if (p != null) CodexService.KillProcessTree(p);
        }

        void RunHelper(string jsonPayload)
        {
            string fatalErr = "";
            try
            {
                string script = _svc.FindHelperScript();
                if (script == null) { fatalErr = "找不到 helper\\codexpanel_helper.py"; return; }
                string perr;
                var proc = _svc.StartPythonHelper(script, out perr);
                if (proc == null) { fatalErr = "启动 Python 失败（需 Python 3.10+ 及 curl_cffi、pyotp）"; return; }

                lock (_lock) { _proc = proc; }
                using (proc)
                {
                    proc.ErrorDataReceived += delegate { };
                    proc.BeginErrorReadLine();
                    byte[] bytes = new UTF8Encoding(false).GetBytes(jsonPayload);
                    proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                    proc.StandardInput.BaseStream.Flush();
                    proc.StandardInput.Close();

                    string line;
                    while ((line = proc.StandardOutput.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        HandleLine(line);
                    }
                    proc.WaitForExit(10000);
                }
            }
            catch (Exception ex) { fatalErr = ex.Message; }
            finally
            {
                lock (_lock) { _proc = null; }
                Ui(delegate
                {
                    SetBusy(false);
                    if (_kind == "intel")
                    {
                        try { SaveIntelHistory(); } catch { }
                    }
                    if (!string.IsNullOrEmpty(fatalErr))
                        _progress.SetProgress(_done, Math.Max(1, _total), "失败：" + fatalErr, true);
                    else
                        _progress.SetProgress(_total, Math.Max(1, _total),
                            (_kind == "intel" ? "测智完成" : "唤醒完成") + " · 成功 " + _okCount + " / " + _total, _okCount < _total);
                    if (_onAccountsUpdated != null) _onAccountsUpdated();
                    if (_kind == "intel") MaybeAutoOpenPlayback();
                });
            }
        }

        void HandleLine(string line)
        {
            Dictionary<string, object> ev;
            try { ev = _svc.DeserializeDict(line); } catch { return; }
            if (ev == null) return;
            string type = CodexService.Str(ev, "type") ?? "";

            if (type == "fatal")
            {
                string err = CodexService.Str(ev, "error") ?? "未知错误";
                Ui(delegate { _progress.SetProgress(_done, Math.Max(1, _total), "错误：" + err, true); });
                return;
            }
            if (type == "circuit_break")
            {
                string reason = CodexService.Str(ev, "reason") ?? "触发防风控熔断";
                Ui(delegate { _progress.SetProgress(_done, Math.Max(1, _total), "⚡ " + reason, true); });
                return;
            }
            if (type == "progress" || type == "stage")
            {
                string stage = CodexService.Str(ev, "stage") ?? "";
                string email = CodexService.Str(ev, "email") ?? "";
                string lbl = CodexService.Str(ev, "label") ?? "";
                Ui(delegate
                {
                    int c = _numConcurrency != null ? _numConcurrency.Value : 1;
                    string cTag = c > 1 ? ("[" + c + "并发] ") : "";
                    _progress.SetProgress(_done, Math.Max(1, _total),
                        cTag + "处理中 (" + Math.Min(_total, _done + 1) + "/" + _total + ") · " + PrivacyHelper.MaskEmail(email, _svc.Settings.PrivacyMode) + " · " + stage, false);
                    int ridx;
                    if (!string.IsNullOrEmpty(lbl) && _rowByLabel.TryGetValue(lbl, out ridx) && ridx >= 0 && ridx < _grid.Rows.Count)
                    {
                        if (_kind == "intel")
                        {
                            IntelResultRecord rrec;
                            if (_records.TryGetValue(lbl, out rrec) && rrec != null)
                            {
                                rrec.Verdict = "running";
                                rrec.RunningStage = stage;
                                DateTime started;
                                if (!_rowStartedAt.TryGetValue(lbl, out started)) { started = DateTime.Now; _rowStartedAt[lbl] = started; }
                                _grid.Rows[ridx].Cells[3].Value = "执行中 · " + stage + " · " + FormatElapsed(DateTime.Now - started);
                            }
                            else _grid.Rows[ridx].Cells[3].Value = "执行中 · " + stage;
                        }
                        else
                        {
                            IntelResultRecord rec;
                            if (_records.TryGetValue(lbl, out rec)) rec.Verdict = "running";
                            _grid.Rows[ridx].Cells[3].Value = "● 唤醒中…";
                            _grid.Rows[ridx].Cells[5].Value = stage;
                        }
                        _grid.InvalidateRow(ridx);
                    }
                });
                return;
            }
            if (type == "result")
            {
                Ui(delegate { ApplyResult(ev); });
            }
        }

        void ApplyResult(Dictionary<string, object> ev)
        {
            string lbl = CodexService.Str(ev, "label") ?? "";
            bool ok = CodexService.BoolVal(ev, "ok", false);
            _done++;
            if (ok) _okCount++;

            AccountSnapshot snap;
            if (_byLabel.TryGetValue(lbl, out snap))
            {
                string newAt = CodexService.Str(ev, "refreshed_access_token") ?? "";
                if (!string.IsNullOrEmpty(newAt))
                {
                    _svc.UpdateSnapshotTokens(snap.FilePath,
                        CodexService.Str(ev, "refreshed_id_token") ?? "",
                        newAt,
                        CodexService.Str(ev, "refreshed_refresh_token") ?? "");
                }

                if (_kind == "wake")
                {
                    double? u5 = ev.ContainsKey("five_hour_used") && ev["five_hour_used"] != null ? (double?)CodexService.Num(ev["five_hour_used"]) : null;
                    double? uw = ev.ContainsKey("weekly_used") && ev["weekly_used"] != null ? (double?)CodexService.Num(ev["weekly_used"]) : null;
                    _svc.UpdateQuotaAndStatus(snap.MetaKey, u5, CodexService.Str(ev, "five_hour_resets_at") ?? "",
                        uw, CodexService.Str(ev, "weekly_resets_at") ?? "",
                        CodexService.Str(ev, "subscription_until") ?? "",
                        CodexService.Str(ev, "auth_status") ?? "",
                        CodexService.Str(ev, "wake_detail") ?? "");
                }
            }

            int rowIdx;
            if (_rowByLabel.TryGetValue(lbl, out rowIdx) && rowIdx >= 0 && rowIdx < _grid.Rows.Count)
            {
                var row = _grid.Rows[rowIdx];
                if (_kind == "intel")
                {
                    IntelResultRecord rec;
                    if (!_records.TryGetValue(lbl, out rec)) { rec = new IntelResultRecord { Label = lbl }; _records[lbl] = rec; }

                    rec.Ok = ok;
                    rec.TestMode = CodexService.Str(ev, "test_mode") ?? CurrentIntelModeKey();
                    rec.Verdict = CodexService.Str(ev, "verdict") ?? (ok ? "clean" : "error");
                    rec.VerdictLabel = CodexService.Str(ev, "verdict_label") ?? (ok ? "满血纯净" : "检测失败");
                    string plan = (CodexService.Str(ev, "plan") ?? "").ToUpperInvariant();
                    if (!string.IsNullOrEmpty(plan)) rec.Plan = plan;
                    rec.PowLabel = CodexService.Str(ev, "pow_label") ?? (CodexService.Str(ev, "pow_difficulty") ?? "—");
                    rec.Model = CodexService.Str(ev, "deep_model") ?? "";
                    rec.ModelsPreview = CodexService.Str(ev, "models_preview") ?? "";
                    rec.Reply = CodexService.Str(ev, "deep_reply") ?? "";
                    rec.SvgCode = CodexService.Str(ev, "svg_code") ?? "";
                    rec.SvgElements = CodexService.IntVal(ev, "svg_elements", 0);
                    rec.SvgGradeLabel = CodexService.Str(ev, "svg_grade_label") ?? "";
                    rec.InputTokens = CodexService.IntVal(ev, "input_tokens", 0);
                    rec.OutputTokens = CodexService.IntVal(ev, "output_tokens", 0);
                    rec.ReasoningTokens = CodexService.IntVal(ev, "reasoning_tokens", 0);
                    rec.LatencyMs = CodexService.IntVal(ev, "latency_ms", 0);
                    rec.Detail = CodexService.Str(ev, "detail") ?? "";
                    if (ev.ContainsKey("logic_passed") && ev["logic_passed"] != null)
                    {
                        try { rec.LogicPassed = Convert.ToBoolean(ev["logic_passed"]); } catch { }
                    }
                    rec.LogicAnswer = CodexService.Str(ev, "logic_answer") ?? "";
                    if (rec.TestMode == "fingerprint" && snap != null)
                    {
                        try
                        {
                            if (ok && !string.IsNullOrEmpty(rec.Verdict))
                            {
                                _svc.UpdateFingerprintHealth(snap.MetaKey, rec.Verdict, rec.VerdictLabel, rec.Model,
                                    CodexService.Str(ev, "requested_model") ?? "", rec.Detail);
                                if (snap.Meta != null && snap.Meta.QuickStatus == "rate_limited")
                                {
                                    // 指纹采样已经成功，之前的限流状态解除，交由本次指纹结论接管显示。
                                    _svc.UpdateQuickHealth(snap.MetaKey, "", "", "", "", "", "", "");
                                }
                            }
                            else if (!ok && rec.Verdict == "rate_limited")
                            {
                                string rateDetail = !string.IsNullOrEmpty(rec.Detail) ? ("指纹采样限流：" + rec.Detail) : "指纹采样返回模型容量不足（Selected model is at capacity）";
                                _svc.UpdateQuickHealth(snap.MetaKey, "rate_limited", "限流", rateDetail,
                                    snap.Meta != null ? (snap.Meta.QuickPow ?? "") : "",
                                    snap.Meta != null ? (snap.Meta.QuickTurnstile ?? "") : "",
                                    snap.Meta != null ? (snap.Meta.QuickPersona ?? "") : "",
                                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                                // 清除之前缓存的指纹结论，避免旧的满血/疑似改派盖住“限流”。
                                _svc.UpdateFingerprintHealth(snap.MetaKey, "", "", "", "", "");
                            }
                        }
                        catch { }
                    }

                    string col2 = rec.TestMode == "fingerprint" && !string.IsNullOrEmpty(rec.Model)
                        ? ("指纹: " + rec.Model)
                        : (!string.IsNullOrEmpty(rec.Model)
                        ? rec.Model
                        : rec.PowLabel);
                    string stateStr;
                    if (rec.TestMode == "fingerprint" && !string.IsNullOrEmpty(rec.VerdictLabel))
                        stateStr = rec.VerdictLabel;
                    else
                        stateStr = !ok
                            ? (rec.Verdict == "rate_limited" ? "429 达上限" : (rec.Verdict == "expired" ? "授权过期" : "失败"))
                            : (rec.TestMode == "fingerprint"
                                ? "指纹完成"
                                : (rec.SvgElements > 0 ? ("完成 · " + rec.SvgElements + " 图元") : "完成"));
                    string col3 = stateStr +
                        (rec.LatencyMs > 0 ? (" · 耗时 " + (rec.LatencyMs / 1000.0).ToString("0.0") + "s") : "") +
                        ((rec.ReasoningTokens > 0 || rec.OutputTokens > 0)
                            ? (" · Token 推理 " + rec.ReasoningTokens + " / 输出 " + rec.OutputTokens)
                            : "");
                    if (!ok && !string.IsNullOrEmpty(rec.Detail)) col3 += " (" + rec.Detail + ")";

                    row.Cells[1].Value = rec.Label + " [" + rec.Plan + "]";
                    row.Cells[2].Value = col2;
                    row.Cells[3].Value = col3;
                    row.Cells[3].ToolTipText = col3;
                    _grid.InvalidateRow(rowIdx);

                    // 选中首个完成项或当前正在查看的行，即时刷新右侧 SVG/详情画布
                    if (_done == 1 || (_grid.CurrentRow != null && _grid.CurrentRow.Index == rowIdx))
                    {
                        _grid.CurrentCell = row.Cells[1];
                        RefreshSelectedPreview();
                    }
                }
                else
                {
                    bool refreshed = CodexService.BoolVal(ev, "token_refreshed", false);
                    string wakeDetail = CodexService.Str(ev, "wake_detail") ?? "";
                    string reset5h = CodexService.Str(ev, "five_hour_resets_at") ?? "";
                    string evPlan = (CodexService.Str(ev, "plan") ?? "").Trim().ToLowerInvariant();
                    string snapPlan = snap != null && snap.Info != null ? (snap.Info.Plan ?? "").Trim().ToLowerInvariant() : "";
                    string planForKey = !string.IsNullOrEmpty(evPlan) ? evPlan : snapPlan;
                    bool has5h = planForKey != "free" && planForKey != "pro";
                    string u5Txt = has5h && ev.ContainsKey("five_hour_used") && ev["five_hour_used"] != null
                        ? (Math.Round(Math.Max(0, Math.Min(100, 100.0 - CodexService.Num(ev["five_hour_used"])))).ToString("0") + "%")
                        : "—";
                    string cd = has5h ? FormatShortCountdown(reset5h) : "";
                    string qDisp = u5Txt + (string.IsNullOrEmpty(cd) ? "" : (" · " + cd));
                    string stCode = CodexService.Str(ev, "auth_status") ?? "";

                    IntelResultRecord rec;
                    if (!_records.TryGetValue(lbl, out rec)) { rec = new IntelResultRecord { Label = lbl }; _records[lbl] = rec; }
                    rec.Verdict = ok ? "ok" : (stCode == "quota_exhausted" ? "quota_exhausted" : (stCode == "rate_limited" ? "rate_limited" : "error"));

                    row.Cells[2].Value = refreshed ? "已续期 ✓" : "保持有效";
                    row.Cells[3].Value = ok ? "✓ 唤醒成功" : (stCode == "quota_exhausted" ? "额度已用尽" : (stCode == "rate_limited" ? "429 模型限流" : "唤醒失败"));
                    row.Cells[4].Value = qDisp;
                    row.Cells[5].Value = wakeDetail;
                    _grid.InvalidateRow(rowIdx);
                }
            }
            _progress.SetProgress(_done, Math.Max(1, _total),
                "已完成 " + _done + " / " + _total + " · 成功 " + _okCount, _done > _okCount);
        }

        public static string FormatShortCountdown(string resetsAt)
        {
            if (string.IsNullOrWhiteSpace(resetsAt)) return "";
            DateTime targetUtc;
            double epochSec;
            if (double.TryParse(resetsAt.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out epochSec) && epochSec > 1000000000)
            {
                targetUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(epochSec);
            }
            else
            {
                DateTimeOffset dto;
                if (!DateTimeOffset.TryParse(resetsAt.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out dto))
                    return "";
                targetUtc = dto.UtcDateTime;
            }
            TimeSpan ts = targetUtc - DateTime.UtcNow;
            if (ts.TotalSeconds <= 0) return "已重置";
            if (ts.TotalDays >= 1) return ((int)ts.TotalDays) + "d" + ts.Hours.ToString("00") + "h";
            if (ts.TotalHours >= 1) return ((int)ts.TotalHours) + "h" + ts.Minutes.ToString("00") + "m";
            return Math.Max(1, (int)Math.Ceiling(ts.TotalMinutes)) + "m";
        }

        void SetBusy(bool busy)
        {
            _busy = busy;
            if (busy && _kind == "intel")
            {
                if (_elapsedTimer == null)
                {
                    _elapsedTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                    _elapsedTimer.Tick += delegate { TickRunningElapsed(); };
                }
                _elapsedTimer.Start();
            }
            else if (_elapsedTimer != null)
            {
                _elapsedTimer.Stop();
            }
            _btnStart.Enabled = !busy;
            _btnStop.Enabled = busy;
            if (_cmbMode != null) _cmbMode.Enabled = !busy;
            if (_numConcurrency != null) _numConcurrency.Enabled = !busy;
            if (_numDelay != null) _numDelay.Enabled = !busy;
            if (_cmbModel != null && _kind == "intel") _cmbModel.Enabled = !busy && CurrentIntelModeKey() != "pow";
            if (_cmbEffort != null && _kind == "intel") _cmbEffort.Enabled = !busy && CurrentIntelModeKey() != "pow";
            if (_kind == "wake") SyncWakeModeUi();
        }

        static string FormatElapsed(TimeSpan span)
        {
            int sec = Math.Max(0, (int)span.TotalSeconds);
            return sec >= 60 ? (sec / 60).ToString("00") + ":" + (sec % 60).ToString("00") : (sec + "s");
        }

        void TickRunningElapsed()
        {
            if (!_busy || _kind != "intel" || _grid == null) return;
            DateTime now = DateTime.Now;
            foreach (var kv in _records)
            {
                var rec = kv.Value;
                if (rec == null || rec.Verdict != "running") continue;
                int ridx;
                if (!_rowByLabel.TryGetValue(kv.Key, out ridx) || ridx < 0 || ridx >= _grid.Rows.Count) continue;
                DateTime started;
                if (!_rowStartedAt.TryGetValue(kv.Key, out started)) started = now;
                _grid.Rows[ridx].Cells[3].Value = "执行中 · " + (rec.RunningStage ?? "") + " · " + FormatElapsed(now - started);
            }
        }

        void Ui(Action act)
        {
            if (IsDisposed) return;
            try { if (InvokeRequired) BeginInvoke(act); else act(); } catch { }
        }
    }
}
