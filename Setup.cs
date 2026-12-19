// Setup.cs —— Codex 账号面板 v1.3.0 安装程序（Antigravity 深色圆角界面、GZip 压缩载荷、高 DPI 感知、内嵌主程序与卸载程序及协议助手）
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Codex 账号面板 安装程序")]
[assembly: AssemblyProduct("CodexPanel")]
[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyFileVersion("1.3.0.0")]

namespace CodexPanelSetup
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        static void EnableDpi()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch { }
            try { SetProcessDPIAware(); } catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            EnableDpi();
            bool silent = false, desktop = true, launch = false;
            string dir = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--silent") silent = true;
                else if (a == "--no-desktop") desktop = false;
                else if (a == "--launch") launch = true;
                else if (a == "--dir" && i + 1 < args.Length) dir = args[++i];
            }

            if (silent)
            {
                string log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexPanel-Setup.log");
                try
                {
                    if (string.IsNullOrEmpty(dir)) dir = Installer.DefaultDir;
                    dir = Path.GetFullPath(dir);
                    string warning;
                    Installer.DoInstall(dir, desktop, out warning);
                    if (launch) Process.Start(Path.Combine(dir, "CodexPanel.exe"));
                    try { File.WriteAllText(log, "OK\n" + dir + "\n" + (warning ?? "")); } catch { }
                    Environment.ExitCode = 0;
                }
                catch (Exception ex)
                {
                    try { File.WriteAllText(log, "FAIL\n" + ex.ToString()); } catch { }
                    Environment.ExitCode = 1;
                }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm());
        }
    }

    internal static class Installer
    {
        public const string Version = "1.3.0";

        public static string DefaultDir
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\CodexPanel");
            }
        }

        public static void DoInstall(string dir, bool desktopShortcut, out string warning)
        {
            warning = "";
            if (string.IsNullOrWhiteSpace(dir)) throw new ArgumentException("安装目录为空");

            foreach (var p in Process.GetProcessesByName("CodexPanel"))
            {
                using (p)
                {
                    try { p.Kill(); p.WaitForExit(2000); } catch { }
                }
            }
            System.Threading.Thread.Sleep(250);

            Directory.CreateDirectory(dir);
            string appPath = Path.Combine(dir, "CodexPanel.exe");
            string uninstallPath = Path.Combine(dir, "Uninstall.exe");
            Extract("app_payload", appPath);
            Extract("uninstall_payload", uninstallPath);
            Extract("readme_payload", Path.Combine(dir, "README.md"));
            Extract("install_payload", Path.Combine(dir, "INSTALL.md"));
            ExtractOptional("license_payload", Path.Combine(dir, "LICENSE"));

            string helperDir = Path.Combine(dir, "helper");
            string gpt2faDir = Path.Combine(helperDir, "gpt2fa");
            Directory.CreateDirectory(gpt2faDir);
            Extract("helper_main", Path.Combine(helperDir, "codexpanel_helper.py"));
            Extract("helper_browser_oauth", Path.Combine(helperDir, "browser_oauth.py"));
            Extract("helper_gpt2fa_init", Path.Combine(gpt2faDir, "__init__.py"));
            Extract("helper_gpt2fa_fingerprint", Path.Combine(gpt2faDir, "fingerprint.py"));
            Extract("helper_gpt2fa_sentinel", Path.Combine(gpt2faDir, "sentinel.py"));
            Extract("helper_gpt2fa_totp", Path.Combine(gpt2faDir, "totp.py"));
            Extract("helper_gpt2fa_protocol_login", Path.Combine(gpt2faDir, "protocol_login.py"));
            Extract("helper_gpt2fa_chatgpt_ops", Path.Combine(gpt2faDir, "chatgpt_ops.py"));
            Extract("helper_gpt2fa_rebind", Path.Combine(gpt2faDir, "rebind.py"));
            ExtractOptional("helper_gpt2fa_license", Path.Combine(gpt2faDir, "LICENSE"));
            Extract("helper_local_state", Path.Combine(helperDir, "local_state.py"));
            Extract("helper_refresh_guard", Path.Combine(helperDir, "refresh_guard.py"));
            Extract("helper_account_proxy_pool", Path.Combine(helperDir, "account_proxy_pool.py"));
            Extract("helper_dormant_guard", Path.Combine(helperDir, "dormant_guard.py"));
            Extract("helper_model_fingerprint", Path.Combine(helperDir, "model_fingerprint.py"));
            Extract("helper_fingerprint_accounts", Path.Combine(helperDir, "fingerprint_accounts.py"));
            Extract("helper_quick_health", Path.Combine(helperDir, "quick_health.py"));
            Extract("helper_proxy_hub", Path.Combine(helperDir, "proxy_hub.py"));
            ExtractOptional("helper_install_fingerprint", Path.Combine(helperDir, "install_fingerprint.ps1"));

            if (desktopShortcut)
            {
                try
                {
                    string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    string start = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        @"Microsoft\Windows\Start Menu\Programs");
                    foreach (var d in new[] { desktop, start })
                    {
                        if (Directory.Exists(d))
                            CreateShortcut(Path.Combine(d, "Codex 账号面板.lnk"), appPath, dir);
                    }
                }
                catch (Exception ex) { warning = "快捷方式创建失败：" + ex.Message; }
            }

            try
            {
                RegisterUninstall(dir, appPath, uninstallPath);
            }
            catch (Exception ex)
            {
                if (warning.Length > 0) warning += "\n";
                warning += "卸载项注册失败：" + ex.Message;
            }
        }

        static void ExtractOptional(string resourceName, string dest)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            {
                if (s == null) return;
                WriteMaybeGzip(s, dest);
            }
        }

        static void Extract(string resourceName, string dest)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            {
                if (s == null) throw new Exception("安装包缺少内嵌资源：" + resourceName);
                WriteMaybeGzip(s, dest);
            }
        }

        static void WriteMaybeGzip(Stream src, string dest)
        {
            int b1 = src.ReadByte();
            int b2 = src.ReadByte();
            if (b1 < 0) { using (File.Create(dest)) { } return; }
            using (var ms = new MemoryStream())
            {
                ms.WriteByte((byte)b1);
                if (b2 >= 0) ms.WriteByte((byte)b2);
                src.CopyTo(ms);
                ms.Position = 0;
                using (var fs = File.Create(dest))
                {
                    if (b1 == 0x1F && b2 == 0x8B)
                    {
                        using (var gz = new GZipStream(ms, CompressionMode.Decompress))
                            gz.CopyTo(fs);
                    }
                    else
                    {
                        ms.CopyTo(fs);
                    }
                }
            }
        }

        static void CreateShortcut(string lnkPath, string target, string workDir)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) throw new Exception("WScript.Shell 不可用");
            object shell = Activator.CreateInstance(shellType);
            object lnk = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            Type t = lnk.GetType();
            t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
            t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { workDir });
            t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { target + ",0" });
            t.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { "Codex 账号面板（多账号切换 · 额度 · AT/2FA）" });
            t.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
        }

        static void RegisterUninstall(string dir, string appPath, string uninstallPath)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\CodexPanel"))
            {
                if (key == null) return;
                key.SetValue("DisplayName", "Codex 账号面板");
                key.SetValue("DisplayVersion", Version);
                key.SetValue("Publisher", "CodexPanel");
                key.SetValue("InstallLocation", dir);
                key.SetValue("DisplayIcon", appPath + ",0");
                key.SetValue("UninstallString", "\"" + uninstallPath + "\"");
                key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                long size = 0;
                try
                {
                    foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                        size += new FileInfo(f).Length;
                }
                catch { }
                key.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
            }
        }
    }

    public sealed class SetupForm : Form
    {
        static readonly Color C_BG = Color.FromArgb(9, 13, 22);
        static readonly Color C_CARD = Color.FromArgb(17, 24, 39);
        static readonly Color C_INPUT = Color.FromArgb(22, 31, 49);
        static readonly Color C_BORDER = Color.FromArgb(45, 58, 82);
        static readonly Color C_FG = Color.FromArgb(241, 245, 249);
        static readonly Color C_DIM = Color.FromArgb(148, 163, 184);
        static readonly Color C_GREEN = Color.FromArgb(16, 185, 129);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        TextBox _dir;
        CheckBox _chkDesktop;
        CheckBox _chkLaunch;
        Label _status;
        Button _btnInstall;
        Button _btnCancel;
        Button _btnBrowse;

        float _dpi = 1.0f;
        int S(int px) { return (int)Math.Round(px * _dpi); }

        public SetupForm()
        {
            try
            {
                using (var g = Graphics.FromHwnd(IntPtr.Zero))
                    if (g.DpiX > 0) _dpi = Math.Max(1.0f, Math.Min(2.5f, g.DpiX / 96.0f));
            }
            catch { }
            BuildUi();
            HandleCreated += delegate
            {
                try
                {
                    int dark = 1;
                    if (DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)) != 0)
                        DwmSetWindowAttribute(Handle, 19, ref dark, sizeof(int));
                    int cap = ColorTranslator.ToWin32(C_CARD);
                    DwmSetWindowAttribute(Handle, 35, ref cap, sizeof(int));
                }
                catch { }
            };
        }

        void BuildUi()
        {
            Text = "安装 Codex 账号面板 v" + Installer.Version;
            ClientSize = new Size(S(580), S(374));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = C_BG;
            ForeColor = C_FG;
            Font = new Font("Microsoft YaHei UI", 9F);
            AutoScaleMode = AutoScaleMode.None;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var hero = new Panel { Dock = DockStyle.Top, Height = S(108), BackColor = C_CARD };
            hero.Paint += delegate(object s, PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var br = new LinearGradientBrush(new Rectangle(0, 0, hero.Width, hero.Height), Color.FromArgb(20, 31, 52), C_CARD, 25f))
                    g.FillRectangle(br, 0, 0, hero.Width, hero.Height);
                float isz = S(36);
                var ir = new RectangleF(S(24), S(18), isz, isz);
                using (var gp = RoundPath(ir, S(9)))
                using (var ibr = new LinearGradientBrush(ir, C_GREEN, Color.FromArgb(14, 116, 144), 45f))
                    g.FillPath(ibr, gp);
                using (var ipen = new Pen(Color.White, 2.5f * _dpi) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(ipen, ir.X + S(8), ir.Y + S(8), S(20), S(20), 45f, 270f);
                using (var sep = new Pen(C_BORDER))
                    g.DrawLine(sep, 0, hero.Height - 1, hero.Width, hero.Height - 1);
            };
            hero.Controls.Add(new Label
            {
                Text = "安装 Codex 账号面板 v" + Installer.Version,
                Font = new Font("Microsoft YaHei UI", 13.5F, FontStyle.Bold),
                ForeColor = C_FG,
                BackColor = Color.Transparent,
                AutoSize = true,
                Location = new Point(S(70), S(16))
            });
            hero.Controls.Add(new Label
            {
                Text = "本地多账号切换 · 5h/周额度监控 · 离线 2FA 验证码 · 批量提取 AT 与在线换绑 2FA\n" +
                       "用户目录免管理员安装，绝不改写 Codex 配置与当前登录态。",
                ForeColor = C_DIM,
                BackColor = Color.Transparent,
                AutoSize = true,
                Location = new Point(S(26), S(62))
            });

            var lblDir = new Label { Text = "安装目录：", AutoSize = true, ForeColor = C_DIM, Location = new Point(S(26), S(124)) };
            _dir = new TextBox
            {
                Text = Installer.DefaultDir,
                Location = new Point(S(26), S(150)),
                Width = S(434),
                BackColor = C_INPUT,
                ForeColor = C_FG,
                BorderStyle = BorderStyle.FixedSingle
            };
            _btnBrowse = MakeBtn("浏览...", new Point(S(470), S(148)), new Size(S(84), S(28)), false);
            _btnBrowse.Click += delegate
            {
                using (var dlg = new FolderBrowserDialog { Description = "选择安装目录" })
                {
                    if (Directory.Exists(_dir.Text)) dlg.SelectedPath = _dir.Text;
                    if (dlg.ShowDialog(this) == DialogResult.OK) _dir.Text = dlg.SelectedPath;
                }
            };

            _chkDesktop = new CheckBox
            {
                Text = "创建桌面快捷方式与开始菜单快捷方式",
                Checked = true,
                AutoSize = true,
                ForeColor = C_FG,
                Location = new Point(S(26), S(194))
            };
            _chkLaunch = new CheckBox
            {
                Text = "安装完成后立即启动 Codex 账号面板",
                Checked = true,
                AutoSize = true,
                ForeColor = C_FG,
                Location = new Point(S(26), S(224))
            };

            var note = new Label
            {
                Text = "提示：「提取 AT / 换绑 2FA」需本机 Python 3.10+ 及依赖（pip install curl_cffi pyotp）；本地切号与额度监控无需 Python。",
                AutoSize = false,
                Size = new Size(S(528), S(38)),
                ForeColor = Color.FromArgb(100, 116, 139),
                Font = new Font("Microsoft YaHei UI", 8F),
                Location = new Point(S(26), S(258))
            };

            _status = new Label
            {
                Text = "",
                AutoSize = true,
                ForeColor = C_GREEN,
                Location = new Point(S(26), S(320))
            };

            _btnInstall = MakeBtn("开始安装", new Point(S(356), S(314)), new Size(S(98), S(34)), true);
            _btnInstall.Click += Install_Click;
            _btnCancel = MakeBtn("取消", new Point(S(462), S(314)), new Size(S(92), S(34)), false);
            _btnCancel.DialogResult = DialogResult.Cancel;
            CancelButton = _btnCancel;

            Controls.AddRange(new Control[]
            {
                hero, lblDir, _dir, _btnBrowse, _chkDesktop, _chkLaunch, note, _status, _btnInstall, _btnCancel
            });
        }

        static GraphicsPath RoundPath(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2f;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        Button MakeBtn(string text, Point loc, Size size, bool primary)
        {
            var b = new Button
            {
                Text = text,
                Location = loc,
                Size = size,
                FlatStyle = FlatStyle.Flat,
                BackColor = primary ? Color.FromArgb(13, 148, 104) : C_INPUT,
                ForeColor = primary ? Color.White : C_FG,
                Cursor = Cursors.Hand,
                UseVisualStyleBackColor = false
            };
            b.FlatAppearance.BorderSize = 0;
            b.Paint += delegate(object s, PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(C_BG);
                var r = new RectangleF(0.5f, 0.5f, b.Width - 1.5f, b.Height - 1.5f);
                bool hover = b.ClientRectangle.Contains(b.PointToClient(Cursor.Position));
                Color c1 = primary ? (hover ? Color.FromArgb(20, 198, 140) : Color.FromArgb(16, 178, 124)) : (hover ? Color.FromArgb(35, 48, 70) : C_INPUT);
                Color c2 = primary ? (hover ? Color.FromArgb(10, 152, 106) : Color.FromArgb(9, 134, 94)) : (hover ? Color.FromArgb(28, 39, 58) : Color.FromArgb(17, 25, 40));
                using (var gp = RoundPath(r, S(7)))
                using (var br = new LinearGradientBrush(r, c1, c2, 90f))
                using (var pen = new Pen(primary ? C_GREEN : C_BORDER, 1f))
                {
                    g.FillPath(br, gp);
                    g.DrawPath(pen, gp);
                }
                TextRenderer.DrawText(g, b.Text, b.Font, b.ClientRectangle, primary ? Color.White : C_FG,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            };
            return b;
        }

        void Install_Click(object sender, EventArgs e)
        {
            string dir = (_dir.Text ?? "").Trim().Trim('"');
            if (dir.Length == 0)
            {
                MessageBox.Show(this, "请填写安装目录。", "安装", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try { dir = Path.GetFullPath(dir); }
            catch
            {
                MessageBox.Show(this, "安装目录路径无效。", "安装", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SetBusy(true, "正在写入程序与协议助手...");
            try
            {
                string warning;
                Installer.DoInstall(dir, _chkDesktop.Checked, out warning);
                SetBusy(false, "安装完成");

                string text = "安装完成。\n\n安装目录：" + dir;
                if (!string.IsNullOrEmpty(warning)) text += "\n\n提示：" + warning;
                MessageBox.Show(this, text, "Codex 账号面板", MessageBoxButtons.OK, MessageBoxIcon.Information);

                if (_chkLaunch.Checked)
                {
                    string app = Path.Combine(dir, "CodexPanel.exe");
                    if (File.Exists(app)) { try { Process.Start(app); } catch { } }
                }
                Close();
            }
            catch (Exception ex)
            {
                SetBusy(false, "安装失败");
                MessageBox.Show(this, "安装失败：\n" + ex.Message, "Codex 账号面板", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        void SetBusy(bool busy, string status)
        {
            _dir.Enabled = !busy;
            _btnBrowse.Enabled = !busy;
            _chkDesktop.Enabled = !busy;
            _chkLaunch.Enabled = !busy;
            _btnInstall.Enabled = !busy;
            _btnCancel.Enabled = !busy;
            _status.Text = status;
            Application.DoEvents();
        }
    }
}
