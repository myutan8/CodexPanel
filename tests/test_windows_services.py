"""Offline .NET Framework regression tests. Never run the panel entry point."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]


@unittest.skipUnless(os.name == "nt", "Windows .NET Framework required")
class WindowsServiceTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        base = Path(os.environ["SystemRoot"]) / "Microsoft.NET"
        csc = next((base / arch / "v4.0.30319" / "csc.exe" for arch in ("Framework64", "Framework")
                    if (base / arch / "v4.0.30319" / "csc.exe").is_file()), None)
        if not csc:
            raise unittest.SkipTest(".NET Framework csc.exe unavailable")
        tmp = tempfile.TemporaryDirectory(prefix="panel-checks-")
        cls.addClassCleanup(tmp.cleanup)
        cls.work = Path(tmp.name)
        cls.runner = cls.work / "checks.exe"
        subprocess.run([
            str(csc), "/nologo", "/codepage:65001", "/target:exe", "/main:CodexPanel.ServiceChecks",
            "/r:System.Drawing.dll", "/r:System.Windows.Forms.dll", "/r:System.Web.Extensions.dll",
            "/r:System.Management.dll", "/out:" + str(cls.runner),
            str(ROOT / "tests" / "ServiceChecks.cs"), *map(str, sorted((ROOT / "src").rglob("*.cs"))),
        ], cwd=cls.work, check=True, timeout=60)

    def run_check(self, name):
        with tempfile.TemporaryDirectory(dir=self.work) as root:
            env = dict(os.environ, CODEX_HOME=os.path.join(root, "模拟目录"), LOCALAPPDATA=root,
                       TMP=root, TEMP=root, TMPDIR=root,
                       CODEXPANEL_PYTHON=sys.executable, PYTHONDONTWRITEBYTECODE="1")
            env.pop("CODEXPANEL_DATA_DIR", None)
            subprocess.run([str(self.runner), name], cwd=root, env=env, check=True, timeout=30)

    def test_replace_failure_preserves_destination(self):
        self.run_check("atomic")

    def test_trash_write_failure_retains_the_original(self):
        self.run_check("trash-write")

    def test_trash_purge_retains_locked_entries(self):
        self.run_check("trash-purge")

    def test_trash_restore_preserves_login_metadata_and_bad_input(self):
        self.run_check("trash-restore")

    def test_trash_readonly_rollback_and_retry(self):
        self.run_check("trash-rollback")

    def test_trash_duplicate_identity_keeps_freeze_until_last_removed(self):
        self.run_check("trash-freeze")

    def test_reserved_windows_device_labels_rejected(self):
        self.run_check("reserved-device")

    def test_mixed_invalid_rows_do_not_hide_valid_lists(self):
        self.run_check("mixed-read")

    def test_team_member_freeze_retention_uses_email_identity(self):
        self.run_check("trash-team-freeze")

    def test_stale_local_session_does_not_write_new_account_quota(self):
        self.run_check("quota-stale")

    def test_concurrent_imports_get_distinct_labels(self):
        self.run_check("import-concurrent")

    def test_instance_sync_identity_and_readonly_delete_guards(self):
        self.run_check("instance-collision")

    def test_quota_reset_time_out_of_range(self):
        self.run_check("quota-time")

    def test_diagnostic_timeout_and_pipe_drain(self):
        self.run_check("diagnostics")

    def test_rollback_name_is_not_an_account_label(self):
        self.run_check("reserved")

    def test_snapshot_import_io_failure_returns_an_error(self):
        self.run_check("save-import")

    def test_callback_rejects_wrong_session(self):
        self.run_check("callback")

    def test_instance_badge_and_nested_sizes(self):
        self.run_check("instances")

    def test_quota_sort_windows_missing_ties_and_reset(self):
        self.run_check("quota-sort")

    def test_gallery_temp_path_cleanup_utf8_and_batch_roundtrip(self):
        self.run_check("gallery-write")

    def test_preview_text_and_animation_recognition(self):
        self.run_check("preview")

    def test_history_two_batches_retry_legacy_and_compaction(self):
        self.run_check("history-merge")

    def test_history_read_and_replace_failures_preserve_original(self):
        self.run_check("history-failure")

    def test_history_chunk_writer_matches_dotnet_json(self):
        self.run_check("history-json")

    def test_history_preparation_waits_for_save_and_skips_empty(self):
        self.run_check("history-async")

    def test_login_cell_mask_format_and_invalid_input(self):
        self.run_check("totp-cell")

    def test_snapshot_refresh_keeps_first_match_warnings_and_metadata(self):
        self.run_check("snapshot-index")

    def test_trash_summary_count_tracks_details_and_bad_input(self):
        self.run_check("trash-count")

    def test_drop_summary_counts_failures_and_deferred_items(self):
        self.run_check("drag-summary")

    def test_gallery_cleanup_before_first_open_is_scoped(self):
        self.run_check("gallery-legacy")

    def test_settings_failed_save_retry_and_reload(self):
        self.run_check("settings-write")

    def test_helper_uses_panel_data_root(self):
        (self.work / "root_check.py").write_text(
            "import sys, os\n"
            f"sys.path.insert(0, {str(ROOT / 'helper')!r})\n"
            "from local_state import data_root\n"
            "print(os.path.normcase(data_root()) == os.path.normcase(os.environ['TEST_EXPECTED_DIR']))\n",
            encoding="utf-8",
        )
        self.run_check("helper-root")
