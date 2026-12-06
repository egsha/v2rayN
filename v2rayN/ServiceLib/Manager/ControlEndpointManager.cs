namespace ServiceLib.Manager;

/// <summary>
///     Локальный control-эндпоинт форка (R-04, канал «б», архитектура B′).
///     <para>
///         Desktop-приложение — владелец логики и состояния, поэтому эндпоинт живёт в нём, а CLI/MCP
///         (Python, stdlib) его только потребляют. Транспорт — loopback HTTP + Bearer-токен; порт не
///         хардкодится: ОС выбирает свободный, клиент узнаёт его из дескриптора
///         <c>~/.local/state/v2rayN-Liberty/control.json</c> (F-4).
///     </para>
///     <para>
///         Операции: <c>status</c>, <c>servers</c>, <c>test</c>, <c>select</c>, <c>routing</c>,
///         <c>health</c> плюс служебные <c>snapshot</c>/<c>restore</c>, на которых Python-обёртка строит
///         атомарность <c>snapshot → apply → health-check → auto-rollback</c> (D6, R-05).
///         Все мутации идут через один семафор и через тот же <see cref="MainWindowViewModel.Reload" />,
///         что и UI (F-7): второго писателя конфига/ядра нет.
///     </para>
///     <para>
///         WebAPI в поставке не разворачивается (D6) — этот эндпоинт его не требует и не дублирует:
///         все данные берутся из тех же <c>ConfigDbQuery</c>/<c>ConfigDbHandler</c>/<c>SpeedtestService</c>,
///         которыми пользуется приложение.
///     </para>
/// </summary>
public sealed class ControlEndpointManager
{
    public const string DescriptorFileName = "control.json";
    public const string TokenFileName = "ctl.token";
    public const string ClashApiDescriptorFileName = "clash-api.json";

    /// <summary>Переопределение каталога состояния (тесты, альтернативная установка).</summary>
    public const string StateDirectoryEnvVar = "V2RAYN_LIBERTY_STATE_DIR";

    private const string Tag = "ControlEndpointManager";
    private const int MaxTestWaitSeconds = 1800;
    private const int MinTestWaitSeconds = 5;

    private static readonly Lazy<ControlEndpointManager> _instance = new(() => new());

    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly SemaphoreSlim _speedtestGate = new(1, 1);

    private ControlHttpServer? _server;
    private IDisposable? _exitSubscription;
    private DateTimeOffset _startedAt;
    private string _stateDirectory = string.Empty;
    private string _tokenPath = string.Empty;
    private string _descriptorPath = string.Empty;
    private string _clashApiPath = string.Empty;

    public static ControlEndpointManager Instance => _instance.Value;

    /// <summary>
    ///     Тот же путь применения выбора, что у UI: <see cref="MainWindowViewModel.Reload" />.
    ///     Регистрируется Desktop-оболочкой сразу после создания главной модели.
    /// </summary>
    public Func<Task>? ReloadHandler { get; set; }

    public bool IsRunning => _server is not null;

    public int? Port => _server?.Port;

    public string StateDirectory => _stateDirectory;

    public string DescriptorFilePath => _descriptorPath;

    public string TokenFilePath => _tokenPath;

    /// <summary>
    ///     Поднять эндпоинт (идемпотентно). Вызывается из <c>v2rayN.Desktop/App.axaml.cs</c> после
    ///     создания <see cref="MainWindowViewModel" /> (F-3). Ошибки не роняют приложение: control layer —
    ///     вспомогательный, приложение обязано работать и без него.
    /// </summary>
    public async Task StartAsync()
    {
        if (_server is not null)
        {
            return;
        }

        try
        {
            _stateDirectory = ResolveStateDirectory();
            Directory.CreateDirectory(_stateDirectory);
            TrySetDirectoryMode(_stateDirectory);

            _tokenPath = Path.Combine(_stateDirectory, TokenFileName);
            _descriptorPath = Path.Combine(_stateDirectory, DescriptorFileName);
            _clashApiPath = Path.Combine(_stateDirectory, ClashApiDescriptorFileName);

            var token = CreateToken();
            await WriteFileAtomicAsync(_tokenPath, token + "\n", UnixFileMode.UserRead | UnixFileMode.UserWrite);

            var server = new ControlHttpServer(token, HandleAsync);
            _server = server;
            _startedAt = DateTimeOffset.UtcNow;

            await WriteDescriptorAsync();
            await WriteClashApiDescriptorAsync();

            _exitSubscription = AppEvents.AppExitRequested.AsObservable().Subscribe(_ => StopInternal(false));
            Logging.SaveLog($"{Tag}: control endpoint on {Global.Loopback}:{server.Port}, state {_stateDirectory}");
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: start failed", ex);
            Stop();
        }
    }

