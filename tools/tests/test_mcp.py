"""Тесты MCP stdio-сервера: протокол JSON-RPC, tools/list, tools/call, тонкость обёртки."""

from __future__ import annotations

import json
import subprocess
import sys
import unittest
from typing import Any

import support

sys.path.insert(0, str(support.TOOLS_DIR / "v2rayn_mcp"))
import server as mcp_server  # noqa: E402  # type: ignore[import-not-found]

MCP = str(support.MCP_PATH)


class McpProtocolTests(unittest.TestCase):
    def setUp(self) -> None:
        self.env = support.TempEnvironment()

    def tearDown(self) -> None:
        self.env.cleanup()

    def _run(self, *messages: dict[str, Any], env_extra: dict[str, str] | None = None,
             raw: str | None = None) -> list[dict[str, Any]]:
        payload = raw if raw is not None else "\n".join(json.dumps(item) for item in messages) + "\n"
        env = self.env.env(**(env_extra or {}))
        result = subprocess.run(
            [sys.executable, MCP], input=payload, capture_output=True, text=True,
            env=env, timeout=60,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        return [json.loads(line) for line in result.stdout.splitlines() if line.strip()]

    def _config_for_server(self, server: support.FakeControlServer) -> dict[str, str]:
        state = self.env.state_dir
        self.env.write_config_toml(
            f"""
[control]
state_dir = "{state}"
descriptor = "{state / 'control.json'}"
token_file = "{state / 'ctl.token'}"

[health]
url = "{'http://127.0.0.1:%d/health-probe' % server.port}"
timeout_s = 0.5
"""
        )
        self.env.write_descriptor(port=server.port)
        self.env.write_token()
        return {"V2RAYN_CTL_CONFIG": str(self.env.config_path)}

    def test_initialize_reports_server_info(self) -> None:
        responses = self._run({
            "jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"protocolVersion": "2025-06-18", "capabilities": {},
                       "clientInfo": {"name": "test", "version": "0"}},
        })

        result = responses[0]["result"]
        self.assertEqual(result["serverInfo"]["name"], mcp_server.SERVER_NAME)
        self.assertEqual(result["protocolVersion"], "2025-06-18")
        self.assertIn("tools", result["capabilities"])

    def test_tools_list_contains_all_operations(self) -> None:
        responses = self._run({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})

        names = [tool["name"] for tool in responses[0]["result"]["tools"]]
        self.assertEqual(names, [
            "v2rayn_status", "v2rayn_servers", "v2rayn_test",
            "v2rayn_select", "v2rayn_routing", "v2rayn_health", "v2rayn_clash",
            # W16 §5.3: 8-й инструмент — bypass (on/off/status).
            "v2rayn_bypass",
        ])

    def test_ping_and_unknown_method(self) -> None:
        responses = self._run(
            {"jsonrpc": "2.0", "id": 3, "method": "ping"},
            {"jsonrpc": "2.0", "id": 4, "method": "does/not/exist"},
        )

        self.assertEqual(responses[0]["result"], {})
        self.assertEqual(responses[1]["error"]["code"], -32601)

    def test_parse_error_is_reported(self) -> None:
        responses = self._run(raw="not a json line\n")

        self.assertEqual(responses[0]["error"]["code"], -32700)
        self.assertIsNone(responses[0]["id"])

    def test_status_call_without_app_is_error_with_code(self) -> None:
        responses = self._run({
            "jsonrpc": "2.0", "id": 5, "method": "tools/call",
            "params": {"name": "v2rayn_status", "arguments": {}},
        })

        result = responses[0]["result"]
        self.assertTrue(result["isError"])
        payload = json.loads(result["content"][0]["text"])
        self.assertEqual(payload["error"]["code"], "control_unavailable")

    def test_status_call_against_endpoint(self) -> None:
        server = support.FakeControlServer({
            **support.default_ok_routes(),
            ("GET", "/health-probe"): (200, {"ok": True}),
        })
        try:
            env_extra = self._config_for_server(server)
            responses = self._run({
                "jsonrpc": "2.0", "id": 6, "method": "tools/call",
                "params": {"name": "v2rayn_status", "arguments": {}},
            }, env_extra=env_extra)
        finally:
            server.close()

        result = responses[0]["result"]
        self.assertFalse(result.get("isError", False), result["content"][0]["text"])
        payload = json.loads(result["content"][0]["text"])
        self.assertTrue(payload["ok"])
        self.assertEqual(payload["data"]["current_profile"]["id"], "profile-a")

    def test_select_requires_profile_id(self) -> None:
        responses = self._run({
            "jsonrpc": "2.0", "id": 7, "method": "tools/call",
            "params": {"name": "v2rayn_select", "arguments": {}},
        })

        result = responses[0]["result"]
        self.assertTrue(result["isError"])
        payload = json.loads(result["content"][0]["text"])
        self.assertEqual(payload["error"]["code"], "bad_arguments")

    def test_select_health_failure_reports_rollback(self) -> None:
        server = support.FakeControlServer({
            **support.default_ok_routes(),
            ("GET", "/health-probe"): (200, {"ok": True}),
        })
        try:
            state = self.env.state_dir
            self.env.write_config_toml(
                f"""
[control]
state_dir = "{state}"
descriptor = "{state / 'control.json'}"
token_file = "{state / 'ctl.token'}"

[health]
url = "http://127.0.0.1:1/probe"
timeout_s = 0.5
"""
            )
            self.env.write_descriptor(port=server.port)
            self.env.write_token()
            responses = self._run({
                "jsonrpc": "2.0", "id": 8, "method": "tools/call",
                "params": {"name": "v2rayn_select", "arguments": {"profile_id": "profile-b"}},
            }, env_extra={"V2RAYN_CTL_CONFIG": str(self.env.config_path)})
        finally:
            server.close()

        result = responses[0]["result"]
        self.assertTrue(result["isError"])
        payload = json.loads(result["content"][0]["text"])
        self.assertEqual(payload["error"]["code"], "health_failed_rolled_back")
        self.assertTrue(payload["error"]["details"]["rollback"]["restored"])


