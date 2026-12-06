#!/usr/bin/env bash
# =============================================================================
# uninstall.sh — удаление v2rayN-Liberty, установленного scripts/install.sh (W08).
#
# Удаляет РОВНО то, что поставил install.sh:
#   /opt/v2rayn-liberty
#   /etc/systemd/system/v2rayn-core.service
#   /etc/sudoers.d/90-v2rayn-liberty
#   /usr/local/bin/v2rayn-ctl
#   ~/.local/share/v2rayN-Liberty/bin/srss/<файлы из seededSrss>   (G-07)
#   ~/.local/state/v2rayN-Liberty/install-state.json
#
# и восстанавливает файлы, которые были перезаписаны при установке, из
# ~/.local/state/v2rayN-Liberty/backups/<timestamp>/ (последний бэкап или --backup DIR).
#
# НЕ трогает:
#   * ~/.local/share/v2rayN-Liberty (данные приложения) — только с явным --purge;
#   * ~/.local/share/v2rayN (каталог AUR-клиента v2rayN 7.25.6);
#   * Happ / Hiddify (их файлы, юниты и автозапуск);
#   * kill-switch (в Liberty его нет) и маршруты вне остановки службы.
#
# Флаги:
#   --dry-run        показать план, ничего не менять (root не требуется)
#   --purge          удалить также данные и состояние приложения (нужен --yes)
#   --yes            подтверждение для --purge в неинтерактивном режиме
#   --keep-service   не останавливать/не выключать v2rayn-core.service
#   --backup DIR     конкретный каталог бэкапа (по умолчанию — из install-state.json
#                    либо последний в ~/.local/state/v2rayN-Liberty/backups/)
#   --user NAME      чей домашний каталог/бэкапы (по умолчанию SUDO_USER)
#   --root DIR       DESTDIR-песочница (для проверки без изменения системы)
#   -h, --help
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
PURGE=0
YES=0
KEEP_SERVICE=0
BACKUP_ARG=""
ROOT_PREFIX=""
TARGET_USER=""
TARGET_HOME=""
TARGET_GROUP=""
BACKUP_DIR=""
STATE_DIR=""
INSTALL_STATE=""

die() { printf '[uninstall] ОШИБКА: %s\n' "$*" >&2; exit 1; }
note() { printf '  %s\n' "$*"; }
section() { printf '\n== %s\n' "$*"; }
do_or_plan() {
    local desc=$1
    shift
    if ((DRY_RUN)); then
        printf '  [dry-run] %s\n' "$desc"
    else
        printf '  [uninstall] %s\n' "$desc"
        "$@"
    fi
}
usage() { sed -n '2,37p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

while (($#)); do
    case $1 in
        --dry-run)      DRY_RUN=1; shift ;;
        --purge)        PURGE=1; shift ;;
        --yes)          YES=1; shift ;;
        --keep-service) KEEP_SERVICE=1; shift ;;
        --backup)       BACKUP_ARG=${2:?--backup требует каталог}; shift 2 ;;
        --user)         TARGET_USER=${2:?--user требует имя}; shift 2 ;;
        --root)         ROOT_PREFIX=${2:?--root требует каталог}; shift 2 ;;
        -h|--help)      usage; exit 0 ;;
        *) die "неизвестный аргумент: $1 (см. --help)" ;;
    esac
done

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
        die "запущено от root без sudo: укажите --user <имя>"
    fi
fi
TARGET_HOME=$(getent passwd "$TARGET_USER" | cut -d: -f6)
[[ -n $TARGET_HOME && -d $TARGET_HOME ]] || die "не найден домашний каталог $TARGET_USER"
TARGET_GROUP=$(id -gn "$TARGET_USER")

if ((!DRY_RUN)) && [[ -z $ROOT_PREFIX ]] && [[ $(id -u) -ne 0 ]]; then
    die "нужен root: sudo $0 $*  (без изменений: --dry-run)"
fi

R_APP="$ROOT_PREFIX$APP_DIR"
R_UNIT="$ROOT_PREFIX$UNIT_PATH"
R_SUDOERS="$ROOT_PREFIX$SUDOERS_PATH"
R_CLI="$ROOT_PREFIX$CLI_PATH"
STATE_DIR="$ROOT_PREFIX$TARGET_HOME/.local/state/$DATA_DIR_NAME"
BACKUP_ROOT="$STATE_DIR/backups"
DATA_DIR="$ROOT_PREFIX$TARGET_HOME/.local/share/$DATA_DIR_NAME"
INSTALL_STATE="$STATE_DIR/install-state.json"

# Защита от опечаток: удаляем только каталоги с суффиксом -Liberty.
[[ $DATA_DIR == */"$DATA_DIR_NAME" ]] || die "внутренняя ошибка: неожиданный путь данных: $DATA_DIR"
[[ $STATE_DIR == */"$DATA_DIR_NAME" ]] || die "внутренняя ошибка: неожиданный путь состояния: $STATE_DIR"

