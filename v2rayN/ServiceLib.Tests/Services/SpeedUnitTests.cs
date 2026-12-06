namespace ServiceLib.Tests.Services;

/// <summary>
///     R-06/G-10: хранение — МБ/с, отображение — Мбит/с (×8). Проверяем именно контрактные числа.
/// </summary>
public class SpeedUnitTests
{
    [Test]
    public async Task BytesToMBps_OneSecond_ShouldUseDecimalMegabytes()
    {
        var mbps = SpeedUnit.BytesToMBps(12_500_000, TimeSpan.FromSeconds(1));

        await mbps.Should().BeEqualTo(12.5m);
    }

    [Test]
    public async Task BytesToMBps_TwoSeconds_ShouldHalveTheSpeed()
    {
        var mbps = SpeedUnit.BytesToMBps(25_000_000, TimeSpan.FromSeconds(2));

        await mbps.Should().BeEqualTo(12.5m);
    }

    [Test]
    public async Task BytesToMbps_ShouldConvertBytesAndTimeStraightToMegabits()
    {
        var mbps = SpeedUnit.BytesToMbps(12_500_000, TimeSpan.FromSeconds(1));

        await mbps.Should().BeEqualTo(100m);
    }

    [Test]
    public async Task MBpsToMbps_ContractValue_125MBps_ShouldBe100Mbps()
    {
        await SpeedUnit.MBpsToMbps(12.5m).Should().BeEqualTo(100.0m);
    }

    [Test]
    public async Task MbpsToMBps_ShouldBeTheReverseOfMBpsToMbps()
    {
        await SpeedUnit.MbpsToMBps(100m).Should().BeEqualTo(12.5m);
    }

    [Test]
    public async Task FormatMbps_ShouldRenderOneDecimalInInvariantCulture()
    {
        await SpeedUnit.FormatMbps(12.5m).Should().BeEqualTo("100.0");
    }

    [Test]
    public async Task FormatMbps_NoValue_ShouldBeEmpty()
    {
        await SpeedUnit.FormatMbps(0m).Should().BeEqualTo(string.Empty);
    }

    [Test]
    public async Task FormatMBps_StoredValue_ShouldStayInMBps()
    {
        // Хранение не конвертируется: 12.5 МБ/с в БД, 100.0 Мбит/с в UI.
        await SpeedUnit.FormatMBps(12.5m).Should().BeEqualTo("12.5");
    }

    [Test]
    [Arguments("12.5", 12.5)]
    [Arguments("12,5", 12.5)]
    [Arguments("0.1", 0.1)]
    public async Task TryParseMBps_Number_ShouldParseRegardlessOfDecimalSeparator(string text, double expected)
    {
        var ok = SpeedUnit.TryParseMBps(text, out var value);

        await ok.Should().BeTrue();
        await value.Should().BeEqualTo((decimal)expected);
    }

    [Test]
    [Arguments("Testing...")]
    [Arguments("Skip test")]
    [Arguments("Speedtesting")]
    [Arguments("")]
    [Arguments(null)]
    public async Task TryParseMBps_StatusMessage_ShouldBeRejected(string? text)
    {
        var ok = SpeedUnit.TryParseMBps(text, out var value);

        await ok.Should().BeFalse();
        await value.Should().BeEqualTo(0m);
    }

    [Test]
    [Arguments("0")]
    [Arguments("-3.5")]
    public async Task TryParseMBps_NonPositive_ShouldBeRejected(string text)
    {
        await SpeedUnit.TryParseMBps(text, out _).Should().BeFalse();
    }

    [Test]
    public async Task BytesToMBps_InvalidArguments_ShouldBeZero()
    {
        await SpeedUnit.BytesToMBps(0, TimeSpan.FromSeconds(1)).Should().BeEqualTo(0m);
        await SpeedUnit.BytesToMBps(1000, TimeSpan.Zero).Should().BeEqualTo(0m);
        await SpeedUnit.BytesToMBps(-5, TimeSpan.FromSeconds(1)).Should().BeEqualTo(0m);
    }
}
