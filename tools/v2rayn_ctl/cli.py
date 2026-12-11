"""CLI ``tools/v2rayn-ctl``: тонкая обёртка над :mod:`v2rayn_ctl.operations`.

Коды возврата (стабильный контракт, см. docs/control.md):

===  ==========================================================
0    успех
1    ошибка конфигурации / внутренняя ошибка
2    неверные аргументы (argparse)
3    health-check после apply провалился, снапшот откатан
4    отказ preflight: ничего не изменено
5    control-эндпоинт недоступен (приложение не запущено)
6    применение не удалось (снапшот откатан либо откат не требовался)
7    откат не подтверждён — нужно ручное вмешательство
8    ``health`` показал отсутствие связи/ядра (ничего не менялось)
9    Clash API недоступен: нет/устарел дескриптор, нет секрета, API не отвечает или отвергло
     секрет (``error.code`` = ``clash_descriptor_missing`` | ``clash_descriptor_stale`` |
     ``clash_descriptor_insecure`` | ``clash_descriptor_invalid`` | ``clash_secret_missing`` |
     ``clash_unauthorized`` | ``clash_unreachable``)
===  ==========================================================
"""

from __future__ import annotations

import argparse
import json
import sys
from typing import Any, Sequence

from . import __version__
from .config import CtlConfig, load_config
from .errors import CtlError
from .factory import build_operations
from .operations import OperationOutcome, Operations
from .transport import HttpControlTransport

DESCRIPTION = (
    "Управление v2rayN-Liberty (R5): status/servers/test/select/routing/health. "
    "Изменяющие операции атомарны: snapshot → apply → health-check → auto-rollback."
)

EPILOG = """\
примеры:
  v2rayn-ctl status                     # состояние ядра/профиля/routing (JSON: --json)
  v2rayn-ctl health                     # ядро живо и есть ли связь наружу
  v2rayn-ctl clash                      # адрес/секрет Clash API из дескриптора + проба
  v2rayn-ctl select <profile-id>        # hot-switch, иначе рестарт ядра + откат при провале
  v2rayn-ctl routing "Liberty Auto"     # смена routing по имени или id
  v2rayn-ctl test --kind ping           # пинг всех узлов текущей группы
  v2rayn-ctl status --dry-run           # что будет сделано, без сети и без изменений

коды возврата: 0 ok, 1 config/internal, 2 usage, 3 health→rollback, 4 preflight,
5 app not running, 6 apply failed, 7 rollback failed, 8 unhealthy (health),
9 clash api unavailable (descriptor/secret/401).
"""


