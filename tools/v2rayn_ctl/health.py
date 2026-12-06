"""Health-check: «ядро живо» + «наружу есть связь».

Требование карточки: health-проверки — с таймаутом, **не более двух внешних запросов на
операцию, без циклов**. Поэтому:

* локальная часть — один запрос к control-эндпоинту (``/health``, loopback, внешней сети не касается);
* внешняя часть — ровно один HTTP-запрос к настраиваемому адресу
  (``health.url``, по умолчанию ``https://api.ipify.org``), один раз, без повторов.

Для мутирующей операции: baseline-проверка (1 внешний запрос) + проверка после apply
(1 внешний запрос) = ровно 2. Внешний запрос идёт тем же маршрутом, что и трафик машины,
поэтому провал означает «туннель не поднялся / связи нет».
"""

from __future__ import annotations

import time
import urllib.error
import urllib.request
from dataclasses import dataclass
from typing import Any, Callable, Mapping

from .transport import ControlTransport

USER_AGENT = "v2rayn-ctl/1.0 (+control layer R5)"


@dataclass(frozen=True)
class ProbeResult:
    ok: bool
    url: str
    status: int | None
    error: str | None
    elapsed_ms: int

    def as_dict(self) -> dict[str, Any]:
        return {
            "ok": self.ok,
            "url": self.url,
            "status": self.status,
            "error": self.error,
            "elapsed_ms": self.elapsed_ms,
        }


@dataclass(frozen=True)
class HealthReport:
    ok: bool
    local: Mapping[str, Any] | None
    external: ProbeResult | None
    reason: str | None
    require_core: bool

    def as_dict(self) -> dict[str, Any]:
        return {
            "ok": self.ok,
            "reason": self.reason,
            "require_core": self.require_core,
            "local": dict(self.local) if self.local is not None else None,
            "external": self.external.as_dict() if self.external is not None else None,
        }


class ExternalProbe:
    """Один HTTP-запрос наружу с таймаутом. Никаких ретраев и циклов."""

    def __init__(self, url: str, timeout_s: float,
                 opener: Callable[..., Any] | None = None) -> None:
        self._url = url
        self._timeout = timeout_s
        self._opener = opener or urllib.request.urlopen

    def probe(self) -> ProbeResult:
        request = urllib.request.Request(
            self._url,
            headers={"User-Agent": USER_AGENT, "Cache-Control": "no-cache"},
            method="GET",
        )
        started = time.monotonic()
        try:
            with self._opener(request, timeout=self._timeout) as response:
                status = int(getattr(response, "status", 200))
                response.read(64)  # тело не нужно; читаем чуть-чуть, чтобы закрыть соединение
            return ProbeResult(ok=True, url=self._url, status=status, error=None,
                               elapsed_ms=_elapsed_ms(started))
        except urllib.error.HTTPError as exc:
            # Ответ внешнего сервера получен — канал наружу работает, даже если код не 2xx.
            return ProbeResult(ok=True, url=self._url, status=int(exc.code),
                               error=f"HTTP {exc.code} (ответ получен — связь есть)",
                               elapsed_ms=_elapsed_ms(started))
        except (urllib.error.URLError, ConnectionError, TimeoutError, OSError) as exc:
            return ProbeResult(ok=False, url=self._url, status=None, error=str(exc),
                               elapsed_ms=_elapsed_ms(started))


def _elapsed_ms(started: float) -> int:
    return int((time.monotonic() - started) * 1000)


class HealthChecker:
    """Совмещает локальную проверку эндпоинта и внешний probe."""

    def __init__(self, transport: ControlTransport, probe: ExternalProbe) -> None:
        self._transport = transport
        self._probe = probe

    def check(self, *, require_core: bool = True) -> HealthReport:
        local: Mapping[str, Any] | None
        try:
            local = self._transport.health()
        except Exception as exc:  # noqa: BLE001 - health обязан вернуть отчёт, а не упасть
            return HealthReport(ok=False, local=None, external=None,
                                reason=f"control endpoint недоступен: {exc}",
                                require_core=require_core)

        app_alive = local.get("app_alive") is True
        core_running = local.get("core_running") is True
        if not app_alive:
            return HealthReport(ok=False, local=local, external=None,
                                reason="приложение не подтверждает свою живость",
                                require_core=require_core)
        if require_core and not core_running:
            # Внешний запрос в этом случае бесполезен и тратит лимит из двух.
            return HealthReport(ok=False, local=local, external=None,
                                reason="ядро не запущено", require_core=require_core)

        external = self._probe.probe()
        if not external.ok:
            return HealthReport(ok=False, local=local, external=external,
                                reason=f"нет связи наружу: {external.error}",
                                require_core=require_core)
        return HealthReport(ok=True, local=local, external=external, reason=None,
                            require_core=require_core)
