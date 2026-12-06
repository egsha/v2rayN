namespace ServiceLib.Tests.Services;

/// <summary>
///     R6/S1: «ядро живо» нельзя выводить из одного лишь прослушиваемого порта 10808 — на нём
///     может сидеть чужой клиент (Happ/Hiddify). Живость = активная служба либо порт/Clash API
///     ядра, которое запускало само приложение.
/// </summary>
public class CoreLivenessProbeTests
{
    [Test]
    public async Task CoreAlive_ForeignListenerOnSocksPort_IsNotOurCore()
    {
        var liveness = new CoreLiveness(ServiceActive: false, ProxyListening: true, ClashReachable: false,
            RunningCoreType: 0);

        await liveness.CoreAlive.Should().BeFalse();
        await liveness.AppStartedCore.Should().BeFalse();
    }

    [Test]
    public async Task CoreAlive_ActiveService_Counts()
    {
        var liveness = new CoreLiveness(ServiceActive: true, ProxyListening: false, ClashReachable: false,
            RunningCoreType: 0);

        await liveness.CoreAlive.Should().BeTrue();
    }

    [Test]
    public async Task CoreAlive_PortOfOwnCore_Counts()
    {
        var liveness = new CoreLiveness(ServiceActive: false, ProxyListening: true, ClashReachable: false,
            RunningCoreType: ECoreType.sing_box);

        await liveness.CoreAlive.Should().BeTrue();
        await liveness.AppStartedCore.Should().BeTrue();
    }

    [Test]
    public async Task GetLocalPort_UsesSocksInboundAsBase()
    {
        var config = new Config
        {
            Inbound =
            [
                new InItem { Protocol = nameof(EInboundProtocol.socks), LocalPort = 20808 },
            ],
        };

        await CoreLivenessProbe.GetLocalPort(config, EInboundProtocol.socks).Should().BeEqualTo(20808);
        await CoreLivenessProbe.GetLocalPort(config, EInboundProtocol.api).Should().BeEqualTo(20812);
        await CoreLivenessProbe.GetLocalPort(new Config { Inbound = [] }, EInboundProtocol.socks)
            .Should().BeEqualTo(10808);
    }
}
