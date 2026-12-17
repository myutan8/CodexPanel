// Controls.cs —— 全 DPI 自适应双缓冲深色控件（自动宽度圆角按钮、深色下拉框、深色数字步进器、输入框、额度卡、KPI 卡、防封横幅）
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace CodexPanel
{
    internal enum ButtonVariant
    {
        Primary,
        Secondary,
        Blue,
        Indigo,
        GradientOAuth,
        Danger,
        Amber,
        Ghost
    }

    internal sealed class ModernButton : Control, IButtonControl
    {
        ButtonVariant _variant = ButtonVariant.Secondary;
        bool _hovered;
        bool _pressed;
        bool _focused;
        bool _isDefault;
        bool _fixedWidth;
        DialogResult _dialogResult = DialogResult.None;

        public DialogResult DialogResult
        {
            get { return _dialogResult; }
            set { _dialogResult = value; }
        }

        public void NotifyDefault(bool value)
        {
            if (_isDefault != value) { _isDefault = value; Invalidate(); }
        }

        public void PerformClick()
        {
            if (Enabled && Visible) OnClick(EventArgs.Empty);
        }

        public ButtonVariant Variant
        {
            get { return _variant; }
            set { _variant = value; Invalidate(); }
        }

        public int CornerRadius = 8;
        public bool PillShape;
        string _iconKey = ""; // 可选矢量前置图标："sun" / "moon" / "play" / "trash" / "power"

        public string IconKey
        {
            get { return _iconKey; }
            set { _iconKey = value ?? ""; if (!_fixedWidth) FitWidth(48); Invalidate(); }
        }

        public ModernButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
            Font = Theme.FBody;
            Cursor = Cursors.Hand;
            Size = new Size(Theme.S(90), Theme.S(32));
            BackColor = Color.Transparent;
        }

        public ModernButton(string text, ButtonVariant variant, int minWidthLogical) : this()
        {
            _variant = variant;
            Text = text;
            FitWidth(minWidthLogical);
        }

        public void SetFixedWidth(int widthPx)
        {
            _fixedWidth = true;
            Width = widthPx;
        }

        public void FitWidth(int minWidthLogical)
        {
            if (_fixedWidth) return;
            Size measured = TextRenderer.MeasureText(Text ?? "", Font);
            int minPx = Theme.S(minWidthLogical);
            int extra = _variant == ButtonVariant.GradientOAuth ? Theme.S(38)
                : (!string.IsNullOrEmpty(_iconKey) ? Theme.S(PillShape ? 42 : 34) : Theme.S(PillShape ? 26 : 22));
            Width = Math.Max(minPx, measured.Width + extra);
        }

        protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hovered = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnGotFocus(EventArgs e) { _focused = true; Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { _focused = false; Invalidate(); base.OnLostFocus(e); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                PerformClick();
            }
            base.OnKeyDown(e);
        }
        protected override void OnTextChanged(EventArgs e) { if (!_fixedWidth) FitWidth(48); Invalidate(); base.OnTextChanged(e); }
        protected override void OnFontChanged(EventArgs e) { if (!_fixedWidth) FitWidth(48); Invalidate(); base.OnFontChanged(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color bg, border, fg;
            bool vibrantGrad = false;
            if (!Enabled)
            {
                bg = Theme.IsLight ? Color.FromArgb(241, 245, 249) : Color.FromArgb(20, 27, 42);
                border = Theme.Border;
                fg = Theme.TextMuted;
            }
            else if (_variant == ButtonVariant.Primary)
            {
                vibrantGrad = true;
                bg = _pressed ? Theme.EmeraldDark : (_hovered ? Color.FromArgb(16, 178, 124) : (Theme.IsLight ? Color.FromArgb(5, 150, 105) : Color.FromArgb(14, 159, 110)));
                border = Theme.IsLight ? Color.FromArgb(4, 120, 87) : Color.FromArgb(52, 211, 153);
                fg = Color.White;
            }
            else if (_variant == ButtonVariant.Blue)
            {
                vibrantGrad = true;
                bg = _pressed ? Color.FromArgb(29, 78, 216) : (_hovered ? Color.FromArgb(59, 130, 246) : (Theme.IsLight ? Color.FromArgb(37, 99, 235) : Color.FromArgb(37, 99, 220)));
                border = Theme.IsLight ? Color.FromArgb(29, 78, 216) : Color.FromArgb(96, 165, 250);
                fg = Color.White;
            }
            else if (_variant == ButtonVariant.Indigo)
            {
                vibrantGrad = true;
                bg = _pressed ? Color.FromArgb(67, 56, 202) : (_hovered ? Color.FromArgb(124, 92, 255) : (Theme.IsLight ? Color.FromArgb(99, 102, 241) : Color.FromArgb(109, 82, 240)));
                border = Theme.IsLight ? Color.FromArgb(79, 70, 229) : Color.FromArgb(167, 139, 250);
                fg = Color.White;
            }
            else if (_variant == ButtonVariant.Danger)
            {
                if (Theme.IsLight)
                {
                    bg = _pressed ? Color.FromArgb(185, 28, 28) : (_hovered ? Color.FromArgb(220, 38, 38) : Color.FromArgb(254, 242, 242));
                    border = Color.FromArgb(248, 113, 113);
                    fg = (_hovered || _pressed) ? Color.White : Color.FromArgb(185, 28, 28);
                }
                else
                {
                    vibrantGrad = true;
                    bg = _pressed ? Color.FromArgb(153, 27, 27) : (_hovered ? Color.FromArgb(205, 36, 68) : Color.FromArgb(168, 28, 54));
                    border = Theme.Red;
                    fg = Color.FromArgb(255, 235, 238);
                }
            }
            else if (_variant == ButtonVariant.Amber)
            {
                if (Theme.IsLight)
                {
                    bg = _pressed ? Color.FromArgb(146, 64, 14) : (_hovered ? Color.FromArgb(180, 83, 9) : Color.FromArgb(254, 243, 199));
                    border = Color.FromArgb(217, 119, 6);
                    fg = (_hovered || _pressed) ? Color.White : Color.FromArgb(146, 64, 14);
                }
                else
                {
                    vibrantGrad = true;
                    bg = _pressed ? Color.FromArgb(146, 64, 14) : (_hovered ? Color.FromArgb(217, 119, 6) : Color.FromArgb(180, 83, 9));
                    border = Color.FromArgb(251, 191, 36);
                    fg = Color.FromArgb(255, 251, 235);
                }
            }
            else if (_variant == ButtonVariant.Ghost)
            {
                bg = _hovered ? Theme.BgCardHover : Color.Transparent;
                border = _hovered ? Theme.BorderStrong : Color.Transparent;
                fg = _hovered ? Theme.TextPrimary : Theme.TextSecondary;
            }
            else
            {
                if (PillShape)
                {
                    if (Theme.IsLight)
                    {
                        bg = _pressed ? Color.FromArgb(226, 232, 240) : (_hovered ? Color.FromArgb(241, 245, 249) : Color.FromArgb(255, 255, 255));
                        border = _hovered ? Color.FromArgb(148, 163, 184) : Color.FromArgb(203, 213, 225);
                        fg = Theme.TextPrimary;
                    }
                    else
                    {
                        bg = _pressed ? Color.FromArgb(28, 38, 56) : (_hovered ? Color.FromArgb(46, 60, 84) : Color.FromArgb(34, 45, 64));
                        border = _hovered ? Color.FromArgb(100, 116, 139) : Color.FromArgb(66, 82, 108);
                        fg = Theme.TextPrimary;
                    }
                }
                else
                {
                    if (Theme.IsLight)
                    {
                        bg = _pressed ? Color.FromArgb(226, 232, 240) : (_hovered ? Color.FromArgb(241, 245, 249) : Color.FromArgb(255, 255, 255));
                        border = _hovered ? Color.FromArgb(148, 163, 184) : Color.FromArgb(203, 213, 225);
                        fg = Theme.TextPrimary;
                    }
                    else
                    {
                        bg = _pressed ? Theme.BgHeader : (_hovered ? Color.FromArgb(38, 49, 70) : Color.FromArgb(27, 35, 52));
                        border = _hovered ? Color.FromArgb(88, 106, 134) : Color.FromArgb(52, 66, 90);
                        fg = Theme.TextPrimary;
                    }
                }
            }

            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            if (_variant == ButtonVariant.GradientOAuth && Enabled)
            {
                Color g1 = _pressed ? Color.FromArgb(29, 78, 216) : (_hovered ? Color.FromArgb(59, 130, 246) : Color.FromArgb(37, 99, 235));
                Color g2 = _pressed ? Color.FromArgb(8, 145, 178) : (_hovered ? Color.FromArgb(34, 211, 238) : Color.FromArgb(6, 182, 212));
                using (var path = Theme.RoundRect(rect, Theme.Sf(8f)))
                using (var br = new LinearGradientBrush(rect, g1, g2, 0f))
                using (var pen = new Pen(Color.FromArgb(125, 200, 255), 1f))
                {
                    g.FillPath(br, path);
                    g.DrawPath(pen, path);
                    using (var sheen = new Pen(Color.FromArgb(65, 255, 255, 255), 1f))
                        g.DrawLine(sheen, rect.Left + Theme.Sf(8f), rect.Top + 1f, rect.Right - Theme.Sf(8f), rect.Top + 1f);
                }
                SizeF textSz = g.MeasureString(Text, Theme.FBodyBold);
                float iconSz = Theme.Sf(14f);
                float gap = Theme.Sf(6f);
                float totalW = iconSz + gap + textSz.Width;
                float startX = (Width - totalW) / 2f;
                float iy = (Height - iconSz) / 2f;
                using (var gpen = new Pen(Color.White, 1.35f))
                {
                    g.DrawEllipse(gpen, startX, iy, iconSz, iconSz);
                    g.DrawEllipse(gpen, startX + iconSz * 0.27f, iy, iconSz * 0.46f, iconSz);
                    g.DrawLine(gpen, startX + 1f, iy + iconSz * 0.5f, startX + iconSz - 1f, iy + iconSz * 0.5f);
                }
                using (var tb = new SolidBrush(Color.White))
                {
                    g.DrawString(Text, Theme.FBodyBold, tb, new RectangleF(startX + iconSz + gap, 0f, Width - startX - iconSz - gap, Height), Theme.SfLeftCenter);
                }
                return;
            }

            float rad = PillShape ? (Height - 2f) / 2f : Theme.Sf(CornerRadius);
            using (var path = Theme.RoundRect(rect, rad))
            {
                if (bg != Color.Transparent)
                {
                    if (vibrantGrad && Enabled)
                    {
                        Color topCol = Color.FromArgb(
                            Math.Min(255, bg.R + 22),
                            Math.Min(255, bg.G + 22),
                            Math.Min(255, bg.B + 22));
                        Color botCol = Color.FromArgb(
                            Math.Max(0, bg.R - 12),
                            Math.Max(0, bg.G - 12),
                            Math.Max(0, bg.B - 12));
                        using (var br = new LinearGradientBrush(rect, topCol, botCol, 90f))
                            g.FillPath(br, path);
                    }
                    else
                    {
                        using (var b = new SolidBrush(bg)) g.FillPath(b, path);
                    }
                }
                if (border != Color.Transparent)
                {
                    Color bcol = (_focused && Enabled) ? Theme.Sky : border;
                    using (var p = new Pen(bcol, (_focused && Enabled) ? 1.4f : 1f)) g.DrawPath(p, path);
                }

                // 顶部细腻高光（Antigravity 质感）
                if (!PillShape && Enabled && _variant != ButtonVariant.Ghost && Width > 20 && Height > 18)
                {
                    int alpha = vibrantGrad ? 58 : (Theme.IsLight ? 110 : 22);
                    using (var sheen = new Pen(Color.FromArgb(alpha, 255, 255, 255), 1f))
                        g.DrawLine(sheen, rect.Left + rad, rect.Top + 1f, rect.Right - rad, rect.Top + 1f);
                }
            }

            Font drawFont = (vibrantGrad && Enabled && Font == Theme.FBody) ? Theme.FBodyBold : Font;
            if (!string.IsNullOrEmpty(_iconKey))
            {
                SizeF textSz = g.MeasureString(Text, drawFont, 1000, StringFormat.GenericTypographic);
                float iconSz = Theme.Sf(13.5f);
                float gap = Theme.Sf(5.5f);
                float totalW = iconSz + gap + textSz.Width;
                float sx = Math.Max(Theme.Sf(PillShape ? 11f : 8f), (Width - totalW) / 2f);
                float iy = (Height - iconSz) / 2f;
                Color iconCol = (PillShape && _variant == ButtonVariant.Secondary && !_hovered) ? Theme.TextSecondary : fg;
                if (_iconKey == "sun" || _iconKey == "moon")
                    Theme.DrawThemeGlyph(g, _iconKey == "sun", new RectangleF(sx, iy, iconSz, iconSz), fg);
                else
                    Theme.DrawActionGlyph(g, _iconKey, new RectangleF(sx, iy, iconSz, iconSz), iconCol);
                using (var tb = new SolidBrush(fg))
                    g.DrawString(Text, drawFont, tb, new RectangleF(sx + iconSz + gap, 0f, Width - sx - iconSz - gap - Theme.Sf(6f), Height), Theme.SfLeftCenterEllipsis);
            }
            else
            {
                using (var tb = new SolidBrush(fg))
                    g.DrawString(Text, drawFont, tb, new RectangleF(4, 0, Width - 8, Height), Theme.SfCenterEllipsis);
            }
        }
    }

    // 圆角语义状态徽章（替代纯方框 Label，用于 Python 助手就绪态、计数徽章等）
    internal sealed class StatusPill : Control
    {
        Color _pillBg = Theme.EmeraldBg;
        Color _pillFg = Theme.Emerald;
        Color _pillBorder = Theme.EmeraldBorder;
        bool _hovered;

        public StatusPill()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            Font = Theme.FTiny;
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Height = Theme.S(28);
            Width = Theme.S(128);
        }

        public void SetState(string text, Color bg, Color fg, Color border)
        {
            Text = text ?? "";
            _pillBg = bg;
            _pillFg = fg;
            _pillBorder = border;
            FitWidth();
            Invalidate();
        }

        public void FitWidth()
        {
            Size sz = TextRenderer.MeasureText(Text ?? "", Font);
            Width = Math.Max(Theme.S(76), sz.Width + Theme.S(22));
        }

        protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            float rad = (Height - 2f) / 2f;
            using (var path = Theme.RoundRect(rect, rad))
            using (var br = new SolidBrush(_pillBg))
            using (var pen = new Pen(_hovered ? _pillFg : _pillBorder, 1f))
            {
                g.FillPath(br, path);
                g.DrawPath(pen, path);
            }
            using (var tb = new SolidBrush(_pillFg))
                g.DrawString(Text, Font, tb, new RectangleF(Theme.Sf(6f), 0f, Width - Theme.Sf(12f), Height), Theme.SfCenterEllipsis);
        }
    }

    // 100% 纯深色圆角下拉选择控件（彻底取代 WinForms 刺眼白底 ComboBox）
    internal sealed class DarkDropdown : Control
    {
        readonly List<string> _items = new List<string>();
        int _selectedIndex = -1;
        bool _hovered;
        Color? _accentColor;

        public Color? AccentColor
        {
            get { return _accentColor; }
            set { _accentColor = value; Invalidate(); }
        }

        public event EventHandler SelectedIndexChanged;

        public int Count { get { return _items.Count; } }

        public int SelectedIndex
        {
            get { return _selectedIndex; }
            set
            {
                int next = (value >= 0 && value < _items.Count) ? value : (_items.Count > 0 ? 0 : -1);
                if (_selectedIndex != next)
                {
                    _selectedIndex = next;
                    Invalidate();
                    if (SelectedIndexChanged != null) SelectedIndexChanged(this, EventArgs.Empty);
                }
            }
        }

        public string SelectedText
        {
            get { return (_selectedIndex >= 0 && _selectedIndex < _items.Count) ? _items[_selectedIndex] : ""; }
        }

        public DarkDropdown()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Font = Theme.FBody;
            Cursor = Cursors.Hand;
            Size = new Size(Theme.S(110), Theme.S(32));
            BackColor = Theme.BgCanvas;
        }

        public void SetItems(IEnumerable<string> items, int selectIndex)
        {
            _items.Clear();
            if (items != null) _items.AddRange(items);
            _selectedIndex = (_items.Count > 0 && selectIndex >= 0 && selectIndex < _items.Count) ? selectIndex : (_items.Count > 0 ? 0 : -1);
            Invalidate();
        }

        public void SelectByValue(string val)
        {
            if (string.IsNullOrEmpty(val)) return;
            for (int i = 0; i < _items.Count; i++)
            {
                if (string.Equals(_items[i], val, StringComparison.OrdinalIgnoreCase))
                {
                    SelectedIndex = i;
                    return;
                }
            }
        }

        protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (!Enabled || e.Button != MouseButtons.Left || _items.Count == 0) return;
            var m = Theme.CreateDarkMenu();
            m.MinimumSize = new Size(Math.Max(Width, Theme.S(110)), 0);
            for (int i = 0; i < _items.Count; i++)
            {
                int idx = i;
                string txt = _items[i];
                var item = new ToolStripMenuItem((idx == _selectedIndex ? "● " : "   ") + txt);
                item.Click += delegate { SelectedIndex = idx; };
                m.Items.Add(item);
            }
            m.Closed += delegate { BeginInvoke(new Action(delegate { try { m.Dispose(); } catch { } })); };
            m.Show(this, new Point(0, Height + 2));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            Color fillCol = !Enabled
                ? (Theme.IsLight ? Color.FromArgb(241, 245, 249) : Color.FromArgb(18, 24, 36))
                : (_hovered ? Theme.BgCardHover : Theme.BgInput);
            Color bdCol = !Enabled ? Theme.Border : (_hovered ? Theme.Sky : (_accentColor.HasValue ? Color.FromArgb(160, _accentColor.Value) : Theme.BorderStrong));
            Color txtCol = !Enabled ? Theme.TextMuted : (_accentColor.HasValue ? _accentColor.Value : Theme.TextPrimary);
            using (var path = Theme.RoundRect(rect, Theme.Sf(8f)))
            using (var fill = new SolidBrush(fillCol))
            using (var border = new Pen(bdCol, _accentColor.HasValue && Enabled ? 1.25f : 1f))
            {
                g.FillPath(fill, path);
                g.DrawPath(border, path);
            }

            string disp = string.IsNullOrEmpty(SelectedText) ? "—" : SelectedText;
            using (var tb = new SolidBrush(txtCol))
            {
                g.DrawString(disp, Font, tb, new RectangleF(Theme.Sf(10f), 0f, Width - Theme.Sf(28f), Height), Theme.SfLeftCenterEllipsis);
            }

            // 右侧箭头 ▾
            float ax = Width - Theme.Sf(15f);
            float ay = Height / 2f - Theme.Sf(1.5f);
            Color arrowCol = !Enabled ? Theme.TextMuted : (_accentColor.HasValue ? _accentColor.Value : Theme.TextSecondary);
            using (var pen = new Pen(arrowCol, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(pen, ax - Theme.Sf(3.5f), ay, ax, ay + Theme.Sf(3.5f));
                g.DrawLine(pen, ax, ay + Theme.Sf(3.5f), ax + Theme.Sf(3.5f), ay);
            }
        }
    }

    // 纯深色数字步进器（取代白底刺眼的 NumericUpDown）
    internal sealed class DarkStepper : Control
    {
        int _min = 0;
        int _max = 100;
        int _val = 0;
        int _step = 1;
        RectangleF _minusRect;
        RectangleF _plusRect;
        int _hoverBtn; // -1 minus, 1 plus, 0 none
        TextBox _editBox;

        public event EventHandler ValueChanged;

        public int Minimum { get { return _min; } set { _min = value; if (_val < _min) Value = _min; } }
        public int Maximum { get { return _max; } set { _max = value; if (_val > _max) Value = _max; } }
        public int Step { get { return _step; } set { _step = Math.Max(1, value); } }

        public int Value
        {
            get { return _val; }
            set
            {
                int clamped = Math.Max(_min, Math.Min(_max, value));
                if (_val != clamped)
                {
                    _val = clamped;
                    Invalidate();
                    if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
                }
            }
        }

        public DarkStepper(int min, int max, int val, int step)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            _min = min; _max = max; _val = Math.Max(min, Math.Min(max, val)); _step = Math.Max(1, step);
            Font = Theme.FMono;
            BackColor = Theme.BgCanvas;
            Cursor = Cursors.Hand;
            Size = new Size(Theme.S(82), Theme.S(28));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!Enabled) return;
            int h = _minusRect.Contains(e.Location) ? -1 : (_plusRect.Contains(e.Location) ? 1 : 0);
            if (h != _hoverBtn) { _hoverBtn = h; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hoverBtn != 0) { _hoverBtn = 0; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            if (!Enabled) _hoverBtn = 0;
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (!Enabled || e.Button != MouseButtons.Left) return;
            if (_minusRect.Contains(e.Location)) Value = _val - _step;
            else if (_plusRect.Contains(e.Location)) Value = _val + _step;
            else BeginInlineEdit();
        }

        void BeginInlineEdit()
        {
            if (_editBox != null) return;
            int left = (int)Math.Ceiling(_minusRect.Right) + 1;
            int right = (int)Math.Floor(_plusRect.Left) - 1;
            if (right - left < 14) return;
            int th = Math.Max(14, Font.Height + 2);
            var tb = new TextBox
            {
                BorderStyle = BorderStyle.None,
                TextAlign = HorizontalAlignment.Center,
                Font = Font,
                BackColor = Theme.BgInput,
                ForeColor = Theme.TextPrimary,
                Text = _val.ToString(),
                MaxLength = 4,
                Location = new Point(left, Math.Max(1, (Height - th) / 2)),
                Size = new Size(right - left, th)
            };
            bool finished = false;
            Action<bool> finish = delegate(bool commit)
            {
                if (finished) return;
                finished = true;
                if (commit)
                {
                    int parsed;
                    if (int.TryParse((tb.Text ?? "").Trim(), out parsed)) Value = parsed;
                }
                _editBox = null;
                try { Controls.Remove(tb); tb.Dispose(); } catch { }
                Invalidate();
            };
            tb.KeyDown += delegate(object s, KeyEventArgs ke)
            {
                if (ke.KeyCode == Keys.Enter) { ke.SuppressKeyPress = true; finish(true); }
                else if (ke.KeyCode == Keys.Escape) { ke.SuppressKeyPress = true; finish(false); }
            };
            tb.KeyPress += delegate(object s, KeyPressEventArgs pe)
            {
                if (!char.IsControl(pe.KeyChar) && !char.IsDigit(pe.KeyChar)) pe.Handled = true;
            };
            tb.LostFocus += delegate { finish(true); };
            _editBox = tb;
            Controls.Add(tb);
            tb.Focus();
            tb.SelectAll();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!Enabled) return;
            if (e.Delta > 0) Value = _val + _step;
            else if (e.Delta < 0) Value = _val - _step;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            float bw = Math.Min(Theme.Sf(22f), (Width - 6f) / 3f);
            _minusRect = new RectangleF(1f, 1f, bw, Height - 2f);
            _plusRect = new RectangleF(Width - bw - 1f, 1f, bw, Height - 2f);

            Color fillCol = Enabled ? Theme.BgInput : (Theme.IsLight ? Color.FromArgb(241, 245, 249) : Color.FromArgb(18, 24, 36));
            Color bdCol = Enabled ? Theme.BorderStrong : Theme.Border;
            using (var path = Theme.RoundRect(rect, Theme.Sf(7f)))
            using (var fill = new SolidBrush(fillCol))
            using (var pen = new Pen(bdCol, 1f))
            {
                g.FillPath(fill, path);
                var state = g.Save();
                g.SetClip(path);
                if (Enabled && _hoverBtn == -1) using (var hb = new SolidBrush(Theme.BgCardHover)) g.FillRectangle(hb, _minusRect);
                if (Enabled && _hoverBtn == 1) using (var hb = new SolidBrush(Theme.BgCardHover)) g.FillRectangle(hb, _plusRect);
                using (var sep = new Pen(Theme.Border, 1f))
                {
                    g.DrawLine(sep, _minusRect.Right, 2, _minusRect.Right, Height - 2);
                    g.DrawLine(sep, _plusRect.Left, 2, _plusRect.Left, Height - 2);
                }
                g.Restore(state);
                g.DrawPath(pen, path);
            }

            using (var bDim = new SolidBrush(Enabled ? Theme.TextSecondary : Theme.TextMuted))
            using (var bVal = new SolidBrush(Enabled ? Theme.TextPrimary : Theme.TextMuted))
            {
                g.DrawString("−", Theme.FBodyBold, bDim, _minusRect, Theme.SfCenter);
                g.DrawString("+", Theme.FBodyBold, bDim, _plusRect, Theme.SfCenter);
                g.DrawString(_val.ToString(), Font, bVal, new RectangleF(_minusRect.Right, 0, _plusRect.Left - _minusRect.Right, Height), Theme.SfCenter);
            }
        }
    }

    internal sealed class NavItemButton : Control
    {
        public string IconKey = "dashboard";
        public string BadgeText = "";
        public Color BadgeColor = Theme.BgInput;
        public Color BadgeFg = Theme.TextSecondary;
        bool _selected;
        bool _hovered;

        public bool Selected
        {
            get { return _selected; }
            set { if (_selected != value) { _selected = value; Invalidate(); } }
        }

        public NavItemButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Size = new Size(Theme.S(220), Theme.S(40));
            BackColor = Theme.BgSidebar;
            Cursor = Cursors.Hand;
        }

        public void SetBadge(string text, Color bg, Color fg)
        {
            BadgeText = text ?? "";
            BadgeColor = bg;
            BadgeFg = fg;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Theme.BgSidebar);

            var rect = new RectangleF(Theme.Sf(10f), Theme.Sf(2f), Width - Theme.Sf(20f), Height - Theme.Sf(4f));
            if (_selected)
            {
                using (var path = Theme.RoundRect(rect, Theme.Sf(8f)))
                using (var fill = new SolidBrush(Theme.BgNavSelected))
                using (var border = new Pen(Theme.BorderNavSelected, 1f))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(border, path);
                }
                using (var bar = Theme.RoundRect(new RectangleF(Theme.Sf(10f), Theme.Sf(9f), Theme.Sf(3.5f), Height - Theme.Sf(18f)), 2f))
                using (var br = new SolidBrush(Theme.Emerald))
                    g.FillPath(br, bar);
            }
            else if (_hovered)
            {
                using (var path = Theme.RoundRect(rect, Theme.Sf(8f)))
                using (var fill = new SolidBrush(Theme.BgNavHover))
                    g.FillPath(fill, path);
            }

            float iconSz = Theme.Sf(15f);
            Color iconColor = _selected ? Theme.Emerald : (_hovered ? Theme.TextPrimary : Theme.TextSecondary);
            Theme.DrawNavIcon(g, IconKey, new RectangleF(Theme.Sf(22f), (Height - iconSz) / 2f, iconSz, iconSz), iconColor);

            using (var tb = new SolidBrush(_selected ? Theme.TextPrimary : (_hovered ? Theme.TextPrimary : Theme.TextSecondary)))
            {
                g.DrawString(Text, _selected ? Theme.FBodyBold : Theme.FBody, tb, new RectangleF(Theme.Sf(46f), 0f, Width - Theme.Sf(86f), Height), Theme.SfLeftCenter);
            }

            if (!string.IsNullOrEmpty(BadgeText))
            {
                SizeF sz = g.MeasureString(BadgeText, Theme.FTiny);
                float bw = Math.Max(Theme.Sf(22f), sz.Width + Theme.Sf(10f));
                float bh = Theme.Sf(19f);
                float bx = Width - bw - Theme.Sf(18f);
                float by = (Height - bh) / 2f;
                using (var bp = Theme.RoundRect(new RectangleF(bx, by, bw, bh), bh / 2f))
                using (var bb = new SolidBrush(BadgeColor))
                using (var bt = new SolidBrush(BadgeFg))
                {
                    g.FillPath(bb, bp);
                    g.DrawString(BadgeText, Theme.FTiny, bt, new RectangleF(bx, by - 0.5f, bw, bh + 1f), Theme.SfCenter);
                }
            }
        }
    }

    internal sealed class ModernInputBox : Control
    {
        readonly TextBox _inner;
        string _placeholder = "";
        bool _focused;

        public string Placeholder
        {
            get { return _placeholder; }
            set { _placeholder = value ?? ""; UpdateInnerVisibility(); Invalidate(); }
        }

        public override string Text
        {
            get { return _inner.Text; }
            set { _inner.Text = value ?? ""; UpdateInnerVisibility(); Invalidate(); }
        }

        public TextBox Inner { get { return _inner; } }
        public new event EventHandler TextChanged;
        public event KeyEventHandler InputKeyDown;

        public ModernInputBox()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.BgCanvas;
            Cursor = Cursors.IBeam;
            Size = new Size(Theme.S(190), Theme.S(32));

            _inner = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = Theme.BgInput,
                ForeColor = Theme.TextPrimary,
                Font = Theme.FBody
            };
            _inner.Enter += delegate { _focused = true; _inner.Visible = true; Invalidate(); };
            _inner.Leave += delegate { _focused = false; UpdateInnerVisibility(); Invalidate(); };
            _inner.TextChanged += delegate
            {
                UpdateInnerVisibility();
                if (TextChanged != null) TextChanged(this, EventArgs.Empty);
            };
            _inner.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (InputKeyDown != null) InputKeyDown(this, e);
            };
            Click += delegate { _inner.Visible = true; _inner.Focus(); };
            Controls.Add(_inner);
            Resize += delegate { LayoutInner(); };
            LayoutInner();
            UpdateInnerVisibility();
        }

        void LayoutInner()
        {
            int pad = Theme.S(10);
            int y = Math.Max(3, (Height - _inner.PreferredHeight) / 2);
            _inner.Location = new Point(pad, y);
            _inner.Width = Math.Max(20, Width - pad * 2);
        }

        void UpdateInnerVisibility()
        {
            // 未聚焦且为空时隐藏原生 TextBox，由自绘层渲染锐利占位提示（兼顾高 DPI 与截图呈现）
            _inner.Visible = _focused || !string.IsNullOrEmpty(_inner.Text);
        }

        public new void Focus() { _inner.Visible = true; _inner.Focus(); }

        public void SyncTheme()
        {
            _inner.BackColor = Theme.BgInput;
            _inner.ForeColor = Theme.TextPrimary;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var path = Theme.RoundRect(rect, Theme.Sf(7f)))
            using (var fill = new SolidBrush(Theme.BgInput))
            using (var pen = new Pen(_focused ? Theme.Sky : Theme.BorderStrong, _focused ? 1.3f : 1f))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }

            if (!_inner.Visible && !string.IsNullOrEmpty(_placeholder))
            {
                using (var b = new SolidBrush(Theme.TextMuted))
                {
                    g.DrawString(_placeholder, Theme.FSmall, b, new RectangleF(Theme.Sf(10f), 0f, Width - Theme.Sf(20f), Height), Theme.SfLeftCenterEllipsis);
                }
            }
        }
    }

    internal sealed class AccountSummaryBanner : Control
    {
        string _email = "未登录";
        string _plan = "";
        string _label = "";
        string _expiry = "";
        bool _loggedIn;
        AccountSnapshot _recommended;

        public event EventHandler RecommendClicked;

        RectangleF _recRect;
        bool _hoverRec;

        public bool RecommendationIsCurrent
        {
            get
            {
                if (_recommended == null) return false;
                if (_recommended.IsActive) return true;
                return !string.IsNullOrEmpty(_label)
                    && string.Equals(_recommended.Label, _label, StringComparison.OrdinalIgnoreCase);
            }
        }

        public AccountSummaryBanner()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.BgCanvas;
        }

        public void SetData(string email, string plan, string label, string expiry, bool loggedIn, AntiBanReport antiBan, AccountSnapshot recommended)
        {
            _email = string.IsNullOrEmpty(email) ? "未登录" : email;
            _plan = plan ?? "";
            _label = label ?? "";
            _expiry = expiry ?? "";
            _loggedIn = loggedIn;
            _recommended = recommended;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            bool hr = !_recRect.IsEmpty && _recRect.Contains(e.Location);
            if (hr != _hoverRec)
            {
                _hoverRec = hr;
                Cursor = hr ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hoverRec)
            {
                _hoverRec = false; Cursor = Cursors.Default; Invalidate();
            }
            base.OnMouseLeave(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if (!_recRect.IsEmpty && _recRect.Contains(e.Location) && RecommendClicked != null) { RecommendClicked(this, EventArgs.Empty); return; }
            }
            base.OnMouseClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            if (Width < 100 || Height < 60) return;

            _recRect = RectangleF.Empty;

            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var path = Theme.RoundRect(rect, Theme.Sf(11f)))
            {
                using (var fill = new LinearGradientBrush(rect, Theme.BgCardAlt, Theme.BgCard, 18f))
                    g.FillPath(fill, path);

                var state = g.Save();
                g.SetClip(path);
                Color glowColor = _loggedIn ? Theme.Emerald : Theme.Sky;
                using (var glow = new SolidBrush(Color.FromArgb(18, glowColor)))
                    g.FillEllipse(glow, Width - Theme.Sf(220f), -Theme.Sf(85f), Theme.Sf(290f), Theme.Sf(220f));
                g.Restore(state);

                using (var pen = new Pen(Theme.Border, 1f))
                    g.DrawPath(pen, path);
            }

            float pad = Theme.Sf(16f);
            float pillH = Theme.Sf(20f);
            float emailH = Theme.Sf(28f);
            float gap = Theme.Sf(5f);
            float blockH = pillH + gap + emailH;
            float topY = Math.Max(Theme.Sf(10f), (Height - blockH) / 2f);
            using (var dot = new SolidBrush(_loggedIn ? Theme.Emerald : Theme.TextMuted))
                g.FillEllipse(dot, pad, topY + Theme.Sf(6f), Theme.Sf(7f), Theme.Sf(7f));

            string capText = "当前激活账号";
            float capX = pad + Theme.Sf(13f);
            using (var bDim = new SolidBrush(Theme.TextSecondary))
                g.DrawString(capText, Theme.FSmallBold, bDim, capX, topY + Theme.Sf(1f));

            float badgeX = capX + g.MeasureString(capText, Theme.FSmallBold).Width + Theme.Sf(8f);
            if (!string.IsNullOrEmpty(_plan))
            {
                Color pbg, pfg, pbd;
                Theme.GetPlanColors(_plan, out pbg, out pfg, out pbd);
                float pw = Theme.DrawPill(g, badgeX, topY, pillH, _plan.ToUpperInvariant(), Theme.FTiny, pbg, pfg, pbd);
                badgeX += pw + Theme.Sf(6f);
            }
            if (!string.IsNullOrEmpty(_label))
            {
                Theme.DrawPill(g, badgeX, topY, pillH, "存档: " + _label, Theme.FTiny, Theme.BgInput, Theme.TextSecondary, Theme.BorderStrong);
            }

            // 右侧垂直居中：推荐安全切号 / 启动当前账号胶囊按钮
            float rightLimit = Width - pad;
            if (_recommended != null)
            {
                bool currentRec = RecommendationIsCurrent;
                string prefix = currentRec ? "启动" : "推荐安全切号";
                string target = currentRec ? "" : (_recommended.Label ?? "");
                Font prefixFont = currentRec ? Theme.FSmallBold : Theme.FTiny;
                Font targetFont = Theme.FSmallBold;
                float iconSize = Theme.Sf(14f);
                float chipGap = Theme.Sf(6f);
                float arrowSize = Theme.Sf(8f);
                float innerPad = Theme.Sf(11f);
                SizeF prefixSz = g.MeasureString(prefix, prefixFont);
                SizeF targetSz = target.Length > 0 ? g.MeasureString(target, targetFont) : SizeF.Empty;
                float rw = innerPad * 2f + iconSize + chipGap + prefixSz.Width;
                if (target.Length > 0) rw += chipGap + targetSz.Width + chipGap + arrowSize;
                float rh = Theme.Sf(30f);
                _recRect = new RectangleF(Width - rw - pad, (Height - rh) / 2f, rw, rh);
                rightLimit = Math.Min(rightLimit, _recRect.Left - Theme.Sf(14f));

                Color accent = currentRec ? Theme.Emerald : Theme.Sky;
                Color bg = currentRec ? Theme.EmeraldBg : (_hoverRec ? Theme.SkyBg : Theme.BgInput);
                Color border = currentRec ? Theme.EmeraldBorder : (_hoverRec ? Theme.Sky : Theme.SkyBorder);
                Color targetColor = currentRec ? Theme.Emerald : (_hoverRec ? Theme.Sky : Theme.TextPrimary);
                using (var rp = Theme.RoundRect(_recRect, rh / 2f))
                using (var rb = new SolidBrush(bg))
                using (var rpen = new Pen(border, 1f))
                {
                    g.FillPath(rb, rp);
                    g.DrawPath(rpen, rp);

                    float ix = _recRect.X + innerPad;
                    float iy = _recRect.Y + (_recRect.Height - iconSize) / 2f;
                    if (currentRec)
                        Theme.DrawActionGlyph(g, "play", new RectangleF(ix, iy, iconSize, iconSize), accent);
                    else
                        DrawRecommendShield(g, new RectangleF(ix, iy, iconSize, iconSize), accent);

                    float tx = ix + iconSize + chipGap;
                    using (var sf = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Near, FormatFlags = StringFormatFlags.NoWrap })
                    {
                        using (var prefixBrush = new SolidBrush(currentRec ? Theme.Emerald : Theme.TextSecondary))
                            g.DrawString(prefix, prefixFont, prefixBrush, new RectangleF(tx, _recRect.Y, prefixSz.Width + 2f, _recRect.Height), sf);
                        tx += prefixSz.Width + chipGap;
                        if (target.Length > 0)
                        {
                            using (var targetBrush = new SolidBrush(targetColor))
                                g.DrawString(target, targetFont, targetBrush, new RectangleF(tx, _recRect.Y, targetSz.Width + 2f, _recRect.Height), sf);
                            tx += targetSz.Width + chipGap;
                            using (var arrowPen = new Pen(accent, Theme.Sf(1.5f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                            {
                                float cx = tx + arrowSize * 0.2f;
                                float cy = _recRect.Y + _recRect.Height / 2f;
                                g.DrawLines(arrowPen, new[]
                                {
                                    new PointF(cx, cy - arrowSize * 0.48f),
                                    new PointF(cx + arrowSize * 0.64f, cy),
                                    new PointF(cx, cy + arrowSize * 0.48f)
                                });
                            }
                        }
                    }
                }
            }

            // 主邮箱（自动截断不压右侧徽章）
            float emailY = topY + pillH + gap;
            using (var bEmail = new SolidBrush(_loggedIn ? Theme.TextPrimary : Theme.TextMuted))
            {
                string mainTxt = _loggedIn ? _email : "未登录 · 请在官方 Codex 客户端登录后点下方「保存当前」";
                Font mainFont = _loggedIn ? Theme.FTitle : Theme.FHeading;
                g.DrawString(mainTxt, mainFont, bEmail, new RectangleF(pad, emailY, Math.Max(120f, rightLimit - pad), emailH), Theme.SfLeftEllipsis);
            }
        }

        static void DrawRecommendShield(Graphics g, RectangleF r, Color color)
        {
            using (var pen = new Pen(color, Theme.Sf(1.35f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var path = new GraphicsPath())
            {
                float x = r.X, y = r.Y, w = r.Width, h = r.Height;
                path.AddLines(new[]
                {
                    new PointF(x + w * 0.50f, y + h * 0.06f),
                    new PointF(x + w * 0.86f, y + h * 0.22f),
                    new PointF(x + w * 0.80f, y + h * 0.66f),
                    new PointF(x + w * 0.50f, y + h * 0.96f),
                    new PointF(x + w * 0.20f, y + h * 0.66f),
                    new PointF(x + w * 0.14f, y + h * 0.22f)
                });
                path.CloseFigure();
                g.DrawPath(pen, path);
                g.DrawLines(pen, new[]
                {
                    new PointF(x + w * 0.32f, y + h * 0.48f),
                    new PointF(x + w * 0.45f, y + h * 0.62f),
                    new PointF(x + w * 0.70f, y + h * 0.34f)
                });
            }
        }
    }

    internal sealed class QuotaMeterCard : Control
    {
        public string TitleText = "";
        public Color Accent = Theme.Sky;
        public QuotaWindow Window;
        public DateTime? UpdatedAt;
        public string EmptyMessage = "暂无本机额度记录";

        public QuotaMeterCard()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.BgCanvas;
        }

        public void SetData(QuotaWindow window, DateTime? updatedAt, string emptyMessage)
        {
            Window = window;
            UpdatedAt = updatedAt;
            EmptyMessage = emptyMessage ?? "";
            Invalidate();
        }

        static string HumanLeft(TimeSpan ts)
        {
            if (ts.TotalSeconds <= 0) return "已重置";
            if (ts.TotalDays >= 1) return ((int)ts.TotalDays) + " 天 " + ts.Hours + " 小时";
            if (ts.TotalHours >= 1) return ((int)ts.TotalHours) + " 小时 " + ts.Minutes + " 分钟";
            return Math.Max(1, ts.Minutes) + " 分钟";
        }

        static void BarColors(double remaining, out Color a, out Color b)
        {
            if (remaining >= 50) { a = Theme.Emerald; b = Theme.Sky; }
            else if (remaining >= 20) { a = Theme.Amber; b = Color.FromArgb(251, 191, 36); }
            else { a = Theme.Red; b = Color.FromArgb(248, 113, 113); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            if (Width < 50 || Height < 50) return;

            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var path = Theme.RoundRect(rect, Theme.Sf(11f)))
            {
                using (var fill = new LinearGradientBrush(rect, Theme.BgCardAlt, Theme.BgCard, 35f))
                    g.FillPath(fill, path);

                var state = g.Save();
                g.SetClip(path);
                using (var glow = new SolidBrush(Color.FromArgb(18, Accent)))
                    g.FillEllipse(glow, Width - Theme.Sf(110f), -Theme.Sf(55f), Theme.Sf(180f), Theme.Sf(150f));
                using (var topBar = new SolidBrush(Color.FromArgb(165, Accent)))
                    g.FillRectangle(topBar, 0f, 0f, Width, Theme.Sf(2.5f));
                g.Restore(state);

                using (var pen = new Pen(Theme.Border, 1f))
                    g.DrawPath(pen, path);
            }

            float pad = Theme.Sf(15f);
            using (var bAccent = new SolidBrush(Accent))
                g.DrawString(TitleText, Theme.FBodyBold, bAccent, pad, Theme.Sf(12f));

            if (UpdatedAt.HasValue)
            {
                string upd = "采样 " + UpdatedAt.Value.ToString("MM-dd HH:mm");
                var sz = g.MeasureString(upd, Theme.FTiny);
                using (var bDim = new SolidBrush(Theme.TextMuted))
                    g.DrawString(upd, Theme.FTiny, bDim, Width - sz.Width - pad, Theme.Sf(14f));
            }

            bool has = Window != null;
            bool stale = has && Window.IsResetPassed;
            double rem = stale ? 100.0 : (has ? Window.RemainingPercent : 0.0);
            string big = !has ? "—" : (stale ? "100%*" : Math.Round(rem).ToString("0") + "%");
            Color bigColor = Theme.TextPrimary;
            if (has && !stale)
            {
                if (rem < 20) bigColor = Theme.Red;
                else if (rem < 50) bigColor = Theme.Amber;
            }
            else if (stale) bigColor = Theme.Emerald;

            float bigY = Theme.Sf(33f);
            using (var bBig = new SolidBrush(has ? bigColor : Theme.TextMuted))
                g.DrawString(big, Theme.FBigNum, bBig, pad - Theme.Sf(2f), bigY);

            if (has)
            {
                var bigSize = g.MeasureString(big, Theme.FBigNum);
                string subMetric = stale ? "周期已重置（待下次刷新）" : ("剩余 " + Window.RemainingPercent.ToString("0.#") + "%");
                using (var bDim2 = new SolidBrush(Theme.TextSecondary))
                    g.DrawString(subMetric, Theme.FSmall, bDim2, pad + bigSize.Width + Theme.Sf(2f), bigY + Theme.Sf(17f));
            }

            float barH = Theme.Sf(7.5f);
            float barY = Height - Theme.Sf(34f);
            float barW = Math.Max(10f, Width - pad * 2f);
            using (var trackPath = Theme.RoundRect(new RectangleF(pad, barY, barW, barH), barH / 2f))
            using (var trackBrush = new SolidBrush(Theme.TrackBg))
                g.FillPath(trackBrush, trackPath);

            if (has)
            {
                float fillW = barW * (float)(rem / 100.0);
                if (fillW > 0)
                {
                    fillW = Math.Max(barH, Math.Min(barW, fillW));
                    Color ca, cb;
                    BarColors(rem, out ca, out cb);
                    using (var fillPath = Theme.RoundRect(new RectangleF(pad, barY, fillW, barH), barH / 2f))
                    using (var barFill = new LinearGradientBrush(new RectangleF(pad, barY, fillW, barH), ca, cb, 0f))
                        g.FillPath(barFill, fillPath);
                }
            }

            string bottom;
            if (has)
            {
                if (!Window.HasResetTime) bottom = "实时配额已同步（未返回重置时间）";
                else if (stale) bottom = "上次重置时间 " + Window.ResetsAt.ToString("MM-dd HH:mm") + " 已过";
                else
                {
                    var ts = Window.ResetsAt - DateTime.Now;
                    bottom = "重置 " + Window.ResetsAt.ToString("MM-dd HH:mm") + " · " + HumanLeft(ts) + "后";
                }
            }
            else bottom = EmptyMessage;

            using (var bBottom = new SolidBrush(Theme.TextMuted))
                g.DrawString(bottom, Theme.FTiny, bBottom, new RectangleF(pad, Height - Theme.Sf(20f), Math.Max(40f, Width - pad * 2f), Theme.Sf(17f)), Theme.SfLeftEllipsis);
        }
    }

    internal sealed class KpiMiniCard : Control
    {
        public string Caption = "";
        public string ValueText = "0";
        public string SubText = "";
        public Color Accent = Theme.Sky;

        public KpiMiniCard()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.BgCanvas;
        }

        public void SetData(string value, string sub, Color accent)
        {
            ValueText = value ?? "0";
            SubText = sub ?? "";
            Accent = accent;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            if (Width < 40 || Height < 40) return;

            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var path = Theme.RoundRect(rect, Theme.Sf(10f)))
            using (var fill = new SolidBrush(Theme.BgCard))
            using (var pen = new Pen(Theme.Border, 1f))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }

            float pad = Theme.Sf(12f);
            using (var dot = new SolidBrush(Accent))
                g.FillEllipse(dot, pad, Theme.Sf(12f), Theme.Sf(6.5f), Theme.Sf(6.5f));
            using (var bCap = new SolidBrush(Theme.TextSecondary))
                g.DrawString(Caption, Theme.FTiny, bCap, pad + Theme.Sf(11f), Theme.Sf(9f));

            // 大数字放左下，副标题并排放在数字右侧（彻底杜绝垂直叠字！）
            float valY = Theme.Sf(27f);
            SizeF valSz = g.MeasureString(ValueText, Theme.FKpiNum);
            using (var bVal = new SolidBrush(Theme.TextPrimary))
                g.DrawString(ValueText, Theme.FKpiNum, bVal, pad - Theme.Sf(1f), valY);

            if (!string.IsNullOrEmpty(SubText))
            {
                float subX = pad + valSz.Width + Theme.Sf(4f);
                float availW = Width - subX - Theme.Sf(8f);
                if (availW > Theme.Sf(24f))
                {
                    using (var bSub = new SolidBrush(Theme.TextMuted))
                    {
                        g.DrawString(SubText, Theme.FTiny, bSub, new RectangleF(subX, valY + Theme.Sf(5f), availW, Theme.Sf(18f)), Theme.SfLeftCenterEllipsis);
                    }
                }
            }
        }
    }

    internal sealed class ModernProgressBar : Control
    {
        int _value;
        int _maximum = 100;
        string _label = "";
        Color _barColorA = Theme.Emerald;
        Color _barColorB = Theme.Sky;

        public void SetProgress(int current, int total, string label, bool errorState)
        {
            _maximum = Math.Max(1, total);
            _value = Math.Max(0, Math.Min(_maximum, current));
            _label = label ?? "";
            if (errorState) { _barColorA = Theme.Amber; _barColorB = Theme.Red; }
            else { _barColorA = Theme.Emerald; _barColorB = Theme.Sky; }
            Invalidate();
        }

        public ModernProgressBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.BgCanvas;
            Height = Theme.S(24);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            var rect = new RectangleF(0.5f, 1.5f, Width - 1.5f, Height - 3f);
            using (var track = Theme.RoundRect(rect, Theme.Sf(6f)))
            using (var tb = new SolidBrush(Theme.BgInput))
            using (var pen = new Pen(Theme.Border, 1f))
            {
                g.FillPath(tb, track);
                if (_value > 0 && _maximum > 0)
                {
                    float w = Math.Max(Theme.Sf(12f), rect.Width * ((float)_value / _maximum));
                    var fillRect = new RectangleF(rect.X, rect.Y, Math.Min(rect.Width, w), rect.Height);
                    using (var fp = Theme.RoundRect(fillRect, Theme.Sf(6f)))
                    using (var fg = new LinearGradientBrush(fillRect, _barColorA, _barColorB, 0f))
                        g.FillPath(fg, fp);
                }
                g.DrawPath(pen, track);
            }

            if (!string.IsNullOrEmpty(_label))
            {
                using (var b = new SolidBrush(Theme.TextPrimary))
                {
                    g.DrawString(_label, Theme.FTiny, b, rect, Theme.SfCenterEllipsis);
                }
            }
        }
    }

    internal sealed class ToastOverlay : Control
    {
        string _message = "";
        Color _accent = Theme.Emerald;
        readonly Timer _timer;

        public ToastOverlay()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Visible = false;
            Height = Theme.S(38);
            BackColor = Theme.BgCanvas;
            Cursor = Cursors.Hand;
            Click += delegate { Visible = false; _timer.Stop(); };
            _timer = new Timer { Interval = 3600 };
            _timer.Tick += delegate { _timer.Stop(); Visible = false; };
        }

        public void ShowToast(string message, Color accent, int durationMs)
        {
            _message = message ?? "";
            _accent = accent;
            Size sz = TextRenderer.MeasureText(_message, Theme.FBody);
            Width = Math.Max(Theme.S(220), Math.Min(Theme.S(580), sz.Width + Theme.S(46)));
            if (Parent != null)
                Location = new Point(Parent.ClientSize.Width - Width - Theme.S(20), Parent.ClientSize.Height - Height - Theme.S(18));
            Visible = true;
            BringToFront();
            Invalidate();
            _timer.Stop();
            _timer.Interval = Math.Max(1500, durationMs);
            _timer.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var path = Theme.RoundRect(rect, Theme.Sf(9f)))
            using (var fill = new SolidBrush(Theme.BgToast))
            using (var border = new Pen(_accent, 1.3f))
            {
                g.FillPath(fill, path);
                g.DrawPath(border, path);
            }
            float dotSz = Theme.Sf(8f);
            using (var dot = new SolidBrush(_accent))
                g.FillEllipse(dot, Theme.Sf(14f), (Height - dotSz) / 2f, dotSz, dotSz);
            using (var tb = new SolidBrush(Theme.TextPrimary))
            {
                g.DrawString(_message, Theme.FBody, tb, new RectangleF(Theme.Sf(30f), 0f, Width - Theme.Sf(42f), Height), Theme.SfLeftCenterEllipsis);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _timer != null) _timer.Dispose();
            base.Dispose(disposing);
        }
    }

    internal static class GridHelper
    {
        public static DataGridView CreateDarkGrid(bool multiSelect)
        {
            var grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                BackgroundColor = Theme.BgCard,
                BorderStyle = BorderStyle.None,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                ReadOnly = true,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = multiSelect,
                EnableHeadersVisualStyles = false,
                GridColor = Theme.Border,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
                ColumnHeadersHeight = Theme.S(36),
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
                RowTemplate = { Height = Theme.S(38) },
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                Font = Theme.FBody
            };
            Theme.EnableDoubleBuffer(grid);
            ApplyTheme(grid);
            return grid;
        }

        public static void ApplyTheme(DataGridView grid)
        {
            if (grid == null) return;
            grid.BackgroundColor = Theme.BgCard;
            grid.GridColor = Theme.Border;

            grid.DefaultCellStyle.BackColor = Theme.BgCard;
            grid.DefaultCellStyle.ForeColor = Theme.TextPrimary;
            grid.DefaultCellStyle.SelectionBackColor = Theme.BgSelectedRow;
            grid.DefaultCellStyle.SelectionForeColor = Theme.TextPrimary;
            grid.DefaultCellStyle.Padding = new Padding(Theme.S(8), 0, Theme.S(8), 0);

            grid.AlternatingRowsDefaultCellStyle.BackColor = Theme.BgTableAlt;
            grid.AlternatingRowsDefaultCellStyle.SelectionBackColor = Theme.BgSelectedRow;
            grid.AlternatingRowsDefaultCellStyle.SelectionForeColor = Theme.TextPrimary;

            grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.BgHeader;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Theme.TextSecondary;
            grid.ColumnHeadersDefaultCellStyle.Font = Theme.FSmallBold;
            grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Theme.BgHeader;
            grid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
            grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(Theme.S(8), 0, Theme.S(8), 0);
        }

        public static DataGridViewTextBoxColumn MakeCol(string name, string header, int fillWeight, bool sortable)
        {
            return new DataGridViewTextBoxColumn
            {
                Name = name,
                HeaderText = header,
                MinimumWidth = Theme.S(48),
                FillWeight = fillWeight,
                SortMode = sortable ? DataGridViewColumnSortMode.Automatic : DataGridViewColumnSortMode.NotSortable,
                ReadOnly = true
            };
        }
    }
}
