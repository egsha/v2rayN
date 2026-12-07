namespace ServiceLib.Tests.Common;

/// <summary>
///     G-16: двойной клик по границе столбца (авто-ширина «как в Excel»).
///     Проверяется чистая геометрия: попадание в правую границу заголовка и нормирование ширины.
/// </summary>
public class ColumnWidthAutofitTests
{
    [Test]
    public async Task IsOnRightBorder_PointOnTheDivider_IsHit()
    {
        await ColumnWidthAutofit.IsOnRightBorder(120d, 120d).Should().BeTrue();
        await ColumnWidthAutofit.IsOnRightBorder(118d, 120d).Should().BeTrue();
        await ColumnWidthAutofit.IsOnRightBorder(124d, 120d).Should().BeTrue();
    }

    [Test]
    [Arguments(0d)]
    [Arguments(60d)]
    [Arguments(114.9d)]
    [Arguments(125.1d)]
    public async Task IsOnRightBorder_AwayFromTheDivider_IsMiss(double x)
    {
        await ColumnWidthAutofit.IsOnRightBorder(x, 120d).Should().BeFalse();
    }

    [Test]
    public async Task IsOnRightBorder_EmptyHeader_IsMiss()
    {
        // Скрытый/схлопнутый столбец: ширина 0 — «граница» не определена, ничего не подгоняем.
        await ColumnWidthAutofit.IsOnRightBorder(0d, 0d).Should().BeFalse();
    }

    [Test]
    public async Task IsOnRightBorder_CustomToleranceIsRespected()
    {
        await ColumnWidthAutofit.IsOnRightBorder(105d, 120d, 20d).Should().BeTrue();
        await ColumnWidthAutofit.IsOnRightBorder(105d, 120d, 2d).Should().BeFalse();
    }

    [Test]
    public async Task NormalizeMeasured_RoundsUpToWholePixels()
    {
        await ColumnWidthAutofit.NormalizeMeasured(87.2d).Should().BeEqualTo(88d);
    }

    [Test]
    public async Task NormalizeMeasured_ClampsToMinimumWidth()
    {
        await ColumnWidthAutofit.NormalizeMeasured(3d).Should().BeEqualTo(ColumnWidthAutofit.MinWidth);
    }

    [Test]
    public async Task NormalizeMeasured_ClampsToMaximumWidth()
    {
        await ColumnWidthAutofit.NormalizeMeasured(99999d).Should().BeEqualTo(ColumnWidthAutofit.MaxWidth);
    }

    [Test]
    public async Task NormalizeMeasured_NotMeasured_KeepsWidth()
    {
        // 0 и отрицательные значения = столбец не измерен (не в области видимости) — ширину не трогаем.
        await ColumnWidthAutofit.NormalizeMeasured(0d).Should().BeEqualTo(0d);
        await ColumnWidthAutofit.NormalizeMeasured(-10d).Should().BeEqualTo(0d);
    }
}
