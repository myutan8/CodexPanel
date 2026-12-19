// Views\TrashView.cs —— 回收站工作台（支持切号存档与登录/2FA 账号的软删除、随时还原与彻底销毁）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace CodexPanel
{
    internal sealed class TrashView : UserControl
    {
        readonly CodexService _svc;
        readonly Action<string, Color> _toast;
        readonly Action _notifyGlobalRefresh;

        readonly List<TrashItem> _allItems = new List<TrashItem>();
        readonly HashSet<string> _checkedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ModernInputBox _txtSearch;
        DarkDropdown _cmbFilter;
        DataGridView _grid;
        Label _lblFoot;

        public int ItemCount { get; private set; }

        public TrashView(CodexService svc, Action<string, Color> toast, Action notifyGlobalRefresh)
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
                RowCount = 4,
                BackColor = Theme.BgCanvas,
                Padding = Theme.Pad(18, 12, 18, 10)
            };
            Theme.EnableDoubleBuffer(root);
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(54)));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(46)));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(24)));

            // 1. Header
            var head = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas };
            head.Controls.Add(new Label { Text = "回收站 · 静置隔离区", Font = Theme.FTitle, ForeColor = Theme.TextPrimary, AutoSize = true, Location = new Point(0, 0) });
            head.Controls.Add(new Label
            {
                Text = "移入即深静置：面板停止该账号全部联网操作，隔离官方客户端/独立实例登录态与 _last 回滚点（不吊销 Token）；还原后解除静置",
                Font = Theme.FTiny,
                ForeColor = Theme.TextMuted,
                AutoSize = true,
                Location = new Point(2, Theme.S(30))
            });
            root.Controls.Add(head, 0, 0);

            // 2. 响应式工具栏
            var bar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 1,
                BackColor = Theme.BgCanvas,
                Margin = Theme.Pad(0, 2, 0, 6),
                Padding = new Padding(0)
            };
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            _txtSearch = new ModernInputBox { Placeholder = "搜索标签、邮箱、备注…", Dock = DockStyle.Fill, MinimumSize = Theme.Sz(160, 32), Margin = Theme.Pad(0, 4, 8, 4) };
            _txtSearch.TextChanged += delegate { ApplyFilter(); };
            _cmbFilter = new DarkDropdown { Size = Theme.Sz(114, 32), Margin = Theme.Pad(0, 4, 12, 4) };
            _cmbFilter.SetItems(new[] { "全部项目", "切号存档", "登录 / 2FA" }, 0);
            _cmbFilter.SelectedIndexChanged += delegate { ApplyFilter(); };

            var right = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, BackColor = Theme.BgCanvas, Padding = Theme.Pad(0, 4, 0, 0), Margin = new Padding(0) };
            var btnRestore = new ModernButton("还原选中", ButtonVariant.Primary, 96) { Height = Theme.S(32), Margin = Theme.Pad(0, 0, 6, 0) };
            btnRestore.Click += delegate { RestoreSelected(); };
            var btnPurge = new ModernButton("彻底删除", ButtonVariant.Danger, 96) { Height = Theme.S(32), Margin = Theme.Pad(0, 0, 6, 0) };
            btnPurge.Click += delegate { PurgeSelected(); };
            var btnEmpty = new ModernButton("清空回收站", ButtonVariant.Danger, 94) { Height = Theme.S(32), Margin = Theme.Pad(0, 0, 6, 0) };
            btnEmpty.Click += delegate { EmptyAll(); };
            var btnOpenDir = new ModernButton("打开目录", ButtonVariant.Secondary, 80) { Height = Theme.S(32), Margin = new Padding(0) };
            btnOpenDir.Click += delegate
            {
                try { Directory.CreateDirectory(_svc.TrashDir); CodexService.StartDetached("explorer.exe", "\"" + _svc.TrashDir + "\"", true); } catch { }
            };
            right.Controls.AddRange(new Control[] { btnRestore, btnPurge, btnEmpty, btnOpenDir });

            bar.Controls.Add(_txtSearch, 0, 0);
            bar.Controls.Add(_cmbFilter, 1, 0);
            bar.Controls.Add(right, 2, 0);
            root.Controls.Add(bar, 0, 1);

            // 3. 回收站表格
            var gridShell = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Border, Padding = new Padding(1), Margin = Theme.Pad(0, 0, 0, 6) };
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
            colChk.DefaultCellStyle.Padding = new Padding(0);
            _grid.Columns.Add(colChk);
            _grid.Columns.Add(GridHelper.MakeCol("kind", "类型", 98, true));
            _grid.Columns.Add(GridHelper.MakeCol("label", "原标签", 136, true));
            _grid.Columns.Add(GridHelper.MakeCol("email", "账号邮箱", 220, true));
            _grid.Columns.Add(GridHelper.MakeCol("plan", "套餐", 72, true));
            _grid.Columns.Add(GridHelper.MakeCol("deleted", "删除时间", 156, true));
            _grid.Columns.Add(GridHelper.MakeCol("detail", "内容与备注", 190, false));
            _grid.CellPainting += Grid_CellPainting;
            _grid.ColumnHeaderMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.ColumnIndex == 0 && e.Button == MouseButtons.Left) ToggleCheckAllVisible();
            };
            _grid.CellMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.RowIndex < 0 || e.Button != MouseButtons.Left || e.ColumnIndex != 0) return;
                var it = _grid.Rows[e.RowIndex].Tag as TrashItem;
                if (it != null) ToggleRowCheck(it, e.RowIndex);
            };
            _grid.CellDoubleClick += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (e.RowIndex < 0 || e.ColumnIndex == 0) return;
                var it = _grid.Rows[e.RowIndex].Tag as TrashItem;
                if (it != null) RestoreItems(new List<TrashItem> { it });
            };
            _grid.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space && _grid.CurrentRow != null)
                {
                    e.Handled = true;
                    var it = _grid.CurrentRow.Tag as TrashItem;
                    if (it != null) ToggleRowCheck(it, _grid.CurrentRow.Index);
                }
                else if (e.KeyCode == Keys.Delete) { e.Handled = true; PurgeSelected(); }
            };

            var ctx = Theme.CreateDarkMenu();
            ctx.Items.Add("还原选中项目", null, delegate { RestoreSelected(); });
            ctx.Items.Add(new ToolStripSeparator());
            ctx.Items.Add("彻底删除选中（不可恢复）", null, delegate { PurgeSelected(); });
            ctx.Items.Add("清空整个回收站", null, delegate { EmptyAll(); });
            _grid.ContextMenuStrip = ctx;

            gridShell.Controls.Add(_grid);
            root.Controls.Add(gridShell, 0, 2);

            _lblFoot = new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Theme.TextMuted,
                Font = Theme.FTiny,
                TextAlign = ContentAlignment.MiddleLeft
            };
            root.Controls.Add(_lblFoot, 0, 3);

            Controls.Add(root);
        }

        public void FocusSearch()
        {
            if (_txtSearch != null) _txtSearch.Focus();
        }

        public void RefreshCount()
        {
            // 切回回收站时由 SwitchPage 重新加载明细并核对勾选项。
            ItemCount = _svc.CountTrashItems();
            _allItems.Clear();
            if (_grid.Rows.Count > 0) _grid.Rows.Clear();
        }

        public void RefreshData()
        {
            _allItems.Clear();
            _allItems.AddRange(_svc.LoadTrashItems());
            ItemCount = _allItems.Count;
            var validIds = new HashSet<string>(_allItems.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
            _checkedIds.RemoveWhere(id => !validIds.Contains(id));
            ApplyFilter();
            _lblFoot.Text = "回收站共 " + _allItems.Count + " 项 · 勾选后可批量还原/彻底删除（空格勾选）· 静置期间零请求 · 还原后需重新切换官方登录";
        }

        void ApplyFilter()
        {
            string kw = (_txtSearch.Text ?? "").Trim().ToLowerInvariant();
            int mode = _cmbFilter.SelectedIndex;
            bool mask = _svc.Settings.PrivacyMode;

            _grid.SuspendLayout();
            _grid.Rows.Clear();
            foreach (var it in _allItems)
            {
                if (mode == 1 && it.Kind != "snapshot") continue;
                if (mode == 2 && it.Kind != "login_2fa") continue;
                if (kw.Length > 0)
                {
                    string hay = ((it.Label ?? "") + " " + (it.Email ?? "") + " " + (it.Detail ?? "") + " " + (it.Plan ?? "")).ToLowerInvariant();
                    if (hay.IndexOf(kw, StringComparison.Ordinal) < 0) continue;
                }
                int i = _grid.Rows.Add(
                    "",
                    it.Kind == "snapshot" ? "切号存档" : "登录 / 2FA",
                    it.Kind == "login_2fa" ? PrivacyHelper.MaskEmail(it.Label, mask) : it.Label,
                    PrivacyHelper.MaskEmail(it.Email, mask),
                    string.IsNullOrEmpty(it.Plan) ? "—" : it.Plan,
                    it.DeletedAt,
                    it.Detail);
                _grid.Rows[i].Tag = it;
            }
            _grid.ResumeLayout();
            _grid.Invalidate();
        }

        void ToggleRowCheck(TrashItem it, int rowIndex)
        {
            if (it == null || string.IsNullOrEmpty(it.Id)) return;
            if (_checkedIds.Contains(it.Id)) _checkedIds.Remove(it.Id);
            else _checkedIds.Add(it.Id);
            if (rowIndex >= 0 && rowIndex < _grid.Rows.Count) _grid.InvalidateRow(rowIndex);
            _grid.InvalidateCell(0, -1);
        }

        void ToggleCheckAllVisible()
        {
            var items = new List<TrashItem>();
            foreach (DataGridViewRow row in _grid.Rows)
            {
                var it = row.Tag as TrashItem;
                if (it != null) items.Add(it);
            }
            if (items.Count == 0) return;
            bool allChecked = items.All(it => _checkedIds.Contains(it.Id));
            foreach (var it in items)
            {
                if (allChecked) _checkedIds.Remove(it.Id);
                else _checkedIds.Add(it.Id);
            }
            _grid.Invalidate();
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
                int visible = 0, checkedCnt = 0;
                foreach (DataGridViewRow row in _grid.Rows)
                {
                    var rowItem = row.Tag as TrashItem;
                    if (rowItem == null) continue;
                    visible++;
                    if (_checkedIds.Contains(rowItem.Id)) checkedCnt++;
                }
                int st = (visible > 0 && checkedCnt == visible) ? 1 : (checkedCnt > 0 ? 2 : 0);
                Theme.DrawCheckBox(gh, e.CellBounds, st);
                e.Handled = true;
                return;
            }
            if (e.RowIndex < 0 || (e.ColumnIndex != 0 && e.ColumnIndex != 1 && e.ColumnIndex != 4)) return;
            var it = _grid.Rows[e.RowIndex].Tag as TrashItem;
            if (it == null) return;
            e.PaintBackground(e.CellBounds, true);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float pillH = Theme.Sf(21f);
            float py = e.CellBounds.Y + (e.CellBounds.Height - pillH) / 2f;

            if (e.ColumnIndex == 0)
            {
                Theme.DrawCheckBox(e.Graphics, e.CellBounds, _checkedIds.Contains(it.Id) ? 1 : 0);
                e.Handled = true;
            }
            else if (e.ColumnIndex == 1)
            {
                if (it.Kind == "snapshot")
                    Theme.DrawPill(e.Graphics, e.CellBounds.X + Theme.Sf(6f), py, pillH, "切号存档", Theme.FTiny, Theme.SkyBg, Theme.Sky, Theme.SkyBorder);
                else
                    Theme.DrawPill(e.Graphics, e.CellBounds.X + Theme.Sf(6f), py, pillH, "登录/2FA", Theme.FTiny, Theme.VioletBg, Theme.Violet, Theme.VioletBorder);
                e.Handled = true;
            }
            else if (e.ColumnIndex == 4)
            {
                Color bg, fg, bd;
                string plan = string.IsNullOrEmpty(it.Plan) ? "—" : it.Plan;
                Theme.GetPlanColors(plan, out bg, out fg, out bd);
                Theme.DrawPill(e.Graphics, e.CellBounds.X + Theme.Sf(6f), py, pillH, plan, Theme.FTiny, bg, fg, bd);
                e.Handled = true;
            }
        }

        List<TrashItem> SelectedItems()
        {
            var list = new List<TrashItem>();
            if (_checkedIds.Count > 0)
            {
                foreach (var it in _allItems)
                    if (_checkedIds.Contains(it.Id)) list.Add(it);
                if (list.Count > 0) return list;
            }
            foreach (DataGridViewRow row in _grid.SelectedRows)
            {
                var it = row.Tag as TrashItem;
                if (it != null && !list.Contains(it)) list.Add(it);
            }
            if (list.Count == 0 && _grid.CurrentRow != null)
            {
                var cur = _grid.CurrentRow.Tag as TrashItem;
                if (cur != null) list.Add(cur);
            }
            return list;
        }

        void RestoreSelected()
        {
            var sel = SelectedItems();
            if (sel.Count == 0) { _toast("请先勾选要还原的项目", Theme.Amber); return; }
            RestoreItems(sel);
        }

        void RestoreItems(List<TrashItem> sel)
        {
            if (sel == null || sel.Count == 0) return;
            int ok = 0;
            string lastMsg = "";
            foreach (var it in sel)
            {
                string msg;
                if (_svc.RestoreTrashItem(it.Id, out msg)) { ok++; lastMsg = msg; }
                else lastMsg = msg;
            }
            _notifyGlobalRefresh();
            _toast(sel.Count == 1 ? lastMsg : ("已从回收站还原 " + ok + " / " + sel.Count + " 项"), ok > 0 ? Theme.Emerald : Theme.Red);
        }

        void PurgeSelected()
        {
            var sel = SelectedItems();
            if (sel.Count == 0) { _toast("请先勾选要彻底删除的项目", Theme.Amber); return; }
            if (MessageBox.Show(FindForm(),
                    "彻底销毁选中的 " + sel.Count + " 项记录？\n\n此操作将永久删除磁盘上的凭据副本，无法再还原！",
                    "确认彻底删除", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            PurgeConfirmed(sel);
        }

        void EmptyAll()
        {
            if (_allItems.Count == 0) { _toast("回收站已经是空的", Theme.Sky); return; }
            var confirmed = _allItems.ToList();
            if (MessageBox.Show(FindForm(),
                    "确定要清空回收站中的全部 " + confirmed.Count + " 项记录？\n\n清空后将永久删除，无法恢复！",
                    "确认清空回收站", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            PurgeConfirmed(confirmed);
        }

        void PurgeConfirmed(List<TrashItem> confirmed)
        {
            int n;
            try { n = _svc.PurgeTrashItems(confirmed.Select(item => item.Id)); }
            catch (Exception)
            {
                _notifyGlobalRefresh();
                _toast("回收站清单读写失败，部分文件可能已删除。请检查目录权限或占用后重试", Theme.Red);
                return;
            }
            _notifyGlobalRefresh();
            _toast(n == confirmed.Count ? ("已彻底删除 " + n + " 项")
                : ("已删除 " + n + " / " + confirmed.Count + " 项，请检查剩余文件是否被占用或清单是否有效"),
                n == confirmed.Count ? Theme.Amber : Theme.Red);
        }
    }
}
