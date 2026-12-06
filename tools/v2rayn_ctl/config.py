"""Конфигурация CLI: ``~/.config/v2rayN-Liberty/ctl.toml`` + переменные окружения.

Токен в конфиге **не хранится** (F-5: только файл ``0600``, который пишет приложение).
Конфиг задаёт лишь пути/таймауты и адрес внешней проверки здоровья.
"""

from __future__ import annotations

import os
import tomllib
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Mapping

from .errors import ConfigError

APP_DIR_NAME = "v2rayN-Liberty"
DEFAULT_HEALTH_URL = "https://api.ipify.org"

ENV_CONFIG = "V2RAYN_CTL_CONFIG"
ENV_STATE_DIR = "V2RAYN_LIBERTY_STATE_DIR"
ENV_HEALTH_URL = "V2RAYN_CTL_HEALTH_URL"


def _home(env: Mapping[str, str]) -> Path:
    return Path(env.get("HOME") or Path.home())


def _xdg(env: Mapping[str, str], variable: str, fallback: Path) -> Path:
    value = env.get(variable)
    return Path(value) if value else fallback


def default_config_path(env: Mapping[str, str]) -> Path:
    config_home = _xdg(env, "XDG_CONFIG_HOME", _home(env) / ".config")
    return config_home / APP_DIR_NAME / "ctl.toml"


def default_state_dir(env: Mapping[str, str]) -> Path:
    explicit = env.get(ENV_STATE_DIR)
    if explicit:
        return Path(explicit).expanduser()
    state_home = _xdg(env, "XDG_STATE_HOME", _home(env) / ".local" / "state")
    return state_home / APP_DIR_NAME


@dataclass(frozen=True)
class CtlConfig:
    """Разрешённая конфигурация со всеми абсолютными путями."""

    path: Path
    source: str
    state_dir: Path
    descriptor: Path
    token_file: Path
    clash_api_descriptor: Path
    health_url: str
    health_timeout_s: float
    request_timeout_s: float
    test_timeout_s: int
    snapshot_keep: int

    def public_dict(self) -> dict[str, Any]:
        """Только нечувствительные значения: токен сюда не попадает никогда."""
        return {
            "config_path": str(self.path),
            "config_source": self.source,
            "state_dir": str(self.state_dir),
            "descriptor": str(self.descriptor),
            "token_file": str(self.token_file),
            "clash_api_descriptor": str(self.clash_api_descriptor),
            "health_url": self.health_url,
            "health_timeout_s": self.health_timeout_s,
            "request_timeout_s": self.request_timeout_s,
            "test_timeout_s": self.test_timeout_s,
            "snapshot_keep": self.snapshot_keep,
        }


def _table(data: Mapping[str, Any], name: str) -> Mapping[str, Any]:
    value = data.get(name, {})
    if not isinstance(value, dict):
        raise ConfigError(f"ctl.toml: секция [{name}] должна быть таблицей")
    return value


def _string(table: Mapping[str, Any], name: str, section: str, default: str | None = None) -> str:
    value = table.get(name, default)
    if not isinstance(value, str) or not value.strip():
        raise ConfigError(f"ctl.toml: [{section}].{name} должно быть непустой строкой")
    return value.strip()


def _number(table: Mapping[str, Any], name: str, section: str, default: float,
            minimum: float, maximum: float) -> float:
    value = table.get(name, default)
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ConfigError(f"ctl.toml: [{section}].{name} должно быть числом")
    number = float(value)
    if not minimum <= number <= maximum:
        raise ConfigError(
            f"ctl.toml: [{section}].{name} вне диапазона {minimum}..{maximum}: {number}"
        )
    return number


def _integer(table: Mapping[str, Any], name: str, section: str, default: int,
             minimum: int, maximum: int) -> int:
    value = table.get(name, default)
    if isinstance(value, bool) or not isinstance(value, int):
        raise ConfigError(f"ctl.toml: [{section}].{name} должно быть целым числом")
    if not minimum <= value <= maximum:
        raise ConfigError(f"ctl.toml: [{section}].{name} вне диапазона {minimum}..{maximum}: {value}")
    return value


def _resolve_path(value: str, base: Path) -> Path:
    path = Path(value).expanduser()
    if not path.is_absolute():
        path = base / path
    return path.resolve(strict=False)


def load_config(
    path: str | os.PathLike[str] | None = None,
    *,
    env: Mapping[str, str] | None = None,
) -> CtlConfig:
    """Прочитать конфиг.

    Порядок: аргумент ``--config`` → ``V2RAYN_CTL_CONFIG`` → ``~/.config/v2rayN-Liberty/ctl.toml``.
    Отсутствующий файл — не ошибка (значения по умолчанию). Битый TOML — :class:`ConfigError`.
    """
    environment = dict(os.environ if env is None else env)

    explicit = Path(path).expanduser() if path else None
    if explicit is None and environment.get(ENV_CONFIG):
        explicit = Path(environment[ENV_CONFIG]).expanduser()
    config_path = (explicit or default_config_path(environment)).resolve(strict=False)

    raw: dict[str, Any] = {}
    source = "defaults"
    if config_path.exists():
        try:
            with config_path.open("rb") as handle:
                loaded = tomllib.load(handle)
        except (OSError, tomllib.TOMLDecodeError) as exc:
            raise ConfigError(f"не удалось прочитать {config_path}: {exc}") from exc
        if not isinstance(loaded, dict):
            raise ConfigError(f"{config_path}: корень TOML должен быть таблицей")
        raw = loaded
        source = "file"
    elif explicit is not None:
        raise ConfigError(f"конфиг не найден: {config_path}")

    base = config_path.parent
    control = _table(raw, "control")
    health = _table(raw, "health")
    transport = _table(raw, "transport")
    snapshot = _table(raw, "snapshot")

    default_state = default_state_dir(environment)
    if environment.get(ENV_STATE_DIR) and "state_dir" in control:
        # Явная переменная окружения сильнее файла: она же используется тестами/альтернативной установкой.
        state_dir = _resolve_path(environment[ENV_STATE_DIR], base)
    else:
        state_dir = (
            _resolve_path(_string(control, "state_dir", "control"), base)
            if "state_dir" in control
            else default_state
        )

    descriptor = (
        _resolve_path(_string(control, "descriptor", "control"), base)
        if "descriptor" in control
        else state_dir / "control.json"
    )
    token_file = (
        _resolve_path(_string(control, "token_file", "control"), base)
        if "token_file" in control
        else state_dir / "ctl.token"
    )
    clash_api_descriptor = (
        _resolve_path(_string(control, "clash_api_descriptor", "control"), base)
        if "clash_api_descriptor" in control
        else state_dir / "clash-api.json"
    )

    health_url = environment.get(ENV_HEALTH_URL) or _string(health, "url", "health", DEFAULT_HEALTH_URL)
    if not health_url.startswith(("http://", "https://")):
        raise ConfigError(f"health.url должен начинаться с http:// или https://: {health_url}")

    return CtlConfig(
        path=config_path,
        source=source,
        state_dir=state_dir,
        descriptor=descriptor,
        token_file=token_file,
        clash_api_descriptor=clash_api_descriptor,
        health_url=health_url,
        health_timeout_s=_number(health, "timeout_s", "health", 5.0, 0.5, 60.0),
        request_timeout_s=_number(transport, "request_timeout_s", "transport", 3.0, 0.5, 60.0),
        test_timeout_s=_integer(transport, "test_timeout_s", "transport", 300, 5, 1800),
        snapshot_keep=_integer(snapshot, "keep", "snapshot", 10, 0, 1000),
    )
