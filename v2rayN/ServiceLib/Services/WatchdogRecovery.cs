namespace ServiceLib.Services;

/// <summary>Результат одной проверки живости: ядро + сквозная связь через туннель.</summary>
/// <param name="CoreAlive">Локальное ядро живо (служба/порт/Clash API).</param>
/// <param name="ExternalAlive">Внешний запрос через туннель прошёл.</param>
/// <param name="Detail">Пояснение для журнала (что именно проверялось/упало).</param>
/// <param name="CoreExpected">
///     Ядро вообще должно работать (приложение его запускало или активна служба). <c>false</c> —
///     VPN выключен пользователем: watchdog не вмешивается.
/// </param>
public sealed record WatchdogHealth(bool CoreAlive, bool ExternalAlive, string Detail, bool CoreExpected = true)
{
    /// <summary>Связь есть, только если живы и ядро, и туннель наружу.</summary>
    public bool IsHealthy => CoreAlive && ExternalAlive;

    public static WatchdogHealth Healthy(string detail = "ok") => new(true, true, detail);

    public static WatchdogHealth Degraded(bool coreAlive, string detail) => new(coreAlive, false, detail);
}

/// <summary>Результат одного действия восстановления.</summary>
public sealed record WatchdogActionResult(bool Ok, string? Error = null, string? Detail = null)
{
    public static WatchdogActionResult Success(string? detail = null) => new(true, null, detail);

    public static WatchdogActionResult Failure(string error) => new(false, error);
}

/// <summary>
///     Побочные эффекты, которые нужны исполнителю устойчивости. Вынесены в интерфейс, чтобы
///     backoff, лимит попыток и журнал проверялись без ядра, БД и сети.
/// </summary>
public interface IWatchdogRuntime
{
    /// <summary>Текущее время (UTC) — от него считается downtime.</summary>
    DateTimeOffset Now { get; }

    /// <summary>Одна проверка живости с таймаутом ≤ 5 с.</summary>
    Task<WatchdogHealth> CheckHealthAsync(CancellationToken ct);

    /// <summary>Перезапустить ядро на текущем узле.</summary>
    Task<WatchdogActionResult> ReconnectAsync(CancellationToken ct);

    /// <summary>Переключить конфиг на узел <paramref name="indexId" /> и перезапустить ядро.</summary>
    Task<WatchdogActionResult> FailoverAsync(string indexId, CancellationToken ct);

    /// <summary>Пауза backoff (в тестах — мгновенная, с записью длительности).</summary>
    Task DelayAsync(TimeSpan delay, CancellationToken ct);
}

/// <summary>Итог одного инцидента.</summary>
/// <param name="Recovered">Связь восстановлена.</param>
/// <param name="Attempts">Сколько действий реально выполнено.</param>
/// <param name="Downtime">Длительность без связи (от обнаружения до восстановления/исчерпания).</param>
/// <param name="Outcome">Код исхода: <c>healthy</c>, <c>recovered</c>, <c>self-healed</c>, <c>exhausted</c>, <c>cancelled</c>.</param>
public sealed record WatchdogRecoveryResult(bool Recovered, int Attempts, TimeSpan Downtime, string Outcome)
{
    public const string OutcomeHealthy = "healthy";
    public const string OutcomeRecovered = "recovered";
    public const string OutcomeSelfHealed = "self-healed";
    public const string OutcomeExhausted = "exhausted";
    public const string OutcomeCancelled = "cancelled";
}

/// <summary>
///     Исполнитель устойчивости (R6): один инцидент — один план (reconnect → failover с backoff),
///     каждое действие журналируется, downtime считается от обнаружения провала.
///     <para>
///         S1: перед каждым действием здоровье перепроверяется. Если связь вернулась сама — никаких
///         действий не выполняется (<c>self-healed</c>). Исполнитель никогда не бросает нештатных
///         исключений наружу: провал действия — это запись в журнал и следующий шаг плана.
///     </para>
/// </summary>
public sealed class WatchdogRecovery(WatchdogSettings settings, IWatchdogRuntime runtime, IncidentJournal journal)
{
    private static readonly string _tag = "WatchdogRecovery";

