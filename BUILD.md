# Сборка v2rayN-Liberty (Linux, из исходников)

Форк [2dust/v2rayN](https://github.com/2dust/v2rayN), в котором живёт ветка **`liberty/*`** —
кастомный Linux-клиент (TUN, автовыбор серверов, speed-тесты, control layer).
Рабочая ветка: **`liberty/dev`**. В `master` коммитить нельзя — это зеркало апстрима.

## Что понадобится

- Linux **x64** (проверено на Arch/Omarchy; для апстримной SQLite нужен glibc ≥ 2.39);
- **.NET SDK 10** (проверено на `10.0.114`) — https://dotnet.microsoft.com/download
- `git` (с поддержкой сабмодулей);
- графическая сессия (X11/Wayland) — приложение на Avalonia.

## Сборка

```bash
git clone --recurse-submodules -b liberty/dev https://github.com/egsha/v2rayN.git
cd v2rayN/v2rayN

dotnet publish --configuration Release --runtime linux-x64 \
  -p:PublishSingleFile=false -p:SelfContained=false \
  v2rayN.Desktop/v2rayN.Desktop.csproj
```

Готовое приложение — в `v2rayN/v2rayN.Desktop/bin/Release/net10.0/linux-x64/publish/`,
запуск: `./publish/v2rayN`.

> Сборка **framework-dependent** (`SelfContained=false`): на целевой машине нужен .NET 10 Runtime.
> Нужен полностью автономный вариант — добавьте `-p:SelfContained=true`.

## Тесты

```bash
dotnet test --project ServiceLib.Tests/ServiceLib.Tests.csproj --configuration Release
```

(Раннер — Microsoft.Testing.Platform, см. `global.json`; поэтому обязателен синтаксис `--project`.)

## Дистрибутив (tar.gz + SHA256SUMS)

Из корня клона:

```bash
scripts/build-dist.sh
```

Результат: `dist/v2rayn-liberty-<version>-linux-x64.tar.gz`
(версия — `git describe --tags --always`; состав архива — `packaging/README.md`).

## Установка в систему и TUN (опционально)

- Для режима TUN нужен sing-box в поставке и узкие привилегии (systemd-юнит + sudoers) —
  схема описана в `packaging/README.md`, установщик — `scripts/install.sh` (`--dry-run` покажет план);
- реальная установка выполняется под root и раскладывает приложение в `/opt`, юнит — в systemd,
  правило sudoers — только на `systemctl start/stop/restart v2rayn-core.service`;
- всё обратимо: `scripts/rollback.sh` / `scripts/uninstall.sh`.

## Известные грабли (проверено)

1. `dotnet restore` всего solution падает на проекте `v2rayN.Windows`
   (`NETSDK1100`) — собирайте только `v2rayN.Desktop` (или добавьте `-p:EnableWindowsTargeting=true`).
2. Release-конфиг по умолчанию включает `PublishSingleFile=true` — для обычной раскладки
   обязательно переопределять `-p:PublishSingleFile=false`.
3. `dotnet test` — только с `--project` (MTP-раннер из `global.json`).
4. Не забудьте `--recurse-submodules` при клоне (сабмодуль `v2rayN/GlobalHotKeys`),
   либо потом: `git submodule update --init --recursive`.
5. Не коммитьте секреты: токены и конфиги подключений держите вне рабочего дерева —
   в `.gitignore` уже есть типовые шаблоны (`*.token`, `*.secret`, `.env`).
