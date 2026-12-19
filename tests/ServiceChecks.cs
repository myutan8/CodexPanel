// Compiled alongside src/*.cs by test_windows_services.py with an isolated working directory.
using System;
using System.IO;

namespace CodexPanel
{
    internal static class ServiceChecks
    {
        static void Check(bool passed, string reason)
        {
            if (!passed) throw new InvalidOperationException(reason);
        }

        static int Main(string[] args)
        {
            try { Run(args); return 0; }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex is InvalidOperationException ? ex.Message : ex.GetType().Name);
                return 1;
            }
        }

        static void Run(string[] args)
        {
            Check(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CODEX_HOME")) &&
                  Path.GetDirectoryName(Environment.GetEnvironmentVariable("CODEX_HOME")) == Environment.CurrentDirectory,
                  "missing isolated test home");
            switch (args[0])
            {
                case "helper-root": HelperRoot(); break;
                default: throw new ArgumentException("Unknown test");
            }
        }

        static void HelperRoot()
        {
            string script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "root_check.py");
            foreach (var data in new[] { null, "relative-dir", Path.GetFullPath("absolute-dir") })
            {
                Environment.SetEnvironmentVariable("CODEXPANEL_DATA_DIR", data);
                var svc = new CodexService();
                Environment.SetEnvironmentVariable("TEST_EXPECTED_DIR", Path.GetFullPath(svc.DataDir));
                string error;
                using (var process = svc.StartPythonHelper(script, out error))
                {
                    Check(process != null, "helper start");
                    Check(process.WaitForExit(5000), "helper timeout");
                    Check(process.ExitCode == 0 && process.StandardOutput.ReadToEnd().Trim() == "True",
                          "panel/helper data directory mismatch");
                }
            }
        }
    }
}
