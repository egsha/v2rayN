namespace ServiceLib.Tests.Handler;

/// <summary>
///     R4: Liberty-«Auto» — встроенный routing-профиль и routing-дефолт (новые установки + миграция
///     существующих, без перетирания явного выбора пользователя).
///     Работает с реальной таблицей RoutingItem тестовой БД: снимок → сценарий → восстановление снимка,
///     поэтому прогон не зависит от состояния, оставшегося от прошлых запусков.
/// </summary>
[NotInParallel]
public class LibertyRoutingDefaultTests
{
    private static void EnsureConfig()
    {
        if (!ConfigState.Instance.IsInitialized)
        {
            ConfigTextHandler.Init();
        }

        // InitBuiltinRouting обращается к CurrentConfig.RoutingBasicItem — на «сыром» Config он null.
        ConfigTextHandler.Config.RoutingBasicItem ??= new RoutingBasicItem
        {
            DomainStrategy = Global.DomainStrategies.First(),
        };
        ConfigTextHandler.Config.RoutingBasicItem.RoutingIndexId = string.Empty;
    }

    private static async Task<List<RoutingItem>> SnapshotAsync()
    {
        SQLiteHelper.Instance.CreateTable<RoutingItem>();
        return await SQLiteHelper.Instance.TableAsync<RoutingItem>().ToListAsync();
    }

    private static async Task RestoreAsync(List<RoutingItem> original)
    {
        await SQLiteHelper.Instance.ExecuteAsync("delete from RoutingItem");
        if (original.Count > 0)
        {
            await SQLiteHelper.Instance.InsertAllAsync(original);
        }
    }

    private static async Task ClearAsync()
    {
        await SQLiteHelper.Instance.ExecuteAsync("delete from RoutingItem");
    }

    private static async Task<List<RoutingItem>> AllRoutingAsync()
    {
        return await SQLiteHelper.Instance.TableAsync<RoutingItem>().ToListAsync();
    }

    private static async Task<RoutingItem> InsertAsync(string remarks, bool isActive)
    {
        var item = new RoutingItem
        {
            Id = Utils.GetGuid(false),
            Remarks = remarks,
            Url = string.Empty,
            RuleSet = "[]",
            RuleNum = 0,
            Enabled = true,
            Sort = 900,
            IsActive = isActive,
        };
        await SQLiteHelper.Instance.ReplaceAsync(item);
        return item;
    }

    [Test]
    public async Task LibertyTemplate_HasDocumentedRules()
    {
        var text = EmbedUtils.GetEmbedText(Global.LibertyRoutingFileName);
        await text.IsNullOrEmpty().Should().BeFalse();

        var rules = JsonUtils.Deserialize<List<RulesItem>>(text);
        await (rules is not null).Should().BeTrue();
        await rules!.Count.Should().BeEqualTo(10);
        await rules.All(t => t.Enabled).Should().BeTrue();

        var block = rules.Single(t => t.OutboundTag == Global.BlockTag);
        await block.Port.Should().BeEqualTo("443");
        await block.Network.Should().BeEqualTo("udp");

        var directDomains = rules
            .Where(t => t.OutboundTag == Global.DirectTag)
            .SelectMany(t => t.Domain ?? [])
            .ToList();
        foreach (var expected in new[]
                 {
                     "domain:ru", "domain:xn--p1ai", "geosite:category-ru", "geosite:category-bank-ru",
                     "geosite:category-gov-ru", "geosite:yandex", "geosite:vk",
                 })
        {
            await directDomains.Contains(expected).Should().BeTrue();
        }
    }

    [Test]
    public async Task InitBuiltinRouting_CleanInstall_MakesLibertyDefault()
    {
        var original = await SnapshotAsync();
        try
        {
            EnsureConfig();
            await ClearAsync();

            await ConfigDbHandler.InitBuiltinRouting();

            var items = await AllRoutingAsync();
            var liberty = items.SingleOrDefault(t => t.Remarks == Global.LibertyRoutingRemarks);
            await (liberty is not null).Should().BeTrue();
            await (liberty!.RuleNum > 0).Should().BeTrue();
            await liberty.IsActive.Should().BeTrue();
            await items.Count(t => t.IsActive).Should().BeEqualTo(1);
            // встроенные профили апстрима остаются на месте (Liberty не заменяет, а дополняет)
            await items.Any(t => t.Remarks == Global.BuiltinWhitelistRemarks).Should().BeTrue();
        }
        finally
        {
            await RestoreAsync(original);
        }
    }