def _add_common_options(target: argparse.ArgumentParser, *, suppress_defaults: bool) -> None:
    """Общие опции и на верхнем уровне, и у подкоманд.

    ``status --dry-run`` (опция после команды) обязана работать так же, как
    ``--dry-run status``; при этом значение, заданное до команды, не должно затираться
    дефолтом подкоманды — поэтому у подкоманд ``default=SUPPRESS``.
    """
    default = argparse.SUPPRESS if suppress_defaults else False
    target.add_argument("--json", action="store_true", default=default,
                        help="машиночитаемый вывод (JSON в stdout)")
    target.add_argument("--dry-run", action="store_true", default=default,
                        help="показать план и конфигурацию, не обращаясь к сети и ничего не меняя")
    target.add_argument("--config", metavar="PATH", default=argparse.SUPPRESS if suppress_defaults else None,
                        help="путь к ctl.toml (по умолчанию ~/.config/v2rayN-Liberty/ctl.toml)")
    target.add_argument("-v", "--verbose", action="store_true", default=default,
                        help="подробности ошибок")


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="v2rayn-ctl",
        description=DESCRIPTION,
        epilog=EPILOG,
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    _add_common_options(parser, suppress_defaults=False)
    parser.add_argument("--version", action="version", version=f"v2rayn-ctl {__version__}")

    sub = parser.add_subparsers(dest="command", required=True, metavar="КОМАНДА")

    def add_command(name: str, help_text: str, **kwargs: Any) -> argparse.ArgumentParser:
        subparser = sub.add_parser(name, help=help_text, **kwargs)
        _add_common_options(subparser, suppress_defaults=True)
        return subparser

    add_command("status", "состояние приложения, ядра, профиля, routing, Clash API")

    servers = add_command("servers", "список серверов/профилей")
    servers.add_argument("--filter", help="подстрока/регэксп по имени или адресу")
    servers.add_argument("--sub-id", dest="sub_id", help="ограничить подпиской")

    test = add_command("test", "тест узлов: ping | mixed (download+upload)")
    test.add_argument("--id", dest="ids", action="append", help="id профиля (можно повторять)")
    test.add_argument("--kind", choices=["ping", "mixed", "dl", "ul"], default="mixed",
                      help="ping = задержка; mixed/dl/ul = ping + download + upload")
    test.add_argument("--wait", type=int, metavar="SECONDS", help="лимит ожидания (5..1800)")

    select = add_command("select", "выбрать профиль (атомарно, с откатом)")
    select.add_argument("profile_id", help="id профиля (см. v2rayn-ctl servers)")

    routing = add_command("routing", "сменить routing (атомарно, с откатом)")
    routing.add_argument("profile", help="id или имя routing-профиля, например «Liberty Auto»")

    add_command("health", "проверить ядро и связь наружу (без изменений)")

    add_command("clash", "диагностика Clash API: адрес/секрет из дескриптора + проба (без изменений)")

    bypass = add_command("bypass", "выключить весь VPN-трафик (on) / вернуть VPN (off) / статус (status)")
    bypass.add_argument("action", choices=["on", "off", "status"],
                        help="on — остановить ядро/TUN и пустить трафик напрямую; "
                             "off — вернуть VPN (Reload + health + откат при провале); "
                             "status — только чтение")

    add_command("version", "версия CLI")

    return parser


def _make_operations(config: CtlConfig) -> tuple[Operations, HttpControlTransport]:
    return build_operations(config)


def _descriptor_probe(config: CtlConfig) -> dict[str, Any]:
    """Безопасная (без сети) сводка о дескрипторе/токене для --dry-run."""
    descriptor: Any = None
    error: str | None = None
    if config.descriptor.exists():
        try:
            descriptor = json.loads(config.descriptor.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError) as exc:
            error = f"дескриптор не читается: {exc}"
    return {
        "descriptor_present": config.descriptor.exists(),
        "descriptor": descriptor,
        "descriptor_error": error,
        "token_present": config.token_file.exists(),
    }


def _dry_run_payload(args: argparse.Namespace, config: CtlConfig) -> dict[str, Any]:
    command = args.command
    plans = {
        "status": "GET /ctl/v1/status (в --dry-run сеть не используется: только конфиг и дескриптор)",
        "servers": "GET /ctl/v1/servers",
        "test": "POST /ctl/v1/test (тест узлов не меняет конфигурацию)",
        "select": "snapshot → POST /ctl/v1/select → health-check → при провале POST /ctl/v1/restore",
        "routing": "snapshot → POST /ctl/v1/routing → health-check → при провале POST /ctl/v1/restore",
        "health": "GET /ctl/v1/health + один внешний запрос health.url",
        "clash": "чтение clash-api.json (адрес+секрет) + GET Clash API /proxies; ничего не меняется",
        "version": "вывод версии",
    }
    payload: dict[str, Any] = {
        "ok": True,
        "dry_run": True,
        "operation": command,
        "plan": plans.get(command, "нет плана"),
        "config": config.public_dict(),
        "transport": _descriptor_probe(config),
        "changed": False,
    }
    if command == "select":
        payload["profile_id"] = args.profile_id
    elif command == "routing":
        payload["routing"] = args.profile
    elif command == "test":
        payload["ids"] = args.ids or []
        payload["kind"] = args.kind
    elif command == "servers":
        payload["filter"] = args.filter
        payload["sub_id"] = args.sub_id
    return payload


# --- человекочитаемый вывод ---------------------------------------------


