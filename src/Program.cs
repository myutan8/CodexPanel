// Program.cs —— 应用入口、高 DPI 感知、单实例激活与全局异常保护
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Codex 账号面板")]
[assembly: AssemblyDescription("Codex 本地账号管理控制台：快照切换、额度监控、独立实例、账号登录提取 AT 与 2FA 换绑")]
[assembly: AssemblyProduct("CodexPanel")]
[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyFileVersion("1.3.0.0")]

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

        static void ReportFatalError(string stage, Exception ex)
        {
            string logPath = "";
            try
            {
                string dir = Environment.GetEnvironmentVariable("CODEXPANEL_DATA_DIR");
                if (string.IsNullOrEmpty(dir))
                    dir = Environment.GetEnvironmentVariable("CODEX_HOME");
                if (string.IsNullOrEmpty(dir))
                    dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexPanel");
                Directory.CreateDirectory(dir);
                logPath = Path.Combine(dir, "crash.log");
                File.AppendAllText(logPath,
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] [" + stage + "] DPI=" + Theme.DpiScale.ToString("0.00") + "\r\n" +
                    (ex != null ? ex.ToString() : "(null)") + "\r\n\r\n",
                    new UTF8Encoding(false));
            }
            catch { }
            try
            {
                MessageBox.Show(
                    "程序发生异常（" + stage + "）：\n" + (ex != null ? ex.Message : "未知错误") +
                    (string.IsNullOrEmpty(logPath) ? "" : ("\n\n完整日志已保存至：\n" + logPath)),
                    "Codex 账号面板", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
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
                ReportFatalError("UI", e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                ReportFatalError("Domain", e.ExceptionObject as Exception);
            };

            try
            {
                using (var form = new MainForm(_wakeEvent, captureDir))
                {
                    Application.Run(form);
                }
            }
            catch (Exception ex)
            {
                ReportFatalError("Startup", ex);
            }

            if (_wakeEvent != null)
            {
                try { _wakeEvent.Close(); } catch { }
            }
            GC.KeepAlive(_mutex);
        }
    }
}
