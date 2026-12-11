"""Тесты W16 bypass: состояние, деградированный режим, CLI, MCP.

Только stdlib. Системные вызовы подменяются ``FakeSystem`` — реальные systemd/curl/ip
в тестах не вызываются (карточка W16-1 запрещает трогать живую сеть/службу).
"""

from __future__ import annotations

import json
import os
import stat
import subprocess
import sys
import time
import unittest
from pathlib import Path
from typing import Any, Sequence

import support

from v2rayn_ctl.bypass import (
    BypassService,
    CommandResult,
    parse_default_interface,
    parse_ip,
    probe_app,
    read_state,
    tun_present,
    write_state,
)
from v2rayn_ctl.errors import (
    BypassDirectFailed,
    BypassHealthRolledBack,
    BypassRollbackFailed,
    BypassStartFailed,
    BypassStopFailed,
    BypassUnavailable,
    ControlUnavailable,
)
from v2rayn_ctl.operations import Operations

CLI = str(support.CLI_PATH)


class FakeClock:
    """Часы, которые двигаются при каждом обращении — циклы ожидания не зависают."""

    def __init__(self, step: float = 1.0) -> None:
        self.t = 0.0
        self.step = step

    def __call__(self) -> float:
        self.t += self.step
        return self.t


class FakeSystem:
    """Подделка systemd/ip/curl с переключаемым состоянием."""

    def __init__(self, *, service_active: bool = True, tun: bool = True) -> None:
        self.service_active = service_active
        self.tun = tun
        self.direct_ok = True
        self.direct_ip = "178.70.124.51"
        self.tunnel_ok = True
        self.stop_ok = True
        self.start_ok = True
        self.start_leaves_tun = True
        self.calls: list[list[str]] = []
        self.state_on_start: dict[str, Any] | None = None
        self.state_path: Path | None = None

    # --- helpers -------------------------------------------------------

    def verbs(self) -> list[str]:
        """Все глаголы systemctl, включая вызовы через ``sudo -n``."""
        return [call[-2] for call in self.calls
                if len(call) >= 2 and call[-2] in ("is-active", "stop", "start", "restart")]

    def __call__(self, argv: Sequence[str]) -> CommandResult:
        argv = list(argv)
        self.calls.append(argv)
        exe = argv[0]
        # Команды службы идут через `sudo -n /usr/bin/systemctl <verb> <unit>`.
        if exe == "/usr/bin/sudo" or exe.endswith("sudo"):
            argv = argv[1:]
            while argv and argv[0].startswith("-"):
                argv = argv[1:]
            if not argv:
                return CommandResult(1, "sudo: no command")
            exe = argv[0]
        if exe.endswith("systemctl"):
            verb = argv[-2]
            if verb == "is-active":
                return CommandResult(0 if self.service_active else 3,
                                     "active" if self.service_active else "inactive")
            if verb == "stop":
                if not self.stop_ok:
                    return CommandResult(1, "Failed to stop v2rayn-core.service: Access denied")
                self.service_active = False
                self.tun = False
                return CommandResult(0, "")
            if verb == "start":
                if not self.start_ok:
                    return CommandResult(1, "Job for v2rayn-core.service failed")
                # Намерение CLI обязано быть записано ДО старта (§5.4).
                if self.state_path is not None:
                    self.state_on_start = read_state(self.state_path).as_dict()
                self.service_active = True
                self.tun = self.start_leaves_tun
                return CommandResult(0, "")
        if exe == "ip":
            if argv[1:3] == ["route", "show"]:
                return CommandResult(0, "default via 10.46.146.67 dev wlp2s0 proto dhcp metric 600")
            if argv[1:3] == ["route", "get"]:
                device = "singbox_tun" if self.tun else "wlp2s0"
                return CommandResult(0, f"1.1.1.1 via 10.0.0.1 dev {device} src 10.0.0.2")
            if argv[1:3] == ["-br", "link"]:
                body = "singbox_tun UNKNOWN <POINTOPOINT,NOARP,UP>" if self.tun else "lo UNKNOWN <LOOPBACK,UP>"
                return CommandResult(0, body)
        if exe == "nmcli":
            return CommandResult(0, "wlp2s0:wifi:connected")
        if exe == "curl":
            if any(arg.startswith("--socks5-hostname") for arg in argv):
                return (CommandResult(0, self.direct_ip if self.tunnel_ok else "")
                        if self.tunnel_ok else CommandResult(28, "curl: (28) Timeout was reached"))
            if self.direct_ok:
                return CommandResult(0, self.direct_ip)
            return CommandResult(28, "curl: (28) Timeout was reached")
        return CommandResult(127, f"not found: {exe}")


