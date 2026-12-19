// Compiled alongside src/*.cs by test_windows_services.py with an isolated working directory.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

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
                case "trash-write": TrashWriteFailure(); break;
                case "trash-purge": TrashPurgeFailure(); break;
                case "trash-restore": TrashRestoreValidation(); break;
                case "trash-rollback": TrashReadOnlyRollback(); break;
                case "trash-freeze": TrashFreezeRetention(); break;
                case "trash-team-freeze": TrashTeamFreezeRetention(); break;
                case "quota-time": QuotaResetTime(); break;
                case "diagnostics": DiagnosticDeadline(); break;
                case "reserved": ReservedSnapshotNames(); break;
                case "reserved-device": ReservedDeviceNames(); break;
                case "save-import": ImportWriteFailure(); break;
                case "callback": CallbackState(); break;
                case "instances": InstanceSummary(); break;
                case "quota-sort": QuotaSort(); break;
                case "gallery-write": GalleryWrite(); break;
                case "preview": Preview(); break;
                case "history-merge": HistoryMerge(); break;
                case "history-failure": HistoryFailure(); break;
                case "history-json": HistoryJson(); break;
                case "history-async": HistoryAsync(); break;
                case "totp-cell": TotpCell(); break;
                case "snapshot-index": SnapshotIndex(); break;
                case "trash-count": TrashCount(); break;
                case "drag-summary": DragSummary(); break;
                case "gallery-legacy": GalleryLegacy(); break;
                case "settings-write": SettingsWrite(); break;
                case "mixed-read": MixedListRead(); break;
                case "quota-stale": QuotaStaleSessionRejected(); break;
                case "import-concurrent": ImportConcurrent(); break;
                case "instance-collision": InstanceCollisionGuards(); break;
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

        static void TrashWriteFailure()
        {
            var svc = new CodexService();
            Directory.CreateDirectory(svc.AccDir);
            Directory.CreateDirectory(svc.TrashDir);
            string src = Path.Combine(svc.AccDir, "sample.json");
            const string record = "{\"tokens\":{\"account_id\":\"case-1\"}}";
            File.WriteAllText(src, record);
            File.WriteAllText(svc.TrashManifestPath, "[]");
            var account = new LoginAccount { Email = "sample@example.invalid" };
            var accounts = new List<LoginAccount> { account };
            svc.SaveLoginAccounts(accounts);
            string msg;
            using (File.Open(svc.TrashManifestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Check(!svc.MoveSnapshotToTrash("sample", out msg), "locked manifest reported success");
                Check(File.Exists(src) && File.ReadAllText(src) == record, "snapshot deleted before manifest commit");
                Check(svc.MoveLoginAccountsToTrash(accounts, accounts) == 0, "failed login move reported success");
                Check(accounts.Count == 1 && svc.LoadLoginAccounts().Count == 1, "login removed on failure");
            }
            Check(!File.Exists(svc.FrozenPath), "failed move froze an account");
            Check(Directory.GetFiles(svc.TrashDir).Length == 1, "orphaned trash payload");
            foreach (string bad in new[] { "{", "null", "{}", "{\"items\":[false]}", "{\"items\":\"invalid\"}" })
            {
                File.WriteAllText(svc.TrashManifestPath, bad);
                Check(!svc.MoveSnapshotToTrash("sample", out msg), "invalid manifest overwritten");
                Check(!svc.MoveLoginAccountToTrash(account), "invalid manifest accepted for login");
                Check(File.ReadAllText(svc.TrashManifestPath) == bad && File.Exists(src), "originals modified");
            }
            File.WriteAllText(svc.TrashManifestPath, "[]");
            Check(svc.MoveSnapshotToTrash("sample", out msg), "legacy manifest move failed");
            Check(!File.Exists(src) && svc.LoadTrashItems().Count == 1, "missing trash entry");
            Check(svc.RestoreTrashItem(svc.LoadTrashItems()[0].Id, out msg), "snapshot restore failed");
            Check(File.ReadAllText(src) == record, "snapshot changed on round trip");
            var stale = new LoginAccount { Email = "stale@example.invalid" };
            Check(svc.MoveLoginAccountsToTrash(accounts, new List<LoginAccount> { stale }) == 0, "stale selection");
            Check(svc.MoveLoginAccountsToTrash(accounts, new List<LoginAccount> { account, account }) == 1, "duplicate selection");
            Check(accounts.Count == 0 && svc.LoadLoginAccounts().Count == 0 && svc.LoadTrashItems().Count == 1,
                  "login list mismatch");
            Check(svc.RestoreTrashItem(svc.LoadTrashItems()[0].Id, out msg), "login restore failed");
            Check(svc.LoadLoginAccounts().Count == 1 && svc.LoadTrashItems().Count == 0, "login not restored");
            accounts = svc.LoadLoginAccounts();
            bool saveFailed = false;
            using (File.Open(svc.LoginStorePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { svc.MoveLoginAccountsToTrash(accounts, accounts); }
                catch (IOException) { saveFailed = true; }
            }
            Check(saveFailed && accounts.Count == 1 && svc.LoadLoginAccounts().Count == 1,
                  "failed source update changed the login list");
        }

        static void TrashPurgeFailure()
        {
            var svc = new CodexService();
            var first = new LoginAccount { Email = "one@example.invalid" };
            var second = new LoginAccount { Email = "two@example.invalid" };
            Check(svc.MoveLoginAccountToTrash(first), "setup one");
            var entry = svc.LoadTrashItems()[0];
            Check(svc.MoveLoginAccountToTrash(second), "setup two");
            string payload = Path.Combine(svc.TrashDir, entry.PayloadFile);
            using (File.Open(payload, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Check(svc.PurgeTrashItems(new[] { entry.Id }) == 0, "locked payload counted as purged");
                Check(svc.PurgeTrashItems(svc.LoadTrashItems().ConvertAll(x => x.Id)) == 1, "partial purge miscounted");
                Check(svc.LoadTrashItems().Count == 1 && svc.IsAccountFrozen(first.Email, ""),
                      "locked payload lost its index or freeze");
                Check(!svc.IsAccountFrozen(second.Email, ""), "deleted entry still frozen");
            }
            Check(svc.PurgeTrashItems(new[] { entry.Id }) == 1, "retry after unlock failed");
            Check(!File.Exists(payload) && svc.LoadTrashItems().Count == 0, "purge left a payload");

            File.WriteAllText(Path.Combine(svc.TrashDir, "other.json"), "keep");
            const string mismatched = "[{\"id\":\"case\",\"payload_file\":\"other.json\"}]";
            File.WriteAllText(svc.TrashManifestPath, mismatched);
            string msg;
            Check(!svc.RestoreTrashItem("case", out msg), "mismatched payload restored");
            Check(svc.PurgeTrashItems(new[] { "case" }) == 0, "mismatched payload purged");
            Check(File.ReadAllText(svc.TrashManifestPath) == mismatched &&
                  File.Exists(Path.Combine(svc.TrashDir, "other.json")), "unrelated file changed");
        }

        static void TrashRestoreValidation()
        {
            var svc = new CodexService();
            var account = new LoginAccount { Email = "roundtrip@example.invalid", Note = "original",
                LastRebindAt = "2025-01-10", PasswordChangedAt = "2025-01-11" };
            Check(svc.MoveLoginAccountToTrash(account), "setup login");
            string msg;
            var item = svc.LoadTrashItems()[0];
            Check(svc.RestoreTrashItem(item.Id, out msg), "restore failed");
            var saved = svc.LoadLoginAccounts()[0];
            Check(saved.PasswordChangedAt == account.PasswordChangedAt && saved.LastRebindAt == account.LastRebindAt
                  && saved.Note == account.Note, "login metadata lost");

            Check(svc.MoveLoginAccountToTrash(account), "second backup");
            item = svc.LoadTrashItems()[0];
            File.WriteAllText(svc.LoginStorePath, "{");
            Check(!svc.RestoreTrashItem(item.Id, out msg), "restore overwrote an unreadable store");
            bool rejected = false;
            try { svc.UpsertLoginAccounts(new[] { account }); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "import accepted an unreadable store");
            Check(File.ReadAllText(svc.LoginStorePath) == "{" && svc.LoadTrashItems().Count == 1, "store overwritten");
            File.WriteAllText(svc.LoginStorePath, "[]");
            string payload = Path.Combine(svc.TrashDir, item.PayloadFile);
            File.WriteAllText(payload, "{}");
            Check(!svc.RestoreTrashItem(item.Id, out msg), "empty payload accepted");
            Check(File.Exists(payload) && svc.LoadTrashItems().Count == 1, "invalid payload discarded");
            File.WriteAllText(payload, "{\"email\":\"roundtrip@example.invalid\"}");
            Check(svc.RestoreTrashItem(item.Id, out msg), "legacy payload rejected");
        }

        static void QuotaResetTime()
        {
            var svc = new CodexService();
            var meta = svc.GetOrCreateMeta("sample");
            meta.Cached5hUsed = 73;
            foreach (var invalid in new[] { "1735689600000", "253402300800", "1e99", "Infinity", "NaN",
                                            "0001-01-01 00:00", "invalid", "", null })
            {
                meta.Cached5hResetsAt = invalid;
                var data = svc.LoadQuota("sample");
                Check(!data.FiveHour.HasResetTime && data.FiveHour.UsedPercent == 73, "invalid time changed quota");
                Check(!AccountMeta.IsResetTimePassed(invalid), "invalid time marked as passed");
                Check(AccountOpsDialog.FormatShortCountdown(invalid) == "", "invalid time displayed");
            }
            foreach (var old in new[] { "1500000000", "1500000000.5", "2017-07-14T02:40:00Z", "2017-07-14 10:40:00" })
            {
                meta.Cached5hResetsAt = old;
                Check(svc.LoadQuota("sample").FiveHour.UsedPercent == 0, "elapsed window not reset");
                Check(AccountMeta.IsResetTimePassed(old) && AccountOpsDialog.FormatShortCountdown(old) == "已重置",
                      "countdown disagrees with quota");
            }
            meta.Cached5hResetsAt = "2100-01-01T01:00:00+01:00";
            var window = svc.LoadQuota("sample").FiveHour;
            Check(window.HasResetTime && window.UsedPercent == 73 && window.ResetsAt.ToUniversalTime() ==
                  new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc), "future window conversion");
            svc.CacheQuotaForAccount("sample", new QuotaData {
                FiveHour = new QuotaWindow { HasResetTime = false, UsedPercent = 69 },
                Weekly = new QuotaWindow { HasResetTime = false, UsedPercent = 45 }
            });
            var current = new CodexService().LoadQuota("sample");
            Check(!current.FiveHour.HasResetTime && current.FiveHour.UsedPercent == 69 &&
                  !current.Weekly.HasResetTime && current.Weekly.UsedPercent == 45, "unknown reset lost on disk");
        }

        static void DiagnosticDeadline()
        {
            var svc = new CodexService();
            string helper = Path.GetFullPath("diagnostic.py");
            Environment.SetEnvironmentVariable("CODEXPANEL_HELPER", helper);
            File.WriteAllText(helper, "import time\ntime.sleep(13)\n");
            string error;
            using (var process = svc.StartPythonHelper(helper, out error))
            {
                Check(process != null, "test helper missing");
                var timer = System.Diagnostics.Stopwatch.StartNew();
                bool timedOut = false;
                try { CodexService.ReadDiagnosticResponse(process, new string('x', 100000), 500, out error); }
                catch (TimeoutException) { timedOut = true; }
                Check(timedOut && process.WaitForExit(2000) && timer.Elapsed.TotalSeconds < 6,
                      "diagnostic hung or leaked a child");
            }
            File.WriteAllText(helper,
                "import json,sys\nrequest=json.load(sys.stdin)\n" +
                "sys.stderr.write('a'*100000)\n" +
                "print(json.dumps({'type': 'env' if request['op']=='check_env' else 'proxy_check','ok':True}))\n");
            Check(svc.CheckPythonEnv().Ready, "environment check did not drain pipes");
            Check(svc.CheckProxyExit("").Ok, "diagnostic result missing");
            File.WriteAllText(helper, "import sys\nsys.stdin.read()\nsys.stderr.write('x'*100000)\n");
            var env = svc.CheckPythonEnv();
            Check(!env.Ready && env.Error.Length == 2048, "diagnostic error buffer not bounded");
        }

        static void ReservedSnapshotNames()
        {
            var svc = new CodexService();
            Directory.CreateDirectory(svc.AccDir);
            string original = Path.Combine(svc.AccDir, "sample.json");
            File.WriteAllText(original, "{}");
            string message;
            Check(!svc.RenameSnapshot("sample", "_LAST", out message), "account renamed to hidden rollback file");
            Check(File.Exists(original) && !File.Exists(svc.LastPath), "rename touched rollback");
            string label;
            File.WriteAllText(svc.AuthPath, "{\"tokens\":{\"account_id\":\"sample\",\"refresh_token\":\"fixture\"}}");
            foreach (var reserved in new[] { "_last", "_LAST", ".", "..", "sample." })
            {
                Check(!svc.SaveCurrentSnapshot(reserved, out label, out message), "reserved manual label accepted");
                Check(!string.Equals(svc.UniqueLabel(reserved), reserved, StringComparison.OrdinalIgnoreCase),
                      "reserved generated label accepted");
            }
            Check(svc.SaveCurrentSnapshot("正常.标签-1", out label, out message), "valid label rejected");
            Check(!File.Exists(svc.LastPath), "save created rollback");
        }

        static void ImportWriteFailure()
        {
            var svc = new CodexService();
            Directory.CreateDirectory(svc.AccDir);
            string dest = Path.Combine(svc.AccDir, "sample.json");
            Directory.CreateDirectory(dest);
            string label, id, error;
            Check(!svc.SaveImportedTokens("sample", "", "synthetic", "", "case", "", "", true,
                  out label, out id, out error), "failed import marked successful");
            Check(!string.IsNullOrWhiteSpace(error) && !error.Contains("synthetic") && !error.Contains(svc.AccDir),
                  "missing or unsafe diagnostic");
            Check(Directory.GetFiles(svc.AccDir).Length == 0, "failed import left temporary data");
            Directory.Delete(dest);
            Check(svc.SaveImportedTokens("sample", "", "synthetic", "", "case", "", "", true,
                  out label, out id, out error) && File.Exists(dest), "retry did not write");
            Check(!svc.SaveImportedTokens("sample", "", "synthetic", "", "case", "", "", false,
                  out label, out id, out error) && error == "duplicate", "duplicate behavior changed");
        }

        static void CallbackState()
        {
            using (var session = new OAuthSession())
            {
                string query = "?code=sample&state=" + session.State;
                string url = OAuthSession.RedirectUri + query;
                string code, error;
                Check(session.TryReadCallback(query, out code, out error) && code == "sample" && error == "",
                      "matching callback was rejected");
                Check(!session.TryReadCallback("?error=cancelled&state=old", out code, out error) && error == "",
                      "stale error accepted");
                Check(session.TryReadCallback("?error=cancelled&state=" + session.State, out code, out error) &&
                      code == "" && error == "cancelled", "missing error description fallback");
                Check(session.ExtractCodeFromManualInput(url) == "sample" &&
                      session.ExtractCodeFromManualInput(query.Substring(1)) == "sample", "manual callback rejected");
                foreach (string invalid in new[] { url + "&state=old", url + "&code=other", url + "&error=cancelled",
                           url + "&error=", OAuthSession.RedirectUri + "?code=sample",
                           "https://example.invalid/" + query, "code=sample&state=old", "code=sample&%73tate=old",
                           "error=access_denied" })
                    Check(session.ExtractCodeFromManualInput(invalid) == "", "invalid manual callback accepted");
                Check(session.ExtractCodeFromManualInput("code=sample") == "sample" &&
                      session.ExtractCodeFromManualInput("bare-code-example") == "bare-code-example",
                      "standalone code compatibility");
            }
        }

        static void InstanceSummary()
        {
            var svc = new CodexService();
            Check(svc.CountInstances() == 0 && svc.ListInstances().Count == 0, "missing directory not empty");
            string nested = Path.Combine(svc.InstDir, "alpha", "one", "two");
            Directory.CreateDirectory(nested);
            Directory.CreateDirectory(Path.Combine(svc.InstDir, "beta"));
            File.WriteAllBytes(Path.Combine(svc.InstDir, "ignore.txt"), new byte[31]);
            File.WriteAllBytes(Path.Combine(svc.InstDir, "alpha", "main.txt"), new byte[2]);
            string path = Path.Combine(nested, "nested.txt");
            File.WriteAllBytes(path, new byte[13]);
            Check(svc.CountInstances() == 2, "badge must count only direct subdirectories");
            var details = svc.ListInstances();
            Check(details.Count == 2 && details[0].Label == "alpha" && details[0].SizeBytes == 15 &&
                  details[1].Label == "beta" && details[1].SizeBytes == 0, "incorrect recursive sizes or order");
            File.WriteAllBytes(path, new byte[17]);
            Directory.Delete(Path.Combine(svc.InstDir, "beta"));
            Check(svc.CountInstances() == 1 && svc.ListInstances()[0].SizeBytes == 19, "stale badge or size");
        }

        static void QuotaSort()
        {
            var a = new AccountSnapshot { Label = "a", Info = new AuthInfo { Plan = "plus" },
                Meta = new AccountMeta { Cached5hUsed = 75, CachedWeekUsed = 80 } };
            var b = new AccountSnapshot { Label = "B", Meta = new AccountMeta { Cached5hUsed = 75 } };
            var c = new AccountSnapshot { Label = "c", Meta = new AccountMeta { Cached5hUsed = 20 } };
            var d = new AccountSnapshot { Label = "D", Info = new AuthInfo { Plan = "Free" },
                Meta = new AccountMeta { Cached5hUsed = 0, CachedWeekUsed = 25 } };
            var e = new AccountSnapshot { Label = "e", Info = new AuthInfo { Plan = "pro" },
                Meta = new AccountMeta { Cached5hUsed = 100, CachedWeekUsed = 105 } };
            var f = new AccountSnapshot { Label = "f" };
            var rows = new List<AccountSnapshot> { f, e, d, c, b, a };
            Func<string> labels = delegate { return string.Concat(rows.ConvertAll(r => r.Label)); };
            DashboardView.SortByQuota(rows, "", true);
            Check(labels() == "feDcBa", "empty sort must preserve input");
            DashboardView.SortByQuota(rows, "5h", false);
            Check(labels() == "aBcDef", "5h ascending or tie order");
            DashboardView.SortByQuota(rows, "5h", true);
            Check(labels() == "caBDef", "5h missing window must sort last");
            DashboardView.SortByQuota(rows, "7d", true);
            Check(labels() == "DaeBcf", "7d includes all plans");
            a.Meta.CachedWeekResetsAt = "2000-01-01T00:00:00Z";
            DashboardView.SortByQuota(rows, "7d", true);
            Check(labels() == "aDeBcf", "reset must be reevaluated on each sort");
        }

        static void GalleryWrite()
        {
            string root = Path.Combine(Environment.CurrentDirectory, "gallery-test");
            string dir = Path.Combine(root, "temp_gallery");
            Directory.CreateDirectory(dir);
            string old = Path.Combine(dir, "CodexPanel-intel-preview-old.html");
            string unrelated = Path.Combine(dir, "unrelated.html");
            foreach (string file in new[] { old, unrelated })
            {
                File.WriteAllText(file, "old");
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
            }
            const string reply = "<html></script>中文 & \"quoted\" " + "\r\n" + "<svg></svg></html>";
            var batches = new[] {
                new IntelHistoryBatch { Id = "one", ModeLabel = "<A&B>", Results = new List<IntelHistoryResult> {
                    new IntelHistoryResult { Label = "case", Reply = reply + new string('x', 65536) } } },
                new IntelHistoryBatch { Id = "two", Results = new List<IntelHistoryResult>() }
            };
            string path = IntelGalleryHtml.WriteTempFile(batches, "CodexPanel-intel-history-", root);
            Check(Path.GetDirectoryName(path) == dir && !File.Exists(old) && File.Exists(unrelated), "gallery cleanup scope");
            byte[] bytes = File.ReadAllBytes(path);
            Check(bytes[0] == '<', "gallery should be UTF-8 without BOM");
            string html = new System.Text.UTF8Encoding(false, true).GetString(bytes);
            Check(html.Contains("&lt;A&amp;B&gt;") && html.Contains("sandbox") && html.Contains("Content-Security-Policy"),
                "gallery escaping and isolation");
            var json = new System.Web.Script.Serialization.JavaScriptSerializer();
            for (int i = 0; i < batches.Length; i++)
            {
                string marker = "type=\"application/json\" data-index=\"" + i + "\">";
                int start = html.IndexOf(marker, StringComparison.Ordinal);
                Check(start >= 0, "missing gallery batch");
                start += marker.Length;
                int end = html.IndexOf("</script>", start, StringComparison.Ordinal);
                var batch = json.Deserialize<IntelHistoryBatch>(html.Substring(start, end - start));
                Check(batch.Id == batches[i].Id && batch.Results.Count == batches[i].Results.Count, "batch mismatch");
                if (i == 0) Check(batch.Results[0].Reply == batches[0].Results[0].Reply, "reply truncated");
            }
            File.Delete(path);
        }

        static void Preview()
        {
            var rec = new IntelResultRecord { Label = "case", Model = "demo", TestMode = "fingerprint",
                Reply = "first\r\nsecond", Detail = "note", LatencyMs = 250, ReasoningTokens = 10 };
            string text = AccountOpsDialog.BuildPreviewText(rec);
            Check(text.Contains("指纹判定模型：demo") && text.Contains("推理(Reasoning) 10") &&
                text.Contains("明细：note") && text.EndsWith(rec.Reply + Environment.NewLine), "fingerprint preview");
            rec.TestMode = "custom";
            rec.Reply = "<HtML>" + new string('a', 65536) + "</html>";
            text = AccountOpsDialog.BuildPreviewText(rec);
            Check(text.Contains("实际返回模型：demo") && text.EndsWith(rec.Reply + Environment.NewLine), "full reply fallback");
            Check(IntelHistoryResult.HasAnimationMarkup(rec.Reply) && IntelHistoryResult.HasAnimationMarkup("x <SvG/>") &&
                IntelHistoryResult.HasAnimationMarkup("<!DOCTYPE html>"), "supported animation formats");
            Check(!IntelHistoryResult.HasAnimationMarkup(null) && !IntelHistoryResult.HasAnimationMarkup("text only"),
                "plain text must remain plain");
        }

        static void HistoryMerge()
        {
            var svc = new CodexService();
            string path = IntelHistoryStore.PathFor(svc);
            var first = new IntelHistoryBatch { Id = "first", Time = "2026-01-01", CreatedTicks = 1 };
            var latest = new IntelHistoryBatch { Id = "latest", Time = "2026-01-02", CreatedTicks = 2,
                Results = new List<IntelHistoryResult> {
                    new IntelHistoryResult { Email = "discard-me", Reply = "<HTML><svg/></HTML>", SvgCode = "duplicate" },
                    new IntelHistoryResult { Reply = "plain", SvgCode = "<svg/>" } } };
            Check(IntelHistoryStore.Load(svc).Count == 0, "missing file");
            Check(IntelHistoryStore.SaveBatch(svc, latest) && IntelHistoryStore.SaveBatch(svc, first) &&
                IntelHistoryStore.SaveBatch(svc, latest), "out-of-order and repeated save");
            var rows = IntelHistoryStore.Load(svc);
            Check(rows.Count == 2 && rows[0].Id == "latest" && rows[1].Id == "first", "retry evicted an older batch");
            string raw = File.ReadAllText(path);
            Check(!raw.Contains("discard-me") && !raw.Contains("duplicate") && rows[0].Results[1].SvgCode == "<svg/>",
                "history privacy and compact SVG");
            Check(IntelHistoryStore.SaveBatch(svc, new IntelHistoryBatch { Id = "mid", Time = latest.Time, CreatedTicks = 1 }),
                "third batch");
            rows = IntelHistoryStore.Load(svc);
            Check(rows.Count == 2 && rows[0].Id == "latest" && rows[1].Id == "mid", "keep newest two by time and ticks");
            File.WriteAllText(path, "[null,{\"Time\":\"2\",\"Results\":[{\"Email\":\"old\",\"Reply\":\"<svg/>\",\"SvgCode\":\"old\"}]},{\"Time\":\"1\"}]");
            rows = IntelHistoryStore.Load(svc);
            Check(rows.Count == 2 && rows[0].Results[0].Email == "" && rows[0].Results[0].SvgCode == "" &&
                rows[1].Results.Count == 0, "legacy rows without IDs must survive");
        }

        static void HistoryFailure()
        {
            var svc = new CodexService();
            string path = IntelHistoryStore.PathFor(svc);
            var pending = new IntelHistoryBatch { Time = "2", Id = "new" };
            Directory.CreateDirectory(svc.PanelDir);
            const string original = "[{\"Time\":\"1\",\"Id\":\"old\"}]";
            File.WriteAllText(path, original);
            foreach (FileShare share in new[] { FileShare.Write | FileShare.Delete, FileShare.Read })
            {
                using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, share))
                    Check(!IntelHistoryStore.SaveBatch(svc, pending), "locked history accepted a write");
                Check(File.ReadAllText(path) == original, "locked history changed");
                Check(Directory.GetFiles(svc.PanelDir, "intel_history.json.tmp-*").Length == 0 &&
                    Directory.GetFiles(svc.PanelDir, "intel_history.json.bak-*").Length == 0, "staged file leaked");
            }
            Check(IntelHistoryStore.SaveBatch(svc, pending) && IntelHistoryStore.Load(svc).Count == 2, "retry after unlock");
            const string malformed = "[{\"Time\":";
            File.WriteAllText(path, malformed);
            Check(!IntelHistoryStore.SaveBatch(svc, pending) && File.ReadAllText(path) == malformed, "damaged file overwritten");
        }

        static void HistoryJson()
        {
            var svc = new CodexService();
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var batches = new List<IntelHistoryBatch>();
            foreach (int length in new[] { 1, 16384 })
            {
                var batch = new IntelHistoryBatch { Time = length.ToString("D6"), Id = "large-" + length,
                    Results = new List<IntelHistoryResult> {
                        new IntelHistoryResult { Label = "A", Email = "", LogicPassed = false,
                            Reply = new string('x', length) + string.Concat(Enumerable.Repeat("中文🍀", 12000)) +
                                "</script>\r\n\"quoted\"\\path", SvgCode = "" }, null } };
                batches.Insert(0, batch);
                Check(IntelHistoryStore.SaveBatch(svc, batch), "large history save");
                var expected = new System.Text.UTF8Encoding(false).GetBytes(serializer.Serialize(batches));
                var actual = File.ReadAllBytes(IntelHistoryStore.PathFor(svc));
                Check(expected.SequenceEqual(actual), "must match legacy JSON bytes");
                var loaded = IntelHistoryStore.Load(svc);
                Check(loaded.Count == batches.Count && loaded[0].Results[0].Reply == batch.Results[0].Reply, "large history load");
                using (var writer = new StringWriter())
                {
                    IntelHistoryStore.WriteBatchJson(writer, batch, true);
                    Check(writer.ToString() == serializer.Serialize(batch).Replace("<", "\\u003c"), "escaped script data changed");
                }
            }
        }

        static void HistoryAsync()
        {
            var svc = new CodexService();
            string dir = Path.Combine(svc.DataDir, "temp_gallery");
            var empty = IntelGalleryHtml.PrepareHistoryAsync(svc, null);
            Check(empty.Wait(5000) && empty.Result == null && !Directory.Exists(dir), "empty history should create no page");
            var gate = new System.Threading.Tasks.TaskCompletionSource<bool>();
            var preparing = IntelGalleryHtml.PrepareHistoryAsync(svc, gate.Task);
            Check(!preparing.IsCompleted && !Directory.Exists(dir), "preparation must wait for the pending save");
            var batch = new IntelHistoryBatch { Id = "just-finished", Time = "2026-01-01" };
            Check(IntelHistoryStore.SaveBatch(svc, batch), "history fixture");
            gate.SetResult(true);
            Check(preparing.Wait(5000) && Path.GetDirectoryName(preparing.Result) == dir &&
                File.ReadAllText(preparing.Result).Contains("just-finished"), "newly saved batch must be visible");
            Check(Directory.GetFiles(dir).Length == 1, "one history action should produce one file");
        }

        static void TotpCell()
        {
            int seconds;
            foreach (bool mask in new[] { false, true })
            {
                Check(Login2FaView.FormatTotpCell("", mask, out seconds) == "—" && seconds == 0, "empty cell");
                Check(Login2FaView.FormatTotpCell("!", mask, out seconds) == "—" && seconds == 0, "invalid cell");
            }
            string fixture = new string('A', 16);
            string masked = Login2FaView.FormatTotpCell(fixture, true, out seconds);
            Check(seconds >= 1 && seconds <= 30 && masked == "••• ••• · " + seconds + "s", "privacy countdown");
            string display = Login2FaView.FormatTotpCell(fixture, false, out seconds);
            Check(seconds >= 1 && seconds <= 30 && display.Length >= 7 && display[3] == ' ' &&
                display.Substring(0, 7).Count(char.IsDigit) == 6 && display.Substring(7) == " · " + seconds + "s",
                "visible countdown format");
        }

        static void SnapshotIndex()
        {
            var svc = new CodexService();
            svc.EnsureDirs();
            string self = "{\"tokens\":{\"account_id\":\"group\"},\"email\":\"memberA\"}";
            string other = self.Replace("memberA", "memberB");
            File.WriteAllText(svc.AuthPath, self);
            File.WriteAllText(svc.LastPath, self);
            File.WriteAllText(Path.Combine(svc.AccDir, "other.json"), other);
            File.WriteAllText(Path.Combine(svc.AccDir, "one.json"), self);
            File.WriteAllText(Path.Combine(svc.AccDir, "two.json"), self.Replace("memberA", "MEMBERA").Replace("group", "GROUP"));
            File.WriteAllText(Path.Combine(svc.AccDir, "unreadable.json"), "{");
            AuthInfo cur;
            string label;
            var rows = svc.LoadSnapshots(out cur, out label);
            Check(rows.Count == 4 && rows.Count(x => x.IsActive) == 2 && rows[0].IsActive && rows[1].IsActive,
                "active, duplicate, invalid or rollback snapshot count");
            Check(label != null && label == svc.FindLabelByAuth(cur), "first active match differs from prior lookup");
            Check(rows.All(x => x.Warnings.Contains("重复身份") == x.IsActive), "duplicate identity warning");
            foreach (var row in rows)
            {
                var fi = new FileInfo(row.FilePath);
                Check(row.Bytes == fi.Length && row.LastModified == fi.LastWriteTime && row.ImportedAt == fi.CreationTime,
                    "enumerated metadata differs");
            }
            File.Delete(svc.AuthPath);
            rows = svc.LoadSnapshots(out cur, out label);
            Check(label == null && cur == null && rows.All(x => !x.IsActive), "stale active label");
        }

        static void TrashCount()
        {
            var svc = new CodexService();
            Check(svc.CountTrashItems() == 0, "empty trash count");
            Directory.CreateDirectory(svc.TrashDir);
            foreach (string json in new[] {
                "{\"items\":[{\"kind\":\"snapshot\",\"id\":\"a\"},{\"kind\":\"login\",\"id\":\"b\"}]}",
                "{\"items\":[]}", "{\"items\":[null]}", "[", "[]" })
            {
                File.WriteAllText(svc.TrashManifestPath, json);
                int count = svc.CountTrashItems();
                Check(count == svc.LoadTrashItems().Count, "badge and detail counts differ");
                if (json.Contains("snapshot")) Check(count == 2, "mixed trash");
                Check(File.ReadAllText(svc.TrashManifestPath) == json, "summary changed the manifest");
            }
        }

        static void DragSummary()
        {
            var svc = new CodexService();
            string file = Path.Combine(Environment.CurrentDirectory, "drop-fixture.txt");
            File.WriteAllText(file, "rt_simulated\n# comment\nunrecognized\n");
            bool imported;
            string msg = DashboardView.ImportDroppedFiles(svc, new[] { file, file + ".missing", file }, out imported);
            Check(!imported && msg.Contains("失败 3") && msg.Contains("2 项需联网"), "drop outcome missing");
            Check(!msg.Contains("simulated") && !msg.Contains("drop-fixture") && !msg.Contains("unrecognized"),
                "drop summary must not copy private data");
            Check(Directory.GetFiles(svc.AccDir).Length == 0, "deferred data should not create a snapshot");
        }

        static void GalleryLegacy()
        {
            string temp = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
            Check(temp == Environment.CurrentDirectory, "requires isolated TEMP");
            string root = Path.Combine(temp, "new-root");
            string old = Path.Combine(temp, "CodexPanel-intel-history-old.html");
            string recent = Path.Combine(temp, "CodexPanel-intel-preview-new.html");
            string other = Path.Combine(temp, "CodexPanel-other.html");
            foreach (string path in new[] { old, recent, other }) File.WriteAllText(path, "fixture");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-2));
            IntelGalleryHtml.CleanupOldTempFiles(root);
            Check(!Directory.Exists(root) && !File.Exists(old) && File.Exists(recent) && File.Exists(other),
                "legacy cleanup should not require a new gallery");
            string dir = Path.Combine(root, "temp_gallery");
            Directory.CreateDirectory(dir);
            for (int i = 0; i < 10; i++)
            {
                string path = Path.Combine(dir, "CodexPanel-intel-preview-" + i + ".html");
                File.WriteAllText(path, "fixture");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-i));
            }
            IntelGalleryHtml.CleanupOldTempFiles(root);
            Check(Directory.GetFiles(dir).Length == 8 && File.Exists(Path.Combine(dir, "CodexPanel-intel-preview-7.html")) &&
                !File.Exists(Path.Combine(dir, "CodexPanel-intel-preview-8.html")), "gallery retention order");
        }

        static void SettingsWrite()
        {
            var svc = new CodexService();
            Directory.CreateDirectory(svc.PanelDir);
            svc.Settings.AutoRefreshSeconds = 120;
            Check(svc.SaveSettings(), "first settings save");
            byte[] original = File.ReadAllBytes(svc.SettingsPath);
            svc.Settings.AutoRefreshSeconds = 45;
            using (var held = new FileStream(svc.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check(!svc.SaveSettings(), "failed settings write reported success");
            Check(original.SequenceEqual(File.ReadAllBytes(svc.SettingsPath)), "previous settings changed on failure");
            Check(svc.Settings.AutoRefreshSeconds == 45 && new CodexService().Settings.AutoRefreshSeconds == 120,
                "session value and persisted value must be distinct after failure");
            Check(svc.SaveSettings() && new CodexService().Settings.AutoRefreshSeconds == 45, "retry after unlock");
            File.Delete(svc.SettingsPath);
            Directory.CreateDirectory(svc.SettingsPath);
            Check(!svc.SaveSettings() && Directory.Exists(svc.SettingsPath), "directory collision reported success");
        }

        static void TrashReadOnlyRollback()
        {
            var svc = new CodexService();
            Directory.CreateDirectory(svc.AccDir);
            Directory.CreateDirectory(svc.TrashDir);
            File.WriteAllText(svc.TrashManifestPath, "{\"version\":1,\"items\":[]}");
            string src = Path.Combine(svc.AccDir, "sample.json");
            File.WriteAllText(src, "{\"tokens\":{\"account_id\":\"case-1\"}}");
            File.SetAttributes(src, FileAttributes.ReadOnly);
            string msg;
            Check(!svc.MoveSnapshotToTrash("sample", out msg), "read-only snapshot reported moved");
            Check(File.Exists(src), "read-only source was removed");
            Check(svc.LoadTrashItems().Count == 0, "failed move left a trash entry");
            Check(!File.Exists(svc.FrozenPath), "failed move froze the account");
            Check(Directory.GetFiles(svc.TrashDir).Length == 1, "failed move left a payload");
            File.SetAttributes(src, FileAttributes.Normal);
            Check(svc.MoveSnapshotToTrash("sample", out msg), "retry after attribute reset failed");
            Check(!File.Exists(src) && svc.LoadTrashItems().Count == 1, "retry did not move snapshot");
            Check(svc.PurgeTrashItems(svc.LoadTrashItems().ConvertAll(x => x.Id)) == 1 &&
                  Directory.GetFiles(svc.TrashDir).Length == 1, "moved payload could not be purged");
        }

        static void TrashFreezeRetention()
        {
            var svc = new CodexService();
            var account = new LoginAccount { Email = "dup@example.invalid" };
            Check(svc.MoveLoginAccountToTrash(account) && svc.MoveLoginAccountToTrash(account), "duplicate setup");
            var items = svc.LoadTrashItems().Where(x => x.Email == account.Email).ToList();
            Check(items.Count == 2, "duplicate trash entries missing");
            Check(svc.PurgeTrashItems(new[] { items[0].Id }) == 1, "first duplicate purge");
            Check(svc.IsAccountFrozen(account.Email, ""), "first purge unfroze remaining duplicate");
            Check(svc.PurgeTrashItems(new[] { items[1].Id }) == 1, "second duplicate purge");
            Check(!svc.IsAccountFrozen(account.Email, ""), "last purge left account frozen");
        }

        static void ReservedDeviceNames()
        {
            var svc = new CodexService();
            Check(svc.UniqueLabel("CON") == "account", "CON accepted as label");
            Check(svc.UniqueLabel("lpt1.txt") == "account", "LPT1.txt accepted as label");
            string msg;
            Check(!svc.RenameSnapshot("missing", "CON.txt", out msg), "reserved rename accepted");
            string finalLabel;
            Check(!svc.SaveCurrentSnapshot("NUL", out finalLabel, out msg), "reserved save accepted");
            Check(!svc.SaveCurrentSnapshot("COM1", out finalLabel, out msg), "COM1 save accepted");
        }

        static void MixedListRead()
        {
            var svc = new CodexService();
            Directory.CreateDirectory(svc.PanelDir);
            Directory.CreateDirectory(svc.TrashDir);
            File.WriteAllText(svc.LoginStorePath, "{\"accounts\":[{\"email\":\"keep@example.invalid\"},null,{\"email\":\"\"}]}");
            var accounts = svc.LoadLoginAccounts();
            Check(accounts.Count == 1 && accounts[0].Email == "keep@example.invalid", "valid login row hidden by invalid rows");
            bool strict = false;
            try { svc.ReadLoginAccountsForUpdate(); }
            catch (InvalidDataException) { strict = true; }
            Check(strict, "update path accepted invalid login rows");
            File.WriteAllText(svc.TrashManifestPath, "{\"items\":[{\"id\":\"keep\",\"kind\":\"login_2fa\",\"payload_file\":\"keep.json\"},null]}");
            var trash = svc.LoadTrashItems();
            Check(trash.Count == 1 && trash[0].Id == "keep", "valid trash row hidden by invalid rows");
        }

        static void TrashTeamFreezeRetention()
        {
            var svc = new CodexService();
            Directory.CreateDirectory(svc.AccDir);
            Directory.CreateDirectory(svc.TrashDir);
            File.WriteAllText(Path.Combine(svc.AccDir, "a.json"),
                "{\"email\":\"a@example.invalid\",\"tokens\":{\"account_id\":\"team-shared\",\"refresh_token\":\"rtA\",\"access_token\":\"atA\"}}");
            File.WriteAllText(Path.Combine(svc.AccDir, "b.json"),
                "{\"email\":\"b@example.invalid\",\"tokens\":{\"account_id\":\"team-shared\",\"refresh_token\":\"rtB\",\"access_token\":\"atB\"}}");
            string msg;
            Check(svc.MoveSnapshotToTrash("a", out msg) && svc.MoveSnapshotToTrash("b", out msg), "team setup");
            var items = svc.LoadTrashItems();
            string aId = items.First(x => x.Email == "a@example.invalid").Id;
            string bId = items.First(x => x.Email == "b@example.invalid").Id;
            Check(svc.PurgeTrashItems(new[] { aId }) == 1, "team purge a");
            Check(!svc.IsAccountFrozen("a@example.invalid", "team-shared") && svc.IsAccountFrozen("b@example.invalid", "team-shared"),
                "team member freeze mismatch after first purge");
            Check(svc.PurgeTrashItems(new[] { bId }) == 1 && !svc.IsAccountFrozen("b@example.invalid", "team-shared"),
                "team member stayed frozen after final purge");
        }

        static void QuotaStaleSessionRejected()
        {
            var svc = new CodexService();
            Directory.CreateDirectory(svc.SessionsDir);
            Directory.CreateDirectory(svc.PanelDir);
            string session = Path.Combine(svc.SessionsDir, "stale.jsonl");
            long reset = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
            File.WriteAllText(session, "{\"timestamp\":\"" + DateTime.UtcNow.ToString("o") +
                "\",\"type\":\"event\",\"payload\":{\"type\":\"token_count\",\"info\":{},\"rate_limits\":{\"primary\":{\"window_minutes\":300,\"used_percent\":90,\"resets_at\":" + reset +
                "},\"secondary\":{\"window_minutes\":10080,\"used_percent\":80,\"resets_at\":" + reset + "}}}}");
            File.WriteAllText(svc.AuthPath, "{\"email\":\"b@example.invalid\",\"tokens\":{\"account_id\":\"acct-b\",\"user_id\":\"uid-b\",\"refresh_token\":\"rtB\",\"access_token\":\"atB\"}}");
            File.SetLastWriteTimeUtc(session, DateTime.UtcNow.AddMinutes(-1));
            File.SetLastWriteTimeUtc(svc.AuthPath, DateTime.UtcNow);
            Check(!svc.SyncActiveQuotaFromClientSession(), "stale session accepted for new account");
            var quota = svc.LoadQuota("acct-b|uid-b");
            Check((quota.FiveHour == null || !quota.FiveHour.HasResetTime) &&
                  (quota.Weekly == null || !quota.Weekly.HasResetTime), "stale session wrote quota");
        }

        static void ImportConcurrent()
        {
            var svc = new CodexService();
            for (int round = 0; round < 4; round++)
            {
                var barrier = new Barrier(2);
                var results = new bool[2];
                var labels = new string[2];
                var errors = new string[2];
                var threads = new Thread[2];
                for (int i = 0; i < 2; i++)
                {
                    int idx = i;
                    threads[i] = new Thread(delegate()
                    {
                        barrier.SignalAndWait();
                        string label, acct, error;
                        results[idx] = svc.SaveImportedTokens("shared", "", "synthetic-" + round + "-" + idx, "",
                            "race-" + round + "-" + idx, "", "", true, out label, out acct, out error);
                        labels[idx] = label; errors[idx] = error;
                    });
                    threads[i].Start();
                }
                foreach (var t in threads) t.Join(5000);
                Check(results[0] && results[1], "concurrent import reported failure");
                Check(labels[0] != labels[1] && File.Exists(Path.Combine(svc.AccDir, labels[0] + ".json")) &&
                      File.Exists(Path.Combine(svc.AccDir, labels[1] + ".json")), "concurrent import overwrote a label");
            }
        }

        static void InstanceCollisionGuards()
        {
            var svc = new CodexService();
            Directory.CreateDirectory(svc.AccDir);
            File.WriteAllText(Path.Combine(svc.AccDir, "alice.json"),
                "{\"email\":\"new@example.invalid\",\"tokens\":{\"account_id\":\"acct-new\",\"refresh_token\":\"rtN\",\"access_token\":\"atN\"}}");
            string inst = Path.Combine(svc.InstDir, "alice");
            Directory.CreateDirectory(inst);
            string instAuth = Path.Combine(inst, "auth.json");
            const string oldAuth = "{\"email\":\"old@example.invalid\",\"tokens\":{\"account_id\":\"acct-old\",\"refresh_token\":\"rtO\",\"access_token\":\"atO\"}}";
            File.WriteAllText(instAuth, oldAuth);
            string msg;
            Check(!svc.SyncInstanceFromSnapshot("alice", out msg), "instance identity mismatch accepted");
            Check(File.ReadAllText(instAuth) == oldAuth, "instance auth overwritten");
            string nested = Path.Combine(inst, "nested");
            Directory.CreateDirectory(nested);
            string ro = Path.Combine(nested, "cache.bin");
            File.WriteAllText(ro, "x");
            File.SetAttributes(ro, FileAttributes.ReadOnly);
            try { Check(!svc.DeleteInstance("alice", out msg), "read-only instance delete reported success"); }
            finally { File.SetAttributes(ro, FileAttributes.Normal); }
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
