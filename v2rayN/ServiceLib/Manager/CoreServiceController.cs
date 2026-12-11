using System.Globalization;
using CliWrap;
using CliWrap.Buffered;

namespace ServiceLib.Manager;

/// <summary>
///     How a core launch obtains the privileges it needs (D4).
/// </summary>
public enum ECoreLaunchMode
{
    /// <summary>Ordinary child process; no privileges are required.</summary>
    Direct = 0,

    /// <summary>The core is owned and started by <c>v2rayn-core.service</c>.</summary>
    Service = 1,
}

/// <summary>
///     Why a TUN launch cannot be served by the privilege backend. Every value except
///     <see cref="None" /> means "refuse the launch and tell the user what to do" — never
///     "silently ask for a sudo password".
/// </summary>
public enum ETunBackendProblem
{
    None = 0,

    /// <summary>The unit file is not installed; TUN needs the system service.</summary>
    ServiceNotInstalled = 1,

    /// <summary>Only sing-box can be owned by <c>v2rayn-core.service</c>.</summary>
    UnsupportedCoreType = 2,

    /// <summary>TUN is carried by a separate pre-socks core (Xray + legacy protect): two processes.</summary>
    PreServiceNotSupported = 3,

    /// <summary>The privilege backend exists on Linux only.</summary>
    UnsupportedPlatform = 4,
}

/// <summary>Result of the pure launch-mode decision for one core launch.</summary>
public readonly record struct TunLaunchDecision(ECoreLaunchMode Mode, ETunBackendProblem Problem)
{
    public bool IsRejected => Problem != ETunBackendProblem.None;
}

/// <summary>State of the unit as reported by <c>systemctl is-active</c>.</summary>
public enum ECoreServiceState
{
    Unknown = 0,
    Active = 1,
    Activating = 2,
    Deactivating = 3,
    Inactive = 4,
    Failed = 5,
}

/// <summary>Result of one <c>systemctl</c>/<c>sudo -n systemctl</c> invocation.</summary>
public readonly record struct CoreServiceCommandResult(bool Success, int ExitCode, string Output);

/// <summary>
///     Pure, root-free description of the R1 privilege backend (D4): constants shared with
///     <c>packaging/</c>, argv builders, <c>is-active</c> parsing and the launch-mode decision.
///     Everything in this class is deterministic and unit-tested without touching systemd.
/// </summary>
public static class CoreServiceSpec
{
    /// <summary>Name of the systemd unit that owns the TUN-capable core.</summary>
    public const string ServiceName = "v2rayn-core.service";

    /// <summary>Absolute path used in the sudoers rule — never a bare <c>systemctl</c>.</summary>
    public const string SystemctlPath = "/usr/bin/systemctl";

    /// <summary>Absolute path of sudo; only ever invoked with <c>-n</c> (never interactive).</summary>
    public const string SudoPath = "/usr/bin/sudo";

    /// <summary>The narrow sudoers file installed by the deployment card (W11).</summary>
    public const string SudoersFilePath = "/etc/sudoers.d/90-v2rayn-liberty";

    /// <summary>
    ///     Root-owned sing-box binary referenced by the unit. It must live outside the user's
    ///     home so the unit never executes a user-writable binary.
    /// </summary>
    public const string CoreBinaryPath = "/opt/v2rayn-liberty/bin/sing_box/sing-box";

    /// <summary>
    ///     User the packaged unit is built for: <c>User=</c>/<c>Group=</c> in
    ///     <c>packaging/v2rayn-core.service</c>. <c>scripts/install.sh</c> refuses <c>--user</c>
    ///     with any other name (A-14), so the unit and this constant cannot drift apart.
    /// </summary>
    public const string UnitUser = "egsha";

    /// <summary>
    ///     Home directory of <see cref="UnitUser" />, written into the unit literally.
    ///     The <c>%h</c> specifier must NOT be used: in a system unit it is the home of the
    ///     *manager* (root), not of <c>User=</c> (systemd.unit(5), systemd#12389). With
    ///     <c>%h</c> the installed unit resolved to <c>/root/.local/share/...</c> and failed
    ///     with <c>226/NAMESPACE</c> before sing-box was even started (W12-F, 07.12.2026).
    /// </summary>
    public const string UnitHomeDirectory = "/home/" + UnitUser;

    /// <summary>
    ///     Data directory of the unit: the same directory the application selects on Linux
    ///     (<see cref="Common.DataHome" />, D5/G-04). Its name comes from
    ///     <see cref="Common.DataHome.LinuxDirectoryName" />, so code and unit cannot drift;
    ///     the app additionally verifies the pair at runtime (<see cref="ParseUnitConfigPath" />).
    /// </summary>
    public const string UnitDataDirectory = UnitHomeDirectory + "/.local/share/" + DataHome.LinuxDirectoryName;