class BypassTestBase(unittest.TestCase):
    def setUp(self) -> None:
        self.env = support.TempEnvironment()
        self.config = self.env.make_config()
        self.system = FakeSystem()
        self.system.state_path = self.config.state_dir / "bypass.json"
        self.transport = support.FakeTransport()
        self.sleeper_calls: list[float] = []

    def tearDown(self) -> None:
        self.env.cleanup()

    def make_service(self, *, transport: support.FakeTransport | None = None) -> BypassService:
        return BypassService(
            config=self.config,
            transport=transport or self.transport,
            runner=self.system,
            sleeper=self.sleeper_calls.append,
            clock=FakeClock(),
        )


class PureHelperTests(unittest.TestCase):
    def test_parse_default_interface(self) -> None:
        output = ("default via 10.46.146.67 dev wlp2s0 proto dhcp metric 600\n"
                  "default via 10.0.0.1 dev enp1s0 metric 700\n")
        self.assertEqual(parse_default_interface(output), "wlp2s0")
        self.assertIsNone(parse_default_interface("10.0.0.0/24 dev wlp2s0 scope link"))
        self.assertIsNone(parse_default_interface(""))

    def test_parse_ip(self) -> None:
        self.assertEqual(parse_ip("178.70.124.51\n"), "178.70.124.51")
        self.assertEqual(parse_ip(" 95.177.109.138 \n\n"), "95.177.109.138")
        self.assertIsNone(parse_ip("curl: (28) Timeout"))
        self.assertIsNone(parse_ip("None"))

    def test_tun_present(self) -> None:
        self.assertTrue(tun_present("singbox_tun UNKNOWN <POINTOPOINT,NOARP,UP>"))
        self.assertTrue(tun_present("tun0 UNKNOWN <POINTOPOINT,NOARP,UP>"))
        self.assertFalse(tun_present("lo UNKNOWN <LOOPBACK,UP>\nwlp2s0 UP 10.0.0.2/24"))


class StateFileTests(BypassTestBase):
    def test_missing_file_means_disabled(self) -> None:
        state = read_state(self.config.state_dir / "bypass.json")
        self.assertFalse(state.enabled)
        self.assertIsNone(state.since)

    def test_write_is_atomic_and_0600(self) -> None:
        path = self.config.state_dir / "bypass.json"
        state = write_state(path, enabled=True, source="ctl", reason="user")

        self.assertTrue(path.exists())
        mode = stat.S_IMODE(path.stat().st_mode)
        self.assertEqual(mode, 0o600)
        raw = json.loads(path.read_text(encoding="utf-8"))
        self.assertEqual(raw["schema"], "v2rayn-liberty/bypass/1")
        self.assertTrue(raw["enabled"])
        self.assertEqual(raw["source"], "ctl")
        self.assertIsNotNone(state.since)
        # временных файлов не осталось
        self.assertEqual([p.name for p in path.parent.glob(".bypass-*")], [])

    def test_disable_keeps_file_and_clears_since(self) -> None:
        path = self.config.state_dir / "bypass.json"
        write_state(path, enabled=True, source="app", reason="user")
        write_state(path, enabled=False, source="app", reason="user")

        state = read_state(path)
        self.assertFalse(state.enabled)
        self.assertIsNone(state.since)
        self.assertTrue(path.exists(), "файл — аудит, при выключении не удаляется")


