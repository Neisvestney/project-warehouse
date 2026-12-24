using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Models.Files;
using System.Text.Json.Serialization;

namespace ProjectWarehouse.Server.Models.Writeoffs;

public class WriteoffDto : IHasIdentity
{
    public Guid Id { get; init; }
    public int Number { get; init; }
    public string? Name { get; init; }
    public WriteoffReason Reason { get; init; }
    public WriteoffStatus Status { get; init; }
    public string? Notes { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? FinishedAt { get; init; }
    public DateTime? CanceledAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DocumentStageActorDto>? StageActors { get; set; }
    public Guid WarehouseId { get; init; }
    public string WarehouseName { get; init; } = null!;
    public IReadOnlyList<WriteoffTagDto> Tags { get; init; } = [];
    public IReadOnlyList<WriteoffItemDto> Items { get; init; } = [];
    public IReadOnlyList<DataFileLinkDto> Attachments { get; init; } = [];
}
