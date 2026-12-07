using NLog;
using NLog.Config;
using NLog.Targets;

namespace ServiceLib.Tests.Manager;

/// <summary>
///     W12-F3: «The Core file (xray) was not found…» в sing-box-only дистрибутиве — ожидаемое
///     состояние (ядро не поставляется), а не дефект. Раньше строка шла в INFO на каждом запуске
///     (11:01:11, 11:03:45, 11:08:57 живого прогона). Контракт: для непоставляемых ядер — DEBUG,
///     для поставляемого sing-box — по-прежнему INFO (пропажа ядра дистрибутива это дефект).
///     <para>
///         Класс эксклюзивен (unkeyed <see cref="NotInParallelAttribute" />): <c>MemoryLogScope</c>
///         подменяет глобальную конфигурацию NLog, и параллельные тесты не должны выполняться в этом
///         окне. Method-level <c>[NotInParallel("NLog-global")]</c> убран намеренно: в TUnit
///         method-level атрибут ПЕРЕКРЫВАЕТ класс-атрибут, и окно снова открывалось бы для остальных
///         ~570 тестов — ровно это давало флейк «INFO параллельного теста» 3 из 5 полных прогонов.
///     </para>
/// </summary>
[NotInParallel]
public class CoreInfoMissingCoreLogTests
{
    [Test]
    public async Task NonShippedCore_NotFound_GoesToDebugNotInfo()
    {
        using var logs = new MemoryLogScope();
        var coreInfo = new CoreInfo
        {
            CoreType = ECoreType.Xray,
            CoreExes = ["definitely-missing-xray-binary"],
            Url = "https://github.com/XTLS/Xray-core/releases",
        };

        var file = CoreInfoManager.Instance.GetCoreExecFile(coreInfo, out var msg);

        await file.Should().BeEmpty();
        await msg.Should().Contain("xray");
        var entries = logs.EntriesFor("xray");
        await entries.Any(line => line.StartsWith("INFO|", StringComparison.Ordinal)).Should().BeFalse();
        await entries.Any(line => line.StartsWith("DEBUG|", StringComparison.Ordinal)).Should().BeTrue();
    }

    [Test]
    public async Task ShippedCore_NotFound_StaysInfo()
    {
        using var logs = new MemoryLogScope();
        var coreInfo = new CoreInfo
        {
            CoreType = ECoreType.sing_box,
            CoreExes = ["definitely-missing-sing-box-binary"],
            Url = "https://github.com/SagerNet/sing-box/releases",
        };

        var file = CoreInfoManager.Instance.GetCoreExecFile(coreInfo, out var msg);

        await file.Should().BeEmpty();
        await msg.Should().Contain("sing-box");
        var entries = logs.EntriesFor("sing-box");
        await entries.Any(line => line.StartsWith("INFO|", StringComparison.Ordinal)).Should().BeTrue();
    }

    [Test]
    public async Task ShippedCoreWhitelist_IsSingBoxOnly()
    {
        await CoreInfoManager.IsShippedCore(ECoreType.sing_box).Should().BeTrue();
        await CoreInfoManager.IsShippedCore(ECoreType.Xray).Should().BeFalse();
        await CoreInfoManager.IsShippedCore(ECoreType.mihomo).Should().BeFalse();
        await CoreInfoManager.IsShippedCore(ECoreType.v2fly).Should().BeFalse();
        await CoreInfoManager.IsShippedCore(null).Should().BeFalse();
    }

    private sealed class MemoryLogScope : IDisposable
    {
        private readonly LoggingConfiguration? _previous;

        public MemoryLogScope()
        {
            Target = new MemoryTarget("w12f3-core") { Layout = "${level:uppercase=true}|${message}" };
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
        ///     Только строки, относящиеся к проверяемой операции: уровень проверяется по маркеру
        ///     ядра («xray»/«sing-box»), а не по всему таргету — так посторонние записи не влияют
        ///     на утверждение даже при будущих изменениях параллелизма.
        /// </summary>
        public IReadOnlyList<string> EntriesFor(string messagePart) =>
            Target.Logs.Where(line => line.Contains(messagePart, StringComparison.OrdinalIgnoreCase)).ToList();

        public void Dispose()
        {
            LogManager.Configuration = _previous;
            LogManager.ReconfigExistingLoggers();
        }
    }
}
