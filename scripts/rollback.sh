#!/usr/bin/env bash
# =============================================================================
# rollback.sh — точка отката деплоя и отложенный откат (S2, R-05; A-04 аудита W09).
#
# Зачем: до аудита W09 откат был только НЕМЕДЛЕННЫМ (control layer: snapshot →
# apply → health → restore). Для деплоя R-05 требует второй механизм: перед
# рискованным изменением ставится точка отката и таймер на N минут; если за N
# минут состояние не подтверждено (человеком/скриптом), деплой откатывается сам.
# Агент, потерявший связь, не может нажать «откат» — таймер сработает без него.
#
# Подкоманды:
#   arm      создать точку отката и взвести таймер (нужен root; --dry-run — без)
#              --minutes N        через сколько минут откатывать (0..1440; 0 = сразу,
#                                 для проверки механизма)
#              --step 'CMD'       шаг отката, повторяемый; порядок = порядок отката
#                                 (по умолчанию: остановить v2rayn-core.service)
#              --service NAME     служба, которую останавливать (v2rayn-core.service)
#              --root DIR         DESTDIR-песочница (systemd не трогается)
#              --dry-run          показать план, ничего не писать
#   confirm  подтвердить успех: снять таймер, пометить точку confirmed (идемпотентно)
#   run      выполнить откат; вызывается юнитом v2rayn-rollback.service по таймеру
#   status   показать состояние точки отката
#   help
#
# Где лежит состояние: /var/lib/v2rayn-liberty/deploy/ (root:root, 0700) — НЕ в
# домашнем каталоге пользователя: иначе непривилегированный процесс мог бы
# подменить точку отката, которую root применит по таймеру (тот же класс, что A-05).
#
# Шаги отката — доверенный root-ввод: их пишет только `arm`, запущенный от root.
#
# Связка с юнитами (W11 активирует, здесь только артефакты):
#   packaging/v2rayn-rollback.service  — ExecStart=rollback.sh run (root)
#   packaging/v2rayn-rollback.timer    — OnActiveSec=<N> мин, Unit=v2rayn-rollback.service
#   systemd-run --on-active=10min --unit=v2rayn-rollback …  — для произвольного N
#
# Примеры:
#   sudo scripts/rollback.sh arm --minutes 10 \
#        --step 'systemctl stop v2rayn-core.service' \
#        --step 'systemctl enable --now happd.service'
#   sudo scripts/rollback.sh confirm
#   scripts/rollback.sh status
#
# Коды возврата: 0 — успех (в т.ч. «нечего откатывать»), 1 — ошибка, 2 — нет прав.
# =============================================================================
set -Eeuo pipefail

UNIT_PATH=/etc/systemd/system/v2rayn-core.service
SUDOERS_PATH=/etc/sudoers.d/90-v2rayn-liberty
CLI_PATH=/usr/local/bin/v2rayn-ctl
ROLLBACK_UNIT=v2rayn-rollback.service
ROLLBACK_TIMER=v2rayn-rollback.timer
DATA_DIR_NAME=v2rayN-Liberty

CMD=""
MINUTES=""
ROOT_PREFIX=""
DRY_RUN=0
SERVICE=v2rayn-core.service
STEPS=()

die() { printf '[rollback] ОШИБКА: %s\n' "$*" >&2; exit 1; }
note() { printf '  %s\n' "$*"; }
log() { printf '[rollback] %s\n' "$*" >&2; }

usage() { sed -n '2,43p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

(( $# )) || { usage; exit 1; }
CMD=$1
shift
case $CMD in
    arm|confirm|run|status) ;;
    -h|--help|help) usage; exit 0 ;;
    *) die "неизвестная подкоманда: $CMD (arm|confirm|run|status)" ;;
esac

while (($#)); do
    case $1 in
        --minutes)  MINUTES=${2:?--minutes требует число}; shift 2 ;;
        --step)     STEPS+=("${2:?--step требует команду}"); shift 2 ;;
        --service)  SERVICE=${2:?--service требует имя}; shift 2 ;;
        --root)     ROOT_PREFIX=${2:?--root требует каталог}; shift 2 ;;
        --dry-run)  DRY_RUN=1; shift ;;
        -h|--help)  usage; exit 0 ;;
        *) die "неизвестный аргумент: $1 (см. --help)" ;;
    esac
done

