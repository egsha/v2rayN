"""Транспорт control layer.

Два канала (D6):

* :class:`HttpControlTransport` — локальный HTTP-эндпоинт Desktop-форка
  (``127.0.0.1:<port>`` + ``Authorization: Bearer``; порт и путь к токену — из дескриптора
  ``~/.local/state/v2rayN-Liberty/control.json``, F-4);
* :class:`ClashApiClient` — Clash API ядра для **условного** hot-switch (F-1): адрес берётся из
  status/дескриптора ``clash-api.json``, не хардкодится (G-13).

Токен никогда не попадает в argv, query-string, конфиг или логи — только заголовок.
"""

from __future__ import annotations

import json
import os
import stat
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable, Mapping

from .config import CtlConfig
from .errors import (
    ApplyFailed,
    BypassDirectFailed,
    BypassHealthRolledBack,
    BypassRollbackFailed,
    BypassStartFailed,
    BypassStopFailed,
    ConfigError,
    ControlUnavailable,
    NotFoundError,
    PreflightBlocked,
)

LOOPBACK_HOSTS = {"127.0.0.1", "localhost", "::1"}


@dataclass(frozen=True)
class ControlDescriptor:
    pid: int
    port: int
    proto: str
    host: str
    token_file: Path
    started_at: str | None = None

    @property
    def base_url(self) -> str:
        return f"{self.proto}://{self.host}:{self.port}/ctl/v1"


def _pid_alive(pid: int) -> bool:
    if pid <= 0:
        return False
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:  # чужой процесс — значит, существует
        return True
    except OSError:
        return True
    return True


def read_descriptor(config: CtlConfig) -> ControlDescriptor:
    """Прочитать дескриптор эндпоинта и проверить, что приложение действительно живо."""
    path = config.descriptor
    if not path.exists():
        raise ControlUnavailable(
            f"приложение v2rayN-Liberty не запущено: нет дескриптора {path}. "
            "Control-эндпоинт поднимает Desktop-приложение (v2rayN.Desktop) при старте; "
            "CLI/MCP работают только при запущенном приложении.",
            code="control_unavailable",
        )
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        raise ControlUnavailable(f"дескриптор {path} не читается: {exc}") from exc
    if not isinstance(data, dict):
        raise ControlUnavailable(f"дескриптор {path} повреждён: ожидался JSON-объект")

    port = data.get("port")
    if isinstance(port, bool) or not isinstance(port, int) or not 1 <= port <= 65535:
        raise ControlUnavailable(f"дескриптор {path}: некорректный port={port!r}")
    host = str(data.get("host") or "127.0.0.1")
    if host not in LOOPBACK_HOSTS:
        raise ControlUnavailable(
            f"дескриптор {path}: host={host!r} не loopback — отказываюсь отправлять токен",
            code="unsafe_descriptor",
        )
    proto = str(data.get("proto") or "http")
    if proto not in {"http", "https"}:
        raise ControlUnavailable(f"дескриптор {path}: неизвестный proto={proto!r}")

    pid = data.get("pid")
    if isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0:
        raise ControlUnavailable(f"дескриптор {path}: некорректный pid={pid!r}")
    if not _pid_alive(pid):
        raise ControlUnavailable(
            f"приложение v2rayN-Liberty не запущено (pid {pid} из {path} не существует); "
            "дескриптор устарел — перезапустите приложение",
            code="stale_descriptor",
        )

    token_file = Path(str(data.get("token_file") or config.token_file)).expanduser()
    return ControlDescriptor(
        pid=pid,
        port=port,
        proto=proto,
        host=host,
        token_file=token_file,
        started_at=data.get("started_at"),
    )


def read_token(path: Path) -> str:
    """Прочитать токен. Файл обязан быть ``0600`` (F-5): иначе токен мог утечь."""
    if not path.exists():
        raise ControlUnavailable(
            f"файл токена не найден: {path}. Он пересоздаётся при каждом старте приложения; "
            "если приложение запущено — проверьте права на каталог состояния.",
            code="token_missing",
        )
    mode = stat.S_IMODE(path.stat().st_mode)
    if mode & 0o077:
        raise ConfigError(
            f"файл токена {path} доступен группе/другим (режим {oct(mode)}); ожидается 0600. "
            "Исправьте: chmod 600 " + str(path)
        )
    token = path.read_text(encoding="utf-8").strip()
    if len(token) < 16:
        raise ControlUnavailable(f"файл токена {path} пуст или повреждён", code="token_invalid")
    return token


