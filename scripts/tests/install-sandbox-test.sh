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
    # «Предыдущее состояние системы» должно быть правдоподобным: uninstall.sh с A-05
    # проверяет содержимое восстанавливаемых файлов (эталон R-01 для sudoers, allowlist
    # для unit), поэтому маркер PRE-INSTALL вставляется в валидные файлы, а не вместо них.
    local sb=$1
    mkdir -p "$sb/etc/systemd/system" "$sb/etc/sudoers.d" "$sb/usr/local/bin" "$sb/opt/v2rayn-liberty"
    sed '1s/^/# PRE-INSTALL UNIT (не трогать)\n/' "$SOURCE/packaging/v2rayn-core.service" \
        > "$sb/etc/systemd/system/v2rayn-core.service"
    { printf '# PRE-INSTALL SUDOERS (не трогать)\n'; cat "$SOURCE/packaging/sudoers.d/90-v2rayn-liberty"; } \
        > "$sb/etc/sudoers.d/90-v2rayn-liberty"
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

# --allow-untrusted-source: dist/stage собран текущим пользователем, т.е. не root-owned.
# A-01(4) требует для реальной установки root-owned дерево; в песочнице флаг передаётся
# осознанно (и проверяется отдельно — секция F).
install_sb() { bash "$SCRIPTS_DIR/install.sh" --root "$1" --source "$SOURCE" \
    --allow-untrusted-source "${@:2}"; }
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

# A-05: с W10 каталог бэкапа — root-owned /var/lib/v2rayn-liberty/backups (не в $HOME).
BACKUP_A=$(find "$SB_A/var/lib/v2rayn-liberty/backups" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | head -n 1)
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
    env V2RAYN_INSTALL_FAIL_AT=after-unit bash "$SCRIPTS_DIR/install.sh" --root "$SB_C" --source "$SOURCE" --allow-untrusted-source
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
    env V2RAYN_INSTALL_FAIL_AT=after-srss bash "$SCRIPTS_DIR/install.sh" --root "$SB_E" --source "$SOURCE" --allow-untrusted-source
check "E2: после отката комплект SRS не остался" \
    test ! -e "$SB_E/home/$(id -un)/.local/share/v2rayN-Liberty/bin/srss"

# =============================================================================
# F…K. Аудит W09: A-01 (source/sudoers/unit), A-10 (лишние файлы), A-02, A-05,
# A-09, A-14, A-04 (отложенный откат). Все проверки — в тех же mktemp-песочницах.
# =============================================================================
expect_fail_msg() {  # expect_fail_msg "описание" "regex" команда...
    local name=$1 pattern=$2
    shift 2
    local out
    if out=$("$@" 2>&1); then
        record FAIL "$name" "команда неожиданно завершилась успешно"
        return 0
    fi
    if grep -qE -- "$pattern" <<<"$out"; then
        record OK "$name" "отказ: $(grep -m1 -oE -- "$pattern" <<<"$out")"
    else
        record FAIL "$name" "отказ без ожидаемого сообщения ($pattern): $(tail -n 1 <<<"$out")"
    fi
}

# Копия дистрибутива с пересчитанным SHA256SUMS: так выглядит «согласованная» подмена
# (атакующий умеет обновить и манифест), поэтому её должен ловить контент-контроль.
make_source_copy() {  # make_source_copy DEST
    local dest=$1
    mkdir -p "$dest"
    cp -a "$SOURCE/." "$dest/" 2>/dev/null
    regen_manifest "$dest"
}
regen_manifest() {  # regen_manifest DIR
    local dir=$1
    (
        cd "$dir" || return 1
        find . -type f ! -name SHA256SUMS -printf '%P\0' | LC_ALL=C sort -z \
            | xargs -0 -r sha256sum > SHA256SUMS
    )
}

# --- F. Доверие к источнику (A-01(4)) ---------------------------------------
SB_F=$(mktemp -d)
expect_fail_msg "F1: установка из user-owned источника без --allow-untrusted-source отвергается" \
    'root-owned' bash "$SCRIPTS_DIR/install.sh" --root "$SB_F" --source "$SOURCE"
check "F2: при отказе в песочнице ничего не установлено" \
    test ! -e "$SB_F/etc/systemd/system/v2rayn-core.service"
