namespace ServiceLib.Tests.Manager;

/// <summary>
///     W12-F3: regression guard for the *wiring* of the pre-start port check. The behaviour tests
///     (<see cref="CorePortGuardTests" />) prove the detector is correct; this test proves the
///     detector is actually consulted on the service start path, before <c>RestartAsync</c>, and
///     that the Clash API failure path no longer uses the ERROR-producing log overload.
/// </summary>
public class CoreStartPortGuardWiringTests
{
    [Test]
    public async Task CoreStart_ServiceMode_ChecksPortsBeforeServiceStart()
    {
        var source = await ReadSource("Manager", "CoreManager.cs");

        var decision = source.IndexOf("decision.Mode == ECoreLaunchMode.Service", StringComparison.Ordinal);
        var check = source.IndexOf("DetectServicePortConflictAsync(context)", StringComparison.Ordinal);
        var restart = source.IndexOf("CoreServiceController.Instance.RestartAsync()", StringComparison.Ordinal);

        await (decision >= 0).Should().BeTrue();
        await (check >= 0).Should().BeTrue();
        await (restart >= 0).Should().BeTrue();
        // Проверка обязана идти до рестарта: иначе bind-цикл уже случился.
        await (decision < check).Should().BeTrue();
        await (check < restart).Should().BeTrue();

        // И сама проверка сверяет порты с ядром юнита, чтобы свой MainPID не считался конфликтом.
        await source.Contains("CorePortGuard.FindConflict(").Should().BeTrue();
        await source.Contains("CoreServiceSpec.CoreBinaryPath").Should().BeTrue();
        // Контекст передаётся и в список портов: local-chain конфиг не должен давать ложный конфликт.
        await source.Contains("ServiceProxyPorts(_config, context)").Should().BeTrue();
    }

    [Test]
    public async Task ClashApiManager_DoesNotUseTheErrorLoggingOverload()
    {
        var source = await ReadSource("Manager", "ClashApiManager.cs");

        // Старый `Logging.SaveLog(_tag, ex)` писал ERROR + стектрейс на каждый опрос — именно он
        // и давал спам в живом прогоне 11:03:46–52.
        await source.Contains("Logging.SaveLog(_tag, ex)").Should().BeFalse();
        await source.Contains("LogApiFailure(").Should().BeTrue();
        await source.Contains("LogApiSuccess(").Should().BeTrue();
        await source.Contains("InFailureBackoff()").Should().BeTrue();
    }

    [Test]
    public async Task CoreInfoManager_NonShippedCore_UsesDebugLogging()
    {
        var source = await ReadSource("Manager", "CoreInfoManager.cs");

        await source.Contains("IsShippedCore(").Should().BeTrue();
        await source.Contains("Logging.SaveLogDebug($\"{msg} — ядро {coreInfo?.CoreType} не поставляется")
            .Should().BeTrue();
    }

    /// <summary>Walks up from the test binaries until the repository root (with <c>packaging/</c>) is found.</summary>
    private static async Task<string> ReadSource(string folder, string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "v2rayN", "ServiceLib", folder, file);
            if (File.Exists(candidate))
            {
                return await File.ReadAllTextAsync(candidate);
            }
        }
        throw new FileNotFoundException($"{folder}/{file} not found under the repository root");
    }
}
