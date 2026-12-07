namespace ServiceLib.Common;

/// <summary>
///     The single source of truth for the application data directory (D5, G-04).
///     <para>
///         Every file the application persists hangs off <see cref="Utils.StartupPath" />, which in
///         turn resolves the directory here. Resolution order:
///         <list type="number">
///             <item>
///                 <c>V2RAYN_DATA_HOME</c> — an explicit directory (absolute, <c>~</c>-relative or
///                 relative to the current directory). The value <b>is</b> the data directory; it is
///                 not a parent into which the application directory is appended.
///             </item>
///             <item>
///                 Local-application-data mode (the install directory is not writable, or the
///                 variable above is set): on Linux <c>&lt;data root&gt;/v2rayN-Liberty</c>,
///                 on Windows/macOS <c>&lt;data root&gt;/v2rayN</c> (upstream layout, unchanged).
///             </item>
///             <item>Otherwise the directory next to the executable (portable mode).</item>
///         </list>
///     </para>
///     <para>
///         The legacy name <c>v2rayN</c> is the live data directory of the upstream/AUR client on
///         Linux (<c>~/.local/share/v2rayN</c>). The fork must never select it by default and never
///         write into it — see <see cref="DataHomeMigration" />.
///     </para>
/// </summary>
public static class DataHome
{
    /// <summary>Environment variable that selects the data directory explicitly.</summary>
    public const string EnvVar = "V2RAYN_DATA_HOME";

    /// <summary>
    ///     Internal, host-owned pin: the data directory already resolved by the host process.
    ///     It exists for hosts that keep their own layout on top of a public variable — WebAPI
    ///     still treats <c>V2RAYN_DATA_HOME</c> as an XDG-style root and appends its application
    ///     directory — and for the children they spawn (native restart/update inherit the
    ///     environment and must not re-append anything). The pin wins over <see cref="EnvVar" />
    ///     and is resolved exactly like it.
    /// </summary>
    public const string ResolvedEnvVar = "V2RAYN_LIBERTY_DATA_DIR";

    /// <summary>Directory the fork uses inside the XDG/local application-data root on Linux (D5).</summary>
    public const string LinuxDirectoryName = "v2rayN-Liberty";

    /// <summary>
    ///     Upstream directory name. Kept for Windows/macOS (their layout must not change) and used
    ///     by the migration check as the legacy directory the fork reads for a notice only.
    /// </summary>
    public const string LegacyDirectoryName = "v2rayN";

    /// <summary>
    ///     Normalizes an explicit data-directory value. <c>~</c> is expanded against
    ///     <paramref name="homeDirectory" />, a relative path is resolved against
    ///     <paramref name="currentDirectory" />. Returns <c>null</c> for an unset/blank/invalid value.
    /// </summary>
    public static string? Normalize(string? value, string? homeDirectory, string? currentDirectory)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var path = value.Trim();
        if (path is "~" || path == "~/" || path == "~\\")
        {
            path = homeDirectory ?? string.Empty;
        }
        else if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            path = Path.Combine(homeDirectory ?? string.Empty, path[2..]);
        }

        try
        {
            var fullPath = Path.GetFullPath(
                path,
                string.IsNullOrEmpty(currentDirectory) ? Environment.CurrentDirectory : currentDirectory);

            // One directory must have exactly one spelling: "/a/b/" and "/a/b" are the same place,
            // and IsSamePath/IsUnder compare strings. Roots ("/" , "C:\") keep their separator.
            return Path.TrimEndingDirectorySeparator(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Pure default for the "data lives in the local application-data root" mode.</summary>
    public static string ResolveLocalAppData(string localApplicationDataRoot, bool isLinux)
        => Path.Combine(localApplicationDataRoot, isLinux ? LinuxDirectoryName : LegacyDirectoryName);

    /// <summary>
    ///     Data directory selected by <see cref="ResolvedEnvVar" /> (host pin) or
    ///     <see cref="EnvVar" />, normalized; <c>null</c> when neither is set. These are the only
    ///     places that read the two variables, and the check stays cheap in the common case
    ///     (<see cref="Utils.StartupPath" /> calls it on every data path).
    /// </summary>
    public static string? Explicit()
    {
        var resolved = Environment.GetEnvironmentVariable(ResolvedEnvVar);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            return Normalize(resolved, HomeDirectory(), Environment.CurrentDirectory);
        }

        var value = Environment.GetEnvironmentVariable(EnvVar);
        return string.IsNullOrWhiteSpace(value)
            ? null
            : Normalize(value, HomeDirectory(), Environment.CurrentDirectory);
    }

    /// <summary>
    ///     Home directory of the current user: the source of <c>~</c> expansion in paths.
    ///     The unit does NOT use the <c>%h</c> specifier: in a system unit it means the home of
    ///     the manager (root), so <c>CoreServiceSpec.UnitHomeDirectory</c> is written literally.
    /// </summary>
    public static string HomeDirectory()
        => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The local application-data root of this process (<c>XDG_DATA_HOME</c> on Linux).</summary>
    public static string LocalApplicationDataRoot()
        => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>Default directory used in local-application-data mode on the current host.</summary>
    public static string LocalAppDataDirectory()
        => ResolveLocalAppData(LocalApplicationDataRoot(), OperatingSystem.IsLinux());

    /// <summary>
    ///     The upstream/AUR data directory (<c>~/.local/share/v2rayN</c> on Linux). Read-only for the
    ///     fork: it is a foreign, live installation (T5).
    /// </summary>
    public static string LegacyDirectory()
        => Path.Combine(LocalApplicationDataRoot(), LegacyDirectoryName);

    /// <summary>True when both paths name the same directory (case-insensitive on Windows).</summary>
    public static bool IsSamePath(string? first, string? second)
    {
        var normalizedFirst = Normalize(first, HomeDirectory(), Environment.CurrentDirectory);
        var normalizedSecond = Normalize(second, HomeDirectory(), Environment.CurrentDirectory);
        return normalizedFirst is not null
            && normalizedSecond is not null
            && string.Equals(
                normalizedFirst,
                normalizedSecond,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>True when <paramref name="path" /> is strictly inside <paramref name="directory" />.</summary>
    public static bool IsUnder(string? path, string? directory)
    {
        var normalizedPath = Normalize(path, HomeDirectory(), Environment.CurrentDirectory);
        var normalizedDirectory = Normalize(directory, HomeDirectory(), Environment.CurrentDirectory);
        if (normalizedPath is null || normalizedDirectory is null || IsSamePath(normalizedPath, normalizedDirectory))
        {
            return false;
        }

        var separator = Path.DirectorySeparatorChar;
        var prefix = normalizedDirectory.TrimEnd(separator, Path.AltDirectorySeparatorChar) + separator;
        return normalizedPath.StartsWith(
            prefix,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
