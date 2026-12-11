namespace ServiceLib.Services;

/// <summary>Имена событий журнала инцидентов (стабильные строки для W13 п.10 и внешних парсеров).</summary>
public static class IncidentEvent
{
    /// <summary>Обнаружен провал health-check: связи нет, начинается инцидент.</summary>
    public const string Detected = "detected";

    /// <summary>Выполнено действие восстановления (перезапуск ядра / переключение узла).</summary>
    public const string Action = "action";

    /// <summary>Связь восстановлена; <c>downtime_s</c> — длительность инцидента.</summary>
    public const string Recovered = "recovered";

    /// <summary>Попытки исчерпаны; следующий цикл — не раньше <c>next_check_in_s</c>.</summary>
    public const string Exhausted = "exhausted";

    /// <summary>Периодический ре-тест всех серверов (R6) — не инцидент, но нужен W13.</summary>
    public const string Retest = "retest";

    /// <summary>
    ///     Bypass включён/выключен (W16 §9): не инцидент устойчивости, а смена режима. Пишется
    ///     fail-safe'ом (<c>WatchdogItem.BypassOnExhausted</c>) и ручными командами из watchdog-контекста.
    /// </summary>
    public const string Bypass = "bypass";
}

/// <summary>
///     Одна строка журнала инцидентов (R6). Пишется как JSON Lines: одна запись — одна строка,
///     удобно грепать и парсить без чтения всего файла.
/// </summary>
public sealed record IncidentRecord
{
    /// <summary>Момент записи (UTC).</summary>
    public DateTimeOffset Ts { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Событие из <see cref="IncidentEvent" />.</summary>
    public string Event { get; init; } = IncidentEvent.Detected;

    /// <summary>Что запустило запись: <c>watchdog</c> (health-check) или <c>retest</c>.</summary>
    public string Trigger { get; init; } = "watchdog";

    /// <summary>Номер попытки восстановления (1-based); <c>null</c> для событий без действия.</summary>
    public int? Attempt { get; init; }

    /// <summary><c>reconnect</c> (перезапуск текущего узла) или <c>failover</c> (смена узла).</summary>
    public string? Action { get; init; }

    /// <summary>Узел, на который переключались (для <c>failover</c>).</summary>
    public string? Target { get; init; }

    /// <summary>Результат: <c>ok</c>/<c>failed</c> для действия, <c>recovered</c>/<c>exhausted</c> для инцидента.</summary>
    public string? Result { get; init; }

    /// <summary>Текст ошибки, если действие/проверка провалились.</summary>
    public string? Error { get; init; }

    /// <summary>Свободное пояснение (причина провала, что именно проверялось).</summary>
    public string? Detail { get; init; }

    /// <summary>Живо ли было ядро на момент проверки.</summary>
    public bool? CoreAlive { get; init; }

    /// <summary>Была ли связь наружу на момент проверки.</summary>
    public bool? ExternalAlive { get; init; }

    /// <summary>Длительность без связи (от обнаружения до восстановления/исчерпания), секунды.</summary>
    public double? DowntimeS { get; init; }

    /// <summary>Через сколько секунд watchdog вернётся к проверке после исчерпания попыток.</summary>
    public int? NextCheckInS { get; init; }
}

/// <summary>
///     Журнал инцидентов устойчивости (R6): <c>~/.local/state/v2rayN-Liberty/incidents.log</c>.
///     <para>
///         Формат — JSON Lines, схема <see cref="SchemaName" />: <c>ts</c>, <c>event</c>,
///         <c>trigger</c>, <c>action</c>, <c>target</c>, <c>result</c>, <c>error</c>, <c>detail</c>,
///         <c>core_alive</c>, <c>external_alive</c>, <c>downtime_s</c>, <c>next_check_in_s</c>.
///         Журнал пригоден для W13 п.10: восстановление видно парой <c>detected</c> → <c>recovered</c>
///         с метрикой <c>downtime_s</c>.
///     </para>
///     <para>
///         Запись не роняет вызывающего: ошибка ввода-вывода уходит в общий лог приложения,
///         восстановление связи важнее журнала.
///     </para>
/// </summary>
public sealed class IncidentJournal(string path)
{
    /// <summary>Имя схемы записей — первое, что проверяет внешний парсер.</summary>
    public const string SchemaName = "v2rayn-liberty/incident/1";

    private static readonly string _tag = "IncidentJournal";
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Путь файла журнала.</summary>
    public string FilePath { get; } = Path.GetFullPath(path);

    /// <summary>Журнал в каталоге состояния по умолчанию (D5).</summary>
    public static IncidentJournal CreateDefault() => new(LibertyState.IncidentLogPath());

    /// <summary>JSON-строка без экранирования кириллицы: журнал читает человек, а не только парсер.</summary>
    private static readonly JsonSerializerOptions _lineOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Записать одну строку. Возвращает строку (для тестов/диагностики) или <c>null</c> при сбое.</summary>
    public async Task<string?> AppendAsync(IncidentRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        var line = Serialize(record);
        await _gate.WaitAsync(ct);
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite,
                bufferSize: 4096, useAsync: true);
            await using var writer = new StreamWriter(stream);
            await writer.WriteLineAsync(line.AsMemory(), ct);
            await writer.FlushAsync(ct);
            return line;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: cannot append to {FilePath}", ex);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Сериализовать запись в одну строку JSON (без перевода строки).</summary>
    public static string Serialize(IncidentRecord record)
    {
        var json = new JsonObject
        {
            ["schema"] = SchemaName,
            ["ts"] = record.Ts.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
            ["event"] = record.Event,
            ["trigger"] = record.Trigger,
            ["attempt"] = record.Attempt,
            ["action"] = record.Action,
            ["target"] = record.Target,
            ["result"] = record.Result,
            ["error"] = record.Error,
            ["detail"] = record.Detail,
            ["core_alive"] = record.CoreAlive,
            ["external_alive"] = record.ExternalAlive,
            ["downtime_s"] = record.DowntimeS is null ? null : Math.Round(record.DowntimeS.Value, 3),
            ["next_check_in_s"] = record.NextCheckInS,
        };

        return json.ToJsonString(_lineOptions);
    }
}
