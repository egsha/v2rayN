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
# /var/lib/v2rayn-liberty/backups/<timestamp>/ (root:root 0700; последний бэкап или
# --backup DIR).
#
# A-05 (аудит W09): каталог бэкапа обязан быть root-owned и лежать внутри
# /var/lib/v2rayn-liberty/backups — иначе пользователь подменил бы sudoers/unit,
# которые uninstall вернёт в /etc ОТ ROOT. Восстанавливаемые файлы повторно
# проверяются структурно (эталон R-01 для sudoers, allowlist для unit).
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
VALIDATE_LIB="$HERE/lib/v2rayn-validate.sh"
[[ -f $VALIDATE_LIB ]] || { printf '[uninstall] ОШИБКА: нет %s\n' "$VALIDATE_LIB" >&2; exit 1; }
# shellcheck source=lib/v2rayn-validate.sh
. "$VALIDATE_LIB"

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
RESTORE_FAILED=0
STEP_LOG=()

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
        STEP_LOG+=("$desc")
        "$@"
    fi
}
usage() { sed -n '2,38p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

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
# A-05: тот же root-owned каталог, что у install.sh (вне контроля пользователя).
BACKUP_ROOT="$ROOT_PREFIX/var/lib/v2rayn-liberty/backups"
DATA_DIR="$ROOT_PREFIX$TARGET_HOME/.local/share/$DATA_DIR_NAME"
INSTALL_STATE="$STATE_DIR/install-state.json"

# Защита от опечаток: удаляем только каталоги с суффиксом -Liberty.
[[ $DATA_DIR == */"$DATA_DIR_NAME" ]] || die "внутренняя ошибка: неожиданный путь данных: $DATA_DIR"
[[ $STATE_DIR == */"$DATA_DIR_NAME" ]] || die "внутренняя ошибка: неожиданный путь состояния: $STATE_DIR"

# A-17: падение на середине не должно оставлять оператора без информации.
# Скрипт идемпотентен (уже удалённое/восстановленное не дублируется), поэтому
# внятное «что сделано» + повторный запуск — достаточный план восстановления.
on_error() {
    local rc=$? s
    trap - ERR
    set +e
    printf '\n[uninstall] СБОЙ (код %s) на шаге: %s\n' "$rc" "${STEP_LOG[${#STEP_LOG[@]}-1]:-начало работы}" >&2
    printf '[uninstall] уже выполнено (повторный запуск безопасен, идемпотентность):\n' >&2
    if ((${#STEP_LOG[@]})); then
        for s in "${STEP_LOG[@]}"; do printf '  - %s\n' "$s" >&2; done
    else
        printf '  - ничего не изменено\n' >&2
    fi
    printf '[uninstall] устраните причину и запустите снова — состояние сойдётся.\n' >&2
    exit "$rc"
}
trap 'on_error' ERR

# --- Бэкап для восстановления ------------------------------------------------
# A-05: доверенный каталог бэкапа — только root-owned каталог внутри
# /var/lib/v2rayn-liberty/backups. Путь из install-state.json (каталог состояния
# принадлежит пользователю!) сам по себе доверием не пользуется: root не возвращает
# в /etc данные из-под контроля непривилегированного процесса.
backup_dir_is_trusted() {
    local dir=$1 real owner mode
    [[ -d $dir ]] || return 1
    if [[ -L $dir ]]; then
        printf '[uninstall] ВНИМАНИЕ: %s — симлинк, каталог бэкапа не принимается\n' "$dir" >&2
        return 1
    fi
    real=$(realpath -- "$dir" 2>/dev/null) || return 1
    if [[ $real != "$(realpath -m -- "$BACKUP_ROOT")"/* ]]; then
        printf '[uninstall] ВНИМАНИЕ: %s вне %s — не восстанавливаем (A-05)\n' "$real" "$BACKUP_ROOT" >&2
        return 1
    fi
    if [[ -z $ROOT_PREFIX ]]; then
        owner=$(stat -c '%U:%G' -- "$real")
        if [[ $owner != root:root ]]; then
            printf '[uninstall] ВНИМАНИЕ: бэкап %s принадлежит %s, а не root:root — не восстанавливаем (A-05)\n' \
                "$real" "$owner" >&2
            return 1
        fi
        mode=$(stat -c '%a' -- "$real")
        if (( (8#$mode & 8#022) != 0 )); then
            printf '[uninstall] ВНИМАНИЕ: бэкап %s доступен на запись группе/другим (0%s) — не восстанавливаем\n' \
                "$real" "$mode" >&2
            return 1
        fi
    fi
    return 0
}

accept_backup_dir() {
    backup_dir_is_trusted "$1" || return 1
    BACKUP_DIR=$1
    return 0
}

resolve_backup_dir() {
    if [[ -n $BACKUP_ARG ]]; then
        [[ -d $BACKUP_ARG ]] || die "нет каталога бэкапа: $BACKUP_ARG"
        accept_backup_dir "$(cd "$BACKUP_ARG" && pwd)" \
            || die "--backup $BACKUP_ARG не принят: нужен root-owned каталог внутри $BACKUP_ROOT (A-05)"
        return 0
    fi
    local first last
    if [[ -f $INSTALL_STATE ]]; then
        # firstBackupDir — состояние ДО первой установки; пустое значение означает
        # «до установки наших файлов не было», и тогда восстанавливать нечего.
        if grep -q '"firstBackupDir"' "$INSTALL_STATE"; then
            first=$(grep -o '"firstBackupDir"[[:space:]]*:[[:space:]]*"[^"]*"' "$INSTALL_STATE" \
                | sed -E 's/.*:[[:space:]]*"([^"]*)"/\1/' | head -n 1 || true)
            if [[ -n $first ]]; then
                accept_backup_dir "$first" || BACKUP_DIR=""
            else
                BACKUP_DIR=""
            fi
            return 0
        fi
        last=$(grep -o '"backupDir"[[:space:]]*:[[:space:]]*"[^"]*"' "$INSTALL_STATE" \
            | sed -E 's/.*:[[:space:]]*"([^"]*)"/\1/' | head -n 1 || true)
        if [[ -n $last ]]; then
            accept_backup_dir "$last" || BACKUP_DIR=""
            return 0
        fi
    fi
    if [[ -d $BACKUP_ROOT ]]; then
        local latest
        latest=$(find "$BACKUP_ROOT" -mindepth 1 -maxdepth 1 -type d -printf '%f\n' | LC_ALL=C sort | tail -n 1 || true)
        if [[ -n $latest ]]; then
            accept_backup_dir "$BACKUP_ROOT/$latest" || BACKUP_DIR=""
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

# A-05: то, что root вернёт в /etc, повторно проверяется по содержимому. Каталог
# бэкапа уже root-owned, но проверка дешёвая: подменённый sudoers с `ALL` или unit
# с `User=root` не должны попасть в /etc даже при ошибке в правах каталога.
validate_restored_file() {
    local rel=$1 src=$2 unit_user unit_group
    case $rel in
        etc/sudoers.d/*)
            validate_sudoers_file "$src" "$TARGET_USER"
            ;;
        etc/systemd/system/*)
            unit_user=$(sed -n 's/^User=//p' "$src" | head -n 1)
            unit_group=$(sed -n 's/^Group=//p' "$src" | head -n 1)
            # W12-F: бэкап может содержать unit до-W12-F с `%h` — это «состояние ДО
            # установки», и откат обязан его вернуть. Структурные проверки (allowlist,
            # User≠root, capabilities, ExecStart → $APP_DIR/sing-box) остаются; сверка
            # путей с home пропускается (6-й аргумент ALLOW_LEGACY_HOME=1), 5-й пуст —
            # home вычислится через getent по User= из самого бэкапа.
            validate_unit_file "$src" "${unit_user:-$TARGET_USER}" \
                "${unit_group:-$TARGET_GROUP}" "$APP_DIR" "" 1
            ;;
        *) return 0 ;;
    esac
}

restore_file() {
    local src=$1 path=$2 rel=$3 mode=0644
    case $rel in
        *sudoers.d/*)     mode=0440 ;;
        *bin/v2rayn-ctl)  mode=0755 ;;
    esac
    mkdir -p "$(dirname "$path")"
    rm -f "$path"
    # Владельца/режим не наследуем от источника: у /etc-файлов они нормализуются
    # (A-05), иначе восстановленный файл мог бы остаться user-owned.
    cp -a --no-preserve=ownership "$src" "$path"
    chmod "$mode" "$path"
    if [[ -z $ROOT_PREFIX ]]; then
        chown root:root "$path"
    fi
}
restore_or_remove() {
    local path=$1 display=$2 rel src
    rel=${path#"$ROOT_PREFIX"}
    rel=${rel#/}
    src="$BACKUP_DIR/files/$rel"
    if [[ -n $BACKUP_DIR && -e $src ]]; then
        if ! validate_restored_file "$rel" "$src"; then
            RESTORE_FAILED=1
            printf '  [uninstall] ПРОПУСК: %s не прошёл проверку содержимого (A-05) —\n' "$display" >&2
            printf '              оставляю установленный файл; восстановите вручную после проверки\n' >&2
            return 0
        fi
        do_or_plan "восстановить $display из $src" restore_file "$src" "$path" "$rel"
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
        # A-05: имена берутся из install-state.json (user-writable) — только
        # безопасный basename <tag>.srs, иначе rm -f ушёл бы по чужому пути.
        if ! srs_name_ok "$name"; then
            printf '  [uninstall] пропуск небезопасного имени SRS: %s\n' "$name" >&2
            continue
        fi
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

# A-05/A-17: если часть /etc-файлов не восстановлена (не прошли проверку содержимого),
# это не «тихий успех»: оператор должен увидеть код возврата.
if ((RESTORE_FAILED)); then
    printf '\n[uninstall] ВНИМАНИЕ: часть файлов не восстановлена — не прошли проверку (A-05), см. выше\n' >&2
    exit 1
fi
exit 0
