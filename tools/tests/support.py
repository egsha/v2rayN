"""Общие фикстуры тестов control layer: фейковый транспорт, фейковый probe, пути.

Тесты — только stdlib (unittest). ``support`` импортируется как top-level модуль,
потому что ``unittest discover -s tools/tests`` кладёт этот каталог в ``sys.path``.
"""

from __future__ import annotations

import json
import os
import sys
import tempfile
import threading
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any, Mapping

TOOLS_DIR = Path(__file__).resolve().parents[1]
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

from v2rayn_ctl.config import CtlConfig  # noqa: E402
from v2rayn_ctl.health import ProbeResult  # noqa: E402
from v2rayn_ctl.transport import ControlTransport  # noqa: E402

REPO_ROOT = TOOLS_DIR.parent
CLI_PATH = TOOLS_DIR / "v2rayn-ctl"
MCP_PATH = TOOLS_DIR / "v2rayn_mcp" / "server.py"


class TempEnvironment:
    """Временный HOME/state/config для одного теста."""

    def __init__(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="v2rayn-ctl-test-")
        self.root = Path(self._tmp.name)
        self.home = self.root / "home"
        self.home.mkdir()
        self.state_dir = self.root / "state"
        self.state_dir.mkdir()
        self.config_dir = self.root / "config"
        self.config_dir.mkdir()
        self.config_path = self.config_dir / "ctl.toml"

    def cleanup(self) -> None:
        self._tmp.cleanup()

    def env(self, **extra: str) -> dict[str, str]:
        env = {
            "HOME": str(self.home),
            "XDG_CONFIG_HOME": str(self.config_dir),
            "XDG_STATE_HOME": str(self.root / "xdg-state"),
            "PATH": os.environ.get("PATH", "/usr/bin:/bin"),
            "PYTHONPATH": str(TOOLS_DIR),
            "LANG": "C.UTF-8",
            # Дочерний python не должен писать __pycache__ в дерево дистрибутива:
            # smoke.sh в dist-режиме проверяет дерево на «лишние файлы вне SHA256SUMS»
            # (правило A-10), и любой .pyc там = FAIL (W16-6).
            "PYTHONDONTWRITEBYTECODE": "1",
        }
        env.update(extra)
        return env

    def make_config(self, **overrides: Any) -> CtlConfig:
        values: dict[str, Any] = {
            "path": self.config_path,
            "source": "test",
            "state_dir": self.state_dir,
            "descriptor": self.state_dir / "control.json",
            "token_file": self.state_dir / "ctl.token",
            "clash_api_descriptor": self.state_dir / "clash-api.json",
            "health_url": "https://probe.invalid/health",
            "health_timeout_s": 1.0,
            "request_timeout_s": 1.0,
            "test_timeout_s": 30,
            "snapshot_keep": 5,
        }
        values.update(overrides)
        return CtlConfig(**values)

    def write_config_toml(self, body: str) -> Path:
        self.config_path.write_text(body, encoding="utf-8")
        return self.config_path

    def write_descriptor(self, pid: int | None = None, port: int = 59999) -> Path:
        pid = pid if pid is not None else os.getpid()
        descriptor = {
            "pid": pid,
            "port": port,
            "proto": "http",
            "host": "127.0.0.1",
            "token_file": str(self.state_dir / "ctl.token"),
            "started_at": "2026-12-06T00:00:00+03:00",
        }
        path = self.state_dir / "control.json"
        path.write_text(json.dumps(descriptor), encoding="utf-8")
        return path

    def write_token(self, token: str = "test-token-0123456789abcdef", mode: int = 0o600) -> Path:
        path = self.state_dir / "ctl.token"
        path.write_text(token + "\n", encoding="utf-8")
        os.chmod(path, mode)
        return path

    def write_clash_descriptor(
        self,
        *,
        port: int = 10813,
        secret: str | None = "test-secret-0123456789abcdef0123456789abcdef",
        pid: int | None = None,
        host: str = "127.0.0.1",
        mode: int = 0o600,
        started_at: str = "2026-12-07T00:00:00+03:00",
        schema: str | None = "v2rayn-liberty/clash-api/1",
        raw: str | None = None,
    ) -> Path:
        """Дескриптор Clash API так, как его пишет приложение (G-13)."""
        path = self.state_dir / "clash-api.json"
        if raw is not None:
            path.write_text(raw, encoding="utf-8")
            os.chmod(path, mode)
            return path
        payload = {
            "host": host,
            "port": port,
            "secret": secret,
            "pid": os.getpid() if pid is None else pid,
            "started_at": started_at,
            "source": "AppManager.StatePort2",
        }
        if schema is not None:
            payload["schema"] = schema
        path.write_text(json.dumps(payload), encoding="utf-8")
        os.chmod(path, mode)
        return path


