namespace ServiceLib.Manager;

/// <summary>
///     Исполнитель устойчивости (R6): в приложении, не внешним cron.
///     <para>
///         Раз в <see cref="WatchdogSettings.CheckInterval" /> проверяет живость (служба
///         <c>v2rayn-core</c> + сквозной запрос через туннель, таймаут ≤ 5 с). При провале —
///         <see cref="WatchdogRecovery" />: перезапуск текущего узла, затем до
///         <see cref="WatchdogSettings.FailoverMaxNodes" /> альтернативных узлов из ранжированного
///         списка автовыбора W06, с экспоненциальным backoff и лимитом попыток. После исчерпания —
///         пауза <see cref="WatchdogSettings.CooldownAfterExhausted" /> (никакого шторма).
///     </para>
///     <para>
///         Периодические ре-тесты всех серверов (R6) идут по тому же расписанию: раз в
///         <see cref="WatchdogSettings.RetestInterval" /> переиспользуется очередь W05
///         (<see cref="SubscriptionSpeedtestTrigger" />), после прогона — автовыбор W06.
///     </para>
///     <para>
///         Действия идут через тот же <see cref="ViewModels.MainWindowViewModel.Reload" />, что у UI
///         и control layer (R5): второго писателя конфига/ядра нет. Watchdog не трогает маршруты,
///         не включает kill-switch и не вмешивается, пока health-check проходит (S1).
///     </para>
/// </summary>
public sealed class WatchdogManager
{
    private static readonly Lazy<WatchdogManager> _instance = new(() => new());
    public static WatchdogManager Instance => _instance.Value;

    private const string Tag = "Watchdog";

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly WatchdogCooldown _cooldown = new();
    private readonly WatchdogHealthProbe _probe = new();

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private IDisposable? _exitSubscription;
    private IncidentJournal? _journal;
    private DateTimeOffset _nextRetestAt = DateTimeOffset.MaxValue;
    private bool _retestRunning;
    private WatchdogTick? _lastTick;
    private bool _recoveryActive;

    /// <summary>
    ///     Тот же путь применения, что у UI/CLI: <see cref="ViewModels.MainWindowViewModel.Reload" />.
    ///     Регистрируется Desktop-оболочкой сразу после создания главной модели.
    /// </summary>
    public Func<Task>? ReloadHandler { get; set; }

    /// <summary>Цикл запущен.</summary>
    public bool IsRunning => _loop is { IsCompleted: false };

    /// <summary>Журнал инцидентов (создаётся при старте).</summary>
    public IncidentJournal? Journal => _journal;

    /// <summary>Итог последней проверки (для диагностики/control-эндпоинта).</summary>
    public WatchdogTick? LastTick => _lastTick;

    /// <summary>Запустить watchdog (идемпотентно). Ошибки не роняют приложение: это вспомогательный слой.</summary>
    public async Task StartAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            if (IsRunning)
            {
                return;
            }

            try
            {
                _journal = IncidentJournal.CreateDefault();
                _cooldown.Clear();
                _cts = new CancellationTokenSource();

                WatchdogSettings settings;
                try
                {
                    settings = Settings;
                }
                catch
                {
                    // Конфиг ещё не загружен — стартуем с дефолтами, дальше параметры читаются каждый тик.
                    settings = WatchdogSettings.FromConfig(null);
                }

                _nextRetestAt = DateTimeOffset.UtcNow + settings.RetestInterval;
                _loop = Task.Run(() => LoopAsync(_cts.Token));
                _exitSubscription = AppEvents.AppExitRequested.AsObservable().Subscribe(_ => Stop());
                Logging.SaveLog($"{Tag}: started, journal {_journal.FilePath}, " +
                                $"check every {settings.CheckInterval.TotalSeconds:0}s, " +
                                $"retest every {settings.RetestInterval.TotalMinutes:0}min (enabled={settings.RetestEnabled})");
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"{Tag}: start failed", ex);
                Stop();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>Остановить цикл и отписаться от события выхода.</summary>
    public void Stop()
    {
        try
        {
            _exitSubscription?.Dispose();
        }
        catch
        {
            // ignored
        }
        _exitSubscription = null;

        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // ignored
        }

