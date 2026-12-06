namespace ServiceLib.Tests.Manager;

/// <summary>
///     R3, п.3 «результаты переживают перезапуск»: новая колонка SpeedUp должна появляться
///     в уже существующей БД (sqlite-net CreateTable добавляет недостающие колонки), а старые
///     строки при этом не теряются. Проверяется на отдельном временном файле, без приложения.
/// </summary>
public class ProfileExItemSchemaTests
{
    [Test]
    public async Task CreateTable_ExistingDatabaseWithoutSpeedUp_ShouldAddTheColumnAndKeepRows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"v2rayn-w05-{Guid.NewGuid():N}.db");
        try
        {
            using (var legacy = new SQLiteConnection(path))
            {
                legacy.CreateTable<LegacyProfileExItem>();
                legacy.Insert(new LegacyProfileExItem
                {
                    IndexId = "keep-me",
                    Delay = 42,
                    Speed = 12.5m,
                    Sort = 10,
                    Message = "completed",
                });
            }

            using (var current = new SQLiteConnection(path))
            {
                current.CreateTable<ProfileExItem>();

                var columns = current.GetTableInfo("ProfileExItem").Select(c => c.Name).ToList();
                await columns.Contains("SpeedUp").Should().BeTrue();

                var row = current.Table<ProfileExItem>().First(t => t.IndexId == "keep-me");
                await row.Delay.Should().BeEqualTo(42);
                await row.Speed.Should().BeEqualTo(12.5m);
                await row.SpeedUp.Should().BeEqualTo(0m);
            }
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>Схема ProfileExItem до R3 — тот же table name, без колонки SpeedUp.</summary>
    [Table("ProfileExItem")]
    private sealed class LegacyProfileExItem
    {
        [PrimaryKey]
        public string IndexId { get; set; } = string.Empty;

        public int Delay { get; set; }
        public decimal Speed { get; set; }
        public int Sort { get; set; }
        public string? Message { get; set; }
        public string? IpInfo { get; set; }
    }
}
