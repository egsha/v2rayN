namespace ServiceLib.Services;

/// <summary>
///     Класс страны узла для R2 («выбираем лучший сервер, исключая Россию»).
///     Три состояния, а не «страна или null»: требование задания — узел с неизвестной страной
///     не выбирается автоматически, но и не удаляется из подписки.
/// </summary>
public enum ENodeCountry
{
    /// <summary>Страна не определена достоверно. Автовыбор такой узел не берёт.</summary>
    Unknown = 0,

    /// <summary>Узел в РФ. Исключается из автовыбора (из подписки не удаляется).</summary>
    Russia = 1,

    /// <summary>Страна определена и это не РФ. Узел может быть выбран.</summary>
    Other = 2
}

/// <summary>
///     Определение страны узла по двум источникам (R2). Правила и их источники — в
///     <c>docs/reports/05-autoselect.md</c> §4 (таблица «признак страны → источник → файл:строка»).
///     <para>
///         Приоритет: гео-признак из <c>ProfileExItem.IpInfo</c> (IPAPI через сам узел,
///         <c>ConnectionHandler.GetIPInfo</c>) важнее имени. Любое RU-свидетельство (в гео или в имени)
///         исключает узел: «исключая Россию» — жёсткое требование, поэтому при конфликте источников
///         узел считается российским.
///     </para>
///     <para>
///         Из имени берётся только то, что нельзя перепутать: флаг-эмодзи (региональные индикаторы)
///         и явные RU-маркеры. Двухбуквенные ISO-коды в имени для «страна ≠ РФ» не используются —
///         ложное «не РФ» дороже пропуска, поэтому неоднозначное имя даёт <see cref="ENodeCountry.Unknown" />.
///     </para>
/// </summary>
public static class NodeCountryClassifier
{
    /// <summary>Флаг РФ (U+1F1F7 U+1F1FA) — собирается из кодовых точек, чтобы не зависеть от кодировки файла.</summary>
    public static readonly string RussiaFlag = char.ConvertFromUtf32(0x1F1F7) + char.ConvertFromUtf32(0x1F1FA);

    /// <summary>Коды страны РФ в ответах IPAPI (`country_code`, `countryCode`).</summary>
    public static readonly string[] RussiaCountryCodes = ["RU", "RUS"];

    /// <summary>Названия страны РФ, которые отдают IPAPI-сервисы (`country`, `country_name`).</summary>
    public static readonly string[] RussiaCountryNames =
    [
        "RUSSIA",
        "RUSSIAN FEDERATION",
        "РОССИЯ",
        "РОССИЙСКАЯ ФЕДЕРАЦИЯ",
        "РФ",
        "俄罗斯"
    ];