def _format_status(data: dict[str, Any]) -> str:
    app = data.get("app") or {}
    core = data.get("core") or {}
    tun = data.get("tun") or {}
    profile = data.get("current_profile") or {}
    routing = data.get("routing") or {}
    clash = data.get("clash_api") or {}
    lines = [
        f"приложение: pid {app.get('pid')}, версия {app.get('version')}",
        f"ядро: {'работает' if core.get('running') else 'остановлено'} "
        f"({core.get('profile_core_type') or core.get('app_core_type') or '?'}, "
        f"{'systemd-служба' if core.get('service_active') else 'процесс приложения'})",
        f"профиль: {profile.get('remarks') or '—'} [{profile.get('id') or '—'}], "
        f"core={profile.get('core_type') or '?'}",
        f"routing: {routing.get('remarks') or '—'} [{routing.get('id') or '—'}]",
        f"TUN: {'вкл' if tun.get('enabled') else 'выкл'}"
        + (f", канал заблокирован: {tun.get('blocked_reason')}" if tun.get("blocked_reason") else ""),
        f"Clash API: {'доступен' if clash.get('reachable') else 'недоступен'} "
        f"({clash.get('host')}:{clash.get('port')}), auth={clash.get('auth') or '?'}, "
        f"secret={'есть' if clash.get('secret_present') else 'нет'}",
    ]
    return "\n".join(lines)


def _format_clash(data: dict[str, Any]) -> str:
    endpoint = data.get("endpoint") or {}
    lines = [
        f"Clash API: {endpoint.get('base_url')} "
        f"({'доступен' if data.get('reachable') else 'недоступен'}, auth={data.get('auth')})",
        f"  адрес из: {endpoint.get('source')} ({endpoint.get('descriptor') or '—'})",
        f"  секрет: {'есть' if endpoint.get('secret_present') else 'НЕТ'}, "
        f"pid владельца: {endpoint.get('pid') or '—'}, started_at: {endpoint.get('started_at') or '—'}",
        f"  прокси: {data.get('proxies')}, selector-групп: {len(data.get('selectors') or {})}",
    ]
    for name, info in (data.get("selectors") or {}).items():
        lines.append(f"    {name}: now={info.get('now')} (узлов {info.get('members')})")
    return "\n".join(lines)


def _format_servers(data: dict[str, Any]) -> str:
    servers = data.get("servers") or []
    if not servers:
        return "серверов нет"
    lines = [f"серверов: {len(servers)}"]
    for server in servers:
        marker = "*" if server.get("is_current") else " "
        lines.append(
            f"{marker} {server.get('id')}  {server.get('remarks')}  "
            f"delay={server.get('delay_ms')}ms  dl={server.get('dl_mbps')}Mbit/s  "
            f"ul={server.get('ul_mbps')}Mbit/s  core={server.get('core_type')}"
        )
    return "\n".join(lines)


def _format_test(data: dict[str, Any]) -> str:
    lines = [
        f"тест {data.get('kind')}: {data.get('duration_ms')} мс"
        + (" (лимит времени исчерпан)" if data.get("timed_out") else "")
    ]
    for result in data.get("results") or []:
        lines.append(
            f"  {result.get('id')}  {result.get('remarks')}  state={result.get('state')}  "
            f"delay={result.get('delay_ms')}ms  dl={result.get('dl_mbps')}Mbit/s  "
            f"ul={result.get('ul_mbps')}Mbit/s"
        )
    return "\n".join(lines)


def _format_health(report: dict[str, Any]) -> str:
    local = report.get("local") or {}
    external = report.get("external") or {}
    lines = [f"health: {'OK' if report.get('ok') else 'FAIL'}"
             + (f" — {report.get('reason')}" if report.get("reason") else "")]
    lines.append(
        f"  локально: app_alive={local.get('app_alive')}, core_running={local.get('core_running')}, "
        f"service_active={local.get('service_active')}, proxy_listening={local.get('proxy_listening')}"
    )
    if external:
        lines.append(
            f"  наружу: {external.get('url')} -> "
            + (f"HTTP {external.get('status')}" if external.get("status") else f"ошибка: {external.get('error')}")
            + f" за {external.get('elapsed_ms')} мс"
        )
    return "\n".join(lines)