        // Не Dispose: цикл ещё может читать токен; CTS живёт до конца процесса.
        _cts = null;
        _loop = null;
    }

    /// <summary>Текущие параметры (из конфига, с рамками).</summary>
    public WatchdogSettings Settings => WatchdogSettings.FromConfig(ConfigTextHandler.Config.WatchdogItem);

    /// <summary>
    ///     W16 §2.9: дождаться завершения текущего тика (если recovery уже идёт) — <c>bypass on</c>
    ///     обязан выставлять флаг до остановки ядра. Возвращает <c>false</c> по таймауту/отмене:
    ///     вызывающий продолжает работу, потому что watchdog проверяет флаг перед каждым действием.
    /// </summary>
    public async Task<bool> WaitForTickIdleAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await _tickGate.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            // Семафор отпускается всегда: мы только проверяли простой, тик не запускали.
            _tickGate.Release();
        }

        return true;
    }

    /// <summary>Состояние для control-эндпоинта и диагностики.</summary>
    public JsonObject BuildStatus()
    {
        WatchdogSettings settings;
        try
        {
            settings = Settings;
        }
        catch
        {
            // Конфиг ещё не загружен — отдаём дефолты, чтобы status не падал.
            settings = WatchdogSettings.FromConfig(null);
        }

        return new JsonObject
        {
            ["running"] = IsRunning,
            ["enabled"] = settings.Enabled,
            // W16 §9: диагностика bypass — видно, почему watchdog молчит.
            ["bypass"] = BypassManager.Instance.Enabled,
            ["bypass_on_exhausted"] = settings.BypassOnExhausted,
            ["check_interval_s"] = (int)settings.CheckInterval.TotalSeconds,
            ["health_timeout_s"] = (int)settings.HealthTimeout.TotalSeconds,
            ["max_attempts"] = settings.MaxAttempts,
            ["backoff_base_s"] = (int)settings.BackoffBase.TotalSeconds,
            ["backoff_max_s"] = (int)settings.BackoffMax.TotalSeconds,
            ["cooldown_s"] = (int)settings.CooldownAfterExhausted.TotalSeconds,
            ["failover_max_nodes"] = settings.FailoverMaxNodes,
            ["retest_enabled"] = settings.RetestEnabled,
            ["retest_interval_min"] = (int)settings.RetestInterval.TotalMinutes,
            ["journal"] = _journal?.FilePath ?? LibertyState.IncidentLogPath(),
            ["cooldown_until"] = _cooldown.Until?.ToString("O"),
            ["last_tick"] = _lastTick is null
                ? null
                : new JsonObject
                {
                    ["ts"] = _lastTick.At.ToString("O"),
                    ["healthy"] = _lastTick.Health.IsHealthy,
                    ["core_alive"] = _lastTick.Health.CoreAlive,
                    ["external_alive"] = _lastTick.Health.ExternalAlive,
                    ["detail"] = _lastTick.Health.Detail,
                    ["recovery_attempts"] = _lastTick.Attempts,
                    ["downtime_s"] = Math.Round(_lastTick.Downtime.TotalSeconds, 3),
                    ["outcome"] = _lastTick.Outcome,
                },
        };
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                delay = Settings.CheckInterval;
            }
            catch (Exception ex)
            {
                // Конфиг ещё не загружен (старт приложения) — пробуем позже, цикл не роняем.
                Logging.SaveLog($"{Tag}: cannot read settings, retry in 60s", ex);
                delay = TimeSpan.FromSeconds(60);
            }

            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await TickAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"{Tag}: tick failed", ex);
            }
        }
    }

    /// <summary>Одна проверка живости и (при провале) восстановление. Внутренний — для тестов и диагностики.</summary>
    internal async Task<WatchdogTick> TickAsync(CancellationToken ct)
    {
        await _tickGate.WaitAsync(ct);
        try
        {
            var settings = Settings;
            if (!settings.Enabled)
            {
                return Record(new WatchdogTick(DateTimeOffset.UtcNow, WatchdogHealth.Healthy("disabled"), 0,
                    TimeSpan.Zero, "disabled"));
            }

            var now = DateTimeOffset.UtcNow;

            // W16 §9: при включённом bypass ни probe, ни recovery, ни ре-тест не запускаются —
            // ядро выключено по команде пользователя, поднимать его нельзя (§6).
            if (BypassManager.Instance.IsSuppressingCore)
            {
                return Record(new WatchdogTick(now, new WatchdogHealth(false, false, "bypass", false), 0,
                    TimeSpan.Zero, "bypass"));
            }

            if (_cooldown.IsActive(now))
            {
                // Сеть недоступна, попытки исчерпаны — не повторяем и не засоряем журнал.
                return Record(new WatchdogTick(now, new WatchdogHealth(false, false, "cooldown", true), 0,
                    TimeSpan.Zero, "cooldown"));
            }

            var health = await _probe.CheckAsync(settings, ct);

            if (health.IsHealthy)
            {
                _cooldown.Clear();
                var tick = Record(new WatchdogTick(DateTimeOffset.UtcNow, health, 0, TimeSpan.Zero,
                    WatchdogRecoveryResult.OutcomeHealthy));
                await MaybeRunRetestAsync(settings, ct);
                return tick;
            }

            if (!health.CoreExpected)
            {
                // Ядро никто не запускал (VPN выключен) — вмешательство запрещено (S1).
                return Record(new WatchdogTick(DateTimeOffset.UtcNow, health, 0, TimeSpan.Zero, "idle"));
            }

            var targets = await BuildFailoverTargetsAsync(settings);
            _recoveryActive = true;
            try
            {
                var runtime = new AppRuntime(this, settings);
                var recovery = new WatchdogRecovery(settings, runtime, _journal ?? IncidentJournal.CreateDefault());
                var result = await recovery.RunAsync(health, targets, ct);

                if (!result.Recovered && result.Outcome == WatchdogRecoveryResult.OutcomeExhausted)
                {
                    _cooldown.Start(DateTimeOffset.UtcNow, settings.CooldownAfterExhausted);
                    // W16 §9 fail-safe (опция, дефолт false): мёртвый TUN не должен держать трафик.
                    await TryFailSafeBypassAsync(health, settings, ct);
                }

                Logging.SaveLog($"{Tag}: unhealthy ({health.Detail}); recovery={result.Outcome} " +
                                $"attempts={result.Attempts} downtime={result.Downtime.TotalSeconds:0.0}s " +
                                $"targets={targets.Count}");

                return Record(new WatchdogTick(DateTimeOffset.UtcNow, health, result.Attempts, result.Downtime,
                    result.Outcome));
            }
            finally
            {
                _recoveryActive = false;
            }
        }
        finally
        {
            _tickGate.Release();
        }
    }

    private WatchdogTick Record(WatchdogTick tick)
    {
        _lastTick = tick;
        return tick;
    }

    /// <summary>
    ///     W16 §9 fail-safe: при исчерпании попыток (<c>exhausted</c>/<c>no_valid_node</c>) включить bypass,
    ///     чтобы мёртвый TUN не держал весь трафик. Опция <see cref="WatchdogSettings.BypassOnExhausted" />
    ///     по умолчанию <c>false</c> (решение Слушателя в отчёте W16). Не чаще одного раза за cooldown —
    ///     вызов происходит только в ветке исчерпания, а она сама ограничена cooldown'ом.
    /// </summary>
    private async Task TryFailSafeBypassAsync(WatchdogHealth health, WatchdogSettings settings,
        CancellationToken ct)
    {
        if (!settings.BypassOnExhausted || BypassManager.Instance.Enabled)
        {
            return;
        }

        try
        {
            Logging.SaveLog($"{Tag}: fail-safe bypass on (reason=exhausted, detail={health.Detail})");
            var operation = await BypassManager.Instance.EnableAsync("exhausted", ct);
            var journal = _journal ?? IncidentJournal.CreateDefault();
            await journal.AppendAsync(new IncidentRecord
            {
                Ts = DateTimeOffset.UtcNow,
                Event = IncidentEvent.Bypass,
                Trigger = "watchdog",
                Action = "bypass",
                Result = operation.Ok ? "on" : "failed",
                Error = operation.Ok ? null : operation.Outcome.ToString(),
                Detail = $"exhausted: {health.Detail}; {operation.Message}",
                CoreAlive = health.CoreAlive,
                ExternalAlive = health.ExternalAlive,
            }, ct);
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: fail-safe bypass failed", ex);
        }
    }

    /// <summary>
    ///     Валидные узлы для failover — ранжированный список W06 без текущего узла. Отбор (валидный
    ///     пинг, не-РФ, известная страна) выполняет <see cref="BestServerSelector" />, а не watchdog.
    /// </summary>
    private static async Task<IReadOnlyList<string>> BuildFailoverTargetsAsync(WatchdogSettings settings)
    {
        try
        {
            var collected = await BestServerCandidateCollector.CollectAsync();
            var selection = BestServerSelector.Select(collected.Candidates);
            var current = ConfigTextHandler.Config.IndexId;
            var targets = WatchdogPlanner.SelectFailoverTargets(selection, current, settings.FailoverMaxNodes);
            Logging.SaveLog($"{Tag}: failover targets={targets.Count} (current={current}, " +
                            $"eligible={selection.Ranked.Count}, ru={selection.ExcludedRussia}, " +
                            $"unknown={selection.ExcludedUnknownCountry}, no-ping={selection.ExcludedInvalidPing})");
            return targets;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: cannot build failover targets", ex);
            return [];
        }
    }

    /// <summary>Периодический ре-тест всех серверов (W05) — фоном, без блокировки цикла проверок.</summary>
    private async Task MaybeRunRetestAsync(WatchdogSettings settings, CancellationToken ct)
    {
        if (BypassManager.Instance.IsSuppressingCore)
        {
            // W16 §9: ре-тест при bypass не запускается вовсе (узлы тестируются отдельно, по команде).
            return;
        }

        if (!settings.RetestEnabled || _retestRunning || _recoveryActive || DateTimeOffset.UtcNow < _nextRetestAt)
        {
            return;
        }

        _nextRetestAt = DateTimeOffset.UtcNow + settings.RetestInterval;
        _retestRunning = true;
        var started = false;
        try
        {
            var items = await ConfigDbQuery.ProfileItems(ConfigTextHandler.Config.SubIndexId);
            var targets = SubscriptionSpeedtestTrigger.BuildTargets(items);
            if (targets.Count == 0)
            {
                Logging.SaveLog($"{Tag}: periodic retest skipped, no servers");
                return;
            }

            var options = SubscriptionSpeedtestTrigger.BuildOptions(ConfigTextHandler.Config.SpeedTestItem);
            var journal = _journal ?? IncidentJournal.CreateDefault();
            Logging.SaveLog($"{Tag}: periodic retest start, {targets.Count} servers");
            started = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    var progress = await SubscriptionSpeedtestTrigger.Queue.RunAsync(targets, options);
                    await journal.AppendAsync(new IncidentRecord
                    {
                        Ts = DateTimeOffset.UtcNow,
                        Event = IncidentEvent.Retest,
                        Trigger = "retest",
                        Result = progress.IsFinished ? "ok" : "interrupted",
                        Detail = $"tested={progress.Done}/{progress.Total} failed={progress.Failed}",
                    });
                    if (progress.IsFinished)
                    {
                        // После ре-теста — тот же автовыбор W06, что и после обновления подписки.
                        await BestServerAutoSelectRunner.TryRunAsync(AutoSelectTrigger.PeriodicRetest);
                    }
                }
                catch (Exception ex)
                {
                    Logging.SaveLog($"{Tag}: periodic retest failed", ex);
                }
                finally
                {
                    _retestRunning = false;
                }
            });
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: periodic retest cannot start", ex);
        }
        finally
        {
            if (!started)
            {
                _retestRunning = false;
            }
        }
    }

    /// <summary>Реальные действия восстановления: reload ядра через главную модель (единственный писатель).</summary>
    private sealed class AppRuntime(WatchdogManager owner, WatchdogSettings settings) : IWatchdogRuntime
    {
        public DateTimeOffset Now => DateTimeOffset.UtcNow;

        public Task<WatchdogHealth> CheckHealthAsync(CancellationToken ct) => owner._probe.CheckAsync(settings, ct);

        public Task<WatchdogActionResult> ReconnectAsync(CancellationToken ct) => ReloadAsync(null, ct);

        public Task<WatchdogActionResult> FailoverAsync(string indexId, CancellationToken ct) => ReloadAsync(indexId, ct);

        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);

        private async Task<WatchdogActionResult> ReloadAsync(string? targetIndexId, CancellationToken ct)
        {
            var handler = owner.ReloadHandler;
            if (handler is null)
            {
                return WatchdogActionResult.Failure("main window is not initialized yet");
            }

            // W16 §2.9/§6: флаг проверяется ПЕРЕД КАЖДЫМ действием recovery, а не только на входе в тик.
            // Иначе watchdog поднимет ядро сразу после того, как «bypass on» его остановил.
            if (BypassManager.Instance.IsSuppressingCore)
            {
                Logging.SaveLog($"{Tag}: recovery отменён — включён bypass ({(targetIndexId.IsNullOrEmpty() ? "reconnect" : "failover")})");
                return WatchdogActionResult.Failure("bypass");
            }

            if (owner._cts is null || ct.IsCancellationRequested)
            {
                // Приложение выходит: новые рестарты ядра не начинаем (S1).
                return WatchdogActionResult.Failure("watchdog is stopping");
            }

            try
            {
                if (targetIndexId.IsNotEmpty())
                {
                    var profile = await ConfigDbQuery.GetProfileItem(targetIndexId!);
                    if (profile is null)
                    {
                        return WatchdogActionResult.Failure($"profile {targetIndexId} not found");
                    }

                    // Failover: меняем текущий узел и перезапускаем ядро. Ручную фиксацию не трогаем —
                    // пользователь выбрал узел, который перестал отвечать; вернуть его можно в UI.
                    await ConfigTextHandler.SetDefaultServerIndex(targetIndexId);
                }

                var stopwatch = Stopwatch.StartNew();
                await handler();
                stopwatch.Stop();
                return WatchdogActionResult.Success(
                    $"{(targetIndexId.IsNullOrEmpty() ? "reconnect" : "failover")} applied in {stopwatch.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"{Tag}: reload failed", ex);
                return WatchdogActionResult.Failure(ex.Message);
            }
        }
    }
}

/// <summary>Итог одной проверки watchdog (для диагностики и control-эндпоинта).</summary>
public sealed record WatchdogTick(DateTimeOffset At, WatchdogHealth Health, int Attempts, TimeSpan Downtime,
    string Outcome);
