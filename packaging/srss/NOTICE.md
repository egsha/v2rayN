# share/srss / packaging/srss — офлайн-комплект rule-set'ов Liberty-«Auto»

Эти файлы — **бинарные rule-set'ы sing-box** (`.srs`, формат `SRS` v1) для профиля
Liberty-«Auto». Они вендорены в репозиторий карточкой W08-F (дефект G-07), чтобы
маршрутизация «RU-сайты напрямую, остальное через VPN» работала **на холодном старте
и без сети**: без локальных файлов генератор подставляет remote-URL, а загрузка идёт
через `detour = proxy` — то есть до первого подключения «Auto» фактически превращается
в «всё через VPN».

## Источник

| | |
|---|---|
| Репозиторий | <https://github.com/2dust/sing-box-rules> (ветка `rule-set-geosite`) |
| Коммит на момент вендоринга | `cce0f5599c70013ac6daea17f7d11bb289d057a1` (2026-12-06T06:00:11Z) |
| Формируется из | <https://github.com/Loyalsoldier/v2ray-rules-dat> (**GPL-3.0**), ежедневная пересборка |
| Почему этот источник | это значение `Global.SingboxRulesetUrl` по умолчанию, т.е. ровно тот URL, который подставил бы сам генератор |
| Зеркало | Russia-пресет (`Global.SingboxRulesetSources[1]`, `runetfreedom/russia-v2ray-rules-dat`) отдаёт те же 6 файлов **байт-в-байт** (sha256 совпадают, проверено HTTP-запросом 2026-12-06) |

## Лицензия

Исходные данные — GPL-3.0 (`Loyalsoldier/v2ray-rules-dat`); проект v2rayN-Liberty тоже
распространяется под GPL-3.0 (`repo/LICENSE`), поэтому вендоринг совместим. У самого
`2dust/sing-box-rules` отдельного файла лицензии нет: репозиторий лишь пересобирает
GPL-3.0-данные в бинарный формат sing-box и прямо указывает upstream в README.
Атрибуция upstream сохранена в этом файле и в `docs/reports/07a-srs-vendor.md`.

## Проверка и обновление

```bash
# целостность локального комплекта (офлайн, без сети)
scripts/prefetch-srss.sh --verify

# что изменилось на источнике (сеть, только чтение)
scripts/prefetch-srss.sh --check

# обновить комплект и переписать sha256/размеры в packaging/srs-manifest.json
scripts/prefetch-srss.sh --update
```

`sha256`, размеры и HTTP-статусы каждого файла зафиксированы в
`packaging/srs-manifest.json` (`files[].sha256`, `files[].size`) — это единственный
источник истины для сборки дистрибутива (`scripts/build-dist.sh` падает, если файл
не совпал с манифестом) и для установки (`scripts/install.sh` кладёт комплект в
`~/.local/share/v2rayN-Liberty/bin/srss/`, где его ищет `SingboxRulesetService`).

При обновлении правил при эксплуатации приложение умеет обновлять SRS само
(GeoFiles-update); `scripts/prefetch-srss.sh` — резервный путь для офлайн-установок
и для CI-сборки дистрибутива.