    /// <summary>Проверить/восстановить связь. <paramref name="failoverTargets" /> — валидные узлы W06 по порядку.</summary>
    public async Task<WatchdogRecoveryResult> RunAsync(WatchdogHealth initial,
        IReadOnlyList<string>? failoverTargets, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(initial);

        // S1: здоровое состояние — не повод что-либо делать.
        if (initial.IsHealthy)
        {
            return new(true, 0, TimeSpan.Zero, WatchdogRecoveryResult.OutcomeHealthy);
        }

        var detectedAt = runtime.Now;
        var targets = (failoverTargets ?? []).Where(t => t.IsNotEmpty()).ToList();

        await journal.AppendAsync(new IncidentRecord
        {
            Ts = detectedAt,
            Event = IncidentEvent.Detected,
            Trigger = "watchdog",
            CoreAlive = initial.CoreAlive,
            ExternalAlive = initial.ExternalAlive,
            Detail = initial.Detail,
        }, ct);

        var plan = WatchdogPlanner.BuildPlan(settings, targets);
        var attempts = 0;

        try
        {
            foreach (var step in plan)
            {
                if (step.DelayBefore > TimeSpan.Zero)
                {
                    await runtime.DelayAsync(step.DelayBefore, ct);
                }

                // Перепроверка строго перед вмешательством: связь могла вернуться за время backoff.
                var before = await runtime.CheckHealthAsync(ct);
                if (before.IsHealthy)
                {
                    return await CompleteAsync(true, attempts, detectedAt, null, "self-healed",
                        "health recovered before the action; nothing was changed", ct);
                }

                attempts++;
                WatchdogActionResult result;
                try
                {
                    result = step.Action == EWatchdogAction.Reconnect
                        ? await runtime.ReconnectAsync(ct)
                        : await runtime.FailoverAsync(step.TargetIndexId!, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    result = WatchdogActionResult.Failure(ex.Message);
                    Logging.SaveLog($"{_tag}: {step.Action} attempt {step.Attempt} threw", ex);
                }

                await journal.AppendAsync(new IncidentRecord
                {
                    Ts = runtime.Now,
                    Event = IncidentEvent.Action,
                    Trigger = "watchdog",
                    Attempt = step.Attempt,
                    Action = ActionName(step.Action),
                    Target = step.TargetIndexId,
                    Result = result.Ok ? "ok" : "failed",
                    Error = result.Error,
                    Detail = result.Detail,
                }, ct);

                if (!result.Ok)
                {
                    continue;
                }

                var after = await runtime.CheckHealthAsync(ct);
                if (after.IsHealthy)
                {
                    return await CompleteAsync(true, attempts, detectedAt, step, "recovered",
                        $"recovered by {ActionName(step.Action)}", ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return new(false, attempts, runtime.Now - detectedAt, WatchdogRecoveryResult.OutcomeCancelled);
        }

        var outcomeDetail = targets.Count == 0 ? "no_valid_node" : "attempts_exhausted";
        var downtime = runtime.Now - detectedAt;
        await journal.AppendAsync(new IncidentRecord
        {
            Ts = runtime.Now,
            Event = IncidentEvent.Exhausted,
            Trigger = "watchdog",
            Result = "exhausted",
            Detail = outcomeDetail,
            DowntimeS = downtime.TotalSeconds,
            NextCheckInS = (int)settings.CooldownAfterExhausted.TotalSeconds,
        }, ct);

        return new(false, attempts, downtime, WatchdogRecoveryResult.OutcomeExhausted);
    }

    private async Task<WatchdogRecoveryResult> CompleteAsync(bool recovered, int attempts, DateTimeOffset detectedAt,
        WatchdogStep? step, string result, string detail, CancellationToken ct)
    {
        var downtime = runtime.Now - detectedAt;
        await journal.AppendAsync(new IncidentRecord
        {
            Ts = runtime.Now,
            Event = IncidentEvent.Recovered,
            Trigger = "watchdog",
            Attempt = step?.Attempt,
            Action = step is null ? null : ActionName(step.Action),
            Target = step?.TargetIndexId,
            Result = result,
            Detail = detail,
            DowntimeS = downtime.TotalSeconds,
        }, ct);

        return new(recovered, attempts, downtime,
            result == "self-healed" ? WatchdogRecoveryResult.OutcomeSelfHealed : WatchdogRecoveryResult.OutcomeRecovered);
    }

    private static string ActionName(EWatchdogAction action)
        => action == EWatchdogAction.Failover ? "failover" : "reconnect";
}

/// <summary>
///     Пауза после исчерпания попыток: пока cooldown активен, новые инциденты не открываются и
///     действия не выполняются — иначе недоступная сеть превращается в шторм перезапусков и
///     бесконечную запись в журнал.
/// </summary>
public sealed class WatchdogCooldown
{
    /// <summary>До какого момента действует пауза.</summary>
    public DateTimeOffset? Until { get; private set; }

    /// <summary>Активна ли пауза в момент <paramref name="now" />.</summary>
    public bool IsActive(DateTimeOffset now) => Until is { } until && now < until;

    /// <summary>Запустить паузу.</summary>
    public void Start(DateTimeOffset now, TimeSpan duration) => Until = now + duration;

    /// <summary>Снять паузу (связь есть или её снял пользователь).</summary>
    public void Clear() => Until = null;
}
