using System.Net.Http.Headers;

namespace ServiceLib.Manager;

public sealed class ClashApiManager
{
    private const string _tag = "ClashApiManager";
    private static readonly Lazy<ClashApiManager> instance = new(() => new());
    public static ClashApiManager Instance => instance.Value;

    private static string ApiUrl => ClashApiEndpoint.BaseUrl;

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
        using var httpClient = CreateClient();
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
                Logging.SaveLog(_tag, ex);
            }

            if (clashProxies is null && clashProviders is null)
            {
                await Task.Delay(2000);
                continue;
            }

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
            return jsonObject?["delay"] is { } n && n.GetValueKind() == JsonValueKind.Number &&
                   n.GetValue<JsonElement>().TryGetInt32(out var v)
                ? v
                : -1;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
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
                return true;
            }
            Logging.SaveLog($"{_tag}: PUT /proxies/{groupName} -> {(int)response.StatusCode} {response.ReasonPhrase}");
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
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
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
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
        try
        {
            var url = $"{ApiUrl}/configs";
            using var httpClient = CreateClient();
            var result = await httpClient.GetStringAsync(url);
            var jsonNode = JsonUtils.ParseJson(result);
            if (jsonNode is not JsonObject jsonObject)
            {
                return new JsonObject();
            }
            return jsonObject;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
        return new JsonObject();
    }

    public async Task<ClashConnections?> GetConnections()
    {
        try
        {
            var url = $"{ApiUrl}/connections";
            using var httpClient = CreateClient();
            var result = await httpClient.GetStringAsync(url);
            var clashConnections = JsonUtils.Deserialize<ClashConnections>(result);

            return clashConnections;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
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
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
    }
}
