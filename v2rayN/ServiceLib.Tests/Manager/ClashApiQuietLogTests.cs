using System.Net.Sockets;
using NLog;
using NLog.Config;
using NLog.Targets;

namespace ServiceLib.Tests.Manager;

/// <summary>
///     W12-F3: недоступное ядро — не авария. Живой запуск 07.12.2026 писал на каждый опрос
///     <c>ERROR System.Net.Sockets.SocketException: Connection refused</c> со стектрейсом
///     (11:03:46–52). Контракт: connection refused никогда не попадает в ERROR, стектрейс не
///     пишется на каждый опрос, после N подряд — один WARN, дальше backoff.
/// </summary>
[NotInParallel("NLog-global")]
public class ClashApiQuietLogTests
{
    [Test]
    [NotInParallel("NLog-global")]
    public async Task ConnectionRefused_IsLoggedBelowError_WithSingleWarnThenBackoff()
    {
        using var logs = new MemoryLogScope();
        ClashApiManager.ResetFailureStateForTests();

        for (var i = 0; i < 5; i++)
        {
            ClashApiManager.LogApiFailure("proxies", ConnectionRefused());
        }

        await logs.Entries.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal)).Should().BeFalse();
        // Ровно один WARN на серию, а не строка на каждый опрос.
        await logs.Entries.Count(line => line.StartsWith("WARN|", StringComparison.Ordinal)).Should().BeEqualTo(1);
        await logs.Entries.Any(line => line.StartsWith("DEBUG|", StringComparison.Ordinal)).Should().BeTrue();
        await ClashApiManager.ConsecutiveFailures.Should().BeEqualTo(5);
        await ClashApiManager.InFailureBackoff().Should().BeTrue();
    }

    [Test]
    [NotInParallel("NLog-global")]
    public async Task Success_ResetsBackoffAndLogsRecoveryOnlyOnce()
    {
        using var logs = new MemoryLogScope();
        ClashApiManager.ResetFailureStateForTests();
        ClashApiManager.LogApiFailure("proxies", ConnectionRefused());
        ClashApiManager.LogApiFailure("proxies", ConnectionRefused());
        ClashApiManager.LogApiFailure("proxies", ConnectionRefused());

        ClashApiManager.LogApiSuccess("proxies");

        await ClashApiManager.ConsecutiveFailures.Should().BeEqualTo(0);
        await ClashApiManager.InFailureBackoff().Should().BeFalse();
        await logs.Entries.Count(line => line.Contains("снова отвечает", StringComparison.Ordinal)).Should().BeEqualTo(1);
        await logs.Entries.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal)).Should().BeFalse();
    }

    [Test]
    [NotInParallel("NLog-global")]
    public async Task GetConfig_ConnectionRefused_ReturnsEmptyWithoutErrorLog()
    {
        using var logs = new MemoryLogScope();
        ClashApiManager.ResetFailureStateForTests();
        var port = ReserveClosedPort();
        ClashApiManager.SetBaseUrlForTests($"http://127.0.0.1:{port}");
        try
        {
            var config = await ClashApiManager.Instance.GetConfig();

            await config.Count.Should().BeEqualTo(0);
            await logs.Entries.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal)).Should().BeFalse();
            await logs.Entries.Any(line => line.StartsWith("DEBUG|", StringComparison.Ordinal)).Should().BeTrue();
            await ClashApiManager.ConsecutiveFailures.Should().BeEqualTo(1);
        }
        finally
        {
            ClashApiManager.ResetFailureStateForTests();
        }
    }

    private static Exception ConnectionRefused() =>
        new HttpRequestException("Connection refused (127.0.0.1:10814)",
            new SocketException((int)SocketError.ConnectionRefused));

    private static int ReserveClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    ///     NLog-таргет в памяти с уровнем в строке: так проверяется именно уровень записи,
    ///     а не текст сообщения. Конфигурация восстанавливается после теста.
    /// </summary>
    private sealed class MemoryLogScope : IDisposable
    {
        private readonly LoggingConfiguration? _previous;

        public MemoryLogScope()
        {
            Target = new MemoryTarget("w12f3") { Layout = "${level:uppercase=true}|${message}" };
            _previous = LogManager.Configuration;
            var config = new LoggingConfiguration();
            config.AddTarget(Target);
            config.AddRule(LogLevel.Trace, LogLevel.Fatal, Target);
            LogManager.Configuration = config;
            LogManager.ReconfigExistingLoggers();
        }

        public MemoryTarget Target { get; }

        public IList<string> Entries => Target.Logs;

        public void Dispose()
        {
            LogManager.Configuration = _previous;
            LogManager.ReconfigExistingLoggers();
        }
    }
}