    /// <summary>Остановить эндпоинт и убрать дескриптор (token тоже удаляется — он одноразовый).</summary>
    public void Stop() => StopInternal(true);

    private void StopInternal(bool disposeExitSubscription)
    {
        try
        {
            _server?.Dispose();
        }
        catch (Exception ex)
        {
            Logging.SaveLog(Tag, ex);
        }
        _server = null;

        if (disposeExitSubscription)
        {
            try
            {
                _exitSubscription?.Dispose();
            }
            catch
            {
                // ignored
            }
        }
        _exitSubscription = null;

        TryDeleteFile(_descriptorPath);
        TryDeleteFile(_clashApiPath);
        TryDeleteFile(_tokenPath);
    }

    #region HTTP routing

    private async Task<ControlHttpResponse> HandleAsync(ControlHttpRequest request, CancellationToken ct)
    {
        var path = request.Path.TrimEnd('/');
        return (request.Method, path) switch
        {
            ("GET", "/ctl/v1/status") => ControlHttpResponse.Ok(await BuildStatusAsync(ct)),
            ("GET", "/ctl/v1/servers") => ControlHttpResponse.Ok(await BuildServersAsync(request.Query)),
            ("GET", "/ctl/v1/health") => ControlHttpResponse.Ok(await BuildHealthAsync(ct)),
            ("GET", "/ctl/v1/snapshot") => ControlHttpResponse.Ok(await BuildSnapshotAsync()),
            ("POST", "/ctl/v1/select") => await HandleSelectAsync(request.Body, ct),
            ("POST", "/ctl/v1/routing") => await HandleRoutingAsync(request.Body, ct),
            ("POST", "/ctl/v1/restore") => await HandleRestoreAsync(request.Body, ct),
            ("POST", "/ctl/v1/test") => await HandleTestAsync(request.Body, ct),
            _ => ControlHttpResponse.Error(404, "not_found", $"unknown route {request.Method} {request.Path}"),
        };
    }

    private static string? BodyString(JsonObject? body, string name) =>
        body?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool BodyBool(JsonObject? body, string name, bool fallback) =>
        body?[name] is JsonValue value && value.TryGetValue<bool>(out var result) ? result : fallback;

    private static int BodyInt(JsonObject? body, string name, int fallback) =>
        body?[name] is JsonValue value && value.TryGetValue<int>(out var result) ? result : fallback;

    #endregion HTTP routing

    #region status / health / snapshot