class McpThinnessTests(unittest.TestCase):
    """MCP не должен дублировать логику: tools обязаны соответствовать операциям фасада."""

    def test_every_tool_maps_to_an_operations_method(self) -> None:
        from v2rayn_ctl.operations import Operations

        mapping = {
            "v2rayn_status": "status",
            "v2rayn_servers": "servers",
            "v2rayn_test": "test",
            "v2rayn_select": "select",
            "v2rayn_routing": "routing",
            "v2rayn_health": "health",
            "v2rayn_clash": "clash_status",
            # W16 §5.3: тот же Operations.bypass, что у CLI (никакой дублирующей логики).
            "v2rayn_bypass": "bypass",
        }
        tool_names = {tool["name"] for tool in mcp_server.TOOLS}
        self.assertEqual(tool_names, set(mapping))
        for tool_name, method in mapping.items():
            self.assertTrue(callable(getattr(Operations, method, None)),
                            f"{tool_name} должен вызывать Operations.{method}")


class McpClashToolTests(unittest.TestCase):
    """G-13: MCP обязан ходить в Clash API с секретом из дескриптора (не тихий 401)."""

    SECRET = "S" * 43

    def setUp(self) -> None:
        self.env = support.TempEnvironment()

    def tearDown(self) -> None:
        self.env.cleanup()

    def _run_clash(self, env_extra: dict[str, str]) -> tuple[dict[str, Any], str]:
        payload = json.dumps({
            "jsonrpc": "2.0", "id": 1, "method": "tools/call",
            "params": {"name": "v2rayn_clash", "arguments": {}},
        }) + "\n"
        result = subprocess.run(
            [sys.executable, MCP], input=payload, capture_output=True, text=True,
            env=self.env.env(**env_extra), timeout=60,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        responses = [json.loads(line) for line in result.stdout.splitlines() if line.strip()]
        return responses[0]["result"], result.stdout + result.stderr

    def _write_config(self) -> dict[str, str]:
        state = self.env.state_dir
        self.env.write_config_toml(
            f"""
[control]
state_dir = "{state}"
descriptor = "{state / 'control.json'}"
token_file = "{state / 'ctl.token'}"
clash_api_descriptor = "{state / 'clash-api.json'}"

[health]
url = "http://127.0.0.1:9/probe"
timeout_s = 0.5
"""
        )
        return {"V2RAYN_CTL_CONFIG": str(self.env.config_path)}

    def test_clash_tool_reports_descriptor_endpoint_without_secret(self) -> None:
        server = support.FakeClashApiServer(secret=self.SECRET)
        try:
            self.env.write_clash_descriptor(port=server.port, secret=self.SECRET)
            env_extra = self._write_config()
            result, output = self._run_clash(env_extra)
        finally:
            server.close()

        self.assertFalse(result.get("isError", False))
        payload = json.loads(result["content"][0]["text"])
        self.assertEqual(payload["data"]["endpoint"]["source"], "descriptor")
        self.assertTrue(payload["data"]["endpoint"]["secret_present"])
        self.assertNotIn(self.SECRET, output, "секрет не должен попадать в вывод MCP")

    def test_clash_tool_reports_missing_descriptor_as_typed_error(self) -> None:
        env_extra = self._write_config()
        result, _ = self._run_clash(env_extra)

        self.assertTrue(result.get("isError"))
        payload = json.loads(result["content"][0]["text"])
        self.assertEqual(payload["error"]["code"], "clash_descriptor_missing")


if __name__ == "__main__":
    unittest.main()
