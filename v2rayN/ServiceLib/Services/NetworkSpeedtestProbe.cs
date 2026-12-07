namespace ServiceLib.Services;

/// <summary>
///     Сетевой замер одного сервера для фонового прогона R3: пинг → download → upload.
///     Ядро поднимается на один узел (как в апстримном Mixedtest), замер идёт через локальный
///     SOCKS-порт узла. Все измерения — МБ/с (хранение), UI конвертирует в Мбит/с.
/// </summary>
public sealed class NetworkSpeedtestProbe : ISpeedtestTargetProbe
{
    private static readonly string _tag = "SpeedtestProbe";

    public async Task<SpeedtestNodeOutcome> ProbeAsync(SpeedtestTarget target, SpeedtestBatchOptions options,
        CancellationToken ct)
    {
        var node = await ConfigDbQuery.GetProfileItem(target.IndexId);
        if (node is null)
        {
            Logging.SaveLog($"{_tag}: profile {target.IndexId} not found");
            return SpeedtestNodeOutcome.Failed(target.IndexId, "profile not found");
        }

        var testItem = new ServerTestItem
        {
            IndexId = node.IndexId,
            Address = node.Address,
            Port = node.Port,
            ConfigType = node.ConfigType,
            Profile = node,
            CoreType = AppManager.Instance.GetCoreType(node, node.ConfigType),
            AllowTest = true,
        };

        ProcessService? processService = null;
        try
        {
            processService = await CoreManager.Instance.LoadCoreConfigSpeedtest(testItem);
            if (processService is null)
            {
                Logging.SaveLog($"{_tag}: core start failed for {target.IndexId}");
                return SpeedtestNodeOutcome.Failed(target.IndexId, ResUI.FailedToRunCore);
            }

            // Дать ядру поднять локальный порт — та же пауза, что в SpeedtestService.RunMixedTestAsync.
            await Task.Delay(1000, ct);

            var delay = await PingAsync(testItem, ct);
            ProfileExManager.Instance.SetTestDelay(testItem.IndexId, delay);
            if (delay <= 0)
            {
                Logging.SaveLog($"{_tag}: node {target.IndexId} did not answer the ping test");
                return SpeedtestNodeOutcome.Failed(target.IndexId, "ping failed");
            }

            // R2/G-08: страна узла собирается всегда (флаг HideColumnIpInfo управляет только колонкой UI).
            if (options.CollectCountry)
            {
                await TryCollectIpInfoAsync(testItem, ct);
            }

            var notes = new List<string>();
            var download = 0m;
            var upload = 0m;

            if (options.Download)
            {
                try
                {
                    download = await DownloadAsync(testItem, ct);
                    ProfileExManager.Instance.SetTestSpeed(testItem.IndexId, download);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Скорость сбрасываем: сортировка не должна опираться на данные предыдущего прогона.
                    ProfileExManager.Instance.SetTestSpeed(testItem.IndexId, 0);
                    notes.Add($"download: {ex.Message}");
                    Logging.SaveLog($"{_tag}: download failed on {target.IndexId}", ex);
                }
            }

            if (options.Upload)
            {
                try
                {
                    upload = await UploadAsync(testItem, ct);
                    ProfileExManager.Instance.SetTestSpeedUp(testItem.IndexId, upload);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ProfileExManager.Instance.SetTestSpeedUp(testItem.IndexId, 0);
                    notes.Add($"upload: {ex.Message}");
                    Logging.SaveLog($"{_tag}: upload failed on {target.IndexId}", ex);
                }
            }

            return new SpeedtestNodeOutcome(testItem.IndexId!, true, delay, download, upload,
                notes.Count > 0 ? string.Join("; ", notes) : null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: node {target.IndexId} probe failed", ex);
            return SpeedtestNodeOutcome.Failed(target.IndexId, ex.Message);
        }
        finally
        {
            if (processService != null)
            {
                try
                {
                    await processService.StopAsync();
                }
                catch (Exception ex)
                {
                    Logging.SaveLog($"{_tag}: failed to stop the test core for {target.IndexId}", ex);
                }
            }
            // W12-F3: изолированный порт этого прогона освобождается вместе с ядром.
            TempCorePortAllocator.Release(testItem.Port);
        }
    }

    private static async Task<int> PingAsync(ServerTestItem testItem, CancellationToken ct)
    {
        // testItem.Port на этом шаге — уже локальный SOCKS-порт тестового ядра
        // (CoreConfigHandler.GenerateClientSpeedtestConfig перезаписывает его).
        using var handler = HttpClientHelper.CreateProxySocketsHttpHandler(testItem.Port, new());
        handler.ConnectTimeout = Global.LocalFetch;
        using var client = new HttpClient(handler, false);
        return await ConnectionHandler.GetRealPingTime(client, ct);
    }

    /// <summary>
    ///     Гео-признак страны для R2: один GET к IPAPI через узел (<see cref="ConnectionHandler.GetIPInfo" />).
    ///     Сбор привязан к алгоритму, а не к видимости колонки «IP/страна» (G-08); ошибка гео не делает
    ///     узел невалидным — он просто останется с «неизвестной страной» и не будет выбран автоматически.
    /// </summary>
    private static async Task TryCollectIpInfoAsync(ServerTestItem testItem, CancellationToken ct)
    {
        try
        {
            using var handler = HttpClientHelper.CreateProxySocketsHttpHandler(testItem.Port, new());
            using var downloadHandle = new DownloadService
            {
                Handler = handler,
                DisposeHandler = false,
            };
            var ipInfo = await ConnectionHandler.GetIPInfo(downloadHandle, ct);
            ProfileExManager.Instance.SetTestIpInfo(testItem.IndexId!, ipInfo?.ToString() ?? Global.None);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: ip info failed on {testItem.IndexId}", ex);
        }
    }

    private static async Task<decimal> DownloadAsync(ServerTestItem testItem, CancellationToken ct)
    {
        using var handler = HttpClientHelper.CreateProxySocketsHttpHandler(testItem.Port, new());
        using var downloader = new DownloaderHelper
        {
            Handler = handler,
            DisposeHandler = false,
        };

        var url = ConfigTextHandler.Config.SpeedTestItem.SpeedTestUrl;
        var speed = 0m;
        await downloader.DownloadDataAsync4Speed(url, message =>
        {
            if (SpeedUnit.TryParseMBps(message, out var parsed))
            {
                speed = parsed;
            }
        }, ct);

        return speed > 0 ? speed : throw new InvalidOperationException("download returned no speed value");
    }

    private static async Task<decimal> UploadAsync(ServerTestItem testItem, CancellationToken ct)
    {
        using var handler = HttpClientHelper.CreateProxySocketsHttpHandler(testItem.Port, new());
        using var downloader = new DownloaderHelper
        {
            Handler = handler,
            DisposeHandler = false,
        };

        var speedTest = ConfigTextHandler.Config.SpeedTestItem;
        var url = speedTest.SpeedTestUploadUrl ?? Global.SpeedTestUploadUrls.First();
        var sizeMb = Math.Clamp(speedTest.SpeedTestUploadSizeMb ?? Global.SpeedTestUploadSizeMbDefault,
            1, Global.SpeedTestUploadSizeMbMax);
        var payloadBytes = (long)sizeMb * (long)SpeedUnit.BytesInMegabyte;

        var speed = await downloader.UploadDataAsync4Speed(url, payloadBytes, _ => { }, ct);
        return speed > 0 ? speed : throw new InvalidOperationException("upload returned no speed value");
    }
}
