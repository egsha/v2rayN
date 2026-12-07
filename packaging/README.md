# packaging · установка v2rayN-Liberty (R1/D4, D5, S6)

Здесь лежат артефакты установки и описание **фактической схемы**, которую реализуют
`scripts/build-dist.sh`, `scripts/install.sh`, `scripts/uninstall.sh`, `scripts/smoke.sh` (W08).
На этапе W08 в систему **ничего не устанавливалось**: проверялись `--dry-run`,
DESTDIR-песочница (`--root`) и статические проверки. Реальная установка — **W11**
(`t_29de703c`, «Деплой-1: одноразовый привилегированный setup») после аудита W09.

## 1. Дистрибутив

`scripts/build-dist.sh` собирает `dist/v2rayn-liberty-<version>-linux-x64.tar.gz`:

| Путь в архиве | Что | Источник |
|---|---|---|
| `app/` | публикация `v2rayN.Desktop` (Release, `linux-x64`, framework-dependent) | `dotnet publish` |
| `bin/sing_box/` | ядро sing-box + `libcronet.so` + `LICENSE` | `~/.local/share/v2rayN/bin/sing_box` (AUR-клиент 7.25.6) |
| `tools/` | CLI `v2rayn-ctl`, пакет `v2rayn_ctl`, MCP `v2rayn_mcp/server.py`, unittest'ы | `repo/tools/` |
| `share/srss/` | офлайн-комплект SRS Liberty-«Auto» (G-07): 6 `<tag>.srs` + `NOTICE.md` + `README.md` | `repo/packaging/srss/` |
| `share/sample/custom_routing_liberty.json` | канонический JSON Liberty-«Auto» (G-12) | `v2rayN/ServiceLib/Sample/` |
| `packaging/` | unit, sudoers, `srs-manifest.json` (+sha256 каждого SRS), этот README | `repo/packaging/` |
| `scripts/` | `install.sh`, `uninstall.sh`, `smoke.sh`, `prefetch-srss.sh` | `repo/scripts/` |
| `VERSION`, `BUILD-INFO` | версия и сведения о сборке (commit, дата, версия ядра) | `git describe` / `dotnet` |
| `SHA256SUMS` | **внутренний** манифест всех файлов архива (пути относительные) | build-dist |

Версия берётся из `git describe --tags --always --dirty` (файла `VERSION` в репозитории нет;
поддерживается и он, и `--version`). Пример: `8.0.3-17-g57dacaf4`.

Контрольные суммы двух уровней:

* `dist/SHA256SUMS` — SHA-256 самого архива, путь указан от корня проекта, поэтому
  литеральная проверка работает из корня: `sha256sum -c dist/SHA256SUMS`;
* `SHA256SUMS` **внутри** архива — все файлы; после распаковки: `sha256sum -c SHA256SUMS`.
  G-07 добавляет `.srs` в `packaging/srss/`, build-dist автоматически копирует их в
  `share/srss/` и включает во внутренний манифест — механизм менять не нужно.

Архив собирается с `--sort=name --owner=0 --group=0 --numeric-owner --mtime=<commit time>`,
т.е. побайтово воспроизводим при том же дереве и том же ядре.

## 2. Что и куда ставит `scripts/install.sh`

| Файл дистрибутива | Куда | Права | Примечание |
|---|---|---|---|
| `app/` | `/opt/v2rayn-liberty/app/` | `0755 root:root` | apphost `/opt/v2rayn-liberty/app/v2rayN` |
| `bin/sing_box/` | `/opt/v2rayn-liberty/bin/sing_box/` | `0755 root:root` | путь из `ExecStart` unit-файла |
| `tools/` | `/opt/v2rayn-liberty/tools/` | `0755 root:root` | MCP: `.../tools/v2rayn_mcp/server.py` |
| `share/` | `/opt/v2rayn-liberty/share/` | `0755 root:root` | `srss/`, `sample/` |
| `packaging/` | `/opt/v2rayn-liberty/packaging/` | `0644 root:root` | копия манифестов для аудита |
| `scripts/` | `/opt/v2rayn-liberty/scripts/` | `0755 root:root` | install/uninstall/smoke/prefetch/rollback + `lib/` (A-09) |
| `packaging/v2rayn-core.service` | `/etc/systemd/system/v2rayn-core.service` | `0644 root:root` | **не включается и не запускается** |
| `packaging/sudoers.d/90-v2rayn-liberty` | `/etc/sudoers.d/90-v2rayn-liberty` | `0440 root:root` | `visudo -cf` до и после установки |
| — | `/usr/local/bin/v2rayn-ctl` | `0755 root:root` | обёртка `exec python3 /opt/v2rayn-liberty/tools/v2rayn-ctl` |
| — | `~/.local/state/v2rayN-Liberty/install-state.json` | `0644 <user>` | манифест установки (версия, бэкап, пути) |

