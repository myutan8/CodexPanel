// Views\InstancesView.cs —— 独立 CLI 实例管理（每个账号隔离 CODEX_HOME，防 Token 刷新竞争）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace CodexPanel
{
    internal sealed class InstancesView : UserControl
    {
        readonly CodexService _svc;
        readonly Action<string, Color> _toast;
        readonly Action _notifyGlobalRefresh;
        readonly Func<bool> _isOpsRunning;

        DarkDropdown _cmbSnapshots;
        DataGridView _grid;
        Label _lblCliPath;

        public int InstanceCount { get; private set; }

        public void RefreshCount()
        {
            InstanceCount = _svc.CountInstances();
        }

        public InstancesView(CodexService svc, Action<string, Color> toast, Action notifyGlobalRefresh, Func<bool> isOpsRunning = null)
        {
            _svc = svc;
            _toast = toast;
            _notifyGlobalRefresh = notifyGlobalRefresh;
            _isOpsRunning = isOpsRunning;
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
                RowCount = 4,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(18, 12, 18, 10)
            };
            Theme.EnableDoubleBuffer(root);
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(54)));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(68)));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(24)));

            // 1. Header
            var head = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas };
            head.Controls.Add(new Label { Text = "独立 CLI 实例", Font = Theme.FTitle, ForeColor = Theme.TextPrimary, AutoSize = true, Location = new Point(0, 0) });
            head.Controls.Add(new Label
            {
                Text = "为每个账号分配独立 CODEX_HOME（instances\\<标签>\\），直连官方 codex.exe、零网关零共享 Token，可同时多开多个不同账号",
                Font = Theme.FTiny,
                ForeColor = Theme.TextMuted,
                AutoSize = true,
                Location = new Point(2, Theme.S(30))
            });
            root.Controls.Add(head, 0, 0);

            // 2. 圆角操作卡（高度留足，彻底消除按钮底部裁切）
            var cardInner = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCard };
            var left = new FlowLayoutPanel { Dock = DockStyle.Left, AutoSize = true, WrapContents = false, BackColor = Theme.BgCard, Padding = Theme.Pad(0, 2, 0, 0) };
            left.Controls.Add(new Label { Text = "从存档启动：", ForeColor = Theme.TextSecondary, AutoSize = true, Margin = Theme.Pad(0, 7, 6, 0) });
            _cmbSnapshots = new DarkDropdown { Size = Theme.Sz(176, 32), Margin = Theme.Pad(0, 0, 8, 0) };
            var btnNewLaunch = new ModernButton("启动独立 CLI", ButtonVariant.Primary, 108) { Height = Theme.S(32), Margin = Theme.Pad(0, 0, 6, 0) };
            btnNewLaunch.Click += delegate
            {
                if (BlockIfOpsRunning("启动独立实例")) return;
                string label = _cmbSnapshots.SelectedText;
                if (string.IsNullOrEmpty(label)) { _toast("请先选择一个账号存档", Theme.Amber); return; }
                string msg;
                bool ok = _svc.LaunchInstance(FindForm(), label, out msg);
                _notifyGlobalRefresh();
                _toast(msg, ok ? Theme.Emerald : Theme.Red);
            };
            left.Controls.Add(_cmbSnapshots);
            left.Controls.Add(btnNewLaunch);

            var right = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgCard, Padding = Theme.Pad(0, 2, 0, 0) };
            var btnRun = new ModernButton("启动选中", ButtonVariant.Blue, 84) { Height = Theme.S(32), Margin = Theme.Pad(0, 0, 6, 0) };
            btnRun.Click += delegate { LaunchSelected(); };
            var btnSync = new ModernButton("同步凭据", ButtonVariant.Secondary, 82) { Height = Theme.S(32), Margin = Theme.Pad(0, 0, 6, 0) };
            btnSync.Click += delegate { SyncSelected(); };
            var btnOpen = new ModernButton("打开目录", ButtonVariant.Secondary, 82) { Height = Theme.S(32), Margin = Theme.Pad(0, 0, 6, 0) };
            btnOpen.Click += delegate { OpenSelectedDir(); };
            var btnDel = new ModernButton("删除实例", ButtonVariant.Danger, 82) { Height = Theme.S(32), Margin = new Padding(0) };
            btnDel.Click += delegate { DeleteSelected(); };
            right.Controls.AddRange(new Control[] { btnRun, btnSync, btnOpen, btnDel });

            cardInner.Controls.Add(right);
            cardInner.Controls.Add(left);
            var card = Theme.WrapRoundedBox(cardInner, Theme.BgCard, Theme.Border, 10, Theme.Pad(14, 10, 14, 10));
            card.Margin = Theme.Pad(0, 4, 0, 10);
            root.Controls.Add(card, 0, 1);

            // 3. 实例表格
            var gridShell = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Border, Padding = new Padding(1), Margin = Theme.Pad(0, 0, 0, 6) };
            _grid = GridHelper.CreateDarkGrid(false);
            _grid.Columns.Add(GridHelper.MakeCol("label", "实例标签", 130, true));
            _grid.Columns.Add(GridHelper.MakeCol("email", "绑定邮箱", 220, true));
            _grid.Columns.Add(GridHelper.MakeCol("plan", "套餐", 74, true));
            _grid.Columns.Add(GridHelper.MakeCol("sync", "凭据同步状态", 120, false));
            _grid.Columns.Add(GridHelper.MakeCol("size", "目录体积", 86, false));
            _grid.Columns.Add(GridHelper.MakeCol("mod", "最后活动时间", 148, true));
            _grid.CellPainting += Grid_CellPainting;
            _grid.CellDoubleClick += delegate(object s, DataGridViewCellEventArgs e) { if (e.RowIndex >= 0) LaunchSelected(); };

            var ctx = Theme.CreateDarkMenu();
            ctx.Items.Add("启动独立 Codex CLI", null, delegate { LaunchSelected(); });
            ctx.Items.Add("从存档同步最新 auth.json", null, delegate { SyncSelected(); });
            ctx.Items.Add("在资源管理器中打开实例目录", null, delegate { OpenSelectedDir(); });
            ctx.Items.Add(new ToolStripSeparator());
            ctx.Items.Add("删除实例目录（保留存档）", null, delegate { DeleteSelected(); });
            _grid.ContextMenuStrip = ctx;

            gridShell.Controls.Add(_grid);
            root.Controls.Add(gridShell, 0, 2);

            // 4. 底部 CLI 路径提示
            _lblCliPath = new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                TextAlign = ContentAlignment.MiddleLeft
            };
            root.Controls.Add(_lblCliPath, 0, 3);

            Controls.Add(root);
        }

        public void RefreshData(List<AccountSnapshot> snapshots)
        {
            var instances = _svc.ListInstances();
            InstanceCount = instances.Count;

            string prev = _cmbSnapshots.SelectedText;
            var names = new List<string>();
            if (snapshots != null)
            {
                foreach (var s in snapshots)
                    if (s.Info != null && s.Info.Valid) names.Add(s.Label);
            }
            int selIdx = !string.IsNullOrEmpty(prev) ? names.IndexOf(prev) : 0;
            _cmbSnapshots.SetItems(names, selIdx >= 0 ? selIdx : 0);

            bool mask = _svc.Settings.PrivacyMode;
            _grid.SuspendLayout();
            _grid.Rows.Clear();
            foreach (var inst in instances)
            {
                string syncTxt = !inst.SnapshotExists ? "无对应存档" : (inst.InSync ? "已与存档同步" : "身份不同步");
                int idx = _grid.Rows.Add(
                    inst.Label,
                    PrivacyHelper.MaskEmail(inst.Email, mask),
                    inst.Plan,
                    syncTxt,
                    inst.SizeText,
                    inst.LastModified.ToString("yyyy-MM-dd HH:mm"));
                _grid.Rows[idx].Tag = inst;
            }
            _grid.ResumeLayout();

            string exe = _svc.FindCodexExe();
            _lblCliPath.Text = !string.IsNullOrEmpty(exe)
                ? ("已定位 Codex CLI：" + PrivacyHelper.MaskPath(exe, mask) + "  ·  提醒：避免同一账号同时在默认环境和独立实例中运行")
                : "未自动检测到 codex.exe，请在「偏好设置」中手动指定或配置环境变量 CODEX_EXE";
        }

        void Grid_CellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0 || (e.ColumnIndex != 2 && e.ColumnIndex != 3)) return;
            var inst = _grid.Rows[e.RowIndex].Tag as InstanceInfo;
            if (inst == null) return;
            e.PaintBackground(e.CellBounds, true);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float pillH = Theme.Sf(22f);
            float py = e.CellBounds.Y + (e.CellBounds.Height - pillH) / 2f;

            if (e.ColumnIndex == 2)
            {
                Color bg, fg, bd;
                Theme.GetPlanColors(inst.Plan, out bg, out fg, out bd);
                Theme.DrawPill(e.Graphics, e.CellBounds.X + Theme.Sf(6f), py, pillH, inst.Plan, Theme.FTiny, bg, fg, bd);
                e.Handled = true;
            }
            else if (e.ColumnIndex == 3)
            {
                if (!inst.SnapshotExists)
                    Theme.DrawPill(e.Graphics, e.CellBounds.X + Theme.Sf(6f), py, pillH, "无对应存档", Theme.FTiny, Theme.BgHeader, Theme.TextMuted, Theme.Border);
                else if (inst.InSync)
                    Theme.DrawPill(e.Graphics, e.CellBounds.X + Theme.Sf(6f), py, pillH, "● 已同步", Theme.FTiny, Theme.EmeraldBg, Theme.Emerald, Theme.EmeraldBorder);
                else
                    Theme.DrawPill(e.Graphics, e.CellBounds.X + Theme.Sf(6f), py, pillH, "▲ 需同步", Theme.FTiny, Theme.AmberBg, Theme.Amber, Theme.AmberBorder);
                e.Handled = true;
            }
        }

        InstanceInfo SelectedInstance()
        {
            return _grid.CurrentRow != null ? _grid.CurrentRow.Tag as InstanceInfo : null;
        }

        void LaunchSelected()
        {
            if (BlockIfOpsRunning("启动独立实例")) return;
            var inst = SelectedInstance();
            if (inst == null) { _toast("请先选中一个实例", Theme.Amber); return; }
            string msg;
            bool ok = _svc.LaunchInstance(FindForm(), inst.Label, out msg);
            _notifyGlobalRefresh();
            _toast(msg, ok ? Theme.Emerald : Theme.Red);
        }

        bool BlockIfOpsRunning(string action)
        {
            try
            {
                if (_isOpsRunning != null && _isOpsRunning())
                {
                    _toast("测智 / 指纹 / 唤醒任务正在运行，暂不能" + action + "；请等待任务结束或先手动停止任务。", Theme.Amber);
                    return true;
                }
            }
            catch { }
            return false;
        }

        void SyncSelected()
        {
            var inst = SelectedInstance();
            if (inst == null) { _toast("请先选中一个实例", Theme.Amber); return; }
            string msg;
            bool ok = _svc.SyncInstanceFromSnapshot(inst.Label, out msg);
            _notifyGlobalRefresh();
            _toast(msg, ok ? Theme.Emerald : Theme.Red);
        }

        void OpenSelectedDir()
        {
            var inst = SelectedInstance();
            string path = inst != null ? inst.DirectoryPath : _svc.InstDir;
            try
            {
                if (!System.IO.Directory.Exists(path)) System.IO.Directory.CreateDirectory(path);
                CodexService.StartDetached("explorer.exe", "\"" + path + "\"", true);
            }
            catch { }
        }

        void DeleteSelected()
        {
            var inst = SelectedInstance();
            if (inst == null) { _toast("请先选中要删除的实例", Theme.Amber); return; }
            if (MessageBox.Show(FindForm(),
                    "删除独立实例目录「" + inst.Label + "」？\n\n仅清除该实例的会话缓存和副本，不影响账号存档（accs）。",
                    "确认删除实例", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            string msg;
            bool ok = _svc.DeleteInstance(inst.Label, out msg);
            _notifyGlobalRefresh();
            _toast(msg, ok ? Theme.Emerald : Theme.Red);
        }
    }
}