    private async Task<JsonObject> BuildStatusAsync(CancellationToken ct)
    {
        var config = ConfigTextHandler.Config;
        var profile = await ConfigDbQuery.GetProfileItem(config.IndexId);
        var routings = await ConfigDbQuery.RoutingItems() ?? [];
        var activeRouting = routings.FirstOrDefault(item => item.IsActive == true);
        var serviceActive = await CoreServiceController.Instance.IsActiveAsync();
        var proxyListening = await ProbeLocalPortAsync(GetLocalPort(config, EInboundProtocol.socks), ct);
        var clashPort = AppManager.Instance.StatePort2;
        var clashReachable = await ProbeClashApiAsync(clashPort, ct);
        ECoreType? profileCoreType = profile is null
            ? null
            : AppManager.Instance.GetCoreType(profile, profile.ConfigType);
        var tunEnabled = config.TunModeItem?.EnableTun == true;
        var appCoreType = AppManager.Instance.RunningCoreType;
        // Прослушивание SOCKS-порта само по себе ничего не доказывает: на 10808 может сидеть
        // другой клиент (Happ/Hiddify). Поэтому «ядро живо» = служба активна ИЛИ приложение
        // само запускало ядро, и его порт/Clash API отвечают.
        var appCoreStarted = (int)appCoreType != 0;
        var coreRunning = serviceActive || (appCoreStarted && (proxyListening || clashReachable));

        return new JsonObject
        {
            ["app"] = new JsonObject
            {
                ["pid"] = Environment.ProcessId,
                ["version"] = Utils.GetVersionInfo(),
                ["started_at"] = _startedAt.ToString("O"),
                ["state_dir"] = _stateDirectory,
            },
            ["core"] = new JsonObject
            {
                ["running"] = coreRunning,
                ["service_active"] = serviceActive,
                ["proxy_listening"] = proxyListening,
                ["app_core_type"] = CoreTypeName(appCoreType),
                ["profile_core_type"] = CoreTypeName(profileCoreType),
                ["source"] = serviceActive ? "systemd" : "app",
            },
            ["tun"] = new JsonObject
            {
                ["enabled"] = tunEnabled,
                ["capable"] = profileCoreType == ECoreType.sing_box,
                ["blocked_reason"] = tunEnabled && profileCoreType != ECoreType.sing_box
                    ? "tun_core_not_singbox"
                    : null,
            },
            ["current_profile"] = profile is null
                ? null
                : new JsonObject
                {
                    ["id"] = profile.IndexId,
                    ["remarks"] = profile.Remarks,
                    ["config_type"] = ConfigTypeName(profile.ConfigType),
                    ["core_type"] = CoreTypeName(profileCoreType),
                    ["address"] = profile.Address,
                    ["port"] = profile.Port,
                },
            ["routing"] = activeRouting is null
                ? null
                : new JsonObject
                {
                    ["id"] = activeRouting.Id,
                    ["remarks"] = activeRouting.Remarks,
                },
            ["manual_select_id"] = config.AutoSelectItem?.ManualIndexId,
            ["inbounds"] = new JsonArray(
                (config.Inbound ?? [])
                .Select(item => (JsonNode)new JsonObject
                {
                    ["protocol"] = item.Protocol,
                    ["port"] = item.LocalPort,
                })
                .ToArray()),
            ["clash_api"] = new JsonObject
            {
                ["host"] = Global.Loopback,
                ["port"] = clashPort,
                ["available"] = profileCoreType is ECoreType.sing_box or ECoreType.mihomo,
                ["reachable"] = clashReachable,
                // secret появится в G-13; поле уже в контракте, чтобы клиент не хардкодил схему.
                ["secret"] = null,
            },
        };
    }

    private async Task<JsonObject> BuildHealthAsync(CancellationToken ct)
    {
        var serviceActive = await CoreServiceController.Instance.IsActiveAsync();
        var proxyListening = await ProbeLocalPortAsync(GetLocalPort(ConfigTextHandler.Config, EInboundProtocol.socks), ct);
        var clashReachable = await ProbeClashApiAsync(AppManager.Instance.StatePort2, ct);
        var appCoreType = AppManager.Instance.RunningCoreType;
        var appCoreStarted = (int)appCoreType != 0;
        var coreRunning = serviceActive || (appCoreStarted && (proxyListening || clashReachable));

        return new JsonObject
        {
            ["app_alive"] = true,
            ["core_running"] = coreRunning,
            ["service_active"] = serviceActive,
            ["proxy_listening"] = proxyListening,
            ["clash_api_reachable"] = clashReachable,
            ["app_core_type"] = CoreTypeName(appCoreType),
            ["checked_at"] = DateTimeOffset.UtcNow.ToString("O"),
        };
    }

    private async Task<JsonObject> BuildSnapshotAsync()
    {
        var config = ConfigTextHandler.Config;
        var profile = await ConfigDbQuery.GetProfileItem(config.IndexId);
        var routings = await ConfigDbQuery.RoutingItems() ?? [];
        var activeRouting = routings.FirstOrDefault(item => item.IsActive == true);
        ECoreType? profileCoreType = profile is null
            ? null
            : AppManager.Instance.GetCoreType(profile, profile.ConfigType);

        return new JsonObject
        {
            ["ts"] = DateTimeOffset.UtcNow.ToString("O"),
            ["pid"] = Environment.ProcessId,
            ["default_profile_id"] = config.IndexId,
            ["pre_profile_id"] = config.PreIndexId,
            ["manual_select_id"] = config.AutoSelectItem?.ManualIndexId,
            ["profile_remarks"] = profile?.Remarks,
            ["profile_core_type"] = CoreTypeName(profileCoreType),
            ["routing_id"] = activeRouting?.Id,
            ["routing_remarks"] = activeRouting?.Remarks,
            ["tun_enabled"] = config.TunModeItem?.EnableTun == true,
        };
    }

