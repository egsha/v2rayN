"""Операции control layer и обёртка атомарности.

Главное требование R5/S1: каждая **изменяющая** операция выполняется как

    snapshot → apply → health-check → auto-rollback

Снапшот — состояние конфигурации приложения (дефолтный профиль, ручная фиксация, routing),
которое отдаёт сам форк (``GET /ctl/v1/snapshot``); откат — ``POST /ctl/v1/restore``. Для
условного hot-switch (F-1) снапшот дополняется текущим ``now`` selector-группы, а откат —
обратный ``PUT /proxies/{group}``.

Никакой «должно работать»: если health не подтвердился, операция возвращает ненулевой код,
а результат в ``details`` содержит, что именно откатили и что проверяли.
"""

from __future__ import annotations

import json
import os
import re
import tempfile
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable, Mapping

from .clash_api import ClashApiEndpoint, ClashApiLocator
from .bypass import BypassResult, BypassService
from .config import CtlConfig
from .errors import (
    ApplyFailed,
    ClashApiUnavailable,
    ClashUnauthorized,
    CtlError,
    HealthRolledBack,
    PreflightBlocked,
    RollbackFailed,
    UsageError,
)
from .health import HealthChecker, HealthReport
from .transport import (
    ClashApiClient,
    ClashApiError,
    ClashApiUnauthorized,
    ClashApiUnreachable,
    ControlTransport,
)


def _timestamp() -> str:
    return time.strftime("%Y%m%dT%H%M%SZ", time.gmtime())


class SnapshotStore:
    """Хранит снапшоты на диске — для аудита и ручного разбора после инцидента."""

    def __init__(self, directory: Path, keep: int) -> None:
        self._directory = directory
        self._keep = keep

    @property
    def directory(self) -> Path:
        return self._directory

    def save(self, operation: str, snapshot: Mapping[str, Any]) -> Path | None:
        if self._keep <= 0:
            return None
        try:
            self._directory.mkdir(parents=True, exist_ok=True)
            safe_operation = re.sub(r"[^a-zA-Z0-9_.-]+", "-", operation)
            path = self._directory / f"{_timestamp()}-{safe_operation}.json"
            payload = json.dumps(dict(snapshot), ensure_ascii=False, indent=2)
            fd, temp_name = tempfile.mkstemp(dir=self._directory, prefix=".snapshot-", suffix=".tmp")
            try:
                with os.fdopen(fd, "w", encoding="utf-8") as handle:
                    handle.write(payload)
                    handle.flush()
                    os.fsync(handle.fileno())
                os.replace(temp_name, path)
            finally:
                if os.path.exists(temp_name):
                    os.unlink(temp_name)
            self._prune()
            return path
        except OSError:
            # Аудит не должен ломать операцию: снапшот уже в памяти и откат возможен.
            return None

    def _prune(self) -> None:
        files = sorted(self._directory.glob("*.json"), key=lambda item: item.stat().st_mtime)
        excess = len(files) - self._keep
        for path in files[:max(excess, 0)]:
            try:
                path.unlink()
            except OSError:
                pass


@dataclass
class OperationOutcome:
    operation: str
    ok: bool
    applied: str | None
    changed: bool
    data: dict[str, Any] = field(default_factory=dict)
    snapshot: dict[str, Any] | None = None
    health: HealthReport | None = None
    rollback: dict[str, Any] | None = None
    message: str | None = None

    def as_dict(self) -> dict[str, Any]:
        return {
            "ok": self.ok,
            "operation": self.operation,
            "applied": self.applied,
            "changed": self.changed,
            "message": self.message,
            "data": self.data,
            "snapshot": self.snapshot,
            "health": self.health.as_dict() if self.health else None,
            "rollback": self.rollback,
        }


