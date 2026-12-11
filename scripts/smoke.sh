#!/usr/bin/env bash
# =============================================================================
# smoke.sh — smoke-тесты v2rayN-Liberty (W08). Сеть не меняется.
#
# Проверяет:
#   * синтаксис всех скриптов (bash -n);
#   * файлы packaging/ на месте, srs-manifest.json — валидный JSON;
#   * unit: ровно один ExecStart (sing-box-only), systemd-analyze verify на копии,
#     разбор capability (CAP_NET_ADMIN/CAP_NET_RAW) через отладочный дамп;
#   * sudoers: visudo -cf, ровно три NOPASSWD-команды, без '|' и is-active/status;
#   * CLI: v2rayn-ctl --help; tools: python3 -m unittest;
#   * дистрибутив: tar.gz + sha256sum -c dist/SHA256SUMS, состав архива,
#     распаковка + внутренний SHA256SUMS + ldd apphost;
#   * dry-run install/uninstall завершаются успешно;
#   * безопасность: нет обращений к старому каталогу v2rayN, Happ/Hiddify,
#     iptables/nft и нет systemctl start/enable;
#   * если приложение установлено (или задан --root) — проверка установленных файлов.
#
# Возврат: 0 — все проверки прошли (SKIP не считается провалом), 1 — есть FAIL.
# Флаги: --root DIR (проверить установку в песочнице), -h.
# =============================================================================
set -uo pipefail

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)

ROOT_PREFIX=""
while (($#)); do
    case $1 in
        --root) ROOT_PREFIX=${2:?--root требует каталог}; ROOT_PREFIX=${ROOT_PREFIX%/}; shift 2 ;;
        -h|--help) sed -n '2,24p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) printf 'неизвестный аргумент: %s\n' "$1" >&2; exit 2 ;;
    esac
done

# --- Python не пишет байткод в проверяемое дерево ----------------------------
# Пункты «CLI: v2rayn-ctl --help» и «tools: python3 -m unittest» запускают python
# из распакованного дистрибутива; без этого флага рядом появляются
# tools/**/__pycache__/*.pyc, и пункт «install.sh --dry-run» падает на правиле
# A-10 (файлы вне SHA256SUMS) — артефакт-то чист, портит его сам смоук (W16-6).
export PYTHONDONTWRITEBYTECODE=1

# --- Режим: распакованный дистрибутив или репозиторий ------------------------
# 1) dist: скрипт в <dist>/scripts/ (так он лежит в архиве);
# 2) dist: скрипт скопирован в корень дистрибутива;
# 3) repo: <repo>/scripts/smoke.sh.
if [[ -x $HERE/../app/v2rayN && -d $HERE/../packaging ]]; then
    MODE=dist
    DIST_ROOT=$(cd "$HERE/.." && pwd)
    SCRIPTS_DIR=$HERE
    PKG_DIR="$DIST_ROOT/packaging"
    TOOLS_DIR="$DIST_ROOT/tools"
    REPO_ROOT=""
    PROJECT_ROOT=""
elif [[ -x $HERE/app/v2rayN && -d $HERE/packaging ]]; then
    MODE=dist
    DIST_ROOT=$HERE
    SCRIPTS_DIR="$HERE/scripts"
    PKG_DIR="$HERE/packaging"
    TOOLS_DIR="$HERE/tools"
    REPO_ROOT=""
    PROJECT_ROOT=""
elif [[ -d $HERE/../v2rayN && -d $HERE/../packaging ]]; then
    MODE=repo
    REPO_ROOT=$(cd "$HERE/.." && pwd)
    PROJECT_ROOT=$(cd "$REPO_ROOT/.." && pwd)
    SCRIPTS_DIR=$HERE
    PKG_DIR="$REPO_ROOT/packaging"
    TOOLS_DIR="$REPO_ROOT/tools"
    DIST_ROOT=""
else
    printf 'smoke: не найден ни дистрибутив, ни репозиторий (запускайте из dist/scripts/ или repo/scripts/)\n' >&2
    exit 2
fi

PASS=0
FAIL=0
SKIP=0
ROWS=()

record() {
    local status=$1 name=$2 detail=${3:-}
    ROWS+=("$status"$'\t'"$name"$'\t'"$detail")
    case $status in
        OK)   PASS=$((PASS + 1)) ;;
        FAIL) FAIL=$((FAIL + 1)) ;;
        SKIP) SKIP=$((SKIP + 1)) ;;
    esac
}

