using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Services;

public class DocumentStageActorService(IChangeLogService changeLog) : IDocumentStageActorService
{
    public async Task<IReadOnlyList<DocumentStageActorDto>> GetAsync(
        AppEntityType entityType, Guid id, IReadOnlyList<DocumentStageStamp> stamps, CancellationToken ct)
    {
        var pending = stamps.Where(stamp => stamp.Timestamp.HasValue)
            .ToDictionary(stamp => JsonNamingPolicy.CamelCase.ConvertName(stamp.Field));
        if (pending.Count == 0)
            return [];

        var actions = pending.Values.SelectMany(stamp => stamp.Actions).Distinct().ToArray();
        var entries = changeLog.GetChangelog(entityType, id)
            .Where(e => e.ChangeLogEntryType == ChangeLogEntryType.Added || (
                e.ChangeLogEntryType == ChangeLogEntryType.Modified && actions.Length > 0
                && (e.Action == null || actions.Contains(e.Action))))
            .Select(e => new
            {
                e.Action,
                e.Snapshot,
                e.Context,
                e.UserId,
                Name = e.User != null ? e.User.FullName : null,
                Added = e.ChangeLogEntryType == ChangeLogEntryType.Added,
            });

        var actors = new List<DocumentStageActorDto>();
        await foreach (var entry in entries.AsAsyncEnumerable().WithCancellation(ct))
        {
            var afterJson = entry.Added ? entry.Snapshot : entry.Context;
            if (afterJson is null)
                continue;

            using var after = JsonDocument.Parse(afterJson);
            using var before = entry.Added || entry.Snapshot is null ? null : JsonDocument.Parse(entry.Snapshot);
            foreach (var (field, stamp) in pending)
            {
                if (!entry.Added && (before is null || stamp.Actions.Length == 0
                    || (entry.Action is not null && !stamp.Actions.Contains(entry.Action))))
                    continue;

                if (!MatchesStageChange(before?.RootElement, after.RootElement, field, stamp.Timestamp!.Value))
                    continue;

                if (entry.UserId is { } userId && !string.IsNullOrWhiteSpace(entry.Name))
                    actors.Add(new(field, userId, entry.Name.Trim()));

                pending.Remove(field);
            }

            if (pending.Count == 0)
                break;
        }

        return actors;
    }

    internal static bool MatchesStageChange(JsonElement? before, JsonElement after, string field, DateTime timestamp)
    {
        static DateTime? ReadTimestamp(JsonElement? data, string key) =>
            data is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String && value.TryGetDateTime(out var result) ? result : null;

        var previous = ReadTimestamp(before, field);
        var current = ReadTimestamp(after, field);
        // PostgreSQL stores microseconds while a tracked audit snapshot can still hold the original .NET ticks.
        return current is { } changedAt && previous != changedAt && changedAt.Ticks / 10 == timestamp.Ticks / 10;
    }
}
