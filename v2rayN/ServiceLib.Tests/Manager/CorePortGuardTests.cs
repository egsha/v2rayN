using System.Globalization;

namespace ServiceLib.Tests.Manager;

/// <summary>
///     W12-F3: пред-проверка локального порта перед стартом службы. Живой дефект 07.12.2026:
///     Happ держал 127.0.0.1:10808, sing-box службы падал с bind: address already in use, systemd
///     крутил рестарты до start-limit-hit. Проверка обязана (а) отличить занятый порт от
///     свободного, (б) назвать порт в сообщении, (в) не считать конфликтом собственное ядро службы.
/// </summary>
public class CorePortGuardTests
{
    [Test]
    public async Task FindListener_OccupiedLoopbackPort_IsDetected()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var owner = CorePortGuard.FindListener(port);

            await (owner is not null).Should().BeTrue();
            if (owner!.Value.ProcessId > 0)
            {
                // Linux: /proc отдаёт точного владельца — это наш же процесс.
                await owner.Value.ProcessId.Should().BeEqualTo(Environment.ProcessId);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task FindListener_ClosedPort_IsFree()
    {
        var port = ReserveClosedPort();

        var owner = CorePortGuard.FindListener(port);

        await (owner is null).Should().BeTrue();
    }

    [Test]
    public async Task BuildConflictMessage_ContainsPortAndHint()
    {
        var message = CorePortGuard.BuildConflictMessage(10808, new PortOwner(4242, "Happ", "/usr/bin/happ"));

        await message.Should().Contain("10808");
        // Подсказка «вероятно, другой VPN-клиент» — в локализованном ресурсе (en/ru).
        await (message.Contains("VPN", StringComparison.OrdinalIgnoreCase)).Should().BeTrue();
        await message.Should().Contain("4242");
    }

    [Test]
    public async Task BuildConflictMessage_WithoutOwner_StillNamesThePort()
    {
        var message = CorePortGuard.BuildConflictMessage(10814, null);

        await message.Should().Contain("10814");
        await message.Should().NotContain("процесс 0");
        await message.Should().NotContain("process 0");
    }

    [Test]
    public async Task ParseProcNetTcpListeners_TakesOnlyListenSockets()
    {
        // Реальные строки /proc/net/tcp: 1F90 = 8080, 2A38 = 10808; 01 — ESTABLISHED, не LISTEN.
        string[] lines =
        [
            "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode",
            "   0: 0100007F:2A38 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 11111 1 0 100 0 0 10 0",
            "   1: 0100007F:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 22222 1 0 100 0 0 10 0",
            "   2: 0100007F:0050 0100007F:C001 01 00000000:00000000 00:00000000 00000000  1000        0 33333 1 0 20 4 30 10 -1",
        ];

        var listeners = CorePortGuard.ParseProcNetTcpListeners(lines);

        await listeners.Count.Should().BeEqualTo(2);
        await listeners[10808].Should().BeEqualTo(11111L);
        await listeners[8080].Should().BeEqualTo(22222L);
        await listeners.ContainsKey(80).Should().BeFalse();
    }

    [Test]
    public async Task FindConflict_SkipsOwnServiceProcess()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            // Собственный MainPID юнита держит порт — это не конфликт, рестарт штатен.
            var own = CorePortGuard.FindConflict([port], Environment.ProcessId, serviceActive: true);
            await (own is null).Should().BeTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task FindConflict_SkipsListenerOwnedByUnitCoreBinary()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            // MainPID сменился между systemctl show и проверкой — спасает совпадение пути ядра.
            var ownExe = Environment.ProcessPath;
            var conflict = CorePortGuard.FindConflict([port], ownProcessId: 1, serviceActive: false, ownExecutablePath: ownExe);
            await (conflict is null).Should().BeTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task FindConflict_ReportsForeignProcess()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            // Служба неактивна, порт держит «чужой» PID 1 — пользователь должен увидеть порт.
            var conflict = CorePortGuard.FindConflict([port], ownProcessId: 1, serviceActive: false);

            await (conflict is not null).Should().BeTrue();
            await conflict!.Should().Contain(port.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task ServiceProxyPorts_AlwaysContainSocksAndClashPorts()
    {
        var ports = CorePortGuard.ServiceProxyPorts(new Config { Inbound = [] });

        // Штатная раскладка: socks 10808 и Clash API 10813/10814 (10814 — при TUN).
        await ports.Should().Contain(AppManager.Instance.GetLocalPort(EInboundProtocol.socks));
        await ports.Should().Contain(ClashApiEndpoint.Port);
    }

    private static int ReserveClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
