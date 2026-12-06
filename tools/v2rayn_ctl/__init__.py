"""v2rayN-Liberty control layer (R5): CLI и MCP поверх локального control-эндпоинта форка.

Python 3, только stdlib. Архитектура — B′ (D6, редакция 3): Desktop-форк владеет логикой и
поднимает loopback-эндпоинт (127.0.0.1 + Bearer-токен), а этот пакет — тонкий клиент:

* :mod:`v2rayn_ctl.transport` — HTTP-транспорт к эндпоинту и Clash API;
* :mod:`v2rayn_ctl.health` — проверка «ядро живо + наружу есть связь»;
* :mod:`v2rayn_ctl.operations` — обёртка ``snapshot → apply → health-check → auto-rollback``;
* :mod:`v2rayn_ctl.cli` — CLI ``tools/v2rayn-ctl``;
* ``tools/v2rayn_mcp/server.py`` — MCP stdio-сервер (тонкая обёртка над operations).
"""

__version__ = "1.0.0"