    #endregion status / health / snapshot

    #region servers

    private async Task<JsonObject> BuildServersAsync(string query)
    {
        var config = ConfigTextHandler.Config;
        string? subid = null;
        string? filter = null;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0]);
            var value = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
            switch (key)
            {
                case "subid":
                    subid = value;
                    break;
                case "filter":
                    filter = value;
                    break;
            }
        }

        var groupId = string.IsNullOrEmpty(subid) ? config.SubIndexId ?? string.Empty : subid;
        var profiles = await ConfigDbQuery.ProfileItems(groupId) ?? [];
        var extensions = (await ProfileExManager.Instance.GetProfileExs()).ToDictionary(item => item.IndexId);
        var queryText = filter?.Trim();
        var list = new JsonArray();
        var count = 0;

        foreach (var item in profiles)
        {
            if (!string.IsNullOrEmpty(queryText)
                && !Utils.IsRegexMatch(item.Remarks, queryText)
                && !Utils.IsRegexMatch(item.Address, queryText))
            {
                continue;
            }

            extensions.TryGetValue(item.IndexId, out var extension);
            var coreType = AppManager.Instance.GetCoreType(item, item.ConfigType);
            list.Add(new JsonObject
            {
                ["id"] = item.IndexId,
                ["remarks"] = item.Remarks,
                ["config_type"] = ConfigTypeName(item.ConfigType),
                ["core_type"] = CoreTypeName(coreType),
                ["address"] = item.Address,
                ["port"] = item.Port,
                ["network"] = item.GetNetwork(),
                ["sub_id"] = item.Subid,
                ["is_current"] = item.IndexId == config.IndexId,
                ["can_test"] = item.ConfigType != EConfigType.Custom && (item.ConfigType.IsComplexType() || item.Port > 0),
                ["delay_ms"] = extension?.Delay ?? 0,
                ["dl_mbps"] = Math.Round((extension?.Speed ?? 0m) * 8m, 3),
                ["ul_mbps"] = Math.Round((extension?.SpeedUp ?? 0m) * 8m, 3),
                ["ip_info"] = extension?.IpInfo,
                ["message"] = extension?.Message,
                ["sort"] = extension?.Sort ?? 0,
            });
            count++;
        }

        return new JsonObject
        {
            ["count"] = count,
            ["servers"] = list,
        };
    }

    #endregion servers

    #region mutations

    private async Task<ControlHttpResponse> HandleSelectAsync(JsonObject? body, CancellationToken ct)
    {
        var profileId = BodyString(body, "id");
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return ControlHttpResponse.Error(400, "bad_request", "id is required");
        }

        var profile = await ConfigDbQuery.GetProfileItem(profileId);
        if (profile is null)
        {
            return ControlHttpResponse.Error(404, "profile_not_found", $"profile {profileId} not found");
        }

        var config = ConfigTextHandler.Config;
        var coreType = AppManager.Instance.GetCoreType(profile, profile.ConfigType);

        // F-2: пока выбранный узел не sing-box, TUN-канал не закрыт. Ядро при рестарте остановилось бы
        // и не поднялось (EvaluateTunLaunch), т.е. машина осталась бы без связи (S1) — отказываем ДО apply.
        if (config.TunModeItem?.EnableTun == true && coreType != ECoreType.sing_box)
        {
            return ControlHttpResponse.Error(409, "tun_core_not_singbox",
                $"TUN включён, а профиль {profile.Remarks} использует {CoreTypeName(coreType)}; "
                + "TUN-канал считается незакрытым (F-2): выберите sing-box-профиль или отключите TUN",
                new JsonObject { ["profile_id"] = profileId, ["core_type"] = CoreTypeName(coreType) });
        }

        await _mutationGate.WaitAsync(ct);
        try
        {
            var changed = config.IndexId != profileId;
            if (changed)
            {
                // Тот же путь, что у ручного выбора в UI: фиксация узла от автовыбора + дефолт.
                await ConfigTextHandler.SetManualServerIndex(profileId);
                await ConfigTextHandler.SetDefaultServerIndex(profileId);
            }

            var downtime = 0L;
            var reloadError = (string?)null;
            if (changed)
            {
                var (ok, elapsedMs, error) = await ReloadAsync();
                downtime = elapsedMs;
                reloadError = error;
                if (!ok)
                {
                    return ControlHttpResponse.Error(503, "core_reload_failed", error ?? "core reload failed");
                }
            }

            var health = await BuildHealthAsync(ct);
            return ControlHttpResponse.Ok(new JsonObject
            {
                ["applied"] = "restarted",
                ["changed"] = changed,
                ["profile_id"] = profileId,
                ["remarks"] = profile.Remarks,
                ["downtime_ms"] = downtime,
                ["core_running"] = health["core_running"]?.GetValue<bool>() == true,
                ["hot_switch"] = new JsonObject
                {
                    ["attempted"] = false,
                    ["reason"] = "control endpoint always restarts the core; hot-switch is probed by the CLI over Clash API",
                },
            });
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private async Task<ControlHttpResponse> HandleRoutingAsync(JsonObject? body, CancellationToken ct)
    {
        var wanted = BodyString(body, "profile");
        if (string.IsNullOrWhiteSpace(wanted))
        {
            return ControlHttpResponse.Error(400, "bad_request", "profile (id or remarks) is required");
        }

        var routings = await ConfigDbQuery.RoutingItems() ?? [];
        var item = routings.FirstOrDefault(routing => routing.Id == wanted)
                   ?? routings.FirstOrDefault(routing =>
                       string.Equals(routing.Remarks, wanted, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            return ControlHttpResponse.Error(404, "routing_not_found", $"routing {wanted} not found");
        }

        await _mutationGate.WaitAsync(ct);
        try
        {
            var changed = item.IsActive != true;
            if (changed)
            {
                var result = await ConfigDbHandler.SetDefaultRouting(item);
                if (result != 0)
                {
                    return ControlHttpResponse.Error(500, "routing_apply_failed", "SetDefaultRouting failed");
                }
            }

            var (ok, elapsedMs, error) = changed ? await ReloadAsync() : (true, 0L, null);
            if (!ok)
            {
                return ControlHttpResponse.Error(503, "core_reload_failed", error ?? "core reload failed");
            }

            var health = await BuildHealthAsync(ct);
            return ControlHttpResponse.Ok(new JsonObject
            {
                ["applied"] = "restarted",
                ["changed"] = changed,
                ["routing_id"] = item.Id,
                ["remarks"] = item.Remarks,
                ["downtime_ms"] = elapsedMs,
                ["core_running"] = health["core_running"]?.GetValue<bool>() == true,
            });
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private async Task<ControlHttpResponse> HandleRestoreAsync(JsonObject? body, CancellationToken ct)
    {
        if (body is null)
        {
            return ControlHttpResponse.Error(400, "bad_request", "snapshot body is required");
        }

        var defaultProfileId = BodyString(body, "default_profile_id");
        var manualId = BodyString(body, "manual_select_id");
        var routingId = BodyString(body, "routing_id");
        var problems = new JsonArray();
        var config = ConfigTextHandler.Config;

        await _mutationGate.WaitAsync(ct);
        try
        {
            var changed = false;

            if (!string.IsNullOrEmpty(defaultProfileId))
            {
                var profile = await ConfigDbQuery.GetProfileItem(defaultProfileId);
                if (profile is null)
                {
                    problems.Add("default_profile_missing");
                }
                else if (config.IndexId != defaultProfileId)
                {
                    await ConfigTextHandler.SetDefaultServerIndex(defaultProfileId);
                    changed = true;
                }
            }

            if (!string.IsNullOrEmpty(manualId) && manualId != config.AutoSelectItem?.ManualIndexId)
            {
                await ConfigTextHandler.SetManualServerIndex(manualId);
            }
            else if (string.IsNullOrEmpty(manualId) && !string.IsNullOrEmpty(config.AutoSelectItem?.ManualIndexId))
            {
                await ConfigTextHandler.ClearManualServer();
            }

            if (!string.IsNullOrEmpty(routingId))
            {
                var routing = await ConfigDbQuery.GetRoutingItem(routingId);
                if (routing is null)
                {
                    problems.Add("routing_missing");
                }
                else if (routing.IsActive != true && await ConfigDbHandler.SetDefaultRouting(routing) == 0)
                {
                    changed = true;
                }
            }

            var downtime = 0L;
            if (changed)
            {
                var (ok, elapsedMs, error) = await ReloadAsync();
                downtime = elapsedMs;
                if (!ok)
                {
                    problems.Add(error ?? "core_reload_failed");
                }
            }

            var response = new JsonObject
            {
                ["restored"] = problems.Count == 0,
                ["changed"] = changed,
                ["downtime_ms"] = downtime,
                ["problems"] = problems,
            };
            return problems.Count == 0
                ? ControlHttpResponse.Ok(response)
                : ControlHttpResponse.Error(409, "restore_incomplete", "snapshot restore is incomplete",
                    new JsonObject { ["details"] = response });
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private async Task<(bool Ok, long ElapsedMs, string? Error)> ReloadAsync()
    {
        var handler = ReloadHandler;
        if (handler is null)
        {
            return (false, 0, "main window is not initialized yet; retry after the app finishes startup");
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await handler();
            stopwatch.Stop();
            return (true, stopwatch.ElapsedMilliseconds, null);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            Logging.SaveLog($"{Tag}: reload failed", ex);
            return (false, stopwatch.ElapsedMilliseconds, ex.Message);
        }
    }

    #endregion mutations

    #region speed test

    private async Task<ControlHttpResponse> HandleTestAsync(JsonObject? body, CancellationToken ct)
    {
        if (!await _speedtestGate.WaitAsync(0, ct))
        {
            return ControlHttpResponse.Error(409, "speedtest_busy", "another speed test is already running");
        }

        try
        {
            var kind = (BodyString(body, "kind") ?? "mixed").Trim().ToLowerInvariant();
            var actionType = kind switch
            {
                "ping" or "realping" => ESpeedActionType.Realping,
                "dl" or "ul" or "mixed" or "speed" => ESpeedActionType.Mixedtest,
                "tcping" => ESpeedActionType.Tcping,
                _ => (ESpeedActionType)(-1),
            };
            if ((int)actionType < 0)
            {
                return ControlHttpResponse.Error(400, "bad_request", $"unknown test kind {kind}");
            }

            var ids = new List<string>();
            if (body?["ids"] is JsonArray idsArray)
            {
                ids.AddRange(idsArray
                    .Select(node => node is JsonValue value && value.TryGetValue<string>(out var id) ? id : null)
                    .Where(id => !string.IsNullOrEmpty(id))
                    .Select(id => id!));
            }

            var config = ConfigTextHandler.Config;
            var profiles = ids.Count > 0
                ? await ConfigDbQuery.GetProfileItemsByIndexIds(ids)
                : await ConfigDbQuery.ProfileItems(config.SubIndexId) ?? [];
            if (profiles.Count == 0)
            {
                return ControlHttpResponse.Error(404, "profiles_not_found", "no profiles to test");
            }

            var waitSeconds = Math.Clamp(BodyInt(body, "wait_seconds", 300), MinTestWaitSeconds, MaxTestWaitSeconds);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(waitSeconds));

            var messages = new ConcurrentDictionary<string, string>();
            var service = new SpeedtestService(config, result =>
            {
                if (!string.IsNullOrEmpty(result.IndexId) && !string.IsNullOrEmpty(result.Speed))
                {
                    messages[result.IndexId] = result.Speed!;
                }
                return Task.CompletedTask;
            });

            var timedOut = false;
            var stopwatch = Stopwatch.StartNew();
            try
            {
                await service.RunLoop(actionType, profiles, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                // SpeedtestService сам глушит отмену своего CTS; фактический признак — токен таймаута.
            }
            timedOut = timeout.IsCancellationRequested;
            stopwatch.Stop();

            var extensions = (await ProfileExManager.Instance.GetProfileExs()).ToDictionary(item => item.IndexId);
            var results = new JsonArray();
            foreach (var profile in profiles)
            {
                extensions.TryGetValue(profile.IndexId, out var extension);
                var delay = extension?.Delay ?? 0;
                var state = profile.ConfigType == EConfigType.Custom
                    ? "skipped_custom"
                    : delay > 0
                        ? "ok"
                        : timedOut
                            ? "timeout"
                            : "failed";
                results.Add(new JsonObject
                {
                    ["id"] = profile.IndexId,
                    ["remarks"] = profile.Remarks,
                    ["state"] = state,
                    ["delay_ms"] = delay,
                    ["dl_mbps"] = Math.Round((extension?.Speed ?? 0m) * 8m, 3),
                    ["ul_mbps"] = Math.Round((extension?.SpeedUp ?? 0m) * 8m, 3),
                    ["ip_info"] = extension?.IpInfo,
                    ["message"] = messages.GetValueOrDefault(profile.IndexId),
                });
            }

            return ControlHttpResponse.Ok(new JsonObject
            {
                ["kind"] = kind,
                ["timed_out"] = timedOut,
                ["duration_ms"] = stopwatch.ElapsedMilliseconds,
                ["results"] = results,
            });
        }
        finally
        {
            _speedtestGate.Release();
        }
    }

    #endregion speed test

    #region helpers

    private static string ResolveStateDirectory()
    {
        var explicitDirectory = Environment.GetEnvironmentVariable(StateDirectoryEnvVar);
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            return Path.GetFullPath(NormalizeHome(explicitDirectory));
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Utils.IsLinux())
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
            var stateRoot = string.IsNullOrWhiteSpace(xdg) ? Path.Combine(home, ".local", "state") : xdg;
            return Path.Combine(stateRoot, DataHome.LinuxDirectoryName);
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, DataHome.LegacyDirectoryName, "state");
    }

    private static string NormalizeHome(string path)
    {
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        }
        return path;
    }

    private static int GetLocalPort(Config config, EInboundProtocol protocol)
    {
        var localPort = config.Inbound?.FirstOrDefault(item => item.Protocol == nameof(EInboundProtocol.socks))
            ?.LocalPort ?? 10808;
        return localPort + (int)protocol;
    }

    private static string? CoreTypeName(ECoreType? coreType) =>
        coreType is null or 0
            ? null
            : System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(coreType.Value.ToString());

    private static string ConfigTypeName(EConfigType configType) =>
        System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(configType.ToString());

    private static async Task<bool> ProbeLocalPortAsync(int port, CancellationToken ct)
    {
        if (port <= 0)
        {
            return false;
        }
        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(700));
            await client.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> ProbeClashApiAsync(int port, CancellationToken ct)
    {
        if (port <= 0)
        {
            return false;
        }
        try
        {
            using var client = HttpClientHelper.Instance.GetHttpClient(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(1200));
            using var response = await client.GetAsync($"{Global.HttpProtocol}{Global.Loopback}:{port}/proxies", cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static string CreateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static async Task WriteFileAtomicAsync(string path, string content, UnixFileMode mode)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = $"{path}.tmp-{Guid.NewGuid():N}";
        await File.WriteAllTextAsync(temp, content, new UTF8Encoding(false));
        TrySetFileMode(temp, mode);
        File.Move(temp, path, true);
        TrySetFileMode(path, mode);
    }

    private static void TrySetFileMode(string path, UnixFileMode mode)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, mode);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: chmod {path}", ex);
        }
    }

    private static void TrySetDirectoryMode(string path)
    {
        TrySetFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog(Tag, ex);
        }
    }

    private async Task WriteDescriptorAsync()
    {
        var descriptor = new JsonObject
        {
            ["pid"] = Environment.ProcessId,
            ["port"] = _server?.Port ?? 0,
            ["proto"] = "http",
            ["host"] = Global.Loopback,
            ["token_file"] = _tokenPath,
            ["started_at"] = _startedAt.ToString("O"),
        };
        await WriteFileAtomicAsync(_descriptorPath, descriptor.ToJsonString(), UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private async Task WriteClashApiDescriptorAsync()
    {
        // G-13: порт Clash API — не константа, а значение AppManager.StatePort2 (учитывает TUN +1).
        // Дескриптор — точка подстановки: клиент читает адрес из файла, а не из кода.
        // secret появится в G-13 (генерация при старте ядра + запись в конфиг sing-box).
        var descriptor = new JsonObject
        {
            ["host"] = Global.Loopback,
            ["port"] = AppManager.Instance.StatePort2,
            ["secret"] = null,
            ["pid"] = Environment.ProcessId,
            ["started_at"] = _startedAt.ToString("O"),
            ["source"] = "AppManager.StatePort2",
            ["updated_at"] = DateTimeOffset.UtcNow.ToString("O"),
        };
        await WriteFileAtomicAsync(_clashApiPath, descriptor.ToJsonString(), UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    #endregion helpers
}
