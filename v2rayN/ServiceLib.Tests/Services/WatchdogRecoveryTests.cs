namespace ServiceLib.Tests.Services;

/// <summary>
///     R6: исполнитель восстановления. Проверяются backoff, лимит попыток, порядок «рестарт → failover»,
///     запись инцидента и поведение без валидных узлов. Ядро/сеть/БД не нужны — runtime подменён.
/// </summary>
public class WatchdogRecoveryTests
{
    private static readonly WatchdogHealth Unhealthy = new(true, false, "no connectivity through the tunnel");
    private static readonly WatchdogHealth Healthy = WatchdogHealth.Healthy("ok in 120 ms");

    private sealed class FakeRuntime(WatchdogHealth fallback, params WatchdogHealth[] script) : IWatchdogRuntime
    {
        private readonly Queue<WatchdogHealth> _health = new(script);

        public DateTimeOffset Now { get; private set; } = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        public List<TimeSpan> Delays { get; } = [];
        public List<string> Actions { get; } = [];
        public Func<string, WatchdogActionResult>? OnAction { get; set; }
        public bool ThrowOnReconnect { get; set; }
        public bool ThrowOnDelay { get; set; }

        public Task<WatchdogHealth> CheckHealthAsync(CancellationToken ct)
        {
            Now += TimeSpan.FromSeconds(1);
            return Task.FromResult(_health.Count > 0 ? _health.Dequeue() : fallback);
        }

        public Task DelayAsync(TimeSpan delay, CancellationToken ct)
        {
            if (ThrowOnDelay)
            {
                throw new OperationCanceledException();
            }

            Delays.Add(delay);
            Now += delay;
            return Task.CompletedTask;
        }

        public Task<WatchdogActionResult> ReconnectAsync(CancellationToken ct) => Act("reconnect");

        public Task<WatchdogActionResult> FailoverAsync(string indexId, CancellationToken ct) => Act($"failover:{indexId}");

        private Task<WatchdogActionResult> Act(string name)
        {
            Actions.Add(name);
            Now += TimeSpan.FromSeconds(2);
            if (ThrowOnReconnect && name == "reconnect")
            {
                throw new InvalidOperationException("boom");
            }

            return Task.FromResult(OnAction?.Invoke(name) ?? WatchdogActionResult.Success());
        }
    }