run_check() {
    local name=$1
    shift
    local out rc
    out=$("$@" 2>&1)
    rc=$?
    if ((rc == 0)); then
        record OK "$name" "${out%%$'\n'*}"
    else
        record FAIL "$name" "$(printf '%s\n' "$out" | tail -n 1)"
    fi
}

skip_check() { record SKIP "$1" "${2:-}"; }

check_file() {
    local path=$1 label=$2
    if [[ -e $path ]]; then
        record OK "$label" "$(basename "$path")"
    else
        record FAIL "$label" "нет файла: $path"
    fi
}

check_json() {
    local path=$1 out
    if [[ ! -f $path ]]; then
        printf 'нет файла: %s\n' "$path"
        return 1
    fi
    out=$(python3 -m json.tool "$path" 2>&1) || { printf '%s\n' "$out" | tail -n 1; return 1; }
    printf 'JSON OK\n'
}

printf '=== smoke: v2rayN-Liberty (%s, %s) ===\n' "$MODE" "${DIST_ROOT:-$REPO_ROOT}"
[[ -n $ROOT_PREFIX ]] && printf 'песочница установки: %s\n' "$ROOT_PREFIX"

# --- 1. Скрипты --------------------------------------------------------------
for script in install.sh uninstall.sh build-dist.sh smoke.sh prefetch-srss.sh; do
    if [[ -f $SCRIPTS_DIR/$script ]]; then
        run_check "bash -n $script" bash -n "$SCRIPTS_DIR/$script"
    else
        skip_check "bash -n $script" "скрипта нет в $SCRIPTS_DIR"
    fi
done

# --- 2. packaging ------------------------------------------------------------
check_file "$PKG_DIR/v2rayn-core.service" "packaging/v2rayn-core.service"
check_file "$PKG_DIR/sudoers.d/90-v2rayn-liberty" "packaging/sudoers.d/90-v2rayn-liberty"
check_file "$PKG_DIR/README.md" "packaging/README.md"
check_file "$PKG_DIR/srs-manifest.json" "packaging/srs-manifest.json"
run_check "srs-manifest.json — валидный JSON" check_json "$PKG_DIR/srs-manifest.json"

# --- 2b. Офлайн-комплект SRS (G-07) -----------------------------------------
if [[ $MODE == dist ]]; then
    SRS_KIT="$DIST_ROOT/share/srss"
else
    SRS_KIT="$PKG_DIR/srss"
fi
check_srs_kit() {
    local manifest=$PKG_DIR/srs-manifest.json kit=$SRS_KIT file sha path count=0
    [[ -f $manifest ]] || { printf 'нет манифеста: %s\n' "$manifest"; return 1; }
    command -v jq >/dev/null || { printf 'нужен jq для сверки sha256\n'; return 2; }
    while IFS=$'\t' read -r file sha; do
        [[ -n $file ]] || continue
        path="$kit/$file"
        [[ -f $path ]] || { printf 'нет файла комплекта: %s\n' "$path"; return 1; }
        if [[ -n $sha && $(sha256sum "$path" | cut -d' ' -f1) != "$sha" ]]; then
            printf 'sha256 не совпал: %s\n' "$file"
            return 1
        fi
        [[ $(head -c 3 "$path") == SRS ]] || { printf 'не rule-set (нет магии SRS): %s\n' "$file"; return 1; }
        count=$((count + 1))
    done < <(jq -r '.files[] | [.file, (.sha256 // "")] | @tsv' "$manifest")
    ((count > 0)) || { printf 'манифест не объявляет файлов\n'; return 1; }
    printf '%s файлов, sha256 и SRS-формат OK\n' "$count"
}
run_check "SRS: комплект совпадает с манифестом (G-07)" check_srs_kit
run_check "SRS: prefetch-srss.sh --verify" "$SCRIPTS_DIR/prefetch-srss.sh" \
    --verify --quiet --dir "$SRS_KIT" --manifest "$PKG_DIR/srs-manifest.json"

# --- 3. Unit -----------------------------------------------------------------
UNIT="$PKG_DIR/v2rayn-core.service"
EXEC_COUNT=$(grep -c '^ExecStart=' "$UNIT" 2>/dev/null || true)
if [[ $EXEC_COUNT == 1 ]]; then
    record OK "unit: ровно один ExecStart (sing-box-only)" "$EXEC_COUNT"
else
    record FAIL "unit: ровно один ExecStart (sing-box-only)" "найдено: ${EXEC_COUNT:-0}"
