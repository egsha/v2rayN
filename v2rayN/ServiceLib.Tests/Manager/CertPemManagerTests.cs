using System.Security.Cryptography.X509Certificates;

namespace ServiceLib.Tests.Manager;

/// <summary>
///     W12-F2: <see cref="CertPemManager" /> must survive an uninitialised state. Every outbound
///     HTTP handler asks it for a chain policy (<c>HttpClientHelper.CreateSocketsHttpHandler</c>),
///     and the dist-31 incident ended with <see cref="NullReferenceException" /> here for every
///     subscription update once <c>Init</c> had been skipped. A null/unknown provider means
///     "system" trust — no custom chain policy, no exception.
/// </summary>
public class CertPemManagerTests
{
    [Test]
    public async Task BuildCertificateChainPolicy_BeforeInit_BehavesAsSystemAndDoesNotThrow()
    {
        var manager = new CertPemManager();

        var policy = manager.BuildCertificateChainPolicy();

        await policy.Should().BeNull();
    }

    [Test]
    public async Task BuildCertificateChainPolicy_ConfigWithoutGuiItem_BehavesAsSystem()
    {
        var manager = new CertPemManager();
        await manager.Init(new Config());

        var policy = manager.BuildCertificateChainPolicy();

        await policy.Should().BeNull();
    }

    [Test]
    public async Task BuildCertificateChainPolicy_SystemProvider_ReturnsNull()
    {
        var manager = new CertPemManager();
        await manager.Init(ConfigWithProvider("system"));

        await manager.BuildCertificateChainPolicy().Should().BeNull();
    }

    [Test]
    public async Task BuildCertificateChainPolicy_ChromeProvider_ReturnsCustomTrustPolicy()
    {
        var manager = new CertPemManager();
        await manager.Init(ConfigWithProvider(Global.ChromeRootProvider));

        var policy = manager.BuildCertificateChainPolicy();

        await policy.Should().NotBeNull();
        await policy!.TrustMode.Should().BeEqualTo(X509ChainTrustMode.CustomRootTrust);
        await (policy.CustomTrustStore.Count > 0).Should().BeTrue();
    }

    [Test]
    public async Task BuildCertificateChainPolicy_MozillaProvider_ReturnsCustomTrustPolicy()
    {
        var manager = new CertPemManager();
        await manager.Init(ConfigWithProvider(Global.MozillaRootProvider));

        var policy = manager.BuildCertificateChainPolicy();

        await policy.Should().NotBeNull();
        await (policy!.CustomTrustStore.Count > 0).Should().BeTrue();
    }

    [Test]
    public async Task Init_IsIdempotent_TheFirstProviderWins()
    {
        var manager = new CertPemManager();
        await manager.Init(ConfigWithProvider("system"));
        await manager.Init(ConfigWithProvider(Global.ChromeRootProvider));

        // The second Init is a no-op: the manager keeps the first configuration.
        await manager.BuildCertificateChainPolicy().Should().BeNull();
    }

    [Test]
    [NotInParallel]
    public async Task HttpClientHandler_Direct_IsCreatedWithoutInitialisedManager()
    {
        // The dist-31 stack: HttpClientHelper.CreateSocketsHttpHandler → BuildCertificateChainPolicy
        // → NullReferenceException (_config == null). Building a direct handler must not throw even
        // when nothing has initialised the manager (the process-wide singleton may already be
        // initialised by another test — both states must be safe).
        using var handler = HttpClientHelper.CreateSocketsHttpHandler(false);

        await handler.Should().NotBeNull();
        _ = CertPemManager.Instance.BuildCertificateChainPolicy();
    }

    private static Config ConfigWithProvider(string provider)
        => new() { GuiItem = new GUIItem { RootCertProvider = provider } };
}