class FakeProbe:
    """Внешний probe с заранее заданной последовательностью результатов."""

    def __init__(self, results: list[bool | ProbeResult]) -> None:
        self._results = list(results)
        self.calls = 0

    def probe(self) -> ProbeResult:
        self.calls += 1
        item = self._results[0]
        if len(self._results) > 1:
            self._results.pop(0)
        if isinstance(item, ProbeResult):
            return item
        return ProbeResult(
            ok=bool(item),
            url="https://probe.invalid/health",
            status=200 if item else None,
            error=None if item else "connection refused (fake)",
            elapsed_ms=3,
        )


class FakeTransport(ControlTransport):
    """Управляемый транспорт: записывает вызовы и умеет падать по требованию."""

    def __init__(
        self,
        *,
        status: Mapping[str, Any] | None = None,
        servers: Mapping[str, Any] | None = None,
        snapshot: Mapping[str, Any] | None = None,
        health: Mapping[str, Any] | None = None,
        select_result: Mapping[str, Any] | None = None,
        routing_result: Mapping[str, Any] | None = None,
        restore_result: Mapping[str, Any] | None = None,
        test_result: Mapping[str, Any] | None = None,
        bypass_result: Mapping[str, Any] | None = None,
        bypass_status: Mapping[str, Any] | None = None,
        failures: Mapping[str, Exception] | None = None,
    ) -> None:
        self.calls: list[str] = []
        self.select_args: list[str] = []
        self.restore_args: list[Mapping[str, Any]] = []
        self.test_args: list[dict[str, Any]] = []
        self.bypass_args: list[dict[str, Any]] = []
        self._status = dict(status or {
            "current_profile": {"id": "profile-a", "remarks": "Узел A"},
            "clash_api": {"available": False, "reachable": False, "host": "127.0.0.1", "port": 0},
            "core": {"running": True},
        })
        self._servers = dict(servers or {"servers": []})
        self._snapshot = dict(snapshot or {
            "default_profile_id": "profile-a",
            "manual_select_id": None,
            "routing_id": "routing-auto",
            "profile_remarks": "Узел A",
        })
        self._health = dict(health or {
            "app_alive": True,
            "core_running": True,
            "service_active": True,
            "proxy_listening": False,
            "clash_api_reachable": False,
        })
        self._select_result = dict(select_result or {
            "applied": "restarted", "changed": True, "downtime_ms": 321,
            "core_running": True,
        })
        self._routing_result = dict(routing_result or {
            "applied": "restarted", "changed": True, "downtime_ms": 250, "routing_id": "routing-auto",
        })
        self._restore_result = dict(restore_result or {"restored": True, "changed": True})
        self._test_result = dict(test_result or {
            "kind": "ping", "duration_ms": 10, "timed_out": False,
            "results": [{"id": "profile-a", "state": "ok", "delay_ms": 42}],
        })
        self._bypass_result = dict(bypass_result or {
            "bypass": {"enabled": True, "since": "2026-12-11T09:15:00+03:00", "source": "app",
                       "reason": "user"},
            "mode": "app",
            "changed": True,
            "core": {"service_active": False, "running": False},
            "tun": {"present": False},
            "direct": {"ok": True, "exit_ip": "178.70.1.1", "dns_ok": True, "tun_present": False},
            "downtime_ms": 812,
            "rollback": {"attempted": False, "restored": None},
        })
        self._bypass_status = dict(bypass_status or {
            "bypass": {"enabled": False, "since": None, "source": "app"},
            "app_alive": True,
            "core": {"service_active": True, "running": True, "app_core_type": None},
            "tun": {"present": True},
            "route": {"direct_default": False},
            "direct": None,
        })
        self._failures = dict(failures or {})

    def _fail(self, name: str) -> None:
        error = self._failures.get(name)
        if error is not None:
            raise error

    def status(self) -> dict[str, Any]:
        self.calls.append("status")
        self._fail("status")
        return dict(self._status)

    def servers(self, subid: str | None = None, filter: str | None = None) -> dict[str, Any]:
        self.calls.append("servers")
        self._fail("servers")
        return dict(self._servers)

    def health(self) -> dict[str, Any]:
        self.calls.append("health")
        self._fail("health")
        return dict(self._health)

    def snapshot(self) -> dict[str, Any]:
        self.calls.append("snapshot")
        self._fail("snapshot")
        return dict(self._snapshot)

    def select(self, profile_id: str) -> dict[str, Any]:
        self.calls.append("select")
        self.select_args.append(profile_id)
        self._fail("select")
        return dict(self._select_result)

    def routing(self, profile: str) -> dict[str, Any]:
        self.calls.append("routing")
        self._fail("routing")
        return dict(self._routing_result)

    def restore(self, snapshot: Mapping[str, Any]) -> dict[str, Any]:
        self.calls.append("restore")
        self.restore_args.append(dict(snapshot))
        self._fail("restore")
        return dict(self._restore_result)

    def test(self, ids: list[str] | None = None, kind: str = "mixed",
             wait_seconds: int | None = None) -> dict[str, Any]:
        self.calls.append("test")
        self.test_args.append({"ids": ids, "kind": kind, "wait_seconds": wait_seconds})
        self._fail("test")
        return dict(self._test_result)

    def bypass(self, *, enabled: bool, reason: str = "user") -> dict[str, Any]:
        self.calls.append("bypass")
        self.bypass_args.append({"enabled": enabled, "reason": reason})
        self._fail("bypass")
        return dict(self._bypass_result)

    def bypass_status(self) -> dict[str, Any]:
        self.calls.append("bypass_status")
        self._fail("bypass_status")
        return dict(self._bypass_status)


