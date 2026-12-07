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
#   * бэкап затрагиваемых файлов в /var/lib/v2rayn-liberty/backups/<timestamp>/
#     (root:root 0700 — A-05: пользователь не может подменить то, что root вернёт в /etc);
#   * sudoers проверяется `visudo -cf` И построчно с эталоном R-01, unit — по allowlist
#     ключей/значений, файлы дистрибутива — по SHA256SUMS (A-01, A-10);
#   * источник, владелец которого не root, отвергается без --allow-untrusted-source;
#   * /opt/v2rayn-liberty принадлежит root и не доступен на запись группе/другим (A-02);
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
#   --allow-untrusted-source
#                    разрешить установку из дерева, владелец которого не root
#                    (по умолчанию такой источник отвергается: A-01; содержимое
#                    sudoers/unit при этом всё равно проверяется структурно)
#   --no-seed-srss   не раскладывать офлайн-комплект SRS (G-07) в <данные>/bin/srss
#   --prefetch-srss  после установки догрузить недостающие/обновлённые SRS из сети
#                    (резерв; без сети — предупреждение, установка не ломается)
#   -h, --help
#
# SRS Liberty-«Auto» (G-07): дистрибутив несёт share/srss/*.srs; install кладёт их в
#   ~/.local/share/v2rayN-Liberty/bin/srss/ — ровно туда, куда смотрит
#   SingboxRulesetService (Utils.GetBinPath("srss")). Существующие файлы не
#   перетираются: их мог обновить сам клиент (GeoFiles-update).
#
# Тестовый предохранитель отката (только вместе с --root):
#   V2RAYN_INSTALL_FAIL_AT=after-app|after-unit|after-sudoers|after-cli|after-srss
# =============================================================================
set -Eeuo pipefail

APP_DIR=/opt/v2rayn-liberty
UNIT_PATH=/etc/systemd/system/v2rayn-core.service
SUDOERS_PATH=/etc/sudoers.d/90-v2rayn-liberty
CLI_PATH=/usr/local/bin/v2rayn-ctl
UNIT_NAME=v2rayn-core.service
DATA_DIR_NAME=v2rayN-Liberty

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
# Структурные проверки sudoers/unit (A-01, A-05) — общая библиотека с uninstall.sh.
VALIDATE_LIB="$HERE/lib/v2rayn-validate.sh"
[[ -f $VALIDATE_LIB ]] || { printf '[install] ОШИБКА: нет %s\n' "$VALIDATE_LIB" >&2; exit 1; }
# shellcheck source=lib/v2rayn-validate.sh
. "$VALIDATE_LIB"

DRY_RUN=0
SOURCE=""
ROOT_PREFIX=""
ALLOW_UNTRUSTED_SOURCE=0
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
SEED_SRSS=1
PREFETCH_SRSS=0
SEEDED_SRS=()
PREVIOUS_SEEDED_SRS=()
SRS_PREEXISTING=""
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
usage() { sed -n '2,48p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

while (($#)); do
    case $1 in
        --dry-run) DRY_RUN=1; shift ;;
        --source)  SOURCE=${2:?--source требует каталог}; shift 2 ;;
        --user)    TARGET_USER=${2:?--user требует имя}; shift 2 ;;
        --root)    ROOT_PREFIX=${2:?--root требует каталог}; shift 2 ;;
        --allow-untrusted-source) ALLOW_UNTRUSTED_SOURCE=1; shift ;;
        --no-seed-srss)   SEED_SRSS=0; shift ;;
        --prefetch-srss)  PREFETCH_SRSS=1; shift ;;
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
DATA_DIR="$ROOT_PREFIX$TARGET_HOME/.local/share/$DATA_DIR_NAME"
SRS_RUNTIME_DIR="$DATA_DIR/bin/srss"
STATE_DIR="$ROOT_PREFIX$TARGET_HOME/.local/state/$DATA_DIR_NAME"
# A-05: бэкапы файлов /etc, которые uninstall затем вернёт ОТ ROOT, лежат в root-owned
# каталоге вне контроля пользователя. Иначе подменённый бэкап sudoers/unit стал бы
# root-установкой чужого правила (тот же класс, что A-01, только через uninstall).
BACKUP_ROOT="$ROOT_PREFIX/var/lib/v2rayn-liberty/backups"
BACKUP_DIR="$BACKUP_ROOT/$(date -u +%Y%m%dT%H%M%SZ)"
[[ -e $BACKUP_DIR ]] && BACKUP_DIR="$BACKUP_DIR-$$"

