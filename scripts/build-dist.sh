#!/usr/bin/env bash
# =============================================================================
# build-dist.sh — воспроизводимый дистрибутив v2rayN-Liberty (W08, этап 4).
#
# Собирает  dist/v2rayn-liberty-<version>-linux-x64.tar.gz  и  dist/SHA256SUMS.
#
# Состав архива (корень v2rayn-liberty-<version>/):
#   app/             публикация v2rayN.Desktop (Release, linux-x64, framework-dependent)
#   bin/sing_box/    ядро sing-box — ЕДИНСТВЕННОЕ ядро TUN (R-02/G-06: один процесс, один юнит)
#   tools/           CLI v2rayn-ctl + MCP stdio + unittest'ы (R5, только stdlib)
#   share/srss/      место под SRS Liberty-«Auto» (G-07 кладёт файлы в packaging/srss/)
#   share/sample/    канонический JSON Liberty-«Auto» (G-12)
#   packaging/       unit, sudoers, srs-manifest.json, README (эта схема установки)
#   scripts/         install.sh, uninstall.sh, smoke.sh
#   VERSION, BUILD-INFO, SHA256SUMS (внутренний манифест всех файлов)
#
# Версия (в порядке приоритета): --version → файл repo/VERSION → git describe.
# Сейчас в репозитории файла VERSION нет, поэтому версия берётся из
# `git describe --tags --always --dirty` (тег 8.0.3 + число коммитов + g<sha>).
#
# Примеры:
#   scripts/build-dist.sh                  # publish + сборка dist/
#   scripts/build-dist.sh --skip-publish   # использовать готовый publish-каталог
#   scripts/build-dist.sh --out /tmp/dist --core-dir /path/to/sing_box
# =============================================================================
set -Eeuo pipefail

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
REPO=$(cd -- "$HERE/.." && pwd)
PROJECT=$(cd -- "$REPO/.." && pwd)

OUT_DIR="$PROJECT/dist"
CORE_DIR="${V2RAYN_CORE_DIR:-$HOME/.local/share/v2rayN/bin/sing_box}"
VERSION_ARG=""
DO_PUBLISH=1
CLEAN_STAGE=0

log() { printf '[build-dist] %s\n' "$*" >&2; }
die() { printf '[build-dist] ОШИБКА: %s\n' "$*" >&2; exit 1; }

usage() {
    sed -n '2,33p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
}

while (($#)); do
    case $1 in
        --out)          OUT_DIR=${2:?--out требует каталог}; shift 2 ;;
        --core-dir)     CORE_DIR=${2:?--core-dir требует каталог}; shift 2 ;;
        --version)      VERSION_ARG=${2:?--version требует значение}; shift 2 ;;
        --skip-publish) DO_PUBLISH=0; shift ;;
        --clean-stage)  CLEAN_STAGE=1; shift ;;
        -h|--help)      usage; exit 0 ;;
        *)              die "неизвестный аргумент: $1 (см. --help)" ;;
    esac
done

# --- 1. Версия ---------------------------------------------------------------
if [[ -n $VERSION_ARG ]]; then
    VERSION=$VERSION_ARG
    VERSION_SOURCE="--version"
elif [[ -f $REPO/VERSION ]]; then
    VERSION=$(head -n 1 "$REPO/VERSION" | tr -d '[:space:]')
    VERSION_SOURCE="repo/VERSION"
else
    command -v git >/dev/null || die "git не найден, а repo/VERSION отсутствует"
    VERSION=$(git -C "$REPO" describe --tags --always --dirty 2>/dev/null) \
        || die "git describe не дал версию (нет тегов и коммитов?)"
    VERSION=$(printf '%s\n' "$VERSION" | sed -E 's/[^A-Za-z0-9._+-]+/-/g')
    VERSION_SOURCE="git describe --tags --always --dirty"
