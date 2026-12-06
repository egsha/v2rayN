namespace ServiceLib.Tests.Services;

/// <summary>
///     R6: план восстановления — лимит попыток, порядок backoff и выбор следующего узла.
///     Планировщик ничего не делает сам, поэтому «шторм» и «лишние переключения» видно в тесте.
/// </summary>
public class WatchdogPlannerTests
{
    private static string Flag(string iso2)
    {
        var sb = new StringBuilder();
        foreach (var c in iso2.ToUpperInvariant())
        {
            sb.Append(char.ConvertFromUtf32(0x1F1E6 + (c - 'A')));
        }

        return sb.ToString();
    }

    private static BestServerCandidate Node(string id, int delay, decimal download, string country = "Germany")
        => new(id, null, delay, download, 0m, $"{Flag("DE")}({country}) 203.0.113.1");

    private static WatchdogSettings Settings(int maxAttempts = 3, int failoverMaxNodes = 2)
        => WatchdogSettings.FromConfig(new WatchdogItem
        {
            MaxAttempts = maxAttempts,
            FailoverMaxNodes = failoverMaxNodes,
        });

    [Test]
    public async Task BuildPlan_ReconnectFirst_ThenFailoverWithBackoff()
    {
        var plan = WatchdogPlanner.BuildPlan(Settings(), ["node-b", "node-c"]);

        await plan.Count.Should().BeEqualTo(3);
        await plan[0].Attempt.Should().BeEqualTo(1);
        await plan[0].Action.Should().BeEqualTo(EWatchdogAction.Reconnect);
        await plan[0].DelayBefore.Should().BeEqualTo(TimeSpan.Zero);

        await plan[1].Attempt.Should().BeEqualTo(2);
        await plan[1].Action.Should().BeEqualTo(EWatchdogAction.Failover);
        await plan[1].TargetIndexId.Should().BeEqualTo("node-b");
        await plan[1].DelayBefore.Should().BeEqualTo(TimeSpan.FromSeconds(10));

        await plan[2].Attempt.Should().BeEqualTo(3);
        await plan[2].TargetIndexId.Should().BeEqualTo("node-c");
        await plan[2].DelayBefore.Should().BeEqualTo(TimeSpan.FromSeconds(20));
    }

    [Test]
    public async Task BuildPlan_IsLimitedByMaxAttempts()
    {
        var plan = WatchdogPlanner.BuildPlan(Settings(maxAttempts: 2), ["a", "b", "c"]);

        await plan.Count.Should().BeEqualTo(2);
        await plan[1].TargetIndexId.Should().BeEqualTo("a");
    }

    [Test]
    public async Task BuildPlan_IsLimitedByFailoverMaxNodes()
    {
        var plan = WatchdogPlanner.BuildPlan(Settings(maxAttempts: 5, failoverMaxNodes: 1), ["a", "b", "c"]);

        await plan.Count.Should().BeEqualTo(2);
    }

    [Test]
    public async Task BuildPlan_NoValidTargets_IsSingleReconnect_NoStorm()
    {
        // Ни одного валидного узла: повторять рестарт нельзя — ровно одно действие и пауза.
        var plan = WatchdogPlanner.BuildPlan(Settings(), []);

        await plan.Count.Should().BeEqualTo(1);
        await plan[0].Action.Should().BeEqualTo(EWatchdogAction.Reconnect);
    }

    [Test]
    public async Task BuildPlan_DuplicateTargets_AreCollapsed()
    {
        var plan = WatchdogPlanner.BuildPlan(Settings(), ["a", "a", "b"]);

        await plan.Count.Should().BeEqualTo(3);
        await plan[1].TargetIndexId.Should().BeEqualTo("a");
        await plan[2].TargetIndexId.Should().BeEqualTo("b");
    }

    [Test]
    public async Task SelectFailoverTargets_SkipsCurrent_KeepsW06Ranking()
    {
        var selection = BestServerSelector.Select(
        [
            Node("current", 40, 95m),
            Node("second", 60, 60m),
            Node("third", 80, 30m),
        ]);

        var targets = WatchdogPlanner.SelectFailoverTargets(selection, "current", 2);

        await targets.Count.Should().BeEqualTo(2);
        await targets[0].Should().BeEqualTo("second");
        await targets[1].Should().BeEqualTo("third");
    }

    [Test]
    public async Task SelectFailoverTargets_NeverPicksRussiaOrUnknownCountry()
    {
        var selection = BestServerSelector.Select(
        [
            Node("ru-node", 10, 100m, "Russia"),
            // Ни гео, ни имени — «страна неизвестна»: автовыбор такой узел не берёт.
            new BestServerCandidate("unknown-node", null, 20, 90m, 0m, null),
            Node("de-node", 90, 10m),
        ]);

        var targets = WatchdogPlanner.SelectFailoverTargets(selection, "current", 5);

        await targets.Count.Should().BeEqualTo(1);
        await targets[0].Should().BeEqualTo("de-node");
    }

    [Test]
    public async Task SelectFailoverTargets_NoSelection_ReturnsEmpty()
    {
        var targets = WatchdogPlanner.SelectFailoverTargets(null, "current", 3);

        await targets.Count.Should().BeEqualTo(0);
    }

    [Test]
    public async Task Cooldown_IsActiveOnlyUntilItsDeadline()
    {
        var cooldown = new WatchdogCooldown();
        var now = DateTimeOffset.UtcNow;

        cooldown.Start(now, TimeSpan.FromMinutes(10));

        await cooldown.IsActive(now.AddMinutes(1)).Should().BeTrue();
        await cooldown.IsActive(now.AddMinutes(11)).Should().BeFalse();

        cooldown.Clear();
        await cooldown.IsActive(now.AddMinutes(1)).Should().BeFalse();
    }
}
