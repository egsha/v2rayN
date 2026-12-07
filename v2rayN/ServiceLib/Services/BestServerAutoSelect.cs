namespace ServiceLib.Services;

/// <summary>Почему автовыбор не применил результат (код для лога/UI).</summary>
public enum EAutoSelectSkipReason
{
    None = 0,

    /// <summary>Автовыбор выключен настройкой (<c>AutoSelectItem.Enabled = false</c>).</summary>
    Disabled = 1,

    /// <summary>Пользователь выбрал узел вручную, и он ещё в подписке — не перезатираем.</summary>
    ManualChoice = 2
}

/// <summary>Вход политики автовыбора: данные теста + состояние выбора (без БД и сети).</summary>
/// <param name="Candidates">Все узлы с результатами теста.</param>
/// <param name="CurrentIndexId">Текущий узел (<c>Config.IndexId</c>).</param>
/// <param name="ManualIndexId">Узел, выбранный пользователем вручную (если есть).</param>
/// <param name="Enabled">Автовыбор разрешён настройкой.</param>
/// <param name="ExistingIndexIds">
///     Узлы, реально существующие в подписке. Нужны, чтобы отличить «ручной выбор жив» от
///     «узел исчез после обновления подписки». <c>null</c> — проверить невозможно, считаем живым.
/// </param>
public sealed record AutoSelectRequest(
    IReadOnlyList<BestServerCandidate> Candidates,
    string? CurrentIndexId,
    string? ManualIndexId,
    bool Enabled,
    IReadOnlyCollection<string>? ExistingIndexIds = null);

/// <summary>Решение политики автовыбора.</summary>
public sealed record AutoSelectDecision(
    bool ShouldApply,
    string? SelectedIndexId,
    EAutoSelectSkipReason SkipReason,
    bool ClearManualPin,
    string Detail,
    BestServerSelection Selection)
{
    public bool HasSelection => SelectedIndexId.IsNotEmpty();
}

/// <summary>
///     Политика R2 поверх <see cref="BestServerSelector" />: приоритет ручного выбора, учёт исчезнувших
///     узлов, отсутствие изменений, если лучший узел уже выбран. Чистая функция — вся сеть/БД снаружи.
/// </summary>
public static class BestServerAutoSelect
{
    public const string ReasonDisabled = "disabled";
    public const string ReasonManualChoice = "manual_choice";
    public const string ReasonAlreadyBest = "already_best";

    public static AutoSelectDecision Decide(AutoSelectRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var selection = BestServerSelector.Select(request.Candidates);

        if (!request.Enabled)
        {
            return new(false, null, EAutoSelectSkipReason.Disabled, false, ReasonDisabled, selection);
        }

        var clearManualPin = false;
        if (request.ManualIndexId.IsNotEmpty())
        {
            var manualExists = request.ExistingIndexIds is null
                               || request.ExistingIndexIds.Contains(request.ManualIndexId!);
            if (manualExists)
            {
                // R2: ручной выбор пользователя имеет приоритет и не перезаписывается.
                return new(false, null, EAutoSelectSkipReason.ManualChoice, false, ReasonManualChoice, selection);
            }

            // Узел исчез (например, после обновления подписки) — фиксация больше не актуальна.
            clearManualPin = true;
        }

        if (!selection.HasSelection)
        {
            return new(false, null, EAutoSelectSkipReason.None, clearManualPin, selection.Reason, selection);
        }

        if (selection.IndexId == request.CurrentIndexId)
        {
            return new(false, selection.IndexId, EAutoSelectSkipReason.None, clearManualPin, ReasonAlreadyBest,
                selection);
        }

        return new(true, selection.IndexId, EAutoSelectSkipReason.None, clearManualPin, selection.Reason, selection);
    }
}

/// <summary>Результат прогона автовыбора (для лога, UI-уведомления и события).</summary>
public sealed record AutoSelectApplyResult(
    string Trigger,
    bool ConfigChanged,
    string? PreviousIndexId,
    string? SelectedIndexId,
    string Detail,
    BestServerSelection? Selection)
{
    public bool HasSelection => SelectedIndexId.IsNotEmpty();
}

/// <summary>
///     Точки запуска автовыбора (значения попадают в лог и в <see cref="AutoSelectApplyResult.Trigger" />).
/// </summary>
public static class AutoSelectTrigger
{
    /// <summary>Старт приложения: выбор по сохранённым результатам прошлых прогонов, без сети.</summary>
    public const string Startup = "startup";

    /// <summary>Завершение фонового прогона после обновления подписки.</summary>
    public const string AfterSpeedtest = "after-speedtest";

    /// <summary>Явная команда пользователя «автовыбор сейчас» (снимает ручную фиксацию).</summary>
    public const string Manual = "manual";

    /// <summary>
    ///     G-15: завершение РУЧНОГО speed-теста из UI (кнопки «Скорость»/«Mixed» в списке серверов) —
    ///     тот же автовыбор, что и после обновления подписки, но со своим маркером в логе.
    ///     Ручную фиксацию узла (<c>AutoSelectItem.ManualIndexId</c>) не перетирает (R2).
    /// </summary>
    public const string ManualSpeedtest = "manual-speedtest";

    /// <summary>Периодический ре-тест watchdog (R6): расписание, а не обновление подписки.</summary>
    public const string PeriodicRetest = "periodic-retest";
}

