namespace ServiceLib.Tests.Manager;

/// <summary>
///     R1 (D4) privilege backend: launch-mode decision, argv, is-active parsing and the
///     packaging contract. No root, no systemd, no network — everything here is pure or
///     reads files from the repository tree.
/// </summary>
public class CoreServiceSpecTests
{
    [Test]
    public async Task ParseIsActive_MapsSystemctlOutput()
    {
        var cases = new (string? Output, int ExitCode, ECoreServiceState Expected)[]
        {
            ("active", 0, ECoreServiceState.Active),
            ("active\n", 0, ECoreServiceState.Active),
            ("activating", 0, ECoreServiceState.Activating),
            ("reloading", 0, ECoreServiceState.Activating),
            ("deactivating", 0, ECoreServiceState.Deactivating),
            ("inactive", 3, ECoreServiceState.Inactive),
            ("failed", 3, ECoreServiceState.Failed),
            ("unknown", 4, ECoreServiceState.Unknown),
            ("not-found", 4, ECoreServiceState.Unknown),
            ("", 0, ECoreServiceState.Active),
            ("", 3, ECoreServiceState.Inactive),
            ("", 4, ECoreServiceState.Unknown),
            (null, 0, ECoreServiceState.Active),
        };

        foreach (var (output, exitCode, expected) in cases)
        {
            await CoreServiceSpec.ParseIsActive(output, exitCode).Should().BeEqualTo(expected);
        }
    }

    [Test]
    public async Task SystemctlArguments_MatchTheSudoersContract()
    {
        var direct = CoreServiceSpec.BuildSystemctlArgs("start");
        await direct.Should().HaveCount(2);
        await direct[0].Should().BeEqualTo("start");
        await direct[1].Should().BeEqualTo("v2rayn-core.service");

        var sudo = CoreServiceSpec.BuildSudoSystemctlArgs("restart");
        await sudo.Should().HaveCount(4);
        await sudo[0].Should().BeEqualTo("-n");
        await sudo[1].Should().BeEqualTo("/usr/bin/systemctl");
        await sudo[2].Should().BeEqualTo("restart");
        await sudo[3].Should().BeEqualTo("v2rayn-core.service");

        // No interactive escalation may ever be built: only `sudo -n` on the exact path.
        await sudo.Contains("-S").Should().BeFalse();
        await sudo.Contains("--stdin").Should().BeFalse();
        await CoreServiceSpec.BuildSudoersCommand("stop")
            .Should().BeEqualTo("/usr/bin/systemctl stop v2rayn-core.service");
    }

    [Test]
    public async Task EvaluateTunLaunch_NonTunLaunch_IsAlwaysDirect()
    {
        var installed = CoreServiceSpec.EvaluateTunLaunch(false, true, false, ECoreType.sing_box, true);
        await installed.Mode.Should().BeEqualTo(ECoreLaunchMode.Direct);
        await installed.IsRejected.Should().BeFalse();

        var missing = CoreServiceSpec.EvaluateTunLaunch(false, true, false, ECoreType.sing_box, false);
        await missing.Mode.Should().BeEqualTo(ECoreLaunchMode.Direct);
        await missing.IsRejected.Should().BeFalse();
    }

    [Test]
    public async Task EvaluateTunLaunch_SingBoxWithInstalledService_UsesTheUnit()
    {
        var decision = CoreServiceSpec.EvaluateTunLaunch(true, true, false, ECoreType.sing_box, true);
        await decision.Mode.Should().BeEqualTo(ECoreLaunchMode.Service);
        await decision.Problem.Should().BeEqualTo(ETunBackendProblem.None);
        await decision.IsRejected.Should().BeFalse();
    }

    [Test]
    public async Task EvaluateTunLaunch_SingBoxWithoutService_IsRejectedWithHint()
    {
        var decision = CoreServiceSpec.EvaluateTunLaunch(true, true, false, ECoreType.sing_box, false);
        await decision.Mode.Should().BeEqualTo(ECoreLaunchMode.Direct);
        await decision.Problem.Should().BeEqualTo(ETunBackendProblem.ServiceNotInstalled);
        await decision.IsRejected.Should().BeTrue();
    }