class FakeClashClient:
    """Мини-подделка ClashApiClient: запоминает PUT и отдаёт заданные proxies/now."""

    def __init__(self, proxies: Mapping[str, Any], switches: bool = True) -> None:
        self._proxies = {name: dict(info) for name, info in proxies.items()}
        self._switches = switches
        self.select_calls: list[tuple[str, str]] = []

    def proxies(self) -> dict[str, dict[str, Any]]:
        return {name: dict(info) for name, info in self._proxies.items()}

    def proxy(self, name: str) -> dict[str, Any]:
        return dict(self._proxies.get(name, {}))

    def select(self, group: str, name: str) -> tuple[int, Any]:
        self.select_calls.append((group, name))
        if self._switches:
            self._proxies[group]["now"] = name
            return 204, {}
        return 404, {"message": "selector not found"}


# --- fake control endpoint -------------------------------------------------

FAKE_TOKEN = "test-token-0123456789abcdef"


class _FakeControlHandler(BaseHTTPRequestHandler):
    token = FAKE_TOKEN
    routes: dict[tuple[str, str], tuple[int, dict[str, Any]]] = {}
    seen_requests: list[dict[str, Any]] = []

    def log_message(self, format: str, *args: Any) -> None:  # noqa: A002 - подпись stdlib
        return

    def _handle(self) -> None:
        length = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(length) if length else b""
        path = self.path.split("?", 1)[0]
        type(self).seen_requests.append({
            "method": self.command,
            "path": self.path,
            "authorization": self.headers.get("Authorization"),
            "body": body,
        })
        if self.headers.get("Authorization") != f"Bearer {self.token}":
            self._send(401, {"ok": False, "error": {"code": "unauthorized", "message": "bad token"}})
            return
        route = self.routes.get((self.command, path))
        if route is None:
            self._send(404, {"ok": False, "error": {"code": "not_found", "message": "no route"}})
            return
        status, payload = route
        self._send(status, payload)

    def _send(self, status: int, payload: dict[str, Any]) -> None:
        data = json.dumps(payload).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    do_GET = _handle
    do_POST = _handle


