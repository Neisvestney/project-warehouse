using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Infrastructure;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record PrintRunOutputDto(Guid PartId, string PartName, int GoodCount, int RejectedCount);

public sealed class InspectPrintRunRequest
{
    [JsonRequired]
    public bool AllGood { get; init; }
    public bool ReleaseBed { get; init; }
    public bool ApproveNextStart { get; init; }
    public List<InspectPrintPartRequest> Parts { get; init; } = [];
}

public sealed class InspectPrintPartRequest
{
    [JsonRequired]
    public Guid PartId { get; init; }
    [JsonRequired, Range(0, int.MaxValue)]
    public int GoodCount { get; init; }
    [JsonRequired, Range(0, int.MaxValue)]
    public int RejectedCount { get; init; }
}

public sealed record PrintPartStockDto(Guid Id, Guid WarehouseId, Guid PartId, string PartName, int Quantity)
    : IHasIdentity;

public sealed record PrintPartBalanceDto(Guid Id, string PartName, int Quantity, Guid? StockId);

public sealed class SetPrintPartStockRequest
{
    [JsonRequired, Range(0, int.MaxValue)]
    public int PreviousQuantity { get; init; }
    [JsonRequired, Range(0, int.MaxValue)]
    public int Quantity { get; init; }
}

public sealed record PrintAssemblyOptionDto(
    Guid Id, string CatalogItemName, int AvailableCount, IReadOnlyList<PrintPartQuantityDto> Components);

public sealed record PrintAssemblyReleaseDto(
    Guid Id,
    Guid WarehouseId,
    Guid CatalogItemId,
    string CatalogItemName,
    int Quantity,
    DateTime AssembledAt,
    DateOnly LocalDate,
    int TransferredCount,
    int PlacedCount,
    Guid? ReceiptId,
    int? ReceiptNumber,
    DateTime? TransferredAt,
    IReadOnlyList<PrintPartQuantityDto> Components) : IHasIdentity;

public sealed class ConfirmPrintAssemblyRequest
{
    [JsonRequired]
    public Guid RequestId { get; init; }
    [JsonRequired]
    public Guid CatalogItemId { get; init; }
    [JsonRequired, Range(1, int.MaxValue)]
    public int Quantity { get; init; }
}

public sealed record PrintReceiptOptionDto(Guid Id, int Number, string? Name, DateTime CreatedAt);

public sealed class TransferPrintReleaseRequest
{
    [JsonRequired]
    public Guid ReceiptId { get; init; }
}
