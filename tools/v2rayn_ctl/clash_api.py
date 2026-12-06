"""Адрес и секрет Clash API ядра (G-13): дескриптор — основной источник, status — запасной.

Порт Clash API **не константа**: приложение берёт первый свободный от `localPort + 5` и добавляет
`+1` при включённом TUN (`AppManager.StatePort2`), поэтому снаружи адрес можно узнать только из
дескриптора `~/.local/state/v2rayN-Liberty/clash-api.json` (0600). Там же лежит `secret`, который
ядро требует заголовком `Authorization: Bearer <secret>`: без него любой локальный процесс мог
читать соединения и переключать узлы (T3).

Правила, которые здесь зафиксированы:

* адрес и секрет читаются из файла при каждом обращении (кэш сбрасывается по mtime/size/inode) —
  ядро перезапустилось и порт сменился, CLI обязан это увидеть;
* устаревший дескриптор (pid мёртв) — ошибка, а не «попробуем всё равно»;
* файл, доступный группе/другим, не используется: секрет мог утечь;
* секрет никогда не попадает в вывод (только `secret_present`), чтобы `--json` и логи не были
  каналом утечки.
"""

from __future__ import annotations

import json
import os
import stat
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable, Mapping

from .config import CtlConfig
from .errors import (
    ClashApiUnavailable,
    ClashDescriptorInsecure,
    ClashDescriptorInvalid,
    ClashDescriptorMissing,
    ClashDescriptorStale,
    ClashSecretMissing,
    ClashUnauthorized,
)

LOOPBACK_HOSTS = {"127.0.0.1", "localhost", "::1"}
MIN_SECRET_LENGTH = 32
_SECRET_ALPHABET = set("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_")


def _pid_alive(pid: int | None) -> bool:
    if not pid or pid <= 0:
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


def _mode_is_private(mode: int) -> bool:
    return not mode & 0o077


def _valid_secret(secret: Any) -> bool:
    return (
        isinstance(secret, str)
        and len(secret) >= MIN_SECRET_LENGTH
        and set(secret) <= _SECRET_ALPHABET
    )


@dataclass(frozen=True)
class ClashApiEndpoint:
    """Разрешённый адрес Clash API. ``secret`` наружу (в JSON/логи) не выводится."""

    host: str
    port: int
    secret: str | None
    source: str  # descriptor | status
    pid: int | None = None
    started_at: str | None = None
    descriptor: Path | None = None

    @property
    def base_url(self) -> str:
        return f"http://{self.host}:{self.port}"

    def public_dict(self) -> dict[str, Any]:
        return {
            "host": self.host,
            "port": self.port,
            "base_url": self.base_url,
            "source": self.source,
            "secret_present": bool(self.secret),
            "pid": self.pid,
            "started_at": self.started_at,
            "descriptor": str(self.descriptor) if self.descriptor else None,
        }

    def client_info(self) -> dict[str, Any]:
        """Данные для фабрики клиента (внутреннее использование, содержит секрет)."""
        return {"host": self.host, "port": self.port, "secret": self.secret, "source": self.source}


def _signature(path: Path) -> tuple[int, int, int] | None:
    try:
        info = path.stat()
    except OSError:
        return None
    return (info.st_mtime_ns, info.st_size, info.st_ino)


