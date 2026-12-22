using System.Text.Json;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using Xunit;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public sealed class PrintProgressForecastTests
{
    private const string FileName = "plate.gcode";
    private static readonly DateTime Evening = new(2026, 12, 18, 22, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("0.25")]
    [InlineData("\"0.25\"")]
    public void OvernightPauseStaysActiveAndResumeUsesRemainingProgress(string progress)
    {
        var runId = Guid.NewGuid();
        var morning = Evening.AddHours(8);
        var resumedAt = morning.AddSeconds(5);

        PrintProgressForecast.Observe(runId, FileName, Evening, Detail("printing", 1800, progress));
        Assert.Equal((true, false, (DateTime?)Evening.AddMinutes(90)),
            PrintProgressForecast.Read(runId, FileName, Evening, 120));

        PrintProgressForecast.Observe(runId, FileName, Evening.AddSeconds(5), Detail("pausing", 1805, progress));
        Assert.Equal((true, true, (DateTime?)null),
            PrintProgressForecast.Read(runId, FileName, Evening.AddSeconds(5), 120));

        PrintProgressForecast.Observe(runId, FileName, morning, Detail("pause", 30600, progress));
        Assert.Equal((true, true, (DateTime?)null),
            PrintProgressForecast.Read(runId, FileName, morning, 120));

        PrintProgressForecast.Observe(runId, FileName, resumedAt, Detail("printing", 30605, progress));
        var expectedEnd = resumedAt.AddMinutes(90);
        Assert.Equal((true, false, (DateTime?)expectedEnd),
            PrintProgressForecast.Read(runId, FileName, resumedAt, 120));

        var repeatedAt = resumedAt.AddMinutes(95);
        PrintProgressForecast.Observe(runId, FileName, repeatedAt, Detail("printing", 36305, progress));
        Assert.Equal((true, false, (DateTime?)expectedEnd),
            PrintProgressForecast.Read(runId, FileName, repeatedAt, 120));

        var advancedAt = repeatedAt.AddSeconds(5);
        PrintProgressForecast.Observe(runId, FileName, advancedAt, Detail("printing", 36310, "0.5"));
        Assert.Equal((true, false, (DateTime?)advancedAt.AddMinutes(60)),
            PrintProgressForecast.Read(runId, FileName, advancedAt, 120));
    }

    [Theory]
    [InlineData("0.25", 5400)]
    [InlineData("null", 7140)]
    public void ForecastMatchesPostgresMicrosecondPrecision(string progress, int remainingSeconds)
    {
        var id = Guid.NewGuid();
        var observed = Evening.AddTicks(127);
        PrintProgressForecast.Observe(id, FileName, observed, Detail("printing", 60, progress));

        var end = PrintProgressForecast.Read(id, FileName, observed, 120).EstimatedEndAt;
        Assert.Equal(Evening.AddTicks(120).AddSeconds(remainingSeconds), end);
        Assert.Equal(DateTimeKind.Utc, end!.Value.Kind);
    }

    [Fact]
    public void MissingProbeDoesNotInvalidateOrRefreshLastObservation()
    {
        var id = Guid.NewGuid();
        PrintProgressForecast.Observe(id, FileName, Evening, Detail("pause", 1200, "0.25"));
        PrintProgressForecast.Observe(id, FileName, Evening.AddSeconds(50), null);
        Assert.True(PrintProgressForecast.Read(id, FileName, Evening.AddSeconds(55), 120).Paused);
        Assert.False(PrintProgressForecast.Read(id, FileName, Evening.AddSeconds(61), 120).Active);
    }

    [Theory]
    [InlineData("printing", "other.gcode")]
    [InlineData("completed", FileName)]
    public void StaleOrInvalidatedObservationsCannotReportActivity(string status, string observedFile)
    {
        var runId = Guid.NewGuid();
        var paused = Detail("pause", 1200, "0.25");
        PrintProgressForecast.Observe(runId, FileName, Evening, paused);

        Assert.False(PrintProgressForecast.Read(runId, FileName, Evening.AddSeconds(-1), 120).Active);
        Assert.False(PrintProgressForecast.Read(runId, FileName, Evening.AddSeconds(61), 120).Active);
        Assert.False(PrintProgressForecast.Read(runId, "other.gcode", Evening, 120).Active);

        var invalidatedAt = Evening.AddSeconds(10);
        var detail = new FlashForgeDetail(null, status, observedFile, 2, 1200);
        PrintProgressForecast.Observe(runId, FileName, invalidatedAt, detail);
        PrintProgressForecast.Observe(runId, FileName, invalidatedAt.AddSeconds(-1), paused);

        Assert.Equal((false, false, (DateTime?)null),
            PrintProgressForecast.Read(runId, FileName, invalidatedAt, 120));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("0")]
    [InlineData("25")]
    [InlineData("\"bad\"")]
    public void UsesElapsedTimeOnlyWhileItLeavesTimeRemaining(string progress)
    {
        var runId = Guid.NewGuid();
        PrintProgressForecast.Observe(runId, FileName, Evening, Detail("printing", 1800, progress));
        Assert.Equal((true, false, (DateTime?)Evening.AddMinutes(30)),
            PrintProgressForecast.Read(runId, FileName, Evening, 60));

        var later = Evening.AddMinutes(30);
        PrintProgressForecast.Observe(runId, FileName, later, Detail("printing", 3600, progress));
        Assert.Equal((true, false, (DateTime?)null), PrintProgressForecast.Read(runId, FileName, later, 60));
    }

    private static FlashForgeDetail Detail(string status, int seconds, string progress) =>
        new(null, status, FileName, 2, seconds) { PrintProgress = JsonSerializer.Deserialize<JsonElement>(progress) };
}
