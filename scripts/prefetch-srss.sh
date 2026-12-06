#!/usr/bin/env bash
# =============================================================================
# prefetch-srss.sh — офлайн-комплект SRS Liberty-«Auto»: проверка, догрузка,
# обновление (G-07, W08-F).
#
# Источник истины — packaging/srs-manifest.json (список files[]: tag, file,
# source, sha256, size). Скрипт НИКОГДА не трогает систему: пишет только в
# каталог комплекта (--dir) или в --fill DEST.
#
# Режимы (взаимоисключающие, по умолчанию --verify):
#   --verify        офлайн: локальные файлы существуют и совпадают с sha256
#                   из манифеста (сеть не нужна)
#   --check         сеть только на чтение: сравнить локальные файлы с тем, что
#                   отдаёт источник (HTTP 200 + sha256); ничего не меняет;
#                   код возврата 3, если источник разошёлся с манифестом
#   --update        скачать источник и обновить комплект + sha256/size в манифесте
#   --fill DEST     догрузить в DEST только ОТСУТСТВУЮЩИЕ файлы (режим для
#                   install.sh --prefetch-srss: резерв, когда комплекта нет)
#
# Флаги:
#   --manifest FILE   манифест (по умолчанию <repo>/packaging/srs-manifest.json)
#   --dir DIR         каталог локального комплекта (по умолчанию <repo>/packaging/srss)
#   --timeout SEC     таймаут одного HTTP-запроса (по умолчанию 20)
#   --retries N       повторов на файл (по умолчанию 1)
#   --owner USER:GRP  владелец догруженных файлов в режиме --fill (A-11: root не
#                     должен оставлять в каталоге данных пользователя root-owned SRS);
#                     применяется только при запуске от root
#   --soft            нет сети/ошибка загрузки → предупреждение и код 0
#                     (так вызывает install.sh: установка не должна ломаться)
#   --strict          любая ошибка → код 1 (по умолчанию для --check/--update)
#   --dry-run         показать, что было бы сделано, ничего не писать
#   -h, --help
#
# Коды возврата:
#   0  успех (в т.ч. «пропущено: нет сети» в --soft)
#   1  ошибка (нет jq/curl, битый манифест, несовпадение sha256 в --verify)
#   3  --check: источник новее/отличается от зафиксированного в манифесте
#
# Примеры:
#   scripts/prefetch-srss.sh --verify
#   scripts/prefetch-srss.sh --check
#   scripts/prefetch-srss.sh --update --dry-run
#   sudo scripts/install.sh --prefetch-srss        # резерв при установке
# =============================================================================
set -Eeuo pipefail

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
REPO=$(cd -- "$HERE/.." && pwd)
PROJECT=$(cd -- "$REPO/.." && pwd)

MODE=verify
MANIFEST="$REPO/packaging/srs-manifest.json"
SRC_DIR=""
DIR_ARG=""
DEST_DIR=""
TIMEOUT=20
RETRIES=1
OWNER=""
SOFT=0
DRY_RUN=0
QUIET=0
NET_ERROR=0

log() { ((QUIET)) || printf '[prefetch-srss] %s\n' "$*" >&2; }
warn() { printf '[prefetch-srss] ВНИМАНИЕ: %s\n' "$*" >&2; }
die() { printf '[prefetch-srss] ОШИБКА: %s\n' "$*" >&2; exit 1; }
usage() { sed -n '3,48p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

while (($#)); do
    case $1 in
        --verify)   MODE=verify; shift ;;
        --check)    MODE=check; shift ;;
        --update)   MODE=update; shift ;;
        --fill)     MODE=fill; DEST_DIR=${2:?--fill требует каталог}; shift 2 ;;
        --manifest) MANIFEST=${2:?--manifest требует файл}; shift 2 ;;
        --dir)      DIR_ARG=${2:?--dir требует каталог}; shift 2 ;;
        --timeout)  TIMEOUT=${2:?--timeout требует секунды}; shift 2 ;;
        --retries)  RETRIES=${2:?--retries требует число}; shift 2 ;;
        --owner)    OWNER=${2:?--owner требует USER:GROUP}; shift 2 ;;
        --soft)     SOFT=1; shift ;;
        --strict)   SOFT=0; shift ;;
        --dry-run)  DRY_RUN=1; shift ;;
        --quiet)    QUIET=1; shift ;;
        -h|--help)  usage; exit 0 ;;
        *) die "неизвестный аргумент: $1 (см. --help)" ;;
    esac