OWN=()
DATA_OWN=()
if [[ -z $ROOT_PREFIX ]]; then
    OWN=(-o root -g root)
    # Данные приложения принадлежат пользователю (unit работает под ним), поэтому
    # разложенный install'ом комплект SRS тоже должен быть его.
    DATA_OWN=(-o "$TARGET_USER" -g "$TARGET_GROUP")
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
    local candidate latest
    if [[ -n $SOURCE ]]; then
        is_dist_root "$SOURCE" || die "в --source нет полного дистрибутива: $SOURCE"
        SOURCE=$(cd "$SOURCE" && pwd)
        return 0
    fi
    for candidate in "$HERE" "$HERE/.." "$HERE/../.."; do
        [[ -d $candidate ]] || continue
        if is_dist_root "$candidate"; then
            SOURCE=$(cd "$candidate" && pwd)
            return 0
        fi
    done
    # Несколько распакованных/собранных версий в dist/stage: берём самую новую,
    # иначе устаревший staging-каталог мог бы заслонить свежую сборку.
    latest=$(find "$HERE/../../dist/stage" -mindepth 1 -maxdepth 1 -type d \
        -name 'v2rayn-liberty-*' -printf '%f\n' 2>/dev/null | LC_ALL=C sort -V | tail -n 1)
    if [[ -n $latest ]] && is_dist_root "$HERE/../../dist/stage/$latest"; then
        SOURCE=$(cd "$HERE/../../dist/stage/$latest" && pwd)
        return 0
    fi
    die "дистрибутив не найден. Соберите его: scripts/build-dist.sh, либо укажите --source <каталог>"
}
resolve_source

# --- 2a. Целостность дистрибутива: SHA256SUMS + отсутствие лишних файлов -----
# A-01(3) и A-10 аудита W09: root ставит в /etc и /opt только то дерево, которое
# совпадает с проверенным артефактом. Иначе `dist/stage` (или распакованный архив,
# по которому успели прогнать tools/) приносит файлы вне манифеста — например,
# __pycache__, которых нет в SHA256SUMS архива.
manifest_paths() { sed -E 's/^[0-9a-f]{64} [ *]//' "$1"; }

