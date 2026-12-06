namespace ServiceLib.Tests.Manager;

/// <summary>
///     G-13: адрес и секрет Clash API — не константы в коде, а публикуемый дескриптор
///     <c>clash-api.json</c> (0600, вне git). Здесь проверяется контракт дескриптора и жизненный
///     цикл секрета: генерация, переиспользование между стартами, ротация при утечке (режим/битый файл).
/// </summary>
[NotInParallel]
public class ClashApiEndpointTests
{
    /// <summary>Временный каталог состояния: переопределяем <c>V2RAYN_LIBERTY_STATE_DIR</c> и возвращаем как было.</summary>
    private sealed class StateScope : IDisposable
    {
        private readonly string? _previous;

        public StateScope()
        {
            StateDir = Path.Combine(Path.GetTempPath(), "v2rayn-clash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(StateDir);
            _previous = Environment.GetEnvironmentVariable(LibertyState.DirectoryEnvVar);
            Environment.SetEnvironmentVariable(LibertyState.DirectoryEnvVar, StateDir);
            ClashApiEndpoint.ResetForTests();
        }

        public string StateDir { get; }

        public string DescriptorPath => Path.Combine(StateDir, ClashApiEndpoint.DescriptorFileName);

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(LibertyState.DirectoryEnvVar, _previous);
            ClashApiEndpoint.ResetForTests();
            try
            {
                Directory.Delete(StateDir, true);
            }
            catch
            {
                // ignored
            }
        }
    }

