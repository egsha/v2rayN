namespace ServiceLib.Tests.Services;

/// <summary>
///     R6: параметры watchdog из конфига. Конфиг не должен уметь устроить шторм перезапусков
///     или health-check дольше 5 секунд — значения ограничиваются рамками, нули означают «дефолт».
/// </summary>
public class WatchdogSettingsTests
{
    [Test]
    public async Task FromConfig_Null_UsesDocumentedDefaults()
    {
        var settings = WatchdogSettings.FromConfig(null);

        await settings.Enabled.Should().BeTrue();
        await settings.CheckInterval.Should().BeEqualTo(TimeSpan.FromSeconds(60));
        await settings.HealthTimeout.Should().BeEqualTo(TimeSpan.FromSeconds(5));
        await settings.MaxAttempts.Should().BeEqualTo(3);
        await settings.BackoffBase.Should().BeEqualTo(TimeSpan.FromSeconds(10));
        await settings.BackoffMax.Should().BeEqualTo(TimeSpan.FromSeconds(120));
        await settings.CooldownAfterExhausted.Should().BeEqualTo(TimeSpan.FromMinutes(10));
        await settings.FailoverMaxNodes.Should().BeEqualTo(2);
        await settings.RetestEnabled.Should().BeTrue();
        await settings.RetestInterval.Should().BeEqualTo(TimeSpan.FromHours(6));
        await settings.HealthUrl.Should().BeEqualTo(WatchdogSettings.DefaultHealthUrl);
    }

    [Test]
    public async Task FromConfig_HealthTimeout_CannotExceedFiveSeconds()
    {
        // Требование R6: таймаут сквозной проверки ≤ 5 с; конфиг не может расширить рамку.
        var settings = WatchdogSettings.FromConfig(new WatchdogItem { HealthTimeoutSeconds = 60 });

        await settings.HealthTimeout.Should().BeEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task FromConfig_ZeroValues_FallBackToDefaults()
    {
        var settings = WatchdogSettings.FromConfig(new WatchdogItem
        {
            CheckIntervalSeconds = 0,
            HealthTimeoutSeconds = 0,
            MaxAttempts = 0,
            BackoffBaseSeconds = 0,
            BackoffMaxSeconds = 0,
            CooldownSeconds = 0,
            FailoverMaxNodes = 0,
            RetestIntervalMinutes = 0,
        });

        await settings.CheckInterval.Should().BeEqualTo(TimeSpan.FromSeconds(60));
        await settings.MaxAttempts.Should().BeEqualTo(3);
        await settings.BackoffBase.Should().BeEqualTo(TimeSpan.FromSeconds(10));
        await settings.FailoverMaxNodes.Should().BeEqualTo(2);
        await settings.RetestInterval.Should().BeEqualTo(TimeSpan.FromHours(6));
    }

    [Test]
    public async Task FromConfig_TooSmallBackoff_IsRaisedToSafeMinimum()
    {
        // Backoff 0/1 с — это шторм; нижняя грань 1 с, а потолок не может быть ниже базы.
        var settings = WatchdogSettings.FromConfig(new WatchdogItem
        {
            BackoffBaseSeconds = 1,
            BackoffMaxSeconds = 0,
        });

        await settings.BackoffBase.Should().BeEqualTo(TimeSpan.FromSeconds(1));
        await settings.BackoffMax.Should().BeEqualTo(TimeSpan.FromSeconds(120));
    }

    [Test]
    public async Task FromConfig_InvalidUrl_FallsBackToDefault()
    {
        var settings = WatchdogSettings.FromConfig(new WatchdogItem { HealthUrl = "ftp://example.com/x" });

        await settings.HealthUrl.Should().BeEqualTo(WatchdogSettings.DefaultHealthUrl);
    }

    [Test]
    public async Task FromConfig_ValidHttpUrl_IsKept()
    {
        var settings = WatchdogSettings.FromConfig(new WatchdogItem { HealthUrl = " http://cp.cloudflare.com/generate_204 " });

        await settings.HealthUrl.Should().BeEqualTo("http://cp.cloudflare.com/generate_204");
    }

    [Test]
    public async Task FromConfig_DisabledFlags_AreHonoured()
    {
        var settings = WatchdogSettings.FromConfig(new WatchdogItem { Enabled = false, RetestEnabled = false });

        await settings.Enabled.Should().BeFalse();
        await settings.RetestEnabled.Should().BeFalse();
    }

    [Test]
    public async Task BackoffBefore_GrowsExponentially_AndStopsAtMax()
    {
        var settings = WatchdogSettings.FromConfig(new WatchdogItem
        {
            BackoffBaseSeconds = 10,
            BackoffMaxSeconds = 120,
        });

        await settings.BackoffBefore(1).Should().BeEqualTo(TimeSpan.Zero);
        await settings.BackoffBefore(2).Should().BeEqualTo(TimeSpan.FromSeconds(10));
        await settings.BackoffBefore(3).Should().BeEqualTo(TimeSpan.FromSeconds(20));
        await settings.BackoffBefore(4).Should().BeEqualTo(TimeSpan.FromSeconds(40));
        await settings.BackoffBefore(5).Should().BeEqualTo(TimeSpan.FromSeconds(80));
        await settings.BackoffBefore(6).Should().BeEqualTo(TimeSpan.FromSeconds(120));
        await settings.BackoffBefore(50).Should().BeEqualTo(TimeSpan.FromSeconds(120));
    }
}
