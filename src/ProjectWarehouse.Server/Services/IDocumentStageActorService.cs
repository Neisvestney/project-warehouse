using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Services;

public interface IDocumentStageActorService
{
    Task<IReadOnlyList<DocumentStageActorDto>> GetAsync(
        AppEntityType entityType, Guid id, IReadOnlyList<DocumentStageStamp> stamps, CancellationToken ct);
}

public sealed record DocumentStageStamp(string Field, DateTime? Timestamp, params string[] Actions);
