namespace ServiceLib.Tests.Common;

/// <summary>
///     D5/G-04: the data directory resolver and the one-time migration contract.
///     No network, no root: path logic is pure, file-system cases run in a private temp directory,
///     and the source guard reads only the repository tree.
/// </summary>
public class DataHomeTests
{
    #region Path resolution

    [Test]
    public async Task Normalize_TrimsBlankValues()
    {
        var home = Path.Combine(Path.GetTempPath(), "data-home-home");
        var cwd = Path.Combine(Path.GetTempPath(), "data-home-cwd");

        await DataHome.Normalize(null, home, cwd).Should().BeNull();
        await DataHome.Normalize("", home, cwd).Should().BeNull();
        await DataHome.Normalize("   ", home, cwd).Should().BeNull();
        await DataHome.Normalize("\t\n", home, cwd).Should().BeNull();
    }

    [Test]
    public async Task Normalize_ExpandsTildeRelativeAndTrailingSeparator()
    {
        var home = Path.Combine(Path.GetTempPath(), "data-home-home");
        var cwd = Path.Combine(Path.GetTempPath(), "data-home-cwd");
        var absolute = Path.Combine(cwd, "abs", "data");

        await DataHome.Normalize("~", home, cwd).Should().BeEqualTo(home);
        await DataHome.Normalize("~/v2rayN-Liberty", home, cwd)
            .Should().BeEqualTo(Path.Combine(home, "v2rayN-Liberty"));
        await DataHome.Normalize("relative/data", home, cwd)
            .Should().BeEqualTo(Path.Combine(cwd, "relative", "data"));
        await DataHome.Normalize(absolute, home, cwd).Should().BeEqualTo(absolute);

        // A trailing separator never produces a second spelling of the same directory.
        await DataHome.Normalize(absolute + Path.DirectorySeparatorChar, home, cwd).Should().BeEqualTo(absolute);
        await DataHome.Normalize(absolute + Path.DirectorySeparatorChar + " ", home, cwd)
            .Should().BeEqualTo(absolute);
    }

    [Test]
    public async Task ResolveLocalAppData_UsesTheForkDirectoryOnlyOnLinux()
    {
        var root = Path.Combine(Path.GetTempPath(), "data-root");

        await DataHome.ResolveLocalAppData(root, true)
            .Should().BeEqualTo(Path.Combine(root, DataHome.LinuxDirectoryName));
        await DataHome.ResolveLocalAppData(root, false)
            .Should().BeEqualTo(Path.Combine(root, DataHome.LegacyDirectoryName));

        // The Linux default must never resolve to the directory of the live AUR installation (T5).
        await (DataHome.ResolveLocalAppData(root, true) == Path.Combine(root, "v2rayN")).Should().BeFalse();
        await Path.GetFileName(DataHome.ResolveLocalAppData(root, true))
            .Should().BeEqualTo("v2rayN-Liberty");
    }