    /// <summary>Config file name written by the application (<c>Global.CoreConfigFileName</c>).</summary>
    public const string CoreConfigFileName = "config.json";

    /// <summary>Config path consumed by the unit (identical to the file the app writes).</summary>
    public const string UnitConfigPath = UnitDataDirectory + "/binConfigs/" + CoreConfigFileName;

    /// <summary>Working directory of the unit; matches the core launch working directory of the app.</summary>
    public const string UnitWorkingDirectory = UnitDataDirectory + "/binConfigs";

    /// <summary>Exact <c>ExecStart=</c> line of <c>packaging/v2rayn-core.service</c>.</summary>
    public const string UnitExecStart =
        CoreBinaryPath + " run -c " + UnitConfigPath + " --disable-color";

    /// <summary>Places where systemd looks for an installed unit file.</summary>
    public static readonly IReadOnlyList<string> UnitFilePaths =
    [
        "/etc/systemd/system/" + ServiceName,
        "/usr/lib/systemd/system/" + ServiceName,
        "/lib/systemd/system/" + ServiceName,
    ];

    /// <summary>Verbs granted by the sudoers rule. <c>is-active</c>/<c>status</c> are absent on purpose.</summary>
    public static readonly IReadOnlyList<string> PrivilegedVerbs = ["start", "stop", "restart"];

    /// <summary>Arguments for a direct (unprivileged) <c>systemctl</c> call.</summary>
    public static string[] BuildSystemctlArgs(string verb) => [verb, ServiceName];

    /// <summary>
    ///     Arguments for the password-less escalation: <c>sudo -n /usr/bin/systemctl &lt;verb&gt; v2rayn-core.service</c>.
    ///     The argument vector matches the sudoers rule exactly; <c>-n</c> guarantees that a missing rule
    ///     fails immediately instead of prompting for a password.
    /// </summary>
    public static string[] BuildSudoSystemctlArgs(string verb) => ["-n", SystemctlPath, verb, ServiceName];

    /// <summary>Command specification as written in <c>/etc/sudoers.d/90-v2rayn-liberty</c>.</summary>
    public static string BuildSudoersCommand(string verb) => $"{SystemctlPath} {verb} {ServiceName}";

    /// <summary>True when at least one candidate unit file exists (uses the injected predicate in tests).</summary>
    public static bool IsUnitInstalled(IReadOnlyList<string> candidates, Func<string, bool> exists)
        => candidates.Any(exists);

    /// <summary>
    ///     Extracts the config path from the unit's <c>ExecStart=</c> line (the argument after
    ///     <c>-c</c>) exactly as written. No systemd specifier is expanded: in a system unit
    ///     <c>%h</c> is the home of the *manager* (root), so a line that still contains one is
    ///     not the config the app writes — see <see cref="ContainsSystemdSpecifier" />.
    ///     Returns <c>null</c> when the line is not the expected sing-box invocation.
    /// </summary>
    public static string? ParseUnitConfigPath(string? execStartLine)
    {
        if (execStartLine.IsNullOrEmpty())
        {
            return null;
        }

        var line = execStartLine.Trim();
        const string prefix = "ExecStart=";
        if (line.StartsWith(prefix, StringComparison.Ordinal))
        {
            line = line[prefix.Length..];
        }

        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.IndexOf(tokens, "-c");
        if (index < 0 || index + 1 >= tokens.Length)
        {
            return null;
        }

        return tokens[index + 1];
    }

    /// <summary>
    ///     True when the value still carries a systemd specifier (<c>%h</c>/<c>%u</c>/...).
    ///     Such a unit is unusable as a system unit: the manager expands its OWN home (root),
    ///     the mount namespace points at <c>/root/.local/share/...</c> and the service fails
    ///     with <c>226/NAMESPACE</c> before sing-box starts (W12-F, systemd#12389). The app
    ///     must refuse it loudly instead of reporting "consistent" and letting
    ///     <c>systemctl restart</c> fail without a reason — reinstall from a fixed
    ///     distribution (<c>docs/runbook.md</c> §9(b)).
    /// </summary>
    public static bool ContainsSystemdSpecifier(string? value)
        => !value.IsNullOrEmpty() && value.Contains('%', StringComparison.Ordinal);

