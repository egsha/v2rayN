#!/usr/bin/env bash
# =============================================================================
# srs-offline-test.sh — доказательство офлайн-пути Liberty-«Auto» (G-07, W08-F).
#
# Проверяет, что с локальным комплектом SRS генератор sing-box-конфига не делает
# ни одного сетевого запроса и выдаёт только local-rule_set'ы, а сгенерированный
# конфиг принимается ядром sing-box (то есть .srs читаются офлайн).
#
# Сеть блокируется по-настоящему: LD_PRELOAD-заглушка scripts/tests/net-block.c
# валит connect() к не-loopback адресам и getaddrinfo() для любых имён, кроме
# localhost. Ничего не устанавливается, /etc и /opt не трогаются, TUN не
# поднимается: только dotnet test в temp-каталоге + sing-box check.
#
# Запуск: scripts/tests/srs-offline-test.sh [--core PATH]
# Возврат: 0 — все проверки прошли, 1 — есть FAIL, 2 — нет окружения (нет dotnet).
# =============================================================================
set -uo pipefail

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
SCRIPTS_DIR=$(cd -- "$HERE/.." && pwd)
REPO=$(cd -- "$SCRIPTS_DIR/.." && pwd)
PROJECT=$(cd -- "$REPO/.." && pwd)
TESTS_PROJ="$REPO/v2rayN/ServiceLib.Tests/ServiceLib.Tests.csproj"

CORE=""
while (($#)); do
    case $1 in
        --core) CORE=${2:?--core требует путь}; shift 2 ;;
        -h|--help) sed -n '2,17p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) printf 'неизвестный аргумент: %s\n' "$1" >&2; exit 2 ;;
    esac
done

if [[ -z $CORE ]]; then
    for candidate in "$PROJECT/dist/stage"/v2rayn-liberty-*/bin/sing_box/sing-box \
                     /opt/v2rayn-liberty/bin/sing_box/sing-box; do
        [[ -x $candidate ]] && { CORE=$candidate; break; }
    done
fi

PASS=0
FAIL=0
SKIP=0
ROWS=()
record() {
    local status=$1 name=$2 detail=${3:-}
    ROWS+=("$status"$'\t'"$name"$'\t'"$detail")
    case $status in
        OK) PASS=$((PASS + 1)) ;;
        FAIL) FAIL=$((FAIL + 1)) ;;
        SKIP) SKIP=$((SKIP + 1)) ;;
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

command -v dotnet >/dev/null || {
    printf 'нет dotnet: проверка офлайн-пути невозможна (соберите тесты на машине с SDK)\n' >&2
    exit 2
}
[[ -n $CORE && -x $CORE ]] || {
    printf 'нет ядра sing-box (соберите dist или укажите --core PATH)\n' >&2
    exit 2
}

printf '=== G-07: офлайн-комплект SRS ===\n'
printf 'ядро:   %s (%s)\n' "$CORE" "$("$CORE" version 2>/dev/null | head -n 1)"
printf 'тесты:  %s\n\n' "${TESTS_PROJ#"$REPO"/}"

# --- 1. bash -n на изменённых скриптах --------------------------------------
check "1. bash -n: scripts/install.sh" bash -n "$SCRIPTS_DIR/install.sh"
check "2. bash -n: scripts/uninstall.sh" bash -n "$SCRIPTS_DIR/uninstall.sh"
check "3. bash -n: scripts/prefetch-srss.sh" bash -n "$SCRIPTS_DIR/prefetch-srss.sh"
check "4. bash -n: scripts/build-dist.sh" bash -n "$SCRIPTS_DIR/build-dist.sh"
check "5. bash -n: scripts/smoke.sh" bash -n "$SCRIPTS_DIR/smoke.sh"
check "6. bash -n: этот тест" bash -n "${BASH_SOURCE[0]}"
check "6a. bash -n: scripts/rollback.sh" bash -n "$SCRIPTS_DIR/rollback.sh"
check "6b. bash -n: scripts/lib/v2rayn-validate.sh" bash -n "$SCRIPTS_DIR/lib/v2rayn-validate.sh"

# --- 2. Комплект целостен по манифесту (офлайн) -----------------------------
check "7. prefetch-srss.sh --verify (сверка с манифестом, без сети)" \
    "$SCRIPTS_DIR/prefetch-srss.sh" --verify --quiet

WORK=$(mktemp -d)
cleanup() { rm -rf "$WORK"; }
trap cleanup EXIT

