namespace ServiceLib.Tests.CoreConfig.Singbox;

/// <summary>
///     R4: Liberty-«Auto» — не только профиль в БД, но и фактический конфиг ядра. Проверяется
///     генератором sing-box из того же встроенного шаблона, что создаётся на чистой установке:
///     <c>domain:ru</c>/<c>domain:xn--p1ai</c> → <c>domain_suffix</c>, <c>geosite:*</c> → <c>rule_set</c>,
///     <c>udp/443</c> → <c>reject</c>, всё остальное → <c>proxy</c> (<c>route.final</c>).
///     Сеть не нужна: SRS-файлы на этапе генерации только адресуются, не скачиваются.
/// </summary>
public class LibertyRoutingGenerationTests : CoreConfigSingboxServiceTestsBase
{
    /// <summary>RoutingItem ровно из встроенного шаблона (production-артефакт, не фикстура-копия).</summary>
    private static RoutingItem LibertyRoutingItem()
    {
        var text = EmbedUtils.GetEmbedText(Global.LibertyRoutingFileName);
        var rules = JsonUtils.Deserialize<List<RulesItem>>(text) ?? [];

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
    public async Task GenerateConfig_LibertyAuto_ProducesQuicRejectAndRuDirectRules()
    {
        var config = CoreConfigTestFactory.CreateConfig(ECoreType.sing_box);
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var node = CoreConfigTestFactory.CreateSocksNode(ECoreType.sing_box, "n-main", "main");
        var context = CoreConfigTestFactory.CreateContext(config, node, ECoreType.sing_box) with
        {
            RoutingItem = LibertyRoutingItem(),
        };

        var cfg = GenerateConfig(context);

        // «Всё остальное — через VPN»: Liberty-«Auto» = блок QUIC + direct для РФ + final proxy.
        await cfg.route.final.Should().BeEqualTo(Global.ProxyTag);

        // QUIC: {port: 443, network: udp} → action=reject
        var quicBlock = cfg.route.rules.Any(r => r.action == "reject"
                                                 && r.port != null && r.port.Contains(443)
                                                 && r.network != null && r.network.Contains("udp"));
        await quicBlock.Should().BeTrue();

        // Зоны .ru и .рф — суффиксы домена (без geo-файлов).
        var hasRuSuffix = cfg.route.rules.Any(r => r.domain_suffix != null && r.domain_suffix.Contains("ru"));
        var hasP1aiSuffix =
            cfg.route.rules.Any(r => r.domain_suffix != null && r.domain_suffix.Contains("xn--p1ai"));
        await hasRuSuffix.Should().BeTrue();
        await hasP1aiSuffix.Should().BeTrue();

        // geo-наборы описаны как rule_set (имена SRS: geosite-<name>.srs).
        var ruleSetTags = cfg.route.rule_set?.Select(t => t.tag).ToList() ?? [];
        foreach (var expected in new[]
                 {
                     "geosite-category-ru", "geosite-category-bank-ru", "geosite-category-gov-ru",
                     "geosite-yandex", "geosite-vk", "geosite-private",
                 })
        {
            await ruleSetTags.Contains(expected).Should().BeTrue().Because(
                $"rule_set tags: {string.Join(", ", ruleSetTags)}");
        }

        // geoip:private не тянет SRS: генератор превращает его в ip_is_private (без скачивания файла).
        var privateIpRule = cfg.route.rules.Any(r => r.outbound == Global.DirectTag && r.ip_is_private == true);
        await privateIpRule.Should().BeTrue();

        // Сами direct-правила ссылаются на эти rule_set и идут в direct, а не в proxy.
        var directRuleSets = cfg.route.rules
            .Where(r => r.outbound == Global.DirectTag && r.rule_set != null)
            .SelectMany(r => r.rule_set!)
            .ToList();
        foreach (var expected in new[]
                 {
                     "geosite-category-ru", "geosite-category-bank-ru", "geosite-category-gov-ru",
                     "geosite-yandex", "geosite-vk",
                 })
        {
            await directRuleSets.Contains(expected).Should().BeTrue();
        }
    }

    [Test]
    public async Task GenerateConfig_LibertyAuto_HasNoProxyRuleForRussianDomains()
    {
        var config = CoreConfigTestFactory.CreateConfig(ECoreType.sing_box);
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var node = CoreConfigTestFactory.CreateSocksNode(ECoreType.sing_box, "n-main", "main");
        var context = CoreConfigTestFactory.CreateContext(config, node, ECoreType.sing_box) with
        {
            RoutingItem = LibertyRoutingItem(),
        };

        var cfg = GenerateConfig(context);

        // Ни одно правило Liberty не отправляет .ru/.рф в proxy — иначе «Auto» не был бы Auto.
        var proxySuffixRules = cfg.route.rules
            .Where(r => r.outbound == Global.ProxyTag && r.domain_suffix != null)
            .SelectMany(r => r.domain_suffix!)
            .ToList();
        await proxySuffixRules.Contains("ru").Should().BeFalse();
        await proxySuffixRules.Contains("xn--p1ai").Should().BeFalse();
    }

    /// <summary>
    ///     G-12: канонический артефакт в репозитории — ровно тот файл, который встроен в сборку.
    ///     Проверяется связка «физический путь <c>Sample/custom_routing_liberty.json</c> ↔ embedded-ресурс
    ///     <c>ServiceLib.Sample.custom_routing_liberty</c>» (LogicalName), чтобы правка файла в репо
    ///     и правка production-шаблона не могли разъехаться.
    /// </summary>
    [Test]
    public async Task CanonicalTemplateFile_InRepo_IsEmbeddedVerbatim()
    {
        var repoRoot = FindRepoRoot();
        await (repoRoot is not null).Should().BeTrue()
            .Because("репозиторий ищется вверх от тестовых бинарей по packaging/sudoers.d");

        var path = Path.Combine(repoRoot!, "v2rayN", "ServiceLib", "Sample", "custom_routing_liberty.json");
        await File.Exists(path).Should().BeTrue()
            .Because($"канонический шаблон Liberty-«Auto» должен лежать в репозитории: {path}");

        var onDisk = await File.ReadAllTextAsync(path);
        var embedded = EmbedUtils.GetEmbedText(Global.LibertyRoutingFileName);
        await embedded.Should().BeEqualTo(onDisk)
            .Because("в сборку обязан попадать именно канонический файл, без расхождений");

        var rules = JsonUtils.Deserialize<List<RulesItem>>(onDisk);
        await (rules is not null).Should().BeTrue();
        await rules!.Count.Should().BeEqualTo(10);
        await rules.All(t => t.Enabled).Should().BeTrue();
    }

    /// <summary>
    ///     G-12: манифест SRS для вендоринга W08 перечисляет ровно те rule_set, которые реально
    ///     порождает генератор из production-шаблона: иначе W08 скачает не те файлы, а профиль
    ///     Liberty-«Auto» на первом запуске останется без гео-правил.
    /// </summary>
    [Test]
    public async Task SrsManifest_ListsExactlyTheRuleSetsOfTheTemplate()
    {
        var repoRoot = FindRepoRoot();
        await (repoRoot is not null).Should().BeTrue()
            .Because("репозиторий ищется вверх от тестовых бинарей по packaging/sudoers.d");

        var manifestPath = Path.Combine(repoRoot!, "packaging", "srs-manifest.json");
        await File.Exists(manifestPath).Should().BeTrue()
            .Because($"манифест SRS для W08 должен лежать в репозитории: {manifestPath}");

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
        var files = doc.RootElement.GetProperty("files").EnumerateArray().ToList();
        var declared = files
            .Select(t => t.GetProperty("tag").GetString())
            .Where(t => !t.IsNullOrEmpty())
            .Select(t => t!)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        // Каждый файл называется <tag>.srs — ровно так его ищет SingboxRulesetService в <bin>/srss.
        foreach (var file in files)
        {
            var tag = file.GetProperty("tag").GetString();
            await file.GetProperty("file").GetString().Should().BeEqualTo($"{tag}.srs");
        }

        var config = CoreConfigTestFactory.CreateConfig(ECoreType.sing_box);
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var node = CoreConfigTestFactory.CreateSocksNode(ECoreType.sing_box, "n-main", "main");
        var context = CoreConfigTestFactory.CreateContext(config, node, ECoreType.sing_box) with
        {
            RoutingItem = LibertyRoutingItem(),
        };

        var generated = (GenerateConfig(context).route.rule_set ?? [])
            .Select(t => t.tag)
            .Where(t => !t.IsNullOrEmpty())
            .Select(t => t!)
            .Distinct()
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        await generated.SequenceEqual(declared).Should().BeTrue()
            .Because($"rule_set из конфига: {string.Join(", ", generated)}; в манифесте: {string.Join(", ", declared)}");
    }

    /// <summary>Walks up from the test binaries until the repository root (with packaging/) is found.</summary>
    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "packaging", "sudoers.d", "90-v2rayn-liberty")))
            {
                return dir.FullName;
            }
        }
        return null;
    }
}
