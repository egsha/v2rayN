namespace ServiceLib.Common;

/// <summary>What the one-time data-directory check did (D5, G-04).</summary>
public enum EDataHomeMigrationState
{
    /// <summary>Nothing to report: the directory already has data, or there is no previous directory.</summary>
    NotApplicable = 0,

    /// <summary>The directory is new and a previous one was found: a notice was written, nothing was copied.</summary>
    FreshWithLegacyData = 1,

    /// <summary>An explicit <c>--import-from</c> copy succeeded.</summary>
    Imported = 2,

    /// <summary>An explicit <c>--import-from</c> copy was refused or failed; the message says why.</summary>
    ImportFailed = 3,
}

/// <summary>Result of the startup check. <see cref="Message" /> is user-facing and safe to log or show.</summary>
public sealed record DataHomeMigrationResult(
    EDataHomeMigrationState State,
    string Message,
    string? SourceDirectory = null)
{
    /// <summary>True when the message must reach the user (log, notice file, installer hint).</summary>
    public bool HasNotice => State is EDataHomeMigrationState.FreshWithLegacyData or EDataHomeMigrationState.ImportFailed;
}

/// <summary>
///     Startup contract of the new data directory (D5, G-04).
///     <para>
///         The fork never copies a previous installation by itself. When the new directory is empty
///         and a previous one exists, it only writes a notice (log + <c>data-dir-notice.txt</c>) that
///         explains the situation and how to import deliberately. A copy happens only on an explicit
///         <c>--import-from &lt;path&gt;</c> argument, and only into an empty directory.
///     </para>
///     <para>
///         The previous directory is read, never written: on this machine it may be the live data
///         directory of the AUR client (T5, two writers, different schema versions).
///     </para>
/// </summary>
public static class DataHomeMigration
{
    /// <summary>Command-line option that triggers the explicit import.</summary>
    public const string ImportOption = "--import-from";

    /// <summary>Notice file written into the new data directory (the only file the check creates).</summary>
    public const string NoticeFileName = "data-dir-notice.txt";

    /// <summary>
    ///     Entries copied by an explicit import: settings and profiles
    ///     (<c>guiConfigs</c> holds <c>guiNConfig.json</c> and <c>guiNDB.db</c>) plus the generated
    ///     core configs. Core binaries (<c>bin/</c>), logs and temporary files are never copied.
    /// </summary>
    public static readonly IReadOnlyList<string> ImportedEntries = ["guiConfigs", "binConfigs"];

    /// <summary>Files whose presence means "this directory already holds a v2rayN data set".</summary>
    public static readonly IReadOnlyList<string> DataMarkers =
    [
        Path.Combine("guiConfigs", Global.ConfigFileName),
        Path.Combine("guiConfigs", Global.ConfigDbFileName),
    ];

    /// <summary>Last result of <see cref="Run()" />; the UI layer (W08/W11) may surface it.</summary>
    public static DataHomeMigrationResult? LastResult { get; private set; }

    /// <summary>
    ///     Parses <c>--import-from &lt;path&gt;</c> / <c>--import-from=&lt;path&gt;</c> from a raw
    ///     argument list. Pure: no environment, no file system.
    /// </summary>
    public static string? ParseImportFrom(IReadOnlyList<string>? arguments)
    {
        if (arguments is null)
        {
            return null;
        }

        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i]?.Trim();
            if (argument is null)
            {
                continue;
            }

            if (argument.StartsWith(ImportOption + "=", StringComparison.Ordinal))
            {
                var inlineValue = argument[(ImportOption.Length + 1)..].Trim();
                return inlineValue.Length == 0 ? null : inlineValue;
            }