# --- 3. LD_PRELOAD-заглушка «сети нет» --------------------------------------
SHIM="$WORK/net-block.so"
SHIM_READY=0
if command -v gcc >/dev/null; then
    if gcc -shared -fPIC -O2 -o "$SHIM" "$HERE/net-block.c" -ldl 2>"$WORK/gcc.log"; then
        SHIM_READY=1
        record OK "8. собрана заглушка «сети нет» (LD_PRELOAD)" "$SHIM"
    else
        record FAIL "8. сборка net-block.c" "$(tail -n 1 "$WORK/gcc.log")"
    fi
else
    record SKIP "8. сборка net-block.c" "gcc не найден"
fi

# Проверяем, что заглушка действительно блокирует сеть: запрос к публичному
# адресу обязан провалиться, иначе весь тест ниже ничего не доказывает.
if ((SHIM_READY)); then
    if LD_PRELOAD="$SHIM" "$CORE" version >/dev/null 2>&1; then
        record OK "9. ядро работает под заглушкой" "локальные вызовы не блокируются"
    else
        record FAIL "9. ядро под заглушкой" "sing-box version упал — заглушка слишком строгая"
    fi
    probe="$WORK/net-probe"
    if LD_PRELOAD="$SHIM" timeout 10 curl -sS --max-time 5 -o /dev/null \
            "https://raw.githubusercontent.com/2dust/sing-box-rules/rule-set-geosite/geosite-vk.srs" 2>"$probe"; then
        record FAIL "10. заглушка блокирует сеть" "curl всё-таки скачал файл"
    else
        record OK "10. заглушка блокирует сеть" "$(tail -n 1 "$probe")"
    fi
fi

# --- 4. Генерация конфига без сети -----------------------------------------
DATA_HOME="$WORK/data"
CONFIG_LOCAL="$WORK/config-local.json"
CONFIG_REMOTE="$WORK/config-remote.json"
TEST_ENV=(
    V2RAYN_SRS_TEST_DATA_HOME="$DATA_HOME"
    V2RAYN_SRS_CONFIG_OUT="$CONFIG_LOCAL"
    V2RAYN_SRS_EMPTY_CONFIG_OUT="$CONFIG_REMOTE"
    https_proxy=http://127.0.0.1:9
    http_proxy=http://127.0.0.1:9
    ALL_PROXY=http://127.0.0.1:9
)
if ((SHIM_READY)); then
    TEST_ENV+=(LD_PRELOAD="$SHIM")
fi

# A-06 (аудит W09): global.json с test.runner=Microsoft.Testing.Platform лежит в
# $REPO, поэтому `dotnet test` обязан запускаться ИЗ $REPO. Из корня проекта команда
# уходила в VSTest и падала на `--project` (было 20/25 вместо 33/33).
test_out=$(cd "$REPO" && env "${TEST_ENV[@]}" timeout 600 dotnet test --project "$TESTS_PROJ" \
    -c Release --no-build --treenode-filter "/*/*/LibertySrsOfflineTests/*" 2>&1)
test_rc=$?
if ((test_rc == 0)); then
    record OK "11. LibertySrsOfflineTests под заглушкой (3 теста)" "$(printf '%s\n' "$test_out" | grep -m1 'total:')"
else
    record FAIL "11. LibertySrsOfflineTests под заглушкой" "$(printf '%s\n' "$test_out" | tail -n 3 | tr '\n' ' ')"
fi
check "12. сгенерирован конфиг с локальными SRS" test -s "$CONFIG_LOCAL"
check "13. сгенерирован контрольный конфиг без SRS" test -s "$CONFIG_REMOTE"

