using ServiceLib.Tests.CoreConfig;

namespace ServiceLib.Tests.Handler;

/// <summary>
///     E2/E3 (P4, предусловие F-2): sing-box-выдача подписки Liberty разбирается на
///     <see cref="EConfigType.Outbound" />-профили с <c>CoreType=sing_box</c>, а не складывается в один
///     <see cref="EConfigType.Custom" />-конфиг, и получает группу «все узлы» с тем же ядром.
///     Без этого Custom исключён из тестов/авто-выбора и не получает ни tun, ни routing, ни clash_api
///     (`docs/reports/03c-import-mechanism.md` §3–§5).
///     <para>
///         Фикстура повторяет измеренную структуру выдачи (там же, §2): tun-inbound, selector на 30
///         участников, urltest на 29, 25 vless + 4 hysteria2, direct; route — только sniff/hijack-dns,
///         Liberty-«Auto» в выдаче отсутствует. Адреса — TEST-NET-1 (192.0.2.0/24), UUID — нули,
///         пароли — «test-only»: реальных данных подписки в репозитории нет и быть не должно.
///     </para>
/// </summary>
public class SingboxSplitOutboundsImportTests
{
    private const int VlessCount = 25;
    private const int Hysteria2Count = 4;
    private const int NodeCount = VlessCount + Hysteria2Count;

    [Test]
    public async Task AddBatchServers_SingboxProviderConfig_SplitsIntoOutboundProfilesAndGroup()
    {
        var subItem = await CreateSubscription(splitOutbounds: true);

        var count = await ConfigDbHandler.AddBatchServers(BuildSingboxProviderConfig(), subItem.Id, true);
        var profiles = await ConfigDbQuery.ProfileItems(subItem.Id) ?? [];

        await count.Should().BeEqualTo(NodeCount);

        var nodes = profiles.Where(p => p.ConfigType == EConfigType.Outbound).ToList();
        await nodes.Should().HaveCount(NodeCount).Because(
            $"профили подписки: {string.Join(", ", profiles.Select(p => $"{p.ConfigType}/{p.Remarks}"))}");
        await nodes.All(p => p.CoreType == ECoreType.sing_box).Should().BeTrue();

        // Ключевое отличие от статус-кво: ни одного Custom-профиля (Custom исключён из тестов
        // и не получает от приложения tun/routing/clash_api).
        await profiles.Any(p => p.ConfigType == EConfigType.Custom).Should().BeFalse();

        // Каждый узел — отдельный файл с сырым outbound-JSON: именно его подставит генератор
        // (SingboxConfigTemplateService.ApplyCustomOutboundReplace), а не пересобранный профиль.
        foreach (var node in nodes)
        {
            var path = Utils.GetConfigPath(node.Address);
            await File.Exists(path).Should().BeTrue().Because($"{node.Remarks}: {path}");
            var raw = JsonUtils.ParseJson(await File.ReadAllTextAsync(path)) as JsonObject;
            await (raw?["type"]?.ToString() is "vless" or "hysteria2").Should().BeTrue().Because(
                $"{node.Remarks} должен ссылаться на сырой outbound, а не на полный конфиг");
            await raw!["tag"].Should().NotBeNull();
        }

        // Группа «все узлы»: активный профиль Liberty — она, поэтому её ядро решает, будет ли TUN.
        var group = profiles.SingleOrDefault(p => p.ConfigType == EConfigType.PolicyGroup);
        await group.Should().NotBeNull().Because("после импорта на узлы нужен активный профиль-группа");
        await group!.CoreType.Should().BeEqualTo(ECoreType.sing_box);
        await group.Remarks.Should().BeEqualTo($"liberty - {ResUI.TbConfigTypePolicyGroup}");

        var extra = group.GetProtocolExtra();
        await extra.SubChildItems.Should().BeEqualTo(subItem.Id);
        await extra.MultipleLoad.Should().BeEqualTo(EMultipleLoad.LeastPing);
        await extra.Filter.Should().BeEqualTo(Global.PolicyGroupDefaultAllFilter);
        await extra.GroupType.Should().BeEqualTo(nameof(EConfigType.PolicyGroup));
    }

