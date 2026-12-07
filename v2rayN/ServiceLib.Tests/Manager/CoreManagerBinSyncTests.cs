namespace ServiceLib.Tests.Manager;

/// <summary>
///     W12-F2: the "copy <c>&lt;appdir&gt;/bin</c> into the data bin" step of <see cref="CoreManager.Init" />
///     must never abort the init chain. Live defect (dist-31): our install layout has no
///     <c>&lt;appdir&gt;/bin</c> (the archive keeps the core in <c>&lt;install&gt;/bin</c>), the copy threw
///     <see cref="DirectoryNotFoundException" /> inside the fire-and-forget <c>Init()</c>,
///     <c>CertPemManager</c> stayed uninitialised and every subscription update died with
///     <see cref="NullReferenceException" />.
/// </summary>
public class CoreManagerBinSyncTests
{
    #region Tolerant copy

    [Test]
    public async Task CopyAppBin_MissingSource_IsSkippedWithoutThrowing()
    {
        var temp = CreateTempDirectory();
        try
        {
            var from = Path.Combine(temp, "app", "bin");
            var to = Path.Combine(temp, "data", "bin");

            // No source directory at all — the exact dist-31 layout.
            var result = CoreManager.CopyAppBin(from, to);

            await result.Should().BeEqualTo(ECopyAppBinResult.SourceMissing);
            await Directory.Exists(to).Should().BeFalse();
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task CopyAppBin_ExistingSource_CopiesRecursivelyAndKeepsNewerFiles()
    {
        var temp = CreateTempDirectory();
        try
        {
            var from = Path.Combine(temp, "app", "bin");
            var to = Path.Combine(temp, "data", "bin");
            Directory.CreateDirectory(Path.Combine(from, "sing_box"));
            await File.WriteAllTextAsync(Path.Combine(from, "sing_box", "sing-box"), "core-binary");
            await File.WriteAllTextAsync(Path.Combine(from, "srss-readme.txt"), "from-source");

            // overwrite=false: a file that already exists in the data bin (updated core, user SRS)
            // must survive the copy.
            Directory.CreateDirectory(to);
            await File.WriteAllTextAsync(Path.Combine(to, "srss-readme.txt"), "local-copy");

            var result = CoreManager.CopyAppBin(from, to);

            await result.Should().BeEqualTo(ECopyAppBinResult.Copied);
            var copiedCore = await File.ReadAllTextAsync(Path.Combine(to, "sing_box", "sing-box"));
            await copiedCore.Should().BeEqualTo("core-binary");
            var keptSrs = await File.ReadAllTextAsync(Path.Combine(to, "srss-readme.txt"));
            await keptSrs.Should().BeEqualTo("local-copy");
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task CopyAppBin_SamePath_IsANoOp()
    {
        var temp = CreateTempDirectory();
        try
        {
            var bin = Path.Combine(temp, "bin");
            Directory.CreateDirectory(bin);
            await File.WriteAllTextAsync(Path.Combine(bin, "probe.bin"), "unchanged");

            var result = CoreManager.CopyAppBin(bin, bin);

            await result.Should().BeEqualTo(ECopyAppBinResult.SamePath);
            var probe = await File.ReadAllTextAsync(Path.Combine(bin, "probe.bin"));
            await probe.Should().BeEqualTo("unchanged");
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    #endregion Tolerant copy

    #region Init chain

    [Test]
    [NotInParallel]
    public async Task Init_LocalAppDataWithoutAppBin_DoesNotThrow()
    {
        var previousDataHome = Environment.GetEnvironmentVariable(DataHome.EnvVar);
        var previousPin = Environment.GetEnvironmentVariable(DataHome.ResolvedEnvVar);
        var previousLocalAppData = Environment.GetEnvironmentVariable(Global.LocalAppData);
        var temp = CreateTempDirectory();
        try
        {
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, null);
            Environment.SetEnvironmentVariable(DataHome.EnvVar, temp);
            Environment.SetEnvironmentVariable(Global.LocalAppData, "1");

            // The test host has neither <appdir>/bin nor <appdir>/../bin — the dist-31 live layout.
            // Before the fix this threw DirectoryNotFoundException out of a fire-and-forget task.
            var coreManager = new CoreManager();

            await coreManager.Init(new Config(), (_, _) => Task.CompletedTask);

            // The data bin still exists (Utils.GetBinPath creates it) and the chmod branch above
            // walked every core without a source directory.
            await Directory.Exists(Path.Combine(temp, "bin")).Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable(DataHome.EnvVar, previousDataHome);
            Environment.SetEnvironmentVariable(DataHome.ResolvedEnvVar, previousPin);
            Environment.SetEnvironmentVariable(Global.LocalAppData, previousLocalAppData);
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task SyncBinToDataDirectory_FallsBackToTheInstallLayout()
    {
        var temp = CreateTempDirectory();
        try
        {
            // Candidate order from AppBinSourceCandidates: <appdir>/bin, then <appdir>/../bin
            // (our install layout). The first one is missing — as in dist-31 — the second must win.
            var upstreamBin = Path.Combine(temp, "app", "bin");
            var installBin = Path.Combine(temp, "install", "bin");
            var to = Path.Combine(temp, "data", "bin");
            Directory.CreateDirectory(Path.Combine(installBin, "sing_box"));
            await File.WriteAllTextAsync(Path.Combine(installBin, "sing_box", "sing-box"), "core-binary");

            CoreManager.SyncBinToDataDirectory([upstreamBin, installBin], to);

            var copied = await File.ReadAllTextAsync(Path.Combine(to, "sing_box", "sing-box"));
            await copied.Should().BeEqualTo("core-binary");
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Test]
    public async Task SyncBinToDataDirectory_NoCandidateExists_IsSilentAndKeepsTheDataBin()
    {
        var temp = CreateTempDirectory();
        try
        {
            var to = Path.Combine(temp, "data", "bin");
            Directory.CreateDirectory(to);
            await File.WriteAllTextAsync(Path.Combine(to, "probe.bin"), "keep");

            CoreManager.SyncBinToDataDirectory([Path.Combine(temp, "nope-1"), Path.Combine(temp, "nope-2")], to);

            await Directory.Exists(to).Should().BeTrue();
            var probe = await File.ReadAllTextAsync(Path.Combine(to, "probe.bin"));
            await probe.Should().BeEqualTo("keep");
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    #endregion Init chain

    #region Helpers

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "v2rayn-binsync-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(path);
        return path;
    }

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

    #endregion Helpers
}
