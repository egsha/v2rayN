# packaging · v2rayN-Liberty privilege backend (R1 / D4)

Здесь лежат **артефакты для установки** привилегированного бэкенда TUN. На этом этапе (W04)
они только собраны и проверены синтаксически; **в систему ничего не устанавливается** —
установка выполняется карточкой **W11** (`t_29de703c`, «Деплой-1: одноразовый привилегированный setup»)
после аудита Критика (W09).

## 1. Что куда ставится

| Файл в репо | Куда | Права | Кто ставит |
|---|---|---|---|
| `packaging/v2rayn-core.service` | `/etc/systemd/system/v2rayn-core.service` | `0644 root:root` | W11 |
| `packaging/sudoers.d/90-v2rayn-liberty` | `/etc/sudoers.d/90-v2rayn-liberty` | `0440 root:root` | W11 |
| бинарник sing-box | `/opt/v2rayn-liberty/bin/sing_box/sing-box` (root-owned, исполняемый) | `0755 root:root` | W08/W11 |
| конфиг ядра (пишет приложение) | `~/.local/share/v2rayN-Liberty/binConfigs/config.json` | пользователь | приложение |

Приложение **не** копирует ничего в `/etc`: оно только пишет конфиг и вызывает три
разрешённые команды `systemctl`.

### Модель процессов (G-06)

Юнит запускает **один процесс sing-box** — это решение для Liberty (VLESS + Hysteria2
покрываются sing-box). Следствия, зашитые в код (`CoreServiceSpec.EvaluateTunLaunch`):

* TUN для ядра **не sing-box** → явная ошибка с подсказкой (не запрос пароля);
* Xray + `EnableLegacyProtect` (TUN несёт отдельное pre-socks ядро) → явная ошибка:
  юнит не запускает второй процесс;
* обычный (не-TUN) запуск ядра службой не управляется и работает как раньше.

### Пользователь в юните и sudoers

Сейчас зафиксирован пользователь `egsha` (`User=`/`Group=` и три строки sudoers).
Для другого пользователя меняются обе строки в юните и имя в трёх строках sudoers —
это одна строка в каждом файле, других мест нет.

### Путь данных (G-04 — закрыт в W04-F)

Юнит читает `%h/.local/share/v2rayN-Liberty/binConfigs/config.json` — **тот же каталог,
который код выбирает с W04-F**: `ServiceLib/Common/DataHome.cs` (`V2RAYN_DATA_HOME` → иначе
`LocalApplicationData/v2rayN-Liberty` на Linux, `.../v2rayN` на Windows/macOS без изменений).
Имя каталога в коде и в юните общее: `CoreServiceSpec.DataRootTemplate` собран из
`DataHome.LinuxDirectoryName`, поэтому расходятся они не могут. Дополнительно приложение
проверяет пару на старте (`CoreServiceSpec.ParseUnitConfigPath` /
`IsUnitConfigPathConsistent`): если юнит читает другой конфиг, чем пишет приложение, запуск
отклоняется с понятной ошибкой (`-2`), а не «молча работает не с тем файлом».

Прежний каталог AUR-клиента `~/.local/share/v2rayN` форк **не считает своими данными и никогда
не пишет в него**: при первом старте с пустым новым каталогом он только пишет в лог и в
`data-dir-notice.txt` сообщение о том, что данные не перенесены, и как импортировать явно
(`v2rayN --import-from ~/.local/share/v2rayN`). Детали — `docs/reports/03b-data-dir.md`.

### SRS-манифест Liberty-«Auto» (G-12 → вход для W08)

`packaging/srs-manifest.json` фиксирует **ровно те** rule-set-файлы, которые нужны встроенному
routing-профилю `Liberty-Auto` (шаблон — `v2rayN/ServiceLib/Sample/custom_routing_liberty.json`):
`geosite-category-ru`, `geosite-category-bank-ru`, `geosite-category-gov-ru`, `geosite-yandex`,
`geosite-vk`, `geosite-private` — все `<tag>.srs`, формат `binary`. Приложение ищет их в
`<bin>/srss/<tag>.srs` (`ServiceLib/Services/CoreConfig/Singbox/SingboxRulesetService.cs:78,90`),
а если файла нет — подставляет remote-URL из `Global.SingboxRulesetUrl`
(`2dust/sing-box-rules`, `ServiceLib/Global.cs:9`).

W08 вендорит **ровно этот список** и не добавляет лишних файлов. **Проверить HTTP при сборке W08**:
в G-12 сеть машины не трогалась, доступность имён (особенно `geosite-private.srs`) не подтверждена.
Согласованность манифеста с шаблоном закреплена тестом
`SrsManifest_ListsExactlyTheRuleSetsOfTheTemplate`
(`ServiceLib.Tests/CoreConfig/Singbox/LibertyRoutingGenerationTests.cs`).

## 2. Smoke-check без установки (обязателен перед W11)

