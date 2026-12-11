"""Типизированные ошибки control layer и их коды возврата.

Коды возврата — часть контракта CLI (docs/control.md). Они стабильны: скрипты и MCP
различают «ничего не меняли», «применили и откатили», «откат не удался».
"""

from __future__ import annotations

from typing import Any


class CtlError(Exception):
    """Базовая ошибка control layer."""

    exit_code = 1
    code = "error"

    def __init__(self, message: str, *, code: str | None = None, details: Any = None) -> None:
        super().__init__(message)
        self.message = message
        if code:
            self.code = code
        self.details = details

    def as_dict(self) -> dict[str, Any]:
        payload: dict[str, Any] = {"code": self.code, "message": self.message}
        if self.details is not None:
            payload["details"] = self.details
        return payload


class ConfigError(CtlError):
    """Конфиг CLI (ctl.toml) или его пути невалидны."""

    exit_code = 1
    code = "config_error"


class UsageError(CtlError):
    """Неверные аргументы командной строки."""

    exit_code = 2
    code = "usage_error"


class ControlUnavailable(CtlError):
    """Приложение не запущено / эндпоинт недоступен / токен отвергнут."""

    exit_code = 5
    code = "control_unavailable"


class PreflightBlocked(CtlError):
    """Операция отвергнута до применения: ничего не изменено (S1, F-2)."""

    exit_code = 4
    code = "preflight_blocked"


class NotFoundError(PreflightBlocked):
    """Запрошенный объект (профиль, routing) не найден."""

    code = "not_found"


class ApplyFailed(CtlError):
    """Применение операции провалилось; откат (если был снапшот) выполнен или не требовался."""

    exit_code = 6
    code = "apply_failed"


class HealthRolledBack(CtlError):
    """Health-check после apply провалился, снапшот откатан. Машина должна быть в прежнем состоянии."""

    exit_code = 3
    code = "health_failed_rolled_back"


class RollbackFailed(CtlError):
    """Откат не удался — требуется ручное вмешательство (см. docs/control.md)."""

    exit_code = 7
    code = "rollback_failed"


class ClashApiUnavailable(CtlError):
    """Clash API ядра недоступен: нет дескриптора/секрета, дескриптор устарел или API не отвечает.

    Это не «приложение не запущено» (код 5) и не отказ preflight (код 4): адрес и секрет Clash API —
    отдельный канал (G-13), у него свои причины отказа. Точная причина — в ``error.code``.
    """

    exit_code = 9
    code = "clash_api_unavailable"


class ClashDescriptorMissing(ClashApiUnavailable):
    """Дескриптор ``clash-api.json`` отсутствует и адрес не удалось взять из status."""

    code = "clash_descriptor_missing"


class ClashDescriptorStale(ClashApiUnavailable):
    """Дескриптор устарел: pid из файла уже не существует (приложение перезапускалось/упало)."""

    code = "clash_descriptor_stale"


class ClashDescriptorInvalid(ClashApiUnavailable):
    """Дескриптор повреждён или содержит некорректные значения."""

    code = "clash_descriptor_invalid"


class ClashDescriptorInsecure(ClashApiUnavailable):
    """Дескриптор небезопасен: читается группой/другими или указывает не на loopback."""

    code = "clash_descriptor_insecure"


class ClashSecretMissing(ClashApiUnavailable):
    """В дескрипторе нет корректного секрета, а ядро без секрета не обслуживает hot-switch."""

    code = "clash_secret_missing"


class ClashUnauthorized(ClashApiUnavailable):
    """Clash API отверг секрет (HTTP 401/403): дескриптор устарел или ядро со старым конфигом."""

    code = "clash_unauthorized"


class BypassUnavailable(ControlUnavailable):
    """Приложение живо (pid из дескриптора + ``/proc/<pid>/cmdline``), но эндпоинт не отвечает.

    Bypass в этом состоянии небезопасен: остановленную службу может вернуть watchdog. Код 5 —
    «ничего не делать» (docs/W16-CONTRACT.md §5.2).
    """

    code = "bypass_control_unavailable"


class BypassDirectFailed(PreflightBlocked):
    """Preflight ``bypass on``: прямой маршрут не работает — bypass не поможет, ничего не изменено (rc=4)."""

    code = "bypass_direct_failed"


class BypassStopFailed(CtlError):
    """Не удалось остановить ядро/службу; состояние возвращено (rc=6)."""

    exit_code = 6
    code = "bypass_stop_failed"


class BypassStartFailed(CtlError):
    """Не удалось вернуть VPN (``bypass off``): ядро не поднялось, bypass включён снова (rc=6)."""

    exit_code = 6
    code = "bypass_start_failed"


class BypassHealthRolledBack(CtlError):
    """``bypass off``: health через туннель не прошёл — выполнен откат в bypass (rc=3)."""

    exit_code = 3
    code = "bypass_health_failed_rolled_back"


class BypassRollbackFailed(CtlError):
    """``bypass off``: откат не подтверждён — нужно ручное вмешательство (rc=7)."""

    exit_code = 7
    code = "bypass_rollback_failed"
