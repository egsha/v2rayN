#!/usr/bin/env python3
"""MCP stdio-сервер v2rayN-Liberty (R5): thin wrapper над ``v2rayn_ctl.operations``.

Транспорт MCP — stdio: по одному JSON-RPC 2.0 объекту на строку (спецификация MCP для stdio).
Здесь нет собственной логики операций: каждый tool вызывает :class:`v2rayn_ctl.operations.Operations`,
поэтому CLI и MCP ведут себя одинаково (включая snapshot/health/auto-rollback).

Регистрация в Hermes на этом этапе (W07) не выполняется — это W12.
"""

from __future__ import annotations

import json
import os
import sys
from typing import Any, Mapping, Sequence

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

from v2rayn_ctl import __version__  # noqa: E402
from v2rayn_ctl.errors import CtlError  # noqa: E402
from v2rayn_ctl.factory import build_from_environment  # noqa: E402

SERVER_NAME = "v2rayn-liberty-control"
DEFAULT_PROTOCOL_VERSION = "2024-11-05"

TOOLS: list[dict[str, Any]] = [
    {
        "name": "v2rayn_status",
        "description": (
            "Состояние v2rayN-Liberty: приложение, ядро, текущий профиль, routing, TUN, Clash API. "
            "Только чтение."
        ),
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "v2rayn_servers",
        "description": "Список серверов/профилей с задержкой и скоростями (Мбит/с). Только чтение.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "filter": {"type": "string", "description": "подстрока/регэксп по имени или адресу"},
                "subscription_id": {"type": "string", "description": "ограничить подпиской"},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "v2rayn_test",
        "description": (
            "Тест узлов: kind=ping (задержка) или mixed (ping + download + upload). "
            "Конфигурацию не меняет."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "ids": {"type": "array", "items": {"type": "string"},
                        "description": "id профилей; пусто — все узлы текущей группы"},
                "kind": {"type": "string", "enum": ["ping", "mixed", "dl", "ul"], "default": "mixed"},
                "wait_seconds": {"type": "integer", "minimum": 5, "maximum": 1800},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "v2rayn_select",
        "description": (
            "Сделать профиль текущим. Атомарно: snapshot → apply (hot-switch при наличии selector, "
            "иначе рестарт ядра) → health-check → авто-откат при провале. Возвращает applied, "
            "downtime_ms или ошибку с признаком выполненного отката."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {"profile_id": {"type": "string", "description": "id профиля"}},
            "required": ["profile_id"],
            "additionalProperties": False,
        },
    },
    {
        "name": "v2rayn_routing",
        "description": (
            "Сменить активный routing по id или имени (например «Liberty Auto»). "
            "Атомарно, с health-check и авто-откатом."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {"profile": {"type": "string"}},
            "required": ["profile"],
            "additionalProperties": False,
        },
    },
    {
        "name": "v2rayn_health",
        "description": (
            "Проверка здоровья: ядро/эндпоинт живы и есть ли связь наружу (один внешний запрос "
            "с таймаутом). Ничего не меняет; ok=false означает отсутствие связи/ядра."
        ),
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "v2rayn_clash",
        "description": (
            "Диагностика Clash API ядра: адрес и наличие секрета из дескриптора clash-api.json, "
            "проба GET /proxies и selector-группы для hot-switch. Только чтение; секрет не выводится. "
            "Ошибка clash_unauthorized означает, что ядро работает со старым секретом."
        ),
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "v2rayn_bypass",
        "description": (
            "Bypass: выключить весь VPN-трафик (on) / вернуть VPN (off) / статус (status). "
            "on — остановить ядро и снять TUN, трафик идёт напрямую (обновить подписку, выбрать сервер); "
            "off — поднять VPN и проверить связь через туннель; при провале — авто-откат в bypass. "
            "Работает и при закрытом приложении (деградированный режим: systemctl stop/start через sudo -n)."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "action": {"type": "string", "enum": ["on", "off", "status"],
                           "description": "on | off | status"},
            },
            "required": ["action"],
            "additionalProperties": False,
        },
    },
]


def _text(payload: Any) -> dict[str, Any]:
    return {"content": [{"type": "text", "text": json.dumps(payload, ensure_ascii=False, indent=2)}]}


def _require(arguments: Mapping[str, Any], name: str) -> str:
    value = arguments.get(name)
    if not isinstance(value, str) or not value.strip():
        raise ValueError(f"аргумент {name} обязателен и должен быть непустой строкой")
    return value.strip()


