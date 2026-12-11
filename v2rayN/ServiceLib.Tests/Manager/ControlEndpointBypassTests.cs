namespace ServiceLib.Tests.Manager;

/// <summary>
///     W16 §5.1: маршруты <c>GET/POST /ctl/v1/bypass</c> и подавление <c>Reload</c> при bypass.
///     Проверяются разбор тела и коды ошибок контракта — без живого приложения: <see cref="BypassManager" />
///     подменён фейком, systemd/curl не вызываются.
/// </summary>
[NotInParallel]
public class ControlEndpointBypassTests
{
    private static ControlHttpRequest Post(string json)
        => new("POST", "/ctl/v1/bypass", string.Empty, JsonNode.Parse(json) as JsonObject);

    private static ControlHttpRequest GetRequest()
        => new("GET", "/ctl/v1/bypass", string.Empty, null);

    /// <summary>Ставит фейковый bypass на время теста и гарантированно возвращает прежний.</summary>
    private static async Task WithBypassAsync(Func<BypassManager, FakeBypassRuntime, Task> body,
        bool serviceActive = true, bool tunPresent = true)
    {
        var previous = BypassManager.Instance;
        var directory = Path.Combine(Path.GetTempPath(), $"w16-endpoint-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var runtime = new FakeBypassRuntime { ServiceActive = serviceActive, TunPresent = tunPresent };
        var manager = new BypassManager(runtime, directory);
        BypassManager.OverrideForTests(manager);
        try
        {
            await body(manager, runtime);
        }
        finally
        {
            BypassManager.OverrideForTests(previous);
            ControlEndpointManager.Instance.ReloadHandler = null;
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException)
            {
                // временный каталог чистит ОС
            }
        }
    }

    [Test]
    public async Task PostBypass_WithoutEnabled_IsBadRequest()
        => await WithBypassAsync(async (_, runtime) =>
        {
            var response = await ControlEndpointManager.Instance.HandleAsync(
                Post("""{"reason":"user"}"""), CancellationToken.None);

            await response.StatusCode.Should().BeEqualTo(400);
            await response.Body["error"]!["code"]!.GetValue<string>().Should().BeEqualTo("bad_request");
            await runtime.Calls.Contains("stop-service").Should().BeFalse();
        });

    [Test]
    public async Task PostBypass_EnabledTrue_StopsCoreAndReturnsPayload()
        => await WithBypassAsync(async (manager, runtime) =>
        {
            var response = await ControlEndpointManager.Instance.HandleAsync(
                Post("""{"enabled":true,"reason":"user"}"""), CancellationToken.None);

            await response.StatusCode.Should().BeEqualTo(200);
            await response.Body["ok"]!.GetValue<bool>().Should().BeTrue();
            var data = response.Body["data"]!;
            await data["bypass"]!["enabled"]!.GetValue<bool>().Should().BeTrue();
            await data["mode"]!.GetValue<string>().Should().BeEqualTo("app");
            await runtime.Calls.Contains("stop-service").Should().BeTrue();
            await manager.Enabled.Should().BeTrue();
        });

    [Test]
    public async Task PostBypass_DirectFailed_IsConflictWithContractCode()
        => await WithBypassAsync(async (_, runtime) =>
        {
            runtime.DirectOk = false;

            var response = await ControlEndpointManager.Instance.HandleAsync(
                Post("""{"enabled":true}"""), CancellationToken.None);

            await response.StatusCode.Should().BeEqualTo(409);
            await response.Body["error"]!["code"]!.GetValue<string>()
                .Should().BeEqualTo("bypass_direct_failed");
            await runtime.Calls.Contains("stop-service").Should().BeFalse();
        });

    [Test]
    public async Task PostBypass_HealthFailureOnOff_IsServiceUnavailable()
        => await WithBypassAsync(async (manager, runtime) =>
        {
            await manager.EnableAsync();
            runtime.ServiceActive = false;
            runtime.TunPresent = false;
            runtime.TunnelOk = false;

            var response = await ControlEndpointManager.Instance.HandleAsync(
                Post("""{"enabled":false}"""), CancellationToken.None);

            await response.StatusCode.Should().BeEqualTo(503);
            await response.Body["error"]!["code"]!.GetValue<string>()
                .Should().BeEqualTo("bypass_health_failed_rolled_back");
            await manager.Enabled.Should().BeTrue();
        });

    [Test]
    public async Task GetBypass_ReturnsStateWithoutProbe()
        => await WithBypassAsync(async (_, runtime) =>
        {
            var response = await ControlEndpointManager.Instance.HandleAsync(
                GetRequest(), CancellationToken.None);

            await response.StatusCode.Should().BeEqualTo(200);
            await response.Body["ok"]!.GetValue<bool>().Should().BeTrue();
            var data = response.Body["data"]!;
            await data["bypass"]!["enabled"]!.GetValue<bool>().Should().BeFalse();
            // GET не делает внешних запросов (§5.1): direct должен быть null.
            await (data["direct"] is null).Should().BeTrue();
            await runtime.Calls.Contains("probe-direct:-").Should().BeFalse();
        });

    [Test]
    public async Task ReloadAsync_IsSuppressedWhileBypassEnabled()
        => await WithBypassAsync(async (manager, _) =>
        {
            var reloadCalls = 0;
            ControlEndpointManager.Instance.ReloadHandler = () =>
            {
                reloadCalls++;
                return Task.CompletedTask;
            };
            await manager.EnableAsync();

            var outcome = await ControlEndpointManager.Instance.ReloadAsync();

            await outcome.Ok.Should().BeTrue();
            await outcome.Deferred.Should().BeTrue();
            await reloadCalls.Should().BeEqualTo(0);
        });

    [Test]
    public async Task ReloadAsync_PassesThroughWhenBypassDisabled()
        => await WithBypassAsync(async (_, _) =>
        {
            var reloadCalls = 0;
            ControlEndpointManager.Instance.ReloadHandler = () =>
            {
                reloadCalls++;
                return Task.CompletedTask;
            };

            var outcome = await ControlEndpointManager.Instance.ReloadAsync();

            await outcome.Ok.Should().BeTrue();
            await outcome.Deferred.Should().BeFalse();
            await reloadCalls.Should().BeEqualTo(1);
        });

    [Test]
    public async Task ReloadAsync_ReportsDeferredByPass_ForSelectResponseShape()
        => await WithBypassAsync(async (manager, _) =>
        {
            // applied="deferred_bypass" — контракт §5.1/§6: клиент видит, что конфиг применён «в план».
            await manager.EnableAsync();
            var outcome = await ControlEndpointManager.Instance.ReloadAsync();
            await outcome.Deferred.Should().BeTrue();
            await outcome.ElapsedMs.Should().BeEqualTo(0L);
        });
}
