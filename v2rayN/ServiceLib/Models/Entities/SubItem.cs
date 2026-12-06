namespace ServiceLib.Models.Entities;

public class SubItem
{
    [PrimaryKey]
    public string Id { get; set; }

    public string Remarks { get; set; }

    public string Url { get; set; }

    public string MoreUrl { get; set; }

    public bool Enabled { get; set; } = true;

    public string UserAgent { get; set; } = string.Empty;

    public string? RequestHeaders { get; set; }

    public int Sort { get; set; }

    public string? Filter { get; set; }

    public int AutoUpdateInterval { get; set; }

    public long UpdateTime { get; set; }

    public string? ConvertTarget { get; set; }

    public string? PrevProfile { get; set; }

    public string? NextProfile { get; set; }

    public int? PreSocksPort { get; set; }

    public string? Memo { get; set; }

    public ECoreType? CustomCoreType { get; set; }

    /// <summary>
    ///     E2/P4: разбирать sing-box-выдачу подписки на отдельные outbound-профили
    ///     (<see cref="EConfigType.Outbound" />, <c>CoreType=sing_box</c>) вместо одного полного
    ///     Custom-конфига. Нужно для TUN/«Auto»/тестов: Custom исключён из тестов и авто-выбора, и
    ///     приложение не добавляет к нему ни tun, ни routing, ни clash_api; Outbound-узлы всё это
    ///     получают от генератора. При нулевом результате разбора — фоллбэк на прежнее поведение
    ///     (полный Custom-конфиг), поэтому флаг не может «потерять» подписку.
    /// </summary>
    public bool SplitOutbounds { get; set; }

    public string? PreResolver { get; set; }
}
