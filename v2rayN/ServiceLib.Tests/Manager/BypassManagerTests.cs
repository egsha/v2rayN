namespace ServiceLib.Tests.Manager;

/// <summary>
///     W16: state machine bypass (контракт §3–§4). Всё системное (systemd/curl/ip) подменено
///     <see cref="FakeBypassRuntime" />: тесты проверяют решения и порядок действий, а не живой TUN.
/// </summary>
[NotInParallel]
public class BypassManagerTests
{
    private static (BypassManager Manager, FakeBypassRuntime Runtime, string Directory) Create()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"w16-bypass-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var runtime = new FakeBypassRuntime();
        return (new BypassManager(runtime, directory), runtime, directory);
    }

    [Test]
    public async Task Enable_WhenServiceAndTunActive_StopsServiceAndWritesState()
    {
        var (manager, runtime, dir) = Create();
        runtime.ServiceActive = true;
        runtime.TunPresent = true;

        var result = await manager.EnableAsync("user");

        await result.Outcome.Should().BeEqualTo(EBypassOutcome.Ok);
        await manager.Enabled.Should().BeTrue();
        await runtime.Calls.Should().Contain("stop-service");
        // Флаг выставляется до остановки ядра: wait-watchdog идёт раньше stop-service.
        await (runtime.Calls.IndexOf("wait-watchdog:20") < runtime.Calls.IndexOf("stop-service"))
            .Should().BeTrue();
        var json = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "bypass.json"))) as JsonObject;
        await json!["schema"]!.GetValue<string>().Should().BeEqualTo("v2rayn-liberty/bypass/1");
        await json["enabled"]!.GetValue<bool>().Should().BeTrue();
        await json["source"]!.GetValue<string>().Should().BeEqualTo("app");
        Directory.Delete(dir, true);
    }

    [Test]
    public async Task Enable_WhenDirectRouteBroken_ChangesNothing()
    {
        var (manager, runtime, dir) = Create();
        runtime.DirectOk = false;
        runtime.ServiceActive = true;
        runtime.TunPresent = true;

        var result = await manager.EnableAsync("user");

        await result.Outcome.Should().BeEqualTo(EBypassOutcome.DirectFailed);
        await manager.Enabled.Should().BeFalse();
        await runtime.Calls.Should().NotContain("stop-service");
        await File.Exists(Path.Combine(dir, "bypass.json")).Should().BeFalse();
        Directory.Delete(dir, true);
    }

    [Test]
    public async Task Enable_IsIdempotent_WhenAlreadyEnabled()
    {
        var (manager, runtime, dir) = Create();
        runtime.ServiceActive = true;
        runtime.TunPresent = true;
        await manager.EnableAsync();
        runtime.Calls.Clear();

        var second = await manager.EnableAsync();

        await second.Outcome.Should().BeEqualTo(EBypassOutcome.Ok);
        await second.Payload["changed"]!.GetValue<bool>().Should().BeFalse();
        await runtime.Calls.Should().NotContain("stop-service");
        Directory.Delete(dir, true);
    }

    [Test]
    public async Task Enable_WhenDirectDiesAfterStop_KeepsBypassAndWarns()
    {
        var (manager, runtime, dir) = Create();
        runtime.ServiceActive = true;
        runtime.TunPresent = true;
        runtime.DirectOkAfterStop = false;

        var result = await manager.EnableAsync();

        // Ядро снято — цель достигнута, но прямого интернета нет: bypass остаётся включён (rc=8 у CLI).
        await result.Outcome.Should().BeEqualTo(EBypassOutcome.Ok);
        await manager.Enabled.Should().BeTrue();
        await (result.Payload["direct"]!["ok"]!.GetValue<bool>()).Should().BeFalse();
        await result.Message!.Contains("прямой интернет").Should().BeTrue();
        Directory.Delete(dir, true);
    }

    [Test]
    public async Task Enable_WhenStopFails_RollsBackAndReportsStopFailed()
    {
        var (manager, runtime, dir) = Create();
        runtime.ServiceActive = true;
        runtime.TunPresent = true;
        runtime.StopOk = false;

        var result = await manager.EnableAsync("user");

        await result.Outcome.Should().BeEqualTo(EBypassOutcome.StopFailed);
        await manager.Enabled.Should().BeFalse();
        await runtime.Calls.Should().Contain("reload");
        Directory.Delete(dir, true);
    }

    [Test]
    public async Task Disable_WhenServiceComesBack_ClearsFlag()
    {
        var (manager, runtime, dir) = Create();
        runtime.ServiceActive = true;
        runtime.TunPresent = true;
        await manager.EnableAsync();
        runtime.ServiceActive = false;
        runtime.TunPresent = false;
        runtime.Calls.Clear();

        var result = await manager.DisableAsync();

        await result.Outcome.Should().BeEqualTo(EBypassOutcome.Ok);
        await manager.Enabled.Should().BeFalse();
        await runtime.Calls.Should().Contain("reload");
        await runtime.Calls.Should().Contain("probe-tunnel");
        Directory.Delete(dir, true);
    }

    [Test]
    public async Task Disable_WhenHealthFails_RollsBackIntoBypass()
    {
        var (manager, runtime, dir) = Create();
        runtime.ServiceActive = true;
        runtime.TunPresent = true;
        await manager.EnableAsync();
        runtime.ServiceActive = false;
        runtime.TunPresent = false;
        runtime.TunnelOk = false;

        var result = await manager.DisableAsync();

        await result.Outcome.Should().BeEqualTo(EBypassOutcome.HealthFailedRolledBack);
        await manager.Enabled.Should().BeTrue();
        await runtime.ServiceActive.Should().BeFalse();
        await runtime.Calls.Should().Contain("stop-service");
        Directory.Delete(dir, true);
    }

    [Test]
    public async Task Disable_WhenRollbackNotConfirmed_ReportsRollbackFailed()
    {
        var (manager, runtime, dir) = Create();
        runtime.ServiceActive = true;
        runtime.TunPresent = true;
        await manager.EnableAsync();
        runtime.ServiceActive = false;
        runtime.TunPresent = false;
        runtime.TunnelOk = false;
        runtime.StopOk = false;

        var result = await manager.DisableAsync();

        await result.Outcome.Should().BeEqualTo(EBypassOutcome.RollbackFailed);
        Directory.Delete(dir, true);
    }

    [Test]
    public async Task CoreStart_IsSuppressedWhileEnabled_AndAllowedDuringDisable()
    {
        var (manager, runtime, dir) = Create();
        runtime.ServiceActive = true;
        runtime.TunPresent = true;
        await manager.EnableAsync();

        await manager.IsSuppressingCore.Should().BeTrue();
        await manager.IsCoreStartAllowed.Should().BeFalse();

        runtime.ServiceActive = false;
        runtime.TunPresent = false;
        // Во время off подавление снято — иначе Reload не смог бы поднять ядро (дедлок §6).
        var reloadSawSuppression = new List<bool>();
        runtime.ReloadHandler = () =>
        {
            reloadSawSuppression.Add(manager.IsSuppressingCore);
            return Task.CompletedTask;
        };
        var disable = manager.DisableAsync();
        await disable;
        await reloadSawSuppression.Should().Contain(false);
        await manager.IsSuppressingCore.Should().BeFalse();
        Directory.Delete(dir, true);
    }

    [Test]
    public async Task EnsureStartup_WhenEnabled_StopsServiceAndKeepsCoreDown()
    {
        var (manager, runtime, dir) = Create();
        manager.PersistState(true, "app", "user");
        runtime.ServiceActive = true;
        runtime.TunPresent = true;

        var active = await manager.EnsureStartupAsync();

        await active.Should().BeTrue();
        await runtime.Calls.Should().Contain("stop-service");
        await runtime.Calls.Should().Contain("wait-stopped");
        Directory.Delete(dir, true);
    }

    [Test]
    public async Task EnsureStartup_WhenDisabled_DoesNothing()
    {
        var (manager, runtime, dir) = Create();
        manager.PersistState(false, "app", "user");

        var active = await manager.EnsureStartupAsync();

        await active.Should().BeFalse();
        await runtime.Calls.Should().NotContain("stop-service");
        Directory.Delete(dir, true);
    }

    [Test]
    public async Task StateFile_IsReadBack_AndCorruptFileMeansDisabled()
    {
        var (manager, _, dir) = Create();
        manager.PersistState(true, "ctl", "exhausted");
        await manager.Enabled.Should().BeTrue();
        await manager.ReadState().Source.Should().BeEqualTo("ctl");
        await manager.ReadState().Reason.Should().BeEqualTo("exhausted");

        // Файл — единственный источник истины: внешняя правка подхватывается Refresh().
        await File.WriteAllTextAsync(Path.Combine(dir, "bypass.json"), "{ not json");
        manager.Refresh();
        await manager.Enabled.Should().BeFalse();
        await manager.IsSuppressingCore.Should().BeFalse();
        Directory.Delete(dir, true);
    }
}

