#!/usr/bin/env bash
# =============================================================================
# install.sh — установка v2rayN-Liberty из дистрибутива (W08; D5, S6, R-01/R-02).
#
# Что ставит:
#   /opt/v2rayn-liberty/                приложение, ядро, tools, share, packaging
#   /etc/systemd/system/v2rayn-core.service
#   /etc/sudoers.d/90-v2rayn-liberty    (ровно три NOPASSWD-команды systemctl)
#   /usr/local/bin/v2rayn-ctl           обёртка CLI (MCP — /opt/v2rayn-liberty/tools)
#
# Гарантии:
#   * --dry-run печатает план и НИЧЕГО не меняет (не требует root);
#   * идемпотентность: повторный запуск даёт то же состояние (файлы перезаписываются);
#   * бэкап затрагиваемых файлов в ~/.local/state/v2rayN-Liberty/backups/<timestamp>/;
#   * sudoers проверяется `visudo -cf` ДО установки и после неё;
#   * отказ при отсутствии root (кроме --dry-run и --root <sandbox>);
#   * сбой на середине → автоматический откат к состоянию до запуска (см. on_error).
#
# Служба НЕ включается и НЕ запускается: enable/start — W11/W12, после аудита.
#
# Флаги:
#   --dry-run        показать план, ничего не менять
#   --source DIR     каталог дистрибутива (по умолчанию — распакованный архив,
#                    в репозитории — dist/stage/v2rayn-liberty-*)
#   --user NAME      чей ~/.local/state использовать для бэкапов
#                    (по умолчанию SUDO_USER, иначе текущий пользователь)
#   --root DIR       DESTDIR-песочница: все пути с префиксом DIR, systemd не трогается
#                    (для проверки идемпотентности/отката без установки в систему)
#   -h, --help
#
# Тестовый предохранитель отката (только вместе с --root):
#   V2RAYN_INSTALL_FAIL_AT=after-app|after-unit|after-sudoers|after-cli
# =============================================================================
set -Eeuo pipefail

APP_DIR=/opt/v2rayn-liberty
UNIT_PATH=/etc/systemd/system/v2rayn-core.service
SUDOERS_PATH=/etc/sudoers.d/90-v2rayn-liberty
CLI_PATH=/usr/local/bin/v2rayn-ctl
UNIT_NAME=v2rayn-core.service
DATA_DIR_NAME=v2rayN-Liberty

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)

DRY_RUN=0
SOURCE=""
ROOT_PREFIX=""
TARGET_USER=""
TARGET_HOME=""
TARGET_GROUP=""
VERSION=""
BACKUP_DIR=""
BACKUP_DIR_CREATED=0
APP_MOVED=0
APP_INSTALLED=0
UNIT_INSTALLED=0
SUDOERS_INSTALLED=0
CLI_INSTALLED=0
declare -A PREEXISTING=()

die() { printf '[install] ОШИБКА: %s\n' "$*" >&2; exit 1; }
note() { printf '  %s\n' "$*"; }
section() { printf '\n== %s\n' "$*"; }
plan_or() {
    local desc=$1
    shift
    if ((DRY_RUN)); then
        printf '  [dry-run] %s\n' "$desc"
    else
        printf '  [install] %s\n' "$desc"
        "$@"
    fi
}
usage() { sed -n '2,40p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

while (($#)); do
    case $1 in
        --dry-run) DRY_RUN=1; shift ;;
        --source)  SOURCE=${2:?--source требует каталог}; shift 2 ;;
        --user)    TARGET_USER=${2:?--user требует имя}; shift 2 ;;
        --root)    ROOT_PREFIX=${2:?--root требует каталог}; shift 2 ;;
        -h|--help) usage; exit 0 ;;
        *) die "неизвестный аргумент: $1 (см. --help)" ;;
    esac
done