fi
if grep -q '^ExecStart=/opt/v2rayn-liberty/bin/sing_box/sing-box ' "$UNIT" 2>/dev/null; then
    record OK "unit: ExecStart → /opt/v2rayn-liberty/bin/sing_box/sing-box" ""
else
    record FAIL "unit: ExecStart → /opt/v2rayn-liberty/bin/sing_box/sing-box" "не совпадает"
fi

if command -v systemd-analyze >/dev/null; then
    verify_unit_copy() {
        local tmp rc
        tmp=$(mktemp --suffix=.service)
        sed -e 's|^ExecStart=.*|ExecStart=/usr/bin/true|' \
            -e 's|^WorkingDirectory=.*|WorkingDirectory=/tmp|' "$UNIT" > "$tmp"
        systemd-analyze verify "$tmp"
        rc=$?
        rm -f "$tmp"
        return $rc
    }
    run_check "unit: systemd-analyze verify (копия с /usr/bin/true)" verify_unit_copy

    check_caps() {
        local tmp out
        tmp=$(mktemp --suffix=.service)
        sed -e 's|^ExecStart=.*|ExecStart=/usr/bin/true|' \
            -e 's|^WorkingDirectory=.*|WorkingDirectory=/tmp|' "$UNIT" > "$tmp"
        out=$(SYSTEMD_LOG_LEVEL=debug systemd-analyze verify "$tmp" 2>&1)
        rm -f "$tmp"
        grep -q 'AmbientCapabilities: cap_net_admin cap_net_raw' <<<"$out" \
            || { printf 'AmbientCapabilities не разобраны\n'; return 1; }
        grep -q 'CapabilityBoundingSet: cap_net_admin cap_net_raw' <<<"$out" \
            || { printf 'CapabilityBoundingSet не разобраны\n'; return 1; }
        grep -q 'Failed to parse capability' <<<"$out" \
            && { printf 'неизвестная capability\n'; return 1; }
        printf 'cap_net_admin cap_net_raw\n'
        return 0
    }
    run_check "unit: capability разобраны (NET_ADMIN+NET_RAW)" check_caps
else
    skip_check "unit: systemd-analyze verify" "systemd-analyze недоступен"
    skip_check "unit: capability разобраны" "systemd-analyze недоступен"
fi

# --- 4. sudoers --------------------------------------------------------------
SUDOERS="$PKG_DIR/sudoers.d/90-v2rayn-liberty"
if command -v visudo >/dev/null; then
    run_check "sudoers: visudo -cf" visudo -cf "$SUDOERS"
else
    skip_check "sudoers: visudo -cf" "visudo недоступен"
fi
NOPASSWD_COUNT=$(grep -c 'NOPASSWD' "$SUDOERS" 2>/dev/null || true)
if [[ $NOPASSWD_COUNT == 3 ]]; then
    record OK "sudoers: ровно три NOPASSWD-команды" "$NOPASSWD_COUNT"
else
    record FAIL "sudoers: ровно три NOPASSWD-команды" "найдено: ${NOPASSWD_COUNT:-0}"
fi
if grep -v '^[[:space:]]*#' "$SUDOERS" | grep -q '|'; then
    record FAIL "sudoers: без альтернации '|'" "найдена '|'"
else
    record OK "sudoers: без альтернации '|'" ""
fi
if grep -v '^[[:space:]]*#' "$SUDOERS" | grep -qE 'is-active|status'; then
    record FAIL "sudoers: без is-active/status" "найдено"
else
    record OK "sudoers: без is-active/status" ""
fi

# --- 5. CLI и тесты tools ----------------------------------------------------
if [[ -f $TOOLS_DIR/v2rayn-ctl ]]; then
    check_cli_help() {
        local out
        out=$(python3 "$TOOLS_DIR/v2rayn-ctl" --help 2>&1) || { printf '%s\n' "$out" | tail -n 2; return 1; }
        grep -q 'status' <<<"$out" || { printf 'в --help нет команды status\n'; return 1; }
        printf 'v2rayn-ctl --help OK\n'
    }
    run_check "CLI: v2rayn-ctl --help" check_cli_help
    if [[ -d $TOOLS_DIR/tests ]]; then
        check_unittest() {
            local out rc count
            out=$(cd "$TOOLS_DIR" && python3 -m unittest discover -s tests 2>&1)
            rc=$?
            if ((rc != 0)); then
                printf '%s\n' "$out" | tail -n 3
                return 1
            fi
            count=$(sed -nE 's/^Ran ([0-9]+) tests?.*/\1/p' <<<"$out" | tail -n 1)
            printf 'Ran %s tests — OK\n' "${count:-?}"
        }
        run_check "tools: python3 -m unittest" check_unittest
    else
        skip_check "tools: python3 -m unittest" "нет каталога tests"
    fi
