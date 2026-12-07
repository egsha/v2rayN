#!/usr/bin/env bash
# =============================================================================
# v2rayn-validate.sh — структурные проверки файлов, которые root ставит в /etc.
#
# Закрывает A-01 (critical) и A-05 (high) аудита W09: root-инсталлятор обязан
# проверять СОДЕРЖИМОЕ sudoers/unit, а не только `visudo -cf` (синтаксис) и число
# `ExecStart=`. Подключается из install.sh и uninstall.sh (оба лежат в scripts/,
# библиотека — scripts/lib/), ничего не меняет: только читает файлы.
#
# Смысл: подменённый пользователем `packaging/sudoers.d/*` с лишней строкой
#   egsha ALL=(ALL) NOPASSWD: ALL
# синтаксически валиден и раньше устанавливался от root с rc=0. Теперь правило
# сверяется построчно с эталоном (R-01: ровно три команды), а unit — с allowlist
# ключей и значений (ровно два capability, User=<TARGET_USER>, один ExecStart).
#
# Экспорт: V2RAYN_UNIT_KEYS — разрешённые ключи [Service] (A-01(2), A-18).
# =============================================================================

# shellcheck disable=SC2034
V2RAYN_UNIT_KEYS=(
    Type User Group WorkingDirectory ExecStart
    AmbientCapabilities CapabilityBoundingSet NoNewPrivileges
    Restart RestartSec LimitNOFILE
    ProtectSystem ProtectHome ProtectKernelTunables ProtectControlGroups
    PrivateTmp RestrictAddressFamilies SystemCallFilter ReadWritePaths UMask
)
# shellcheck disable=SC2034
V2RAYN_UNIT_KEYS_UNIT=(Description After Wants Requires Documentation)
# shellcheck disable=SC2034
V2RAYN_UNIT_KEYS_INSTALL=(WantedBy RequiredBy)