/// <summary>
///     Сбор кандидатов автовыбора — один источник для W06 (выбор при старте/после теста) и
///     для failover watchdog (R6). Сеть не нужна: профили из БД + уже собранные результаты тестов.
/// </summary>
/// <param name="Candidates">Все узлы подписки с метриками (пинг/скорость/страна), как их видит W06.</param>
/// <param name="Profiles">Профили подписки (для сверки «узел ещё существует»).</param>
/// <param name="KnownIndexIds">Существующие узлы — чтобы отличить живой ручной выбор от исчезнувшего.</param>
public sealed record BestServerCandidateSet(
    IReadOnlyList<BestServerCandidate> Candidates,
    IReadOnlyList<ProfileItem> Profiles,
    IReadOnlyCollection<string> KnownIndexIds);

/// <summary>Сбор кандидатов для автовыбора и failover: без сети, только БД приложения.</summary>
public static class BestServerCandidateCollector
{
    /// <summary>Прочитать профили подписки и их результаты тестов.</summary>
    public static async Task<BestServerCandidateSet> CollectAsync(string? subId = null)
    {
        var profiles = await ConfigDbQuery.ProfileItems(subId ?? ConfigTextHandler.Config.SubIndexId) ?? [];
        var metrics = (await ProfileExManager.Instance.GetProfileExs())
            .GroupBy(t => t.IndexId)
            .ToDictionary(g => g.Key, g => g.First());

        var candidates = new List<BestServerCandidate>(profiles.Count);
        foreach (var profile in profiles)
        {
            if (profile.IndexId.IsNullOrEmpty()
                || profile.ConfigType == EConfigType.Custom
                || profile.ConfigType.IsGroupType())
            {
                continue;
            }

            metrics.TryGetValue(profile.IndexId, out var ex);
            candidates.Add(new BestServerCandidate(
                profile.IndexId,
                profile.Remarks,
                ex?.Delay ?? 0,
                ex?.Speed ?? 0m,
                ex?.SpeedUp ?? 0m,
                ex?.IpInfo));
        }

        var knownIds = profiles.Select(t => t.IndexId).Where(t => t.IsNotEmpty()).ToHashSet(StringComparer.Ordinal);
        return new BestServerCandidateSet(candidates, profiles, knownIds);
    }
}

/// <summary>
///     Применение автовыбора к реальному состоянию приложения: читает профили и результаты теста,
///     вызывает чистую политику и (если нужно) переключает <c>Config.IndexId</c>.
///     Ошибки не выходят наружу: автовыбор не должен ломать обновление подписки или старт.
/// </summary>
public static class BestServerAutoSelectRunner
{
    private static readonly string _tag = "BestServerAutoSelect";

    /// <summary>Выбрать лучший не-РФ узел и, если нужно, сделать его текущим. Никогда не бросает.</summary>
    public static async Task<AutoSelectApplyResult> TryRunAsync(string trigger, CancellationToken ct = default)
    {
        var config = ConfigTextHandler.Config;
        var previous = config.IndexId;

        try
        {
            var auto = config.AutoSelectItem ??= new AutoSelectItem();
            var collected = await BestServerCandidateCollector.CollectAsync(config.SubIndexId);

            var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(
                collected.Candidates,
                previous,
                auto.ManualIndexId,
                auto.IsEnabled,
                collected.KnownIndexIds));

            var configChanged = false;

            if (decision.ClearManualPin)
            {
                auto.ManualIndexId = null;
                configChanged = true;
            }

            if (decision.HasSelection
                && (decision.ShouldApply || decision.SelectedIndexId == previous))
            {
                if (auto.LastAutoIndexId != decision.SelectedIndexId
                    || auto.LastAutoReason != decision.Detail)
                {
                    auto.LastAutoIndexId = decision.SelectedIndexId;
                    auto.LastAutoReason = decision.Detail;
                    configChanged = true;
                }
            }

            if (decision.ShouldApply && decision.SelectedIndexId.IsNotEmpty())
            {
                // SetDefaultServerIndex сам сохраняет конфиг (и переносит старый узел в PreIndexId).
                await ConfigTextHandler.SetDefaultServerIndex(decision.SelectedIndexId);
                configChanged = true;
            }
            else if (configChanged)
            {
                await ConfigTextHandler.SaveConfig();
            }

            var result = new AutoSelectApplyResult(
                trigger,
                decision.ShouldApply,
                previous,
                decision.SelectedIndexId,
                decision.Detail,
                decision.Selection);

            Logging.SaveLog($"{_tag}: trigger={trigger} applied={decision.ShouldApply} " +
                            $"skipped={decision.SkipReason} detail={decision.Detail} " +
                            $"previous={previous} selected={decision.SelectedIndexId} " +
                            $"eligible={decision.Selection.Ranked.Count} " +
                            $"ru={decision.Selection.ExcludedRussia} " +
                            $"unknown={decision.Selection.ExcludedUnknownCountry} " +
                            $"no-ping={decision.Selection.ExcludedInvalidPing}");

            if (configChanged)
            {
                AppEvents.AutoSelectApplied.Publish(result);
            }
            else if (decision.Selection.Outcome == EBestServerOutcome.NoEligibleCountry)
            {
                // G-08: отказ «нет узла с определённой страной» тоже публикуем — иначе после фонового
                // теста автовыбор «молча ничего не делает»: ни уведомления, ни строки в UI.
                AppEvents.AutoSelectApplied.Publish(result);
            }

            return result;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: trigger={trigger} failed", ex);
            return new AutoSelectApplyResult(trigger, false, previous, null, "failed", null);
        }
    }
}
