using System.Net.Http.Headers;

namespace ServiceLib.Manager;

public sealed class ClashApiManager
{
    private const string _tag = "ClashApiManager";
    private static readonly Lazy<ClashApiManager> instance = new(() => new());
    public static ClashApiManager Instance => instance.Value;

    /// <summary>После стольких неудачных опросов подряд — ровно один WARN и включение backoff.</summary>
    internal const int WarnAfterConsecutiveFailures = 3;

    /// <summary>Базовый backoff опроса Clash API, когда ядро не отвечает.</summary>
    internal static readonly TimeSpan FailureBackoffBase = TimeSpan.FromSeconds(15);

    /// <summary>Потолок экспоненциального backoff.</summary>
    internal static readonly TimeSpan FailureBackoffMax = TimeSpan.FromSeconds(60);

    private static readonly Lock LogGate = new();
    private static int _consecutiveFailures;
    private static bool _warnEmitted;
    private static DateTimeOffset _retryNotBefore = DateTimeOffset.MinValue;
    private static TimeSpan _currentBackoff = FailureBackoffBase;
    private static Func<string>? _baseUrlOverride;

    private static string ApiUrl => _baseUrlOverride?.Invoke() ?? ClashApiEndpoint.BaseUrl;

    #region quiet failure logging (W12-F3)

    /// <summary>
    ///     W12-F3: недоступное ядро — ожидаемое состояние (ядро ещё стартует или остановлено),
    ///     а не авария. Раньше каждый опрос писал <c>ERROR SocketException: Connection refused</c>
    ///     со стектрейсом (11:03:46–52 в журнале живого запуска). Теперь первый провал — одна
    ///     DEBUG-строка без стектрейса, после <see cref="WarnAfterConsecutiveFailures" /> подряд —
    ///     один WARN, дальше тишина до восстановления или следующего backoff-окна.
    /// </summary>
    internal static void LogApiFailure(string operation, Exception ex)
    {
        lock (LogGate)
        {
            _consecutiveFailures++;
            if (_consecutiveFailures == 1)
            {
                Logging.SaveLogDebug(
                    $"{_tag}: Clash API недоступен ({operation}: {ex.GetType().Name}: {ex.Message}) — ожидание ядра");
            }
            else if (_consecutiveFailures == WarnAfterConsecutiveFailures && !_warnEmitted)
            {
                _warnEmitted = true;
                Logging.SaveLogWarn(
                    $"{_tag}: Clash API недоступен {_consecutiveFailures} опросов подряд ({operation}: {ex.Message}) — проверьте, что ядро запущено");
                StartBackoffWindow();
            }
            else if (_consecutiveFailures > WarnAfterConsecutiveFailures)
            {
                // Экспоненциальный backoff: каждый следующий провал отодвигает следующую попытку.
                StartBackoffWindow();
            }
        }
    }

    /// <summary>Успешный ответ сбрасывает счётчик и backoff; строка — только при восстановлении.</summary>
    internal static void LogApiSuccess(string operation)
    {
        lock (LogGate)
        {
            if (_consecutiveFailures > 0)
            {
                Logging.SaveLogDebug(
                    $"{_tag}: Clash API снова отвечает ({operation}) после {_consecutiveFailures} неудачных опросов");
            }
            _consecutiveFailures = 0;
            _warnEmitted = false;
            _currentBackoff = FailureBackoffBase;
            _retryNotBefore = DateTimeOffset.MinValue;
        }
    }

    /// <summary>True, пока действует backoff-окно: опрос пропускается без сетевого запроса.</summary>
    internal static bool InFailureBackoff()
    {
        lock (LogGate)
        {
            return DateTimeOffset.UtcNow < _retryNotBefore;
        }
    }

    /// <summary>Счётчик подряд идущих неудач (диагностика/тесты).</summary>
    internal static int ConsecutiveFailures => _consecutiveFailures;

    /// <summary>Подмена адреса API в тестах (закрытый порт вместо ClashApiEndpoint).</summary>
    internal static void SetBaseUrlForTests(string? baseUrl) => _baseUrlOverride = baseUrl is null ? null : () => baseUrl;

    /// <summary>Сброс состояния логирования/backoff (тесты и новый запуск ядра).</summary>
    internal static void ResetFailureStateForTests()
    {
        lock (LogGate)
        {
            _consecutiveFailures = 0;
            _warnEmitted = false;
            _currentBackoff = FailureBackoffBase;
            _retryNotBefore = DateTimeOffset.MinValue;
            _baseUrlOverride = null;
        }
    }

