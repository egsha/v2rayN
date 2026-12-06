namespace ServiceLib.Services;

/// <summary>
///     Хук R3: после успешного обновления подписки запустить фоновый тест всех серверов.
///     Не блокирует UI: прогон идёт в <see cref="SpeedtestBatchQueue" />, прогресс и результаты
///     приходят событиями. Повторное обновление подписки отменяет предыдущий прогон и стартует новый.
/// </summary>
public static class SubscriptionSpeedtestTrigger
{
    private static readonly Lazy<SpeedtestBatchQueue> _queue = new(() => new SpeedtestBatchQueue(new NetworkSpeedtestProbe()));

    public static SpeedtestBatchQueue Queue => _queue.Value;

    /// <summary>
    ///     Запустить прогон, если он включён в настройках. Возвращает <c>true</c>, если прогон стартовал.
    ///     Исключения наружу не выходят: сбой авто-теста не должен ломать обновление подписки.
    /// </summary>
    public static async Task<bool> TryStartAsync(string? subId = null)
    {
        try
        {
            var speedTest = ConfigTextHandler.Config.SpeedTestItem;
            if (speedTest?.AutoTestAfterSubscriptionUpdate == false)
            {
                return false;
            }

            var items = await ConfigDbQuery.ProfileItems(subId ?? ConfigTextHandler.Config.SubIndexId);
            var targets = BuildTargets(items);
            if (targets.Count == 0)
            {
                return false;
            }

            var options = BuildOptions(speedTest);
            Logging.SaveLog($"SubscriptionSpeedtestTrigger: start {targets.Count} servers, concurrency {options.MaxConcurrency}, node timeout {options.NodeTimeout.TotalSeconds:0}s");
            _ = RunAndSelectAsync(targets, options);
            return true;
        }
        catch (Exception ex)
        {
            Logging.SaveLog("SubscriptionSpeedtestTrigger: failed to start", ex);
            return false;
        }
    }

    /// <summary>
    ///     Прогон + автовыбор R2. Автовыбор запускается только по завершённому прогону: если прогон
    ///     отменён повторным обновлением подписки, данные неполные и выбирать по ним нельзя.
    /// </summary>
    private static async Task RunAndSelectAsync(List<SpeedtestTarget> targets, SpeedtestBatchOptions options)
    {
        var progress = await Queue.RunAsync(targets, options);
        if (!progress.IsFinished)
        {
            Logging.SaveLog($"SubscriptionSpeedtestTrigger: run interrupted ({progress.Done}/{progress.Total}), auto-select skipped");
            return;
        }

        await BestServerAutoSelectRunner.TryRunAsync(AutoSelectTrigger.AfterSpeedtest);
    }

    /// <summary>Серверы, которые вообще имеет смысл тестировать (та же выборка, что у Mixedtest).</summary>
    public static List<SpeedtestTarget> BuildTargets(IEnumerable<ProfileItem>? items)
    {
        if (items is null)
        {
            return [];
        }

        return items
            .Where(it => it.IndexId.IsNotEmpty()
                         && !it.ConfigType.IsGroupType()
                         && it.ConfigType != EConfigType.Custom
                         && (it.ConfigType.IsComplexType() || it.Port > 0))
            .Select(it => new SpeedtestTarget(it.IndexId!, it.Remarks))
            .ToList();
    }

    /// <summary>Параметры прогона из конфигурации: параллелизм и таймаут узла ограничены сверху.</summary>
    public static SpeedtestBatchOptions BuildOptions(SpeedTestItem? speedTest)
    {
        var concurrency = Math.Clamp(speedTest?.AutoTestConcurrency ?? Global.SpeedTestAutoConcurrencyDefault,
            1, Global.SpeedTestAutoConcurrencyMax);
        var timeoutSeconds = Math.Clamp(
            speedTest?.AutoTestNodeTimeoutSeconds ?? Global.SpeedTestAutoNodeTimeoutSecondsDefault,
            Global.SpeedTestAutoNodeTimeoutSecondsMin, Global.SpeedTestAutoNodeTimeoutSecondsMax);

        return new SpeedtestBatchOptions
        {
            MaxConcurrency = concurrency,
            NodeTimeout = TimeSpan.FromSeconds(timeoutSeconds),
            Download = true,
            Upload = true,
            // R2: страна нужна автовыбору — собираем всегда, независимо от колонки «IP/страна» (G-08).
            CollectCountry = true,
        };
    }
}