def _format_outcome(outcome: OperationOutcome) -> str:
    lines = [
        f"{outcome.operation}: {outcome.applied} (changed={outcome.changed})"
        + (f" — {outcome.message}" if outcome.message else "")
    ]
    downtime = outcome.data.get("downtime_ms")
    if downtime is not None:
        lines.append(f"  разрыв при рестарте ядра: {downtime} мс (целевой замер — W13)")
    hot = outcome.data.get("hot_switch")
    if isinstance(hot, dict):
        lines.append(f"  hot-switch: {hot}")
    if outcome.health:
        lines.append("  health: OK (ядро живо, связь наружу есть)")
    return "\n".join(lines)


def _format_bypass(action: str, data: dict[str, Any], warning: str | None = None) -> str:
    """Человекочитаемый итог bypass: состояние, ядро/TUN, прямой путь, что делать дальше."""
    bypass = data.get("bypass") or {}
    core = data.get("core") or {}
    tun = data.get("tun") or {}
    direct = data.get("direct") or {}
    tunnel = data.get("tunnel") or {}
    enabled = bool(bypass.get("enabled"))

    if action == "status":
        head = ("bypass: ВКЛЮЧЁН — VPN выключен, трафик напрямую"
                if enabled else "bypass: выключен — VPN работает штатно")
    elif action == "on":
        head = "bypass on: ВКЛЮЧЁН — ядро остановлено, трафик идёт напрямую"
    else:
        head = "bypass off: ВЫКЛЮЧЕН — VPN вернулся (ядро и TUN подняты)"

    lines = [head]
    if bypass.get("since"):
        lines.append(f"  с {bypass.get('since')}, source={bypass.get('source')}, reason={bypass.get('reason')}")
    lines.append(
        f"  ядро: служба {'active' if core.get('service_active') else 'inactive'}, "
        f"running={core.get('running')}, TUN={'есть' if tun.get('present') else 'нет'}"
    )
    if data.get("iface"):
        lines.append(f"  интерфейс: {data['iface']}")
    if direct:
        lines.append(
            f"  прямой интернет: {'OK' if direct.get('ok') else 'НЕТ'}"
            + (f", IP {direct.get('exit_ip')}" if direct.get("exit_ip") else "")
            + (f", DNS {'ok' if direct.get('dns_ok') else 'FAIL'}" if "dns_ok" in direct else "")
            + (f" — {direct.get('error')}" if direct.get("error") else "")
        )
    if tunnel:
        lines.append(
            f"  через туннель: {'OK' if tunnel.get('ok') else 'НЕТ'}"
            + (f", exit-IP {tunnel.get('exit_ip')}" if tunnel.get("exit_ip") else "")
        )
    lines.append(f"  режим: {data.get('mode') or 'app'}")
    if action == "on":
        lines.append("→ обновите подписку/выберите сервер и верните VPN: v2rayn-ctl bypass off")
    elif action == "off":
        lines.append("→ дальше: v2rayn-ctl health / v2rayn-ctl status")
    if warning:
        lines.append(f"! {warning}")
    return "\n".join(lines)


def _format_bypass_dry(action: str, data: dict[str, Any]) -> str:
    lines = [
        f"DRY-RUN bypass {action}: {data.get('mode')} (приложение "
        f"{'живо' if (data.get('app') or {}).get('alive') else 'не запущено'})",
        f"  файл состояния: {data.get('state_file')} (enabled={(data.get('state') or {}).get('enabled')})",
    ]
    for step in data.get("steps") or []:
        lines.append(f"  · {step}")
    lines.append("  ничего не изменено, сеть не использовалась")
    return "\n".join(lines)


def _format_dry_run(payload: dict[str, Any]) -> str:
    transport = payload.get("transport") or {}
    lines = [
        f"DRY-RUN {payload.get('operation')}: {payload.get('plan')}",
        f"  конфиг: {payload['config']['config_path']} ({payload['config']['config_source']})",
        f"  дескриптор: {payload['config']['descriptor']} "
        f"({'есть' if transport.get('descriptor_present') else 'нет'})",
        f"  токен: {payload['config']['token_file']} "
        f"({'есть' if transport.get('token_present') else 'нет'})",
        "  ничего не изменено, сеть не использовалась",
    ]
    return "\n".join(lines)


# --- запуск --------------------------------------------------------------


def _emit(payload: dict[str, Any], json_mode: bool, human: str) -> None:
    if json_mode:
        print(json.dumps(payload, ensure_ascii=False, indent=2, sort_keys=False))
    else:
        print(human)