expect "F3: --dry-run из user-owned источника не блокируется и ничего не меняет" \
    bash "$SCRIPTS_DIR/install.sh" --dry-run --source "$SOURCE"

# --- G. Содержимое sudoers/unit (A-01(1)(2)) --------------------------------
TMP_SRC=$(mktemp -d)
SRC_T="$TMP_SRC/tampered-sudoers"
make_source_copy "$SRC_T"
printf 'egsha ALL=(ALL) NOPASSWD: ALL\n' >> "$SRC_T/packaging/sudoers.d/90-v2rayn-liberty"
regen_manifest "$SRC_T"
SB_G=$(mktemp -d)
expect_fail_msg "G1: sudoers с лишней строкой ALL отвергается (даже с пересчитанным SHA256SUMS)" \
    'R-01' bash "$SCRIPTS_DIR/install.sh" --root "$SB_G" --source "$SRC_T" --allow-untrusted-source
check "G2: подменённый sudoers не установлен" \
    test ! -e "$SB_G/etc/sudoers.d/90-v2rayn-liberty"

SRC_U="$TMP_SRC/tampered-unit"
make_source_copy "$SRC_U"
sed -i 's/^User=egsha$/User=root/' "$SRC_U/packaging/v2rayn-core.service"
regen_manifest "$SRC_U"
expect_fail_msg "G3: unit с User=root отвергается (A-03)" \
    'User=root' bash "$SCRIPTS_DIR/install.sh" --root "$(mktemp -d)" --source "$SRC_U" --allow-untrusted-source

SRC_P="$TMP_SRC/tampered-pre"
make_source_copy "$SRC_P"
sed -i 's|^ExecStart=|ExecStartPre=/usr/bin/id\nExecStart=|' "$SRC_P/packaging/v2rayn-core.service"
regen_manifest "$SRC_P"
expect_fail_msg "G4: unit с ExecStartPre отвергается allowlist'ом ключей" \
    'ExecStartPre' bash "$SCRIPTS_DIR/install.sh" --root "$(mktemp -d)" --source "$SRC_P" --allow-untrusted-source

# --- G13…G16. Пути unit: %h и чужой home (W12-F, 226/NAMESPACE) --------------
# В system-юните `%h`/`%u` разворачиваются в home/имя МЕНЕДЖЕРА (root), а не User=egsha
# (systemd.unit(5); systemd#12389). Такой unit синтаксически валиден (visudo -cf и
# systemd-analyze его принимают), но падает 226/NAMESPACE на mount namespacing ДО
# запуска sing-box и не может прочитать config.json приложения. Старый валидатор
# ТРЕБОВАЛ literal `-c %h/...`, то есть закреплял дефект контрактом; теперь требует
# абсолютный home целевого пользователя.
SRC_H="$TMP_SRC/tampered-percent-home"
make_source_copy "$SRC_H"
sed -i 's|/home/egsha/|%h/|g' "$SRC_H/packaging/v2rayn-core.service"
regen_manifest "$SRC_H"
expect_fail_msg "G13: unit с %h отвергается (home менеджера → 226/NAMESPACE)" \
    '226/NAMESPACE' bash "$SCRIPTS_DIR/install.sh" --root "$(mktemp -d)" --source "$SRC_H" --allow-untrusted-source

SRC_FH="$TMP_SRC/tampered-foreign-home"
make_source_copy "$SRC_FH"
# Меняем только аргумент -c в ExecStart: WorkingDirectory/ReadWritePaths остаются
# валидными, поэтому отказ обязан прийти именно от сверки пути конфига.
sed -i 's| -c /home/egsha/| -c /home/someoneelse/|' "$SRC_FH/packaging/v2rayn-core.service"
regen_manifest "$SRC_FH"
expect_fail_msg "G14: unit с чужим home отвергается (не config.json приложения)" \
    'ExecStart не читает config.json' bash "$SCRIPTS_DIR/install.sh" --root "$(mktemp -d)" --source "$SRC_FH" --allow-untrusted-source