    /// <summary>
    ///     RU-маркеры в имени узла. Основа — фильтр региона RU из апстрима
    ///     (<c>ConfigDbHandler.cs:1268</c>: <c>俄罗斯|\b[Rr][Uu]\b|🇷🇺|[Rr]ussia</c>), расширен ISO-3 и
    ///     русскими названиями.
    /// </summary>
    public static readonly Regex RussiaNameRegex = new(
        @"\b[Rr][Uu]\b|\b[Rr][Uu][Ss]\b|Russia|Россия|\bРФ\b|Российская\s+Федерация|俄罗斯",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Диапазон региональных индикаторов (U+1F1E6 … U+1F1FF); два подряд = флаг страны.</summary>
    private const int RegionalIndicatorFirst = 0x1F1E6;
    private const int RegionalIndicatorLast = 0x1F1FF;

    /// <summary>Классифицировать узел по двум источникам (гео приоритетнее имени).</summary>
    public static ENodeCountry Classify(string? remarks, string? ipInfo)
    {
        var byGeo = ClassifyByGeo(ipInfo);
        var byName = ClassifyByName(remarks);

        // Жёсткое требование «исключая Россию»: RU-свидетельство в любом источнике исключает узел.
        if (byGeo == ENodeCountry.Russia || byName == ENodeCountry.Russia)
        {
            return ENodeCountry.Russia;
        }

        return byGeo != ENodeCountry.Unknown ? byGeo : byName;
    }

    /// <summary>
    ///     Страна из строки <c>ProfileExItem.IpInfo</c>. Формат строки —
    ///     <c>IpInfoResult.ToString()</c>: <c>"{эмодзи}({Country}) {IP}"</c> (<c>Models/Dto/IPAPIInfo.cs</c>),
    ///     поэтому страна — то, что стоит в скобках. Строка без скобок трактуется как сама страна
    ///     (устойчивость к старым записям и к <see cref="Global.None" />).
    /// </summary>
    public static ENodeCountry ClassifyByGeo(string? ipInfo)
    {
        var country = ExtractCountryToken(ipInfo)?.Trim();
        if (country.IsNullOrEmpty() || IPAddress.TryParse(country, out _))
        {
            // Старая запись без скобок может содержать просто IP — страну из неё не вывести.
            return ENodeCountry.Unknown;
        }

        var normalized = country.Trim().ToUpperInvariant();
        if (normalized.IsNullOrEmpty()
            || normalized == "UNKNOWN"
            || normalized == "NONE"
            || normalized == "-")
        {
            return ENodeCountry.Unknown;
        }

        return IsRussiaCountryName(normalized) ? ENodeCountry.Russia : ENodeCountry.Other;
    }

    /// <summary>Страна по имени узла: флаг-эмодзи и явные RU-маркеры. Неоднозначное имя — Unknown.</summary>
    public static ENodeCountry ClassifyByName(string? remarks)
    {
        if (remarks.IsNullOrEmpty())
        {
            return ENodeCountry.Unknown;
        }

        if (remarks.Contains(RussiaFlag, StringComparison.Ordinal) || RussiaNameRegex.IsMatch(remarks))
        {
            return ENodeCountry.Russia;
        }

        return ContainsNonRussiaFlag(remarks) ? ENodeCountry.Other : ENodeCountry.Unknown;
    }

    /// <summary>Вытащить страну из строки IpInfo (<c>🇩🇪(Germany) 1.2.3.4</c> → <c>Germany</c>).</summary>
    public static string? ExtractCountryToken(string? ipInfo)
    {
        if (ipInfo.IsNullOrEmpty())
        {
            return null;
        }

        var open = ipInfo.IndexOf('(');
        if (open < 0)
        {
            return ipInfo.Trim();
        }

        var close = ipInfo.IndexOf(')', open + 1);
        if (close < 0)
        {
            return null;
        }

        return ipInfo[(open + 1)..close].Trim();
    }

    private static bool IsRussiaCountryName(string normalizedCountry)
    {
        // country_code: RU/RUS; country: Russia/Russian Federation/Россия/…
        if (RussiaCountryCodes.Contains(normalizedCountry))
        {
            return true;
        }

        var collapsed = Regex.Replace(normalizedCountry, @"\s+", " ");
        return RussiaCountryNames.Contains(collapsed)
               || collapsed.Contains("RUSSIA", StringComparison.Ordinal)
               || collapsed.Contains("РОССИ", StringComparison.Ordinal)
               || collapsed.Contains("俄罗斯", StringComparison.Ordinal);
    }

    /// <summary>Есть ли в строке флаг-эмодзи, отличный от флага РФ (пара региональных индикаторов).</summary>
    private static bool ContainsNonRussiaFlag(string text)
    {
        var indicators = new List<int>();
        for (var i = 0; i + 1 < text.Length; i++)
        {
            if (!char.IsHighSurrogate(text[i]) || !char.IsLowSurrogate(text[i + 1]))
            {
                continue;
            }

            var codePoint = char.ConvertToUtf32(text[i], text[i + 1]);
            if (codePoint is >= RegionalIndicatorFirst and <= RegionalIndicatorLast)
            {
                indicators.Add(codePoint);
            }

            i++;
        }

        // Флаг = два региональных индикатора подряд. Флаг РФ уже отсеян выше (RU-свидетельство),
        // поэтому оставшийся флаг означает «страна известна и это не РФ».
        for (var i = 0; i + 1 < indicators.Count; i += 2)
        {
            var flag = char.ConvertFromUtf32(indicators[i]) + char.ConvertFromUtf32(indicators[i + 1]);
            if (!flag.Equals(RussiaFlag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
