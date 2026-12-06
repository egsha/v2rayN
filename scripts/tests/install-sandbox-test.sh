#!/usr/bin/env bash
# =============================================================================
# install-sandbox-test.sh — проверка install.sh/uninstall.sh в DESTDIR-песочнице.
#
# Ничего не устанавливает в систему: все пути — внутри mktemp-каталога (--root).
# Проверяет: установку, идемпотентность повторного запуска, бэкапы (S6),
# восстановление при uninstall и автоматический откат при сбое на середине.
#
# Запуск: scripts/tests/install-sandbox-test.sh [--source DIST_ROOT]
# Возврат: 0 — все проверки прошли, 1 — есть FAIL.
# =============================================================================
set -uo pipefail

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
SCRIPTS_DIR=$(cd -- "$HERE/.." && pwd)
REPO=$(cd -- "$SCRIPTS_DIR/.." && pwd)
PROJECT=$(cd -- "$REPO/.." && pwd)

SOURCE=""
while (($#)); do
    case $1 in
        --source) SOURCE=${2:?--source требует каталог}; shift 2 ;;
        -h|--help) sed -n '2,12p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) printf 'неизвестный аргумент: %s\n' "$1" >&2; exit 2 ;;
    esac
done

if [[ -z $SOURCE ]]; then
    SOURCE=$(find "$PROJECT/dist/stage" -mindepth 1 -maxdepth 1 -type d \
        -name 'v2rayn-liberty-*' -printf '%f\n' 2>/dev/null | LC_ALL=C sort -V | tail -n 1)
    [[ -n $SOURCE ]] && SOURCE="$PROJECT/dist/stage/$SOURCE"
fi
[[ -n $SOURCE && -x $SOURCE/app/v2rayN ]] || {
    printf 'нет собранного дистрибутива: сначала scripts/build-dist.sh\n' >&2
    exit 2
}

PASS=0
FAIL=0
ROWS=()
record() {
    local status=$1 name=$2 detail=${3:-}
    ROWS+=("$status"$'\t'"$name"$'\t'"$detail")
    case $status in
        OK) PASS=$((PASS + 1)) ;;
        FAIL) FAIL=$((FAIL + 1)) ;;
    esac
}
check() {
    local name=$1
    shift
    local out
    if out=$("$@" 2>&1); then
        record OK "$name" "${out%%$'\n'*}"
    else
        record FAIL "$name" "$(printf '%s\n' "$out" | tail -n 1)"
    fi
}
expect() {  # expect "описание" команда... (успех = 0)
    check "$@"
}
expect_fail() {  # expect_fail "описание" команда... (успех = ненулевой код)
    local name=$1
    shift
    local out
    if out=$("$@" 2>&1); then
        record FAIL "$name" "команда неожиданно завершилась успешно"
    else
        record OK "$name" "ненулевой код, как и ожидалось"
    fi
}

seed_preinstall() {  # $1 = sandbox
    local sb=$1
    mkdir -p "$sb/etc/systemd/system" "$sb/etc/sudoers.d" "$sb/usr/local/bin" "$sb/opt/v2rayn-liberty"
    printf 'PRE-INSTALL UNIT (не трогать)\n' > "$sb/etc/systemd/system/v2rayn-core.service"
    printf 'PRE-INSTALL SUDOERS (не трогать)\n' > "$sb/etc/sudoers.d/90-v2rayn-liberty"
    chmod 0644 "$sb/etc/sudoers.d/90-v2rayn-liberty"
    printf 'PRE-INSTALL CLI (не трогать)\n' > "$sb/usr/local/bin/v2rayn-ctl"
    printf '0.0.0-old\n' > "$sb/opt/v2rayn-liberty/VERSION"
    printf 'old app marker\n' > "$sb/opt/v2rayn-liberty/OLD-MARKER"
}

tree_hash() {  # $1 = sandbox: содержимое установленных путей (без home/state)
    (
        cd "$1" || return 1
        find opt etc usr -type f -print0 2>/dev/null | LC_ALL=C sort -z | xargs -0 -r sha256sum
    ) | sha256sum | cut -d' ' -f1
}

install_sb() { bash "$SCRIPTS_DIR/install.sh" --root "$1" --source "$SOURCE" "${@:2}"; }
uninstall_sb() { bash "$SCRIPTS_DIR/uninstall.sh" --root "$1" "${@:2}"; }

printf '=== install/uninstall sandbox (%s) ===\n' "$(basename "$SOURCE")"

# --- A. Установка поверх существующих файлов ---------------------------------
SB_A=$(mktemp -d)
seed_preinstall "$SB_A"
BEFORE_A=$(tree_hash "$SB_A")

