namespace ServiceLib.Services;

/// <summary>
///     Реальная проверка живости для watchdog (R6): локальное ядро + ровно один внешний запрос
///     через туннель, с таймаутом не больше 5 секунд.
///     <para>
///         Внешний запрос идёт через SOCKS-вход ядра (<c>inbound[0]</c>, дефолт 10808), а не «как
///         получится»: в режиме прокси прямой запрос прошёл бы мимо туннеля и дал ложное «всё хорошо».
///         Любой HTTP-ответ (включая 4xx/5xx) означает, что канал наружу работает.
///     </para>
///     <para>
///         Семантика совпадает с health-check CLI R5 (<c>tools/v2rayn_ctl/health.py</c>): ядро живо
///         и наружу есть связь.
///     </para>
/// </summary>
public sealed class WatchdogHealthProbe(Func<Config>? configAccessor = null)
{
    private const string UserAgent = "v2rayN-Liberty-watchdog/1.0 (+R6)";

    private readonly Func<Config> _configAccessor = configAccessor ?? (() => ConfigTextHandler.Config);

    /// <summary>Проверить живость. Никогда не бросает: провал возвращается как <see cref="WatchdogHealth" />.</summary>
    public async Task<WatchdogHealth> CheckAsync(WatchdogSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var config = _configAccessor();
        CoreLiveness liveness;
        try
        {
            liveness = await CoreLivenessProbe.CheckAsync(config, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return WatchdogHealth.Degraded(false, $"core liveness probe failed: {ex.Message}");
        }

        if (!liveness.CoreAlive)
        {
            return new WatchdogHealth(false, false,
                $"core is not running (service={liveness.ServiceActive}, socks={liveness.ProxyListening}, clash={liveness.ClashReachable})",
                liveness.AppStartedCore || liveness.ServiceActive);
        }

        var probe = await ProbeExternalAsync(config, settings, ct);
        if (!probe.Ok)
        {
            return new WatchdogHealth(true, false, $"no connectivity through the tunnel: {probe.Error}");
        }

        return WatchdogHealth.Healthy($"ok in {probe.ElapsedMs} ms");
    }

    /// <summary>
    ///     Один HTTP GET через SOCKS-вход ядра. Внутренний — чтобы тест мог поднять фальшивый
    ///     SOCKS5-сервер и доказать, что запрос действительно идёт через прокси, а не напрямую.
    /// </summary>
    internal async Task<(bool Ok, long ElapsedMs, string? Error)> ProbeExternalAsync(Config config,
        WatchdogSettings settings, CancellationToken ct)
    {
        // Порт берём только из собственного SOCKS-входа приложения: чужой клиент на 10808
        // (Happ/Hiddify) дал бы ложное «связь есть».
        var socksPort = config.Inbound
            ?.FirstOrDefault(item => item.Protocol == nameof(EInboundProtocol.socks))?.LocalPort ?? 0;
        if (socksPort <= 0)
        {
            return (false, 0, "socks inbound is not configured");
        }

        var timeout = settings.HealthTimeout;
        using var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"socks5://{Global.Loopback}:{socksPort}"),
            UseProxy = true,
            ConnectTimeout = timeout,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
        };
        using var client = new HttpClient(handler) { Timeout = timeout };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, settings.HealthUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            stopwatch.Stop();
            // Ответ получен — канал наружу работает даже при 4xx/5xx.
            return (true, stopwatch.ElapsedMilliseconds, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            stopwatch.Stop();
            return (false, stopwatch.ElapsedMilliseconds, $"timeout after {timeout.TotalSeconds:0.#}s");
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return (false, stopwatch.ElapsedMilliseconds, ex.Message);
        }
    }
}
