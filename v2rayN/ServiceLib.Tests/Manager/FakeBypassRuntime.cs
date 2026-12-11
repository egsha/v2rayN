namespace ServiceLib.Tests.Manager;

/// <summary>
///     W16: подделка системного окружения bypass. Ни systemd, ни curl, ни TUN не вызываются —
///     тесты проверяют решения state machine, endpoint и watchdog, а не живую сеть (карточка W16-1
///     запрещает трогать реальную службу).
/// </summary>
internal sealed class FakeBypassRuntime : IBypassRuntime
{
    public string Mode { get; set; } = "app";
    public Func<Task>? ReloadHandler { get; set; }
    public bool ServiceActive { get; set; }
    public bool TunPresent { get; set; }
    public bool DirectOk { get; set; } = true;
    public bool? DirectOkAfterStop { get; set; }
    public bool TunnelOk { get; set; } = true;
    public bool StopOk { get; set; } = true;
    public bool StartOk { get; set; } = true;
    public bool ReloadOk { get; set; } = true;
    public string? Iface { get; set; } = "wlp2s0";
    public bool DnsOk { get; set; } = true;
    public List<string> Calls { get; } = [];

    private int _directProbes;

    public Task WaitForWatchdogIdleAsync(TimeSpan timeout, CancellationToken ct)
    {
        Calls.Add($"wait-watchdog:{timeout.TotalSeconds:0}");
        return Task.CompletedTask;
    }

    public Task<string?> DetectPhysicalInterfaceAsync(CancellationToken ct)
    {
        Calls.Add("detect-iface");
        return Task.FromResult(Iface);
    }

    public Task<BypassProbe> ProbeDirectAsync(string? iface, CancellationToken ct)
    {
        Calls.Add($"probe-direct:{iface ?? "-"}");
        _directProbes++;
        var ok = _directProbes > 1 && DirectOkAfterStop is not null ? DirectOkAfterStop.Value : DirectOk;
        return Task.FromResult(ok
            ? new BypassProbe(true, "178.70.124.51", 240, null)
            : new BypassProbe(false, null, 8000, "curl exit 28"));
    }

    public Task<BypassProbe> ProbeTunnelAsync(CancellationToken ct)
    {
        Calls.Add("probe-tunnel");
        return Task.FromResult(TunnelOk
            ? new BypassProbe(true, "95.177.109.138", 300, null)
            : new BypassProbe(false, null, 10000, "timeout"));
    }

    public Task<bool> DnsResolvesAsync(CancellationToken ct) => Task.FromResult(DnsOk);

    public Task<bool> TunPresentAsync(CancellationToken ct) => Task.FromResult(TunPresent);

    public Task<BypassRoute> RouteGetAsync(CancellationToken ct)
        => Task.FromResult(new BypassRoute(!TunPresent, TunPresent ? "singbox_tun" : "wlp2s0"));

    public Task<bool> ServiceActiveAsync(CancellationToken ct) => Task.FromResult(ServiceActive);

    public Task StopAppCoreAsync()
    {
        Calls.Add("stop-app-core");
        return Task.CompletedTask;
    }

    public Task<bool> StopServiceAsync(CancellationToken ct)
    {
        Calls.Add("stop-service");
        if (StopOk)
        {
            ServiceActive = false;
            TunPresent = false;
        }
        return Task.FromResult(StopOk);
    }

    public Task<bool> StartServiceAsync(CancellationToken ct)
    {
        Calls.Add("start-service");
        if (StartOk)
        {
            ServiceActive = true;
            TunPresent = true;
        }
        return Task.FromResult(StartOk);
    }

    public Task<bool> ReloadAsync(CancellationToken ct)
    {
        Calls.Add("reload");
        if (ReloadOk)
        {
            ServiceActive = true;
            TunPresent = true;
        }
        return ReloadHandler is null ? Task.FromResult(ReloadOk) : InvokeHandlerAsync();
    }

    private async Task<bool> InvokeHandlerAsync()
    {
        await ReloadHandler!.Invoke();
        return ReloadOk;
    }

    public Task<bool> WaitForCoreStoppedAsync(TimeSpan timeout, CancellationToken ct)
    {
        Calls.Add("wait-stopped");
        return Task.FromResult(!ServiceActive && !TunPresent);
    }

    public Task<bool> WaitForCoreReadyAsync(TimeSpan timeout, CancellationToken ct)
    {
        Calls.Add("wait-ready");
        return Task.FromResult(ServiceActive && TunPresent);
    }
}
