using System.Collections.Concurrent;

namespace ServiceLib.Tests.Services;

/// <summary>
///     Очередь фонового прогона R3: параллелизм ≤ N, изоляция падений, таймаут узла,
///     отмена/перезапуск. Сеть не используется — probe подменяется тестовой реализацией.
/// </summary>
public class SpeedtestBatchQueueTests
{
    private static SpeedtestBatchOptions Options(int concurrency, int nodeTimeoutSeconds = 30) => new()
    {
        MaxConcurrency = concurrency,
        NodeTimeout = TimeSpan.FromSeconds(nodeTimeoutSeconds),
        PersistResults = false,
    };

    private static List<SpeedtestTarget> Targets(int count) =>
        Enumerable.Range(0, count).Select(i => new SpeedtestTarget($"id{i}", $"node {i}")).ToList();

    [Test]
    public async Task RunAsync_ShouldNeverRunMoreThanMaxConcurrency()
    {
        var probe = new DelegateProbe(async (target, _, ct) =>
        {
            await Task.Delay(30, ct);
            return new SpeedtestNodeOutcome(target.IndexId, true, 10, 12.5m, 6.25m, null);
        });
        var queue = new SpeedtestBatchQueue(probe);

        var progress = await queue.RunAsync(Targets(12), Options(3));

        await (probe.MaxObserved <= 3).Should().BeTrue();
        // 12 задач по 30 мс при лимите 3 обязаны заполнить все три слота.
        await probe.MaxObserved.Should().BeEqualTo(3);
        await progress.Total.Should().BeEqualTo(12);
        await progress.Completed.Should().BeEqualTo(12);
        await progress.Failed.Should().BeEqualTo(0);
        await queue.IsRunning.Should().BeFalse();
    }

    [Test]
    public async Task RunAsync_ShouldReportProgressUpToTotal()
    {
        var progressSnapshots = new List<SpeedtestBatchProgress>();
        var probe = new DelegateProbe((target, _, _) =>
            Task.FromResult(new SpeedtestNodeOutcome(target.IndexId, true, 5, 1m, 1m, null)));
        var queue = new SpeedtestBatchQueue(probe);
        queue.ProgressChanged += progress =>
        {
            lock (progressSnapshots)
            {
                progressSnapshots.Add(progress);
            }
        };

        var final = await queue.RunAsync(Targets(5), Options(2));

        await (progressSnapshots.Count > 0).Should().BeTrue();
        await (progressSnapshots.All(p => p.Done <= p.Total)).Should().BeTrue();
        await final.Done.Should().BeEqualTo(5);
    }

