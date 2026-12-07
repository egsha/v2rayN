namespace ServiceLib.Manager;

/// <summary>
///     W12-F3: порты временных ядер тестов скорости (R3, <c>NetworkSpeedtestProbe</c>).
///     <para>
///         Живой дефект 07.12.2026: временное ядро теста поднималось рядом с рабочим клиентом, и при
///         конкуренции за локальные порты прогон давал «core start failed» / «no speed value».
///         Временное ядро не должно занимать порты приложения (по умолчанию 10808 — SOCKS/mixed,
///         10814 — Clash API): это порты рабочей службы, их конфликт валит и тест, и юнит.
///     </para>
///     <para>
///         Аллокатор выдаёт эфемерный loopback-порт от ОС (а не идёт по фиксированной базе
///         <c>speedtest + QueueNum</c>, где два параллельных прогона могли выбрать один номер),
///         никогда не возвращает порт приложения и держит каждый выданный номер зарезервированным
///         на <see cref="ReservationLifetime" /> — этого хватает, чтобы конфиг был записан и ядро
///         стартовало. Если свободный порт выделить не удалось, вызывающая сторона пропускает узел
///         с внятной причиной (INFO), а не пытается поднять ядро «на удачу».
///     </para>
/// </summary>
public static class TempCorePortAllocator
{
    private const string _tag = "TempCorePort";

    /// <summary>Сколько попыток взять эфемерный порт, прежде чем честно сдаться.</summary>
    public const int MaxAttempts = 8;

    /// <summary>Срок резервирования: покрывает запись конфига и старт временного ядра.</summary>
    public static readonly TimeSpan ReservationLifetime = TimeSpan.FromMinutes(2);

    /// <summary>Запасные значения на случай, если конфиг приложения ещё не инициализирован.</summary>
    private static readonly int[] DefaultMainPorts = [10808, 10814];

    private static readonly Lock Gate = new();
    private static readonly Dictionary<int, DateTimeOffset> Reserved = [];

    /// <summary>
    ///     Порты, которые занимает само приложение (все входы <see cref="EInboundProtocol" /> плюс
    ///     Clash API). Значения по умолчанию (10808, 10814) входят в набор всегда — даже если
    ///     конфиг ещё не загружен.
    /// </summary>
    public static IReadOnlyCollection<int> MainPorts()
    {
        var ports = new HashSet<int>(DefaultMainPorts);
        try
        {
            foreach (var protocol in Enum.GetValues<EInboundProtocol>())
            {
                var port = AppManager.Instance.GetLocalPort(protocol);
                if (port is > 0 and <= IPEndPoint.MaxPort)
                {
                    ports.Add(port);
                }
            }
            var clashApiPort = ClashApiEndpoint.Port;
            if (clashApiPort is > 0 and <= IPEndPoint.MaxPort)
            {
                ports.Add(clashApiPort);
            }
        }
        catch (Exception ex)
        {
            // Набор по умолчанию остаётся: он покрывает штатную раскладку 10808/10814.
            Logging.SaveLogDebug($"{_tag}: не удалось собрать порты приложения: {ex.Message}");
        }
        return ports;
    }

    /// <summary>Является ли порт портом приложения (такую проверку делают и тесты).</summary>
    public static bool IsMainPort(int port) => port > 0 && MainPorts().Contains(port);

    /// <summary>
    ///     Выдать изолированный loopback-порт для временного ядра либо <c>null</c>, если все попытки
    ///     неудачны. Порт остаётся зарезервированным до <see cref="Release" /> или истечения
    ///     <see cref="ReservationLifetime" />.
    /// </summary>
    public static int? TryAllocate() => TryAllocate(TryBindEphemeralPort);

    /// <summary>
    ///     Та же выдача с подменяемым источником эфемерных портов — тесты проверяют отказ, не
    ///     трогая общее состояние процесса (никаких статических «провайдеров»).
    /// </summary>
    internal static int? TryAllocate(Func<int?> ephemeralProvider)
    {
        lock (Gate)
        {
            PurgeExpiredReservations(DateTimeOffset.UtcNow);
            var mainPorts = MainPorts();
            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                var candidate = ephemeralProvider();
                if (candidate is not > 0 and <= IPEndPoint.MaxPort)
                {
                    continue;
                }
                if (mainPorts.Contains(candidate.Value) || Reserved.ContainsKey(candidate.Value))
                {
                    continue;
                }
                Reserved[candidate.Value] = DateTimeOffset.UtcNow + ReservationLifetime;
                return candidate.Value;
            }
        }
        return null;
    }

    /// <summary>Освободить порт после остановки временного ядра (идемпотентно).</summary>
    public static void Release(int port)
    {
        lock (Gate)
        {
            Reserved.Remove(port);
        }
    }

    /// <summary>Освободить порты всех узлов одного прогона теста.</summary>
    public static void Release(IEnumerable<ServerTestItem> items)
    {
        foreach (var item in items)
        {
            Release(item.Port);
        }
    }

    /// <summary>Сколько резервирований сейчас живо (диагностика/тесты).</summary>
    internal static int ReservedCountForTests
    {
        get
        {
            lock (Gate)
            {
                PurgeExpiredReservations(DateTimeOffset.UtcNow);
                return Reserved.Count;
            }
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Reserved.Clear();
        }
    }

    private static void PurgeExpiredReservations(DateTimeOffset now)
    {
        foreach (var (port, expiresAt) in Reserved.ToList())
        {
            if (expiresAt <= now)
            {
                Reserved.Remove(port);
            }
        }
    }

    /// <summary>
    ///     Эфемерный порт у ОС: слушатель на <c>127.0.0.1:0</c> отдаёт свободный номер и сразу
    ///     закрывается — дальше его займёт временное ядро. Гонка «между close и bind» возможна, но
    ///     она не наша: чужие процессы не участвуют в резервировании, их конфликт проявится как
    ///     понятная ошибка старта ядра, а не как порча рабочего порта.
    /// </summary>
    private static int? TryBindEphemeralPort()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return ((IPEndPoint)socket.LocalEndPoint!).Port;
        }
        catch (Exception ex)
        {
            Logging.SaveLogDebug($"{_tag}: не удалось взять эфемерный порт: {ex.Message}");
            return null;
        }
    }
}
