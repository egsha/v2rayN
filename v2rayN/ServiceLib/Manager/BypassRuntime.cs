using CliWrap;
using CliWrap.Buffered;

namespace ServiceLib.Manager;

/// <summary>
///     Системные действия, нужные <see cref="BypassManager" /> (W16). Отделено интерфейсом, чтобы
///     state machine проверялась юнит-тестами **без** systemd, без сети и без реального снятия TUN:
///     тесты подставляют фейковую реализацию и проверяют решения, а не «должно работать».
/// </summary>
public interface IBypassRuntime
{
    /// <summary><c>app</c> (штатный режим) либо <c>ctl-direct</c> (пишет CLI при мёртвом приложении).</summary>
    string Mode { get; }

    /// <summary>Тот же путь применения, что у UI: <c>MainWindowViewModel.Reload</c>.</summary>
    Func<Task>? ReloadHandler { get; set; }

    /// <summary>Дождаться завершения текущего тика watchdog (§2.9) или превысить таймаут.</summary>
    Task WaitForWatchdogIdleAsync(TimeSpan timeout, CancellationToken ct);

    /// <summary>Физический интерфейс (wifi/ethernet) из <c>ip route show default</c>/<c>nmcli</c>.</summary>
    Task<string?> DetectPhysicalInterfaceAsync(CancellationToken ct);

    Task<BypassProbe> ProbeDirectAsync(string? iface, CancellationToken ct);

    Task<BypassProbe> ProbeTunnelAsync(CancellationToken ct);

    Task<bool> DnsResolvesAsync(CancellationToken ct);

    Task<bool> TunPresentAsync(CancellationToken ct);

    Task<BypassRoute> RouteGetAsync(CancellationToken ct);

    Task<bool> ServiceActiveAsync(CancellationToken ct);

    Task StopAppCoreAsync();

    Task<bool> StopServiceAsync(CancellationToken ct);

    Task<bool> StartServiceAsync(CancellationToken ct);

    Task<bool> ReloadAsync(CancellationToken ct);

    /// <summary>Ждать, пока служба не активна и TUN не осталось (≤ timeout).</summary>
    Task<bool> WaitForCoreStoppedAsync(TimeSpan timeout, CancellationToken ct);

    /// <summary>Ждать готовности ядра: служба активна + TUN + локальный SOCKS отвечает.</summary>
    Task<bool> WaitForCoreReadyAsync(TimeSpan timeout, CancellationToken ct);
}

/// <summary>Реальная реализация: systemd через <see cref="CoreServiceController" />, сеть — через <c>curl</c>.</summary>
public sealed class BypassRuntime : IBypassRuntime
{
    private const string Tag = "BypassRuntime";

    /// <summary>Прямой запрос: таймаут 8 с (контракт §4.1); через туннель — 10 с.</summary>
    private const int DirectTimeoutSeconds = 8;

    private const int TunnelTimeoutSeconds = 10;

    public static BypassRuntime Default { get; } = new();

    public string Mode => "app";

    public Func<Task>? ReloadHandler { get; set; }

    public async Task WaitForWatchdogIdleAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await WatchdogManager.Instance.WaitForTickIdleAsync(timeout, ct);
        }
        catch (Exception ex)
        {
            // Тик не завершился — не блокируем bypass: флаг выставляется до остановки ядра,
            // а watchdog проверяет его перед каждым действием recovery (§2.9).
            Logging.SaveLog($"{Tag}: watchdog tick не подтвердил простой за {timeout.TotalSeconds:0} с: {ex.Message}");
        }
    }

    public async Task<string?> DetectPhysicalInterfaceAsync(CancellationToken ct)
    {
        var route = await RunAsync("ip", ["route", "show", "default"], ct);
        var iface = BypassManager.ParseDefaultRouteInterface(route.Output);
        if (!iface.IsNullOrEmpty())
        {
            return iface;
        }

        // Эвристика 2: nmcli — единственный подключённый wifi/ethernet.
        var nmcli = await RunAsync("nmcli", ["-t", "-f", "DEVICE,TYPE,STATE", "device", "status"], ct);
        if (nmcli.ExitCode == 0)
        {
            foreach (var line in nmcli.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split(':');
                if (parts.Length >= 3
                    && parts[1] is "wifi" or "ethernet"
                    && parts[2].StartsWith("connected", StringComparison.Ordinal))
                {
                    return parts[0];
                }
            }
        }

        // Fallback из контракта: wlp2s0, если эвристика не сработала.
        return "wlp2s0";
    }

    public Task<BypassProbe> ProbeDirectAsync(string? iface, CancellationToken ct)
        => ProbeAsync(iface.IsNullOrEmpty()
                ? ["-sS", "-m", DirectTimeoutSeconds.ToString(), BypassManager.ProbeUrl]
                : ["-sS", "-m", DirectTimeoutSeconds.ToString(), "--interface", iface!, BypassManager.ProbeUrl],
            ct);

    public Task<BypassProbe> ProbeTunnelAsync(CancellationToken ct)
    {
        var port = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        return ProbeAsync(
            ["-sS", "-m", TunnelTimeoutSeconds.ToString(), "--socks5-hostname", $"{Global.Loopback}:{port}",
                BypassManager.ProbeUrl],
            ct);
    }

    public async Task<bool> DnsResolvesAsync(CancellationToken ct)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(new Uri(BypassManager.ProbeUrl).Host, ct);
            return addresses.Length > 0;
        }
        catch (Exception ex)
        {
            Logging.SaveLogDebug($"{Tag}: DNS-проверка не прошла: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> TunPresentAsync(CancellationToken ct)
    {
        var link = await RunAsync("ip", ["-br", "link", "show"], ct);
        return BypassManager.ParseTunInterfaces(link.Output).Count > 0;
    }

    public async Task<BypassRoute> RouteGetAsync(CancellationToken ct)
    {
        var result = await RunAsync("ip", ["route", "get", "1.1.1.1"], ct);
        if (result.ExitCode != 0)
        {
            return BypassRoute.Unknown;
        }

        var link = await RunAsync("ip", ["-br", "link", "show"], ct);
        var tunInterfaces = BypassManager.ParseTunInterfaces(link.Output);
        var usesTun = BypassManager.RouteUsesTun(result.Output, tunInterfaces);
        var device = ExtractDevice(result.Output);
        return new BypassRoute(!usesTun, device);
    }

    public async Task<bool> ServiceActiveAsync(CancellationToken ct)
    {
        try
        {
            return await CoreServiceController.Instance.IsActiveAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: is-active не выполнен", ex);
            return false;
        }
    }

    public async Task StopAppCoreAsync()
    {
        try
        {
            await CoreManager.Instance.CoreStop();
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: CoreStop", ex);
        }
    }

    /// <summary>
    ///     Остановка службы. Вызывается <b>независимо</b> от <c>CoreManager._serviceManaged</c>
    ///     (требование root-cause F2): юнит, поднятый systemd, тоже должен гаситься.
    /// </summary>
    public async Task<bool> StopServiceAsync(CancellationToken ct)
    {
        try
        {
            var result = await CoreServiceController.Instance.StopAsync();
            if (result.Success)
            {
                return true;
            }

            // «stop» неактивной службы — успех; systemctl в этом случае тоже возвращает 0,
            // поэтому ненулевой код означает реальную ошибку (нет sudoers-правила, отказ polkit).
            var state = await CoreServiceController.Instance.GetStateAsync();
            return state is ECoreServiceState.Inactive or ECoreServiceState.Failed;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: systemctl stop", ex);
            return false;
        }
    }

    public async Task<bool> StartServiceAsync(CancellationToken ct)
    {
        try
        {
            var result = await CoreServiceController.Instance.StartAsync();
            return result.Success;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: systemctl start", ex);
            return false;
        }
    }

    public async Task<bool> ReloadAsync(CancellationToken ct)
    {
        var handler = ReloadHandler;
        if (handler is null)
        {
            // Приложение без главной модели (например, CLI в деградированном режиме) — стартуем службу напрямую.
            return await StartServiceAsync(ct);
        }

        try
        {
            await handler();
            return true;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: Reload при bypass off", ex);
            return false;
        }
    }

    public async Task<bool> WaitForCoreStoppedAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var active = await ServiceActiveAsync(ct);
            var tun = await TunPresentAsync(ct);
            if (!active && !tun)
            {
                return true;
            }
            await Task.Delay(250, ct);
        }

        return false;
    }

    public async Task<bool> WaitForCoreReadyAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        var port = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await ServiceActiveAsync(ct) && await TunPresentAsync(ct) && await SocksAnswersAsync(port, ct))
            {
                return true;
            }
            await Task.Delay(500, ct);
        }

        return false;
    }

    private static async Task<bool> SocksAnswersAsync(int port, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            await client.ConnectAsync(Global.Loopback, port, timeout.Token);
            var stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, timeout.Token);
            var buffer = new byte[2];
            var read = await stream.ReadAsync(buffer.AsMemory(0, 2), timeout.Token);
            return read == 2 && buffer[0] == 0x05;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? ExtractDevice(string? routeGetOutput)
    {
        if (routeGetOutput.IsNullOrEmpty())
        {
            return null;
        }
        var index = routeGetOutput.IndexOf(" dev ", StringComparison.Ordinal);
        if (index < 0)
        {
            return null;
        }
        return routeGetOutput[(index + 5)..].TrimStart().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
    }

    private static async Task<BypassProbe> ProbeAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = await RunAsync("curl", arguments, ct);
        stopwatch.Stop();
        if (result.ExitCode != 0)
        {
            var error = string.IsNullOrWhiteSpace(result.Output)
                ? $"curl exit {result.ExitCode}"
                : result.Output.Trim();
            return new BypassProbe(false, null, stopwatch.ElapsedMilliseconds, error);
        }

        var ip = BypassManager.ParseIp(result.Output);
        return new BypassProbe(ip is not null, ip, stopwatch.ElapsedMilliseconds,
            ip is null ? "ответ не похож на IP" : null);
    }

    private static async Task<BypassCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
        CancellationToken ct)
    {
        try
        {
            var result = await Cli.Wrap(fileName)
                .WithArguments(arguments)
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(ct);
            var output = string.Join(Environment.NewLine,
                new[] { result.StandardOutput, result.StandardError }
                    .Where(text => text.IsNotEmpty())
                    .Select(text => text.Trim()));
            return new BypassCommandResult(result.ExitCode, output);
        }
        catch (Exception ex)
        {
            Logging.SaveLogDebug($"{Tag}: {fileName} {string.Join(' ', arguments)} — {ex.Message}");
            return new BypassCommandResult(-1, ex.Message);
        }
    }
}

/// <summary>Результат одного системного вызова (systemctl/ip/curl).</summary>
internal readonly record struct BypassCommandResult(int ExitCode, string Output)
{
    public bool Success => ExitCode == 0;
}
