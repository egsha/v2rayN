using ServiceLib.Tests.CoreConfig;

namespace ServiceLib.Tests.Services;

/// <summary>
///     W12-F3: временные ядра тестов скорости не должны занимать порты приложения
///     (10808 — SOCKS/mixed, 10814 — Clash API). Живой запуск 07.12.2026 дал «core start failed»
///     и «no speed value» именно при конкуренции за локальные порты. Здесь проверяется контракт
///     аллокатора и то, что сгенерированный конфиг временного ядра содержит только изолированный
///     эфемерный порт.
/// </summary>
[NotInParallel("TempCorePortAllocator")]
public class TempCoreSpeedtestPortTests
{
    private static readonly string[] ForbiddenPorts = ["10808", "10814"];

    [Test]
    [NotInParallel("TempCorePortAllocator")]
    public async Task MainPorts_AlwaysContainProductionDefaults()
    {
        var mainPorts = TempCorePortAllocator.MainPorts();

        // Даже при пустом конфиге (ConfigState по умолчанию) 10808 и 10814 — порты приложения.
        await mainPorts.Should().Contain(10808);
        await mainPorts.Should().Contain(10814);
        await TempCorePortAllocator.IsMainPort(10808).Should().BeTrue();
        await TempCorePortAllocator.IsMainPort(10814).Should().BeTrue();
    }

    [Test]
    [NotInParallel("TempCorePortAllocator")]
    public async Task Allocate_NeverReturnsAppPorts_AndNeverRepeats()
    {
        TempCorePortAllocator.ResetForTests();
        try
        {
            var allocated = new List<int>();
            for (var i = 0; i < 24; i++)
            {
                var port = TempCorePortAllocator.TryAllocate();
                await (port is not null).Should().BeTrue();
                allocated.Add(port!.Value);
            }

            await allocated.Distinct().Count().Should().BeEqualTo(allocated.Count);
            foreach (var port in allocated)
            {
                await (port is > 0 and <= 65535).Should().BeTrue();
                await (port == 10808 || port == 10814).Should().BeFalse();
                await TempCorePortAllocator.IsMainPort(port).Should().BeFalse();
            }
        }
        finally
        {
            TempCorePortAllocator.ResetForTests();
        }
    }

    [Test]
    [NotInParallel("TempCorePortAllocator")]
    public async Task Allocate_ReturnsNull_WhenNoIsolatedPortAvailable()
    {
        // ОС «выдаёт» только порт приложения — аллокатор обязан отказаться, а не занять 10808.
        var port = TempCorePortAllocator.TryAllocate(() => 10808);

        await (port is null).Should().BeTrue();
    }

    [Test]
    [NotInParallel("TempCorePortAllocator")]
    public async Task Release_FreesReservation()
    {
        TempCorePortAllocator.ResetForTests();
        try
        {
            var port = TempCorePortAllocator.TryAllocate();
            await (port is not null).Should().BeTrue();
            await TempCorePortAllocator.ReservedCountForTests.Should().BeEqualTo(1);

            TempCorePortAllocator.Release(port!.Value);

            await TempCorePortAllocator.ReservedCountForTests.Should().BeEqualTo(0);
        }
        finally
        {
            TempCorePortAllocator.ResetForTests();
        }
    }

    [Test]
    [NotInParallel("TempCorePortAllocator")]
    [Arguments(ECoreType.sing_box)]
    [Arguments(ECoreType.Xray)]
    public async Task TempCoreConfig_ContainsOnlyIsolatedPort(ECoreType coreType)
    {
        var config = CoreConfigTestFactory.CreateConfig(coreType);
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var node = CoreConfigTestFactory.CreateVmessNode(coreType);
        var context = CoreConfigTestFactory.CreateContext(config, node, coreType);
        var testItem = new ServerTestItem
        {
            IndexId = node.IndexId,
            Address = node.Address,
            Port = node.Port,
            ConfigType = node.ConfigType,
            Profile = node,
            CoreType = coreType,
            AllowTest = true,
        };
        var fileName = Path.Combine(Path.GetTempPath(), $"v2rayN-speedtest-{Guid.NewGuid():N}.json");

        try
        {
            var result = await CoreConfigHandler.GenerateClientSpeedtestConfig(config, context, testItem, fileName);

            await result.Success.Should().BeTrue();
            await testItem.Port.Should().BeGreaterThan(0);
            foreach (var forbidden in ForbiddenPorts)
            {
                await testItem.Port.ToString().Should().NotBeEqualTo(forbidden);
            }
            await TempCorePortAllocator.IsMainPort(testItem.Port).Should().BeFalse();

            var json = await File.ReadAllTextAsync(fileName);
            // Никаких следов портов приложения: временное ядро слушает только свой номер.
            foreach (var forbidden in ForbiddenPorts)
            {
                await json.Contains(forbidden, StringComparison.Ordinal).Should().BeFalse();
            }
            await json.Should().Contain(testItem.Port.ToString());

            if (coreType == ECoreType.sing_box)
            {
                var generated = JsonUtils.Deserialize<SingboxConfig>(json)!;
                await generated.inbounds.Count.Should().BeEqualTo(1);
                await generated.inbounds[0].listen_port.Should().BeEqualTo(testItem.Port);
            }
            else
            {
                var generated = JsonUtils.Deserialize<V2rayConfig>(json)!;
                await generated.inbounds.Count.Should().BeEqualTo(1);
                await generated.inbounds[0].port.Should().BeEqualTo(testItem.Port);
            }
        }
        finally
        {
            TempCorePortAllocator.Release(testItem.Port);
            File.Delete(fileName);
        }
    }

    [Test]
    [NotInParallel("TempCorePortAllocator")]
    public async Task TempCoreConfig_WithoutIsolatedPort_FailsAndSkipsNode()
    {
        var config = CoreConfigTestFactory.CreateConfig(ECoreType.sing_box);
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var node = CoreConfigTestFactory.CreateVmessNode(ECoreType.sing_box);
        var context = CoreConfigTestFactory.CreateContext(config, node, ECoreType.sing_box);
        var testItem = new ServerTestItem
        {
            IndexId = node.IndexId,
            ConfigType = node.ConfigType,
            Profile = node,
            CoreType = ECoreType.sing_box,
        };
        var fileName = Path.Combine(Path.GetTempPath(), $"v2rayN-speedtest-{Guid.NewGuid():N}.json");

        try
        {
            // Аллокатор отказал (нет изолированного порта) — генерация обязана завершиться
            // внятной ошибкой, а не подставить порт приложения.
            var result = await CoreConfigHandler.GenerateClientSpeedtestConfig(config, context, testItem, fileName,
                () => null);

            await result.Success.Should().BeFalse();
            await result.Msg.Should().BeEqualTo(ResUI.SpeedtestNoLocalPort);
            await File.Exists(fileName).Should().BeFalse();
        }
        finally
        {
            File.Delete(fileName);
        }
    }
}