class FakeControlServer:
    """Loopback HTTP-сервер, повторяющий контракт ctl/v1 (для CLI/MCP-интеграции)."""

    def __init__(self, routes: Mapping[tuple[str, str], tuple[int, dict[str, Any]]] | None = None,
                 token: str = FAKE_TOKEN) -> None:
        self._routes = dict(routes or {})
        handler = type("_Handler", (_FakeControlHandler,),
                       {"routes": self._routes, "seen_requests": [], "token": token})
        self._httpd = ThreadingHTTPServer(("127.0.0.1", 0), handler)
        self._handler = handler
        self._thread = threading.Thread(target=self._httpd.serve_forever, daemon=True)
        self._thread.start()

    @property
    def port(self) -> int:
        return int(self._httpd.server_address[1])

    @property
    def requests(self) -> list[dict[str, Any]]:
        return self._handler.seen_requests

    def methods_paths(self) -> list[tuple[str, str]]:
        return [(request["method"], request["path"].split("?")[0]) for request in self.requests]

    def add(self, method: str, path: str, status: int, payload: dict[str, Any]) -> None:
        self._routes[(method.upper(), path)] = (status, payload)

    def close(self) -> None:
        self._httpd.shutdown()
        self._httpd.server_close()
        self._thread.join(timeout=2)


def default_ok_routes() -> dict[tuple[str, str], tuple[int, dict[str, Any]]]:
    """Минимальный набор ответов «приложение живо» для интеграционных тестов."""
    health = {
        "app_alive": True,
        "core_running": True,
        "service_active": True,
        "proxy_listening": True,
        "clash_api_reachable": False,
        "checked_at": "2026-12-06T00:00:00Z",
    }
    return {
        ("GET", "/ctl/v1/status"): (200, {"ok": True, "data": {
            "app": {"pid": 1, "version": "test"},
            "core": {"running": True, "service_active": True},
            "tun": {"enabled": False, "capable": True, "blocked_reason": None},
            "current_profile": {"id": "profile-a", "remarks": "Узел A"},
            "routing": {"id": "routing-auto", "remarks": "Liberty Auto"},
            "clash_api": {"available": False, "reachable": False, "host": "127.0.0.1", "port": 0},
        }}),
        ("GET", "/ctl/v1/servers"): (200, {"ok": True, "data": {
            "count": 1,
            "servers": [{"id": "profile-a", "remarks": "Узел A", "is_current": True}],
        }}),
        ("GET", "/ctl/v1/health"): (200, {"ok": True, "data": health}),
        ("GET", "/ctl/v1/snapshot"): (200, {"ok": True, "data": {
            "default_profile_id": "profile-a",
            "manual_select_id": None,
            "routing_id": "routing-auto",
            "tun_enabled": False,
        }}),
        ("POST", "/ctl/v1/select"): (200, {"ok": True, "data": {
            "applied": "restarted", "changed": True, "downtime_ms": 555, "core_running": True,
        }}),
        ("POST", "/ctl/v1/routing"): (200, {"ok": True, "data": {
            "applied": "restarted", "changed": True, "downtime_ms": 400, "routing_id": "routing-auto",
        }}),
        ("POST", "/ctl/v1/restore"): (200, {"ok": True, "data": {"restored": True, "changed": True}}),
        ("GET", "/ctl/v1/bypass"): (200, {"ok": True, "data": {
            "bypass": {"enabled": False, "since": None, "source": "app"},
            "app_alive": True,
            "core": {"service_active": True, "running": True, "app_core_type": None},
            "tun": {"present": True},
            "route": {"direct_default": False},
            "direct": None,
        }}),
        ("POST", "/ctl/v1/bypass"): (200, {"ok": True, "data": {
            "bypass": {"enabled": True, "since": "2026-12-11T09:15:00+03:00", "source": "app",
                       "reason": "user"},
            "mode": "app",
            "changed": True,
            "core": {"service_active": False, "running": False},
            "tun": {"present": False},
            "direct": {"ok": True, "exit_ip": "178.70.1.1", "elapsed_ms": 240, "dns_ok": True,
                       "tun_present": False},
            "downtime_ms": 812,
            "rollback": {"attempted": False, "restored": None},
        }}),
    }


