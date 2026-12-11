namespace ServiceLib.Manager;

/// <summary>
///     Bypass (W16): «весь VPN-трафик выключен» — одно действие, при котором ядро остановлено,
///     TUN снят, а трафик идёт напрямую. Это <b>не</b> kill-switch: прямой маршрут был и остаётся
///     штатным fallback (S3), bypass лишь выключает туннель по команде.
///     <para>
///         Состояние — единственный источник истины о намерении пользователя:
///         <c>~/.local/state/v2rayN-Liberty/bypass.json</c> (каталог 0700, файл 0600, запись атомарная).
///         Схема — <c>v2rayn-liberty/bypass/1</c> (docs/W16-CONTRACT.md §3).
///     </para>
///     <para>
///         Пока bypass включён, <b>никакой</b> путь не должен поднимать ядро/TUN (§2.8, §6):
///         <see cref="IsSuppressingCore" /> читают <c>MainWindowViewModel.Reload</c>,
///         <c>ControlEndpointManager.ReloadAsync</c> и <c>WatchdogManager</c>. Единственная
///         операция, которая снимает подавление, — <see cref="DisableAsync" /> (transition-флаг
///         <see cref="IsCoreStartAllowed" />).
///     </para>
/// </summary>
public sealed class BypassManager
{
    public const string FileName = "bypass.json";
    public const string Schema = "v2rayn-liberty/bypass/1";

    /// <summary>Публичный адрес проверки «есть ли интернет» (тот же, что у health-check R5).</summary>
    public const string ProbeUrl = "https://api.ipify.org";

    private const string Tag = "Bypass";
    private static readonly Lazy<BypassManager> _instance = new(() => new());
    private static BypassManager? _overrideForTests;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IBypassRuntime _runtime;

    private BypassState _state = BypassState.Disabled;
    private volatile bool _disableInProgress;

    public BypassManager()
        : this(BypassRuntime.Default)
    {
    }

    /// <summary>Тестовый конструктор: подменяет системные вызовы (systemd/curl/ip) фейком.</summary>
    internal BypassManager(IBypassRuntime runtime, string? stateDirectory = null)
    {
        _runtime = runtime;
        StateDirectory = stateDirectory ?? LibertyState.ResolveDirectory();
        _state = ReadState();
    }

    public static BypassManager Instance => _overrideForTests ?? _instance.Value;

    /// <summary>
    ///     Тестовый шов (как <c>ClashApiEndpoint.ResetForTests</c>): подменить singleton фейковым
    ///     окружением, чтобы endpoint/watchdog проверялись без systemd и без живой сети.
    /// </summary>
    internal static void OverrideForTests(BypassManager? manager) => _overrideForTests = manager;

    /// <summary>Каталог состояния (тесты подставляют свой).</summary>
    public string StateDirectory { get; }

    public string FilePath => Path.Combine(StateDirectory, FileName);

    /// <summary>Файл применения конфига — тот же путь, что у UI/CLI: <c>MainWindowViewModel.Reload</c>.</summary>
    public Func<Task>? ReloadHandler
    {
        get => _runtime.ReloadHandler;
        set => _runtime.ReloadHandler = value;
    }

    /// <summary>Bypass включён (по файлу состояния; обновляется операциями и <see cref="Refresh" />).</summary>
    public bool Enabled => _state.Enabled;

    /// <summary>Идёт <c>bypass off</c>: применение разрешено, подавление временно снято (§6).</summary>
    public bool IsCoreStartAllowed => _disableInProgress;

    /// <summary>Нужно ли подавлять подъём ядра прямо сейчас.</summary>
    public bool IsSuppressingCore => _state.Enabled && !_disableInProgress;

    /// <summary>Перечитать состояние с диска (старт приложения, внешние правки).</summary>
    public void Refresh()
    {
        var state = ReadState();
        _state = state;
    }

    #region state file