    private sealed class TempJournal : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(),
            "v2rayn-watchdog-" + Guid.NewGuid().ToString("N"));

        public IncidentJournal Journal { get; }

        public TempJournal()
        {
            Journal = new IncidentJournal(Path.Combine(Directory, "incidents.log"));
        }

        public List<JsonObject> Lines()
        {
            if (!File.Exists(Journal.FilePath))
            {
                return [];
            }

            return File.ReadAllLines(Journal.FilePath)
                .Where(line => line.IsNotEmpty())
                .Select(line => JsonNode.Parse(line)!.AsObject())
                .ToList();
        }

        public void Dispose()
        {
            try
            {
                if (System.IO.Directory.Exists(Directory))
                {
                    System.IO.Directory.Delete(Directory, true);
                }
            }
            catch
            {
                // ignored
            }
        }
    }

    private static WatchdogSettings Settings(int maxAttempts = 3, int failoverMaxNodes = 2)
        => WatchdogSettings.FromConfig(new WatchdogItem
        {
            MaxAttempts = maxAttempts,
            FailoverMaxNodes = failoverMaxNodes,
            BackoffBaseSeconds = 10,
            BackoffMaxSeconds = 120,
            CooldownSeconds = 600,
        });

    [Test]
    public async Task Run_HealthyInput_DoesNotTouchAnything()
    {
        using var temp = new TempJournal();
        var runtime = new FakeRuntime(Healthy);
        var recovery = new WatchdogRecovery(Settings(), runtime, temp.Journal);

        var result = await recovery.RunAsync(Healthy, ["node-b"], CancellationToken.None);

        await result.Outcome.Should().BeEqualTo(WatchdogRecoveryResult.OutcomeHealthy);
        await result.Attempts.Should().BeEqualTo(0);
        await runtime.Actions.Count.Should().BeEqualTo(0);
        await temp.Lines().Count.Should().BeEqualTo(0);
    }

    [Test]
    public async Task Run_ReconnectRecovers_LogsDetectedActionRecoveredWithDowntime()
    {
        using var temp = new TempJournal();
        var runtime = new FakeRuntime(Unhealthy, Unhealthy, Healthy);
        var recovery = new WatchdogRecovery(Settings(), runtime, temp.Journal);

        var result = await recovery.RunAsync(Unhealthy, ["node-b"], CancellationToken.None);

        await result.Recovered.Should().BeTrue();
        await result.Outcome.Should().BeEqualTo(WatchdogRecoveryResult.OutcomeRecovered);
        await result.Attempts.Should().BeEqualTo(1);
        await result.Downtime.Should().BeGreaterThan(TimeSpan.Zero);
        await runtime.Actions.Count.Should().BeEqualTo(1);
        await runtime.Actions[0].Should().BeEqualTo("reconnect");

        var lines = temp.Lines();
        await lines.Count.Should().BeEqualTo(3);
        await lines[0]["event"]!.GetValue<string>().Should().BeEqualTo(IncidentEvent.Detected);
        await lines[0]["external_alive"]!.GetValue<bool>().Should().BeFalse();
        await lines[1]["event"]!.GetValue<string>().Should().BeEqualTo(IncidentEvent.Action);
        await lines[1]["action"]!.GetValue<string>().Should().BeEqualTo("reconnect");
        await lines[1]["result"]!.GetValue<string>().Should().BeEqualTo("ok");
        await lines[2]["event"]!.GetValue<string>().Should().BeEqualTo(IncidentEvent.Recovered);
        await lines[2]["result"]!.GetValue<string>().Should().BeEqualTo("recovered");
        await lines[2]["downtime_s"]!.GetValue<double>().Should().BeGreaterThan(0d);
        await lines[2]["schema"]!.GetValue<string>().Should().BeEqualTo(IncidentJournal.SchemaName);
    }

    [Test]
    public async Task Run_FailedReconnect_BacksOffThenFailsOverToNextNode()
    {
        using var temp = new TempJournal();
        var runtime = new FakeRuntime(Unhealthy, Unhealthy, Unhealthy, Healthy)
        {
            OnAction = name => name == "reconnect"
                ? WatchdogActionResult.Failure("core did not start")
                : WatchdogActionResult.Success(),
        };
        var recovery = new WatchdogRecovery(Settings(), runtime, temp.Journal);

        var result = await recovery.RunAsync(Unhealthy, ["node-b", "node-c"], CancellationToken.None);

        await result.Recovered.Should().BeTrue();
        await result.Attempts.Should().BeEqualTo(2);
        await runtime.Actions.SequenceEqual(new[] { "reconnect", "failover:node-b" }).Should().BeTrue();
        await runtime.Delays.Count.Should().BeEqualTo(1);
        await runtime.Delays[0].Should().BeEqualTo(TimeSpan.FromSeconds(10));

        var lines = temp.Lines();
        await lines.Count.Should().BeEqualTo(4);
        await lines[1]["result"]!.GetValue<string>().Should().BeEqualTo("failed");
        await lines[1]["error"]!.GetValue<string>().Should().BeEqualTo("core did not start");
        await lines[2]["action"]!.GetValue<string>().Should().BeEqualTo("failover");
        await lines[2]["target"]!.GetValue<string>().Should().BeEqualTo("node-b");
        await lines[3]["event"]!.GetValue<string>().Should().BeEqualTo(IncidentEvent.Recovered);
        await lines[3]["target"]!.GetValue<string>().Should().BeEqualTo("node-b");
    }

    [Test]
    public async Task Run_AllAttemptsFail_StopsAtLimitAndReportsCooldown()
    {
        using var temp = new TempJournal();
        var runtime = new FakeRuntime(Unhealthy);
        var recovery = new WatchdogRecovery(Settings(maxAttempts: 3, failoverMaxNodes: 2), runtime, temp.Journal);

        var result = await recovery.RunAsync(Unhealthy, ["node-b", "node-c"], CancellationToken.None);

        await result.Recovered.Should().BeFalse();
        await result.Outcome.Should().BeEqualTo(WatchdogRecoveryResult.OutcomeExhausted);
        await result.Attempts.Should().BeEqualTo(3);
        await runtime.Actions.Count.Should().BeEqualTo(3);
        await runtime.Delays.SequenceEqual(new[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20) })
            .Should().BeTrue();

        var last = temp.Lines()[^1];
        await last["event"]!.GetValue<string>().Should().BeEqualTo(IncidentEvent.Exhausted);
        await last["next_check_in_s"]!.GetValue<int>().Should().BeEqualTo(600);
        await last["downtime_s"]!.GetValue<double>().Should().BeGreaterThan(0d);
    }

    [Test]
    public async Task Run_NoValidNode_DoesOneReconnectAndExplainsWhy()
    {
        using var temp = new TempJournal();
        var runtime = new FakeRuntime(Unhealthy);
        var recovery = new WatchdogRecovery(Settings(), runtime, temp.Journal);

        var result = await recovery.RunAsync(Unhealthy, [], CancellationToken.None);

        await result.Recovered.Should().BeFalse();
        await result.Outcome.Should().BeEqualTo(WatchdogRecoveryResult.OutcomeExhausted);
        await result.Attempts.Should().BeEqualTo(1);
        await runtime.Actions.Count.Should().BeEqualTo(1);

        var last = temp.Lines()[^1];
        await last["detail"]!.GetValue<string>().Should().BeEqualTo("no_valid_node");
    }

    [Test]
    public async Task Run_ActionThrows_IsCaughtAndRecorded()
    {
        using var temp = new TempJournal();
        var runtime = new FakeRuntime(Unhealthy, Unhealthy, Unhealthy, Healthy)
        {
            ThrowOnReconnect = true,
        };
        var recovery = new WatchdogRecovery(Settings(), runtime, temp.Journal);

        var result = await recovery.RunAsync(Unhealthy, ["node-b"], CancellationToken.None);

        await result.Recovered.Should().BeTrue();
        var lines = temp.Lines();
        await lines[1]["result"]!.GetValue<string>().Should().BeEqualTo("failed");
        await lines[1]["error"]!.GetValue<string>().Should().BeEqualTo("boom");
    }

    [Test]
    public async Task Run_RecoveredBeforeAction_IsSelfHealedWithoutActions()
    {
        using var temp = new TempJournal();
        var runtime = new FakeRuntime(Unhealthy, Healthy);
        var recovery = new WatchdogRecovery(Settings(), runtime, temp.Journal);

        var result = await recovery.RunAsync(Unhealthy, ["node-b"], CancellationToken.None);

        await result.Outcome.Should().BeEqualTo(WatchdogRecoveryResult.OutcomeSelfHealed);
        await result.Attempts.Should().BeEqualTo(0);
        await runtime.Actions.Count.Should().BeEqualTo(0);

        var recovered = temp.Lines()[^1];
        await recovered["event"]!.GetValue<string>().Should().BeEqualTo(IncidentEvent.Recovered);
        await recovered["action"].Should().BeNull();
    }

    [Test]
    public async Task Run_CancelledDuringBackoff_ReturnsCancelledWithoutThrowing()
    {
        using var temp = new TempJournal();
        var runtime = new FakeRuntime(Unhealthy, Unhealthy, Unhealthy)
        {
            OnAction = _ => WatchdogActionResult.Failure("still down"),
            ThrowOnDelay = true,
        };
        var recovery = new WatchdogRecovery(Settings(), runtime, temp.Journal);

        var result = await recovery.RunAsync(Unhealthy, ["node-b"], CancellationToken.None);

        await result.Outcome.Should().BeEqualTo(WatchdogRecoveryResult.OutcomeCancelled);
        await result.Recovered.Should().BeFalse();
    }
}
