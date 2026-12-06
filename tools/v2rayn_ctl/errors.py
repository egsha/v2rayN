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