SRC_RW="$TMP_SRC/tampered-readwrite"
make_source_copy "$SRC_RW"
sed -i 's|^ReadWritePaths=.*|ReadWritePaths=/tmp|' "$SRC_RW/packaging/v2rayn-core.service"
regen_manifest "$SRC_RW"
expect_fail_msg "G15: unit с ReadWritePaths вне данных отвергается (A-18)" \
    'ReadWritePaths=/tmp' bash "$SCRIPTS_DIR/install.sh" --root "$(mktemp -d)" --source "$SRC_RW" --allow-untrusted-source

SRC_WD="$TMP_SRC/tampered-workdir"
make_source_copy "$SRC_WD"
sed -i 's|^WorkingDirectory=-|WorkingDirectory=|' "$SRC_WD/packaging/v2rayn-core.service"
regen_manifest "$SRC_WD"
expect_fail_msg "G16: unit без A-07-префикса «-» в WorkingDirectory отвергается" \
    'ожидалось -/home/egsha' bash "$SCRIPTS_DIR/install.sh" --root "$(mktemp -d)" --source "$SRC_WD" --allow-untrusted-source

# --- G5…G12. Директивы включения sudoers (A-01, W10-F) ----------------------
# `#` — комментарий ТОЛЬКО если это не директива включения: sudoers(5) (visudo
# 1.9.17) принимает `#include`/`#includedir` («also accepted», совместимость с
# <1.9.1) и исполняет их при каждом вызове sudo, а `@include`/`@includedir` —
# штатный синтаксис 1.9.1+. Такой файл синтаксически валиден (visudo -cf → parsed
# OK), проходит сверку «3 строки R-01» и раньше ставился от root с rc=0, после чего
# пользовательский include с `ALL` давал root-эскалацию. Проверяем, что валидатор
# отвергает все четыре формы, что установка падает ДО записи файла, и что обычный
# sudoers (с комментариями) по-прежнему ставится.
INC_DIR=$(mktemp -d)
printf 'egsha ALL=(ALL) NOPASSWD: ALL\n' > "$INC_DIR/evil.include"
chmod 0600 "$INC_DIR/evil.include"
mkdir -p "$INC_DIR/conf.d"
printf 'egsha ALL=(ALL) NOPASSWD: ALL\n' > "$INC_DIR/conf.d/99-all"

make_include_source() {  # make_include_source DEST DIRECTIVE
    local dest=$1 directive=$2
    make_source_copy "$dest"
    printf '%s\n' "$directive" >> "$dest/packaging/sudoers.d/90-v2rayn-liberty"
    regen_manifest "$dest"
}

SRC_INC="$TMP_SRC/tampered-include"
make_include_source "$SRC_INC" "#include $INC_DIR/evil.include"
SB_G5=$(mktemp -d)
expect_fail_msg "G5: sudoers с #include отвергается (A-01)" 'директивы include запрещены' \
    bash "$SCRIPTS_DIR/install.sh" --root "$SB_G5" --source "$SRC_INC" --allow-untrusted-source
check "G6: файл с #include не установлен" test ! -e "$SB_G5/etc/sudoers.d/90-v2rayn-liberty"

SRC_IDIR="$TMP_SRC/tampered-includedir"
make_include_source "$SRC_IDIR" "#includedir $INC_DIR/conf.d"
SB_G7=$(mktemp -d)
expect_fail_msg "G7: sudoers с #includedir отвергается (A-01)" 'директивы include запрещены' \
    bash "$SCRIPTS_DIR/install.sh" --root "$SB_G7" --source "$SRC_IDIR" --allow-untrusted-source
check "G8: файл с #includedir не установлен" test ! -e "$SB_G7/etc/sudoers.d/90-v2rayn-liberty"

SRC_AT="$TMP_SRC/tampered-at-include"
make_include_source "$SRC_AT" "@include $INC_DIR/evil.include"
SB_G9=$(mktemp -d)
expect_fail_msg "G9: sudoers с @include (синтаксис 1.9.1+) отвергается (A-01)" \
    'директивы include запрещены' \
    bash "$SCRIPTS_DIR/install.sh" --root "$SB_G9" --source "$SRC_AT" --allow-untrusted-source
check "G10: файл с @include не установлен" test ! -e "$SB_G9/etc/sudoers.d/90-v2rayn-liberty"