class ClashApiLocator:
    """Читает дескриптор Clash API и перечитывает его при изменении (ядро перезапустилось).

    ``status_reader`` — необязательный callable, возвращающий ответ ``GET /ctl/v1/status``:
    используется только как запасной источник адреса, когда дескриптора нет (вариант «а» G-13).
    """

    def __init__(
        self,
        config: CtlConfig,
        *,
        status_reader: Callable[[], Mapping[str, Any]] | None = None,
    ) -> None:
        self._config = config
        self._status_reader = status_reader
        self._cached: ClashApiEndpoint | None = None
        self._cached_signature: tuple[int, int, int] | None = None

    @property
    def descriptor(self) -> Path:
        return self._config.clash_api_descriptor

    def invalidate(self) -> None:
        """Забыть прочитанное: следующее обращение перечитает файл (порт/секрет могли смениться)."""
        self._cached = None
        self._cached_signature = None

    def resolve(self, *, status_hint: Mapping[str, Any] | None = None) -> ClashApiEndpoint:
        """Вернуть актуальный адрес и секрет.

        Порядок: дескриптор (основной) → status (запасной, только адрес). Ошибки типизированы:
        ``clash_descriptor_missing`` / ``clash_descriptor_stale`` / ``clash_descriptor_insecure`` /
        ``clash_descriptor_invalid`` / ``clash_secret_missing``.
        """
        path = self.descriptor
        signature = _signature(path)
        cached = self._cached
        if (
            cached is not None
            and signature is not None
            and signature == self._cached_signature
            and _pid_alive(cached.pid)
        ):
            return cached

        endpoint = self._read_descriptor(path)
        if endpoint is None:
            endpoint = self._from_status(status_hint)

        self._cached = endpoint
        self._cached_signature = signature
        return endpoint

    # --- источники ------------------------------------------------------

    def _read_descriptor(self, path: Path) -> ClashApiEndpoint | None:
        if not path.exists():
            return None
        try:
            info = path.stat()
            data = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError) as exc:
            raise ClashDescriptorInvalid(
                f"дескриптор Clash API {path} не читается: {exc}. "
                "Файл пишет приложение v2rayN-Liberty при старте; проверьте права на каталог состояния."
            ) from exc
        if not isinstance(data, dict):
            raise ClashDescriptorInvalid(f"дескриптор Clash API {path} повреждён: ожидался JSON-объект")

        if not _mode_is_private(stat.S_IMODE(info.st_mode)):
            raise ClashDescriptorInsecure(
                f"дескриптор Clash API {path} доступен группе/другим "
                f"(режим {oct(stat.S_IMODE(info.st_mode))}); ожидается 0600 — секрет мог утечь. "
                f"Исправьте: chmod 600 {path}"
            )

        host = str(data.get("host") or "127.0.0.1")
        if host not in LOOPBACK_HOSTS:
            raise ClashDescriptorInsecure(
                f"дескриптор Clash API {path}: host={host!r} не loopback — отказываюсь отправлять секрет",
                code="clash_descriptor_unsafe",
            )

        port = data.get("port")
        if isinstance(port, bool) or not isinstance(port, int) or not 1 <= port <= 65535:
            raise ClashDescriptorInvalid(f"дескриптор Clash API {path}: некорректный port={port!r}")

        pid = data.get("pid")
        if pid is not None and (isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0):
            raise ClashDescriptorInvalid(f"дескриптор Clash API {path}: некорректный pid={pid!r}")
        if pid is not None and not _pid_alive(pid):
            raise ClashDescriptorStale(
                f"дескриптор Clash API {path} устарел: pid {pid} не существует "
                "(приложение v2rayN-Liberty не запущено или было перезапущено). "
                "Запустите приложение и повторите."
            )

        secret = data.get("secret")
        if not _valid_secret(secret):
            raise ClashSecretMissing(
                f"в дескрипторе Clash API {path} нет корректного секрета (secret={secret!r}). "
                "Ядро запущено без секрета или конфиг старее G-13 — перезапустите ядро через "
                "приложение (v2rayn-ctl select <id> или рестарт в UI), чтобы конфиг получил секрет."
            )

        return ClashApiEndpoint(
            host=host,
            port=port,
            secret=secret,
            source="descriptor",
            pid=pid,
            started_at=data.get("started_at"),
            descriptor=path,
        )

    def _from_status(self, status_hint: Mapping[str, Any] | None) -> ClashApiEndpoint:
        status: Mapping[str, Any] | None = status_hint
        status_error: Exception | None = None
        if status is None and self._status_reader is not None:
            try:
                status = self._status_reader()
            except Exception as exc:  # noqa: BLE001 - status недоступен: сообщаем про дескриптор
                status_error = exc
                status = None
        if status is None:
            raise ClashDescriptorMissing(
                f"нет дескриптора Clash API {self.descriptor}, и control-эндпоинт недоступен "
                f"({status_error or 'status не запрашивался'}). Дескриптор пишет приложение при старте (G-13)."
            )
        clash = (status or {}).get("clash_api") or {}
        port = clash.get("port")
        if isinstance(port, bool) or not isinstance(port, int) or not 1 <= port <= 65535:
            raise ClashDescriptorMissing(
                f"нет дескриптора Clash API {self.descriptor}, и в status-эндпоинте нет адреса "
                "(clash_api.port пуст) — ядро не запускалось. Запустите v2rayN.Desktop и ядро."
            )
        host = str(clash.get("host") or "127.0.0.1")
        if host not in LOOPBACK_HOSTS:
            raise ClashDescriptorInsecure(
                f"status вернул не-loopback адрес Clash API host={host!r} — отказываюсь"
            )
        if clash.get("secret_present") is True:
            raise ClashDescriptorMissing(
                f"адрес Clash API известен из status ({host}:{port}), но секрет есть только в дескрипторе "
                f"{self.descriptor}, которого нет. Проверьте права на каталог состояния "
                f"{self.descriptor.parent} и версию приложения (G-13)."
            )
        # Ядро без секрета (старый конфиг): адрес есть, секрета нет. Явно помечаем источник.
        return ClashApiEndpoint(
            host=host,
            port=port,
            secret=None,
            source="status",
            pid=None,
            started_at=None,
            descriptor=None,
        )


def translate_clash_error(exc: Exception) -> ClashApiUnavailable:
    """Преобразовать ошибку Clash API в типизированную ошибку CLI (код возврата 9)."""
    from .transport import ClashApiUnauthorized, ClashApiUnreachable

    if isinstance(exc, ClashApiUnauthorized):
        return ClashUnauthorized(str(exc))
    if isinstance(exc, ClashApiUnreachable):
        return ClashApiUnavailable(str(exc), code="clash_unreachable")
    return ClashApiUnavailable(str(exc), code="clash_api_error")