if [[ -n $ROOT_PREFIX ]]; then
    [[ $ROOT_PREFIX == /* ]] || die "--root должен быть абсолютным путём"
    ROOT_PREFIX=${ROOT_PREFIX%/}
    [[ -d $ROOT_PREFIX ]] || die "нет каталога --root: $ROOT_PREFIX"
fi

STATE_ROOT="$ROOT_PREFIX/var/lib/v2rayn-liberty/deploy"
CURRENT="$STATE_ROOT/armed"
# Пользователь нужен только чтобы найти install-state.json в его домашнем каталоге.
TARGET_USER=${SUDO_USER:-}
if [[ -z $TARGET_USER || $TARGET_USER == root ]]; then
    TARGET_USER=$(id -un)
fi
if [[ $TARGET_USER == root ]]; then
    TARGET_USER=egsha
fi
TARGET_HOME=$(getent passwd "$TARGET_USER" 2>/dev/null | cut -d: -f6 || true)
[[ -n $TARGET_HOME && -d $TARGET_HOME ]] || TARGET_HOME="/home/$TARGET_USER"
INSTALL_STATE="$ROOT_PREFIX$TARGET_HOME/.local/state/$DATA_DIR_NAME/install-state.json"

need_root() {
    ((DRY_RUN)) && return 0
    [[ -n $ROOT_PREFIX ]] && return 0
    [[ $(id -u) -eq 0 ]] && return 0
    printf '[rollback] ОШИБКА: нужен root: sudo %s %s (или --root DIR / --dry-run)\n' "$0" "$CMD" >&2
    exit 2
}

now_epoch() { date -u +%s; }
iso_epoch() { date -u -d "@$1" +%Y-%m-%dT%H:%M:%SZ; }

meta_get() {  # meta_get FILE KEY → значение (строки "key": "value")
    local file=$1 key=$2
    grep -o "\"$key\"[[:space:]]*:[[:space:]]*\"[^\"]*\"" "$file" 2>/dev/null \
        | head -n 1 | sed -E 's/.*:[[:space:]]*"([^"]*)"/\1/' || true
}
meta_get_num() {
    local file=$1 key=$2
    grep -o "\"$key\"[[:space:]]*:[[:space:]]*[0-9]*" "$file" 2>/dev/null \
        | head -n 1 | sed -E 's/.*:[[:space:]]*//' || true
}
meta_set_str() {  # meta_set_str FILE KEY VALUE
    local file=$1 key=$2 value=$3
    sed -i -E "s|(\"$key\"[[:space:]]*:[[:space:]]*)\"[^\"]*\"|\1\"$value\"|" "$file"
}
meta_set_num() {
    local file=$1 key=$2 value=$3
    sed -i -E "s|(\"$key\"[[:space:]]*:[[:space:]]*)[0-9]+|\1$value|" "$file"
}

active_point() {
    [[ -f $CURRENT ]] || return 1
    local p
    p=$(head -n 1 "$CURRENT")
    [[ -n $p && -d $p ]] || return 1
    printf '%s' "$p"
}

# --- arm --------------------------------------------------------------------
cmd_arm() {
    [[ -n $MINUTES ]] || die "arm: нужен --minutes N (1..1440; 0 — только для проверки)"
    [[ $MINUTES =~ ^[0-9]+$ ]] || die "arm: --minutes должно быть целым числом"
    ((MINUTES <= 1440)) || die "arm: --minutes больше 1440 (сутки) — это не «короткое окно»"
    need_root

    ((${#STEPS[@]})) || STEPS=("systemctl stop $SERVICE")

    local ts point now deadline
    now=$(now_epoch)
    deadline=$((now + MINUTES * 60))
    ts=$(date -u -d "@$now" +%Y%m%dT%H%M%SZ)
    point="$STATE_ROOT/point-$ts"
    [[ -e $point ]] && point="$point-$$"

    printf '=== v2rayN-Liberty: точка отката ===\n'
    printf '  окно:      %s мин (до %s)\n' "$MINUTES" "$(iso_epoch "$deadline")"
    printf '  каталог:   %s\n' "$point"
    printf '  служба:    %s\n' "$SERVICE"
    printf '  шагов:     %s\n' "${#STEPS[@]}"

    if ((DRY_RUN)); then
        note "[dry-run] создать точку отката и взвести таймер на $MINUTES мин"
        local s
        for s in "${STEPS[@]}"; do note "[dry-run] шаг отката: $s"; done
        note "[dry-run] команда таймера: systemd-run --on-active=${MINUTES}min --unit=v2rayn-rollback $0 run"
        return 0
    fi

    install -d -m 0700 "$STATE_ROOT"
    install -d -m 0700 "$point" "$point/files"
    local rel src
    for rel in "${UNIT_PATH#/}" "${SUDOERS_PATH#/}" "${CLI_PATH#/}"; do
        src="$ROOT_PREFIX/$rel"
        [[ -e $src ]] || continue
        install -d -m 0700 "$point/files/$(dirname "$rel")"
        cp -a "$src" "$point/files/$rel"
        printf '%s\n' "$rel" >>"$point/files.list"
    done
    if [[ -f $INSTALL_STATE ]]; then
        cp -a "$INSTALL_STATE" "$point/install-state.json"
        printf 'install-state.json\n' >>"$point/files.list"
    fi

    {
        printf '{\n'
        printf '  "schema": "v2rayn-liberty/deploy-rollback/1",\n'
        printf '  "status": "armed",\n'
        printf '  "armedAt": "%s",\n' "$(iso_epoch "$now")"
        printf '  "deadline": "%s",\n' "$(iso_epoch "$deadline")"
        printf '  "deadlineEpoch": %s,\n' "$deadline"
        printf '  "minutes": %s,\n' "$MINUTES"
        printf '  "service": "%s",\n' "$SERVICE"
        printf '  "targetUser": "%s",\n' "$TARGET_USER"
        printf '  "steps": ['
        local first=1 s
        for s in "${STEPS[@]}"; do
            ((first)) || printf ', '
            first=0
            printf '"%s"' "$(printf '%s' "$s" | sed 's/\\/\\\\/g; s/"/\\"/g')"
        done
        printf '],\n'
        printf '  "restoredFrom": ["%s"]\n' "$(paste -sd'","' "$point/files.list" 2>/dev/null || true)"
        printf '}\n'
    } >"$point/meta.json"

    printf '%s\n' "$point" >"$CURRENT"
    chmod 0600 "$CURRENT"

    if [[ -z $ROOT_PREFIX ]]; then
        if command -v systemctl >/dev/null && [[ -d /run/systemd/system ]]; then
            # Таймер: штатный юнит (OnActiveSec) — для N по умолчанию; systemd-run —
            # для произвольного N, он же единственный способ задать окно из скрипта.
            if ! systemd-run --quiet --on-active="${MINUTES}min" --unit=v2rayn-rollback \
                    --description="v2rayN-Liberty: отложенный откат деплоя (S2)" \
                    "$0" run >/dev/null 2>&1; then
                log "ВНИМАНИЕ: таймер systemd-run не взведён; взведите вручную:"
                log "  systemd-run --on-active=${MINUTES}min --unit=v2rayn-rollback $0 run"
            fi
        else
            log "ВНИМАНИЕ: systemd недоступен — таймер не взведён (вручную: at/таймер W11)"
        fi
    fi
    printf '  статус:    armed (откат %s)\n' "$(iso_epoch "$deadline")"
    printf '  подтвердить: %s confirm\n' "$0"
}

# --- confirm ----------------------------------------------------------------
cmd_confirm() {
    local point
    point=$(active_point) || {
        printf '=== подтверждать нечего: активной точки отката нет ===\n'
        return 0
    }
    need_root
    local status
    status=$(meta_get "$point/meta.json" status)
    if [[ $status != armed ]]; then
        printf '  точка уже в состоянии %s — таймер не меняется\n' "${status:-неизвестно}"
        return 0
    fi
    if ((DRY_RUN)); then
        note "[dry-run] пометить $point как confirmed и снять таймер $ROLLBACK_TIMER"
        return 0
    fi
    meta_set_str "$point/meta.json" status confirmed
    if [[ -z $ROOT_PREFIX ]] && command -v systemctl >/dev/null && [[ -d /run/systemd/system ]]; then
        systemctl stop "$ROLLBACK_TIMER" >/dev/null 2>&1 || true
        systemctl stop "$ROLLBACK_UNIT" >/dev/null 2>&1 || true
    fi
    rm -f "$CURRENT"
    printf '=== деплой подтверждён: откат отменён (%s) ===\n' "$(basename "$point")"
}

# --- run (по таймеру) -------------------------------------------------------
cmd_run() {
    local point
    point=$(active_point) || {
        log "активной точки отката нет — делать нечего"
        return 0
    }
    local status deadline now step rc=0
    status=$(meta_get "$point/meta.json" status)
    deadline=$(meta_get_num "$point/meta.json" deadlineEpoch)
    now=$(now_epoch)
    if [[ $status != armed ]]; then
        log "точка $point в состоянии '$status' — откат не требуется"
        return 0
    fi
    if [[ -n $deadline ]] && ((now < deadline)) && [[ -z $ROOT_PREFIX ]]; then
        log "окно ещё не истекло (до $(iso_epoch "$deadline")) — откат отложен"
        return 0
    fi
    need_root
    printf '=== отложенный откат деплоя (%s) ===\n' "$(basename "$point")"
    if ((DRY_RUN)); then
        note "[dry-run] выполнить шаги отката из $point/meta.json"
        return 0
    fi

    # 1. Восстановить файлы, перезаписанные деплоем (/etc + CLI) — до остановки службы.
    local rel dest
    if [[ -f $point/files.list ]]; then
        while IFS= read -r rel; do
            [[ -n $rel ]] || continue
            [[ $rel == install-state.json ]] && continue
            if [[ -e $point/files/$rel ]]; then
                dest="$ROOT_PREFIX/$rel"
                install -d -m 0755 "$(dirname "$dest")"
                cp -a "$point/files/$rel" "$dest"
                printf '  [rollback] восстановлен /%s\n' "$rel"
            fi
        done <"$point/files.list"
    fi

    # 2. Выполнить шаги отката в записанном порядке.
    while IFS= read -r step; do
        [[ -n $step ]] || continue
        printf '  [rollback] шаг: %s\n' "$step"
        if ! bash -c "$step"; then
            printf '  [rollback] шаг завершился ошибкой (продолжаю остальные): %s\n' "$step" >&2
            rc=1
        fi
    done < <(grep -o '"steps"[[:space:]]*:[[:space:]]*\[[^]]*\]' "$point/meta.json" \
        | sed -E 's/^"steps"[[:space:]]*:[[:space:]]*\[//; s/\]$//' \
        | tr ',' '\n' | sed -E 's/^[[:space:]]*"//; s/"[[:space:]]*$//' || true)

    if [[ -z $ROOT_PREFIX ]] && command -v systemctl >/dev/null && [[ -d /run/systemd/system ]]; then
        systemctl daemon-reload >/dev/null 2>&1 || true
    fi
    meta_set_str "$point/meta.json" status rolled_back
    printf '  {"event":"rollback","at":"%s","point":"%s","rc":%s}\n' \
        "$(iso_epoch "$now")" "$point" "$rc" >>"$point/log.jsonl"
    rm -f "$CURRENT"
    if ((rc)); then
        printf '=== откат выполнен С ОШИБКАМИ (см. выше); проверьте связь (S1) ===\n'
    else
        printf '=== откат выполнен; проверьте связь (S1) ===\n'
    fi
    return "$rc"
}

# --- status -----------------------------------------------------------------
cmd_status() {
    local point active=1
    if ! point=$(active_point); then
        active=0
        # Активной точки нет (подтверждена/откачена) — показываем последнюю: иначе
        # после confirm/run состояние деплоя выглядело бы как «ничего не было».
        point=$(find "$STATE_ROOT" -mindepth 1 -maxdepth 1 -type d -name 'point-*' \
            -printf '%T@ %p\n' 2>/dev/null | sort -n | tail -n 1 | cut -d' ' -f2- || true)
        if [[ -z $point ]]; then
            printf 'точка отката: нет (деплой не взводился)\n'
            [[ -d $STATE_ROOT ]] && printf 'каталог: %s\n' "$STATE_ROOT"
            return 0
        fi
    fi
    if ((active == 0)); then
        printf 'точка отката: нет активной (последняя — %s)\n' "$(basename "$point")"
    fi
    local status deadline minutes
    status=$(meta_get "$point/meta.json" status)
    deadline=$(meta_get_num "$point/meta.json" deadlineEpoch)
    printf 'точка отката: %s\n' "$point"
    printf '  статус:  %s\n' "${status:-неизвестно}"
    if [[ -n $deadline ]]; then
        minutes=$(( (deadline - $(now_epoch)) / 60 ))
        ((minutes < 0)) && minutes=0
        printf '  дедлайн: %s (осталось ~%s мин)\n' "$(iso_epoch "$deadline")" "$minutes"
    fi
    printf '  шаги:\n'
    grep -o '"steps"[[:space:]]*:[[:space:]]*\[[^]]*\]' "$point/meta.json" 2>/dev/null \
        | sed -E 's/^"steps"[[:space:]]*:[[:space:]]*\[//; s/\]$//' \
        | tr ',' '\n' | sed -E 's/^[[:space:]]*"//; s/"[[:space:]]*$//' \
        | while IFS= read -r s; do [[ -n $s ]] && printf '    - %s\n' "$s"; done
    return 0
}

case $CMD in
    arm) cmd_arm ;;
    confirm) cmd_confirm ;;
    run) cmd_run ;;
    status) cmd_status ;;
esac
