namespace ServiceLib.Models.Dto;

public partial class ProfileItemModel : ReactiveObject
{
    public bool IsActive { get; set; }
    public string IndexId { get; set; }
    public EConfigType ConfigType { get; set; }
    public string Remarks { get; set; }
    public string Address { get; set; }
    public int Port { get; set; }
    public string Network { get; set; }
    public string StreamSecurity { get; set; }
    public string Subid { get; set; }
    public string SubRemarks { get; set; }
    public int Sort { get; set; }

    [Reactive]
    public partial int Delay { get; set; }

    public decimal Speed { get; set; }

    /// <summary>Скорость upload, МБ/с (хранение; отображение — Мбит/с).</summary>
    public decimal SpeedUp { get; set; }

    [Reactive]
    public partial string DelayVal { get; set; }

    [Reactive]
    public partial string SpeedVal { get; set; }

    /// <summary>Download в Мбит/с для колонки UI (R-06: конвертация ×8 из МБ/с).</summary>
    [Reactive]
    public partial string DownloadMbpsVal { get; set; }

    /// <summary>Upload в Мбит/с для колонки UI (R-06: конвертация ×8 из МБ/с).</summary>
    [Reactive]
    public partial string UploadMbpsVal { get; set; }

    /// <summary>Сырое значение upload в МБ/с (для тестов/совместимости).</summary>
    [Reactive]
    public partial string SpeedUpVal { get; set; }

    [Reactive]
    public partial string IpInfo { get; set; }

    [Reactive]
    public partial string TodayUp { get; set; }

    [Reactive]
    public partial string TodayDown { get; set; }

    [Reactive]
    public partial string TotalUp { get; set; }

    [Reactive]
    public partial string TotalDown { get; set; }

    public string GetSummary()
    {
        var summary = $"[{ConfigType}] {Remarks}";
        if (!ConfigType.IsComplexType())
        {
            summary += $"({Address}:{Port})";
        }

        return summary;
    }
}
