namespace ServiceLib.Services;

/// <summary>
///     Кандидат автовыбора R2: строка результата теста (<c>ProfileExItem</c>) + имя узла
///     (<c>ProfileItem.Remarks</c>). Сеть и БД не нужны — это чистые данные для алгоритма.
/// </summary>
/// <param name="IndexId">Идентификатор профиля (то, что пишется в <c>Config.IndexId</c>).</param>
/// <param name="Remarks">Имя узла из подписки (второй источник признака страны).</param>
/// <param name="DelayMs">Пинг, мс; <c>&lt;= 0</c> — узел не отвечает (невалиден).</param>
/// <param name="DownloadMBps">Download, МБ/с (хранение, R-06).</param>
/// <param name="UploadMBps">Upload, МБ/с — тайбрейк при равном download (ТЗ G-15: dl → ul).</param>
/// <param name="IpInfo">Строка гео-признака из IPAPI (<c>🇩🇪(Germany) 1.2.3.4</c>) или <c>none</c>.</param>
public sealed record BestServerCandidate(
    string IndexId,
    string? Remarks,
    int DelayMs,
    decimal DownloadMBps,
    decimal UploadMBps,
    string? IpInfo)
{
    /// <summary>Класс страны по документированным правилам (см. <see cref="NodeCountryClassifier" />).</summary>
    public ENodeCountry Country => NodeCountryClassifier.Classify(Remarks, IpInfo);

    /// <summary>Валидность узла — по пингу (требование R2).</summary>
    public bool HasValidPing => DelayMs > 0;
}

/// <summary>Исход автовыбора. Код (а не текст) — чтобы UI/лог/тесты говорили одинаково.</summary>
public enum EBestServerOutcome
{
    /// <summary>Выбран узел.</summary>
    Selected = 0,

    /// <summary>Список кандидатов пуст (нет профилей/результатов теста).</summary>
    NoCandidates = 1,

    /// <summary>Ни один узел не ответил на пинг.</summary>
    NoValidPing = 2,

    /// <summary>Все валидные узлы — РФ или с неизвестной страной (автовыбор их не берёт).</summary>
    NoEligibleCountry = 3
}

/// <summary>Результат отбора: выбранный узел + ранжированный список + счётчики отсева (для лога/отчёта).</summary>
public sealed record BestServerSelection(
    string? IndexId,
    EBestServerOutcome Outcome,
    string Reason,
    IReadOnlyList<BestServerCandidate> Ranked,
    int ExcludedInvalidPing,
    int ExcludedRussia,
    int ExcludedUnknownCountry)
{
    public bool HasSelection => IndexId.IsNotEmpty();
}

/// <summary>
///     Авто-выбор лучшего не-РФ сервера (R2). Алгоритм — чистая функция от данных теста:
///     <list type="number">
///         <item>(а) валидность — пинг <c>&gt; 0</c> (узел ответил);</item>
///         <item>(б) страна — не РФ и не «неизвестна» (<see cref="NodeCountryClassifier" />);</item>
///         <item>
///             (в) максимум throughput: download, при равенстве — upload; при полном равенстве
///             скорости — меньше пинг, затем стабильный порядок по <c>IndexId</c>
///             (процедура воспроизводима побитово).
///         </item>
///     </list>
///     Повторяемая процедура описана в <c>docs/reports/05-autoselect.md</c> §3.
/// </summary>
public static class BestServerSelector
{
    public const string ReasonSelected = "selected";
    public const string ReasonNoCandidates = "no_candidates";
    public const string ReasonNoValidPing = "no_valid_ping";
    public const string ReasonNoEligibleCountry = "no_eligible_country";

    /// <summary>Отобрать лучший узел. Никогда не бросает: пустой список — штатный исход.</summary>
    public static BestServerSelection Select(IEnumerable<BestServerCandidate>? candidates)
    {
        var all = candidates?.Where(t => t is not null).ToList() ?? [];
        if (all.Count == 0)
        {
            return new(null, EBestServerOutcome.NoCandidates, ReasonNoCandidates, [], 0, 0, 0);
        }

        var invalidPing = 0;
        var russia = 0;
        var unknownCountry = 0;
        var eligible = new List<BestServerCandidate>(all.Count);

        foreach (var item in all)
        {
            if (!item.HasValidPing)
            {
                invalidPing++;
                continue;
            }

            switch (item.Country)
            {
                case ENodeCountry.Russia:
                    // РФ исключается из автовыбора, но остаётся в подписке (требование задания).
                    russia++;
                    continue;

                case ENodeCountry.Unknown:
                    // «Страна неизвестна» — не выбираем автоматически (консервативно).
                    unknownCountry++;
                    continue;

                default:
                    eligible.Add(item);
                    break;
            }
        }

        if (eligible.Count == 0)
        {
            var outcome = invalidPing == all.Count
                ? EBestServerOutcome.NoValidPing
                : EBestServerOutcome.NoEligibleCountry;
            var reason = outcome == EBestServerOutcome.NoValidPing ? ReasonNoValidPing : ReasonNoEligibleCountry;
            return new(null, outcome, reason, [], invalidPing, russia, unknownCountry);
        }

        eligible.Sort(RankingComparer.Instance);
        return new(eligible[0].IndexId, EBestServerOutcome.Selected, ReasonSelected, eligible, invalidPing, russia,
            unknownCountry);
    }

    /// <summary>
    ///     Порядок ранжирования: download по убыванию → upload по убыванию (тайбрейк, ТЗ G-15) →
    ///     пинг по возрастанию → <c>IndexId</c> по возрастанию.
    ///     Последний критерий нужен только для детерминизма при полном равенстве метрик.
    /// </summary>
    private sealed class RankingComparer : IComparer<BestServerCandidate>
    {
        public static readonly RankingComparer Instance = new();

        public int Compare(BestServerCandidate? x, BestServerCandidate? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return 1;
            }

            if (y is null)
            {
                return -1;
            }

            var bySpeed = y.DownloadMBps.CompareTo(x.DownloadMBps);
            if (bySpeed != 0)
            {
                return bySpeed;
            }

            var byUpload = y.UploadMBps.CompareTo(x.UploadMBps);
            if (byUpload != 0)
            {
                return byUpload;
            }

            var byPing = x.DelayMs.CompareTo(y.DelayMs);
            if (byPing != 0)
            {
                return byPing;
            }

            return string.CompareOrdinal(x.IndexId, y.IndexId);
        }
    }
}
