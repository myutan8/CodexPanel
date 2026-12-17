// ExportDialog.cs —— 统一全格式导出中心（支持导出账号密码+2FA 多种文本/CSV，及各类授权文件格式）
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace CodexPanel
{
    internal sealed class ExportDialog : Form
    {
        readonly CodexService _svc;
        readonly List<AccountSnapshot> _selectedSnaps;
        readonly List<AccountSnapshot> _allSnaps;
        readonly List<LoginAccount> _selectedLogins;
        readonly List<LoginAccount> _allLogins;

        ModernButton _tabAuth;
        ModernButton _tabMaterial;
        DarkDropdown _cmbScope;
        DarkDropdown _cmbFormat;
        Label _lblDesc;
        Label _lblSummary;
        TextBox _txtPreview;
        ModernButton _btnCopy;
        ModernButton _btnSave;

        int _tab; // 0 = 授权文件, 1 = 账号密码/2FA
        int _unmatchedSelectedSnapCount;
        bool _hasSelectedScopeInMaterialTab;
        string _cachedOutput = "";
        int _cachedCount;

        static readonly string[] AuthFormats = new[]
        {
            "Cockpit Tools（扁平 JSON 数组）",
            "官方 auth.json（按标签分文件目录）",
            "sub2api 标准导入包（sub2api-data v1，直接导入后台）",
            "CPA / CLIProxyAPI（按账号分文件 .json 目录，推荐）",
            "CPA / CLIProxyAPI（JSON 单文件 / 数组）",
            "CPA 格式（每行一条 JSONL）",
            "Session JSON（accessToken / authProvider）",
            "Agent Identity JSON（兼容封装格式）",
            "Personal Access Token JSON（personal_access_token）",
            "Refresh Token JSON（{\"refresh_token\":...}）",
            "纯 refresh_token 清单（每行 rt_...）",
            "纯 AT 清单（每行一条 access_token）"
        };
        static readonly string[] AuthKeys = new[]
        {
            "cockpit", "official_dir", "sub2api", "cpa_dir", "cpa_json", "cpa_jsonl", "session_json", "agent_identity", "pat_json", "refresh_token_json", "refresh_tokens", "access_tokens"
        };

        static readonly string[] MaterialFormats = new[]
        {
            "纯 AT 清单（每行一条 access_token）",
            "仅已换绑新 2FA（邮箱----密码----新2FA）",
            "纯素材行（邮箱----密码----最新2FA）",
            "完整素材行（邮箱----密码----2FA----AT）",
            "带专属代理素材行（邮箱----密码----2FA----代理）",
            "导出 AT：Cockpit Tools（扁平 JSON 数组）",
            "导出 AT：Session JSON（accessToken 格式）",
            "导出 AT：sub2api 标准导入包（sub2api-data v1 · 仅含 AT）",
            "导出 AT：CPA / CLIProxyAPI（JSON · 仅含 AT）",
            "导出 AT：CPA 格式（JSONL · 仅含 AT）",
            "导出 AT：Personal Access Token JSON",
            "Excel CSV 表格（UTF-8 BOM，含换绑时间）"
        };
        static readonly string[] MaterialKeys = new[]
        {
            "mat_at_only", "mat_rebound", "mat_basic", "mat_with_at", "mat_with_proxy", "mat_cockpit_json", "mat_session_json", "mat_sub2api_json", "mat_cpa_json", "mat_cpa_jsonl", "mat_pat_json", "mat_csv"
        };

        public ExportDialog(CodexService svc, int initialTab,
            List<AccountSnapshot> selectedSnaps, List<AccountSnapshot> allSnaps,
            List<LoginAccount> selectedLogins, List<LoginAccount> allLogins)
        {
            _svc = svc;
            _selectedSnaps = selectedSnaps ?? new List<AccountSnapshot>();
            _allSnaps = allSnaps ?? new List<AccountSnapshot>();
            _allLogins = allLogins ?? _svc.LoadLoginAccounts();
            if (selectedLogins != null && selectedLogins.Count > 0)
            {
                _selectedLogins = selectedLogins;
                _hasSelectedScopeInMaterialTab = true;
            }
            else if (_selectedSnaps.Count > 0)
            {
                // 从主面板选中存档切到「导出账号密码/2FA」时，仅自动选中匹配到本地密码/2FA 的账号，纯令牌导入账号默认跳过不选中
                var loginByEmail = new Dictionary<string, LoginAccount>(StringComparer.OrdinalIgnoreCase);
                foreach (var l in _allLogins)
                {
                    if (l != null && !string.IsNullOrEmpty(l.Email)) loginByEmail[l.Email.Trim()] = l;
                }
                _selectedLogins = new List<LoginAccount>();
                var seenEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int unmatched = 0;
                foreach (var snap in _selectedSnaps)
                {
                    string em = snap != null && snap.Info != null ? (snap.Info.Email ?? "").Trim() : "";
                    LoginAccount matched;
                    if (!string.IsNullOrEmpty(em) && loginByEmail.TryGetValue(em, out matched))
                    {
                        if (seenEmails.Add(em)) _selectedLogins.Add(matched);
                    }
                    else
                    {
                        unmatched++;
                    }
                }
                _unmatchedSelectedSnapCount = unmatched;
                _hasSelectedScopeInMaterialTab = true;
            }
            else _selectedLogins = new List<LoginAccount>();

            Text = "导出中心 · 授权文件 / 账号密码 2FA";
            Theme.ApplyResponsiveWindowBounds(this, 820, 610, 680, 480);
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.BgCanvas;
            ForeColor = Theme.TextPrimary;
            Font = Theme.FBody;
            AutoScaleMode = AutoScaleMode.None;
            Theme.ApplyDarkTitleBar(this);
            Theme.ApplyDialogIcon(this);

            BuildUi();
            SwitchTab(initialTab);
        }

        void BuildUi()
        {
            var head = Theme.CreateDialogHeader(
                "导出中心",
                "支持全格式授权文件（Cockpit / Sub2API / CPA / Session / 官方 auth.json）与账号密码 / 最新 2FA / 纯 AT 导出",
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
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(54)));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(100)));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(24)));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // 1. 顶部圆角双页签条
            var tabInner = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.BgCard, Padding = new Padding(0), Margin = new Padding(0) };
            _tabAuth = new ModernButton("导出授权文件（auth.json / Cockpit / Sub2API 等）", ButtonVariant.Blue, 310) { CornerRadius = 7, Height = Theme.S(32), Margin = Theme.Pad(0, 0, 8, 0) };
            _tabMaterial = new ModernButton("导出账号密码 / 2FA / 纯 AT（TXT / JSON / CSV）", ButtonVariant.Secondary, 290) { CornerRadius = 7, Height = Theme.S(32), Margin = new Padding(0) };
            _tabAuth.Click += delegate { SwitchTab(0); };
            _tabMaterial.Click += delegate { SwitchTab(1); };
            tabInner.Controls.Add(_tabAuth);
            tabInner.Controls.Add(_tabMaterial);
            var tabCard = Theme.WrapRoundedBox(tabInner, Theme.BgCard, Theme.Border, 9, Theme.Pad(6, 5, 6, 5));
            tabCard.Margin = Theme.Pad(0, 0, 0, 8);
            root.Controls.Add(tabCard, 0, 0);

            // 2. 圆角配置选择卡
            var cfgInner = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 4,
                RowCount = 2,
                BackColor = Theme.BgCard,
                Margin = new Padding(0)
            };
            cfgInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            cfgInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
            cfgInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            cfgInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
            cfgInner.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(36)));
            cfgInner.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            cfgInner.Controls.Add(new Label { Text = "导出范围：", ForeColor = Theme.TextSecondary, AutoSize = true, Margin = Theme.Pad(0, 8, 6, 0) }, 0, 0);
            _cmbScope = new DarkDropdown { Dock = DockStyle.Fill, Margin = Theme.Pad(0, 2, 14, 2) };
            _cmbScope.SelectedIndexChanged += delegate { RebuildPreview(); };
            cfgInner.Controls.Add(_cmbScope, 1, 0);

            cfgInner.Controls.Add(new Label { Text = "导出格式：", ForeColor = Theme.TextSecondary, AutoSize = true, Margin = Theme.Pad(0, 8, 6, 0) }, 2, 0);
            _cmbFormat = new DarkDropdown { Dock = DockStyle.Fill, Margin = Theme.Pad(0, 2, 0, 2) };
            _cmbFormat.SelectedIndexChanged += delegate { RebuildPreview(); };
            cfgInner.Controls.Add(_cmbFormat, 3, 0);

            _lblDesc = new Label
            {
                Text = "",
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = Theme.Pad(0, 4, 0, 0)
            };
            cfgInner.Controls.Add(_lblDesc, 0, 1);
            cfgInner.SetColumnSpan(_lblDesc, 4);
            var cfgCard = Theme.WrapRoundedBox(cfgInner, Theme.BgCard, Theme.Border, 9, Theme.Pad(14, 10, 14, 8));
            cfgCard.Margin = Theme.Pad(0, 0, 0, 8);
            root.Controls.Add(cfgCard, 0, 1);

            // 3. 预览统计标题
            _lblSummary = new Label
            {
                Text = "导出内容预览：",
                ForeColor = Theme.TextSecondary,
                Font = Theme.FTiny,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft
            };
            root.Controls.Add(_lblSummary, 0, 2);

            // 4. 实时预览区（圆角现代终端卡片）
            _txtPreview = new TextBox
            {
                Multiline = true,
                MaxLength = 0,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Dock = DockStyle.Fill,
                BackColor = Theme.BgTerminal,
                ForeColor = Theme.FgTerminal,
                BorderStyle = BorderStyle.None,
                Font = Theme.FMonoSmall
            };
            var preShell = Theme.WrapRoundedBox(_txtPreview, Theme.BgTerminal, Theme.BorderStrong, 9, Theme.Pad(12, 10, 8, 10));
            preShell.Margin = Theme.Pad(0, 2, 0, 4);
            root.Controls.Add(preShell, 0, 3);

            // 5. 统一 Antigravity 底部操作栏
            var footer = Theme.CreateDialogFooter(62);
            var foot = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Theme.BgSidebar,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            foot.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var lblWarn = new Label
            {
                Text = "⚠ 导出为明文凭据（Token / 密码 / 2FA），请妥善保管并及时清理",
                ForeColor = Theme.Amber,
                Font = Theme.FTiny,
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = Theme.Pad(0, 0, 12, 0)
            };
            var btnFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                WrapContents = false,
                BackColor = Theme.BgSidebar,
                Padding = new Padding(0),
                Margin = new Padding(0)
            };
            _btnCopy = new ModernButton("复制到剪贴板", ButtonVariant.Secondary, 118) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
            _btnCopy.Click += delegate { DoCopy(); };
            _btnSave = new ModernButton("导出到文件…", ButtonVariant.Primary, 118) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
            _btnSave.Click += delegate { DoSave(); };
            var btnClose = new ModernButton("关闭", ButtonVariant.Secondary, 78) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
            btnClose.Click += delegate { Close(); };

            btnFlow.Controls.Add(_btnCopy);
            btnFlow.Controls.Add(_btnSave);
            btnFlow.Controls.Add(btnClose);
            foot.Controls.Add(lblWarn, 0, 0);
            foot.Controls.Add(btnFlow, 1, 0);
            footer.Controls.Add(foot);

            CancelButton = btnClose;
            Controls.Add(root);
            Controls.Add(head);
            Controls.Add(footer);
        }

        void SwitchTab(int tab)
        {
            _tab = tab;
            _tabAuth.Variant = tab == 0 ? ButtonVariant.Blue : ButtonVariant.Secondary;
            _tabMaterial.Variant = tab == 1 ? ButtonVariant.Blue : ButtonVariant.Secondary;

            if (tab == 0)
            {
                var scopes = new List<string>();
                if (_selectedSnaps.Count > 0) scopes.Add("当前选中切号存档（" + _selectedSnaps.Count + " 个）");
                scopes.Add("全部切号存档（" + _allSnaps.Count + " 个）");
                scopes.Add("仅有效完整存档（" + _allSnaps.Count(a => a.Info != null && a.Info.Valid) + " 个）");
                _cmbScope.SetItems(scopes, 0);
                _cmbFormat.SetItems(AuthFormats, 0); // 默认 Cockpit Tools 批量 JSON 数组
            }
            else
            {
                var scopes = new List<string>();
                if (_hasSelectedScopeInMaterialTab)
                {
                    if (_unmatchedSelectedSnapCount > 0)
                        scopes.Add("当前选中可导出（" + _selectedLogins.Count + " / " + _selectedSnaps.Count + " 个，已跳过仅令牌）");
                    else
                        scopes.Add("当前勾选 / 匹配邮箱（" + _selectedLogins.Count + " 个）");
                }
                scopes.Add("全部登录 / 2FA 账号（" + _allLogins.Count + " 个）");
                scopes.Add("仅已提取 AT 的账号（" + _allLogins.Count(a => !string.IsNullOrEmpty(a.AccessToken)) + " 个）");
                int reboundCnt = _allLogins.Count(a => !string.IsNullOrEmpty(a.LastRebindAt) || (a.Message ?? "").IndexOf("换绑成功", StringComparison.Ordinal) >= 0);
                scopes.Add("仅已换绑新 2FA 的账号（" + reboundCnt + " 个）");
                scopes.Add("仅未换绑 2FA 的账号（" + (_allLogins.Count - reboundCnt) + " 个）");
                _cmbScope.SetItems(scopes, 0);
                _cmbFormat.SetItems(MaterialFormats, 0);
            }
            RebuildPreview();
        }

        List<AccountSnapshot> ActiveSnapshots()
        {
            int idx = _cmbScope.SelectedIndex;
            bool hasSel = _selectedSnaps.Count > 0;
            if (hasSel && idx == 0) return _selectedSnaps;
            int offset = hasSel ? idx - 1 : idx;
            if (offset == 1) return _allSnaps.Where(a => a.Info != null && a.Info.Valid).ToList();
            return _allSnaps;
        }

        List<LoginAccount> ActiveLogins()
        {
            int idx = _cmbScope.SelectedIndex;
            bool hasSel = _hasSelectedScopeInMaterialTab;
            if (hasSel && idx == 0) return _selectedLogins;
            int offset = hasSel ? idx - 1 : idx;
            if (offset == 1) return _allLogins.Where(a => !string.IsNullOrEmpty(a.AccessToken)).ToList();
            if (offset == 2) return _allLogins.Where(a => !string.IsNullOrEmpty(a.LastRebindAt) || (a.Message ?? "").IndexOf("换绑成功", StringComparison.Ordinal) >= 0).ToList();
            if (offset == 3) return _allLogins.Where(a => string.IsNullOrEmpty(a.LastRebindAt) && (a.Message ?? "").IndexOf("换绑成功", StringComparison.Ordinal) < 0).ToList();
            return _allLogins;
        }

        string CurrentFormatKey()
        {
            int idx = Math.Max(0, _cmbFormat.SelectedIndex);
            if (_tab == 0) return idx < AuthKeys.Length ? AuthKeys[idx] : AuthKeys[0];
            return idx < MaterialKeys.Length ? MaterialKeys[idx] : MaterialKeys[0];
        }

        void RebuildPreview()
        {
            string key = CurrentFormatKey();
            if (_tab == 0)
            {
                var snaps = ActiveSnapshots();
                _cachedCount = snaps.Count;
                if (key == "official_dir" || key == "cpa_dir")
                {
                    bool isCpa = key == "cpa_dir";
                    _lblDesc.Text = isCpa
                        ? "严格按 CLIProxyAPI（CPA）官方规范，在目标目录下为每个账号生成独立 <标签>.json 文件（可直接放入 auth-dir）。"
                        : "会在目标目录下创建带时间戳的子目录，逐个复制为官方标准 <标签>.json 文件。";
                    _btnCopy.Enabled = false;
                    _btnSave.Text = "选择导出目录…";
                    var sb = new StringBuilder();
                    foreach (var a in snaps) sb.AppendLine("  • " + a.Label + ".json   (" + a.EmailText + " · " + a.PlanText + ")");
                    _cachedOutput = sb.ToString();
                    _lblSummary.Text = "待导出文件清单（共 " + snaps.Count + (isCpa ? " 个 CLIProxyAPI auth-dir JSON 文件）：" : " 个官方 auth.json 存档）：");
                    _txtPreview.Text = snaps.Count > 0 ? _cachedOutput : "（当前范围下没有可导出的切号存档）";
                }
                else
                {
                    _btnCopy.Enabled = snaps.Count > 0;
                    _btnSave.Text = "导出到文件…";
                    _cachedOutput = _svc.ExportBundleJson(snaps, key);
                    _lblDesc.Text = key == "sub2api" ? "严格兼容 Wei-Shaw/sub2api 标准导入格式（type=sub2api-data, version=1, proxies=[], platform=openai, type=oauth, chatgpt_account_id / client_id / expires_at）。"
                        : (key == "cockpit" ? "兼容 Cockpit Tools 标准扁平 JSON 数组（id_token / access_token / refresh_token / account_id / last_refresh / email / type=codex / expired / tags / account_name / account_structure / group）。"
                        : (key == "cpa_json" ? "严格兼容 CLIProxyAPI（CPA）官方字段（type=codex / id_token / access_token / refresh_token / account_id / last_refresh / email / expired / plan_type）；单号输出单对象，多号输出数组。"
                        : (key == "cpa_jsonl" ? "每行一条紧凑 JSON，字段与 CLIProxyAPI（CPA）官方规范完全一致（含 expired 与 plan_type）。"
                        : (key == "session_json" ? "标准 Session JSON（user.email / account.id / accessToken / authProvider=openai）。"
                        : (key == "pat_json" ? "个人访问令牌 JSON（personal_access_token / account_id）。"
                        : (key == "refresh_token_json" ? "Refresh Token JSON 对象（{\"refresh_token\":\"rt_...\"}）。"
                        : (key == "agent_identity" ? "兼容封装格式（auth_mode=agentIdentity + tokens，便于通用工具解析导入）。"
                        : (key == "refresh_tokens" ? "每行一条裸 refresh_token，可直接用于批量换取或迁移。"
                        : "每行一条纯 access_token（不含邮箱前缀），可直接粘贴导入。"))))))));
                    _lblSummary.Text = "内容预览（共 " + snaps.Count + " 个账号 · " + _cachedOutput.Length + " 字符）：";
                    _txtPreview.Text = _cachedOutput.Length > 12000 ? (_cachedOutput.Substring(0, 12000) + "\r\n…（预览已截断，复制/导出将包含完整内容）") : _cachedOutput;
                }
            }
            else
            {
                var logins = ActiveLogins();
                int cnt;
                _cachedOutput = CodexService.ExportLoginMaterials(logins, key, out cnt);
                _cachedCount = cnt;
                _btnCopy.Enabled = cnt > 0;
                bool isJson = key == "mat_cockpit_json" || key == "mat_session_json" || key == "mat_sub2api_json" || key == "mat_cpa_json" || key == "mat_pat_json";
                _btnSave.Text = key == "mat_csv" ? "导出 CSV 文件…" : (isJson ? "导出 JSON 文件…" : (key == "mat_cpa_jsonl" ? "导出 JSONL 文件…" : "导出 TXT 文件…"));
                _lblDesc.Text = key == "mat_at_only"
                    ? "仅导出纯 access_token（每行一条，不含邮箱前缀），方便直接粘贴到任意支持 AT 导入的工具。"
                    : (key == "mat_rebound"
                    ? "仅导出已完成 2FA 换绑的账号（自动写入最新 2FA 密钥：邮箱----密码----新2FA）。"
                    : (key == "mat_session_json" ? "将已提取的 AT 导出为标准 Session JSON（含 user.email / account.id / accessToken / authProvider）。"
                    : (key == "mat_cockpit_json" ? "将已提取的 AT 导出为 Cockpit Tools 扁平 JSON 数组（仅含 AT；id_token / refresh_token 为空，完整账号请用「导出授权文件」中的 Cockpit 格式）。"
                    : (key == "mat_sub2api_json" ? "严格兼容 Sub2API sub2api-data v1 导入包（type=oauth，无 RT 自动附带 expires_at + auto_pause_on_expired=true）。"
                    : (key == "mat_cpa_json" ? "按 CLIProxyAPI（CPA）官方字段导出 JSON（含 expired / plan_type；仅含 AT 无 RT，完整账号请用「导出授权文件」）。"
                    : (key == "mat_cpa_jsonl" ? "按 CLIProxyAPI（CPA）官方字段导出 JSONL（含 expired / plan_type；仅含 AT 无 RT）。"
                    : (key == "mat_pat_json" ? "将已提取的 AT 导出为 personal_access_token JSON。"
                    : (key == "mat_csv" ? "带 UTF-8 BOM 的标准 CSV 表格，Excel 双击打开不乱码，包含邮箱/密码/最新2FA/换绑时间/AT/代理。"
                    : "标准文本行格式（始终包含最新 2FA 密钥），可直接粘贴导入或备份。"))))))));
                bool showingFilteredSnapScope = _hasSelectedScopeInMaterialTab && _cmbScope.SelectedIndex == 0 && _unmatchedSelectedSnapCount > 0;
                _lblSummary.Text = showingFilteredSnapScope
                    ? ("内容预览（共 " + cnt + " 条 · 已自动跳过 " + _unmatchedSelectedSnapCount + " 个仅令牌账号，无本地密码/2FA）：")
                    : ("内容预览（共 " + cnt + " 条素材记录）：");
                _txtPreview.Text = cnt > 0
                    ? (_cachedOutput.Length > 12000 ? (_cachedOutput.Substring(0, 12000) + "\r\n…（预览已截断）") : _cachedOutput)
                    : (showingFilteredSnapScope
                        ? ("（当前选中的 " + _selectedSnaps.Count + " 个账号均为仅令牌导入，无本地密码/2FA，已自动跳过；\r\n如需导出 Token 请切换上方「导出授权文件」页签，或在上方「导出范围」选择「全部登录 / 2FA 账号」）")
                        : "（当前范围下没有可导出的登录/2FA 账号；可先在「提AT/改2fa」或主界面「+ 导入」导入账号密码与 2FA）");
            }
        }

        void DoCopy()
        {
            if (string.IsNullOrEmpty(_cachedOutput) || _cachedCount == 0) return;
            try
            {
                Clipboard.SetText(_cachedOutput);
                _btnCopy.Text = "已复制 " + _cachedCount + " 条 ✓";
                var t = new Timer { Interval = 1600 };
                t.Tick += delegate
                {
                    t.Stop();
                    t.Dispose();
                    if (!_btnCopy.IsDisposed) _btnCopy.Text = "复制到剪贴板";
                };
                t.Start();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "复制失败：" + ex.Message, "导出中心", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        void DoSave()
        {
            string key = CurrentFormatKey();
            if (_cachedCount == 0)
            {
                MessageBox.Show(this, "当前范围下没有可导出的数据。", "导出中心", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (_tab == 0 && (key == "official_dir" || key == "cpa_dir"))
            {
                bool isCpa = key == "cpa_dir";
                using (var dlg = new FolderBrowserDialog { Description = isCpa ? "选择导出目录（将新建带时间戳的子目录存放 CLIProxyAPI 分账号 .json 文件）" : "选择导出目录（将新建带时间戳的子目录存放官方 auth.json 文件）" })
                {
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    try
                    {
                        string prefix = isCpa ? "CodexPanel-cpa-" : "CodexPanel-export-";
                        string sub = Path.Combine(dlg.SelectedPath, prefix + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                        int n = 0;
                        if (isCpa)
                        {
                            _svc.ExportCpaFolder(ActiveSnapshots(), sub, out n);
                            MessageBox.Show(this, "已导出 " + n + " 个 CLIProxyAPI（CPA）账号文件到：\n" + sub + "\n\n可直接复制到 CLIProxyAPI 的 auth-dir 目录中使用。", "导出完成",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }
                        else
                        {
                            Directory.CreateDirectory(sub);
                            foreach (var a in ActiveSnapshots())
                            {
                                if (File.Exists(a.FilePath))
                                {
                                    File.Copy(a.FilePath, Path.Combine(sub, Path.GetFileName(a.FilePath)), true);
                                    n++;
                                }
                            }
                            MessageBox.Show(this, "已导出 " + n + " 个官方 auth.json 存档到：\n" + sub, "导出完成",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }
                        Close();
                    }
                    catch (Exception ex) { MessageBox.Show(this, "导出失败：" + ex.Message, "导出中心", MessageBoxButtons.OK, MessageBoxIcon.Error); }
                }
                return;
            }

            string ext = (key == "cockpit" || key == "sub2api" || key == "cpa_json" || key == "agent_identity" || key == "session_json" || key == "pat_json" || key == "refresh_token_json" ||
                          key == "mat_cockpit_json" || key == "mat_session_json" || key == "mat_sub2api_json" || key == "mat_cpa_json" || key == "mat_pat_json") ? "json"
                : ((key == "cpa_jsonl" || key == "mat_cpa_jsonl") ? "jsonl" : (key == "mat_csv" ? "csv" : "txt"));
            string filter = ext == "json" ? "JSON 文件 (*.json)|*.json"
                : (ext == "jsonl" ? "JSON Lines (*.jsonl)|*.jsonl"
                : (ext == "csv" ? "CSV 表格 (*.csv)|*.csv" : "文本文件 (*.txt)|*.txt"));
            using (var sfd = new SaveFileDialog
            {
                Filter = filter + "|所有文件 (*.*)|*.*",
                FileName = "codexpanel-" + key + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "." + ext
            })
            {
                if (sfd.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    Encoding enc = ext == "csv" ? (Encoding)new UTF8Encoding(true) : new UTF8Encoding(false);
                    File.WriteAllText(sfd.FileName, _cachedOutput, enc);
                    MessageBox.Show(this, "已导出 " + _cachedCount + " 条数据到：\n" + sfd.FileName, "导出完成",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    Close();
                }
                catch (Exception ex) { MessageBox.Show(this, "导出失败：" + ex.Message, "导出中心", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
        }
    }
}