    [Test]
    [Arguments(ECoreType.Xray)]
    [Arguments(ECoreType.mihomo)]
    [Arguments(ECoreType.v2fly)]
    public async Task EvaluateTunLaunch_NonSingBoxCore_IsRejected(ECoreType coreType)
    {
        var decision = CoreServiceSpec.EvaluateTunLaunch(true, true, false, coreType, true);
        await decision.Mode.Should().BeEqualTo(ECoreLaunchMode.Direct);
        await decision.Problem.Should().BeEqualTo(ETunBackendProblem.UnsupportedCoreType);
        await decision.IsRejected.Should().BeTrue();
    }

    [Test]
    public async Task EvaluateTunLaunch_NullCore_IsRejected()
    {
        var decision = CoreServiceSpec.EvaluateTunLaunch(true, true, false, null, true);
        await decision.Problem.Should().BeEqualTo(ETunBackendProblem.UnsupportedCoreType);
    }

    [Test]
    public async Task EvaluateTunLaunch_PreServiceTun_IsRejected()
    {
        // Xray + legacy protect: TUN is carried by a separate pre-socks sing-box process,
        // which the single-process unit cannot own.
        var decision = CoreServiceSpec.EvaluateTunLaunch(true, true, true, ECoreType.sing_box, true);
        await decision.Mode.Should().BeEqualTo(ECoreLaunchMode.Direct);
        await decision.Problem.Should().BeEqualTo(ETunBackendProblem.PreServiceNotSupported);
        await decision.IsRejected.Should().BeTrue();
    }

    [Test]
    public async Task EvaluateTunLaunch_NonLinuxTun_IsRejectedAsUnsupportedPlatform()
    {
        var decision = CoreServiceSpec.EvaluateTunLaunch(true, false, false, ECoreType.sing_box, true);
        await decision.Mode.Should().BeEqualTo(ECoreLaunchMode.Direct);
        await decision.Problem.Should().BeEqualTo(ETunBackendProblem.UnsupportedPlatform);
    }

    [Test]
    public async Task IsUnitInstalled_UsesInjectedProbe()
    {
        var candidates = CoreServiceSpec.UnitFilePaths;

        await CoreServiceSpec
            .IsUnitInstalled(candidates, path => path == "/etc/systemd/system/v2rayn-core.service")
            .Should().BeTrue();

        await CoreServiceSpec
            .IsUnitInstalled(candidates, path => path == "/usr/lib/systemd/system/v2rayn-core.service")
            .Should().BeTrue();

        await CoreServiceSpec.IsUnitInstalled(candidates, _ => false).Should().BeFalse();
    }

    [Test]
    public async Task ParseUnitConfigPath_ReturnsTheLiteralAbsolutePath()
    {
        var execStart = "ExecStart=" + CoreServiceSpec.UnitExecStart;

        // W12-F: the unit carries an absolute path — no specifier to expand.
        await CoreServiceSpec.ParseUnitConfigPath(execStart)
            .Should().BeEqualTo("/home/egsha/.local/share/v2rayN-Liberty/binConfigs/config.json");

        await CoreServiceSpec.ParseUnitConfigPath(null).Should().BeNull();
        await CoreServiceSpec.ParseUnitConfigPath("").Should().BeNull();
        await CoreServiceSpec.ParseUnitConfigPath("ExecStart=/usr/bin/foo run").Should().BeNull();
        await CoreServiceSpec.ParseUnitConfigPath("ExecStart=/usr/bin/foo run -c").Should().BeNull();
    }

