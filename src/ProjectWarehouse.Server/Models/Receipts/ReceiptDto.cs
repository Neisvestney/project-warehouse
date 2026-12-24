using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Models.Files;
using System.Text.Json.Serialization;

namespace ProjectWarehouse.Server.Models.Receipts;

public class ReceiptDto : IHasIdentity
{
    public Guid Id { get; init; }
    public int Number { get; init; }
    public string? Name { get; init; }
    public ReceiptReason Reason { get; init; }
    public ReceiptStatus Status { get; init; }
    public bool IsUnplanned { get; init; }
    public string? Notes { get; init; }
    public DateOnly? PlannedDeliveryDate { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? StartedAt { get; init; }
    public DateTime? FinishedAt { get; init; }
    public DateTime? CanceledAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DocumentStageActorDto>? StageActors { get; set; }
    public Guid WarehouseId { get; init; }
    public string WarehouseName { get; init; } = null!;
    public int TotalPlannedCount { get; init; }
    public int TotalReceivedCount { get; init; }
    public IReadOnlyList<ReceiptTagDto> Tags { get; init; } = [];
    public IReadOnlyList<ReceiptItemDto> Items { get; init; } = [];
    public IReadOnlyList<DataFileLinkDto> Attachments { get; init; } = [];
}