done

[[ $TIMEOUT =~ ^[0-9]+$ ]] && ((TIMEOUT > 0)) || die "--timeout: ожидается положительное число секунд"
[[ $RETRIES =~ ^[0-9]+$ ]] || die "--retries: ожидается число"
if [[ -n $OWNER ]]; then
    [[ $OWNER =~ ^[A-Za-z_][A-Za-z0-9_.-]*:[A-Za-z_][A-Za-z0-9_.-]*$ ]] \
        || die "--owner: ожидается USER:GROUP, получено '$OWNER'"
fi

# A-11: только root может менять владельца; иначе тихо оставляем как есть.
apply_owner() {
    [[ -n $OWNER ]] || return 0
    [[ $(id -u) -eq 0 ]] || return 0
    chown "$OWNER" "$1"
}

# Где лежит комплект: явный --dir, иначе packaging/srss (репозиторий), иначе
# share/srss (распакованный дистрибутив — там файлы лежат именно так).
if [[ -n $DIR_ARG ]]; then
    SRC_DIR=$DIR_ARG
elif [[ -d $REPO/packaging/srss ]]; then
    SRC_DIR="$REPO/packaging/srss"
elif [[ -d $REPO/share/srss ]]; then
    SRC_DIR="$REPO/share/srss"
else
    SRC_DIR="$REPO/packaging/srss"
fi
[[ -f $MANIFEST ]] || die "нет манифеста: $MANIFEST"
command -v jq >/dev/null || die "нужен jq (разбор manifests): установите пакет jq"
jq -e '.files | type == "array" and length > 0' "$MANIFEST" >/dev/null 2>&1 \
    || die "манифест не содержит непустого массива files[]: $MANIFEST"

URL_TEMPLATE=$(jq -r '.urlTemplate // empty' "$MANIFEST")
[[ -n $URL_TEMPLATE ]] || die "в манифесте нет urlTemplate"

# Формат rule-set: бинарный SRS (первые 3 байта "SRS"). Проверяется у каждого
# скачанного файла — иначе HTML-страница ошибки с кодом 200 попала бы в поставку.
srs_magic_ok() {
    local f=$1
    [[ -s $f ]] || return 1
    [[ $(head -c 3 "$f" 2>/dev/null) == SRS ]]
}

file_sha256() { sha256sum "$1" | cut -d' ' -f1; }