    [Test]
    public async Task ParseUnitConfigPath_DoesNotExpandTheHomeSpecifier()
    {
        // W12-F: `%h` in a SYSTEM unit is the home of the manager (root), not of User=egsha
        // (systemd.unit(5), systemd#12389). The installed unit resolved to /root/... and died
        // with 226/NAMESPACE before sing-box started. Parsing must therefore stay literal —
        // expanding %h with the app user's home made the app report "consistent" for a unit
        // systemd can never start — and the app must be able to see the specifier.
        const string staleUnitLine =
            "ExecStart=/opt/v2rayn-liberty/bin/sing_box/sing-box run -c %h/.local/share/v2rayN-Liberty/binConfigs/config.json --disable-color";

        await CoreServiceSpec.ParseUnitConfigPath(staleUnitLine)
            .Should().BeEqualTo("%h/.local/share/v2rayN-Liberty/binConfigs/config.json");

        await CoreServiceSpec.ContainsSystemdSpecifier("%h/.local/share/v2rayN-Liberty/binConfigs/config.json")
            .Should().BeTrue();
        await CoreServiceSpec.ContainsSystemdSpecifier("%u/.local/share/v2rayN-Liberty")
            .Should().BeTrue();
        await CoreServiceSpec.ContainsSystemdSpecifier(CoreServiceSpec.UnitConfigPath).Should().BeFalse();
        await CoreServiceSpec.ContainsSystemdSpecifier(null).Should().BeFalse();
    }

    [Test]
    public async Task UnitDataDirectory_MatchesTheServiceLibDataDirectory()
    {
        // D5/G-04: the unit must read the config file the application writes, otherwise every TUN
        // launch is rejected with -2 (IsUnitConfigPathConsistent). The comparison goes through the
        // real resolver of the data directory, not through the constant itself.
        var unitConfigPath = CoreServiceSpec.ParseUnitConfigPath("ExecStart=" + CoreServiceSpec.UnitExecStart);

        var expected = Path.Combine(
            DataHome.ResolveLocalAppData(Path.Combine(CoreServiceSpec.UnitHomeDirectory, ".local", "share"), true),
            "binConfigs",
            CoreServiceSpec.CoreConfigFileName);

        await unitConfigPath.Should().BeEqualTo(expected);
        await CoreServiceSpec.UnitWorkingDirectory
            .Should().BeEqualTo(Path.GetDirectoryName(expected)!.Replace('\\', '/'));

        // The Linux default of the code and the unit's directory name are the same string.
        await CoreServiceSpec.UnitDataDirectory
            .Should().BeEqualTo("/home/" + CoreServiceSpec.UnitUser + "/.local/share/" + DataHome.LinuxDirectoryName);
    }

    [Test]
    public async Task Packaging_SudoersFile_HasExactlyThreeExactCommands()
    {
        var repoRoot = FindRepoRoot();
        await (repoRoot is not null).Should().BeTrue();

        var path = Path.Combine(repoRoot!, "packaging", "sudoers.d", "90-v2rayn-liberty");
        var rules = (await File.ReadAllLinesAsync(path))
            .Select(line => line.Trim())
            .Where(line => line.IsNotEmpty() && !line.StartsWith('#'))
            .ToArray();

        await rules.Should().HaveCount(3);

        var expected = CoreServiceSpec.PrivilegedVerbs
            .Select(verb => $"egsha ALL=(root) NOPASSWD: {CoreServiceSpec.BuildSudoersCommand(verb)}")
            .ToArray();

        foreach (var rule in rules)
        {
            // The G-05 trap: `start|stop|restart` parses, but never matches a real invocation.
            await rule.Contains('|').Should().BeFalse();
            await rule.Contains("is-active").Should().BeFalse();
            await rule.Contains("status").Should().BeFalse();
            await expected.Contains(rule).Should().BeTrue();
        }
    }