class ControlTransport:
    """Интерфейс транспорта; тесты подставляют фейковую реализацию."""

    def status(self) -> dict[str, Any]:
        raise NotImplementedError

    def servers(self, subid: str | None = None, filter: str | None = None) -> dict[str, Any]:
        raise NotImplementedError

    def health(self) -> dict[str, Any]:
        raise NotImplementedError

    def snapshot(self) -> dict[str, Any]:
        raise NotImplementedError

    def select(self, profile_id: str) -> dict[str, Any]:
        raise NotImplementedError

    def routing(self, profile: str) -> dict[str, Any]:
        raise NotImplementedError

    def restore(self, snapshot: Mapping[str, Any]) -> dict[str, Any]:
        raise NotImplementedError

    def test(self, ids: list[str] | None = None, kind: str = "mixed",
             wait_seconds: int | None = None) -> dict[str, Any]:
        raise NotImplementedError

    def bypass(self, *, enabled: bool, reason: str = "user") -> dict[str, Any]:
        """POST /ctl/v1/bypass (W16 §5.1): включить/выключить весь VPN-трафик."""
        raise NotImplementedError

    def bypass_status(self) -> dict[str, Any]:
        """GET /ctl/v1/bypass (W16 §5.1): статус bypass без внешнего запроса."""
        raise NotImplementedError

    def close(self) -> None:
        return None


class HttpControlTransport(ControlTransport):
    """HTTP-клиент локального control-эндпоинта."""

    def __init__(self, config: CtlConfig,
                 opener: Callable[..., Any] | None = None) -> None:
        self._config = config
        self._opener = opener or urllib.request.urlopen

    # --- низкий уровень -------------------------------------------------

    def _request(self, method: str, path: str, body: Mapping[str, Any] | None = None,
                 timeout: float | None = None) -> dict[str, Any]:
        descriptor = read_descriptor(self._config)
        token = read_token(descriptor.token_file)
        url = f"{descriptor.base_url}{path}"
        headers = {
            "Authorization": f"Bearer {token}",
            "Accept": "application/json",
        }
        data: bytes | None = None
        if body is not None:
            data = json.dumps(body, ensure_ascii=False).encode("utf-8")
            headers["Content-Type"] = "application/json"
        request = urllib.request.Request(url, data=data, headers=headers, method=method)
        effective_timeout = timeout if timeout is not None else self._config.request_timeout_s

        try:
            with self._opener(request, timeout=effective_timeout) as response:
                payload = response.read()
        except urllib.error.HTTPError as exc:
            raise _http_error_to_ctl(exc) from exc
        except (urllib.error.URLError, ConnectionError, TimeoutError, OSError) as exc:
            raise ControlUnavailable(
                f"control-эндпоинт {descriptor.host}:{descriptor.port} не отвечает ({exc}); "
                "приложение запущено? дескриптор мог устареть",
                code="endpoint_unreachable",
            ) from exc

        try:
            parsed = json.loads(payload.decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError) as exc:
            raise ApplyFailed(f"эндпоинт вернул не-JSON: {exc}") from exc
        if not isinstance(parsed, dict):
            raise ApplyFailed("эндпоинт вернул JSON не-объект")
        if parsed.get("ok") is not True:
            error_candidate = parsed.get("error")
            error: dict[str, Any] = error_candidate if isinstance(error_candidate, dict) else {}
            raise PreflightBlocked(
                str(error.get("message") or "эндпоинт вернул ok=false"),
                code=str(error.get("code") or "endpoint_error"),
                details=error.get("details"),
            )
        data_out = parsed.get("data")
        return data_out if isinstance(data_out, dict) else {}

    # --- операции -------------------------------------------------------

    def status(self) -> dict[str, Any]:
        return self._request("GET", "/status")

    def servers(self, subid: str | None = None, filter: str | None = None) -> dict[str, Any]:
        query: dict[str, str] = {}
        if subid:
            query["subid"] = subid
        if filter:
            query["filter"] = filter
        suffix = f"?{urllib.parse.urlencode(query)}" if query else ""
        return self._request("GET", f"/servers{suffix}")

    def health(self) -> dict[str, Any]:
        return self._request("GET", "/health")

    def snapshot(self) -> dict[str, Any]:
        return self._request("GET", "/snapshot")

    def select(self, profile_id: str) -> dict[str, Any]:
        return self._request("POST", "/select", {"id": profile_id})

    def routing(self, profile: str) -> dict[str, Any]:
        return self._request("POST", "/routing", {"profile": profile})

    def restore(self, snapshot: Mapping[str, Any]) -> dict[str, Any]:
        body = {
            "default_profile_id": snapshot.get("default_profile_id"),
            "manual_select_id": snapshot.get("manual_select_id"),
            "routing_id": snapshot.get("routing_id"),
        }
        return self._request("POST", "/restore", body)

    def test(self, ids: list[str] | None = None, kind: str = "mixed",
             wait_seconds: int | None = None) -> dict[str, Any]:
        body: dict[str, Any] = {"kind": kind}
        if ids:
            body["ids"] = ids
        if wait_seconds:
            body["wait_seconds"] = wait_seconds
        timeout = (wait_seconds or self._config.test_timeout_s) + 15
        return self._request("POST", "/test", body, timeout=timeout)

    def bypass(self, *, enabled: bool, reason: str = "user") -> dict[str, Any]:
        # Остановка ядра может занимать до 15 с, старт — до 30 с (§4.1/§4.2): таймаут с запасом.
        return self._request("POST", "/bypass", {"enabled": enabled, "reason": reason}, timeout=90)

    def bypass_status(self) -> dict[str, Any]:
        return self._request("GET", "/bypass", timeout=15)


