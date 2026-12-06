namespace ServiceLib.Services;

/// <summary>Действие восстановления связи (R6).</summary>
public enum EWatchdogAction
{
    /// <summary>Перезапуск ядра на текущем узле (полный reload, TUN пересоздаётся).</summary>
    Reconnect = 0,

    /// <summary>Переключение на следующий валидный узел (failover) с перезапуском ядра.</summary>
    Failover = 1,
}

/// <summary>Один шаг плана восстановления: что сделать и сколько подождать перед этим (backoff).</summary>
/// <param name="Attempt">Номер попытки, 1-based.</param>
/// <param name="Action">Действие.</param>
/// <param name="DelayBefore">Пауза backoff перед действием (для первой попытки — ноль).</param>
/// <param name="TargetIndexId">Узел для <see cref="EWatchdogAction.Failover" />.</param>
public sealed record WatchdogStep(int Attempt, EWatchdogAction Action, TimeSpan DelayBefore, string? TargetIndexId);

/// <summary>
///     План восстановления (R6) — чистая функция: лимит попыток, экспоненциальный backoff и выбор
///     следующего узла. Планировщик не спит и ничего не делает — исполняет план
///     <see cref="WatchdogRecovery" />, поэтому «шторм» можно посчитать в тесте.
/// </summary>
public static class WatchdogPlanner
{
    /// <summary>
    ///     Собрать план на один инцидент: первая попытка — перезапуск текущего узла, дальше — до
    ///     <see cref="WatchdogSettings.FailoverMaxNodes" /> альтернативных узлов, но не больше
    ///     <see cref="WatchdogSettings.MaxAttempts" /> действий суммарно.
    ///     <para>
    ///         Нет валидных узлов — план из одного перезапуска. Это осознанно: повторять рестарт
    ///         без конца нельзя (шторм), а смена узла невозможна.
    ///     </para>
    /// </summary>
    public static IReadOnlyList<WatchdogStep> BuildPlan(WatchdogSettings settings, IReadOnlyList<string>? failoverTargets)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var targets = (failoverTargets ?? [])
            .Where(t => t.IsNotEmpty())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var steps = new List<WatchdogStep>(settings.MaxAttempts)
        {
            new(1, EWatchdogAction.Reconnect, TimeSpan.Zero, null),
        };

        var failoverLimit = Math.Min(settings.MaxAttempts - 1, Math.Min(settings.FailoverMaxNodes, targets.Count));
        for (var i = 0; i < failoverLimit; i++)
        {
            var attempt = i + 2;
            steps.Add(new WatchdogStep(attempt, EWatchdogAction.Failover, settings.BackoffBefore(attempt), targets[i]));
        }

        return steps;
    }

    /// <summary>
    ///     Следующие валидные узлы для failover из ранжированного списка автовыбора W06
    ///     (<see cref="BestServerSelector" />): берём порядок W06, исключаем текущий узел,
    ///     ограничиваем количество. Логика отбора узлов не дублируется — она уже применена
    ///     селектором (валидный пинг, не-РФ, известная страна).
    /// </summary>
    public static IReadOnlyList<string> SelectFailoverTargets(BestServerSelection? selection, string? currentIndexId,
        int maxNodes)
    {
        if (selection is null || maxNodes <= 0)
        {
            return [];
        }

        return selection.Ranked
            .Where(candidate => candidate.IndexId.IsNotEmpty())
            .Where(candidate => !string.Equals(candidate.IndexId, currentIndexId, StringComparison.Ordinal))
            .Select(candidate => candidate.IndexId)
            .Take(maxNodes)
            .ToList();
    }
}
