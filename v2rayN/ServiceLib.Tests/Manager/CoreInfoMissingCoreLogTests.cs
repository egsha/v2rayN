using NLog;
using NLog.Config;
using NLog.Targets;

namespace ServiceLib.Tests.Manager;

/// <summary>
///     W12-F3: «The Core file (xray) was not found…» в sing-box-only дистрибутиве — ожидаемое
///     состояние (ядро не поставляется), а не дефект. Раньше строка шла в INFO на каждом запуске
///     (11:01:11, 11:03:45, 11:08:57 живого прогона). Контракт: для непоставляемых ядер — DEBUG,
///     для поставляемого sing-box — по-прежнему INFO (пропажа ядра дистрибутива это дефект).
/// </summary>
[NotInParallel("NLog-global")]
public class CoreInfoMissingCoreLogTests
{
    [Test]
    [NotInParallel("NLog-global")]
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
        await logs.Entries.Any(line => line.StartsWith("INFO|", StringComparison.Ordinal)).Should().BeFalse();
        await logs.Entries.Any(line => line.StartsWith("DEBUG|", StringComparison.Ordinal)).Should().BeTrue();
    }

    [Test]
    [NotInParallel("NLog-global")]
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
        await logs.Entries.Any(line => line.StartsWith("INFO|", StringComparison.Ordinal)).Should().BeTrue();
    }

    [Test]
    [NotInParallel("NLog-global")]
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

        public void Dispose()
        {
            LogManager.Configuration = _previous;
            LogManager.ReconfigExistingLoggers();
        }
    }
}