    [Test]
    public async Task IsSamePathAndIsUnder_CompareNormalizedPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "data-same");
        var child = Path.Combine(root, "child");

        await DataHome.IsSamePath(root, root + Path.DirectorySeparatorChar).Should().BeTrue();
        await DataHome.IsSamePath(root, child).Should().BeFalse();
        await DataHome.IsSamePath(null, null).Should().BeFalse();
        await DataHome.IsSamePath(root, null).Should().BeFalse();

        await DataHome.IsUnder(child, root).Should().BeTrue();
        await DataHome.IsUnder(root, root).Should().BeFalse();
        await DataHome.IsUnder(root, child).Should().BeFalse();
    }

    [Test]
    [NotInParallel]
    public async Task StartupPath_UsesTheEnvironmentVariableWhenSet()
    {
        var previous = Environment.GetEnvironmentVariable(DataHome.EnvVar);
        var previousPin = Environment.GetEnvironmentVariable(DataHome.ResolvedEnvVar);
        var temp = CreateTempDirectory();
        try
        {
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, null);
            Environment.SetEnvironmentVariable(DataHome.EnvVar, temp);

            await DataHome.Explicit().Should().BeEqualTo(temp);
            await Utils.StartupPath().Should().BeEqualTo(temp);

            // Every consumer hangs off StartupPath: the database is not "special".
            await Utils.GetConfigPath(Global.ConfigDbFileName)
                .Should().BeEqualTo(Path.Combine(temp, "guiConfigs", Global.ConfigDbFileName));
            await Utils.GetBinConfigPath().Should().BeEqualTo(Path.Combine(temp, "binConfigs"));
            await Utils.GetBinPath("srss").Should().BeEqualTo(Path.Combine(temp, "bin", "srss"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(DataHome.EnvVar, previous);
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, previousPin);
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    [NotInParallel]
    public async Task StartupPath_NormalizesTildeAndRelativeValues()
    {
        var previous = Environment.GetEnvironmentVariable(DataHome.EnvVar);
        var previousPin = Environment.GetEnvironmentVariable(DataHome.ResolvedEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, null);
            Environment.SetEnvironmentVariable(DataHome.EnvVar, "~");
            await DataHome.Explicit().Should().BeEqualTo(DataHome.HomeDirectory());

            Environment.SetEnvironmentVariable(DataHome.EnvVar, "data-home-relative-probe");
            await DataHome.Explicit()
                .Should().BeEqualTo(Path.Combine(Environment.CurrentDirectory, "data-home-relative-probe"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(DataHome.EnvVar, previous);
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, previousPin);
        }
    }

    [Test]
    [NotInParallel]
    public async Task StartupPath_HostPinWinsOverThePublicVariable()
    {
        var previous = Environment.GetEnvironmentVariable(DataHome.EnvVar);
        var previousPin = Environment.GetEnvironmentVariable(DataHome.ResolvedEnvVar);
        var temp = CreateTempDirectory();
        try
        {
            // WebAPI keeps its historical layout: V2RAYN_DATA_HOME is a root and the resolved
            // directory ($root/v2rayN) is pinned. A child process (native restart/update) inherits
            // both variables and must resolve the pin, not append the directory a second time.
            var root = Path.Combine(temp, "root");
            var pinned = Path.Combine(root, DataHome.LegacyDirectoryName);
            Environment.SetEnvironmentVariable(DataHome.EnvVar, root);
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, pinned);

            await DataHome.Explicit().Should().BeEqualTo(pinned);
            await Utils.StartupPath().Should().BeEqualTo(pinned);
            await (Utils.StartupPath() == Path.Combine(root, DataHome.LegacyDirectoryName, DataHome.LegacyDirectoryName))
                .Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable(DataHome.EnvVar, previous);
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, previousPin);
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    [NotInParallel]
    public async Task StartupPath_WithoutTheVariable_KeepsTheLegacyModes()
    {
        var previousDataHome = Environment.GetEnvironmentVariable(DataHome.EnvVar);
        var previousPin = Environment.GetEnvironmentVariable(DataHome.ResolvedEnvVar);
        var previousLocalAppData = Environment.GetEnvironmentVariable(Global.LocalAppData);
        try
        {
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, null);
            Environment.SetEnvironmentVariable(DataHome.EnvVar, null);

            // Portable mode: unchanged — the directory next to the executable.
            Environment.SetEnvironmentVariable(Global.LocalAppData, null);
            await DataHome.Explicit().Should().BeNull();
            await Utils.StartupPath().Should().BeEqualTo(Utils.GetBaseDirectory());

            // Install mode (the case of /opt/v2rayn-liberty): Linux gets the fork directory,
            // Windows/macOS keep the upstream layout.
            Environment.SetEnvironmentVariable(Global.LocalAppData, "1");
            var installPath = Utils.StartupPath();
            await installPath.Should().BeEqualTo(DataHome.LocalAppDataDirectory());
            if (OperatingSystem.IsLinux())
            {
                await Path.GetFileName(installPath).Should().BeEqualTo(DataHome.LinuxDirectoryName);
            }
            else
            {
                await Path.GetFileName(installPath).Should().BeEqualTo(DataHome.LegacyDirectoryName);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(DataHome.EnvVar, previousDataHome);
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, previousPin);
            Environment.SetEnvironmentVariable(Global.LocalAppData, previousLocalAppData);
        }
    }

    #endregion Path resolution

    #region Command line

    [Test]
    public async Task ParseImportFrom_AcceptsBothSpellings()
    {
        await DataHomeMigration.ParseImportFrom(["--import-from", "/data/v2rayN"])
            .Should().BeEqualTo("/data/v2rayN");
        await DataHomeMigration.ParseImportFrom(["--import-from=/data/v2rayN"])
            .Should().BeEqualTo("/data/v2rayN");
        await DataHomeMigration.ParseImportFrom(["--other", "--import-from", "/x", "--verbose"])
            .Should().BeEqualTo("/x");

        // Missing/empty values and no option at all are "not requested", never "import cwd".
        await DataHomeMigration.ParseImportFrom(["--import-from"]).Should().BeNull();
        await DataHomeMigration.ParseImportFrom(["--import-from", ""]).Should().BeNull();
        await DataHomeMigration.ParseImportFrom(["--import-from="]).Should().BeNull();
        await DataHomeMigration.ParseImportFrom(["--tray"]).Should().BeNull();
        await DataHomeMigration.ParseImportFrom([]).Should().BeNull();
        await DataHomeMigration.ParseImportFrom(null).Should().BeNull();
    }

    #endregion Command line

    #region Migration

    [Test]
    public async Task Run_FreshDirectoryWithLegacyData_WritesANoticeAndCopiesNothing()
    {
        var temp = CreateTempDirectory();
        try
        {
            var target = Path.Combine(temp, DataHome.LinuxDirectoryName);
            var legacy = Path.Combine(temp, "v2rayN");
            WriteDataDirectory(legacy);
            var before = SnapshotDirectory(legacy);

            var result = DataHomeMigration.Run(target, null, legacy);

            await result.State.Should().BeEqualTo(EDataHomeMigrationState.FreshWithLegacyData);
            await result.SourceDirectory.Should().BeEqualTo(legacy);
            await result.HasNotice.Should().BeTrue();

            // Nothing is copied automatically — not even the settings file.
            await Directory.Exists(Path.Combine(target, "guiConfigs")).Should().BeFalse();
            await Directory.Exists(Path.Combine(target, "binConfigs")).Should().BeFalse();

            var noticePath = Path.Combine(target, DataHomeMigration.NoticeFileName);
            await File.Exists(noticePath).Should().BeTrue();
            var notice = await File.ReadAllTextAsync(noticePath);
            await notice.Contains("--import-from").Should().BeTrue();
            await notice.Contains(legacy).Should().BeTrue();
            await notice.Contains(target).Should().BeTrue();

            // The legacy directory (the live AUR data directory on this machine) is read-only for us.
            await SnapshotDirectory(legacy).Should().BeEqualTo(before);
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task Run_ExistingData_IsNotApplicable()
    {
        var temp = CreateTempDirectory();
        try
        {
            var target = Path.Combine(temp, DataHome.LinuxDirectoryName);
            var legacy = Path.Combine(temp, "v2rayN");
            WriteDataDirectory(target);
            WriteDataDirectory(legacy);

            var result = DataHomeMigration.Run(target, null, legacy);

            await result.State.Should().BeEqualTo(EDataHomeMigrationState.NotApplicable);
            await result.HasNotice.Should().BeFalse();
            await File.Exists(Path.Combine(target, DataHomeMigration.NoticeFileName)).Should().BeFalse();
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task Run_NoLegacyDirectory_IsSilentAndCreatesNothing()
    {
        var temp = CreateTempDirectory();
        try
        {
            var target = Path.Combine(temp, DataHome.LinuxDirectoryName);
            var legacy = Path.Combine(temp, "missing-v2rayN");

            var result = DataHomeMigration.Run(target, null, legacy);

            await result.State.Should().BeEqualTo(EDataHomeMigrationState.NotApplicable);
            await result.HasNotice.Should().BeFalse();
            await Directory.Exists(target).Should().BeFalse();
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task Run_LegacyEqualToTarget_IsNotAConflict()
    {
        var temp = CreateTempDirectory();
        try
        {
            var target = Path.Combine(temp, "v2rayN");
            WriteDataDirectory(target);

            var result = DataHomeMigration.Run(target, null, target);
            await result.State.Should().BeEqualTo(EDataHomeMigrationState.NotApplicable);
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task Import_CopiesSettingsAndProfilesButNoBinaries()
    {
        var temp = CreateTempDirectory();
        try
        {
            var source = Path.Combine(temp, "v2rayN");
            var target = Path.Combine(temp, DataHome.LinuxDirectoryName);
            WriteDataDirectory(source);
            // Entries that must never be imported: core binaries, logs, temporary files.
            Directory.CreateDirectory(Path.Combine(source, "bin", "sing_box"));
            await File.WriteAllTextAsync(Path.Combine(source, "bin", "sing_box", "sing-box"), "binary");
            Directory.CreateDirectory(Path.Combine(source, "guiLogs"));
            await File.WriteAllTextAsync(Path.Combine(source, "guiLogs", "2026-12-06.txt"), "log");

            var result = DataHomeMigration.Import(source, target);

            await result.State.Should().BeEqualTo(EDataHomeMigrationState.Imported);
            await File.Exists(Path.Combine(target, "guiConfigs", Global.ConfigFileName)).Should().BeTrue();
            await File.Exists(Path.Combine(target, "guiConfigs", Global.ConfigDbFileName)).Should().BeTrue();
            await File.Exists(Path.Combine(target, "binConfigs", Global.CoreConfigFileName)).Should().BeTrue();
            await Directory.Exists(Path.Combine(target, "bin")).Should().BeFalse();
            await Directory.Exists(Path.Combine(target, "guiLogs")).Should().BeFalse();

            // The legacy directory is untouched by the import as well.
            await File.Exists(Path.Combine(source, "bin", "sing_box", "sing-box")).Should().BeTrue();
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task Import_RefusesUnsafeOrAmbiguousRequests()
    {
        var temp = CreateTempDirectory();
        try
        {
            var source = Path.Combine(temp, "v2rayN");
            var target = Path.Combine(temp, "new");
            WriteDataDirectory(source);

            // Target already holds profiles: an explicit import must never overwrite them.
            WriteProfileDatabase(target, profiles: 1);
            var occupied = DataHomeMigration.Import(source, target);
            await occupied.State.Should().BeEqualTo(EDataHomeMigrationState.ImportFailed);
            await occupied.Message.Contains("already holds profiles").Should().BeTrue();

            TryDeleteDirectory(target);

            // Importing a directory into itself or into its own child is rejected.
            var self = DataHomeMigration.Import(source, source);
            await self.State.Should().BeEqualTo(EDataHomeMigrationState.ImportFailed);
            await self.Message.Contains("into itself").Should().BeTrue();

            var child = DataHomeMigration.Import(source, Path.Combine(source, "child"));
            await child.State.Should().BeEqualTo(EDataHomeMigrationState.ImportFailed);

            // A directory without v2rayN settings/database is not a data directory.
            var empty = Path.Combine(temp, "empty-source");
            Directory.CreateDirectory(empty);
            var notData = DataHomeMigration.Import(empty, target);
            await notData.State.Should().BeEqualTo(EDataHomeMigrationState.ImportFailed);
            await notData.Message.Contains("does not look like a v2rayN data directory").Should().BeTrue();

            // A missing source is reported, not created.
            var missing = DataHomeMigration.Import(Path.Combine(temp, "nope"), target);
            await missing.State.Should().BeEqualTo(EDataHomeMigrationState.ImportFailed);
            await missing.Message.Contains("does not exist").Should().BeTrue();
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task Import_IntoTargetCreatedByFirstStart_ReplacesDefaults()
    {
        // The intended flow: the user starts the fork once (it creates guiNConfig.json and an empty
        // guiNDB.db), reads the notice, then restarts with --import-from. An empty database holds no
        // user data, so the import is allowed; the settings and the database come from the source.
        var temp = CreateTempDirectory();
        try
        {
            var source = Path.Combine(temp, "v2rayN");
            var target = Path.Combine(temp, DataHome.LinuxDirectoryName);
            WriteDataDirectory(source);
            WriteProfileDatabase(target, profiles: 0);

            await DataHomeMigration.HasProfiles(target).Should().BeFalse();

            var result = DataHomeMigration.Import(source, target);

            await result.State.Should().BeEqualTo(EDataHomeMigrationState.Imported);
            var importedSettings = await File.ReadAllTextAsync(Path.Combine(target, "guiConfigs", Global.ConfigFileName));
            await importedSettings.Should().BeEqualTo("{}");
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task Run_WithImportFrom_ImportsOnceAndRemovesTheNotice()
    {
        var temp = CreateTempDirectory();
        try
        {
            var target = Path.Combine(temp, DataHome.LinuxDirectoryName);
            var legacy = Path.Combine(temp, "v2rayN");
            WriteDataDirectory(legacy);

            var notice = DataHomeMigration.Run(target, null, legacy);
            await notice.State.Should().BeEqualTo(EDataHomeMigrationState.FreshWithLegacyData);
            await File.Exists(Path.Combine(target, DataHomeMigration.NoticeFileName)).Should().BeTrue();

            var imported = DataHomeMigration.Run(target, legacy, legacy);
            await imported.State.Should().BeEqualTo(EDataHomeMigrationState.Imported);
            await Directory.Exists(Path.Combine(target, "guiConfigs")).Should().BeTrue();
            await File.Exists(Path.Combine(target, DataHomeMigration.NoticeFileName)).Should().BeFalse();

            // The second start sees data and does nothing.
            var second = DataHomeMigration.Run(target, null, legacy);
            await second.State.Should().BeEqualTo(EDataHomeMigrationState.NotApplicable);
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task Run_ImportFailure_IsReportedToTheUser()
    {
        var temp = CreateTempDirectory();
        try
        {
            var target = Path.Combine(temp, DataHome.LinuxDirectoryName);
            var result = DataHomeMigration.Run(target, Path.Combine(temp, "nope"));

            await result.State.Should().BeEqualTo(EDataHomeMigrationState.ImportFailed);
            await result.HasNotice.Should().BeTrue();
            await result.Message.Contains("does not exist").Should().BeTrue();
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    #endregion Migration

    #region Source guard (D5 point 4)

    [Test]
    public async Task Sources_DoNotCombineADataRootWithTheLegacyName()
    {
        var repoRoot = FindRepoRoot();
        await (repoRoot is not null).Should().BeTrue();

        var project = Path.Combine(repoRoot!, "v2rayN");
        var roots = new[]
        {
            Path.Combine(project, "ServiceLib"),
            Path.Combine(project, "v2rayN.Desktop"),
        };
        var pinned = Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar;
        var bin = Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar;

        // Built at runtime: "Path.Combine(<anything>, "v2rayN")" — a data root joined with the
        // legacy name. The only legal spelling is through DataHome.LegacyDirectoryName.
        var needle = "Path\\.Combine\\([^)]*" + "\"" + "v2ray" + "N" + "\"";
        var offenders = new List<string>();

        foreach (var file in roots
                     .SelectMany(root => Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
                     .Where(file => !file.Contains(pinned) && !file.Contains(bin)))
        {
            var text = await File.ReadAllTextAsync(file);
            if (Regex.IsMatch(text, needle))
            {
                offenders.Add(Path.GetRelativePath(project, file));
            }
        }

        await offenders.Count.Should().BeEqualTo(0);
    }

    #endregion Source guard

    #region Helpers

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "v2rayn-datahome-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Builds a minimal but recognizable v2rayN data directory.</summary>
    private static void WriteDataDirectory(string directory)
    {
        var configDirectory = Path.Combine(directory, "guiConfigs");
        Directory.CreateDirectory(configDirectory);
        File.WriteAllText(Path.Combine(configDirectory, Global.ConfigFileName), "{}");
        File.WriteAllText(Path.Combine(configDirectory, Global.ConfigDbFileName), "sqlite");

        var binConfigDirectory = Path.Combine(directory, "binConfigs");
        Directory.CreateDirectory(binConfigDirectory);
        File.WriteAllText(Path.Combine(binConfigDirectory, Global.CoreConfigFileName), "{}");
    }

    /// <summary>
    ///     Builds a SQLite database with a <c>ProfileItem</c> table — enough for the import guard,
    ///     which only counts profiles (the real schema is created by the application).
    /// </summary>
    private static void WriteProfileDatabase(string directory, int profiles)
    {
        var configDirectory = Path.Combine(directory, "guiConfigs");
        Directory.CreateDirectory(configDirectory);
        var database = Path.Combine(configDirectory, Global.ConfigDbFileName);
        using var connection = new SQLiteConnection(database);
        connection.Execute("CREATE TABLE ProfileItem (Id INTEGER PRIMARY KEY)");
        for (var i = 0; i < profiles; i++)
        {
            connection.Execute("INSERT INTO ProfileItem (Id) VALUES (?)", i + 1);
        }
    }

    /// <summary>Names, sizes and mtimes of everything below the directory — used to prove "untouched".</summary>
    private static string SnapshotDirectory(string directory)
        => string.Join(
            "\n",
            Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => File.Exists(path)
                    ? $"{Path.GetRelativePath(directory, path)}|{new FileInfo(path).Length}|{File.GetLastWriteTimeUtc(path).Ticks}"
                    : $"{Path.GetRelativePath(directory, path)}|dir|{Directory.GetLastWriteTimeUtc(path).Ticks}"));

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch
        {
            // A leftover temp directory must never fail a test run.
        }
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

    #endregion Helpers
}