    [Test]
    public async Task Packaging_UnitFile_MatchesTheCodeContract()
    {
        var repoRoot = FindRepoRoot();
        await (repoRoot is not null).Should().BeTrue();

        var path = Path.Combine(repoRoot!, "packaging", "v2rayn-core.service");
        var lines = (await File.ReadAllLinesAsync(path)).Select(line => line.Trim()).ToArray();

        await lines.Contains($"ExecStart={CoreServiceSpec.UnitExecStart}").Should().BeTrue();
        // A-07 (аудит W09): ведущий «-» — префикс systemd «отсутствие каталога не fatal»,
        // к самому пути он не относится. binConfigs создаёт приложение при первой записи.
        await lines.Contains($"WorkingDirectory=-{CoreServiceSpec.UnitWorkingDirectory}").Should().BeTrue();
        // A-07-стиль префикса «-» и для ReadWritePaths (systemd.exec): пока каталога данных
        // нет, путь игнорируется, а не даёт 226/NAMESPACE на mount namespacing.
        await lines.Contains($"ReadWritePaths=-{CoreServiceSpec.UnitDataDirectory}").Should().BeTrue();
        await lines.Contains("User=egsha").Should().BeTrue();
        await lines.Contains("Group=egsha").Should().BeTrue();
        await lines.Contains("Type=simple").Should().BeTrue();
        await lines.Contains("AmbientCapabilities=CAP_NET_ADMIN CAP_NET_RAW").Should().BeTrue();
        await lines.Contains("CapabilityBoundingSet=CAP_NET_ADMIN CAP_NET_RAW").Should().BeTrue();

        // W12-F: ни одного systemd-спецификатора в директивах. В system-юните `%h`/`%u`
        // разворачиваются в home/имя МЕНЕДЖЕРА (root), а не User=egsha (systemd.unit(5);
        // systemd#12389) — установленный unit получал /root/..., падал 226/NAMESPACE до
        // запуска sing-box. Комментарии (объясняющие дефект) не считаются.
        var directives = lines.Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        await directives.Any(line => line.Contains("%h", StringComparison.Ordinal)).Should().BeFalse();
        await directives.Any(line => line.Contains("%u", StringComparison.Ordinal)).Should().BeFalse();

        // The single-process model (G-06): no second ExecStart / pre-service hook.
        await lines.Count(line => line.StartsWith("ExecStart=")).Should().BeEqualTo(1);
    }

    [Test]
    public async Task Sources_DoNotContainInteractiveSudoOrPkexec()
    {
        var repoRoot = FindRepoRoot();
        await (repoRoot is not null).Should().BeTrue();

        // Only the production projects that own the Linux TUN launch path are in scope.
        var project = Path.Combine(repoRoot!, "v2rayN");
        var roots = new[]
        {
            Path.Combine(project, "ServiceLib"),
            Path.Combine(project, "v2rayN.Desktop"),
        };
        var pinned = string.Concat(Path.DirectorySeparatorChar, "obj", Path.DirectorySeparatorChar);
        var bin = string.Concat(Path.DirectorySeparatorChar, "bin", Path.DirectorySeparatorChar);

        // Build the needles at runtime so this test does not match its own source text.
        string[] needles = ["sudo" + " -S", "pk" + "exec", "LinuxSudo" + "Pwd"];

        var files = roots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(root, "*.axaml", SearchOption.AllDirectories)))
            .Where(file => !file.Contains(pinned) && !file.Contains(bin));

        var offenders = new List<string>();
        foreach (var file in files)
        {
            var text = await File.ReadAllTextAsync(file);
            if (needles.Any(needle => text.Contains(needle, StringComparison.Ordinal)))
            {
                offenders.Add(Path.GetRelativePath(project, file));
            }
        }

        await offenders.Count.Should().BeEqualTo(0);
    }

    [Test]
    public async Task RestartAsync_WithoutInstalledUnit_FailsLocallyWithoutEscalation()
    {
        // The dev machine has no v2rayn-core.service installed (deployment is W11). The backend
        // must then refuse locally instead of invoking sudo at all: exit code -2 comes from the
        // consistency check, before any process is spawned.
        if (CoreServiceController.Instance.IsInstalled())
        {
            return;
        }

        var result = await CoreServiceController.Instance.RestartAsync();
        await result.Success.Should().BeFalse();
        await result.ExitCode.Should().BeEqualTo(-2);
        await result.Output.Contains("does not match").Should().BeTrue();
    }

    [Test]
    public async Task GetStateAsync_WithoutInstalledUnit_IsNotActive()
    {
        if (CoreServiceController.Instance.IsInstalled())
        {
            return;
        }

        // `systemctl is-active` needs no root; on this machine the unit is not installed,
        // so the backend must report anything but Active.
        var state = await CoreServiceController.Instance.GetStateAsync();
        await (state is ECoreServiceState.Active or ECoreServiceState.Activating).Should().BeFalse();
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