# --- Бэкап для восстановления ------------------------------------------------
resolve_backup_dir() {
    if [[ -n $BACKUP_ARG ]]; then
        [[ -d $BACKUP_ARG ]] || die "нет каталога бэкапа: $BACKUP_ARG"
        BACKUP_DIR=$(cd "$BACKUP_ARG" && pwd)
        return 0
    fi
    if [[ -f $INSTALL_STATE ]]; then
        local first last
        # firstBackupDir — состояние ДО первой установки; пустое значение означает
        # «до установки наших файлов не было», и тогда восстанавливать нечего.
        if grep -q '"firstBackupDir"' "$INSTALL_STATE"; then
            first=$(grep -o '"firstBackupDir"[[:space:]]*:[[:space:]]*"[^"]*"' "$INSTALL_STATE" \
                | sed -E 's/.*:[[:space:]]*"([^"]*)"/\1/' | head -n 1 || true)
            if [[ -n $first && -d $first ]]; then
                BACKUP_DIR=$first
            else
                BACKUP_DIR=""
            fi
            return 0
        fi
        last=$(grep -o '"backupDir"[[:space:]]*:[[:space:]]*"[^"]*"' "$INSTALL_STATE" \
            | sed -E 's/.*:[[:space:]]*"([^"]*)"/\1/' | head -n 1 || true)
        if [[ -n $last && -d $last ]]; then
            BACKUP_DIR=$last
            return 0
        fi
    fi
    if [[ -d $BACKUP_ROOT ]]; then
        local latest
        latest=$(find "$BACKUP_ROOT" -mindepth 1 -maxdepth 1 -type d -printf '%f\n' | LC_ALL=C sort | tail -n 1 || true)
        if [[ -n $latest ]]; then
            BACKUP_DIR="$BACKUP_ROOT/$latest"
            return 0
        fi
    fi
    BACKUP_DIR=""
}
resolve_backup_dir

INSTALLED_VERSION=""
if [[ -f $INSTALL_STATE ]]; then
    INSTALLED_VERSION=$(grep -o '"version"[[:space:]]*:[[:space:]]*"[^"]*"' "$INSTALL_STATE" \
        | sed -E 's/.*:[[:space:]]*"([^"]*)"/\1/' | head -n 1 || true)
fi

# G-07: список файлов SRS, разложенных install'ом, читается ДО удаления состояния —
# позже install-state.json уже удалён, и удалять было бы нечего.
SRS_RUNTIME_DIR="$DATA_DIR/bin/srss"
SEEDED_SRS_FROM_STATE=()
if [[ -f $INSTALL_STATE ]]; then
    while IFS= read -r srs_name; do
        [[ -n $srs_name ]] && SEEDED_SRS_FROM_STATE+=("$srs_name")
    done < <(sed -n '/"seededSrss"/,/]/p' "$INSTALL_STATE" \
        | grep -o '"[^"]*\.srs"' | tr -d '"' || true)
fi

printf '=== v2rayN-Liberty: удаление ===\n'
if ((DRY_RUN)); then
    printf 'режим:        DRY-RUN (ничего не меняется, root не требуется)\n'
elif [[ -n $ROOT_PREFIX ]]; then
    printf 'режим:        песочница --root %s (systemd не трогается)\n' "$ROOT_PREFIX"
else
    printf 'режим:        реальное удаление (root)\n'
fi
printf 'пользователь: %s (%s)\n' "$TARGET_USER" "$TARGET_HOME"
[[ -n $INSTALLED_VERSION ]] && printf 'версия:       %s (из install-state.json)\n' "$INSTALLED_VERSION"
if [[ -n $BACKUP_DIR ]]; then
    printf 'бэкап:        %s\n' "$BACKUP_DIR"
else
    printf 'бэкап:        не найден — восстанавливать нечего, удаляются только пути install\n'
fi
if ((PURGE)); then
    printf 'purge:        ДА — будут удалены данные и состояние (%s, %s)\n' "$DATA_DIR" "$STATE_DIR"
else
    printf 'purge:        нет — данные (%s) сохраняются\n' "$DATA_DIR"
fi

# Подтверждение purge (только реальный запуск, не dry-run)
if ((PURGE)) && ((!DRY_RUN)) && ((!YES)); then
    if [[ -t 0 ]]; then
        printf '\nУдалить данные приложения (%s)? Введите "yes": ' "$DATA_DIR"
        read -r answer
        [[ $answer == yes ]] || die "отменено пользователем"
    else
        die "--purge в неинтерактивном режиме требует --yes"
    fi
fi

# --- 1. Служба ---------------------------------------------------------------
section "1. Служба v2rayn-core"
if [[ -n $ROOT_PREFIX ]]; then
    note "песочница: systemd не трогается"
elif ((KEEP_SERVICE)); then
    note "--keep-service: служба не останавливается и не выключается"
