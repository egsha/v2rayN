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
///     <para>
///         Класс эксклюзивен (unkeyed <see cref="NotInParallelAttribute" />): <c>MemoryLogScope</c>
///         подменяет глобальную конфигурацию NLog (и ClashApiManager хранит статическое состояние
///         backoff), поэтому параллельные тесты не должны выполняться в этом окне. Method-level
///         <c>[NotInParallel("NLog-global")]</c> убран: в TUnit он ПЕРЕКРЫВАЕТ класс-атрибут и
///         снова открывал окно для остальных тестов — источник флейка полного прогона.
///     </para>
/// </summary>
[NotInParallel]
public class ClashApiQuietLogTests
{
    [Test]
    public async Task ConnectionRefused_IsLoggedBelowError_WithSingleWarnThenBackoff()
    {
        using var logs = new MemoryLogScope();
        ClashApiManager.ResetFailureStateForTests();

        for (var i = 0; i < 5; i++)
        {
            ClashApiManager.LogApiFailure("proxies", ConnectionRefused());
        }

        var entries = logs.OperationEntries;
        await entries.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal)).Should().BeFalse();
        // Ровно один WARN на серию, а не строка на каждый опрос.
        await entries.Count(line => line.StartsWith("WARN|", StringComparison.Ordinal)).Should().BeEqualTo(1);
        await entries.Any(line => line.StartsWith("DEBUG|", StringComparison.Ordinal)).Should().BeTrue();
        await ClashApiManager.ConsecutiveFailures.Should().BeEqualTo(5);
        await ClashApiManager.InFailureBackoff().Should().BeTrue();
    }

    [Test]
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
        var entries = logs.OperationEntries;
        await entries.Count(line => line.Contains("снова отвечает", StringComparison.Ordinal)).Should().BeEqualTo(1);
        await entries.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal)).Should().BeFalse();
    }

    [Test]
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
            var entries = logs.OperationEntries;
            await entries.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal)).Should().BeFalse();
            await entries.Any(line => line.StartsWith("DEBUG|", StringComparison.Ordinal)).Should().BeTrue();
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

        /// <summary>
        ///     Только строки, относящиеся к проверяемой операции: сообщения ClashApiManager
        ///     («Clash API») и транспортные ошибки его опроса («Connection refused»/«SocketException»).
        ///     Старый дефект писал ERROR SocketException без тега менеджера — сигнал обязан попадать
        ///     в выборку, иначе mutation-check «вернуть ERROR-логирование» перестал бы падать.
        /// </summary>
        public IReadOnlyList<string> OperationEntries => Target.Logs
            .Where(line => line.Contains("Clash API", StringComparison.Ordinal)
                           || line.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
                           || line.Contains("SocketException", StringComparison.OrdinalIgnoreCase))
            .ToList();

        public void Dispose()
        {
            LogManager.Configuration = _previous;
            LogManager.ReconfigExistingLoggers();
        }
    }
}