sudoers_validator_matrix() {
    # shellcheck source=/dev/null
    . "$SCRIPTS_DIR/lib/v2rayn-validate.sh"
    local dir
    dir=$(mktemp -d)
    # Комментарии и пустые строки — не директивы включения: файл обязан проходить.
    { printf '# R-01: управление службой v2rayn-core\n\n'
      cat "$SOURCE/packaging/sudoers.d/90-v2rayn-liberty"
      printf '\n# хвостовой комментарий\n'; } > "$dir/comments"
    validate_sudoers_file "$dir/comments" "$(id -un)" || return 1
    # `# include` (пробел после решётки) — та же директива для sudo, тоже отказ.
    { cat "$SOURCE/packaging/sudoers.d/90-v2rayn-liberty"
      printf '# include %s/evil.include\n' "$INC_DIR"; } > "$dir/spaced"
    validate_sudoers_file "$dir/spaced" "$(id -un)" 2>/dev/null && return 1
    return 0
}
check "G11: обычный sudoers с комментариями проходит, '# include' — отвергается" \
    sudoers_validator_matrix
SB_G12=$(mktemp -d)
expect "G12: контроль — обычный sudoers дистрибутива по-прежнему ставится" install_sb "$SB_G12"
check "G13: установленный sudoers побайтово равен дистрибутивному (0440)" \
    cmp -s "$SOURCE/packaging/sudoers.d/90-v2rayn-liberty" "$SB_G12/etc/sudoers.d/90-v2rayn-liberty"

# --- H. Лишние файлы вне манифеста (A-10) -----------------------------------
SRC_X="$TMP_SRC/extra-file"
mkdir -p "$SRC_X"
cp -a "$SOURCE/." "$SRC_X/" 2>/dev/null
mkdir -p "$SRC_X/tools/__pycache__"
printf 'not-a-real-bytecode' > "$SRC_X/tools/__pycache__/evil.cpython-313.pyc"
regen_manifest "$SRC_X"
# манифест пересчитан БЕЗ нового файла (sha256sum получает список файлов из find уже
# с ним, поэтому убираем запись руками — имитируем «забыли добавить в манифест»)
sed -i '\|tools/__pycache__/evil.cpython-313.pyc|d' "$SRC_X/SHA256SUMS"
expect_fail_msg "H1: файл вне SHA256SUMS отвергается (A-10)" \
    'вне SHA256SUMS' bash "$SCRIPTS_DIR/install.sh" --root "$(mktemp -d)" --source "$SRC_X"
# ВАЖНО: не `cmd | grep -q`, а capture→grep. При `set -o pipefail` ранний выход
# `grep -q` рвёт пайп (SIGPIPE), и пайплайн возвращает 141 вместо 0.
no_pycache() {
    local found
    found=$(find "$SOURCE" \( -name '__pycache__' -o -name '*.pyc' \) -print -quit)
    [[ -z $found ]]
}
check "H2: в собранном дистрибутиве нет __pycache__/*.pyc (A-10)" no_pycache

# --- I. /opt: scripts (A-09) и права (A-02) ---------------------------------
# Нужна песочница, где установка ещё стоит: SB_A к этому моменту откачен (B1).
SB_I=$(mktemp -d)
expect "I0: install в отдельную песочницу для проверки /opt" install_sb "$SB_I"
check "I1: /opt/.../scripts/uninstall.sh на месте и исполняем (A-09)" \
    test -x "$SB_I/opt/v2rayn-liberty/scripts/uninstall.sh"
check "I2: /opt/.../scripts/rollback.sh на месте (A-04)" \
    test -x "$SB_I/opt/v2rayn-liberty/scripts/rollback.sh"
check "I3: /opt/.../scripts/lib/v2rayn-validate.sh на месте" \
    test -f "$SB_I/opt/v2rayn-liberty/scripts/lib/v2rayn-validate.sh"
check "I4: в /opt нет файлов/каталогов, доступных на запись группе/другим (A-02)" \
    test "$(find "$SB_I/opt/v2rayn-liberty" -perm /022 | wc -l)" = "0"
check "I5: рецепт перехода на root-владение присутствует (chown -R root:root)" \
    grep -q 'chown -R root:root "\$R_APP"' "$SCRIPTS_DIR/install.sh"

