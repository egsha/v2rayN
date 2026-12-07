namespace ServiceLib.Tests.Services;

/// <summary>
///     G-15: ручной speed-тест из UI завершается автовыбором (R2) — но только если прогон дошёл
///     до конца и реально мерил пропускную способность. Ping-тесты и Stop/Esc автовыбор не запускают.
/// </summary>
public class ManualSpeedtestAutoSelectTests
{
    [Test]
    [Arguments(ESpeedActionType.Speedtest)]
    [Arguments(ESpeedActionType.Mixedtest)]
    public async Task FinishedThroughputRun_ShouldAutoSelect(ESpeedActionType actionType)
    {
        var result = new SpeedtestRunResult(actionType, 12, true, false);

        await ManualSpeedtestAutoSelect.ShouldAutoSelect(result).Should().BeTrue();
        await ManualSpeedtestAutoSelect.MeasuresThroughput(actionType).Should().BeTrue();
    }

    [Test]
    [Arguments(ESpeedActionType.Tcping)]
    [Arguments(ESpeedActionType.Realping)]
    [Arguments(ESpeedActionType.FastRealping)]
    [Arguments(ESpeedActionType.UdpTest)]
    public async Task PingOnlyRun_ShouldNotAutoSelect(ESpeedActionType actionType)
    {
        // Пинг не даёт ни dl_mbps, ни ul_mbps — «лучший по скорости» был бы выбран по мусору.
        var result = new SpeedtestRunResult(actionType, 12, true, false);

        await ManualSpeedtestAutoSelect.ShouldAutoSelect(result).Should().BeFalse();
        await ManualSpeedtestAutoSelect.MeasuresThroughput(actionType).Should().BeFalse();
    }

    [Test]
    public async Task CancelledSpeedRun_ShouldNotAutoSelect()
    {
        // Stop/Esc: часть узлов не протестирована — данные неполные (как прерванный фоновый прогон).
        var result = new SpeedtestRunResult(ESpeedActionType.Mixedtest, 29, false, true);

        await ManualSpeedtestAutoSelect.ShouldAutoSelect(result).Should().BeFalse();
    }

    [Test]
    public async Task UnfinishedSpeedRun_ShouldNotAutoSelect()
    {
        var result = new SpeedtestRunResult(ESpeedActionType.Speedtest, 5, false, false);

        await ManualSpeedtestAutoSelect.ShouldAutoSelect(result).Should().BeFalse();
    }

    [Test]
    public async Task FaultedSpeedRun_ShouldNotAutoSelect()
    {
        // RunAsync проглотил непредвиденное исключение: IsFinished=false, IsFaulted=true —
        // данные неполные, автовыбор по ним запускать нельзя.
        var result = new SpeedtestRunResult(ESpeedActionType.Mixedtest, 5, false, false, true);

        await ManualSpeedtestAutoSelect.ShouldAutoSelect(result).Should().BeFalse();
    }

    [Test]
    public async Task Trigger_ShouldBeManualScopedAndKnown()
    {
        // Критерий G-15: в логе автовыбор виден как trigger=manual-*.
        await ManualSpeedtestAutoSelect.Trigger.Should().StartWith("manual-");
        await ManualSpeedtestAutoSelect.Trigger.Should().BeEqualTo(AutoSelectTrigger.ManualSpeedtest);
        await ManualSpeedtestAutoSelect.Trigger.Should().NotBeEqualTo(AutoSelectTrigger.Manual);
        await ManualSpeedtestAutoSelect.Trigger.Should().NotBeEqualTo(AutoSelectTrigger.AfterSpeedtest);
    }
}