Приложение **не** копирует ничего в `/etc`: оно только пишет конфиг и вызывает три
разрешённые команды `systemctl`.

Флаги: `--dry-run` (план, ничего не меняется, root не нужен), `--source DIR`
(каталог дистрибутива), `--user NAME` (чей `~/.local/state`), `--root DIR`
(DESTDIR-песочница: пути с префиксом, systemd не трогается),
`--allow-untrusted-source` (см. ниже). Без `--dry-run`/`--root`
требуется root; иначе — понятный отказ с точной командой `sudo`.

**Проверки перед записью в `/etc` и `/opt` (аудит W09, A-01/A-10/A-14):**

1. `SHA256SUMS` дистрибутива: каждый файл сверяется по sha256, **лишние файлы вне
   манифеста — отказ** (например `__pycache__` после запуска `tools/`); иначе сборка
   не равна проверенному артефакту.
2. `sudoers` сверяется построчно с эталоном R-01 (ровно три команды `systemctl`);
   `visudo -cf` — только синтаксис, лишнюю строку `ALL` он пропускает.
3. `unit` — allowlist ключей: ровно один `ExecStart` (sing-box), `User=<пользователь>`
   (не `root`), `Group=`, `NoNewPrivileges=yes`, ровно две capability; любые
   `ExecStartPre/ExecStartPost/ExecReload/ExecStop/EnvironmentFile/DynamicUser/...`
   отвергаются.
4. Источник, владелец которого не root, отвергается (`--allow-untrusted-source` —
   осознанный обход для своей сборки). Штатный путь W11 — распаковать архив root'ом:

   ```bash
   sudo install -d -m 0755 /var/tmp/v2rayn-liberty
   sudo tar -xzf dist/v2rayn-liberty-*-linux-x64.tar.gz -C /var/tmp/v2rayn-liberty --strip-components=1
   sudo /var/tmp/v2rayn-liberty/scripts/install.sh --source /var/tmp/v2rayn-liberty
   ```

5. `--user NAME` принимается только для пользователя из unit'а (`egsha`): служба и
   NOPASSWD-правило собраны под него. Иное имя — отказ с объяснением (A-14);
   шаблонизация — после W12.
6. После копирования `/opt/v2rayn-liberty` отдаётся `root:root`, запись группе/другим
   снимается и **проверяется фактически** (`stat`) — `cp -a` больше не оставляет
   пользовательские владельцев (A-02).

`install.sh` **не** выполняет `systemctl enable/start`: включение и запуск службы — W11/W12.
Из системных действий — только `systemctl daemon-reload` (юнит становится виден systemd).

### Модель процессов (G-06)

Юнит запускает **один процесс sing-box** — это решение для Liberty (VLESS + Hysteria2
покрываются sing-box). Следствия, зашитые в код (`CoreServiceSpec.EvaluateTunLaunch`):

* TUN для ядра **не sing-box** → явная ошибка с подсказкой (не запрос пароля);
* Xray + `EnableLegacyProtect` (TUN несёт отдельное pre-socks ядро) → явная ошибка:
  юнит не запускает второй процесс;
* обычный (не-TUN) запуск ядра службой не управляется и работает как раньше.

`install.sh` проверяет это формально: в unit должно быть **ровно одно** `ExecStart=`,
и оно должно указывать на `/opt/v2rayn-liberty/bin/sing_box/sing-box`.

### Пользователь в юните и sudoers

Зафиксирован пользователь `egsha` (`User=`/`Group=` и три строки sudoers). Для другого
пользователя меняются обе строки в юните, **три абсолютных пути** (`WorkingDirectory=`,
`ExecStart ... -c`, `ReadWritePaths=`) и имя в трёх строках sudoers. `install.sh --user NAME`
выбирает только владельца `~/.local/state` (бэкапы); имя в unit/sudoers он не переписывает,
а `--user` с именем, отличным от `User=` в юните, отвергает (A-14).