elif [[ -e $R_UNIT ]] && command -v systemctl >/dev/null && [[ -d /run/systemd/system ]]; then
    if systemctl is-enabled --quiet "$UNIT_NAME" 2>/dev/null \
        || systemctl is-active --quiet "$UNIT_NAME" 2>/dev/null; then
        do_or_plan "systemctl disable --now $UNIT_NAME (TUN останавливается; прямой маршрут и kill-switch не затрагиваются)" \
            systemctl disable --now "$UNIT_NAME"
    else
        note "$UNIT_NAME не включён и не активен — останавливать нечего"
    fi
else
    note "unit не установлен — останавливать нечего"
fi

# --- 2. Файлы: восстановление бэкапов или удаление ---------------------------
section "2. Файлы (восстановление бэкапов / удаление)"
restore_file() {
    local src=$1 path=$2
    mkdir -p "$(dirname "$path")"
    rm -f "$path"
    cp -a "$src" "$path"
}
restore_or_remove() {
    local path=$1 display=$2 rel src
    rel=${path#"$ROOT_PREFIX"}
    rel=${rel#/}
    src="$BACKUP_DIR/files/$rel"
    if [[ -n $BACKUP_DIR && -e $src ]]; then
        do_or_plan "восстановить $display из $src" restore_file "$src" "$path"
    elif [[ -e $path || -L $path ]]; then
        do_or_plan "удалить $display (создан install)" rm -f "$path"
    else
        note "нет $display — пропуск"
    fi
}
restore_or_remove "$R_UNIT" "$UNIT_PATH"
restore_or_remove "$R_SUDOERS" "$SUDOERS_PATH"
restore_or_remove "$R_CLI" "$CLI_PATH"

if [[ -n $BACKUP_DIR && -d $BACKUP_DIR/opt-v2rayn-liberty ]]; then
    if ((DRY_RUN)); then
        printf '  [dry-run] удалить %s и вернуть каталог из бэкапа %s/opt-v2rayn-liberty\n' \
            "$R_APP" "$BACKUP_DIR"
    else
        [[ -d $R_APP ]] && rm -rf "$R_APP"
        mv "$BACKUP_DIR/opt-v2rayn-liberty" "$R_APP"
        printf '  [uninstall] каталог %s восстановлен из бэкапа\n' "$R_APP"
    fi
elif [[ -d $R_APP ]]; then
    do_or_plan "удалить каталог $R_APP (создан install)" rm -rf "$R_APP"
else
    note "нет $R_APP — пропуск"
fi

if [[ -e $INSTALL_STATE ]]; then
    do_or_plan "удалить $INSTALL_STATE" rm -f "$INSTALL_STATE"
else
    note "нет $INSTALL_STATE — пропуск"
fi

# --- 2b. Офлайн-комплект SRS (G-07) -----------------------------------------
# Удаляются ровно файлы, которые разложил install (install-state.json → seededSrss).
# Правила, догруженные самим клиентом (GeoFiles-update), не трогаются: они часть
# данных приложения.
section "2b. Комплект SRS (G-07)"
remove_seeded_srss() {
    local name
    for name in "$@"; do
        rm -f "$SRS_RUNTIME_DIR/$name"
    done
    rmdir "$SRS_RUNTIME_DIR" 2>/dev/null || true
    rmdir "$DATA_DIR/bin" 2>/dev/null || true
    # Каталог данных создаёт установщик (bin/srss); если приложение им ещё не
    # пользовалось и он пуст — убираем и его, чтобы не оставался пустой след.
    rmdir "$DATA_DIR" 2>/dev/null || true
}
if ((${#SEEDED_SRS_FROM_STATE[@]})); then
    note "разложено install'ом: ${#SEEDED_SRS_FROM_STATE[@]} файл(ов) в $SRS_RUNTIME_DIR"
    do_or_plan "удалить $SRS_RUNTIME_DIR/{${#SEEDED_SRS_FROM_STATE[@]} файлов, разложенных install}" \
        remove_seeded_srss "${SEEDED_SRS_FROM_STATE[@]}"
else
    note "комплект SRS install'ом не раскладывался (или состояние уже удалено) — пропуск"
fi

systemd_reload() {
    [[ -n $ROOT_PREFIX ]] && return 0
    command -v systemctl >/dev/null || return 0
    [[ -d /run/systemd/system ]] || return 0
    systemctl daemon-reload
}
do_or_plan "systemctl daemon-reload" systemd_reload

# --- 3. purge ----------------------------------------------------------------
if ((PURGE)); then
    section "3. --purge: данные и состояние"
    for target in "$DATA_DIR" "$STATE_DIR"; do
        if [[ -e $target ]]; then
            do_or_plan "удалить $target" rm -rf "$target"
        else
            note "нет $target — пропуск"
        fi
    done
else
    section "3. Данные"
    note "данные приложения не трогаются: $DATA_DIR"
    note "состояние (control.json, токены, бэкапы) сохранено: $STATE_DIR"
    note "Happ/Hiddify не затрагиваются"
fi

if ((DRY_RUN)); then
    printf '\n=== DRY-RUN: план выше, изменений НЕ вносилось ===\n'
else
    printf '\n=== удаление завершено ===\n'
fi
printf '  удалено/восстановлено согласно плану выше; бэкап: %s\n' "${BACKUP_DIR:-нет}"
