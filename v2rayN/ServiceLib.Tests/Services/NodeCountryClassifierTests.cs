namespace ServiceLib.Tests.Services;

/// <summary>
///     Правила признака страны для R2 (источники и приоритет — docs/reports/05-autoselect.md §4).
///     Проверяется чистая логика, без сети и БД.
/// </summary>
public class NodeCountryClassifierTests
{
    /// <summary>Собрать флаг-эмодзи из ISO-кода (без литералов эмодзи в исходниках).</summary>
    private static string Flag(string iso2)
    {
        var sb = new StringBuilder();
        foreach (var c in iso2.ToUpperInvariant())
        {
            sb.Append(char.ConvertFromUtf32(0x1F1E6 + (c - 'A')));
        }

        return sb.ToString();
    }

    [Test]
    public async Task ClassifyByGeo_CountryCodeRu_IsRussia()
    {
        var ipInfo = $"{Flag("RU")}(RU) 203.0.113.7";

        await NodeCountryClassifier.ClassifyByGeo(ipInfo).Should().BeEqualTo(ENodeCountry.Russia);
    }

    [Test]
    public async Task ClassifyByGeo_CountryNameRussianFederation_IsRussia()
    {
        await NodeCountryClassifier.ClassifyByGeo("(Russian Federation) 203.0.113.8").Should()
            .BeEqualTo(ENodeCountry.Russia);
        await NodeCountryClassifier.ClassifyByGeo("(Russia) 203.0.113.8").Should().BeEqualTo(ENodeCountry.Russia);
        await NodeCountryClassifier.ClassifyByGeo("(Россия) 203.0.113.8").Should().BeEqualTo(ENodeCountry.Russia);
    }

    [Test]
    public async Task ClassifyByGeo_Germany_IsOther()
    {
        await NodeCountryClassifier.ClassifyByGeo($"{Flag("DE")}(Germany) 203.0.113.9").Should()
            .BeEqualTo(ENodeCountry.Other);
    }

    [Test]
    [Arguments("none")]
    [Arguments("unknown")]
    [Arguments("(unknown) 203.0.113.9")]
    [Arguments("")]
    [Arguments(null)]
    public async Task ClassifyByGeo_NoReliableCountry_IsUnknown(string? ipInfo)
    {
        await NodeCountryClassifier.ClassifyByGeo(ipInfo).Should().BeEqualTo(ENodeCountry.Unknown);
    }

    [Test]
    public async Task ClassifyByGeo_IpWithoutCountry_IsUnknown()
    {
        await NodeCountryClassifier.ClassifyByGeo("203.0.113.10").Should().BeEqualTo(ENodeCountry.Unknown);
    }

    [Test]
    [Arguments("RU-1 Москва")]
    [Arguments("Russia #2")]
    [Arguments("Россия СПб")]
    [Arguments("RUS-3")]
    public async Task ClassifyByName_RussianMarkers_AreRussia(string remarks)
    {
        await NodeCountryClassifier.ClassifyByName(remarks).Should().BeEqualTo(ENodeCountry.Russia);
    }

    [Test]
    public async Task ClassifyByName_RussianFlag_IsRussia()
    {
        await NodeCountryClassifier.ClassifyByName($"{Flag("RU")} Москва").Should().BeEqualTo(ENodeCountry.Russia);
    }

    [Test]
    public async Task ClassifyByName_NonRussianFlag_IsOther()
    {
        await NodeCountryClassifier.ClassifyByName($"{Flag("DE")} Frankfurt").Should().BeEqualTo(ENodeCountry.Other);
    }

    [Test]
    [Arguments("DE-1")]
    [Arguments("Авто | Лучший сервер")]
    [Arguments("Peru-1")]
    [Arguments("node-42")]
    [Arguments("")]
    [Arguments(null)]
    public async Task ClassifyByName_AmbiguousName_IsUnknown(string? remarks)
    {
        // Двухбуквенные ISO-коды в имени намеренно не считаются признаком: ложное «не РФ» дороже пропуска.
        await NodeCountryClassifier.ClassifyByName(remarks).Should().BeEqualTo(ENodeCountry.Unknown);
    }

    [Test]
    public async Task Classify_GeoRu_NameGermany_IsRussia()
    {
        // Любое RU-свидетельство исключает узел: «исключая Россию» — жёсткое требование.
        await NodeCountryClassifier.Classify($"{Flag("DE")} Frankfurt", $"{Flag("RU")}(RU) 203.0.113.7").Should()
            .BeEqualTo(ENodeCountry.Russia);
    }

    [Test]
    public async Task Classify_GeoGermany_NameRu_IsRussia()
    {
        await NodeCountryClassifier.Classify($"{Flag("RU")} RU-1", $"{Flag("DE")}(Germany) 203.0.113.9").Should()
            .BeEqualTo(ENodeCountry.Russia);
    }

    [Test]
    public async Task Classify_GeoGermany_NameEmpty_IsOther()
    {
        await NodeCountryClassifier.Classify("Server 12", $"{Flag("DE")}(Germany) 203.0.113.9").Should()
            .BeEqualTo(ENodeCountry.Other);
    }

    [Test]
    public async Task Classify_NoGeo_NameFlagGermany_IsOther()
    {
        await NodeCountryClassifier.Classify($"{Flag("DE")} Frankfurt", "none").Should().BeEqualTo(ENodeCountry.Other);
    }

    [Test]
    public async Task ExtractCountryToken_TakesParenthesizedPart()
    {
        await NodeCountryClassifier.ExtractCountryToken($"{Flag("DE")}(Germany) 203.0.113.9").Should()
            .BeEqualTo("Germany");
        await NodeCountryClassifier.ExtractCountryToken("none").Should().BeEqualTo("none");
    }
}
