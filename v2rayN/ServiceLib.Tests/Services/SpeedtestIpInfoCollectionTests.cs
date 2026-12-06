using ServiceLib.ViewModels;

namespace ServiceLib.Tests.Services;

/// <summary>
///     G-08 (<c>docs/design-review.md</c> §4): сбор гео-признака страны — вход алгоритма автовыбора (R2),
///     а не отображения. <c>UiItem.HideColumnIpInfo</c> управляет только видимостью колонки «IP/страна»
///     и не должен влиять ни на сбор страны, ни на выбор узла.
///     Сеть не нужна: вместо IPAPI — фикстура <see cref="ISpeedtestIpInfoProbe" />.
/// </summary>
public class SpeedtestIpInfoCollectionTests
{
    private const string GermanyIpInfo = "(Germany) 203.0.113.7";
    private const int TestPort = 38080;

    [Test]
    public async Task HiddenIpInfoColumn_StillCollectsCountryAndAutoSelectUsesIt()
    {
        var indexId = NewIndexId();
        var probe = new FixtureIpInfoProbe(GermanyIpInfo);
        var ui = new List<SpeedTestResult>();

        await CollectAsync(NewConfig(hideColumnIpInfo: true), probe, indexId, 42, ui);

        var ipInfo = await GetIpInfoAsync(indexId);
        await ipInfo.Should().BeEqualTo(GermanyIpInfo);
        await probe.CallCount.Should().BeEqualTo(1);
        // Гео спрашивается через SOCKS-порт именно этого узла.
        await probe.LastPort.Should().BeEqualTo(TestPort);
        // UI-модель тоже получает собранное значение (видимость колонки — дело вида, не данных).
        await ui.Count.Should().BeEqualTo(1);
        await ui[0].IpInfo.Should().BeEqualTo(GermanyIpInfo);

        // Автовыбор видит собранную страну: узел не РФ и с валидным пингом — выбирается.
        var selection = BestServerSelector.Select([Candidate(indexId, ipInfo)]);
        await selection.Outcome.Should().BeEqualTo(EBestServerOutcome.Selected);
        await selection.IndexId.Should().BeEqualTo(indexId);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CountryCollection_DoesNotDependOnColumnVisibility(bool hideColumnIpInfo)
    {
        var indexId = NewIndexId();
        var probe = new FixtureIpInfoProbe(GermanyIpInfo);

        await CollectAsync(NewConfig(hideColumnIpInfo), probe, indexId, 42, []);

        // Оба значения флага дают одинаковый результат: сбор состоялся, страна записана.
        await probe.CallCount.Should().BeEqualTo(1);
        await (await GetIpInfoAsync(indexId)).Should().BeEqualTo(GermanyIpInfo);
    }

    [Test]
    public async Task GeoFailure_LeavesCountryUnknownAndAutoSelectDoesNotPickTheNodeSilently()
    {
        var indexId = NewIndexId();
        // IPAPI недоступен/пустой IPAPIUrl → GetIPInfo возвращает null.
        var probe = new FixtureIpInfoProbe(null);

        await CollectAsync(NewConfig(hideColumnIpInfo: true), probe, indexId, 42, []);

        var ipInfo = await GetIpInfoAsync(indexId);
        await ipInfo.Should().BeEqualTo(Global.None);

        var candidates = new[] { Candidate(indexId, ipInfo, remarks: "node-1") };
        var selection = BestServerSelector.Select(candidates);
        await selection.HasSelection.Should().BeFalse();
        await selection.Outcome.Should().BeEqualTo(EBestServerOutcome.NoEligibleCountry);
        await selection.Reason.Should().BeEqualTo(BestServerSelector.ReasonNoEligibleCountry);
        await selection.ExcludedUnknownCountry.Should().BeEqualTo(1);

        // Политика автовыбора не переключает узел на «страна неизвестна».
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(candidates, "previous-node", null, true));
        await decision.ShouldApply.Should().BeFalse();
        await decision.Detail.Should().BeEqualTo(BestServerSelector.ReasonNoEligibleCountry);

        // И отказ не «молчит»: текст уведомления показывает счётчики отсева.
        var notice = ProfilesViewModel.BuildAutoSelectNotice(new AutoSelectApplyResult(
            AutoSelectTrigger.AfterSpeedtest, false, "previous-node", null, decision.Detail, selection));
        await notice.Should().BeEqualTo(string.Format(ResUI.AutoSelectNoEligibleCountry, 0, 1, 0));
    }