            if (string.Equals(argument, ImportOption, StringComparison.Ordinal))
            {
                var value = i + 1 < arguments.Count ? arguments[i + 1]?.Trim() : null;
                return string.IsNullOrEmpty(value) ? null : value;
            }
        }

        return null;
    }

    /// <summary>True when the directory holds a v2rayN data set (a settings file or the profile database).</summary>
    public static bool HasData(string? directory)
    {
        var normalized = DataHome.Normalize(directory, DataHome.HomeDirectory(), Environment.CurrentDirectory);
        return normalized is not null
            && DataMarkers.Any(marker => File.Exists(Path.Combine(normalized, marker)));
    }

    /// <summary>
    ///     True when the directory already holds user profiles. This is the only thing an explicit
    ///     import must never overwrite: a first start of the fork creates the settings file and an
    ///     empty database, and importing into such a directory is exactly the intended flow.
    ///     On any read error the answer is "yes" (conservative: assume the data is valuable).
    /// </summary>
    public static bool HasProfiles(string? directory)
    {
        var normalized = DataHome.Normalize(directory, DataHome.HomeDirectory(), Environment.CurrentDirectory);
        if (normalized is null)
        {
            return true;
        }

        var database = Path.Combine(normalized, "guiConfigs", Global.ConfigDbFileName);
        if (!File.Exists(database))
        {
            return false;
        }

        try
        {
            using var connection = new SQLiteConnection(database, SQLiteOpenFlags.ReadOnly);
            return connection.ExecuteScalar<int>("SELECT COUNT(*) FROM ProfileItem") > 0;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"DataHomeMigration: cannot read '{database}' ({ex.Message}); assuming it holds profiles");
            return true;
        }
    }

    /// <summary>Startup hook used by <see cref="Manager.AppManager.InitApp" />: environment + command line.</summary>
    public static DataHomeMigrationResult Run()
        => Run(
            Utils.StartupPath(),
            ParseImportFrom(Environment.GetCommandLineArgs().Skip(1).ToArray()),
            DataHome.LegacyDirectory());

    /// <summary>
    ///     Startup hook with explicit inputs (kept free of the process environment so it can be tested).
    /// </summary>
    /// <param name="dataDirectory">The data directory the application is about to use.</param>
    /// <param name="importFrom">Value of <c>--import-from</c>, or <c>null</c>.</param>
    /// <param name="legacyDirectory">Previous directory to report (never copied by this call), or <c>null</c>.</param>
    public static DataHomeMigrationResult Run(string dataDirectory, string? importFrom, string? legacyDirectory = null)
    {
        var target = DataHome.Normalize(dataDirectory, DataHome.HomeDirectory(), Environment.CurrentDirectory)
            ?? throw new ArgumentException($"Invalid data directory: '{dataDirectory}'", nameof(dataDirectory));

        if (!string.IsNullOrWhiteSpace(importFrom))
        {
            var imported = Import(importFrom, target);
            LastResult = imported;
            return imported;
        }

        if (HasData(target))
        {
            return LastResult = new DataHomeMigrationResult(
                EDataHomeMigrationState.NotApplicable,
                $"Data directory '{target}' already contains data; no migration is required.");
        }

        var legacy = DataHome.Normalize(legacyDirectory, DataHome.HomeDirectory(), Environment.CurrentDirectory);
        if (legacy is null || DataHome.IsSamePath(legacy, target) || !Directory.Exists(legacy))
        {
            return LastResult = new DataHomeMigrationResult(
                EDataHomeMigrationState.NotApplicable,
                $"Data directory '{target}' is new; no previous data directory was found.");
        }

        var message = BuildNotice(target, legacy);
        TryWriteNotice(target, message);
        return LastResult = new DataHomeMigrationResult(
            EDataHomeMigrationState.FreshWithLegacyData, message, legacy);
    }

    /// <summary>
    ///     Copies the settings/profile entries of an explicit source into an empty target directory.
    ///     Refuses to overwrite existing data, to copy a directory into itself, and to read a source
    ///     that is not a v2rayN data directory.
    /// </summary>
    public static DataHomeMigrationResult Import(string sourceDirectory, string targetDirectory)
    {
        var source = DataHome.Normalize(sourceDirectory, DataHome.HomeDirectory(), Environment.CurrentDirectory);
        var target = DataHome.Normalize(targetDirectory, DataHome.HomeDirectory(), Environment.CurrentDirectory);

        if (source is null)
        {
            return Failed($"'--import-from' needs a directory, got '{sourceDirectory}'.");
        }
        if (target is null)
        {
            return Failed($"The data directory is invalid: '{targetDirectory}'.");
        }
        if (!Directory.Exists(source))
        {
            return Failed($"The import source '{source}' does not exist.");
        }
        if (DataHome.IsSamePath(source, target) || DataHome.IsUnder(source, target) || DataHome.IsUnder(target, source))
        {
            return Failed($"Refusing to import '{source}' into itself ('{target}').");
        }
        if (!HasData(source))
        {
            return Failed(
                $"'{source}' does not look like a v2rayN data directory: neither "
                + $"'{Path.Combine("guiConfigs", Global.ConfigFileName)}' nor "
                + $"'{Path.Combine("guiConfigs", Global.ConfigDbFileName)}' was found.");
        }
        if (HasProfiles(target))
        {
            return Failed(
                $"The data directory '{target}' already holds profiles; an explicit import never overwrites them "
                + "(remove the directory or point V2RAYN_DATA_HOME elsewhere if the import is intended).");
        }

        var copied = new List<string>();
        try
        {
            _ = Directory.CreateDirectory(target);
            foreach (var entry in ImportedEntries)
            {
                var from = Path.Combine(source, entry);
                var to = Path.Combine(target, entry);
                if (Directory.Exists(from))
                {
                    FileUtils.CopyDirectory(from, to, true, true);
                    copied.Add(entry + Path.DirectorySeparatorChar);
                }
                else if (File.Exists(from))
                {
                    File.Copy(from, to, true);
                    copied.Add(entry);
                }
            }
        }
        catch (Exception ex)
        {
            return Failed(
                $"Import from '{source}' failed after [{string.Join(", ", copied)}]: {ex.Message}. "
                + $"The partial copy is in '{target}'; remove it before retrying.");
        }

        if (copied.Count == 0)
        {
            return Failed(
                $"Nothing was imported from '{source}': none of [{string.Join(", ", ImportedEntries)}] exists.");
        }

        TryDeleteNotice(target);
        return new DataHomeMigrationResult(
            EDataHomeMigrationState.Imported,
            $"Imported [{string.Join(", ", copied)}] from '{source}' into '{target}'. "
            + "Profile database schema migration is performed by the application on the next start.",
            source);
    }

    /// <summary>The user-facing notice for "new directory, previous directory found, nothing copied".</summary>
    public static string BuildNotice(string dataDirectory, string legacyDirectory)
    {
        var exeName = Utils.GetExeName(Global.AppName);
        return $"""
            === v2rayN-Liberty: каталог данных создан впервые ===
            Каталог данных: {dataDirectory}
            Найден прежний каталог: {legacyDirectory} — ничего не скопировано, каталог не изменён.
            Подписки и настройки не переносятся автоматически: база профилей другого клиента не должна
            попасть в форк без явного решения (у клиентов разные версии схемы).
            Явный импорт подписок/профилей/настроек (бинарники bin/ не копируются):
              {exeName} --import-from {legacyDirectory}
            Импорт возможен, пока в новом каталоге нет профилей; перед импортом закройте другой клиент,
            чтобы не читать его базу на ходу.
            === v2rayN-Liberty: new data directory ===
            Data directory: {dataDirectory}
            Previous directory: {legacyDirectory} (nothing was copied, it was left untouched)
            Import explicitly with: {exeName} --import-from {legacyDirectory}
            """;
    }

    private static DataHomeMigrationResult Failed(string message)
        => new(EDataHomeMigrationState.ImportFailed, message);

    private static void TryWriteNotice(string dataDirectory, string message)
    {
        try
        {
            _ = Directory.CreateDirectory(dataDirectory);
            var path = Path.Combine(dataDirectory, NoticeFileName);
            if (!File.Exists(path) || !string.Equals(File.ReadAllText(path), message, StringComparison.Ordinal))
            {
                File.WriteAllText(path, message + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            // A notice that cannot be written must not stop the application.
            Logging.SaveLog($"DataHomeMigration: could not write '{NoticeFileName}': {ex.Message}");
        }
    }

    private static void TryDeleteNotice(string dataDirectory)
    {
        try
        {
            var path = Path.Combine(dataDirectory, NoticeFileName);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"DataHomeMigration: could not remove '{NoticeFileName}': {ex.Message}");
        }
    }
}