# --- J. Бэкапы /etc root-owned (A-05) ---------------------------------------
BACKUP_NEW=$(find "$SB_A/var/lib/v2rayn-liberty/backups" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | head -n 1)
check "J1: бэкап лежит в /var/lib/v2rayn-liberty/backups (A-05)" test -n "$BACKUP_NEW"
check "J2: каталог бэкапа с режимом 0700" test "$(stat -c %a "${BACKUP_NEW:-/nonexistent}")" = "700"
check "J3: в домашнем каталоге пользователя каталога backups нет" \
    test ! -e "$SB_A/home/$(id -un)/.local/state/v2rayN-Liberty/backups"

SB_J=$(mktemp -d)
seed_preinstall "$SB_J"
expect "J4: install для проверки подменённого бэкапа" install_sb "$SB_J"
BACKUP_J=$(find "$SB_J/var/lib/v2rayn-liberty/backups" -mindepth 1 -maxdepth 1 -type d | head -n 1)
printf 'egsha ALL=(ALL) NOPASSWD: ALL\n' >> "$BACKUP_J/files/etc/sudoers.d/90-v2rayn-liberty"
expect_fail "J5: uninstall не восстанавливает подменённый из бэкапа sudoers" uninstall_sb "$SB_J"
check "J6: в установленном sudoers нет строки ALL из подменённого бэкапа" \
    test "$(grep -c 'NOPASSWD: ALL' "$SB_J/etc/sudoers.d/90-v2rayn-liberty" || true)" = "0"

# A-01 (W10-F): путь восстановления бэкапов использует тот же validate_sudoers_file
# (uninstall.sh → validate_restored_file), поэтому бэкап с директивой включения тоже
# не должен вернуться в /etc: include читал бы пользовательский файл при каждом sudo.
SB_J2=$(mktemp -d)
seed_preinstall "$SB_J2"
expect "J7: install для проверки бэкапа sudoers с #include" install_sb "$SB_J2"
BACKUP_J2=$(find "$SB_J2/var/lib/v2rayn-liberty/backups" -mindepth 1 -maxdepth 1 -type d | head -n 1)
printf '#include %s/evil.include\n' "$INC_DIR" >> "$BACKUP_J2/files/etc/sudoers.d/90-v2rayn-liberty"
expect_fail_msg "J8: uninstall не восстанавливает бэкап sudoers с #include (A-01)" \
    'директивы include запрещены' uninstall_sb "$SB_J2"
check "J9: в установленном sudoers нет директивы include" \
    test "$(grep -c '^#include' "$SB_J2/etc/sudoers.d/90-v2rayn-liberty" || true)" = "0"

# W12-F: бэкап может содержать unit до-W12-F, где home записан через `%h` (в system-юните
# это home менеджера → 226/NAMESPACE). Новый install.sh такой unit не примет (G13), но
# uninstall обязан вернуть «состояние ДО установки» — иначе откат деплоя невозможен.
# Проверяем, что восстановление проходит (ALLOW_LEGACY_HOME=1), структурные проверки
# (allowlist/User≠root/capabilities/ExecStart → $APP_DIR) остаются включёнными.
SB_J3=$(mktemp -d)
seed_preinstall "$SB_J3"
expect "J10: install для проверки восстановления legacy-unit (%h)" install_sb "$SB_J3"
BACKUP_J3=$(find "$SB_J3/var/lib/v2rayn-liberty/backups" -mindepth 1 -maxdepth 1 -type d | head -n 1)
sed -i 's|/home/egsha/|%h/|g' "$BACKUP_J3/files/etc/systemd/system/v2rayn-core.service"
expect "J11: uninstall восстанавливает legacy-unit из бэкапа (ALLOW_LEGACY_HOME)" \
    uninstall_sb "$SB_J3"
legacy_unit_restored() {
    grep -q 'ExecStart=.*-c %h/.local/share/v2rayN-Liberty/binConfigs/config.json' \
        "$SB_J3/etc/systemd/system/v2rayn-core.service"
}
check "J12: восстановленный unit — исторический (%h), как «состояние ДО установки»" \
    legacy_unit_restored

# --- K. --user для другого имени (A-14) ------------------------------------
expect_fail_msg "K1: --user с чужим именем отвергается (A-14)" 'A-14' \
    bash "$SCRIPTS_DIR/install.sh" --root "$(mktemp -d)" --source "$SOURCE" \
        --allow-untrusted-source --user root