fi
[[ -n $VERSION ]] || die "пустая версия"
[[ $VERSION != */* ]] || die "недопустимая версия (содержит '/'): $VERSION"
log "версия: $VERSION (источник: $VERSION_SOURCE)"

# --- 2. Публикация приложения ------------------------------------------------
PUBLISH_DIR="$REPO/v2rayN/v2rayN.Desktop/bin/Release/net10.0/linux-x64/publish"
if ((DO_PUBLISH)); then
    command -v dotnet >/dev/null || die "dotnet не найден в PATH (или используйте --skip-publish)"
    log "dotnet publish v2rayN.Desktop (Release, linux-x64, framework-dependent)"
    (
        cd "$REPO/v2rayN"
        dotnet publish --configuration Release --runtime linux-x64 \
            -p:PublishSingleFile=false -p:SelfContained=false \
            v2rayN.Desktop/v2rayN.Desktop.csproj
    )
else
    log "publish пропущен (--skip-publish), беру готовый каталог"
fi
[[ -x "$PUBLISH_DIR/v2rayN" ]] || die "нет apphost: $PUBLISH_DIR/v2rayN"
[[ -f "$PUBLISH_DIR/v2rayN.dll" ]] || die "нет v2rayN.dll в $PUBLISH_DIR"
if ldd "$PUBLISH_DIR/v2rayN" 2>/dev/null | grep -q 'not found'; then
    die "apphost ссылается на отсутствующие библиотеки: $(ldd "$PUBLISH_DIR/v2rayN" | grep 'not found')"
fi

# --- 3. Ядро ----------------------------------------------------------------
[[ -d $CORE_DIR ]] || die "нет каталога ядра: $CORE_DIR (задайте --core-dir)"
[[ -x "$CORE_DIR/sing-box" ]] || die "ядро не найдено/не исполняемо: $CORE_DIR/sing-box"
if ldd "$CORE_DIR/sing-box" 2>/dev/null | grep -q 'not found'; then
    die "sing-box ссылается на отсутствующие библиотеки: $(ldd "$CORE_DIR/sing-box" | grep 'not found')"
fi
CORE_VERSION=$("$CORE_DIR/sing-box" version 2>/dev/null | head -n 1 || true)
[[ -n $CORE_VERSION ]] || CORE_VERSION="sing-box (версия не определилась)"

# --- 4. Staging -------------------------------------------------------------
STAGE_ROOT="$OUT_DIR/stage"
STAGE="$STAGE_ROOT/v2rayn-liberty-$VERSION"
log "staging: $STAGE"
rm -rf "$STAGE"
mkdir -p "$STAGE"/{app,bin/sing_box,tools,share/srss,share/sample,packaging,scripts}

cp -a "$PUBLISH_DIR/." "$STAGE/app/"
cp -a "$CORE_DIR/." "$STAGE/bin/sing_box/"
cp -a "$REPO/tools/." "$STAGE/tools/"
find "$STAGE/tools" -type d -name __pycache__ -prune -exec rm -rf {} +
find "$STAGE/tools" -name '*.pyc' -delete

# SRS Liberty-«Auto»: источник — packaging/srss/ (G-07). На W08 каталога ещё нет,
# поэтому в архиве остаётся пустой share/srss/ + README: G-07 добавляет только файлы,
# механизм контрольных сумм менять не нужно.
if [[ -d $REPO/packaging/srss ]]; then
    cp -a "$REPO/packaging/srss/." "$STAGE/share/srss/"
fi
cat > "$STAGE/share/srss/README.md" <<'SRS_README'
# share/srss/ — rule-set'ы Liberty-«Auto» (G-07)

Файлы `<tag>.srs` из `packaging/srs-manifest.json` вендорятся сюда карточкой G-07
(источник в репозитории — `repo/packaging/srss/`). Приложение ищет их в
`<bin>/srss/<tag>.srs`; при отсутствии файла подставляется remote-URL
(`Global.SingboxRulesetUrl`), поэтому пустой каталог не ломает routing.

Пересборка дистрибутива (`scripts/build-dist.sh`) автоматически копирует
`repo/packaging/srss/*.srs` и включает их во внутренний `SHA256SUMS`.
SRS_README
SRS_COUNT=$(find "$STAGE/share/srss" -maxdepth 1 -type f -name '*.srs' | wc -l)

install -D -m 0644 \
    "$REPO/v2rayN/ServiceLib/Sample/custom_routing_liberty.json" \
    "$STAGE/share/sample/custom_routing_liberty.json"

# packaging/ целиком, кроме srss/ (он уже разложен в share/srss/)
(
    cd "$REPO/packaging"
    tar --exclude='./srss' --exclude='srss' -cf - .
) | (
    cd "$STAGE/packaging"
    tar -xf -
)

for script in install.sh uninstall.sh smoke.sh; do
    [[ -f "$REPO/scripts/$script" ]] || die "нет scripts/$script"
    install -D -m 0755 "$REPO/scripts/$script" "$STAGE/scripts/$script"
done

printf '%s\n' "$VERSION" > "$STAGE/VERSION"
COMMIT=$(git -C "$REPO" rev-parse HEAD 2>/dev/null || echo unknown)
COMMIT_DATE=$(git -C "$REPO" log -1 --format=%cI 2>/dev/null || echo unknown)
# Время сборки берётся из SOURCE_DATE_EPOCH, иначе — время коммита: иначе BUILD-INFO
# менялся бы от сборки к сборке и архив переставал быть побайтово воспроизводимым.
BUILD_EPOCH=${SOURCE_DATE_EPOCH:-$(git -C "$REPO" log -1 --format=%ct 2>/dev/null || date +%s)}
BUILT_AT=$(date -u -d "@$BUILD_EPOCH" +%Y-%m-%dT%H:%M:%SZ)
DOTNET_VERSION=$(dotnet --version 2>/dev/null || echo unknown)
{
    printf 'version: %s\n' "$VERSION"
    printf 'version_source: %s\n' "$VERSION_SOURCE"
    printf 'commit: %s\n' "$COMMIT"
    printf 'commit_date: %s\n' "$COMMIT_DATE"
    printf 'built_at: %s\n' "$BUILT_AT"
    printf 'built_at_source: %s\n' "${SOURCE_DATE_EPOCH:+SOURCE_DATE_EPOCH}"
    printf 'builder: %s@%s\n' "$(id -un)" "$(hostname)"
    printf 'dotnet: %s\n' "$DOTNET_VERSION"
    printf 'core: %s\n' "$CORE_VERSION"
    printf 'core_path: %s\n' "$CORE_DIR"
} > "$STAGE/BUILD-INFO"

# Внутренний манифест: все файлы архива, пути относительные (sha256sum -c после распаковки).
(
    cd "$STAGE"
    find . -type f ! -name SHA256SUMS -printf '%P\0' \
        | LC_ALL=C sort -z \
        | xargs -0 -r sha256sum > SHA256SUMS
)
INNER_COUNT=$(wc -l < "$STAGE/SHA256SUMS")

# --- 5. Архив ---------------------------------------------------------------
mkdir -p "$OUT_DIR"
TARBALL="$OUT_DIR/v2rayn-liberty-$VERSION-linux-x64.tar.gz"
EPOCH=$BUILD_EPOCH
rm -f "$TARBALL"
log "tar: $TARBALL"
tar -C "$STAGE_ROOT" \
    --sort=name --owner=0 --group=0 --numeric-owner --mtime="@$EPOCH" \
    -czf "$TARBALL" "v2rayn-liberty-$VERSION"

# --- 6. Контрольные суммы ---------------------------------------------------
# dist/SHA256SUMS содержит путь относительно корня проекта, поэтому литеральная
# проверка карточки работает из корня:  sha256sum -c dist/SHA256SUMS
if [[ "$(realpath -m "$OUT_DIR")" == "$(realpath -m "$PROJECT/dist")" ]]; then
    (
        cd "$PROJECT"
        sha256sum "dist/$(basename "$TARBALL")" > "$OUT_DIR/SHA256SUMS"
    )
    VERIFY_HINT="cd $(printf '%q' "$PROJECT") && sha256sum -c dist/SHA256SUMS"
    DISPLAY_TARBALL="dist/$(basename "$TARBALL")"
else
    (
        cd "$OUT_DIR"
        sha256sum "$(basename "$TARBALL")" > "$OUT_DIR/SHA256SUMS"
    )
    VERIFY_HINT="cd $(printf '%q' "$OUT_DIR") && sha256sum -c SHA256SUMS"
    DISPLAY_TARBALL="$TARBALL"
fi

if ((CLEAN_STAGE)); then
    rm -rf "$STAGE_ROOT"
    STAGE_NOTE="удалён (--clean-stage)"
else
    STAGE_NOTE="$STAGE"
fi

# --- 7. Итог ----------------------------------------------------------------
APP_FILES=$(find "$STAGE/app" -type f | wc -l)
TOOLS_FILES=$(find "$STAGE/tools" -type f | wc -l)
TARBALL_SIZE=$(du -h "$TARBALL" | cut -f1)
TARBALL_SHA=$(cut -d' ' -f1 "$OUT_DIR/SHA256SUMS")

printf '\n'
printf '=== дистрибутив собран ===\n'
printf '  версия:      %s  (%s)\n' "$VERSION" "$VERSION_SOURCE"
printf '  архив:       %s  (%s)\n' "$DISPLAY_TARBALL" "$TARBALL_SIZE"
printf '  sha256:      %s\n' "$TARBALL_SHA"
printf '  app:         %s файлов\n' "$APP_FILES"
printf '  tools:       %s файлов\n' "$TOOLS_FILES"
printf '  ядро:        %s\n' "$CORE_VERSION"
printf '  SRS:         %s файлов в share/srss (G-07)\n' "$SRS_COUNT"
printf '  манифест:    %s файлов (внутри архива)\n' "$INNER_COUNT"
printf '  staging:     %s\n' "$STAGE_NOTE"
printf '\n  проверка:    %s\n' "$VERIFY_HINT"
printf '\n'