else
    skip_check "CLI: v2rayn-ctl --help" "нет tools/v2rayn-ctl"
    skip_check "tools: python3 -m unittest" "нет tools/v2rayn-ctl"
fi

# --- 6. Дистрибутив ----------------------------------------------------------
if [[ $MODE == repo ]]; then
    TARBALL=$(find "$PROJECT_ROOT/dist" -maxdepth 1 -type f -name 'v2rayn-liberty-*-linux-x64.tar.gz' \
        -printf '%T@ %p\n' 2>/dev/null | sort -n | tail -n 1 | cut -d' ' -f2-)
    if [[ -n $TARBALL && -f $TARBALL ]]; then
        record OK "dist: архив существует" "$(basename "$TARBALL")"
        if [[ -f $PROJECT_ROOT/dist/SHA256SUMS ]]; then
            check_outer_sums() {
                local out
                out=$(cd "$PROJECT_ROOT" && sha256sum -c dist/SHA256SUMS 2>&1) || { printf '%s\n' "$out"; return 1; }
                printf '%s\n' "$out" | tail -n 1
            }
            run_check "dist: sha256sum -c dist/SHA256SUMS" check_outer_sums
        else
            record FAIL "dist: sha256sum -c dist/SHA256SUMS" "нет dist/SHA256SUMS"
        fi

        check_tar_contents() {
            local listing missing=0 entry
            listing=$(tar -tzf "$TARBALL" 2>/dev/null) || { printf 'архив не читается\n'; return 1; }
            for entry in \
                '/app/v2rayN' '/app/v2rayN.dll' \
                '/bin/sing_box/sing-box' \
                '/tools/v2rayn-ctl' '/tools/v2rayn_mcp/server.py' \
                '/packaging/v2rayn-core.service' '/packaging/sudoers.d/90-v2rayn-liberty' \
                '/packaging/core-manifest.json' \
                '/packaging/v2rayn-rollback.service' '/packaging/v2rayn-rollback.timer' \
                '/share/sample/custom_routing_liberty.json' '/share/srss/' \
                '/share/srss/geosite-category-ru.srs' '/share/srss/geosite-private.srs' \
                '/scripts/install.sh' '/scripts/uninstall.sh' '/scripts/smoke.sh' \
                '/scripts/prefetch-srss.sh' '/scripts/rollback.sh' \
                '/scripts/lib/v2rayn-validate.sh' \
                '/VERSION' '/SHA256SUMS'; do
                if ! grep -q -- "$entry\$" <<<"$listing"; then
                    printf 'нет в архиве: %s\n' "$entry"
                    missing=1
                fi
            done
            ((missing == 0)) || return 1
            printf 'состав архива OK (%s файлов)\n' "$(wc -l <<<"$listing")"
        }
        run_check "dist: состав архива" check_tar_contents

        check_extract() {
            local tmp root out ldd_out
            tmp=$(mktemp -d)
            if ! tar -xzf "$TARBALL" -C "$tmp" 2>/dev/null; then
                rm -rf "$tmp"; printf 'распаковка не удалась\n'; return 1
            fi
            root=$(find "$tmp" -mindepth 1 -maxdepth 1 -type d | head -n 1)
            if [[ -z $root || ! -f $root/SHA256SUMS ]]; then
                rm -rf "$tmp"; printf 'нет внутреннего SHA256SUMS\n'; return 1
            fi
            if ! out=$(cd "$root" && sha256sum -c SHA256SUMS 2>&1); then
                printf '%s\n' "$out" | grep -v ': OK$' | head -n 3
                rm -rf "$tmp"; return 1
            fi
            if ldd_out=$(ldd "$root/app/v2rayN" 2>&1) && grep -q 'not found' <<<"$ldd_out"; then
                printf 'apphost: %s\n' "$(grep 'not found' <<<"$ldd_out" | head -n 1)"
                rm -rf "$tmp"; return 1
            fi
            printf 'манифест: %s файлов, ldd без not found\n' "$(wc -l < "$root/SHA256SUMS")"
            rm -rf "$tmp"
        }
        run_check "dist: распаковка + внутренний SHA256SUMS + ldd" check_extract
    else
        skip_check "dist: архив существует" "нет dist/*.tar.gz (scripts/build-dist.sh)"
        skip_check "dist: sha256sum -c dist/SHA256SUMS" "нет архива"
        skip_check "dist: состав архива" "нет архива"
        skip_check "dist: распаковка + внутренний SHA256SUMS + ldd" "нет архива"
    fi
