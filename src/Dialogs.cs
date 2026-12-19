// Dialogs.cs —— Antigravity 现代风格全深浅适配子窗口集合（统一应用图标、圆角卡片文本框、高 DPI 零裁切布局）
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace CodexPanel
{
    internal static class DarkDialogs
    {
        static Form CreateBaseDialog(string title, int w, int h, bool resizable)
        {
            var f = new Form
            {
                Text = title,
                ClientSize = Theme.Sz(w, h),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = resizable ? FormBorderStyle.Sizable : FormBorderStyle.FixedDialog,
                MaximizeBox = resizable,
                MinimizeBox = false,
                BackColor = Theme.BgCanvas,
                ForeColor = Theme.TextPrimary,
                Font = Theme.FBody,
                AutoScaleMode = AutoScaleMode.None
            };
            if (resizable) f.MinimumSize = Theme.Sz(Math.Min(w, 560), Math.Min(h, 360));
            Theme.ApplyDarkTitleBar(f);
            Theme.ApplyDialogIcon(f);
            return f;
        }

        static Panel CreateHeaderBlock(string heading, string subtitle, Control rightAction)
        {
            return Theme.CreateDialogHeader(heading, subtitle, rightAction);
        }

        static void FlashCopied(ModernButton btn, string originText)
        {
            if (btn == null || btn.IsDisposed) return;
            btn.Text = "已复制 ✓";
            var t = new Timer { Interval = 1400 };
            t.Tick += delegate
            {
                t.Stop();
                t.Dispose();
                if (!btn.IsDisposed) btn.Text = originText;
            };
            t.Start();
        }

        static ModernButton MakeSmallCopyButton(string text, int width)
        {
            return new ModernButton(text, ButtonVariant.Secondary, width)
            {
                CornerRadius = 6,
                Height = Theme.S(28),
                Font = Theme.FTiny,
                Margin = Theme.Pad(0, 0, 4, 0)
            };
        }

        // 输入框占 72%（与下方专属代理框同宽），右侧 28% 放小复制按钮。
        static TableLayoutPanel MakeCopyInputRow(Control input, params Control[] buttons)
        {
            var row = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Theme.BgCanvas,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 72));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
            row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            input.Dock = DockStyle.Fill;
            row.Controls.Add(input, 0, 0);
            var flow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = Theme.BgCanvas,
                Margin = Theme.Pad(6, 5, 0, 4),
                Padding = new Padding(0)
            };
            if (buttons != null)
            {
                foreach (var b in buttons) if (b != null) flow.Controls.Add(b);
            }
            row.Controls.Add(flow, 1, 0);
            return row;
        }

        static void CopyWithFlash(Form owner, ModernButton btn, string text, string label)
        {
            if (string.IsNullOrEmpty(text))
            {
                MessageBox.Show(owner, "没有可复制的" + label + "。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try
            {
                Clipboard.SetText(text);
                FlashCopied(btn, btn.Text);
            }
            catch (Exception ex)
            {
                MessageBox.Show(owner, "复制" + label + "失败：" + ex.Message, "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        public static string PromptText(IWin32Window owner, string title, string prompt, string defaultValue)
        {
            using (var f = CreateBaseDialog(title, 480, 210, false))
            {
                var head = CreateHeaderBlock(title, prompt, null);
                var body = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas, Padding = Theme.Pad(20, 16, 20, 12) };
                var tb = new ModernInputBox { Text = defaultValue ?? "", Dock = DockStyle.Top, Height = Theme.S(36) };
                body.Controls.Add(tb);

                var footer = Theme.CreateDialogFooter(62);
                var flow = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                var ok = new ModernButton("确定", ButtonVariant.Primary, 88) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                var cancel = new ModernButton("取消", ButtonVariant.Secondary, 80) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
                ok.Click += delegate { f.DialogResult = DialogResult.OK; f.Close(); };
                cancel.Click += delegate { f.DialogResult = DialogResult.Cancel; f.Close(); };
                tb.InputKeyDown += delegate(object s, KeyEventArgs e)
                {
                    if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; f.DialogResult = DialogResult.OK; f.Close(); }
                    else if (e.KeyCode == Keys.Escape) { f.DialogResult = DialogResult.Cancel; f.Close(); }
                };
                flow.Controls.Add(ok);
                flow.Controls.Add(cancel);
                footer.Controls.Add(flow);

                f.AcceptButton = ok;
                f.CancelButton = cancel;
                f.Controls.Add(body);
                f.Controls.Add(head);
                f.Controls.Add(footer);
                f.Shown += delegate { tb.Focus(); tb.Inner.SelectAll(); };
                return f.ShowDialog(owner) == DialogResult.OK ? tb.Text.Trim() : null;
            }
        }

        public static bool EditAccountMeta(IWin32Window owner, string label, AccountMeta current, out string tag, out string note, out bool pinned)
        {
            tag = current != null ? current.Tag : "";
            note = current != null ? current.Note : "";
            pinned = current != null && current.Pinned;

            using (var f = CreateBaseDialog("编辑账号标签与备注 · " + label, 500, 310, false))
            {
                var head = CreateHeaderBlock("编辑标签与备注", "目标存档：" + label, null);

                var body = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 1,
                    RowCount = 5,
                    BackColor = Theme.BgCanvas,
                    Padding = Theme.Pad(20, 12, 20, 8)
                };
                body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(22)));
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(40)));
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(24)));
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(40)));
                body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

                body.Controls.Add(new Label { Text = "分组标签（多个标签用逗号分隔，如：主力, 美西）：", Dock = DockStyle.Fill, ForeColor = Theme.TextSecondary, Font = Theme.FTiny, TextAlign = ContentAlignment.BottomLeft }, 0, 0);
                var tbTag = new ModernInputBox { Text = tag, Placeholder = "可选，例如：主力, 高配额", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 4, 0, 2) };
                body.Controls.Add(tbTag, 0, 1);

                body.Controls.Add(new Label { Text = "自定义备注：", Dock = DockStyle.Fill, ForeColor = Theme.TextSecondary, Font = Theme.FTiny, TextAlign = ContentAlignment.BottomLeft }, 0, 2);
                var tbNote = new ModernInputBox { Text = note, Placeholder = "例如：续费日 25 号 / 仅用于代码审阅", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 4, 0, 2) };
                body.Controls.Add(tbNote, 0, 3);

                var chkPin = new CheckBox
                {
                    Text = "置顶该账号（在列表中排在最前）",
                    Checked = pinned,
                    AutoSize = true,
                    ForeColor = Theme.TextPrimary,
                    Margin = Theme.Pad(2, 10, 0, 0)
                };
                body.Controls.Add(chkPin, 0, 4);

                var footer = Theme.CreateDialogFooter(62);
                var flow = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                var ok = new ModernButton("保存", ButtonVariant.Primary, 88) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                var cancel = new ModernButton("取消", ButtonVariant.Secondary, 80) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
                ok.Click += delegate { f.DialogResult = DialogResult.OK; f.Close(); };
                cancel.Click += delegate { f.DialogResult = DialogResult.Cancel; f.Close(); };
                flow.Controls.Add(ok);
                flow.Controls.Add(cancel);
                footer.Controls.Add(flow);

                f.AcceptButton = ok;
                f.CancelButton = cancel;
                f.Controls.Add(body);
                f.Controls.Add(head);
                f.Controls.Add(footer);
                if (f.ShowDialog(owner) == DialogResult.OK)
                {
                    tag = tbTag.Text.Trim();
                    note = tbNote.Text.Trim();
                    pinned = chkPin.Checked;
                    return true;
                }
                return false;
            }
        }

        public static void ShowAccountDetail(IWin32Window owner, AccountSnapshot acc, bool privacyMode)
        {
            if (acc == null) return;
            using (var f = CreateBaseDialog("账号详情 · " + acc.Label, 680, 520, true))
            {
                var info = acc.Info ?? new AuthInfo();
                string sub = PrivacyHelper.MaskEmail(info.Email ?? "—", privacyMode) + " · 套餐 " +
                             (string.IsNullOrEmpty(info.Plan) ? "—" : info.Plan.ToUpperInvariant()) +
                             (acc.IsActive ? " · ● 当前激活使用中" : " · 备用存档");

                var btnOpenDir = new ModernButton("打开所在目录", ButtonVariant.Secondary, 104) { CornerRadius = 8, Height = Theme.S(32), Font = Theme.FTiny };
                btnOpenDir.Click += delegate
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(acc.FilePath) && File.Exists(acc.FilePath))
                            CodexService.StartDetached("explorer.exe", "/select,\"" + acc.FilePath + "\"", true);
                    }
                    catch { }
                };
                var head = CreateHeaderBlock("账号详情 · " + acc.Label, sub, btnOpenDir);

                var sb = new StringBuilder();
                sb.AppendLine("存档标签：     " + acc.Label);
                sb.AppendLine("当前状态：     " + (acc.IsActive ? "● 当前使用中" : "备用存档") + (acc.Warnings.Count > 0 ? "  (" + string.Join(" / ", acc.Warnings.ToArray()) + ")" : ""));
                sb.AppendLine("邮箱地址：     " + PrivacyHelper.MaskEmail(info.Email ?? "—", privacyMode));
                sb.AppendLine("订阅套餐：     " + (string.IsNullOrEmpty(info.Plan) ? "—" : info.Plan.ToUpperInvariant()));
                sb.AppendLine("Account ID：   " + (privacyMode ? PrivacyHelper.MaskSecret(info.AccountId, true) : (info.AccountId ?? "—")));
                sb.AppendLine("User ID：      " + (privacyMode ? PrivacyHelper.MaskSecret(info.UserId, true) : (info.UserId ?? "—")));
                sb.AppendLine("签发时间：     " + (info.IssuedAt.HasValue ? info.IssuedAt.Value.ToString("yyyy-MM-dd HH:mm:ss") : "—"));
                sb.AppendLine("Token 到期：   " + (info.ExpiresAt.HasValue ? info.ExpiresAt.Value.ToString("yyyy-MM-dd HH:mm:ss") : "—"));
                sb.AppendLine("上次刷新：     " + (info.LastRefresh ?? "—"));
                sb.AppendLine("Refresh Token：" + (info.HasRefresh ? "完整存在 ✓" : "缺失 ✗"));
                sb.AppendLine("独立实例：     " + (acc.HasInstance ? "已创建" : "未创建"));
                if (acc.Meta != null)
                {
                    if (!string.IsNullOrEmpty(acc.Meta.Tag)) sb.AppendLine("分组标签：     " + acc.Meta.Tag);
                    if (!string.IsNullOrEmpty(acc.Meta.Note)) sb.AppendLine("自定义备注：   " + acc.Meta.Note);
                    if (!string.IsNullOrEmpty(acc.Meta.SubscriptionUntil)) sb.AppendLine("订阅到期日：   " + acc.Meta.SubscriptionUntil);
                    if (!string.IsNullOrEmpty(acc.Meta.CachedQuotaAt))
                        sb.AppendLine("最近缓存额度： " + acc.QuotaSummaryText + "  (采样于 " + acc.Meta.CachedQuotaAt + ")");
                }
                sb.AppendLine("文件大小：     " + acc.SizeText);
                sb.AppendLine("文件路径：     " + acc.FilePath);

                var tb = new TextBox
                {
                    Multiline = true,
                    MaxLength = 0,
                    ReadOnly = true,
                    TabStop = false,
                    ScrollBars = ScrollBars.Vertical,
                    BackColor = Theme.BgTerminal,
                    ForeColor = Theme.TextPrimary,
                    BorderStyle = BorderStyle.None,
                    Font = Theme.FMono,
                    Text = sb.ToString()
                };
                var body = new Panel { Dock = DockStyle.Fill, Padding = Theme.Pad(18, 14, 18, 14), BackColor = Theme.BgCanvas };
                body.Controls.Add(Theme.WrapRoundedBox(tb, Theme.BgTerminal, Theme.BorderStrong, 9, Theme.Pad(14, 12, 10, 12)));

                var footer = Theme.CreateDialogFooter(62);
                var flow = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                var btnCopyEmail = new ModernButton("复制邮箱", ButtonVariant.Secondary, 88) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                btnCopyEmail.Click += delegate { if (!string.IsNullOrEmpty(info.Email)) try { Clipboard.SetText(info.Email); FlashCopied(btnCopyEmail, "复制邮箱"); } catch { } };
                var btnCopyId = new ModernButton("复制 AccountID", ButtonVariant.Secondary, 118) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                btnCopyId.Click += delegate { if (!string.IsNullOrEmpty(info.AccountId)) try { Clipboard.SetText(info.AccountId); FlashCopied(btnCopyId, "复制 AccountID"); } catch { } };
                var btnCopyRaw = new ModernButton("复制原始 JSON", ButtonVariant.Amber, 114) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                btnCopyRaw.Click += delegate
                {
                    try { if (File.Exists(acc.FilePath)) { Clipboard.SetText(File.ReadAllText(acc.FilePath, Encoding.UTF8)); FlashCopied(btnCopyRaw, "复制原始 JSON"); } } catch { }
                };
                var btnClose = new ModernButton("关闭", ButtonVariant.Secondary, 78) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
                btnClose.Click += delegate { f.Close(); };

                flow.Controls.Add(btnCopyEmail);
                flow.Controls.Add(btnCopyId);
                flow.Controls.Add(btnCopyRaw);
                flow.Controls.Add(btnClose);
                footer.Controls.Add(flow);

                f.CancelButton = btnClose;
                f.Controls.Add(body);
                f.Controls.Add(head);
                f.Controls.Add(footer);
                f.Shown += delegate { tb.SelectionStart = 0; tb.SelectionLength = 0; btnClose.Focus(); };
                f.ShowDialog(owner);
            }
        }

        public static string PromptPasteJson(IWin32Window owner)
        {
            using (var f = CreateBaseDialog("粘贴 JSON 导入账号", 700, 470, true))
            {
                var head = CreateHeaderBlock("粘贴 JSON / Token 导入账号",
                    "支持官方 auth.json、Cockpit JSON 数组、Sub2API JSON、Session JSON 或 JSONL（纯本地解析，不联网）", null);

                var tb = new TextBox
                {
                    Multiline = true,
                    MaxLength = 0,
                    ScrollBars = ScrollBars.Both,
                    AcceptsReturn = true,
                    BackColor = Theme.BgTerminal,
                    ForeColor = Theme.TextPrimary,
                    BorderStyle = BorderStyle.None,
                    Font = Theme.FMono
                };
                var host = new Panel { Dock = DockStyle.Fill, Padding = Theme.Pad(18, 14, 18, 14), BackColor = Theme.BgCanvas };
                host.Controls.Add(Theme.WrapRoundedBox(tb, Theme.BgTerminal, Theme.BorderStrong, 9, Theme.Pad(12, 10, 8, 10)));

                var footer = Theme.CreateDialogFooter(62);
                var flow = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                var btnPaste = new ModernButton("从剪贴板粘贴", ButtonVariant.Secondary, 110) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                btnPaste.Click += delegate { try { tb.Text = Clipboard.GetText(); } catch { } };
                var btnOk = new ModernButton("解析并导入", ButtonVariant.Primary, 104) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                btnOk.Click += delegate { f.DialogResult = DialogResult.OK; f.Close(); };
                var btnCancel = new ModernButton("取消", ButtonVariant.Secondary, 78) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
                btnCancel.Click += delegate { f.DialogResult = DialogResult.Cancel; f.Close(); };
                flow.Controls.Add(btnPaste);
                flow.Controls.Add(btnOk);
                flow.Controls.Add(btnCancel);
                footer.Controls.Add(flow);

                f.CancelButton = btnCancel;
                f.Controls.Add(host);
                f.Controls.Add(head);
                f.Controls.Add(footer);
                return f.ShowDialog(owner) == DialogResult.OK ? tb.Text : null;
            }
        }

        public static bool EditLoginAccount(IWin32Window owner, LoginAccount acc, bool isNew)
        {
            using (var f = CreateBaseDialog(isNew ? "新增登录 / 2FA 账号" : "编辑账号 · " + acc.Email, 580, 520, false))
            {
                var head = CreateHeaderBlock(
                    isNew ? "新增登录 / 2FA 账号" : "编辑账号凭据与专属代理",
                    isNew ? "填入邮箱、密码与 Base32 2FA 密钥（支持直接粘贴 otpauth:// 链接）" : ("账号：" + acc.Email),
                    null);

                var body = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 1,
                    RowCount = 10,
                    BackColor = Theme.BgCanvas,
                    Padding = Theme.Pad(20, 12, 20, 10)
                };
                body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(22))); // Email label
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(40))); // Email input
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(22))); // Pwd label
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(40))); // Pwd input
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(22))); // TOTP label + live code
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(40))); // TOTP input
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(22))); // Proxy / Locale labels
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(40))); // Proxy / Locale inputs
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(22))); // Note label
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(40))); // Note input

                body.Controls.Add(new Label { Text = "邮箱：", Dock = DockStyle.Fill, ForeColor = Theme.TextSecondary, Font = Theme.FTiny, TextAlign = ContentAlignment.BottomLeft }, 0, 0);
                var tbEmail = new ModernInputBox { Text = acc.Email, Placeholder = "user@example.com", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 4, 0, 4) };
                var btnCopyEmail = MakeSmallCopyButton("复制", 60);
                btnCopyEmail.Click += delegate { CopyWithFlash(f, btnCopyEmail, tbEmail.Text.Trim(), "邮箱"); };
                body.Controls.Add(MakeCopyInputRow(tbEmail, btnCopyEmail), 0, 1);

                body.Controls.Add(new Label { Text = "密码：", Dock = DockStyle.Fill, ForeColor = Theme.TextSecondary, Font = Theme.FTiny, TextAlign = ContentAlignment.BottomLeft }, 0, 2);
                var tbPwd = new ModernInputBox { Text = acc.Password, Placeholder = "登录密码", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 4, 0, 4) };
                var btnCopyPwd = MakeSmallCopyButton("复制", 60);
                btnCopyPwd.Click += delegate { CopyWithFlash(f, btnCopyPwd, tbPwd.Text, "密码"); };
                body.Controls.Add(MakeCopyInputRow(tbPwd, btnCopyPwd), 0, 3);

                var totpHeader = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.BgCanvas, Margin = new Padding(0), Padding = new Padding(0) };
                totpHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                totpHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                totpHeader.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                totpHeader.Controls.Add(new Label { Text = "2FA 密钥（Base32 或 otpauth:// URI）：", Dock = DockStyle.Fill, ForeColor = Theme.TextSecondary, Font = Theme.FTiny, TextAlign = ContentAlignment.BottomLeft }, 0, 0);
                var lblLiveCode = new Label { Text = "", AutoSize = true, ForeColor = Theme.Emerald, Font = Theme.FMonoBold, TextAlign = ContentAlignment.BottomRight, Margin = Theme.Pad(8, 3, 0, 0) };
                totpHeader.Controls.Add(lblLiveCode, 1, 0);
                body.Controls.Add(totpHeader, 0, 4);

                var tbTotp = new ModernInputBox { Text = acc.TotpSecret, Placeholder = "例如：GEZDGNBVGY3TQOJQ...", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 4, 0, 4) };
                var btnCopyTotp = MakeSmallCopyButton("复制密钥", 60);
                var btnCopyCode = MakeSmallCopyButton("复制实时码", 72);
                btnCopyTotp.Click += delegate { CopyWithFlash(f, btnCopyTotp, TotpEngine.NormalizeSecret(tbTotp.Text), "2FA 密钥"); };
                btnCopyCode.Click += delegate
                {
                    int rem;
                    string liveCode = TotpEngine.GenerateCode(tbTotp.Text, out rem);
                    CopyWithFlash(f, btnCopyCode, liveCode ?? "", "实时 2FA 验证码");
                };
                body.Controls.Add(MakeCopyInputRow(tbTotp, btnCopyTotp, btnCopyCode), 0, 5);

                var netLabels = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.BgCanvas, Margin = new Padding(0), Padding = new Padding(0) };
                netLabels.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 72));
                netLabels.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
                netLabels.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                netLabels.Controls.Add(new Label { Text = "专属代理（留空则使用全局代理/代理池）：", Dock = DockStyle.Fill, ForeColor = Theme.TextSecondary, Font = Theme.FTiny, TextAlign = ContentAlignment.BottomLeft }, 0, 0);
                netLabels.Controls.Add(new Label { Text = "指纹地区：", Dock = DockStyle.Fill, ForeColor = Theme.TextSecondary, Font = Theme.FTiny, TextAlign = ContentAlignment.BottomLeft, Margin = Theme.Pad(10, 0, 0, 0) }, 1, 0);
                body.Controls.Add(netLabels, 0, 6);

                var netInputs = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.BgCanvas, Margin = new Padding(0), Padding = new Padding(0) };
                netInputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 72));
                netInputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
                netInputs.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                var tbProxy = new ModernInputBox { Text = acc.Proxy, Placeholder = "http://user:pass@host:port 或 host:port:user:pass", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 4, 0, 4) };
                var cmbLocale = new DarkDropdown { Dock = DockStyle.Fill, Margin = Theme.Pad(10, 4, 0, 4) };
                var locItems = new[] { "跟随全局", "us", "jp", "sg", "gb", "de", "tw", "hk" };
                int idx = string.IsNullOrEmpty(acc.Locale) ? 0 : Array.IndexOf(locItems, acc.Locale.ToLowerInvariant());
                cmbLocale.SetItems(locItems, idx >= 0 ? idx : 0);
                netInputs.Controls.Add(tbProxy, 0, 0);
                netInputs.Controls.Add(cmbLocale, 1, 0);
                body.Controls.Add(netInputs, 0, 7);

                body.Controls.Add(new Label { Text = "备注 / 接码链接：", Dock = DockStyle.Fill, ForeColor = Theme.TextSecondary, Font = Theme.FTiny, TextAlign = ContentAlignment.BottomLeft }, 0, 8);
                var tbNote = new ModernInputBox { Text = acc.Note, Placeholder = "可选备注或接码 API 链接", Dock = DockStyle.Fill, Margin = Theme.Pad(0, 4, 0, 4) };
                body.Controls.Add(tbNote, 0, 9);

                Action updateCode = delegate
                {
                    int rem;
                    string code = TotpEngine.GenerateCode(tbTotp.Text, out rem);
                    lblLiveCode.Text = string.IsNullOrEmpty(code) ? "" : ("实时码：" + code.Insert(3, " ") + " (" + rem + "s)");
                };
                tbTotp.TextChanged += delegate { updateCode(); };
                var tmr = new Timer { Interval = 1000 };
                tmr.Tick += delegate { updateCode(); };
                tmr.Start();
                updateCode();

                var footer = Theme.CreateDialogFooter(62);
                var flow = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                var ok = new ModernButton("保存账号", ButtonVariant.Primary, 96) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                var cancel = new ModernButton("取消", ButtonVariant.Secondary, 78) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
                ok.Click += delegate
                {
                    string em = tbEmail.Text.Trim();
                    string pw = tbPwd.Text;
                    string sec = TotpEngine.NormalizeSecret(tbTotp.Text);
                    if (em.IndexOf('@') <= 0 || string.IsNullOrEmpty(pw) || !TotpEngine.IsValidSecret(sec))
                    {
                        MessageBox.Show(f, "请填写有效的邮箱、密码以及 Base32 2FA 密钥。", "格式校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    acc.Email = em;
                    acc.Password = pw;
                    acc.TotpSecret = sec;
                    acc.Proxy = tbProxy.Text.Trim();
                    acc.Locale = cmbLocale.SelectedIndex <= 0 ? "" : cmbLocale.SelectedText;
                    acc.Note = tbNote.Text.Trim();
                    f.DialogResult = DialogResult.OK;
                    f.Close();
                };
                cancel.Click += delegate { f.DialogResult = DialogResult.Cancel; f.Close(); };
                flow.Controls.Add(ok);
                flow.Controls.Add(cancel);
                footer.Controls.Add(flow);

                f.AcceptButton = ok;
                f.CancelButton = cancel;
                f.FormClosed += delegate { tmr.Stop(); tmr.Dispose(); };
                f.Controls.Add(body);
                f.Controls.Add(head);
                f.Controls.Add(footer);
                return f.ShowDialog(owner) == DialogResult.OK;
            }
        }

        // Antigravity 风格通用文本 / 历史留档 / 换绑结果查看弹窗（支持自动识别路径打开目录 + 可选扩展按钮 + 圆角终端卡片 + 一键复制/导出）
        public static void ShowTextViewer(IWin32Window owner, string title, string subtitle, string text, string exportDefaultName)
        {
            ShowTextViewer(owner, title, subtitle, text, exportDefaultName, null, null);
        }

        public static void ShowTextViewer(IWin32Window owner, string title, string subtitle, string text, string exportDefaultName,
            string extraBtnText, Action<Form> onExtraClick)
        {
            using (var f = CreateTextViewerForm(title, subtitle, text, exportDefaultName, extraBtnText, onExtraClick))
            {
                f.ShowDialog(owner);
            }
        }

        public static Form CreateTextViewerForm(string title, string subtitle, string text, string exportDefaultName)
        {
            return CreateTextViewerForm(title, subtitle, text, exportDefaultName, null, null);
        }

        public static Form CreateTextViewerForm(string title, string subtitle, string text, string exportDefaultName,
            string extraBtnText, Action<Form> onExtraClick)
        {
            var f = CreateBaseDialog(title, 820, 520, true);
            {
                // 尝试从 subtitle 或 text 中识别文件路径，提供「打开所在目录」按钮
                string detectedPath = "";
                var mPath = Regex.Match((subtitle ?? "") + "\n" + (text ?? ""), @"[A-Za-z]:\\[^\r\n（()""<>|]+\.(?:log|txt|json)", RegexOptions.IgnoreCase);
                if (mPath.Success) detectedPath = mPath.Value.Trim();

                ModernButton btnOpenFolder = null;
                if (!string.IsNullOrEmpty(detectedPath))
                {
                    string targetDir = Path.GetDirectoryName(detectedPath);
                    if (!string.IsNullOrEmpty(targetDir))
                    {
                        btnOpenFolder = new ModernButton("打开留档目录", ButtonVariant.Secondary, 104) { CornerRadius = 8, Height = Theme.S(32), Font = Theme.FTiny };
                        btnOpenFolder.Click += delegate
                        {
                            try
                            {
                                if (File.Exists(detectedPath))
                                    CodexService.StartDetached("explorer.exe", "/select,\"" + detectedPath + "\"", true);
                                else if (Directory.Exists(targetDir))
                                    CodexService.StartDetached("explorer.exe", "\"" + targetDir + "\"", true);
                            }
                            catch { }
                        };
                    }
                }

                ModernButton btnExtra = null;
                if (!string.IsNullOrEmpty(extraBtnText) && onExtraClick != null)
                {
                    btnExtra = new ModernButton(extraBtnText, ButtonVariant.Blue, 114) { CornerRadius = 8, Height = Theme.S(32), Font = Theme.FTiny };
                    btnExtra.Click += delegate { onExtraClick(f); };
                }

                Control headerRight = null;
                if (btnExtra != null && btnOpenFolder != null)
                {
                    var rf = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Padding = new Padding(0), Margin = new Padding(0) };
                    btnExtra.Margin = Theme.Pad(0, 0, 8, 0);
                    btnOpenFolder.Margin = new Padding(0);
                    rf.Controls.Add(btnExtra);
                    rf.Controls.Add(btnOpenFolder);
                    headerRight = rf;
                }
                else headerRight = (Control)btnExtra ?? btnOpenFolder;

                var head = CreateHeaderBlock(title, subtitle, headerRight);

                var tb = new TextBox
                {
                    Multiline = true,
                    MaxLength = 0,
                    ReadOnly = true,
                    TabStop = false,
                    ScrollBars = ScrollBars.Vertical,
                    WordWrap = true,
                    BackColor = Theme.BgTerminal,
                    ForeColor = Theme.TextPrimary,
                    BorderStyle = BorderStyle.None,
                    Font = Theme.FMono,
                    Text = text ?? ""
                };
                var host = new Panel { Dock = DockStyle.Fill, Padding = Theme.Pad(18, 14, 18, 14), BackColor = Theme.BgCanvas };
                host.Controls.Add(Theme.WrapRoundedBox(tb, Theme.BgTerminal, Theme.BorderStrong, 9, Theme.Pad(14, 12, 10, 12)));

                var footer = Theme.CreateDialogFooter(62);
                var footLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                footLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                footLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                footLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

                int lineCount = string.IsNullOrWhiteSpace(text) ? 0 : text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
                footLayout.Controls.Add(new Label
                {
                    Text = "共 " + lineCount + " 行 · " + (text ?? "").Length + " 字符（可全选复制或导出为 .txt 备份）",
                    ForeColor = Theme.TextMuted,
                    Font = Theme.FTiny,
                    Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleLeft
                }, 0, 0);

                var btnFlow = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                if (!string.IsNullOrEmpty(exportDefaultName))
                {
                    var btnSave = new ModernButton("导出文本…", ButtonVariant.Secondary, 98) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                    btnSave.Click += delegate
                    {
                        using (var sfd = new SaveFileDialog { Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*", FileName = exportDefaultName })
                        {
                            if (sfd.ShowDialog(f) == DialogResult.OK)
                            {
                                File.WriteAllText(sfd.FileName, tb.Text, new UTF8Encoding(false));
                                MessageBox.Show(f, "已导出至：\n" + sfd.FileName, "导出完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            }
                        }
                    };
                    btnFlow.Controls.Add(btnSave);
                }

                var btnCopy = new ModernButton("复制全部", ButtonVariant.Primary, 94) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                btnCopy.Click += delegate { try { Clipboard.SetText(tb.Text); FlashCopied(btnCopy, "复制全部"); } catch { } };
                var btnClose = new ModernButton("关闭", ButtonVariant.Secondary, 78) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
                btnClose.Click += delegate { f.Close(); };

                btnFlow.Controls.Add(btnCopy);
                btnFlow.Controls.Add(btnClose);
                footLayout.Controls.Add(btnFlow, 1, 0);
                footer.Controls.Add(footLayout);

                f.CancelButton = btnClose;
                f.Controls.Add(host);
                f.Controls.Add(head);
                f.Controls.Add(footer);
                f.Shown += delegate { tb.SelectionStart = 0; tb.SelectionLength = 0; btnClose.Focus(); };
            }
            return f;
        }

        // 返回 "restart" / "force" / "cancel"
        public static string ConfirmRunningClients(IWin32Window owner, List<ClientProcessInfo> running)
        {
            string choice = "cancel";
            using (var f = CreateBaseDialog("检测到 Codex 正在运行 · 进程锁保护", 540, 290, false))
            {
                var head = CreateHeaderBlock("检测到 Codex 客户端正在运行", "直接覆盖 auth.json 易触发 Refresh Token 刷新碰撞，建议优雅重启切号", null);
                var procs = new StringBuilder();
                foreach (var c in running) procs.AppendLine("  • " + c.Display);

                var tb = new TextBox
                {
                    Multiline = true,
                    MaxLength = 0,
                    ReadOnly = true,
                    BorderStyle = BorderStyle.None,
                    BackColor = Theme.BgCard,
                    ForeColor = Theme.TextPrimary,
                    Font = Theme.FMonoSmall,
                    Text = "正在运行的客户端进程：\r\n" + procs.ToString() + "\r\n推荐选择「自动关闭并切号重启」实现类似 Cockpit 的安全无缝登录。"
                };
                var body = new Panel { Dock = DockStyle.Fill, Padding = Theme.Pad(18, 12, 18, 12), BackColor = Theme.BgCanvas };
                body.Controls.Add(Theme.WrapRoundedBox(tb, Theme.BgCard, Theme.AmberBorder, 9, Theme.Pad(12, 10, 12, 10)));

                var footer = Theme.CreateDialogFooter(62);
                var flow = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                var btnRestart = new ModernButton("自动关闭并切号重启（推荐）", ButtonVariant.Primary, 192) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                var btnForce = new ModernButton("仅强制替换", ButtonVariant.Amber, 94) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                var btnCancel = new ModernButton("取消", ButtonVariant.Secondary, 76) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };

                btnRestart.Click += delegate { choice = "restart"; f.Close(); };
                btnForce.Click += delegate { choice = "force"; f.Close(); };
                btnCancel.Click += delegate { choice = "cancel"; f.Close(); };

                flow.Controls.Add(btnRestart);
                flow.Controls.Add(btnForce);
                flow.Controls.Add(btnCancel);
                footer.Controls.Add(flow);

                f.AcceptButton = btnRestart;
                f.CancelButton = btnCancel;
                f.Controls.Add(body);
                f.Controls.Add(head);
                f.Controls.Add(footer);
                f.Shown += delegate { tb.SelectionStart = 0; tb.SelectionLength = 0; btnRestart.Focus(); };
                f.ShowDialog(owner);
            }
            return choice;
        }

        public static bool ConfirmAction(IWin32Window owner, string title, string heading, string subtitle,
            string details, string confirmText = "继续", ButtonVariant confirmVariant = ButtonVariant.Amber,
            bool defaultCancel = true)
        {
            bool confirmed = false;
            using (var f = CreateBaseDialog(title, 560, 292, false))
            {
                var head = CreateHeaderBlock(heading, subtitle, null);
                var body = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas, Padding = Theme.Pad(18, 10, 18, 10) };
                var tb = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    BorderStyle = BorderStyle.None,
                    BackColor = Theme.BgCard,
                    ForeColor = Theme.TextPrimary,
                    Font = Theme.FSmall,
                    Text = details ?? "",
                    Dock = DockStyle.Fill,
                    TabStop = false,
                    ShortcutsEnabled = false
                };
                var box = Theme.WrapRoundedBox(tb, Theme.BgCard, Theme.Border, 9, Theme.Pad(14, 12, 14, 12));
                box.Dock = DockStyle.Fill;
                body.Controls.Add(box);

                var footer = Theme.CreateDialogFooter(62);
                var flow = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                var btnOk = new ModernButton(confirmText, confirmVariant, 112) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                var btnCancel = new ModernButton("取消", ButtonVariant.Secondary, 80) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
                btnOk.Click += delegate { confirmed = true; f.Close(); };
                btnCancel.Click += delegate { f.Close(); };
                flow.Controls.Add(btnOk);
                flow.Controls.Add(btnCancel);
                footer.Controls.Add(flow);

                f.AcceptButton = defaultCancel ? btnCancel : btnOk;
                f.CancelButton = btnCancel;
                f.Controls.Add(body);
                f.Controls.Add(head);
                f.Controls.Add(footer);
                f.Shown += delegate { (defaultCancel ? (Control)btnCancel : btnOk).Focus(); };
                f.ShowDialog(owner);
            }
            return confirmed;
        }

        public static string ChooseReauthorizeMode(IWin32Window owner, int total)
        {
            string choice = "cancel";
            using (var f = CreateBaseDialog("重新授权", 600, 252, false))
            {
                var head = CreateHeaderBlock("选择重新授权方式", "将为 " + total + " 个账号重新获取授权", null);
                var body = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCanvas, Padding = Theme.Pad(18, 10, 18, 10) };
                var tb = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    BorderStyle = BorderStyle.None,
                    BackColor = Theme.BgCard,
                    ForeColor = Theme.TextPrimary,
                    Font = Theme.FSmall,
                    Text = "Edge 无痕：真实浏览器自动填表，遇到验证暂停等待手动完成。\r\n协议通道：无界面高并发，适合批量快速刷新。",
                    Dock = DockStyle.Fill,
                    TabStop = false,
                    ShortcutsEnabled = false
                };
                var box = Theme.WrapRoundedBox(tb, Theme.BgCard, Theme.Border, 9, Theme.Pad(14, 12, 14, 12));
                box.Dock = DockStyle.Fill;
                body.Controls.Add(box);

                var footer = Theme.CreateDialogFooter(62);
                var flow = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                var btnBrowser = new ModernButton("Edge 无痕（推荐）", ButtonVariant.Primary, 176) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                var btnProtocol = new ModernButton("协议通道", ButtonVariant.Secondary, 108) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                var btnCancel = new ModernButton("取消", ButtonVariant.Secondary, 80) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
                btnBrowser.Click += delegate { choice = "browser"; f.Close(); };
                btnProtocol.Click += delegate { choice = "protocol"; f.Close(); };
                btnCancel.Click += delegate { f.Close(); };
                flow.Controls.Add(btnBrowser);
                flow.Controls.Add(btnProtocol);
                flow.Controls.Add(btnCancel);
                footer.Controls.Add(flow);

                f.AcceptButton = btnBrowser;
                f.CancelButton = btnCancel;
                f.Controls.Add(body);
                f.Controls.Add(head);
                f.Controls.Add(footer);
                f.Shown += delegate { btnBrowser.Focus(); };
                f.ShowDialog(owner);
            }
            return choice;
        }

        // 批量添加 / 替换 / 移除 / 清空账号标签弹窗
        public static bool PromptBatchTags(IWin32Window owner, string targetTitle, List<string> existingTags, string initialTags,
            out List<string> outTags, out string outMode)
        {
            outTags = new List<string>();
            outMode = "add";
            bool confirmed = false;

            using (var f = CreateBaseDialog("添加 / 管理标签", 560, 410, false))
            {
                var head = CreateHeaderBlock("添加 / 管理账号标签", targetTitle, null);

                var root = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 1,
                    RowCount = 4,
                    BackColor = Theme.BgCanvas,
                    Padding = Theme.Pad(18, 12, 18, 12)
                };
                root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(22)));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(38)));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, Theme.S(42)));
                root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

                root.Controls.Add(new Label
                {
                    Text = "标签名称（支持多标签，用逗号分隔，例如：主力, 美西节点）：",
                    ForeColor = Theme.TextSecondary,
                    Font = Theme.FTiny,
                    Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.BottomLeft
                }, 0, 0);

                var tbTags = new ModernInputBox
                {
                    Text = initialTags ?? "",
                    Placeholder = "输入新标签，或点击下方已有标签快速选择…",
                    Dock = DockStyle.Fill,
                    Margin = Theme.Pad(0, 4, 0, 2)
                };
                root.Controls.Add(tbTags, 0, 1);

                var modeRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.BgCanvas, Margin = Theme.Pad(0, 4, 0, 4) };
                modeRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                modeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                modeRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                modeRow.Controls.Add(new Label { Text = "操作方式：", ForeColor = Theme.TextSecondary, Font = Theme.FTiny, AutoSize = true, Margin = Theme.Pad(0, 8, 8, 0) }, 0, 0);
                var cmbMode = new DarkDropdown { Dock = DockStyle.Fill, Margin = new Padding(0) };
                cmbMode.SetItems(new[]
                {
                    "追加标签（保留原有标签，新增所填标签）",
                    "覆盖替换（把所选账号的标签设为所填内容）",
                    "移除标签（从所选账号中移除所填标签）"
                }, 0);
                modeRow.Controls.Add(cmbMode, 1, 0);
                root.Controls.Add(modeRow, 0, 2);

                // 快捷已有标签 + 预设推荐标签点选圆角卡片
                var chipInner = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgCard };
                var lblQuick = new Label { Text = "点击快速选择已有 / 常用标签：", ForeColor = Theme.TextMuted, Font = Theme.FTiny, Dock = DockStyle.Top, Height = Theme.S(20) };
                var chipFlow = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    AutoScroll = true,
                    WrapContents = true,
                    BackColor = Theme.BgCard,
                    Padding = Theme.Pad(0, 6, 0, 0)
                };

                var quickList = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (existingTags != null)
                {
                    foreach (var t in existingTags) if (!string.IsNullOrWhiteSpace(t) && seen.Add(t.Trim())) quickList.Add(t.Trim());
                }
                foreach (var preset in new[] { "主力", "备用", "高配额", "纯净IP", "待观察", "团队" })
                {
                    if (seen.Add(preset)) quickList.Add(preset);
                }

                foreach (var t in quickList)
                {
                    string tagVal = t;
                    var chip = new ModernButton("+ " + tagVal, ButtonVariant.Secondary, 54)
                    {
                        PillShape = true,
                        Height = Theme.S(26),
                        Font = Theme.FTiny,
                        Margin = Theme.Pad(0, 0, 6, 6)
                    };
                    chip.Click += delegate
                    {
                        var cur = AccountMeta.ParseTags(tbTags.Text);
                        int idx = cur.FindIndex(x => string.Equals(x, tagVal, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0) cur.RemoveAt(idx);
                        else cur.Add(tagVal);
                        tbTags.Text = AccountMeta.JoinTags(cur);
                    };
                    chipFlow.Controls.Add(chip);
                }
                chipInner.Controls.Add(chipFlow);
                chipInner.Controls.Add(lblQuick);
                var chipCard = Theme.WrapRoundedBox(chipInner, Theme.BgCard, Theme.Border, 9, Theme.Pad(12, 10, 12, 8));
                chipCard.Margin = Theme.Pad(0, 4, 0, 0);
                root.Controls.Add(chipCard, 0, 3);

                // 底部按钮栏
                var footer = Theme.CreateDialogFooter(62);
                var foot = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                foot.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

                string modeResult = "add";
                List<string> tagsResult = new List<string>();

                var leftFoot = new FlowLayoutPanel { Dock = DockStyle.Left, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                var btnClear = new ModernButton("清空所选标签", ButtonVariant.Danger, 108) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
                btnClear.Click += delegate
                {
                    modeResult = "clear";
                    tagsResult = new List<string>();
                    confirmed = true;
                    f.Close();
                };
                leftFoot.Controls.Add(btnClear);

                var rightFoot = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Theme.BgSidebar, Margin = new Padding(0), Padding = new Padding(0) };
                var btnOk = new ModernButton("应用标签", ButtonVariant.Primary, 92) { CornerRadius = 8, Height = Theme.S(34), Margin = Theme.Pad(0, 0, 10, 0) };
                var btnCancel = new ModernButton("取消", ButtonVariant.Secondary, 78) { CornerRadius = 8, Height = Theme.S(34), Margin = new Padding(0) };
                btnOk.Click += delegate
                {
                    var parsed = AccountMeta.ParseTags(tbTags.Text);
                    int mi = cmbMode.SelectedIndex;
                    string m = mi == 1 ? "replace" : (mi == 2 ? "remove" : "add");
                    if (m != "replace" && parsed.Count == 0)
                    {
                        MessageBox.Show(f, "请输入至少一个标签（或点击下方已有标签）。\n如需清空账号标签，请点击左下角「清空所选标签」。",
                            "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                    modeResult = m;
                    tagsResult = parsed;
                    confirmed = true;
                    f.Close();
                };
                btnCancel.Click += delegate { f.Close(); };
                rightFoot.Controls.Add(btnOk);
                rightFoot.Controls.Add(btnCancel);

                foot.Controls.Add(leftFoot, 0, 0);
                foot.Controls.Add(rightFoot, 1, 0);
                footer.Controls.Add(foot);

                f.AcceptButton = btnOk;
                f.CancelButton = btnCancel;
                f.Controls.Add(root);
                f.Controls.Add(head);
                f.Controls.Add(footer);
                f.ShowDialog(owner);
                if (confirmed)
                {
                    outMode = modeResult;
                    outTags = tagsResult;
                }
            }
            return confirmed;
        }
    }
}
