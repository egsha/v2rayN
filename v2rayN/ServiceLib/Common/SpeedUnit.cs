using System.Globalization;

namespace ServiceLib.Common;

/// <summary>
///     Единицы измерения скорости (R-06/G-10).
///     Хранение и все вычисления — МБ/с (1 МБ = 1 000 000 байт, как в апстриме:
///     DownloaderHelper.DownloadDataAsync4Speed делит на 1000/1000). Отображение в UI — Мбит/с,
///     конвертация выполняется только в слое представления (ProfilesViewModel / ProfileItemModel).
/// </summary>
public static class SpeedUnit
{
    /// <summary>Байт в одном «мегабайте» замера (десятичный МБ, как в апстриме).</summary>
    public const decimal BytesInMegabyte = 1000m * 1000m;

    /// <summary>Бит в байте: 1 МБ/с = 8 Мбит/с.</summary>
    public const decimal MegabitsInMegabyte = 8m;

    /// <summary>Байты/время → МБ/с. Некорректное время (≤ 0) даёт 0.</summary>
    public static decimal BytesToMBps(long bytes, TimeSpan elapsed)
    {
        if (bytes <= 0 || elapsed <= TimeSpan.Zero)
        {
            return 0m;
        }

        return bytes / BytesInMegabyte / (decimal)elapsed.TotalSeconds;
    }

    /// <summary>Байты/время → Мбит/с (для отображения и для проверок).</summary>
    public static decimal BytesToMbps(long bytes, TimeSpan elapsed)
    {
        return MBpsToMbps(BytesToMBps(bytes, elapsed));
    }

    /// <summary>МБ/с (хранение) → Мбит/с (отображение), округление до одного знака.</summary>
    public static decimal MBpsToMbps(decimal mbps)
    {
        if (mbps <= 0)
        {
            return 0m;
        }

        return Math.Round(mbps * MegabitsInMegabyte, 1, MidpointRounding.AwayFromZero);
    }

    /// <summary>Мбит/с → МБ/с (обратная конвертация; нужна тестам и импорту).</summary>
    public static decimal MbpsToMBps(decimal mbits)
    {
        if (mbits <= 0)
        {
            return 0m;
        }

        return Math.Round(mbits / MegabitsInMegabyte, 1, MidpointRounding.AwayFromZero);
    }

    /// <summary>Хранимое значение МБ/с → строка МБ/с (формат апстрима <c>#0.0</c>).</summary>
    public static string FormatMBps(decimal mbps)
    {
        if (mbps <= 0)
        {
            return string.Empty;
        }

        return mbps.ToString("#0.0", CultureInfo.InvariantCulture);
    }

    /// <summary>Хранимое значение МБ/с → строка Мбит/с для колонки UI (пусто, если значения нет).</summary>
    public static string FormatMbps(decimal mbps)
    {
        var mbits = MBpsToMbps(mbps);
        if (mbits <= 0)
        {
            return string.Empty;
        }

        return mbits.ToString("#0.0", CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     Разбор строки результата теста в МБ/с. Строки состояния («Testing...», «Skip test»)
    ///     и отрицательные значения отвергаются — иначе служебный текст затрёт измеренную скорость.
    ///     Принимает и точку, и запятую как десятичный разделитель (локаль не должна влиять на результат).
    /// </summary>
    public static bool TryParseMBps(string? text, out decimal value)
    {
        value = 0m;
        if (text.IsNullOrEmpty())
        {
            return false;
        }

        var normalized = text.Trim().Replace(',', '.');
        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        if (parsed <= 0)
        {
            return false;
        }

        value = parsed;
        return true;
    }
}