    /// <summary>
    ///     Флаг выключен (дефолт) — поведение до P4 не меняется: один полный Custom-конфиг.
    /// </summary>
    [Test]
    public async Task AddBatchServers_SplitDisabled_KeepsSingleCustomConfig()
    {
        var subItem = await CreateSubscription(splitOutbounds: false);

        var count = await ConfigDbHandler.AddBatchServers(BuildSingboxProviderConfig(), subItem.Id, true);
        var profiles = await ConfigDbQuery.ProfileItems(subItem.Id) ?? [];

        await count.Should().BeEqualTo(1);
        await profiles.Should().HaveCount(1);
        await profiles[0].ConfigType.Should().BeEqualTo(EConfigType.Custom);
        await profiles[0].CoreType.Should().BeEqualTo(ECoreType.sing_box);
    }

    /// <summary>
    ///     Флаг включён, но разбирать нечего (не sing-box JSON): подписка не должна «потеряться» —
    ///     остаётся прежний путь с полным Custom-конфигом.
    /// </summary>
    [Test]
    public async Task AddBatchServers_SplitEnabledButNothingToSplit_FallsBackToCustomConfig()
    {
        var subItem = await CreateSubscription(splitOutbounds: true);
        const string notSplitable = """{"log":{"level":"warning"},"dns":{"servers":["1.1.1.1"]}}""";

        var count = await ConfigDbHandler.AddBatchServers(notSplitable, subItem.Id, true);
        var profiles = await ConfigDbQuery.ProfileItems(subItem.Id) ?? [];

        await count.Should().BeEqualTo(1);
        await profiles.Should().HaveCount(1);
        await profiles[0].ConfigType.Should().BeEqualTo(EConfigType.Custom);
        await profiles[0].CoreType.Should().BeEqualTo(ECoreType.sing_box);
    }

    /// <summary>
    ///     Повторное обновление подписки не должно плодить группы: у неё <c>IsSub=false</c>, поэтому
    ///     удаление прежних узлов её не трогает, а импорт обязан переиспользовать существующую.
    /// </summary>
    [Test]
    public async Task AddBatchServers_SplitTwice_KeepsSingleGroup()
    {
        var subItem = await CreateSubscription(splitOutbounds: true);
        var fixture = BuildSingboxProviderConfig();

        await ConfigDbHandler.AddBatchServers(fixture, subItem.Id, true);
        var firstGroup = (await ConfigDbQuery.ProfileItems(subItem.Id) ?? [])
            .Single(p => p.ConfigType == EConfigType.PolicyGroup);

        await ConfigDbHandler.AddBatchServers(fixture, subItem.Id, true);
        var profiles = await ConfigDbQuery.ProfileItems(subItem.Id) ?? [];

        var groups = profiles.Where(p => p.ConfigType == EConfigType.PolicyGroup).ToList();
        await groups.Should().HaveCount(1).Because("обновление подписки идемпотентно по группе");
        await groups[0].IndexId.Should().BeEqualTo(firstGroup.IndexId);
        await groups[0].CoreType.Should().BeEqualTo(ECoreType.sing_box);
        await profiles.Count(p => p.ConfigType == EConfigType.Outbound).Should().BeEqualTo(NodeCount);
    }

    /// <summary>
    ///     E3 — регрессия: подписка из Xray-узлов остаётся на Xray-группе, как было до P4.
    /// </summary>
    [Test]
    public async Task AddGroupAllServer_XrayNodes_StaysOnXray()
    {
        CoreConfigTestFactory.BindAppManagerConfig(CoreConfigTestFactory.CreateConfig());
        TestDatabase.Initialize();

        var subId = $"sub-xray-{Guid.NewGuid():N}";
        var subItem = new SubItem { Id = subId, Remarks = "xray", Url = "http://127.0.0.1/sub" };
        await SQLiteHelper.Instance.ReplaceAsync(subItem);

        foreach (var i in new[] { 1, 2 })
        {
            var node = CoreConfigTestFactory.CreateVmessNode(ECoreType.Xray, $"node-{Guid.NewGuid():N}", $"node-{i}");
            node.Subid = subId;
            node.IsSub = true;
            await SQLiteHelper.Instance.InsertAsync(node);
        }

        var ret = await ConfigDbHandler.AddGroupAllServer(subItem);

        await ret.Success.Should().BeTrue();
        var group = await ConfigDbQuery.GetProfileItem(ret.Data!.ToString()!);
        await group.Should().NotBeNull();
        await group!.CoreType.Should().BeEqualTo(ECoreType.Xray);
    }