class AppProbeTests(BypassTestBase):
    def test_no_descriptor(self) -> None:
        probe = probe_app(self.config)
        self.assertFalse(probe.alive)
        self.assertEqual(probe.reason, "no_descriptor")

    def test_stale_pid(self) -> None:
        self.env.write_descriptor(pid=999_999)
        probe = probe_app(self.config)
        self.assertFalse(probe.alive)
        self.assertEqual(probe.reason, "stale_pid")
        self.assertEqual(probe.stale_pid, 999_999)

    def test_pid_reused_is_not_alive(self) -> None:
        # Свой pid жив, но в cmdline нет "v2rayN" → pid переиспользован, приложение мертво.
        self.env.write_descriptor(pid=os.getpid())
        probe = probe_app(self.config)
        self.assertFalse(probe.alive)
        self.assertEqual(probe.reason, "pid_reused")

    def test_alive_app(self) -> None:
        helper = subprocess.Popen(
            [sys.executable, "-c", "import time; time.sleep(30)", "v2rayN"],
        )
        try:
            time.sleep(0.2)
            self.env.write_descriptor(pid=helper.pid)
            probe = probe_app(self.config)
            self.assertTrue(probe.alive)
            self.assertEqual(probe.pid, helper.pid)
        finally:
            helper.kill()
            helper.wait(timeout=5)


class DegradedOnTests(BypassTestBase):
    def test_on_success_writes_state_source_ctl(self) -> None:
        service = self.make_service()
        result = service.on()

        self.assertIsNone(result.warning)
        self.assertEqual(result.data["mode"], "ctl-direct")
        self.assertEqual(result.data["core"]["service_active"], False)
        self.assertEqual(result.data["tun"]["present"], False)
        state = read_state(self.config.state_dir / "bypass.json")
        self.assertTrue(state.enabled)
        self.assertEqual(state.source, "ctl")
        self.assertIn("stop", self.system.verbs())

    def test_on_preflight_denied_changes_nothing(self) -> None:
        self.system.direct_ok = False
        service = self.make_service()
        with self.assertRaises(BypassDirectFailed) as ctx:
            service.on()
        self.assertEqual(ctx.exception.exit_code, 4)
        self.assertEqual(self.system.verbs(), [], "ядро/служба не трогаются, если прямой путь мёртв")
        self.assertFalse((self.config.state_dir / "bypass.json").exists())

    def test_on_stop_failure_rc6(self) -> None:
        self.system.stop_ok = False
        self.system.service_active = True
        # Служба не остановится никогда → ожидание кончится, попытка отката — тоже.
        service = self.make_service()
        with self.assertRaises(BypassStopFailed) as ctx:
            service.on()
        self.assertEqual(ctx.exception.exit_code, 6)

    def test_on_direct_after_stop_failure_is_warning_not_error(self) -> None:
        service = self.make_service()

        def runner(argv: Sequence[str]) -> CommandResult:
            result = self.system(argv)
            if list(argv)[:2] == ["ip", "route"] and list(argv)[2] == "get":
                pass
            return result

        # Прямой путь «умирает» сразу после остановки службы: первый curl (preflight) ok,
        # второй — нет. Реализуем через счётчик вызовов curl.
        calls = {"n": 0}
        original = self.system.__call__

        def counting(argv: Sequence[str]) -> CommandResult:
            if list(argv)[0] == "curl":
                calls["n"] += 1
                if calls["n"] >= 2:
                    return CommandResult(28, "curl: (28) Timeout was reached")
            return original(argv)

        service.runner = counting
        result = service.on()

        self.assertIsNotNone(result.warning)
        state = read_state(self.config.state_dir / "bypass.json")
        self.assertTrue(state.enabled, "bypass остаётся включён (ядро снято — это цель)")

    def test_on_idempotent_when_already_enabled(self) -> None:
        write_state(self.config.state_dir / "bypass.json", enabled=True, source="app", reason="user")
        service = self.make_service()
        result = service.on()

        self.assertIsNone(result.warning)
        self.assertEqual(result.data["changed"], False)
        self.assertNotIn("stop", self.system.verbs())


