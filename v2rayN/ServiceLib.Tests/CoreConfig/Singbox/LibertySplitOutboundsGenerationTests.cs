namespace ServiceLib.Tests.CoreConfig.Singbox;

/// <summary>
///     P4/F-2: генерация конфига для активного профиля-группы над outbound-узлами Liberty.
///     Проверяется то, чего не может дать Custom-конфиг (`docs/reports/03c-import-mechanism.md` §5):
///     tun-inbound от приложения, selector/urltest для hot-switch, clash_api для управления
///     селектором и Liberty-«Auto» из routing-профиля (W06-F2), поверх сырых outbound-JSON из подписки.
///     Сеть не нужна: SRS-файлы только адресуются, ядро не запускается.
///     <para>
///         W12-F3-F1: класс эксклюзивен (unkeyed <see cref="NotInParallelAttribute" />). Тест биндит
///         глобальный <see cref="ConfigState" /> с TUN=true и сверяет <c>external_controller</c> с
///         <see cref="AppManager.StatePort2" />, а тот прибавляет +1 к закэшированному порту по
///         <b>текущему</b> глобальному конфигу. Параллельный тест, перебиндивший <see cref="ConfigState" />
///         на TUN=false, давал 10813 вместо 10814. Method-level ключевой атрибут не годится: в TUnit он
///         перекрывает class-level и снова открывает гонку.
///     </para>
/// </summary>
[NotInParallel]
public class LibertySplitOutboundsGenerationTests : CoreConfigSingboxServiceTestsBase
{
    /// <summary>RoutingItem ровно из встроенного шаблона Liberty-«Auto» (production-артефакт).</summary>
    private static RoutingItem LibertyRoutingItem()
    {
        var rules = JsonUtils.Deserialize<List<RulesItem>>(EmbedUtils.GetEmbedText(Global.LibertyRoutingFileName)) ?? [];

        return new RoutingItem
        {
            Id = "liberty-auto",
            Remarks = Global.LibertyRoutingRemarks,
            RuleSet = JsonUtils.Serialize(rules),
            DomainStrategy = Global.AsIs,
            DomainStrategy4Singbox = string.Empty,
        };
    }

    [Test]
    public async Task GenerateConfig_SplitOutboundsGroup_ProducesTunSelectorUrltestClashApiAndLibertyRouting()
    {
        var config = CoreConfigTestFactory.CreateConfig(ECoreType.sing_box);
        config.TunModeItem.EnableTun = true;
        CoreConfigTestFactory.BindAppManagerConfig(config);

        var nodes = new[]
        {
            CoreConfigTestFactory.CreateCustomOutboundNode(ECoreType.sing_box, "n1", "vless_DE-01"),
            CoreConfigTestFactory.CreateCustomOutboundNode(ECoreType.sing_box, "n2", "vless_DE-02"),
            CoreConfigTestFactory.CreateCustomOutboundNode(ECoreType.sing_box, "n3", "hysteria2_NL-01"),
        };
        var group = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.sing_box, "g1", "liberty - Авто",
            nodes.Select(n => n.IndexId));
        group.SetProtocolExtra(group.GetProtocolExtra() with
        {
            MultipleLoad = EMultipleLoad.LeastPing,
            SubChildItems = "sub-1",
            Filter = Global.PolicyGroupDefaultAllFilter,
        });

        var context = CoreConfigTestFactory.CreateContext(config, group, ECoreType.sing_box) with
        {
            IsTunEnabled = true,
            RoutingItem = LibertyRoutingItem(),
        };
        foreach (var node in nodes)
        {
            context.AllProxiesMap[node.IndexId] = node;
        }
        context.CustomOutboundContent["n1"] = VlessOutbound("192.0.2.11", "DE-01");
        context.CustomOutboundContent["n2"] = VlessOutbound("192.0.2.12", "DE-02");
        context.CustomOutboundContent["n3"] = Hysteria2Outbound("192.0.2.13", "NL-01");

        var cfg = GenerateConfig(context);

        // (а) TUN: для Custom-профиля приложение его не добавляет вовсе — здесь добавляет.
        await cfg.inbounds.Should().Contain(i => i.type == "tun");

