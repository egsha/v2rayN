# tools/ — control layer v2rayN-Liberty (R5)

Тонкий слой управления поверх локального control-эндпоинта `v2rayN.Desktop` (D6, вариант B′).
Python 3.11+, только stdlib (pip не нужен). Регистрация MCP в Hermes — отдельная карточка (W12).

```
tools/
  v2rayn-ctl            # CLI (исполняемый)
  v2rayn_ctl/           # пакет: config, transport, health, operations, cli, factory
  v2rayn_mcp/server.py  # MCP stdio-сервер (JSON-RPC 2.0)
  tests/                # unittest (stdlib)
```

Приложение должно быть запущено: эндпоинт, порт и одноразовый токен оно пишет само в
`~/.local/state/v2rayN-Liberty/` (`control.json`, `ctl.token`, `0600`). Конфиг CLI —
`~/.config/v2rayN-Liberty/ctl.toml` (токена в нём нет).

```bash
./tools/v2rayn-ctl --help
./tools/v2rayn-ctl status --dry-run          # без сети и без изменений
./tools/v2rayn-ctl --json status
./tools/v2rayn-ctl select <profile-id>       # snapshot → apply → health → auto-rollback
python3 -m unittest discover -s tools/tests -v
```

Коды возврата и поведение при «откат выполнен» — `docs/control.md` проекта (рядом с `PROJECT.md`).