# --- 5. Что именно попало в конфиг -----------------------------------------
if [[ -s $CONFIG_LOCAL ]]; then
    local_types=$(jq -r '.route.rule_set[] | .type' "$CONFIG_LOCAL" | sort -u | tr '\n' ' ')
    check "14. все rule_set в конфиге — local" test "$local_types" = "local "
    remote_count=$(jq -r '[.route.rule_set[] | select(.type == "remote")] | length' "$CONFIG_LOCAL")
    check "15. remote-rule_set'ов нет (нет догрузки через proxy)" test "$remote_count" = "0"
    srs_clients=$(jq -r '[.http_clients[]? | select(.tag == "srs-download-http-client")] | length' "$CONFIG_LOCAL")
    check "16. http-клиент srs-download-http-client не создан" test "$srs_clients" = "0"
    paths_ok=$(jq -r '[.route.rule_set[] | select(.type == "local") | .path]
                       | map(select(startswith("'"$DATA_HOME"'/bin/srss/"))) | length' "$CONFIG_LOCAL")
    total_sets=$(jq -r '.route.rule_set | length' "$CONFIG_LOCAL")
    check "17. пути rule_set ведут в <данные>/bin/srss" test "$paths_ok" = "$total_sets"
    # Каждый файл из манифеста должен быть в конфиге именно как local.
    declared=$(jq -r '.files[].tag' "$REPO/packaging/srs-manifest.json" | sort | tr '\n' ' ')
    in_config=$(jq -r '.route.rule_set[] | select(.type == "local") | .tag' "$CONFIG_LOCAL" | sort | tr '\n' ' ')
    check "18. состав rule_set = состав манифеста" test "$in_config" = "$declared"
fi

if [[ -s $CONFIG_REMOTE ]]; then
    remote_only=$(jq -r 'all(.route.rule_set[]; .type == "remote")' "$CONFIG_REMOTE")
    check "19. контроль: без bin/srss все наборы remote (дефект G-07 воспроизводится)" \
        test "$remote_only" = "true"
    detour=$(jq -r '.http_clients[] | select(.tag == "srs-download-http-client") | .detour' "$CONFIG_REMOTE")
    check "20. контроль: догрузка remote-SRS идёт через proxy" test "$detour" = "proxy"
fi

# --- 6. Ядро принимает конфиг с локальными SRS (офлайн) ---------------------
if ((SHIM_READY)); then
    check "21. sing-box check конфига с локальными SRS (сеть заблокирована)" \
        env LD_PRELOAD="$SHIM" "$CORE" check -c "$CONFIG_LOCAL"
else
    check "21. sing-box check конфига с локальными SRS" "$CORE" check -c "$CONFIG_LOCAL"
fi
check "22. sing-box check контрольного конфига (сеть не нужна и тут)" \
    "$CORE" check -c "$CONFIG_REMOTE"

# check обязан РЕАЛЬНО читать .srs, иначе проверка 21 ничего не значит:
# подменяем файл на мусор и ждём провал.
if [[ -s $CONFIG_LOCAL && -d $DATA_HOME/bin/srss ]]; then
    victim="$DATA_HOME/bin/srss/geosite-vk.srs"
    cp "$victim" "$WORK/vk.bak"
    printf 'SRS\x01broken' > "$victim"
    if "$CORE" check -c "$CONFIG_LOCAL" 2>"$WORK/broken.log"; then
        record FAIL "23. sing-box check читает .srs" "битый rule-set не вызвал ошибку"
    else
        record OK "23. sing-box check читает .srs" "$(head -n 1 "$WORK/broken.log")"
    fi
    cp "$WORK/vk.bak" "$victim"
fi

# --- 7. Формат каждого файла читается ядром (decompile) --------------------
while IFS= read -r srs; do
    name=$(basename "$srs")
    check "24. sing-box rule-set decompile: $name" \
        "$CORE" rule-set decompile -o "$WORK/$name.json" "$srs"
done < <(find "$REPO/packaging/srss" -maxdepth 1 -type f -name '*.srs' | LC_ALL=C sort)

# --- 8. Содержимое: правила действительно про РФ/локальные домены ----------
check "25. geosite-category-ru матчит yandex.ru" \
    bash -c "\"$CORE\" rule-set match -f binary \"$REPO/packaging/srss/geosite-category-ru.srs\" yandex.ru 2>&1 | grep -q 'match rules'"
check "26. geosite-category-ru НЕ матчит google.com" \
    bash -c "! \"$CORE\" rule-set match -f binary \"$REPO/packaging/srss/geosite-category-ru.srs\" google.com 2>&1 | grep -q 'match rules'"
check "27. geosite-private матчит router.local" \
    bash -c "\"$CORE\" rule-set match -f binary \"$REPO/packaging/srss/geosite-private.srs\" router.local 2>&1 | grep -q 'match rules'"
check "28. geosite-vk матчит vk.com" \
    bash -c "\"$CORE\" rule-set match -f binary \"$REPO/packaging/srss/geosite-vk.srs\" vk.com 2>&1 | grep -q 'match rules'"

# =============================================================================
printf '\n %-3s %-6s %s\n' "№" "статус" "проверка"
printf ' %s\n' "------------------------------------------------------------"
index=0
for row in "${ROWS[@]}"; do
    index=$((index + 1))
    IFS=$'\t' read -r status name detail <<<"$row"
    printf ' %-3s %-6s %s%s\n' "$index" "$status" "$name" "${detail:+ — $detail}"
done
printf '\nИтого: %s проверок — pass %s, fail %s, skip %s\n' \
    "$((PASS + FAIL + SKIP))" "$PASS" "$FAIL" "$SKIP"
((FAIL == 0)) || exit 1
printf 'srs-offline: PASS\n'
