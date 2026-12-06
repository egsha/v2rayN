namespace ServiceLib.Tests.Services;

/// <summary>
///     Политика авто-запуска R3: какие серверы тестируются и как ограничиваются
///     параллелизм/таймаут (проверяется без сети и без БД).
/// </summary>
public class SubscriptionSpeedtestTriggerTests
{
    [Test]
    public async Task BuildTargets_ShouldKeepOnlyTestableServers()
    {
        var items = new List<ProfileItem>
        {
            new() { IndexId = "vless", Remarks = "vless", ConfigType = EConfigType.VLESS, Port = 443 },
            new() { IndexId = "hy2", Remarks = "hy2", ConfigType = EConfigType.Hysteria2, Port = 443 },
            new() { IndexId = "custom", Remarks = "custom", ConfigType = EConfigType.Custom, Port = 443 },
            new() { IndexId = "group", Remarks = "group", ConfigType = EConfigType.PolicyGroup, Port = 0 },
            new() { IndexId = "empty-port", Remarks = "empty", ConfigType = EConfigType.VLESS, Port = 0 },
            new() { IndexId = "", Remarks = "no-id", ConfigType = EConfigType.VLESS, Port = 443 },
        };

        var targets = SubscriptionSpeedtestTrigger.BuildTargets(items);

        await targets.Count.Should().BeEqualTo(2);
        await (targets.Any(t => t.IndexId == "vless")).Should().BeTrue();
        await (targets.Any(t => t.IndexId == "hy2")).Should().BeTrue();
    }

    [Test]
    public async Task BuildTargets_Null_ShouldBeEmpty()
    {
        await SubscriptionSpeedtestTrigger.BuildTargets(null).Count.Should().BeEqualTo(0);
    }

    [Test]
    public async Task BuildOptions_Defaults_ShouldLimitConcurrencyAndTimeout()
    {
        var options = SubscriptionSpeedtestTrigger.BuildOptions(new SpeedTestItem());

        await options.MaxConcurrency.Should().BeEqualTo(Global.SpeedTestAutoConcurrencyDefault);
        await options.NodeTimeout.Should()
            .BeEqualTo(TimeSpan.FromSeconds(Global.SpeedTestAutoNodeTimeoutSecondsDefault));
        await options.Download.Should().BeTrue();
        await options.Upload.Should().BeTrue();
        await options.PersistResults.Should().BeTrue();
    }

    [Test]
    public async Task BuildOptions_Concurrency_ShouldBeClampedToHardLimits()
    {
        var tooBig = SubscriptionSpeedtestTrigger.BuildOptions(new SpeedTestItem { AutoTestConcurrency = 100 });
        var tooSmall = SubscriptionSpeedtestTrigger.BuildOptions(new SpeedTestItem { AutoTestConcurrency = 0 });

        await tooBig.MaxConcurrency.Should().BeEqualTo(Global.SpeedTestAutoConcurrencyMax);
        await tooSmall.MaxConcurrency.Should().BeEqualTo(1);
    }

    [Test]
    public async Task BuildOptions_NodeTimeout_ShouldBeClampedToHardLimits()
    {
        var tooBig = SubscriptionSpeedtestTrigger.BuildOptions(new SpeedTestItem { AutoTestNodeTimeoutSeconds = 100000 });
        var tooSmall = SubscriptionSpeedtestTrigger.BuildOptions(new SpeedTestItem { AutoTestNodeTimeoutSeconds = 1 });

        await tooBig.NodeTimeout.Should()
            .BeEqualTo(TimeSpan.FromSeconds(Global.SpeedTestAutoNodeTimeoutSecondsMax));
        await tooSmall.NodeTimeout.Should()
            .BeEqualTo(TimeSpan.FromSeconds(Global.SpeedTestAutoNodeTimeoutSecondsMin));
    }
}
