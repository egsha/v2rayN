namespace ServiceLib.Services;

/// <summary>Один сервер в фоновом прогоне (IndexId — ссылка на профиль в БД).</summary>
public sealed record SpeedtestTarget(string IndexId, string? Remarks = null);

/// <summary>Параметры фонового прогона.</summary>
public sealed record SpeedtestBatchOptions
{
    public int MaxConcurrency { get; init; } = Global.SpeedTestAutoConcurrencyDefault;

    public TimeSpan NodeTimeout { get; init; } = TimeSpan.FromSeconds(Global.SpeedTestAutoNodeTimeoutSecondsDefault);

    public bool Download { get; init; } = true;

    public bool Upload { get; init; } = true;

    /// <summary>
    ///     Собирать гео-признак страны узла (R2). Не зависит от UI-флага <c>HideColumnIpInfo</c>:
    ///     страна нужна алгоритму автовыбора, а не только колонке «IP/страна».
    /// </summary>
    public bool CollectCountry { get; init; } = true;

    /// <summary>Сохранять результаты в БД по завершении прогона (в юнит-тестах отключается).</summary>
    public bool PersistResults { get; init; } = true;
}

/// <summary>Результат теста одного сервера. Скорости — в МБ/с (хранение, R-06).</summary>
public sealed record SpeedtestNodeOutcome(
    string IndexId,
    bool Success,
    int DelayMs,
    decimal DownloadMBps,
    decimal UploadMBps,
    string? Error)
{
    public const string TimeoutError = "timeout";

    public static SpeedtestNodeOutcome Failed(string indexId, string error) =>
        new(indexId, false, 0, 0m, 0m, error);
}

/// <summary>Снимок прогресса фонового прогона.</summary>
public sealed record SpeedtestBatchProgress(int Total, int Completed, int Failed, int Running)
{
    public static SpeedtestBatchProgress Empty { get; } = new(0, 0, 0, 0);

    public int Done => Completed + Failed;

    public bool IsFinished => Total > 0 && Done >= Total;
}

/// <summary>Проверка одного сервера: пинг + download + upload. Реализация может быть сетевой или тестовой.</summary>
public interface ISpeedtestTargetProbe
{
    Task<SpeedtestNodeOutcome> ProbeAsync(SpeedtestTarget target, SpeedtestBatchOptions options, CancellationToken ct);
}

/// <summary>
///     Очередь фонового теста всех серверов (R3): не более N одновременно, таймаут на узел,
///     падение одного теста не ломает очередь, повторный запуск отменяет предыдущий прогон.
///     Сетевой слой инжектируется через <see cref="ISpeedtestTargetProbe" />, поэтому очередь
///     полностью проверяется юнит-тестами без выхода в сеть.
/// </summary>
public sealed class SpeedtestBatchQueue(ISpeedtestTargetProbe probe)
{
    /// <summary>Жёсткий верхний предел параллелизма: больше — уже нагрузочный тест канала, а не выбор сервера.</summary>
    public const int MaxSupportedConcurrency = 8;

    private static readonly string _tag = "SpeedtestBatchQueue";
    private readonly Lock _lock = new();
    private CancellationTokenSource? _currentCts;
    private long _runSeq;
    private long _currentRunId;

    /// <summary>Идёт ли прогон прямо сейчас.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>Последний опубликованный прогресс.</summary>
    public SpeedtestBatchProgress Progress { get; private set; } = SpeedtestBatchProgress.Empty;

    /// <summary>Результат по каждому завершённому серверу (для обновления UI).</summary>
    public event Action<SpeedtestNodeOutcome>? NodeCompleted;

    /// <summary>Изменение прогресса (для индикатора в UI).</summary>
    public event Action<SpeedtestBatchProgress>? ProgressChanged;

    /// <summary>
    ///     Запустить прогон. Предыдущий незавершённый прогон отменяется (сценарий «подписка обновилась
    ///     повторно»). Метод не бросает исключений наружу: ошибки узлов попадают в outcome/лог.
    /// </summary>
    public Task<SpeedtestBatchProgress> RunAsync(IReadOnlyList<SpeedtestTarget> targets,
        SpeedtestBatchOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        options ??= new SpeedtestBatchOptions();

        CancellationTokenSource? previous;
        CancellationTokenSource runCts;
        long runId;
        lock (_lock)
        {
            previous = _currentCts;
            runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _currentCts = runCts;
            runId = ++_runSeq;
            _currentRunId = runId;
            IsRunning = true;
        }

        // Отмена предыдущего прогона вне блокировки: его continuation сам решает, кто «текущий».
        TryCancel(previous);

        return RunCoreAsync(targets.ToList(), options, runCts, runId);
    }

    /// <summary>Остановить текущий прогон (кнопка Stop / выход из приложения).</summary>
    public void Stop()
    {
        lock (_lock)
        {
            TryCancel(_currentCts);
        }
    }

