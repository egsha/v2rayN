namespace ServiceLib.Tests.Services;

/// <summary>
///     R2: пять сценариев выбора из задания + границы. Алгоритм проверяется как чистая функция
///     (фикстуры — строки <c>ProfileExItem</c>, без сети и БД).
/// </summary>
public class BestServerSelectorTests
{
    /// <summary>Флаг-эмодзи из ISO-кода (без литералов эмодзи в исходниках).</summary>
    private static string Flag(string iso2)
    {
        var sb = new StringBuilder();
        foreach (var c in iso2.ToUpperInvariant())
        {
            sb.Append(char.ConvertFromUtf32(0x1F1E6 + (c - 'A')));
        }

        return sb.ToString();
    }

    private static string Geo(string iso2, string country) => $"{Flag(iso2)}({country}) 203.0.113.1";

    private static BestServerCandidate Node(string id, int delay, decimal download, string? ipInfo,
        string? remarks = null, decimal upload = 0m)
    {
        return new BestServerCandidate(id, remarks, delay, download, upload, ipInfo);
    }

    // --- Сценарий 1: РФ-узел исключён. ---

    [Test]
    public async Task Select_RussianNodeWithBestSpeed_IsExcluded()
    {
        var selection = BestServerSelector.Select([
            Node("ru-fast", 30, 120m, Geo("RU", "RU")),
            Node("de-slow", 90, 40m, Geo("DE", "Germany")),
        ]);

        await selection.IndexId.Should().BeEqualTo("de-slow");
        await selection.ExcludedRussia.Should().BeEqualTo(1);
        await selection.Outcome.Should().BeEqualTo(EBestServerOutcome.Selected);
    }

    [Test]
    public async Task Select_OnlyRussianNodes_NoEligibleCountry()
    {
        var selection = BestServerSelector.Select([
            Node("ru-1", 20, 100m, Geo("RU", "RU")),
            Node("ru-2", 25, 90m, Geo("RUS", "Russia")),
        ]);

        await selection.IndexId.Should().BeNull();
        await selection.Outcome.Should().BeEqualTo(EBestServerOutcome.NoEligibleCountry);
        await selection.Reason.Should().BeEqualTo(BestServerSelector.ReasonNoEligibleCountry);
        await selection.ExcludedRussia.Should().BeEqualTo(2);
    }

    [Test]
    public async Task Select_RussianNameWithoutGeo_IsExcluded()
    {
        // Гео нет (IPAPI недоступен), но имя однозначно указывает на РФ.
        var selection = BestServerSelector.Select([
            Node("ru-by-name", 20, 100m, "none", "RU-1 Москва"),
            Node("de-1", 60, 30m, "none", $"{Flag("DE")} Frankfurt"),
        ]);

        await selection.IndexId.Should().BeEqualTo("de-1");
        await selection.ExcludedRussia.Should().BeEqualTo(1);
    }

    // --- Сценарий 2: выбирается максимальный throughput (download). ---

    [Test]
    public async Task Select_PicksHighestDownload()
    {
        var selection = BestServerSelector.Select([
            Node("nl", 40, 55m, Geo("NL", "Netherlands")),
            Node("fi", 70, 95m, Geo("FI", "Finland")),
            Node("de", 35, 70m, Geo("DE", "Germany")),
        ]);

        await selection.IndexId.Should().BeEqualTo("fi");
        await selection.Ranked.Count.Should().BeEqualTo(3);
        await selection.Ranked[0].DownloadMBps.Should().BeEqualTo(95m);
        await selection.Ranked[1].DownloadMBps.Should().BeEqualTo(70m);
        await selection.Ranked[2].DownloadMBps.Should().BeEqualTo(55m);
    }

    [Test]
    public async Task Select_UploadDoesNotOverrideHigherDownload()
    {
        // Первичный критерий — download; upload участвует только как тайбрейк при равном download.
        var selection = BestServerSelector.Select([
            Node("de", 40, 60m, Geo("DE", "Germany"), upload: 1m),
            Node("fr", 40, 50m, Geo("FR", "France"), upload: 99m),
        ]);

        await selection.IndexId.Should().BeEqualTo("de");
    }

    [Test]
    public async Task Select_EqualDownload_PicksHigherUpload()
    {
        // ТЗ G-15: при равном download побеждает узел с большим upload (dl → ul → пинг → IndexId).
        var selection = BestServerSelector.Select([
            Node("low-ul", 10, 60m, Geo("DE", "Germany"), upload: 5m),
            Node("high-ul", 90, 60m, Geo("SE", "Sweden"), upload: 40m),
        ]);

        await selection.IndexId.Should().BeEqualTo("high-ul");
        await selection.Ranked[0].UploadMBps.Should().BeEqualTo(40m);
    }

