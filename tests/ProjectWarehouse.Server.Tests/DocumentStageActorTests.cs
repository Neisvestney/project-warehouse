using System.Text.Json;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Tests;

public class DocumentStageActorTests
{
    [Theory]
    [InlineData(null, "2026-12-24T11:00:00.123456Z", true)]
    [InlineData(null, "2026-12-24T11:00:00.1234567Z", true)]
    [InlineData("2026-12-23T10:00:00Z", "2026-12-24T11:00:00.123456Z", true)]
    [InlineData("2026-12-24T11:00:00.123456Z", "2026-12-24T11:00:00.123456Z", false)]
    [InlineData("2026-12-24T11:00:00.123456Z", null, false)]
    [InlineData(null, "2026-12-23T10:00:00Z", false)]
    public void OnlyTheEntrySettingTheCurrentTimestampMatches(string? previous, string? current, bool expected)
    {
        var timestamp = new DateTime(2026, 12, 24, 11, 0, 0, DateTimeKind.Utc).AddTicks(1234560);
        var before = JsonSerializer.SerializeToElement(new { shippedAt = previous });
        var after = JsonSerializer.SerializeToElement(new { shippedAt = current });

        Assert.Equal(expected, DocumentStageActorService.MatchesStageChange(before, after, "shippedAt", timestamp));
    }

    [Fact]
    public void CreationCanSetBothCreatedAndStartedTimestamps()
    {
        var timestamp = new DateTime(2026, 12, 24, 11, 0, 0, DateTimeKind.Utc);
        var snapshot = JsonSerializer.SerializeToElement(new { createdAt = timestamp, startedAt = timestamp });

        Assert.True(DocumentStageActorService.MatchesStageChange(null, snapshot, "createdAt", timestamp));
        Assert.True(DocumentStageActorService.MatchesStageChange(null, snapshot, "startedAt", timestamp));
    }
}
