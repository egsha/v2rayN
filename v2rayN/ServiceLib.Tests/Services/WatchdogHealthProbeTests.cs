using System.Collections.Concurrent;

namespace ServiceLib.Tests.Services;

/// <summary>
///     R6: сквозная проверка связи идёт именно через SOCKS-вход ядра, а не «как получится».
///     Тест поднимает фальшивый SOCKS5-сервер: если запрос пойдёт напрямую, DNS имени
///     <c>probe.invalid</c> не разрешится и проверка провалится.
/// </summary>
public class WatchdogHealthProbeTests
{
    /// <summary>Минимальный SOCKS5: no-auth, CONNECT, затем один HTTP-ответ 204.</summary>
    private sealed class FakeSocks5Server : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _connections;

        public FakeSocks5Server()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public ConcurrentQueue<string> RequestedHosts { get; } = new();

        public int Connections => Volatile.Read(ref _connections);

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    return;
                }

                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();

                    var greeting = new byte[2];
                    await stream.ReadExactlyAsync(greeting, _cts.Token);
                    var methods = new byte[greeting[1]];
                    await stream.ReadExactlyAsync(methods, _cts.Token);
                    await stream.WriteAsync(new byte[] { 0x05, 0x00 }, _cts.Token);

                    var header = new byte[4];
                    await stream.ReadExactlyAsync(header, _cts.Token);
                    string host;
                    switch (header[3])
                    {
                        case 0x01:
                            var ip4 = new byte[4];
                            await stream.ReadExactlyAsync(ip4, _cts.Token);
                            host = new IPAddress(ip4).ToString();
                            break;
                        case 0x03:
                            var length = new byte[1];
                            await stream.ReadExactlyAsync(length, _cts.Token);
                            var name = new byte[length[0]];
                            await stream.ReadExactlyAsync(name, _cts.Token);
                            host = Encoding.ASCII.GetString(name);
                            break;
                        case 0x04:
                            var ip6 = new byte[16];
                            await stream.ReadExactlyAsync(ip6, _cts.Token);
                            host = new IPAddress(ip6).ToString();
                            break;
                        default:
                            return;
                    }

                    await stream.ReadExactlyAsync(new byte[2], _cts.Token);
                    RequestedHosts.Enqueue(host);
                    Interlocked.Increment(ref _connections);

                    // Успешный CONNECT: BND.ADDR 0.0.0.0, BND.PORT 0.
                    await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
                        _cts.Token);

                    // Дочитать HTTP-запрос до пустой строки и ответить 204.
                    var buffer = new byte[2048];
                    var request = new StringBuilder();
                    while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer, _cts.Token);
                        if (read <= 0)
                        {
                            return;
                        }

                        request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    await stream.WriteAsync(
                        Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
                        _cts.Token);
                }
                catch
                {
                    // Клиент ушёл — для теста это не ошибка.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // ignored
            }
            _cts.Dispose();
        }
    }

    private static Config ConfigWithSocksPort(int port) => new()
    {
        Inbound =
        [
            new InItem
            {
                Protocol = nameof(EInboundProtocol.socks),
                LocalPort = port,
            },
        ],
    };

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Test]
    public async Task ProbeExternal_GoesThroughSocksInbound()
    {
        await using var server = new FakeSocks5Server();
        var config = ConfigWithSocksPort(server.Port);
        var settings = WatchdogSettings.FromConfig(new WatchdogItem
        {
            HealthUrl = "http://probe.invalid/generate_204",
            HealthTimeoutSeconds = 5,
        });
        var probe = new WatchdogHealthProbe(() => config);

        var result = await probe.ProbeExternalAsync(config, settings, CancellationToken.None);

        await result.Ok.Should().BeTrue();
        await server.Connections.Should().BeEqualTo(1);
        await server.RequestedHosts.TryDequeue(out var host).Should().BeTrue();
        await host.Should().BeEqualTo("probe.invalid");
    }

    [Test]
    public async Task ProbeExternal_NoSocksListener_ReportsError()
    {
        var port = FreePort();
        var config = ConfigWithSocksPort(port);
        var settings = WatchdogSettings.FromConfig(new WatchdogItem
        {
            HealthUrl = "http://probe.invalid/generate_204",
            HealthTimeoutSeconds = 1,
        });
        var probe = new WatchdogHealthProbe(() => config);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await probe.ProbeExternalAsync(config, settings, CancellationToken.None);
        stopwatch.Stop();

        await result.Ok.Should().BeFalse();
        await result.Error.Should().NotBeNull();
        // Таймаут ≤ 5 с (R6): даже с запасом на запуск сокета тест укладывается в 6 с.
        await (stopwatch.Elapsed < TimeSpan.FromSeconds(6)).Should().BeTrue();
    }

    [Test]
    public async Task ProbeExternal_MissingSocksInbound_ReportsError()
    {
        var config = new Config { Inbound = [] };
        var settings = WatchdogSettings.FromConfig(new WatchdogItem
        {
            HealthUrl = "http://probe.invalid/generate_204",
        });
        var probe = new WatchdogHealthProbe(() => config);

        var result = await probe.ProbeExternalAsync(config, settings, CancellationToken.None);

        await result.Ok.Should().BeFalse();
        await result.Error!.Contains("socks").Should().BeTrue();
    }
}