# v2_trim STRING → строка без ведущих/хвостовых пробелов
v2_trim() {
    local s=${1-}
    s=${s#"${s%%[![:space:]]*}"}
    s=${s%"${s##*[![:space:]]}"}
    printf '%s' "$s"
}

# v2_unit_section FILE → печатает пары "Section<TAB>Key=Value" (без комментариев).
v2_unit_section() {
    local file=$1 line section=""
    while IFS= read -r line || [[ -n $line ]]; do
        line=$(v2_trim "$line")
        [[ -z $line || ${line:0:1} == '#' || ${line:0:1} == ';' ]] && continue
        if [[ $line == '['*']' ]]; then
            section=${line#\[}
            section=${section%\]}
            continue
        fi
        printf '%s\t%s\n' "$section" "$line"
    done <"$file"
}

# validate_sudoers_file FILE USER
#   Эталон R-01 — ровно три строки (порядок фиксирован), без `|`, без wildcard,
#   без ALL в командном поле. Комментарии и пустые строки допустимы, но директивы
#   включения — нет (A-01: sudoers(5) исполняет `#include`/`#includedir`).
validate_sudoers_file() {
    local file=$1 user=$2 line i
    local -a rules=() expected=()
    if [[ ! -f $file ]]; then
        printf 'sudoers: нет файла %s\n' "$file" >&2
        return 1
    fi
    while IFS= read -r line || [[ -n $line ]]; do
        line=$(v2_trim "$line")
        # A-01 (critical, W10-F): `#` — комментарий ТОЛЬКО если это не директива
        # включения. sudoers(5) (visudo 1.9.17): «#include и #includedir also
        # accepted» для совместимости с <1.9.1, а «pound sign (#) is used to
        # indicate a comment unless it is part of a #include directive». Файл с
        # `#include /tmp/evil` синтаксически валиден, проходит visudo -cf и раньше
        # ставился от root с rc=0: сверка с эталоном R-01 видела 3 правила, а sudo
        # при каждом вызове читал пользовательский include (root-эскалация).
        # `@include`/`@includedir` — штатный синтаксис 1.9.1+, запрещён так же.
        if [[ $line =~ ^#[[:space:]]*(include|includedir)([[:space:]]|$) ]] \
            || [[ $line =~ ^@(include|includedir)([[:space:]]|$) ]]; then
            printf 'sudoers: директивы include запрещены (A-01): %s\n' "$line" >&2
            return 1
        fi
        [[ -z $line || ${line:0:1} == '#' ]] && continue
        rules+=("$line")
    done <"$file"
    for verb in start stop restart; do
        expected+=("$user ALL=(root) NOPASSWD: /usr/bin/systemctl $verb v2rayn-core.service")
    done
    if ((${#rules[@]} != 3)); then
        printf 'sudoers: ожидалось ровно 3 правила (R-01), найдено %s:\n' "${#rules[@]}" >&2
        printf '  %s\n' "${rules[@]}" >&2
        return 1
    fi
    for i in 0 1 2; do
        if [[ ${rules[$i]} != "${expected[$i]}" ]]; then
            printf 'sudoers: правило %s не совпадает с эталоном:\n  файл:   %s\n  эталон: %s\n' \
                "$((i + 1))" "${rules[$i]}" "${expected[$i]}" >&2
            return 1
        fi
    done
    return 0
}

# validate_unit_file FILE USER GROUP APP_DIR [USER_HOME] [ALLOW_LEGACY_HOME]
#   Allowlist ключей + точные значения критичных: ровно один ExecStart на
#   $APP_DIR/bin/sing_box/sing-box, User/Group — целевой пользователь (НЕ root),
#   NoNewPrivileges=yes, ровно две capabilities. Любой незнакомый ключ
#   (ExecStartPre/EnvironmentFile/DynamicUser/...) отвергается: unit ставит root.
#
#   W12-F (226/NAMESPACE): пути данных — ТОЛЬКО абсолютные. `%h`/`%u` в system-юните
#   разворачиваются в home/имя МЕНЕДЖЕРА (root), а не `User=` (systemd.unit(5);
#   systemd#12389): установленный unit получал /root/.local/share/..., падал на
#   mount namespacing до запуска sing-box (status=226/NAMESPACE) и не мог прочитать
#   config.json приложения. Поэтому `%h`/`%u` отвергаются где угодно в [Service], а
#   ExecStart/WorkingDirectory/ReadWritePaths сверяются с home целевого пользователя
#   (getent; 5-й аргумент — если home уже вычислен вызывающим).
#
#   ALLOW_LEGACY_HOME=1 — ТОЛЬКО для восстановления бэкапа (uninstall.sh): бэкап может
#   содержать unit до-W12-F с `%h`. Такой файл возвращается в /etc как «состояние ДО
#   установки» (иначе откат невозможен), при этом структурные проверки безопасности
#   (allowlist, User≠root, capabilities, один ExecStart на $APP_DIR/sing-box) остаются,
#   а сверка путей пропускается. Новые установки из дистрибутива его по-прежнему не примут.
validate_unit_file() {
    local file=$1 user=$2 group=$3 app_dir=$4
    local user_home=${5-}
    local allow_legacy=${6:-0}
    local line section kv key value allowed
    local n_exec=0 n_user=0 n_group=0 n_nnp=0 n_ambient=0 n_bounding=0 n_type=0
    local -A seen=()

    if [[ ! -f $file ]]; then
        printf 'unit: нет файла %s\n' "$file" >&2
        return 1
    fi
    [[ $user != root ]] || { printf 'unit: TARGET_USER не может быть root\n' >&2; return 1; }
    if [[ -z $user_home ]]; then
        user_home=$(getent passwd "$user" 2>/dev/null | cut -d: -f6 || true)
    fi
    if [[ -z $user_home ]]; then
        printf 'unit: не удалось определить домашний каталог пользователя %s (getent)\n' "$user" >&2
        return 1
    fi

    local data_root="$user_home/.local/share/v2rayN-Liberty"

    while IFS=$'\t' read -r section kv; do
        [[ -n $kv ]] || continue
        if [[ $kv != *=* ]]; then
            printf 'unit: строка не в формате Key=Value: %s\n' "$kv" >&2
            return 1
        fi
        key=$(v2_trim "${kv%%=*}")
        value=$(v2_trim "${kv#*=}")
        case $section in
            Unit)    allowed=" ${V2RAYN_UNIT_KEYS_UNIT[*]} " ;;
            Install) allowed=" ${V2RAYN_UNIT_KEYS_INSTALL[*]} " ;;
            Service) allowed=" ${V2RAYN_UNIT_KEYS[*]} " ;;
            *)
                printf 'unit: ключ %s вне известных секций (секция: %s)\n' "$key" "${section:-нет}" >&2
                return 1
                ;;
        esac
        case $allowed in
            *" $key "*) ;;
            *)
                printf 'unit: недопустимый ключ %s в [%s] — вне allowlist (A-01)\n' "$key" "$section" >&2
                return 1
                ;;
        esac
        [[ $section == Service ]] || continue
        # W12-F: `%h`/`%u` в system-юните — home/имя менеджера (root), а не User=.
        # Такой unit установился бы синтаксически валидным и умер на 226/NAMESPACE.
        # ALLOW_LEGACY_HOME=1 — только путь восстановления бэкапа (см. заголовок).
        if [[ $allow_legacy != 1 ]] && [[ $value == *'%h'* || $value == *'%u'* ]]; then
            printf 'unit: %s=%s содержит %%h/%%u — в system-юните это home/имя менеджера (root), а не %s (systemd.unit(5); systemd#12389): служба падает 226/NAMESPACE. Нужен абсолютный путь %s\n' \
                "$key" "$value" "$user" "$user_home" >&2
            return 1
        fi
        seen["$key"]=$((${seen[$key]:-0} + 1))
        case $key in
            Type)
                n_type=$((n_type + 1))
                [[ $value == simple ]] || { printf 'unit: Type=%s, ожидалось simple\n' "$value" >&2; return 1; }
                ;;
            User)
                n_user=$((n_user + 1))
                [[ $value != root ]] || { printf 'unit: User=root запрещён (A-03): служба TUN работает под %s\n' "$user" >&2; return 1; }
                [[ $value == "$user" ]] || { printf 'unit: User=%s, ожидалось %s\n' "$value" "$user" >&2; return 1; }
                ;;
            Group)
                n_group=$((n_group + 1))
                [[ $value == "$group" ]] || { printf 'unit: Group=%s, ожидалось %s\n' "$value" "$group" >&2; return 1; }
                ;;
            NoNewPrivileges)
                n_nnp=$((n_nnp + 1))
                [[ $value == yes ]] || { printf 'unit: NoNewPrivileges=%s, ожидалось yes\n' "$value" >&2; return 1; }
                ;;
            AmbientCapabilities)
                n_ambient=$((n_ambient + 1))
                [[ $value == 'CAP_NET_ADMIN CAP_NET_RAW' ]] \
                    || { printf 'unit: AmbientCapabilities="%s", ожидалось ровно "CAP_NET_ADMIN CAP_NET_RAW"\n' "$value" >&2; return 1; }
                ;;
            CapabilityBoundingSet)
                n_bounding=$((n_bounding + 1))
                [[ $value == 'CAP_NET_ADMIN CAP_NET_RAW' ]] \
                    || { printf 'unit: CapabilityBoundingSet="%s", ожидалось ровно "CAP_NET_ADMIN CAP_NET_RAW"\n' "$value" >&2; return 1; }
                ;;
            ExecStart)
                n_exec=$((n_exec + 1))
                [[ $value == "$app_dir/bin/sing_box/sing-box "* ]] \
                    || { printf 'unit: ExecStart=%s — не %s/bin/sing_box/sing-box (R-02)\n' "$value" "$app_dir" >&2; return 1; }
                if [[ $allow_legacy == 1 ]]; then
                    # Бэкап до-W12-F: допускаем историческую форму с `%h` (восстановление
                    # состояния ДО установки), но бинарник всё равно только из $APP_DIR.
                    [[ " $value " == *" -c $data_root/binConfigs/config.json "* \
                       || " $value " == *" -c %h/.local/share/v2rayN-Liberty/binConfigs/config.json "* ]] \
                        || { printf 'unit: ExecStart не читает config.json приложения (%s/binConfigs/config.json): %s\n' "$data_root" "$value" >&2; return 1; }
                else
                    # W12-F: конфиг — ровно $data_root/binConfigs/config.json (абсолютный путь).
                    [[ " $value " == *" -c $data_root/binConfigs/config.json "* ]] \
                        || { printf 'unit: ExecStart не читает config.json приложения (%s/binConfigs/config.json): %s\n' "$data_root" "$value" >&2; return 1; }
                fi
                ;;
            WorkingDirectory)
                if [[ $allow_legacy != 1 ]]; then
                    [[ $value == "-$data_root/binConfigs" ]] \
                        || { printf 'unit: WorkingDirectory=%s — ожидалось -%s/binConfigs\n' "$value" "$data_root" >&2; return 1; }
                fi
                ;;
            ReadWritePaths)
                # A-07-style `-`: пока каталога данных нет (чистая установка без seeding,
                # первый запуск приложения ещё не был), systemd игнорирует путь вместо
                # 226/NAMESPACE (systemd.exec).
                if [[ $allow_legacy != 1 ]]; then
                    [[ $value == "-$data_root" ]] \
                        || { printf 'unit: ReadWritePaths=%s — ожидалось -%s (A-18)\n' "$value" "$data_root" >&2; return 1; }
                fi
                ;;
        esac
        if ((${seen[$key]} > 1)); then
            printf 'unit: ключ %s задан дважды — неоднозначный unit\n' "$key" >&2
            return 1
        fi
    done < <(v2_unit_section "$file")

    ((n_exec == 1)) || { printf 'unit: ровно один ExecStart (R-02), найдено %s\n' "$n_exec" >&2; return 1; }
    ((n_user == 1)) || { printf 'unit: ровно один User=, найдено %s\n' "$n_user" >&2; return 1; }
    ((n_group == 1)) || { printf 'unit: ровно один Group=, найдено %s\n' "$n_group" >&2; return 1; }
    ((n_nnp == 1)) || { printf 'unit: ровно один NoNewPrivileges=yes, найдено %s\n' "$n_nnp" >&2; return 1; }
    ((n_ambient == 1)) || { printf 'unit: ровно один AmbientCapabilities=, найдено %s\n' "$n_ambient" >&2; return 1; }
    ((n_bounding == 1)) || { printf 'unit: ровно один CapabilityBoundingSet=, найдено %s\n' "$n_bounding" >&2; return 1; }
    ((n_type == 1)) || { printf 'unit: ровно один Type=simple, найдено %s\n' "$n_type" >&2; return 1; }
    return 0
}

# srs_name_ok NAME → имя файла rule-set'а из install-state.json безопасно для rm -f
srs_name_ok() {
    [[ ${1-} =~ ^[A-Za-z0-9._-]+\.srs$ ]]
}
