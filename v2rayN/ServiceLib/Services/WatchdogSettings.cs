namespace ServiceLib.Services;

/// <summary>
///     Нормализованные параметры исполнителя устойчивости (R6). Значения из конфига
///     (<see cref="WatchdogItem" />) ограничиваются разумными рамками, чтобы конфиг не мог
///     устроить шторм перезапусков или health-check дольше 5 секунд.
///     <para>
///         Дефолты: проверка раз в 60 с, таймаут 5 с, до 3 действий за инцидент, backoff 10→20→40 с
///         (потолок 120 с), пауза после исчерпания 10 мин, до 2 альтернативных узлов в failover,
///         ре-тесты всех серверов раз в 6 ч (отключаемы).
///     </para>
/// </summary>
public sealed record WatchdogSettings
{
    /// <summary>Внешний адрес проверки по умолчанию (тот же, что у health-check CLI R5).</summary>
    public const string DefaultHealthUrl = "https://api.ipify.org";

    /// <summary>Период проверки живости.</summary>
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Таймаут одного health-check; по требованию R6 — не больше 5 с.</summary>
    public TimeSpan HealthTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Внешний адрес сквозной проверки через туннель.</summary>
    public string HealthUrl { get; init; } = DefaultHealthUrl;

    /// <summary>Максимум действий восстановления на один инцидент (лимит попыток).</summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>Базовая пауза backoff перед вторым и последующими действиями.</summary>
    public TimeSpan BackoffBase { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Потолок backoff.</summary>
    public TimeSpan BackoffMax { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>Пауза после исчерпания попыток: следующий цикл не раньше, чем через неё.</summary>
    public TimeSpan CooldownAfterExhausted { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Сколько альтернативных узлов разрешено пробовать в failover за инцидент.</summary>
    public int FailoverMaxNodes { get; init; } = 2;

    /// <summary>Периодические ре-тесты всех серверов включены.</summary>
    public bool RetestEnabled { get; init; } = true;

    /// <summary>Интервал периодических ре-тестов.</summary>
    public TimeSpan RetestInterval { get; init; } = TimeSpan.FromHours(6);

    /// <summary>Watchdog включён целиком.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    ///     W16 §9 fail-safe: при исчерпании попыток включить bypass (мёртвый TUN не держит трафик).
    ///     Дефолт <c>false</c> — поведение меняется только по решению Слушателя.
    /// </summary>
    public bool BypassOnExhausted { get; init; }

    /// <summary>Пауза backoff перед действием с номером <paramref name="attempt" /> (1 — без паузы).</summary>
    public TimeSpan BackoffBefore(int attempt)
    {
        if (attempt <= 1)
        {
            return TimeSpan.Zero;
        }

        // Экспоненциальный рост: base, 2·base, 4·base… но не выше потолка.
        var exponent = Math.Min(attempt - 2, 30);
        var multiplier = Math.Pow(2, exponent);
        var ticks = BackoffBase.Ticks * multiplier;
        return ticks >= BackoffMax.Ticks ? BackoffMax : TimeSpan.FromTicks((long)ticks);
    }

    /// <summary>Собрать параметры из конфига, отбросив нелепые значения (0/отрицательные → дефолт).</summary>
    public static WatchdogSettings FromConfig(WatchdogItem? item)
    {
        item ??= new WatchdogItem();

        var checkInterval = Clamp(item.CheckIntervalSeconds, 60, 15, 3600);
        // R6: health-check не дольше 5 секунд — верхняя грань не расширяется конфигом.
        var healthTimeout = Clamp(item.HealthTimeoutSeconds, 5, 1, 5);
        var maxAttempts = Clamp(item.MaxAttempts, 3, 1, 10);
        var backoffBase = Clamp(item.BackoffBaseSeconds, 10, 1, 600);
        var backoffMax = Math.Max(backoffBase, Clamp(item.BackoffMaxSeconds, 120, backoffBase, 3600));
        var cooldown = Clamp(item.CooldownSeconds, 600, 60, 86400);
        var failoverMaxNodes = Clamp(item.FailoverMaxNodes, 2, 0, 5);
        var retestInterval = Clamp(item.RetestIntervalMinutes, 360, 15, 10080);

        return new WatchdogSettings
        {
            Enabled = item.IsEnabled,
            CheckInterval = TimeSpan.FromSeconds(checkInterval),
            HealthTimeout = TimeSpan.FromSeconds(healthTimeout),
            HealthUrl = NormalizeUrl(item.HealthUrl),
            MaxAttempts = maxAttempts,
            BackoffBase = TimeSpan.FromSeconds(backoffBase),
            BackoffMax = TimeSpan.FromSeconds(backoffMax),
            CooldownAfterExhausted = TimeSpan.FromSeconds(cooldown),
            FailoverMaxNodes = failoverMaxNodes,
            RetestEnabled = item.IsRetestEnabled,
            RetestInterval = TimeSpan.FromMinutes(retestInterval),
            BypassOnExhausted = item.IsBypassOnExhaustedEnabled,
        };
    }

    /// <summary>0/отрицательное значение означает «не задано» и заменяется дефолтом.</summary>
    private static int Clamp(int value, int fallback, int min, int max)
        => value <= 0 ? fallback : Math.Clamp(value, min, max);

    private static string NormalizeUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultHealthUrl;
        }

        var url = value.Trim();
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? url
            : DefaultHealthUrl;
    }
}