def _emit_error(exc: CtlError, json_mode: bool, verbose: bool) -> None:
    payload = {"ok": False, "error": exc.as_dict()}
    if json_mode:
        print(json.dumps(payload, ensure_ascii=False, indent=2))
        return
    print(f"{exc.code}: {exc.message}", file=sys.stderr)
    if verbose and exc.details is not None:
        print(json.dumps(exc.details, ensure_ascii=False, indent=2), file=sys.stderr)


def _run(args: argparse.Namespace, json_mode: bool) -> int:
    config = load_config(args.config)

    # W16: у bypass свой план — он не «общий dry-run», а реальный список шагов без изменений.
    if args.command == "bypass" and args.dry_run:
        operations, transport = _make_operations(config)
        try:
            result = operations.bypass(args.action, dry_run=True)
        finally:
            transport.close()
        payload = {"ok": True, "dry_run": True, "operation": f"bypass {args.action}",
                   "data": result.data}
        _emit(payload, json_mode, _format_bypass_dry(args.action, result.data))
        return 0

    if args.dry_run:
        payload = _dry_run_payload(args, config)
        _emit(payload, json_mode, _format_dry_run(payload))
        return 0

    if args.command == "version":
        payload = {"ok": True, "version": __version__, "protocol": "ctl/v1"}
        _emit(payload, json_mode, f"v2rayn-ctl {__version__} (протокол ctl/v1)")
        return 0

    operations, transport = _make_operations(config)
    try:
        command = args.command
        if command == "status":
            data = operations.status()
            payload = {"ok": True, "operation": "status", "data": data}
            _emit(payload, json_mode, _format_status(data))
            return 0

        if command == "servers":
            data = operations.servers(subid=args.sub_id, filter=args.filter)
            payload = {"ok": True, "operation": "servers", "data": data}
            _emit(payload, json_mode, _format_servers(data))
            return 0

        if command == "test":
            data = operations.test(ids=args.ids, kind=args.kind, wait_seconds=args.wait)
            payload = {"ok": True, "operation": "test", "data": data}
            _emit(payload, json_mode, _format_test(data))
            return 0

        if command == "health":
            report = operations.health()
            payload = {"ok": report.ok, "operation": "health", "report": report.as_dict()}
            if not report.ok:
                payload["error"] = {
                    "code": "unhealthy",
                    "message": report.reason or "health-check не прошёл",
                }
            _emit(payload, json_mode, _format_health(report.as_dict()))
            return 0 if report.ok else 8

        if command == "clash":
            data = operations.clash_status()
            payload = {"ok": True, "operation": "clash", "data": data}
            _emit(payload, json_mode, _format_clash(data))
            return 0

        if command == "select":
            outcome = operations.select(args.profile_id)
            _emit(outcome.as_dict(), json_mode, _format_outcome(outcome))
            return 0

        if command == "routing":
            outcome = operations.routing(args.profile)
            _emit(outcome.as_dict(), json_mode, _format_outcome(outcome))
            return 0

        if command == "bypass":
            result = operations.bypass(args.action)
            payload = {"ok": True, "operation": f"bypass {args.action}", "data": result.data}
            if result.warning:
                payload["warning"] = result.warning
            _emit(payload, json_mode, _format_bypass(args.action, result.data, result.warning))
            # rc=8: `on` выполнено, но прямой интернет/DNS не отвечает (bypass остаётся включён).
            direct = result.data.get("direct")
            if args.action == "on" and isinstance(direct, dict) and direct.get("ok") is False:
                return 8
            return 0

        raise CtlError(f"неизвестная команда: {command}")
    finally:
        transport.close()


def main(argv: Sequence[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    json_mode = bool(getattr(args, "json", False))
    try:
        return _run(args, json_mode)
    except CtlError as exc:
        _emit_error(exc, json_mode, bool(args.verbose))
        return exc.exit_code
    except KeyboardInterrupt:
        print("прервано", file=sys.stderr)
        return 130
    except Exception as exc:  # noqa: BLE001 - CLI обязан вернуть код, а не traceback
        if args.verbose:
            raise
        print(f"внутренняя ошибка: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
