"""Тесты обёртки snapshot → apply → health-check → auto-rollback на фейковом транспорте.

Это главные тесты карточки: они доказывают, что health-fail вызывает откат и ненулевой код,
а preflight-отказ не трогает состояние.
"""

from __future__ import annotations

import json
import unittest
from typing import Any

import support

from v2rayn_ctl.errors import (
    ApplyFailed,
    ControlUnavailable,
    HealthRolledBack,
    PreflightBlocked,
    RollbackFailed,
)
from v2rayn_ctl.health import HealthChecker
from v2rayn_ctl.operations import Operations, SnapshotStore


class OperationTests(unittest.TestCase):
    def setUp(self) -> None:
        self.env = support.TempEnvironment()

    def tearDown(self) -> None:
        self.env.cleanup()

    def _operations(self, transport: support.FakeTransport, probe: Any, *,
                    clash_factory: Any = None) -> Operations:
        config = self.env.make_config()
        checker = HealthChecker(transport, probe)
        return Operations(transport, checker, config, clash_factory=clash_factory)

    # --- select: рестарт ядра -------------------------------------------

    def test_select_success_restarts_and_reports_downtime(self) -> None:
        transport = support.FakeTransport()
        probe = support.FakeProbe([True, True])
        operations = self._operations(transport, probe)

        outcome = operations.select("profile-b")

        self.assertTrue(outcome.ok)
        self.assertEqual(outcome.applied, "restarted")
        self.assertTrue(outcome.changed)
        self.assertEqual(outcome.data["downtime_ms"], 321)
        self.assertEqual(transport.select_args, ["profile-b"])
        self.assertEqual(transport.calls[:2], ["status", "snapshot"])
        self.assertLess(transport.calls.index("health"), transport.calls.index("select"))
        self.assertEqual(probe.calls, 2, "ровно 2 внешних запроса: baseline + после apply")
        snapshots = list((self.env.state_dir / "snapshots").glob("*.json"))
        self.assertEqual(len(snapshots), 1)
        stored = json.loads(snapshots[0].read_text(encoding="utf-8"))
        self.assertEqual(stored["default_profile_id"], "profile-a")

    def test_select_same_profile_is_noop(self) -> None:
        transport = support.FakeTransport()
        probe = support.FakeProbe([True])
        operations = self._operations(transport, probe)

        outcome = operations.select("profile-a")

        self.assertTrue(outcome.ok)
        self.assertEqual(outcome.applied, "noop")
        self.assertFalse(outcome.changed)
        self.assertNotIn("select", transport.calls)
        self.assertNotIn("snapshot", transport.calls)
        self.assertEqual(probe.calls, 0)

    def test_select_health_failure_rolls_back_and_returns_code_3(self) -> None:
        transport = support.FakeTransport()
        probe = support.FakeProbe([True, False])
        operations = self._operations(transport, probe)

        with self.assertRaises(HealthRolledBack) as caught:
            operations.select("profile-b")

        error = caught.exception
        self.assertEqual(error.exit_code, 3)
        self.assertEqual(transport.restore_args, [transport.snapshot()])
        self.assertTrue(error.details["rollback"]["restored"])
        self.assertFalse(error.details["health"]["ok"])
        self.assertIn("health-check", error.message)

    def test_select_rollback_failure_returns_code_7(self) -> None:
        transport = support.FakeTransport(failures={"restore": ControlUnavailable("restore down")})
        probe = support.FakeProbe([True, False])
        operations = self._operations(transport, probe)

        with self.assertRaises(RollbackFailed) as caught:
            operations.select("profile-b")

        self.assertEqual(caught.exception.exit_code, 7)
        self.assertFalse(caught.exception.details["rollback"]["restored"])

    def test_select_apply_failure_rolls_back(self) -> None:
        transport = support.FakeTransport(
            failures={"select": ApplyFailed("ядро не поднялось", code="core_reload_failed")}
        )
        probe = support.FakeProbe([True])
        operations = self._operations(transport, probe)

        with self.assertRaises(ApplyFailed) as caught:
            operations.select("profile-b")

        self.assertEqual(caught.exception.exit_code, 6)
        self.assertEqual(caught.exception.code, "apply_failed_rolled_back")
        self.assertTrue(caught.exception.details["rollback"]["restored"])
        self.assertEqual(transport.restore_args, [transport.snapshot()])

    def test_select_preflight_refusal_does_not_touch_state(self) -> None:
        transport = support.FakeTransport(
            failures={"select": PreflightBlocked("TUN + Xray", code="tun_core_not_singbox")}
        )
        probe = support.FakeProbe([True])
        operations = self._operations(transport, probe)

        with self.assertRaises(PreflightBlocked) as caught:
            operations.select("profile-xray")

        self.assertEqual(caught.exception.exit_code, 4)
        self.assertEqual(caught.exception.code, "tun_core_not_singbox")
        self.assertNotIn("restore", transport.calls, "preflight ничего не меняет — откат не нужен")

    def test_baseline_failure_is_diagnostic_not_blocking(self) -> None:
        transport = support.FakeTransport()
        probe = support.FakeProbe([False, True])
        operations = self._operations(transport, probe)

        outcome = operations.select("profile-b")

        self.assertTrue(outcome.ok)
        self.assertEqual(probe.calls, 2)

    # --- select/routing при включённом bypass (deferred_bypass) ----------

    def test_select_deferred_bypass_is_success_without_core(self) -> None:
        """W16 §6/§11: при bypass конфиг применяется «в план» — успех без core_running (W16-2 fix)."""
        transport = support.FakeTransport(
            select_result={"applied": "deferred_bypass", "changed": True, "downtime_ms": 0,
                           "core_running": False},
            health={"app_alive": True, "core_running": False, "service_active": False,
                    "proxy_listening": False, "clash_api_reachable": False},
        )
        probe = support.FakeProbe([True, True])
        operations = self._operations(transport, probe)

        outcome = operations.select("profile-b")

        self.assertTrue(outcome.ok, "deferred_bypass — это успех, а не health-провал")
        self.assertEqual(outcome.applied, "deferred_bypass")
        self.assertTrue(outcome.changed)
        self.assertNotIn("restore", transport.calls,
                         "deferred: откатывать нечего — ядро намеренно не поднималось")
        self.assertIn("deferred_bypass", outcome.message or "")
        self.assertEqual(probe.calls, 2, "baseline + проверка после apply")

    def test_select_deferred_bypass_external_failure_still_applied(self) -> None:
        """Прямая связь не подтвердилась — конфиг всё равно применён «в план», причина в message."""
        transport = support.FakeTransport(
            select_result={"applied": "deferred_bypass", "changed": True, "downtime_ms": 0},
            health={"app_alive": True, "core_running": False, "service_active": False,
                    "proxy_listening": False, "clash_api_reachable": False},
        )
        probe = support.FakeProbe([True, False])
        operations = self._operations(transport, probe)

        outcome = operations.select("profile-b")

        self.assertTrue(outcome.ok)
        self.assertEqual(outcome.applied, "deferred_bypass")
        self.assertNotIn("restore", transport.calls)
        self.assertIn("связь наружу", outcome.message or "")
        health = outcome.health
        assert health is not None  # для типизации; в проде health заполняется всегда
        self.assertFalse(health.ok)

    def test_select_deferred_bypass_dead_app_rolls_back(self) -> None:
        """Приложение перестало отвечать — deferred не считается успехом, идёт штатный откат."""
        transport = support.FakeTransport(
            select_result={"applied": "deferred_bypass", "changed": True, "downtime_ms": 0},
            health={"app_alive": False, "core_running": False, "service_active": False,
                    "proxy_listening": False, "clash_api_reachable": False},
        )
        probe = support.FakeProbe([True])
        operations = self._operations(transport, probe)

        with self.assertRaises(HealthRolledBack) as caught:
            operations.select("profile-b")

        self.assertEqual(caught.exception.exit_code, 3)
        self.assertEqual(transport.restore_args, [transport.snapshot()])

    # --- routing --------------------------------------------------------

    def test_routing_success(self) -> None:
        transport = support.FakeTransport()
        probe = support.FakeProbe([True, True])
        operations = self._operations(transport, probe)

        outcome = operations.routing("Liberty Auto")

        self.assertTrue(outcome.ok)
        self.assertEqual(outcome.applied, "restarted")
        self.assertEqual(transport.calls[:3], ["snapshot", "health", "routing"])

    def test_routing_health_failure_rolls_back(self) -> None:
        transport = support.FakeTransport()
        probe = support.FakeProbe([True, False])
        operations = self._operations(transport, probe)

        with self.assertRaises(HealthRolledBack) as caught:
            operations.routing("Liberty Auto")

        self.assertEqual(caught.exception.exit_code, 3)
        self.assertEqual(len(transport.restore_args), 1)

    # --- hot-switch (условный, F-1) -------------------------------------

    def _hot_status(self) -> dict:
        return {
            "current_profile": {"id": "profile-a", "remarks": "Node A"},
            "clash_api": {"available": True, "reachable": True, "host": "127.0.0.1", "port": 10811},
            "core": {"running": True},
        }

    def _hot_servers(self) -> dict:
        return {
            "servers": [
                {"id": "profile-a", "remarks": "Node A"},
                {"id": "profile-b", "remarks": "Node B"},
            ]
        }

    def test_hot_switch_success_reports_hot_switched(self) -> None:
        transport = support.FakeTransport(status=self._hot_status(), servers=self._hot_servers())
        clash = support.FakeClashClient(
            {"proxy": {"type": "Selector", "all": ["Node A", "Node B"], "now": "Node A"}}
        )
        probe = support.FakeProbe([True, True])
        operations = self._operations(transport, probe, clash_factory=lambda _info: clash)

        outcome = operations.select("profile-b")

        self.assertEqual(outcome.applied, "hot-switched")
        self.assertTrue(outcome.data["hot_switch"]["ok"])
        self.assertEqual(clash.select_calls, [("proxy", "Node B")])
        self.assertEqual(transport.select_args, [], "конфиг не менялся — рестарта нет")

    def test_unverified_hot_switch_falls_back_to_restart(self) -> None:
        transport = support.FakeTransport(status=self._hot_status(), servers=self._hot_servers())
        clash = support.FakeClashClient(
            {"proxy": {"type": "Selector", "all": ["Node A", "Node B"], "now": "Node A"}},
            switches=False,
        )
        probe = support.FakeProbe([True, True])
        operations = self._operations(transport, probe, clash_factory=lambda _info: clash)

        outcome = operations.select("profile-b")

        self.assertEqual(outcome.applied, "restarted", "неподтверждённый hot-switch не репортится как успех")
        self.assertFalse(outcome.data["hot_switch"]["ok"])
        self.assertEqual(transport.select_args, ["profile-b"])

    def test_hot_switch_health_failure_restores_selector(self) -> None:
        transport = support.FakeTransport(status=self._hot_status(), servers=self._hot_servers())
        clash = support.FakeClashClient(
            {"proxy": {"type": "Selector", "all": ["Node A", "Node B"], "now": "Node A"}}
        )
        probe = support.FakeProbe([True, False])
        operations = self._operations(transport, probe, clash_factory=lambda _info: clash)

        with self.assertRaises(HealthRolledBack) as caught:
            operations.select("profile-b")

        self.assertEqual(clash.select_calls, [("proxy", "Node B"), ("proxy", "Node A")])
        self.assertTrue(caught.exception.details["rollback"]["restored"])
        self.assertEqual(transport.select_args, [])

    # --- дескриптор Clash API (G-13) ------------------------------------

    def test_hot_switch_takes_address_and_secret_from_descriptor(self) -> None:
        """Реальный клиент: адрес/секрет — из clash-api.json, а не из status (там другой порт)."""
        env = support.TempEnvironment()
        server = support.FakeClashApiServer(
            secret="S" * 43,
            proxies={"proxy": {"type": "Selector", "all": ["Node A", "Node B"], "now": "Node A"}},
        )
        try:
            config = env.make_config()
            # status врёт про порт: клиент обязан взять актуальный адрес из дескриптора.
            env.write_clash_descriptor(port=server.port, secret="S" * 43)
            transport = support.FakeTransport(status=self._hot_status(), servers=self._hot_servers())
            probe = support.FakeProbe([True, True])
            operations = Operations(transport, HealthChecker(transport, probe), config)

            outcome = operations.select("profile-b")

            self.assertEqual(outcome.applied, "hot-switched")
            self.assertEqual(transport.select_args, [], "рестарт не нужен: hot-switch подтверждён")
            self.assertEqual(server.requests[0]["authorization"], "Bearer " + "S" * 43)
        finally:
            server.close()
            env.cleanup()

    def test_wrong_secret_falls_back_to_restart_and_names_the_reason(self) -> None:
        env = support.TempEnvironment()
        server = support.FakeClashApiServer(
            secret="S" * 43,
            proxies={"proxy": {"type": "Selector", "all": ["Node A", "Node B"], "now": "Node A"}},
        )
        try:
            config = env.make_config()
            env.write_clash_descriptor(port=server.port, secret="T" * 43)  # устаревший секрет
            transport = support.FakeTransport(status=self._hot_status(), servers=self._hot_servers())
            probe = support.FakeProbe([True, True])
            operations = Operations(transport, HealthChecker(transport, probe), config)

            outcome = operations.select("profile-b")

            # Hot-switch невозможен, но select обязан довести дело до конца рестартом —
            # и назвать причину, а не тихо проглотить 401.
            self.assertEqual(outcome.applied, "restarted")
            self.assertEqual(transport.select_args, ["profile-b"])
            self.assertTrue(outcome.data["hot_switch"]["reason"].startswith("clash_unauthorized"))
            self.assertIn("секрет", outcome.message or "")
        finally:
            server.close()
            env.cleanup()

    # --- test / health --------------------------------------------------

    def test_test_operation_passes_arguments(self) -> None:
        transport = support.FakeTransport()
        probe = support.FakeProbe([True])
        operations = self._operations(transport, probe)

        data = operations.test(ids=["profile-a"], kind="ping", wait_seconds=10)

        self.assertEqual(data["kind"], "ping")
        self.assertEqual(transport.test_args, [
            {"ids": ["profile-a"], "kind": "ping", "wait_seconds": 10},
        ])

    def test_health_ok(self) -> None:
        transport = support.FakeTransport()
        probe = support.FakeProbe([True])
        operations = self._operations(transport, probe)

        report = operations.health()

        self.assertTrue(report.ok)
        self.assertEqual(probe.calls, 1)

    def test_health_without_connection_is_not_ok(self) -> None:
        transport = support.FakeTransport()
        probe = support.FakeProbe([False])
        operations = self._operations(transport, probe)

        report = operations.health()

        self.assertFalse(report.ok)
        self.assertIn("нет связи", report.reason or "")

    def test_health_skips_external_probe_when_core_is_down(self) -> None:
        transport = support.FakeTransport(
            health={"app_alive": True, "core_running": False, "service_active": False,
                    "proxy_listening": False, "clash_api_reachable": False}
        )
        probe = support.FakeProbe([True])
        operations = self._operations(transport, probe)

        report = operations.health()

        self.assertFalse(report.ok)
        self.assertIsNone(report.external)
        self.assertEqual(probe.calls, 0, "при мёртвом ядре внешний запрос только тратит лимит")


class SnapshotStoreTests(unittest.TestCase):
    def setUp(self) -> None:
        self.env = support.TempEnvironment()

    def tearDown(self) -> None:
        self.env.cleanup()

    def test_store_prunes_to_keep(self) -> None:
        store = SnapshotStore(self.env.state_dir / "snapshots", keep=2)
        for operation in ("op1", "op2", "op3"):
            store.save(operation, {"marker": operation})

        files = list((self.env.state_dir / "snapshots").glob("*.json"))
        self.assertEqual(len(files), 2)

    def test_store_disabled_when_keep_zero(self) -> None:
        store = SnapshotStore(self.env.state_dir / "snapshots", keep=0)

        path = store.save("op", {"marker": 1})

        self.assertIsNone(path)
        self.assertFalse((self.env.state_dir / "snapshots").exists())


if __name__ == "__main__":
    unittest.main()
