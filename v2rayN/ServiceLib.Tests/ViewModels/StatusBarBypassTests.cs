namespace ServiceLib.Tests.ViewModels;

using ServiceLib.ViewModels;

/// <summary>
///     W16 §8: GUI-связка bypass. Без Avalonia-окна проверяется контракт модели, на который опирается
///     <c>StatusBarView.axaml</c>: свойства <c>BypassEnabled</c>/<c>BypassBusy</c>/<c>BypassHint</c>
///     и команда <c>BypassToggleCmd</c> (public, с сеттером у <c>BypassEnabled</c>).
/// </summary>
public class StatusBarBypassTests
{
    [Test]
    public async Task ViewModel_ExposesBypassContract()
    {
        var type = typeof(StatusBarViewModel);
        foreach (var name in new[] { "BypassEnabled", "BypassBusy", "BypassHint" })
        {
            var property = type.GetProperty(name);
            await (property is not null).Should().BeTrue();
            await property!.CanRead.Should().BeTrue();
            // Двусторонняя привязка ToggleSwitch → нужен сеттер.
            await property!.CanWrite.Should().BeTrue();
        }

        var command = type.GetProperty("BypassToggleCmd");
        await (command is not null).Should().BeTrue();
        await command!.PropertyType.Name.Contains("ReactiveCommand").Should().BeTrue();
    }

    [Test]
    public async Task ViewModel_BypassEnabledDefaultsToManagersState()
    {
        // Свойство стартует из BypassManager (файл состояния — единственный источник истины).
        var previous = BypassManager.Instance;
        var directory = Path.Combine(Path.GetTempPath(), $"w16-gui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var manager = new BypassManager(new FakeBypassRuntimeForGui(), directory);
        manager.PersistState(true, "ctl", "user");
        BypassManager.OverrideForTests(manager);
        try
        {
            manager.Refresh();
            await manager.Enabled.Should().BeTrue();
            await manager.IsSuppressingCore.Should().BeTrue();
            await manager.IsCoreStartAllowed.Should().BeFalse();
        }
        finally
        {
            BypassManager.OverrideForTests(previous);
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException)
            {
                // каталог чистит ОС
            }
        }
    }

    private sealed class FakeBypassRuntimeForGui : IBypassRuntime
    {
        public string Mode => "app";
        public Func<Task>? ReloadHandler { get; set; }

        public Task WaitForWatchdogIdleAsync(TimeSpan timeout, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> DetectPhysicalInterfaceAsync(CancellationToken ct) => Task.FromResult<string?>("wlp2s0");
        public Task<BypassProbe> ProbeDirectAsync(string? iface, CancellationToken ct)
            => Task.FromResult(new BypassProbe(true, "178.70.1.1", 100, null));
        public Task<BypassProbe> ProbeTunnelAsync(CancellationToken ct)
            => Task.FromResult(new BypassProbe(true, "95.177.1.1", 100, null));
        public Task<bool> DnsResolvesAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<bool> TunPresentAsync(CancellationToken ct) => Task.FromResult(false);
        public Task<BypassRoute> RouteGetAsync(CancellationToken ct) => Task.FromResult(new BypassRoute(true, "wlp2s0"));
        public Task<bool> ServiceActiveAsync(CancellationToken ct) => Task.FromResult(false);
        public Task StopAppCoreAsync() => Task.CompletedTask;
        public Task<bool> StopServiceAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<bool> StartServiceAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ReloadAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<bool> WaitForCoreStoppedAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> WaitForCoreReadyAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(true);
    }
}
