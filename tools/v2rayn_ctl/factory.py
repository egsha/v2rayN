"""Единственная точка сборки операций: CLI и MCP используют её, чтобы не дублировать логику."""

from __future__ import annotations

from .config import CtlConfig, load_config
from .health import ExternalProbe, HealthChecker
from .operations import Operations
from .transport import HttpControlTransport


def build_operations(config: CtlConfig) -> tuple[Operations, HttpControlTransport]:
    transport = HttpControlTransport(config)
    probe = ExternalProbe(config.health_url, config.health_timeout_s)
    checker = HealthChecker(transport, probe)
    return Operations(transport, checker, config), transport


def build_from_environment(config_path: str | None = None) -> tuple[Operations, HttpControlTransport]:
    return build_operations(load_config(config_path))
