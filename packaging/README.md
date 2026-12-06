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
| конфиг ядра (пишет приложение) | `~/.local/share/v2rayN/binConfigs/config.json` | пользователь | приложение |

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

### Путь данных (G-04, пока не закрыт)

Юнит читает `%h/.local/share/v2rayN/binConfigs/config.json` — **тот же каталог, который
код использует сегодня** (`Utils.cs`: `LocalApplicationData/v2rayN`). После переезда на
`~/.local/share/v2rayN-Liberty` (D5, W08/W11) меняются два места: `ExecStart=`/`WorkingDirectory=`
в юните и `CoreServiceSpec.DataRootTemplate` в коде. Приложение проверяет пару на старте
(`CoreServiceSpec.ParseUnitConfigPath`): если юнит читает другой конфиг, чем пишет
приложение, запуск отклоняется с понятной ошибкой, а не «молча работает не с тем файлом».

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

## 6. Границы этапа

* На W04 в `/etc`, systemd и sudoers **ничего не устанавливалось**.
* Сеть машины не менялась, TUN не поднимался; spike на capabilities выполнен в
  приватном netns (`unshare -r -n`), host не затронут.
* Открытые вопросы к W11: достаточность `CAP_NET_ADMIN`/`CAP_NET_RAW` для `auto_route`
  в host-netns (если нет — `User=root` одной строкой); закрытие G-04 (путь данных);
  выключение конкурирующих `happd.service`/`HiddifyAdminBG.service` (G-03).
