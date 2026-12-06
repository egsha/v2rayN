namespace ServiceLib.Common;

/// <summary>
///     Каталог состояния форка (D5): дескрипторы, токены, журнал инцидентов — то, что переживает
///     перезапуск приложения, но не является его данными. Один источник истины, чтобы control layer
///     (R5) и watchdog (R6) не разъезжались по путям.
///     <para>
///         Linux: <c>$XDG_STATE_HOME/v2rayN-Liberty</c> либо <c>~/.local/state/v2rayN-Liberty</c>.
///         Переопределение — переменная окружения <see cref="DirectoryEnvVar" /> (тесты,
///         альтернативная установка).
///     </para>
/// </summary>
public static class LibertyState
{
    /// <summary>Переопределение каталога состояния (тесты, альтернативная установка).</summary>
    public const string DirectoryEnvVar = "V2RAYN_LIBERTY_STATE_DIR";

    /// <summary>Журнал инцидентов устойчивости (R6); читается W13 п.10 и человеком.</summary>
    public const string IncidentLogFileName = "incidents.log";

    /// <summary>Разрешить каталог состояния для текущего пользователя.</summary>
    public static string ResolveDirectory()
    {
        var explicitDirectory = Environment.GetEnvironmentVariable(DirectoryEnvVar);
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            return Path.GetFullPath(NormalizeHome(explicitDirectory));
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Utils.IsLinux())
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
            var stateRoot = string.IsNullOrWhiteSpace(xdg) ? Path.Combine(home, ".local", "state") : xdg;
            return Path.Combine(stateRoot, DataHome.LinuxDirectoryName);
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, DataHome.LegacyDirectoryName, "state");
    }

    /// <summary>Путь журнала инцидентов по умолчанию (в каталоге состояния).</summary>
    public static string IncidentLogPath()
        => Path.Combine(ResolveDirectory(), IncidentLogFileName);

    /// <summary>Развернуть <c>~</c>/<c>~/…</c> в домашний каталог пользователя.</summary>
    public static string NormalizeHome(string path)
    {
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        }
        return path;
    }
}
