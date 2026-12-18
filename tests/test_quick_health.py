# -*- coding: utf-8 -*-
"""Classification tests for the zero-quota one-click health probe."""
from __future__ import annotations

import json
import os
import shutil
import sys
import tempfile
import types
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
_LOCAL_HELPER = os.path.join(ROOT, "helper")
HELPER_DIR = _LOCAL_HELPER if os.path.isfile(os.path.join(_LOCAL_HELPER, "quick_health.py")) else os.path.join(ROOT, "CodexPanel-1.1.0-win-x64", "helper")
if HELPER_DIR not in sys.path:
    sys.path.insert(0, HELPER_DIR)


class _Resp:
    def __init__(self, status, data=None):
        self.status_code = status
        self._d = data or {}
        self.text = json.dumps(self._d)

    def json(self):
        return self._d


class QuickHealthClassificationTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="quickhealth-test-")
        self.old_data = os.environ.get("CODEXPANEL_DATA_DIR")
        os.environ["CODEXPANEL_DATA_DIR"] = self.tmp
        import quick_health
        self.qh = quick_health

    def tearDown(self):
        if self.old_data is None:
            os.environ.pop("CODEXPANEL_DATA_DIR", None)
        else:
            os.environ["CODEXPANEL_DATA_DIR"] = self.old_data
        shutil.rmtree(self.tmp, ignore_errors=True)

    def _run(self, name, payload, status=200, plan="plus"):
        class Req:
            @staticmethod
            def post(*args, **kwargs):
                return _Resp(status, payload)
        fake = types.SimpleNamespace(requests=Req)
        old = sys.modules.get("curl_cffi")
        sys.modules["curl_cffi"] = fake
        try:
            return self.qh.run_quick_health("tok-" + name, "acct-" + name, plan=plan, timeout=5, max_age_seconds=0, force=True)
        finally:
            if old is None:
                sys.modules.pop("curl_cffi", None)
            else:
                sys.modules["curl_cffi"] = old

    def test_low_pow_with_turnstile_is_normal(self):
        r = self._run("low", {"proofofwork": {"required": True, "difficulty": "06ec77"}, "turnstile": {"required": True}, "persona": "chatgpt-paid"})
        self.assertEqual((r["status"], r["label"]), ("normal", "正常"))
        self.assertEqual(r["turnstile"], "需要")

    def test_no_pow_is_normal(self):
        r = self._run("none", {"proofofwork": {"required": False}, "turnstile": {"required": False}, "persona": "chatgpt-paid"})
        self.assertEqual(r["status"], "normal")

    def test_paid_persona_downgrade_is_suspect_degraded(self):
        r = self._run("down", {"proofofwork": {"required": True, "difficulty": "06ec77"}, "turnstile": {"required": False}, "persona": "chatgpt-freeaccount"}, plan="plus")
        self.assertEqual((r["status"], r["label"]), ("suspect_degraded", "疑似降智"))

    def test_free_persona_on_free_plan_is_normal(self):
        r = self._run("free", {"proofofwork": {"required": True, "difficulty": "06ec77"}, "turnstile": {"required": True}, "persona": "chatgpt-freeaccount"}, plan="free")
        self.assertEqual(r["status"], "normal")

    def test_pow_medium_is_light_risk(self):
        r = self._run("mid", {"proofofwork": {"required": True, "difficulty": "000abc"}, "turnstile": {"required": False}, "persona": "chatgpt-paid"})
        self.assertEqual((r["status"], r["label"]), ("light_risk", "轻风控"))

    def test_pow_high_is_high_risk_not_degraded(self):
        r = self._run("high", {"proofofwork": {"required": True, "difficulty": "0000ab"}, "turnstile": {"required": False}, "persona": "chatgpt-paid"})
        self.assertEqual((r["status"], r["label"]), ("high_risk", "风控高"))

    def test_rate_limit_and_expired(self):
        self.assertEqual(self._run("rate", {}, status=429)["status"], "rate_limited")
        self.assertEqual(self._run("expired", {}, status=401)["status"], "auth_expired")


if __name__ == "__main__":
    unittest.main(verbosity=2)
