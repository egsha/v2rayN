namespace ServiceLib.Services;

/// <summary>
///     Живость локального ядра — одна реализация на все потребители (control layer R5, watchdog R6).
///     Проверка не ходит в интернет: служба <c>v2rayn-core</c>, локальный SOCKS-порт и Clash API
///     доступны только на loopback.
/// </summary>
/// <param name="ServiceActive">Юнит <c>v2rayn-core.service</c> активен (или активируется).</param>
/// <param name="ProxyListening">Локальный SOCKS-порт отвечает на TCP-подключение.</param>
/// <param name="ClashReachable">Clash API ядра отвечает на loopback.</param>
/// <param name="RunningCoreType">Тип ядра, который приложение считает запущенным (<c>0</c> — не запускало).</param>
public readonly record struct CoreLiveness(
    bool ServiceActive,
    bool ProxyListening,
    bool ClashReachable,
    ECoreType RunningCoreType)
{
    /// <summary>
    ///     Ядро живо, если активна служба <c>v2rayn-core</c> либо приложение само запускало ядро
    ///     и его локальный порт/Clash API отвечают. Прослушивание SOCKS-порта само по себе ничего
    ///     не доказывает: на 10808 может сидеть другой клиент (Happ/Hiddify).
    /// </summary>
    public bool CoreAlive => ServiceActive || (AppStartedCore && (ProxyListening || ClashReachable));

    /// <summary>Приложение когда-либо запускало ядро (признак «watchdog вообще уместен»).</summary>
    public bool AppStartedCore => (int)RunningCoreType != 0;
}

/// <summary>Пробы живости ядра и локального порта. Таймауты короткие: это health-check, а не тест скорости.</summary>
public static class CoreLivenessProbe
{
    /// <summary>Порт локального входа по протоколу (<c>socks</c> = база, остальные — смещения enum).</summary>
    public static int GetLocalPort(Config config, EInboundProtocol protocol)
    {
        var localPort = config.Inbound?.FirstOrDefault(item => item.Protocol == nameof(EInboundProtocol.socks))
            ?.LocalPort ?? 10808;
        return localPort + (int)protocol;
    }

    /// <summary>Собрать состояние живости ядра. Никогда не бросает: провал любой пробы = <c>false</c>.</summary>
    public static async Task<CoreLiveness> CheckAsync(Config config, CancellationToken ct = default)
    {
        var serviceActive = await CoreServiceController.Instance.IsActiveAsync();
        var proxyListening = await ProbeLocalPortAsync(GetLocalPort(config, EInboundProtocol.socks), ct);

        // Clash-порт вычисляется из конфига приложения; на самом раннем старте конфига ещё нет.
        var clashPort = 0;
        try
        {
            clashPort = AppManager.Instance.StatePort2;
        }
        catch
        {
            // ignored — считаем Clash API недоступным, остальные пробы достаточны
        }

        var clashReachable = await ProbeClashApiAsync(clashPort, ct);
        return new CoreLiveness(serviceActive, proxyListening, clashReachable, AppManager.Instance.RunningCoreType);
    }

    /// <summary>TCP-подключение к loopback-порту с коротким таймаутом (по умолчанию 700 мс).</summary>
    public static async Task<bool> ProbeLocalPortAsync(int port, CancellationToken ct = default,
        TimeSpan? timeout = null)
    {
        if (port <= 0)
        {
            return false;
        }
        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout ?? TimeSpan.FromMilliseconds(700));
            await client.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>HTTP-запрос к Clash API на loopback (по умолчанию 1200 мс).</summary>
    public static async Task<bool> ProbeClashApiAsync(int port, CancellationToken ct = default,
        TimeSpan? timeout = null)
    {
        if (port <= 0)
        {
            return false;
        }
        try
        {
            using var client = HttpClientHelper.Instance.GetHttpClient(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout ?? TimeSpan.FromMilliseconds(1200));
            using var response = await client.GetAsync($"{Global.HttpProtocol}{Global.Loopback}:{port}/proxies", cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}