    /// <summary>Прочитать состояние; отсутствие/порча файла трактуются как «bypass выключен».</summary>
    public BypassState ReadState()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return BypassState.Disabled;
            }

            var text = File.ReadAllText(FilePath);
            if (JsonNode.Parse(text) is not JsonObject obj)
            {
                Logging.SaveLog($"{Tag}: {FilePath} не JSON-объект — считаю bypass выключенным");
                return BypassState.Disabled;
            }

            return new BypassState(
                Enabled: obj["enabled"]?.GetValue<bool>() == true,
                Since: ParseTimestamp(obj["since"]?.GetValue<string>()),
                UpdatedAt: ParseTimestamp(obj["updated_at"]?.GetValue<string>()) ?? DateTimeOffset.MinValue,
                Source: obj["source"]?.GetValue<string>() ?? "app",
                Reason: obj["reason"]?.GetValue<string>() ?? "user",
                AppPid: obj["app_pid"]?.GetValue<int>());
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: не удалось прочитать {FilePath}", ex);
            return BypassState.Disabled;
        }
    }

    private void WriteState(BypassState state)
    {
        var directory = StateDirectory;
        Directory.CreateDirectory(directory);
        TrySetDirectoryMode(directory);

        var obj = new JsonObject
        {
            ["schema"] = Schema,
            ["enabled"] = state.Enabled,
            ["since"] = state.Since?.ToString("O"),
            ["updated_at"] = state.UpdatedAt.ToString("O"),
            ["source"] = state.Source,
            ["reason"] = state.Reason,
            ["app_pid"] = state.AppPid,
        };

        var temp = $"{FilePath}.tmp-{Guid.NewGuid():N}";
        File.WriteAllText(temp, obj.ToJsonString(), new UTF8Encoding(false));
        TrySetFileMode(temp);
        File.Move(temp, FilePath, true);
        TrySetFileMode(FilePath);
        _state = state;
    }

    private static DateTimeOffset? ParseTimestamp(string? value)
        => DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;

    private static void TrySetFileMode(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: chmod {path}", ex);
        }
    }

    private static void TrySetDirectoryMode(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: chmod каталога {path}", ex);
        }
    }

    #endregion state file

    #region operations

    /// <summary>
    ///     Запись состояния bypass (для деградированного режима CLI и тестов): пишет файл
    ///     атомарно, без сети. Возвращает записанное состояние.
    /// </summary>
    internal BypassState PersistState(bool enabled, string source, string reason, DateTimeOffset? since = null)
    {
        var now = DateTimeOffset.Now;
        var state = new BypassState(
            Enabled: enabled,
            Since: enabled ? since ?? now : null,
            UpdatedAt: now,
            Source: source,
            Reason: reason,
            AppPid: Environment.ProcessId);
        WriteState(state);
        return state;
    }

    /// <summary>
    ///     <c>bypass status</c>: состояние без изменений. <paramref name="probeDirect" /> добавляет
    ///     один внешний запрос (прямой, без туннеля) — как в §4.3 контракта.
    /// </summary>
    public async Task<JsonObject> StatusAsync(bool probeDirect, CancellationToken ct = default)
    {
        Refresh();
        return await BuildStatusAsync(probeDirect, ct);
    }

    /// <summary>
    ///     <c>bypass on</c> (§4.1): preflight → остановить ядро и службу → проверить прямой путь →
    ///     записать состояние. Идемпотентно: при уже включённом bypass ядро не трогается.
    /// </summary>
    public async Task<BypassOperation> EnableAsync(string reason = "user", CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            Refresh();
            if (_state.Enabled)
            {
                return await RecheckWhileEnabledAsync(stopwatch, ct);
            }

            // §2.9: флаг — ДО остановки ядра, и только после того как текущий тик watchdog завершён.
            await _runtime.WaitForWatchdogIdleAsync(TimeSpan.FromSeconds(20), ct);

            var iface = await _runtime.DetectPhysicalInterfaceAsync(ct);
            var directBefore = await _runtime.ProbeDirectAsync(iface, ct);
            var tunBefore = await _runtime.TunPresentAsync(ct);
            var serviceBefore = await _runtime.ServiceActiveAsync(ct);
            var tunnelBefore = tunBefore ? await _runtime.ProbeTunnelAsync(ct) : BypassProbe.Skipped;

            if (!directBefore.Ok)
            {
                // Прямой путь не работает — bypass не поможет (S1): ничего не меняем.
                Logging.SaveLog($"{Tag}: bypass on отклонён — прямой маршрут не работает ({directBefore.Error})");
                return BypassOperation.Fail(EBypassOutcome.DirectFailed,
                    "Wi-Fi/прямой маршрут не работает — bypass не поможет, проверьте сеть",
                    new JsonObject
                    {
                        ["mode"] = _runtime.Mode,
                        ["iface"] = iface,
                        ["direct"] = directBefore.ToJson(),
                        ["changed"] = false,
                    });
            }

            // Флаг включается до остановки ядра (в памяти; файл — только после успеха, §4.1 п.4).
            _state = new BypassState(true, DateTimeOffset.Now, DateTimeOffset.Now, _runtime.Mode, reason,
                Environment.ProcessId);

            var stopped = await StopCoreAndServiceAsync(ct);
            if (!stopped)
            {
                // Файл ещё не записан: возвращаем подавление в фактическое (выключенное) состояние,
                // иначе откат сам себя заблокирует (Reload подавлен при bypass).
                _state = ReadState();
                var rollback = await RestoreCoreAsync(ct);
                return BypassOperation.Fail(
                    rollback.Restored ? EBypassOutcome.StopFailed : EBypassOutcome.RollbackFailed,
                    rollback.Restored
                        ? "не удалось остановить ядро/службу — состояние возвращено"
                        : "не удалось остановить ядро/службу и откат не подтверждён — нужно ручное вмешательство",
                    new JsonObject
                    {
                        ["mode"] = _runtime.Mode,
                        ["iface"] = iface,
                        ["changed"] = false,
                        ["core"] = new JsonObject
                        {
                            ["service_active_before"] = serviceBefore,
                            ["service_active"] = await _runtime.ServiceActiveAsync(ct),
                        },
                        ["rollback"] = rollback.ToJson(),
                    });
            }

            // Прямой путь после остановки ядра.
            var directAfter = await _runtime.ProbeDirectAsync(null, ct);
            var tunAfter = await _runtime.TunPresentAsync(ct);
            var routeAfter = await _runtime.RouteGetAsync(ct);
            var dnsOk = await _runtime.DnsResolvesAsync(ct);

            var state = PersistState(true, _runtime.Mode, reason, _state.Since);
            stopwatch.Stop();

            Logging.SaveLog($"{Tag}: bypass on ({_runtime.Mode}) — служба {serviceBefore} → " +
                            $"{await _runtime.ServiceActiveAsync(ct)}, TUN {tunBefore} → {tunAfter}, " +
                            $"direct {(directAfter.Ok ? "ok" : "FAIL")}, {stopwatch.ElapsedMilliseconds} ms");

            var payload = new JsonObject
            {
                ["bypass"] = state.ToJson(),
                ["mode"] = _runtime.Mode,
                ["changed"] = true,
                ["iface"] = iface,
                ["core"] = new JsonObject
                {
                    ["service_active"] = await _runtime.ServiceActiveAsync(ct),
                    ["running"] = false,
                },
                ["tun"] = new JsonObject { ["present"] = tunAfter },
                ["route"] = new JsonObject { ["direct_default"] = routeAfter.Direct },
                ["direct"] = new JsonObject
                {
                    ["ok"] = directAfter.Ok,
                    ["exit_ip"] = directAfter.ExitIp,
                    ["elapsed_ms"] = directAfter.ElapsedMs,
                    ["dns_ok"] = dnsOk,
                    ["tun_present"] = tunAfter,
                    ["ip_before"] = directBefore.ExitIp,
                    ["error"] = directAfter.Error,
                },
                ["tunnel_before"] = tunnelBefore.ToJson(),
                ["downtime_ms"] = stopwatch.ElapsedMilliseconds,
                ["rollback"] = new JsonObject { ["attempted"] = false, ["restored"] = null },
            };

            return directAfter.Ok
                ? BypassOperation.Success(payload, "VPN выключен: ядро остановлено, трафик идёт напрямую")
                : BypassOperation.Warning(payload,
                    "ядро остановлено, но прямой интернет/DNS не отвечает: проверьте Wi-Fi/DHCP/шлюз");
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: bypass on failed", ex);
            _state = ReadState();
            return BypassOperation.Fail(EBypassOutcome.Internal, ex.Message,
                new JsonObject { ["changed"] = false });
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     <c>bypass off</c> (§4.2): снять подавление, вернуть VPN штатным <c>Reload</c>, проверить
    ///     ядро/TUN/туннель; при провале — снова остановить ядро и остаться в bypass (rc 3/7).
    /// </summary>
    public async Task<BypassOperation> DisableAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            Refresh();
            if (!_state.Enabled)
            {
                var healthy = await _runtime.ServiceActiveAsync(ct) && await _runtime.TunPresentAsync(ct);
                var probe = healthy ? await _runtime.ProbeTunnelAsync(ct) : BypassProbe.Skipped;
                var payload = await BuildStatusAsync(true, ct);
                payload["changed"] = false;
                return healthy && probe.Ok
                    ? BypassOperation.Success(payload, "bypass уже выключен, VPN здоров — изменения не нужны")
                    : BypassOperation.Warning(payload, "bypass уже выключен, но VPN нездоров — ничего не менял");
            }

            _disableInProgress = true;
            try
            {
                var reloadOk = await _runtime.ReloadAsync(ct);
                if (!reloadOk)
                {
                    return await RollbackToBypassAsync(stopwatch,
                        "не удалось запустить ядро (Reload завершился ошибкой)", ct);
                }

                var ready = await _runtime.WaitForCoreReadyAsync(TimeSpan.FromSeconds(30), ct);
                if (!ready)
                {
                    return await RollbackToBypassAsync(stopwatch,
                        "ядро не поднялось за 30 с (служба/TUN/SOCKS не подтвердились)", ct);
                }

                var probe = await _runtime.ProbeTunnelAsync(ct);
                if (!probe.Ok)
                {
                    return await RollbackToBypassAsync(stopwatch,
                        $"health через туннель не прошёл ({probe.Error ?? "нет ответа"})", ct);
                }

                var state = PersistState(false, _runtime.Mode, "user");
                stopwatch.Stop();
                Logging.SaveLog($"{Tag}: bypass off — VPN вернулся за {stopwatch.ElapsedMilliseconds} ms " +
                                $"(exit {(probe.ExitIp ?? "?")})");

                var payload = await BuildStatusAsync(false, ct);
                payload["bypass"] = state.ToJson();
                payload["changed"] = true;
                payload["mode"] = _runtime.Mode;
                payload["downtime_ms"] = stopwatch.ElapsedMilliseconds;
                payload["tunnel"] = probe.ToJson();
                return BypassOperation.Success(payload, "VPN включён: ядро и TUN подняты, связь через туннель есть");
            }
            finally
            {
                _disableInProgress = false;
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: bypass off failed", ex);
            return BypassOperation.Fail(EBypassOutcome.Internal, ex.Message, new JsonObject { ["changed"] = false });
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     Старт приложения (§5.4, §6): если <c>bypass.json.enabled=true</c> — ядро не поднимать, а
    ///     службу, успевшую стартовать от systemd, остановить. Возвращает <c>true</c>, если bypass
    ///     активен и приложению нужно оставаться без ядра.
    /// </summary>
    public async Task<bool> EnsureStartupAsync(CancellationToken ct = default)
    {
        Refresh();
        if (!_state.Enabled)
        {
            return false;
        }

        try
        {
            if (await _runtime.ServiceActiveAsync(ct) || await _runtime.TunPresentAsync(ct))
            {
                Logging.SaveLog($"{Tag}: старт приложения при включённом bypass — останавливаю службу/TUN");
                await _runtime.StopServiceAsync(ct);
                await _runtime.WaitForCoreStoppedAsync(TimeSpan.FromSeconds(15), ct);
            }
            Logging.SaveLog($"{Tag}: bypass включён с {_state.Since:O} (source={_state.Source}, " +
                            $"reason={_state.Reason}) — ядро не поднимаю");
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: не удалось остановить службу на старте при bypass", ex);
        }

        return true;
    }

    #endregion operations

    #region internals

    private async Task<BypassOperation> RecheckWhileEnabledAsync(Stopwatch stopwatch, CancellationToken ct)
    {
        // Идемпотентность (§4.1): ядро не трогаем, проверяем только прямой путь.
        var direct = await _runtime.ProbeDirectAsync(null, ct);
        var dnsOk = await _runtime.DnsResolvesAsync(ct);
        var tun = await _runtime.TunPresentAsync(ct);
        stopwatch.Stop();

        var payload = await BuildStatusAsync(false, ct);
        payload["changed"] = false;
        payload["mode"] = _runtime.Mode;
        payload["direct"] = new JsonObject
        {
            ["ok"] = direct.Ok,
            ["exit_ip"] = direct.ExitIp,
            ["elapsed_ms"] = direct.ElapsedMs,
            ["dns_ok"] = dnsOk,
            ["tun_present"] = tun,
            ["error"] = direct.Error,
        };
        payload["downtime_ms"] = 0;

        return direct.Ok
            ? BypassOperation.Success(payload, "bypass уже включён, прямой интернет работает")
            : BypassOperation.Warning(payload, "bypass уже включён, но прямой интернет не отвечает: проверьте Wi-Fi");
    }

    private async Task<bool> StopCoreAndServiceAsync(CancellationToken ct)
    {
        try
        {
            await _runtime.StopAppCoreAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: CoreStop (app-managed)", ex);
        }

        var stopped = await _runtime.StopServiceAsync(ct);
        if (!stopped)
        {
            Logging.SaveLog($"{Tag}: systemctl stop {CoreServiceSpec.ServiceName} не удался");
        }

        return await _runtime.WaitForCoreStoppedAsync(TimeSpan.FromSeconds(15), ct);
    }

    private async Task<BypassOperation> RollbackToBypassAsync(Stopwatch stopwatch, string message, CancellationToken ct)
    {
        await _runtime.StopAppCoreAsync();
        await _runtime.StopServiceAsync(ct);
        var stopped = await _runtime.WaitForCoreStoppedAsync(TimeSpan.FromSeconds(15), ct);
        if (!stopped)
        {
            stopwatch.Stop();
            return BypassOperation.Fail(EBypassOutcome.RollbackFailed,
                $"{message}; откат в bypass не подтверждён — нужно ручное вмешательство",
                new JsonObject
                {
                    ["changed"] = false,
                    ["rollback"] = new JsonObject { ["attempted"] = true, ["restored"] = false },
                });
        }

        var direct = await _runtime.ProbeDirectAsync(null, ct);
        PersistState(true, _runtime.Mode, "user");
        stopwatch.Stop();

        var payload = await BuildStatusAsync(false, ct);
        payload["mode"] = _runtime.Mode;
        payload["changed"] = true;
        payload["downtime_ms"] = stopwatch.ElapsedMilliseconds;
        payload["direct"] = direct.ToJson();
        payload["rollback"] = new JsonObject { ["attempted"] = true, ["restored"] = true };

        return BypassOperation.Fail(EBypassOutcome.HealthFailedRolledBack,
            $"{message}; выполнен откат в bypass (ядро снова остановлено)",
            payload);
    }

    private async Task<BypassRollbackResult> RestoreCoreAsync(CancellationToken ct)
    {
        try
        {
            var reloaded = await _runtime.ReloadAsync(ct);
            var ready = reloaded && await _runtime.WaitForCoreReadyAsync(TimeSpan.FromSeconds(30), ct);
            if (!ready)
            {
                await _runtime.StartServiceAsync(ct);
                ready = await _runtime.WaitForCoreReadyAsync(TimeSpan.FromSeconds(30), ct);
            }
            return new BypassRollbackResult(true, ready, ready ? null : "ядро не подтвердилось после отката");
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: rollback failed", ex);
            return new BypassRollbackResult(true, false, ex.Message);
        }
    }

    private async Task<JsonObject> BuildStatusAsync(bool probeDirect, CancellationToken ct)
    {
        var serviceActive = await _runtime.ServiceActiveAsync(ct);
        var tunPresent = await _runtime.TunPresentAsync(ct);
        var route = await _runtime.RouteGetAsync(ct);
        var iface = await _runtime.DetectPhysicalInterfaceAsync(ct);
        var direct = probeDirect ? await _runtime.ProbeDirectAsync(iface, ct) : null;
        var dnsOk = probeDirect && await _runtime.DnsResolvesAsync(ct);

        return new JsonObject
        {
            ["bypass"] = _state.ToJson(),
            ["app_alive"] = true,
            ["mode"] = _runtime.Mode,
            ["iface"] = iface,
            ["core"] = new JsonObject
            {
                ["service_active"] = serviceActive,
                ["running"] = serviceActive || tunPresent,
                ["app_core_type"] = null,
            },
            ["tun"] = new JsonObject { ["present"] = tunPresent },
            ["route"] = new JsonObject { ["direct_default"] = route.Direct },
            ["direct"] = direct is null
                ? null
                : new JsonObject
                {
                    ["ok"] = direct.Ok,
                    ["exit_ip"] = direct.ExitIp,
                    ["elapsed_ms"] = direct.ElapsedMs,
                    ["dns_ok"] = dnsOk,
                    ["tun_present"] = tunPresent,
                    ["error"] = direct.Error,
                },
            ["rollback"] = new JsonObject { ["attempted"] = false, ["restored"] = null },
            ["changed_at"] = _state.UpdatedAt == DateTimeOffset.MinValue
                ? null
                : _state.UpdatedAt.ToString("O"),
        };
    }

    #endregion internals

    #region pure helpers (unit-tested)

    /// <summary>
    ///     Имя физического интерфейса из вывода <c>ip route show default</c> (первая строка вида
    ///     <c>default via 10.0.0.1 dev wlp2s0 proto dhcp …</c>). <c>null</c> — не нашли.
    /// </summary>
    internal static string? ParseDefaultRouteInterface(string? ipRouteOutput)
    {
        if (ipRouteOutput.IsNullOrEmpty())
        {
            return null;
        }

        foreach (var line in ipRouteOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var tokens = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0 || tokens[0] != "default")
            {
                continue;
            }
            var index = Array.IndexOf(tokens, "dev");
            if (index >= 0 && index + 1 < tokens.Length)
            {
                return tokens[index + 1];
            }
        }

        return null;
    }

    /// <summary>
    ///     Имена TUN-интерфейсов из вывода <c>ip -br link show</c>. Имя не хардкодится: конфиг
    ///     ядра может сменить его (контракт §4.1 п.2).
    /// </summary>
    internal static List<string> ParseTunInterfaces(string? ipLinkOutput)
    {
        var result = new List<string>();
        if (ipLinkOutput.IsNullOrEmpty())
        {
            return result;
        }

        foreach (var line in ipLinkOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (name.IsNullOrEmpty())
            {
                continue;
            }
            var clean = name.TrimEnd(':', '@');
            if (clean.Contains("tun", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(clean);
            }
        }

        return result;
    }

    /// <summary>
    ///     Идёт ли маршрут по умолчанию (или маршрут до адреса) через TUN. Вывод
    ///     <c>ip route get 1.1.1.1</c>, например <c>1.1.1.1 via 172.18.0.2 dev singbox_tun table 2022</c>.
    /// </summary>
    internal static bool RouteUsesTun(string? routeGetOutput, IReadOnlyList<string> tunInterfaces)
    {
        if (routeGetOutput.IsNullOrEmpty())
        {
            return false;
        }

        var index = routeGetOutput.IndexOf(" dev ", StringComparison.Ordinal);
        if (index < 0)
        {
            return false;
        }

        var rest = routeGetOutput[(index + 5)..].TrimStart();
        var device = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (device.IsNullOrEmpty())
        {
            return false;
        }

        return tunInterfaces.Any(tun => string.Equals(tun, device, StringComparison.Ordinal))
               || device.Contains("tun", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>IP из ответа api.ipify.org (обрезает пробелы/переводы строк) или <c>null</c>.</summary>
    internal static string? ParseIp(string? raw)
    {
        var value = raw?.Trim();
        if (value.IsNullOrEmpty())
        {
            return null;
        }

        var firstToken = value.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim();
        if (firstToken.IsNullOrEmpty())
        {
            return null;
        }

        return System.Net.IPAddress.TryParse(firstToken, out var address) ? address.ToString() : null;
    }

    #endregion pure helpers
}

/// <summary>Состояние bypass (схема <c>v2rayn-liberty/bypass/1</c>).</summary>
public sealed record BypassState(
    bool Enabled,
    DateTimeOffset? Since,
    DateTimeOffset UpdatedAt,
    string Source,
    string Reason,
    int? AppPid)
{
    public static readonly BypassState Disabled =
        new(false, null, DateTimeOffset.MinValue, "app", "user", null);

    public JsonObject ToJson() => new()
    {
        ["enabled"] = Enabled,
        ["since"] = Since?.ToString("O"),
        ["source"] = Source,
        ["reason"] = Reason,
        ["updated_at"] = UpdatedAt == DateTimeOffset.MinValue ? null : UpdatedAt.ToString("O"),
        ["app_pid"] = AppPid,
    };
}

/// <summary>Итог одной bypass-операции: код + данные для JSON-ответа.</summary>
public sealed record BypassOperation(EBypassOutcome Outcome, string? Message, JsonObject Payload)
{
    public bool Ok => Outcome == EBypassOutcome.Ok;

    public static BypassOperation Success(JsonObject payload, string? message = null)
        => new(EBypassOutcome.Ok, message, payload);

    /// <summary>Операция выполнена, но неполно (прямой интернет не отвечает) — CLI отдаёт rc=8.</summary>
    public static BypassOperation Warning(JsonObject payload, string? message = null)
        => new(EBypassOutcome.Ok, message, payload);

    public static BypassOperation Fail(EBypassOutcome outcome, string message, JsonObject payload)
        => new(outcome, message, payload);
}

/// <summary>Исход bypass-операции (mapping в HTTP-коды/коды CLI — ControlEndpointManager/CLI).</summary>
public enum EBypassOutcome
{
    Ok = 0,

    /// <summary>Preflight: прямой маршрут не работает, ничего не изменено (rc=4).</summary>
    DirectFailed = 1,

    /// <summary>Не удалось остановить ядро/службу; состояние возвращено (rc=6).</summary>
    StopFailed = 2,

    /// <summary>Не удалось запустить ядро (rc=6).</summary>
    StartFailed = 3,

    /// <summary><c>off</c>: health не прошёл — выполнен откат в bypass (rc=3).</summary>
    HealthFailedRolledBack = 4,

    /// <summary>Откат не подтверждён — ручное вмешательство (rc=7).</summary>
    RollbackFailed = 5,

    /// <summary>Внутренняя ошибка (rc=1).</summary>
    Internal = 6,
}

/// <summary>Результат «поднять ядро обратно» при провале <c>bypass on</c>.</summary>
internal readonly record struct BypassRollbackResult(bool Attempted, bool Restored, string? Error)
{
    public JsonObject ToJson() => new()
    {
        ["attempted"] = Attempted,
        ["restored"] = Restored,
        ["error"] = Error,
    };
}

/// <summary>Результат одного внешнего запроса (прямой или через туннель).</summary>
public sealed record BypassProbe(bool Ok, string? ExitIp, long ElapsedMs, string? Error)
{
    public static readonly BypassProbe Skipped = new(false, null, 0, "skipped");

    public JsonObject ToJson() => new()
    {
        ["ok"] = Ok,
        ["exit_ip"] = ExitIp,
        ["elapsed_ms"] = ElapsedMs,
        ["error"] = Error,
    };
}

/// <summary>Результат <c>ip route get</c>: идёт ли маршрут напрямую.</summary>
public sealed record BypassRoute(bool Direct, string? Device)
{
    public static readonly BypassRoute Unknown = new(false, null);
}