class DegradedOffTests(BypassTestBase):
    def setUp(self) -> None:
        super().setUp()
        self.system.service_active = False
        self.system.tun = False
        # Порт локального SOCKS нужен health-проверке «через туннель» (§4.2 шаг 3).
        self.transport = support.FakeTransport(status={
            "current_profile": {"id": "profile-a", "remarks": "Узел A"},
            "core": {"running": False},
            "inbounds": [{"protocol": "mixed", "port": 10808}],
        })
        write_state(self.config.state_dir / "bypass.json", enabled=True, source="app", reason="user")

    def test_off_writes_intent_before_start(self) -> None:
        service = self.make_service()
        result = service.off()

        self.assertEqual(result.data["mode"], "ctl-direct")
        self.assertEqual(result.data["core"]["running"], True)
        self.assertIsNotNone(self.system.state_on_start)
        self.assertFalse(self.system.state_on_start["enabled"],
                         "намерение enabled=false пишется ДО старта службы (§5.4)")
        self.assertFalse(read_state(self.config.state_dir / "bypass.json").enabled)

    def test_off_start_failure_restores_bypass_rc6(self) -> None:
        self.system.start_ok = False
        service = self.make_service()
        with self.assertRaises(BypassStartFailed) as ctx:
            service.off()

        self.assertEqual(ctx.exception.exit_code, 6)
        self.assertTrue(read_state(self.config.state_dir / "bypass.json").enabled)

    def test_off_health_failure_rolls_back_rc3(self) -> None:
        self.system.tunnel_ok = False
        service = self.make_service()
        with self.assertRaises(BypassHealthRolledBack) as ctx:
            service.off()

        self.assertEqual(ctx.exception.exit_code, 3)
        self.assertTrue(read_state(self.config.state_dir / "bypass.json").enabled,
                        "после отката bypass снова включён (мёртвый TUN не оставляем)")
        self.assertFalse(self.system.service_active)

    def test_off_rollback_not_confirmed_rc7(self) -> None:
        self.system.tunnel_ok = False
        self.system.stop_ok = False
        service = self.make_service()
        with self.assertRaises(BypassRollbackFailed) as ctx:
            service.off()

        self.assertEqual(ctx.exception.exit_code, 7)
        self.assertIn("start", self.system.verbs())


class AppModeTests(BypassTestBase):
    def test_app_alive_but_endpoint_down_rc5(self) -> None:
        helper = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(30)", "v2rayN"])
        try:
            time.sleep(0.2)
            self.env.write_descriptor(pid=helper.pid)
            transport = support.FakeTransport(failures={"bypass": ControlUnavailable("refused")})
            service = self.make_service(transport=transport)
            with self.assertRaises(BypassUnavailable) as ctx:
                service.on()
            self.assertEqual(ctx.exception.exit_code, 5)
            self.assertEqual(self.system.verbs(), [], "при живом приложении службу не трогаем")
        finally:
            helper.kill()
            helper.wait(timeout=5)

    def test_app_alive_uses_endpoint(self) -> None:
        helper = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(30)", "v2rayN"])
        try:
            time.sleep(0.2)
            self.env.write_descriptor(pid=helper.pid)
            service = self.make_service()
            result = service.on()
            self.assertEqual(result.data["mode"], "app")
            self.assertEqual(self.transport.bypass_args, [{"enabled": True, "reason": "user"}])
            self.assertEqual(self.system.verbs(), [])
        finally:
            helper.kill()
            helper.wait(timeout=5)

    def test_status_offline_does_not_crash(self) -> None:
        self.system.service_active = True
        service = self.make_service()
        payload = service.status()

        self.assertFalse(payload["app_alive"])
        self.assertEqual(payload["mode"], "ctl-direct")
        self.assertTrue(payload["core"]["service_active"])
        self.assertTrue(payload["tun"]["present"])
        self.assertFalse(payload["route"]["direct_default"])

    def test_operations_bypass_dispatch(self) -> None:
        service = self.make_service()
        operations = Operations(self.transport, checker=None, config=self.config,  # type: ignore[arg-type]
                                bypass_service=service)
        result = operations.bypass("status")
        self.assertIn("bypass", result.data)
        self.assertFalse(result.data["bypass"]["enabled"])