# --- L. Отложенный откат деплоя (A-04, S2/R-05) ----------------------------
SB_L=$(mktemp -d)
mkdir -p "$SB_L/etc/systemd/system" "$SB_L/etc/sudoers.d" "$SB_L/usr/local/bin"
cp "$SOURCE/packaging/v2rayn-core.service" "$SB_L/etc/systemd/system/v2rayn-core.service"
cp "$SOURCE/packaging/sudoers.d/90-v2rayn-liberty" "$SB_L/etc/sudoers.d/90-v2rayn-liberty"
printf '#!/bin/sh\necho pre-install\n' > "$SB_L/usr/local/bin/v2rayn-ctl"
expect "L1: rollback.sh arm --minutes 0" \
    bash "$SCRIPTS_DIR/rollback.sh" arm --root "$SB_L" --minutes 0 --step 'true'
check "L2: точка отката взведена" test -f "$SB_L/var/lib/v2rayn-liberty/deploy/armed"
rb_status_has() {
    local out
    out=$(bash "$SCRIPTS_DIR/rollback.sh" status --root "$SB_L" 2>&1)
    grep -q -- "$1" <<<"$out"
}
check "L3: status показывает armed" rb_status_has 'статус:.*armed'
printf '# tampered after arm\n' >> "$SB_L/etc/systemd/system/v2rayn-core.service"
expect "L4: rollback.sh run (то, что делает таймер) выполняет откат" \
    bash "$SCRIPTS_DIR/rollback.sh" run --root "$SB_L"
check "L5: unit восстановлен из точки отката" \
    test "$(grep -c '# tampered after arm' "$SB_L/etc/systemd/system/v2rayn-core.service" || true)" = "0"
check "L6: статус точки — rolled_back" rb_status_has 'статус:.*rolled_back'
rb_confirm_nothing() { bash "$SCRIPTS_DIR/rollback.sh" confirm --root "$SB_L" >/dev/null 2>&1; }
check "L7: confirm после отката идемпотентен (нечего подтверждать)" rb_confirm_nothing
rb_arm_confirm() {
    bash "$SCRIPTS_DIR/rollback.sh" arm --root "$SB_L" --minutes 5 --step 'true' >/dev/null || return 1
    bash "$SCRIPTS_DIR/rollback.sh" confirm --root "$SB_L" >/dev/null || return 1
}
expect "L8: arm --minutes 5 + confirm" rb_arm_confirm
check "L9: после confirm точка в состоянии confirmed" rb_status_has 'статус:.*confirmed'
rb_run_after_confirm() {
    local out
    out=$(bash "$SCRIPTS_DIR/rollback.sh" run --root "$SB_L" 2>&1)
    grep -q 'делать нечего' <<<"$out"
}
check "L10: run после confirm ничего не откатывает" rb_run_after_confirm
rb_units_verify() {
    command -v systemd-analyze >/dev/null || return 0
    # Копия с ExecStart=/usr/bin/true: проверяется синтаксис самого юнита, а не наличие
    # /opt/v2rayn-liberty в этой системе (иначе verify ругается на несуществующий путь).
    local tmp
    tmp=$(mktemp -d)
    sed 's|^ExecStart=.*|ExecStart=/usr/bin/true|' \
        "$SOURCE/packaging/v2rayn-rollback.service" > "$tmp/v2rayn-rollback.service"
    cp "$SOURCE/packaging/v2rayn-rollback.timer" "$tmp/"
    systemd-analyze verify "$tmp/v2rayn-rollback.service" "$tmp/v2rayn-rollback.timer" >/dev/null 2>&1
    local rc=$?
    rm -rf "$tmp"
    return "$rc"
}
check "L11: юниты v2rayn-rollback.{service,timer} проходят systemd-analyze verify" rb_units_verify

# --- M. prefetch-srss: --owner (A-11) --------------------------------------
M_DIR=$(mktemp -d)
expect_fail_msg "M1: --owner с некорректным значением отвергается" 'ожидается USER:GROUP' \
    "$SCRIPTS_DIR/prefetch-srss.sh" --fill "$M_DIR" --owner 'bad owner'
expect "M2: --fill --owner USER:GROUP принимается (реальный chown — только root, W11)" \
    "$SCRIPTS_DIR/prefetch-srss.sh" --fill "$M_DIR" --owner "$(id -un):$(id -gn)" --soft --quiet
