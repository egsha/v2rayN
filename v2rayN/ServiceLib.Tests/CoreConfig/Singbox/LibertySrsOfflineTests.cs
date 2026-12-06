namespace ServiceLib.Tests.CoreConfig.Singbox;

/// <summary>
///     G-07 (W08-F): офлайн-комплект SRS. Без локальных файлов генератор ставит
///     <c>rule_set</c> как <c>remote</c> с <c>http_client = srs-download-http-client</c>
///     и <c>detour = proxy</c> — то есть на холодном старте и без сети «Auto» тянет
///     правила через туннель (дефект G-07). С вендоренным комплектом в
///     <c>&lt;данные&gt;/bin/srss/</c> генератор обязан выдать только <c>local</c>-наборы
///     и не создавать ни одного http-клиента: сеть для построения конфига не нужна.
///     <para>
///         Тест ничего не скачивает: SRS только адресуются. Файлы комплекта берутся из
///         <c>packaging/srss/</c> и сверяются с <c>packaging/srs-manifest.json</c> по sha256 —
///         то есть это ещё и проверка того, что в дистрибутив уедет именно проверенный набор.
///     </para>
///     <para>
///         Для внешней проверки (scripts/tests/srs-offline-test.sh) тест умеет:
///         <c>V2RAYN_SRS_TEST_DATA_HOME</c> — использовать заданный каталог данных вместо временного
///         (каталог не удаляется), <c>V2RAYN_SRS_CONFIG_OUT</c> — записать сгенерированный конфиг
///         в файл, чтобы прогнать его через <c>sing-box check</c>.
///     </para>
/// </summary>
public class LibertySrsOfflineTests : CoreConfigSingboxServiceTestsBase
{
    private const string DataHomeEnv = "V2RAYN_SRS_TEST_DATA_HOME";
    private const string ConfigOutEnv = "V2RAYN_SRS_CONFIG_OUT";
    private const string EmptyDataHomeEnv = "V2RAYN_SRS_EMPTY_CONFIG_OUT";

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