class BypassCliTests(unittest.TestCase):
    def setUp(self) -> None:
        self.env = support.TempEnvironment()
        self.config_path = self._write_ctl_toml()

    def tearDown(self) -> None:
        self.env.cleanup()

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

    def _run(self, *args: str, env_extra: dict[str, str] | None = None,
             timeout: int = 60) -> subprocess.CompletedProcess[str]:
        env = self.env.env(**(env_extra or {}))
        return subprocess.run([sys.executable, CLI, *args], capture_output=True, text=True,
                              env=env, timeout=timeout)

    def test_bypass_help_works_offline(self) -> None:
        result = self._run("bypass", "--help")
        self.assertEqual(result.returncode, 0)
        self.assertIn("{on,off,status}", result.stdout)

    def test_bypass_dry_run_on_offline(self) -> None:
        result = self._run("bypass", "on", "--dry-run")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("DRY-RUN bypass on", result.stdout)
        self.assertIn("ничего не изменено", result.stdout)
        self.assertFalse((self.env.state_dir / "bypass.json").exists())

    def test_bypass_status_dry_run_without_app(self) -> None:
        result = self._run("--json", "bypass", "status", "--dry-run")
        self.assertEqual(result.returncode, 0, result.stderr)
        payload = json.loads(result.stdout)
        self.assertTrue(payload["dry_run"])
        self.assertEqual(payload["data"]["mode"], "ctl-direct")

    def test_bypass_status_dry_run_with_live_app(self) -> None:
        """fix(w16-1): status --dry-run показывает живого приложения (plan-форма), без сети."""
        self._start_fake_app()
        result = self._run("--json", "bypass", "status", "--dry-run", "--config", str(self.config_path))
        self.assertEqual(result.returncode, 0, result.stderr)
        data = json.loads(result.stdout)["data"]
        self.assertEqual(data["mode"], "app")
        self.assertTrue(data["app"]["alive"])
        self.assertTrue(str(data["state_file"]).endswith("bypass.json"))
        self.assertTrue(data["steps"])
        self.assertFalse((self.env.state_dir / "bypass.json").exists())

    def test_bypass_bad_action_rc2(self) -> None:
        result = self._run("bypass", "toggle")
        self.assertEqual(result.returncode, 2)

    def _start_fake_app(self, port: int = 59999) -> subprocess.Popen[bytes]:
        helper = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(60)", "v2rayN"])
        time.sleep(0.2)
        self.env.write_descriptor(pid=helper.pid, port=port)
        self.env.write_token()
        self.addCleanup(lambda: (helper.kill(), helper.wait(timeout=5)))
        return helper

    def test_bypass_on_via_endpoint_json_and_warning_rc8(self) -> None:
        server = support.FakeControlServer(support.default_ok_routes())
        self.addCleanup(server.close)
        self._start_fake_app(port=server.port)
        # Эндпоинт вернул «сделано, но прямого интернета нет» → rc=8.
        server.add("POST", "/ctl/v1/bypass", 200, {"ok": True, "data": {
            "bypass": {"enabled": True, "since": "2026-12-11T09:15:00+03:00", "source": "app"},
            "mode": "app", "changed": True,
            "core": {"service_active": False, "running": False},
            "tun": {"present": False},
            "direct": {"ok": False, "exit_ip": None, "dns_ok": False, "tun_present": False},
            "rollback": {"attempted": False, "restored": None},
        }})

        result = self._run("--json", "bypass", "on", "--config", str(self.config_path))

        self.assertEqual(result.returncode, 8, result.stderr)
        payload = json.loads(result.stdout)
        self.assertTrue(payload["ok"])
        self.assertTrue(payload["data"]["bypass"]["enabled"])
        self.assertIn("warning", payload)

    def test_bypass_off_endpoint_health_failure_rc3(self) -> None:
        server = support.FakeControlServer(support.default_ok_routes())
        self.addCleanup(server.close)
        self._start_fake_app(port=server.port)
        server.add("POST", "/ctl/v1/bypass", 503, {
            "ok": False,
            "error": {"code": "bypass_health_failed_rolled_back",
                      "message": "health через туннель не прошёл; выполнен откат в bypass"},
        })

        result = self._run("bypass", "off", "--config", str(self.config_path))

        self.assertEqual(result.returncode, 3, result.stderr)
        self.assertIn("bypass_health_failed_rolled_back", result.stderr)

    def test_bypass_off_endpoint_rollback_failed_rc7(self) -> None:
        server = support.FakeControlServer(support.default_ok_routes())
        self.addCleanup(server.close)
        self._start_fake_app(port=server.port)
        server.add("POST", "/ctl/v1/bypass", 503, {
            "ok": False,
            "error": {"code": "bypass_rollback_failed", "message": "нужно ручное вмешательство"},
        })

        result = self._run("bypass", "off", "--config", str(self.config_path))
        self.assertEqual(result.returncode, 7, result.stderr)