verify_payload_manifest() {
    local manifest=$SOURCE/SHA256SUMS tmp extra count
    if [[ ! -f $manifest ]]; then
        if ((ALLOW_UNTRUSTED_SOURCE)); then
            printf '  [install] ВНИМАНИЕ: в источнике нет SHA256SUMS — целостность не проверялась\n' >&2
            return 0
        fi
        die "в источнике нет SHA256SUMS ($SOURCE): целостность дистрибутива не доказать.
  Возьмите проверенный архив (dist/*.tar.gz + dist/SHA256SUMS) или явно разрешите
  непроверенное дерево: --allow-untrusted-source"
    fi
    tmp=$(mktemp)
    if ! (cd "$SOURCE" && LC_ALL=C sha256sum --strict -c SHA256SUMS) >"$tmp" 2>&1; then
        printf '[install] ОШИБКА: файлы не совпадают с SHA256SUMS (%s):\n' "$SOURCE" >&2
        grep -v ': OK$' "$tmp" | head -n 20 >&2 || true
        rm -f "$tmp"
        die "целостность дистрибутива нарушена — пересоберите: scripts/build-dist.sh"
    fi
    rm -f "$tmp"

    extra=$(comm -13 \
        <(manifest_paths "$manifest" | LC_ALL=C sort -u) \
        <(cd "$SOURCE" && find . -type f ! -name SHA256SUMS -printf '%P\n' | LC_ALL=C sort -u) \
        | sed '/^$/d' || true)
    if [[ -n $extra ]]; then
        count=$(printf '%s\n' "$extra" | wc -l)
        if ((ALLOW_UNTRUSTED_SOURCE)); then
            printf '  [install] ВНИМАНИЕ: %s лишних файл(ов) вне SHA256SUMS — ставятся как есть:\n' "$count" >&2
        else
            printf '[install] ОШИБКА: %s файл(ов) вне SHA256SUMS (A-10):\n' "$count" >&2
        fi
        printf '%s\n' "$extra" | head -n 10 | while IFS= read -r f; do printf '    %s\n' "$f" >&2; done
        ((ALLOW_UNTRUSTED_SOURCE)) \
            || die "дерево не равно проверенному артефакту: удалите лишние файлы или пересоберите dist"
    fi
    note "SHA256SUMS: $(wc -l <"$manifest") файлов, sha256 совпали, лишних файлов нет"
}

# A-14: unit и sudoers собраны под конкретного пользователя. Молча ставить их «для
# другого» нельзя: служба и NOPASSWD-правило достались бы чужому имени.
guard_target_user() {
    local unit_user
    unit_user=$(sed -n 's/^User=//p' "$SOURCE/packaging/v2rayn-core.service" | head -n 1)
    [[ -n $unit_user ]] || die "в unit дистрибутива нет User="
    if [[ $unit_user == root ]]; then
        die "unit дистрибутива содержит User=root (A-03): конфиг пишет непривилегированный
  пользователь, root-ядро применило бы его с root-правами. См. packaging/README.md §6."
    fi
    if [[ $TARGET_USER != "$unit_user" ]]; then
        die "--user $TARGET_USER не поддерживается: unit и sudoers собраны для '$unit_user'.
  Иначе установка молча создала бы службу и NOPASSWD-правило для '$unit_user' (A-14).
  W12-F: unit содержит абсолютный home '$unit_user' (шаблон %h в system-юните
  разворачивается в /root и даёт 226/NAMESPACE), поэтому другой пользователь — это
  правка User=/Group=, путей и трёх строк sudoers в дистрибутиве, а не флаг --user.
  Допустимо только --user $unit_user."
    fi
}

# A-01(4): дерево, доступное на запись не-root, не может считаться доверенным
# источником для root-инсталлятора — даже при структурных проверках ниже.
source_trust_check() {
    local bad
    bad=$(find "$SOURCE" \( ! -user root -o -perm -g+w -o -perm -o+w \) -print -quit 2>/dev/null || true)
    if [[ -z $bad ]]; then
        note "источник:   root-owned, запись для группы/других закрыта"
        return 0
    fi
    if ((ALLOW_UNTRUSTED_SOURCE)); then
        printf '  [install] ВНИМАНИЕ: источник не root-owned (%s), разрешено --allow-untrusted-source;\n' "$bad" >&2
        printf '            sudoers/unit проверены структурно, файлы — по SHA256SUMS\n' >&2
        return 0
    fi
    if ((DRY_RUN)); then
        printf '  [dry-run] ВНИМАНИЕ: источник не root-owned (%s);\n' "$bad" >&2
        printf '            реальная установка потребует --allow-untrusted-source\n' >&2
        return 0
    fi
    die "источник не root-owned: $bad
  Root-инсталлятор берёт из него sudoers/unit — доверенным может быть только дерево,
  распакованное root'ом, например:
    sudo install -d -m 0755 /var/tmp/v2rayn-liberty
    sudo tar -xzf dist/v2rayn-liberty-*.tar.gz -C /var/tmp/v2rayn-liberty --strip-components=1
    sudo ./scripts/install.sh --source /var/tmp/v2rayn-liberty
  Осознанный обход (своя сборка): --allow-untrusted-source"
}

validate_payload() {
    local f missing=0
    for f in app/v2rayN app/v2rayN.dll bin/sing_box/sing-box tools/v2rayn-ctl \
             tools/v2rayn_mcp/server.py packaging/v2rayn-core.service \
             packaging/sudoers.d/90-v2rayn-liberty scripts/uninstall.sh \
             scripts/prefetch-srss.sh scripts/rollback.sh scripts/lib/v2rayn-validate.sh \
             VERSION; do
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

    verify_payload_manifest
    guard_target_user

    # A-01(1): sudoers устанавливается от root — сверяем СОДЕРЖИМОЕ с эталоном R-01
    # (ровно три команды). visudo -cf проверяет только синтаксис и лишнюю строку
    # `egsha ALL=(ALL) NOPASSWD: ALL` пропускает.
    validate_sudoers_file "$SOURCE/packaging/sudoers.d/90-v2rayn-liberty" "$TARGET_USER" \
        || die "sudoers дистрибутива не совпадает с эталоном R-01 (A-01): $SOURCE/packaging/sudoers.d/90-v2rayn-liberty"
    # A-01(2): unit устанавливается от root — allowlist ключей, ровно один ExecStart,
    # User/Group целевого пользователя, NoNewPrivileges, ровно две capability.
    # W12-F: пути в unit абсолютные (`%h` в system-юните = home менеджера, 226/NAMESPACE),
    # поэтому валидатору передаётся home целевого пользователя для точной сверки.
    validate_unit_file "$SOURCE/packaging/v2rayn-core.service" \
        "$TARGET_USER" "$TARGET_GROUP" "$APP_DIR" "$TARGET_HOME" \
        || die "unit дистрибутива не прошёл структурную проверку (A-01): $SOURCE/packaging/v2rayn-core.service"

    command -v visudo >/dev/null || die "visudo не найден: проверка sudoers невозможна"
    visudo -cf "$SOURCE/packaging/sudoers.d/90-v2rayn-liberty" >/dev/null 2>&1 \
        || die "sudoers дистрибутива не проходит visudo -cf"
    source_trust_check
    VERSION=$(head -n 1 "$SOURCE/VERSION" | tr -d '[:space:]')
    [[ -n $VERSION ]] || die "пустой VERSION в дистрибутиве"
}

# G-07: офлайн-комплект SRS. Дистрибутив обязан нести ровно те файлы, что объявлены
# в packaging/srs-manifest.json, и с теми же sha256 — иначе «Auto» на холодном старте
# уйдёт в remote-загрузку через proxy (ровно тот дефект, который закрывает G-07).
validate_srss() {
    local manifest=$SOURCE/packaging/srs-manifest.json
    local src=$SOURCE/share/srss file sha path declared=0
    if [[ ! -f $manifest ]]; then
        note "SRS:     манифеста srs-manifest.json нет — проверка комплекта пропущена"
        return 0
    fi
    if ! command -v jq >/dev/null; then
        declared=$(grep -c '"file"' "$manifest" || true)
        local present
        present=$(find "$src" -maxdepth 1 -type f -name '*.srs' 2>/dev/null | wc -l)
        ((present >= declared)) \
            || die "в share/srss неполный комплект SRS: $present из $declared (jq не найден — проверено по количеству)"
        note "SRS:     $present файлов в share/srss (jq нет: sha256 не проверялись)"
        return 0
    fi
    while IFS=$'\t' read -r file sha; do
        [[ -n $file ]] || continue
        path="$src/$file"
        [[ -f $path ]] || die "нет SRS из манифеста: share/srss/$file (комплект G-07 неполный)"
        if [[ -n $sha && $(sha256sum "$path" | cut -d' ' -f1) != "$sha" ]]; then
            die "sha256 не совпал с манифестом: share/srss/$file"
        fi
        declared=$((declared + 1))
    done < <(jq -r '.files[] | [.file, (.sha256 // "")] | @tsv' "$manifest")
    ((declared > 0)) || die "srs-manifest.json не объявляет ни одного файла (G-07)"
    note "SRS:     $declared файлов в share/srss, sha256 совпадают с манифестом"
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
note "share:    sample/custom_routing_liberty.json (G-12)"
validate_srss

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
    if ((${#SEEDED_SRS[@]})); then
        local srs_name
        for srs_name in "${SEEDED_SRS[@]}"; do
            # A-05: имена приходят из install-state.json (user-writable) — только
            # безопасный basename вида <tag>.srs, иначе rm -f по чужому пути.
            srs_name_ok "$srs_name" || continue
            rm -f "$SRS_RUNTIME_DIR/$srs_name"
        done
        rmdir "$SRS_RUNTIME_DIR" 2>/dev/null || true
        rmdir "$DATA_DIR/bin" 2>/dev/null || true
        printf '  [rollback] удалён разложенный комплект SRS (%s файлов)\n' "${#SEEDED_SRS[@]}" >&2
    fi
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

# Что уже разложено предыдущими установками (нужно, чтобы повторный install не
# «забыл» файлы комплекта SRS и uninstall потом удалил весь комплект).
PREVIOUS_SEEDED_SRS=()
if [[ -f $STATE_DIR/install-state.json ]]; then
    while IFS= read -r srs_name; do
        [[ -n $srs_name ]] || continue
        srs_name_ok "$srs_name" || continue   # A-05: чужой путь из state не берём
        PREVIOUS_SEEDED_SRS+=("$srs_name")
    done < <(sed -n '/"seededSrss"/,/]/p' "$STATE_DIR/install-state.json" \
        | grep -o '"[^"]*\.srs"' | tr -d '"' || true)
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
        install -d -m 0700 "$BACKUP_DIR"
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
        # A-05: каталог бэкапа — 0700 и только root (в песочнице — владелец песочницы);
        # пользователю он НЕ отдаётся: uninstall восстановит из него файлы от root.
        install -d -m 0700 "$BACKUP_ROOT" "$BACKUP_DIR" "$BACKUP_DIR/files"
        # Владелец state-каталога нормализуется безусловно в ensure_state_dir (N-01),
        # а не здесь: на чистой установке бэкапов нет, и эта ветка не выполняется.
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

# --- 6a. Офлайн-комплект SRS (G-07) -----------------------------------------
# Файлы кладутся туда, куда смотрит SingboxRulesetService: Utils.GetBinPath("srss")
# = <StartupPath>/bin/srss, а StartupPath на Linux — ~/.local/share/v2rayN-Liberty
# (DataHome, D5/G-04). Без них «Auto» на первом запуске скачивает SRS через
# detour=proxy, т.е. ровно то, чего быть не должно.
snapshot_srss() {
    SRS_PREEXISTING=""
    [[ -d $SRS_RUNTIME_DIR ]] || return 0
    SRS_PREEXISTING=$(find "$SRS_RUNTIME_DIR" -maxdepth 1 -type f -name '*.srs' -printf '%f\n' 2>/dev/null \
        | LC_ALL=C sort || true)
}

seed_srss() {
    local src="$SOURCE/share/srss" f name target added=0 kept=0
    local -a files=()
    if [[ ! -d $src ]]; then
        note "SRS:     share/srss нет в дистрибутиве — локальных правил не будет"
        return 0
    fi
    while IFS= read -r -d '' f; do files+=("$f"); done \
        < <(find "$src" -maxdepth 1 -type f -name '*.srs' -print0 2>/dev/null | LC_ALL=C sort -z)
    if ((${#files[@]} == 0)); then
        note "SRS:     share/srss пуст — маршрутизация пойдёт remote-загрузкой через proxy"
        return 0
    fi
    install -d -m 0755 "${DATA_OWN[@]}" "$SRS_RUNTIME_DIR"
    for f in "${files[@]}"; do
        name=$(basename "$f")
        target="$SRS_RUNTIME_DIR/$name"
        # Не перетираем существующий файл: клиент мог обновить правила сам
        # (GeoFiles-update), и его копия может быть свежее дистрибутивной.
        if [[ -f $target ]]; then
            kept=$((kept + 1))
            continue
        fi
        install -m 0644 "${DATA_OWN[@]}" "$f" "$target"
        added=$((added + 1))
    done
    # Список фиксируется сразу: если сбой случится на следующем шаге, откат
    # (on_error) удалит ровно разложенные install'ом файлы.
    collect_seeded_srss
    note "SRS:     $added файлов → $SRS_RUNTIME_DIR (уже было, не перетёрто: $kept)"
}

prefetch_srss() {
    local script="$SOURCE/scripts/prefetch-srss.sh"
    if [[ ! -f $script ]]; then
        note "--prefetch-srss: в дистрибутиве нет scripts/prefetch-srss.sh — пропуск"
        return 0
    fi
    if ! command -v curl >/dev/null; then
        note "--prefetch-srss: curl не найден — пропуск догрузки"
        return 0
    fi
    note "--prefetch-srss: догрузка/обновление SRS (сеть не обязательна)"
    # A-11: root-процесс не должен оставлять в каталоге данных пользователя
    # root-owned файлы — иначе приложение (egsha) не сможет их обновлять.
    local -a owner_args=()
    if [[ -z $ROOT_PREFIX ]]; then
        owner_args=(--owner "$TARGET_USER:$TARGET_GROUP")
    fi
    bash "$script" --fill "$SRS_RUNTIME_DIR" \
        --manifest "$SOURCE/packaging/srs-manifest.json" \
        --dir "$SOURCE/share/srss" --soft --timeout 20 --retries 1 \
        "${owner_args[@]}" \
        || printf '  [install] догрузка SRS не удалась — используется комплект из дистрибутива\n' >&2
    if [[ -z $ROOT_PREFIX && -d $SRS_RUNTIME_DIR ]]; then
        chown -R "$TARGET_USER:$TARGET_GROUP" "$SRS_RUNTIME_DIR"
        find "$SRS_RUNTIME_DIR" -maxdepth 1 -type f -name '*.srs' -exec chmod 0644 {} +
    fi
    collect_seeded_srss
    return 0
}

collect_seeded_srss() {
    SEEDED_SRS=()
    [[ -d $SRS_RUNTIME_DIR ]] || return 0
    local -A known=()
    local name
    # Разложенное предыдущими установками остаётся «нашим»: повторный install не
    # создаёт файлов заново, но uninstall обязан удалить весь комплект, а не
    # только файлы последнего запуска.
    for name in "${PREVIOUS_SEEDED_SRS[@]}"; do
        [[ -f $SRS_RUNTIME_DIR/$name ]] || continue
        known["$name"]=1
        SEEDED_SRS+=("$name")
    done
    while IFS= read -r name; do
        [[ -n $name ]] && known["$name"]=1
    done <<<"$SRS_PREEXISTING"
    while IFS= read -r name; do
        [[ -n $name ]] || continue
        [[ -n ${known[$name]:-} ]] && continue
        SEEDED_SRS+=("$name")
    done < <(find "$SRS_RUNTIME_DIR" -maxdepth 1 -type f -name '*.srs' -printf '%f\n' | LC_ALL=C sort)
}

# A-02: `cp -a` (--preserve=all) переносит владельца/режим источника, поэтому реальный
# root-install оставлял /opt/v2rayn-liberty в собственности egsha — пользователь мог
# подменить бинарь, который systemd запускает с CAP_NET_ADMIN. После копирования дерево
# отдаётся root'у и лишается записи для группы/других; затем проверяется фактически.
verify_app_tree_ownership() {
    local rel stat_out owner mode bad=0
    for rel in app/v2rayN bin/sing_box/sing-box tools share packaging scripts VERSION; do
        [[ -e $R_APP/$rel ]] || { printf '[install] ОШИБКА: в дереве нет %s\n' "$rel" >&2; bad=1; continue; }
        stat_out=$(stat -c '%U:%G %A' "$R_APP/$rel")
        owner=${stat_out%% *}
        mode=${stat_out##* }
        if [[ -z $ROOT_PREFIX && $owner != root:root ]]; then
            printf '[install] ОШИБКА: %s принадлежит %s, а не root:root (A-02)\n' "$rel" "$owner" >&2
            bad=1
        fi
        # -rwxr-xr-x → [5] — группа (w?), [8] — остальные (w?)
        if [[ ${mode:5:1} == w || ${mode:8:1} == w ]]; then
            printf '[install] ОШИБКА: %s доступен на запись группе/другим (%s)\n' "$rel" "$mode" >&2
            bad=1
        fi
    done
    ((bad == 0)) || return 1
    note "владелец:   $R_APP — root-owned, запись группе/другим закрыта (A-02)"
}

install_app_tree() {
    mkdir -p "$R_APP"
    cp -a "$SOURCE/app" "$R_APP/app"
    mkdir -p "$R_APP/bin"
    cp -a "$SOURCE/bin/sing_box" "$R_APP/bin/"
    cp -a "$SOURCE/tools" "$R_APP/tools"
    cp -a "$SOURCE/share" "$R_APP/share"
    cp -a "$SOURCE/packaging" "$R_APP/packaging"
    # A-09: документированные recovery/smoke-команды живут в <prefix>/scripts, значит
    # каталог обязан быть в /opt (раньше сообщение и README указывали на несуществующий путь).
    install -d -m 0755 "$R_APP/scripts" "$R_APP/scripts/lib"
    local s
    for s in install.sh uninstall.sh smoke.sh prefetch-srss.sh rollback.sh; do
        install -m 0755 "$SOURCE/scripts/$s" "$R_APP/scripts/$s"
    done
    install -m 0644 "$SOURCE/scripts/lib/v2rayn-validate.sh" "$R_APP/scripts/lib/v2rayn-validate.sh"
    install -m 0644 "$SOURCE/VERSION" "$R_APP/VERSION"
    install -m 0644 "$SOURCE/BUILD-INFO" "$R_APP/BUILD-INFO"
    # A-02: убрать запись группе/другим может и непривилегированный cp в песочнице,
    # поэтому chmod — всегда; смена владельца — только в реальной установке (root).
    chmod -R go-w "$R_APP"
    if [[ -z $ROOT_PREFIX ]]; then
        chown -R root:root "$R_APP"
    fi
    APP_INSTALLED=1
    verify_app_tree_ownership
}

section "3. Установка"
plan_or "приложение + ядро + tools + share + packaging + scripts → $R_APP" install_app_tree
failpoint after-app

plan_or "unit → $UNIT_PATH" install_unit
failpoint after-unit

plan_or "sudoers → $SUDOERS_PATH (0440, visudo -cf)" install_sudoers
failpoint after-sudoers

plan_or "CLI-обёртка → $CLI_PATH" install_cli
failpoint after-cli

# G-07: офлайн-комплект правил в каталог данных пользователя.
snapshot_srss
if ((SEED_SRSS)); then
    plan_or "SRS Liberty-«Auto» (G-07) → $SRS_RUNTIME_DIR" seed_srss
else
    note "SRS:     раскладка офлайн-комплекта отключена (--no-seed-srss)"
fi
if ((PREFETCH_SRSS)); then
    plan_or "догрузка/обновление SRS из сети (резерв; без сети — пропуск)" prefetch_srss
fi
collect_seeded_srss
failpoint after-srss

plan_or "systemctl daemon-reload (юнит не включается и не запускается)" systemd_reload

# --- 6b. Каталог состояния (N-01, high functional) --------------------------
# В ~/.local/state/v2rayN-Liberty приложение под $TARGET_USER пишет token,
# control.json, clash-api.json (ControlEndpointManager, R-04/R5) и incidents.log
# (IncidentJournal, R6). Каталог создаёт root-инсталлятор, поэтому владелец/режим
# обязаны быть нормализованы здесь, а не в ветке BACKUP_DIR_CREATED: на чистой
# установке (нет старых unit/sudoers/CLI//opt) бэкапов нет, ветка не выполняется,
# и каталог оставался root:root 0755 — control layer не мог записать ни один файл.
# ensure_state_dir идемпотентен: чинит и уже существующий каталог после такой установки.
ensure_state_dir() {
    local parent p
    parent=$(dirname "$STATE_DIR")            # <home>/.local/state
    # Родители (.local, .local/state): создаются от root, но принадлежать должны
    # пользователю — иначе путь к state-каталогу для него непроходим/нерасширяем.
    install -d -m 0755 "$parent"
    if [[ -n $ROOT_PREFIX ]]; then
        # Песочница: установка идёт от непривилегированного пользователя, -o/-g
        # невозможны (и не нужны) — каталог уже принадлежит ему.
        install -d -m 0700 "$STATE_DIR"
        return 0
    fi
    for p in "$(dirname "$parent")" "$parent"; do
        [[ -d $p && ! -L $p ]] || continue
        chown "$TARGET_USER:$TARGET_GROUP" "$p" 2>/dev/null || true
    done
    install -d -m 0700 -o "$TARGET_USER" -g "$TARGET_GROUP" "$STATE_DIR"
    note "state:      $STATE_DIR — 0700, владелец $TARGET_USER:$TARGET_GROUP (N-01)"
}
plan_or "каталог состояния → $STATE_DIR (0700, $TARGET_USER:$TARGET_GROUP)" ensure_state_dir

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
        printf '  "srsRuntimeDir": "%s/bin/srss",\n' "$DATA_DIR"
        printf '  "seededSrss": ['
        local srs_first=1 srs_name
        for srs_name in "${SEEDED_SRS[@]}"; do
            if ((srs_first)); then
                srs_first=0
                printf '\n'
            else
                printf ',\n'
            fi
            printf '    "%s"' "$srs_name"
        done
        ((srs_first)) || printf '\n  '
        printf '],\n'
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
if ((DRY_RUN)); then
    printf '  SRS:        %s файлов из дистрибутива → %s/bin/srss (G-07, офлайн)\n' \
        "$(find "$SOURCE/share/srss" -maxdepth 1 -type f -name '*.srs' | wc -l)" "$DATA_DIR"
elif ((SEED_SRSS)); then
    printf '  SRS:        %s файлов в %s/bin/srss (G-07: локально, сеть не нужна)\n' \
        "${#SEEDED_SRS[@]}" "$DATA_DIR"
fi
printf '  бэкап:      %s\n' "$BACKUP_DIR"
printf '  данные:     %s (install создаёт только bin/srss; остальное — приложение)\n' "$DATA_DIR"
printf '  удаление:   %s/scripts/uninstall.sh (комплект SRS удаляется им же; данные — только с --purge)\n' "$APP_DIR"
printf '\n  проверка:   %s/scripts/smoke.sh  (из дистрибутива)\n' "$APP_DIR"