    private static SingboxConfig GenerateWithDataHome(string dataHome)
    {
        var config = CoreConfigTestFactory.CreateConfig(ECoreType.sing_box);
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var node = CoreConfigTestFactory.CreateSocksNode(ECoreType.sing_box, "n-main", "main");
        var context = CoreConfigTestFactory.CreateContext(config, node, ECoreType.sing_box) with
        {
            RoutingItem = LibertyRoutingItem(),
        };

        Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, null);
        Environment.SetEnvironmentVariable(DataHome.EnvVar, dataHome);
        return GenerateConfig(context);
    }

    /// <summary>
    ///     Комплект в репозитории — ровно те файлы, что объявлены в манифесте, с теми же
    ///     sha256 и в формате sing-box rule-set (магия <c>SRS</c>).
    /// </summary>
    [Test]
    public async Task VendoredSrss_MatchManifestAndFormat()
    {
        var repoRoot = FindRepoRoot();
        await (repoRoot is not null).Should().BeTrue()
            .Because("репозиторий ищется вверх от тестовых бинарей по packaging/sudoers.d");

        var manifestPath = Path.Combine(repoRoot!, "packaging", "srs-manifest.json");
        await File.Exists(manifestPath).Should().BeTrue()
            .Because($"манифест SRS должен лежать в репозитории: {manifestPath}");

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
        var files = doc.RootElement.GetProperty("files").EnumerateArray().ToList();
        await (files.Count > 0).Should().BeTrue().Because("манифест не объявляет ни одного SRS");

        foreach (var entry in files)
        {
            var file = entry.GetProperty("file").GetString();
            var expected = entry.GetProperty("sha256").GetString();
            var size = entry.GetProperty("size").GetInt64();
            await (!file.IsNullOrEmpty()).Should().BeTrue()
                .Because("в манифесте у каждого SRS должно быть имя файла");
            await (!expected.IsNullOrEmpty()).Should().BeTrue()
                .Because($"в манифесте у {file} должен быть sha256");

            var path = Path.Combine(repoRoot!, "packaging", "srss", file!);
            await File.Exists(path).Should().BeTrue()
                .Because($"файл комплекта G-07 должен быть в репозитории: packaging/srss/{file}");

            var bytes = await File.ReadAllBytesAsync(path);
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            await actual.Should().BeEqualTo(expected)
                .Because($"sha256 packaging/srss/{file} должен совпадать с манифестом");
            await ((long)bytes.Length).Should().BeEqualTo(size)
                .Because($"размер packaging/srss/{file} должен совпадать с манифестом");

            // Формат sing-box rule-set: первые три байта "SRS" (дальше — версия формата).
            await Encoding.ASCII.GetString(bytes, 0, 3).Should().BeEqualTo("SRS")
                .Because($"packaging/srss/{file} должен быть бинарным rule-set'ом sing-box");
        }
    }

    /// <summary>
    ///     С локальным комплектом генератор выдаёт только <c>local</c>-rule_set'ы и НЕ создаёт
    ///     http-клиент для догрузки: конфиг строится офлайн.
    /// </summary>
    [Test]
    [NotInParallel]
    public async Task GenerateConfig_LibertyAuto_WithVendoredSrss_IsFullyLocal()
    {
        var repoRoot = FindRepoRoot();
        await (repoRoot is not null).Should().BeTrue()
            .Because("репозиторий ищется вверх от тестовых бинарей по packaging/sudoers.d");
        var srsSource = Path.Combine(repoRoot!, "packaging", "srss");
        var manifestPath = Path.Combine(repoRoot!, "packaging", "srs-manifest.json");

        var manifestFiles = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath))
            .RootElement.GetProperty("files").EnumerateArray()
            .Select(t => t.GetProperty("file").GetString()!)
            .ToList();

        var keepHome = Environment.GetEnvironmentVariable(DataHomeEnv);
        var dataHome = keepHome.IsNullOrEmpty()
            ? Path.Combine(Path.GetTempPath(), $"v2rayn-liberty-srs-{Guid.NewGuid():N}")
            : keepHome!;
        var srsDir = Path.Combine(dataHome, "bin", "srss");
        Directory.CreateDirectory(srsDir);

        var previousHome = Environment.GetEnvironmentVariable(DataHome.EnvVar);
        var previousPin = Environment.GetEnvironmentVariable(DataHome.ResolvedEnvVar);
        try
        {
            // Комплект кладётся туда же, куда его кладёт scripts/install.sh:
            // Utils.GetBinPath("srss") = <данные>/bin/srss.
            foreach (var file in manifestFiles)
            {
                File.Copy(Path.Combine(srsSource, file), Path.Combine(srsDir, file), true);
            }

            var cfg = GenerateWithDataHome(dataHome);

            var ruleSets = cfg.route.rule_set ?? [];
            await ruleSets.Count.Should().BeEqualTo(manifestFiles.Count);
            foreach (var ruleSet in ruleSets)
            {
                await ruleSet.type.Should().BeEqualTo("local")
                    .Because($"с локальным srss набор {ruleSet.tag} обязан быть local, а не remote");
                await ruleSet.format.Should().BeEqualTo("binary");
                await (ruleSet.url is null).Should().BeTrue()
                    .Because("local-набор не имеет url: скачивать нечего");
                await ruleSet.path.Should().BeEqualTo(Path.Combine(srsDir, $"{ruleSet.tag}.srs"));
                await File.Exists(ruleSet.path!).Should().BeTrue();
            }

            var tags = ruleSets.Select(t => t.tag).OrderBy(t => t, StringComparer.Ordinal).ToList();
            var expectedTags = manifestFiles.Select(t => Path.GetFileNameWithoutExtension(t))
                .OrderBy(t => t, StringComparer.Ordinal).ToList();
            await tags.SequenceEqual(expectedTags).Should().BeTrue()
                .Because($"rule_set: {string.Join(", ", tags)}; манифест: {string.Join(", ", expectedTags)}");

            // Ключевое для G-07: ни одного http-клиента для догрузки → сеть не нужна.
            var httpClients = cfg.http_clients ?? [];
            var srsClients = httpClients.Where(t => t.tag == Global.SingboxSrsDownloadHttpClientTag).ToList();
            await srsClients.Count.Should().BeEqualTo(0)
                .Because("с локальными SRS генератор не должен создавать http-клиент srs-download-http-client");

            await WriteConfigIfAsked(cfg, ConfigOutEnv);
        }
        finally
        {
            Environment.SetEnvironmentVariable(DataHome.EnvVar, previousHome);
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, previousPin);
            if (keepHome.IsNullOrEmpty())
            {
                try
                {
                    Directory.Delete(dataHome, true);
                }
                catch
                {
                    // Временный каталог: не мешает результату теста.
                }
            }
        }
    }

    /// <summary>
    ///     Контрольный опыт: без локального комплекта тот же генератор выдаёт <c>remote</c>-наборы
    ///     с <c>http_client</c> на proxy — ровно дефект G-07. Тест фиксирует, что предыдущий тест
    ///     не «проходит сам собой»: офлайн-поведение даёт именно наличие файлов в <c>bin/srss</c>.
    /// </summary>
    [Test]
    [NotInParallel]
    public async Task GenerateConfig_LibertyAuto_WithoutVendoredSrss_FallsBackToRemote()
    {
        var dataHome = Path.Combine(Path.GetTempPath(), $"v2rayn-liberty-srs-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataHome);

        var previousHome = Environment.GetEnvironmentVariable(DataHome.EnvVar);
        var previousPin = Environment.GetEnvironmentVariable(DataHome.ResolvedEnvVar);
        try
        {
            var cfg = GenerateWithDataHome(dataHome);

            var ruleSets = cfg.route.rule_set ?? [];
            await (ruleSets.Count > 0).Should().BeTrue();
            await ruleSets.All(t => t.type == "remote").Should().BeTrue()
                .Because("без bin/srss все наборы остаются remote (дефект G-07 до вендоринга)");
            await ruleSets.All(t => t.http_client == Global.SingboxSrsDownloadHttpClientTag).Should().BeTrue();

            var client = (cfg.http_clients ?? []).FirstOrDefault(t => t.tag == Global.SingboxSrsDownloadHttpClientTag);
            await (client is not null).Should().BeTrue()
                .Because("remote-наборы требуют http-клиент для догрузки");
            await client!.detour.Should().BeEqualTo(Global.ProxyTag)
                .Because("догрузка remote-SRS идёт через proxy — то, что и делает «Auto» не-Auto");

            await WriteConfigIfAsked(cfg, EmptyDataHomeEnv);
        }
        finally
        {
            Environment.SetEnvironmentVariable(DataHome.EnvVar, previousHome);
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, previousPin);
            try
            {
                Directory.Delete(dataHome, true);
            }
            catch
            {
                // Временный каталог: не мешает результату теста.
            }
        }
    }

    private static async Task WriteConfigIfAsked(SingboxConfig cfg, string envName)
    {
        var path = Environment.GetEnvironmentVariable(envName);
        if (path.IsNullOrEmpty())
        {
            return;
        }
        var directory = Path.GetDirectoryName(path);
        if (!directory.IsNullOrEmpty())
        {
            Directory.CreateDirectory(directory);
        }
        await File.WriteAllTextAsync(path!, JsonUtils.Serialize(cfg));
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
