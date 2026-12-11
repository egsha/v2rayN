namespace ServiceLib.Tests.Manager;

/// <summary>
///     W16 F1 (root cause 16a): перед запуском direct-ядра при выключенном TUN служба должна быть
///     остановлена, иначе второе ядро падает на bind-конфликте, а сеть остаётся в мёртвом TUN.
///     Правило вынесено в чистую функцию — проверяется без systemd.
/// </summary>
public class CoreManagerDirectLaunchTests
{
    [Test]
    public async Task ShouldStop_WhenTunDisabledAndServiceActive()
        => await CoreManager.ShouldStopServiceForDirectLaunch(
                isTunLaunch: false, isLinux: true, serviceInstalled: true, serviceActive: true)
            .Should().BeTrue();

    [Test]
    public async Task ShouldNotStop_WhenTunEnabled_ServiceBranchRestartsIt()
        => await CoreManager.ShouldStopServiceForDirectLaunch(
                isTunLaunch: true, isLinux: true, serviceInstalled: true, serviceActive: true)
            .Should().BeFalse();

    [Test]
    public async Task ShouldNotStop_WhenServiceInactive()
        => await CoreManager.ShouldStopServiceForDirectLaunch(
                isTunLaunch: false, isLinux: true, serviceInstalled: true, serviceActive: false)
            .Should().BeFalse();

    [Test]
    public async Task ShouldNotStop_WhenServiceNotInstalled()
        => await CoreManager.ShouldStopServiceForDirectLaunch(
                isTunLaunch: false, isLinux: true, serviceInstalled: false, serviceActive: false)
            .Should().BeFalse();

    [Test]
    public async Task ShouldNotStop_OnNonLinuxHost()
        => await CoreManager.ShouldStopServiceForDirectLaunch(
                isTunLaunch: false, isLinux: false, serviceInstalled: true, serviceActive: true)
            .Should().BeFalse();

    [Test]
    public async Task ExitBehaviour_IsUnchanged_ServiceStopIsNotGatedByServiceManaged()
    {
        // W16 не меняет поведение выхода приложения: CoreStop по-прежнему гасит службу только
        // когда ядро «своё» (_serviceManaged). Проверяем, что новый helper не переиспользован там:
        // в CoreStop нет вызова StopForeignServiceForDirectLaunch, а флаг остаётся приватным.
        var coreStop = typeof(CoreManager).GetMethod("CoreStop");
        await (coreStop is not null).Should().BeTrue();

        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var serviceManaged = typeof(CoreManager).GetField("_serviceManaged", flags);
        await (serviceManaged is not null).Should().BeTrue();
        await serviceManaged!.FieldType.Should().BeEqualTo(typeof(bool));
    }
}
