// Uninstall.cs —— 卸载 Codex 账号面板（由安装程序写入安装目录，清理快捷方式、注册表及可选数据目录）
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Codex 账号面板 卸载程序")]
[assembly: AssemblyProduct("CodexPanel")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

namespace CodexPanelUninstall
{
    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool silent = false, purge = false;
            foreach (var a in args)
            {
                if (string.Equals(a, "--purge", StringComparison.OrdinalIgnoreCase)) purge = true;
                if (string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase)) silent = true;
            }

            if (!silent)
            {
                var r = MessageBox.Show(
                    "确定要卸载 Codex 账号面板吗？\n\n会删除安装目录、快捷方式和卸载项。",
                    "卸载 Codex 账号面板", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2);
                if (r != DialogResult.Yes) return;

                if (!purge)
                {
                    var r2 = MessageBox.Show(
                        "是否同时删除面板数据目录（%LOCALAPPDATA%\\CodexPanel 下的账号存档 accs、回收站 trash、独立实例 instances 与配置/2FA 留档 panel）？\n\n" +
                        "选择「否」将保留这些数据（推荐）。",
                        "清理账号数据", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2);
                    purge = (r2 == DialogResult.Yes);
                }
            }

            foreach (var p in Process.GetProcessesByName("CodexPanel"))
            {
                using (p)
                {
                    try { p.Kill(); p.WaitForExit(2000); } catch { }
                }
            }
            System.Threading.Thread.Sleep(300);

            string installDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');

            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string start = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Windows\Start Menu\Programs");
                foreach (var dir in new[] { desktop, start })
                {
                    string lnk = Path.Combine(dir, "Codex 账号面板.lnk");
                    if (File.Exists(lnk)) File.Delete(lnk);
                }
            }
            catch { }

            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\CodexPanel", false);
            }
            catch { }

            if (purge)
            {
                string dataDir = Environment.GetEnvironmentVariable("CODEXPANEL_DATA_DIR");
                if (string.IsNullOrEmpty(dataDir))
                    dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexPanel");
                try { if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true); } catch { }

                // 兼容清理旧版留在 .codex\ 下的目录（绝不删除官方 auth.json）
                string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
                if (string.IsNullOrEmpty(codexHome))
                    codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
                foreach (var d in new[]
                {
                    Path.Combine(codexHome, "accs"),
                    Path.Combine(codexHome, "trash"),
                    Path.Combine(codexHome, "instances"),
                    Path.Combine(codexHome, "panel")
                })
                {
                    try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
                }
            }

            if (!silent)
            {
                MessageBox.Show(
                    "卸载完成。\n\n" + (purge ? "已删除账号存档、独立实例与面板配置目录。" : "账号存档、独立实例与 2FA 留档已保留。") +
                    "\nauth.json 与官方 Codex 客户端未受影响。",
                    "Codex 账号面板", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            // 退出后清理安装目录（自身 exe 正在占用，交给后台命令稍后删除）
            try
            {
                var psi = new ProcessStartInfo("cmd.exe",
                    "/c ping 127.0.0.1 -n 2 >nul & rmdir /s /q \"" + installDir + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.WorkingDirectory = Path.GetTempPath();
                using (var p = Process.Start(psi)) { }
            }
            catch { }
        }
    }
}
