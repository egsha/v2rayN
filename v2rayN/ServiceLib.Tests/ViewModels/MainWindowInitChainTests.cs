namespace ServiceLib.Tests.ViewModels;

/// <summary>
///     W12-F2: regression guard for the startup chain in <c>MainWindowViewModel.Init</c>.
///     <c>Init()</c> is fire-and-forget (<c>_ = Init()</c>), so one unguarded failing step used to
///     silently abort everything after it — the dist-31 incident: a missing <c>&lt;appdir&gt;/bin</c>
///     in <c>CoreManager.Init</c> skipped <c>CertPemManager.Init</c>, and subscription updates then
///     died with <see cref="NullReferenceException" />. The order and the isolation are part of the fix.
/// </summary>
public class MainWindowInitChainTests
{
    [Test]
    public async Task Init_InitialisesCertPemManagerBeforeTheCoreManager()
    {
        var source = await File.ReadAllTextAsync(FindMainWindowViewModelSource());

        var certPem = source.IndexOf("InitStepAsync(\"CertPemManager\"", StringComparison.Ordinal);
        var coreManager = source.IndexOf("InitStepAsync(\"CoreManager\"", StringComparison.Ordinal);

        await (certPem >= 0).Should().BeTrue();
        await (coreManager >= 0).Should().BeTrue();
        await (certPem < coreManager).Should().BeTrue();

        // Neither step may bypass the isolating helper: a bare `await X(...)` statement (at line
        // start, not inside the `async () => await ...` lambda of InitStepAsync) reintroduces the defect.
        var bareAwait = new Regex(@"^\s*await\s+(CertPemManager|CoreManager)\.Instance\.Init\(",
            RegexOptions.Multiline);
        await bareAwait.IsMatch(source).Should().BeFalse();
    }

    [Test]
    public async Task Init_GuardsTheWholeTailOfTheChain()
    {
        var source = await File.ReadAllTextAsync(FindMainWindowViewModelSource());

        await source.Contains("private static async Task InitStepAsync(string step, Func<Task> action)")
            .Should().BeTrue();
        await source.Contains("InitStepAsync(\"RefreshServers\"").Should().BeTrue();
        await source.Contains("InitStepAsync(\"Reload\"").Should().BeTrue();
        await source.Contains("InitStep(\"TaskManager\"").Should().BeTrue();
    }

    /// <summary>Walks up from the test binaries until the repository root (with <c>packaging/</c>) is found.</summary>
    private static string FindMainWindowViewModelSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "v2rayN", "ServiceLib", "ViewModels", "MainWindowViewModel.cs");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new FileNotFoundException("MainWindowViewModel.cs not found under the repository root");
    }
}