    /// <summary>Parses the output of <c>systemctl is-active v2rayn-core.service</c>.</summary>
    public static ECoreServiceState ParseIsActive(string? standardOutput, int exitCode)
    {
        var state = standardOutput?.Trim().Split('\n').FirstOrDefault()?.Trim().ToLowerInvariant();
        switch (state)
        {
            case "active":
                return ECoreServiceState.Active;
            case "activating":
            case "reloading":
                return ECoreServiceState.Activating;
            case "deactivating":
                return ECoreServiceState.Deactivating;
            case "inactive":
                return ECoreServiceState.Inactive;
            case "failed":
                return ECoreServiceState.Failed;
            case "unknown":
            case "not-found":
                return ECoreServiceState.Unknown;
        }

        // No textual answer (e.g. --quiet or an unexpected locale): fall back to the exit code.
        return exitCode switch
        {
            0 => ECoreServiceState.Active,
            3 => ECoreServiceState.Inactive,
            _ => ECoreServiceState.Unknown,
        };
    }

    /// <summary>
    ///     Decides how a single core launch gets its privileges.
    ///     Callers must invoke this only on non-Windows launches; Windows keeps its own admin path.
    /// </summary>
    /// <param name="isTunLaunch">TUN state from the immutable <see cref="CoreConfigContext" /> snapshot.</param>
    /// <param name="isLinux">Whether the host is Linux (the only supported platform for the unit).</param>
    /// <param name="isPreService">True for the optional pre-socks/TUN protection core.</param>
    /// <param name="coreType">Core type chosen for this launch.</param>
    /// <param name="serviceInstalled">Whether <c>v2rayn-core.service</c> is installed.</param>
    public static TunLaunchDecision EvaluateTunLaunch(
        bool isTunLaunch,
        bool isLinux,
        bool isPreService,
        ECoreType? coreType,
        bool serviceInstalled)
    {
        if (!isTunLaunch)
        {
            return new TunLaunchDecision(ECoreLaunchMode.Direct, ETunBackendProblem.None);
        }
        if (!isLinux)
        {
            return new TunLaunchDecision(ECoreLaunchMode.Direct, ETunBackendProblem.UnsupportedPlatform);
        }
        if (isPreService)
        {
            return new TunLaunchDecision(ECoreLaunchMode.Direct, ETunBackendProblem.PreServiceNotSupported);
        }
        if (coreType != ECoreType.sing_box)
        {
            return new TunLaunchDecision(ECoreLaunchMode.Direct, ETunBackendProblem.UnsupportedCoreType);
        }
        if (!serviceInstalled)
        {
            return new TunLaunchDecision(ECoreLaunchMode.Direct, ETunBackendProblem.ServiceNotInstalled);
        }
        return new TunLaunchDecision(ECoreLaunchMode.Service, ETunBackendProblem.None);
    }
}

/// <summary>
///     Client of the R1 privilege backend: drives <c>v2rayn-core.service</c> through
///     <c>sudo -n /usr/bin/systemctl start|stop|restart v2rayn-core.service</c> (the three
///     password-less commands from <c>/etc/sudoers.d/90-v2rayn-liberty</c>) and reads
///     <c>systemctl is-active</c> without root. No interactive password is ever requested.
/// </summary>
public class CoreServiceController
{
    private static readonly Lazy<CoreServiceController> _instance = new(() => new());
    public static CoreServiceController Instance => _instance.Value;

    private const string _tag = "CoreService";

    /// <summary>True when the unit file is present (readable by every user, no sudo needed).</summary>
    public bool IsInstalled() => CoreServiceSpec.IsUnitInstalled(CoreServiceSpec.UnitFilePaths, File.Exists);

    /// <summary>
    ///     Verifies that the installed unit reads the same config file the application writes.
    ///     Guards the deployment contract: a unit built for another data directory (for example
    ///     after the G-04 move to <c>v2rayN-Liberty</c>) must fail loudly instead of running a
    ///     stale config.
    /// </summary>
    public bool IsUnitConfigPathConsistent(out string? unitConfigPath, out string? appConfigPath)
    {
        unitConfigPath = null;
        appConfigPath = null;

        var unitFile = CoreServiceSpec.UnitFilePaths.FirstOrDefault(File.Exists);
        if (unitFile is null)
        {
            return false;
        }

        appConfigPath = Utils.GetBinConfigPath(Global.CoreConfigFileName);
        try
        {
            var execStart = File.ReadAllLines(unitFile)
                .FirstOrDefault(line => line.TrimStart().StartsWith("ExecStart=", StringComparison.Ordinal));
            unitConfigPath = CoreServiceSpec.ParseUnitConfigPath(execStart);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return false;
        }

        // W12-F: a stale unit with `%h` must be rejected, not "confirmed": systemd expands the
        // specifier to the manager's home (/root), so the service dies with 226/NAMESPACE and
        // the app's config is never read. Saying "consistent" here would turn a clearly diagnosable
        // defect into an unexplained restart failure.
        if (CoreServiceSpec.ContainsSystemdSpecifier(unitConfigPath))
        {
            Logging.SaveLog(
                $"{_tag}: installed unit {unitFile} still uses a systemd specifier in ExecStart ('{unitConfigPath}'): " +
                "in a system unit %h is the manager's home (/root), the service fails with 226/NAMESPACE before sing-box starts. " +
                "Reinstall from the fixed distribution (docs/runbook.md §9b).");
            return false;
        }

        return unitConfigPath is not null
            && string.Equals(Path.GetFullPath(unitConfigPath), Path.GetFullPath(appConfigPath), StringComparison.Ordinal);
    }

