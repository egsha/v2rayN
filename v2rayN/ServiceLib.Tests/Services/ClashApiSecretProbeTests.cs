namespace ServiceLib.Tests.Services;

/// <summary>
///     G-13: проба Clash API обязана присылать секрет и различать «ядро не отвечает» и
///     «ядро отвечает 401» — иначе смена секрета выглядела бы как упавшее ядро, и watchdog
///     начал бы чинить несуществующую аварию.
/// </summary>
public class ClashApiSecretProbeTests
{
    /// <summary>Минимальный Clash API: 200 только при <c>Authorization: Bearer &lt;secret&gt;</c>, иначе 401.</summary>
    private sealed class FakeClashApi : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public FakeClashApi(string secret)
        {
            Secret = secret;
            _listener.Start();
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public string Secret { get; }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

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
                    var buffer = new byte[4096];
                    var read = 0;
                    while (read < buffer.Length)
                    {
                        var chunk = await stream.ReadAsync(buffer.AsMemory(read), _cts.Token);
                        if (chunk <= 0)
                        {
                            return;
                        }
                        read += chunk;
                        var text = Encoding.ASCII.GetString(buffer, 0, read);
                        if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                        {
                            break;
                        }
                    }

                    var request = Encoding.ASCII.GetString(buffer, 0, read);
                    var authorized = false;
                    foreach (var line in request.Split("\r\n"))
                    {
                        if (!line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        authorized = line["Authorization:".Length..].Trim() == $"Bearer {Secret}";
                    }

                    var body = authorized ? "{\"proxies\":{}}" : "{\"message\":\"unauthorized\"}";
                    var status = authorized ? "200 OK" : "401 Unauthorized";
                    var payload = Encoding.UTF8.GetBytes(body);
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, _cts.Token);
                    await stream.WriteAsync(payload, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                }
                catch
                {
                    // ignored — клиент мог отвалиться по таймауту
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try
            {
                await _acceptLoop;
            }
            catch
            {
                // ignored
            }
            _cts.Dispose();
        }
    }

    private static string RandomSecret()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Test]
    public async Task Probe_WithCorrectSecret_IsOk()
    {
        await CertPemManager.Instance.Init(new Config { GuiItem = new GUIItem() });
        var secret = RandomSecret();
        await using var server = new FakeClashApi(secret);

        var (ok, auth) = await CoreLivenessProbe.ProbeClashApiWithSecretAsync(server.Port, secret);

        await ok.Should().BeTrue();
        await auth.Should().BeEqualTo(EClashApiAuth.Ok);
    }

    [Test]
    public async Task Probe_WithWrongOrMissingSecret_IsUnauthorizedNotUnreachable()
    {
        await CertPemManager.Instance.Init(new Config { GuiItem = new GUIItem() });
        var secret = RandomSecret();
        await using var server = new FakeClashApi(secret);

        var wrong = await CoreLivenessProbe.ProbeClashApiWithSecretAsync(server.Port, RandomSecret());
        await wrong.Ok.Should().BeFalse();
        await wrong.Auth.Should().BeEqualTo(EClashApiAuth.Unauthorized);

        var missing = await CoreLivenessProbe.ProbeClashApiWithSecretAsync(server.Port, string.Empty);
        await missing.Ok.Should().BeFalse();
        await missing.Auth.Should().BeEqualTo(EClashApiAuth.Unauthorized);
    }

    [Test]
    public async Task Probe_ClosedPort_IsUnreachable()
    {
        await CertPemManager.Instance.Init(new Config { GuiItem = new GUIItem() });
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var (ok, auth) = await CoreLivenessProbe.ProbeClashApiWithSecretAsync(port, RandomSecret());

        await ok.Should().BeFalse();
        await auth.Should().BeEqualTo(EClashApiAuth.Unreachable);
    }

    [Test]
    public async Task Probe_ProductionPath_UsesEndpointSecret()
    {
        await CertPemManager.Instance.Init(new Config { GuiItem = new GUIItem() });
        // Боевой путь берёт секрет из ClashApiEndpoint: запрос должен быть принят сервером,
        // который ждёт именно этот секрет (порт подставляем свой — адрес в тесте не важен).
        await using var server = new FakeClashApi(ClashApiEndpoint.Secret);

        var (ok, _) = await CoreLivenessProbe.ProbeClashApiWithSecretAsync(server.Port, ClashApiEndpoint.Secret);

        await ok.Should().BeTrue();
        // И заголовок, который строит продовый код, содержит тот же секрет.
        using var request = ClashApiEndpoint.CreateRequest(HttpMethod.Get, "/proxies");
        await request.Headers.Authorization!.Scheme.Should().BeEqualTo("Bearer");
        await request.Headers.Authorization.Parameter.Should().BeEqualTo(ClashApiEndpoint.Secret);
    }
}