def _http_error_to_ctl(exc: urllib.error.HTTPError) -> Exception:
    """Преобразовать HTTP-ошибку эндпоинта в типизированную ошибку CLI."""
    try:
        payload = exc.read()
    finally:
        exc.close()
    try:
        parsed = json.loads(payload.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError):
        parsed = {}
    error_candidate = parsed.get("error") if isinstance(parsed, dict) else None
    error: dict[str, Any] = error_candidate if isinstance(error_candidate, dict) else {}
    code = str(error.get("code") or f"http_{exc.code}")
    message = str(error.get("message") or f"эндпоинт ответил HTTP {exc.code}")
    details = error.get("details")

    if exc.code == 401:
        return ControlUnavailable(
            f"токен отвергнут ({message}). Приложение перезапускалось? Токен одноразовый — "
            "повторный запуск CLI подхватит новый файл токена.",
            code="unauthorized",
        )
    if exc.code == 403:
        return ControlUnavailable(f"эндпоинт запретил запрос: {message}", code="forbidden")
    # W16 §5.1/§5.2: у bypass-ошибок свои коды возврата, а не generic apply_failed (rc=6 на всё).
    if code == "bypass_direct_failed":
        return BypassDirectFailed(message, code=code, details=details)
    if code == "bypass_stop_failed":
        return BypassStopFailed(message, code=code, details=details)
    if code == "bypass_start_failed":
        return BypassStartFailed(message, code=code, details=details)
    if code == "bypass_health_failed_rolled_back":
        return BypassHealthRolledBack(message, code=code, details=details)
    if code == "bypass_rollback_failed":
        return BypassRollbackFailed(message, code=code, details=details)
    if code == "core_reload_failed":
        return ApplyFailed(message, code=code, details=details)
    if exc.code == 404:
        return NotFoundError(message, code=code, details=details)
    if exc.code == 409:
        return PreflightBlocked(message, code=code, details=details)
    if exc.code >= 500:
        return ApplyFailed(message, code=code, details=details)
    return PreflightBlocked(message, code=code, details=details)


class ClashApiError(Exception):
    """Clash API недоступен/ответил ошибкой; hot-switch невозможен (не фатально)."""


class ClashApiUnreachable(ClashApiError):
    """Транспорт не дотянулся до Clash API: ядро не слушает порт или порт сменился."""


class ClashApiUnauthorized(ClashApiError):
    """Clash API отверг секрет (401/403) — дескриптор устарел или ядро со старым конфигом."""


class ClashApiHttpError(ClashApiError):
    """Clash API ответил не-2xx (кроме 401/403); тело ответа сохранено в ``payload``."""

    def __init__(self, message: str, status: int, payload: Any) -> None:
        super().__init__(message)
        self.status = status
        self.payload = payload


