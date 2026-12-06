"""Тесты CLI: коды возврата, --json, --dry-run без сети, интеграция с fake-эндпоинтом."""

from __future__ import annotations

import json
import subprocess
import sys
import unittest
from pathlib import Path

import support

CLI = str(support.CLI_PATH)


class CliTests(unittest.TestCase):
    def setUp(self) -> None:
        self.env = support.TempEnvironment()

    def tearDown(self) -> None:
        self.env.cleanup()

    def _run(self, *args: str, env_extra: dict[str, str] | None = None,
             timeout: int = 40) -> subprocess.CompletedProcess[str]:
        env = self.env.env(**(env_extra or {}))
        return subprocess.run(
            [sys.executable, CLI, *args],
            capture_output=True, text=True, env=env, timeout=timeout,
        )

    def _write_ctl_toml(self, health_url: str = "http://127.0.0.1:9/probe") -> Path:
        state = self.env.state_dir
        return self.env.write_config_toml(
            f"""
[control]
state_dir = "{state}"
descriptor = "{state / 'control.json'}"
token_file = "{state / 'ctl.token'}"
clash_api_descriptor = "{state / 'clash-api.json'}"

[health]
url = "{health_url}"
timeout_s = 0.5

[transport]
request_timeout_s = 1.0
"""
        )

    # --- без приложения -------------------------------------------------

    def test_help_works_offline(self) -> None:
        result = self._run("--help")

        self.assertEqual(result.returncode, 0)
        self.assertIn("usage:", result.stdout)
        self.assertIn("snapshot", result.stdout)

    def test_dry_run_status_works_without_app_and_network(self) -> None:
        result = self._run("status", "--dry-run", "--json")

        self.assertEqual(result.returncode, 0, result.stderr)
        payload = json.loads(result.stdout)
        self.assertTrue(payload["dry_run"])
        self.assertEqual(payload["operation"], "status")
        self.assertFalse(payload["transport"]["descriptor_present"])
        self.assertFalse(payload["changed"])

    def test_dry_run_select_after_subcommand(self) -> None:
        result = self._run("select", "profile-b", "--dry-run")

        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("snapshot", result.stdout)

    def test_status_without_app_returns_code_5(self) -> None:
        result = self._run("status", "--json")

        self.assertEqual(result.returncode, 5, result.stderr)
        payload = json.loads(result.stdout)
        self.assertFalse(payload["ok"])
        self.assertEqual(payload["error"]["code"], "control_unavailable")

    def test_invalid_config_returns_code_1(self) -> None:
        self.env.write_config_toml("[health]\ntimeout_s = \"slow\"\n")

        result = self._run("--config", str(self.env.config_path), "status", "--json")

        self.assertEqual(result.returncode, 1)
        self.assertEqual(json.loads(result.stdout)["error"]["code"], "config_error")

    def test_unknown_command_returns_code_2(self) -> None:
        result = self._run("frobnicate")

        self.assertEqual(result.returncode, 2)

    # --- интеграция с fake-эндпоинтом -----------------------------------

    def _start_server(self, routes: dict | None = None) -> support.FakeControlServer:
        merged = support.default_ok_routes()
        if routes:
            merged.update(routes)
        merged[("GET", "/health-probe")] = (200, {"ok": True})
        server = support.FakeControlServer(merged)
        self.env.write_descriptor(port=server.port)
        self.env.write_token()
        return server

    def test_status_json_against_endpoint(self) -> None:
        server = self._start_server()
        try:
            self._write_ctl_toml(health_url=f"http://127.0.0.1:{server.port}/health-probe")
            result = self._run("--config", str(self.env.config_path), "status", "--json")
        finally:
            server.close()

        self.assertEqual(result.returncode, 0, result.stderr)
        payload = json.loads(result.stdout)
        self.assertTrue(payload["ok"])
        self.assertEqual(payload["data"]["current_profile"]["id"], "profile-a")
        self.assertNotIn(support.FAKE_TOKEN, result.stdout + result.stderr,
                         "токен не должен попадать в вывод")

    def test_servers_json_against_endpoint(self) -> None:
        server = self._start_server()
        try:
            self._write_ctl_toml(health_url=f"http://127.0.0.1:{server.port}/health-probe")
            result = self._run("--config", str(self.env.config_path), "servers", "--json")
        finally:
            server.close()

        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(json.loads(result.stdout)["data"]["count"], 1)

    def test_health_ok_returns_code_0(self) -> None:
        server = self._start_server()
        try:
            self._write_ctl_toml(health_url=f"http://127.0.0.1:{server.port}/health-probe")
            result = self._run("--config", str(self.env.config_path), "health", "--json")
        finally:
            server.close()

        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertTrue(json.loads(result.stdout)["report"]["ok"])

    def test_health_without_connection_returns_code_8(self) -> None:
        server = self._start_server()
        try:
            self._write_ctl_toml(health_url="http://127.0.0.1:1/probe")
            result = self._run("--config", str(self.env.config_path), "health", "--json")
        finally:
            server.close()

        self.assertEqual(result.returncode, 8, result.stderr)
        payload = json.loads(result.stdout)
        self.assertFalse(payload["report"]["ok"])
        self.assertEqual(payload["error"]["code"], "unhealthy")

    def test_select_success_returns_code_0(self) -> None:
        server = self._start_server()
        try:
            self._write_ctl_toml(health_url=f"http://127.0.0.1:{server.port}/health-probe")
            result = self._run("--config", str(self.env.config_path), "select", "profile-b", "--json")
        finally:
            server.close()

        self.assertEqual(result.returncode, 0, result.stderr)
        payload = json.loads(result.stdout)
        self.assertEqual(payload["applied"], "restarted")
        self.assertEqual(payload["data"]["downtime_ms"], 555)

    def test_select_health_failure_rolls_back_and_returns_code_3(self) -> None:
        server = self._start_server()
        try:
            self._write_ctl_toml(health_url="http://127.0.0.1:1/probe")
            result = self._run("--config", str(self.env.config_path), "select", "profile-b", "--json")
        finally:
            methods = server.methods_paths()
            server.close()

        self.assertEqual(result.returncode, 3, result.stderr)
        payload = json.loads(result.stdout)
        self.assertEqual(payload["error"]["code"], "health_failed_rolled_back")
        self.assertTrue(payload["error"]["details"]["rollback"]["restored"])
        self.assertIn(("POST", "/ctl/v1/select"), methods)
        self.assertIn(("POST", "/ctl/v1/restore"), methods,
                      "после провала health снапшот обязан быть откатан")

    def test_select_preflight_refusal_returns_code_4_without_restore(self) -> None:
        server = self._start_server({
            ("POST", "/ctl/v1/select"): (409, {
                "ok": False,
                "error": {"code": "tun_core_not_singbox", "message": "TUN включён, профиль Xray"},
            }),
        })
        try:
            self._write_ctl_toml(health_url=f"http://127.0.0.1:{server.port}/health-probe")
            result = self._run("--config", str(self.env.config_path), "select", "profile-xray", "--json")
        finally:
            methods = server.methods_paths()
            server.close()

        self.assertEqual(result.returncode, 4, result.stderr)
        payload = json.loads(result.stdout)
        self.assertEqual(payload["error"]["code"], "tun_core_not_singbox")
        self.assertNotIn(("POST", "/ctl/v1/restore"), methods, "preflight ничего не меняет")


if __name__ == "__main__":
    unittest.main()