class BypassMcpTests(unittest.TestCase):
    def setUp(self) -> None:
        sys.path.insert(0, str(support.TOOLS_DIR))
        from v2rayn_mcp import server as mcp_server  # noqa: PLC0415 - локальный импорт для sys.path
        self.server = mcp_server

    def test_tools_list_has_eight_tools_including_bypass(self) -> None:
        response = self.server.handle_message({"jsonrpc": "2.0", "id": 1, "method": "tools/list"})
        names = [tool["name"] for tool in response["result"]["tools"]]
        self.assertEqual(len(names), 8, names)
        self.assertIn("v2rayn_bypass", names)

    def test_bypass_tool_requires_action(self) -> None:
        response = self.server.handle_message({
            "jsonrpc": "2.0", "id": 2, "method": "tools/call",
            "params": {"name": "v2rayn_bypass", "arguments": {}},
        })
        self.assertTrue(response["result"]["isError"])
        payload = json.loads(response["result"]["content"][0]["text"])
        self.assertEqual(payload["error"]["code"], "bad_arguments")

    def test_bypass_tool_rejects_unknown_action(self) -> None:
        response = self.server.handle_message({
            "jsonrpc": "2.0", "id": 3, "method": "tools/call",
            "params": {"name": "v2rayn_bypass", "arguments": {"action": "reboot"}},
        })
        self.assertTrue(response["result"]["isError"])

    def test_bypass_tool_proxies_status(self) -> None:
        env = support.TempEnvironment()
        self.addCleanup(env.cleanup)
        server = support.FakeControlServer(support.default_ok_routes())
        self.addCleanup(server.close)
        helper = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(60)", "v2rayN"])
        self.addCleanup(lambda: (helper.kill(), helper.wait(timeout=5)))
        time.sleep(0.2)
        env.write_descriptor(pid=helper.pid, port=server.port)
        env.write_token()

        previous = {key: os.environ.get(key) for key in ("V2RAYN_LIBERTY_STATE_DIR", "HOME")}
        os.environ["V2RAYN_LIBERTY_STATE_DIR"] = str(env.state_dir)
        os.environ["HOME"] = str(env.home)
        try:
            response = self.server.handle_message({
                "jsonrpc": "2.0", "id": 4, "method": "tools/call",
                "params": {"name": "v2rayn_bypass", "arguments": {"action": "on"}},
            })
        finally:
            for key, value in previous.items():
                if value is None:
                    os.environ.pop(key, None)
                else:
                    os.environ[key] = value

        payload = json.loads(response["result"]["content"][0]["text"])
        self.assertTrue(payload["ok"], payload)
        self.assertEqual(payload["operation"], "bypass on")
        self.assertTrue(payload["data"]["bypass"]["enabled"])
        self.assertIn(("POST", "/ctl/v1/bypass"), server.methods_paths())


if __name__ == "__main__":
    unittest.main()
