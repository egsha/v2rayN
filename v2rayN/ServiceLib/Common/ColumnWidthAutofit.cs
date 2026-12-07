namespace ServiceLib.Common;

/// <summary>
///     G-16: геометрия «двойной клик ЛКМ по границе столбца → ширина по содержимому» (как в Excel).
///     <para>
///         Логика вынесена из вида (<c>ProfilesView</c>) в чистые функции, чтобы её можно было
///         проверить тестами без UI: попадание указателя в правую границу заголовка и нормирование
///         измеренной ширины. Само измерение делает <c>DataGrid</c> (режим <c>Auto</c> учитывает
///         и заголовок, и значения ячеек), вид только фиксирует результат в пикселях.
///     </para>
/// </summary>
public static class ColumnWidthAutofit
{
    /// <summary>Полуширина зоны «границы столбца» в пикселях (в Excel-подобных таблицах — 3–5 px).</summary>
    public const double BorderHitTolerance = 5d;

    /// <summary>Минимальная ширина: уже не имеет смысла — заголовок/значение не влезут.</summary>
    public const double MinWidth = 24d;

    /// <summary>Верхняя граница: защита от «одна колонка на весь экран» при аномально длинном значении.</summary>
    public const double MaxWidth = 1600d;

    /// <summary>
    ///     Указатель (<paramref name="x" /> — координата внутри заголовка) находится на правой границе
    ///     столбца, то есть на «разделителе» между двумя заголовками.
    /// </summary>
    /// <param name="x">Координата указателя по X внутри <c>DataGridColumnHeader</c>.</param>
    /// <param name="headerWidth">Ширина заголовка (равна ширине столбца).</param>
    /// <param name="tolerance">Полуширина зоны попадания; по умолчанию <see cref="BorderHitTolerance" />.</param>
    public static bool IsOnRightBorder(double x, double headerWidth, double tolerance = BorderHitTolerance)
        => headerWidth > 0 && x >= headerWidth - tolerance && x <= headerWidth + tolerance;

    /// <summary>
    ///     Ширина в пикселях по измеренному значению <c>DataGrid</c>: округление вверх (дробные пиксели
    ///     обрезают последний символ) и ограничение [<see cref="MinWidth" />, <see cref="MaxWidth" />].
    ///     Неположительное измерение (столбец не измерен) возвращает 0 — ширину менять не нужно.
    /// </summary>
    public static double NormalizeMeasured(double measured)
        => measured <= 0 ? 0d : Math.Clamp(Math.Ceiling(measured), MinWidth, MaxWidth);
}