    [Test]
    public async Task Select_EqualDownloadAndUpload_PicksLowerPing()
    {
        // Полное равенство пропускной способности → следующий критерий — пинг.
        var selection = BestServerSelector.Select([
            Node("slow-ping", 180, 60m, Geo("SE", "Sweden"), upload: 10m),
            Node("fast-ping", 25, 60m, Geo("PL", "Poland"), upload: 10m),
        ]);

        await selection.IndexId.Should().BeEqualTo("fast-ping");
    }

    // --- Сценарий 3: при равенстве throughput — меньший пинг. ---

    [Test]
    public async Task Select_EqualDownload_PicksLowerPing()
    {
        var selection = BestServerSelector.Select([
            Node("slow-ping", 180, 60m, Geo("SE", "Sweden")),
            Node("fast-ping", 25, 60m, Geo("PL", "Poland")),
        ]);

        await selection.IndexId.Should().BeEqualTo("fast-ping");
    }

    [Test]
    public async Task Select_EqualDownloadAndPing_DeterministicByIndexId()
    {
        var selection = BestServerSelector.Select([
            Node("b-node", 50, 60m, Geo("DE", "Germany")),
            Node("a-node", 50, 60m, Geo("DE", "Germany")),
        ]);

        // Полное равенство метрик → стабильный порядок по IndexId (воспроизводимость).
        await selection.IndexId.Should().BeEqualTo("a-node");
    }

    // --- Сценарий 4: «страна неизвестна» не выбирается. ---

    [Test]
    public async Task Select_UnknownCountryWithBestSpeed_IsNotSelected()
    {
        var selection = BestServerSelector.Select([
            Node("unknown", 10, 500m, "none", "Server 42"),
            Node("known", 80, 30m, Geo("DE", "Germany")),
        ]);

        await selection.IndexId.Should().BeEqualTo("known");
        await selection.ExcludedUnknownCountry.Should().BeEqualTo(1);
    }

    [Test]
    public async Task Select_OnlyUnknownCountries_NoEligibleCountry()
    {
        var selection = BestServerSelector.Select([
            Node("u1", 10, 500m, "none"),
            Node("u2", 20, 100m, "unknown"),
        ]);

        await selection.IndexId.Should().BeNull();
        await selection.Outcome.Should().BeEqualTo(EBestServerOutcome.NoEligibleCountry);
        await selection.ExcludedUnknownCountry.Should().BeEqualTo(2);
    }

    [Test]
    public async Task Select_UnknownCountryNodeIsKeptInRankedListOnlyWhenEligible()
    {
        var selection = BestServerSelector.Select([Node("u1", 10, 500m, "none")]);

        await selection.Ranked.Count.Should().BeEqualTo(0);
        await selection.ExcludedUnknownCountry.Should().BeEqualTo(1);
    }

    // --- Сценарий 5: нет валидных узлов — понятное поведение без падения. ---

    [Test]
    public async Task Select_NoValidPing_ReturnsNoSelectionWithoutThrowing()
    {
        var selection = BestServerSelector.Select([
            Node("dead-1", 0, 0m, Geo("DE", "Germany")),
            Node("dead-2", -1, 0m, Geo("FR", "France")),
        ]);

        await selection.IndexId.Should().BeNull();
        await selection.Outcome.Should().BeEqualTo(EBestServerOutcome.NoValidPing);
        await selection.Reason.Should().BeEqualTo(BestServerSelector.ReasonNoValidPing);
        await selection.ExcludedInvalidPing.Should().BeEqualTo(2);
    }

    [Test]
    public async Task Select_EmptyList_NoCandidates()
    {
        var selection = BestServerSelector.Select([]);

        await selection.IndexId.Should().BeNull();
        await selection.Outcome.Should().BeEqualTo(EBestServerOutcome.NoCandidates);
    }

    [Test]
    public async Task Select_NullList_NoCandidates()
    {
        var selection = BestServerSelector.Select(null);

        await selection.IndexId.Should().BeNull();
        await selection.Outcome.Should().BeEqualTo(EBestServerOutcome.NoCandidates);
    }

    [Test]
    public async Task Select_ZeroDownloadButValidPing_IsSelectableAsLastResort()
    {
        // Download не измерился (таймаут замера), но узел жив: он лучше, чем «ничего не выбрано».
        var selection = BestServerSelector.Select([Node("alive", 42, 0m, Geo("DE", "Germany"))]);

        await selection.IndexId.Should().BeEqualTo("alive");
        await selection.Outcome.Should().BeEqualTo(EBestServerOutcome.Selected);
    }

    [Test]
    public async Task Select_ZeroDownloadNode_LosesToAnyMeasuredNode()
    {
        var selection = BestServerSelector.Select([
            Node("zero", 10, 0m, Geo("DE", "Germany")),
            Node("measured", 300, 0.1m, Geo("FR", "France")),
        ]);

        await selection.IndexId.Should().BeEqualTo("measured");
    }

    [Test]
    public async Task Select_CandidateCountry_IsExposedFromClassifier()
    {
        var node = Node("x", 10, 1m, Geo("RU", "RU"));

        await node.Country.Should().BeEqualTo(ENodeCountry.Russia);
    }
}