check "M3: комплект SRS скопирован в --fill" test "$(find "$M_DIR" -maxdepth 1 -name '*.srs' | wc -l)" = "6"

# --- N. uninstall: сообщение при сбое на середине (A-17) --------------------
SB_N=$(mktemp -d)
expect "N1: install перед проверкой trap в uninstall" install_sb "$SB_N"
chmod 500 "$SB_N/usr/local/bin"   # шаг удаления CLI упадёт → должен сработать trap ERR
expect_fail_msg "N2: uninstall при сбое печатает выполненные шаги и путь восстановления (A-17)" \
    'СБОЙ' uninstall_sb "$SB_N"
chmod 755 "$SB_N/usr/local/bin"

# --- O. build-dist: провенанс ядра (A-16) ----------------------------------
CORE_TMP=$(mktemp -d)
cp "$SOURCE/bin/sing_box/sing-box" "$SOURCE/bin/sing_box/libcronet.so" "$CORE_TMP/" 2>/dev/null
printf 'tampered' >> "$CORE_TMP/sing-box"
expect_fail_msg "O1: build-dist отвергает ядро, не совпадающее с core-manifest.json (A-16)" \
    'A-16' bash "$SCRIPTS_DIR/build-dist.sh" --skip-publish --core-dir "$CORE_TMP" \
        --out "$(mktemp -d)" --version w10-a16-test
rm -rf "$CORE_TMP"

# --- P. state-каталог: владелец и режим (N-01, W10-F) -----------------------
# В ~/.local/state/v2rayN-Liberty приложение под целевым пользователем пишет
# token/control.json/clash-api.json (ControlEndpointManager, R-04/R5) и
# incidents.log (IncidentJournal, R6). Каталог создаёт root-инсталлятор, поэтому
# после установки он обязан принадлежать пользователю и быть 0700; раньше chown
# выполнялся только в ветке BACKUP_DIR_CREATED, т.е. только при наличии старых
# файлов, и чистая установка оставляла root:root 0755 → control layer не работал.
SB_P=$(mktemp -d)
STATE_P="$SB_P/home/$(id -un)/.local/state/v2rayN-Liberty"
mkdir -p "$STATE_P"
chmod 0755 "$STATE_P"       # состояние после дефектной установки W10
expect "P1: install поверх state-каталога 0755 (как после W10)" install_sb "$SB_P"
check "P2: существующий state-каталог нормализован в 0700 целевого пользователя (N-01)" \
    test "$(stat -c '%U:%G %a' "$STATE_P")" = "$(id -un):$(id -gn) 700"
state_writable() {
    local probe="$STATE_P/.write-probe"
    ( umask 077 && printf 'probe' > "$probe" ) || return 1
    rm -f "$probe"
}
check "P3: каталог доступен на запись целевому пользователю (control.json/token)" state_writable
check "P4: install-state.json принадлежит целевому пользователю" \
    test "$(stat -c '%U:%G' "$STATE_P/install-state.json")" = "$(id -un):$(id -gn)"

SB_P2=$(mktemp -d)
STATE_P2="$SB_P2/home/$(id -un)/.local/state/v2rayN-Liberty"
check "P5: до установки state-каталога нет (чистый сценарий)" test ! -e "$STATE_P2"
expect "P6: чистая установка без единого бэкапа (BACKUP_DIR_CREATED=0)" install_sb "$SB_P2"
check "P7: созданный каталог — 0700, владелец целевой пользователь (N-01)" \
    test "$(stat -c '%U:%G %a' "$STATE_P2")" = "$(id -un):$(id -gn) 700"
check "P8: родительские каталоги проходимы и принадлежат пользователю" \
    test "$(stat -c '%U:%G %a' "$SB_P2/home/$(id -un)/.local/state")" = "$(id -un):$(id -gn) 755"

rm -rf "$SB_A" "$SB_C" "$SB_D" "$SB_E" "$SB_F" "$SB_G" "$SB_G5" "$SB_G7" "$SB_G9" "$SB_G12" \
    "$SB_I" "$SB_J" "$SB_J2" "$SB_J3" "$SB_L" "$SB_N" "$SB_P" "$SB_P2" "$TMP_SRC" "$M_DIR" "$INC_DIR"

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
