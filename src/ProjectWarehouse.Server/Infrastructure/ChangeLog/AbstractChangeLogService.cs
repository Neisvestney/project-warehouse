using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using KellermanSoftware.CompareNetObjects;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Infrastructure.ChangeLog;

public abstract class AbstractChangeLogService : IChangeLogService
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IRealtimeNotifier _realtime;
    private readonly ILogger<AbstractChangeLogService> _logger;
    private readonly JsonSerializerOptions _jsonOptions;

    public AbstractChangeLogService(IHttpContextAccessor httpContextAccessor, IRealtimeNotifier realtime,
        IOptions<JsonOptions> jsonOptions, ILogger<AbstractChangeLogService> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _realtime = realtime;
        _logger = logger;
        _jsonOptions = jsonOptions.Value.JsonSerializerOptions;
    }

    protected abstract IQueryable<ChangeLogEntry> GetGetChangelogQueryable();
    protected abstract Task AddNewEntry(ChangeLogEntry entry);
    protected abstract Task AddNewEntries(IReadOnlyList<ChangeLogEntry> entries, CancellationToken ct);

    public static CompareLogic GetCompareLogic()
    {
        var logic = new CompareLogic
        {
            Config =
            {
                MaxDifferences = 100,
                IgnoreCollectionOrder = true,
                CollectionMatchingSpec = new Dictionary<Type, IEnumerable<string>>
                {
                    { typeof(IHasIdentity), new[] { "Id" } },
                    { typeof(IHasNullableIdentity), new[] { "Id" } },
                },
                // CompareNETObjects cannot walk IReadOnlyDictionary<string, object> and throws
                // ("Indexer must have a corresponding Count property"). Code and Detail still diff,
                // and Detail already embeds the code, so nothing meaningful is lost.
                MembersToIgnore = { $"{nameof(AppFieldError)}.{nameof(AppFieldError.Args)}" },
            }
        };

        return logic;
    }

    private Guid? GetCurrentUserId()
    {
        return Guid.TryParse(_httpContextAccessor.HttpContext?.User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId)
            ? userId
            : null;
    }

    public async Task CompareAndSaveToChangelog(AppEntityType entityType, Guid entityId, object? before, object? after, CompareLogic? logicOverride = null, string? action = null, object? actionData = null)
    {
        var entry = CreateEntry(entityType, entityId, before, after, logicOverride, action, actionData);
        if (entry is null) return;
        await AddNewEntry(entry);
        await PublishAsync(entry);
    }

    public async Task CompareAndSaveBatchToChangelog(IEnumerable<ChangeLogComparison> changes, CancellationToken ct = default)
    {
        var entries = new List<ChangeLogEntry>();
        var entriesToPublish = new List<ChangeLogEntry>();
        foreach (var change in changes)
        {
            ct.ThrowIfCancellationRequested();
            var entry = CreateEntry(change.EntityType, change.EntityId, change.Before, change.After,
                change.Logic, change.Action, change.ActionData);
            if (entry is null) continue;
            entries.Add(entry);
            if (change.PublishRealtime)
                entriesToPublish.Add(entry);
        }
        if (entries.Count == 0) return;
        await AddNewEntries(entries, ct);
        foreach (var entry in entriesToPublish)
            await PublishAsync(entry);
    }

    private ChangeLogEntry? CreateEntry(AppEntityType entityType, Guid entityId, object? before, object? after,
        CompareLogic? logicOverride, string? action, object? actionData)
    {
        var changeLogEntry = new ChangeLogEntry
        {
            UserId = GetCurrentUserId(),
            CreatedAt = DateTime.UtcNow,
            EntityId = entityId,
            EntityType = entityType,
            Action = action,
            ActionData = JsonSerializer.Serialize(actionData, _jsonOptions)
        };

        if (before == null)
        {
            changeLogEntry.ChangeLogEntryType = ChangeLogEntryType.Added;
            changeLogEntry.Snapshot = JsonSerializer.Serialize(after, _jsonOptions);
            changeLogEntry.Context = changeLogEntry.Snapshot;
            changeLogEntry.Diffs = [];
        }
        else if (after == null)
        {
            changeLogEntry.ChangeLogEntryType = ChangeLogEntryType.Deleted;
            changeLogEntry.Snapshot = JsonSerializer.Serialize(before, _jsonOptions);
            changeLogEntry.Context = changeLogEntry.Snapshot;
            changeLogEntry.Diffs = [];
        }
        else
        {
            var logic = logicOverride ?? GetCompareLogic();
            var diff = logic.Compare(before, after);

            if (diff.AreEqual) return null;

            changeLogEntry.ChangeLogEntryType = ChangeLogEntryType.Modified;
            changeLogEntry.Snapshot = JsonSerializer.Serialize(before, _jsonOptions);
            changeLogEntry.Context = JsonSerializer.Serialize(after, _jsonOptions);
            changeLogEntry.Diffs = diff.Differences
                .Where(d => d.Object1TypeName != "List`1" && d.ChildPropertyName != "Count")
                .Select(d => new ChangeLogDiff
                {
                    Path = d.PropertyName,
                    From = d.Object1,
                    To = d.Object2,
                }).Reverse().ToList();
        }

        return changeLogEntry;
    }

    private async Task PublishAsync(ChangeLogEntry changeLogEntry)
    {
        await _realtime.PublishEntityChangedAsync(changeLogEntry.EntityType, changeLogEntry.EntityId, _httpContextAccessor.HttpContext);
        
        _logger.LogInformation("Changelog entry created [type: {EntityType}, id: {EntityId}]", changeLogEntry.EntityType, changeLogEntry.EntityId);
    }

    public IQueryable<ChangeLogEntry> GetChangelog(AppEntityType entityType, Guid entityId)
    {
        return GetGetChangelogQueryable()
            .Where(c => c.EntityId == entityId && c.EntityType == entityType)
            .OrderByDescending(c => c.CreatedAt);
    }
}

public interface IChangeLogService
{
    Task CompareAndSaveBatchToChangelog(IEnumerable<ChangeLogComparison> changes, CancellationToken ct = default);
    public Task CompareAndSaveToChangelog(AppEntityType entityType, Guid entityId, object? before, object? after, CompareLogic? logicOverride = null, string? action = null, object? actionData = null);
    public IQueryable<ChangeLogEntry> GetChangelog(AppEntityType entityType, Guid entityId);
}

public record ChangeLogComparison(AppEntityType EntityType, Guid EntityId, object? Before, object? After,
    CompareLogic? Logic = null, string? Action = null, object? ActionData = null, bool PublishRealtime = true);

public record ChangeLogChange<T>(T? Before, T? After, string? Action = null, object? ActionData = null,
    bool PublishRealtime = true);

public interface IChangeLogService<T>
{
    Task CompareAndSaveBatchToChangelog(IEnumerable<ChangeLogChange<T>> changes, CancellationToken ct = default);
    public Task CompareAndSaveToChangelog(T? before, T? after, string? action = null, object? actionData = null);
    public IQueryable<ChangeLogEntry> GetChangelog(Guid entityId);
}