else
    skip_check "dist: архив существует" "режим распакованного дистрибутива"
    skip_check "dist: sha256sum -c dist/SHA256SUMS" "режим распакованного дистрибутива"
    skip_check "dist: состав архива" "режим распакованного дистрибутива"
    skip_check "dist: распаковка + внутренний SHA256SUMS + ldd" "режим распакованного дистрибутива"
fi

# --- 7. dry-run install/uninstall --------------------------------------------
# Проверяем только скрипты, которые меняют систему; build-dist/smoke в эти grep'ы не входят.
SAFETY_SCRIPTS=("$SCRIPTS_DIR/install.sh" "$SCRIPTS_DIR/uninstall.sh")
DIST_AVAILABLE=0
if [[ -n $DIST_ROOT ]]; then
    DIST_AVAILABLE=1
elif compgen -G "$PROJECT_ROOT/dist/stage/v2rayn-liberty-*" >/dev/null 2>&1; then
    DIST_AVAILABLE=1
fi

if [[ -f $SCRIPTS_DIR/install.sh ]] && ((DIST_AVAILABLE)); then
    check_install_dry_run() {
        local out
        out=$(bash "$SCRIPTS_DIR/install.sh" --dry-run 2>&1) || { printf '%s\n' "$out" | tail -n 2; return 1; }
        grep -q 'DRY-RUN' <<<"$out" || { printf 'нет строки DRY-RUN\n'; return 1; }
        grep -q 'dry-run' <<<"$out" || { printf 'нет плана действий\n'; return 1; }
        printf 'план напечатан, изменений нет\n'
    }
    run_check "install.sh --dry-run" check_install_dry_run
elif [[ -f $SCRIPTS_DIR/install.sh ]]; then
    skip_check "install.sh --dry-run" "нет собранного дистрибутива"
else
    skip_check "install.sh --dry-run" "нет install.sh"
fi
if [[ -f $SCRIPTS_DIR/uninstall.sh ]]; then
    check_uninstall_dry_run() {
        local out
        out=$(bash "$SCRIPTS_DIR/uninstall.sh" --dry-run 2>&1) || { printf '%s\n' "$out" | tail -n 2; return 1; }
        grep -q 'DRY-RUN' <<<"$out" || { printf 'нет строки DRY-RUN\n'; return 1; }
        printf 'план напечатан, изменений нет\n'
    }
    run_check "uninstall.sh --dry-run" check_uninstall_dry_run
else
    skip_check "uninstall.sh --dry-run" "нет uninstall.sh"
fi

# --- 8. Безопасность (статические проверки) ---------------------------------
check_no_legacy_path() {
    local hits
    hits=$(grep -n 'local/share/v2rayN' "${SAFETY_SCRIPTS[@]}" 2>/dev/null \
        | grep -v 'v2rayN-Liberty' \
        | grep -vE '^[^:]+:[0-9]+:[[:space:]]*#' || true)
    [[ -z $hits ]] || { printf '%s\n' "$hits"; return 1; }
    printf 'только v2rayN-Liberty\n'
}
run_check "безопасность: нет ~/.local/share/v2rayN (AUR)" check_no_legacy_path

check_no_foreign_units() {
    local hits
    hits=$(grep -nE '(rm|mv|cp|install|systemctl)[^#]*\b(hiddify|happ)' "${SAFETY_SCRIPTS[@]}" 2>/dev/null || true)
    [[ -z $hits ]] || { printf '%s\n' "$hits"; return 1; }
    printf 'Happ/Hiddify не затрагиваются\n'
}
run_check "безопасность: Happ/Hiddify не затрагиваются" check_no_foreign_units

check_no_firewall() {
    local hits
    hits=$(grep -nE '(^|[;&|][[:space:]]*)(iptables|nft|ip6tables)([[:space:]]|$)' "${SAFETY_SCRIPTS[@]}" 2>/dev/null \
        | grep -vE '^[^:]+:[0-9]+:[[:space:]]*#' || true)
    [[ -z $hits ]] || { printf '%s\n' "$hits"; return 1; }
    printf 'нет вызовов iptables/nft\n'
}
run_check "безопасность: нет управления firewall (iptables/nft)" check_no_firewall