/// <summary>W16: чистые парсеры, на которых держится определение TUN/интерфейса и IP.</summary>
public class BypassParsingTests
{
    [Test]
    public async Task ParseDefaultRouteInterface_FindsDevice()
    {
        const string output = "default via 10.46.146.67 dev wlp2s0 proto dhcp metric 600\n";
        await BypassManager.ParseDefaultRouteInterface(output).Should().BeEqualTo("wlp2s0");
        await BypassManager.ParseDefaultRouteInterface("10.0.0.0/24 dev wlp2s0 scope link").Should().BeNull();
        await BypassManager.ParseDefaultRouteInterface(null).Should().BeNull();
    }

    [Test]
    public async Task ParseTunInterfaces_DoesNotHardcodeName()
    {
        var names = BypassManager.ParseTunInterfaces(
            "singbox_tun UNKNOWN <POINTOPOINT,NOARP,UP>\nlo UNKNOWN <LOOPBACK,UP>\nwlp2s0 UP 10.0.0.2/24");
        await names.Count.Should().BeEqualTo(1);
        await names[0].Should().BeEqualTo("singbox_tun");

        var custom = BypassManager.ParseTunInterfaces("vpn0tun UNKNOWN <POINTOPOINT,UP>");
        await custom[0].Should().BeEqualTo("vpn0tun");
    }

    [Test]
    public async Task RouteUsesTun_DetectsTunnelRoute()
    {
        var tun = new List<string> { "singbox_tun" };
        await BypassManager.RouteUsesTun("1.1.1.1 via 172.18.0.2 dev singbox_tun table 2022 src 172.18.0.1", tun)
            .Should().BeTrue();
        await BypassManager.RouteUsesTun("1.1.1.1 via 10.46.146.67 dev wlp2s0 src 10.46.146.62", tun)
            .Should().BeFalse();
        await BypassManager.RouteUsesTun(null, tun).Should().BeFalse();
    }

    [Test]
    public async Task ParseIp_AcceptsOnlyAddress()
    {
        await BypassManager.ParseIp("178.70.124.51\n").Should().BeEqualTo("178.70.124.51");
        await BypassManager.ParseIp("95.177.109.138").Should().BeEqualTo("95.177.109.138");
        await BypassManager.ParseIp("curl: (28) Timeout").Should().BeNull();
        await BypassManager.ParseIp("  ").Should().BeNull();
    }
}