class ClashApiClient:
    """Мини-клиент Clash API (``/proxies``) для условного hot-switch.

    Адрес и секрет либо заданы явно (тесты), либо берутся из :class:`v2rayn_ctl.clash_api.ClashApiLocator`
    при **каждом** запросе: ядро перезапустилось → дескриптор перечитан → новый порт/секрет подхвачены.
    На транспортной ошибке клиент один раз перечитывает дескриптор и повторяет запрос (G-13).
    """

    def __init__(self, base_url: str | None = None, secret: str | None = None,
                 opener: Callable[..., Any] | None = None, timeout: float = 2.0,
                 *, locator: Any = None) -> None:
        self._fixed_base_url = base_url.rstrip("/") if base_url else None
        self._fixed_secret = secret
        self._locator = locator
        self._opener = opener or urllib.request.urlopen
        self._timeout = timeout

    def endpoint(self) -> tuple[str, str | None]:
        """Текущий адрес и секрет (из дескриптора при каждом обращении, если задан locator)."""
        if self._locator is not None:
            resolved = self._locator.resolve()
            return resolved.base_url, resolved.secret
        if self._fixed_base_url is None:
            raise ClashApiError("Clash API: адрес не задан (нет ни base_url, ни locator)")
        return self._fixed_base_url, self._fixed_secret

    def _request(self, method: str, path: str,
                 body: Mapping[str, Any] | None = None, *, retry: bool = True) -> tuple[int, Any]:
        base_url, secret = self.endpoint()
        headers = {"Accept": "application/json"}
        if secret:
            headers["Authorization"] = f"Bearer {secret}"
        data = None
        if body is not None:
            data = json.dumps(body).encode("utf-8")
            headers["Content-Type"] = "application/json"
        request = urllib.request.Request(
            f"{base_url}{path}", data=data, headers=headers, method=method
        )
        try:
            with self._opener(request, timeout=self._timeout) as response:
                payload = response.read()
                return response.status, json.loads(payload) if payload else {}
        except urllib.error.HTTPError as exc:
            try:
                payload = exc.read()
                parsed = json.loads(payload) if payload else {}
            except (OSError, json.JSONDecodeError):
                parsed = {}
            finally:
                exc.close()
            if exc.code in (401, 403):
                raise ClashApiUnauthorized(
                    f"Clash API {base_url} отверг секрет (HTTP {exc.code}). "
                    "Дескриптор clash-api.json устарел или ядро работает со старым конфигом: "
                    "перезапустите ядро через приложение (v2rayn-ctl select <id> / UI), "
                    "тогда конфиг получит текущий секрет."
                ) from exc
            return exc.code, parsed
        except (urllib.error.URLError, ConnectionError, TimeoutError, OSError) as exc:
            if retry and self._locator is not None:
                # Ядро перезапустилось на другой порт: перечитываем дескриптор и пробуем ещё раз.
                self._locator.invalidate()
                return self._request(method, path, body, retry=False)
            raise ClashApiUnreachable(
                f"Clash API {base_url} недоступен: {exc}. Проверьте, что ядро запущено "
                "и дескриптор clash-api.json актуален."
            ) from exc

    def proxies(self) -> dict[str, dict[str, Any]]:
        status, payload = self._request("GET", "/proxies")
        if status != 200 or not isinstance(payload, dict):
            raise ClashApiHttpError(f"GET /proxies -> HTTP {status}", status, payload)
        proxies = payload.get("proxies")
        if not isinstance(proxies, dict):
            return {}
        return {str(name): info for name, info in proxies.items() if isinstance(info, dict)}

    def proxy(self, name: str) -> dict[str, Any]:
        status, payload = self._request("GET", f"/proxies/{urllib.parse.quote(name, safe='')}")
        if status != 200 or not isinstance(payload, dict):
            raise ClashApiHttpError(f"GET /proxies/{name} -> HTTP {status}", status, payload)
        return payload

    def select(self, group: str, name: str) -> tuple[int, Any]:
        """``PUT /proxies/{group}``; возвращает HTTP-код и тело — успех решает вызывающий.

        401/403 не возвращается кодом, а поднимает :class:`ClashApiUnauthorized`: «тихий 401» в
        hot-switch выглядел бы как «селектор не переключился» и приводил бы к лишнему рестарту.
        """
        return self._request(
            "PUT",
            f"/proxies/{urllib.parse.quote(group, safe='')}",
            {"name": name},
        )
