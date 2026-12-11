namespace ServiceLib.Tests.Manager;

/// <summary>
///     W16 §9: watchdog не трогает ядро при включённом bypass — ни probe, ни recovery, ни ре-тест.
///     Проверяется на состоянии: тик возвращает outcome <c>bypass</c> и ничего не запускает.
/// </summary>
[NotInParallel]
public class WatchdogBypassTests
{
    private static async Task WithBypassEnabledAsync(Func<Task> body)
    {
        var previous = BypassManager.Instance;
        var directory = Path.Combine(Path.GetTempPath(), $"w16-watchdog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var runtime = new FakeBypassRuntime { ServiceActive = false, TunPresent = false };
        var manager = new BypassManager(runtime, directory);
        manager.PersistState(true, "app", "user");
        BypassManager.OverrideForTests(manager);
        try
        {
            await body();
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

    [Test]
    public async Task Tick_WhileBypass_OutcomeIsBypass_AndNoRecovery()
        => await WithBypassEnabledAsync(async () =>
        {
            BypassManager.Instance.Refresh();

            var tick = await WatchdogManager.Instance.TickAsync(CancellationToken.None);

            await tick.Outcome.Should().BeEqualTo("bypass");
            await tick.Attempts.Should().BeEqualTo(0);
            await tick.Health.IsHealthy.Should().BeFalse();
            await tick.Health.Detail.Should().BeEqualTo("bypass");
        });

    [Test]
    public async Task Status_ExposesBypassFlag()
        => await WithBypassEnabledAsync(async () =>
        {
            BypassManager.Instance.Refresh();
            var status = WatchdogManager.Instance.BuildStatus();

            await status["bypass"]!.GetValue<bool>().Should().BeTrue();
            await status["bypass_on_exhausted"]!.GetValue<bool>().Should().BeFalse();
        });

    [Test]
    public async Task WaitForTickIdle_ReturnsTrue_WhenNoTickRunning()
    {
        var idle = await WatchdogManager.Instance.WaitForTickIdleAsync(TimeSpan.FromMilliseconds(200),
            CancellationToken.None);
        await idle.Should().BeTrue();
    }

    [Test]
    public async Task BypassOnExhausted_DefaultsToFalse()
    {
        var settings = WatchdogSettings.FromConfig(new WatchdogItem());
        await settings.BypassOnExhausted.Should().BeFalse();

        var enabled = WatchdogSettings.FromConfig(new WatchdogItem { BypassOnExhausted = true });
        await enabled.BypassOnExhausted.Should().BeTrue();
    }
}
