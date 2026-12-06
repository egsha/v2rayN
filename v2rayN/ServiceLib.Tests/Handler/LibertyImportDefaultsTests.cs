namespace ServiceLib.Tests.Handler;

/// <summary>
///     E1/E5 (P4, предусловие F-2): значения по умолчанию, на которых держится Liberty-путь —
///     User-Agent подписки, которым провайдер переключает формат выдачи, и TUN-дефолт новой установки.
/// </summary>
public class LibertyImportDefaultsTests
{
    /// <summary>
    ///     Провайдер смотрит только на префикс <c>sing-box</c> (измерено, R-F2 §2): значение обязано
    ///     начинаться с него, иначе подписка снова отдаст массив полных Xray-конфигов.
    /// </summary>
    [Test]
    public async Task LibertySingboxUserAgent_IsSingboxClientUa()
    {
        await Global.LibertySingboxUserAgent.StartsWith("sing-box/", StringComparison.Ordinal).Should().BeTrue()
            .Because($"UA подписки: {Global.LibertySingboxUserAgent}");
        await Global.LibertySingboxUserAgent.Should().BeEqualTo("sing-box/1.12.0");
    }

    /// <summary>
    ///     E5: TUN включён по умолчанию. Согласовано с сервис-гейтом W04: при отсутствии юнита
    ///     запуск с TUN отвергается явно (`CoreManager.CoreStart`), тихого старта «без tun» нет.
    /// </summary>
    [Test]
    public async Task CreateDefaultTunModeItem_EnablesTun()
    {
        var tun = ConfigTextHandler.CreateDefaultTunModeItem();

        await tun.EnableTun.Should().BeTrue().Because("TUN — основной режим Liberty (E5)");
        await tun.Mtu.Should().BeEqualTo(9000);
        await tun.IcmpRouting.Should().BeEqualTo(Global.TunIcmpRoutingPolicies.First());
        await tun.EnableLegacyProtect.Should().BeTrue();
    }
}
