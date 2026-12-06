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