    [Test]
    public async Task InitBuiltinRouting_RepeatedCalls_KeepSingleLibertyProfile()
    {
        var original = await SnapshotAsync();
        try
        {
            EnsureConfig();
            await ClearAsync();

            await ConfigDbHandler.InitBuiltinRouting();
            await ConfigDbHandler.InitBuiltinRouting();
            await ConfigDbHandler.InitBuiltinRouting();

            var items = await AllRoutingAsync();
            await items.Count(t => t.Remarks == Global.LibertyRoutingRemarks).Should().BeEqualTo(1);
            await items.Single(t => t.IsActive).Remarks.Should().BeEqualTo(Global.LibertyRoutingRemarks);
        }
        finally
        {
            await RestoreAsync(original);
        }
    }

    [Test]
    public async Task InitBuiltinRouting_UpgradeWithWhitelistActive_MigratesDefaultToLiberty()
    {
        var original = await SnapshotAsync();
        try
        {
            EnsureConfig();
            await ClearAsync();
            var whitelist = await InsertAsync(Global.BuiltinWhitelistRemarks, true);
            await InsertAsync("V4-全局(Global)", false);

            await ConfigDbHandler.InitBuiltinRouting();

            var items = await AllRoutingAsync();
            var liberty = items.Single(t => t.Remarks == Global.LibertyRoutingRemarks);
            await liberty.IsActive.Should().BeTrue();
            // whitelist был дефолтом апстрима, а не выбором пользователя — он уступает Liberty
            await items.Single(t => t.Id == whitelist.Id).IsActive.Should().BeFalse();
        }
        finally
        {
            await RestoreAsync(original);
        }
    }

    [Test]
    public async Task InitBuiltinRouting_UserChosenRouting_IsNotOverridden()
    {
        var original = await SnapshotAsync();
        try
        {
            EnsureConfig();
            await ClearAsync();
            var userChoice = await InsertAsync("Мой routing", true);

            await ConfigDbHandler.InitBuiltinRouting();

            var items = await AllRoutingAsync();
            await items.Single(t => t.Id == userChoice.Id).IsActive.Should().BeTrue();
            await items.Single(t => t.Remarks == Global.LibertyRoutingRemarks).IsActive.Should().BeFalse();
        }
        finally
        {
            await RestoreAsync(original);
        }
    }

    [Test]
    public async Task EnsureLibertyIsDefault_Idempotent_AndKeepsUserChoice()
    {
        var original = await SnapshotAsync();
        try
        {
            EnsureConfig();
            await ClearAsync();
            var userChoice = await InsertAsync("Мой routing", true);

            await (await ConfigDbHandler.EnsureLibertyIsDefaultAsync()).Should().BeEqualTo(-1);
            await (await ConfigDbHandler.EnsureLibertyIsDefaultAsync()).Should().BeEqualTo(-1);
            await (await ConfigDbHandler.EnsureLibertyIsDefaultAsync()).Should().BeEqualTo(-1);

            var items = await AllRoutingAsync();
            await items.Single(t => t.Id == userChoice.Id).IsActive.Should().BeTrue();
            await items.Count(t => t.Remarks == Global.LibertyRoutingRemarks).Should().BeEqualTo(1);
        }
        finally
        {
            await RestoreAsync(original);
        }
    }

    [Test]
    public async Task EnsureLibertyIsDefault_NoActiveRouting_BecomesDefaultWithoutFlapping()
    {
        var original = await SnapshotAsync();
        try
        {
            EnsureConfig();
            await ClearAsync();
            await InsertAsync("V4-全局(Global)", false);

            await (await ConfigDbHandler.EnsureLibertyIsDefaultAsync()).Should().BeEqualTo(0);
            await (await ConfigDbHandler.EnsureLibertyIsDefaultAsync()).Should().BeEqualTo(0);

            var items = await AllRoutingAsync();
            await items.Single(t => t.IsActive).Remarks.Should().BeEqualTo(Global.LibertyRoutingRemarks);
        }
        finally
        {
            await RestoreAsync(original);
        }
    }

    [Test]
    public async Task LibertyProfile_IsCreatedOnlyOnce_WhenTemplateIsAlreadyRegistered()
    {
        var original = await SnapshotAsync();
        try
        {
            EnsureConfig();
            await ClearAsync();

            var first = await ConfigDbHandler.EnsureLibertyRoutingAsync();
            var second = await ConfigDbHandler.EnsureLibertyRoutingAsync();

            await (first is not null).Should().BeTrue();
            await (second is not null).Should().BeTrue();
            await second!.Id.Should().BeEqualTo(first!.Id);
            await (await AllRoutingAsync()).Count.Should().BeEqualTo(1);
        }
        finally
        {
            await RestoreAsync(original);
        }
    }
}