    /// <summary>Restarts the unit; the config file must already be written by the caller.</summary>
    public async Task<CoreServiceCommandResult> RestartAsync()
    {
        if (!IsUnitConfigPathConsistent(out var unitConfigPath, out var appConfigPath))
        {
            var mismatch = $"unit config path '{(unitConfigPath ?? "<unknown>")}' does not match the app config path '{appConfigPath}'";
            Logging.SaveLog($"{_tag}: {mismatch}");
            return new CoreServiceCommandResult(false, -2, mismatch);
        }

        if (!File.Exists(CoreServiceSpec.CoreBinaryPath))
        {
            var missing = $"core binary '{CoreServiceSpec.CoreBinaryPath}' is missing; the unit cannot start";
            Logging.SaveLog($"{_tag}: {missing}");
            return new CoreServiceCommandResult(false, -3, missing);
        }

        var result = await RunAsync(CoreServiceSpec.SudoPath, CoreServiceSpec.BuildSudoSystemctlArgs("restart"));
        if (!result.Success)
        {
            Logging.SaveLog($"{_tag}: systemctl restart {CoreServiceSpec.ServiceName} failed ({result.ExitCode}): {result.Output}");
        }
        return result;
    }

    /// <summary>Stops the unit. A stop of an already stopped unit is not an error for the caller.</summary>
    public async Task<CoreServiceCommandResult> StopAsync()
    {
        var result = await RunAsync(CoreServiceSpec.SudoPath, CoreServiceSpec.BuildSudoSystemctlArgs("stop"));
        if (!result.Success)
        {
            Logging.SaveLog($"{_tag}: systemctl stop {CoreServiceSpec.ServiceName} failed ({result.ExitCode}): {result.Output}");
        }
        return result;
    }

    /// <summary>
    ///     Starts the unit without rewriting the config (W16 bypass rollback). <c>start</c> is one of the
    ///     three verbs granted by <c>/etc/sudoers.d/90-v2rayn-liberty</c>, so no password is asked.
    ///     The config file must already exist: this path is used to bring the core back after a failed
    ///     <c>bypass on</c> or by <c>bypass off</c> when the app has no main window yet.
    /// </summary>
    public async Task<CoreServiceCommandResult> StartAsync()
    {
        var result = await RunAsync(CoreServiceSpec.SudoPath, CoreServiceSpec.BuildSudoSystemctlArgs("start"));
        if (!result.Success)
        {
            Logging.SaveLog($"{_tag}: systemctl start {CoreServiceSpec.ServiceName} failed ({result.ExitCode}): {result.Output}");
        }
        return result;
    }

    /// <summary>Reads the unit state without escalation; <c>is-active</c> needs no root.</summary>
    public async Task<ECoreServiceState> GetStateAsync()
    {
        var result = await RunAsync(CoreServiceSpec.SystemctlPath, CoreServiceSpec.BuildSystemctlArgs("is-active"));
        return CoreServiceSpec.ParseIsActive(result.Output, result.ExitCode);
    }

    /// <summary>True when the unit is active (or about to be).</summary>
    public async Task<bool> IsActiveAsync() => await GetStateAsync() is ECoreServiceState.Active or ECoreServiceState.Activating;

    /// <summary>
    ///     W12-F3: MainPID of the unit (0 when not running). <c>systemctl show</c> is readable without
    ///     escalation, so the pre-start port check can tell the unit's own core from a foreign
    ///     process sitting on the same port.
    /// </summary>
    public async Task<int> GetMainPidAsync()
    {
        var result = await RunAsync(CoreServiceSpec.SystemctlPath,
            ["show", "-p", "MainPID", "--value", CoreServiceSpec.ServiceName]);
        var output = result.Output.Trim().Split('\n').LastOrDefault()?.Trim();
        return int.TryParse(output, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ? pid : 0;
    }

    private static async Task<CoreServiceCommandResult> RunAsync(string fileName, IEnumerable<string> arguments)
    {
        try
        {
            var result = await Cli.Wrap(fileName)
                .WithArguments(arguments)
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync();

            var output = string.Join(
                Environment.NewLine,
                new[] { result.StandardOutput, result.StandardError }.Where(t => t.IsNotEmpty()).Select(t => t.Trim()));

            return new CoreServiceCommandResult(result.ExitCode == 0, result.ExitCode, output);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return new CoreServiceCommandResult(false, -1, ex.Message);
        }
    }
}
