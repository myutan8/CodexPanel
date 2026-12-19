// Theme.cs —— Antigravity 风格白昼/暗夜双主题视觉系统、Win10/11 自适应标题栏、零泄漏 GDI+ 缓存与内存整理
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CodexPanel
{
    internal static class Theme
    {
        public static bool IsLight { get; private set; }
        public static string CurrentMode { get { return IsLight ? "light" : "dark"; } }

        // 核心画布与层级（随白昼/暗夜主题动态切换）
        public static Color BgCanvas          = Color.FromArgb(11, 14, 20);    // #0B0E14
        public static Color BgSidebar         = Color.FromArgb(15, 19, 28);    // #0F131C
        public static Color BgCard            = Color.FromArgb(20, 25, 35);    // #141923
        public static Color BgCardAlt         = Color.FromArgb(24, 31, 44);    // #181F2C
        public static Color BgCardHover       = Color.FromArgb(30, 39, 56);    // #1E2738
        public static Color BgInput           = Color.FromArgb(25, 32, 48);    // #192030
        public static Color BgHeader          = Color.FromArgb(20, 26, 38);    // #141A26
        public static Color BgTableAlt        = Color.FromArgb(16, 21, 31);    // #10151F
        public static Color BgActiveRow       = Color.FromArgb(14, 42, 34);    // #0E2A22
        public static Color BgActiveRowSel    = Color.FromArgb(19, 60, 48);    // #133C30
        public static Color BgCheckedRow      = Color.FromArgb(19, 38, 62);    // #13263E
        public static Color BgCheckedRowSel   = Color.FromArgb(26, 53, 86);    // #1A3556
        public static Color BgSelectedRow     = Color.FromArgb(28, 49, 82);    // #1C3152
        public static Color BgNavSelected     = Color.FromArgb(27, 37, 56);    // #1B2538
        public static Color BgNavHover        = Color.FromArgb(21, 28, 43);    // #151C2B
        public static Color BorderNavSelected = Color.FromArgb(44, 62, 94);    // #2C3E5E
        public static Color BgTerminal        = Color.FromArgb(9, 12, 18);     // #090C12
        public static Color FgTerminal        = Color.FromArgb(200, 214, 232); // #C8D6E8
        public static Color BgToast           = Color.FromArgb(20, 28, 44);    // #141C2C
        public static Color TrackBg           = Color.FromArgb(30, 41, 59);    // #1E293B

        // 边框
        public static Color Border            = Color.FromArgb(32, 41, 58);    // #20293A
        public static Color BorderStrong      = Color.FromArgb(51, 65, 85);    // #334155

        // 文字
        public static Color TextPrimary       = Color.FromArgb(241, 245, 249); // #F1F5F9
        public static Color TextSecondary     = Color.FromArgb(148, 163, 184); // #94A3B8
        public static Color TextMuted         = Color.FromArgb(100, 116, 139); // #64748B

        // 强调色与语义色
        public static Color Emerald           = Color.FromArgb(16, 185, 129);  // #10B981
        public static Color EmeraldDark       = Color.FromArgb(5, 150, 105);   // #059669
        public static Color EmeraldBg         = Color.FromArgb(15, 51, 42);
        public static Color EmeraldBorder     = Color.FromArgb(29, 120, 88);
        public static Color Sky               = Color.FromArgb(56, 189, 248);  // #38BDF8
        public static Color SkyBg             = Color.FromArgb(16, 43, 68);
        public static Color SkyBorder         = Color.FromArgb(34, 98, 142);
        public static Color Indigo            = Color.FromArgb(129, 140, 248); // #818CF8
        public static Color IndigoBg          = Color.FromArgb(31, 36, 72);
        public static Color IndigoBorder      = Color.FromArgb(68, 79, 158);
        public static Color Violet            = Color.FromArgb(167, 139, 250); // #A78BFA
        public static Color VioletBg          = Color.FromArgb(40, 31, 68);
        public static Color VioletBorder      = Color.FromArgb(95, 70, 155);
        public static Color Amber             = Color.FromArgb(245, 158, 11);  // #F59E0B
        public static Color AmberBg           = Color.FromArgb(56, 40, 16);
        public static Color AmberBorder       = Color.FromArgb(148, 98, 24);
        public static Color Red               = Color.FromArgb(244, 63, 94);   // #F43F5E
        public static Color RedDark           = Color.FromArgb(190, 18, 60);
        public static Color RedBg             = Color.FromArgb(59, 22, 32);
        public static Color RedBorder         = Color.FromArgb(158, 50, 69);

        // 全局静态字体缓存（避免 Paint/CellFormatting 造成 GDI 句柄泄漏）
        public static readonly Font FBrand     = new Font("Microsoft YaHei UI", 11.5F, FontStyle.Bold);
        public static readonly Font FTitle     = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold);
        public static readonly Font FSubTitle  = new Font("Microsoft YaHei UI", 11.5F, FontStyle.Bold);
        public static readonly Font FHeading   = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold);
        public static readonly Font FSection   = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold);
        public static readonly Font FBody      = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular);
        public static readonly Font FBodyBold  = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
        public static readonly Font FSmall     = new Font("Microsoft YaHei UI", 8.25F, FontStyle.Regular);
        public static readonly Font FSmallBold = new Font("Microsoft YaHei UI", 8.25F, FontStyle.Bold);
        public static readonly Font FTiny      = new Font("Microsoft YaHei UI", 7.8F, FontStyle.Regular);
        public static readonly Font FBigNum    = new Font("Segoe UI", 22F, FontStyle.Bold);
        public static readonly Font FKpiNum    = new Font("Segoe UI", 15.5F, FontStyle.Bold);
        public static readonly Font FMono      = new Font("Consolas", 9F, FontStyle.Regular);
        public static readonly Font FMonoBold  = new Font("Consolas", 9.5F, FontStyle.Bold);
        public static readonly Font FMonoSmall = new Font("Consolas", 8.25F, FontStyle.Regular);
        public static readonly Font FMicro     = new Font("Consolas", 7.3F, FontStyle.Regular);

        // 全局静态 StringFormat 缓存（杜绝 OnPaint/CellPainting 中重复创建未释放的 GpStringFormat 句柄）
        public static readonly StringFormat SfCenter             = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        public static readonly StringFormat SfCenterEllipsis     = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
        public static readonly StringFormat SfLeftCenter         = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
        public static readonly StringFormat SfLeftCenterEllipsis = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
        public static readonly StringFormat SfLeftEllipsis       = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter };
        public static readonly StringFormat SfRight              = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Far };

        public static float DpiScale = 1.0f;

        static Dictionary<int, Color> CaptureBgRoles()
        {
            var m = new Dictionary<int, Color>();
            m[0] = BgCanvas; m[1] = BgSidebar; m[2] = BgCard; m[3] = BgCardAlt; m[4] = BgCardHover;
            m[5] = BgInput; m[6] = BgHeader; m[7] = BgTableAlt; m[8] = BgActiveRow; m[9] = BgSelectedRow;
            m[10] = BgTerminal; m[11] = Border; m[12] = BorderStrong; m[13] = BgToast;
            return m;
        }

        static Dictionary<int, Color> CaptureFgRoles()
        {
            var m = new Dictionary<int, Color>();
            m[0] = TextPrimary; m[1] = TextSecondary; m[2] = TextMuted; m[3] = FgTerminal;
            m[4] = Emerald; m[5] = Sky; m[6] = Indigo; m[7] = Violet; m[8] = Amber; m[9] = Red;
            return m;
        }

        public static void ApplyTheme(string mode)
        {
            bool light = string.Equals((mode ?? "").Trim(), "light", StringComparison.OrdinalIgnoreCase);
            IsLight = light;

            if (light)
            {
                // Antigravity 纯净白昼主题（各角色色值保持唯一，确保 Dark <-> Light 无损热切换）
                BgCanvas          = Color.FromArgb(245, 247, 251); // #F5F7FB
                BgSidebar         = Color.FromArgb(237, 241, 247); // #EDF1F7
                BgCard            = Color.FromArgb(255, 255, 255); // #FFFFFF
                BgCardAlt         = Color.FromArgb(250, 252, 255); // #FAFCFF
                BgCardHover       = Color.FromArgb(236, 242, 249); // #ECF2F9
                BgInput           = Color.FromArgb(252, 253, 255); // #FCFDFF
                BgHeader          = Color.FromArgb(242, 246, 251); // #F2F6FB
                BgTableAlt        = Color.FromArgb(249, 251, 254); // #F9FBFE
                BgActiveRow       = Color.FromArgb(236, 253, 245); // #ECFDF5
                BgActiveRowSel    = Color.FromArgb(209, 250, 229); // #D1FAE5
                BgCheckedRow      = Color.FromArgb(239, 246, 255); // #EFF6FF
                BgCheckedRowSel   = Color.FromArgb(219, 234, 254); // #DBEAFE
                BgSelectedRow     = Color.FromArgb(224, 234, 248); // #E0EAF8
                BgNavSelected     = Color.FromArgb(254, 255, 255); // #FEFFFF
                BgNavHover        = Color.FromArgb(228, 234, 242); // #E4EAF2
                BorderNavSelected = Color.FromArgb(203, 213, 225); // #CBD5E1
                BgTerminal        = Color.FromArgb(248, 250, 252); // #F8FAFC
                FgTerminal        = Color.FromArgb(30, 41, 59);    // #1E293B
                BgToast           = Color.FromArgb(255, 255, 254); // #FFFFFE
                TrackBg           = Color.FromArgb(222, 230, 240); // #DEE6F0

                Border            = Color.FromArgb(226, 232, 240); // #E2E8F0
                BorderStrong      = Color.FromArgb(203, 213, 225); // #CBD5E1

                TextPrimary       = Color.FromArgb(15, 23, 42);    // #0F172A
                TextSecondary     = Color.FromArgb(71, 85, 105);   // #475569
                TextMuted         = Color.FromArgb(100, 116, 139); // #64748B

                Emerald           = Color.FromArgb(5, 150, 105);   // #059669
                EmeraldDark       = Color.FromArgb(4, 120, 87);    // #047857
                EmeraldBg         = Color.FromArgb(236, 253, 245); // #ECFDF5
                EmeraldBorder     = Color.FromArgb(167, 243, 208); // #A7F3D0
                Sky               = Color.FromArgb(2, 132, 199);   // #0284C7
                SkyBg             = Color.FromArgb(240, 249, 255); // #F0F9FF
                SkyBorder         = Color.FromArgb(186, 230, 253); // #BAE6FD
                Indigo            = Color.FromArgb(79, 70, 229);   // #4F46E5
                IndigoBg          = Color.FromArgb(238, 242, 255); // #EEF2FF
                IndigoBorder      = Color.FromArgb(199, 210, 254); // #C7D2FE
                Violet            = Color.FromArgb(124, 58, 237);  // #7C3AED
                VioletBg          = Color.FromArgb(245, 243, 255); // #F5F3FF
                VioletBorder      = Color.FromArgb(221, 214, 254); // #DDD6FE
                Amber             = Color.FromArgb(217, 119, 6);   // #D97706
                AmberBg           = Color.FromArgb(255, 251, 235); // #FFFBEB
                AmberBorder       = Color.FromArgb(253, 230, 138); // #FDE68A
                Red               = Color.FromArgb(220, 38, 38);   // #DC2626
                RedDark           = Color.FromArgb(185, 28, 28);   // #B91C1C
                RedBg             = Color.FromArgb(254, 242, 242); // #FEF2F2
                RedBorder         = Color.FromArgb(254, 202, 202); // #FECACA
            }
            else
            {
                // Antigravity 深邃曜黑主题
                BgCanvas          = Color.FromArgb(11, 14, 20);    // #0B0E14
                BgSidebar         = Color.FromArgb(15, 19, 28);    // #0F131C
                BgCard            = Color.FromArgb(20, 25, 35);    // #141923
                BgCardAlt         = Color.FromArgb(24, 31, 44);    // #181F2C
                BgCardHover       = Color.FromArgb(30, 39, 56);    // #1E2738
                BgInput           = Color.FromArgb(25, 32, 48);    // #192030
                BgHeader          = Color.FromArgb(20, 26, 38);    // #141A26
                BgTableAlt        = Color.FromArgb(16, 21, 31);    // #10151F
                BgActiveRow       = Color.FromArgb(14, 42, 34);    // #0E2A22
                BgActiveRowSel    = Color.FromArgb(19, 60, 48);    // #133C30
                BgCheckedRow      = Color.FromArgb(19, 38, 62);    // #13263E
                BgCheckedRowSel   = Color.FromArgb(26, 53, 86);    // #1A3556
                BgSelectedRow     = Color.FromArgb(28, 49, 82);    // #1C3152
                BgNavSelected     = Color.FromArgb(27, 37, 56);    // #1B2538
                BgNavHover        = Color.FromArgb(21, 28, 43);    // #151C2B
                BorderNavSelected = Color.FromArgb(44, 62, 94);    // #2C3E5E
                BgTerminal        = Color.FromArgb(9, 12, 18);     // #090C12
                FgTerminal        = Color.FromArgb(200, 214, 232); // #C8D6E8
                BgToast           = Color.FromArgb(20, 28, 44);    // #141C2C
                TrackBg           = Color.FromArgb(30, 41, 59);    // #1E293B

                Border            = Color.FromArgb(32, 41, 58);    // #20293A
                BorderStrong      = Color.FromArgb(51, 65, 85);    // #334155

                TextPrimary       = Color.FromArgb(241, 245, 249); // #F1F5F9
                TextSecondary     = Color.FromArgb(148, 163, 184); // #94A3B8
                TextMuted         = Color.FromArgb(100, 116, 139); // #64748B

                Emerald           = Color.FromArgb(16, 185, 129);  // #10B981
                EmeraldDark       = Color.FromArgb(5, 150, 105);   // #059669
                EmeraldBg         = Color.FromArgb(15, 51, 42);
                EmeraldBorder     = Color.FromArgb(29, 120, 88);
                Sky               = Color.FromArgb(56, 189, 248);  // #38BDF8
                SkyBg             = Color.FromArgb(16, 43, 68);
                SkyBorder         = Color.FromArgb(34, 98, 142);
                Indigo            = Color.FromArgb(129, 140, 248); // #818CF8
                IndigoBg          = Color.FromArgb(31, 36, 72);
                IndigoBorder      = Color.FromArgb(68, 79, 158);
                Violet            = Color.FromArgb(167, 139, 250); // #A78BFA
                VioletBg          = Color.FromArgb(40, 31, 68);
                VioletBorder      = Color.FromArgb(95, 70, 155);
                Amber             = Color.FromArgb(245, 158, 11);  // #F59E0B
                AmberBg           = Color.FromArgb(56, 40, 16);
                AmberBorder       = Color.FromArgb(148, 98, 24);
                Red               = Color.FromArgb(244, 63, 94);   // #F43F5E
                RedDark           = Color.FromArgb(190, 18, 60);
                RedBg             = Color.FromArgb(59, 22, 32);
                RedBorder         = Color.FromArgb(158, 50, 69);
            }
        }

        public static void SwitchThemeLive(Form rootForm, string mode)
        {
            var prevBg = CaptureBgRoles();
            var prevFg = CaptureFgRoles();
            ApplyTheme(mode);
            var nextBg = CaptureBgRoles();
            var nextFg = CaptureFgRoles();
            var bgMap = new Dictionary<int, Color>();
            foreach (var kv in prevBg) { int argb = kv.Value.ToArgb(); if (!bgMap.ContainsKey(argb)) bgMap[argb] = nextBg[kv.Key]; }
            var fgMap = new Dictionary<int, Color>();
            foreach (var kv in prevFg) { int argb = kv.Value.ToArgb(); if (!fgMap.ContainsKey(argb)) fgMap[argb] = nextFg[kv.Key]; }
            if (rootForm != null)
            {
                ApplyTitleBarNow(rootForm);
                RemapControlTree(rootForm, bgMap, fgMap);
                rootForm.Invalidate(true);
            }
        }

        static void RemapControlTree(Control ctrl, Dictionary<int, Color> bgMap, Dictionary<int, Color> fgMap)
        {
            if (ctrl == null) return;
            // 先递归子节点，避免父容器先改 BackColor 后影响未显式设 BackColor 的子 Label 继承值
            foreach (Control child in ctrl.Controls)
                RemapControlTree(child, bgMap, fgMap);

            Color mapped;
            if (bgMap.TryGetValue(ctrl.BackColor.ToArgb(), out mapped))
                ctrl.BackColor = mapped;
            if (fgMap.TryGetValue(ctrl.ForeColor.ToArgb(), out mapped))
                ctrl.ForeColor = mapped;

            var grid = ctrl as DataGridView;
            if (grid != null) GridHelper.ApplyTheme(grid);

            var inp = ctrl as ModernInputBox;
            if (inp != null) inp.SyncTheme();

            var dd = ctrl as DarkDropdown;
            if (dd != null && dd.AccentColor.HasValue)
            {
                Color mappedAcc;
                if (fgMap.TryGetValue(dd.AccentColor.Value.ToArgb(), out mappedAcc))
                    dd.AccentColor = mappedAcc;
            }

            var lnk = ctrl as LinkLabel;
            if (lnk != null)
            {
                lnk.LinkColor = Sky;
                lnk.ActiveLinkColor = Emerald;
            }

            if (ctrl.ContextMenuStrip != null)
            {
                ctrl.ContextMenuStrip.BackColor = BgCard;
                ctrl.ContextMenuStrip.ForeColor = TextPrimary;
            }
        }

        public static void InitDpi()
        {
            try
            {
                using (var g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    if (g.DpiX > 0) DpiScale = g.DpiX / 96.0f;
                }
            }
            catch { DpiScale = 1.0f; }
            if (DpiScale < 1.0f) DpiScale = 1.0f;
            if (DpiScale > 2.5f) DpiScale = 2.5f;
        }

        public static int S(int px) { return (int)Math.Round(px * DpiScale); }
        public static float Sf(float px) { return px * DpiScale; }
        public static Size Sz(int w, int h) { return new Size(S(w), S(h)); }
        public static Padding Pad(int l, int t, int r, int b) { return new Padding(S(l), S(t), S(r), S(b)); }
        public static Padding Pad(int all) { int v = S(all); return new Padding(v); }

        // 按当前屏幕工作区自适应窗口与最小尺寸，防止 1366x768 或 150%~200% 高 DPI 笔记本窗口超出屏幕/无法缩小
        public static void ApplyResponsiveWindowBounds(Form f, int prefW, int prefH, int minW, int minH, bool prefAlreadyScaled = false)
        {
            if (f == null) return;
            Rectangle wa;
            try { wa = Screen.FromPoint(Cursor.Position).WorkingArea; }
            catch { wa = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea : new Rectangle(0, 0, 1280, 760); }
            int maxW = Math.Max(480, wa.Width - 28);
            int maxH = Math.Max(360, wa.Height - 44);
            int sw = prefAlreadyScaled ? prefW : S(prefW);
            int sh = prefAlreadyScaled ? prefH : S(prefH);
            int smw = S(minW);
            int smh = S(minH);
            int finalMinW = Math.Min(smw, maxW);
            int finalMinH = Math.Min(smh, maxH);
            int finalW = Math.Max(finalMinW, Math.Min(sw, maxW));
            int finalH = Math.Max(finalMinH, Math.Min(sh, maxH));
            f.MinimumSize = new Size(finalMinW, finalMinH);
            f.ClientSize = new Size(finalW, finalH);
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

        // 轻量释放闲置工作集内存（在最小化到托盘或初始化后触发，不影响响应速度）
        public static void TrimWorkingSet()
        {
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);
                using (var cur = Process.GetCurrentProcess())
                    SetProcessWorkingSetSize(cur.Handle, new IntPtr(-1), new IntPtr(-1));
            }
            catch { }
        }

        public static void ApplyTitleBarNow(Form form)
        {
            if (form == null || !form.IsHandleCreated) return;
            try
            {
                int dark = IsLight ? 0 : 1;
                if (DwmSetWindowAttribute(form.Handle, 20, ref dark, sizeof(int)) != 0)
                    DwmSetWindowAttribute(form.Handle, 19, ref dark, sizeof(int));
                int captionColor = ColorTranslator.ToWin32(BgSidebar);
                DwmSetWindowAttribute(form.Handle, 35, ref captionColor, sizeof(int));
                int textColor = ColorTranslator.ToWin32(TextPrimary);
                DwmSetWindowAttribute(form.Handle, 36, ref textColor, sizeof(int));
            }
            catch { }
        }

        public static void ApplyDarkTitleBar(Form form)
        {
            if (form == null) return;
            if (form.IsHandleCreated) ApplyTitleBarNow(form);
            else form.HandleCreated += delegate { ApplyTitleBarNow(form); };
        }

        public static void EnableDoubleBuffer(Control ctrl)
        {
            if (ctrl == null) return;
            try
            {
                PropertyInfo pi = typeof(Control).GetProperty("DoubleBuffered",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (pi != null) pi.SetValue(ctrl, true, null);
            }
            catch { }
        }

        public static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2f;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            if (d <= 0.5f)
            {
                path.AddRectangle(r);
                return path;
            }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static float DrawPill(Graphics g, float x, float y, float h, string text, Font font, Color bg, Color fg, Color border)
        {
            SizeF sz = g.MeasureString(text, font);
            float w = Math.Max(h + Sf(6f), sz.Width + Sf(12f));
            var r = new RectangleF(x, y, w, h);
            using (var path = RoundRect(r, h / 2f))
            using (var b = new SolidBrush(bg))
            using (var p = new Pen(border, 1f))
            using (var tf = new SolidBrush(fg))
            {
                g.FillPath(b, path);
                g.DrawPath(p, path);
                g.DrawString(text, font, tf, new RectangleF(r.X, r.Y - 0.5f, r.Width, r.Height + 1f), SfCenter);
            }
            return w;
        }

        public static void GetPlanColors(string plan, out Color bg, out Color fg, out Color border)
        {
            string p = (plan ?? "").Trim().ToLowerInvariant();
            if (p == "pro") { bg = VioletBg; fg = Violet; border = VioletBorder; }
            else if (p == "plus") { bg = SkyBg; fg = Sky; border = SkyBorder; }
            else if (p == "team" || p == "enterprise" || p == "business") { bg = IndigoBg; fg = Indigo; border = IndigoBorder; }
            else if (p == "free") { bg = BgHeader; fg = TextSecondary; border = BorderStrong; }
            else { bg = BgHeader; fg = TextMuted; border = Border; }
        }

        public static void GetTagPillColors(string tag, out Color bg, out Color fg, out Color bd)
        {
            int hash = 0;
            foreach (char c in (tag ?? "")) hash = (hash * 31 + c) & 0x7FFFFFFF;
            if (IsLight)
            {
                switch (hash % 5)
                {
                    case 0: bg = Color.FromArgb(240, 249, 255); fg = Color.FromArgb(3, 105, 161); bd = Color.FromArgb(186, 230, 253); break;
                    case 1: bg = Color.FromArgb(245, 243, 255); fg = Color.FromArgb(109, 40, 217); bd = Color.FromArgb(221, 214, 254); break;
                    case 2: bg = Color.FromArgb(236, 253, 245); fg = Color.FromArgb(4, 120, 87); bd = Color.FromArgb(167, 243, 208); break;
                    case 3: bg = Color.FromArgb(255, 251, 235); fg = Color.FromArgb(180, 83, 9); bd = Color.FromArgb(253, 230, 138); break;
                    default: bg = Color.FromArgb(253, 242, 248); fg = Color.FromArgb(190, 24, 93); bd = Color.FromArgb(251, 207, 232); break;
                }
            }
            else
            {
                switch (hash % 5)
                {
                    case 0: bg = Color.FromArgb(18, 44, 58); fg = Color.FromArgb(125, 211, 252); bd = Color.FromArgb(34, 90, 122); break;
                    case 1: bg = Color.FromArgb(38, 28, 64); fg = Color.FromArgb(196, 181, 253); bd = Color.FromArgb(88, 66, 148); break;
                    case 2: bg = Color.FromArgb(16, 48, 42); fg = Color.FromArgb(110, 231, 183); bd = Color.FromArgb(30, 102, 86); break;
                    case 3: bg = Color.FromArgb(52, 36, 18); fg = Color.FromArgb(252, 211, 77); bd = Color.FromArgb(120, 82, 32); break;
                    default: bg = Color.FromArgb(48, 26, 46); fg = Color.FromArgb(249, 168, 212); bd = Color.FromArgb(118, 56, 108); break;
                }
            }
        }

        // 精绘矢量太阳 / 月亮图标（白昼/暗夜切换按钮专用，零字体缺字风险）
        public static void DrawThemeGlyph(Graphics g, bool sun, RectangleF r, Color color)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float cx = r.X + r.Width / 2f;
            float cy = r.Y + r.Height / 2f;
            float rad = Math.Min(r.Width, r.Height) / 2f;
            using (var pen = new Pen(color, Sf(1.35f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (sun)
                {
                    float cr = rad * 0.45f;
                    g.DrawEllipse(pen, cx - cr, cy - cr, cr * 2f, cr * 2f);
                    float r1 = rad * 0.70f, r2 = rad * 0.96f;
                    for (int i = 0; i < 8; i++)
                    {
                        double ang = i * Math.PI / 4.0;
                        float ca = (float)Math.Cos(ang), sa = (float)Math.Sin(ang);
                        g.DrawLine(pen, cx + ca * r1, cy + sa * r1, cx + ca * r2, cy + sa * r2);
                    }
                }
                else
                {
                    // 弯月矢量路径
                    using (var gp = new GraphicsPath())
                    {
                        float d = rad * 1.65f;
                        gp.AddArc(cx - d / 2f, cy - d / 2f, d, d, 38f, 248f);
                        gp.AddArc(cx - d * 0.16f, cy - d * 0.48f, d * 0.86f, d * 0.86f, 272f, -195f);
                        gp.CloseFigure();
                        using (var br = new SolidBrush(color))
                            g.FillPath(br, gp);
                    }
                }
            }
        }

        // 精绘矢量操作图标：play (▷ 账号测智) / trash (🗑 回收站) / power (⏻ 唤醒账号)
        public static void DrawActionGlyph(Graphics g, string key, RectangleF r, Color color)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float x = r.X, y = r.Y, w = r.Width, h = r.Height;
            using (var pen = new Pen(color, Sf(1.45f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                if (key == "play")
                {
                    PointF[] tri = new[]
                    {
                        new PointF(x + w * 0.24f, y + h * 0.14f),
                        new PointF(x + w * 0.84f, y + h * 0.50f),
                        new PointF(x + w * 0.24f, y + h * 0.86f)
                    };
                    g.DrawPolygon(pen, tri);
                }
                else if (key == "trash")
                {
                    // 极简镂空垃圾桶（带顶提手 + 盖檐 + 双竖槽）
                    g.DrawLine(pen, x + w * 0.12f, y + h * 0.26f, x + w * 0.88f, y + h * 0.26f);
                    using (var handle = RoundRect(new RectangleF(x + w * 0.34f, y + h * 0.10f, w * 0.32f, h * 0.16f), Sf(1.5f)))
                        g.DrawPath(pen, handle);
                    using (var body = RoundRect(new RectangleF(x + w * 0.21f, y + h * 0.26f, w * 0.58f, h * 0.64f), Sf(2.0f)))
                        g.DrawPath(pen, body);
                    g.DrawLine(pen, x + w * 0.41f, y + h * 0.43f, x + w * 0.41f, y + h * 0.75f);
                    g.DrawLine(pen, x + w * 0.59f, y + h * 0.43f, x + w * 0.59f, y + h * 0.75f);
                }
                else if (key == "power")
                {
                    // 经典开关电源圆弧 + 顶部竖线
                    float pad = w * 0.13f;
                    g.DrawArc(pen, x + pad, y + pad + h * 0.04f, w - pad * 2f, h - pad * 2f, -52f, 284f);
                    g.DrawLine(pen, x + w * 0.50f, y + h * 0.10f, x + w * 0.50f, y + h * 0.50f);
                }
            }
        }

        // 精绘「小本本」标签图标（用于状态列右侧一键添加/管理标签）
        public static void DrawNotebookIcon(Graphics g, RectangleF r, Color color)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float x = r.X, y = r.Y, w = r.Width, h = r.Height;
            using (var pen = new Pen(color, Sf(1.35f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                var book = new RectangleF(x + w * 0.22f, y + h * 0.10f, w * 0.68f, h * 0.80f);
                using (var p = RoundRect(book, Sf(2.2f)))
                    g.DrawPath(pen, p);
                // 左侧装订环（小本本标志）
                float rx1 = x + w * 0.11f, rx2 = x + w * 0.28f;
                g.DrawLine(pen, rx1, y + h * 0.30f, rx2, y + h * 0.30f);
                g.DrawLine(pen, rx1, y + h * 0.50f, rx2, y + h * 0.50f);
                g.DrawLine(pen, rx1, y + h * 0.70f, rx2, y + h * 0.70f);
                // 内部文字横线
                float lx1 = x + w * 0.39f, lx2 = x + w * 0.74f;
                g.DrawLine(pen, lx1, y + h * 0.37f, lx2, y + h * 0.37f);
                g.DrawLine(pen, lx1, y + h * 0.58f, x + w * 0.66f, y + h * 0.58f);
            }
        }

        public static Icon CreateAppIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                var rect = new RectangleF(1f, 1f, 30f, 30f);
                using (var path = RoundRect(rect, 8f))
                using (var bg = new LinearGradientBrush(rect, Color.FromArgb(16, 185, 129), Color.FromArgb(14, 116, 144), 45f))
                    g.FillPath(bg, path);
                using (var pen = new Pen(Color.White, 3.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(pen, 8.5f, 8.5f, 15f, 15f, 45f, 270f);
                using (var dot = new SolidBrush(Color.FromArgb(230, 255, 255, 255)))
                    g.FillEllipse(dot, 20.5f, 14.2f, 3.8f, 3.8f);
                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (var tmp = Icon.FromHandle(hIcon))
                        return (Icon)tmp.Clone();
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        public static void DrawNavIcon(Graphics g, string key, RectangleF r, Color color)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float x = r.X, y = r.Y, w = r.Width, h = r.Height;
            using (var pen = new Pen(color, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var brush = new SolidBrush(color))
            {
                if (key == "dashboard")
                {
                    float g2 = w * 0.42f;
                    g.DrawRectangle(pen, x + 1, y + 1, g2, g2);
                    g.DrawRectangle(pen, x + w - g2 - 1, y + 1, g2, g2);
                    g.DrawRectangle(pen, x + 1, y + h - g2 - 1, g2, g2);
                    g.DrawRectangle(pen, x + w - g2 - 1, y + h - g2 - 1, g2, g2);
                }
                else if (key == "login2fa")
                {
                    PointF[] pts = new PointF[]
                    {
                        new PointF(x + w / 2f, y + 0.5f),
                        new PointF(x + w - 1.5f, y + h * 0.25f),
                        new PointF(x + w - 1.5f, y + h * 0.58f),
                        new PointF(x + w / 2f, y + h - 0.5f),
                        new PointF(x + 1.5f, y + h * 0.58f),
                        new PointF(x + 1.5f, y + h * 0.25f)
                    };
                    g.DrawPolygon(pen, pts);
                    g.DrawLine(pen, x + w * 0.34f, y + h * 0.52f, x + w * 0.47f, y + h * 0.65f);
                    g.DrawLine(pen, x + w * 0.47f, y + h * 0.65f, x + w * 0.70f, y + h * 0.38f);
                }
                else if (key == "instances")
                {
                    using (var p = RoundRect(new RectangleF(x + 0.5f, y + 1.5f, w - 1f, h - 3f), 3f))
                        g.DrawPath(pen, p);
                    g.DrawLine(pen, x + w * 0.24f, y + h * 0.36f, x + w * 0.44f, y + h * 0.52f);
                    g.DrawLine(pen, x + w * 0.44f, y + h * 0.52f, x + w * 0.24f, y + h * 0.68f);
                    g.DrawLine(pen, x + w * 0.52f, y + h * 0.68f, x + w * 0.76f, y + h * 0.68f);
                }
                else if (key == "doctor")
                {
                    PointF[] pts = new PointF[]
                    {
                        new PointF(x + 0.5f, y + h * 0.55f),
                        new PointF(x + w * 0.26f, y + h * 0.55f),
                        new PointF(x + w * 0.40f, y + h * 0.18f),
                        new PointF(x + w * 0.58f, y + h * 0.85f),
                        new PointF(x + w * 0.72f, y + h * 0.45f),
                        new PointF(x + w - 0.5f, y + h * 0.45f)
                    };
                    g.DrawLines(pen, pts);
                }
                else if (key == "trash")
                {
                    g.DrawLine(pen, x + 1f, y + h * 0.25f, x + w - 1f, y + h * 0.25f);
                    g.DrawLine(pen, x + w * 0.34f, y + 1f, x + w * 0.66f, y + 1f);
                    g.DrawLine(pen, x + w * 0.22f, y + h * 0.25f, x + w * 0.28f, y + h - 1f);
                    g.DrawLine(pen, x + w * 0.78f, y + h * 0.25f, x + w * 0.72f, y + h - 1f);
                    g.DrawLine(pen, x + w * 0.28f, y + h - 1f, x + w * 0.72f, y + h - 1f);
                    g.DrawLine(pen, x + w * 0.44f, y + h * 0.44f, x + w * 0.44f, y + h * 0.76f);
                    g.DrawLine(pen, x + w * 0.56f, y + h * 0.44f, x + w * 0.56f, y + h * 0.76f);
                }
                else if (key == "settings")
                {
                    float y1 = y + h * 0.22f, y2 = y + h * 0.50f, y3 = y + h * 0.78f;
                    g.DrawLine(pen, x + 1f, y1, x + w - 1f, y1);
                    g.DrawLine(pen, x + 1f, y2, x + w - 1f, y2);
                    g.DrawLine(pen, x + 1f, y3, x + w - 1f, y3);
                    g.FillEllipse(brush, x + w * 0.25f - 2.3f, y1 - 2.3f, 4.6f, 4.6f);
                    g.FillEllipse(brush, x + w * 0.68f - 2.3f, y2 - 2.3f, 4.6f, 4.6f);
                    g.FillEllipse(brush, x + w * 0.40f - 2.3f, y3 - 2.3f, 4.6f, 4.6f);
                }
            }
        }

        static Icon _sharedAppIcon;

        public static void ApplyDialogIcon(Form form)
        {
            if (form == null) return;
            try
            {
                if (_sharedAppIcon == null) _sharedAppIcon = CreateAppIcon();
                if (_sharedAppIcon != null) form.Icon = _sharedAppIcon;
            }
            catch { }
        }

        public static void DrawCheckBox(Graphics g, Rectangle bounds, int state)
        {
            // state: 0 = unchecked, 1 = checked, 2 = indeterminate, 3 = disabled (protected)
            float sz = Sf(15f);
            float cx = bounds.Left + (bounds.Width - sz) / 2f;
            float cy = bounds.Top + (bounds.Height - sz) / 2f;
            var r = new RectangleF(cx, cy, sz, sz);
            using (var path = RoundRect(r, Sf(3.5f)))
            {
                if (state == 1)
                {
                    using (var br = new SolidBrush(Emerald)) g.FillPath(br, path);
                    using (var pen = new Pen(Emerald, 1f)) g.DrawPath(pen, path);
                    using (var cp = new Pen(Color.White, Sf(1.9f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    {
                        g.DrawLines(cp, new[]
                        {
                            new PointF(cx + sz * 0.22f, cy + sz * 0.52f),
                            new PointF(cx + sz * 0.43f, cy + sz * 0.73f),
                            new PointF(cx + sz * 0.78f, cy + sz * 0.30f)
                        });
                    }
                }
                else if (state == 2)
                {
                    using (var br = new SolidBrush(EmeraldBg)) g.FillPath(br, path);
                    using (var pen = new Pen(Emerald, 1.2f)) g.DrawPath(pen, path);
                    using (var dp = new Pen(Emerald, Sf(2f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawLine(dp, cx + sz * 0.26f, cy + sz * 0.5f, cx + sz * 0.74f, cy + sz * 0.5f);
                }
                else if (state == 3)
                {
                    using (var br = new SolidBrush(BgCard)) g.FillPath(br, path);
                    using (var pen = new Pen(Border, 1.2f)) g.DrawPath(pen, path);
                    using (var lp = new Pen(TextMuted, Sf(1.4f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        // 简化锁形标识：锁环 + 锁体
                        g.DrawArc(lp, cx + sz * 0.31f, cy + sz * 0.14f, sz * 0.38f, sz * 0.42f, 180f, 180f);
                        g.DrawRectangle(lp, cx + sz * 0.23f, cy + sz * 0.44f, sz * 0.54f, sz * 0.38f);
                    }
                }
                else
                {
                    using (var br = new SolidBrush(BgInput)) g.FillPath(br, path);
                    using (var pen = new Pen(BorderStrong, 1.2f)) g.DrawPath(pen, path);
                }
            }
        }

        public static Panel WrapRoundedBox(Control inner, Color bg, Color borderColor, int radiusLogical, Padding pad)
        {
            bool useStrong = (borderColor.ToArgb() == BorderStrong.ToArgb());
            bool useDefault = (borderColor.ToArgb() == Border.ToArgb());
            int bgRole = bg.ToArgb() == BgCard.ToArgb() ? 1
                : (bg.ToArgb() == BgTerminal.ToArgb() ? 2
                : (bg.ToArgb() == BgInput.ToArgb() ? 3
                : (bg.ToArgb() == BgCardAlt.ToArgb() ? 4 : 0)));
            var box = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.Transparent,
                Padding = pad
            };
            EnableDoubleBuffer(box);
            box.Paint += delegate(object s, PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new RectangleF(0.5f, 0.5f, box.Width - 1.5f, box.Height - 1.5f);
                Color liveBg = bgRole == 1 ? BgCard : (bgRole == 2 ? BgTerminal : (bgRole == 3 ? BgInput : (bgRole == 4 ? BgCardAlt : bg)));
                Color liveBorder = useStrong ? BorderStrong : (useDefault ? Border : borderColor);
                using (var p = RoundRect(rect, Sf(radiusLogical)))
                using (var br = new SolidBrush(liveBg))
                using (var pen = new Pen(liveBorder, 1f))
                {
                    g.FillPath(br, p);
                    g.DrawPath(pen, p);
                }
            };
            if (inner != null)
            {
                inner.Dock = DockStyle.Fill;
                box.Controls.Add(inner);
            }
            return box;
        }

        public static Panel CreateDialogHeader(string heading, string subtitle, Control rightAction)
        {
            var head = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = rightAction != null ? 2 : 1,
                RowCount = string.IsNullOrEmpty(subtitle) ? 1 : 2,
                BackColor = BgSidebar,
                Padding = Pad(20, 14, 20, 12),
                Margin = new Padding(0)
            };
            EnableDoubleBuffer(head);
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            if (rightAction != null) head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            head.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            if (!string.IsNullOrEmpty(subtitle)) head.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            head.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var pen = new Pen(Border, 1f))
                    e.Graphics.DrawLine(pen, 0, head.Height - 1, head.Width, head.Height - 1);
            };

            var lblTitle = new Label
            {
                Text = heading ?? "",
                Font = FSubTitle,
                ForeColor = TextPrimary,
                AutoSize = true,
                Margin = Pad(0, 0, 12, string.IsNullOrEmpty(subtitle) ? 0 : 4)
            };
            head.Controls.Add(lblTitle, 0, 0);

            if (rightAction != null)
            {
                rightAction.Margin = Pad(10, 2, 0, 0);
                head.Controls.Add(rightAction, 1, 0);
                if (!string.IsNullOrEmpty(subtitle)) head.SetRowSpan(rightAction, 2);
            }

            if (!string.IsNullOrEmpty(subtitle))
            {
                var lblSub = new Label
                {
                    Text = subtitle,
                    Font = FTiny,
                    ForeColor = TextSecondary,
                    AutoSize = true,
                    MaximumSize = new Size(S(680), 0),
                    Margin = new Padding(0)
                };
                head.Controls.Add(lblSub, 0, 1);
            }
            return head;
        }

        public static Panel CreateDialogFooter(int heightLogical)
        {
            var footer = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = S(Math.Max(heightLogical, 62)),
                BackColor = BgSidebar,
                Padding = Pad(20, 14, 20, 14)
            };
            EnableDoubleBuffer(footer);
            footer.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var pen = new Pen(Border, 1f))
                    e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
            };
            return footer;
        }

        public static ContextMenuStrip CreateDarkMenu()
        {
            var m = new ContextMenuStrip();
            m.Renderer = new DarkToolStripRenderer();
            m.BackColor = BgCard;
            m.ForeColor = TextPrimary;
            m.Font = FBody;
            m.ShowImageMargin = false;
            m.Padding = new Padding(S(4), S(5), S(4), S(5));
            m.ItemAdded += delegate(object s, ToolStripItemEventArgs e)
            {
                var mi = e.Item as ToolStripMenuItem;
                if (mi != null) mi.Padding = new Padding(S(6), S(4), S(10), S(4));
            };
            return m;
        }
    }

    internal sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color MenuBorder { get { return Theme.BorderStrong; } }
        public override Color MenuItemBorder { get { return Color.Transparent; } }
        public override Color MenuItemSelected { get { return Theme.BgCardHover; } }
        public override Color MenuItemSelectedGradientBegin { get { return Theme.BgCardHover; } }
        public override Color MenuItemSelectedGradientEnd { get { return Theme.BgCardHover; } }
        public override Color MenuItemPressedGradientBegin { get { return Theme.BgSelectedRow; } }
        public override Color MenuItemPressedGradientEnd { get { return Theme.BgSelectedRow; } }
        public override Color ToolStripDropDownBackground { get { return Theme.BgCard; } }
        public override Color ImageMarginGradientBegin { get { return Theme.BgCard; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.BgCard; } }
        public override Color ImageMarginGradientEnd { get { return Theme.BgCard; } }
        public override Color SeparatorDark { get { return Theme.Border; } }
        public override Color SeparatorLight { get { return Theme.Border; } }
    }

    internal sealed class DarkToolStripRenderer : ToolStripProfessionalRenderer
    {
        public DarkToolStripRenderer() : base(new DarkColorTable()) { RoundedEdges = false; }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rc = new RectangleF(Theme.Sf(3f), Theme.Sf(1f), e.Item.Width - Theme.Sf(7f), e.Item.Height - Theme.Sf(2.5f));
            if (e.Item.Enabled && (e.Item.Selected || e.Item.Pressed))
            {
                Color fill = e.Item.Pressed ? Theme.BgSelectedRow : Theme.BgCardHover;
                using (var path = Theme.RoundRect(rc, Theme.Sf(6f)))
                using (var br = new SolidBrush(fill))
                using (var pen = new Pen(Theme.BorderStrong, 1f))
                {
                    g.FillPath(br, path);
                    g.DrawPath(pen, path);
                }
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Theme.TextPrimary : Theme.TextMuted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using (var pen = new Pen(Theme.Border))
            {
                int y = e.Item.Height / 2;
                e.Graphics.DrawLine(pen, Theme.S(10), y, e.Item.Width - Theme.S(10), y);
            }
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var pen = new Pen(Theme.BorderStrong))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
            }
        }
    }
}
