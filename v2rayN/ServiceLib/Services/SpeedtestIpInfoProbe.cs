namespace ServiceLib.Services;

/// <summary>
///     Сбор гео-признака страны за один узел (R2). Абстракция нужна, чтобы путь сбора можно было
///     проверить юнит-тестами без сети (фикстура) — так же, как <see cref="ISpeedtestTargetProbe" />
///     у фонового прогона.
/// </summary>
public interface ISpeedtestIpInfoProbe
{
    /// <summary>
    ///     Строка гео-признака (<c>DE(Germany) 1.2.3.4</c>, формат <c>IpInfoResult.ToString()</c>)
    ///     или <c>null</c>, если страна не определена: IPAPI недоступен, URL пуст, запрос не прошёл.
    /// </summary>
    /// <param name="localSocksPort">Локальный SOCKS-порт тестового ядра, поднятого на этот узел.</param>
    /// <param name="ct">Отмена прогона тестов.</param>
    Task<string?> TryGetIpInfoAsync(int localSocksPort, CancellationToken ct = default);
}

/// <summary>
///     Боевая реализация: один GET к IPAPI через сам тестируемый узел
///     (<see cref="ConnectionHandler.GetIPInfo" />). Исключения не выходят наружу: сбор гео —
///     вспомогательный шаг, <c>null</c> здесь значит «страна неизвестна».
/// </summary>
public sealed class ProxySpeedtestIpInfoProbe : ISpeedtestIpInfoProbe
{
    public async Task<string?> TryGetIpInfoAsync(int localSocksPort, CancellationToken ct = default)
    {
        using var handler = HttpClientHelper.CreateProxySocketsHttpHandler(localSocksPort, new());
        using var downloadHandle = new DownloadService
        {
            Handler = handler,
            DisposeHandler = false,
        };
        var ipInfo = await ConnectionHandler.GetIPInfo(downloadHandle, ct);
        return ipInfo?.ToString();
    }
}