        // (в/selector) >1 узел → selector (ручной выбор, hot-switch) + urltest (авто-лучший).
        await cfg.outbounds.Should().Contain(o => o.tag == Global.ProxyTag && o.type == "selector");
        await cfg.outbounds.Should().Contain(o => o.tag == $"{Global.ProxyTag}-auto" && o.type == "urltest");
        var selector = cfg.outbounds.First(o => o.tag == Global.ProxyTag && o.type == "selector");
        await selector.outbounds!.Should().Contain($"{Global.ProxyTag}-auto");

        // Управление селектором без рестарта ядра: clash_api пишется только в генерируемый конфиг.
        await cfg.experimental.Should().NotBeNull();
        await cfg.experimental!.clash_api.Should().NotBeNull();
        await cfg.experimental.clash_api!.external_controller
            .Should().BeEqualTo($"{Global.Loopback}:{AppManager.Instance.StatePort2}");

        // Сырой outbound-JSON подписки подставлен как есть, а не пересобран из ProfileItem.
        var first = cfg.outbounds.First(o => o.tag.StartsWith($"{Global.ProxyTag}-1-", StringComparison.Ordinal));
        await first.type.Should().BeEqualTo("vless");
        await first.server.Should().BeEqualTo("192.0.2.11");
        await first.server_port.Should().BeEqualTo(443);
        await first.uuid.Should().BeEqualTo("00000000-0000-0000-0000-000000000011");

        var third = cfg.outbounds.First(o => o.tag.StartsWith($"{Global.ProxyTag}-3-", StringComparison.Ordinal));
        await third.type.Should().BeEqualTo("hysteria2");
        await third.server.Should().BeEqualTo("192.0.2.13");

        // (б) Liberty-«Auto»: final → proxy и блок QUIC из routing-профиля W06-F2.
        await cfg.route.final.Should().BeEqualTo(Global.ProxyTag);
        await cfg.route.rules.Should().Contain(r => r.action == "reject"
                                                    && r.port != null && r.port.Contains(443)
                                                    && r.network != null && r.network.Contains("udp"));
        await cfg.route.rules.Should().Contain(r =>
            r.outbound == Global.DirectTag && r.domain_suffix != null && r.domain_suffix.Contains("ru"));
    }

    /// <summary>
    ///     Один узел в группе — selector не строится (нечего выбирать), но tun/clash_api/routing
    ///     остаются: конфиг обязан быть валидным и управляемым.
    /// </summary>
    [Test]
    public async Task GenerateConfig_SingleOutboundNode_KeepsTunAndClashApiWithoutSelector()
    {
        var config = CoreConfigTestFactory.CreateConfig(ECoreType.sing_box);
        config.TunModeItem.EnableTun = true;
        CoreConfigTestFactory.BindAppManagerConfig(config);

        var node = CoreConfigTestFactory.CreateCustomOutboundNode(ECoreType.sing_box, "n1", "vless_DE-01");
        var group = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.sing_box, "g1", "liberty - Авто",
            [node.IndexId]);
        group.SetProtocolExtra(group.GetProtocolExtra() with { MultipleLoad = EMultipleLoad.LeastPing });

        var context = CoreConfigTestFactory.CreateContext(config, group, ECoreType.sing_box) with
        {
            IsTunEnabled = true,
            RoutingItem = LibertyRoutingItem(),
        };
        context.AllProxiesMap[node.IndexId] = node;
        context.CustomOutboundContent["n1"] = VlessOutbound("192.0.2.11", "DE-01");

        var cfg = GenerateConfig(context);

        await cfg.inbounds.Should().Contain(i => i.type == "tun");
        await cfg.outbounds.Any(o => o.type == "selector").Should().BeFalse();
        await cfg.outbounds.Should().Contain(o => o.tag == Global.ProxyTag && o.type == "vless");
        await cfg.experimental!.clash_api.Should().NotBeNull();
        await cfg.route.final.Should().BeEqualTo(Global.ProxyTag);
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
            ["flow"] = "xtls-rprx-vision",
            ["tls"] = new JsonObject { ["enabled"] = true, ["server_name"] = "example.com" },
        });
    }

    private static string Hysteria2Outbound(string server, string tag)
    {
        return JsonUtils.Serialize(new JsonObject
        {
            ["type"] = "hysteria2",
            ["tag"] = tag,
            ["server"] = server,
            ["server_port"] = 8443,
            ["password"] = "test-only",
            ["tls"] = new JsonObject { ["enabled"] = true, ["server_name"] = "example.com" },
        });
    }
}
