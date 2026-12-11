"""Bypass (W16): «весь VPN-трафик выключен» — состояние, операции и деградированный режим.

Контракт — ``docs/W16-CONTRACT.md`` §3–§5.4. Ключевые правила:

* состояние — ``~/.local/state/v2rayN-Liberty/bypass.json`` (каталог ``0700``, файл ``0600``,
  запись атомарная). Пока приложение живо, файл пишет **только оно** (штатный режим идёт через
  control-эндпоинт). CLI пишет файл лишь в деградированном режиме, когда приложения нет;
* приложение живо, а эндпоинт не отвечает → rc=5, ничего не делать (watchdog может вернуть ядро);
* pid из ``control.json`` переиспользован (в ``/proc/<pid>/cmdline`` нет ``v2rayN``) → приложение
  считается мёртвым, а в результате отмечается ``stale_pid``.

Модуль не печатает и не логирует секретов: только пути, имена юнитов и состояние.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
import tempfile
import time
import urllib.parse
import urllib.request
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable, Mapping, Sequence

from .config import CtlConfig
from .errors import (
    BypassDirectFailed,
    BypassHealthRolledBack,
    BypassRollbackFailed,
    BypassStartFailed,
    BypassStopFailed,
    BypassUnavailable,
    ControlUnavailable,
)
from .transport import ControlTransport

SCHEMA = "v2rayn-liberty/bypass/1"
SERVICE_NAME = "v2rayn-core.service"
SYSTEMCTL = "/usr/bin/systemctl"
SUDO = "/usr/bin/sudo"
DEFAULT_IFACE = "wlp2s0"

STOP_TIMEOUT_S = 15.0
START_TIMEOUT_S = 30.0


# ── состояние ───────────────────────────────────────────────────────────────


@dataclass(frozen=True)
class BypassState:
    enabled: bool = False
    since: str | None = None
    updated_at: str | None = None
    source: str = "app"
    reason: str = "user"
    app_pid: int | None = None

    def as_dict(self) -> dict[str, Any]:
        return {
            "enabled": self.enabled,
            "since": self.since,
            "source": self.source,
            "reason": self.reason,
            "updated_at": self.updated_at,
            "app_pid": self.app_pid,
        }


def read_state(path: Path) -> BypassState:
    """Прочитать состояние; отсутствие/порча файла — «bypass выключен» (не исключение)."""
    try:
        raw = json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        return BypassState()
    except (OSError, json.JSONDecodeError):
        return BypassState()
    if not isinstance(raw, dict):
        return BypassState()
    return BypassState(
        enabled=raw.get("enabled") is True,
        since=raw.get("since") if isinstance(raw.get("since"), str) else None,
        updated_at=raw.get("updated_at") if isinstance(raw.get("updated_at"), str) else None,
        source=str(raw.get("source") or "app"),
        reason=str(raw.get("reason") or "user"),
        app_pid=raw.get("app_pid") if isinstance(raw.get("app_pid"), int) else None,
    )


def write_state(path: Path, *, enabled: bool, source: str, reason: str, app_pid: int | None = None,
                since: str | None = None) -> BypassState:
    """Атомарная запись состояния: tmp-файл ``0600`` → ``os.replace`` (как пишет приложение)."""
    now = datetime.now(timezone.utc).astimezone().isoformat(timespec="milliseconds")
    state = BypassState(
        enabled=enabled,
        since=(since or now) if enabled else None,
        updated_at=now,
        source=source,
        reason=reason,
        app_pid=app_pid,
    )
    payload = {"schema": SCHEMA, **state.as_dict()}
    path.parent.mkdir(parents=True, exist_ok=True)
    try:
        os.chmod(path.parent, 0o700)
    except OSError:
        pass
    fd, temp_name = tempfile.mkstemp(dir=str(path.parent), prefix=".bypass-", suffix=".tmp")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            handle.write(json.dumps(payload, ensure_ascii=False))
            handle.flush()
            os.fsync(handle.fileno())
        os.chmod(temp_name, 0o600)
        os.replace(temp_name, path)
    finally:
        if os.path.exists(temp_name):
            os.unlink(temp_name)
    return state


# ── чистое окружение (тестируемо без systemd/сети) ──────────────────────────


@dataclass(frozen=True)
class CommandResult:
    exit_code: int
    output: str

    @property
    def ok(self) -> bool:
        return self.exit_code == 0


Runner = Callable[[Sequence[str]], CommandResult]


def default_runner(argv: Sequence[str], timeout: float = 20.0) -> CommandResult:
    """Реальный запуск без shell: argv-список, stderr сливается в stdout."""
    try:
        completed = subprocess.run(  # noqa: S603 - argv без shell, пути фиксированы
            list(argv), capture_output=True, text=True, timeout=timeout, check=False,
        )
    except (OSError, subprocess.SubprocessError) as exc:  # pragma: no cover - среда без systemctl
        return CommandResult(-1, str(exc))
    output = "\n".join(part.strip() for part in (completed.stdout, completed.stderr) if part.strip())
    return CommandResult(completed.returncode, output)


@dataclass(frozen=True)
class DirectProbe:
    ok: bool
    exit_ip: str | None
    elapsed_ms: int
    error: str | None = None

    def as_dict(self) -> dict[str, Any]:
        return {"ok": self.ok, "exit_ip": self.exit_ip, "elapsed_ms": self.elapsed_ms, "error": self.error}


@dataclass(frozen=True)
class BypassResult:
    """Итог операции bypass: ``data`` — тело ответа, ``warning`` — «сделано, но неполно» (rc=8)."""

    data: dict[str, Any]
    warning: str | None = None
    dry_run: bool = False


def _direct_ok(data: Mapping[str, Any]) -> bool | None:
    """``direct.ok`` из ответа, если проверка вообще выполнялась."""
    direct = data.get("direct")
    if not isinstance(direct, dict):
        return None
    value = direct.get("ok")
    return value if isinstance(value, bool) else None


@dataclass(frozen=True)
class AppProbe:
    """Живо ли приложение и можно ли идти в штатный режим."""

    alive: bool
    pid: int | None = None
    stale_pid: int | None = None
    reason: str = "ok"

    def as_dict(self) -> dict[str, Any]:
        return {"alive": self.alive, "pid": self.pid, "stale_pid": self.stale_pid, "reason": self.reason}


def probe_app(config: CtlConfig) -> AppProbe:
    """Живо ли приложение: pid из дескриптора + идентичность процесса (§5.4)."""
    path = config.descriptor
    try:
        raw = json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        return AppProbe(False, reason="no_descriptor")
    except (OSError, json.JSONDecodeError):
        return AppProbe(False, reason="descriptor_invalid")
    if not isinstance(raw, dict):
        return AppProbe(False, reason="descriptor_invalid")
    pid = raw.get("pid")
    if isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0:
        return AppProbe(False, reason="descriptor_invalid")
    if not pid_alive(pid):
        return AppProbe(False, stale_pid=pid, reason="stale_pid")
    if not process_matches(pid, "v2rayN"):
        return AppProbe(False, stale_pid=pid, reason="pid_reused")
    return AppProbe(True, pid=pid, reason="ok")


def pid_alive(pid: int) -> bool:
    if pid <= 0:
        return False
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
    except OSError:
        return True
    return True


def process_matches(pid: int, needle: str) -> bool:
    """Проверка ``/proc/<pid>/cmdline``: pid мог быть переиспользован другим процессом."""
    try:
        raw = Path(f"/proc/{pid}/cmdline").read_bytes()
    except OSError:
        # Не-Linux или процесс исчез — считаем, что идентичность не подтверждена.
        return False
    cmdline = raw.replace(b"\x00", b" ").decode("utf-8", errors="replace")
    return needle in cmdline


def parse_default_interface(ip_route_output: str) -> str | None:
    """Имя интерфейса из ``ip route show default`` (не хардкодим wlp2s0)."""
    for line in ip_route_output.splitlines():
        tokens = line.split()
        if not tokens or tokens[0] != "default":
            continue
        if "dev" in tokens:
            index = tokens.index("dev")
            if index + 1 < len(tokens):
                return tokens[index + 1]
    return None


def parse_ip(raw: str | None) -> str | None:
    if not raw:
        return None
    for line in raw.splitlines():
        value = line.strip()
        if not value:
            continue
        # api.ipify.org отдаёт голый IP; на всякий случай берём первый токен.
        candidate = value.split()[0]
        if re.fullmatch(r"[0-9a-fA-F:.]+", candidate) and (":" in candidate or candidate.count(".") == 3):
            return candidate
    return None


def tun_present(ip_link_output: str) -> bool:
    for line in ip_link_output.splitlines():
        name = line.split(maxsplit=1)[0] if line.strip() else ""
        if "tun" in name.lower():
            return True
    return False


# ── сервис bypass ──────────────────────────────────────────────────────────


@dataclass
class BypassService:
    """Операции bypass. Штатный режим — через control-эндпоинт, деградированный — напрямую."""

    config: CtlConfig
    transport: ControlTransport
    runner: Runner = field(default=default_runner)
    sleeper: Callable[[float], None] = field(default=time.sleep)
    clock: Callable[[], float] = field(default=time.monotonic)
    http_probe: Callable[[str | None], DirectProbe] | None = None

    # --- состояние ------------------------------------------------------

    @property
    def state_path(self) -> Path:
        return self.config.state_dir / "bypass.json"

    def local_state(self) -> BypassState:
        return read_state(self.state_path)

    def status(self, *, probe: bool = True) -> dict[str, Any]:
        """``bypass status``: всегда rc=0 при читаемом состоянии; приложение может быть мертво."""
        app = probe_app(self.config)
        state = self.local_state()
        service_active = self._service_active()
        tun = self._tun_present()
        ip_route = self._run(["ip", "route", "get", "1.1.1.1"]).output
        iface = self._detect_iface()
        # «Прямой» запрос обязан идти мимо туннеля: привязка к физическому интерфейсу (§4.1 шаг 1).
        direct = self._probe_direct(iface) if probe else None
        payload: dict[str, Any] = {
            "bypass": state.as_dict(),
            "app_alive": app.alive,
            "mode": "app" if app.alive else "ctl-direct",
            "iface": iface,
            "core": {
                "service_active": service_active,
                "running": service_active or tun,
                "app_core_type": None,
            },
            "tun": {"present": tun},
            "route": {"direct_default": "tun" not in ip_route.lower()},
            "direct": direct.as_dict() if direct is not None else None,
            "rollback": {"attempted": False, "restored": None},
            "changed_at": state.updated_at,
        }
        if app.stale_pid is not None:
            payload["stale_pid"] = app.stale_pid
        return payload

    # --- on -------------------------------------------------------------

    def on(self, *, reason: str = "user", dry_run: bool = False) -> BypassResult:
        if dry_run:
            return self.plan(action="on")

        app = probe_app(self.config)
        if app.alive:
            return self._call_endpoint(enabled=True, reason=reason)

        # Идемпотентность (§4.1): уже включён — ядро не трогаем, проверяем только прямой путь.
        if self.local_state().enabled:
            data = self.status(probe=True)
            data["changed"] = False
            direct = data.get("direct") or {}
            warning = None
            if isinstance(direct, dict) and direct.get("ok") is False:
                warning = "bypass уже включён, но прямой интернет не отвечает: проверьте Wi-Fi"
            return BypassResult(data=data, warning=warning)

        return self._on_direct(app)

    # --- off ------------------------------------------------------------

    def off(self, *, dry_run: bool = False) -> BypassResult:
        if dry_run:
            return self.plan(action="off")

        app = probe_app(self.config)
        if app.alive:
            return self._call_endpoint(enabled=False, reason="user")
        return self._off_direct(app)

    # --- план (--dry-run) ----------------------------------------------

    def plan(self, *, action: str) -> BypassResult:
        app = probe_app(self.config)
        state = self.local_state()
        steps = {
            "on": [
                "preflight: физический интерфейс + прямой curl (без изменений)",
                "sudo -n /usr/bin/systemctl stop v2rayn-core.service (идемпотентно)",
                "ждать ≤15 с: служба не active, TUN отсутствует",
                "проверить прямой интернет и DNS (curl + getent)",
                "записать bypass.json enabled=true (0600, атомарно)",
            ],
            "off": [
                "записать bypass.json enabled=false (намерение, source=ctl)",
                "sudo -n /usr/bin/systemctl start v2rayn-core.service",
                "ждать ≤30 с: служба active + TUN + локальный SOCKS отвечает",
                "health: один запрос через туннель; при провале — снова stop и enabled=true (rc=3/7)",
            ],
            "status": [
                "прочитать bypass.json (состояние + аудит, только чтение)",
                "systemctl is-active v2rayn-core + наличие TUN (только чтение)",
                "один прямой curl api.ipify.org вне --dry-run (здесь не выполняется)",
            ],
        }
        return BypassResult(
            data={
                "ok": True,
                "dry_run": True,
                "operation": f"bypass {action}",
                "mode": "app" if app.alive else "ctl-direct",
                "app": app.as_dict(),
                "state": state.as_dict(),
                "state_file": str(self.state_path),
                "steps": steps.get(action, []),
                "changed": False,
            },
            dry_run=True,
        )

    # --- приложение: штатный режим -------------------------------------

    def _call_endpoint(self, *, enabled: bool, reason: str) -> BypassResult:
        try:
            data = self.transport.bypass(enabled=enabled, reason=reason)
        except ControlUnavailable as exc:
            # Приложение живо (pid + cmdline), а эндпоинт молчит — небезопасно (rc=5, §5.2).
            raise BypassUnavailable(
                f"приложение запущено, но control-эндпоинт не отвечает ({exc}); "
                "не трогаю службу — watchdog может вернуть ядро. Перезапустите приложение "
                "или используйте scripts/vpn-recover.sh",
                code="bypass_control_unavailable",
            ) from exc
        data.setdefault("mode", "app")
        warning = None
        if enabled and _direct_ok(data) is False:
            warning = "ядро остановлено, но прямой интернет не отвечает: проверьте Wi-Fi/DHCP/шлюз"
        return BypassResult(data=data, warning=warning)

    # --- деградированный режим -----------------------------------------

    def _on_direct(self, app: AppProbe) -> BypassResult:
        iface = self._detect_iface()
        direct_before = self._probe_direct(iface)
        if not direct_before.ok:
            raise BypassDirectFailed(
                "Wi-Fi/прямой маршрут не работает — bypass не поможет, проверьте сеть",
                details={"iface": iface, "direct": direct_before.as_dict(), "changed": False},
            )

        started = self.clock()
        stop = self._run([SUDO, "-n", SYSTEMCTL, "stop", SERVICE_NAME])
        if not stop.ok and not self._wait_stopped(STOP_TIMEOUT_S):
            raise BypassStopFailed(
                f"не удалось остановить {SERVICE_NAME}: {stop.output}",
                details={"changed": False, "exit_code": stop.exit_code},
            )
        if not self._wait_stopped(STOP_TIMEOUT_S):
            self._run([SUDO, "-n", SYSTEMCTL, "start", SERVICE_NAME])
            raise BypassStopFailed(
                "служба не подтвердила остановку за 15 с — состояние возвращено",
                details={"changed": False},
            )

        direct_after = self._probe_direct(None)
        state = write_state(self.state_path, enabled=True, source="ctl", reason="user",
                            app_pid=None, since=None)
        elapsed = int((self.clock() - started) * 1000)
        payload = {
            "bypass": state.as_dict(),
            "mode": "ctl-direct",
            "changed": True,
            "iface": iface,
            "core": {"service_active": self._service_active(), "running": False},
            "tun": {"present": self._tun_present()},
            "direct": direct_after.as_dict(),
            "downtime_ms": elapsed,
            "rollback": {"attempted": False, "restored": None},
            "app": app.as_dict(),
        }
        warning = None if direct_after.ok else (
            "ядро остановлено, но прямой интернет/DNS не отвечает: проверьте Wi-Fi/DHCP/шлюз"
        )
        return BypassResult(data=payload, warning=warning)

    def _off_direct(self, app: AppProbe) -> BypassResult:
        state = self.local_state()
        # Намерение пишем ДО старта службы (§5.4): приложение, стартующее в этот момент,
        # не увидит устаревший enabled=true и не остановит службу.
        write_state(self.state_path, enabled=False, source="ctl", reason="user")

        start = self._run([SUDO, "-n", SYSTEMCTL, "start", SERVICE_NAME])
        ready = self._wait_started(START_TIMEOUT_S)
        if not start.ok or not ready:
            self._run([SUDO, "-n", SYSTEMCTL, "stop", SERVICE_NAME])
            write_state(self.state_path, enabled=True, source="ctl", reason="user")
            raise BypassStartFailed(
                f"ядро не поднялось ({start.output or 'нет подтверждения службы/TUN'}) — снова включён bypass",
                details={"changed": True, "mode": "ctl-direct"},
            )

        probe = self._probe_tunnel()
        if not probe.ok:
            self._run([SUDO, "-n", SYSTEMCTL, "stop", SERVICE_NAME])
            stopped = self._wait_stopped(STOP_TIMEOUT_S)
            if not stopped:
                raise BypassRollbackFailed(
                    "health через туннель не прошёл, и откат в bypass не подтверждён — "
                    "нужно ручное вмешательство (scripts/vpn-recover.sh)",
                    details={"mode": "ctl-direct", "rollback": {"attempted": True, "restored": False}},
                )
            write_state(self.state_path, enabled=True, source="ctl", reason="user")
            raise BypassHealthRolledBack(
                "health через туннель не прошёл — выполнен откат в bypass (ядро снова остановлено)",
                details={"mode": "ctl-direct", "tunnel": probe.as_dict(),
                         "rollback": {"attempted": True, "restored": True}},
            )

        state = write_state(self.state_path, enabled=False, source="ctl", reason="user")
        return BypassResult(data={
            "bypass": state.as_dict(),
            "mode": "ctl-direct",
            "changed": True,
            "core": {"service_active": self._service_active(), "running": True},
            "tun": {"present": self._tun_present()},
            "tunnel": probe.as_dict(),
            "rollback": {"attempted": True, "restored": True},
            "app": app.as_dict(),
        })

    # --- системные проверки --------------------------------------------

    def _run(self, argv: Sequence[str]) -> CommandResult:
        return self.runner(argv)

    def _service_active(self) -> bool:
        result = self._run([SYSTEMCTL, "is-active", SERVICE_NAME])
        return result.output.strip().splitlines()[0].strip() == "active" if result.output.strip() else \
            result.exit_code == 0

    def _tun_present(self) -> bool:
        return tun_present(self._run(["ip", "-br", "link", "show"]).output)

    def _detect_iface(self) -> str | None:
        iface = parse_default_interface(self._run(["ip", "route", "show", "default"]).output)
        if iface:
            return iface
        nmcli = self._run(["nmcli", "-t", "-f", "DEVICE,TYPE,STATE", "device", "status"])
        if nmcli.ok:
            for line in nmcli.output.splitlines():
                parts = line.split(":")
                if len(parts) >= 3 and parts[1] in ("wifi", "ethernet") and parts[2].startswith("connected"):
                    return parts[0]
        return DEFAULT_IFACE

    def _wait_stopped(self, timeout: float) -> bool:
        deadline = self.clock() + timeout
        while self.clock() < deadline:
            if not self._service_active() and not self._tun_present():
                return True
            self.sleeper(0.25)
        return False

    def _wait_started(self, timeout: float) -> bool:
        deadline = self.clock() + timeout
        while self.clock() < deadline:
            if self._service_active() and self._tun_present():
                return True
            self.sleeper(0.5)
        return False

    def _probe_direct(self, iface: str | None) -> DirectProbe:
        if self.http_probe is not None:
            return self.http_probe(iface)
        argv = ["curl", "-sS", "-m", "8"]
        if iface:
            argv += ["--interface", iface]
        argv.append(self.config.health_url)
        return self._curl_probe(argv)

    def _probe_tunnel(self) -> DirectProbe:
        """Один запрос через локальный SOCKS ядра: доказывает, что трафик идёт через туннель."""
        socks_port = self._socks_port()
        if socks_port is None:
            return DirectProbe(False, None, 0, "локальный SOCKS-порт неизвестен")
        if self.http_probe is not None:
            return self.http_probe(f"socks5://127.0.0.1:{socks_port}")
        return self._curl_probe(["curl", "-sS", "-m", "10", "--socks5-hostname",
                                 f"127.0.0.1:{socks_port}", self.config.health_url])

    def _socks_port(self) -> int | None:
        # Порт берём из status приложения; в деградированном режиме — из конфига ядра
        # (binConfigs/config.json, inbound mixed/socks).
        try:
            data = self.transport.status()
            for inbound in data.get("inbounds") or []:
                port = inbound.get("port")
                if isinstance(port, int) and port > 0:
                    return port
        except Exception:  # noqa: BLE001 - статус недоступен, идём в конфиг
            pass
        config_path = Path(str(self.config.state_dir)).parent / "share" / "v2rayN-Liberty" / "binConfigs" / "config.json"
        try:
            core = json.loads(config_path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            return None
        for inbound in core.get("inbounds") or []:
            if not isinstance(inbound, dict):
                continue
            port = inbound.get("listen_port")
            if isinstance(port, int) and port > 0:
                return port
        return None

    def _curl_probe(self, argv: Sequence[str]) -> DirectProbe:
        started = time.monotonic()
        result = self._run(argv)
        elapsed = int((time.monotonic() - started) * 1000)
        if not result.ok:
            return DirectProbe(False, None, elapsed, result.output or f"curl exit {result.exit_code}")
        ip = parse_ip(result.output)
        return DirectProbe(ip is not None, ip, elapsed, None if ip else "ответ не похож на IP")


__all__ = [
    "AppProbe",
    "BypassService",
    "BypassState",
    "DirectProbe",
    "SCHEMA",
    "parse_default_interface",
    "parse_ip",
    "probe_app",
    "read_state",
    "tun_present",
    "write_state",
]
