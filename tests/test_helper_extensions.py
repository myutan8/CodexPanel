# -*- coding: utf-8 -*-
"""Offline regression tests for refresh single-flight + proxy assignment."""
from __future__ import annotations

import base64
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import patch
from concurrent.futures import ThreadPoolExecutor
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
_LOCAL_HELPER = os.path.join(ROOT, "helper")
HELPER_DIR = _LOCAL_HELPER if os.path.isfile(os.path.join(_LOCAL_HELPER, "codexpanel_helper.py")) else os.path.join(ROOT, "CodexPanel-1.1.0-win-x64", "helper")
if HELPER_DIR not in sys.path:
    sys.path.insert(0, HELPER_DIR)

import codexpanel_helper as helper  # noqa: E402
import account_proxy_pool  # noqa: E402
import dormant_guard  # noqa: E402
import refresh_guard  # noqa: E402


def _b64(obj: dict) -> str:
    raw = json.dumps(obj, separators=(",", ":")).encode("utf-8")
    return base64.urlsafe_b64encode(raw).decode("ascii").rstrip("=")


def make_access(exp: int, account_id: str = "acct-test-1") -> str:
    return ".".join([
        _b64({"alg": "none", "typ": "JWT"}),
        _b64({"exp": exp, "https://api.openai.com/auth": {"chatgpt_account_id": account_id, "chatgpt_plan_type": "plus"}}),
        "sig",
    ])


def make_id(email: str, account_id: str = "acct-test-1") -> str:
    return ".".join([
        _b64({"alg": "none", "typ": "JWT"}),
        _b64({"email": email, "https://api.openai.com/auth": {"chatgpt_account_id": account_id, "chatgpt_plan_type": "plus"}}),
        "sig",
    ])


class DormantGuardTests(unittest.TestCase):
    def test_one_read_per_check_without_cross_call_cache(self):
        team = [{"email": "member-a", "account_id": "team"}]
        account = {"email": " MEMBER-B ", "accountId": "Team"}
        with patch.object(dormant_guard, "_load_entries", side_effect=[team, [{"account_id": "TEAM"}], []]) as load:
            self.assertFalse(dormant_guard.is_frozen_account(account))
            self.assertEqual(load.call_count, 1)
            self.assertTrue(dormant_guard.is_frozen_account(account))
            self.assertFalse(dormant_guard.is_frozen_account(account))
            self.assertEqual(load.call_count, 3)

    def test_identity_and_digest_fallback_use_the_same_entries(self):
        entries = [{"email": "member-a", "account_id": "team", "rt_hash": dormant_guard._sha256_hex("fixture")}]
        with patch.object(dormant_guard, "_load_entries", return_value=entries) as load:
            self.assertFalse(dormant_guard.is_frozen_email_or_id())
            self.assertFalse(dormant_guard.is_frozen_account(None))
            load.assert_not_called()
            self.assertTrue(dormant_guard.is_frozen_email_or_id(" Member-A "))
            self.assertTrue(dormant_guard.is_frozen_account({"account_id": "team"}))
            self.assertTrue(dormant_guard.is_frozen_account({"email": "other", "refresh_token": "fixture"}))
            self.assertEqual(load.call_count, 3)


class HelperExtensionTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="cxpanel-test-")
        self.old_env = {k: os.environ.get(k) for k in (
            "CODEXPANEL_DATA_DIR", "CODEXPANEL_PROXY_ASSIGN_FILE", "CODEXPANEL_ACCOUNTS_PER_NODE",
            "CODEXPANEL_OAUTH_TOKEN_URL",
        )}
        os.environ["CODEXPANEL_DATA_DIR"] = self.tmp
        os.environ.pop("CODEXPANEL_PROXY_ASSIGN_FILE", None)
        os.environ.pop("CODEXPANEL_ACCOUNTS_PER_NODE", None)
        os.environ.pop("CODEXPANEL_OAUTH_TOKEN_URL", None)
        os.makedirs(os.path.join(self.tmp, "accs"), exist_ok=True)
        os.makedirs(os.path.join(self.tmp, "panel"), exist_ok=True)
        self.email = "tester@example.com"
        self.account_id = "acct-test-1"
        self.old_rt = "rt_old_token_value"
        self.snapshot_path = os.path.join(self.tmp, "accs", "tester.json")
        self.snapshot = {
            "OPENAI_API_KEY": "sk-test",
            "auth_mode": "chatgpt",
            "last_refresh": "2026-12-17T00:00:00Z",
            "email": self.email,
            "plan": "plus",
            "tokens": {
                "id_token": make_id(self.email, self.account_id),
                "access_token": make_access(int(time.time()) - 100, self.account_id),
                "refresh_token": self.old_rt,
                "account_id": self.account_id,
            },
        }
        with open(self.snapshot_path, "w", encoding="utf-8") as fh:
            json.dump(self.snapshot, fh)

    def tearDown(self):
        for k, v in self.old_env.items():
            if v is None:
                os.environ.pop(k, None)
            else:
                os.environ[k] = v
        shutil.rmtree(self.tmp, ignore_errors=True)

    def _read_snapshot(self):
        with open(self.snapshot_path, "r", encoding="utf-8") as fh:
            return json.load(fh)

    def test_single_flight_threads_reuses_one_rotation(self):
        calls: list[str] = []
        guard = threading.Lock()
        new_rt = "rt_new_after_first_rotation"

        def fake_post(rt, *, proxy="", timeout=30):
            with guard:
                calls.append(rt)
            time.sleep(0.25)
            return {
                "access_token": make_access(int(time.time()) + 3600, self.account_id),
                "id_token": make_id(self.email, self.account_id),
                "refresh_token": new_rt,
            }

        orig = helper._post_refresh_token_request
        helper._post_refresh_token_request = fake_post
        try:
            with ThreadPoolExecutor(max_workers=8) as pool:
                results = list(pool.map(
                    lambda _: helper.refresh_oauth_tokens(self.old_rt, account_key=self.email),
                    range(8),
                ))
            self.assertEqual(calls, [self.old_rt])
            self.assertTrue(all(r["refresh_token"] == new_rt for r in results))
            self.assertTrue(all(r["access_token"] == results[0]["access_token"] for r in results))
            # cache hit: stale old RT must not hit the network again
            again = helper.refresh_oauth_tokens(self.old_rt, account_key=self.email)
            self.assertEqual(again["refresh_token"], new_rt)
            self.assertEqual(len(calls), 1)
            # snapshot was written back atomically and contains the rotated RT
            snap = self._read_snapshot()
            self.assertEqual(snap["tokens"]["refresh_token"], new_rt)
            self.assertEqual(snap["tokens"]["access_token"], results[0]["access_token"])
            self.assertNotEqual(snap["last_refresh"], "2026-12-17T00:00:00Z")
        finally:
            helper._post_refresh_token_request = orig

    def test_external_newer_refresh_token_wins_over_cache(self):
        calls: list[str] = []
        guard = threading.Lock()

        def fake_post(rt, *, proxy="", timeout=30):
            with guard:
                calls.append(rt)
                idx = len(calls)
            return {
                "access_token": make_access(int(time.time()) + 3600, self.account_id),
                "id_token": make_id(self.email, self.account_id),
                "refresh_token": "rt_generated_%d" % idx,
            }

        orig = helper._post_refresh_token_request
        helper._post_refresh_token_request = fake_post
        try:
            r1 = helper.refresh_oauth_tokens(self.old_rt, account_key=self.email)
            self.assertEqual(r1["refresh_token"], "rt_generated_1")
            # official client refreshed outside the helper -> token not in our lineage
            r2 = helper.refresh_oauth_tokens("rt_from_official_client", account_key=self.email)
            self.assertEqual(calls[-1], "rt_from_official_client")
            self.assertEqual(r2["refresh_token"], "rt_generated_2")
            # a delayed worker still holding the very old RT is recognised as stale
            r3 = helper.refresh_oauth_tokens(self.old_rt, account_key=self.email)
            self.assertEqual(r3["refresh_token"], "rt_generated_2")
            self.assertEqual(len(calls), 2)
        finally:
            helper._post_refresh_token_request = orig

    def test_cross_process_single_flight_over_real_http(self):
        state = {"calls": 0}
        lock = threading.Lock()
        account_id = self.account_id
        email = self.email

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_POST(self):
                length = int(self.headers.get("Content-Length") or 0)
                self.rfile.read(length)
                with lock:
                    state["calls"] += 1
                    n = state["calls"]
                time.sleep(0.6)
                payload = json.dumps({
                    "access_token": make_access(int(time.time()) + 3600, account_id),
                    "id_token": make_id(email, account_id),
                    "refresh_token": "rt_process_round_%d" % n,
                }).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)

        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        port = server.server_address[1]
        th = threading.Thread(target=server.serve_forever, daemon=True)
        th.start()
        env = dict(os.environ)
        env["CODEXPANEL_DATA_DIR"] = self.tmp
        env["CODEXPANEL_OAUTH_TOKEN_URL"] = "http://127.0.0.1:%d/token" % port
        code = (
            "import sys, json; sys.path.insert(0, %r); import codexpanel_helper as h; "
            "print(json.dumps(h.refresh_oauth_tokens(%r, account_key=%r)))"
        ) % (HELPER_DIR, self.old_rt, self.email)
        procs = [
            subprocess.Popen([sys.executable, "-c", code], stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env, text=True),
            subprocess.Popen([sys.executable, "-c", code], stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env, text=True),
        ]
        outs = []
        try:
            for p in procs:
                out, err = p.communicate(timeout=45)
                self.assertEqual(p.returncode, 0, err)
                outs.append(json.loads(out.strip().splitlines()[-1]))
            self.assertEqual(state["calls"], 1)
            self.assertEqual(outs[0]["refresh_token"], "rt_process_round_1")
            self.assertEqual(outs[1]["refresh_token"], "rt_process_round_1")
            self.assertEqual(self._read_snapshot()["tokens"]["refresh_token"], "rt_process_round_1")
        finally:
            server.shutdown()
            server.server_close()

    def test_fetch_quota_failure_still_carries_rotated_tokens(self):
        events = []
        orig_emit = helper.emit
        orig_post = helper._post_refresh_token_request
        orig_probe = helper.probe_usage_and_subscription
        helper.emit = lambda obj: events.append(obj)
        helper._post_refresh_token_request = lambda rt, *, proxy="", timeout=30: {
            "access_token": make_access(int(time.time()) + 3600, self.account_id),
            "id_token": make_id(self.email, self.account_id),
            "refresh_token": "rt_after_rot",
        }

        def boom(*args, **kwargs):
            raise RuntimeError("probe down")

        helper.probe_usage_and_subscription = boom
        try:
            req = {
                "op": "fetch_quota",
                "options": {"use_system_proxy": False},
                "accounts": [{
                    "label": "tester", "email": self.email, "account_id": self.account_id,
                    "access_token": make_access(int(time.time()) - 9999, self.account_id),
                    "refresh_token": self.old_rt,
                }],
            }
            helper.do_fetch_quota(req)
            results = [e for e in events if e.get("type") == "result"]
            self.assertEqual(len(results), 1)
            r = results[0]
            self.assertFalse(r.get("ok"))
            self.assertEqual(r.get("refreshed_refresh_token"), "rt_after_rot")
            self.assertEqual(r.get("refreshed_access_token"), self._read_snapshot()["tokens"]["access_token"])
            self.assertEqual(self._read_snapshot()["tokens"]["refresh_token"], "rt_after_rot")
        finally:
            helper.emit = orig_emit
            helper._post_refresh_token_request = orig_post
            helper.probe_usage_and_subscription = orig_probe

    def test_proxy_assignment_groups_three_accounts_per_node(self):
        pool = ["http://127.0.0.1:%d" % (17891 + i) for i in range(11)]
        assigned = {}
        for i in range(44):
            email = "user%02d@example.com" % i
            assigned[email] = account_proxy_pool.assign_proxy_for_account(email, pool)
        counts = {p: 0 for p in pool}
        for p in assigned.values():
            counts[p] += 1
        self.assertEqual(sorted(counts.values()), [4] * 11)
        # first three accounts share node 0, next three share node 1
        self.assertEqual({assigned["user00@example.com"], assigned["user01@example.com"], assigned["user02@example.com"]}, {pool[0]})
        self.assertEqual({assigned["user03@example.com"], assigned["user04@example.com"], assigned["user05@example.com"]}, {pool[1]})
        # stable on repeated lookup in a different order
        for email in reversed(list(assigned)):
            self.assertEqual(account_proxy_pool.assign_proxy_for_account(email, pool), assigned[email])
        # a newly imported (unknown) account gets a stable assignment automatically
        later = account_proxy_pool.assign_proxy_for_account("newbie@example.com", pool)
        self.assertIn(later, pool)
        self.assertEqual(account_proxy_pool.assign_proxy_for_account("newbie@example.com", pool), later)
        # persisted mapping file contains no credentials beyond local pool URLs
        with open(account_proxy_pool.assignment_path(), "r", encoding="utf-8") as fh:
            state = json.load(fh)
        self.assertEqual(state["accounts_per_node"], 3)

    def test_proxy_assignment_concurrent_new_accounts_no_loss(self):
        pool = ["http://127.0.0.1:%d" % (17901 + i) for i in range(5)]
        emails = ["c%03d@example.com" % i for i in range(50)]

        def assign(email):
            return email, account_proxy_pool.assign_proxy_for_account(email, pool)

        with ThreadPoolExecutor(max_workers=12) as executor:
            res = list(executor.map(assign, emails))
        with open(account_proxy_pool.assignment_path(), "r", encoding="utf-8") as fh:
            state = json.load(fh)
        self.assertEqual(set(state["assignments"].keys()), set(emails))
        self.assertEqual(len(res), 50)
        counts = {p: 0 for p in pool}
        for _, p in res:
            counts[p] += 1
        self.assertEqual(sorted(counts.values()), [10] * 5)

    def test_pure_refresh_token_import_does_not_consume_a_slot_until_email_known(self):
        pool = ["http://127.0.0.1:%d" % (17891 + i) for i in range(11)]
        temp_account = {"refresh_token": "rt_only_import", "label": "rt_1"}
        temp_key = account_proxy_pool.account_identity(temp_account)
        self.assertTrue(temp_key.startswith("tok:"))
        temp_proxy = account_proxy_pool.assign_proxy_for_account(temp_key, pool)
        self.assertIn(temp_proxy, pool)
        self.assertFalse(os.path.exists(account_proxy_pool.assignment_path()))
        # after token exchange reveals the email, the temporary node is preserved
        # and becomes a persistent email-keyed slot.
        moved = account_proxy_pool.migrate_proxy_assignment(temp_key, "draws@example.com", pool)
        self.assertEqual(moved, temp_proxy)
        self.assertEqual(account_proxy_pool.assign_proxy_for_account("draws@example.com", pool), temp_proxy)


if __name__ == "__main__":
    unittest.main(verbosity=2)
