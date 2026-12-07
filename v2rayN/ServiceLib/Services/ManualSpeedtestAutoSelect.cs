namespace ServiceLib.Services;

/// <summary>
///     G-15: когда ручной прогон теста из UI должен завершаться автовыбором узла (R2).
///     <para>
///         Ручной тест — это кнопки списка серверов: «Скорость» (<see cref="ESpeedActionType.Speedtest" />),
///         «Mixed» (<see cref="ESpeedActionType.Mixedtest" />), а также ping-тесты
///         (<see cref="ESpeedActionType.Tcping" />, <see cref="ESpeedActionType.Realping" />,
///         <see cref="ESpeedActionType.FastRealping" />, <see cref="ESpeedActionType.UdpTest" />).
///     </para>
///     <para>
///         Автовыбор опирается на пропускную способность (<c>dl_mbps</c>, при равенстве — <c>ul_mbps</c>),
///         поэтому ping-тесты его не запускают: после них у узлов нет ни download, ни upload, и «лучший»
///         был бы выбран по мусорным данным. Прерванный прогон (Stop/Esc) тоже не запускает: данные неполные —
///         ровно как у прерванного фонового прогона после обновления подписки
///         (<see cref="SubscriptionSpeedtestTrigger" />). Прогон с проглоченным исключением
///         (<see cref="SpeedtestRunResult.IsFaulted" />) — тоже неполные данные.
///     </para>
///     <para>Чистая функция — тестируется без UI, БД и сети.</para>
/// </summary>
public static class ManualSpeedtestAutoSelect
{
    /// <summary>Маркер триггера для лога/уведомлений (совпадает с <see cref="AutoSelectTrigger.ManualSpeedtest" />).</summary>
    public const string Trigger = AutoSelectTrigger.ManualSpeedtest;

    /// <summary>Приводит ли этот вид ручного теста к замеру пропускной способности (dl/ul).</summary>
    public static bool MeasuresThroughput(ESpeedActionType actionType)
        => actionType is ESpeedActionType.Speedtest or ESpeedActionType.Mixedtest;

    /// <summary>Нужно ли применять автовыбор после завершения ручного прогона.</summary>
    public static bool ShouldAutoSelect(SpeedtestRunResult result)
        => result is { IsFinished: true, IsCancelled: false, IsFaulted: false }
           && MeasuresThroughput(result.ActionType);
}