    [Test]
    public async Task CountryFromNameIsStillUsable_WhenGeoIsUnknown()
    {
        var indexId = NewIndexId();
        var probe = new FixtureIpInfoProbe(null);

        await CollectAsync(NewConfig(hideColumnIpInfo: false), probe, indexId, 42, []);
        var ipInfo = await GetIpInfoAsync(indexId);

        // Гео нет, но страна однозначна по имени (флаг в псевдониме) — автовыбор продолжает работать.
        var selection = BestServerSelector.Select([Candidate(indexId, ipInfo, $"{NodeCountryClassifier.RussiaFlag} node")]);
        await selection.Outcome.Should().BeEqualTo(EBestServerOutcome.NoEligibleCountry);
        await selection.ExcludedRussia.Should().BeEqualTo(1);

        var germanFlag = char.ConvertFromUtf32(0x1F1E9) + char.ConvertFromUtf32(0x1F1EA);
        var byName = BestServerSelector.Select([Candidate(indexId, ipInfo, $"{germanFlag} node")]);
        await byName.Outcome.Should().BeEqualTo(EBestServerOutcome.Selected);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task NoPing_DoesNotSpendAnIpInfoRequest(int responseTime)
    {
        var indexId = NewIndexId();
        var probe = new FixtureIpInfoProbe(GermanyIpInfo);
        var ui = new List<SpeedTestResult>();

        await CollectAsync(NewConfig(hideColumnIpInfo: false), probe, indexId, responseTime, ui);

        // Узел не ответил — лишнего GET к IPAPI нет.
        await probe.CallCount.Should().BeEqualTo(0);
        await ui.Count.Should().BeEqualTo(1);
        await ui[0].IpInfo.Should().BeEqualTo(ResUI.SpeedtestingSkip);
        await (await GetIpInfoAsync(indexId)).Should().BeNull();
    }

    #region helpers

    private static string NewIndexId() => Guid.NewGuid().ToString();

    private static Config NewConfig(bool hideColumnIpInfo) => new()
    {
        SpeedTestItem = new SpeedTestItem(),
        UiItem = new UIItem { HideColumnIpInfo = hideColumnIpInfo },
    };

    private static BestServerCandidate Candidate(string indexId, string? ipInfo, string remarks = "node-1") =>
        new(indexId, remarks, 42, 10m, 0m, ipInfo);

    private static async Task CollectAsync(Config config, ISpeedtestIpInfoProbe probe, string indexId,
        int responseTime, List<SpeedTestResult> ui)
    {
        var service = new SpeedtestService(config, result =>
        {
            ui.Add(result);
            return Task.CompletedTask;
        }, probe);

        var item = new ServerTestItem { IndexId = indexId, Port = TestPort, AllowTest = true };
        await service.CollectIpInfoAsync(item, responseTime, CancellationToken.None);
    }

    private static async Task<string?> GetIpInfoAsync(string indexId) =>
        (await ProfileExManager.Instance.GetProfileExs()).FirstOrDefault(t => t.IndexId == indexId)?.IpInfo;

    /// <summary>Фикстура вместо сети: отдаёт заранее заданный ответ IPAPI и считает вызовы.</summary>
    private sealed class FixtureIpInfoProbe(string? ipInfo) : ISpeedtestIpInfoProbe
    {
        public int CallCount { get; private set; }

        public int LastPort { get; private set; }

        public Task<string?> TryGetIpInfoAsync(int localSocksPort, CancellationToken ct = default)
        {
            CallCount++;
            LastPort = localSocksPort;
            return Task.FromResult(ipInfo);
        }
    }

    #endregion helpers
}