expect "A1: install поверх существующих файлов" install_sb "$SB_A"
expect "A2: unit совпадает с дистрибутивом" cmp -s "$SOURCE/packaging/v2rayn-core.service" \
    "$SB_A/etc/systemd/system/v2rayn-core.service"
check "A3: sudoers 0440" test "$(stat -c %a "$SB_A/etc/sudoers.d/90-v2rayn-liberty")" = "440"
check "A4: app/v2rayN на месте" test -x "$SB_A/opt/v2rayn-liberty/app/v2rayN"
check "A5: ядро на месте" test -x "$SB_A/opt/v2rayn-liberty/bin/sing_box/sing-box"
check "A6: CLI-обёртка исполняема" test -x "$SB_A/usr/local/bin/v2rayn-ctl"
check "A7: CLI-обёртка указывает в песочницу" grep -q "$SB_A/opt/v2rayn-liberty/tools/v2rayn-ctl" \
    "$SB_A/usr/local/bin/v2rayn-ctl"
check "A8: share/sample (G-12) на месте" test -f \
    "$SB_A/opt/v2rayn-liberty/share/sample/custom_routing_liberty.json"

BACKUP_A=$(find "$SB_A/home" -type d -path '*/backups/20*' 2>/dev/null | head -n 1)
check "A9: каталог бэкапа создан" test -n "$BACKUP_A"
check "A10: в бэкапе старый unit" grep -q 'PRE-INSTALL UNIT' \
    "$BACKUP_A/files/etc/systemd/system/v2rayn-core.service"
check "A11: в бэкапе старый sudoers" grep -q 'PRE-INSTALL SUDOERS' \
    "$BACKUP_A/files/etc/sudoers.d/90-v2rayn-liberty"
check "A12: в бэкапе старый CLI" grep -q 'PRE-INSTALL CLI' \
    "$BACKUP_A/files/usr/local/bin/v2rayn-ctl"
check "A13: в бэкапе старое дерево /opt" grep -q '0.0.0-old' "$BACKUP_A/opt-v2rayn-liberty/VERSION"
STATE_A="$SB_A/home/$(id -un)/.local/state/v2rayN-Liberty/install-state.json"
check "A14: install-state.json валиден" python3 -m json.tool "$STATE_A"

# --- A. G-07: офлайн-комплект SRS разложен в каталог данных ------------------
SRS_DIR_A="$SB_A/home/$(id -un)/.local/share/v2rayN-Liberty/bin/srss"
SRS_EXPECTED=$(find "$SOURCE/share/srss" -maxdepth 1 -type f -name '*.srs' | wc -l)
SRS_INSTALLED=$(find "$SRS_DIR_A" -maxdepth 1 -type f -name '*.srs' 2>/dev/null | wc -l)
check "A15: SRS разложены в <данные>/bin/srss ($SRS_EXPECTED файлов)" \
    test "$SRS_INSTALLED" = "$SRS_EXPECTED"
check "A16: sha256 разложенных SRS совпадают с дистрибутивом" \
    cmp -s "$SOURCE/share/srss/geosite-category-ru.srs" "$SRS_DIR_A/geosite-category-ru.srs"
check "A17: install-state.json содержит seededSrss" \
    grep -q '"seededSrss"' "$STATE_A"
SRS_STATE_COUNT=$(sed -n '/"seededSrss"/,/]/p' "$STATE_A" | grep -c '\.srs"' || true)
check "A18: в состоянии перечислены все $SRS_EXPECTED разложенных файлов" \
    test "$SRS_STATE_COUNT" = "$SRS_EXPECTED"

AFTER_FIRST=$(tree_hash "$SB_A")
SRS_AFTER_FIRST=$(find "$SRS_DIR_A" -type f -name '*.srs' -print0 | LC_ALL=C sort -z | xargs -0 -r sha256sum | sha256sum)
# Файл, которого нет в дистрибутиве: его мог положить сам клиент (GeoFiles-update).
printf 'SRS\x01user' > "$SRS_DIR_A/geosite-user-added.srs"
expect "A19: повторный install (идемпотентность)" install_sb "$SB_A"
AFTER_SECOND=$(tree_hash "$SB_A")
check "A20: содержимое после повторного install не изменилось" \
    test "$AFTER_FIRST" = "$AFTER_SECOND"
SRS_AFTER_SECOND=$(find "$SRS_DIR_A" -type f -name '*.srs' ! -name 'geosite-user-added.srs' \
    -print0 | LC_ALL=C sort -z | xargs -0 -r sha256sum | sha256sum)
check "A21: повторный install не перетёр локальный комплект" \
    test "$SRS_AFTER_FIRST" = "$SRS_AFTER_SECOND"

