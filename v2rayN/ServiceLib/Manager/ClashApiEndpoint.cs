using System.Net.Http.Headers;

namespace ServiceLib.Manager;

/// <summary>
///     Адрес и секрет Clash API ядра — один источник истины (G-13).
///     <para>
///         Порт не константа: <see cref="AppManager.StatePort2" /> = первый свободный от
///         <c>localPort + 5</c> (и <b>+1 при TUN</b>), поэтому снаружи его можно узнать только из
///         этого класса. Значение пишется в дескриптор <c>clash-api.json</c> (каталог состояния D5,
///         режим <c>0600</c>, вне git) — CLI/MCP читают адрес и секрет оттуда, а не из кода
///         (control layer B′: владелец ядра — Desktop-приложение, см. R-04).
///     </para>
///     <para>
///         Секрет — 32 байта CSPRNG → base64url (43 символа). Он попадает в генерируемый конфиг
///         sing-box (<c>experimental.clash_api.secret</c>) и mihomo (<c>secret:</c>), поэтому все
///         in-process потребители (Clash-вкладки, статистика, health-проба) обязаны присылать его же —
///         делают это через <see cref="CreateRequest" />. Без секрета любой локальный процесс мог читать
///         соединения и переключать узлы (T3).
///     </para>
///     <para>
///         Секрет переживает перезапуск приложения: при старте читается из дескриптора, иначе
///         сгенерировался бы новый, а ядро (singleton-служба) продолжало бы работать со старым
///         конфигом — это дало бы «тихий 401» на всех вкладках до ближайшего рестарта ядра.
///         Ротация — удаление дескриптора при остановленном приложении (следующий старт создаст новый
///         секрет и новый конфиг).
///     </para>
/// </summary>
public static class ClashApiEndpoint
{
    /// <summary>Имя файла-дескриптора в каталоге состояния; читают CLI/MCP.</summary>
    public const string DescriptorFileName = "clash-api.json";

    /// <summary>Схема дескриптора: версия контракта для внешних клиентов.</summary>
    public const string SchemaName = "v2rayn-liberty/clash-api/1";

    /// <summary>Минимальная длина принимаемого секрета (32 байта CSPRNG в base64url = 43 символа).</summary>
    public const int MinSecretLength = 32;

    private const int SecretBytes = 32;
    private const string Tag = "ClashApiEndpoint";

    private static readonly Lock Gate = new();
    private static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
    private static string? _secret;

    /// <summary>Loopback: Clash API слушает только localhost, наружу не публикуется.</summary>
    public static string Host => Global.Loopback;

    /// <summary>
    ///     Текущий порт Clash API (учитывает TUN +1). <c>0</c> — конфиг ещё не инициализирован;
    ///     в этом состоянии дескриптор не пишется, чтобы не публиковать ложный адрес.
    /// </summary>
    public static int Port
    {
        get
        {
            try
            {
                return AppManager.Instance.StatePort2;
            }
            catch (Exception ex)
            {
                Logging.SaveLog(Tag, ex);
                return 0;
            }
        }
    }

    public static string BaseUrl => $"{Global.HttpProtocol}{Host}:{Port}";

    /// <summary>Секрет Clash API: из дескриптора (если валиден) либо новый, один на процесс.</summary>
    public static string Secret
    {
        get
        {
            lock (Gate)
            {
                return _secret ??= LoadSecret() ?? CreateSecret();
            }
        }
    }

    /// <summary>Дескриптор адреса/секрета в каталоге состояния форка (D5).</summary>
    public static string DescriptorPath => Path.Combine(LibertyState.ResolveDirectory(), DescriptorFileName);

    /// <summary>Есть ли у Clash API секрет (поле для status/диагностики, сам секрет наружу не отдаётся).</summary>
    public static bool SecretPresent => Secret.Length >= MinSecretLength;

    /// <summary>
    ///     HTTP-запрос к Clash API с обязательным <c>Authorization: Bearer &lt;secret&gt;</c>.
    ///     Единственный способ обращаться к API: без заголовка ядро отвечает 401.
    /// </summary>
    public static HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, $"{BaseUrl}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Secret);
        return request;
    }

    /// <summary>Проставить заголовок авторизации на уже созданный запрос (совместимость с <c>HttpClient</c>).</summary>
    public static void ApplyAuthorization(HttpRequestMessage request)
        => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Secret);

    /// <summary>
    ///     Записать/обновить дескриптор. Идемпотентно: файл перезаписывается только при изменении
    ///     адреса, секрета или pid (status опрашивается часто, лишние записи не нужны).
    /// </summary>
    /// <returns><c>true</c>, если дескриптор записан (или уже актуален).</returns>
    public static bool Refresh()
    {
        var port = Port;
        if (port <= 0)
        {
            return false;
        }

        try
        {
            var path = DescriptorPath;
            var secret = Secret;
            if (IsUpToDate(path, port, secret))
            {
                return true;
            }

            var descriptor = new JsonObject
            {
                ["schema"] = SchemaName,
                ["host"] = Host,
                ["port"] = port,
                ["secret"] = secret,
                ["pid"] = Environment.ProcessId,
                ["started_at"] = StartedAt.ToString("O"),
                ["updated_at"] = DateTimeOffset.UtcNow.ToString("O"),
                ["source"] = "AppManager.StatePort2",
            };
            WriteAtomic(path, descriptor.ToJsonString(), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Logging.SaveLog($"{Tag}: descriptor written to {path} (port {port})");
            return true;
        }
        catch (Exception ex)
        {
            // Дескриптор — вспомогательный: приложение обязано работать и без него (как control layer).
            Logging.SaveLog($"{Tag}: refresh failed", ex);
            return false;
        }
    }

    /// <summary>Забыть секрет процесса — только для тестов (эмуляция нового старта приложения).</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _secret = null;
        }
    }

    private static bool IsUpToDate(string path, int port, string secret)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }
            var node = JsonUtils.ParseJson(File.ReadAllText(path)) as JsonObject;
            return node?["port"]?.GetValue<int>() == port
                   && node?["secret"]?.GetValue<string>() == secret
                   && node?["pid"]?.GetValue<int>() == Environment.ProcessId
                   && node?["host"]?.GetValue<string>() == Host
                   && node?["schema"]?.GetValue<string>() == SchemaName;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: descriptor read failed", ex);
            return false;
        }
    }

    /// <summary>
    ///     Секрет из существующего дескриптора. Невалидный/небезопасный файл игнорируется —
    ///     вызывающая сторона сгенерирует новый и перезапишет дескриптор с <c>0600</c>.
    /// </summary>
    private static string? LoadSecret()
    {
        try
        {
            var path = DescriptorPath;
            if (!File.Exists(path))
            {
                return null;
            }

            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(path);
                if ((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                             | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                {
                    Logging.SaveLog($"{Tag}: {path} mode {mode} is not 0600 — rotating secret");
                    return null;
                }
            }

            var node = JsonUtils.ParseJson(File.ReadAllText(path)) as JsonObject;
            var secret = node?["secret"]?.GetValue<string>();
            return secret is not null && IsValidSecret(secret) ? secret : null;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}: descriptor load failed", ex);
            return null;
        }
    }

    private static bool IsValidSecret(string secret)
        => secret.Length >= MinSecretLength
           && secret.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    private static string CreateSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(SecretBytes);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static void WriteAtomic(string path, string content, UnixFileMode mode)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = $"{path}.tmp-{Guid.NewGuid():N}";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        SetMode(temp, mode);
        File.Move(temp, path, true);
        SetMode(path, mode);
    }

    private static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }
}
