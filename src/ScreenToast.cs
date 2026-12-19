// ScreenToast.cs —— 屏幕居中轻量完成提醒（无任务栏图标、不抢焦点、自动关闭）
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace CodexPanel
{
    internal sealed class ScreenToast : Form
    {
        readonly string _message;
        readonly Color _accent;
        readonly Timer _timer;

        ScreenToast(string message, Color accent, int durationMs)
        {
            _message = message ?? "";
            _accent = accent;
            Text = "CodexPanel 提示";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Theme.BgToast;

            Size measured = TextRenderer.MeasureText(_message, Theme.FBody);
            int w = Math.Max(Theme.S(260), Math.Min(Theme.S(660), measured.Width + Theme.S(64)));
            int h = Theme.S(48);
            ClientSize = new Size(w, h);
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(area.Left + (area.Width - w) / 2, area.Top + (area.Height - h) / 2);

            using (var path = Theme.RoundRect(new RectangleF(0, 0, w - 1, h - 1), Theme.Sf(10f)))
                Region = new Region(path);

            _timer = new Timer { Interval = Math.Max(1500, durationMs) };
            _timer.Tick += delegate { _timer.Stop(); Close(); };
            Click += delegate { _timer.Stop(); Close(); };
        }

        public static void Show(string message, Color accent, int durationMs)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            try
            {
                var form = new ScreenToast(message, accent, durationMs);
                form.Show();
                form._timer.Start();
            }
            catch { }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return cp;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (var path = Theme.RoundRect(new RectangleF(0.5f, 0.5f, Width - 2f, Height - 2f), Theme.Sf(10f)))
            using (var fill = new SolidBrush(Theme.BgToast))
            using (var border = new Pen(_accent, 1.4f))
            {
                g.FillPath(fill, path);
                g.DrawPath(border, path);
            }
            float dot = Theme.Sf(8f);
            using (var brush = new SolidBrush(_accent))
                g.FillEllipse(brush, Theme.Sf(18f), (Height - dot) / 2f, dot, dot);
            using (var tb = new SolidBrush(Theme.TextPrimary))
                g.DrawString(_message, Theme.FBody, tb, new RectangleF(Theme.Sf(36f), 0f, Width - Theme.Sf(52f), Height), Theme.SfCenter);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _timer != null) _timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
