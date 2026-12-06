"""Тесты HTTP-транспорта против локального fake-эндпоинта (реальная сеть loopback, не mock).

Здесь проверяется контракт ctl/v1: Bearer-токен, коды ошибок, отсутствие токена в URL.
"""

from __future__ import annotations

import json
import unittest

import support

from v2rayn_ctl.errors import ConfigError, ControlUnavailable, NotFoundError, PreflightBlocked
from v2rayn_ctl.transport import HttpControlTransport

TOKEN = support.FAKE_TOKEN


class HttpTransportTests(unittest.TestCase):
    def setUp(self) -> None:
        self.env = support.TempEnvironment()
        self.server = support.FakeControlServer(support.default_ok_routes())

    def tearDown(self) -> None:
        self.server.close()
        self.env.cleanup()

    def _transport(self, token: str = TOKEN) -> HttpControlTransport:
        self.env.write_descriptor(port=self.server.port)
        self.env.write_token(token)
        return HttpControlTransport(self.env.make_config())

    def test_status_ok(self) -> None:
        data = self._transport().status()

        self.assertEqual(data["current_profile"]["id"], "profile-a")
        request = self.server.requests[-1]
        self.assertEqual(request["method"], "GET")
        self.assertEqual(request["path"], "/ctl/v1/status")
        self.assertEqual(request["authorization"], f"Bearer {TOKEN}")

    def test_token_never_appears_in_url(self) -> None:
        transport = self._transport()

        transport.servers(subid="sub 1", filter="узел")

        request = self.server.requests[-1]
        self.assertNotIn(TOKEN, request["path"])
        self.assertIn("subid=sub+1", request["path"])
        self.assertIn("filter=", request["path"])

    def test_select_sends_json_body(self) -> None:
        transport = self._transport()

        data = transport.select("profile-b")

        self.assertEqual(data["applied"], "restarted")
        request = self.server.requests[-1]
        self.assertEqual(json.loads(request["body"]), {"id": "profile-b"})
        self.assertEqual(request["method"], "POST")

    def test_http_409_is_preflight_blocked(self) -> None:
        self.server.add("POST", "/ctl/v1/routing", 409, {
            "ok": False,
            "error": {"code": "tun_core_not_singbox", "message": "TUN blocked"},
        })
        transport = self._transport()

        with self.assertRaises(PreflightBlocked) as caught:
            transport.routing("Liberty Auto")

        self.assertEqual(caught.exception.exit_code, 4)
        self.assertEqual(caught.exception.code, "tun_core_not_singbox")

    def test_http_404_is_not_found(self) -> None:
        transport = self._transport()

        with self.assertRaises(NotFoundError):
            transport._request("GET", "/unknown")

    def test_wrong_token_is_control_unavailable(self) -> None:
        transport = self._transport(token="some-other-token-1234567890")

        with self.assertRaises(ControlUnavailable) as caught:
            transport.status()

        self.assertEqual(caught.exception.code, "unauthorized")

    def test_missing_descriptor_is_control_unavailable(self) -> None:
        transport = HttpControlTransport(self.env.make_config())

        with self.assertRaises(ControlUnavailable) as caught:
            transport.status()

        self.assertIn("не запущено", caught.exception.message)
        self.assertEqual(caught.exception.exit_code, 5)

    def test_stale_descriptor_pid_is_detected(self) -> None:
        self.env.write_descriptor(pid=999_999, port=self.server.port)
        self.env.write_token(TOKEN)
        transport = HttpControlTransport(self.env.make_config())

        with self.assertRaises(ControlUnavailable) as caught:
            transport.status()

        self.assertEqual(caught.exception.code, "stale_descriptor")

    def test_non_loopback_descriptor_is_refused(self) -> None:
        descriptor = self.env.state_dir / "control.json"
        descriptor.write_text(json.dumps({
            "pid": 1, "port": self.server.port, "proto": "http", "host": "192.0.2.10",
            "token_file": str(self.env.state_dir / "ctl.token"),
        }), encoding="utf-8")
        self.env.write_token(TOKEN)
        transport = HttpControlTransport(self.env.make_config())

        with self.assertRaises(ControlUnavailable) as caught:
            transport.status()

        self.assertEqual(caught.exception.code, "unsafe_descriptor")

    def test_token_permissions_are_enforced(self) -> None:
        self.env.write_descriptor(port=self.server.port)
        self.env.write_token(TOKEN, mode=0o644)
        transport = HttpControlTransport(self.env.make_config())

        with self.assertRaises(ConfigError):
            transport.status()

    def test_unreachable_endpoint_is_control_unavailable(self) -> None:
        self.env.write_descriptor(port=1)  # порт 1 на loopback закрыт
        self.env.write_token(TOKEN)
        config = self.env.make_config(request_timeout_s=0.5)
        transport = HttpControlTransport(config)

        with self.assertRaises(ControlUnavailable) as caught:
            transport.status()

        self.assertEqual(caught.exception.code, "endpoint_unreachable")


if __name__ == "__main__":
    unittest.main()