def _call_tool(name: str, arguments: Mapping[str, Any] | None) -> dict[str, Any]:
    """Выполнить tool. Возвращает MCP-результат; ошибки — isError=true."""
    args = dict(arguments or {})
    operations, transport = build_from_environment()
    try:
        if name == "v2rayn_status":
            return _text({"ok": True, "operation": "status", "data": operations.status()})

        if name == "v2rayn_servers":
            filter_value = args.get("filter")
            subscription_id = args.get("subscription_id")
            data = operations.servers(
                subid=str(subscription_id) if subscription_id else None,
                filter=str(filter_value) if filter_value else None,
            )
            return _text({"ok": True, "operation": "servers", "data": data})

        if name == "v2rayn_test":
            ids = args.get("ids")
            if ids is not None and not isinstance(ids, list):
                raise ValueError("ids должен быть массивом строк")
            kind = str(args.get("kind") or "mixed")
            wait_seconds = args.get("wait_seconds")
            data = operations.test(
                ids=[str(item) for item in ids] if ids else None,
                kind=kind,
                wait_seconds=int(wait_seconds) if isinstance(wait_seconds, int) else None,
            )
            return _text({"ok": True, "operation": "test", "data": data})

        if name == "v2rayn_select":
            outcome = operations.select(_require(args, "profile_id"))
            return _text(outcome.as_dict())

        if name == "v2rayn_routing":
            outcome = operations.routing(_require(args, "profile"))
            return _text(outcome.as_dict())

        if name == "v2rayn_health":
            report = operations.health()
            return _text({"ok": report.ok, "operation": "health", "report": report.as_dict()})

        if name == "v2rayn_clash":
            return _text({"ok": True, "operation": "clash", "data": operations.clash_status()})

        if name == "v2rayn_bypass":
            action = _require(args, "action")
            if action not in {"on", "off", "status"}:
                raise ValueError("action должен быть on|off|status")
            result = operations.bypass(action)
            payload: dict[str, Any] = {
                "ok": True,
                "operation": f"bypass {action}",
                "data": result.data,
            }
            if result.warning:
                payload["warning"] = result.warning
            return _text(payload)

        raise ValueError(f"неизвестный tool: {name}")
    except CtlError as exc:
        return {
            "content": [{
                "type": "text",
                "text": json.dumps({"ok": False, "error": exc.as_dict()}, ensure_ascii=False, indent=2),
            }],
            "isError": True,
        }
    except (ValueError, TypeError) as exc:
        return {
            "content": [{"type": "text",
                         "text": json.dumps({"ok": False,
                                             "error": {"code": "bad_arguments", "message": str(exc)}},
                                            ensure_ascii=False)}],
            "isError": True,
        }
    finally:
        transport.close()


def _error(message_id: Any, code: int, message: str) -> dict[str, Any]:
    return {"jsonrpc": "2.0", "id": message_id, "error": {"code": code, "message": message}}


def handle_message(message: Any) -> dict[str, Any] | None:
    """Обработать одно JSON-RPC сообщение. ``None`` — уведомление без ответа."""
    if not isinstance(message, dict) or message.get("jsonrpc") != "2.0":
        return _error(None, -32600, "invalid JSON-RPC 2.0 request")

    method = message.get("method")
    message_id = message.get("id")
    is_notification = "id" not in message

    if method == "initialize":
        requested = message.get("params", {}).get("protocolVersion") if isinstance(message.get("params"), dict) else None
        result = {
            "protocolVersion": requested if isinstance(requested, str) and requested else DEFAULT_PROTOCOL_VERSION,
            "capabilities": {"tools": {"listChanged": False}},
            "serverInfo": {"name": SERVER_NAME, "version": __version__},
        }
        return None if is_notification else {"jsonrpc": "2.0", "id": message_id, "result": result}

    if method in {"notifications/initialized", "initialized", "notifications/cancelled"}:
        return None

    if method == "ping":
        return None if is_notification else {"jsonrpc": "2.0", "id": message_id, "result": {}}

    if method == "tools/list":
        return None if is_notification else {"jsonrpc": "2.0", "id": message_id, "result": {"tools": TOOLS}}

    if method == "tools/call":
        params_raw = message.get("params")
        params: dict[str, Any] = params_raw if isinstance(params_raw, dict) else {}
        name = params.get("name")
        arguments_raw = params.get("arguments")
        arguments: dict[str, Any] = arguments_raw if isinstance(arguments_raw, dict) else {}
        if not isinstance(name, str) or not name:
            return _error(message_id, -32602, "tools/call: name is required")
        return {"jsonrpc": "2.0", "id": message_id, "result": _call_tool(name, arguments)}

    return None if is_notification else _error(message_id, -32601, f"method not found: {method}")


def serve(instream: Any | None = None, outstream: Any | None = None) -> int:
    """Читать JSON-RPC построчно и отвечать построчно (stdio-транспорт MCP)."""
    source = instream if instream is not None else sys.stdin
    sink = outstream if outstream is not None else sys.stdout
    for line in source:
        line = line.strip()
        if not line:
            continue
        try:
            message = json.loads(line)
        except json.JSONDecodeError as exc:
            response: dict[str, Any] | None = _error(None, -32700, f"parse error: {exc}")
        else:
            try:
                response = handle_message(message)
            except Exception as exc:  # noqa: BLE001 - сервер не должен падать от одного запроса
                response = _error(
                    message.get("id") if isinstance(message, dict) else None,
                    -32603,
                    f"internal error: {exc}",
                )
        if response is None:
            continue
        sink.write(json.dumps(response, ensure_ascii=False) + "\n")
        sink.flush()
    return 0


def main(argv: Sequence[str] | None = None) -> int:
    return serve()


if __name__ == "__main__":
    sys.exit(main())
