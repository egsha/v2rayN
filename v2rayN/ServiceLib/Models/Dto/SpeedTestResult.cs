namespace ServiceLib.Models.Dto;

public class SpeedTestResult
{
    public string? IndexId { get; set; }

    public string? Delay { get; set; }

    /// <summary>Download, МБ/с (строка) либо служебный текст состояния.</summary>
    public string? Speed { get; set; }

    /// <summary>Upload, МБ/с (строка) либо служебный текст состояния (R3).</summary>
    public string? UpSpeed { get; set; }

    public string? IpInfo { get; set; }
}