# --- 1. Пути, пользователь, режим --------------------------------------------
if [[ -n $ROOT_PREFIX ]]; then
    [[ $ROOT_PREFIX == /* ]] || die "--root должен быть абсолютным путём"
    ROOT_PREFIX=${ROOT_PREFIX%/}
    [[ -d $ROOT_PREFIX ]] || die "нет каталога --root: $ROOT_PREFIX"
fi

if [[ -z $TARGET_USER ]]; then
    if [[ -n ${SUDO_USER:-} && ${SUDO_USER} != root ]]; then
        TARGET_USER=$SUDO_USER
    elif [[ $(id -u) -ne 0 ]]; then
        TARGET_USER=$(id -un)
    else
        die "запущено от root без sudo: укажите --user <имя> (чей ~/.local/state использовать)"
    fi
fi
TARGET_HOME=$(getent passwd "$TARGET_USER" | cut -d: -f6)
[[ -n $TARGET_HOME && -d $TARGET_HOME ]] || die "не найден домашний каталог пользователя $TARGET_USER"
TARGET_GROUP=$(id -gn "$TARGET_USER")

if ((!DRY_RUN)) && [[ -z $ROOT_PREFIX ]] && [[ $(id -u) -ne 0 ]]; then
    die "нужен root: sudo $0 $*  (без изменений: --dry-run; песочница: --root DIR)"
fi

R_APP="$ROOT_PREFIX$APP_DIR"
R_UNIT="$ROOT_PREFIX$UNIT_PATH"
R_SUDOERS="$ROOT_PREFIX$SUDOERS_PATH"
R_CLI="$ROOT_PREFIX$CLI_PATH"
STATE_DIR="$ROOT_PREFIX$TARGET_HOME/.local/state/$DATA_DIR_NAME"
BACKUP_ROOT="$STATE_DIR/backups"
BACKUP_DIR="$BACKUP_ROOT/$(date -u +%Y%m%dT%H%M%SZ)"
[[ -e $BACKUP_DIR ]] && BACKUP_DIR="$BACKUP_DIR-$$"

OWN=()
if [[ -z $ROOT_PREFIX ]]; then
    OWN=(-o root -g root)
fi

# --- 2. Дистрибутив ---------------------------------------------------------
is_dist_root() {
    local d=$1
    [[ -x $d/app/v2rayN ]] \
        && [[ -f $d/app/v2rayN.dll ]] \
        && [[ -x $d/bin/sing_box/sing-box ]] \
        && [[ -f $d/tools/v2rayn-ctl ]] \
        && [[ -f $d/packaging/v2rayn-core.service ]] \
        && [[ -f $d/packaging/sudoers.d/90-v2rayn-liberty ]]
}

resolve_source() {
    local candidate
    if [[ -n $SOURCE ]]; then
        is_dist_root "$SOURCE" || die "в --source нет полного дистрибутива: $SOURCE"
        SOURCE=$(cd "$SOURCE" && pwd)
        return 0
    fi
    for candidate in "$HERE" "$HERE/.." "$HERE/../.." "$HERE"/../../dist/stage/v2rayn-liberty-*; do
        [[ -d $candidate ]] || continue
        if is_dist_root "$candidate"; then
            SOURCE=$(cd "$candidate" && pwd)
            return 0
        fi
    done
    die "дистрибутив не найден. Соберите его: scripts/build-dist.sh, либо укажите --source <каталог>"
}
resolve_source

validate_payload() {
    local f missing=0
    for f in app/v2rayN app/v2rayN.dll bin/sing_box/sing-box tools/v2rayn-ctl \
             tools/v2rayn_mcp/server.py packaging/v2rayn-core.service \
             packaging/sudoers.d/90-v2rayn-liberty VERSION; do
        if [[ ! -e "$SOURCE/$f" ]]; then
            printf '[install] нет файла дистрибутива: %s\n' "$f" >&2
            missing=1
        fi
    done
    ((missing == 0)) || die "дистрибутив неполный: $SOURCE"
    [[ -x "$SOURCE/app/v2rayN" ]] || die "app/v2rayN не исполняем"
    [[ -x "$SOURCE/bin/sing_box/sing-box" ]] || die "bin/sing_box/sing-box не исполняем"
    [[ -f "$SOURCE/share/sample/custom_routing_liberty.json" ]] \
        || die "нет share/sample/custom_routing_liberty.json (G-12)"

    local exec_count
    exec_count=$(grep -c '^ExecStart=' "$SOURCE/packaging/v2rayn-core.service" || true)
    [[ $exec_count == 1 ]] \
        || die "в unit должно быть ровно одно ExecStart (sing-box-only, R-02); найдено: $exec_count"
    grep -q "^ExecStart=$APP_DIR/bin/sing_box/sing-box " "$SOURCE/packaging/v2rayn-core.service" \
        || die "ExecStart в unit не указывает на $APP_DIR/bin/sing_box/sing-box"
    grep -q "$DATA_DIR_NAME/binConfigs" "$SOURCE/packaging/v2rayn-core.service" \
        || die "unit читает не каталог данных $DATA_DIR_NAME"

    command -v visudo >/dev/null || die "visudo не найден: проверка sudoers невозможна"
    visudo -cf "$SOURCE/packaging/sudoers.d/90-v2rayn-liberty" >/dev/null 2>&1 \
        || die "sudoers дистрибутива не проходит visudo -cf"
    VERSION=$(head -n 1 "$SOURCE/VERSION" | tr -d '[:space:]')
    [[ -n $VERSION ]] || die "пустой VERSION в дистрибутиве"
}
validate_payload

CORE_VERSION=$("$SOURCE/bin/sing_box/sing-box" version 2>/dev/null | head -n 1 || true)
[[ -n $CORE_VERSION ]] || CORE_VERSION="sing-box (версия не определилась)"

printf '=== v2rayN-Liberty: установка ===\n'
if ((DRY_RUN)); then
    printf 'режим:        DRY-RUN (ничего не меняется, root не требуется)\n'
elif [[ -n $ROOT_PREFIX ]]; then
    printf 'режим:        песочница --root %s (systemd не трогается)\n' "$ROOT_PREFIX"
else
    printf 'режим:        реальная установка (root)\n'
fi
printf 'источник:     %s\n' "$SOURCE"
printf 'версия:       %s\n' "$VERSION"
printf 'пользователь: %s (%s), группа %s\n' "$TARGET_USER" "$TARGET_HOME" "$TARGET_GROUP"
printf 'бэкап:        %s\n' "$BACKUP_DIR"

# --- 3. Проверки (до любых изменений) ---------------------------------------
section "1. Проверка дистрибутива (ничего не меняется)"
note "app:      $(find "$SOURCE/app" -type f | wc -l) файлов, apphost $(du -h "$SOURCE/app/v2rayN" | cut -f1)"
note "ядро:     $CORE_VERSION (bin/sing_box/sing-box)"
note "unit:     ровно один ExecStart → $APP_DIR/bin/sing_box/sing-box"
note "sudoers:  visudo -cf — parsed OK"
note "tools:    CLI + MCP + unittest'ы"
note "share:    sample/custom_routing_liberty.json (G-12), srss/ ($(find "$SOURCE/share/srss" -name '*.srs' | wc -l) .srs, G-07)"

# --- 4. Откат при сбое ------------------------------------------------------
# Определён до бэкапов: сбой на любом шаге (включая перемещение старого /opt)
# должен возвращать систему в исходное состояние.
systemd_reload() {
    [[ -n $ROOT_PREFIX ]] && return 0
    command -v systemctl >/dev/null || return 0
    [[ -d /run/systemd/system ]] || return 0
    systemctl daemon-reload
}

restore_or_remove() {
    local path=$1 display=$2 rel src
    rel=${path#"$ROOT_PREFIX"}
    rel=${rel#/}
    src="$BACKUP_DIR/files/$rel"
    if [[ -n $BACKUP_DIR && -e $src ]]; then
        mkdir -p "$(dirname "$path")"
        rm -f "$path"
        cp -a "$src" "$path"
        printf '  [rollback] восстановлен %s из бэкапа\n' "$display" >&2
    else
        rm -f "$path"
        printf '  [rollback] удалён %s (install его создал)\n' "$display" >&2
    fi
}

on_error() {
    local rc=$?
    trap - ERR
    set +e
    if ((DRY_RUN)); then
        printf '\n[install] СБОЙ в dry-run (код %s): изменений нет\n' "$rc" >&2
        exit "$rc"
    fi
    printf '\n[install] СБОЙ (код %s) — автоматический откат\n' "$rc" >&2
    if ((APP_MOVED)); then
        [[ -d $R_APP ]] && rm -rf "$R_APP"
        if [[ -n $BACKUP_DIR && -d $BACKUP_DIR/opt-v2rayn-liberty ]]; then
            mv "$BACKUP_DIR/opt-v2rayn-liberty" "$R_APP"
            printf '  [rollback] восстановлен каталог %s\n' "$R_APP" >&2
        fi
    elif ((APP_INSTALLED)); then
        rm -rf "$R_APP"
        printf '  [rollback] удалён каталог %s (создан install)\n' "$R_APP" >&2
    fi
    ((UNIT_INSTALLED)) && restore_or_remove "$R_UNIT" "$UNIT_PATH"
    ((SUDOERS_INSTALLED)) && restore_or_remove "$R_SUDOERS" "$SUDOERS_PATH"
    ((CLI_INSTALLED)) && restore_or_remove "$R_CLI" "$CLI_PATH"
    systemd_reload
    if [[ -n $BACKUP_DIR ]]; then
        printf '[install] откат завершён. Бэкапы сохранены: %s\n' "$BACKUP_DIR" >&2
    else
        printf '[install] откат завершён. Перезаписываемых файлов не было.\n' >&2
    fi
    exit "$rc"
}
trap 'on_error' ERR

# --- 5. Бэкап (S6) ----------------------------------------------------------
section "2. Бэкап затрагиваемых файлов (S6)"

# Первый бэкап = состояние ДО самой первой установки. Повторные установки его не
# перезаписывают, иначе uninstall вернул бы предыдущую версию приложения, а не
# исходные файлы системы.
FIRST_BACKUP_DIR=""
FIRST_BACKUP_KNOWN=0
if [[ -f $STATE_DIR/install-state.json ]]; then
    FIRST_BACKUP_DIR=$(grep -o '"firstBackupDir"[[:space:]]*:[[:space:]]*"[^"]*"' \
        "$STATE_DIR/install-state.json" | sed -E 's/.*:[[:space:]]*"([^"]*)"/\1/' | head -n 1 || true)
    if [[ -n $FIRST_BACKUP_DIR ]]; then
        FIRST_BACKUP_KNOWN=1
    else
        FIRST_BACKUP_DIR=$(grep -o '"backupDir"[[:space:]]*:[[:space:]]*"[^"]*"' \
            "$STATE_DIR/install-state.json" | sed -E 's/.*:[[:space:]]*"([^"]*)"/\1/' | head -n 1 || true)
        FIRST_BACKUP_KNOWN=1
    fi
    [[ $FIRST_BACKUP_KNOWN == 1 ]] && note "первый бэкап (для uninstall): ${FIRST_BACKUP_DIR:-нет}"
fi

backup_file() {
    local path=$1 display=$2 rel dest
    if [[ ! -e $path && ! -L $path ]]; then
        note "нет $display — бэкап не нужен"
        return 0
    fi
    rel=${path#"$ROOT_PREFIX"}
    rel=${rel#/}
    dest="$BACKUP_DIR/files/$rel"
    if ((DRY_RUN)); then
        printf '  [dry-run] бэкап %s → %s\n' "$display" "$dest"
        return 0
    fi
    mkdir -p "$(dirname "$dest")"
    cp -a "$path" "$dest"
    PREEXISTING["$rel"]=1
    BACKUP_DIR_CREATED=1
    printf '  [install] бэкап %s → %s\n' "$display" "$dest"
}
backup_file "$R_UNIT" "$UNIT_PATH"
backup_file "$R_SUDOERS" "$SUDOERS_PATH"
backup_file "$R_CLI" "$CLI_PATH"
if [[ -d $R_APP ]]; then
    if ((DRY_RUN)); then
        printf '  [dry-run] бэкап каталога %s → %s/opt-v2rayn-liberty (перемещение)\n' "$R_APP" "$BACKUP_DIR"
    else
        mkdir -p "$BACKUP_DIR"
        chmod 0750 "$BACKUP_DIR"
        mv "$R_APP" "$BACKUP_DIR/opt-v2rayn-liberty"
        APP_MOVED=1
        BACKUP_DIR_CREATED=1
        printf '  [install] бэкап каталога %s → %s/opt-v2rayn-liberty\n' "$R_APP" "$BACKUP_DIR"
    fi
else
    note "нет $R_APP — бэкап не нужен"
fi

if ((!DRY_RUN)); then
    if ((BACKUP_DIR_CREATED)); then
        mkdir -p "$BACKUP_DIR/files"
        chown "$TARGET_USER:$TARGET_GROUP" "$STATE_DIR" "$BACKUP_ROOT" "$BACKUP_DIR" 2>/dev/null || true
    else
        note "перезаписываемых файлов нет — каталог бэкапа не создаётся"
        BACKUP_DIR=""
    fi
fi
if ((!FIRST_BACKUP_KNOWN)); then
    FIRST_BACKUP_DIR=$BACKUP_DIR
fi

# --- 6. Установка -----------------------------------------------------------
install_app_tree() {
    mkdir -p "$R_APP"
    cp -a "$SOURCE/app" "$R_APP/app"
    mkdir -p "$R_APP/bin"
    cp -a "$SOURCE/bin/sing_box" "$R_APP/bin/"
    cp -a "$SOURCE/tools" "$R_APP/tools"
    cp -a "$SOURCE/share" "$R_APP/share"
    cp -a "$SOURCE/packaging" "$R_APP/packaging"
    install -m 0644 "$SOURCE/VERSION" "$R_APP/VERSION"
    install -m 0644 "$SOURCE/BUILD-INFO" "$R_APP/BUILD-INFO"
    APP_INSTALLED=1
}
install_unit() {
    mkdir -p "$(dirname "$R_UNIT")"
    install -m 0644 "${OWN[@]}" "$SOURCE/packaging/v2rayn-core.service" "$R_UNIT"
    UNIT_INSTALLED=1
}
install_sudoers() {
    mkdir -p "$(dirname "$R_SUDOERS")"
    install -m 0440 "${OWN[@]}" "$SOURCE/packaging/sudoers.d/90-v2rayn-liberty" "$R_SUDOERS"
    SUDOERS_INSTALLED=1
    visudo -cf "$R_SUDOERS" >/dev/null 2>&1 || {
        printf '[install] ОШИБКА: установленный sudoers не проходит visudo -cf\n' >&2
        return 1
    }
}
install_cli() {
    local tmp
    tmp=$(mktemp)
    {
        printf '#!/bin/sh\n'
        printf '# v2rayn-ctl — control layer v2rayN-Liberty (R5). Установлено scripts/install.sh.\n'
        printf 'exec /usr/bin/env python3 %s/tools/v2rayn-ctl "$@"\n' "$R_APP"
    } > "$tmp"
    mkdir -p "$(dirname "$R_CLI")"
    install -m 0755 "${OWN[@]}" "$tmp" "$R_CLI"
    rm -f "$tmp"
    CLI_INSTALLED=1
}

failpoint() {
    ((DRY_RUN)) && return 0
    [[ -n $ROOT_PREFIX ]] || return 0
    [[ ${V2RAYN_INSTALL_FAIL_AT:-} == "$1" ]] || return 0
    printf '  [test] принудительный сбой на шаге %s (только --root)\n' "$1" >&2
    return 1
}

section "3. Установка"
plan_or "приложение + ядро + tools + share + packaging → $R_APP" install_app_tree
failpoint after-app

plan_or "unit → $UNIT_PATH" install_unit
failpoint after-unit

plan_or "sudoers → $SUDOERS_PATH (0440, visudo -cf)" install_sudoers
failpoint after-sudoers

plan_or "CLI-обёртка → $CLI_PATH" install_cli
failpoint after-cli

plan_or "systemctl daemon-reload (юнит не включается и не запускается)" systemd_reload

write_state() {
    mkdir -p "$STATE_DIR"
    local rel first=1
    {
        printf '{\n'
        printf '  "schemaVersion": 1,\n'
        printf '  "version": "%s",\n' "$VERSION"
        printf '  "installedAt": "%s",\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)"
        printf '  "source": "%s",\n' "$SOURCE"
        printf '  "targetUser": "%s",\n' "$TARGET_USER"
        printf '  "rootPrefix": "%s",\n' "$ROOT_PREFIX"
        printf '  "backupDir": "%s",\n' "$BACKUP_DIR"
        printf '  "firstBackupDir": "%s",\n' "$FIRST_BACKUP_DIR"
        printf '  "paths": {\n'
        printf '    "app": "%s",\n' "$APP_DIR"
        printf '    "unit": "%s",\n' "$UNIT_PATH"
        printf '    "sudoers": "%s",\n' "$SUDOERS_PATH"
        printf '    "cli": "%s",\n' "$CLI_PATH"
        printf '    "mcp": "%s/tools/v2rayn_mcp/server.py"\n' "$APP_DIR"
        printf '  },\n'
        printf '  "backedUpBeforeInstall": ['
        for rel in "${!PREEXISTING[@]}"; do
            if ((first)); then
                first=0
                printf '\n'
            else
                printf ',\n'
            fi
            printf '    "%s"' "$rel"
        done
        ((first)) || printf '\n  '
        printf ']\n'
        printf '}\n'
    } > "$STATE_DIR/install-state.json"
    chown "$TARGET_USER:$TARGET_GROUP" "$STATE_DIR/install-state.json" 2>/dev/null || true
}
plan_or "манифест установки → $STATE_DIR/install-state.json" write_state

# --- 7. Итог ----------------------------------------------------------------
if ((DRY_RUN)); then
    printf '\n=== DRY-RUN: план выше, изменений НЕ вносилось ===\n'
else
    printf '\n=== установка завершена ===\n'
fi
printf '  приложение: %s (версия %s)\n' "$APP_DIR" "$VERSION"
printf '  ядро:       %s/bin/sing_box/sing-box (%s)\n' "$APP_DIR" "$CORE_VERSION"
printf '  unit:       %s (НЕ включён: enable/start — W11/W12)\n' "$UNIT_PATH"
printf '  sudoers:    %s (0440 root:root, visudo -cf OK)\n' "$SUDOERS_PATH"
printf '  CLI:        %s\n' "$CLI_PATH"
printf '  MCP:        %s/tools/v2rayn_mcp/server.py\n' "$APP_DIR"
printf '  бэкап:      %s\n' "$BACKUP_DIR"
printf '  данные:     %s/.local/share/%s (не создаётся install; без --purge uninstall не трогает)\n' \
    "$TARGET_HOME" "$DATA_DIR_NAME"
printf '\n  проверка:   %s/scripts/smoke.sh  (из дистрибутива)\n' "$APP_DIR"