# build_url <source> <tag>
build_url() {
    local url=$URL_TEMPLATE
    url=${url//\{source\}/$1}
    url=${url//\{tag\}/$2}
    printf '%s' "$url"
}

# fetch <url> <out> — 0 при HTTP 200, иначе 1. В сеть ходит только этот вызов.
fetch() {
    local url=$1 out=$2 attempt=0 code
    command -v curl >/dev/null || return 1
    while :; do
        attempt=$((attempt + 1))
        code=$(curl -sSL --max-time "$TIMEOUT" --connect-timeout "$TIMEOUT" \
                    -A "v2rayN-Liberty-prefetch-srss/1.0" \
                    -w '%{http_code}' -o "$out" "$url" 2>/dev/null || true)
        code=${code:-000}
        if [[ $code == 200 && -s $out ]]; then
            return 0
        fi
        if ((attempt > RETRIES)); then
            printf 'HTTP %s' "$code"
            return 1
        fi
        sleep 1
    done
}

# fetch_with_message <url> <out> <label>: как fetch, но с понятным сообщением
fetch_with_message() {
    local url=$1 out=$2 label=$3 err
    if ! err=$(fetch "$url" "$out"); then
        warn "$label: загрузка не удалась (${err:-нет сети}); источник $url"
        return 1
    fi
    return 0
}

network_failure() {
    if ((SOFT)); then
        warn "$1"
        log "пропущено: установка продолжится с уже имеющимся комплектом"
        exit 0
    fi
    die "$1"
}

# --- разбор манифеста -------------------------------------------------------
mapfile -t ENTRIES < <(jq -r '.files[] | [.tag, .file, .source, (.sha256 // ""), ((.size // 0) | tostring)] | @tsv' "$MANIFEST")
((${#ENTRIES[@]})) || die "в манифесте нет файлов"

NOW=$(date -u +%Y-%m-%dT%H:%M:%SZ)
log "режим: $MODE, манифест: ${MANIFEST#"$PROJECT"/}, файлов: ${#ENTRIES[@]}"

case $MODE in
# ---------------------------------------------------------------------------
verify)
    bad=0
    for entry in "${ENTRIES[@]}"; do
        IFS=$'\t' read -r tag file source sha size <<<"$entry"
        path="$SRC_DIR/$file"
        if [[ ! -f $path ]]; then
            printf '  ОТСУТСТВУЕТ  %s\n' "$file" >&2
            bad=1
            continue
        fi
        actual_sha=$(file_sha256 "$path")
        actual_size=$(stat -c%s "$path")
        if [[ -z $sha ]]; then
            printf '  манифест без sha256  %s (%s байт)\n' "$file" "$actual_size" >&2
            bad=1
        elif [[ $actual_sha != "$sha" ]]; then
            printf '  SHA256 РАСХОДИТСЯ  %s (ожидался %s, файл %s)\n' "$file" "${sha:0:16}…" "${actual_sha:0:16}…" >&2
            bad=1
        elif ! srs_magic_ok "$path"; then
            printf '  НЕ SRS-ФОРМАТ  %s\n' "$file" >&2
            bad=1
        else
            log "ok  $file  ${size} байт  sha256 ${sha:0:16}…"
        fi
    done
    ((bad == 0)) || die "локальный комплект не соответствует манифесту: $SRC_DIR"
    log "комплект целостен (${#ENTRIES[@]} файлов, сеть не использовалась)"
    ;;

# ---------------------------------------------------------------------------
check)
    missing=0
    drifted=0
    unchanged=0
    tmpdir=$(mktemp -d)
    trap 'rm -rf "$tmpdir"' EXIT
    for entry in "${ENTRIES[@]}"; do
        IFS=$'\t' read -r tag file source sha size <<<"$entry"
        url=$(build_url "$source" "$tag")
        tmp="$tmpdir/$file"
        if ! fetch_with_message "$url" "$tmp" "$file"; then
            NET_ERROR=1
            continue
        fi
        if ! srs_magic_ok "$tmp"; then
            warn "$file: ответ не является rule-set (нет магии SRS)"
            NET_ERROR=1
            continue
        fi
        remote_sha=$(file_sha256 "$tmp")
        local_path="$SRC_DIR/$file"
        if [[ ! -f $local_path ]]; then
            printf '  НОВЫЙ        %s (в комплекте отсутствует, на источнике %s байт)\n' "$file" "$(stat -c%s "$tmp")"
            missing=$((missing + 1))
        elif [[ $remote_sha != "$sha" ]]; then
            printf '  ОБНОВЛЁН     %s (источник %s…, манифест %s…)\n' \
                "$file" "${remote_sha:0:16}" "${sha:0:16}"
            drifted=$((drifted + 1))
        else
            log "актуален  $file"
            unchanged=$((unchanged + 1))
        fi
    done
    if ((NET_ERROR)); then
        network_failure "не удалось проверить источник (нет сети?)"
    fi
    printf '[prefetch-srss] актуальны: %s, обновлены на источнике: %s, отсутствуют: %s\n' \
        "$unchanged" "$drifted" "$missing"
    if ((drifted + missing)); then
        log "обновить комплект: scripts/prefetch-srss.sh --update"
        exit 3
    fi
    ;;

# ---------------------------------------------------------------------------
update)
    command -v curl >/dev/null || die "нужен curl"
    [[ -d $SRC_DIR ]] || mkdir -p "$SRC_DIR"
    tmpdir=$(mktemp -d)
    trap 'rm -rf "$tmpdir"' EXIT
    changed=0
    failed=0
    for entry in "${ENTRIES[@]}"; do
        IFS=$'\t' read -r tag file source sha size <<<"$entry"
        url=$(build_url "$source" "$tag")
        tmp="$tmpdir/$file"
        if ! fetch_with_message "$url" "$tmp" "$file"; then
            failed=$((failed + 1))
            NET_ERROR=1
            continue
        fi
        if ! srs_magic_ok "$tmp"; then
            warn "$file: скачанный файл не rule-set (нет магии SRS) — пропуск"
            failed=$((failed + 1))
            continue
        fi
        new_sha=$(file_sha256 "$tmp")
        new_size=$(stat -c%s "$tmp")
        local_path="$SRC_DIR/$file"
        if [[ -f $local_path && $(file_sha256 "$local_path") == "$new_sha" ]]; then
            log "без изменений  $file"
            continue
        fi
        if ((DRY_RUN)); then
            printf '  [dry-run] обновить %s: %s байт, sha256 %s…\n' "$file" "$new_size" "${new_sha:0:16}"
            changed=$((changed + 1))
            continue
        fi
        install -m 0644 "$tmp" "$SRC_DIR/.$file.tmp"
        mv -f "$SRC_DIR/.$file.tmp" "$local_path"
        jq --arg tag "$tag" --arg sha "$new_sha" --argjson size "$new_size" --arg at "$NOW" \
            '(.files[] | select(.tag == $tag)) |= (. + {vendored: true, httpStatus: 200, size: $size, sha256: $sha})
             | .vendoredAt = $at' \
            "$MANIFEST" > "$MANIFEST.tmp"
        mv -f "$MANIFEST.tmp" "$MANIFEST"
        printf '  [обновлён]   %s: %s байт, sha256 %s…\n' "$file" "$new_size" "${new_sha:0:16}"
        changed=$((changed + 1))
    done
    if ((NET_ERROR)); then
        network_failure "не удалось скачать часть файлов (нет сети?)"
    fi
    ((failed == 0)) || die "не удалось обновить $failed файл(ов); комплект и манифест не тронуты для них"
    log "готово: обновлено $changed из ${#ENTRIES[@]}"
    ;;

# ---------------------------------------------------------------------------
fill)
    [[ -n $DEST_DIR ]] || die "--fill требует каталог"
    command -v curl >/dev/null || die "нужен curl"
    [[ -d $DEST_DIR ]] || mkdir -p "$DEST_DIR"
    filled=0
    present=0
    for entry in "${ENTRIES[@]}"; do
        IFS=$'\t' read -r tag file source sha size <<<"$entry"
        target="$DEST_DIR/$file"
        # Уже есть файл — не перетираем: локальный комплект мог быть обновлён
        # приложением (GeoFiles-update) и быть новее нашего.
        if [[ -f $target ]] && srs_magic_ok "$target"; then
            present=$((present + 1))
            continue
        fi
        # Локальная копия в репозитории/deck — сначала пробуем её, без сети.
        if [[ -f $SRC_DIR/$file ]] && srs_magic_ok "$SRC_DIR/$file" \
            && { [[ -z $sha ]] || [[ $(file_sha256 "$SRC_DIR/$file") == "$sha" ]]; }; then
            if ((DRY_RUN)); then
                printf '  [dry-run] скопировать %s → %s (из комплекта, без сети)\n' "$file" "$DEST_DIR"
            else
                install -m 0644 "$SRC_DIR/$file" "$target"
                apply_owner "$target"
                printf '  [скопирован] %s (из локального комплекта, без сети)\n' "$file"
            fi
            filled=$((filled + 1))
            continue
        fi
        url=$(build_url "$source" "$tag")
        tmp="$DEST_DIR/.$file.tmp"
        if ! fetch_with_message "$url" "$tmp" "$file"; then
            NET_ERROR=1
            rm -f "$tmp"
            continue
        fi
        if [[ -n $sha ]] && [[ $(file_sha256 "$tmp") != "$sha" ]]; then
            warn "$file: sha256 не совпал с манифестом — файл не установлен"
            rm -f "$tmp"
            continue
        fi
        if ! srs_magic_ok "$tmp"; then
            warn "$file: не rule-set (нет магии SRS) — файл не установлен"
            rm -f "$tmp"
            continue
        fi
        if ((DRY_RUN)); then
            printf '  [dry-run] скачать %s → %s\n' "$file" "$DEST_DIR"
            rm -f "$tmp"
        else
            mv -f "$tmp" "$target"
            apply_owner "$target"
            printf '  [догружен]   %s\n' "$file"
        fi
        filled=$((filled + 1))
    done
    if ((NET_ERROR)); then
        if ((SOFT)); then
            warn "не удалось догрузить часть SRS (нет сети?)"
            log "уже на месте: $present, догружено: $filled"
            exit 0
        fi
        die "не удалось догрузить часть SRS (нет сети?)"
    fi
    log "готово: уже было $present, догружено/скопировано $filled, каталог $DEST_DIR"
    ;;

*)
    die "неизвестный режим: $MODE"
    ;;
esac
