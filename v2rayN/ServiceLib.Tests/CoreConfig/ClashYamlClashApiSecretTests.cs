namespace ServiceLib.Tests.CoreConfig;

/// <summary>
///     G-13: ветка mihomo (Clash) — раньше генератор <b>удалял</b> строку <c>secret</c> из YAML,
///     то есть API mihomo оставался без пароля даже если он был в шаблоне. Теперь секрет
///     подставляется из <see cref="ClashApiEndpoint" />, как и у sing-box.
/// </summary>
public class ClashYamlClashApiSecretTests
{
    [Test]
    public async Task GenerateClientCustomConfig_WritesSecretAndLoopbackController()
    {
        var directory = Path.Combine(Path.GetTempPath(), "v2rayn-clash-yaml-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var templatePath = Path.Combine(directory, "template.yaml");
            await File.WriteAllTextAsync(templatePath,
                "mixed-port: 7890\nmode: rule\nsecret: stale-value-from-template\nproxies: []\nproxy-groups: []\nrules:\n  - MATCH,DIRECT\n");

            var config = CoreConfigTestFactory.CreateConfig(ECoreType.mihomo);
            CoreConfigTestFactory.BindAppManagerConfig(config);

            var node = new ProfileItem
            {
                IndexId = "clash-custom-1",
                Remarks = "mihomo test",
                ConfigType = EConfigType.Custom,
                CoreType = ECoreType.mihomo,
                Address = templatePath,
            };
            var outputPath = Path.Combine(directory, "config.yaml");

            var result = await new CoreConfigClashService(config, false).GenerateClientCustomConfig(node, outputPath);

            await result.Success.Should().BeTrue();
            var yaml = await File.ReadAllTextAsync(outputPath);
            await yaml.Should().Contain($"secret: {ClashApiEndpoint.Secret}");
            // Порт — динамический (localPort+5, +1 при TUN), поэтому сверяем диапазон, а не литерал.
            var controllerLine = yaml.Split('\n').First(line => line.StartsWith("external-controller:"));
            var controller = controllerLine["external-controller:".Length..].Trim();
            await controller.Should().StartWith($"{Global.Loopback}:");
            var port = int.Parse(controller[(controller.LastIndexOf(':') + 1)..]);
            var socksPort = config.Inbound!.First(i => i.Protocol == nameof(EInboundProtocol.socks)).LocalPort;
            await (port == socksPort + 5 || port == socksPort + 6).Should().BeTrue();
            // Старое значение из шаблона не должно пережить генерацию.
            await yaml.Should().NotContain("stale-value-from-template");
        }
        finally
        {
            try
            {
                Directory.Delete(directory, true);
            }
            catch
            {
                // ignored
            }
        }
    }
}