    [Test]
    public async Task RunAsync_NodeThatIgnoresCancellation_ShouldBeReportedAsTimeoutAndNotHangTheQueue()
    {
        // «Мёртвый» узел: probe не реагирует на токен, поэтому срабатывает жёсткий таймаут очереди.
        var probe = new DelegateProbe(async (target, _, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), CancellationToken.None);
            return new SpeedtestNodeOutcome(target.IndexId, true, 1, 1m, 1m, null);
        });
        var queue = new SpeedtestBatchQueue(probe);
        var outcomes = new ConcurrentBag<SpeedtestNodeOutcome>();
        queue.NodeCompleted += outcome => outcomes.Add(outcome);

        var started = Stopwatch.StartNew();
        var progress = await queue.RunAsync(Targets(2), new SpeedtestBatchOptions
        {
            MaxConcurrency = 2,
            NodeTimeout = TimeSpan.FromMilliseconds(300),
            PersistResults = false,
        });
        started.Stop();

        await progress.Failed.Should().BeEqualTo(2);
        await progress.Completed.Should().BeEqualTo(0);
        await outcomes.Count.Should().BeEqualTo(2);
        await (outcomes.All(o => o.Error == SpeedtestNodeOutcome.TimeoutError)).Should().BeTrue();
        // Очередь не должна ждать «мёртвые» узлы 30 секунд.
        await (started.Elapsed < TimeSpan.FromSeconds(10)).Should().BeTrue();
    }

    [Test]
    public async Task RunAsync_OneFailingProbe_ShouldNotBreakOtherNodes()
    {
        var probe = new DelegateProbe((target, _, _) =>
            target.IndexId == "id1"
                ? throw new InvalidOperationException("boom")
                : Task.FromResult(new SpeedtestNodeOutcome(target.IndexId, true, 7, 2m, 1m, null)));
        var queue = new SpeedtestBatchQueue(probe);

        var progress = await queue.RunAsync(Targets(3), Options(2));

        await progress.Total.Should().BeEqualTo(3);
        await progress.Completed.Should().BeEqualTo(2);
        await progress.Failed.Should().BeEqualTo(1);
        await queue.IsRunning.Should().BeFalse();
    }

    [Test]
    public async Task RunAsync_ProbeCancelledByItsOwnToken_ShouldBeReportedAsTimeout()
    {
        var probe = new DelegateProbe(async (target, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new SpeedtestNodeOutcome(target.IndexId, true, 1, 1m, 1m, null);
        });
        var queue = new SpeedtestBatchQueue(probe);

        var progress = await queue.RunAsync(Targets(2), new SpeedtestBatchOptions
        {
            MaxConcurrency = 2,
            NodeTimeout = TimeSpan.FromMilliseconds(200),
            PersistResults = false,
        });

        await progress.Failed.Should().BeEqualTo(2);
    }

    [Test]
    public async Task RunAsync_SecondRun_ShouldCancelTheFirstOne()
    {
        var probe = new DelegateProbe(async (target, _, ct) =>
        {
            await Task.Delay(150, ct);
            return new SpeedtestNodeOutcome(target.IndexId, true, 1, 1m, 1m, null);
        });
        var queue = new SpeedtestBatchQueue(probe);

        var firstRun = queue.RunAsync(Targets(20), Options(2));
        await Task.Delay(100);
        var secondRun = queue.RunAsync(Targets(3), Options(2));
        var secondProgress = await secondRun;
        var firstProgress = await firstRun;

        await secondProgress.Completed.Should().BeEqualTo(3);
        await (firstProgress.Done < 20).Should().BeTrue();
        // Прогресс отменённого прогона не должен перетирать прогресс нового.
        await queue.Progress.Total.Should().BeEqualTo(3);
        await queue.Progress.Completed.Should().BeEqualTo(3);
        await queue.IsRunning.Should().BeFalse();
    }

    [Test]
    public async Task Stop_ShouldEndTheCurrentRun()
    {
        var probe = new DelegateProbe(async (target, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new SpeedtestNodeOutcome(target.IndexId, true, 1, 1m, 1m, null);
        });
        var queue = new SpeedtestBatchQueue(probe);

        var run = queue.RunAsync(Targets(4), Options(2));
        await Task.Delay(100);
        await queue.IsRunning.Should().BeTrue();
        queue.Stop();
        var progress = await run;

        await (progress.Done < 4).Should().BeTrue();
        await queue.IsRunning.Should().BeFalse();
    }

    [Test]
    public async Task Options_MaxConcurrency_ShouldBeCappedByHardLimit()
    {
        var probe = new DelegateProbe(async (target, _, ct) =>
        {
            await Task.Delay(20, ct);
            return new SpeedtestNodeOutcome(target.IndexId, true, 1, 1m, 1m, null);
        });
        var queue = new SpeedtestBatchQueue(probe);

        var progress = await queue.RunAsync(Targets(30), new SpeedtestBatchOptions
        {
            MaxConcurrency = 100,
            NodeTimeout = TimeSpan.FromSeconds(10),
            PersistResults = false,
        });

        await (probe.MaxObserved <= SpeedtestBatchQueue.MaxSupportedConcurrency).Should().BeTrue();
        await progress.Completed.Should().BeEqualTo(30);
    }

    private sealed class DelegateProbe(
        Func<SpeedtestTarget, SpeedtestBatchOptions, CancellationToken, Task<SpeedtestNodeOutcome>> run)
        : ISpeedtestTargetProbe
    {
        private int _running;
        private int _maxObserved;

        public int MaxObserved => Volatile.Read(ref _maxObserved);

        public async Task<SpeedtestNodeOutcome> ProbeAsync(SpeedtestTarget target, SpeedtestBatchOptions options,
            CancellationToken ct)
        {
            var running = Interlocked.Increment(ref _running);
            UpdateMax(running);
            try
            {
                return await run(target, options, ct);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }

        private void UpdateMax(int running)
        {
            var current = Volatile.Read(ref _maxObserved);
            while (running > current)
            {
                var observed = Interlocked.CompareExchange(ref _maxObserved, running, current);
                if (observed == current)
                {
                    return;
                }

                current = observed;
            }
        }
    }
}
