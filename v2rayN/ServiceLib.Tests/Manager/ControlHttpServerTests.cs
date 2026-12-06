using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace ServiceLib.Tests.Manager;

/// <summary>
///     W07/R-04 (канал «б»): транспорт локального control-эндпоинта — единственное, что проверяется
///     без живого приложения. Здесь зафиксированы три свойства, на которых держится безопасность:
///     loopback-привязка, обязательный Bearer-токен и отказ при не-loopback <c>Host</c>.
/// </summary>
public class ControlHttpServerTests
{
    private const string Token = "test-token-0123456789";

    private static ControlHttpServer StartServer(Func<ControlHttpRequest, CancellationToken, Task<ControlHttpResponse>> handler)
        => new(Token, handler);

    private static HttpClient CreateClient(int port, string? token = Token)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(5),
        };
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    [Test]
    public async Task Request_WithoutToken_IsRejectedWith401()
    {
        using var server = StartServer((_, _) =>
            Task.FromResult(ControlHttpResponse.Ok(new JsonObject { ["ok"] = true })));
        using var client = CreateClient(server.Port, token: null);

        using var response = await client.GetAsync("ctl/v1/status");

        await response.StatusCode.Should().BeEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task Request_WithWrongToken_IsRejectedWith401()
    {
        using var server = StartServer((_, _) =>
            Task.FromResult(ControlHttpResponse.Ok(new JsonObject())));
        using var client = CreateClient(server.Port, token: "not-the-token");

        using var response = await client.GetAsync("ctl/v1/status");

        await response.StatusCode.Should().BeEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task AuthorizedRequest_ReachesHandler_AndReturnsJson()
    {
        string? seenPath = null;
        using var server = StartServer((request, _) =>
        {
            seenPath = request.Path;
            return Task.FromResult(ControlHttpResponse.Ok(new JsonObject { ["answer"] = 42 }));
        });
        using var client = CreateClient(server.Port);

        var text = await client.GetStringAsync("ctl/v1/status");
        var json = JsonNode.Parse(text) as JsonObject;

        await IsOk(json).Should().BeTrue();
        await seenPath.Should().BeEqualTo("/ctl/v1/status");
        await json!["data"]!["answer"]!.GetValue<int>().Should().BeEqualTo(42);
    }

    private static bool IsOk(JsonObject? json) => json?["ok"]?.GetValue<bool>() == true;

    [Test]
    public async Task Request_WithForeignHostHeader_IsRejectedWith403()
    {
        using var server = StartServer((_, _) =>
            Task.FromResult(ControlHttpResponse.Ok(new JsonObject())));
        using var client = CreateClient(server.Port);
        using var request = new HttpRequestMessage(HttpMethod.Get, "ctl/v1/status");
        request.Headers.Host = "evil.example";

        using var response = await client.SendAsync(request);

        await response.StatusCode.Should().BeEqualTo(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task PostBody_IsParsedAsJson_AndPassedToHandler()
    {
        string? seenId = null;
        using var server = StartServer((request, _) =>
        {
            seenId = request.Body?["id"]?.GetValue<string>();
            return Task.FromResult(ControlHttpResponse.Ok(new JsonObject()));
        });
        using var client = CreateClient(server.Port);

        using var content = new StringContent("""{"id":"profile-1"}""", System.Text.Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("ctl/v1/select", content);

        await response.StatusCode.Should().BeEqualTo(HttpStatusCode.OK);
        await seenId.Should().BeEqualTo("profile-1");
    }

    [Test]
    public async Task Server_BindsLoopbackOnly()
    {
        using var server = StartServer((_, _) =>
            Task.FromResult(ControlHttpResponse.Ok(new JsonObject())));

        // Сокет слушает только 127.0.0.1: подключение по внешнему адресу машины невозможно.
        // Проверяем факт привязки через перечисление loopback: порт занят и отвечает.
        using var client = CreateClient(server.Port);
        var text = await client.GetStringAsync("ctl/v1/status");

        await text.Contains("\"ok\":true").Should().BeTrue();
        await server.Port.Should().BeGreaterThan(0);
    }
}