    private static string KnownSecret()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Test]
    public async Task Refresh_WritesDescriptorWithContractFieldsAndMode600()
    {
        using var scope = new StateScope();

        await ClashApiEndpoint.Refresh().Should().BeTrue();

        await File.Exists(scope.DescriptorPath).Should().BeTrue();
        var mode = File.GetUnixFileMode(scope.DescriptorPath);
        await mode.Should().BeEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var descriptor = JsonNode.Parse(await File.ReadAllTextAsync(scope.DescriptorPath))!.AsObject();
        await descriptor["schema"]!.GetValue<string>().Should().BeEqualTo("v2rayn-liberty/clash-api/1");
        await descriptor["host"]!.GetValue<string>().Should().BeEqualTo(Global.Loopback);
        await descriptor["port"]!.GetValue<int>().Should().BeEqualTo(ClashApiEndpoint.Port);
        await descriptor["port"]!.GetValue<int>().Should().BeGreaterThan(0);
        await descriptor["pid"]!.GetValue<int>().Should().BeEqualTo(Environment.ProcessId);
        // 32 байта CSPRNG в base64url без padding — 43 символа.
        await descriptor["secret"]!.GetValue<string>().Length.Should().BeEqualTo(43);
        await descriptor["secret"]!.GetValue<string>().Should().BeEqualTo(ClashApiEndpoint.Secret);
        // started_at — валидный timestamp: по нему клиент отличает «тот же запуск» от «старый файл».
        var startedAt = descriptor["started_at"]!.GetValue<string>();
        await DateTimeOffset.TryParse(startedAt, out _).Should().BeTrue();
        await descriptor["source"]!.GetValue<string>().Should().BeEqualTo("AppManager.StatePort2");
    }

    [Test]
    public async Task Secret_IsReusedFromExistingDescriptor_SoRunningCoreKeepsWorking()
    {
        using var scope = new StateScope();
        var previous = KnownSecret();
        await File.WriteAllTextAsync(scope.DescriptorPath, new JsonObject
        {
            ["schema"] = ClashApiEndpoint.SchemaName,
            ["host"] = Global.Loopback,
            ["port"] = 12345,
            ["secret"] = previous,
            ["pid"] = 1,
            ["started_at"] = "2026-12-01T00:00:00Z",
        }.ToJsonString());
        File.SetUnixFileMode(scope.DescriptorPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        // Новый «процесс» (сброшенный кэш) обязан взять секрет из дескриптора: иначе ядро,
        // запущенное со старым конфигом, отвечало бы 401 до ближайшего рестарта.
        await ClashApiEndpoint.Secret.Should().BeEqualTo(previous);
    }

    [Test]
    public async Task Secret_IsRotatedWhenDescriptorIsReadableByOthers()
    {
        using var scope = new StateScope();
        var leaked = KnownSecret();
        await File.WriteAllTextAsync(scope.DescriptorPath, new JsonObject
        {
            ["schema"] = ClashApiEndpoint.SchemaName,
            ["host"] = Global.Loopback,
            ["port"] = 12345,
            ["secret"] = leaked,
            ["pid"] = 1,
        }.ToJsonString());
        File.SetUnixFileMode(scope.DescriptorPath, UnixFileMode.UserRead | UnixFileMode.UserWrite
                                                   | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var rotated = ClashApiEndpoint.Secret;
        await rotated.Should().NotBeEqualTo(leaked);
        await rotated.Length.Should().BeEqualTo(43);

        // Перезапись возвращает 0600 и публикует новый секрет.
        await ClashApiEndpoint.Refresh().Should().BeTrue();
        var mode = File.GetUnixFileMode(scope.DescriptorPath);
        await mode.Should().BeEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var rewritten = await File.ReadAllTextAsync(scope.DescriptorPath);
        await rewritten.Should().Contain(rotated);
    }

    [Test]
    public async Task Secret_IsRotatedWhenDescriptorIsCorrupt()
    {
        using var scope = new StateScope();
        await File.WriteAllTextAsync(scope.DescriptorPath, "{not json");
        File.SetUnixFileMode(scope.DescriptorPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var secret = ClashApiEndpoint.Secret;
        await secret.Length.Should().BeEqualTo(43);

        await ClashApiEndpoint.Refresh().Should().BeTrue();
        var descriptor = JsonNode.Parse(await File.ReadAllTextAsync(scope.DescriptorPath))!.AsObject();
        await descriptor["secret"]!.GetValue<string>().Should().BeEqualTo(secret);
    }

    [Test]
    public async Task Refresh_DoesNotRewriteUnchangedDescriptor()
    {
        using var scope = new StateScope();
        await ClashApiEndpoint.Refresh().Should().BeTrue();
        var first = await File.ReadAllTextAsync(scope.DescriptorPath);
        var firstWrite = File.GetLastWriteTimeUtc(scope.DescriptorPath);

        await Task.Delay(30);
        await ClashApiEndpoint.Refresh().Should().BeTrue();

        var second = await File.ReadAllTextAsync(scope.DescriptorPath);
        await second.Should().BeEqualTo(first);
        await File.GetLastWriteTimeUtc(scope.DescriptorPath).Should().BeEqualTo(firstWrite);
    }

    [Test]
    public async Task Descriptor_LivesOutsideTheRepositoryAndIsNotTracked()
    {
        using var scope = new StateScope();
        await ClashApiEndpoint.Refresh().Should().BeTrue();

        var repoRoot = FindRepoRoot();
        var descriptor = Path.GetFullPath(scope.DescriptorPath);
        await descriptor.StartsWith(repoRoot, StringComparison.Ordinal).Should().BeFalse();
        // Каталог состояния — это не рабочее дерево git: файл с секретом не может попасть в коммит.
        await descriptor.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}")
            .Should().BeFalse();
    }

    [Test]
    public async Task Refresh_RewritesDescriptorWhenPortChanged()
    {
        using var scope = new StateScope();
        var secret = ClashApiEndpoint.Secret;
        // Файл от прошлого запуска: тот же секрет, но порт уже другой (TUN +1 / сменили localPort).
        await File.WriteAllTextAsync(scope.DescriptorPath, new JsonObject
        {
            ["schema"] = ClashApiEndpoint.SchemaName,
            ["host"] = Global.Loopback,
            ["port"] = 1,
            ["secret"] = secret,
            ["pid"] = Environment.ProcessId,
        }.ToJsonString());
        File.SetUnixFileMode(scope.DescriptorPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        await ClashApiEndpoint.Refresh().Should().BeTrue();

        await ClashApiEndpoint.Port.Should().BeGreaterThan(1);
        var descriptor = JsonNode.Parse(await File.ReadAllTextAsync(scope.DescriptorPath))!.AsObject();
        await descriptor["port"]!.GetValue<int>().Should().BeEqualTo(ClashApiEndpoint.Port);
        await descriptor["secret"]!.GetValue<string>().Should().BeEqualTo(secret);
    }

    [Test]
    public async Task CreateRequest_UsesLoopbackAddressAndBearerSecret()
    {
        using var scope = new StateScope();
        _ = ClashApiEndpoint.Secret;

        using var request = ClashApiEndpoint.CreateRequest(HttpMethod.Get, "/proxies");
        await request.RequestUri!.ToString()
            .Should().BeEqualTo($"{Global.HttpProtocol}{Global.Loopback}:{ClashApiEndpoint.Port}/proxies");
        await request.Headers.Authorization!.Scheme.Should().BeEqualTo("Bearer");
        await request.Headers.Authorization.Parameter.Should().BeEqualTo(ClashApiEndpoint.Secret);
    }

    /// <summary>Корень клона ищем по маркеру пакетной раскладки (как в <c>DataHomeTests</c>).</summary>
    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "packaging", "sudoers.d", "90-v2rayn-liberty")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new InvalidOperationException("repo root not found");
    }
}