    private async Task<SpeedtestBatchProgress> RunCoreAsync(List<SpeedtestTarget> targets,
        SpeedtestBatchOptions options, CancellationTokenSource runCts, long runId)
    {
        var runToken = runCts.Token;
        var total = targets.Count;
        // Вот здесь ограничивается параллелизм фонового прогона: не более N воркеров.
        var concurrency = Math.Clamp(options.MaxConcurrency, 1, MaxSupportedConcurrency);
        var completed = 0;
        var failed = 0;
        var finalProgress = SpeedtestBatchProgress.Empty;

        Publish(new SpeedtestBatchProgress(total, 0, 0, Math.Min(concurrency, total)), runId);

        try
        {
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = concurrency,
                CancellationToken = runToken,
            };

            await Parallel.ForEachAsync(targets, parallelOptions, async (target, innerCt) =>
            {
                var outcome = await RunNodeAsync(target, options, runToken, innerCt);
                if (outcome is null)
                {
                    return;
                }

                if (outcome.Success)
                {
                    Interlocked.Increment(ref completed);
                }
                else
                {
                    Interlocked.Increment(ref failed);
                }

                var done = Volatile.Read(ref completed) + Volatile.Read(ref failed);
                Publish(new SpeedtestBatchProgress(total, completed, failed, Math.Max(0, Math.Min(concurrency, total - done))),
                    runId);
                RaiseNodeCompleted(outcome);
            });
        }
        catch (OperationCanceledException)
        {
            // Остановка/перезапуск прогона — штатный сценарий, не ошибка.
            Logging.SaveLog($"{_tag}: run cancelled ({completed + failed}/{total} done)");
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_currentCts, runCts))
                {
                    _currentCts = null;
                    IsRunning = false;
                }
            }

            runCts.Dispose();
            finalProgress = new SpeedtestBatchProgress(total, Volatile.Read(ref completed), Volatile.Read(ref failed), 0);
            Publish(finalProgress, runId);

            if (options.PersistResults)
            {
                try
                {
                    // Результаты должны переживать перезапуск приложения (R3, п.3).
                    await ProfileExManager.Instance.SaveTo();
                }
                catch (Exception ex)
                {
                    Logging.SaveLog($"{_tag}: failed to persist results", ex);
                }
            }
        }

        return finalProgress;
    }

    /// <summary>
    ///     Один сервер: изоляция ошибок + жёсткий таймаут. Возвращает <c>null</c>, если прогон
    ///     отменён целиком (тогда Parallel.ForEachAsync сам прекращает работу).
    /// </summary>
    private async Task<SpeedtestNodeOutcome?> RunNodeAsync(SpeedtestTarget target, SpeedtestBatchOptions options,
        CancellationToken runToken, CancellationToken innerCt)
    {
        using var nodeCts = CancellationTokenSource.CreateLinkedTokenSource(runToken, innerCt);
        var timeout = options.NodeTimeout;
        if (timeout > TimeSpan.Zero)
        {
            nodeCts.CancelAfter(timeout);
        }

        Task<SpeedtestNodeOutcome>? probeTask = null;
        try
        {
            probeTask = probe.ProbeAsync(target, options, nodeCts.Token);
            var outcome = timeout > TimeSpan.Zero
                ? await probeTask.WaitAsync(timeout, runToken)
                : await probeTask;

            return outcome ?? SpeedtestNodeOutcome.Failed(target.IndexId, "probe returned no result");
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            Logging.SaveLog($"{_tag}: node {target.IndexId} timed out after {timeout.TotalSeconds:0}s");
            TryCancel(nodeCts);
            return SpeedtestNodeOutcome.Failed(target.IndexId, SpeedtestNodeOutcome.TimeoutError);
        }
        catch (OperationCanceledException)
        {
            // Таймаут сработал через токен узла (probe сам завершился по отмене).
            Logging.SaveLog($"{_tag}: node {target.IndexId} timed out after {timeout.TotalSeconds:0}s");
            return SpeedtestNodeOutcome.Failed(target.IndexId, SpeedtestNodeOutcome.TimeoutError);
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: node {target.IndexId} failed: {ex.Message}", ex);
            return SpeedtestNodeOutcome.Failed(target.IndexId, ex.Message);
        }
        finally
        {
            // Если probe не успел завершиться по таймауту — гасим его и не оставляем unobserved task.
            if (probeTask is { IsCompleted: false })
            {
                TryCancel(nodeCts);
                _ = probeTask.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
    }

    private void Publish(SpeedtestBatchProgress progress, long runId)
    {
        // Прогон уже заменён новым (повторное обновление подписки) — не перетираем его прогресс в UI.
        if (runId != Volatile.Read(ref _currentRunId))
        {
            return;
        }

        Progress = progress;
        try
        {
            ProgressChanged?.Invoke(progress);
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: progress handler failed: {ex.Message}");
        }
    }

    private void RaiseNodeCompleted(SpeedtestNodeOutcome outcome)
    {
        try
        {
            NodeCompleted?.Invoke(outcome);
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: node handler failed: {ex.Message}");
        }
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Прогон уже завершился — отменять нечего.
        }
    }
}
