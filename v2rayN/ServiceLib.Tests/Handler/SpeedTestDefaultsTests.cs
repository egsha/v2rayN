namespace ServiceLib.Tests.Handler;

/// <summary>
///     R2: без гео-эндпоинта страна узла не определяется (ConnectionHandler.GetIPInfo на пустом URL
///     сразу возвращает null), поэтому Liberty подставляет дефолтный адрес из Global.IPAPIUrls.
/// </summary>
public class SpeedTestDefaultsTests
{
    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    public async Task ResolveIpApiUrl_NotConfigured_FallsBackToFirstEndpoint(string? current)
    {
        var expected = Global.IPAPIUrls.First(t => t.IsNotEmpty());

        await ConfigTextHandler.ResolveIpApiUrl(current).Should().BeEqualTo(expected);
    }

    [Test]
    public async Task ResolveIpApiUrl_ExplicitValue_IsKept()
    {
        await ConfigTextHandler.ResolveIpApiUrl("https://example.test/geoip").Should()
            .BeEqualTo("https://example.test/geoip");
    }
}