check_no_service_start() {
    local hits
    hits=$(grep -nE 'systemctl[[:space:]]+(start|enable)' "${SAFETY_SCRIPTS[@]}" 2>/dev/null \
        | grep -vE '^[^:]+:[0-9]+:[[:space:]]*#' || true)
    [[ -z $hits ]] || { printf '%s\n' "$hits"; return 1; }
    printf 'install не запускает и не включает службу\n'
}
run_check "безопасность: нет systemctl start/enable" check_no_service_start

# --- 9. Установленное приложение (если есть) ---------------------------------
R_APP="$ROOT_PREFIX/opt/v2rayn-liberty"
R_UNIT="$ROOT_PREFIX/etc/systemd/system/v2rayn-core.service"
R_SUDOERS="$ROOT_PREFIX/etc/sudoers.d/90-v2rayn-liberty"
R_CLI="$ROOT_PREFIX/usr/local/bin/v2rayn-ctl"

if [[ -d $R_APP ]]; then
    check_file "$R_APP/app/v2rayN" "установлено: app/v2rayN"
    check_file "$R_APP/bin/sing_box/sing-box" "установлено: bin/sing_box/sing-box"
    check_file "$R_APP/tools/v2rayn-ctl" "установлено: tools/v2rayn-ctl"
    check_file "$R_APP/tools/v2rayn_mcp/server.py" "установлено: MCP server.py"
    check_file "$R_APP/share/sample/custom_routing_liberty.json" "установлено: share/sample (G-12)"
    if [[ -x $R_CLI ]]; then
        check_installed_cli() {
            local out
            out=$("$R_CLI" --help 2>&1) || { printf '%s\n' "$out" | tail -n 2; return 1; }
            grep -q 'status' <<<"$out" || { printf 'нет команды status\n'; return 1; }
            printf 'установленный v2rayn-ctl --help OK\n'
        }
        run_check "установлено: v2rayn-ctl --help" check_installed_cli
    else
        skip_check "установлено: v2rayn-ctl --help" "нет $R_CLI"
    fi
    if [[ -f $R_UNIT ]]; then
        record OK "установлено: unit на месте" "$R_UNIT"
    else
        record FAIL "установлено: unit на месте" "нет $R_UNIT"
    fi
    if [[ -f $R_SUDOERS ]]; then
        if ! command -v visudo >/dev/null; then
            skip_check "установлено: visudo -cf sudoers" "visudo недоступен"
        elif [[ ! -r $R_SUDOERS ]]; then
            # Штатный режим установленного sudoers — 0440 root:root: без root файл не
            # читается, и FAIL здесь означал бы «сломано» на каждой живой машине. Содержимое
            # проверяет root-инсталлятор (validate_sudoers_file + visudo -cf в install.sh).
            skip_check "установлено: visudo -cf sudoers" "0440 root:root — чтение требует root (root-проверка в install.sh/setup-privileged.sh)"
        else
            run_check "установлено: visudo -cf sudoers" visudo -cf "$R_SUDOERS"
        fi
    else
        record FAIL "установлено: sudoers на месте" "нет $R_SUDOERS"
    fi
else
    skip_check "установлено: файлы в /opt/v2rayn-liberty" "не установлено (W11)"
    skip_check "установлено: v2rayn-ctl --help" "не установлено (W11)"
    skip_check "установлено: unit на месте" "не установлено (W11)"
    skip_check "установлено: sudoers на месте" "не установлено (W11)"
fi

# --- Итог --------------------------------------------------------------------
printf '\n %-3s %-6s %-52s %s\n' "№" "статус" "проверка" "детали"
printf ' %s\n' "--------------------------------------------------------------------------------"
index=0
for row in "${ROWS[@]}"; do
    index=$((index + 1))
    IFS=$'\t' read -r status name detail <<<"$row"
    printf ' %-3s %-6s %-52s %s\n' "$index" "$status" "$name" "$detail"
done
printf '\nИтого: %s проверок — pass %s, fail %s, skip %s\n' \
    "$((PASS + FAIL + SKIP))" "$PASS" "$FAIL" "$SKIP"

if ((FAIL > 0)); then
    printf 'smoke: FAIL\n'
    exit 1
fi
printf 'smoke: PASS\n'
exit 0
