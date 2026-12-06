namespace ServiceLib.Tests.Services;

/// <summary>
///     R6: журнал инцидентов — JSON Lines в каталоге состояния. W13 п.10 читает его как есть,
///     поэтому проверяются путь, схема, обязательные поля и то, что кириллица не превращается
///     в <c>\uXXXX</c> (журнал читает человек).
/// </summary>
public class IncidentJournalTests
{
    private static string TempDir()
        => Path.Combine(Path.GetTempPath(), "v2rayn-incidents-" + Guid.NewGuid().ToString("N"));

    [Test]
    public async Task Append_CreatesDirectoryAndSingleJsonLine()
    {
        var directory = TempDir();
        var path = Path.Combine(directory, "nested", "incidents.log");
        var journal = new IncidentJournal(path);

        var line = await journal.AppendAsync(new IncidentRecord
        {
            Ts = new DateTimeOffset(2026, 12, 6, 21, 14, 3, TimeSpan.Zero),
            Event = IncidentEvent.Detected,
            Trigger = "watchdog",
            CoreAlive = true,
            ExternalAlive = false,
            Detail = "нет связи через туннель: timeout after 5s",
        });

        await line.Should().NotBeNull();
        await File.Exists(path).Should().BeTrue();

        var lines = File.ReadAllLines(path);
        await lines.Length.Should().BeEqualTo(1);
        var record = JsonNode.Parse(lines[0])!.AsObject();
        await record["schema"]!.GetValue<string>().Should().BeEqualTo(IncidentJournal.SchemaName);
        await record["event"]!.GetValue<string>().Should().BeEqualTo("detected");
        await record["trigger"]!.GetValue<string>().Should().BeEqualTo("watchdog");
        await record["core_alive"]!.GetValue<bool>().Should().BeTrue();
        await record["external_alive"]!.GetValue<bool>().Should().BeFalse();
        await record["ts"]!.GetValue<string>().Should().BeEqualTo("2026-12-06T21:14:03.000Z");
        // Кириллица остаётся читаемой.
        await lines[0].Contains("нет связи").Should().BeTrue();

        try
        {
            Directory.Delete(directory, true);
        }
        catch
        {
            // ignored
        }
    }

    [Test]
    public async Task Append_RecoveredRecord_CarriesDowntimeAndAttempt()
    {
        var directory = TempDir();
        var journal = new IncidentJournal(Path.Combine(directory, "incidents.log"));

        await journal.AppendAsync(new IncidentRecord
        {
            Event = IncidentEvent.Recovered,
            Attempt = 2,
            Action = "failover",
            Target = "node-de",
            Result = "recovered",
            DowntimeS = 43.25,
        });

        var record = JsonNode.Parse(File.ReadAllLines(journal.FilePath)[0])!.AsObject();
        await record["event"]!.GetValue<string>().Should().BeEqualTo("recovered");
        await record["attempt"]!.GetValue<int>().Should().BeEqualTo(2);
        await record["action"]!.GetValue<string>().Should().BeEqualTo("failover");
        await record["target"]!.GetValue<string>().Should().BeEqualTo("node-de");
        await record["downtime_s"]!.GetValue<double>().Should().BeEqualTo(43.25);

        try
        {
            Directory.Delete(directory, true);
        }
        catch
        {
            // ignored
        }
    }

    [Test]
    public async Task Append_IsAppendOnly_TwoRecordsTwoLines()
    {
        var directory = TempDir();
        var journal = new IncidentJournal(Path.Combine(directory, "incidents.log"));

        await journal.AppendAsync(new IncidentRecord { Event = IncidentEvent.Detected });
        await journal.AppendAsync(new IncidentRecord { Event = IncidentEvent.Exhausted, NextCheckInS = 600 });

        var lines = File.ReadAllLines(journal.FilePath);
        await lines.Length.Should().BeEqualTo(2);
        await JsonNode.Parse(lines[1])!["event"]!.GetValue<string>().Should().BeEqualTo("exhausted");
        await JsonNode.Parse(lines[1])!["next_check_in_s"]!.GetValue<int>().Should().BeEqualTo(600);

        try
        {
            Directory.Delete(directory, true);
        }
        catch
        {
            // ignored
        }
    }

    [Test]
    public async Task Append_IntoUnwritablePath_DoesNotThrow()
    {
        // Журнал не должен ломать восстановление связи даже при ошибке ввода-вывода.
        var journal = new IncidentJournal("/proc/v2rayn-liberty-incidents/incidents.log");

        var line = await journal.AppendAsync(new IncidentRecord { Event = IncidentEvent.Detected });

        await line.Should().BeNull();
    }

    [Test]
    [NotInParallel]
    public async Task DefaultPath_UsesXdGStateDirectory()
    {
        var directory = TempDir();
        var previous = Environment.GetEnvironmentVariable(LibertyState.DirectoryEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(LibertyState.DirectoryEnvVar, directory);

            await LibertyState.ResolveDirectory().Should().BeEqualTo(Path.GetFullPath(directory));
            await LibertyState.IncidentLogPath()
                .Should().BeEqualTo(Path.Combine(Path.GetFullPath(directory), "incidents.log"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LibertyState.DirectoryEnvVar, previous);
        }
    }
}