    /// <summary>
    ///     Полная цепочка P4/F-2 без ручной сборки контекста: импорт подписки → группа из БД →
    ///     <see cref="CoreConfigContextBuilder" /> читает файлы узлов с диска → генератор собирает
    ///     конфиг. Проверяет именно то, что увидит ядро после обновления подписки.
    /// </summary>
    [Test]
    public async Task ImportThenBuildContextThenGenerate_ProducesTunSelectorClashApiAndLibertyRouting()
    {
        var subItem = await CreateSubscription(splitOutbounds: true);
        var imported = await ConfigDbHandler.AddBatchServers(BuildSingboxProviderConfig(), subItem.Id, true);
        await imported.Should().BeEqualTo(NodeCount);

        var group = (await ConfigDbQuery.ProfileItems(subItem.Id) ?? [])
            .Single(p => p.ConfigType == EConfigType.PolicyGroup);
        await group.CoreType.Should().BeEqualTo(ECoreType.sing_box);

        var config = CoreConfigTestFactory.CreateConfig(ECoreType.sing_box);
        config.TunModeItem.EnableTun = true;
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var context = CoreConfigTestFactory.CreateContext(config, group, ECoreType.sing_box) with
        {
            IsTunEnabled = true,
            RoutingItem = LibertyRoutingItem(),
        };
        context.AllProxiesMap.Clear();

        var (_, validatorResult) = await CoreConfigContextBuilder.ResolveNodeAsync(context, group, false);

        await validatorResult.Success.Should().BeTrue().Because(
            $"ошибки узлов: {string.Join("; ", validatorResult.Errors)}");
        // Генератору нужны и дети, и сама группа (по ней строятся selector/urltest).
        await context.AllProxiesMap.Should().ContainKey(group.IndexId);
        await context.AllProxiesMap.Count.Should().BeEqualTo(NodeCount + 1);
        // Сырой JSON каждого узла прочитан с диска — именно его подставит генератор.
        await context.CustomOutboundContent.Count.Should().BeEqualTo(NodeCount);
        var rawTypes = context.CustomOutboundContent.Values
            .Select(v => (JsonUtils.ParseJson(v) as JsonObject)?["type"]?.ToString())
            .ToList();
        await rawTypes.Count(t => t == "vless").Should().BeEqualTo(VlessCount);
        await rawTypes.Count(t => t == "hysteria2").Should().BeEqualTo(Hysteria2Count);

        var result = new CoreConfigSingboxService(context).GenerateClientConfigContent();
        await result.Success.Should().BeTrue().Because($"ret msg: {result.Msg}");
        var cfg = JsonUtils.Deserialize<SingboxConfig>(result.Data!.ToString())!;

        await cfg.inbounds.Should().Contain(i => i.type == "tun");
        await cfg.outbounds.Should().Contain(o => o.tag == Global.ProxyTag && o.type == "selector");
        await cfg.outbounds.Should().Contain(o => o.tag == $"{Global.ProxyTag}-auto" && o.type == "urltest");
        await cfg.experimental!.clash_api.Should().NotBeNull();
        await cfg.route.final.Should().BeEqualTo(Global.ProxyTag);
        // Все 29 узлов подписки доехали до конфига отдельными outbound'ами.
        await cfg.outbounds.Count(o => o.tag.StartsWith($"{Global.ProxyTag}-", StringComparison.Ordinal)
                                       && o.type is "vless" or "hysteria2").Should().BeEqualTo(NodeCount);
    }