### Путь данных (G-04 — закрыт в W04-F; абсолютный путь — W12-F)

Юнит читает `/home/egsha/.local/share/v2rayN-Liberty/binConfigs/config.json` — **тот же
каталог, который код выбирает с W04-F**: `ServiceLib/Common/DataHome.cs` (`V2RAYN_DATA_HOME` →
иначе `LocalApplicationData/v2rayN-Liberty` на Linux, `.../v2rayN` на Windows/macOS без изменений).
Имя каталога в коде и в юните общее: `CoreServiceSpec.UnitDataDirectory` собран из
`DataHome.LinuxDirectoryName`, поэтому расходятся они не могут. Дополнительно приложение
проверяет пару на старте (`CoreServiceSpec.ParseUnitConfigPath` /
`IsUnitConfigPathConsistent`): если юнит читает другой конфиг, чем пишет приложение, запуск
отклоняется с понятной ошибкой (`-2`), а не «молча работает не с тем файлом».

**Почему home записан буквально (`/home/egsha`), а не через `%h` (W12-F).** В system-юните
спецификаторы `%h`/`%u` — это home/имя **менеджера** (root), а не `User=` (systemd.unit(5);
systemd#12389). С `%h` установленный unit получал `WorkingDirectory=!/root/...`,
`ExecStart ... -c %h/...` и `ReadWritePaths=/root/...`, падал **до запуска sing-box**
(`status=226/NAMESPACE`) и не мог прочитать конфиг приложения вовсе. Поэтому:

* в `packaging/v2rayn-core.service` все три пути — абсолютные, шаблонизации при установке нет;
  установленный unit **побайтово равен** дистрибутивному (это проверяет и `install.sh`, и
  `install-sandbox-test.sh` шагом A2). `WorkingDirectory=` и `ReadWritePaths=` несут
  A-07-префикс `-` (systemd.exec: путь игнорируется, пока его нет), поэтому холодный старт до
  первого запуска приложения не падает на mount namespacing;
* `scripts/lib/v2rayn-validate.sh::validate_unit_file` отвергает `%h`/`%u` в любой директиве
  `[Service]` и сверяет `ExecStart`/`WorkingDirectory`/`ReadWritePaths` с home целевого
  пользователя (`getent passwd`), так что «старый» unit с `%h` больше не установится от root;
* юнит по-прежнему привязан к одному пользователю: `install.sh --user NAME` с именем, отличным
  от `User=` в юните, отвергается (A-14). Другой пользователь — это правка `User=`/`Group=`,
  трёх путей и трёх строк sudoers в дистрибутиве, а не флаг установки.

Прежний каталог AUR-клиента `~/.local/share/v2rayN` форк **не считает своими данными и никогда
не пишет в него**: при первом старте с пустым новым каталогом он только пишет в лог и в
`data-dir-notice.txt` сообщение о том, что данные не перенесены, и как импортировать явно
(`v2rayN --import-from ~/.local/share/v2rayN`). Детали — `docs/reports/03b-data-dir.md`.
`install.sh`/`uninstall.sh` этот каталог не создают, не чистят и не удаляют; `smoke.sh`
проверяет, что в скриптах нет обращения к `local/share/v2rayN` без суффикса `-Liberty`.

## 3. Бэкапы (S6)

Перед установкой `install.sh` сохраняет всё, что перезапишет, в
`/var/lib/v2rayn-liberty/backups/<timestamp>/` (**`root:root 0700`**, вне домашнего
каталога пользователя — A-05: эти файлы `uninstall.sh` вернёт в `/etc` от root'а,
поэтому непривилегированный процесс не должен иметь возможности их подменить):

```
backups/<timestamp>/
  files/etc/systemd/system/v2rayn-core.service   # если файл был
  files/etc/sudoers.d/90-v2rayn-liberty          # если файл был
  files/usr/local/bin/v2rayn-ctl                 # если файл был
  opt-v2rayn-liberty/                            # если каталог был (перемещается целиком)
```

* Каталог бэкапа создаётся, только если было что сохранять; иначе `backupDir` пуст.
* `install-state.json` хранит **`firstBackupDir`** — состояние ДО самой первой установки.
  Повторные установки его не перезаписывают: иначе `uninstall` вернул бы предыдущую версию
  приложения вместо исходных системных файлов. `backupDir` — бэкап последнего запуска.
* Бэкапы не удаляются автоматически; `--purge` в `uninstall.sh` удаляет их вместе с
  каталогом состояния (об этом печатается предупреждение).
* **Восстановление проверяется (A-05).** `uninstall.sh` принимает только root-owned
  каталог внутри `/var/lib/v2rayn-liberty/backups` (не симлинк, без записи группе/другим);
  путь из `install-state.json` сам по себе доверием не пользуется. Перед возвратом в `/etc`
  `sudoers` сверяется с эталоном R-01, unit — с allowlist; владелец ставится `root:root`,
  режим — `0644`/`0440`/`0755`. Файл, не прошедший проверку, **не восстанавливается**
  (установленный остаётся), а `uninstall.sh` завершается с кодом 1.
* **Исключение для старых юнитов (W12-F).** Бэкап может содержать unit до-W12-F, где home
  записан через `%h` (в system-юните это home менеджера → 226/NAMESPACE). Такой файл —
  «состояние ДО установки», и откат обязан его вернуть: `validate_unit_file` вызывается с
  `ALLOW_LEGACY_HOME=1` (структурные проверки остаются, сверка путей пропускается). Новые
  установки из дистрибутива его по-прежнему **не** примут — это отдельная ветка `install.sh`.

## 4. Идемпотентность и сбой на середине

* **Повторный запуск** даёт то же содержимое установленных путей (файлы перезаписываются,
  `install-state.json` обновляется). Новый бэкап при повторной установке создаётся только
  для реально существующих файлов; `firstBackupDir` сохраняется.
* **Сбой на середине** (ошибка копирования, `visudo -cf`, запись unit и т.п.) обрабатывается
  `trap ERR`: установленные в этом запуске файлы удаляются, перезаписанные — восстанавливаются
  из бэкапа, перемещённый каталог `/opt/v2rayn-liberty` возвращается на место, выполняется
  `systemctl daemon-reload`. Скрипт завершается с ненулевым кодом, бэкап сохраняется.
* Откат проверяется в песочнице (`--root`) предохранителем
  `V2RAYN_INSTALL_FAIL_AT=after-app|after-unit|after-sudoers|after-cli`; предохранитель
  действует **только** с `--root` и на реальную установку не влияет.

## 5. `scripts/uninstall.sh`

Удаляет ровно пути, которые создаёт `install.sh`:

```
/opt/v2rayn-liberty
/etc/systemd/system/v2rayn-core.service
/etc/sudoers.d/90-v2rayn-liberty
/usr/local/bin/v2rayn-ctl
~/.local/state/v2rayN-Liberty/install-state.json
```

и восстанавливает перезаписанные файлы из `firstBackupDir` (или `--backup DIR`). Если бэкапа
нет (до установки файлов не было) — пути просто удаляются. Перед удалением unit-файла служба
останавливается и выключается (`systemctl disable --now v2rayn-core.service`), если была
включена; `--keep-service` это отключает. `daemon-reload` выполняется после.

**Не трогает:**

* `~/.local/share/v2rayN-Liberty` (данные приложения) — только с явным `--purge` (и `--yes`
  в неинтерактивном режиме);
* `~/.local/state/v2rayN-Liberty` (control.json, токены, бэкапы) — только с `--purge`;
* `~/.local/share/v2rayN` — каталог AUR-клиента v2rayN 7.25.6;
* Happ / Hiddify — их файлы, юниты и автозапуск;
* kill-switch — в Liberty его нет, скрипты не управляют firewall.

Защита от опечаток: скрипт удаляет каталоги данных/состояния, только если путь оканчивается
на `/v2rayN-Liberty`; иначе — отказ.

## 6. `scripts/smoke.sh`

Проверки, не меняющие сеть: синтаксис скриптов (`bash -n`), наличие файлов `packaging/`,
`systemd-analyze verify` на копии unit (с `ExecStart=/usr/bin/true`, чтобы отсутствие ядра
не считалось ошибкой), разбор capability через `SYSTEMD_LOG_LEVEL=debug`, `visudo -cf` и
структура sudoers (3 × NOPASSWD, без `|`, без `is-active/status`), `v2rayn-ctl --help`,
`python3 -m unittest` в `tools/`, наличие `dist/*.tar.gz` и `sha256sum -c dist/SHA256SUMS`,
состав архива, распаковка + внутренний `SHA256SUMS` + `ldd` apphost, `install.sh --dry-run`
и `uninstall.sh --dry-run`, статические проверки безопасности. Если приложение установлено
(или задан `--root DIR`) — проверяются установленные файлы, unit и sudoers.

Скрипт печатает таблицу проверок и итог `pass/fail/skip`; код возврата 0 — провалов нет,
1 — есть `FAIL` (`SKIP` провалом не считается). Запускается и из репозитория
(`repo/scripts/smoke.sh`), и из распакованного архива (`<dist>/scripts/smoke.sh`).

## 7. SRS-манифест Liberty-«Auto» (G-12 → G-07)

`packaging/srs-manifest.json` фиксирует **ровно те** rule-set-файлы, которые нужны встроенному
routing-профилю `Liberty-Auto` (шаблон — `v2rayN/ServiceLib/Sample/custom_routing_liberty.json`):
`geosite-category-ru`, `geosite-category-bank-ru`, `geosite-category-gov-ru`, `geosite-yandex`,
`geosite-vk`, `geosite-private` — все `<tag>.srs`, формат `binary`. Приложение ищет их в
`<bin>/srss/<tag>.srs` (`ServiceLib/Services/CoreConfig/Singbox/SingboxRulesetService.cs:78,90`),
а если файла нет — подставляет remote-URL из `Global.SingboxRulesetUrl`
(`2dust/sing-box-rules`, `ServiceLib/Global.cs:9`).

Дистрибутив несёт эти файлы в `share/srss/` (источник — `repo/packaging/srss/`, там же `NOTICE.md`
с атрибуцией: `2dust/sing-box-rules`, ветка `rule-set-geosite`, собран из GPL-3.0
`Loyalsoldier/v2ray-rules-dat`). `scripts/build-dist.sh` сверяет каждый файл с
`packaging/srs-manifest.json` (`files[].sha256`, `files[].size`) и падает при расхождении, поэтому
в архив не может уехать непроверенный комплект. Согласованность манифеста с шаблоном закреплена
тестом `SrsManifest_ListsExactlyTheRuleSetsOfTheTemplate`
(`ServiceLib.Tests/CoreConfig/Singbox/LibertyRoutingGenerationTests.cs`), а целостность комплекта и
офлайн-поведение генератора — тестами `LibertySrsOfflineTests` в том же каталоге.

### 7.1. Куда файлы попадают при установке (G-07)

`install.sh` раскладывает комплект в `~/.local/share/v2rayN-Liberty/bin/srss/` — ровно туда, куда
смотрит `Utils.GetBinPath("srss")` (`StartupPath()` на Linux = `DataHome` = `~/.local/share/v2rayN-Liberty`).
Существующие файлы не перетираются: их мог обновить сам клиент (GeoFiles-update). Список
разложенных файлов пишется в `install-state.json` → `seededSrss`, и `uninstall.sh` удаляет ровно их
(добавленные клиентом правила остаются — это данные приложения). Без комплекта генератор ставит
`remote`-rule_set с `http_client` на `detour = proxy`, то есть до первого подключения «Auto»
работает как «всё через VPN» — именно этот дефект G-07 и закрывается.

### 7.2. Проверка и обновление правил при эксплуатации

```bash
# офлайн: локальные файлы на месте и совпадают с манифестом (сеть не нужна)
repo/scripts/prefetch-srss.sh --verify

# только чтение: что изменилось на источнике (HTTP 200 + sha256), ничего не меняет
repo/scripts/prefetch-srss.sh --check        # код 3 = источник разошёлся с манифестом

# обновить комплект и переписать sha256/размеры в packaging/srs-manifest.json
repo/scripts/prefetch-srss.sh --update

# резерв при установке: догрузить недостающее в каталог данных (без сети — пропуск)
sudo scripts/install.sh --prefetch-srss
```

`--check/--update` ходят в сеть только на чтение публичных правил; при недоступности сети
`install.sh --prefetch-srss` печатает предупреждение и **не** ломает установку (exit 0), потому что
комплект уже лежит в дистрибутиве. Штатное обновление правил в эксплуатации — GeoFiles-update
самого клиента; `prefetch-srss.sh` нужен для офлайн-установок и для пересборки дистрибутива.

## 8. Smoke-check без установки (обязателен перед W11)

```bash
cd ~/Symphony/dev/v2rayn-liberty/repo

# 1. Синтаксис sudoers (файл НЕ устанавливается)
visudo -cf packaging/sudoers.d/90-v2rayn-liberty
# ожидаемо: "packaging/sudoers.d/90-v2rayn-liberty: parsed OK", rc=0

# 2. Синтаксис юнита: копия с ExecStart=/usr/bin/true (ядра ещё нет — это не ошибка синтаксиса)
tmp=$(mktemp --suffix=.service)
sed -e 's|^ExecStart=.*|ExecStart=/usr/bin/true|' -e 's|^WorkingDirectory=.*|WorkingDirectory=/tmp|' \
    packaging/v2rayn-core.service > "$tmp"
systemd-analyze verify "$tmp"; echo "rc=$?"      # ожидаемо rc=0
rm -f "$tmp"

# 3. Правило содержит ровно три команды и ни одной альтернации
grep -c 'NOPASSWD' packaging/sudoers.d/90-v2rayn-liberty                  # 3
grep -v '^#' packaging/sudoers.d/90-v2rayn-liberty | grep -n '|'          # пусто
grep -v '^#' packaging/sudoers.d/90-v2rayn-liberty | grep -n 'is-active\|status'  # пусто

# 4. Имена capability реально разобраны (systemd-analyze verify опечатки НЕ ловит)
tmp=$(mktemp --suffix=.service)
cp packaging/v2rayn-core.service "$tmp"
sed -i 's|^ExecStart=.*|ExecStart=/usr/bin/true|; s|^WorkingDirectory=.*|WorkingDirectory=/tmp|; s|^Type=.*|Type=nonsense|' "$tmp"
SYSTEMD_LOG_LEVEL=debug systemd-analyze verify "$tmp" 2>&1 | grep -e 'CapabilityBoundingSet:' -e 'AmbientCapabilities:' -e 'Failed to parse capability'
# ожидаемо:  CapabilityBoundingSet: cap_net_admin cap_net_raw
#            AmbientCapabilities: cap_net_admin cap_net_raw
#            и ни одной строки "Failed to parse capability"
rm -f "$tmp"

# 5. Всё вышеперечисленное и пакет целиком — одной командой
scripts/smoke.sh
```

`visudo -cf` проверяет **только синтаксис**. Запись вида
`systemctl start|stop|restart v2rayn-core.service` синтаксически валидна (проверено), но
не совпадает ни с одним реальным вызовом: в sudoers нет альтернации, только shell-wildcards
(`man sudoers`, «Command specifications»). Поэтому в файле три полные команды, и это
закреплено юнит-тестом `CoreServiceSpecTests.SudoersFile_ContainsExactlyThreeExactCommands`.

## 9. Проверка после установки (W11)

```bash
# 9.1. Юнит виден systemd
sudo systemctl daemon-reload
systemctl is-enabled v2rayn-core.service
systemctl status v2rayn-core.service --no-pager

# 9.2. NOPASSWD работает функционально (а не «sudo -n -l», который врёт из-за живого timestamp)
sudo -n /usr/bin/systemctl stop v2rayn-core.service    # не должен спросить пароль
sudo -n /usr/bin/systemctl start v2rayn-core.service    # не должен спросить пароль

# 9.3. Приложение не запрашивает пароль
#     включить TUN в v2rayN-Liberty -> в логе нет "sudo -S", в журнале:
journalctl -u v2rayn-core.service -n 50 --no-pager

# 9.4. Пакет после установки (файлы, unit, sudoers, CLI)
/opt/v2rayn-liberty/scripts/smoke.sh
```

`sudo -n -l` как приёмочный тест **не годится**: на этой машине он вернул 0 из-за живого
sudo-timestamp и ничего не доказывает (см. `docs/design-review.md` §2.1).

## 10. Откат

```bash
# Штатно: удалить пакет, восстановить перезаписанные файлы, данные сохранить
sudo scripts/uninstall.sh

# Полное удаление вместе с данными и состоянием (бэкапы тоже удаляются)
sudo scripts/uninstall.sh --purge --yes

# Ручной откат (если скрипт недоступен)
sudo rm -f /etc/sudoers.d/90-v2rayn-liberty
sudo systemctl disable --now v2rayn-core.service
sudo rm -f /etc/systemd/system/v2rayn-core.service
sudo systemctl daemon-reload
sudo rm -rf /opt/v2rayn-liberty /usr/local/bin/v2rayn-ctl
```

После отката TUN в приложении выключается с подсказкой «требуется служба» — тихого
запроса пароля нет.

### 10.1. Отложенный откат деплоя (S2, R-05; A-04 аудита W09)

Немедленный откат есть у control layer (`v2rayn-ctl`: snapshot → apply → health →
restore). Для **деплоя** нужен второй механизм: если состояние не подтверждено за
N минут, откат срабатывает сам — агент, потерявший связь, нажать «откат» не сможет.

Артефакты (лежат в дистрибутиве, активируются в W11 при деплое — установщик их в
`/etc` не кладёт):

| Файл | Назначение |
|---|---|
| `scripts/rollback.sh` | `arm` (точка отката + таймер), `confirm` (подтвердить), `run` (откат по таймеру), `status` |
| `packaging/v2rayn-rollback.service` | `Type=oneshot`, `ExecStart=/opt/v2rayn-liberty/scripts/rollback.sh run`, root |
| `packaging/v2rayn-rollback.timer` | `OnActiveSec=10min`, `Unit=v2rayn-rollback.service` |

```bash
# W11, перед изменением сети: точка отката и окно 10 минут
sudo /opt/v2rayn-liberty/scripts/rollback.sh arm --minutes 10 \
     --step 'systemctl stop v2rayn-core.service' \
     --step 'systemctl enable --now happd.service'      # пример: вернуть прежний канал
# …изменение, проверка связи (curl ipify, ping)…
sudo /opt/v2rayn-liberty/scripts/rollback.sh confirm   # успех: таймер снят
# если окно истекло без confirm — таймер сам выполнит run (откат)
```

* Состояние точки — `/var/lib/v2rayn-liberty/deploy/` (`root:root 0700`): копии
  `v2rayn-core.service`, `sudoers`, `v2rayn-ctl`, `install-state.json` + `meta.json`
  (окно, дедлайн, шаги). Непривилегированный пользователь подменить точку не может.
* `--minutes 0` — только для проверки механизма (мгновенный откат); `arm --dry-run`
  печатает план без записи.
* Произвольное окно: `systemd-run --on-active=Nmin --unit=v2rayn-rollback …` —
  `arm` делает это сам при реальном запуске.
* Проверено в песочнице (`scripts/tests/install-sandbox-test.sh`, секция L) и
  `systemd-analyze verify`; прогон на боевом таймере с реальным TUN — W11.

## 11. Платформы

* **Linux** — полный путь R1: TUN поднимает `v2rayn-core.service`, пароль не запрашивается.
* **Windows** — служба не используется; остаётся прежний admin-путь (перезапуск приложения
  от администратора, `RebootAsAdmin`), код компилируется (проверено `-p:EnableWindowsTargeting=true`).
* **macOS** — привилегированный бэкенд в этом форке не реализован: TUN-переключатель
  отключается с понятным сообщением («поддерживается только на Linux»), пароль не
  запрашивается. Это осознанная деградация личного Linux-форка (решение R-03, guardrail «в»).

## 12. Почему `User=egsha`: спайк capabilities (W04-S, 06.12.2026)

**Решение: `User=egsha` + `AmbientCapabilities=CAP_NET_ADMIN CAP_NET_RAW`, не `User=root`.**
Проверено в приватном network namespace (host-сеть не затрагивалась; протокол и сырые логи —
`docs/reports/03a-caps-spike.md` и `docs/reports/raw/03a-*.log` в дереве проекта, вне этого репозитория).

| Что проверяли | Как | Результат |
|---|---|---|
| W04 §3.6, для сравнения | `unshare -r -n` → `ip tuntap add dev probe4 mode tun` | `rc=0`, но в userns процесс держит **весь** набор capability (`capsh --print` → `Current: =ep`) — это доказывает «можно без root», а не «достаточно двух» |
| **ровно capability юнита** | тот же netns + `setpriv`, оставляющий только `cap_net_admin,cap_net_raw` и `--no-new-privs`, → `ip tuntap add dev probe0 mode tun` | `rc=0`, `type tun`, устройство создано и удалено |
| **реальный sing-box 1.14.8** | те же два caps + NNP=1, конфиг с `tun`-inbound (`auto_route=false`) | устройство `sbprobe0` поднято и получило `172.31.255.1/30`; `CapEff=0x3000` = `cap_net_admin,cap_net_raw`; лог `inbound/tun[tun-in]: started at sbprobe0` |
| контроль «без NET_ADMIN» | те же прогоны, оставлен только `cap_net_raw` | `ip tuntap add` → `ioctl(TUNSETIFF): Operation not permitted`; sing-box → `FATAL … open tun: TUNSETIFF: operation not permitted` |
| зачем второй cap | только `CAP_NET_ADMIN`, без `CAP_NET_RAW` | TUN создаётся (для устройства NET_RAW **не** нужен), но `ping` падает `socket: Operation not permitted` — NET_RAW нужен для raw-сокетов/ICMP в правилах |

Следствия:

* `User=root` для создания TUN **не** нужен; отказ от root сохраняется (T1 ослаблен, `cache.db`/`srss`
  остаются пользовательскими, ядро не исполняется от root).
* `CAP_NET_RAW` оставлен осознанно: для самого устройства он не требуется, но нужен для ICMP/`ping`-правил.
* `ip link add <dev> type tun` на этом ядре/iproute2 **не работает**:
  `Error: tun/tap creation via rtnetlink is not supported.` Рабочая форма — `ip tuntap add`
  (ioctl `TUNSETIFF`), и именно её использует sing-box (`open tun: TUNSETIFF` в его ошибке).
* `NoNewPrivileges=yes` совместим с `AmbientCapabilities=`: после `execve` ambient-набор сохраняется
  (проверено `setpriv --no-new-privs` + `capsh --print` → `Current: cap_net_admin,cap_net_raw=eip`).
* **Не добавлять `PrivateDevices=yes`** при будущем хардненинге: он скрывает `/dev/net/tun`,
  и создание TUN упадёт с `EPERM`.

**Как это проверено на уровне systemd (юнит не устанавливался).** `systemd-analyze verify` на копии
с существующим `ExecStart` даёт `rc=0` и пустой вывод. Но `systemd-analyze verify` **не валидирует
имена capability**: копия с опечаткой `CAP_NET_ADMN` тоже даёт `rc=0` и молчание — systemd пишет
`Failed to parse capability 'CAP_NET_ADMN', ignoring` только при `SYSTEMD_LOG_LEVEL=debug`, и
capability **молча выкидывается** (в отладочном дампе строка `AmbientCapabilities:` исчезает).
Поэтому настоящая проверка — отладочный дамп разобранного юнита:

```
$ SYSTEMD_LOG_LEVEL=debug systemd-analyze verify <копия>.service
		CapabilityBoundingSet: cap_net_admin cap_net_raw
		AmbientCapabilities: cap_net_admin cap_net_raw
```

Обе строки разобраны ровно в две нужные capability. На W11 подтвердить на живой службе:
`systemctl show v2rayn-core.service -p AmbientCapabilities` (ожидаемо `cap_net_admin cap_net_raw`);
если capability «потерялась», TUN упадёт с `EPERM`, а не с понятной ошибкой.

**Чего этот спайк НЕ доказывает** (чтобы не создавать ложной уверенности):

* `auto_route=true` / `strict_route=true` в **host** netns — не проверялись: это маршруты и policy-rules
  на живой сети, только окно обслуживания W11. В приватном netns маршрутизировать нечего.
* ICMP-путь через TUN в host netns — не проверялся (W11).
* Совместимость с `happd.service`/`HiddifyAdminBG.service` за default route (G-03) — W11/W12.
* Служба целиком не запускалась: бинарь по пути `ExecStart` появляется только после установки.
* `auto_redirect` (nftables) не проверялся — в целевом профиле не включён; при включении проверять
  на W11 вместе с `auto_route`.

## 13. Границы этапа W08

* В `/etc`, systemd и sudoers **ничего не устанавливалось**: проверялись `--dry-run`,
  DESTDIR-песочница (`--root`) и статические проверки; `git status` чистый, `/opt` и `/etc`
  не изменялись (подтверждено командами в `docs/reports/07-package.md`).
* Сеть машины не менялась, TUN на хосте не поднимался, kill-switch не трогался,
  Happ/Hiddify не затрагивались.
* Открытые вопросы к W11: поведение `auto_route`/`strict_route` в **host**-netns с этими
  capability (если capability не хватит — **не** `User=root`: сначала конфиг в root-owned
  каталог/валидатор, см. A-03 в `docs/audit-predeploy.md`; `install.sh` теперь отвергает
  unit с `User=root`), подтверждение
  `systemctl show v2rayn-core.service -p AmbientCapabilities`, выключение конкурирующих
  `happd.service`/`HiddifyAdminBG.service` (G-03).
