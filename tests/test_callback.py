"""Local callback validation only. No browser or external service is used."""
import http.client
from pathlib import Path
import sys
import unittest
from unittest.mock import patch
from urllib.parse import urlencode

HELPER_DIR = str(Path(__file__).resolve().parents[1] / "helper")
if HELPER_DIR not in sys.path:
    sys.path.insert(0, HELPER_DIR)
import browser_oauth as browser


class CallbackTests(unittest.TestCase):
    def setUp(self):
        self.callback = browser._OAuthCallbackCatcher("current")
        with patch.object(browser, "CODEX_CALLBACK_PORT", 0):
            self.callback.start()
        self.addCleanup(self.callback.stop)

    def send(self, **query):
        connection = http.client.HTTPConnection("127.0.0.1", self.callback._server.server_port, timeout=3)
        try:
            connection.request("GET", browser.CODEX_CALLBACK_PATH + "?" + urlencode(query))
            return connection.getresponse().read().decode("utf-8")
        finally:
            connection.close()

    def test_unrelated_error_does_not_end_current_callback(self):
        self.send(error="cancelled", state="previous")
        self.assertFalse(self.callback.done_event.is_set())
        self.send(error="cancelled")
        self.assertFalse(self.callback.done_event.is_set())
        self.send(code="sample", state="current")
        self.assertEqual(self.callback.code, "sample")
        self.assertTrue(self.callback.done_event.is_set())

    def test_callback_error_is_plain_text(self):
        response = self.send(error="cancelled", error_description="A < B & C", state="current")
        self.assertIn("A &lt; B &amp; C", response)
        self.assertEqual(self.callback.error, "cancelled: A < B & C")

    def test_redirect_fallback_is_bound_to_current_session(self):
        check = self.callback.code_from_redirect
        url = browser.CODEX_REDIRECT_URI + "?code=sample"
        self.assertEqual(check(url + "&state=current"), "sample")
        for suffix in ("", "&state=old", "&state=current&state=old", "&state=current&error=cancelled",
                       "&state=current&code=other", "&state=current&error="):
            self.assertEqual(check(url + suffix), "")
        self.assertEqual(check("https://example.invalid/?" + url + "&state=current"), "")