    /// <summary>
    ///     Обновление существующей установки: колонка появляется сама (sqlite-net
    ///     <c>CreateTable</c> → <c>ALTER TABLE ADD COLUMN</c>), отдельной миграции не нужно
    ///     (R-F2 §7 E2), а старая строка читается как «флаг выключен» — прежнее поведение цело.
    /// </summary>
    [Test]
    public async Task CreateTable_ExistingSubscriptionTable_AddsSplitOutboundsColumn()
    {
        var path = Utils.GetTempPath($"{Utils.GetGuid(false)}.db");
        try
        {
            using var db = new SQLiteConnection(path);
            db.Execute(
                "CREATE TABLE SubItem (Id varchar(50) primary key, Remarks varchar(100), Url varchar(500), UserAgent varchar(100), CustomCoreType int)");
            db.CreateTable<SubItem>();

            var columnCount = db.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM pragma_table_info('SubItem') WHERE name = 'SplitOutbounds'");
            await columnCount.Should().BeEqualTo(1);

            db.Execute("INSERT INTO SubItem (Id, Remarks, Url) VALUES ('s1', 'old', 'http://127.0.0.1/sub')");
            var item = db.Table<SubItem>().First(t => t.Id == "s1");
            await item.SplitOutbounds.Should().BeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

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

    private static async Task<SubItem> CreateSubscription(bool splitOutbounds)
    {
        CoreConfigTestFactory.BindAppManagerConfig(CoreConfigTestFactory.CreateConfig());
        TestDatabase.Initialize();

        var subItem = new SubItem
        {
            Id = $"sub-{Guid.NewGuid():N}",
            Remarks = "liberty",
            Url = "http://127.0.0.1/sub",
            // E1: именно этот UA заставляет провайдера отдать sing-box-выдачу.
            UserAgent = Global.LibertySingboxUserAgent,
            CustomCoreType = ECoreType.sing_box,
            SplitOutbounds = splitOutbounds,
        };
        await SQLiteHelper.Instance.ReplaceAsync(subItem);
        return subItem;
    }

    /// <summary>
    ///     Обезличенная копия структуры sing-box-выдачи Liberty (R-F2 §2): один конфиг,
    ///     tun-inbound, selector(30) + urltest(29) + 25 vless + 4 hysteria2 + direct,
    ///     route без Liberty-«Auto» (только sniff/hijack-dns), dns-серверы.
    ///     Собирается текстом: тестовый проект публикуется AOT, и <c>JsonArray.Add&lt;string&gt;</c>
    ///     там падает на отсутствии metadata (сам JSON-текст — ровно то, что приходит по сети).
    /// </summary>
    private static string BuildSingboxProviderConfig()
    {
        var vlessTags = Enumerable.Range(1, VlessCount).Select(i => $"🇩🇪 DE-{i:00}").ToList();
        var hysteriaTags = Enumerable.Range(1, Hysteria2Count).Select(i => $"🇳🇱 NL-{i:00}").ToList();
        var nodeTags = vlessTags.Concat(hysteriaTags).ToList();

        var nodes = string.Join(",",
            Enumerable.Range(1, VlessCount).Select(Vless)
                .Concat(Enumerable.Range(1, Hysteria2Count).Select(Hysteria2)));
        var tagList = string.Join(",", nodeTags.Select(t => $"\"{t}\""));

        return $$$$"""
                 {
                   "inbounds": [
                     { "type": "tun", "tag": "tun-in", "auto_route": true, "strict_route": true, "stack": "mixed", "address": ["172.19.0.1/30"] }
                   ],
                   "outbounds": [
                     { "type": "selector", "tag": "proxy", "default": "Best Latency", "outbounds": [ "Best Latency", {{{{tagList}}}} ] },
                     { "type": "urltest", "tag": "Best Latency", "outbounds": [ {{{{tagList}}}} ] },
                     {{{{nodes}}}},
                     { "type": "direct", "tag": "direct" }
                   ],
                   "route": { "auto_detect_interface": true, "rules": [ { "action": "sniff" }, { "action": "hijack-dns" } ] },
                   "dns": { "servers": [ { "tag": "dns-remote", "address": "https://1.1.1.1/dns-query", "detour": "proxy" } ] }
                 }
                 """;
    }

    private static string Vless(int i)
    {
        var n = i.ToString("00");
        return $$$$"""
                 {"type":"vless","tag":"🇩🇪 DE-{{{{n}}}}","server":"192.0.2.{{{{i}}}}","server_port":443,"uuid":"00000000-0000-0000-0000-0000000000{{{{n}}}}","flow":"xtls-rprx-vision","tls":{"enabled":true,"server_name":"example.com","utls":{"enabled":true,"fingerprint":"chrome"}}}
                 """;
    }

    private static string Hysteria2(int i)
    {
        var n = i.ToString("00");
        return $$$$"""
                 {"type":"hysteria2","tag":"🇳🇱 NL-{{{{n}}}}","server":"192.0.2.{{{{VlessCount + i}}}}","server_port":8443,"password":"test-only","tls":{"enabled":true,"server_name":"example.com"}}
                 """;
    }
}