```bash
cd ~/Symphony/dev/v2rayn-liberty/repo

# 1. Синтаксис sudoers (файл НЕ устанавливается)
visudo -cf packaging/sudoers.d/90-v2rayn-liberty
# ожидаемо: "packaging/sudoers.d/90-v2rayn-liberty: parsed OK", rc=0

# 2. Синтаксис юнита (файл НЕ устанавливается)
systemd-analyze verify packaging/v2rayn-core.service
# ожидаемо: единственная жалоба — отсутствующий /opt/v2rayn-liberty/bin/sing_box/sing-box
# (бинарь ставится на W08/W11); ошибок синтаксиса нет

# 3. Правило содержит ровно три команды и ни одной альтернации
grep -c 'NOPASSWD' packaging/sudoers.d/90-v2rayn-liberty                  # 3
grep -v '^#' packaging/sudoers.d/90-v2rayn-liberty | grep -n '|'          # пусто (в комментариях объяснение есть)
grep -v '^#' packaging/sudoers.d/90-v2rayn-liberty | grep -n 'is-active\|status'  # пусто

# 4. Имена capability реально разобраны (systemd-analyze verify опечатки НЕ ловит, см. §6)
tmp=$(mktemp --suffix=.service)
cp packaging/v2rayn-core.service "$tmp"
sed -i 's|^ExecStart=.*|ExecStart=/usr/bin/true|; s|^WorkingDirectory=.*|WorkingDirectory=/home/egsha|; s|^Type=.*|Type=nonsense|' "$tmp"
SYSTEMD_LOG_LEVEL=debug systemd-analyze verify "$tmp" 2>&1 | grep -e 'CapabilityBoundingSet:' -e 'AmbientCapabilities:' -e 'Failed to parse capability'
# ожидаемо:  CapabilityBoundingSet: cap_net_admin cap_net_raw
#            AmbientCapabilities: cap_net_admin cap_net_raw
#            и ни одной строки "Failed to parse capability"
rm -f "$tmp"
```

`visudo -cf` проверяет **только синтаксис**. Запись вида
`systemctl start|stop|restart v2rayn-core.service` синтаксически валидна (проверено), но
не совпадает ни с одним реальным вызовом: в sudoers нет альтернации, только shell-wildcards
(`man sudoers`, «Command specifications»). Поэтому в файле три полные команды, и это
закреплено юнит-тестом `CoreServiceSpecTests.SudoersFile_ContainsExactlyThreeExactCommands`.

## 3. Проверка после установки (W11)

```bash
# 3.1. Юнит виден systemd
sudo systemctl daemon-reload
systemctl is-enabled v2rayn-core.service
systemctl status v2rayn-core.service --no-pager

# 3.2. NOPASSWD работает функционально (а не «sudo -n -l», который врёт из-за живого timestamp)
sudo -n /usr/bin/systemctl stop v2rayn-core.service    # не должен спросить пароль
sudo -n /usr/bin/systemctl start v2rayn-core.service    # не должен спросить пароль

# 3.3. Приложение не запрашивает пароль
#     включить TUN в v2rayN-Liberty -> в логе нет "sudo -S", в журнале:
journalctl -u v2rayn-core.service -n 50 --no-pager
```

`sudo -n -l` как приёмочный тест **не годится**: на этой машине он вернул 0 из-за живого
sudo-timestamp и ничего не доказывает (см. `docs/design-review.md` §2.1).

## 4. Откат (W11)

```bash
sudo rm -f /etc/sudoers.d/90-v2rayn-liberty
sudo systemctl disable --now v2rayn-core.service
sudo rm -f /etc/systemd/system/v2rayn-core.service
sudo systemctl daemon-reload
```

После отката TUN в приложении выключается с подсказкой «требуется служба» — тихого
запроса пароля нет.

## 5. Платформы

* **Linux** — полный путь R1: TUN поднимает `v2rayn-core.service`, пароль не запрашивается.
* **Windows** — служба не используется; остаётся прежний admin-путь (перезапуск приложения
  от администратора, `RebootAsAdmin`), код компилируется (проверено `-p:EnableWindowsTargeting=true`).
* **macOS** — привилегированный бэкенд в этом форке не реализован: TUN-переключатель
  отключается с понятным сообщением («поддерживается только на Linux»), пароль не
  запрашивается. Это осознанная деградация личного Linux-форка (решение R-03, guardrail «в»).

## 6. Почему `User=egsha`: спайк capabilities (W04-S, 06.12.2026)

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
* Служба целиком не запускалась: бинаря по пути `ExecStart` ещё нет (ставится на W08/W11).
* `auto_redirect` (nftables) не проверялся — в целевом профиле не включён; при включении проверять
  на W11 вместе с `auto_route`.

## 7. Границы этапа

* На W04/W04-S в `/etc`, systemd и sudoers **ничего не устанавливалось**.
* Сеть машины не менялась, TUN на хосте не поднимался: все привилегированные пробы — в приватном
  netns (`unshare -r -n`), созданные там устройства исчезали вместе с namespace;
  `ip -br a` до/после совпал, `curl -o /dev/null -w '%{http_code}' https://api.ipify.org` — `200` до и после.
* Открытые вопросы к W11: поведение `auto_route`/`strict_route` в **host**-netns с этими capability
  (если не хватает — `User=root` одной строкой) и подтверждение `systemctl show v2rayn-core.service
  -p AmbientCapabilities`; закрытие G-04 (путь данных); выключение конкурирующих
  `happd.service`/`HiddifyAdminBG.service` (G-03).
