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
                case "atomic": AtomicFailure(); break;
                default: throw new ArgumentException("Unknown test");
            }
        }

        static void AtomicFailure()
        {
            var svc = new CodexService();
            string dst = Path.GetFullPath("destination.json");
            string src = Path.GetFullPath("source.json");
            File.WriteAllText(src, "new");
            File.WriteAllText(dst, "old");
            // Block the staged file. Exercise backup failure, failed deletion and rollback
            // after successful deletion, respectively. These are isolated test files.
            foreach (FileShare share in new[] { FileShare.Delete, FileShare.Read, FileShare.Read | FileShare.Delete })
            {
                bool failed = false;
                using (File.Open(src, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (File.Open(dst, FileMode.Open, FileAccess.Read, share))
                {
                    var replace = typeof(CodexService).GetMethod("ReplaceWithRetry",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    try { replace.Invoke(null, new object[] { src, dst }); }
                    catch (System.Reflection.TargetInvocationException ex)
                    {
                        failed = ex.InnerException is IOException || ex.InnerException is UnauthorizedAccessException;
                    }
                }
                Check(failed, "locked staging file unexpectedly replaced");
                Check(File.Exists(dst) && File.ReadAllText(dst) == "old", "old file lost on backup failure " + share);
                Check(Directory.GetFiles(".", "destination.json.tmp-*").Length == 0 &&
                      Directory.GetFiles(".", "destination.json.bak-*").Length == 0, "staging file leak " + share);
            }
            File.SetAttributes(src, FileAttributes.ReadOnly);
            using (File.Open(dst, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { svc.AtomicCopy(src, dst); } catch (IOException) { }
            }
            Check(Directory.GetFiles(".", "destination.json.tmp-*").Length == 0 &&
                      Directory.GetFiles(".", "destination.json.bak-*").Length == 0, "read-only staging file leak");
            File.SetAttributes(src, FileAttributes.Normal);
            svc.AtomicCopy(src, dst);
            Check(File.ReadAllText(dst) == "new", "unlocked copy failed");
            svc.AtomicWriteText(dst, "written");
            Check(File.ReadAllText(dst) == "written", "unlocked write failed");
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