# --- B. Uninstall: восстановление бэкапов ------------------------------------
expect "B1: uninstall (восстановление бэкапов)" uninstall_sb "$SB_A"
check "B2: unit восстановлен" grep -q 'PRE-INSTALL UNIT' \
    "$SB_A/etc/systemd/system/v2rayn-core.service"
check "B3: sudoers восстановлен" grep -q 'PRE-INSTALL SUDOERS' \
    "$SB_A/etc/sudoers.d/90-v2rayn-liberty"
check "B4: CLI восстановлен" grep -q 'PRE-INSTALL CLI' "$SB_A/usr/local/bin/v2rayn-ctl"
check "B5: старое дерево /opt восстановлено" grep -q '0.0.0-old' "$SB_A/opt/v2rayn-liberty/VERSION"
check "B6: install-state.json удалён" test ! -e "$STATE_A"
check "B7: состояние совпадает с pre-install" test "$(tree_hash "$SB_A")" = "$BEFORE_A"
check "B8: разложенный install'ом комплект SRS удалён" test ! -e "$SRS_DIR_A/geosite-category-ru.srs"
check "B9: файл, добавленный клиентом (GeoFiles-update), сохранён" \
    test -f "$SRS_DIR_A/geosite-user-added.srs"

# --- C. Откат при сбое на середине -------------------------------------------
SB_C=$(mktemp -d)
seed_preinstall "$SB_C"
BEFORE_C=$(tree_hash "$SB_C")
expect_fail "C1: сбой на шаге after-unit → ненулевой код" \
    env V2RAYN_INSTALL_FAIL_AT=after-unit bash "$SCRIPTS_DIR/install.sh" --root "$SB_C" --source "$SOURCE"
check "C2: unit восстановлен после отката" grep -q 'PRE-INSTALL UNIT' \
    "$SB_C/etc/systemd/system/v2rayn-core.service"
check "C3: sudoers не тронут" grep -q 'PRE-INSTALL SUDOERS' "$SB_C/etc/sudoers.d/90-v2rayn-liberty"
check "C4: CLI не тронут" grep -q 'PRE-INSTALL CLI' "$SB_C/usr/local/bin/v2rayn-ctl"
check "C5: старое дерево /opt восстановлено после отката" grep -q '0.0.0-old' \
    "$SB_C/opt/v2rayn-liberty/VERSION"
check "C6: состояние совпадает с pre-install" test "$(tree_hash "$SB_C")" = "$BEFORE_C"

# --- D. Чистая установка → uninstall удаляет ровно своё ----------------------
SB_D=$(mktemp -d)
expect "D1: install в пустую песочницу" install_sb "$SB_D"
expect "D2: uninstall в пустой песочнице" uninstall_sb "$SB_D"
check "D3: /opt/v2rayn-liberty удалён" test ! -e "$SB_D/opt/v2rayn-liberty"
check "D4: unit удалён" test ! -e "$SB_D/etc/systemd/system/v2rayn-core.service"
check "D5: sudoers удалён" test ! -e "$SB_D/etc/sudoers.d/90-v2rayn-liberty"
check "D6: CLI удалён" test ! -e "$SB_D/usr/local/bin/v2rayn-ctl"
check "D7: каталог данных не остался (кроме удалённого комплекта SRS)" \
    test ! -e "$SB_D/home/$(id -un)/.local/share/v2rayN-Liberty"
# Откат при сбое не должен оставлять разложенный комплект SRS.
SB_E=$(mktemp -d)
expect_fail "E1: сбой на шаге after-srss → ненулевой код" \
    env V2RAYN_INSTALL_FAIL_AT=after-srss bash "$SCRIPTS_DIR/install.sh" --root "$SB_E" --source "$SOURCE"
check "E2: после отката комплект SRS не остался" \
    test ! -e "$SB_E/home/$(id -un)/.local/share/v2rayN-Liberty/bin/srss"

rm -rf "$SB_A" "$SB_C" "$SB_D" "$SB_E"

printf '\n %-3s %-6s %s\n' "№" "статус" "проверка"
printf ' %s\n' "------------------------------------------------------------"
index=0
for row in "${ROWS[@]}"; do
    index=$((index + 1))
    IFS=$'\t' read -r status name detail <<<"$row"
    printf ' %-3s %-6s %s%s\n' "$index" "$status" "$name" "${detail:+ — $detail}"
done
printf '\nИтого: %s проверок — pass %s, fail %s\n' "$((PASS + FAIL))" "$PASS" "$FAIL"
((FAIL == 0)) || exit 1
printf 'sandbox: PASS\n'
