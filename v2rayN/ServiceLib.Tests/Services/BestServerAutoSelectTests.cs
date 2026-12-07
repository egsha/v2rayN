namespace ServiceLib.Tests.Services;

/// <summary>
///     R2: политика автовыбора поверх селектора — приоритет ручного выбора, исчезнувшие узлы,
///     отсутствие лишних переключений. Чистая логика, без БД и сети.
/// </summary>
public class BestServerAutoSelectTests
{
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
        string? remarks = null)
    {
        return new BestServerCandidate(id, remarks, delay, download, 0m, ipInfo);
    }

    private static IReadOnlyList<BestServerCandidate> TwoNodes()
    {
        return
        [
            Node("fast", 40, 90m, Geo("DE", "Germany")),
            Node("slow", 120, 20m, Geo("FR", "France")),
        ];
    }

    [Test]
    public async Task Decide_Disabled_Skips()
    {
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(TwoNodes(), "slow", null, false));

        await decision.ShouldApply.Should().BeFalse();
        await decision.SkipReason.Should().BeEqualTo(EAutoSelectSkipReason.Disabled);
        await decision.Detail.Should().BeEqualTo(BestServerAutoSelect.ReasonDisabled);
    }

    [Test]
    public async Task Decide_ManualChoiceThatStillExists_IsNotOverwritten()
    {
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(
            TwoNodes(), "slow", "slow", true, ["fast", "slow"]));

        await decision.ShouldApply.Should().BeFalse();
        await decision.SkipReason.Should().BeEqualTo(EAutoSelectSkipReason.ManualChoice);
        await decision.ClearManualPin.Should().BeFalse();
        await decision.Detail.Should().BeEqualTo(BestServerAutoSelect.ReasonManualChoice);
    }

    [Test]
    public async Task Decide_ManualChoiceEvenBetterNodeExists_IsNotOverwritten()
    {
        // «Ручной выбор имеет приоритет и не перезатирается» — даже если автовыбор нашёл быстрее.
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(
            TwoNodes(), "slow", "slow", true, ["fast", "slow"]));

        await decision.SelectedIndexId.Should().BeNull();
        await decision.ShouldApply.Should().BeFalse();
    }

    [Test]
    public async Task Decide_ManualChoiceVanished_ClearsPinAndApplies()
    {
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(
            TwoNodes(), "removed", "removed", true, ["fast", "slow"]));

        await decision.ClearManualPin.Should().BeTrue();
        await decision.ShouldApply.Should().BeTrue();
        await decision.SelectedIndexId.Should().BeEqualTo("fast");
    }

    [Test]
    public async Task Decide_ManualChoiceWithoutProfileList_IsTreatedAsAlive()
    {
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(TwoNodes(), "slow", "slow", true));

        await decision.SkipReason.Should().BeEqualTo(EAutoSelectSkipReason.ManualChoice);
    }

    [Test]
    public async Task Decide_BestAlreadyCurrent_NoChange()
    {
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(TwoNodes(), "fast", null, true));

        await decision.ShouldApply.Should().BeFalse();
        await decision.Detail.Should().BeEqualTo(BestServerAutoSelect.ReasonAlreadyBest);
        await decision.SelectedIndexId.Should().BeEqualTo("fast");
    }

    [Test]
    public async Task Decide_BetterNodeFound_Applies()
    {
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(TwoNodes(), "slow", null, true));

        await decision.ShouldApply.Should().BeTrue();
        await decision.SelectedIndexId.Should().BeEqualTo("fast");
        await decision.SkipReason.Should().BeEqualTo(EAutoSelectSkipReason.None);
    }

    [Test]
    public async Task Decide_NoCandidates_NoSelectionAndNoThrow()
    {
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest([], "slow", null, true));

        await decision.ShouldApply.Should().BeFalse();
        await decision.HasSelection.Should().BeFalse();
        await decision.Detail.Should().BeEqualTo(BestServerSelector.ReasonNoCandidates);
    }

    [Test]
    public async Task Decide_OnlyRussianNodes_NoSelection()
    {
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(
            [Node("ru", 20, 200m, Geo("RU", "RU"))], "ru", null, true));

        await decision.ShouldApply.Should().BeFalse();
        await decision.Detail.Should().BeEqualTo(BestServerSelector.ReasonNoEligibleCountry);
        await decision.Selection!.ExcludedRussia.Should().BeEqualTo(1);
    }

    [Test]
    public async Task Decide_ManualPinCleared_WhenOnlyRussianNodesRemain()
    {
        // Ручной узел исчез, а валидных не-РФ узлов нет: фиксация снимается, но выбор не меняется.
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(
            [Node("ru", 20, 200m, Geo("RU", "RU"))], "removed", "removed", true, ["ru"]));

        await decision.ClearManualPin.Should().BeTrue();
        await decision.ShouldApply.Should().BeFalse();
    }

    [Test]
    public async Task Decide_AfterManualSpeedtest_ManualPinIsRespected()
    {
        // G-15: ручной speed-тест из UI не перетирает ручную фиксацию — та же семантика, что startup/retest.
        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(
            TwoNodes(), "slow", "slow", true, ["fast", "slow"]));

        await decision.ShouldApply.Should().BeFalse();
        await decision.SkipReason.Should().BeEqualTo(EAutoSelectSkipReason.ManualChoice);
    }

    [Test]
    public async Task Decide_AfterManualSpeedtest_WithoutPinPicksFastestNonRussian()
    {
        // G-15: без ручной фиксации тот же автовыбор, что и после обновления подписки:
        // dl_mbps ↓, при равенстве dl — ul_mbps ↓ (тайбрейк карточки), затем пинг/IndexId.
        var candidates = new[]
        {
            Node("ru-fast", 10, 500m, Geo("RU", "RU")),
            Node("de-fast", 60, 120m, Geo("DE", "Germany")),
            Node("fr-slow", 40, 80m, Geo("FR", "France")),
        };

        var decision = BestServerAutoSelect.Decide(new AutoSelectRequest(
            candidates, "fr-slow", null, true, ["ru-fast", "de-fast", "fr-slow"]));

        await decision.ShouldApply.Should().BeTrue();
        await decision.SelectedIndexId.Should().BeEqualTo("de-fast");
    }
}
