namespace ServiceLib.Models.CoreConfigs;

public record CoreConfigContext
{
    public required ProfileItem Node { get; init; }
    public required ECoreType RunCoreType { get; init; }
    public RoutingItem? RoutingItem { get; init; }
    public DNSItem? RawDnsItem { get; init; }
    public SimpleDNSItem SimpleDnsItem { get; init; } = new();
    public Dictionary<string, ProfileItem> AllProxiesMap { get; init; } = new();
    public Config AppConfig { get; init; } = new();
    public FullConfigTemplateItem? FullConfigTemplate { get; init; } = new();

    public Dictionary<string, string> CustomOutboundContent { get; init; } = new();

    // Test ServerTestItem Map
    public Dictionary<string, string> ServerTestItemMap { get; init; } = new();

    // TUN Compatibility
    public bool IsTunEnabled { get; init; } = false;

    /// <summary>
    ///     W12-F3: TUN-конфиг, у которого выбранный узел — локальный mixed
    ///     (<c>127.0.0.1:&lt;локальный socks-порт&gt;</c>), намеренно НЕ создаёт собственный
    ///     mixed-inbound: этот порт уже слушает upstream-узел цепочки (см. GenInbounds в
    ///     CoreConfigSingboxService/CoreConfigV2rayService). Свойство — одно условие для генератора
    ///     конфига и для пред-проверки портов (<see cref="CorePortGuard" />), чтобы они не разъехались:
    ///     иначе гард отклоняет старт службы «порт занят» там, где конфиг порт не займёт.
    /// </summary>
    public bool IsUsingLocalMixedPort =>
        IsTunEnabled
        && Node.Address == Global.Loopback
        && Node.Port == AppManager.Instance.GetLocalPort(EInboundProtocol.socks);

    public HashSet<string> ProtectDomainList { get; init; } = [];
    // Typically, it is the core of the outbound chain
    public HashSet<ECoreType> ProtectCoreTypeList { get; init; } = [];

    public bool IsWindows { get; init; }
    public bool IsMacOS { get; init; }
    public bool IsLinux { get; init; }

    // Defaults to true so that a context built without this flag keeps routing IPv6 into the
    // tunnel; only a positive detection of the host having no global IPv6 address turns it off.
    public bool HasGlobalIPv6Address { get; init; } = true;

    // Generation Context
    public Dictionary<object, string> CustomOutboundMap { get; init; } = new();
}
