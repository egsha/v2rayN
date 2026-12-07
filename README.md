# v2rayN-Liberty

Форк десктоп-клиента **[v2rayN](https://github.com/2dust/v2rayN)** для Linux: аккуратный
TUN-режим, автоматический выбор быстрейшего сервера, устойчивость к сбоям и управление
из скриптов и ИИ-агентов.

> Это README **форка**: здесь — как собрать, протестировать и установить именно эту версию.
> Документация оригинального проекта (Windows/macOS, общие вопросы) — в репозитории
> [2dust/v2rayN](https://github.com/2dust/v2rayN).

## Возможности форка

- **TUN-режим без запроса пароля** — приложение работает от пользователя; привилегии
  ограничены одним systemd-юнитом `v2rayn-core.service` и узким правилом sudoers
  (только `start/stop/restart` этого юнита). Ядро — [sing-box](https://github.com/SagerNet/sing-box).
- **Соединение для всех приложений** — весь системный трафик идёт через туннель, включая
  программы, которые не умеют работать с системным прокси.
- **Автовыбор лучшего сервера** — после тестирования серверов клиент сам выбирает самый
  быстрый рабочий узел (по скорости скачивания/загрузки и задержке).
- **Надёжность** — авто-переподключение и авто-переключение при сбоях узла, периодические
  ре-тесты соединения. Kill-switch **не** включается: при сбое интернет не блокируется.
- **Control layer** — CLI и MCP-сервер для управления клиентом из скриптов и агентов:
  атомарное применение настроек, health-check, авто-откат при ошибке.
- **Авто-роутинг** — российские адреса (сайты, банки, госуслуги) идут напрямую, остальное —
  через VPN; QUIC-трафик блокируется для предсказуемости маршрутов.

## Требования

- Linux **x86_64** (разработано и проверено на Arch Linux / Omarchy; для SQLite-зависимости
  апстрима нужен glibc ≥ 2.39);
- **.NET SDK 10** (проверено на `10.0.114`) — https://dotnet.microsoft.com/download/dotnet
- `git` с поддержкой сабмодулей;
- графическая сессия — X11 или Wayland (интерфейс на Avalonia).

## Сборка из исходников

```bash
git clone --recurse-submodules -b liberty/dev https://github.com/egsha/v2rayN.git
cd v2rayN/v2rayN

dotnet publish --configuration Release --runtime linux-x64 \
  -p:PublishSingleFile=false -p:SelfContained=false \
  v2rayN.Desktop/v2rayN.Desktop.csproj
```

Готовая сборка — в `v2rayN/v2rayN.Desktop/bin/Release/net10.0/linux-x64/publish/`. Запуск:

```bash
./v2rayN/v2rayN.Desktop/bin/Release/net10.0/linux-x64/publish/v2rayN
```

> Сборка **framework-dependent**: на машине должен быть установлен .NET 10 Runtime.
> Нужен полностью автономный вариант — добавьте `-p:SelfContained=true`.

## Тесты

```bash
dotnet test --project ServiceLib.Tests/ServiceLib.Tests.csproj --configuration Release
```

## Дистрибутив (архив + контрольная сумма)

Из корня клона:

```bash
scripts/build-dist.sh
```

Результат: `dist/v2rayn-liberty-<версия>-linux-x64.tar.gz` и `dist/SHA256SUMS`
(версия берётся из `git describe`; состав архива описан в `packaging/README.md`).

## Установка в систему (с TUN-режимом)

```bash
scripts/install.sh --dry-run    # показать план, ничего не менять
sudo scripts/install.sh         # реальная установка
scripts/uninstall.sh            # удаление с восстановлением бэкапов
```

Установщик кладёт приложение в `/opt/v2rayn-liberty`, systemd-юнит — в систему, правило
sudoers — только на управление этим юнитом. Все шаги обратимы (`scripts/rollback.sh`).

## Известные грабли

1. `dotnet restore` всего solution падает на проекте `v2rayN.Windows` (`NETSDK1100`) —
   собирайте только `v2rayN.Desktop` или добавьте `-p:EnableWindowsTargeting=true`.
2. Release-конфиг по умолчанию включает `PublishSingleFile=true` — для обычной раскладки
   обязательно переопределяйте `-p:PublishSingleFile=false`.
3. `dotnet test` в этом репозитории — только с `--project` (включён раннер
   Microsoft.Testing.Platform).
4. Не забудьте `--recurse-submodules` при клоне (сабмодуль `v2rayN/GlobalHotKeys`),
   либо после клона: `git submodule update --init --recursive`.
5. Не коммитьте секреты: токены и конфиги подключений держите вне рабочего дерева —
   в `.gitignore` уже есть типовые шаблоны (`*.token`, `*.secret`, `.env`).

## Подробнее

- [BUILD.md](BUILD.md) — расширенный гайд по сборке с проверенными деталями окружения;
- `packaging/README.md` — юниты systemd, sudoers и манифесты поставки.

## Лицензия

GPL-3.0 — как у оригинального проекта (см. [LICENSE](LICENSE)).