# --- fake Clash API (ядро) -------------------------------------------------


class _FakeClashHandler(BaseHTTPRequestHandler):
    """Отвечает как Clash API ядра: 200 только при ``Authorization: Bearer <secret>``."""

    secret: str | None = None
    proxies: dict[str, Any] = {}
    seen_requests: list[dict[str, Any]] = []

    def log_message(self, format: str, *args: Any) -> None:  # noqa: A002 - подпись stdlib
        return

    def _handle(self) -> None:
        length = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(length) if length else b""
        path = self.path.split("?", 1)[0]
        type(self).seen_requests.append({
            "method": self.command,
            "path": path,
            "authorization": self.headers.get("Authorization"),
            "body": body,
        })
        if self.secret and self.headers.get("Authorization") != f"Bearer {self.secret}":
            self._send(401, {"message": "unauthorized"})
            return
        if self.command == "GET" and path == "/proxies":
            self._send(200, {"proxies": type(self).proxies})
            return
        if self.command == "GET" and path.startswith("/proxies/"):
            name = urllib.parse.unquote(path[len("/proxies/"):])
            item = type(self).proxies.get(name)
            if item is None:
                self._send(404, {"message": "not found"})
            else:
                self._send(200, item)
            return
        if self.command == "PUT" and path.startswith("/proxies/"):
            group = urllib.parse.unquote(path[len("/proxies/"):])
            try:
                wanted = json.loads(body or b"{}").get("name")
            except (UnicodeDecodeError, json.JSONDecodeError):
                wanted = None
            item = type(self).proxies.get(group)
            if item is None or not wanted:
                self._send(404, {"message": "not found"})
            elif wanted not in (item.get("all") or []):
                self._send(400, {"message": "not a member"})
            else:
                item["now"] = wanted
                self._send(204, {})
            return
        self._send(404, {"message": "not found"})

    def _send(self, status: int, payload: dict[str, Any]) -> None:
        data = json.dumps(payload).encode("utf-8") if payload else b""
        self.send_response(status)
        if data:
            self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        if data:
            self.wfile.write(data)

    do_GET = _handle
    do_PUT = _handle
    do_DELETE = _handle


class FakeClashApiServer:
    """Loopback HTTP-сервер, повторяющий контракт Clash API (секрет + /proxies)."""

    def __init__(self, *, secret: str | None = None,
                 proxies: Mapping[str, Any] | None = None) -> None:
        handler = type("_Handler", (_FakeClashHandler,), {
            "secret": secret,
            "proxies": dict(proxies or {
                "proxy": {"type": "Selector", "now": "Узел A", "all": ["Узел A", "Узел B"]},
            }),
            "seen_requests": [],
        })
        self._httpd = ThreadingHTTPServer(("127.0.0.1", 0), handler)
        self._handler = handler
        self._thread = threading.Thread(target=self._httpd.serve_forever, daemon=True)
        self._thread.start()

    @property
    def port(self) -> int:
        return int(self._httpd.server_address[1])

    @property
    def requests(self) -> list[dict[str, Any]]:
        return self._handler.seen_requests

    def close(self) -> None:
        self._httpd.shutdown()
        self._httpd.server_close()
        self._thread.join(timeout=2)