    private static void StartBackoffWindow()
    {
        var next = _currentBackoff * 2;
        _currentBackoff = next > FailureBackoffMax ? FailureBackoffMax : next;
        _retryNotBefore = DateTimeOffset.UtcNow + _currentBackoff;
    }

    #endregion quiet failure logging (W12-F3)

    /// <summary>
    ///     G-13: каждый запрос к Clash API несёт <c>Authorization: Bearer &lt;secret&gt;</c> — ядро
    ///     запущено с секретом из <see cref="ClashApiEndpoint" />, без заголовка оно отвечает 401,
    ///     и вкладки Clash «молча» перестали бы работать.
    /// </summary>
    private static HttpClient CreateClient()
    {
        var client = HttpClientHelper.Instance.GetHttpClient(false);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ClashApiEndpoint.Secret);
        return client;
    }

    public async Task<ClashItem?> GetProxies()
    {
        // W12-F3: в backoff-окне не дёргаем сеть на каждый тик UI — ядро ещё не поднялось.
        if (InFailureBackoff())
        {
            return null;
        }

        using var httpClient = CreateClient();
        Exception? lastError = null;
        for (var i = 0; i < 3; i++)
        {
            ClashProxies? clashProxies = null;
            ClashProviders? clashProviders = null;
            try
            {
                var url = $"{ApiUrl}/proxies";
                var resultTask = httpClient.GetStringAsync(url);

                var url2 = $"{ApiUrl}/providers/proxies";
                var result2Task = httpClient.GetStringAsync(url2);

                await Task.WhenAll(resultTask, result2Task);

                var result = await resultTask;
                var result2 = await result2Task;
                clashProxies = JsonUtils.Deserialize<ClashProxies>(result);
                clashProviders = JsonUtils.Deserialize<ClashProviders>(result2);
            }
            catch (Exception ex)
            {
                // W12-F3: без ERROR и стектрейса на каждую попытку — уровень решает LogApiFailure.
                lastError = ex;
            }

            if (clashProxies is null && clashProviders is null)
            {
                if (i < 2)
                {
                    await Task.Delay(2000);
                }
                continue;
            }

            LogApiSuccess("proxies");
            var item = new ClashItem();
            if (clashProxies?.proxies is { Count: > 0 } proxies)
            {
                item = item with { Proxies = proxies };
            }
            if (clashProviders?.providers is { Count: > 0 } providers)
            {
                foreach (var provider in providers)
                {
                    foreach (var proxy in provider.Value.proxies ?? [])
                    {
                        if (string.IsNullOrEmpty(proxy.name)
                            || !item.Proxies.TryAdd(proxy.name, proxy))
                        {
                            continue;
                        }
                        item.ProviderIndexMap.Add(proxy.name, provider.Key);
                    }
                }
            }

            return item;
        }

        if (lastError is not null)
        {
            LogApiFailure("proxies", lastError);
        }
        return null;
    }

    public async Task<int> TestDelay(string name, ClashItem? clashItem)
    {
        if (clashItem?.ProviderIndexMap.TryGetValue(name, out var providerName) == true)
        {
            return await TestProviderProxyDelay(name, providerName);
        }
        return await TestProxyDelay(name);
    }

    private async Task<int> TestProxyDelay(string name)
    {
        var url = $"{ApiUrl}/proxies/{Utils.UrlEncode(name)}/delay?timeout=10000&url=" +
                  Utils.UrlEncode(ConfigTextHandler.Config.SpeedTestItem.SpeedPingTestUrl);
        return await SendTestRequest(url);
    }

    private async Task<int> TestProviderProxyDelay(string name, string providerName)
    {
        var url =
            $"{ApiUrl}/providers/proxies/{Utils.UrlEncode(providerName)}/{Utils.UrlEncode(name)}/healthcheck?timeout=10000&url=" +
            Utils.UrlEncode(ConfigTextHandler.Config.SpeedTestItem.SpeedPingTestUrl);
        return await SendTestRequest(url);
    }

    private async Task<int> SendTestRequest(string url)
    {
        try
        {
            using var httpClient = CreateClient();
            var result = await httpClient.GetStringAsync(url);
            var jsonObject = JsonUtils.ParseJson(result) as JsonObject;
            LogApiSuccess("delay");
            return jsonObject?["delay"] is { } n && n.GetValueKind() == JsonValueKind.Number &&
                   n.GetValue<JsonElement>().TryGetInt32(out var v)
                ? v
                : -1;
        }
        catch (Exception ex)
        {
            LogApiFailure("delay", ex);
        }
        return -1;
    }

    /// <summary>
    ///     F-1: результат <c>PUT /proxies/{group}</c> больше не игнорируется. Только 2xx считается
    ///     успешным hot-switch; 404 (нет группы/селектора) и любые ошибки транспорта возвращают
    ///     <c>false</c>, чтобы вызывающая сторона честно сообщала «restarted», а не «ok».
    /// </summary>
    public async Task<bool> SetActiveProxy(string groupName, string nodeName)
    {
        try
        {
            using var httpClient = CreateClient();
            var url = $"{ApiUrl}/proxies/{Utils.UrlEncode(groupName)}";
            var jsonObject = new JsonObject
            {
                ["name"] = nodeName,
            };
            var jsonString = JsonUtils.Serialize(jsonObject);
            var content = new StringContent(jsonString, Encoding.UTF8, "application/json");
            using var response = await httpClient.PutAsync(url, content);
            if (response.IsSuccessStatusCode)
            {
                LogApiSuccess("set-proxy");
                return true;
            }
            Logging.SaveLog($"{_tag}: PUT /proxies/{groupName} -> {(int)response.StatusCode} {response.ReasonPhrase}");
        }
        catch (Exception ex)
        {
            LogApiFailure("set-proxy", ex);
        }
        return false;
    }

    public async Task UpdateClashMode(string mode)
    {
        var jsonObject = new JsonObject
        {
            ["mode"] = mode,
        };
        await UpdateConfig(jsonObject);
    }

    public async Task UpdateConfig(JsonObject jsonObject)
    {
        try
        {
            var urlBase = $"{ApiUrl}/configs";

            using var httpClient = CreateClient();
            var jsonString = JsonUtils.Serialize(jsonObject);
            var buffer = Encoding.UTF8.GetBytes(jsonString);
            var byteContent = new ByteArrayContent(buffer);
            byteContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            await httpClient.PatchAsync(urlBase, byteContent);
            LogApiSuccess("update-config");
        }
        catch (Exception ex)
        {
            LogApiFailure("update-config", ex);
        }
    }

    public async Task<List<string>> GetClashModes()
    {
        var jsonNode = await GetConfig();
        if ((jsonNode?["mode-list"] ?? jsonNode?["modes"]) is not JsonArray { Count: > 0 } modesArray)
        {
            return [];
        }
        var modes = new List<string>();
        foreach (var mode in modesArray)
        {
            if (mode is JsonValue jsonValue && jsonValue.GetValueKind() == JsonValueKind.String)
            {
                modes.Add(jsonValue.GetValue<string>());
            }
        }
        return modes;
    }

    public async Task<string?> GetClashMode()
    {
        var jsonNode = await GetConfig();
        if (jsonNode["mode"] is not JsonValue jsonValue || jsonValue.GetValueKind() != JsonValueKind.String)
        {
            return null;
        }
        return jsonValue.GetValue<string>();
    }

    public async Task<JsonObject> GetConfig()
    {
        if (InFailureBackoff())
        {
            return new JsonObject();
        }
        try
        {
            var url = $"{ApiUrl}/configs";
            using var httpClient = CreateClient();
            var result = await httpClient.GetStringAsync(url);
            var jsonNode = JsonUtils.ParseJson(result);
            LogApiSuccess("config");
            if (jsonNode is not JsonObject jsonObject)
            {
                return new JsonObject();
            }
            return jsonObject;
        }
        catch (Exception ex)
        {
            LogApiFailure("config", ex);
        }
        return new JsonObject();
    }

    public async Task<ClashConnections?> GetConnections()
    {
        if (InFailureBackoff())
        {
            return null;
        }
        try
        {
            var url = $"{ApiUrl}/connections";
            using var httpClient = CreateClient();
            var result = await httpClient.GetStringAsync(url);
            var clashConnections = JsonUtils.Deserialize<ClashConnections>(result);
            LogApiSuccess("connections");
            return clashConnections;
        }
        catch (Exception ex)
        {
            LogApiFailure("connections", ex);
        }

        return null;
    }

    public async Task CloseConnection(string id)
    {
        try
        {
            var url = $"{ApiUrl}/connections/{id}";
            using var httpClient = CreateClient();
            await httpClient.DeleteAsync(url);
            LogApiSuccess("close-connection");
        }
        catch (Exception ex)
        {
            LogApiFailure("close-connection", ex);
        }
    }
}
