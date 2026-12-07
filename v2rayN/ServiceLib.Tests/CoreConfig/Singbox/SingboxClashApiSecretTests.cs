namespace ServiceLib.Tests.CoreConfig.Singbox;

/// <summary>
///     G-13: сгенерированный конфиг sing-box обязан содержать секрет Clash API из
///     <see cref="ClashApiEndpoint" /> (он же в дескрипторе). Иначе loopback-API ядра открыт любому
///     локальному процессу (T3), а CLI/MCP, которые теперь всегда присылают секрет, получили бы 401.
///     <para>
///         W12-F3-F1: класс эксклюзивен (unkeyed <see cref="NotInParallelAttribute" />): порт в
///         сгенерированном конфиге и секрет — из глобального состояния (<see cref="AppManager.StatePort2" />,
///         статический кэш <see cref="ClashApiEndpoint" />). Допуск +5/+6 покрывает флаг TUN, но не
///         гарантирует стабильность между генерацией и ассертом — как у LibertySplitOutboundsGenerationTests.
///     </para>
/// </summary>
[NotInParallel]
public class SingboxClashApiSecretTests : CoreConfigSingboxServiceTestsBase
{
    [Test]
    public async Task GenerateConfig_EmbedsClashApiSecretAndDynamicPort()
    {
        var config = CoreConfigTestFactory.CreateConfig(ECoreType.sing_box);
        CoreConfigTestFactory.BindAppManagerConfig(config);

        var node = CoreConfigTestFactory.CreateCustomOutboundNode(ECoreType.sing_box, "n1", "vless_DE-01");
        var context = CoreConfigTestFactory.CreateContext(config, node, ECoreType.sing_box);
        context.AllProxiesMap[node.IndexId] = node;
        context.CustomOutboundContent["n1"] = VlessOutbound("192.0.2.11", "DE-01");

        var cfg = GenerateConfig(context);

        // Порт не константа: он = localPort(10808) + 5 (+1 при TUN) — это и есть AppManager.StatePort2.
        // Точное равенство с AppManager.StatePort2 здесь не проверяем: ConfigState общий на процесс,
        // параллельный тест может переключить TUN между генерацией и ассертом (точная проверка —
        // в ClashApiEndpointTests, он [NotInParallel]).
        var controller = cfg.experimental!.clash_api!.external_controller!;
        await controller.Should().StartWith($"{Global.Loopback}:");
        var clashPort = int.Parse(controller[(controller.LastIndexOf(':') + 1)..]);
        var socksPort = config.Inbound!.First(i => i.Protocol == nameof(EInboundProtocol.socks)).LocalPort;
        await (clashPort == socksPort + 5 || clashPort == socksPort + 6).Should().BeTrue();

        await cfg.experimental.clash_api.secret.Should().BeEqualTo(ClashApiEndpoint.Secret);
        await cfg.experimental.clash_api.secret!.Length.Should().BeEqualTo(43);

        // Поле должно реально попасть в сериализованный JSON, а не остаться только в модели:
        // именно этот текст читает sing-box при старте.
        var json = JsonNode.Parse(JsonUtils.Serialize(cfg))!.AsObject();
        var secret = json["experimental"]!["clash_api"]!["secret"]!.GetValue<string>();
        await secret.Should().BeEqualTo(ClashApiEndpoint.Secret);
    }

    private static string VlessOutbound(string server, string tag)
    {
        return JsonUtils.Serialize(new JsonObject
        {
            ["type"] = "vless",
            ["tag"] = tag,
            ["server"] = server,
            ["server_port"] = 443,
            ["uuid"] = "00000000-0000-0000-0000-000000000011",
        });
    }
}
