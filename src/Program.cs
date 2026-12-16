// Program.cs —— 应用入口、高 DPI 感知、单实例激活与全局异常保护
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Codex 账号面板")]
[assembly: AssemblyDescription("Codex 本地账号管理控制台：快照切换、额度监控、独立实例、账号登录提取 AT 与 2FA 换绑")]
[assembly: AssemblyProduct("CodexPanel")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace CodexPanel
{
    internal static class Program
    {
        static Mutex _mutex;
        static EventWaitHandle _wakeEvent;
        const string MutexName = "CodexPanel.SingleInstance.v2";
        const string WakeEventName = "CodexPanel.WakeMainWindow.v2";

        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        static void EnableDpiAwareness()
        {
            try
            {
                // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = (HANDLE)-4
                if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
            }
            catch { }
            try { SetProcessDPIAware(); } catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            EnableDpiAwareness();
            Theme.InitDpi();

            string captureDir = null;
            if (args != null)
            {
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "--capture-screenshots", StringComparison.OrdinalIgnoreCase))
                        captureDir = args[i + 1];
                }
            }

            if (string.IsNullOrEmpty(captureDir))
            {
                bool created;
                _mutex = new Mutex(true, MutexName, out created);
                if (!created)
                {
                    try
                    {
                        using (var ev = EventWaitHandle.OpenExisting(WakeEventName))
                        {
                            ev.Set();
                        }
                        return;
                    }
                    catch
                    {
                        MessageBox.Show("Codex 账号面板已经在运行，请检查任务栏或系统托盘。",
                            "Codex 账号面板", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                }

                try
                {
                    _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
                }
                catch { }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
            {
                MessageBox.Show("界面发生未预期的异常：\n" + e.Exception.Message,
                    "Codex 账号面板", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };

            using (var form = new MainForm(_wakeEvent, captureDir))
            {
                Application.Run(form);
            }

            if (_wakeEvent != null)
            {
                try { _wakeEvent.Close(); } catch { }
            }
            GC.KeepAlive(_mutex);
        }
    }
}