class Operations:
    """Фасад операций; CLI и MCP вызывают только его (никакой дублирующей логики)."""

    def __init__(
        self,
        transport: ControlTransport,
        checker: HealthChecker,
        config: CtlConfig,
        *,
        store: SnapshotStore | None = None,
        clash_factory: Callable[[ClashApiEndpoint], ClashApiClient] | None = None,
        clash_locator: ClashApiLocator | None = None,
        bypass_service: BypassService | None = None,
    ) -> None:
        self._transport = transport
        self._checker = checker
        self._config = config
        self._store = store or SnapshotStore(config.state_dir / "snapshots", config.snapshot_keep)
        self._clash_factory = clash_factory or self._default_clash_client
        # G-13: адрес/секрет Clash API — из дескриптора (status лишь запасной источник адреса).
        self._clash_locator = clash_locator or ClashApiLocator(
            config, status_reader=transport.status
        )
        # W16: bypass — отдельный сервис (штатный режим через эндпоинт, иначе ctl-direct).
        self._bypass = bypass_service or BypassService(config=config, transport=transport)

    # --- чтение ---------------------------------------------------------

    def status(self) -> dict[str, Any]:
        return self._transport.status()

    def servers(self, *, subid: str | None = None, filter: str | None = None) -> dict[str, Any]:
        return self._transport.servers(subid=subid, filter=filter)

    def test(self, *, ids: list[str] | None = None, kind: str = "mixed",
             wait_seconds: int | None = None) -> dict[str, Any]:
        return self._transport.test(ids=ids, kind=kind,
                                    wait_seconds=wait_seconds or self._config.test_timeout_s)

    def health(self) -> HealthReport:
        return self._checker.check(require_core=True)

    def bypass(self, action: str, *, dry_run: bool = False) -> BypassResult:
        """W16: ``bypass on|off|status`` — one entry point for both CLI and MCP.

        ``on``/``off`` идут через control-эндпоинт, если приложение живо; иначе — деградированный
        режим (``sudo -n systemctl stop|start`` + проверки). Ошибки типизированы: коды возврата
        описаны в ``docs/control.md`` §3 и в ``errors.py``.
        """
        if action == "on":
            return self._bypass.on(dry_run=dry_run)
        if action == "off":
            return self._bypass.off(dry_run=dry_run)
        if action == "status":
            if dry_run:
                # Как on/off: показываем план-форму (mode/app/state), сеть не трогаем.
                return self._bypass.plan(action="status")
            return BypassResult(data=self._bypass.status(probe=True))
        raise UsageError(f"неизвестное действие bypass: {action} (on|off|status)")

    def clash_status(self) -> dict[str, Any]:
        """Диагностика канала Clash API: адрес/секрет из дескриптора + реальная проба ``/proxies``.

        Ничего не меняет. Ошибки типизированы: нет дескриптора, pid мёртв, файл не 0600, нет секрета,
        API не отвечает или отвергло секрет (``clash_unauthorized``).
        """
        endpoint = self._clash_locator.resolve()
        client = self._clash_factory(endpoint)
        try:
            proxies = client.proxies()
        except ClashApiUnauthorized as exc:
            raise ClashUnauthorized(str(exc)) from exc
        except ClashApiUnreachable as exc:
            raise ClashApiUnavailable(str(exc), code="clash_unreachable") from exc
        except ClashApiError as exc:
            raise ClashApiUnavailable(str(exc), code="clash_api_error") from exc

        selectors = {
            name: {"now": info.get("now"), "members": len(info.get("all") or [])}
            for name, info in proxies.items()
            if str(info.get("type") or "") == "Selector"
        }
        return {
            "endpoint": endpoint.public_dict(),
            "reachable": True,
            "auth": "ok",
            "proxies": len(proxies),
            "selectors": selectors,
        }

    # --- мутации --------------------------------------------------------

    def select(self, profile_id: str) -> OperationOutcome:
        """Сделать профиль текущим.

        Сначала — честная попытка hot-switch через Clash API (F-1): только если в запущенном
        конфиге есть selector-группа, в которой узел присутствует, и только если ``PUT``
        подтверждён повторным ``GET`` (``now`` == выбранный узел). Иначе — рестарт ядра через
        эндпоинт, статус ``restarted`` с измеренным ``downtime_ms``; «успех hot-switch» не
        фабрикуется.
        """
        status = self._transport.status()
        current = status.get("current_profile") or {}
        if current.get("id") == profile_id:
            return OperationOutcome(
                operation="select", ok=True, applied="noop", changed=False,
                data={"profile_id": profile_id, "remarks": current.get("remarks")},
                message="профиль уже выбран — изменения не нужны",
            )

        hot, reason = self._hot_switch_target(profile_id, status)
        if hot is not None:
            return self._select_hot(profile_id, hot)

        outcome = self._apply_restart(
            operation="select",
            apply=lambda snapshot: self._transport.select(profile_id),
            rollback=lambda snapshot, applied: self._rollback_config(snapshot),
            extra={"profile_id": profile_id},
        )
        # Почему не hot-switch — видно в результате, а не только в логах (F-1/G-13).
        outcome.data["hot_switch"] = {"attempted": False, "reason": reason}
        if reason is not None and reason.startswith("clash_unauthorized"):
            outcome.message = (
                "hot-switch недоступен: Clash API отверг секрет из дескриптора — выполнен рестарт "
                "ядра, новый конфиг получит текущий секрет (после этого v2rayn-ctl clash должен "
                "показать auth=ok)"
            )
        return outcome

    def routing(self, profile: str) -> OperationOutcome:
        """Сменить активный routing (по id или имени) — через тот же Reload, что и UI."""
        return self._apply_restart(
            operation="routing",
            apply=lambda snapshot: self._transport.routing(profile),
            rollback=lambda snapshot, applied: self._rollback_config(snapshot),
            extra={"routing": profile},
        )

    # --- ядро обёртки ---------------------------------------------------

    def _apply_restart(
        self,
        *,
        operation: str,
        apply: Callable[[Mapping[str, Any]], dict[str, Any]],
        rollback: Callable[[Mapping[str, Any], Mapping[str, Any]], tuple[bool, dict[str, Any]]],
        extra: Mapping[str, Any] | None = None,
        baseline: HealthReport | None = None,
    ) -> OperationOutcome:
        snapshot = self._transport.snapshot()
        snapshot_path = self._store.save(operation, snapshot)

        # Baseline — диагностика: если связь была сломана до операции, это попадёт в отчёт,
        # но не блокирует операцию (select как раз может чинить связь). Лимит: 1 внешний запрос.
        # При fallback из hot-switch baseline уже снят — второй раз не тратим.
        if baseline is None:
            baseline = self._checker.check(require_core=False)

        try:
            applied = apply(snapshot)
        except PreflightBlocked:
            # Отказ preflight (409/404) означает: эндпоинт ничего не изменил. Откат не нужен.
            raise
        except CtlError as exc:
            # Apply мог успеть изменить конфиг (например, core_reload_failed) — честно откатываем.
            rolled_back, rollback_data = rollback(snapshot, {})
            details = {
                "operation": operation,
                "snapshot": snapshot,
                "snapshot_file": str(snapshot_path) if snapshot_path else None,
                "baseline": baseline.as_dict(),
                "rollback": rollback_data,
                **(dict(extra or {})),
            }
            if rolled_back:
                raise ApplyFailed(
                    f"{operation}: применение не удалось ({exc.message}); снапшот откатан",
                    code="apply_failed_rolled_back",
                    details=details,
                ) from exc
            raise RollbackFailed(
                f"{operation}: применение не удалось ({exc.message}) и откат не подтверждён — "
                "нужно ручное вмешательство",
                details=details,
            ) from exc

        # W16 §6/§11: при включённом bypass эндпоинт отвечает applied="deferred_bypass":
        # конфиг обновлён «в план», ядро намеренно НЕ поднимается. Требовать core_running
        # в этом случае нельзя — иначе успешный select/routing откатывался бы
        # (дефект, найденный живой верификацией W16-2).
        deferred = str(applied.get("applied") or "") == "deferred_bypass"

        # Основная проверка: ядро живо + наружу есть связь (1 внешний запрос).
        health = self._checker.check(require_core=not deferred)
        core_ok = health.ok
        if deferred:
            # Для deferred достаточно, что приложение живо: ядро остановлено by design (bypass).
            core_ok = (health.local or {}).get("app_alive") is True
        if core_ok:
            message = None
            if deferred:
                message = ("bypass включён: конфиг обновлён «в план», ядро не поднималось "
                           "(applied=deferred_bypass)")
                if not health.ok:
                    message += f"; связь наружу: {health.reason}"
            return OperationOutcome(
                operation=operation,
                ok=True,
                applied=str(applied.get("applied") or "restarted"),
                changed=bool(applied.get("changed", True)),
                data={**dict(applied), **(dict(extra or {}))},
                snapshot=snapshot,
                health=health,
                message=message,
            )

        rolled_back, rollback_data = rollback(snapshot, applied)
        details = {
            "operation": operation,
            "snapshot": snapshot,
            "snapshot_file": str(snapshot_path) if snapshot_path else None,
            "baseline": baseline.as_dict(),
            "health": health.as_dict(),
            "applied": dict(applied),
            "rollback": rollback_data,
            **(dict(extra or {})),
        }
        if rolled_back:
            raise HealthRolledBack(
                f"{operation}: health-check не прошёл ({health.reason}); снапшот откатан "
                "автоматически — машина должна быть в прежнем состоянии",
                details=details,
            )
        raise RollbackFailed(
            f"{operation}: health-check не прошёл ({health.reason}) и откат не подтверждён — "
            "нужно ручное вмешательство (docs/control.md, раздел «Откат выполнен»)",
            details=details,
        )

    def _rollback_config(self, snapshot: Mapping[str, Any]) -> tuple[bool, dict[str, Any]]:
        try:
            restored = self._transport.restore(snapshot)
        except CtlError as exc:
            return False, {"mode": "config_restore", "restored": False, "error": exc.as_dict()}
        local: dict[str, Any] | None
        try:
            local = self._transport.health()
        except CtlError as exc:
            local = {"ok": False, "error": exc.as_dict()}
        restored_ok = restored.get("restored") is not False
        return restored_ok, {"mode": "config_restore", "restored": restored_ok,
                             "data": restored, "local": local}

    # --- hot-switch (условный) ------------------------------------------

    def _default_clash_client(self, endpoint: Any) -> ClashApiClient:
        """Клиент к Clash API по разрешённому адресу/секрету.

        Для адреса из дескриптора клиент получает locator: он перечитывает файл перед каждым
        запросом и один раз повторяет запрос после транспортной ошибки (рестарт ядра → новый порт).
        """
        if getattr(endpoint, "source", None) == "descriptor":
            return ClashApiClient(locator=self._clash_locator, timeout=self._config.request_timeout_s)
        return ClashApiClient(endpoint.base_url, endpoint.secret, timeout=self._config.request_timeout_s)

    def _hot_switch_target(self, profile_id: str,
                           status: Mapping[str, Any]) -> tuple[dict[str, Any] | None, str | None]:
        """Найти selector-группу с узлом; вернуть цель и причину, если hot-switch невозможен."""
        clash = status.get("clash_api") or {}
        if clash.get("available") is not True:
            return None, "clash_api_unavailable_for_core"
        if clash.get("reachable") is not True:
            return None, f"clash_api_not_reachable:{clash.get('auth') or 'unknown'}"

        remarks = self._profile_remarks(profile_id)
        candidates = [name for name in (remarks, profile_id) if name]
        if not candidates:
            return None, "profile_without_name"

        try:
            endpoint = self._clash_locator.resolve(status_hint={"clash_api": dict(clash)})
            client = self._clash_factory(endpoint)
            proxies = client.proxies()
        except ClashApiUnauthorized as exc:
            # Секрет не принят — это не «нет селектора»: причину надо назвать явно (G-13).
            return None, f"clash_unauthorized: {exc}"
        except (ClashApiUnreachable, ClashApiError, ClashApiUnavailable, ValueError) as exc:
            return None, f"clash_api_error: {exc}"

        for group, info in proxies.items():
            if str(info.get("type") or "") != "Selector":
                continue
            members = info.get("all") or []
            if not isinstance(members, list):
                continue
            for name in candidates:
                if name in members:
                    return {
                        "client": client,
                        "group": group,
                        "name": name,
                        "now": info.get("now"),
                    }, None
        return None, "no_selector_group_with_profile"

    def _profile_remarks(self, profile_id: str) -> str | None:
        try:
            servers = self._transport.servers().get("servers") or []
        except CtlError:
            return None
        for server in servers:
            if isinstance(server, dict) and server.get("id") == profile_id:
                remarks = server.get("remarks")
                return str(remarks) if remarks else None
        return None

    def _select_hot(self, profile_id: str, target: Mapping[str, Any]) -> OperationOutcome:
        client: ClashApiClient = target["client"]
        group = str(target["group"])
        name = str(target["name"])
        previous = target.get("now")

        snapshot = self._transport.snapshot()
        snapshot["selector"] = {"group": group, "now": previous, "target": name}
        snapshot_path = self._store.save("select-hot", snapshot)
        baseline = self._checker.check(require_core=False)

        try:
            status_code, body = client.select(group, name)
        except ClashApiUnauthorized as exc:
            # Секрет отвергли между probe и PUT (ядро перезапустилось со старым конфигом) —
            # не «тихий 401», а честный fallback: рестарт перепишет конфиг с текущим секретом.
            fallback = self._apply_restart(
                operation="select",
                apply=lambda snap: self._transport.select(profile_id),
                rollback=lambda snap, applied: self._rollback_config(snap),
                extra={"profile_id": profile_id},
                baseline=baseline,
            )
            fallback.data["hot_switch"] = {
                "attempted": True,
                "ok": False,
                "group": group,
                "target": name,
                "reason": f"clash_unauthorized: {exc}",
                "fallback": "restart",
            }
            fallback.message = (
                "hot-switch отклонён Clash API (секрет не принят) — выполнен рестарт ядра"
            )
            return fallback
        except ClashApiUnreachable as exc:
            fallback = self._apply_restart(
                operation="select",
                apply=lambda snap: self._transport.select(profile_id),
                rollback=lambda snap, applied: self._rollback_config(snap),
                extra={"profile_id": profile_id},
                baseline=baseline,
            )
            fallback.data["hot_switch"] = {
                "attempted": True,
                "ok": False,
                "reason": f"clash_unreachable: {exc}",
                "fallback": "restart",
            }
            fallback.message = "Clash API недоступен — выполнен рестарт ядра"
            return fallback

        verified = False
        try:
            verified = client.proxy(group).get("now") == name
        except ClashApiError:
            verified = False

        if not (200 <= status_code < 300 and verified):
            # Hot-switch не подтверждён — честный fallback на рестарт ядра. Не рапортуем успех.
            fallback = self._apply_restart(
                operation="select",
                apply=lambda snap: self._transport.select(profile_id),
                rollback=lambda snap, applied: self._rollback_config(snap),
                extra={"profile_id": profile_id},
                baseline=baseline,
            )
            fallback.data["hot_switch"] = {
                "attempted": True,
                "ok": False,
                "group": group,
                "target": name,
                "http_status": status_code,
                "verified": verified,
                "response": body if isinstance(body, dict) else None,
                "fallback": "restart",
            }
            fallback.message = (
                "hot-switch не подтверждён (нет 2xx/selector не переключился) — "
                "выполнен рестарт ядра"
            )
            return fallback

        health = self._checker.check(require_core=True)
        if not health.ok:
            rolled_back, rollback_data = self._rollback_selector(client, group, previous)
            details = {
                "operation": "select",
                "profile_id": profile_id,
                "snapshot": snapshot,
                "snapshot_file": str(snapshot_path) if snapshot_path else None,
                "baseline": baseline.as_dict(),
                "health": health.as_dict(),
                "hot_switch": {"attempted": True, "ok": True, "group": group, "target": name},
                "rollback": rollback_data,
            }
            if rolled_back:
                raise HealthRolledBack(
                    f"select: hot-switch выполнен, но health-check не прошёл ({health.reason}); "
                    "selector возвращён в прежнее состояние",
                    details=details,
                )
            raise RollbackFailed(
                f"select: hot-switch выполнен, health-check не прошёл ({health.reason}), "
                "и selector не удалось вернуть — нужно ручное вмешательство",
                details=details,
            )

        return OperationOutcome(
            operation="select",
            ok=True,
            applied="hot-switched",
            changed=bool(previous != name),
            data={
                "profile_id": profile_id,
                "hot_switch": {
                    "attempted": True,
                    "ok": True,
                    "group": group,
                    "target": name,
                    "previous": previous,
                },
            },
            snapshot=snapshot,
            health=health,
        )

    def _rollback_selector(
        self, client: ClashApiClient, group: str, previous: Any
    ) -> tuple[bool, dict[str, Any]]:
        if not previous:
            return False, {"mode": "selector", "restored": False,
                           "error": "в снапшоте нет прежнего значения selector"}
        try:
            status_code, body = client.select(group, str(previous))
            current = client.proxy(group).get("now")
        except ClashApiError as exc:
            return False, {"mode": "selector", "restored": False, "error": str(exc)}
        restored = 200 <= status_code < 300 and current == previous
        return restored, {
            "mode": "selector",
            "restored": restored,
            "group": group,
            "previous": previous,
            "now": current,
            "http_status": status_code,
            "response": body if isinstance(body, dict) else None,
        }
